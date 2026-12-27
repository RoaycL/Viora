#!/usr/bin/env python3
"""Dry-run a TV preview upgrade against two signed APKs. Never installs anything."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from tempfile import TemporaryDirectory
from zipfile import BadZipFile, ZipFile

from verify_artifact import TV_RUST_ABIS, check_artifact
from verify_tv_upgrade import PREVIEW_APPLICATION_ID, check_upgrade, preview_version, signer_set
from release_version import release_version

STABLE_APPLICATION_ID = "com.viora.viora"

# ELF class, e_machine (little-endian ET_DYN). File paths alone don't establish the ABI.
ELF_ABIS = {"arm64-v8a": (2, 183), "armeabi-v7a": (1, 40), "x86_64": (2, 62)}


def sdk(tool: str, *args: str | Path) -> str:
    try:
        return subprocess.run(args, timeout=60, check=True, capture_output=True,
                              encoding="utf-8", errors="replace").stdout
    except (OSError, subprocess.SubprocessError) as error:
        raise ValueError(f"{tool} failed ({type(error).__name__}); check the SDK and APK.") from error


def verify_cores(apk: Path, abis: tuple[str, ...] = TV_RUST_ABIS) -> None:
    """Exactly these ABIs (one, for a per-ABI split), each with its Rust core."""
    with ZipFile(apk) as archive:
        names = archive.namelist()
        if len(set(names)) != len(names):
            raise ValueError("Duplicate APK entries.")
        if any(name.startswith("lib/") and name.endswith(".so") and name.split("/")[1] not in abis
               for name in names):
            raise ValueError("Unexpected ABI in TV preview.")
        for abi in abis:
            name = f"lib/{abi}/libviora_core.so"
            if name not in names:
                raise ValueError(f"Expected exact Rust library path {name}.")
            with archive.open(name) as source:
                header = source.read(20)
            if (len(header) != 20 or header[:4] != b"\x7fELF" or header[5:7] != b"\x01\x01"
                    or header[16:18] != b"\x03\x00"
                    or (header[4], int.from_bytes(header[18:20], "little")) != ELF_ABIS[abi]):
                raise ValueError(f"Rust library ELF header does not match {abi}.")


def verify_signature(apk: Path, tools: Path, expected: frozenset[str]) -> tuple[frozenset[str], bool]:
    certificates = sdk("apksigner verify", "java", "-jar", tools / "lib/apksigner.jar",
                       "verify", "--verbose", "--print-certs", "--Werr", apk)
    counts = re.findall(r"^Number of signers: ([0-9]+)$", certificates, re.M)
    signers = re.findall(r"^Signer #([0-9]+) certificate SHA-256 digest: (\S+)$", certificates, re.M)
    if ("Verifies" not in certificates.splitlines() or not signers or counts != [str(len(signers))]
            or {i for i, _ in signers} != {str(i + 1) for i in range(len(signers))}):
        raise ValueError("Missing or ambiguous APK signer certificates.")

    fingerprints = signer_set([sha for _, sha in signers])
    if fingerprints != expected:
        raise ValueError("APK certificate set does not match the trusted fingerprints.")
    debug_cert = bool(re.search(r"^Signer #[0-9]+ certificate DN: .*CN=Android Debug(?:,|$)", certificates, re.M))
    return fingerprints, debug_cert


def inspect_manifest(apk: Path, tools: Path, *, installed: bool = False, production: bool = False) -> tuple[int, bool]:
    badging = sdk("aapt2 dump badging", tools / ("aapt2.exe" if os.name == "nt" else "aapt2"),
                  "dump", "badging", apk)
    lines = [line.strip() for line in badging.splitlines()]
    packages = [line for line in lines if line.startswith("package:")]
    package = re.match(r"package: name='([^']+)' versionCode='([0-9]{1,10})' ", packages[0]) if packages else None
    if len(packages) != 1 or not package or " split=" in packages[0]:
        raise ValueError("Expected one standalone APK with a package name and version code.")
    if production:
        release = release_version(Path(__file__).resolve().parents[2])
        version = int(package[2])
        if (package[1] != STABLE_APPLICATION_ID or version != 100_000 + int(release["build"])
                or f" versionName='{release['display']}'" not in packages[0]):
            raise ValueError("The production application ID, versionName or versionCode does not match VERSION.")
        if "application-label:'Viora'" not in lines:
            raise ValueError("The production Android launcher must display Viora.")
    else:
        version = preview_version(package[1], int(package[2]))
    launcher = f"{PREVIEW_APPLICATION_ID}.MainActivity"
    tv = re.findall(r"^leanback-launchable-activity: name='([^']+)'", badging, re.M)
    phone = re.findall(r"^launchable-activity: name='([^']+)'", badging, re.M)
    required = "uses-feature: name='android.software.leanback'" in lines
    optional = "uses-feature-not-required: name='android.software.leanback'" in lines
    # Prior previews only exposed Leanback. A new package must serve both device profiles.
    legacy = installed and required and not optional and not phone
    if tv != [launcher] or not (legacy or (optional and not required and phone == [launcher])):
        raise ValueError("Expected MainActivity as both phone and TV launcher with optional Leanback.")
    debuggable = "application-debuggable" in lines
    return version, debuggable


def inspect_apk(path: Path, tools: Path, expected: frozenset[str], *, candidate: bool, allow_debug: bool):
    if path.suffix.lower() != ".apk" or not path.is_file():
        raise ValueError("Expected a regular .apk file.")
    # Snapshot once: the hash, SDK tools and ZIP checks must all see the same bytes.
    with TemporaryDirectory() as temp:
        apk = Path(temp) / "preview.apk"
        digest = hashlib.sha256()
        with path.open("rb") as source, apk.open("wb") as copy:
            while block := source.read(1024 * 1024):
                digest.update(block)
                copy.write(block)

        fingerprints, debug_cert = verify_signature(apk, tools, expected)
        version, debuggable = inspect_manifest(apk, tools, installed=not candidate)
        if (debuggable or debug_cert) and not allow_debug:
            raise ValueError("Debug APK rejected. Use --allow-debug for local tests only.")
        errors = check_artifact(apk, "android-tv", "", require_rust=candidate)
        if errors:
            raise ValueError(errors[0])
        if candidate:
            verify_cores(apk)
        return (version, fingerprints), {"version_code": version, "sha256": digest.hexdigest(),
                                         "debuggable": debuggable, "android_debug_certificate": debug_cert}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("installed", type=Path, help="archived APK of the installed preview")
    parser.add_argument("candidate", type=Path, help="new preview APK")
    parser.add_argument("--build-tools", type=Path, required=True, help="trusted Android SDK build-tools directory")
    parser.add_argument("--signer-sha256", action="append", required=True,
                        help="trusted certificate SHA-256; repeat for each signer")
    parser.add_argument("--allow-debug", action="store_true", help="local smoke tests only")
    options = parser.parse_args()
    label = "Expected signer"
    try:
        expected = signer_set(options.signer_sha256)
        records = []
        report = {"application_id": PREVIEW_APPLICATION_ID, "signer_sha256": sorted(expected),
                  "candidate_rust_abis": TV_RUST_ABIS, "mode": "preview-apk-dry-run"}
        for label, path in (("installed", options.installed), ("candidate", options.candidate)):
            identity, report[label] = inspect_apk(path, options.build_tools.resolve(), expected,
                                                  candidate=label == "candidate", allow_debug=options.allow_debug)
            records.append(identity)
        check_upgrade(*records)
    except (OSError, BadZipFile, ValueError, RuntimeError) as error:
        print(f"{label}: {error}", file=sys.stderr)
        return 1
    print(json.dumps(report, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

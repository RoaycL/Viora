#!/usr/bin/env python3
"""Check an unsigned preview, isolated upgrade rehearsal or rotated production APK."""
from __future__ import annotations

import argparse
import os
from pathlib import Path, PurePosixPath
import re
import sys
from zipfile import BadZipFile, ZipFile
from zlib import error as ZipDataError

from verify_artifact import DEX_NAME, TV_RUST_ABIS, check_artifact
from verify_tv_apks import (PREVIEW_APPLICATION_ID, STABLE_APPLICATION_ID, inspect_manifest,
                            sdk, verify_cores, verify_signature)
from verify_tv_upgrade import SHA256

# Public certificate fingerprint of Viora 0.17.8, shared by its split and universal packages.
RELEASE_CERTIFICATE = "03faaa3df4ea3819a42a1fad4c9f27343c38fa973a75f020ab81a84d1b450815"
SIGNING = Path(__file__).resolve().parents[2] / "native/android-tv/signing"

MIB = 1024 * 1024
MAX_APK_BYTES = 96 * MIB
MAX_DEX_BYTES = 32 * MIB  # Cumulative uncompressed DEX budget.
MAX_MANIFEST_BYTES = 256 * 1024
APK_SIGNING_MAGIC = b"APK Sig Block 42"
V1_SIGNATURE = re.compile(r"META-INF/(?:[^/]+\.(?:SF|RSA|DSA|EC)|SIG-[^/]+)\Z", re.I)

PACKAGE_PREFIX = b"Lcom/viora/nativeplayer/tv/"
DEBUG_CLASS = re.compile(re.escape(PACKAGE_PREFIX) + (
    rb"(?:Fixture[^;$\x00]*|HttpsDecodeFixtureActivity|HttpsProvider(?:Kt)?|OfflineRangeFixture|"
    rb"ProviderWire(?:Kt)?|ProviderPaths|ProviderFailure|ObservedProgress|VerifiedRepresentationNative|"
    rb"SeekImportUiSmoke|SeekPlanTestProvider)[$;]"
))
DEBUG_DEX = (b"com.viora.fixture.catalog.", b"com.viora.fixture.play.", b"viora-download-fixture",
             b"libviora_verified_fixture.so", b"Lokhttp3/", b"Lcom/google/gson/",
             b"Lcom/viora/nativeplayer/tv/NativePlaybackSmoke;",
             b"Lcom/viora/nativeplayer/tv/CatalogPortal$DetailLease;",
             b"Lcom/viora/nativeplayer/tv/CatalogPortal$Scope;",
             b"prepareHostedShell")
DEBUG_JNI = (b"Java_com_viora_nativeplayer_tv_VerifiedRepresentationNative_",
             b"Java_com_viora_nativeplayer_tv_FixtureProgressNative_")
DEBUG_FILES = {"libviora_verified_fixture.so", "fixture_network.xml", "catalog_search.xml"}
RUST_LIBRARIES = {f"lib/{abi}/libviora_core.so" for abi in TV_RUST_ABIS}
ENGINE_LIBRARIES = {f"lib/{abi}/libviora_engine.so" for abi in TV_RUST_ABIS}
MAX_ENGINE_BYTES = 24 * MIB

# Parse just the documented SDK tool output needed to inspect the merged manifest.
# Require exact known booleans; unresolved values must not be treated as false.
ELEMENT = re.compile(r"^\s*E: ([\w:-]+)\b")
ATTRIBUTE = re.compile(r"^\s*A: (\S+?)(?:\(0x[\da-fA-F]+\))?=(?:\"([^\"]*)\"|(\S+))")
ANDROID = "http://schemas.android.com/apk/res/android:"
APP_COMPONENTS = {
    ("activity", f"{PREVIEW_APPLICATION_ID}.MainActivity"): "true",
    ("activity", f"{PREVIEW_APPLICATION_ID}.PlaybackActivity"): "false",
    ("activity", f"{PREVIEW_APPLICATION_ID}.EnginePlayerActivity"): "false",
    ("activity", f"{PREVIEW_APPLICATION_ID}.MobileActivity"): "false",
    ("activity", f"{PREVIEW_APPLICATION_ID}.EngineTvActivity"): "false",
    # Hands only the verified update package to the system installer.
    ("provider", f"{PREVIEW_APPLICATION_ID}.UpdateFileProvider"): "false",
}


def check_manifest(xmltree: str, application_id: str = PREVIEW_APPLICATION_ID) -> None:
    elements: list[tuple[str, dict[str, str]]] = []
    for line in xmltree.splitlines():
        if element := ELEMENT.match(line):
            elements.append((element[1], {}))
        elif line.lstrip().startswith("A:"):
            attr = ATTRIBUTE.match(line)
            if not elements or not attr:
                raise ValueError("Unable to interpret the merged TV manifest.")
            attrs = elements[-1][1]
            key = attr[1].removeprefix(ANDROID)
            if key in attrs:
                raise ValueError("Duplicate attribute in merged TV manifest.")
            attrs[key] = attr[2] if attr[2] is not None else attr[3]

    manifests = [attrs for tag, attrs in elements if tag == "manifest"]
    applications = [attrs for tag, attrs in elements if tag == "application"]
    if (len(manifests) != 1 or manifests[0].get("package") != application_id
            or len(applications) != 1):
        raise ValueError("Expected one native TV application in the merged manifest.")
    app = applications[0]
    # Media servers need the network (the Rust engine); home servers are often plain
    # http, which the app's own network security config allows. Debug flags stay out.
    if (app.get("debuggable", "false") != "false" or app.get("testOnly", "false") != "false"
            or app.get("usesCleartextTraffic", "false") != "false"):
        raise ValueError("TV Release must not declare Debug, test-only or fixture network settings.")

    seen = set()
    for tag, attrs in elements:
        name = attrs.get("name", "")
        if tag == "instrumentation":
            raise ValueError("TV Release must not declare instrumentation.")
        if tag not in {"activity", "activity-alias", "service", "receiver", "provider"}:
            continue
        qualified = application_id + name if name.startswith(".") else name
        if "." not in qualified:
            qualified = f"{application_id}.{qualified}"
        if not qualified.startswith((PREVIEW_APPLICATION_ID + ".", application_id + ".")) and tag not in {"activity", "activity-alias"}:
            continue  # AndroidX can add its normal protected non-activity components.
        key = (tag, qualified)
        if key in seen or key not in APP_COMPONENTS or attrs.get("exported") != APP_COMPONENTS[key]:
            raise ValueError("Unexpected app-owned component or export flag in the TV Release manifest.")
        seen.add(key)
    if seen != APP_COMPONENTS.keys():
        raise ValueError("Expected a single launcher and private phone, TV and player activities.")


def check_zip(apk: Path, *, signed: bool = False) -> None:
    with apk.open("rb") as source, ZipFile(source) as archive:
        entries = archive.infolist()
        if len(entries) > 4096:
            raise ValueError("Unexpected number of entries in TV Release APK.")
        if "classes.dex" not in archive.namelist():
            raise ValueError("TV Release requires the primary classes.dex entry.")
        if "AndroidManifest.xml" in archive.namelist() and archive.getinfo("AndroidManifest.xml").file_size > MAX_MANIFEST_BYTES:
            raise ValueError("TV Release manifest budget exceeded.")
        # CPython's parsed central directory position; the APK signing footer, if
        # present, directly precedes it. Production signatures are verified separately with apksigner.
        source.seek(max(0, archive.start_dir - len(APK_SIGNING_MAGIC)))
        if not signed and source.read(len(APK_SIGNING_MAGIC)) == APK_SIGNING_MAGIC:
            raise ValueError("Expected an unsigned TV Release APK (APK signing block present).")

        dex_bytes = 0
        for entry in entries:
            name = entry.filename
            if not signed and V1_SIGNATURE.fullmatch(name):
                raise ValueError("Expected an unsigned TV Release APK (v1 signing files present).")
            if PurePosixPath(name).name.casefold() in DEBUG_FILES:
                raise ValueError("TV Release contains a Debug fixture file.")
            if DEX_NAME.fullmatch(name.casefold()):
                if name != name.casefold():
                    raise ValueError("Unexpected DEX entry casing in TV Release.")
                dex_bytes += entry.file_size
                if dex_bytes > MAX_DEX_BYTES:
                    raise ValueError("TV Release DEX budget exceeded.")
                with archive.open(entry) as dex:
                    data = dex.read(entry.file_size + 1)
                if (len(data) != entry.file_size or len(data) < 112
                        or not re.fullmatch(rb"dex\n\d{3}\x00", data[:8])):
                    raise ValueError("Invalid DEX entry in TV Release.")
                if DEBUG_CLASS.search(data) or any(marker in data for marker in DEBUG_DEX):
                    raise ValueError("TV Release DEX contains a Debug class, route or dependency.")
            elif name in ENGINE_LIBRARIES:
                if entry.file_size > MAX_ENGINE_BYTES:
                    raise ValueError("TV Release engine library budget exceeded.")
            elif name in RUST_LIBRARIES:
                if entry.file_size > 8 * MIB:
                    raise ValueError("TV Release Rust library budget exceeded.")
                with archive.open(entry) as library:
                    data = library.read(entry.file_size + 1)
                if len(data) != entry.file_size or any(marker in data for marker in DEBUG_JNI):
                    raise ValueError("TV Release core contains the Debug fixture bridge.")


def check_engine(apk: Path, abis: tuple[str, ...] = TV_RUST_ABIS) -> None:
    """Every Rust ABI also carries the engine (media servers), as an ELF library."""
    with ZipFile(apk) as archive:
        names = set(archive.namelist())
        for name in sorted(f"lib/{abi}/libviora_engine.so" for abi in abis):
            if name not in names:
                raise ValueError(f"Expected the Rust engine at {name}.")
            with archive.open(name) as library:
                if library.read(4) != b"\x7fELF":
                    raise ValueError(f"{name} is not an ELF library.")


def verify_production_signature(apk: Path, tools: Path) -> None:
    """Pin each Android generation's signer and the proof embedded in the APK."""
    new = (SIGNING / "rotation.sha256").read_text(encoding="ascii").removesuffix("\n")
    old = RELEASE_CERTIFICATE
    if not re.fullmatch(r"[0-9a-f]{64}", new) or new == old:
        raise ValueError("Expected a distinct SHA-256 certificate fingerprint in rotation.sha256.")
    signer = ("java", "-jar", tools / "lib/apksigner.jar")

    def verify(stage: str, schemes: list[str], certificates: dict[str, str], *options: str) -> None:
        report = sdk(f"apksigner verify {stage}", *signer, "verify", "--verbose", "--print-certs",
                     *options, apk)
        actual = re.findall(r"^Signer (.+) certificate SHA-256 digest: (\S+)$", report, re.M)
        if ("Verifies" not in report.splitlines()
                or re.findall(r"^Number of signers: (.*)$", report, re.M) != ["1"]
                or re.findall(r"^Verified using (\S+) scheme .*: true$", report, re.M) != schemes
                or sorted(actual) != sorted(certificates.items())
                or re.search(r"^Signer .* certificate DN: .*CN=Android Debug(?:,|$)", report, re.M)):
            raise ValueError(f"Unexpected APK signer, SDK range or signature scheme for {stage}.")

    # Build Tools 36 prints one signer with two SDK ranges for v3.1. Verify
    # the fallback blocks separately so the v2 signer cannot go unchecked.
    verify("API 33 rotation", ["v2", "v3", "v3.1"], {
        "(minSdkVersion=24, maxSdkVersion=32)": old,
        "(minSdkVersion=33, maxSdkVersion=2147483647)": new,
    }, "--Werr")
    # When capped at 27 the SDK warns about v2 referencing the newer v3 block.
    # The full-range check above already treats all warnings as errors.
    verify("API 24-27", ["v2"], {"#1": old}, "--min-sdk-version", "24", "--max-sdk-version", "27")
    verify("API 28-32", ["v3"], {"#1": old}, "--min-sdk-version", "28", "--max-sdk-version", "32", "--Werr")

    def lineage(path: Path) -> str:
        return sdk(f"apksigner lineage {path.name}", *signer, "lineage", "--in", path, "--print-certs")

    proof = lineage(apk)
    chain = re.findall(r"^Signer #(\d+) in lineage certificate SHA-256 digest: (\S+)$", proof, re.M)
    if chain != [("1", old), ("2", new)] or proof != lineage(SIGNING / "viora.lineage"):
        raise ValueError("APK signing history must match the pinned old-to-new certificate lineage.")
    # Android rejects an upgrade with DUPLICATE_PERMISSION when the new app
    # redeclares AndroidX's signature permission without the permission flag.
    previous = proof.partition("Signer #2 in lineage")[0]
    capabilities = re.findall(r"^Has (.+?) capability\s*: (\S+)$", previous, re.M)
    expected = {"installed data": "true", "permission": "true", "rollback": "false",
                "shared UID": "false", "auth": "false"}
    if sorted(capabilities) != sorted(expected.items()):
        raise ValueError("Old signing certificate must retain only installed data and permission capabilities.")


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("apk", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--production", action="store_true",
                      help="require the production ID, release version and API 33 signing key rotation")
    mode.add_argument("--rehearsal", metavar="SHA256", type=str.lower,
                      help="pin a one-off certificate for a non-published upgrade rehearsal")
    parser.add_argument("--build-tools", type=Path, required=True, help="trusted Android SDK build-tools directory")
    parser.add_argument("--abi", choices=TV_RUST_ABIS,
                        help="a per-ABI split: exactly this ABI instead of all three")
    options = parser.parse_args()
    if options.rehearsal is not None and not SHA256.fullmatch(options.rehearsal):
        parser.error("--rehearsal requires a 64-digit SHA-256 certificate fingerprint.")
    signed = options.production or options.rehearsal is not None
    abis = (options.abi,) if options.abi else TV_RUST_ABIS
    apk = options.apk.resolve()
    tools = options.build_tools.resolve()
    try:
        if apk.suffix.casefold() != ".apk" or not apk.is_file() or apk.stat().st_size > MAX_APK_BYTES:
            raise ValueError("Expected a regular .apk file within the TV Release size budget.")
        if errors := check_artifact(apk, "android-tv", "", require_rust=True, tv_abis=abis):
            raise ValueError(errors[0])
        verify_cores(apk, abis)
        check_engine(apk, abis)
        check_zip(apk, signed=signed)
        kind = "Unsigned preview"
        if options.production:
            kind = "Signed production"
            verify_production_signature(apk, tools)
        elif options.rehearsal:
            kind = "Signed rehearsal"
            _, debug_cert = verify_signature(apk, tools, frozenset({options.rehearsal}))
            if debug_cert:
                raise ValueError("Upgrade rehearsals must not use a debug certificate.")
        version, debuggable = inspect_manifest(apk, tools, production=signed)
        if debuggable:
            raise ValueError("TV Release cannot be debuggable.")
        aapt2 = tools / ("aapt2.exe" if os.name == "nt" else "aapt2")
        check_manifest(sdk("aapt2 dump xmltree", aapt2, "dump", "xmltree", apk, "--file", "AndroidManifest.xml"),
                       STABLE_APPLICATION_ID if signed else PREVIEW_APPLICATION_ID)
    except (OSError, BadZipFile, ZipDataError, RuntimeError, ValueError) as error:
        print(f"TV Release guard failed: {error}", file=sys.stderr)
        return 1
    print(f"{kind} native Android Release verified (versionCode {version}; {', '.join(abis)}).")
    print("Static package check only. Installation and upgrade require a separate device test.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

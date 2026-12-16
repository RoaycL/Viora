#!/usr/bin/env python3
"""Check the contents of a built native artifact, without executing or unpacking it."""
from __future__ import annotations

import argparse
from pathlib import Path, PurePosixPath
import re
import sys
from zipfile import BadZipFile, ZipFile

FLUTTER_FILES = frozenset({
    "flutter_windows.dll", "libflutter.so", "kernel_blob.bin",
    "isolate_snapshot_data", "vm_snapshot_data",
})
TV_RUST_ABIS = ("arm64-v8a", "armeabi-v7a", "x86_64")
DEX_NAME = re.compile(r"classes(?:[2-9]|[1-9][0-9]+)?\.dex\Z")


def contains_flutter(name: str) -> bool:
    parts = PurePosixPath(name.replace("\\", "/").casefold()).parts
    return bool(parts and (
        parts[-1] in FLUTTER_FILES or "flutter_assets" in parts
    ))


def check_artifact(path: Path, platform: str, exe_name: str, *, require_rust: bool = False) -> list[str]:
    if not path.exists():
        return ["Artifact does not exist. Build the native target first."]
    if path.is_dir():
        if platform != "windows":
            return ["Expected an APK file, not an unpacked Android directory."]
        entries = [
            (p.relative_to(path).as_posix(), p.stat().st_size)
            for p in path.rglob("*") if p.is_file() and not p.is_symlink()
        ]
    else:
        if platform == "android-tv" and path.suffix.casefold() != ".apk":
            return ["Expected an .apk to check Android TV packaging."]
        if platform == "windows" and path.suffix.casefold() not in {".zip", ".msix"}:
            return ["Expected a Windows app directory, ZIP, or MSIX; an installer EXE must be checked via its app directory."]
        with ZipFile(path) as archive:
            entries = [(entry.filename, entry.file_size) for entry in archive.infolist() if not entry.is_dir()]

    errors = [f"Flutter runtime marker: {name!r}" for name, _ in entries if contains_flutter(name)]
    real_names = [name.replace("\\", "/").casefold() for name, size in entries if size > 0]
    if platform == "android-tv":
        if "androidmanifest.xml" not in real_names or not any(DEX_NAME.fullmatch(name) for name in real_names):
            errors.append("APK must contain a nonempty AndroidManifest.xml and a DEX file.")
    if platform == "windows" and not any(PurePosixPath(name).name == exe_name.casefold() for name in real_names):
        errors.append(f"Windows output must contain a nonempty {exe_name!r}.")
    if platform == "windows" and any(
        PurePosixPath(name.replace("\\", "/").casefold()).name == "viora.exe"
        for name, _ in entries
    ):
        errors.append("Native Windows output must not contain the stable installer's Viora.exe.")
    if require_rust and platform == "android-tv":
        for abi in TV_RUST_ABIS:
            if f"lib/{abi}/libviora_core.so" not in real_names:
                errors.append(f"APK missing nonempty Viora Rust core for {abi}.")
    if require_rust and platform == "windows":
        paths = set(PurePosixPath(name) for name in real_names)
        if not any(p.name == exe_name.casefold() and p.with_name("viora_core.dll") in paths for p in paths):
            errors.append("Windows output missing nonempty viora_core.dll next to the app.")
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("platform", choices=("windows", "android-tv"))
    parser.add_argument("artifact", type=Path)
    parser.add_argument("--windows-exe", default="Viora.Native.Windows.exe", metavar="BASENAME")
    parser.add_argument("--require-rust", action="store_true")
    options = parser.parse_args()
    if PurePosixPath(options.windows_exe).name != options.windows_exe or "\\" in options.windows_exe:
        parser.error("--windows-exe accepts only an executable file name, not a path")
    try:
        errors = check_artifact(options.artifact, options.platform, options.windows_exe, require_rust=options.require_rust)
    except (OSError, BadZipFile) as error:
        print(f"Unable to read artifact ({type(error).__name__}).", file=sys.stderr)
        return 1
    if errors:
        for error in errors:
            print(error, file=sys.stderr)
        return 1
    print("Expected native entry point is present; no known Flutter runtime markers were found.")
    print("This is a packaging check, not proof of runtime or feature parity.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

#!/usr/bin/env python3
"""Check the contents of a built native artifact, without executing or unpacking it."""
from __future__ import annotations

import argparse
from pathlib import Path, PurePosixPath
import re
import stat
import sys
from zipfile import BadZipFile, ZipFile

FLUTTER_FILES = frozenset({
    "flutter_windows.dll", "libflutter.so", "kernel_blob.bin",
    "isolate_snapshot_data", "vm_snapshot_data",
})
VIORA_WINDOWS_EXE = "Viora.Native.Windows.exe"
WINDOWS_XBF = ("App.xbf", "PlayerWindow.xbf")
VIORA_WINDOWS_PRI = "Viora.Native.Windows.pri"
TV_RUST_ABIS = ("arm64-v8a", "armeabi-v7a", "x86_64")
DEX_NAME = re.compile(r"classes(?:[2-9]|[1-9][0-9]+)?\.dex\Z")


def contains_flutter(name: str) -> bool:
    parts = PurePosixPath(name.replace("\\", "/").casefold()).parts
    return bool(parts and (
        parts[-1] in FLUTTER_FILES or "flutter_assets" in parts
    ))


def windows_name_parts(name: str) -> set[str]:
    # Detect loose aliases too; never treat their normalized paths as correct.
    relative = re.sub(r"^[A-Za-z]:", "", name.replace("\\", "/"))
    return {part.partition(":")[0].rstrip(" .").casefold() for part in relative.split("/")}


def check_windows_stage(entries: list[tuple[str, int]], required: tuple[str, ...]) -> list[str]:
    errors = []
    for expected in required:
        aliases = [(name, size) for name, size in entries
                   if expected.casefold() in windows_name_parts(name)]
        if len(aliases) != 1 or aliases[0][0] != expected or aliases[0][1] <= 0:
            errors.append(f"WinUI stage must contain exactly one nonempty root file {expected!r}, with no aliases.")
    return errors


def check_artifact(path: Path, platform: str, exe_name: str, *, require_rust: bool = False,
                   require_winui_xbf: bool = False, tv_abis: tuple[str, ...] = TV_RUST_ABIS) -> list[str]:
    if require_winui_xbf and platform != "windows":
        return ["WinUI XBF checks apply only to Windows artifacts."]
    if not path.exists():
        return ["Artifact does not exist. Build the native target first."]
    is_dir = path.is_dir()
    canonical_stage = is_dir and platform == "windows" and exe_name.casefold() == VIORA_WINDOWS_EXE.casefold()
    strict_winui = canonical_stage or require_winui_xbf
    root_exe = VIORA_WINDOWS_EXE if canonical_stage else exe_name
    required = (root_exe, *WINDOWS_XBF) if strict_winui else ()
    if strict_winui and root_exe.casefold() == VIORA_WINDOWS_EXE.casefold():
        required += (VIORA_WINDOWS_PRI,)
    reserved = {name.casefold() for name in required}
    entries: list[tuple[str, int]] = []
    if is_dir:
        if platform != "windows":
            return ["Expected an APK file, not an unpacked Android directory."]
        if strict_winui and path.is_symlink():
            return ["Expected the actual WinUI stage, not a symbolic link."]
        for p in path.rglob("*"):
            name = p.relative_to(path).as_posix()
            if not p.is_symlink() and p.is_file():
                entries.append((name, p.stat().st_size))
            elif reserved and reserved & windows_name_parts(name):
                entries.append((name, 0))  # Directory/symlink aliases can never satisfy the guard.
    else:
        if platform == "android-tv" and path.suffix.casefold() != ".apk":
            return ["Expected an .apk to check Android TV packaging."]
        if platform == "windows" and path.suffix.casefold() not in {".zip", ".msix"}:
            return ["Expected a Windows app directory, ZIP, or MSIX; an installer EXE must be checked via its app directory."]
        with ZipFile(path) as archive:
            for entry in archive.infolist():
                name = entry.filename
                if reserved and reserved & windows_name_parts(name):
                    unix_type = stat.S_IFMT(entry.external_attr >> 16) if entry.create_system == 3 else 0
                    regular = not entry.is_dir() and unix_type in (0, stat.S_IFREG) and name == entry.orig_filename
                    entries.append((name, entry.file_size if regular else 0))
                elif not entry.is_dir():
                    entries.append((name, entry.file_size))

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
    if strict_winui:
        errors.extend(check_windows_stage(entries, required))
    if require_rust and platform == "android-tv":
        for abi in tv_abis:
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
    parser.add_argument("--windows-exe", default=VIORA_WINDOWS_EXE, metavar="BASENAME")
    parser.add_argument("--require-rust", action="store_true")
    parser.add_argument("--require-winui-xbf", action="store_true",
                        help="Require the canonical unpackaged WinUI layout (including the Viora project PRI), "
                             "also when checking an archive.")
    options = parser.parse_args()
    if PurePosixPath(options.windows_exe).name != options.windows_exe or "\\" in options.windows_exe:
        parser.error("--windows-exe accepts only an executable file name, not a path")
    try:
        errors = check_artifact(options.artifact, options.platform, options.windows_exe,
                                require_rust=options.require_rust, require_winui_xbf=options.require_winui_xbf)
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

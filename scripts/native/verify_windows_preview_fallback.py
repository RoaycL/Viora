#!/usr/bin/env python3
"""Hosted Windows smoke support: prove the last-good stage is never overwritten."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import stat
import sys

from verify_artifact import VIORA_WINDOWS_EXE, VIORA_WINDOWS_PRI, check_artifact

REJECTED_PRI = f"WinUI stage must contain exactly one nonempty root file {VIORA_WINDOWS_PRI!r}, with no aliases."
STATE_FILE = "preview-fallback-state.json"
BASENAME = "missing-project-pri"
MARKER = "candidate-rejected"
MAX_FILES = 8192
MAX_BYTES = 2 * 1024**3


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def stat_owned(path: Path) -> os.stat_result:
    info = path.lstat()
    require(not stat.S_ISLNK(info.st_mode) and
            not bool(getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT),
            "Linked or redirected fixture/stage path.")
    return info


def regular(path: Path) -> bool:
    return stat.S_ISREG(stat_owned(path).st_mode)


def directory(path: Path) -> None:
    require(stat.S_ISDIR(stat_owned(path).st_mode), "Expected an owned directory.")


def absent(path: Path) -> bool:
    try:
        path.lstat()
    except FileNotFoundError:
        return True
    return False


def inventory(path: Path) -> dict[str, str]:
    files: dict[str, str] = {}
    folded: set[str] = set()
    total = 0
    walked = 0

    def walk(current: Path, parents: tuple[str, ...] = ()) -> None:
        nonlocal walked, total
        directory(current)
        with os.scandir(current) as entries:
            for entry in entries:
                walked += 1
                require(walked <= MAX_FILES and len(parents) <= 32, "Stage/file inventory exceeds its item budget.")
                name = entry.name
                require(not any(ord(char) < 32 or char in '\\:*?"<>|' for char in name) and
                        not name.endswith((" ", ".")), "Unsupported fixture/stage name.")
                relative = "/".join((*parents, name))
                key = relative.casefold()
                require(key not in folded, "Duplicate fixture/stage path.")
                folded.add(key)
                child = Path(entry.path)
                info = stat_owned(child)
                if stat.S_ISDIR(info.st_mode):
                    walk(child, (*parents, name))
                    continue
                require(stat.S_ISREG(info.st_mode), "Expected a regular stage/fixture file.")
                require(info.st_size <= MAX_BYTES - total, "Stage/file inventory exceeds its byte budget.")
                total += info.st_size
                digest = hashlib.sha256()
                with child.open("rb") as stream:
                    while chunk := stream.read(1024 * 1024):
                        digest.update(chunk)
                files[relative] = digest.hexdigest()

    walk(path)
    return files


def tree_digest(files: dict[str, str]) -> str:
    # Same ordinal relative-file order and byte encoding as VerifyWindowsStage.cs.
    sha = hashlib.sha256()
    for name in sorted(files, key=lambda value: value.encode("utf-16-be")):
        sha.update(f"{files[name]}\0{name}\n".encode("utf-8"))
    return sha.hexdigest()


def accepted_stage(stage: Path, expected: str) -> dict[str, str]:
    files = inventory(stage)
    require(tree_digest(files) == expected, "Last-good stage no longer matches the independently approved tree SHA-256.")
    require(check_artifact(stage, "windows", VIORA_WINDOWS_EXE, require_rust=True) == [],
            "Approved last-good stage no longer passes the native artifact guard.")
    return files


def stable_paths(local: Path, roaming: Path) -> tuple[Path, Path]:
    return roaming / "Viora", local / "Programs" / "Viora"


def seed_canaries(local: Path, roaming: Path) -> None:
    support, installed = stable_paths(local, roaming)
    require(absent(support) and absent(installed), "Refusing to use a preexisting stable profile or install path.")
    if absent(installed.parent):
        installed.parent.mkdir()
    directory(installed.parent)
    support.mkdir()
    installed.mkdir()
    config = support / "Viora"
    config.mkdir()
    (installed / "data").mkdir()
    with (config / "shared_preferences.json").open("xb") as out:
        out.write(b'{"flutter.update.autoCheck":false,"flutter.preview_fallback_canary":"synthetic"}\n')
    db_path = config / "viora_index.db"
    require(absent(db_path), "The synthetic legacy database already exists.")
    database = sqlite3.connect(db_path)
    try:
        database.execute("CREATE TABLE preview_fallback_canary (value TEXT NOT NULL)")
        database.execute("INSERT INTO preview_fallback_canary VALUES (?)", ("only synthetic runner data",))
        database.commit()
    finally:
        database.close()
    with (installed / "data" / "preview-fallback-canary.txt").open("xb") as out:
        out.write(b"untouched stable install fixture\n")


def stable_inventories(local: Path, roaming: Path) -> list[dict[str, str]]:
    return [inventory(path) for path in stable_paths(local, roaming)]


def prepare(stage: Path, scratch: Path, local: Path, roaming: Path, expected: str) -> None:
    require(absent(scratch / STATE_FILE) and absent(scratch / BASENAME) and absent(scratch / MARKER),
            "The fallback fixture must not already exist.")
    accepted_stage(stage, expected)
    seed_canaries(local, roaming)
    value = {"a_tree": expected, "stable_trees": stable_inventories(local, roaming)}
    with (scratch / STATE_FILE).open("x", encoding="utf-8") as out:
        json.dump(value, out, sort_keys=True)


def assert_unchanged(stage: Path, scratch: Path, local: Path, roaming: Path, expected: str) -> dict[str, str]:
    state = scratch / STATE_FILE
    require(regular(state) and state.stat().st_size < 16 * 1024, "Invalid fallback test state.")
    with state.open(encoding="utf-8") as source:
        original = json.load(source)
    require(original == {"a_tree": expected, "stable_trees": stable_inventories(local, roaming)},
            "Synthetic stable-profile or install canaries changed.")
    return accepted_stage(stage, expected)


def assert_rejected(candidate: Path, files: dict[str, str]) -> None:
    expected = {name: digest for name, digest in files.items() if name != VIORA_WINDOWS_PRI}
    require(VIORA_WINDOWS_PRI in files and inventory(candidate) == expected,
            "Candidate is not an exact sibling copy minus the project PRI.")
    require(check_artifact(candidate, "windows", VIORA_WINDOWS_EXE, require_rust=True) == [REJECTED_PRI],
            "Candidate B did not fail solely because its root project PRI was missing.")


def reject_candidate(stage: Path, scratch: Path, local: Path, roaming: Path, expected: str) -> None:
    files = assert_unchanged(stage, scratch, local, roaming, expected)
    candidate, marker = scratch / BASENAME, scratch / MARKER
    require(absent(marker), "The candidate has already been evaluated.")
    candidate.mkdir()  # Refuse a pre-existing B even if it looks like a fixture.
    for name in files:
        if name != VIORA_WINDOWS_PRI:
            source, target = stage / name, candidate / name
            require(regular(source), "Expected a regular source file in the immutable A stage.")
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
    assert_rejected(candidate, files)
    assert_unchanged(stage, scratch, local, roaming, expected)
    with marker.open("xb") as stream:
        stream.write(b"missing-project-pri\n")
    # This module has no executable-launch or installer interface. B never runs.


def verify_fallback(stage: Path, scratch: Path, local: Path, roaming: Path, expected: str) -> None:
    marker = scratch / MARKER
    require(not absent(marker) and regular(marker) and marker.stat().st_size == 20 and
            marker.read_bytes() == b"missing-project-pri\n",
            "Missing exact B rejection record.")
    assert_rejected(scratch / BASENAME, assert_unchanged(stage, scratch, local, roaming, expected))


def hosted_paths(stage: Path, scratch: Path, local: Path, roaming: Path) -> None:
    required = {"GITHUB_ACTIONS": "true", "RUNNER_ENVIRONMENT": "github-hosted", "RUNNER_OS": "Windows",
                "GITHUB_REPOSITORY": "RoaycL/Viora", "GITHUB_EVENT_NAME": "pull_request",
                "GITHUB_HEAD_REF": "native/windows-android-tv", "GITHUB_JOB": "windows-preview-fallback"}
    require(os.name == "nt" and all(os.environ.get(key) == value for key, value in required.items()),
            "Only the dedicated Windows hosted preview fallback job can invoke this helper.")
    event = Path(os.environ["GITHUB_EVENT_PATH"])
    require(event.is_absolute() and regular(event) and 2 <= event.stat().st_size <= 1024 * 1024,
            "Invalid dedicated fallback event metadata.")
    with event.open(encoding="utf-8") as source:
        payload = json.load(source)
    pull = payload["pull_request"]
    require(payload["number"] == 97 and pull["draft"] is True and
            payload["repository"]["full_name"] == pull["head"]["repo"]["full_name"] == "RoaycL/Viora" and
            pull["head"]["ref"] == "native/windows-android-tv",
            "The fallback helper only accepts the same-repository draft preview PR.")
    temp = Path(os.environ["RUNNER_TEMP"])
    profile = Path(os.environ["USERPROFILE"])
    require(all(path.is_absolute() and re.fullmatch("[A-Z]:", path.drive, re.I) and ".." not in path.parts
                for path in (temp, profile, stage, scratch, local, roaming)),
            "Expected canonical local-drive test paths.")
    require(stage == temp / "viora-native" and scratch.parent == temp and
            re.fullmatch(r"viora-release-ui-[0-9a-f]{32}", scratch.name) is not None and
            local == profile / "AppData" / "Local" and roaming == profile / "AppData" / "Roaming",
            "The stage or known-folder profile escaped the dedicated hosted layout.")
    for path in (stage, scratch, local, roaming):
        for parent in (path, *path.parents):
            directory(parent)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("action", choices=("prepare", "reject", "verify"))
    parser.add_argument("stage", type=Path)
    parser.add_argument("scratch", type=Path)
    parser.add_argument("local", type=Path)
    parser.add_argument("roaming", type=Path)
    parser.add_argument("tree")
    args = parser.parse_args()
    try:
        require(re.fullmatch("[0-9a-f]{64}", args.tree) is not None, "Expected a pinned A tree SHA-256.")
        hosted_paths(args.stage, args.scratch, args.local, args.roaming)
        operation = {"prepare": prepare, "reject": reject_candidate, "verify": verify_fallback}[args.action]
        operation(args.stage, args.scratch, args.local, args.roaming, args.tree)
    except (OSError, KeyError, TypeError, sqlite3.Error, json.JSONDecodeError) as error:
        print(f"Windows preview fallback {args.action} could not finish ({type(error).__name__}).", file=sys.stderr)
        return 1
    except ValueError as error:
        print(f"Windows preview fallback {args.action}: {error}", file=sys.stderr)
        return 1
    # Wire-stage markers are not evidence that the actual A window relaunched.
    print(f"viora_preview_fallback_stage={args.action}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

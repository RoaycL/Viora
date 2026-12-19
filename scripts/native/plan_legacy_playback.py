#!/usr/bin/env python3
"""Preview explicit playback choices from a synthetic viora.config.v1 JSON value."""
from __future__ import annotations

import json
import math
import os
from pathlib import Path
import stat
import sys

MAX_BYTES = 64 * 1024
SUBTITLES = {"auto": 0, "zhHans": 1, "zhHant": 2, "en": 3, "off": 4}


class InvalidPlan(ValueError):
    """Only fixed diagnostics: never include input values, field names or paths."""


def unique_object(pairs):
    record = dict(pairs)
    if len(record) != len(pairs):
        raise InvalidPlan("duplicate_field")
    return record


def finite_number(token):
    value = float(token)
    if not math.isfinite(value):
        raise InvalidPlan("invalid_number")
    return value


def read_snapshot(path: Path) -> bytes:
    before = path.lstat()
    if not stat.S_ISREG(before.st_mode):
        raise InvalidPlan("expected_regular_file")
    if before.st_size > MAX_BYTES:
        raise InvalidPlan("exceeds_64_KiB")

    def open_input(name, flags):
        return os.open(name, flags | getattr(os, "O_NOFOLLOW", 0) | getattr(os, "O_NONBLOCK", 0))

    with open(path, "rb", opener=open_input) as stream:
        if not os.path.samestat(before, os.fstat(stream.fileno())):
            raise InvalidPlan("input_changed")
        data = stream.read(MAX_BYTES + 1)
    after = path.lstat()
    if (not os.path.samestat(before, after) or before.st_mtime_ns != after.st_mtime_ns
            or before.st_size != len(data) or after.st_size != len(data)):
        raise InvalidPlan("input_changed")
    return data


def plan(data: bytes) -> dict:
    if len(data) > MAX_BYTES:
        raise InvalidPlan("exceeds_64_KiB")
    try:
        config = json.loads(data.decode("utf-8"), object_pairs_hook=unique_object,
                            parse_constant=finite_number, parse_float=finite_number)
    except InvalidPlan:
        raise
    except (ValueError, RecursionError):
        raise InvalidPlan("invalid_utf8_json") from None
    if not isinstance(config, dict) or type(config.get("version")) is not int or config["version"] != 1:
        raise InvalidPlan("expected_config_version_1")
    playback = config.get("playback")
    if not isinstance(playback, dict):
        raise InvalidPlan("expected_playback_object")

    # Missing fields must not overwrite a native choice with a Flutter default.
    windows, tv = {}, {}
    if "seekStepSeconds" in playback:
        seconds = playback["seekStepSeconds"]
        if type(seconds) is not int or seconds not in (5, 10, 15, 30):
            raise InvalidPlan("invalid_seek_step")
        windows["seek-step-v1"] = tv["native_seek_step_v1"] = seconds
    if "subtitlePreference" in playback:
        subtitle = playback["subtitlePreference"]
        if not isinstance(subtitle, str) or subtitle not in SUBTITLES:
            raise InvalidPlan("invalid_subtitle")
        windows["subtitle-v1"] = tv["native_subtitle_v1"] = SUBTITLES[subtitle]
    if "bufferMb" in playback:
        buffer = playback["bufferMb"]
        if type(buffer) is not int or buffer not in (64, 256, 512, 1024, 2048):
            raise InvalidPlan("invalid_tv_buffer")
        tv["native_buffer_mib_v1"] = buffer
    if not tv:
        raise InvalidPlan("no_supported_choices")
    return {
        "dryRun": True, "windows": windows, "android-tv": tv,
        "skipped": {"otherConfigFields": len(config) - 2, "otherPlaybackFields": len(playback) - len(tv)},
    }


def main() -> int:
    if len(sys.argv) != 2 or sys.argv[1].startswith("-"):
        print("Usage: plan_legacy_playback.py SYNTHETIC_CONFIG.json", file=sys.stderr)
        return 2
    try:
        result = plan(read_snapshot(Path(sys.argv[1])))
    except InvalidPlan as error:
        print(error, file=sys.stderr)
        return 1
    except (OSError, ValueError):
        print("unreadable_input", file=sys.stderr)
        return 1
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

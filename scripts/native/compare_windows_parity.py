#!/usr/bin/env python3
"""Compare already captured *matched* Viora Windows frames. Never resize or mask."""
import argparse
import hashlib
import io
import json
import re
import sys
from pathlib import Path
from PIL import Image, ImageChops

STABLE = "bff4dbf6e10d79bee4f220e919477af76dce3feb"
SIZES = ((1600, 900), (960, 540))
SCENES = ("home-first", "home-eighth", "detail-top", "detail-scroll",
          "player-controls", "player-panel", "player-hidden")
MAX_BYTES = 16 * 1024 * 1024


def cases():
    for w, h in SIZES:
        for scene in SCENES:
            yield f"{w}x{h}/{scene}.png", (w, h)


def metadata(folder, sha):
    value = json.loads((folder / "capture.json").read_text(encoding="utf-8-sig"))
    if (not isinstance(value, dict) or value.get("commit") != sha or
            value.get("dpi") != 96 or value.get("locale") != "zh-CN" or
            value.get("text_scale_percent") != 100 or value.get("client_only") is not True):
        raise ValueError(f"{folder}: commit, locale, DPI, text scale or client-only metadata mismatch")
    for name in ("fixture_sha256", "scenario_sha256"):
        if not re.fullmatch("[a-f0-9]{64}", str(value.get(name, ""))):
            raise ValueError(f"{folder}: invalid {name}")
    return value["fixture_sha256"], value["scenario_sha256"]


def read_frame(path, size):
    with path.open("rb") as f:
        raw = f.read(MAX_BYTES + 1)
    if len(raw) > MAX_BYTES:
        raise ValueError(f"{path}: PNG exceeds size limit")
    with Image.open(io.BytesIO(raw)) as img:
        if img.format != "PNG" or img.size != size or getattr(img, "n_frames", 1) != 1:
            raise ValueError(f"{path}: expected one {size[0]}x{size[1]} PNG; got {img.format} {img.size}")
        if "A" in img.getbands() and img.getchannel("A").getextrema() != (255, 255):
            raise ValueError(f"{path}: transparent desktop capture")
        if "transparency" in img.info:
            raise ValueError(f"{path}: transparent desktop capture")
        image = img.convert("RGB")
    if all(lo == hi for lo, hi in image.getextrema()):
        raise ValueError(f"{path}: solid-color frame; expected owned two-tone artwork/video or UI")
    return image


def pair(lhs, rhs):
    if lhs.size != rhs.size:
        raise ValueError("unmatched frame dimensions")
    channels = ImageChops.difference(lhs, rhs).split()
    delta = ImageChops.lighter(ImageChops.lighter(channels[0], channels[1]), channels[2])
    # A small broken button can disappear in a whole-screen mean: report the worst grid cell, too.
    w, h = delta.size
    cells = []
    for row in range(3):
        for col in range(4):
            cell = delta.crop((w * col // 4, h * row // 3, w * (col + 1) // 4, h * (row + 1) // 3))
            cells.append((sum(cell.histogram()[17:]) / (cell.width * cell.height), col, row))
    worst, col, row = max(cells)
    hist = delta.histogram()
    return delta, {"pixels_different": sum(hist[1:]), "pixels_over_16": sum(hist[17:]),
                   "worst_cell_col_row": [col, row], "worst_cell_over_16_fraction": round(worst, 5)}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stable_dir", type=Path)
    parser.add_argument("native_dir", type=Path)
    parser.add_argument("native_sha")
    parser.add_argument("--diff-dir", type=Path, help="New directory for 4× amplified difference maps")
    args = parser.parse_args()
    if not re.fullmatch("[a-f0-9]{40}", args.native_sha) or args.native_sha == STABLE:
        raise ValueError("expected the native candidate's full, distinct commit SHA")
    if metadata(args.stable_dir, STABLE) != metadata(args.native_dir, args.native_sha):
        raise ValueError("fixture or scenario identity mismatch; captures cannot be compared")
    seen = [set(), set()]
    reports = {}
    maps = {}
    for name, size in cases():
        images = [read_frame(folder / name, size) for folder in (args.stable_dir, args.native_dir)]
        for side, img in enumerate(images):
            digest = hashlib.sha256(img.tobytes()).digest()
            if (size, digest) in seen[side]:
                raise ValueError(f"{name}: duplicate frozen state on side {side}; states must be distinct")
            seen[side].add((size, digest))
        diff, reports[name] = pair(*images)
        if args.diff_dir:
            maps[name] = diff.point(lambda x: min(x * 4, 255))
    if args.diff_dir:
        args.diff_dir.mkdir(parents=True, exist_ok=False)
        for name, img in maps.items():
            path = args.diff_dir / name
            path.parent.mkdir(exist_ok=True)
            img.save(path)
    changed = any(r["pixels_different"] for r in reports.values())
    print(json.dumps({"stable": STABLE, "native": args.native_sha, "frames": reports,
                      "result": "pixel differences: review required" if changed else
                      "capture set pixel-identical; interaction and provenance review still required"}, indent=2))
    return 1 if changed else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (OSError, ValueError, Image.DecompressionBombError) as error:
        print(f"Invalid parity evidence: {error}", file=sys.stderr)
        sys.exit(2)

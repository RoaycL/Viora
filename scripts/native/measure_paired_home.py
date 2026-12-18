"""Measure exact owned synthetic Home evidence without resizing or embedding PNGs."""
import hashlib
import re
import struct
import sys
import zlib
from pathlib import Path


def read_png(path, width, height):
    data = path.read_bytes()
    if data[:8] != b"\x89PNG\r\n\x1a\n" or len(data) > 8_000_000:
        raise ValueError(f"Not the expected bounded PNG: {path.name}")
    off = 8
    compressed = bytearray()
    channels = None
    while off + 12 <= len(data):
        size, kind = struct.unpack_from(">I4s", data, off)
        body = data[off + 8 : off + 8 + size]
        if len(body) != size or zlib.crc32(kind + body) != struct.unpack_from(">I", data, off + 8 + size)[0]:
            raise ValueError("Corrupt PNG chunk")
        off += size + 12
        if kind == b"IHDR":
            w, h, depth, color, comp, filt, interlace = struct.unpack(">IIBBBBB", body)
            if (w, h, depth, comp, filt, interlace) != (width, height, 8, 0, 0, 0) or color not in (2, 6):
                raise ValueError("Unexpected PNG format or actual viewport dimensions")
            channels = 3 if color == 2 else 4
        elif kind == b"IDAT":
            compressed.extend(body)
        elif kind == b"IEND":
            break
    if channels is None:
        raise ValueError("Missing PNG channel declaration")
    stride = channels * width
    decoder = zlib.decompressobj()
    raw = decoder.decompress(compressed, (stride + 1) * height + 1)
    if len(raw) != (stride + 1) * height or not decoder.eof:
        raise ValueError("PNG does not hold exactly the expected pixels")
    prior = bytearray(stride)
    yield hashlib.sha256(data).hexdigest()
    for y in range(height):
        off = y * (stride + 1)
        mode = raw[off]
        row = bytearray(raw[off + 1 : off + 1 + stride])
        if mode not in (0, 1, 2, 3, 4):
            raise ValueError("Unexpected PNG row filter")
        if mode != 0:
            for i, value in enumerate(row):
                l = row[i - channels] if i >= channels else 0
                u = prior[i]
                d = prior[i - channels] if i >= channels else 0
                if mode == 1:
                    correction = l
                elif mode == 2:
                    correction = u
                elif mode == 3:
                    correction = (l + u) // 2
                else:
                    p = l + u - d
                    dl, du, dd = abs(p - l), abs(p - u), abs(p - d)
                    correction = l if dl <= min(du, dd) else u if du <= dd else d
                row[i] = (value + correction) & 255
        if channels == 4:
            if any(alpha != 255 for alpha in row[3::4]):
                raise ValueError("Transparent pixels in a screen capture")
            yield bytearray(component for i, component in enumerate(row) if i % 4 != 3)
        else:
            yield row
        prior = row


def measure(rows, width, height):
    zones = {"left-content": (0.072, 0.50), "right-content": (0.50, 0.95)}
    min_run = max(5, width // 180)
    for name, (left, right) in zones.items():
        active = None
        bands = []
        for y, row in enumerate(rows):
            if y < height * 0.07 or y > height * 0.985:
                continue
            samples = [
                x for x in range(int(width * left), int(width * right))
                if min(row[3*x:3*x+3]) >= 202 and max(row[3*x:3*x+3]) - min(row[3*x:3*x+3]) <= 38
            ]
            if len(samples) < min_run:
                if active and active[1] - active[0] >= 2:
                    bands.append(active)
                active = None
                continue
            if active is None:
                active = [y, y, min(samples), max(samples), len(samples)]
            else:
                active = [active[0], y, min(active[2], min(samples)), max(active[3], max(samples)), active[4]+len(samples)]
        if active and active[1] - active[0] >= 2:
            bands.append(active)
        print(f"INK_BANDS {name} [y0,y1,x0,x1,px]: {bands[:20]}")

    # Locate long horizontal white focus strokes in the region where both
    # renderers place the third recent-media card. Print raw candidates rather
    # than inferring row labels from color.
    s = max(0.6, width / 2240)
    proposed_left, proposed_right = int(664*s), int(884*s)
    x_start, x_end = proposed_left - 42, proposed_right + 42
    close = int(125*s)
    strokes = []
    for y, row in enumerate(rows):
        streak_start = None
        for x in range(x_start, x_end + 1):
            rgb = row[x*3:x*3+3]
            bright = min(rgb) >= 180 and max(rgb)-min(rgb) <= 36 and x != x_end
            if bright:
                if streak_start is None:
                    streak_start = x
            elif streak_start is not None:
                if (x - streak_start >= close and abs(streak_start-proposed_left) <= 38
                    and abs(x-proposed_right) <= 38):
                    strokes.append([y, streak_start, x-1])
                streak_start = None
    print(f"THIRD_CARD_HORIZONTAL_STROKES [y,x0,x1] (native state verified): {strokes[:45]}")

    for y_pct in (8, 15, 25, 40, 55, 72, 90):
        y = height * y_pct // 100
        colors = [tuple(rows[y][x*3:x*3+3]) for x in [width * p // 100 for p in (8, 25, 50, 65, 80, 92)]]
        print(f"RGB y={y} x8/25/50/65/80/92%: {colors}")

    # A fixed map of bright-text coverage, not a saved or stretched image.
    for gy in range(24):
        y0, y1 = gy*height//24, (gy+1)*height//24
        band = []
        for gx in range(40):
            x0, x1 = gx*width//40, (gx+1)*width//40
            points = sum(min(rows[y][x*3:x*3+3]) >= 202 for y in range(y0,y1) for x in range(x0,x1))
            frac = points / ((x1-x0)*(y1-y0))
            band.append("#" if frac >= .20 else "+" if frac >= .065 else "." if frac >= .014 else " ")
        print(f"INK_MAP {y0:04} |{''.join(band)}|")


def differences(old, new, width, height):
    for y_part in range(4):
        out = []
        for x_part in range(4):
            y0, y1 = y_part*height//4, (y_part+1)*height//4
            x0, x1 = x_part*width//4*3, (x_part+1)*width//4*3
            changed = 0
            for y in range(y0,y1):
                a, b = old[y], new[y]
                for i in range(x0,x1,3):
                    if max(abs(a[i]-b[i]),abs(a[i+1]-b[i+1]),abs(a[i+2]-b[i+2])) > 24:
                        changed += 1
            out.append(round(100*changed / ((y1-y0)*((x1-x0)//3)), 1))
        print(f"DIFFERENCE_GT24 quartile-y={y_part}: {out}")


def at(rows, width, height, x_percent, y_percent):
    y = y_percent*height//100
    x = x_percent*width//100
    return tuple(rows[y][x*3:x*3+3])


def compare_backdrop(a,b,width,height, label):
    points = []
    for yp in (12,16,20,25,30,35):
        for xp in (65,72,80,86,92):
            start, end = at(a,width,height,xp,yp), at(b,width,height,xp,yp)
            points.append([end[i]-start[i] for i in range(3)])
    if len(points) != 30:
        raise AssertionError("The upper-right static backdrop comparison was incomplete.")
    midpoint = [round(sum(p[i] for p in points)/len(points), 2) for i in range(3)]
    largest = [max(abs(p[i]) for p in points) for i in range(3)]
    print(f"STATIC_ROI {label} mean signed RGB delta={midpoint}, channel-max abs={largest}, thirty points")
    for xp,yp in ((65,15),(80,15),(92,15),(80,35),(80,55),(80,90)):
        a_rgb, b_rgb = at(a,width,height,xp,yp), at(b,width,height,xp,yp)
        print(f"ANCHOR_PAIR {label} x={xp*width//100} y={yp*height//100}: {a_rgb} -> {b_rgb}")


def main():
    directory = Path(sys.argv[1])
    log = Path(sys.argv[2]).read_text(encoding="utf-8-sig")
    allowed = {'flutter-untouched-top','flutter-selected-zero','winui-selected-zero'}
    original = re.search(r"VIORA_MATCHED_ANCHOR: legacy real focused row original raw offset=([0-9]+\.[0-9]{3}); forced viewport offset=0",log)
    current = re.search(r"VIORA_MATCHED_ANCHOR: native real focused row original DIP offset=([0-9]+\.[0-9]{3}); capture viewport offset=0",log)
    # The later pointer-only failure means the prior post-capture CurrentZero
    # assertion was passed. Never treat a different early timeout as comparable.
    later = "Synthetic HTTPS window failed: last pointer coordinate routed before keyboard takeover"
    actual = re.findall(r"VIORA_SELECTED_HOME_CLIENT: ([-a-z]+) (1600x900|960x540), 96 DPI, third card and owned backdrop",log)
    if not original or not current or later not in log or len(actual)!=6 or set(actual) != {
            (phase,viewport) for phase in allowed for viewport in ('1600x900','960x540')}:
        raise ValueError("Missing exact focus, viewport and anchor attestations in the pinned capture job.")
    print(f"NATURAL_OFFSETS legacy design units={original.group(1)} native DIP={current.group(1)}; compared anchors all zero")
    for width,height in [(1600,900),(960,540)]:
        batches = []
        for phase in ('flutter-untouched-top','flutter-selected-zero','winui-selected-zero'):
            name = f"{phase}-home-populated-{width}x{height}.png"
            pp = read_png(directory / name,width,height)
            digest = next(pp)
            print(f"ACTUAL_VIEWPORT {phase} {width}x{height} SHA256={digest}")
            rows = list(pp)
            batches.append(rows)
            measure(rows,width,height)
        control,old,new=batches
        compare_backdrop(control,old,width,height,"legacy untouched-to-selected-zero")
        compare_backdrop(old,new,width,height,"true selected equal zero")
        print(f"ZERO_MATCH_PIXEL_DIFFERENCE {width}x{height}, threshold=max-channel-delta>24")
        differences(old,new,width,height)


if __name__ == '__main__':
    main()

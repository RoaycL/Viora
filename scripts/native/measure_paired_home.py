"""Measure exact owned synthetic Home evidence without resizing or embedding PNGs."""
import hashlib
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


def main():
    old_dir, new_dir = [Path(s) for s in sys.argv[1:]]
    for width, height in [(1600,900), (960,540)]:
        batches = []
        for renderer, folder in [('flutter',old_dir),('winui',new_dir)]:
            image = folder / f"{renderer}-home-populated-{width}x{height}.png"
            result = read_png(image, width, height)
            digest = next(result)
            print(f"ACTUAL_VIEWPORT {renderer} {width}x{height} SHA256={digest}")
            rows = list(result)
            batches.append(rows)
            measure(rows, width, height)
        print(f"PIXEL_DIFFERENCE {width}x{height}, threshold=max-channel-delta>24")
        differences(*batches, width, height)


if __name__ == '__main__':
    main()

import hashlib
import json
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



def brightest_band(rows, width, xrange, yrange, minimum_height):
    """Aggregate neutral bright glyph pixels, not an OCR claim."""
    groups = []
    current = None
    for y in range(*yrange):
        row = rows[y]
        points = [x for x in range(*xrange) if min(row[x*3:x*3+3]) >= 202
                  and max(row[x*3:x*3+3]) - min(row[x*3:x*3+3]) <= 38]
        if len(points) < 4:
            continue
        if current is None or y - current[3] > 2:
            current = [min(points), y, max(points), y, len(points)]
            groups.append(current)
        else:
            current[0] = min(current[0], min(points))
            current[2] = max(current[2], max(points))
            current[3] = y
            current[4] += len(points)
    eligible = [g for g in groups if g[3] - g[1] + 1 >= minimum_height]
    if not eligible:
        raise ValueError(f"No eligible glyph band in {xrange}×{yrange}")
    return max(eligible, key=lambda group: group[4])




def inspect_font(source, packed):
    data = source.read_bytes()
    if data != packed.read_bytes():
        raise ValueError("Package did not use the exact tracked MiSans-700 bytes.")
    if data[:4] not in (b"\0\1\0\0", b"OTTO"):
        raise ValueError("Unexpected sfnt type")
    n = struct.unpack_from(">H", data, 4)[0]
    table = {}
    for i in range(n):
        tag, _, start, length = struct.unpack_from(">4sIII", data, 12 + 16 * i)
        if length == 0 or start + length > len(data):
            raise ValueError("Invalid sfnt table")
        table[tag] = (start, length)
    os2, _ = table[b"OS/2"]
    weight = struct.unpack_from(">H", data, os2 + 4)[0]
    hhea, _ = table[b"hhea"]
    ascent, descent, gap = struct.unpack_from(">hhh", data, hhea + 4)
    print(f"HERO_WEIGHT_TTF sha256={hashlib.sha256(data).hexdigest()} OS2_Weight={weight} variable={b'fvar' in table} hhea={ascent,descent,gap}", flush=True)
    assert weight == 700 and b'fvar' not in table


def all_ink(rows, xr, yr, threshold):
    return [(x,y) for y in range(*yr) for x in range(*xr)
        if min(rows[y][x*3:x*3+3]) >= threshold and
           max(rows[y][x*3:x*3+3])-min(rows[y][x*3:x*3+3]) <= 38]


def main():
    oldroot, boldroot, blackroot, source, packed = map(Path, sys.argv[1:])
    inspect_font(source, packed)
    manifest = {row["file"]: row for row in json.loads((oldroot/"legacy-noplay-capture.json").read_text(encoding="ascii"))["images"]}
    family = "ms-appx:///Assets/Fonts/MiSans-700.ttf#MiSans"
    changes = []
    for w,h in [(960,540),(1600,900)]:
        wh = f"{w}x{h}"
        old_name = f"flutter-noplay-selected-zero-home-populated-{wh}.png"
        d = read_png(oldroot/old_name,w,h)
        assert next(d) == manifest[old_name]["file_sha256"]
        assert manifest[old_name]["selected"] == "film-tv" and manifest[old_name]["vertical_anchor_dip"] == 0
        old = tuple(d)
        s=max(.6,w/2240)
        for tag in ["short","exact8","long","extreme"]:
            name=f"{tag}-{wh}"
            readings = [json.loads((root/(name+'.json')).read_text(encoding='utf-8-sig')) for root in [boldroot,blackroot]]
            for p,weight in zip(readings,[700,900]):
                assert p['weightRequest']==weight and p["familyRequest"]==family
                assert p["selected"]==2 and abs(p["offset"])<.3 and p['width']==w and p['height']==h
            a,b=readings
            assert a['title']==b['title'] and a['font']==b['font'] and a['lineHeight']==b['lineHeight']
            assert all(abs(x-y)<=.1 for x,y in zip(a['cta'],b['cta']))
            rows = [tuple(list(read_png(root/(name+'.png'),w,h))[1:]) for root in [boldroot,blackroot]]
            samples = [(int(x*w/100),int(y*h/100)) for x in [65,72,80,86,92] for y in [12,16,20,25,30,35]]
            assert all(rows[0][y][3*x:3*x+3]==rows[1][y][3*x:3*x+3] for x,y in samples), "A/B outside backdrop differs"
            boxes=[p['glyph'] for p in readings]
            xr=(max(0,min(int(x[0]) for x in boxes)-1),min(w,max(int(x[2]) for x in boxes)+2))
            yr=(max(0,min(int(x[1]) for x in boxes)-1),min(h,max(int(x[3]) for x in boxes)+2))
            if tag=='short':
                xr=(int(168*s),int(390*s))
                yr=(int(.23*h),int((.56 if w==1600 else .53)*h))
                oldband=brightest_band(old,w,xr,yr,27)
                overlap=sum(rows[0][y][i:i+3]==old[y][i:i+3] for x,y in samples for i in [3*x])
                print(f"HERO_WEIGHT_REFERENCE {wh} oldInk={oldband} artEqualSamples={overlap}/30", flush=True)
            current=[brightest_band(image,w,xr,yr,12) for image in rows]
            threshold_counts=[[len(all_ink(im,xr,yr,t)) for t in [180,202,224]] for im in rows]
            changed=sum(rows[0][y][x*3:x*3+3]!=rows[1][y][x*3:x*3+3] for y in range(*yr) for x in range(*xr))
            changes.append(changed)
            offsets = [p["nativeBaselineOffset"] for p in readings]
            print(f"HERO_WEIGHT_AB {wh} {tag} bands700_900={current} ink180_202_224={threshold_counts} "
                  f"textBox700_900={boxes} actualLineHeight={a['lineHeight']} baselineOffsetDIP={offsets} "
                  f"headlineROIChanged={changed} cta={a['cta']}", flush=True)
    print(f"HERO_WEIGHT_EVIDENCE=completed allROIPixelsEqual={not any(changes)}", flush=True)


if __name__=="__main__":
    main()

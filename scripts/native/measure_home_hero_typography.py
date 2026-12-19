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



def main():
    reference, measured = map(Path, sys.argv[1:])
    manifest = {row["file"]: row for row in json.loads((reference/"legacy-noplay-capture.json").read_text(encoding="ascii"))["images"]}
    for w,h in [(960,540),(1600,900)]:
        wh = f"{w}x{h}"
        src = f"flutter-noplay-selected-zero-home-populated-{wh}.png"
        decoded = read_png(reference/src,w,h)
        digest = next(decoded)
        assert digest == manifest[src]["file_sha256"]
        assert manifest[src]["selected"] == "film-tv" and manifest[src]["vertical_anchor_dip"] == 0
        scales = max(.6,w/2240)
        xr=(int(168*scales),int(390*scales))
        yr=(int(.23*h),int((.56 if w==1600 else .53)*h))
        old = brightest_band(list(decoded),w,xr,yr,27)
        for tag in ["short","exact8","long","extreme"]:
            f = measured/f"{tag}-{wh}.png"
            proof = json.loads((measured/(f.stem+".json")).read_text(encoding="utf-8-sig"))
            assert proof["selected"] == 2 and abs(proof["offset"]) < .3
            rows = list(read_png(f,w,h))[1:]
            if tag=="short":
                curr = brightest_band(rows,w,xr,yr,27)
                print(f"HOME_HERO_NATIVE_VS_LEGACY {wh} old={old} new={curr} delta={[a-b for a,b in zip(curr,old)]} cta={proof['cta']}",flush=True)
                # Text rasterization is platform-specific; enforce the old no-Play pose and nominal bounds,
                # not exact antialiasing. Every edge must be near the old actual short title.
                assert all(abs(a-b) <= 9 for a,b in zip(curr[:4],old[:4])), "Legacy title ink bounds differ"
                assert curr[4] > old[4]*.65, "Title remains substantially thinner than legacy"
            else:
                bx=proof["box"]; cta=proof["cta"]
                assert bx[2]-bx[0] <= 760*scales+1 and bx[3] < cta[1]
                gx=proof["glyph"]
                xlim=(max(0,int(gx[0])),min(w,int(gx[2])+1))
                ylim=(max(0,int(gx[1])),min(h,int(gx[3])+1))
                band = brightest_band(rows,w,xlim,ylim,12)
                assert all(xlim[0]<=x<xlim[1] for x in (band[0],band[2]))
                assert band[3] < cta[1]
                print(f"HOME_HERO_BOUNDED {wh} {tag} glyph={band} slot={bx} cta={cta}",flush=True)
                if tag in ("long","extreme"):
                    line=proof["font"]
                    assert abs(gx[3]-gx[1]-2*line)<.1, "Layout lost its second line"
                    split=int(gx[1]+line)
                    first=brightest_band(rows,w,xlim,(max(0,int(gx[1])-4),split-1),16)
                    second=brightest_band(rows,w,xlim,(split+1,min(h,int(gx[3])+1)),16)
                    assert first[3]+2<second[1] and first[4]>500 and second[4]>300, "Both distinct painted rows required"
                    print(f"HOME_HERO_TWO_INK_ROWS {wh} {tag} first={first} second={second}",flush=True)
    print("HOME_HERO_TYPE_PIXEL_PROOF=passed")

if __name__=="__main__":
    main()

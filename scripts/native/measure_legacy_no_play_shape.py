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


def selected_stroke(rows, width):
    scale = max(.6, width/2240)
    preferred_left, preferred_right = round(664*scale), round(884*scale)
    xlo, xhi = preferred_left - 42, preferred_right + 42
    for y, row in enumerate(rows):
        start = None
        for x in range(xlo, xhi+1):
            rgb = row[x*3:x*3+3]
            bright = x != xhi and min(rgb) >= 180 and max(rgb)-min(rgb) <= 36
            if bright:
                if start is None:
                    start = x
            elif start is not None:
                if (x-start >= int(125*scale) and abs(start-preferred_left) <= 38
                    and abs(x-preferred_right) <= 38):
                    return [start, y, x-1]
                start = None
    raise ValueError("Missing continuous outline of the exact selected third card")


def color_delta(before, after, width, height):
    probes = []
    for xp in (65, 72, 80, 86, 92):
        for yp in (12, 16, 20, 25, 30, 35):
            y = yp*height//100
            x = xp*width//100
            probes.append([after[y][x*3+i]-before[y][x*3+i] for i in range(3)])
    return len(probes), [max(abs(p[i]) for p in probes) for i in range(3)]


def main():
    reference, nop = map(Path, sys.argv[1:])
    data = json.loads((nop/'legacy-noplay-capture.json').read_text(encoding='ascii'))
    asset = "79b5baec0c3ee6ffb3697280c50a14c7bca455fb983b5ad315b1228e3e7ec06f"
    if (data['scenario'], data['legacy_source'], data['expected_artwork_sha256']) != (
        'legacy-component-no-play-shape-only', 'bff4dbf6e10d79bee4f220e919477af76dce3feb', asset
    ):
        raise ValueError('Unexpected no-Play evidence provenance.')
    manifest = {row['file']: row for row in data['images']}
    if len(manifest) != 4:
        raise ValueError('Expected no-Play untouched and selected controls at each size.')
    for width,height in [(1600,900), (960,540)]:
        scale = max(.6, width/2240)
        nominal_title_y_shift = 80*scale
        images = {}
        for phase, folder in [('flutter-selected-zero', reference), ('winui-selected-zero', reference),
                              ('flutter-noplay-selected-zero', nop), ('flutter-noplay-untouched-top', nop)]:
            filename = f'{phase}-home-populated-{width}x{height}.png'
            stream = read_png(folder/filename, width, height)
            digest = next(stream)
            known = {
                ('flutter-selected-zero', 1600): '39f90a720fa1e280e0c20cb50d2c9791f80d0cf4322fde0cb52e99333c33f24e',
                ('flutter-selected-zero', 960): '853a616bada81153210c52a225b21e5dba68de1bda3a89dba4b0244864bd48db',
                ('winui-selected-zero', 1600): 'ac8d5b26f9ff8344b3591e619b4760b333cb4b49ff3fdb0d7cf13e06986b652e',
                ('winui-selected-zero', 960): '1b108436ab4aec9aa500387a5cb90202a1e17db5e684f98f77b5f0ba1fc33e64',
            }
            if folder == reference and digest != known[(phase,width)]:
                raise ValueError('The frozen reviewed source PNG digest changed.')
            if folder == nop:
                row = manifest[filename]
                if (row['width'],row['height'],row['dpi'],row['full_client'],row['vertical_anchor_dip'],
                    row['selected'],row['backdrop_sha256'],row['file_sha256']) != (
                    width,height,96,True,0,'film-tv',asset,digest):
                    raise ValueError('The declared no-Play viewport/art or exact PNG bytes changed.')
            print(f'EXACT_COMPONENT_VIEWPORT {phase} {width}x{height} SHA256={digest}')
            images[phase] = list(stream)

        results = {}
        for key,rows in images.items():
            title = brightest_band(rows,width,(int(168*scale),int(390*scale)),
                                    (int(.23*height), int((.56 if width==1600 else .53)*height)), 27)
            outline = heading = None
            if not key.endswith('untouched-top'):
                outline = selected_stroke(rows,width)
                heading = brightest_band(rows,width,(int(168*scale),int(326*scale)),
                    (outline[1] - int(92*scale), outline[1] - int(17*scale)), 6)
            results[key] = [title,heading,outline]
            print(f'HOSTED_GEOMETRY {width}x{height} {key} title[x0,y0,x1,y1,ink]={title}; '
                  f'shelf_heading[x0,y0,x1,y1,ink]={heading}; selected_outline[x0,y,x1]={outline}')
        pt,ph,po = results['flutter-selected-zero']
        nt,nh,no = results['flutter-noplay-selected-zero']
        wt,wh,wo = results['winui-selected-zero']
        print(f'SHAPE_COMPONENT_ONLY {width}x{height}: old noPlay minus Play title_y={nt[1]-pt[1]}, '
              f'expected={nominal_title_y_shift:.2f}, title_bbox_same_size='
              f'{(nt[2]-nt[0], nt[3]-nt[1])==(pt[2]-pt[0], pt[3]-pt[1])}; '
              f'shelf_heading_y={nh[1]-ph[1]}, selected_outline_y={no[1]-po[1]}; '
              f'prior native minus old noPlay title_y={wt[1]-nt[1]}, shelf_heading_y={wh[1]-nh[1]}, '
              f'outline_y={wo[1]-no[1]}')
        for start,end in [('flutter-selected-zero','flutter-noplay-selected-zero'),
                          ('flutter-noplay-untouched-top','flutter-noplay-selected-zero')]:
            count, peaks = color_delta(images[start],images[end],width,height)
            print(f'SHAPE_BACKGROUND {width}x{height} {start} -> {end}: {count} points, peak abs RGB delta={peaks}')
    print('No-Play legacy fixture is renderer geometry only. Does not verify a product route, playback, or WinUI behavior.')


if __name__ == '__main__':
    main()

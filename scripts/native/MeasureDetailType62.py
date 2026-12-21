"""Measure typography in the isolated 96-DPI owned fixtures; no production acceptance."""
from __future__ import annotations
import hashlib
import json
import pathlib
import struct
import sys
import zlib

SIG = bytes.fromhex("89504e470d0a1a0a")
WANT = {(960, 540), (1600, 900)}

def paeth(a,b,c):
    p = a + b - c
    aa, bb, cc = abs(p-a), abs(p-b), abs(p-c)
    return a if aa <= bb and aa <= cc else b if bb <= cc else c

def decode(blob):
    assert blob[:8] == SIG and len(blob) < 1_000_000
    i = 8
    compressed=[]
    while i < len(blob):
        n, tag = struct.unpack_from(">I4s",blob,i)
        part = blob[i+8:i+8+n]
        if tag == b"IHDR":
            w,h,depth,color,codec,fil,interlace = struct.unpack(">IIBBBBB",part)
            assert (w,h) in WANT and depth == 8 and color in (2,6) and (codec,fil,interlace) == (0,0,0)
        if tag == b"IDAT": compressed.append(part)
        i += 12+n
    channels = 4 if color == 6 else 3
    stride=w*channels
    raw=zlib.decompress(b"".join(compressed))
    assert len(raw)==(stride+1)*h
    rows=[]; prior=bytearray(stride)
    for y in range(h):
        i=y*(stride+1)
        f=raw[i]
        row=bytearray(raw[i+1:i+1+stride])
        assert f in range(5)
        if f:
            for x,q in enumerate(row):
                a=row[x-channels] if x>=channels else 0
                b=prior[x]
                c=prior[x-channels] if x>=channels else 0
                pred=a if f==1 else b if f==2 else (a+b)//2 if f==3 else paeth(a,b,c)
                row[x]=(q+pred)&255
        rows.append(bytes(row))
        prior=row
    return w,h,channels,rows


def title_ink(frame, geometry):
    w,h,ch,rows = frame
    title, action = geometry["title"], geometry["action"]
    # The mask bounded by this exact title's measured box and by the action
    # top is deliberately separate from focus chrome. Permit leading overhang.
    left = max(0, round(title["x"])-3)
    right = min(w, round(title["x"] + title["width"])+4)
    top = max(0, round(title["y"])-16)
    bottom = min(h, round(action["y"])-4, round(title["y"]+title["height"])+12)
    hits = []
    for y in range(top,bottom):
        xs=[]
        for x in range(left,right):
            rgb=rows[y][x*ch:x*ch+3]
            if min(rgb)>=184 and max(rgb)-min(rgb)<=35:
                xs.append(x)
        if len(xs)>=3:
            hits.append((y,min(xs),max(xs),len(xs)))
    assert len(hits)>=12 and sum(row[3] for row in hits)>100, (title, geometry)
    def bounds(rows):
        return dict(y0=rows[0][0], y1=rows[-1][0],
                    x0=min(r[1] for r in rows), x1=max(r[2] for r in rows),
                    count=sum(r[3] for r in rows))
    chunks = [[hits[0]]]
    for row in hits[1:]:
        if row[0] - chunks[-1][-1][0] > 2:
            chunks.append([])
        chunks[-1].append(row)
    return bounds(hits), [bounds(c) for c in chunks if len(c)>=8]

root = pathlib.Path(sys.argv[1])
doc = json.loads((root / 'detail-shape-capture.json').read_text(encoding='utf8'))
assert doc['real_media_or_accounts'] is False and doc['production_route'] is False
pins = dict(flutter='bff4dbf6e10d79bee4f220e919477af76dce3feb',
            winui='093b96afa1985cc4ee95fb125e117ae713334e88', winui900='093b96afa1985cc4ee95fb125e117ae713334e88')
assert len(doc['fonts']) == 3 and len({font['sha256'] for font in doc['fonts']}) == 1
print('DETAIL_TYPE_EMBEDDED_FONT', json.dumps(doc['fonts']), flush=True)
expected = {"short":"夜航", "long":"夜航北方海岸档案特别篇终章归来的星光"}
evidence = {}
for row in doc['captures']:
    w,h = row['width'],row['height']
    role, fixture, geo = row['renderer'], row['fixture'], row['geometry']
    assert (w,h) in WANT and (role, fixture, w) not in evidence
    assert row['source_sha'] == pins[role]
    assert row['dpi'] == 96 and row['full_client'] and row['action_focused_before_after']
    assert row['file'] == f'{role}-{fixture}-detail-shape-{w}x{h}.png'
    assert geo['text'] == expected[fixture]
    assert row['backdrop_sha256'] == doc['jpeg_sha256']
    blob = (root / row['file']).read_bytes()
    assert hashlib.sha256(blob).hexdigest() == row['file_sha256']
    frame = decode(blob)
    assert frame[:2] == (w,h)
    ink,bands = title_ink(frame, geo)
    evidence[(role,fixture,w)] = (geo,ink,bands)
    print('DETAIL_TYPE_SAMPLE', json.dumps(dict(source=pins[role], renderer=role, fixture=fixture,
          viewport=[w,h], geometry=geo, ink=ink, opticalBands=bands)),flush=True)
assert len(evidence) == 12
for fixture in expected:
    for w, h in sorted(WANT):
        f,fi,fb = evidence[('flutter', fixture, w)]
        n,ni,nb = evidence[('winui', fixture, w)]
        delta = n['firstBaseline']-f['firstBaseline'] if n['firstBaseline'] is not None and f['firstBaseline'] is not None else None
        print('DETAIL_TYPE_COMPARISON', json.dumps(dict(fixture=fixture, width=w, height=h,
              titleBoxTopDifference=n['title']['y']-f['title']['y'],
              slotHeightDifference=n['action']['height'] - f['action']['height'],
              titleInkTopDifference=ni['y0']-fi['y0'],
              titleInkTopVersusOwnBoxDifference=((ni['y0']-n['title']['y'])-(fi['y0']-f['title']['y'])),
              firstBaselineDifference=delta, firstBaselineWeighting='native offset or unavailable; excludes glyph-ink effects',
              inkBands=[len(fb),len(nb)], flutterValidatedPainterLineCount=len(f['lineMetrics'])),
              ensure_ascii=True), flush=True)
for key in expected:
    for w,h in sorted(WANT):
        a,ai,ab = evidence['winui',key,w]
        z,zi,zb = evidence['winui900',key,w]
        f,fi,fb = evidence['flutter',key,w]
        assert a['requestedWeight']==700 and z['requestedWeight']==900
        assert a['requestedFamily']==z['requestedFamily']
        def stats(g,i,b):
            return dict(baseline=g['firstBaseline'],topy=g['title']['y'],ink_y=i['y0'],ink_count=i['count'],
                        ink_width=i['x1']-i['x0']+1,lines=len(b),action=g['action'],
                        bottom=g.get('bottom'),extent=g.get('extent'),offset=g.get('offset'))
        print('DETAIL_700_900',json.dumps(dict(fixture=key,width=w,native700=stats(a,ai,ab),
              native900=stats(z,zi,zb),legacy=stats(f,fi,fb))),flush=True)
print('DETAIL_TYPE_OWNED_FRAMES=12 (evidence only; not product acceptance)',flush=True)

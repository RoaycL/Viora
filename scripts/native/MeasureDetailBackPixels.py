"""Inspect exact owned Windows detail-shape bytes, never the user's screen."""
from __future__ import annotations
import base64
import hashlib
import json
import pathlib
import statistics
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

def probe(data, xf, yf):
    w,h,ch,rows=data
    x,y=int(w*xf),int(h*yf)
    return [round(statistics.mean(row[q*ch+c] for row in rows[y-3:y+4] for q in range(x-3,x+4)),1) for c in range(3)]

def light_bands(data):
    """White/chrome mask, not OCR. Preserve tight x/y bounds of nontrivial bands."""
    w,h,ch,rows=data
    bands=[]; active=None; previous=None
    for y in range(round(h*.28),round(h*.90)):
        row=rows[y]
        xs=[]
        for x in range(round(w*.025),round(w*.50)):
            rgb=row[x*ch:x*ch+3]
            if min(rgb)>=184 and max(rgb)-min(rgb)<=35:
                xs.append(x)
        if len(xs)<3:
            continue
        if previous is None or y-previous>4:
            active=[min(xs),y,max(xs),y,len(xs)]
            bands.append(active)
        else:
            active[0]=min(active[0],min(xs)); active[2]=max(active[2],max(xs))
            active[3]=y; active[4]+=len(xs)
        previous=y
    return [dict(x0=x,y0=y,x1=X,y1=Y,count=n) for x,y,X,Y,n in bands if Y-y>=3 and n>=20]


root = pathlib.Path(sys.argv[1])
manifest = json.loads((root / 'detail-shape-capture.json').read_text(encoding='utf8'))
assert manifest['real_media_or_accounts'] is False and manifest['production_route'] is False
captures = manifest['captures']
assert len(captures) == 2 and len({(v['renderer'],v['width'],v['height']) for v in captures}) == 2
sources = dict(flutter='bff4dbf6e10d79bee4f220e919477af76dce3feb', winui='976651fa925e9c801d526c083ef620e062654dc3')
reference = {
    ('flutter',960): (58,292,155,333,3399),
    ('flutter',1600): (69,523,185,571,4816),
    ('winui',960): (58,292,155,333,3399),
    ('winui',1600): (69,523,185,571,4816),
}
for row in captures:
    w, h = row['width'], row['height']
    role = row['renderer']
    assert row['source_sha'] == sources[role]
    assert row['dpi'] == 96 and row['full_client'] and row['action_focused_before_after']
    assert row['file'] == f'{role}-detail-shape-{w}x{h}.png'
    assert row['action_enabled'] and row['action'] == '返回首页' and row['title'] == '夜航'
    assert row['backdrop_sha256'] == manifest['jpeg_sha256']
    blob = (root / row['file']).read_bytes()
    assert hashlib.sha256(blob).hexdigest() == row['file_sha256']
    frame = decode(blob)
    assert frame[:2] == (w,h)
    bands = light_bands(frame)
    print('DETAIL_BACK_REPRO', json.dumps(dict(renderer=role,width=w,height=h,bands=bands)), flush=True)
    assert len(bands) == 3, bands
    a = bands[1]
    target = reference[(role,w)]
    assert all(abs(a[k]-e)<=2 for k,e in zip(('x0','y0','x1','y1'),target)), (a, target)
    assert a['count'] >= target[-1]*0.88 and a['count'] < target[-1]*1.12, (a,target)
    # A white rectangle alone is not a usable button. Require dark caption
    # glyphs inside the solid central region, far from the curved edges.
    _,_,channels,pixels = frame
    width, height = a['x1'] - a['x0'] + 1, a['y1'] - a['y0'] + 1
    ink = []
    for yy in range(a['y0'] + round(.25*height), a['y1'] - round(.25*height)):
        row_pixels = pixels[yy]
        for xx in range(a['x0'] + round(.24*width), a['x1'] - round(.24*width)):
            if max(row_pixels[xx*channels:xx*channels+3]) <= 145:
                ink.append((xx,yy))
    print('DETAIL_BACK_CAPTION_CONTRAST', json.dumps(dict(width=w,dark_count=len(ink))), flush=True)
    assert 55 <= len(ink) <= round(width*height*.13), len(ink)
    assert max(x for x,_ in ink) - min(x for x,_ in ink) >= 24
print('DETAIL_BACK_MATCHED_FOCUSED_CAPSULE=passed', flush=True)

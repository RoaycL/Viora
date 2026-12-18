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

def summary(left,right):
    w,h,ch,rows=left
    _,_,ch1,rows1=right
    sums=[0,0,0]; over=0
    for y,(row,row1) in enumerate(zip(rows,rows1)):
        for x in range(w):
            diffs=[abs(row[x*ch+c]-row1[x*ch1+c]) for c in range(3)]
            over+=max(diffs)>12
            for c,d in enumerate(diffs): sums[c]+=d
    return dict(mean_abs_rgb=[round(x/(w*h),3) for x in sums], percent_pixels_over12=round(100*over/(w*h),3))

def tiny(data):
    """Lossless PNG of sampled original pixels; rendered UI is never regenerated."""
    w,h,ch,rows=data
    tw,th=400,225
    pixels=b"".join(b"\x00"+b"".join(rows[(yy*h)//th][((xx*w)//tw)*ch:((xx*w)//tw)*ch+3] for xx in range(tw))
                  for yy in range(th))
    def chunk(key, blob):
        return struct.pack(">I",len(blob))+key+blob+struct.pack(">I",zlib.crc32(key+blob))
    return SIG+chunk(b"IHDR",struct.pack(">IIBBBBB",tw,th,8,2,0,0,0))+chunk(b"IDAT",zlib.compress(pixels,9))+chunk(b"IEND",b"")

root=pathlib.Path(sys.argv[1])
manifest=json.loads((root/"detail-shape-capture.json").read_text(encoding="utf-8-sig"))
assert manifest["scope"] == "shape-only detail components" and not manifest["production_route"]
expect={("flutter",*s) for s in WANT}|{("winui",*s) for s in WANT}
items={}
for c in manifest["captures"]:
    k=(c["renderer"],c["width"],c["height"])
    assert k in expect and k not in items and c["dpi"]==96 and c["full_client"]
    assert c["item"]=="film-tv" and c["title"]=="夜航" and c["metadata"]=="电影 · 只读片库"
    assert c["action"]=="返回首页" and c["action_enabled"] and c["action_focused_before_after"]
    assert c["backdrop_sha256"]==manifest["jpeg_sha256"]
    file=root/c["file"]
    assert file.parent==root and file.suffix==".png"
    blob=file.read_bytes()
    assert hashlib.sha256(blob).hexdigest()==c["file_sha256"]
    data=decode(blob)
    assert data[:2]==k[1:]
    items[k]=data
    desc=dict(frame=k, hash=c["file_sha256"], bands=light_bands(data))
    # Center/title/action are excluded from the right-hand gradient samples.
    desc["teal_profile"]=[(y,probe(data,.85,y)) for y in (.06,.22,.39,.46,.53,.62,.66,.70,.78,.83,.92)]
    desc["blue_profile"]=[(x,probe(data,x,.20)) for x in (.03,.15,.32,.43)]
    print("DETAIL_MEASURED "+json.dumps(desc,ensure_ascii=False,separators=(",",":")))
    mini=base64.b64encode(tiny(data)).decode("ascii")
    for i in range(0,len(mini),3500):
        print("DETAIL_PREVIEW %s_%s_%s %d %s"%(*k,i//3500,mini[i:i+3500]))
assert items.keys()==expect
for (w,h) in sorted(WANT):
    print("DETAIL_DELTA "+json.dumps(dict(size=[w,h],**summary(items[("flutter",w,h)],items[("winui",w,h)]))))

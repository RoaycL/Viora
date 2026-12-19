"""Read only the exact, already-rendered synthetic zero-server Library screenshots."""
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


root = pathlib.Path(sys.argv[1])
manifest = json.loads((root / "library-header-plus.json").read_text(encoding="utf-8-sig"))
assert isinstance(manifest,list) and len(manifest)==2
LANDMARKS={"top_halo":(.72,.06),"blue_mid":(.78,.21),"blue_tail":(.88,.40),
           "warm_mid":(.20,.78),"warm_near":(.22,.91),"neutral_right":(.72,.86),
           "outside_card":(.62,.53),"ambient_center":(.55,.50)}
def frame(name, digest, size):
    assert name == pathlib.Path(name).name and name.endswith(".png")
    raw = (root / name).read_bytes()
    assert hashlib.sha256(raw).hexdigest() == digest
    d=decode(raw)
    assert d[:2] == size
    return d
found=set()
for m in manifest:
    size = m["width"],m["height"]
    assert size in WANT and size not in found
    found.add(size)
    assert m["dpi"]==96 and m["sha"]=="4cb20c8639308f6b0d4d50fdfb3d9535c2bad171"
    old, new = m["old"], m["candidate"]
    assert old["app"]=="flutter" and old["sha"]=="bff4dbf6e10d79bee4f220e919477af76dce3feb"
    assert old["dpi"]==96 and (old["width"],old["height"])==size
    assert new["configured_drafts"]==new["local_files"]==0
    assert new["add_focused"]==old["metrics"]["add_focused"]
    a=frame(old["png"],old["sha256"],size)
    b=frame(m["candidate_png"],m["candidate_sha256"],size)
    patches=[dict(name=k,xy=[round(size[0]*x),round(size[1]*y)],
             old=probe(a,x,y),winui=probe(b,x,y)) for k,(x,y) in LANDMARKS.items()]
    print("VIORA_LIBRARY_AMBIENT_BASELINE "+json.dumps(dict(size=size,landmarks=patches,
          old_title=old["metrics"]["title"],new_title=new["title"],
          old_add=old["metrics"]["add_server"],new_add=new["add_server"],local_picker=new["local_picker"],
          old_empty=old["metrics"]["empty_heading"],new_empty=new["empty_heading"]),
          ensure_ascii=False,separators=(",",":")))
assert found==WANT

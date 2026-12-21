"""Report stored font metrics, not measured OS fallback or shaped glyph identities."""
from pathlib import Path
import hashlib
import json
import struct
def u2(b,i): return struct.unpack_from(">H",b,i)[0]
def u4(b,i): return struct.unpack_from(">I",b,i)[0]
def signed3(b,i): return struct.unpack_from(">hhh",b,i)
def lookup(b, cp):
    kind=u2(b,0)
    if kind==12:
        n=u4(b,12)
        for i in range(n):
            a,z,g=struct.unpack_from(">III",b,16+12*i)
            if a<=cp<=z: return g+cp-a
        return 0
    if kind!=4 or cp>65535: return 0
    n=u2(b,6)//2
    for i in range(n):
        end=u2(b,14+2*i)
        start=u2(b,16+2*n+2*i)
        if start<=cp<=end:
            delta=u2(b,16+4*n+2*i); ptr=16+6*n+2*i
            off=u2(b,ptr)
            if not off: return (cp+delta)&65535
            gid=u2(b,ptr+off+2*(cp-start))
            return ((gid+delta)&65535) if gid else 0
    return 0
def tables(blob):
    t={}
    for i in range(u2(blob,4)):
        k,_,s,l=struct.unpack_from(">4sIII",blob,12+16*i)
        assert s+l<=len(blob)
        t[k]=blob[s:s+l]
    return t
def measure(path):
    blob=Path(path).read_bytes()
    t=tables(blob)
    os2=t[b'OS/2']; hhea=t[b'hhea']; head=t[b'head']; cmap=t[b'cmap']
    units=u2(head,18); flags=u2(os2,62)
    maps=[]
    for i in range(u2(cmap,2)):
        plat, enc, off=struct.unpack_from(">HHI",cmap,4+8*i)
        if plat==0 or (plat==3 and enc in (1,10)):
            sub=cmap[off:]
            if u2(sub,0) in (4,12): maps.append(sub)
    sets=['夜航北方海岸档案特别篇终章归来的星光','AaÉ','e\u0301','🙂','👨\u200d👩\u200d👦']
    coverage=[{f'U+{ord(c):04X}':any(lookup(m,ord(c)) for m in maps) for c in k} for k in sets]
    assert all(coverage[0].values()) and units>0
    return dict(sha256=hashlib.sha256(blob).hexdigest(),unitsPerEm=units,weightClass=u2(os2,4),
        hhea=signed3(hhea,4),sTypo=signed3(os2,68),usWin=struct.unpack_from(">HH",os2,74),
        useTypoMetrics=bool(flags&128),fsSelection=flags,variable=b'fvar' in t,
        codepointsInFontNotShaper=coverage)
a=measure('winui-reference/assets/fonts/MiSans-700.ttf')
b=measure('stable-reference/assets/fonts/MiSans-700.ttf')
assert a==b
print('DETAIL_700_FONT_TABLES',json.dumps(a,ensure_ascii=True),flush=True)

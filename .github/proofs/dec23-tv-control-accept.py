# Only accept numerical observer data from a synthetic instrument process.
from pathlib import Path
import re,sys
lines=Path(sys.argv[1]).read_text(encoding="utf-8").splitlines()
widget,ime=sys.argv[2:4]
def require(b,msg):
    if not b: raise SystemExit("Not accepted: "+msg)
def read(name):
    p="INSTRUMENTATION_STATUS: "+name+"="
    v=[l[len(p):] for l in lines if l.startswith(p)]
    require(len(v)==1,"required unique field "+name)
    return v[0]
def fields(name, expected):
    s=read(name)
    require(re.fullmatch(r"[A-Za-z0-9,= \-]+",s) is not None,"unexpected evidence encoding")
    pairs=[i.split("=") for i in s.split()];require(all(len(k)==2 for k in pairs),"field shape")
    z=dict(pairs);require(len(pairs)==len(expected.split()) and set(z)==set(expected.split()),"field names")
    return z
m=fields("viora_compare_meta","plain exactClass productClass ownedForm before after count dropped sent")
s=fields("viora_compare_state","trial oldLen editableEmpty imeShown imeHidden axEditable axHint axLen unchanged pauseMs showMs shownToBack backMs backToHidden hiddenToFirst")
def vector(row,n):
    require(re.fullmatch(r"-?\d+(,-?\d+)*",row) is not None,"unexpected numeric record")
    v=list(map(int,row.split(","))); require(len(v)==n and all(abs(i)<100000 for i in v),"vector range");return v
require(widget in ("plain","product") and ime in ("normal","cycle","paced"),"unknown arm")
require(m["plain"]==m["exactClass"]==str(int(widget=="plain")) and int(m["productClass"])==int(widget=="product") and m["ownedForm"]=="1","wrong actual widget or modal")
require(s["imeShown"]==s["imeHidden"]==str(int(ime!="normal")) and s["oldLen"]=="19" and s["trial"]=="2","unknown mode or target")
require(s["unchanged"]=="1" and m["sent"]=="20" and m["dropped"]=="0","crossed store boundary or incomplete events")
before,after=vector(m["before"],7),vector(m["after"],7)
pairs=[vector(row,2) for row in read("viora_compare_send").split(";")]
require(len(pairs)==20 and all(0<=a<=b<=5000 for a,b in pairs) and all(pairs[i-1][1]<=pairs[i][0] for i in range(1,20)),"unusable injected timeline")
data=[]
for i in range(0,int(m["count"]),12):
    fragment=read("viora_compare_rows_"+str(i).zfill(3))
    data.extend(vector(row,12) for row in fragment.split(";"))
require(len(data)==int(m["count"]) and len(data)<=320,"incomplete event records")
require(all(0<=x[1]<=4 and 0<=x[2]<=3 and -1<=x[8]<=1 and 0<=x[9]<=1 and 0<=x[10]<=15 and -1<=x[11]<=3 for x in data),"invalid event")
require(s["pauseMs"]==("80" if ime=="paced" else "0"),"wrong declared pacing")
require(all((int(s[k])>=0 if ime!="normal" else int(s[k])==-1) for k in ("showMs","shownToBack","backMs","backToHidden","hiddenToFirst")),"missing clock anchors")
if ime=="paced":require(all(pairs[i][0]-pairs[i-1][1]>=80 for i in range(2,20)),"planned 80ms intervals not actually seen")
count=[[0]*4 for _ in range(4)]
for row in data:
    if row[1]<4: count[row[1]][row[2]]+=1
print("TRACE_SCHEMA elapsed_ms,stage(preBefore=0/preAfter=1/postBefore=2/postAfter=3/textChanged=4),kind(EndD=0/EndU=1/DelD=2/DelU=3),event_ms,down_ms,len,selStart,selEnd,handled,irregular,ownership(attached1/windowFocus2/formFocus4/rootFocus8),sourceBits(keyboard=1/virtual=2)")
print("TRACE_META",widget,ime,sorted(m.items()),sorted(s.items()),"dispatch rows (not additive):",count,flush=True)
print("TRACE_INJECT_BEGIN_END_MS",widget,ime,pairs,flush=True)
for x in data:print("TRACE_NUM",widget,ime,",".join(map(str,x)))
print("TRACE_SUMMARY",widget,ime,"original empty within five seconds",s["editableEmpty"],"native end length",after[0],"AX end hint/len",s["axHint"],s["axLen"],flush=True)
require(all(x[10]==15 for x in data),"focus/attachment changed during capture; comparison indeterminate")
require(before[:3]==[19,19,19] and before[3:6]==[1,1,1] and after[3:6]==[1,1,1],"target/editor focus not proved")
require(ime=="normal" or before[6]==0,"hidden state not observed at first key")
require(s["editableEmpty"]=="1" and after[:3]==[0,0,0] and s["axEditable"]=="1","original clear gate/actual empty editor not confirmed")
require(lines.count("INSTRUMENTATION_RESULT: viora_editor_comparison=completed")==1 and lines.count("INSTRUMENTATION_CODE: -1")==1,"scope-complete result absent")

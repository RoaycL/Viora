# Synthetic-only observer. Invoke after preserving the original instrumentation exit code.
import re, sys
from pathlib import Path
d = Path(sys.argv[1]).read_text(encoding="utf-8")
def demand(test, reason):
    if not test: raise SystemExit("Not accepted: "+reason)
prefix = "INSTRUMENTATION_STATUS: viora_draft_clear_evidence="
rows=[line[len(prefix):] for line in d.splitlines() if line.startswith(prefix)]
orig_ok = d.splitlines().count("INSTRUMENTATION_RESULT: viora_provider_draft_ui=passed")==1 and d.splitlines().count("INSTRUMENTATION_CODE: -1")==1 and not re.search(r"^INSTRUMENTATION_(ABORTED|FAILED):",d,re.M)
cycle=sys.argv[2]
demand(cycle in ("normal","visible","cycle"),"mode")
cycles=[line.split(": ",1)[1] for line in d.splitlines() if line.startswith("INSTRUMENTATION_STATUS: viora_draft_ime_cycle=")]
seen=[]
for raw in rows:
    demand(len(raw)<800 and not re.search(r"[^a-zA-Z=0-9, \-]",raw),"unrecognized evidence encoding")
    pairs=[v.split("=",1) for v in raw.split()]
    demand(all(len(x)==2 for x in pairs),"incomplete evidence")
    ev=dict(pairs)
    spec={"trial":1,"expected":1,"axEmpty":1,"before":7,"beforeAx":6,"after":7,"afterAx":6,"pre":4,"preUsed":4,"post":4,"postUsed":4,"shorten":1,"other":1,"unusual":1}
    demand(len(pairs)==len(spec) and set(ev)==set(spec),"unexpected/missing evidence fields")
    f={k:[int(v) for v in ev[k].split(",")] for k in spec}
    demand(all(len(f[k])==n and all(-1<=v<=10000 for v in f[k]) for k,n in spec.items()),"bad numeric record")
    trial,expected=f["trial"][0],f["expected"][0]
    demand(trial==len(seen)+1 and trial in (1,2) and expected==(16 if trial==1 else 19),"unattributed rename")
    demand(f["axEmpty"][0] in (0,1),"unknown original predicate outcome")
    for lane in ("pre","post"):
        demand(all(0<=u<=v for u,v in zip(f[lane+"Used"], f[lane])),"invalid key counts")
    before,after,axa=f["before"],f["after"],f["afterAx"]
    tag=("original-gate-ok" if f["axEmpty"]==[1] else
         "native-empty-but-accessibility-gate-did-not-observe-empty" if after[0]==0 else
         "no-current-native-editor" if after[0]<0 else
         "deletions-reached-editor-but-text-remains" if f["post"][2]>0 else
         "deletions-observed-before-ime-only" if f["pre"][2]>0 else
         "no-del-down-observed-at-this-editor")
    print("rename",trial,tag,"native start/end",before[:3],after[:3],"a11y end",axa,"pre/post",f["pre"],f["post"],flush=True)
    if before[0]<0:
        demand(f["beforeAx"][0:2]==[1,1] and f["beforeAx"][3]==expected and all(n==0 for n in f["pre"]+f["post"]),"no first direct editor event but incomplete witness")
    if cycle=="visible" and before[0]>=0: demand(before[6]==1,"IME did not remain visible at first widget key")
    if cycle=="cycle" and before[0]>=0: demand(before[6]==0,"IME unexpectedly visible at first widget key")
    seen.append((f["axEmpty"]==[1],(before[0]==expected or before[0]==-1),after[0]==0))
demand(orig_ok,"original instrumentation failed (see observer attribution above; not accepted or retried)")
end="hidden=1 focus=1" if cycle=="cycle" else "hidden=0 focus=0"
demand(cycles==([] if cycle=="normal" else ["viora_draft_ime_cycle=trial="+str(t)+" shown=1 "+end for t in (1,2)]),"explicit IME transition not proved for each rename")
demand(len(seen)==2 and all(all(x) for x in seen),"missing two independently observed actual clear operations")
print("Both synthetic renames also physically cleared native text; original dialog and persistence gates passed.")

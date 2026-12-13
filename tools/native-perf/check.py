"""Viora offline gate. Reads anonymous JSONL; never opens a network connection."""
import json
import math
import re
import statistics
import sys
from collections import Counter

ENGINES = {"windows": ("mpv", "windows-media"), "android-tv": ("mpv", "media3")}
STAGES = ("request", "resolve", "prepare", "firstFrame", "stop", "writeback")
ERRORS = ("AUTH", "NETWORK", "FORMAT", "DECODE", "WRITEBACK", "INTERNAL")
EVENT = set("operation sessionId stage elapsedMs outcome errorCode engine".split())
CONTEXT = ("kind", "platform", "rig", "clip", "setup", "launch", "decoder",
           "refreshMilliHz", "power", "meter", "windowMs")
LATENCY = ("interactiveMs", "focusMs", "firstFrameMs")
RESOURCE = ("idleCpuPct", "idleGpuPct", "playCpuPct", "playGpuPct")
ENERGY = ("idleEnergyMj", "playEnergyMj")
COUNTS = ("uiFrames", "jankyFrames", "videoFrames", "droppedFrames")
METRICS = LATENCY + RESOURCE + ENERGY + ("rebufferMs",)
RUN = set(CONTEXT + METRICS + COUNTS + ("sessionId", "variant", "revision", "engine"))


def require(ok, message):
    if not ok:
        raise ValueError(message)


def unique(pairs):
    require(len(pairs) == len(dict(pairs)), "duplicate JSON key")
    return dict(pairs)


def rows(file, fields):
    for line in range(1, 10002):
        raw = file.readline(8193)
        if not raw:
            break
        try:
            require(line <= 10000 and len(raw) <= 8192, "too many rows or bytes")
            try:
                row = json.loads(raw.decode("utf-8"), object_pairs_hook=unique)
            except (ValueError, RecursionError):
                raise ValueError("expected one JSON object with unique keys") from None
            require(type(row) is dict, "expected object")
            missing = fields - row.keys()
            if missing:
                raise ValueError("missing " + sorted(missing)[0])
            require(row.keys() == fields, "unexpected field; omit all free text")
            sid = row["sessionId"]
            require(type(sid) is str and re.fullmatch(
                r"[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}", sid
            ), "sessionId must be a fresh lowercase UUIDv4")
            yield line, row
        except ValueError as exc:
            raise ValueError(f"line {line}: {exc}") from None
    require(line > 1, "empty input")


def number(row, key, lo, hi, integer=False):
    v = row[key]
    require((type(v) is int or (not integer and type(v) is float)) and lo <= v <= hi,
            f"{key}: expected {'integer' if integer else 'number'} in [{lo}, {hi}]")


def events(file):
    sessions, outcomes = {}, Counter()
    for line, r in rows(file, EVENT):
        sid, stage, outcome, code = (r[k] for k in ("sessionId", "stage", "outcome", "errorCode"))
        step, elapsed, engine = sessions.get(sid, (0, 0, r["engine"]))
        require(r["operation"] == "play" and engine in ENGINES["windows"] + ENGINES["android-tv"]
                and engine == r["engine"], f"line {line}: expected play with one engine per session")
        require(step < len(STAGES) and stage == STAGES[step],
                f"line {line}: unexpected stage or callback after terminal event")
        number(r, "elapsedMs", elapsed, 604800000, integer=True)
        require((outcome == "ok" and code is None) or (outcome == "error" and code in ERRORS)
                or (outcome == "cancelled" and code == "CANCELLED"),
                f"line {line}: inconsistent outcome/errorCode")
        if outcome != "ok" or stage == STAGES[-1]:
            outcomes[f"{stage}:{code or 'ok'}"] += 1
            step = len(STAGES)
        else:
            step += 1
        sessions[sid] = step, r["elapsedMs"], engine
    waiting = Counter(STAGES[i] for i, _, _ in sessions.values() if i < len(STAGES))
    return {"outcomes": outcomes, "missingNextStage": waiting}, int(bool(waiting or
            any(k != "writeback:ok" for k in outcomes)))


def sample(r):
    require(r["kind"] in ("fixture", "measured") and r["platform"] in tuple(ENGINES),
            "kind or platform is invalid")
    require(r["engine"] in ENGINES[r["platform"]], "engine incompatible with platform")
    require(r["launch"] in ("cold", "warm") and r["decoder"] in ("hardware", "software")
            and r["power"] in ("ac", "battery") and r["meter"] in ("external", "rail"),
            "invalid launch, decoder, power or meter")
    require(type(r["revision"]) is str and re.fullmatch("[a-f0-9]{7,40}", r["revision"]),
            "revision must be a commit hash")
    for key in ("rig", "clip", "setup"):
        number(r, key, 1, 999999, integer=True)
    number(r, "windowMs", 60000, 3600000, integer=True)
    number(r, "refreshMilliHz", 10000, 1000000, integer=True)
    for key in LATENCY:
        number(r, key, 0.001, 3600000)
    for key in RESOURCE:
        number(r, key, 0, 100)
    for key in ENERGY:
        number(r, key, 0.001, 10**12)
    number(r, "rebufferMs", 0, r["windowMs"])
    values = {k: r[k] for k in METRICS}
    for total, bad, rate in (("uiFrames", "jankyFrames", "jankPct"),
                             ("videoFrames", "droppedFrames", "dropPct")):
        number(r, total, 1, 10**8, integer=True)
        number(r, bad, 0, r[total], integer=True)
        values[rate] = 100 * r[bad] / r[total]
    return values


def compare(file):
    seen, builds, context = set(), {}, None
    runs = {"flutter": [], "native": []}
    for n, r in rows(file, RUN):
        try:
            values = sample(r)
        except ValueError as exc:
            raise ValueError(f"line {n}: {exc}") from None
        key = r["variant"]
        require(key == ("flutter", "native", "native", "flutter")[(n-1) % 4],
                f"line {n}: expected Flutter/native then native/Flutter pairs")
        require(r["sessionId"] not in seen, f"line {n}: duplicate sessionId")
        seen.add(r["sessionId"])
        if context is None:
            context = r
        for field in CONTEXT:
            require(r[field] == context[field], f"line {n}: {field} differs from baseline")
        build = (r["revision"], r["engine"])
        require(build == builds.setdefault(key, build), f"line {n}: build or engine changed")
        runs[key].append(values)
    require(len(seen) >= 40 and len(seen) % 4 == 0, "need at least 20 pairs, in complete ABBA blocks")
    metrics, regressions, improved = {}, [], set()
    for key in runs["flutter"][0]:
        metrics[key] = {}
        for variant, items in runs.items():
            xs = sorted(i[key] for i in items)
            metrics[key][variant] = {"median": statistics.median(xs), "p95": xs[math.ceil(.95*len(xs))-1]}
        a, b = metrics[key]["flutter"], metrics[key]["native"]
        if b["median"] > a["median"] or b["p95"] > a["p95"]:
            regressions.append(key)
        if b["median"] < a["median"]:
            improved.add(key)
    missing = sorted(set((*LATENCY, "playEnergyMj")) - improved)
    status = "check" if regressions or missing else "pass"
    if context["kind"] == "fixture":
        status = "fixture-only"
    return {"status": status, "pairs": len(seen)//2, "metrics": metrics,
            "regressions": regressions, "notImproved": missing}, int(status != "pass")


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] not in ("events", "compare"):
        sys.exit("usage: python3 check.py {events|compare} <input.jsonl>")
    try:
        with open(sys.argv[2], "rb") as data:
            report, code = (compare if sys.argv[1] == "compare" else events)(data)
        print(json.dumps(report, sort_keys=True, allow_nan=False))
        sys.exit(code)
    except OSError:
        print("input file unavailable", file=sys.stderr)
        sys.exit(2)
    except ValueError as exc:
        print(exc, file=sys.stderr)
        sys.exit(2)

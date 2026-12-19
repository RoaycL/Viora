"""Offline fixture oracle and strict comparator; never a player or network client."""
from argparse import ArgumentParser
from itertools import permutations
import json
from pathlib import Path


def rank(options, policy):
    # Form latency bands inside each higher-priority group, never by pairwise ties.
    def group(row):
        return (row["server"] != policy.get("preferred"),
                policy["order"] == "server" and row["server"] != policy.get("pinned"),
                0 if policy["order"] == "speed" else -row["quality"])

    anchors, keys = {}, []
    for row in sorted(options, key=lambda opt: opt["latencyMs"]):
        prefix = group(row)
        delay = row["latencyMs"]
        if prefix not in anchors or delay > anchors[prefix] + 80:
            anchors[prefix] = delay
        keys.append((*prefix, anchors[prefix], -row["quality"], -row["bitrate"], row["server"]))
    return [key[-1] for key in sorted(keys)]


def resume(row):
    start, fresh = row["startMs"], row["fresh"]
    if not row["resume"] or fresh is None:
        return start
    if "carriedAtMs" in row:
        if fresh.get("atMs", 0) <= row["carriedAtMs"]:
            return start
        return 0 if fresh["played"] else fresh["ms"]
    return start if not fresh["ms"] and not fresh["played"] else fresh["ms"]


def sessions(events):
    current, started = None, False
    stops, advance = [], []
    for op, generation, *args in events:
        if op == "open":
            if current and started:
                stops.append(current)
            current = [generation, *args]  # generation, item, source, startMs
            started = False
        elif not current or current[0] != generation:
            continue
        elif op == "playing":
            started = True
        elif op == "sample" or op == "seek":
            if op == "seek" or args[0] > 0:
                current[3] = args[0]
        elif op in ("stop", "ended"):
            if started:
                if op == "ended":
                    current[3] = args[0]
                    advance.append(generation)
                stops.append(current)
            current = None
        else:
            raise ValueError(op)
    return {"stops": stops, "advance": advance}


def wire(row):
    ms = max(0, row["baseMs"] + row["deltaMs"])
    duration = row["durationMs"]
    if duration and ms > duration:
        ms = max(0, duration - 1000)
    return {"positionMs": ms, "embyTicks": ms * 10000, "jellyfinTicks": ms * 10000,
            "plexTime": str(ms), "fnosTs": ms // 1000}


def outbox(events):
    pending, sending = {}, set()
    for op, account, item, record, *args in events:
        key = account, item
        ticket = account, item, record
        if op == "put":
            pending[key] = (record, args[0])
        elif op == "begin" and pending[key][0] == record:
            sending.add(ticket)
        elif op in ("ack", "timeout"):
            sending.remove(ticket)
            if op == "ack" and pending.get(key, (None,))[0] == record:
                del pending[key]
        else:
            raise ValueError(op)
    return [[*key, *value] for key, value in sorted(pending.items())]


def reference(inputs):
    rankings = [[rank(case["options"], p) for p in case["policies"]]
                for case in inputs["sourceOrder"]]
    return {"sourceOrder": rankings, "resumeMs": list(map(resume, inputs["resumeMs"])),
            "sessionEvents": sessions(inputs["sessionEvents"]),
            "seekAndReport": list(map(wire, inputs["seekAndReport"])),
            "pendingStop": outbox(inputs["pendingStop"])}


def canonical(value):
    return json.dumps(value, sort_keys=True, allow_nan=False)


def main():
    parser = ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--inputs", action="store_true", help="emit input-only JSON")
    mode.add_argument("--actual", type=Path, help="compare a native test adapter's result JSON")
    args = parser.parse_args()
    fixture = json.loads(Path(__file__).with_name("playback-contract-v1.json").read_text(encoding="utf-8"))
    inputs = {key: row["input"] for key, row in fixture["cases"].items()}
    expected = {key: row["expected"] for key, row in fixture["cases"].items()}
    # Each arrival order is an independent call. The native adapter sees no golden results.
    sources = inputs["sourceOrder"]
    inputs["sourceOrder"] = [dict(sources, options=rows) for rows in permutations(sources["options"])]
    expected["sourceOrder"] = [expected["sourceOrder"]] * len(inputs["sourceOrder"])
    if args.inputs:
        print(canonical(inputs))
        return
    results = reference(inputs) if args.actual is None else json.loads(args.actual.read_text(encoding="utf-8-sig"))
    if not isinstance(results, dict) or set(results) != set(inputs):
        raise SystemExit("missing or unexpected case key(s)")
    failures = [k for k in inputs if canonical(results[k]) != canonical(expected[k])]
    if failures:
        raise SystemExit("mismatch: " + ", ".join(failures))
    print(f"{len(inputs)}/{len(inputs)} playback contracts passed: " + ("reference only" if args.actual is None else "supplied output"))


if __name__ == "__main__":
    main()

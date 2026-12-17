"""Verify the compiled ABI and feed input-only v1 playback vectors to actual Rust."""
import ctypes as c
import json
from pathlib import Path
import subprocess
import sys
import tempfile

CORE = Path(__file__).resolve().parents[1]
VERIFY = CORE.parent / "fixtures/verify_playback.py"
I64 = c.c_int64


def check_search(search):
    search.argtypes = [c.c_char_p, c.c_uint32, c.POINTER(c.c_uint8), c.c_uint32]
    search.restype = c.c_int32
    # Independent fixture: "Ｂ蓝" matches "b蓝x" first in the input, but exact
    # hits at rows 21 and 1000 must precede it, even after hitting the cap.
    packet = (b"\x06\x00" + "Ｂ蓝".encode() + b"\xe8\x03"
              + (b"\x05\x00" + "b蓝x".encode()) * 20
              + b"\x04\x00" + "B蓝".encode()
              + (b"\x05\x00" + "b蓝x".encode()) * 978
              + b"\x04\x00" + "B蓝".encode())
    sentinel = b"\xaa" * 202
    out = (c.c_uint8 * len(sentinel)).from_buffer_copy(sentinel)
    for body, cap, status in [
        (packet, 199, -2), (packet[:-1], 200, -1), (packet + b"\0", 200, -1),
        (packet[:-1] + b"\xff", 199, -1), (b"\x01\0\xff\0\0", 200, -1),
        (b"\0\0\x01\0\x01\0\xff", 200, -1), (b"\0\0\0\0", 200, 0),
    ]:
        if search(body, len(body), out, cap) != status or bytes(out) != sentinel:
            raise ValueError("search status mismatch or partial output")
    if search(None, 4, out, 200) != -1 or search(packet, len(packet), None, 200) != -2:
        raise ValueError("search accepted an absent span")
    expected = b"".join(i.to_bytes(2, "little") for i in [20, 999, *range(20), *range(21, 99)])
    if search(packet, len(packet), out, 200) != 100 or bytes(out) != expected + sentinel[200:]:
        raise ValueError("search ABI ranking, count or index encoding mismatch")


def check_playback_targets(dll):
    # Same ABI and escaping, deliberately different server-side side effects.
    for fn, flags in [
        (dll.viora_playback_metadata_target_v1, b"&IsPlayback=false&AutoOpenLiveStream=false"),
        (dll.viora_playback_info_target_v1, b"&IsPlayback=true&AutoOpenLiveStream=true"),
    ]:
        fn.argtypes = ([c.c_int32] + [c.c_char_p, c.c_uint32] * 3
                       + [c.POINTER(c.c_uint8), c.c_uint32])
        fn.restype = c.c_int32
        for provider, prefix, root in [
            (1, None, b"/emby"), (1, b"/tv/eMbY/", b"/tv/eMbY"),
            (2, b"/my tv/", b"/my%20tv"),
        ]:
            args = (provider, prefix, len(prefix or b""), b"u&+", 3, "影?#".encode(), 5)
            expected = root + b"/Items/%E5%BD%B1%3F%23/PlaybackInfo?UserId=u%26%2B" + flags
            n = len(expected)
            sentinel = b"\xaa" * (n + 1)
            out = (c.c_uint8 * len(sentinel)).from_buffer_copy(sentinel)
            if fn(*args, None, n) != -2 or fn(*args, out, n - 1) != -2 or bytes(out) != sentinel:
                raise ValueError("PlaybackInfo missing or short output span mishandled")
            for index in (1, 3, 5):
                invalid = list(args)
                invalid[index:index + 2] = [None, 1]
                if fn(*invalid, out, n) != -1 or bytes(out) != sentinel:
                    raise ValueError("PlaybackInfo missing input span mishandled")
            if fn(*args, out, n) != n or bytes(out) != expected + sentinel[n:]:
                raise ValueError("PlaybackInfo request path, mode or length mismatch")


def check_media_lease(dll):
    verify = dll.viora_verified_media_range_status_v1
    legacy = dll.viora_media_range_status_v1
    prefix = [c.c_int32] + [I64] * 7
    verify.argtypes = prefix + [c.c_char_p, c.c_uint32] * 2 + [I64, c.c_int32]
    legacy.argtypes = prefix + [c.c_int32, I64, c.c_int32]
    verify.restype = legacy.restype = c.c_int32
    tag = b'"before"'
    cap = 65536
    top = (1 << 63) - 1

    def status(code, req, reply, length, expected, got, received=-1, eof=0):
        return verify(code, *req, *reply, length,
                      expected, len(expected or b""), got, len(got or b""),
                      received, eof)

    def equal(actual, expected):
        if actual != expected:
            raise ValueError(f"Media lease ABI: {actual} != {expected}")

    for total in (1, 2**31 + 1, top):
        probe = (0, 0, 0)
        response = (0, 0, total)
        equal(status(206, probe, response, 1, None, tag), 1)
        equal(status(206, probe, response, 1, None, tag, 1, 1), 2)
        equal(status(206, probe, response, 1, None, tag, 1, 0), -13)
        equal(status(206, probe, response, 1, tag, tag), -12)
        equal(status(206, (1, 1, 0), (1, 1, total), 1, None, tag), -9)
        equal(status(206, probe, (0, 1, total), 2, None, tag), -9)
        equal(status(206, probe, (0, 0, 0), 1, None, tag), -9)
        equal(status(206, probe, (0, 0, -1), 1, None, tag), -9)
        equal(status(206, probe, response, 2, None, tag), -9)
        equal(verify(206, *probe, *response, 1, b"", 0, tag, len(tag), -1, 0), -12)
        equal(verify(206, *probe, *response, 1, None, 2, tag, len(tag), -1, 0), -12)
        equal(verify(206, *probe, *response, 1, None, 0, None, 2, -1, 0), -12)
        equal(verify(206, *probe, *response, 1, None, 0, tag, 257, -1, 0), -12)

        end = total - 1
        for n in (1, min(total, cap)):
            start = total - n
            req = (start, end, total)
            equal(status(206, req, req, n, tag, tag), 1)
            equal(status(206, req, req, n, tag, tag, n, 1), 2)
            # Even if Last-Modified and total were unchanged, only the
            # case-sensitive strong ETag match can verify this response.
            for changed in (b'"after"', b'"Before"', b'W/"before"', None,
                            b'"before","before"', b'"be fore"', b'"be\x00fore"',
                            b'"\xff"', b"", b"*"):
                equal(status(206, req, req, n, tag, changed), -12)
            for code, verdict in ((200, -9), (302, -9), (416, -14), (503, -8)):
                equal(status(code, req, req, n, tag, tag), verdict)
            for actual, eof in ((n - 1, 1), (n + 1, 1), (n, 0)):
                equal(status(206, req, req, n, tag, tag, actual, eof), -13)
            equal(status(206, req, (start, end, total - 1), n, tag, tag), -9)
            equal(status(206, (end, end, -1), req, 1, tag, tag), -9)
            equal(status(206, (end, total, total), (end, total, total), 2, tag, tag), -9)
            equal(status(206, (end, end, total), (end, end, total), top, tag, tag), -9)
        # Do not widen the fixture contract.
        equal(legacy(206, *response, *response, 1, 1, -1, 0), -9)

    for accepted in (b'""', b'"a,b"', b'"' + b"x" * 254 + b'"'):
        equal(status(206, (0, 0, 0), (0, 0, top), 1, None, accepted), 1)
        equal(status(206, (0, 0, top), (0, 0, top), 1, accepted, accepted, 1, 1), 2)
    oversize = (0, cap, top)
    equal(status(206, oversize, oversize, cap + 1, tag, tag), -9)

    # Within the legacy fixture envelope, both entry points must have
    # identical scalar/status/body decisions for the same valid/invalid match.
    for total in (262145, 300000, 2097152):
        for start in (-1, 0, total - cap, total - 1, total, top):
            for n in (0, 1, 8, cap, cap + 1):
                end = min(start + n - 1, top)
                req = (start, end, total)
                for reply in (req, (start, end, total + 1)):
                    for code in (-3, 200, 206, 302, 401, 416, 503):
                        for same in (0, 1):
                            for received, eof in ((-1, 0), (-1, 1), (n, 1), (n - 1, 1), (n, 0)):
                                old = legacy(code, *req, *reply, n, same, received, eof)
                                new = status(code, req, reply, n, tag,
                                             tag if same else b'"replacement"', received, eof)
                                equal(new, old)


def check_provider_resume(dll):
    route = dll.viora_progress_target_v1
    route.argtypes = ([c.c_int32] + [c.c_char_p, c.c_uint32] * 3
                      + [c.POINTER(c.c_uint8), c.c_uint32])
    route.restype = c.c_int32
    for provider, prefix, root, fields in [
        (1, b"", b"/emby", b"UserData,UserDataPlayCount,UserDataLastPlayedDate"),
        (1, b"/NAS/eMbY/", b"/NAS/eMbY", b"UserData,UserDataPlayCount,UserDataLastPlayedDate"),
        (2, b"/my tv", b"/my%20tv", b"UserData"),
    ]:
        user, item = b"who&+", "影?#".encode()
        args = (provider, prefix, len(prefix), user, len(user), item, len(item))
        want = root + b"/Users/who%26%2B/Items/%E5%BD%B1%3F%23?Fields=" + fields
        n = len(want)
        sentinel = b"\xaa" * (n + 1)
        out = (c.c_uint8 * (n + 1)).from_buffer_copy(sentinel)
        if route(*args, None, n) != -2 or route(*args, out, n - 1) != -2 or bytes(out) != sentinel:
            raise ValueError("Provider resume target short output failed closed")
        for invalid in (b"../another", b"%2f", b"x\x00y", b"\xff", b"x" * 257):
            for malformed in ((*args[:3], invalid, len(invalid), *args[5:]),
                              (*args[:5], invalid, len(invalid))):
                if route(*malformed, out, n) != -1 or bytes(out) != sentinel:
                    raise ValueError("Provider resume target accepted an invalid scope")
        if route(*args, out, n) != n or bytes(out) != want + sentinel[n:]:
            raise ValueError("Provider resume GET target differs from its contract")

    decide = dll.viora_provider_resume_ms_v1
    decide.argtypes, decide.restype = [I64, I64, c.c_int32], I64
    vectors = json.loads((CORE.parent / "fixtures/provider-resume-read-v1.json").read_text("utf-8"))
    # Host JSON/transport/generation failures never call the scalar. Raw wire
    # vectors are for host integration. This replay tests only validated ticks.
    for case in vectors["cases"]:
        if "ticks" in case:
            actual = decide(case["ticks"], case["durationMs"], int(case["seekable"]))
            if actual != case["milliseconds"]:
                raise ValueError("Provider resume scalar: " + case["name"])
    for ticks, duration, flag in [(-1, 500, 1), (-1 << 63, 500, 1), (0, 500, 2), (10_000, 500, -1)]:
        if decide(ticks, duration, flag) != -1:
            raise ValueError("Provider resume scalar accepted invalid arguments")


def check_abi(binary, vectors):
    dll = c.CDLL(str(binary.resolve(strict=True)))
    dll.viora_abi_version.argtypes = []
    dll.viora_abi_version.restype = c.c_uint32
    if dll.viora_abi_version() != 1:
        raise ValueError("ABI mismatch, expected v1")
    check_search(dll.viora_search_snapshot_v1)
    check_playback_targets(dll)
    check_provider_resume(dll)
    check_media_lease(dll)
    seek = dll.viora_seek_ms_v1
    seek.argtypes, seek.restype = [I64, I64, I64], I64
    resume = dll.viora_local_resume_ms_v1
    resume.argtypes, resume.restype = [I64, I64, c.c_int32], I64
    top = (1 << 63) - 1
    target = dll.viora_playback_buffer_bytes_v1
    target.argtypes, target.restype = [c.c_int32, I64, I64, c.c_int32, c.c_int32], c.c_int32
    for choice in (64, 256, 512, 1024, 2048):
        if target(choice, 8 << 30, 16 << 30, 0, 1) != min(choice << 20, (1 << 31) - 1):
            raise ValueError("C ABI playback buffer setting or byte width mismatch")
    for low_ram, leanback in [(0, -1), (2, 1)]:
        if target(256, 512 << 20, 0, low_ram, leanback) != -1:
            raise ValueError("C ABI playback buffer accepted non-boolean flags")
    subtitle = dll.viora_pick_subtitle_v1
    subtitle.argtypes, subtitle.restype = [c.c_int32, c.c_char_p, c.c_uint32], c.c_int32
    # Independent wire fixture: external eng, embedded chi/繁, embedded zh_CN.
    tracks = bytes.fromhex("03 00 01 03 00 65 6e 67 00 00 "
                           "00 03 00 63 68 69 03 00 e7 b9 81 "
                           "00 05 00 7a 68 5f 43 4e 00 00")
    if [subtitle(p, tracks, len(tracks)) for p in range(5)] != [0, 4, 3, 2, 1]:
        raise ValueError("C ABI subtitle decision mismatch")
    if subtitle(4, tracks, len(tracks) - 1) != -1 or subtitle(1, None, 2) != -1:
        raise ValueError("C ABI subtitle accepted an incomplete snapshot")
    draft = dll.viora_provider_draft_v1
    draft.argtypes, draft.restype = [c.c_int32, c.c_int32], c.c_int32
    for provider, size, status in [
        (1, 1, 0), (2, len("家庭影院🎬".encode("utf-8")), 0), (3, 256, 0), (4, 2, 0),
        (0, 3, -1), (5, 3, -1), (1, 0, -2), (4, -1, -2), (2, 257, -2),
    ]:
        if draft(provider, size) != status:
            raise ValueError("C ABI provider draft mismatch")
    for stored, duration, flag, expected in [
        (100, 100, 1, 0), (100, 101, 1, 100), (top, -1, 1, top),
        (top, -1, 0, 0), (500, 999, 2, -1), (-9, 0, 1, 0),
    ]:
        if resume(stored, duration, flag) != expected:
            raise ValueError("C ABI local resume mismatch")
    for start, delta, duration, expected in [
        (top - 1, 20, -1, top), (100, 10000, 850, 0),
        (-1, 10000, -1, 10000), (100, -top - 1, -1, 0),
    ]:
        if seek(start, delta, duration) != expected:
            raise ValueError("C ABI seek mismatch")
    return [seek(r["baseMs"], r["deltaMs"], duration_ms(r)) for r in vectors]


def duration_ms(row):
    return -1 if row["durationMs"] is None else row["durationMs"]


def commands(data):
    for batch in data["sourceOrder"]:
        rows = [row[k] for row in batch["options"] for k in ("server", "latencyMs", "quality", "bitrate")]
        for p in batch["policies"]:
            yield ["rank", p["order"], p.get("pinned", "-"), p.get("preferred", "-"), *rows]
    for r in data["resumeMs"]:
        fresh = r["fresh"] or {}
        yield ["resume", int(r["resume"]), r["startMs"], r.get("carriedAtMs", "-"),
               fresh.get("ms", "-"), int(fresh.get("played", False)), fresh.get("atMs", "-")]
    for r in data["seekAndReport"]:
        yield ["seekwire", r["baseMs"], r["deltaMs"], duration_ms(r)]
    yield from data["sessionEvents"]
    yield from data["pendingStop"]


def main():
    verify = [sys.executable, "-B", str(VERIFY)]
    data = json.loads(subprocess.check_output([*verify, "--inputs"]))
    abi = check_abi(Path(sys.argv[1]), data["seekAndReport"])
    trace = "".join(" ".join(map(str, op)) + "\n" for op in commands(data))
    results = subprocess.check_output(
        ["cargo", "run", "--quiet", "--offline", "--locked", "--example", "replay"],
        cwd=CORE, text=True, input=trace, timeout=120,
    )
    sessions = {"stops": [], "advance": []}
    out = {k: [] for k in data}
    out["sessionEvents"] = sessions
    ranks = []
    for line in results.splitlines():
        op, *args = line.split()
        if op == "rank":
            ranks.append(args)
        elif op == "wire":
            ms, ticks, plex, seconds = args
            out["seekAndReport"].append(dict(positionMs=int(ms), embyTicks=int(ticks),
                jellyfinTicks=int(ticks), plexTime=plex, fnosTs=int(seconds)))
        elif op == "resume":
            out["resumeMs"].append(int(args[0]))
        elif op == "stop":
            generation, item, version, ms, ended = args
            sessions["stops"].append([int(generation), item, version, int(ms)])
            if ended == "true":
                sessions["advance"].append(int(generation))
        elif op == "pending":
            scope, item, revision, ms = args
            out["pendingStop"].append([scope, item, revision, int(ms)])
        else:
            raise ValueError("unexpected output: " + op)
    for batch in data["sourceOrder"]:
        n = len(batch["policies"])
        out["sourceOrder"].append(ranks[:n])
        del ranks[:n]
    if ranks or abi != [r["positionMs"] for r in out["seekAndReport"]]:
        raise ValueError("extra rank rows or C ABI differs from Rust")
    with tempfile.TemporaryDirectory() as folder:
        actual = Path(folder) / "actual.json"
        actual.write_text(json.dumps(out), encoding="utf-8")
        subprocess.run([*verify, "--actual", str(actual)], check=True)


if __name__ == "__main__":
    main()

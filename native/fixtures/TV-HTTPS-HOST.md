# TV HTTPS seek test host (Linux CI)

This host serves one synthetic Debug TV session. It binds to an ephemeral IPv4 loopback port and trusts nothing globally. The child process needs Python 3 and OpenSSL; the fixture uses the pinned [MP4](HTTPS-RANGE.md). No media account or externally reachable listener is involved.

```sh
python3 -B scripts/native/tv_https_fixture.py --timeout 120 >"$tmp/ready-and-summary.jsonl" &
fixture_pid=$!
# Wait for first JSON line: {"port": <host-port>, "cert": "<public root DER base64>"}
# On the test emulator only: adb -s "$serial" reverse --no-rebind tcp:<device-port> tcp:<host-port>
# Device port defaults to the same number; use --device-port if assigning a different one.
# Start instrumentation with -e vioraHttpsPort <device-port> -e vioraHttpsCert <cert>.
# Always remove the owned reverse and stop/reap the fixture, including on failure.
kill -TERM "$fixture_pid"
wait "$fixture_pid"
```

The fake API requires discovery → one login → credential-header-only metadata with auto-open disabled → exact, bounded Range requests. The test-only `POST /fixture/test/seek` (empty body) marks the moment before the instrumented seek. A passing summary requires a later range starting at byte 650,000 or above that was not previously served, no out-of-contract requests, and explicit shutdown before the deadline. Output reports counts and the qualifying byte offset, never the credentials, request targets or body. A passing host is not proof of decoding; the separate emulator assertions must also pass. No controlled listener or key material is needed by production builds.

The ephemeral CA and server certificate are valid from two minutes before issuance to one hour after issuance to tolerate brief emulator clock skew, without changing any clock or global trust store. Hostname/IP verification remains strict. A failed rehearsal with incoming TLS alerts emits only fixed alert-category counters to stderr. A generic peer certificate alert is not enough to tell whether the client rejected hostname, CA, or certificate validity.

## Read-only catalog fixture

Invoke the same host with `--catalog multi`, `--catalog empty`, or `--catalog failure`. The first readiness line and TLS, host, and login checks are unchanged. After one scoped Views call to the `films` library, `multi` returns two short pages with exact offsets 0 and 2 (three rows; two have the same title but different IDs). `empty` returns an explicit zero total and no rows at offset 0; `failure` returns HTTP 503 for the second page. These scenarios require the exact Emby targets emitted by the Rust ABI.

This mode rejects metadata, Range, seek, and write requests. A passing final report proves only that the expected browse requests reached the host; in `failure` the test client still must verify that a partial snapshot was not published. The summary reports only `catalog`, `views`, `pages`, `rows`, `terminal_status`, `rejected`, and `passed`. Decoder mode remains the default.

### Explicit catalog-to-player rehearsal

Use `--catalog playback` for one separate first-frame test: the same two catalog pages must finish before the one exact metadata-only POST for `film-tv`. Its first version is `clip-other` (`备用`); only the second, `clip-tv` (`标准`), may be read. The host requires at least one fully written authenticated Range starting at 0, at most 32 KiB per request, with each later range contributing new bytes. It never accepts the first version, a different account or item, repeated metadata, a replayed range, the seek marker, or progress/Stop.

The appended `metadata`, `media_ranges`, and `fresh_bytes` counters are only for this mode. `fresh_bytes` counts the union of served ranges, not bytes decoded by the app. Retain the separate TV assertions for choosing the exact version, the rendered frame, and Back/focus. The standalone decoder fixture remains the seek test.

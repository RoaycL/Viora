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

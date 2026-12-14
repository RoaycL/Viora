# Emby/Jellyfin playback transport: first fixture gate

This is a **test-only** .NET transport connected to the real Rust status/selection and progress-unit ABI. It only accepts loopback HTTP, uses synthetic request credentials, never follows redirects or retries a write, and is excluded from the Windows app build. Rust receives scalars, not URLs, tokens, JSON or video. The transport is **not** an app feature: no real server authentication, stream playback, Android integration or persistent reconciliation is claimed.

It covers exact selected version, missing versus confirmed-empty versions, duplicate and oversized responses, provider-level errors in HTTP 200, authorization, redirects, timeout, cancellation before and during I/O, and position conversion. The stop-write fixture records the new position but delays its acknowledgement until after the request deadline. The expected result is `Unknown`, with no automatic retry. It also rejects overflowing ticks before making a request.

From Linux at the repository root:

```sh
cargo build --release --locked --offline --manifest-path native/core/Cargo.toml
dotnet run --file native/windows/tests/VerifyEmbyPlayback.cs -- native/core/target/release/libviora_core.so
```

Before connecting the transport to production, reflect the stable client's server prefixes, headers, HTTPS/proxy policy, session binding and media identity, and add a playback path that renders an actual frame using each host's player. Use cancellable operation generations, then reconcile an unknown stop write before any resend. Check Android with the same cases. Next, use a persistently revisioned queue and re-read the server's progress; in-memory revision comparison alone cannot survive shutdown.

# Emby/Jellyfin playback transport: first fixture gate

This is a **test-only** .NET transport connected to the real Rust status/selection and progress-unit ABI. It only accepts loopback HTTP, uses synthetic request credentials, never follows redirects or retries a write, and is excluded from the Windows app build. Rust receives scalars, not URLs, tokens, JSON or video. The transport is **not** an app feature: no real server authentication, stream playback, Android integration or persistent reconciliation is claimed.

It covers a synthetic MP4 stream with verified full bytes and partial range (206), rejection of the wrong version, and missing versus confirmed-empty versions, duplicate and oversized responses, provider-level errors in HTTP 200, authorization, redirects, timeout, cancellation before and during I/O, and position conversion. The stop-write fixture records the new position but delays its acknowledgement until after the request deadline. The expected result is `Unknown`, with no automatic retry. It also rejects overflowing ticks before making a request.

From Linux at the repository root:

```sh
cargo build --release --locked --offline --manifest-path native/core/Cargo.toml
dotnet run --file native/windows/tests/VerifyEmbyPlayback.cs -- native/core/target/release/libviora_core.so native/fixtures/media/loopback.mp4
```

The scoped provider fixture also verifies stop and readback on the same synthetic
server. After a stop, a fresh login for the same account can read the saved
position using its own token and playback ticket. A different account on the same
server can select the same item but reads its own progress, not the first
account's. This tests the account boundary, not real-server persistence or a
physical-device handoff.

Before connecting the transport to production, reflect the stable client's server prefixes, headers, HTTPS/proxy policy, session binding and media identity, and add a playback path that renders an actual frame using each host's player. Use cancellable operation generations, then reconcile an unknown stop write before any resend. Check Android with the same cases. Next, use a persistently revisioned queue and re-read the server's progress; in-memory revision comparison alone cannot survive shutdown.


The committed 0.5 s clip is generated, not user media. The transport tests verify HTTP delivery; the platform probes below cover playback separately. Regenerate the reference with:
```sh
ffmpeg -f lavfi -i testsrc2=size=64x36:rate=12 -t 0.5 -c:v libx264 -threads 1 \
  -preset veryfast -pix_fmt yuv420p -movflags +faststart -an -map_metadata -1 loopback.mp4
```
Encoder versions may produce different bytes. If replacing the clip, update the test SHA after inspecting it.

## Android TV surface gate

The native PR workflow boots a disposable Android TV emulator and runs the
test APK against the debug application. The test launches the actual
`PlaybackActivity`, waits for Media3's first rendered frame, then samples the
`SurfaceView` with `PixelCopy` and rejects a blank image. The synthetic clip is
served inside the test on loopback; the release manifest does not add the debug
network permission. The runner accepts only an emulator and a positive result
from the instrumentation, never an empty test result. This does not establish
physical TV performance, WinUI rendering, remote-server account handling or
overall UI parity.

## Windows native frame probe

Run on Windows with .NET 10 from the repository root:

~~~powershell
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
cargo build --release --locked --offline --manifest-path native/core/Cargo.toml
dotnet run --project native/windows/tests/FrameProbe/FrameProbe.csproj -- native/core/target/release/viora_core.dll native/fixtures/media/loopback.mp4
~~~

If .NET 9 is already installed, use the optional MSBuild argument
~~~text
-p:VioraProbeRuntime=net9.0
~~~
before the two hyphens. For both synthetic providers, the probe signs in,
reads the library, selects a precise media version, and feeds only the returned
MP4 bytes into MediaPlayer via loopback. It requires a video-frame event per
provider. The probe also reports 250 ms, reauthenticates, reads the saved position
and requires a fresh player's
[SeekCompleted](https://learn.microsoft.com/uwp/api/windows.media.playback.mediaplaybacksession.seekcompleted)
event within 50 ms of that target before checking another frame.
Explicit zero starts at the beginning. Out-of-duration, missing, and stale
progress never issue a seek or report successful resume.
Windows' thumbnail decoder separately checks the identical fixture
for nonblank pixels. This does not test a visible WinUI window or a real
account, install the app, or expose a server beyond loopback.

The Windows native transport also exercises tokenless Emby/Jellyfin discovery
at `/System/Info/Public`. The Rust C boundary builds the exact relative target,
including the Emby suffix and reverse-proxy path. The isolated fixture verifies
both product identities and rejects redirects, invalid or oversized responses,
path separators encoded as data, timeouts and caller cancellation. This gate
only accepts HTTP on 127.0.0.1, does not attach credentials or save anything,
and does not enable connection from the server-draft UI.

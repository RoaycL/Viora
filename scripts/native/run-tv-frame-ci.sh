#!/usr/bin/env bash
# Runs only on an isolated GitHub Actions emulator; never accepts a device ID.
set -euo pipefail
if [[ ${GITHUB_ACTIONS:-} != true || -z ${RUNNER_TEMP:-} || ! -c /dev/kvm ]]; then
  echo "first_frame setup failed: CI runner with KVM required" >&2
  exit 1
fi
export ANDROID_SDK_ROOT="${ANDROID_HOME:?ANDROID_HOME missing}"
variant=${VIORA_TV_IMAGE:-android-tv}
case "$variant" in
  android-tv) port=5580 ;;
  google-tv) port=5582 ;;
  *) echo "first_frame setup failed: unsupported TV image" >&2; exit 1 ;;
esac
readonly_probe=${VIORA_TV_READONLY_LIBRARY_UI:-0}
case "$readonly_probe" in
  0|1) ;;
  *) echo "first_frame setup failed: invalid read-only Library probe selection" >&2; exit 1 ;;
esac
subtitle_shortcut_probe=${VIORA_TV_SUBTITLE_SHORTCUT:-0}
case "$subtitle_shortcut_probe" in
  0|1) ;;
  *) echo "first_frame setup failed: invalid subtitle shortcut probe selection" >&2; exit 1 ;;
esac
export ANDROID_AVD_HOME="$RUNNER_TEMP/viora-avd-$variant"
mkdir -p "$ANDROID_AVD_HOME"
sdk="$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager"
if [[ ! -x "$sdk" ]]; then
  # Google Android SDK repository metadata checksum for this pinned archive.
  tools="$RUNNER_TEMP/viora-commandline"
  mkdir -p "$tools"
  curl -fsSL --retry 3 -o "$tools/tools.zip" https://dl.google.com/android/repository/commandlinetools-linux-13114758_latest.zip
  printf '%s  %s\n' 5fdcc763663eefb86a5b8879697aa6088b041e70 "$tools/tools.zip" | sha1sum --check
  unzip -q "$tools/tools.zip" -d "$tools"
  sdk="$tools/cmdline-tools/bin/sdkmanager"
fi
image="system-images;android-36;$variant;x86_64"
{ yes || :; } | "$sdk" --sdk_root="$ANDROID_HOME" --licenses >/dev/null
"$sdk" --sdk_root="$ANDROID_HOME" "platform-tools" "build-tools;36.0.0" "emulator" "$image"
export PATH="$ANDROID_HOME/platform-tools:$ANDROID_HOME/emulator:$PATH"
sudo chmod a+rw /dev/kvm
# The system image selects software, not TV hardware. The generic AVD can
# boot with a handset-sized display even for android-tv and google-tv.
"$(dirname "$sdk")/avdmanager" create avd --force --name viora-test \
  --package "$image" --device tv_1080p </dev/null
serial="emulator-$port"
adb start-server
emulator -avd viora-test -port "$port" -no-window -no-audio -no-boot-anim \
  -no-snapshot -gpu swiftshader_indirect -accel on > "$RUNNER_TEMP/viora-emulator-$variant.log" 2>&1 &
pid=$!
cleanup() {
  local status=$? attempt
  # A wedged emulator console or process must not consume the whole CI job.
  if kill -0 "$pid" 2>/dev/null; then
    timeout --kill-after=2s 5s adb -s "$serial" emu kill >/dev/null 2>&1 || true
    kill -TERM "$pid" 2>/dev/null || true
    for ((attempt=0; attempt<10; attempt++)); do
      kill -0 "$pid" 2>/dev/null || break
      sleep 0.5
    done
    if kill -0 "$pid" 2>/dev/null; then
      echo "TV fixture: forcing hung emulator shutdown ($variant)" >&2
      kill -KILL "$pid" 2>/dev/null || true
      for ((attempt=0; attempt<6; attempt++)); do
        kill -0 "$pid" 2>/dev/null || break
        sleep 0.5
      done
    fi
  fi
  if kill -0 "$pid" 2>/dev/null; then
    echo "TV fixture: emulator did not exit after SIGKILL ($variant)" >&2
    if ((status == 0)); then exit 1; fi
  else
    wait "$pid" 2>/dev/null || true
  fi
}
trap cleanup EXIT
fail() {
  echo "first_frame setup failed: $1" >&2
  tail -60 "$RUNNER_TEMP/viora-emulator-$variant.log" >&2 || true
  exit "${2:-1}"
}
# Only pre-instrumentation emulator loss can be retried. App and install assertions stay fatal.
timeout 180 adb -s "$serial" wait-for-device || fail "ADB did not find emulator" 75
for ((i=0; i<90; i++)); do
  [[ $(adb -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r') == 1 ]] && break
  kill -0 "$pid" 2>/dev/null || fail "emulator exited early" 75
  sleep 2
done
[[ $(adb -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r') == 1 ]] || fail "boot timed out" 75
[[ $(adb -s "$serial" shell getprop ro.kernel.qemu | tr -d '\r') == 1 ]] || fail "target is not an emulator"
adb_tv() {
  local seconds=$1
  shift
  timeout "$seconds" adb -s "$serial" "$@"
}
# Boot completion alone does not prove Package Manager can serve an install.
wait_for_package_manager() {
  local attempt reply
  for ((attempt=0; attempt<20; attempt++)); do
    if reply=$(adb_tv 5 shell cmd package path android 2>&1) &&
       grep -q '^package:/' <<< "$reply"; then
      return 0
    fi
    kill -0 "$pid" 2>/dev/null || break
    sleep 2
  done
  printf 'Package Manager probe: %s\n' "${reply:-no response}" >&2
  fail "Package Manager did not become ready"
}
adb_disconnected() {
  local state
  state=$(adb_tv 8 get-state 2>&1) || true
  printf 'ADB state after %s: %s\n' "$1" "${state:-no response}" >&2
  grep -Eq "^(adb: )?(error: )?device (offline|'$serial' not found)$" <<< "$state"
}
# Package Manager can be ready while Window Manager is still starting.
# Only repeat read-only probes on the same boot; exit 255 alone is not a disconnect.
read_display_metric() {
  local metric=$1 attempt output rc
  for attempt in 1 2 3; do
    rc=0
    output=$(adb_tv 8 shell wm "$metric" 2>&1) || rc=$?
    if [[ $rc == 0 ]] && grep -Eq "^Physical $metric: " <<< "$output"; then
      printf '%s\n' "$output"
      return 0
    fi
    printf 'TV fixture: wm %s (attempt %s, exit %s): %s\n' \
      "$metric" "$attempt" "$rc" "${output:-no response}" >&2
    if adb_disconnected "wm $metric"; then
      fail "emulator disconnected before installation (wm $metric)" 75
    fi
    if [[ $attempt == 3 ]]; then break; fi
    case "$rc:$output" in
      0:|255:|*:*"Can't find service: window") sleep 2 ;;
      *) break ;;
    esac
  done
  fail "could not read display $metric"
}
install_apk() {
  local apk=$1 rc output
  if output=$(adb_tv 120 install "$apk" 2>&1); then
    printf '%s\n' "$output"
    return 0
  else
    rc=$?
  fi
  printf '%s\n' "$output" >&2
  printf 'APK install failed: %s (exit %s)\n' "${apk##*/}" "$rc" >&2
  # Some ADB versions omit the transport reason in install output; get-state is decisive.
  if adb_disconnected "failed install" && [[ "$rc" == 1 && "$output" != *INSTALL_FAILED_* ]]; then
    fail "emulator disconnected during APK installation before instrumentation" 75
  fi
  adb_tv 8 shell df -h /data >&2 || true
  adb_tv 8 logcat -d -t 120 -s PackageManager PackageInstaller installd AndroidRuntime >&2 || true
  fail "could not install ${apk##*/}"
}
wait_for_package_manager
echo "TV fixture: image=$image device=tv_1080p"
read_display_metric size
read_display_metric density
install_apk native/android-tv/app/build/outputs/apk/debug/app-debug.apk
install_apk native/android-tv/app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
display_state() {
  # Android 16 places mCurrentFocus/mFocusedApp in DisplayContent.dump(), not the windows list.
  timeout 8 adb -s "$serial" shell dumpsys -t 5 window displays
}
report_display_state() {
  local state
  state=$(display_state 2>&1) || true
  grep -E 'mCurrentFocus|mFocusedApp' <<< "$state" >&2 || {
    echo "No focus records in display dump; first lines:" >&2
    sed -n '1,15p' <<< "$state" >&2
  }
  timeout 8 adb -s "$serial" shell dumpsys -t 5 window policy |
    grep -Ei 'keyguard|mScreenOn' >&2 || true
  timeout 8 adb -s "$serial" shell dumpsys -t 5 power |
    grep -E 'mWakefulness=|Display Power:' >&2 || true
  timeout 8 adb -s "$serial" shell dumpsys -t 5 activity activities |
    grep -E 'topResumedActivity|mResumedActivity' >&2 || true
}
adb -s "$serial" shell input keyevent KEYCODE_WAKEUP
adb -s "$serial" shell svc power stayon true
# Match Android CTS: dismiss the non-secure keyguard on this fresh CI emulator explicitly.
adb -s "$serial" shell wm dismiss-keyguard
if [[ ${VIORA_TV_CATALOG_CAPTION_CONTROL:-0} == 1 ]]; then
  if [[ ${GITHUB_REPOSITORY:-} != RoaycL/Viora ||
        ${GITHUB_REF:-} != refs/heads/native/tv-catalog-caption-control ||
        ${GITHUB_EVENT_NAME:-} != push || ${RUNNER_ENVIRONMENT:-} != github-hosted ]]; then
    fail "catalog caption controls require their exact isolated hosted branch"
  fi
  caption_case() (
    trap - EXIT
    local mode=$1 work host_pid= media_port= cert= mapped=false
    work=$(mktemp -d "$RUNNER_TEMP/viora-catalog-caption-$variant-$mode.XXXXXX")
    clean_caption() {
      local status=$?
      trap - EXIT
      if [[ $mapped == true ]]; then
        adb_tv 5 reverse --remove "tcp:$media_port" >/dev/null || status=1
      fi
      if [[ -n $host_pid ]]; then
        kill -TERM "$host_pid" 2>/dev/null || true
        wait "$host_pid" || true
      fi
      exit "$status"
    }
    trap clean_caption EXIT
    python3 -u -B scripts/native/tv_https_fixture.py --timeout 120 \
      --catalog playback --verified --caption "$mode" > "$work/host.jsonl" 2> "$work/host.err" &
    host_pid=$!
    for ((i=0; i<50; i++)); do
      [[ -s "$work/host.jsonl" ]] && break
      kill -0 "$host_pid" 2>/dev/null || break
      sleep 0.2
    done
    if ! read -r media_port cert < <(python3 - "$work/host.jsonl" <<'PY'
import base64
import json
import sys

with open(sys.argv[1], encoding='ascii') as report:
    ready = json.loads(report.readline(12_000))
port, cert = ready['port'], ready['cert']
assert type(port) is int and 1024 <= port <= 65535
assert type(cert) is str and 0 < len(cert) <= 8192
assert base64.b64encode(base64.b64decode(cert, validate=True)).decode('ascii') == cert
print(port, cert)
PY
    ); then
      echo "Owned caption test server couldn't start ($variant $mode)" >&2
      exit 1
    fi
    adb_tv 5 reverse --no-rebind "tcp:$media_port" "tcp:$media_port"
    mapped=true
    local rc=0 host_rc=0
    adb_tv 90 shell am instrument --user 0 -w -r -e httpsCaptionPhase "$mode" \
      -e vioraVerifiedLease 1 -e vioraHttpsPort "$media_port" -e vioraHttpsCert "$cert" \
      com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke \
      2>&1 | tr -d '\r' | tee "$work/instrument.txt" || rc=$?
    kill -TERM "$host_pid" 2>/dev/null || true
    wait "$host_pid" || host_rc=$?
    host_pid=
    if (( rc != 0 || host_rc != 0 )); then
      echo "Owned catalog caption failed ($variant $mode, Android $rc, host $host_rc)" >&2
      sed -n '2p' "$work/host.jsonl" >&2
      exit 1
    fi
    for expected in "viora_https_catalog_caption=$mode" 'viora_https_catalog_caption_video=passed' 'viora_https_catalog_focus=passed'; do
      [[ $(grep -Fxc "INSTRUMENTATION_RESULT: $expected" "$work/instrument.txt" || true) == 1 ]] || exit 1
    done
    [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$work/instrument.txt" || true) == 1 &&
       $(grep -c '^INSTRUMENTATION_CODE:' "$work/instrument.txt" || true) == 1 &&
       $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_native_smoke=failed' "$work/instrument.txt" || true) == 0 ]] || exit 1
    python3 - "$work/host.jsonl" "$mode" <<'PY'
import json
import sys

with open(sys.argv[1], encoding="ascii") as report:
    report.readline(12_000)
    summary = json.loads(report.readline(2048))
    assert not report.read(1)
assert summary["passed"] is True and summary["verified"] is True
assert summary["catalog"] == "playback" and summary["caption"] == sys.argv[2]
for key, value in {"rejected": 0, "views": 1, "pages": 2, "rows": 3, "terminal_status": 200,
                   "metadata": 1, "probes": 1, "captions": 1, "representation_size": 847_766}.items():
    assert type(summary[key]) is int and summary[key] == value
ranges, fresh = summary["media_ranges"], summary["fresh_bytes"]
assert type(ranges) is int and type(fresh) is int and 1 <= ranges <= fresh <= 847_766
print(f"VIORA_TV_HTTPS_CATALOG_CAPTION_HOST: {sys.argv[2]} exact version and verified MP4 bytes passed.")
PY
  )
  caption_case valid || exit 1
  caption_case malformed || exit 1
  exit 0
fi
# The test must own activity creation. Attaching to a pre-launched app kept
# window focus on Android TV 36 but produced no runner output before timeout.
out="$RUNNER_TEMP/viora-instrumentation-$variant.txt"
# Enable Back-only debug traces on the disposable CI emulator.
adb_tv 8 shell setprop log.tag.VioraBack DEBUG || echo "Unable to enable Back traces" >&2
instrument_rc=0
timeout 90 adb -s "$serial" shell am instrument -w -r \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
  tr -d '\r' | tee "$out" || instrument_rc=$?
if [[ $instrument_rc != 0 ]] ||
   ! grep -Fxq 'INSTRUMENTATION_RESULT: viora_native_smoke=passed' "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_RESULT: viora_range_transfer=passed' "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_RESULT: viora_download_controls=passed' "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_CODE: -1' "$out"; then
  echo "TV instrumentation did not pass (command exit $instrument_rc)" >&2
  report_display_state
  # A launcher in the post-test dumpsys alone says nothing about who received Back.
  adb_tv 8 logcat -b events -d -s input_focus wm_set_resumed_activity wm_on_paused_called wm_on_resume_called am_crash >&2 || true
  adb_tv 8 logcat -d -t 2000 -s VioraBack VioraTvSmoke ActivityManager ActivityTaskManager AndroidRuntime TestRunner VioraTV MediaCodec ExoPlayerImpl >&2 || true
  exit 1
fi
# Keep focus and crash events on passing runs too, to compare both images.
adb_tv 8 logcat -b events -d -s input_focus am_crash || true

# Use two instrumentation processes with the same app-private synthetic fixture.
# Activity recreation alone would leave process-local transfer state intact.
download_restart_fail() {
  printf 'TV download restart did not pass (%s): %s\n' "$variant" "$1" >&2
  adb_tv 8 logcat -d -t 300 -s VioraBack VioraTvSmoke AndroidRuntime TestRunner VioraTV >&2 || true
  exit 1
}
download_restart_phase() {
  local phase=$1 marker=$2 file=$3 rc=0
  shift 3
  adb_tv 40 shell am instrument -w -r -e downloadPhase "$phase" "$@" \
    com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
    tr -d '\r' | tee "$file" || rc=$?
  if [[ $rc != 0 ]] ||
     [[ $(grep -Fxc "INSTRUMENTATION_RESULT: $marker=passed" "$file" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$file" || true) != 1 ]]; then
    download_restart_fail "$phase phase (instrumentation exit $rc)"
  fi
}
download_phase_value() {
  local key=$1 file=$2
  local -a values=()
  mapfile -t values < <(sed -n "s/^INSTRUMENTATION_RESULT: ${key}=//p" "$file")
  if [[ ${#values[@]} == 1 ]]; then printf '%s\n' "${values[0]}"; fi
}
download_pause_out="$RUNNER_TEMP/viora-download-pause-$variant.txt"
download_resume_out="$RUNNER_TEMP/viora-download-resume-$variant.txt"
download_restart_phase pause viora_download_pause "$download_pause_out"
download_id=$(download_phase_value viora_download_id "$download_pause_out")
download_pause_pid=$(download_phase_value viora_download_pid "$download_pause_out")
if [[ ! $download_id =~ ^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$ ||
      ! $download_pause_pid =~ ^[1-9][0-9]*$ ]]; then
  download_restart_fail 'pause did not return exactly one fixture ID and PID'
fi
adb_tv 8 shell am force-stop com.viora.nativeplayer.tv ||
  download_restart_fail 'could not stop the test app'
download_restart_phase resume viora_download_restart "$download_resume_out" -e downloadId "$download_id"
download_resume_pid=$(download_phase_value viora_download_pid "$download_resume_out")
if [[ ! $download_resume_pid =~ ^[1-9][0-9]*$ || $download_pause_pid == "$download_resume_pid" ]]; then
  download_restart_fail 'resume did not run in a different app process'
fi
printf 'TV download restart: pause and explicit resume passed in distinct app processes (%s).\n' "$variant"

# Keep cue verification separate from frame, relaunch, and provider handoff.
subtitle_out="$RUNNER_TEMP/viora-subtitle-$variant.txt"
subtitle_rc=0
adb_tv 45 shell am instrument -w -r -e subtitlePhase verify \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
  tr -d '\r' | tee "$subtitle_out" || subtitle_rc=$?
if [[ $subtitle_rc != 0 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_default_subtitle=passed' "$subtitle_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$subtitle_out" || true) != 1 ]]; then
  printf 'TV default subtitle check failed (%s, instrumentation exit %s)\n' "$variant" "$subtitle_rc" >&2
  report_display_state
  adb_tv 8 logcat -d -t 300 -s VioraTvSmoke AndroidRuntime TestRunner VioraTV MediaCodec ExoPlayerImpl >&2 || true
  exit 1
fi
printf 'TV default subtitles: track selection and cues passed (%s).\n' "$variant"

audio_out="$RUNNER_TEMP/viora-audio-$variant.txt"
audio_rc=0
adb_tv 45 shell am instrument -w -r -e audioPhase verify \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
  tr -d '\r' | tee "$audio_out" || audio_rc=$?
if [[ $audio_rc != 0 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_audio_switch=passed' "$audio_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$audio_out" || true) != 1 ]]; then
  printf 'TV audio track switch failed (%s, instrumentation exit %s)\n' "$variant" "$audio_rc" >&2
  report_display_state
  adb_tv 8 logcat -d -t 300 -s VioraTvSmoke AndroidRuntime TestRunner VioraTV MediaCodec ExoPlayerImpl >&2 || true
  exit 1
fi
printf 'TV manual audio tracks: selection and source reset passed (%s).\n' "$variant"

search_out="$RUNNER_TEMP/viora-search-$variant.txt"
search_rc=0
adb_tv 45 shell am instrument -w -r -e searchPhase verify \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
  tr -d '\r' | tee "$search_out" || search_rc=$?
if [[ $search_rc != 0 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_catalog_search=passed' "$search_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_search_playback=passed' "$search_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$search_out" || true) != 1 ]]; then
  printf 'TV catalog search failed (%s, instrumentation exit %s)\n' "$variant" "$search_rc" >&2
  report_display_state
  adb_tv 8 logcat -d -t 300 -s VioraTvSmoke AndroidRuntime TestRunner VioraTV >&2 || true
  exit 1
fi
printf 'TV catalog search: explicit submit and second-page result passed (%s).\n' "$variant"
printf 'TV search playback: selected result, video frame and return focus passed (%s).\n' "$variant"

# The C# transport and TV instrumentation share one host-side loopback fixture.
# A failed handoff must never propagate the pre-install reboot signal (75).
handoff="$RUNNER_TEMP/viora-handoff-$variant.txt"
handoff_rc=0
timeout --kill-after=10s 180s dotnet run --file native/windows/tests/VerifyEmbyPlayback.cs -- \
  native/core/target/release/libviora_core.so native/fixtures/media/loopback.mp4 --handoff "$serial" |
  tee "$handoff" || handoff_rc=$?
if [[ $handoff_rc != 0 ]] ||
   ! grep -Fxq 'VIORA_HANDOFF: Windows 250 ms -> TV 175 ms -> Windows; other account 375 ms unchanged.' "$handoff"; then
  echo "Provider handoff did not pass ($variant, command exit $handoff_rc)" >&2
  exit 1
fi

# Separate modes: a true native seek, then catalog selection and focus.
# The host independently witnesses authenticated bytes in each phase.
verify_https_phase() (
  trap - EXIT
  local mode=$1 profile=$2 scenario=${3:-} work host_pid= media_port= cert= mapped=false
  local phase phase_value=verify deadline first second verified_marker=
  local -a host_args=() instrument_args=()
  case "$mode" in
    decode)
      phase=httpsDecodePhase
      deadline=75
      first=viora_https_decode=passed
      second=viora_https_seek=passed
      ;;
    catalog)
      phase=httpsCatalogPhase
      deadline=90
      first=viora_https_catalog_playback=passed
      second=viora_https_catalog_focus=passed
      host_args=(--catalog playback)
      ;;
    resume)
      phase=httpsResumePhase
      phase_value=$scenario
      deadline=90
      first=viora_https_resume=$scenario
      second=viora_https_resume_focus=passed
      host_args=(--catalog playback --resume "$scenario")
      ;;
    *) exit 1 ;;
  esac
  case "$profile" in
    fixed) ;;
    verified)
      host_args+=(--verified)
      instrument_args+=(-e vioraVerifiedLease 1)
      case "$mode" in
        decode) verified_marker=viora_https_verified_lease=decoder ;;
        catalog) verified_marker=viora_https_verified_lease=catalog ;;
        resume)
          case "$scenario" in
            continue) verified_marker=viora_https_resume_outcome=seek-rendered ;;
            from-start) verified_marker=viora_https_resume_outcome=head-rendered ;;
            zero) verified_marker=viora_https_resume_outcome=explicit-zero ;;
            unknown) verified_marker=viora_https_resume_outcome=no-progress ;;
            outside) verified_marker=viora_https_resume_outcome=out-of-bounds ;;
            unauthorized) verified_marker=viora_https_resume_outcome=auth-rejected ;;
            *) exit 1 ;;
          esac
          ;;
      esac
      ;;
    *) exit 1 ;;
  esac
  work=$(mktemp -d "$RUNNER_TEMP/viora-https-$mode-$profile-$variant.XXXXXX") || exit 1
  clean_https() {
    local status=$?
    trap - EXIT
    if [[ $mapped == true ]]; then
      adb_tv 5 reverse --remove "tcp:$media_port" >/dev/null || status=1
    fi
    if [[ -n $host_pid ]]; then
      kill -TERM "$host_pid" 2>/dev/null || true
      wait "$host_pid" || true
    fi
    exit "$status"
  }
  trap clean_https EXIT
  python3 -u -B scripts/native/tv_https_fixture.py --timeout 120 "${host_args[@]}" \
    >"$work/host.jsonl" 2>"$work/host.err" &
  host_pid=$!
  for ((i=0; i<50; i++)); do
    [[ -s "$work/host.jsonl" ]] && break
    kill -0 "$host_pid" 2>/dev/null || break
    sleep 0.2
  done
  if ! read -r media_port cert < <(python3 - "$work/host.jsonl" <<'PY'
import base64
import json
import sys

with open(sys.argv[1], encoding='ascii') as report:
    ready = json.loads(report.readline(12_000))
port, cert = ready['port'], ready['cert']
assert type(port) is int and 1 <= port <= 65535
assert type(cert) is str and 0 < len(cert) <= 8192
assert base64.b64encode(base64.b64decode(cert, validate=True)).decode('ascii') == cert
print(port, cert)
PY
  ); then
    echo "TV HTTPS fixture did not become ready ($variant)." >&2
    cat "$work/host.err" >&2
    exit 1
  fi
  adb_tv 5 reverse --no-rebind "tcp:$media_port" "tcp:$media_port" || exit 1
  mapped=true
  # Record clock offset for fixture certificate validity diagnostics, without
  # changing emulator time, trust stores, or criteria for a TLS pass.
  local runner_epoch emulator_epoch
  if runner_epoch=$(date +%s) &&
     emulator_epoch=$(adb_tv 5 shell date +%s | tr -d '\r') &&
     [[ $runner_epoch =~ ^[1-9][0-9]{9}$ && $emulator_epoch =~ ^[1-9][0-9]{9}$ ]]; then
    printf 'TV HTTPS fixture clock offset (emulator minus runner, %s): %d s.\n' \
      "$variant" "$((emulator_epoch - runner_epoch))"
  else
    printf 'TV HTTPS fixture clock offset unavailable (%s).\n' "$variant"
  fi
  local rc=0 host_rc=0
  adb_tv "$deadline" shell am instrument -w -r -e "$phase" "$phase_value" \
    -e vioraHttpsPort "$media_port" -e vioraHttpsCert "$cert" "${instrument_args[@]}" \
    com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
    tr -d '\r' | tee "$work/instrument.txt" || rc=$?
  # TERM asks the fixture to publish its verdict; its own deadline bounds wait.
  kill -TERM "$host_pid" 2>/dev/null || true
  wait "$host_pid" || host_rc=$?
  host_pid=
  if ((rc != 0 || host_rc != 0)) ||
     [[ $(grep -Fxc "INSTRUMENTATION_RESULT: $first" "$work/instrument.txt" || true) != 1 ]] ||
     [[ $(grep -Fxc "INSTRUMENTATION_RESULT: $second" "$work/instrument.txt" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$work/instrument.txt" || true) != 1 ]]; then
    echo "TV HTTPS fixture $mode failed ($variant, instrumentation $rc, host $host_rc)." >&2
    cat "$work/host.err" >&2
    sed -n '2p' "$work/host.jsonl" >&2
    adb_tv 8 logcat -d -t 200 -s VioraTvSmoke AndroidRuntime TestRunner VioraTV MediaCodec ExoPlayerImpl >&2 || true
    exit 1
  fi
  if [[ -n $verified_marker ]] &&
     [[ $(grep -Fxc "INSTRUMENTATION_RESULT: $verified_marker" "$work/instrument.txt" || true) != 1 ]]; then
    echo "TV HTTPS fixture $mode did not demonstrate a verified representation ($variant)." >&2
    exit 1
  fi
  python3 - "$work/host.jsonl" "$mode" "$profile" "$scenario" <<'PY' || exit 1
import json
import sys

with open(sys.argv[1], encoding='ascii') as report:
    report.readline(12_000)
    summary = json.loads(report.readline(2048))
    assert not report.read(1)
assert summary['passed'] is True
assert type(summary['rejected']) is int and summary['rejected'] == 0
verified = sys.argv[3] == 'verified'
representation_size = 847_766 if verified else 847_742
scenario = sys.argv[4]
if verified:
    probes = 0 if sys.argv[2] == 'resume' and scenario in {'zero', 'unknown', 'unauthorized'} else 1
    assert summary['verified'] is True
    assert type(summary['probes']) is int and summary['probes'] == probes
    assert type(summary['representation_size']) is int and summary['representation_size'] == representation_size
if sys.argv[2] == 'decode':
    assert summary['metadata_complete'] is True and summary['seek_marked'] is True
    assert all(type(summary[k]) is int for k in ('pre_seek_ranges', 'post_seek_ranges', 'seek_offset'))
    assert 0 < summary['pre_seek_ranges'] and 0 < summary['post_seek_ranges']
    assert 650_000 <= summary['seek_offset'] < representation_size
    print('VIORA_TV_HTTPS_HOST: fresh authenticated bytes after seek verified.')
elif sys.argv[2] == 'catalog':
    expected = {'views': 1, 'pages': 2, 'rows': 3, 'terminal_status': 200, 'metadata': 1}
    assert summary['catalog'] == 'playback'
    assert all(type(summary[k]) is int and summary[k] == v for k, v in expected.items())
    ranges, fresh = summary['media_ranges'], summary['fresh_bytes']
    assert type(ranges) is int and type(fresh) is int and 1 <= ranges <= fresh <= representation_size
    print('VIORA_TV_HTTPS_CATALOG_HOST: complete browsing, exact version and fresh authenticated bytes verified.')
elif sys.argv[2] == 'resume':
    assert verified and scenario in {'continue', 'from-start', 'zero', 'unknown', 'outside', 'unauthorized'}
    expected = {'views': 1, 'pages': 2, 'rows': 3, 'terminal_status': 200, 'metadata': 1}
    assert summary['catalog'] == 'playback' and summary['resume'] == scenario
    assert all(type(summary[k]) is int and summary[k] == v for k, v in expected.items())
    progress_count = 0 if scenario == 'from-start' else 1
    progress_status = None if not progress_count else (401 if scenario == 'unauthorized' else 200)
    assert type(summary['progress']) is int and summary['progress'] == progress_count
    assert summary['progress_status'] == progress_status
    ranges, fresh, high = summary['media_ranges'], summary['fresh_bytes'], summary['resume_high_range']
    assert type(ranges) is int and type(fresh) is int
    if probes:
        assert 1 <= ranges <= fresh <= representation_size
    else:
        assert ranges == 0 and fresh == 0
    if scenario == 'continue':
        assert type(high) is int and 650_000 <= high < representation_size
    else:
        assert high is None
    print(f'VIORA_TV_HTTPS_RESUME_HOST: exact read-only requests and media evidence verified ({scenario}).')
else:
    raise SystemExit('Unknown TV HTTPS phase')
PY
  if [[ $mode == resume ]]; then
    printf 'TV HTTPS resume: %s and return focus passed (%s).\n' "$scenario" "$variant"
  elif [[ $profile == verified ]]; then
    printf 'TV HTTPS verified representation: %s and independent host evidence passed (%s).\n' "$mode" "$variant"
  elif [[ $mode == decode ]]; then
    printf 'TV HTTPS media: native video frames before and after seek passed (%s).\n' "$variant"
  else
    printf 'TV HTTPS catalog: explicit version, native frame, and return focus passed (%s).\n' "$variant"
  fi
)
verify_https_phase decode fixed || exit 1
verify_https_phase catalog fixed || exit 1
verify_https_phase decode verified || exit 1
verify_https_phase catalog verified || exit 1
resume_rc=0
for scenario in continue from-start zero unknown outside unauthorized; do
  if ! verify_https_phase resume verified "$scenario"; then
    resume_rc=1
    break
  fi
done

# The prior synthetic scenarios may have written preview settings. Reset only the
# app installed above on this script's fresh, serial-scoped disposable CI emulator.
if [[ $(adb_tv 20 shell pm clear --user 0 com.viora.nativeplayer.tv | tr -d '\r') != 'Success' ]]; then
  echo "Could not reset the isolated TV settings fixture ($variant)." >&2
  exit 1
fi
import_out="$RUNNER_TEMP/viora-seek-import-$variant.txt"
import_rc=0
adb_tv 90 shell am instrument -w -r -e seekImportUiPhase verify \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
  tr -d '\r' | tee "$import_out" || import_rc=$?
if ((import_rc != 0)) ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_seek_import_ui=passed' "$import_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_seek_import_picker=mocked' "$import_out" || true) != 1 ]] ||
   [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$import_out" || true) != 1 ]]; then
  echo "TV seek import did not confirm cancel, apply and return focus with an injected document ($variant)." >&2
  exit 1
fi
printf 'TV seek import: cancel, confirmed save and focus passed with mocked picker (%s).\n' "$variant"
verify_provider_draft_ui() {
  local reset draft_out
  # A second fresh app profile belongs only to the offline drafts smoke. Do not
  # clear the test APK or accept an arbitrary target, and keep the prior logs.
  if ! reset=$(adb_tv 20 shell pm clear --user 0 com.viora.nativeplayer.tv | tr -d '\r') ||
     [[ $reset != 'Success' ]]; then
    echo "Could not reset the isolated TV provider draft fixture ($variant)." >&2
    return 1
  fi
  draft_out="$RUNNER_TEMP/viora-provider-draft-ui-$variant.txt"
  if ! adb_tv 90 shell am instrument -w -r -e providerDraftUiPhase verify \
      com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
      tr -d '\r' | tee "$draft_out"; then
    echo "TV offline provider draft instrumentation did not finish ($variant)." >&2
    return 1
  fi
  if [[ $(grep -c '^INSTRUMENTATION_RESULT: viora_provider_draft_ui=' "$draft_out" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_provider_draft_ui=passed' "$draft_out" || true) != 1 ]] ||
     [[ $(grep -c '^INSTRUMENTATION_CODE:' "$draft_out" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$draft_out" || true) != 1 ]] ||
     grep -Eq '^INSTRUMENTATION_(FAILED|ABORTED):' "$draft_out"; then
    echo "TV offline provider drafts did not prove exact identity, cancel and return focus ($variant)." >&2
    return 1
  fi
  printf 'TV offline provider drafts: duplicate identity, cancellation and return focus passed (%s).\n' "$variant"
}
draft_rc=0
verify_provider_draft_ui || draft_rc=$?
# The independent settings and draft evidence must not hide a playback failure.
if ((resume_rc != 0)); then
  echo "TV authenticated resume did not pass ($variant)." >&2
  exit "$resume_rc"
fi
verify_readonly_library_ui() {
  local out="$RUNNER_TEMP/viora-readonly-library-ui-$variant.txt"
  # No account, server, additional install or data reset. The test creates its
  # typed source inside the instrumentation process on this owned CI emulator.
  if ! adb_tv 45 shell am instrument -w -r -e readOnlyLibraryUiPhase verify \
      com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
      sed -e 's/\r$//' | tee "$out"; then
    echo "TV read-only Library instrumentation did not finish ($variant)." >&2
    return 1
  fi
  if [[ $(grep -Eic '^[[:space:]]*INSTRUMENTATION_(RESULT|CODE)' "$out" || true) != 2 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_readonly_library_ui=passed' "$out" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$out" || true) != 1 ]] ||
     grep -Eiq '^[[:space:]]*INSTRUMENTATION_(FAILED|ABORTED)' "$out"; then
    echo "TV read-only Library did not prove first-page ownership, no playback and Back focus ($variant)." >&2
    return 1
  fi
  printf 'TV read-only Library: default-off, exact selection and stale reply rejection passed (%s).\n' "$variant"
}
if ((draft_rc != 0)); then
  exit "$draft_rc"
fi
if [[ $readonly_probe == 1 ]]; then
  verify_readonly_library_ui
fi

subtitle_profile_is_unset() {
  local observed
  # run-as enters only this runner's debuggable user-0 app profile. Check one
  # path, never its contents; the test also uses CREATE_NEW and owns cleanup.
  local command='run-as com.viora.nativeplayer.tv --user 0 sh -c "test -d files && test -x files && test ! -e files/native_subtitle_v1 && test ! -L files/native_subtitle_v1 && echo VIORA_SUBTITLE_PREF_UNSET"'
  observed=$(adb_tv 8 shell "$command" 2>/dev/null | sed -e 's/\r$//') &&
    [[ $observed == VIORA_SUBTITLE_PREF_UNSET ]]
}

verify_subtitle_shortcut() {
  local out="$RUNNER_TEMP/viora-subtitle-shortcut-$variant.txt"
  if ! subtitle_profile_is_unset; then
    echo "TV keyboard C requires a pristine synthetic subtitle preference ($variant)." >&2
    return 1
  fi
  if ! adb_tv 60 shell am instrument --user 0 -w -r -e subtitleShortcutPhase verify \
      com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
      sed -e 's/\r$//' | tee "$out"; then
    echo "TV keyboard C instrumentation did not finish ($variant)." >&2
    return 1
  fi
  if [[ $(grep -Eic '^[[:space:]]*INSTRUMENTATION_(RESULT|CODE)' "$out" || true) != 2 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_RESULT: viora_subtitle_shortcut=passed' "$out" || true) != 1 ]] ||
     [[ $(grep -Fxc 'INSTRUMENTATION_CODE: -1' "$out" || true) != 1 ]] ||
     grep -Eiq '^[[:space:]]*INSTRUMENTATION_(FAILED|ABORTED)' "$out"; then
    echo "TV keyboard C did not prove native track, cue and focus behavior ($variant)." >&2
    return 1
  fi
  if ! subtitle_profile_is_unset; then
    echo "TV keyboard C left a synthetic subtitle preference behind ($variant)." >&2
    return 1
  fi
  printf 'TV keyboard C: subtitle tracks, Off, cues and native focus passed (%s).\n' "$variant"
}

# Appended after the existing checks. A new check must not hide prior failures
# or clear app data, and remains inactive unless the hosted runner opts in.
if [[ $subtitle_shortcut_probe == 1 ]]; then
  verify_subtitle_shortcut
fi

#!/usr/bin/env bash
# Runs only on an isolated GitHub Actions emulator; never accepts a device ID.
set -euo pipefail
if [[ ${GITHUB_ACTIONS:-} != true || -z ${RUNNER_TEMP:-} || ! -c /dev/kvm ]]; then
  echo "first_frame setup failed: CI runner with KVM required" >&2
  exit 1
fi
export ANDROID_SDK_ROOT="${ANDROID_HOME:?ANDROID_HOME missing}"
export ANDROID_AVD_HOME="$RUNNER_TEMP/viora-avd"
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
image='system-images;android-36;android-tv;x86_64'
{ yes || :; } | "$sdk" --sdk_root="$ANDROID_HOME" --licenses >/dev/null
"$sdk" --sdk_root="$ANDROID_HOME" "platform-tools" "emulator" "$image"
export PATH="$ANDROID_HOME/platform-tools:$ANDROID_HOME/emulator:$PATH"
sudo chmod a+rw /dev/kvm
printf 'no\n' | "$(dirname "$sdk")/avdmanager" create avd --force --name viora-test --package "$image"
serial=emulator-5580
adb start-server
emulator -avd viora-test -port 5580 -no-window -no-audio -no-boot-anim \
  -no-snapshot -gpu swiftshader_indirect -accel on > "$RUNNER_TEMP/viora-emulator.log" 2>&1 &
pid=$!
cleanup() {
  adb -s "$serial" emu kill >/dev/null 2>&1 || true
  kill "$pid" >/dev/null 2>&1 || true
}
trap cleanup EXIT
fail() {
  echo "first_frame setup failed: $1" >&2
  tail -60 "$RUNNER_TEMP/viora-emulator.log" >&2 || true
  exit 1
}
timeout 180 adb -s "$serial" wait-for-device || fail "ADB did not find emulator"
for ((i=0; i<90; i++)); do
  [[ $(adb -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r') == 1 ]] && break
  kill -0 "$pid" 2>/dev/null || fail "emulator exited early"
  sleep 2
done
[[ $(adb -s "$serial" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r') == 1 ]] || fail "boot timed out"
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
install_apk() {
  local apk=$1 rc
  if adb_tv 120 install "$apk"; then
    return 0
  else
    rc=$?
  fi
  printf 'APK install failed: %s (exit %s)\n' "${apk##*/}" "$rc" >&2
  adb_tv 8 get-state >&2 || true
  adb_tv 8 shell df -h /data >&2 || true
  adb_tv 8 logcat -d -t 120 -s PackageManager PackageInstaller installd AndroidRuntime >&2 || true
  fail "could not install ${apk##*/}"
}
wait_for_package_manager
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
if ! timeout 30 adb -s "$serial" shell am start -W -n com.viora.nativeplayer.tv/.MainActivity; then
  report_display_state
  fail "TV activity launch failed"
fi
# A resumed/focused app record alone is insufficient: D-pad events need its actual window.
focused=false
for ((i=0; i<30; i++)); do
  if state=$(display_state) &&
     grep -Eq '^[[:space:]]*mCurrentFocus=Window[{][^}]* com[.]viora[.]nativeplayer[.]tv/([.]|com[.]viora[.]nativeplayer[.]tv[.])MainActivity[}]' <<< "$state"; then
    focused=true
    break
  fi
  sleep 1
done
if [[ $focused != true ]]; then
  report_display_state
  fail "TV app did not get window focus before instrumentation"
fi
out="$RUNNER_TEMP/viora-instrumentation.txt"
# Preserve the foreground app process checked above. The default instrumentation
# launch restarts the target and can put the TV launcher back in front.
echo "TV app PID before instrumentation: $(adb -s "$serial" shell pidof com.viora.nativeplayer.tv | tr -d '\r')"
if ! timeout 90 adb -s "$serial" shell am instrument --no-restart -w -r \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke | tr -d '\r' | tee "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_RESULT: viora_native_smoke=passed' "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_CODE: -1' "$out"; then
  report_display_state
  adb -s "$serial" logcat -d -s VioraTV MediaCodec ExoPlayerImpl >&2 || true
  exit 1
fi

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
adb -s "$serial" shell input keyevent 82
adb -s "$serial" install native/android-tv/app/build/outputs/apk/debug/app-debug.apk
adb -s "$serial" install native/android-tv/app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk
out="$RUNNER_TEMP/viora-instrumentation.txt"
timeout 90 adb -s "$serial" shell am instrument -w -r \
  com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke | tr -d '\r' | tee "$out"
if ! grep -Fxq 'INSTRUMENTATION_RESULT: viora_native_smoke=passed' "$out" ||
   ! grep -Fxq 'INSTRUMENTATION_CODE: -1' "$out"; then
  adb -s "$serial" logcat -d -s VioraTV MediaCodec ExoPlayerImpl >&2 || true
  exit 1
fi

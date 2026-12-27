#!/usr/bin/env bash
# Installs the takeover package over the stable app on a running emulator and checks that a server
# comes along with its password, which the stable app keeps sealed in its credential store.
# Usage: tv-upgrade-check.sh <stable.apk> <takeover.apk>
set -euo pipefail
app=com.viora.viora
prefs=/data/data/$app/shared_prefs
trap 'echo "Upgrade check failed at line $LINENO" >&2; timeout 5 adb devices -l >&2 || true' ERR
open() { adb shell monkey -p $app -c android.intent.category.LEANBACK_LAUNCHER 1 || adb shell monkey -p $app 1; }

qemu=$(timeout 15 adb shell getprop ro.kernel.qemu | tr -d '\r')
if [[ "$qemu" != 1 ]]; then
  echo "Upgrade checks require a disposable Android emulator." >&2
  exit 1
fi
adb root
timeout 45 adb wait-for-device
sleep 2
test "$(adb shell id -u | tr -d '\r')" = 0 || { echo "This emulator image has no root"; exit 1; }
adb install -r -g "$1"
open || true
sleep 15
adb shell am force-stop $app

# A config as older stable versions wrote it, password in plain text and no device id yet: the stable
# app seals the password when it starts, so what the takeover package finds is the stable app's own work.
python3 - <<'PY'
import html, json
config = {"servers": [{"id": "ci1", "type": "jellyfin", "name": "CI", "username": "ci", "userId": "u1",
                       "password": "ci-secret-pw", "token": "ci-secret-token",
                       "lines": [{"id": "l1", "name": "", "url": "http://127.0.0.1:9"}]}]}
with open("prefs.xml", "w") as f:
    f.write("<?xml version='1.0' encoding='utf-8' standalone='yes' ?>\n<map>\n"
            f'    <string name="flutter.viora.config.v1">{html.escape(json.dumps(config))}</string>\n</map>\n')
PY
owner=$(adb shell stat -c %u /data/data/$app | tr -d '\r')
adb shell mkdir -p $prefs
adb push prefs.xml $prefs/FlutterSharedPreferences.xml
adb shell chown -R "$owner:$owner" $prefs
adb shell restorecon -R /data/data/$app
open
sleep 25
adb shell am force-stop $app
adb shell ls -l $prefs
if adb shell cat $prefs/FlutterSharedPreferences.xml | grep -q ci-secret; then
  echo "The stable app did not move the password to its credential store"; exit 1
fi
adb shell grep -c VGhpcyBpcyB0aGUgcHJlZml4 $prefs/FlutterSecureStorage.xml

adb logcat -c
adb install -r -g "$2"
adb shell dumpsys package $app | grep versionCode
# Launch exactly the component advertised by the phone launcher. The takeover
# keeps the old application ID while MainActivity lives in the native namespace.
adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER \
    -n "$app/com.viora.nativeplayer.tv.MainActivity"
sleep 15
timeout 45 adb logcat -d -s VioraEngine:V AndroidRuntime:E ActivityTaskManager:I \
  | grep -E 'stable|MobileActivity|EngineTvActivity|FATAL' | tee upgrade.txt
# One server, one password (the count of what was sealed), and none that has to be typed again.
grep -qE 'operation=stable_import outcome=done servers=1 credentials=1 missing=0($|[[:space:]])' upgrade.txt
if grep -qE '没能读出来|stable vault:|FATAL' upgrade.txt; then exit 1; fi
echo "Upgrade over the stable release: the server and its password came along." | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
python3 -B scripts/native/check_mobile_ui.py

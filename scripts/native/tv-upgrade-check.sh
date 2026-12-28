#!/usr/bin/env bash
# Installs the takeover package over the stable app on a running emulator and checks that a server
# comes along with its password, which the stable app keeps sealed in its credential store.
# Usage: tv-upgrade-check.sh <stable.apk> <takeover.apk>
set -euo pipefail
app=com.viora.viora
prefs=/data/data/$app/shared_prefs
trap 'echo "Upgrade check failed at line $LINENO" >&2; timeout 5 adb devices -l >&2 || true' ERR
start_legacy() {
  # A touch-only emulator can reject monkey before starting any activity.
  timeout 45 adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER \
    -n "$app/.MainActivity"
}

# adbd can disconnect during boot or close the socket before 'adb root' returns.
# Read back the identity after reconnecting, before touching the fixture or app.
prepare_emulator() {
  local attempt qemu user
  for attempt in 1 2 3 4 5; do
    if timeout 12 adb wait-for-device &&
       qemu=$(timeout 5 adb shell getprop ro.kernel.qemu | tr -d '\r'); then
      if [[ "$qemu" != 1 ]]; then
        echo "Upgrade checks require a disposable Android emulator." >&2
        return 1
      fi
      if user=$(timeout 5 adb shell id -u | tr -d '\r'); then
        if [[ "$user" == 0 ]]; then return 0; fi
        if (( attempt < 5 )); then
          timeout 10 adb root || echo "adb root disconnected; rechecking the emulator." >&2
        fi
      fi
    fi
    echo "Waiting for emulator root (attempt $attempt/5)" >&2
    if (( attempt < 5 )); then sleep 2; fi
  done
  echo "Disposable emulator unavailable or adbd did not restart as root." >&2
  return 1
}
prepare_emulator
adb shell input keyevent KEYCODE_WAKEUP
adb shell wm dismiss-keyguard
adb shell wm user-rotation lock 0
adb shell wm size 800x1680
adb shell wm density 300
timeout 180 adb install -r -g "$1"
start_legacy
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
            '    <boolean name="flutter.update.autoCheck" value="false" />\n'
            '    <string name="flutter.viora.manualSegments.v1">{"tmdb:movie:731":{"introEnd":2345}}</string>\n'
            f'    <string name="flutter.viora.config.v1">{html.escape(json.dumps(config))}</string>\n</map>\n')
PY
owner=$(adb shell stat -c %u /data/data/$app | tr -d '\r')
adb shell mkdir -p $prefs
adb push prefs.xml $prefs/FlutterSharedPreferences.xml
adb shell chown -R "$owner:$owner" $prefs
adb shell restorecon -R /data/data/$app
start_legacy
sleep 25
adb shell am force-stop $app
adb shell ls -l $prefs
if adb shell cat $prefs/FlutterSharedPreferences.xml | grep -q ci-secret; then
  echo "The stable app did not move the password to its credential store"; exit 1
fi
adb shell grep -c VGhpcyBpcyB0aGUgcHJlZml4 $prefs/FlutterSecureStorage.xml

# Seed a completed 0.17 download after the old client has finished writing its own state.
# The emulator has no real account. The internal fallback folder is one of the original paths.
python3 - <<'PY'
import base64, gzip, hashlib, json
from pathlib import Path
payload = gzip.decompress(base64.b64decode(Path("native/fixtures/https-range-sample.mp4.gz.b64").read_bytes()))
Path("offline.mp4").write_bytes(payload)
account = hashlib.sha256(b'["ci1","jellyfin","ci","u1"]').hexdigest()
Path("downloads.json").write_text(json.dumps([dict(
    account=account, server="ci1", state="done", received=len(payload), total=len(payload), pos=1234,
    path="/data/user/0/com.viora.viora/files/downloads/CI [731].mp4",
    item=dict(s="ci1", id="731", n="CI Offline", k=0, t="731"),
    source=dict(server="ci1", item="731", id="v1", duration=10000)
)]))
PY
files=/data/user/0/$app/files
adb shell mkdir -p "$files/downloads"
adb push downloads.json "$files/downloads.json"
adb push offline.mp4 "$files/downloads/CI [731].mp4"
adb shell "chown -R $owner:$owner '$files/downloads' '$files/downloads.json' && restorecon -R '$files'"

adb logcat -c
timeout 180 adb install -r -g "$2"
adb shell dumpsys package $app | grep versionCode
# Launch exactly the component advertised by the phone launcher. The takeover
# keeps the old application ID while MainActivity lives in the native namespace.
timeout 60 adb shell am start -W -a android.intent.action.MAIN -c android.intent.category.LAUNCHER \
    -n "$app/com.viora.nativeplayer.tv.MainActivity"
for attempt in {1..15}; do
  timeout 10 adb logcat -d -s VioraEngine:V AndroidRuntime:E ActivityTaskManager:I > launch.log
  if grep -Eq 'operation=stable_import|FATAL' launch.log; then break; fi
  sleep 2
done
grep -E 'stable|MobileActivity|EngineTvActivity|FATAL' launch.log | tee upgrade.txt
# One server, one password (the count of what was sealed), and none that has to be typed again.
grep -qE 'operation=stable_import outcome=done servers=1 credentials=1 missing=0($|[[:space:]])' upgrade.txt
if grep -qE '没能读出来|stable vault:|FATAL' upgrade.txt; then exit 1; fi
echo "Upgrade over the stable release: the server and its password came along." | tee -a "${GITHUB_STEP_SUMMARY:-/dev/null}"
python3 -B scripts/native/check_mobile_ui.py --migrated

# Stop the app before copying the synthetic database, including any pending WAL pages.
adb shell am force-stop "$app"
python3 - <<'PY'
import json, sqlite3, subprocess, tempfile
from pathlib import Path
with tempfile.TemporaryDirectory() as work:
    db = Path(work, "engine.sqlite")
    for suffix in ("", "-wal"):
        remote = "/data/user/0/com.viora.viora/files/engine.sqlite" + suffix
        if not suffix or subprocess.run(["adb", "shell", "test", "-f", remote]).returncode == 0:
            subprocess.run(["adb", "pull", remote, work], check=True)
    con = sqlite3.connect(db)
    try:
        assert con.execute("SELECT value FROM settings WHERE key='tv.stable_imported'").fetchone() == ("1",)
        assert con.execute("SELECT value FROM settings WHERE key='stable.localMedia.v1'").fetchone() == ("1",)
        assert con.execute("SELECT value FROM settings WHERE key='local.stable_import_pending'").fetchone() is None
        assert con.execute("SELECT value FROM settings WHERE key='local.auto_update'").fetchone() == ("0",)
        marks = con.execute("SELECT value FROM settings WHERE key='player.manualSegments'").fetchone()
        assert json.loads(marks[0])["tmdb:movie:731"]["introEnd"] == 2345
        assert con.execute("SELECT state, position_ms FROM downloads WHERE server_id='ci1'").fetchall() == [("done", 1234)]
        print("Upgrade preserved update opt-out, manual mark and completed download with playback position.")
    finally:
        con.close()
PY

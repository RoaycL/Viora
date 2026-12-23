#!/usr/bin/env bash
# Use the official boot + APK installation unchanged; exit before any original unrelated smoke launches.
set -euo pipefail
test "${GITHUB_ACTIONS:-}" = true
test "${RUNNER_ENVIRONMENT:-}" = github-hosted
case "${VIORA_TV_IMAGE:?}" in google-tv|android-tv) ;; *) exit 2;; esac
tmp="$RUNNER_TEMP/draft-clear-$VIORA_TV_IMAGE.sh"
awk '/^# The test must own activity creation\./ {print "# DIAGNOSTIC boot complete"; exit} {print}' scripts/native/run-tv-frame-ci.sh > "$tmp"
grep -qx '# DIAGNOSTIC boot complete' "$tmp"
grep -qx 'install_apk native/android-tv/app/build/outputs/apk/androidTest/debug/app-debug-androidTest.apk' "$tmp"
! grep -q 'am instrument' "$tmp"
cat >> "$tmp" <<'EOT'
all=0
sha256sum --check "$RUNNER_TEMP/compare-apks.sha256"
if [[ $variant = google-tv ]]; then widgets=(product plain); else widgets=(plain product); fi
for mode in normal cycle paced; do
  if [[ $mode != normal ]]; then
     adb_tv 8 shell settings --user 0 put secure show_ime_with_hard_keyboard 1
     [[ $(adb_tv 8 shell settings --user 0 get secure show_ime_with_hard_keyboard | tr -d '\r') = 1 ]] || exit 2
  fi
  for widget in "${widgets[@]}"; do
    echo "editor comparison: image=$variant arm=$widget mode=$mode"
    if ! reset=$(adb_tv 20 shell pm clear --user 0 com.viora.nativeplayer.tv | tr -d '\r') || [[ $reset != Success ]]; then
       echo "Fresh synthetic profile initialization failed" >&2; exit 2
    fi
    out="$RUNNER_TEMP/owned-compare-$variant-$mode-$widget.txt"; rc=0
    adb_tv 180 shell am instrument -w -r -e providerDraftUiPhase verify -e compareWidget "$widget" -e compareIme "$mode" \
       com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 | tr -d '\r' > "$out" || rc=$?
    if ! python3 .github/proofs/dec23-tv-control-accept.py "$out" "$widget" "$mode"; then
       # A failure during the untouched setup is not a result for the target second rename.
       if grep -Fq 'old synthetic label was not cleared' "$out"; then echo "original clear assertion failed"; fi
       if grep -Fq 'explicit comparison IME not shown' "$out"; then echo "explicit IME did not show"; fi
       if grep -Fq 'explicit comparison IME not hidden' "$out"; then echo "explicit IME did not hide"; fi
       all=1
    fi
    if [[ $rc != 0 ]]; then echo "instrumentation exit: $rc"; all=1; fi
  done
done
exit "$all"
EOT
bash "$tmp"

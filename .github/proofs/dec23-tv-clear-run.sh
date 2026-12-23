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
for mode in normal visible cycle; do
  echo "draft clear: image=$variant mode=$mode"
  if ! reset=$(adb_tv 20 shell pm clear --user 0 com.viora.nativeplayer.tv | tr -d '\r') || [[ "$reset" != Success ]]; then
    printf 'Unable to freshly initialize the disposable fixture\n' >&2; exit 2
  fi
  flag=0
  if [[ "$mode" != normal ]]; then
    flag=1; if [[ "$mode" = cycle ]]; then flag=2; fi
    adb_tv 8 shell settings --user 0 put secure show_ime_with_hard_keyboard 1
    [[ $(adb_tv 8 shell settings --user 0 get secure show_ime_with_hard_keyboard | tr -d '\r') = 1 ]] || exit 2
  fi
  out="$RUNNER_TEMP/draft-clear-$variant-$mode.txt"
  rc=0
  adb_tv 150 shell am instrument -w -r -e providerDraftUiPhase verify -e draftImeMode "$flag" com.viora.nativeplayer.tv.test/com.viora.nativeplayer.tv.NativePlaybackSmoke 2>&1 |
      tr -d '\r' > "$out" || rc=$?
  # Allowlisted evidence only: counts, selection lengths, focus flags, and names of assertions; no field text.
  grep -E '^INSTRUMENTATION_STATUS: viora_draft_(clear_evidence|ime_cycle)=' "$out" || :
  grep -F 'old synthetic label was not cleared' "$out" >/dev/null && echo 'Original five-second clear assertion failed' || :
  grep -F 'explicit-cycle IME was not shown on the native editor' "$out" >/dev/null && echo 'IME-open observation did not pass' || :
  grep -F 'explicit-cycle native focus/hidden IME not confirmed' "$out" >/dev/null && echo 'IME-dismiss observation did not pass' || :
  if ! python3 .github/proofs/dec23-tv-clear-accept.py "$out" "$mode"; then all=1; fi
  if [[ "$rc" != 0 ]]; then echo "instrumentation exit $rc"; all=1; fi
done
exit "$all"
EOT
bash "$tmp"

#!/usr/bin/env python3
"""Prepare transcript-only evidence for the stock C route, only on the exact isolated CI runner."""
import hashlib
import os
import pathlib
import subprocess
import sys

sha = '8a9f0a9577bb3ff1afa36408c406f801338c5cfc'
base = '4df30fa686b70852382ba8b73b1c6ab61e2cd094'
guard = {
    'GITHUB_ACTIONS': 'true', 'GITHUB_REPOSITORY': 'RoaycL/Viora',
    'RUNNER_ENVIRONMENT': 'github-hosted', 'RUNNER_OS': 'Linux',
    'GITHUB_EVENT_NAME': 'push', 'GITHUB_JOB': 'android36-stock-c-live-right',
    'GITHUB_REF': 'refs/heads/native/review-android36-stock-c-live-right-8a9f0a9',
}
if any(os.environ.get(k) != v for k, v in guard.items()) or len(sys.argv) != 2:
    raise SystemExit('Requires the approved paired hosted diagnostic.')
root = pathlib.Path(sys.argv[1]).resolve()
def git(*args):
    return subprocess.check_output(['git', '-C', str(root), *args], text=True).strip()
if git('rev-parse', 'HEAD') != sha or git('rev-parse', 'HEAD^') != base or git('status', '--porcelain'):
    raise SystemExit('The exact stock candidate was not clean.')
if git('rev-parse', 'HEAD:native/android-tv/app/src/main') != 'b03468e76e2519610c1ec2704cca6fd30631c6a7':
    raise SystemExit('Production native TV source must match the approved parent exactly.')
if git('diff', '--name-only', base, 'HEAD') != 'native/android-tv/app/src/androidTest/kotlin/com/viora/nativeplayer/tv/SubtitleShortcutSmoke.kt':
    raise SystemExit('The clean candidate must modify only the exact AndroidTest source.')

def verified(path, expected):
    obj = path.read_bytes()
    actual = hashlib.sha1(f'blob {len(obj)}\0'.encode() + obj).hexdigest()
    if actual != expected:
        raise SystemExit('Unexpected scoped input blob.')
    return obj.decode('utf-8')
def replace_once(text, old, new):
    if text.count(old) != 1:
        raise SystemExit('An exact, independently reviewed observation anchor changed.')
    return text.replace(old, new)

source = root / 'native/android-tv/app/src/androidTest/kotlin/com/viora/nativeplayer/tv/SubtitleShortcutSmoke.kt'
body = verified(source, '2ade12cae952226e500519261f53d39bf56975e3')
# Exact candidate behavior remains unchanged. Emit transcript-only markers after
# original assertions; the stock harness retains all its success requirements.
body = replace_once(body, """            val beforeGear = ui { player.trackSelectionParameters }
""", """            if (!validated) android.util.Log.i("VioraStockCRight",
                "VIORA_TV_STOCK_C_RIGHT phase=gear-reached downs=$downs rights=$rights")
            val beforeGear = ui { player.trackSelectionParameters }
""")
body = replace_once(body, """            await("existing Media3 popup closed") { !popup() }
""", """            await("existing Media3 popup closed") { !popup() }
            if (!validated) android.util.Log.i("VioraStockCRight",
                "VIORA_TV_STOCK_C_RIGHT phase=popup-and-c-isolation-complete downs=$downs rights=$rights")
""")
body = replace_once(body, """                        check(Files.readAllBytes(setting).contentEquals(saved)) { "C changed the persisted preset" }
""", """                        check(Files.readAllBytes(setting).contentEquals(saved)) { "C changed the persisted preset" }
                        if (!validated && !first) android.util.Log.i("VioraStockCRight",
                            "VIORA_TV_STOCK_C_RIGHT phase=reopen-off-preset-unchanged")
""")
source.write_text(body, encoding='utf-8')

scripts = root / 'scripts/native'
stock_host = verified(scripts / 'run-tv-frame-ci.sh', '3b0b4a17f32f56afce54bacd303606801a3316b9')
cut = 'out="$RUNNER_TEMP/viora-instrumentation-$variant.txt"'
start = 'subtitle_profile_is_unset() {'
end = '# Keep the positive validated-source and strict stock-source results independent.'
for anchor in (cut, start, end):
    if stock_host.count(anchor) != 1:
        raise SystemExit('The original stock CI runner block changed.')
if not stock_host.index(cut) < stock_host.index(start) < stock_host.index(end):
    raise SystemExit('Unexpected stock runner structure.')
prologue = stock_host[:stock_host.index(cut)]
# No provider, catalog, functional warm-up, validated C, or boot rerun is used.
stock_phase = stock_host[stock_host.index(start):stock_host.index(end)]
runner = prologue + stock_phase + """
# Original full CI established the app's default files directory before the
# stock runner verified it. Provision only the empty directory in this fresh
# owned app profile, without starting another phase or touching a preference.
adb_tv 8 shell 'run-as com.viora.nativeplayer.tv --user 0 mkdir -p files'
stock_rc=0
verify_subtitle_shortcut verify || stock_rc=$?
raw_route=$(adb_tv 8 logcat -d -v raw -s VioraStockCRight:I '*:S' | tr -d '\\r') || raw_route=''
while IFS= read -r line; do
    case "$line" in
        'VIORA_TV_STOCK_C_RIGHT phase=gear-reached downs='[0-4]' rights='[0-1]|\\
        'VIORA_TV_STOCK_C_RIGHT phase=popup-and-c-isolation-complete downs='[0-4]' rights='[0-1]|\\
        'VIORA_TV_STOCK_C_RIGHT phase=reopen-off-preset-unchanged')
            printf '%s variant=%s\\n' "$line" "$variant" ;;
    esac
done <<< "$raw_route"
printf 'VIORA_TV_STOCK_C_RESULT stock=%s variant=%s validated=not-run\\n' "$stock_rc" "$variant"
if ((stock_rc == 0)); then
    for marker in 'phase=gear-reached downs=3 rights=1' \\
        'phase=popup-and-c-isolation-complete downs=3 rights=1' 'phase=reopen-off-preset-unchanged'; do
        if [[ "$(grep -Fxc "VIORA_TV_STOCK_C_RIGHT $marker" <<< "$raw_route" || true)" != 1 ]]; then
            echo 'Evidence failed to witness the actual stock route on the unmodified acceptance predicates.' >&2
            exit 1
        fi
    done
fi
exit "$stock_rc"
"""
if runner.count('shell am instrument --user 0 -w -r -e subtitleShortcutPhase') != 1:
    raise SystemExit('Expected one stock instrumentation entry.')
if not runner.endswith('exit "$stock_rc"\n'):
    raise SystemExit('An original stock failure must remain a failing status.')
out = scripts / 'run-tv-stock-c-live-right.sh'
with out.open('x', encoding='utf-8') as output:
    output.write(runner)
if git('diff', '--name-only') != source.relative_to(root).as_posix():
    raise SystemExit('Only one temporary AndroidTest source may differ from the clean candidate.')

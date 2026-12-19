#!/usr/bin/env python3
"""Prepare observation-only stock C verification, only on the exact isolated CI runner."""
import hashlib
import os
import pathlib
import subprocess
import sys

sha = '4df30fa686b70852382ba8b73b1c6ab61e2cd094'
guard = {
    'GITHUB_ACTIONS': 'true', 'GITHUB_REPOSITORY': 'RoaycL/Viora',
    'RUNNER_ENVIRONMENT': 'github-hosted', 'RUNNER_OS': 'Linux',
    'GITHUB_EVENT_NAME': 'push', 'GITHUB_JOB': 'paired-stock-c-observer',
    'GITHUB_REF': 'refs/heads/native/review-tv36-stock-c-gear-neighbors-4df30fa',
}
if any(os.environ.get(k) != v for k, v in guard.items()) or len(sys.argv) != 2:
    raise SystemExit('Requires the approved paired hosted diagnostic.')
root = pathlib.Path(sys.argv[1]).resolve()
def git(*args):
    return subprocess.check_output(['git', '-C', str(root), *args], text=True).strip()
if git('rev-parse', 'HEAD') != sha or git('status', '--porcelain'):
    raise SystemExit('The exact stock candidate was not clean.')
if git('rev-parse', 'HEAD:native/android-tv') != '9fbea378ce787c4c80a93dc040c8f75538b0c32e':
    raise SystemExit('Wrong exact native TV source tree.')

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
body = verified(source, 'c3723d2a42ac333e9b8b8aa9da2016ee342d93e7')
body = replace_once(body, """            var rights = 0
            repeat(4) {
                val routeKey = ui {
""", """            var rights = 0
            var beforeFourthGeometry = "not-observed"
            var firstWaitGeometry: String? = null
            repeat(4) {
                val routeKey = ui {
                    if (!validated && it == 3) {
                        beforeFourthGeometry = stockGeometry(activity, video, player, gear)
                    }
""")
body = replace_once(body, """                "; downs=$downs rights=$rights slots=$route firstWait=$firstWait lastWait=$lastWait"
            }) {
                val reached = gear.isFocused && gear.isShown
""", """                if (!validated) {
                    val finalGeometry = runCatching { ui { stockGeometry(activity, video, player, gear) } }
                        .getOrDefault("unavailable")
                    emitStockGeometry(beforeFourthGeometry, firstWaitGeometry, finalGeometry)
                }
                "; downs=$downs rights=$rights slots=$route firstWait=$firstWait lastWait=$lastWait"
            }) {
                val reached = gear.isFocused && gear.isShown
                if (!validated && firstWaitGeometry == null) {
                    firstWaitGeometry = stockGeometry(activity, video, player, gear)
                }
""")
body = replace_once(body, """            val beforeGear = ui { player.trackSelectionParameters }
""", """            if (!validated) emitStockGeometry(beforeFourthGeometry, firstWaitGeometry, "reached")
            val beforeGear = ui { player.trackSelectionParameters }
""")
body = replace_once(body, """        // DOWN normally enters the controls; move horizontally only across the live CC/settings neighbor.
""", """        // Instrumentation observer only. Never requests focus or dispatches an event.
        private fun emitStockGeometry(before: String, first: String?, timeout: String) {
            android.util.Log.i("VioraStockCGear", "VIORA_TV_STOCK_C_GEAR point=before-fourth " + before)
            android.util.Log.i("VioraStockCGear", "VIORA_TV_STOCK_C_GEAR point=first-wait " + (first ?: "not-observed"))
            android.util.Log.i("VioraStockCGear", "VIORA_TV_STOCK_C_GEAR point=timeout-edge " + timeout)
        }

        private fun stockGeometry(activity: android.app.Activity, video: PlayerView, player: Player, gear: View) =
            runCatching {
                val window = activity.hasWindowFocus() && video.hasWindowFocus()
                val samePlayer = video.player === player
                val subtitle = video.findViewById<View>(androidx.media3.ui.R.id.exo_subtitle)
                val focused = video.findFocus()
                val subtitleFocused = subtitle != null && focused === subtitle && subtitle.isShown && subtitle.isFocused
                val facts = "window=" + window + " samePlayer=" + samePlayer +
                    " gearShown=" + gear.isShown + " gearFocused=" + gear.isFocused +
                    " gearFocusable=" + gear.isFocusable + " gearEnabled=" + gear.isEnabled +
                    " subtitleFocused=" + subtitleFocused
                if (!window || !samePlayer || !subtitleFocused || subtitle == null ||
                    subtitle.javaClass !== android.widget.ImageButton::class.java) {
                    return@runCatching facts + " standardPath=false right=not-observed down=not-observed"
                }
                val parents = setOf("android.widget.LinearLayout", "android.widget.FrameLayout",
                    "androidx.media3.ui.PlayerControlView", "androidx.media3.ui.PlayerView",
                    "androidx.media3.ui.AspectRatioFrameLayout", "com.android.internal.policy.DecorView")
                var ancestor = subtitle.parent
                var depth = 0
                while (ancestor is View && depth++ < 18) {
                    if (!parents.contains(ancestor.javaClass.name)) {
                        return@runCatching facts + " standardPath=false right=not-observed down=not-observed"
                    }
                    ancestor = ancestor.parent
                }
                if (ancestor?.javaClass?.name != "android.view.ViewRootImpl") {
                    return@runCatching facts + " standardPath=false right=not-observed down=not-observed"
                }
                fun role(neighbor: View?) = when {
                    neighbor == null -> "null"
                    neighbor === gear -> "gear"
                    neighbor === subtitle -> "current"
                    else -> "other"
                }
                val right = role(subtitle.focusSearch(View.FOCUS_RIGHT))
                val down = role(subtitle.focusSearch(View.FOCUS_DOWN))
                val unchanged = video.findFocus() === subtitle && subtitle.isFocused && !gear.isFocused &&
                    activity.hasWindowFocus() && video.hasWindowFocus() && video.player === player
                facts + " standardPath=true right=" + right + " down=" + down + " unchanged=" + unchanged
            }.getOrDefault("unavailable")

        // DOWN normally enters the controls; move horizontally only across the live CC/settings neighbor.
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
raw_gear=$(adb_tv 8 logcat -d -v raw -s VioraStockCGear:I '*:S' | tr -d '\\r') || raw_gear=''
for point in before-fourth first-wait timeout-edge; do
    line="$(grep -E "^VIORA_TV_STOCK_C_GEAR point=$point [A-Za-z0-9 =_-]+$" <<< "$raw_gear" || true)"
    if [[ -n "$line" && "$line" != *$'\\n'* ]]; then
        printf '%s variant=%s\\n' "$line" "$variant"
    else
        printf 'VIORA_TV_STOCK_C_GEAR point=%s unavailable variant=%s\\n' "$point" "$variant"
    fi
done
printf 'VIORA_TV_STOCK_C_RESULT stock=%s variant=%s validated=not-run\\n' "$stock_rc" "$variant"
exit "$stock_rc"
"""
if runner.count('shell am instrument --user 0 -w -r -e subtitleShortcutPhase') != 1:
    raise SystemExit('Expected one stock instrumentation entry.')
if not runner.endswith('exit "$stock_rc"\n'):
    raise SystemExit('The original stock verdict must remain the exit status.')
out = scripts / 'run-tv-stock-c-gear-observer.sh'
with out.open('x', encoding='utf-8') as output:
    output.write(runner)
if git('diff', '--name-only') != source.relative_to(root).as_posix():
    raise SystemExit('Only one temporary androidTest source may change.')

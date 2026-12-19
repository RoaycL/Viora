#!/usr/bin/env python3
"""Create verification-only code in the exact detached disposable Actions checkout."""
import os
import pathlib
import subprocess
import sys

ref = '7aed65bddcbe4af816c3fa35763982962fff993b'
branch = 'refs/heads/native/review-android36-verify-shell-milestones-7aed65b'
expected = {
    'GITHUB_ACTIONS': 'true',
    'GITHUB_REPOSITORY': 'RoaycL/Viora',
    'RUNNER_ENVIRONMENT': 'github-hosted',
    'RUNNER_OS': 'Linux',
    'GITHUB_EVENT_NAME': 'push',
    'GITHUB_JOB': 'android36-verify-shell-only',
    'GITHUB_REF': branch,
}
if any(os.environ.get(key) != value for key, value in expected.items()):
    raise SystemExit('Only the isolated synthetic Android TV job may prepare diagnostics.')
root = pathlib.Path(sys.argv[1]).resolve()
if (subprocess.check_output(['git', '-C', root, 'rev-parse', 'HEAD'], text=True).strip() != ref or
        subprocess.check_output(['git', '-C', root, 'status', '--porcelain'], text=True).strip()):
    raise SystemExit('Expected the exact clean fixture app and instrumentation checkout.')

def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError('A fixed verification anchor did not match.')
    return text.replace(old, new, 1)

java = root / 'native/android-tv/app/src/androidTest/java/com/viora/nativeplayer/tv/HttpsCatalogSmoke.java'
body = java.read_text(encoding='utf-8')
body = replace_once(body, '        var playback = new AtomicReference<Activity>();',
    '        final ConfirmObservation observation = shell == null ? null : new ConfirmObservation(shelf);\n'
    '        var playback = new AtomicReference<Activity>();')
before = '''                await(ins, () -> detail.hasWindowFocus() && focusedSlot(detail, 0, 1) &&
                        detail.hostedAuthWaiting(true) && text(detail.getCurrentFocus()).equals("确认使用合成账号登录"),
                        "verified service did not wait for explicit login");'''
after = '''                await(ins, () -> {
                    boolean ready = detail.hasWindowFocus() && focusedSlot(detail, 0, 1) &&
                            detail.hostedAuthWaiting(true) && text(detail.getCurrentFocus()).equals("确认使用合成账号登录");
                    if (ready) observation.beforeSecondCenter();
                    return ready;
                }, "verified service did not wait for explicit login");'''
body = replace_once(body, before, after)
before = '''            await(ins, () -> focusedSlot(shelf, 0, 1) && text(shelf.getCurrentFocus()).equals("测试电影"),
                    "catalog view did not gain D-pad focus");'''
after = '''            try {
                await(ins, () -> {
                    boolean ready = focusedSlot(shelf, 0, 1) && text(shelf.getCurrentFocus()).equals("测试电影");
                    if (observation != null) observation.sample(ready);
                    return ready;
                }, "catalog view did not gain D-pad focus");
            } finally {
                if (observation != null) observation.emit();
            }'''
body = replace_once(body, before, after)
observer = '''
    // AndroidTest-only observation: no callbacks are registered on production Views.
    // Sampling runs on the same existing await main-thread poll, after the original predicate.
    private static final class ConfirmObservation {
        private final Activity detail;
        private final java.lang.reflect.Field probe = field("hostedProbe");
        private final java.lang.reflect.Field epoch = field("quietEpoch");
        private final java.lang.reflect.Field busy = field("busy");
        private final java.lang.reflect.Field page = field("page");
        private long baseEpoch = -1;
        private boolean readable = true;
        private boolean baselineReady;
        private boolean probeConsumed;
        private boolean epochAdvanced;
        private boolean busySeen;
        private boolean rowAppeared;
        private boolean predicatePassed;
        private boolean windowLost;
        private boolean finishingSeen;
        private int polls;
        private int maxRows;
        private String lastPage = "unknown";
        private String lastStatus = "unknown";
        private String lastFocus = "none";

        ConfirmObservation(Activity detail) { this.detail = detail; }

        private static java.lang.reflect.Field field(String name) {
            try {
                var member = FixtureCatalogActivity.class.getDeclaredField(name);
                member.setAccessible(true);
                return member;
            } catch (ReflectiveOperationException | RuntimeException unavailable) {
                return null;
            }
        }

        void beforeSecondCenter() {
            baselineReady = true;
            if (epoch == null || probe == null || busy == null || page == null) {
                readable = false;
                return;
            }
            try {
                baseEpoch = ((Number) epoch.get(detail)).longValue();
            } catch (ReflectiveOperationException | RuntimeException unavailable) {
                readable = false;
            }
        }

        void sample(boolean originalPredicate) {
            polls++;
            predicatePassed |= originalPredicate;
            windowLost |= !detail.hasWindowFocus();
            finishingSeen |= detail.isFinishing() || detail.isDestroyed();
            var rows = list(detail);
            int count = rows == null ? 0 : rows.getChildCount();
            maxRows = Math.min(32, Math.max(maxRows, count));
            rowAppeared |= count > 0 && text(rows.getChildAt(0)).equals("测试电影");
            View focus = detail.getCurrentFocus();
            lastFocus = focus == null ? "none" : switch (text(focus)) {
                case "确认使用合成账号登录" -> "confirm";
                case "测试电影" -> "catalog-row";
                default -> "other";
            };
            android.widget.TextView status = detail.findViewById(R.id.status);
            lastStatus = status == null ? "missing" : switch (status.getText().toString()) {
                case "" -> "idle";
                case "正在读取…" -> "reading";
                case "读取失败，请返回后重新启动试验" -> "read-error";
                case "没有可选内容" -> "empty";
                default -> "other";
            };
            if (!readable) return;
            try {
                probeConsumed |= probe.get(detail) == null;
                epochAdvanced |= ((Number) epoch.get(detail)).longValue() > baseEpoch;
                busySeen |= busy.getBoolean(detail);
                Object rawPage = page.get(detail);
                lastPage = rawPage instanceof Enum<?> known ? switch (known.name()) {
                    case "VERIFY" -> "verify";
                    case "CONFIRM" -> "confirm";
                    case "VIEWS" -> "views";
                    default -> "other";
                } : "unknown";
            } catch (ReflectiveOperationException | RuntimeException unavailable) {
                readable = false;
            }
        }

        void emit() {
            android.util.Log.i("VioraCatalogMilestones", "VIORA_TV_VERIFY_SHELL_APP"
                    + " before_center=" + baselineReady + " private_observation=" + readable
                    + " probe_consumed=" + probeConsumed + " epoch_advanced=" + epochAdvanced
                    + " busy_seen=" + busySeen + " window_lost=" + windowLost
                    + " finishing=" + finishingSeen + " polls=" + polls + " max_rows=" + maxRows
                    + " expected_row_rendered=" + rowAppeared + " expected_row_focused=" + predicatePassed
                    + " last_page=" + lastPage + " last_status=" + lastStatus + " last_focus=" + lastFocus);
        }
    }


'''
body = replace_once(body, '    static LinearLayout list(Activity shelf) {',
    observer + '    static LinearLayout list(Activity shelf) {')
# The exact second-CENTER key path and the original deadline/poll interval must remain.
if (body.count('ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);') !=
        java.read_text(encoding='utf-8').count('ins.sendKeyDownUpSync(KeyEvent.KEYCODE_DPAD_CENTER);') or
        body.count('SystemClock.elapsedRealtime() + 15_000L') != 1 or
        body.count('SystemClock.sleep(35L)') != 1):
    raise ValueError('Original input or deadline no longer matches.')
java.write_text(body, encoding='utf-8')

scripts = root / 'scripts/native'
host = (scripts / 'tv_https_fixture.py').read_text(encoding='utf-8')
host = replace_once(host, '        self.terminal_status = None\n\n    def summary(self, stopped):',
    '        self.terminal_status = None\n        self.diag_incoming = [0, 0, 0]\n\n    def summary(self, stopped):')
host = replace_once(host, '        if self.path in (PUBLIC, LOGIN):\n            return super().dispatch()',
    '        category = 0 if self.path == PUBLIC else 1 if self.path == LOGIN else 2 if self.path == VIEWS else None\n'
    '        if category is not None:\n'
    '            counts = self.server.diag_incoming\n'
    '            counts[category] = min(16, counts[category] + 1)\n'
    '        if self.path in (PUBLIC, LOGIN):\n            return super().dispatch()')
host = replace_once(host, '                "terminal_status": self.terminal_status, "rejected": self.rejected}',
    '                "terminal_status": self.terminal_status, "rejected": self.rejected,\n'
    '                "diag_public_hits": self.diag_incoming[0], "diag_login_hits": self.diag_incoming[1],\n'
    '                "diag_views_hits": self.diag_incoming[2], "diag_public_accepted": self.phase >= 1,\n'
    '                "diag_login_accepted": self.phase >= 2, "diag_views_accepted": self.accepted > 0,\n'
    '                "diag_tls_alerts": min(32, sum(self.tls_alerts.values()))}')
new_host = scripts / 'tv_https_verify_shell_diagnostic.py'
with new_host.open('x', encoding='utf-8') as dst:
    dst.write(host)

ordinary = (scripts / 'run-tv-frame-ci.sh').read_text(encoding='utf-8')
bootstrap_cut = 'out="$RUNNER_TEMP/viora-instrumentation-$variant.txt"'
phase_start = 'verify_https_phase() ('
phase_cut = 'verify_https_phase decode fixed || exit 1'
for anchor in [bootstrap_cut, phase_start, phase_cut]:
    if ordinary.count(anchor) != 1:
        raise ValueError('The original isolated runner block changed.')
runner = (ordinary[:ordinary.index(bootstrap_cut)] +
          ordinary[ordinary.index(phase_start):ordinary.index(phase_cut)] +
          'verify_https_phase catalog verified\n')
runner = replace_once(runner, 'variant=${VIORA_TV_IMAGE:-android-tv}', 'variant=android-tv')
runner = replace_once(runner, 'curl -fsSL --retry 3', 'curl -fsSL')
runner = replace_once(runner, 'scripts/native/tv_https_fixture.py', 'scripts/native/tv_https_verify_shell_diagnostic.py')
runner = replace_once(runner, 'adb_tv 5 reverse --no-rebind "tcp:$media_port" "tcp:$media_port" || exit 1',
    'adb_tv 5 reverse --no-rebind "tcp:$media_port" "tcp:$media_port" >/dev/null || exit 1')
runner = replace_once(runner, r'''    tr -d '\r' | tee "$work/instrument.txt" || rc=$?''',
    r'''    tr -d '\r' >"$work/instrument.txt" || rc=$?''')
runner = replace_once(runner, '''  host_pid=
  if [[ $mode == caption ]] &&''', '''  host_pid=
  grep -E '^INSTRUMENTATION_(RESULT: viora_(https_catalog_(playback|focus|shell)=passed|https_verified_lease=catalog|native_smoke=failed)$|CODE: -?[0-9]+$)' "$work/instrument.txt" || true
  if grep -Fq 'catalog view did not gain D-pad focus' "$work/instrument.txt"; then
    echo 'VIORA_TV_VERIFY_SHELL_OUTCOME focus-predicate-timeout'
  fi
  adb_tv 8 logcat -d -v brief -s VioraCatalogMilestones:I '*:S' 2>/dev/null |
    grep -oE 'VIORA_TV_VERIFY_SHELL_APP (before_center|private_observation|probe_consumed|epoch_advanced|busy_seen|window_lost|finishing|polls|max_rows|expected_row_rendered|expected_row_focused|last_page|last_status|last_focus)=[a-z0-9-]+( (before_center|private_observation|probe_consumed|epoch_advanced|busy_seen|window_lost|finishing|polls|max_rows|expected_row_rendered|expected_row_focused|last_page|last_status|last_focus)=[a-z0-9-]+)*$' ||
    echo 'VIORA_TV_VERIFY_SHELL_APP observation=unavailable'
  python3 - "$work/host.jsonl" <<'DIAG'
import json
import sys
try:
    with open(sys.argv[1], encoding='ascii') as source:
        source.readline(12000)
        report = json.loads(source.readline(2048))
    keys = ('diag_public_hits', 'diag_login_hits', 'diag_views_hits', 'diag_public_accepted',
            'diag_login_accepted', 'diag_views_accepted', 'diag_tls_alerts', 'rejected')
    print('VIORA_TV_VERIFY_SHELL_HOST ' + json.dumps({k: report[k] for k in keys
        if type(report.get(k)) in (bool, int)}, separators=(',', ':')))
except (OSError, ValueError):
    print('VIORA_TV_VERIFY_SHELL_HOST observation=unavailable')
DIAG
  if [[ $mode == caption ]] &&''')
runner = replace_once(runner, '''    sed -n '2p' "$work/host.jsonl" >&2
    adb_tv 8 logcat -d -t 200 -s VioraTvSmoke AndroidRuntime TestRunner VioraTV MediaCodec ExoPlayerImpl >&2 || true
''', '')
runner = runner.replace('    cat "$work/host.err" >&2\n', '')
if runner.count('shell am instrument -w -r') != 1 or runner.splitlines()[-1] != 'verify_https_phase catalog verified':
    raise ValueError('Expected the single existing verify-shell invocation only.')
new_runner = scripts / 'run-tv-verify-shell-diagnostic.sh'
with new_runner.open('x', encoding='utf-8') as dst:
    dst.write(runner)
print('VIORA_TV_VERIFY_SHELL_PLAN exact-source test-only plus one existing catalog phase')

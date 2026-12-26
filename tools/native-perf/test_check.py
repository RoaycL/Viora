"""Synthetic examples only. Run this file with --fixture to print sample rows."""
import io
import json
from pathlib import Path
import subprocess
import sys
import unittest

import check


def fixture():
    for n in range(40):
        native = n % 4 in (1, 2)
        yield dict(kind="fixture", platform="windows", rig=1, clip=1, setup=1, launch="cold",
                   decoder="hardware", refreshMilliHz=60000, power="ac", meter="external", windowMs=60000,
                   sessionId=f"00000000-0000-4000-8000-{n:012x}", revision="bbbbbbb" if native else "aaaaaaa",
                   variant="native" if native else "flutter", engine="windows-media" if native else "mpv",
                   interactiveMs=700 if native else 800, focusMs=25 if native else 32,
                   firstFrameMs=200 if native else 250, idleCpuPct=4, playCpuPct=10,
                   idleGpuPct=3, playGpuPct=16, idleEnergyMj=600000, playEnergyMj=950000 if native else 1000000,
                   uiFrames=1200, jankyFrames=6, videoFrames=1440, droppedFrames=2, rebufferMs=0)


def data(rows):
    return io.BytesIO("\n".join(map(json.dumps, rows)).encode())


def playback(n):
    return [dict(operation="play", sessionId=f"00000000-0000-4000-8000-{n:012x}",
                 stage=s, elapsedMs=i*100, outcome="ok", errorCode=None, engine="media3")
            for i, s in enumerate(check.STAGES)]


class Gate(unittest.TestCase):
    def test_fixture_never_passes_and_tail_regression_is_not_hidden_by_median(self):
        rows = list(fixture())
        summary, code = check.compare(data(rows))
        self.assertEqual((summary["status"], code), ("fixture-only", 1))
        for i in (1, 2):
            rows[i]["firstFrameMs"] = 500
        summary, _ = check.compare(data(rows))
        self.assertEqual(summary["metrics"]["firstFrameMs"]["native"], {"median": 200, "p95": 500})
        self.assertEqual(summary["regressions"], ["firstFrameMs"])

    def test_incomparable_or_missing_evidence_is_not_a_speedup(self):
        for key, v in (("rig", 2), ("clip", 9), ("windowMs", 90000), ("launch", "warm"),
                       ("playEnergyMj", None), ("jankyFrames", 1201), ("idleCpuPct", True),
                       ("firstFrameMs", float("nan")), ("playGpuPct", float("inf")),
                       ("variant", "flutter"), ("decoder", "software"), ("setup", 3)):
            rows = list(fixture())
            rows[1][key] = v
            with self.subTest(key=key), self.assertRaises(ValueError):
                check.compare(data(rows))
        with self.assertRaises(ValueError):
            check.compare(data(list(fixture())[:-1]))

    def test_cancelled_session_cannot_claim_a_later_first_frame(self):
        a, b = playback(1), playback(2)
        a[2].update(outcome="cancelled", errorCode="CANCELLED")
        rows = a[:2] + b[:2] + [a[2]] + b[2:]
        report, code = check.events(data(rows))
        self.assertEqual((report["outcomes"], code), ({"prepare:CANCELLED": 1, "writeback:ok": 1}, 1))
        with self.assertRaises(ValueError):
            check.events(data(rows + [a[3]]))
        self.assertEqual(check.events(data(b[:3]))[0]["missingNextStage"], {"firstFrame": 1})

    def test_untrusted_fields_cannot_reappear_in_cli_output(self):
        from tempfile import TemporaryDirectory
        with TemporaryDirectory() as d:
            p = Path(d) / "private-path"
            for row in [b'{"secret":"private-value","secret":"again"}',
                        data([dict(playback(1)[0], token="private-value")]).getvalue(),
                        data([dict(playback(1)[0], engine="private-value")]).getvalue()]:
                p.write_bytes(row)
                result = subprocess.run([sys.executable, check.__file__, "events", str(p)], capture_output=True)
                self.assertEqual(result.returncode, 2)
                self.assertNotIn(b"private", result.stderr + result.stdout)


if __name__ == "__main__":
    if sys.argv[1:] == ["--fixture"]:
        for row in fixture():
            print(json.dumps(row))
    else:
        unittest.main()

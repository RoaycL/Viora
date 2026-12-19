import hashlib
import itertools
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

from plan_legacy_playback import InvalidPlan, MAX_BYTES, plan, read_snapshot

SCRIPT = Path(__file__).resolve().with_name("plan_legacy_playback.py")
FIXTURE = SCRIPT.parents[2] / "native/fixtures/legacy-playback-v1.json"


def config(**playback):
    return json.dumps({"version": 1, "playback": playback}).encode()


def invoke(*args):
    return subprocess.run([sys.executable, "-B", SCRIPT, *args], capture_output=True,
                          timeout=10, text=True)


class PlaybackDryRunTests(unittest.TestCase):
    def test_all_choices_map_to_native_keys_without_windows_buffer(self):
        for step, (index, name), size in itertools.product(
            [5, 10, 15, 30], enumerate(["auto", "zhHans", "zhHant", "en", "off"]),
            [64, 256, 512, 1024, 2048],
        ):
            result = plan(config(seekStepSeconds=step, subtitlePreference=name, bufferMb=size))
            self.assertEqual(result["windows"], {"seek-step-v1": step, "subtitle-v1": index})
            self.assertEqual(result["android-tv"], {
                "native_seek_step_v1": step, "native_subtitle_v1": index, "native_buffer_mib_v1": size,
            })

    def test_missing_is_not_default_and_explicit_auto_is_not_missing(self):
        result = plan(config(bufferMb=64))
        self.assertEqual(result["windows"], {})
        self.assertEqual(result["android-tv"], {"native_buffer_mib_v1": 64})
        self.assertEqual(plan(config(subtitlePreference="auto"))["windows"], {"subtitle-v1": 0})
        for data in [config(), config(autoFrameRate=True), b'{"version":1}', b'{"version":1,"playback":[]}']:
            with self.assertRaises(InvalidPlan):
                plan(data)

    def test_one_invalid_choice_rejects_even_otherwise_valid_plan(self):
        for field, values in {
            "seekStepSeconds": [None, True, 5.0, "10", -1, 0, 12, []],
            "subtitlePreference": [None, False, 0, "EN", "auto ", "", {}],
            "bufferMb": [None, True, 64.0, "256", 128, 4096, -1],
        }.items():
            for value in values:
                choices = {"seekStepSeconds": 5, "subtitlePreference": "off", "bufferMb": 64}
                choices[field] = value
                with self.subTest(field=field, value=value), self.assertRaises(InvalidPlan):
                    plan(config(**choices))

    def test_strict_v1_utf8_unique_keys_and_byte_bound(self):
        valid = config(seekStepSeconds=5)
        for bad in [b'{}', b'null', b'[]', b'{"viora.config.v1":"{}"}', valid + b'\xff',
                    valid + valid, b'[' * 2000 + b']' * 2000,
                    valid.replace(b'"version": 1', b'"version":1,"version":1'),
                    valid.replace(b'5', b'5,"seekStep\\u0053econds":30'),
                    valid.replace(b'5', b'5,"extra":{"x":1,"x":2}'),
                    valid.replace(b'5', b'5,"extra":NaN'),
                    valid.replace(b'5', b'5,"extra":1e999'),
                    valid.ljust(MAX_BYTES + 1)]:
            with self.assertRaises(InvalidPlan):
                plan(bad)
        for version in [True, None, 1.0, "1", 0, 2]:
            with self.assertRaises(InvalidPlan):
                plan(json.dumps({"version": version, "playback": {"seekStepSeconds": 5}}).encode())
        self.assertEqual(plan(valid.ljust(MAX_BYTES)), plan(valid))

    def test_file_and_diagnostics_never_copy_private_fields_or_paths(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "PRIVATE-name.json"
            data = json.loads(FIXTURE.read_bytes())
            data["servers"] = [{"password": "PRIVATE-secret"}]
            data["playback"]["PRIVATE-key"] = "PRIVATE-data"
            path.write_text(json.dumps(data), encoding="utf-8")
            digest = hashlib.sha256(path.read_bytes()).digest()
            result = invoke(path)
            self.assertEqual(result.returncode, 0)
            self.assertEqual(result.stderr, "")
            self.assertEqual(json.loads(result.stdout), {
                "dryRun": True,
                "windows": {"seek-step-v1": 15, "subtitle-v1": 2},
                "android-tv": {"native_seek_step_v1": 15, "native_subtitle_v1": 2, "native_buffer_mib_v1": 512},
                "skipped": {"otherConfigFields": 1, "otherPlaybackFields": 2},
            })
            self.assertEqual(hashlib.sha256(path.read_bytes()).digest(), digest)
            usage = "Usage: plan_legacy_playback.py SYNTHETIC_CONFIG.json"
            self.assert_rejected(usage)
            self.assert_rejected(usage, path, "--apply-PRIVATE")
            self.assert_rejected("expected_regular_file", root)
            self.assert_rejected("unreadable_input", root / "PRIVATE-missing")
            for bad, reason in [
                (config(seekStepSeconds=5, subtitlePreference="PRIVATE-value"), "invalid_subtitle"),
                (b'{"PRIVATE-key":', "invalid_utf8_json"), (b" " * (MAX_BYTES + 1), "exceeds_64_KiB"),
            ]:
                path.write_bytes(bad)
                self.assert_rejected(reason, path)
                self.assertEqual(path.read_bytes(), bad)
            self.assertEqual(list(root.iterdir()), [path])

    def test_path_replaced_during_read_is_not_a_stable_snapshot(self):
        with patch.object(Path, "lstat", side_effect=[FIXTURE.stat(), SCRIPT.stat()]):
            with self.assertRaisesRegex(InvalidPlan, "^input_changed$"):
                read_snapshot(FIXTURE)

    def test_rejects_link_instead_of_following_it(self):
        with tempfile.TemporaryDirectory() as directory:
            link = Path(directory) / "PRIVATE-link"
            try:
                link.symlink_to(FIXTURE)
            except (NotImplementedError, OSError):
                self.skipTest("No symlink permission")
            self.assert_rejected("expected_regular_file", link)

    def assert_rejected(self, reason, *args):
        result = invoke(*args)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(result.stdout, "")
        self.assertEqual(result.stderr, reason + "\n")


if __name__ == "__main__":
    unittest.main()

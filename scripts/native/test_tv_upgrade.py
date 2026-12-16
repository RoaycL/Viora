import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from verify_tv_upgrade import MAX_METADATA_BYTES, PREVIEW_APPLICATION_ID


SCRIPT = Path(__file__).with_name("verify_tv_upgrade.py")
SIGNERS = ["a" * 64, "b" * 64]


class TvPreviewUpgradeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.installed = Path(temp.name) / "installed.json"
        self.candidate = Path(temp.name) / "candidate.json"
        self.old = {"application_id": PREVIEW_APPLICATION_ID, "version_code": 2, "signer_sha256": SIGNERS}
        self.write(self.installed, self.old)
        self.new = {**self.old, "version_code": 3}

    @staticmethod
    def write(path, record):
        path.write_text(json.dumps(record), encoding="utf-8")

    def run_gate(self):
        return subprocess.run([sys.executable, "-B", str(SCRIPT), str(self.installed), str(self.candidate)],
                              capture_output=True, text=True, check=False)

    def reject(self, message):
        result = self.run_gate()
        self.assertEqual(result.returncode, 1, result)
        self.assertIn(message, result.stderr)
        self.assertEqual(result.stdout, "")

    def test_newer_preview_accepts_same_signers_in_any_order_and_case(self):
        self.write(self.candidate, {**self.new, "signer_sha256": [s.upper() for s in SIGNERS[::-1]]})
        result = self.run_gate()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("2 -> 3", result.stdout)
        self.assertIn("does not verify APK signatures", result.stdout)

    def test_matching_stable_ids_cannot_pass_and_candidate_cannot_take_stable_id(self):
        stable_id = "com.viora.viora"
        self.write(self.candidate, {**self.new, "application_id": stable_id})
        self.reject("Candidate preview: Expected the preview application ID")
        self.write(self.installed, {**self.old, "application_id": stable_id})
        self.reject("Installed preview: Expected the preview application ID")

    def test_equal_and_lower_version_codes_are_not_upgrades(self):
        for code in (1, 2):
            with self.subTest(code=code):
                self.write(self.candidate, {**self.new, "version_code": code})
                self.reject("must be greater than 2")

    def test_cannot_add_remove_or_replace_a_signer(self):
        for signers in (["a" * 64], [*SIGNERS, "c" * 64], ["a" * 64, "c" * 64]):
            with self.subTest(signers=signers):
                self.write(self.candidate, {**self.new, "signer_sha256": signers})
                self.reject("signer set differs")

    def test_invalid_metadata_fails_closed(self):
        for code in (False, 0, -1, 3.0, "3", 1 << 31):
            with self.subTest(code=code):
                self.write(self.candidate, {**self.new, "version_code": code})
                self.reject("version_code must be an integer")
        for signers in ([], "a" * 64, ["x" * 64], ["a" * 63], [1]):
            with self.subTest(signers=signers):
                self.write(self.candidate, {**self.new, "signer_sha256": signers})
                self.reject("nonempty list of 64-digit")
        self.write(self.candidate, {**self.new, "signer_sha256": ["a" * 64, "A" * 64]})
        self.reject("duplicate fingerprint")
        self.write(self.candidate, {"application_id": PREVIEW_APPLICATION_ID, "version_code": 3})
        self.reject("must contain exactly")
        self.candidate.write_text(json.dumps(self.new)[:-1] + ', "version_code": 5}', encoding="utf-8")
        self.reject("duplicate JSON fields")
        self.candidate.write_bytes(json.dumps(self.new).encode() + b" " * MAX_METADATA_BYTES)
        self.reject("exceeds 16 KiB")


if __name__ == "__main__":
    unittest.main()

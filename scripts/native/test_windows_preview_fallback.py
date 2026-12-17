"""Pure file and packaging tests; no Windows desktop or real profiles."""
from contextlib import closing
from pathlib import Path
import sqlite3
import tempfile
import unittest

from verify_artifact import VIORA_WINDOWS_EXE, VIORA_WINDOWS_PRI, WINDOWS_XBF, check_artifact
from verify_windows_preview_fallback import (
    BASENAME, REJECTED_PRI, inventory, prepare, reject_candidate, tree_digest, verify_fallback,
)


class PreviewFallbackTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.stage, self.scratch, self.local, self.roaming = (
            self.root / name for name in ("known-good", "scratch", "Local", "Roaming")
        )
        for folder in (self.stage, self.scratch, self.local, self.roaming):
            folder.mkdir()
        files = {
            VIORA_WINDOWS_EXE: b"staged exe", VIORA_WINDOWS_PRI: b"project pri",
            "viora_core.dll": b"native", "resources.pri": b"unrelated index",
            **dict.fromkeys(WINDOWS_XBF, b"compiled xbf"),
            "Assets/fonts/default": b"unchanged nested parts",
        }
        for name, content in files.items():
            path = self.stage / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content)
        self.approved = inventory(self.stage)
        self.tree = tree_digest(self.approved)

    def args(self):
        return self.stage, self.scratch, self.local, self.roaming, self.tree

    def test_b_is_only_missing_pri_and_a_and_legacy_are_untouched(self):
        prepare(*self.args())
        prefs = self.roaming / "Viora/Viora/shared_preferences.json"
        original_prefs = prefs.read_bytes()
        db = self.roaming / "Viora/Viora/viora_index.db"
        original_db = db.read_bytes()
        with closing(sqlite3.connect(f"{db.as_uri()}?mode=ro", uri=True)) as connection:
            self.assertEqual(connection.execute("SELECT value FROM preview_fallback_canary").fetchone(),
                             ("only synthetic runner data",))

        reject_candidate(*self.args())
        candidate = self.scratch / BASENAME
        self.assertEqual(inventory(candidate), {name: digest for name, digest in self.approved.items()
                                                if name != VIORA_WINDOWS_PRI})
        self.assertEqual(check_artifact(candidate, "windows", VIORA_WINDOWS_EXE, require_rust=True), [REJECTED_PRI])
        self.assertTrue((candidate / "resources.pri").is_file())
        verify_fallback(*self.args())
        self.assertEqual(inventory(self.stage), self.approved)
        self.assertEqual(prefs.read_bytes(), original_prefs)
        self.assertEqual(db.read_bytes(), original_db)

    def test_prepare_never_overwrites_a_preexisting_stable_path(self):
        stable = self.local / "Programs/Viora/data/sentinel"
        stable.parent.mkdir(parents=True)
        stable.write_bytes(b"do not replace")
        with self.assertRaisesRegex(ValueError, "preexisting stable"):
            prepare(*self.args())
        self.assertEqual(stable.read_bytes(), b"do not replace")
        self.assertFalse((self.roaming / "Viora").exists())

    def test_a_changed_after_preflight_blocks_candidate_creation(self):
        prepare(*self.args())
        self.stage.joinpath(VIORA_WINDOWS_PRI).write_bytes(b"not the reviewed PRI")
        with self.assertRaisesRegex(ValueError, "approved tree SHA-256"):
            reject_candidate(*self.args())
        self.assertFalse((self.scratch / BASENAME).exists())

    def test_reopen_check_fails_on_changed_legacy_data_or_b(self):
        prepare(*self.args())
        reject_candidate(*self.args())
        prefs = self.roaming / "Viora/Viora/shared_preferences.json"
        original = prefs.read_bytes()
        prefs.write_bytes(b"changed on return")
        with self.assertRaisesRegex(ValueError, "canaries changed"):
            verify_fallback(*self.args())
        prefs.write_bytes(original)
        (self.scratch / BASENAME / "App.xbf").unlink()
        with self.assertRaisesRegex(ValueError, "exact sibling copy"):
            verify_fallback(*self.args())

    def test_no_b_admission_cannot_count_as_fallback(self):
        prepare(*self.args())
        with self.assertRaisesRegex(ValueError, "Missing exact B rejection"):
            verify_fallback(*self.args())


if __name__ == "__main__":
    unittest.main()

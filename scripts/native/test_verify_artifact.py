import tempfile
import unittest
from pathlib import Path
from zipfile import ZipFile

from verify_artifact import check_artifact


class PackagingTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)

    def zip(self, name, entries):
        path = self.root / name
        with ZipFile(path, "w") as output:
            for entry, content in entries.items():
                output.writestr(entry, content)
        return path

    def test_apk_must_have_dex_but_not_flutter_assets_or_engine(self):
        apk = {"AndroidManifest.xml": b"test", "classes.dex": b"test"}
        clean = self.zip("native.apk", apk)
        self.assertEqual(check_artifact(clean, "android-tv", ""), [])
        legacy = self.zip("legacy.apk", {**apk, "lib/arm64-v8a/libflutter.so": b"test",
                                         "assets/flutter_assets/AssetManifest.bin": b"test"})
        errors = check_artifact(legacy, "android-tv", "")
        self.assertEqual(sum("Flutter runtime marker" in error for error in errors), 2)
        empty = self.zip("empty.apk", {"AndroidManifest.xml": b"test", "classes.dex": b""})
        self.assertIn("DEX", check_artifact(empty, "android-tv", "")[0])

    def test_windows_requires_nonempty_named_binary_and_rejects_old_engine(self):
        exe = "Viora.Native.Windows.exe"
        app = self.root / "app"
        app.mkdir()
        (app / exe).write_bytes(b"test")
        self.assertEqual(check_artifact(app, "windows", exe), [])
        (app / "Flutter_Windows.DLL").touch()
        self.assertIn("Flutter runtime marker", check_artifact(app, "windows", exe)[0])
        incomplete = self.zip("legacy.zip", {"release/viora.exe": b"test"})
        self.assertIn(exe, check_artifact(incomplete, "windows", exe)[0])


if __name__ == "__main__":
    unittest.main()

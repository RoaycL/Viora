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

    def test_windows_rejects_mixed_native_and_stable_output(self):
        exe = "Viora.Native.Windows.exe"
        mixed = self.zip("mixed.zip", {f"app/{exe}": b"test", "app/viora_core.dll": b"test",
                                       r"legacy\VIORA.EXE": b""})
        self.assertEqual(check_artifact(mixed, "windows", exe, require_rust=True),
                         ["Native Windows output must not contain the stable installer's Viora.exe."])

    def test_rust_abi_libraries_must_be_nonempty_and_colocated(self):
        tv = {"AndroidManifest.xml": b"test", "classes.dex": b"test",
              "lib/arm64-v8a/libviora_core.so": b"test", "lib/armeabi-v7a/libviora_core.so": b"test",
              "lib/x86_64/libviora_core.so": b""}
        missing = self.zip("missing.apk", tv)
        self.assertEqual(check_artifact(missing, "android-tv", "", require_rust=True),
                         ["APK missing nonempty Viora Rust core for x86_64."])
        tv["lib/x86_64/libviora_core.so"] = b"test"
        self.assertEqual(check_artifact(self.zip("complete.apk", tv), "android-tv", "", require_rust=True), [])
        exe = "Viora.Native.Windows.exe"
        separated = self.zip("separated.zip", {f"app/{exe}": b"test", "viora_core.dll": b"test"})
        self.assertTrue(check_artifact(separated, "windows", exe, require_rust=True))
        together = self.zip("together.zip", {f"app/{exe}": b"test", "app/viora_core.dll": b"test"})
        self.assertEqual(check_artifact(together, "windows", exe, require_rust=True), [])


if __name__ == "__main__":
    unittest.main()

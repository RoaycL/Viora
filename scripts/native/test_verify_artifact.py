import stat
import tempfile
import unittest
from pathlib import Path
from zipfile import ZipFile, ZipInfo

from verify_artifact import VIORA_WINDOWS_EXE, VIORA_WINDOWS_PRI, WINDOWS_XBF, check_artifact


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
        for name in (*WINDOWS_XBF, VIORA_WINDOWS_PRI):
            (app / name).write_bytes(b"test")
        self.assertEqual(check_artifact(app, "windows", exe), [])
        (app / "Flutter_Windows.DLL").touch()
        self.assertIn("Flutter runtime marker", check_artifact(app, "windows", exe)[0])
        incomplete = self.zip("legacy.zip", {"release/viora.exe": b"test"})
        self.assertIn(exe, check_artifact(incomplete, "windows", exe)[0])

    def test_native_windows_directory_rejects_publish_missing_or_empty_xbf(self):
        app = self.root / "published"
        app.mkdir()
        (app / VIORA_WINDOWS_EXE).write_bytes(b"exe")
        (app / "viora_core.dll").write_bytes(b"rust")
        (app / VIORA_WINDOWS_PRI).write_bytes(b"pri")  # PRI is not a stand-in for XBFs.
        errors = check_artifact(app, "windows", VIORA_WINDOWS_EXE, require_rust=True)
        self.assertEqual(len(errors), 2)
        for xbf in WINDOWS_XBF:
            self.assertTrue(any(xbf in error for error in errors))
        (app / "App.xbf").write_bytes(b"app")
        (app / "PlayerWindow.xbf").touch()
        errors = check_artifact(app, "windows", VIORA_WINDOWS_EXE, require_rust=True)
        self.assertEqual(len(errors), 1)
        self.assertIn("PlayerWindow.xbf", errors[0])
        (app / "PlayerWindow.xbf").write_bytes(b"player")
        self.assertEqual(check_artifact(app, "windows", VIORA_WINDOWS_EXE, require_rust=True), [])
        (app / "backup").mkdir()
        (app / "backup" / "APP.XBF").write_bytes(b"wrong")
        self.assertIn("App.xbf", check_artifact(app, "windows", VIORA_WINDOWS_EXE)[0])

    def test_native_windows_rejects_the_xbf_complete_release_missing_its_project_pri(self):
        # The prior guard accepted this hosted Publish shape; its shell could not open.
        app = self.root / "publish"
        app.mkdir()
        members = {VIORA_WINDOWS_EXE: b"exe", "viora_core.dll": b"rust",
                   "resources.pri": b"unrelated-index", **dict.fromkeys(WINDOWS_XBF, b"xbf")}
        for name, data in members.items():
            (app / name).write_bytes(data)

        def check():
            return check_artifact(app, "windows", VIORA_WINDOWS_EXE, require_rust=True)

        expected = [f"WinUI stage must contain exactly one nonempty root file {VIORA_WINDOWS_PRI!r}, with no aliases."]
        self.assertEqual(check(), expected)
        pri = app / VIORA_WINDOWS_PRI
        pri.touch()
        self.assertEqual(check(), expected)
        pri.unlink()
        pri.mkdir()
        self.assertEqual(check(), expected)
        pri.rmdir()
        nested = app / "backup"
        nested.mkdir()
        (nested / VIORA_WINDOWS_PRI.lower()).write_bytes(b"nested")
        self.assertEqual(check(), expected)
        pri.write_bytes(b"project-index")
        self.assertEqual(check(), expected)  # A real root file does not excuse the duplicate.
        (nested / VIORA_WINDOWS_PRI.lower()).unlink()
        self.assertEqual(check(), [])

        for suffix in ("zip", "msix"):
            with self.subTest(suffix=suffix):
                cases = (
                    (members, expected),
                    ({**members, VIORA_WINDOWS_PRI: b"project-index"}, []),
                    ({**members, VIORA_WINDOWS_PRI: b"project-index",
                      f"backup/{VIORA_WINDOWS_PRI.lower()}": b"duplicate"}, expected),
                )
                for entries, errors in cases:
                    archive = self.zip(f"pri-stage.{suffix}", entries)
                    self.assertEqual(check_artifact(archive, "windows", VIORA_WINDOWS_EXE,
                                                    require_rust=True, require_winui_xbf=True), errors)

    def test_winui_archives_need_exact_root_members_when_requested(self):
        stage = {VIORA_WINDOWS_EXE: b"exe", VIORA_WINDOWS_PRI: b"pri", **dict.fromkeys(WINDOWS_XBF, b"xbf")}
        for suffix in ("zip", "msix"):
            with self.subTest(suffix=suffix):
                valid = self.zip(f"stage.{suffix}", stage)
                self.assertEqual(check_artifact(valid, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True), [])
        nested_exe = self.zip("nested-exe.zip", {**stage, f"backup/{VIORA_WINDOWS_EXE}": b"wrong"})
        self.assertIn(VIORA_WINDOWS_EXE, check_artifact(
            nested_exe, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])
        without_app = {k: v for k, v in stage.items() if k != "App.xbf"}
        for alias in ("app.xbf", "assets/App.xbf", "./App.xbf", "/App.xbf",
                      r"nested\App.xbf", "App.xbf.", "App.xbf:alternate", "C:App.xbf"):
            with self.subTest(alias=alias):
                replacement = self.zip("replacement.zip", {**without_app, alias: b"wrong"})
                self.assertIn("App.xbf", check_artifact(
                    replacement, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])
                duplicate = self.zip("duplicate.zip", {**stage, alias: b"wrong"})
                self.assertIn("App.xbf", check_artifact(
                    duplicate, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])
        for alias in ("App.xbf/", "APp.XBF/child"):
            with self.subTest(alias=alias):
                conflicting = self.zip("directory.zip", {**stage, alias: b""})
                self.assertIn("App.xbf", check_artifact(
                    conflicting, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])

    def test_winui_archives_reject_duplicate_members_and_symlink_placeholders(self):
        stage = {VIORA_WINDOWS_EXE: b"exe", VIORA_WINDOWS_PRI: b"pri", **dict.fromkeys(WINDOWS_XBF, b"xbf")}
        duplicate = self.zip("same-name.zip", stage)
        with ZipFile(duplicate, "a") as output:
            with self.assertWarns(UserWarning):
                output.writestr("App.xbf", b"second App XBF")
        self.assertIn("App.xbf", check_artifact(
            duplicate, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])
        link = ZipInfo("App.xbf")
        link.create_system = 3
        link.external_attr = (stat.S_IFLNK | 0o777) << 16
        archive = self.zip("link.zip", {k: v for k, v in stage.items() if k != "App.xbf"})
        with ZipFile(archive, "a") as output:
            output.writestr(link, b"not-the-app.xbf")
        self.assertIn("App.xbf", check_artifact(
            archive, "windows", VIORA_WINDOWS_EXE, require_winui_xbf=True)[0])

    def test_legacy_archive_and_custom_exe_remain_generic_without_opt_in(self):
        archive = self.zip("legacy-layout.zip", {f"folder/{VIORA_WINDOWS_EXE}": b"exe"})
        self.assertEqual(check_artifact(archive, "windows", VIORA_WINDOWS_EXE), [])
        app = self.root / "other"
        app.mkdir()
        (app / "Other.exe").write_bytes(b"exe")
        self.assertEqual(check_artifact(app, "windows", "Other.exe"), [])
        for xbf in WINDOWS_XBF:
            (app / xbf).write_bytes(b"xbf")
        self.assertEqual(check_artifact(app, "windows", "Other.exe", require_winui_xbf=True), [])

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

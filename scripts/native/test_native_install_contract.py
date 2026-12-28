"""Native production upgrades and side-by-side preview installs."""

import re
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

from verify_tv_upgrade import PREVIEW_APPLICATION_ID
from release_version import already_published, release_version


ROOT = Path(__file__).resolve().parents[2]
ANDROID = "{http://schemas.android.com/apk/res/android}"
LEANBACK = "android.software.leanback"
TV_LAUNCHER = "android.intent.category.LEANBACK_LAUNCHER"
MOBILE_LAUNCHER = "android.intent.category.LAUNCHER"


def launcher_categories(android_app):
    manifest = ET.parse(android_app / "src/main/AndroidManifest.xml").getroot()
    filters = manifest.findall("./application/*/intent-filter")
    launchers = {
        category.get(ANDROID + "name")
        for intent in filters
        if any(action.get(ANDROID + "name") == "android.intent.action.MAIN"
               for action in intent.findall("action"))
        for category in intent.findall("category")
    }
    leanback = manifest.find(f"./uses-feature[@{ANDROID}name='{LEANBACK}']")
    return launchers, None if leanback is None else leanback.get(ANDROID + "required")


class NativeInstallContractTests(unittest.TestCase):
    def test_stable_must_upgrade_the_last_native_beta_even_after_a_legacy_release(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)

            def git(*args):
                return subprocess.check_output(["git", *args], cwd=root, text=True).strip()

            git("init", "-q")
            git("tag", "v0.17.8", git("write-tree"))
            (root / "VERSION").write_text("0.17.9+85\n")
            (root / "release-channel").write_text("stable\n")
            git("add", "VERSION")
            git("tag", "beta-v0.17.9-beta4", git("write-tree"))
            tags = ["v0.17.8", "beta-v0.17.9-beta4"]
            release = release_version(root)
            for build in ("1", "85"):
                with self.assertRaisesRegex(ValueError, "must exceed 85 from beta-v0.17.9-beta4"):
                    already_published(root, dict(release, build=build), tags)
            self.assertFalse(already_published(root, dict(release, build="86"), tags))
            self.assertTrue(already_published(root, release, tags + ["v0.17.9"]))
            (root / "release-channel").write_text("beta5\n")
            self.assertTrue(already_published(root, release_version(root), ["v0.17.9"]))
            with self.assertRaisesRegex(ValueError, "Cannot verify release history"):
                already_published(root, release, ["v0.17.7"])

    def test_malformed_channel_does_not_silently_publish_a_stable_release(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / "VERSION").write_text("0.18.0+85\n")
            for channel, tag in [("beta12", "beta-v0.18.0-beta12"), ("stable", "v0.18.0")]:
                (root / "release-channel").write_text(channel)
                self.assertEqual(release_version(root)["tag"], tag)
            for channel in ("", "beta0", "bet a1", "stable\nbeta1"):
                (root / "release-channel").write_text(channel)
                with self.assertRaisesRegex(ValueError, "release-channel"):
                    release_version(root)

    def test_android_release_replaces_stable_and_preview_is_independent(self):
        app = ROOT / "native/android-tv/app"
        gradle = (app / "build.gradle.kts").read_text(encoding="utf-8")
        assignments = re.findall(r'(?m)^\s*applicationId\s*=\s*([^\n]+)', gradle)
        self.assertEqual(assignments, [f'if (stableIdentity) "com.viora.viora" else "{PREVIEW_APPLICATION_ID}"'])
        self.assertIn('releaseBuild || providers.gradleProperty("viora.stableIdentity").isPresent', gradle)
        self.assertIn('providers.gradleProperty("viora.release")', gradle)
        self.assertIn('null, "false" -> false', gradle)
        props = app.parent / "gradle.properties"
        if props.exists():
            self.assertNotRegex(props.read_text(), r"(?m)^\s*viora\.(release|stableIdentity)\s*=")
        launchers, leanback = launcher_categories(app)
        self.assertTrue({MOBILE_LAUNCHER, TV_LAUNCHER}.issubset(launchers))
        self.assertEqual(leanback, "false", "Do not exclude handhelds from updates.")

    def test_windows_installer_keeps_app_id_and_targets_published_exe(self):
        project = ROOT / "native/windows/Viora.Native.Windows.csproj"
        root = ET.parse(project)
        exe = (root.findtext("./PropertyGroup/AssemblyName") or project.stem) + ".exe"
        minimum = root.findtext("./PropertyGroup/TargetPlatformMinVersion").removesuffix(".0")
        installer = (project.parent / "installer/viora.iss").read_text(encoding="utf-8")
        self.assertIn("MinVersion=" + minimum, installer.splitlines())
        self.assertIn("AppId={{1E6A7C84-E0FD-473C-8D9B-D76936AB5E5B}", installer.splitlines())
        self.assertIn("UninstallDisplayIcon={app}\\" + exe, installer.splitlines())
        for section in ("Icons", "Run"):
            with self.subTest(section=section):
                body = re.search(rf"(?ms)^\[{section}\]\s*\n(.*?)(?=^\[|\Z)", installer)
                self.assertIsNotNone(body)
                destinations = re.findall(r'(?im)(?:^|;)\s*Filename:\s*"\{app\}\\([^"\\/]+\.exe)"',
                                          body.group(1))
                self.assertEqual(set(destinations), {exe})
        self.assertNotIn(r'Type: filesandordirs; Name: "{app}\data"', installer)


if __name__ == "__main__":
    unittest.main()

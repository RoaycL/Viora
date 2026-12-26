"""Source-level guard for the preview's side-by-side install contract (v1)."""

import re
import unittest
import xml.etree.ElementTree as ET
from pathlib import Path

from verify_tv_upgrade import PREVIEW_APPLICATION_ID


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
    def application_id(self, android_app):
        """The ID of the default build. Only the TV app may have a second one, behind its opt-in flag."""
        gradle = (android_app / "build.gradle.kts").read_text(encoding="utf-8")
        assignments = re.findall(r"(?m)^\s*applicationId\s*=\s*([^\n]+)", gradle)
        self.assertEqual(len(assignments), 1, "Recheck the package IDs for all variants.")
        takeover = re.fullmatch(r'if \(stableIdentity\) "com\.viora\.viora" else ("[^"]+")', assignments[0].strip())
        if takeover:
            # The package that upgrades the stable app on TVs is only built when asked for by name.
            self.assertEqual(
                re.findall(r"(?m)^\s*va[lr] stableIdentity\b.*$", gradle),
                ['val stableIdentity = providers.gradleProperty("viora.stableIdentity").isPresent'],
            )
            self.assertFalse(any("viora.stableIdentity" in line for line in self.gradle_properties()),
                             "The takeover build must stay opt-in.")
            assignments = [takeover.group(1)]
        match = re.fullmatch(r'\s*"([A-Za-z][\w]*(?:\.[A-Za-z][\w]*)+)"\s*(?://.*)?',
                             assignments[0], flags=re.ASCII)
        self.assertIsNotNone(match, "The source check requires a literal applicationId.")
        return match.group(1)

    def gradle_properties(self):
        path = ROOT / "native/android-tv/gradle.properties"
        return path.read_text(encoding="utf-8").splitlines() if path.is_file() else []

    def test_native_android_shares_both_launchers_but_keeps_a_separate_preview_id(self):
        stable = ROOT / "android/app"
        native = ROOT / "native/android-tv/app"
        stable_id = self.application_id(stable)
        self.assertEqual(stable_id, "com.viora.viora", "Changing the stable ID breaks updates.")
        native_id = self.application_id(native)
        self.assertNotEqual(native_id, stable_id,
                            "A default TV build must not take the stable Android package ID.")
        self.assertEqual(native_id, PREVIEW_APPLICATION_ID,
                         "Changing the preview ID prevents upgrading installed previews.")

        stable_launchers, stable_leanback = launcher_categories(stable)
        self.assertTrue({MOBILE_LAUNCHER, TV_LAUNCHER}.issubset(stable_launchers))
        self.assertEqual(stable_leanback, "false", "Keep the stable app installable without Leanback.")
        native_launchers, native_leanback = launcher_categories(native)
        self.assertIn(TV_LAUNCHER, native_launchers)
        self.assertIn(MOBILE_LAUNCHER, native_launchers)
        self.assertEqual(native_leanback, "false", "Phones and tablets do not require Leanback.")

    def test_windows_native_exe_is_not_the_stable_installer_target(self):
        cmake = (ROOT / "windows/CMakeLists.txt").read_text(encoding="utf-8")
        match = re.search(r'(?m)^\s*set\(BINARY_NAME\s+"([\w.-]+)"\s*\)', cmake)
        self.assertIsNotNone(match, "Recheck the stable executable name used by the installer.")
        old_exe = match.group(1).casefold() + ".exe"
        installer = (ROOT / "windows/installer/viora.iss").read_text(encoding="utf-8")
        for section in ("Icons", "Run"):
            with self.subTest(section=section):
                body = re.search(rf"(?ms)^\[{section}\]\s*\n(.*?)(?=^\[|\Z)", installer)
                self.assertIsNotNone(body, f"Stable installer no longer has [{section}].")
                destinations = re.findall(r'(?im)(?:^|;)\s*Filename:\s*"\{app\}\\([^"\\/]+\.exe)"',
                                          body.group(1))
                self.assertEqual({path.casefold() for path in destinations}, {old_exe},
                                 f"Stable [{section}] must launch the stable executable.")

        project = ROOT / "native/windows/Viora.Native.Windows.csproj"
        names = [node.text or "" for node in ET.parse(project).findall("./PropertyGroup/AssemblyName")]
        # For this SDK-style project without an AssemblyName override, the stem is the default.
        for name in names + [project.stem]:
            self.assertRegex(name.strip(), r"^[\w.-]+$",
                             "Recheck the evaluated executable name for all configurations.")
            self.assertNotEqual(name.strip().casefold() + ".exe", old_exe,
                                "Do not give the side-by-side native app the stable installer name.")


if __name__ == "__main__":
    unittest.main()

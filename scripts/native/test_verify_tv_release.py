import tempfile
import unittest
from pathlib import Path
from zipfile import ZipFile

from verify_artifact import check_artifact
from verify_tv_apks import ELF_ABIS, verify_cores
from verify_tv_release import ANDROID, DEBUG_JNI, check_engine, check_manifest, check_zip


def attr(name, value):
    return f'        A: {ANDROID}{name}(0x01010003)={value}\n'


MANIFEST = (
    'E: manifest (line=2)\n'
    '  A: package="com.viora.nativeplayer.tv" (Raw: "com.viora.nativeplayer.tv")\n'
    '  E: uses-permission (line=5)\n' + attr("name", '"android.permission.WAKE_LOCK"') +
    '  E: application (line=8)\n'
    '    E: activity (line=9)\n' + attr("name", '".MainActivity"') + attr("exported", "true") +
    '    E: activity (line=10)\n' + attr("name", '".PlaybackActivity"') + attr("exported", "false") +
    '    E: activity (line=10)\n' + attr("name", '".EnginePlayerActivity"') + attr("exported", "false") +
    '    E: activity (line=10)\n' + attr("name", '".MobileActivity"') + attr("exported", "false") +
    '    E: activity (line=10)\n' + attr("name", '".EngineTvActivity"') + attr("exported", "false") +
    '    E: provider (line=11)\n' + attr("name", '".UpdateFileProvider"') + attr("exported", "false") +
    '    E: receiver (line=11)\n' + attr("name", '"androidx.profileinstaller.ProfileInstallReceiver"') +
    attr("permission", '"android.permission.DUMP"') + attr("exported", "true")
)


class ManifestTests(unittest.TestCase):
    def test_native_manifest_can_keep_dependency_permissions_and_protected_receiver(self):
        check_manifest(MANIFEST)

    def test_merged_debug_network_settings_and_permissions_are_rejected(self):
        for name, value in (("debuggable", "true"), ("testOnly", "true"), ("debuggable", "@0x1234"),
                            ("usesCleartextTraffic", "true")):
            with self.subTest(name=name, value=value), self.assertRaisesRegex(ValueError, "network settings"):
                check_manifest(MANIFEST.replace("E: application (line=8)\n", "E: application (line=8)\n" + attr(name, value)))

    def test_network_access_for_media_servers_is_allowed(self):
        check_manifest(MANIFEST.replace("android.permission.WAKE_LOCK", "android.permission.INTERNET")
                       .replace("E: application (line=8)\n", "E: application (line=8)\n" +
                                attr("networkSecurityConfig", "@0x7f0f0001")))

    def test_extra_activity_instrumentation_and_exported_playback_are_rejected(self):
        with self.assertRaisesRegex(ValueError, "export flag"):
            check_manifest(MANIFEST.replace(attr("exported", "false"), attr("exported", "true")))
        with self.assertRaisesRegex(ValueError, "app-owned component"):
            check_manifest(MANIFEST + '    E: activity (line=12)\n' + attr("name", '".FixtureCatalogActivity"'))
        with self.assertRaisesRegex(ValueError, "instrumentation"):
            check_manifest(MANIFEST + '    E: instrumentation (line=12)\n')


class ZipTests(unittest.TestCase):
    def check_entries(self, entries):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "fixture.apk"
            with ZipFile(path, "w") as archive:
                archive.writestr("classes.dex", b"dex\n039\x00" + bytes(104) + b"LocalResume")
                for name, data in entries.items():
                    archive.writestr(name, data)
            check_zip(path)

    def test_zip_scope_does_not_reject_shared_dormant_preview_code(self):
        self.check_entries({"classes2.dex": b"dex\n039\x00" + bytes(104) +
                            b"Lcom/viora/nativeplayer/tv/PreviewMovie;"})

    def test_secondary_dex_debug_class_route_and_prefix_are_rejected(self):
        for marker in (b"Lcom/viora/nativeplayer/tv/HttpsProvider$Session;", b"com.viora.fixture.catalog.",
                       b"Lcom/viora/nativeplayer/tv/VerifiedRepresentationNative;", b"Lokhttp3/OkHttpClient;"):
            with self.subTest(marker=marker), self.assertRaisesRegex(ValueError, "Debug class"):
                self.check_entries({"classes2.dex": b"dex\n039\x00" + bytes(104) + marker})
        with self.assertRaisesRegex(ValueError, "Invalid DEX"):
            self.check_entries({"classes2.dex": b"not dex"})

    def test_private_fixture_library_or_symbol_and_v1_signing_files_are_rejected(self):
        with self.assertRaisesRegex(ValueError, "fixture file"):
            self.check_entries({"lib/arm64-v8a/libviora_verified_fixture.so": b"stub"})
        with self.assertRaisesRegex(ValueError, "fixture bridge"):
            self.check_entries({"lib/arm64-v8a/libviora_core.so": DEBUG_JNI[1]})
        with self.assertRaisesRegex(ValueError, "v1 signing files"):
            self.check_entries({"META-INF/CERT.SF": b"stub"})


def elf(abi: str) -> bytes:
    klass, machine = ELF_ABIS[abi]
    return b"\x7fELF" + bytes([klass, 1, 1]) + bytes(9) + b"\x03\x00" + machine.to_bytes(2, "little") + bytes(44)


class AbiSplitTests(unittest.TestCase):
    def apk(self, temp: str, abis) -> Path:
        path = Path(temp) / "split.apk"
        with ZipFile(path, "w") as archive:
            archive.writestr("AndroidManifest.xml", b"manifest")
            archive.writestr("classes.dex", b"dex\n039\x00" + bytes(104))
            for abi in abis:
                archive.writestr(f"lib/{abi}/libviora_core.so", elf(abi))
                archive.writestr(f"lib/{abi}/libviora_engine.so", elf(abi))
        return path

    def test_a_split_carries_exactly_its_abi(self):
        with tempfile.TemporaryDirectory() as temp:
            path = self.apk(temp, ["arm64-v8a"])
            verify_cores(path, ("arm64-v8a",))
            check_engine(path, ("arm64-v8a",))
            self.assertEqual(check_artifact(path, "android-tv", "", require_rust=True, tv_abis=("arm64-v8a",)), [])
            with self.assertRaises(ValueError):
                verify_cores(path)  # the universal package needs all three

    def test_a_split_with_another_abi_is_rejected(self):
        with tempfile.TemporaryDirectory() as temp:
            path = self.apk(temp, ["arm64-v8a", "x86_64"])
            with self.assertRaisesRegex(ValueError, "Unexpected ABI"):
                verify_cores(path, ("arm64-v8a",))


if __name__ == "__main__":
    unittest.main()

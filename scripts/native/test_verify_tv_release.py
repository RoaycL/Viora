from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from zipfile import ZipFile

import verify_tv_release as release
from verify_artifact import check_artifact
from verify_tv_apks import ELF_ABIS, verify_cores
from verify_tv_release import ANDROID, DEBUG_JNI, check_engine, check_manifest, check_zip


class RotationTests(unittest.TestCase):
    # Build Tools 36 reports a single active signer and two mutually exclusive
    # certificate ranges. Neither the count nor the newest certificate suffices.
    old, new = "a" * 64, "b" * 64
    header = "Verifies\nNumber of signers: 1\n"
    v2 = "Verified using v2 scheme (APK Signature Scheme v2): true\n"
    v3 = "Verified using v3 scheme (APK Signature Scheme v3): true\n"
    v31 = "Verified using v3.1 scheme (APK Signature Scheme v3.1): true\n"
    full = (header + v2 + v3 + v31 +
            f"Signer (minSdkVersion=33, maxSdkVersion=2147483647) certificate SHA-256 digest: {new}\n"
            f"Signer (minSdkVersion=24, maxSdkVersion=32) certificate SHA-256 digest: {old}\n")
    proof = (f"Signer #1 in lineage certificate SHA-256 digest: {old}\n"
             "Has installed data capability: true\nHas shared UID capability    : false\n"
             "Has permission capability    : true\nHas rollback capability      : false\n"
             "Has auth capability          : false\n"
             f"Signer #2 in lineage certificate SHA-256 digest: {new}\n")

    def verify(self, *, pin=new, report=full, v2_cert=old, v3_cert=old, embedded=proof, pinned=proof):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp)
            (path / "rotation.sha256").write_text(pin + "\n")
            apk = path / "app.apk"

            def sdk(name, *args):
                if "lineage" in args:
                    return {apk: embedded, path / "viora.lineage": pinned}[args[args.index("--in") + 1]]
                self.assertEqual(args[-1], apk)
                if "--min-sdk-version" not in args:
                    self.assertIn("--Werr", args)
                    return report
                limits = args[args.index("--min-sdk-version") + 1], args[args.index("--max-sdk-version") + 1]
                scheme, cert = {("24", "27"): (self.v2, v2_cert), ("28", "32"): (self.v3, v3_cert)}[limits]
                return self.header + scheme + f"Signer #1 certificate SHA-256 digest: {cert}\n"

            with (patch.object(release, "SIGNING", path), patch.object(release, "RELEASE_CERTIFICATE", self.old),
                  patch.object(release, "sdk", sdk)):
                release.verify_production_signature(apk, path)

    def test_rotated_apk_requires_exactly_the_two_pinned_sdk_ranges(self):
        self.verify()
        for report in (self.full.replace("=33,", "=32,"), self.full.replace("=32)", "=31)"),
                       self.full.replace(self.v31, ""), self.full.replace(self.new, self.old),
                       self.full.replace("signers: 1", "signers: 2"),
                       self.full + f"Signer #1 certificate SHA-256 digest: {self.new}\n"):
            with self.subTest(report=report), self.assertRaisesRegex(ValueError, "API 33"):
                self.verify(report=report)
        for pin in (self.old, "", self.new + "\n" + self.old):
            with self.subTest(pin=pin), self.assertRaisesRegex(ValueError, "rotation.sha256"):
                self.verify(pin=pin)

    def test_old_devices_must_see_the_legacy_signer_in_both_fallback_blocks(self):
        with self.assertRaisesRegex(ValueError, "API 24-27"):
            self.verify(v2_cert=self.new)
        with self.assertRaisesRegex(ValueError, "API 28-32"):
            self.verify(v3_cert=self.new)

    def test_history_must_match_and_preserve_installed_data_without_rollback(self):
        with self.assertRaisesRegex(ValueError, "lineage"):
            self.verify(embedded=self.proof + "Has permission capability: false\n")
        for bad in (self.proof.replace(self.new, self.old), self.proof.replace("true", "false"),
                    self.proof.replace("false", "true")):
            with self.subTest(proof=bad), self.assertRaises(ValueError):
                self.verify(embedded=bad, pinned=bad)

    def test_rotation_cannot_break_androidx_permission_on_in_place_upgrade(self):
        broken = self.proof.replace("permission capability    : true", "permission capability    : false")
        with self.assertRaisesRegex(ValueError, "permission"):
            self.verify(embedded=broken, pinned=broken)

    def test_rehearsal_cannot_override_production_or_omit_its_fingerprint(self):
        for flags in (["--production", "--rehearsal", self.old], ["--rehearsal"], ["--rehearsal", "ab"]):
            args = ["verify", "app.apk", "--build-tools", "sdk", *flags]
            with self.subTest(flags=flags), patch("sys.argv", args), redirect_stderr(StringIO()):
                with self.assertRaises(SystemExit) as failure:
                    release.main()
                self.assertEqual(failure.exception.code, 2)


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

    def test_rehearsal_pins_the_ephemeral_certificate_and_preserves_the_production_identity(self):
        certificate = "d" * 64
        report = f"Verifies\nNumber of signers: 1\nSigner #1 certificate SHA-256 digest: {certificate}\n"
        tree = MANIFEST.replace(release.PREVIEW_APPLICATION_ID, release.STABLE_APPLICATION_ID)
        tree = tree.replace('=".', f'="{release.PREVIEW_APPLICATION_ID}.')
        with tempfile.TemporaryDirectory() as temp:
            apk = self.apk(temp, ["arm64-v8a"])
            for pin, status in ((certificate.upper(), 0), ("e" * 64, 1)):
                args = ["verify", str(apk), "--abi", "arm64-v8a", "--build-tools", "sdk", "--rehearsal", pin]
                with (self.subTest(pin=pin), patch("sys.argv", args), patch("verify_tv_apks.sdk", return_value=report),
                      patch.object(release, "inspect_manifest", return_value=(100088, False)) as manifest,
                      patch.object(release, "sdk", return_value=tree), redirect_stdout(StringIO()), redirect_stderr(StringIO())):
                    self.assertEqual(release.main(), status)
                    if status == 0:
                        manifest.assert_called_once_with(apk.resolve(), Path("sdk").resolve(), production=True)


if __name__ == "__main__":
    unittest.main()

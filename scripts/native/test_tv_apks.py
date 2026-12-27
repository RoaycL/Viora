"""Exercise the APK dry-run with real ZIPs and synthetic Build Tools responses."""
from contextlib import redirect_stderr, redirect_stdout
from hashlib import sha256
from io import StringIO
import json
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from zipfile import ZipFile

import verify_tv_apks as gate

PIN = "a" * 64
CERTS = f"""Verifies
Number of signers: 1
Signer #1 certificate DN: CN=Preview
Signer #1 certificate SHA-256 digest: {PIN}
Signer #1 public key SHA-256 digest: {'b' * 64}
"""
BADGING = """package: name='com.viora.nativeplayer.tv' versionCode='2' versionName='0.2.0'
leanback-launchable-activity: name='com.viora.nativeplayer.tv.MainActivity'  label=''
launchable-activity: name='com.viora.nativeplayer.tv.MainActivity'  label=''
  uses-feature-not-required: name='android.software.leanback'
"""
PREVIOUS = BADGING.replace("versionCode='2'", "versionCode='1'")
TV_ONLY = BADGING.replace("launchable-activity: name='com.viora.nativeplayer.tv.MainActivity'  label=''\n  uses-feature-not-required:", "  uses-feature:")


def elf(bits, machine):
    return b"\x7fELF" + bytes([bits, 1, 1]) + bytes(9) + bytes([3, 0, machine, 0])


class ApkUpgradeTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.old = Path(temp.name) / "old preview.apk"
        self.new = Path(temp.name) / "new.apk"
        self.files = {"AndroidManifest.xml": b"manifest", "classes.dex": b"dex"}
        self.write(self.old)  # The first preview predated Rust.
        self.files.update({"lib/arm64-v8a/libviora_core.so": elf(2, 183),
                           "lib/armeabi-v7a/libviora_core.so": elf(1, 40),
                           "lib/x86_64/libviora_core.so": elf(2, 62)})
        self.write(self.new)

    def write(self, path):
        with ZipFile(path, "w") as archive:
            for name, content in self.files.items():
                archive.writestr(name, content)

    def test_production_requires_installed_id_and_both_version_numbers(self):
        release = {"build": "86", "display": "0.18.0-beta2"}
        real = BADGING.replace(gate.PREVIEW_APPLICATION_ID, "com.viora.viora", 1)
        real = real.replace("versionCode='2'", "versionCode='100086'").replace("0.2.0", release["display"])
        real += "\napplication-label:'Viora'\n"
        with patch.object(gate, "release_version", return_value=release), patch.object(gate, "sdk") as sdk:
            sdk.return_value = real
            self.assertEqual(gate.inspect_manifest(self.new, Path("sdk"), production=True), (100086, False))
            for bad in (real.replace("100086", "86"), real.replace("-beta2", ""),
                        real.replace("label:'Viora'", "label:'Viora · Native'"),
                        real.replace("com.viora.viora", gate.PREVIEW_APPLICATION_ID)):
                sdk.return_value = bad
                with self.assertRaisesRegex(ValueError, "production"):
                    gate.inspect_manifest(self.new, Path("sdk"), production=True)

    def run_gate(self, certs=CERTS, badging=BADGING, *, failure="", extra=()):
        responses = iter((CERTS, PREVIOUS, certs, badging))

        def tool(args, **kwargs):
            self.assertTrue(kwargs["check"])
            self.assertGreater(kwargs["timeout"], 0)
            response = next(responses)
            if isinstance(response, Exception):
                raise response
            return subprocess.CompletedProcess(args, 0, response)

        args = ["verify_tv_apks.py", str(self.old), str(self.new), "--build-tools", "sdk",
                "--signer-sha256", PIN.upper(), *extra]
        out, err = StringIO(), StringIO()
        with patch("sys.argv", args), patch.object(subprocess, "run", tool), redirect_stdout(out), redirect_stderr(err):
            result = gate.main()
        self.assertEqual(result, 1 if failure else 0, err.getvalue())
        if failure:
            self.assertIn(failure, err.getvalue())
            self.assertEqual(out.getvalue(), "")
        else:
            return json.loads(out.getvalue())

    def test_verified_report_binds_hashes_to_the_apks_inspected(self):
        report = self.run_gate()
        self.assertEqual(report["signer_sha256"], [PIN])
        self.assertEqual(report["candidate_rust_abis"], ["arm64-v8a", "armeabi-v7a", "x86_64"])
        for label, path, code in (("installed", self.old, 1), ("candidate", self.new, 2)):
            self.assertEqual(report[label]["sha256"], sha256(path.read_bytes()).hexdigest())
            self.assertEqual(report[label]["version_code"], code)

    def test_replacing_input_during_verification_does_not_change_inspected_bytes(self):
        original = self.new.read_bytes()

        def replace_after_snapshot(tool, *args):
            self.assertNotEqual(args[-1], self.new)
            self.assertEqual(args[-1].read_bytes(), original)
            if tool == "apksigner verify":
                self.new.write_bytes(b"changed after verification")
                return CERTS
            return BADGING

        with patch.object(gate, "sdk", replace_after_snapshot):
            _, report = gate.inspect_apk(self.new, Path("sdk"), frozenset([PIN]), candidate=True, allow_debug=False)
        self.assertEqual(report["sha256"], sha256(original).hexdigest())

    def test_failed_or_incomplete_verification_cannot_become_a_success_report(self):
        for error in (subprocess.TimeoutExpired("java", 60), subprocess.CalledProcessError(1, "java")):
            self.run_gate(certs=error, failure="candidate: apksigner verify failed")
        self.run_gate(badging=FileNotFoundError(), failure="candidate: aapt2 dump badging failed")
        for response in (CERTS.replace("Verifies", "DOES NOT VERIFY"), CERTS.replace("signers: 1", "signers: 2"),
                         CERTS.replace("certificate SHA-256", "public key SHA-256")):
            self.run_gate(certs=response, failure="signer certificates")
        self.run_gate(certs=CERTS.replace(PIN, "b" * 64), failure="trusted fingerprints")

    def test_debug_is_explicit_and_does_not_bypass_verification(self):
        debug = CERTS.replace("CN=Preview", "CN=Android Debug")
        self.run_gate(certs=debug, failure="Debug APK rejected")
        self.run_gate(badging=BADGING + "application-debuggable\n", failure="Debug APK rejected")
        report = self.run_gate(certs=debug, extra=("--allow-debug",))
        self.assertTrue(report["candidate"]["android_debug_certificate"])
        self.run_gate(certs=debug.replace(PIN, "c" * 64), extra=("--allow-debug",), failure="trusted fingerprints")

    def test_stable_split_wrong_launchers_and_same_version_are_not_upgrade_candidates(self):
        self.run_gate(badging=BADGING.replace(gate.PREVIEW_APPLICATION_ID, "com.viora.viora"), failure="preview application ID")
        self.run_gate(badging=BADGING.replace(" versionName", " split='config' versionName"), failure="standalone APK")
        self.run_gate(badging=BADGING + "launchable-activity: name='Phone'\n", failure="phone and TV launcher")
        self.run_gate(badging=BADGING.replace("uses-feature-not-required:", "uses-feature:"), failure="phone and TV launcher")
        self.run_gate(badging=PREVIOUS, failure="must be greater")
        self.run_gate(badging=TV_ONLY, failure="phone and TV launcher")
        with patch.object(gate, "sdk", return_value=TV_ONLY):
            self.assertEqual(gate.inspect_manifest(self.old, Path("sdk"), installed=True), (2, False))

    def test_wrong_abi_missing_core_or_flutter_payload_is_not_a_preview(self):
        self.files["lib/arm64-v8a/libviora_core.so"] = elf(2, 62)
        self.write(self.new)
        self.run_gate(failure="ELF header does not match arm64-v8a")
        del self.files["lib/arm64-v8a/libviora_core.so"]
        self.write(self.new)
        self.run_gate(failure="missing nonempty Viora Rust core")
        self.files["lib/x86_64/libflutter.so"] = b"runtime"
        self.write(self.new)
        self.run_gate(failure="Flutter runtime marker")


if __name__ == "__main__":
    unittest.main()

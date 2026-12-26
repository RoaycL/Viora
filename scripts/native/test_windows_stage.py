"""Opt-in SDK test: VIORA_TEST_STAGE=1 python3 -B -m unittest discover -s scripts/native -p test_windows_stage.py."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile
import unittest

TOOL = Path(__file__).with_name("VerifyWindowsStage.cs")
EXE = "Viora.Native.Windows.exe"
DLL = "Viora.Native.Windows.dll"
CORE = "viora_core.dll"
VERSION = "0.3.4.0"


@unittest.skipUnless(os.environ.get("VIORA_TEST_STAGE") == "1", "opt-in .NET 10 win-x64 fixture")
class WindowsStageTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        cls.env = {
            **os.environ,
            "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_NOLOGO": "1",
        }
        # No NuGet feed access; populate win-x64 runtime/host caches before running.
        (cls.root / "NuGet.Config").write_text(
            "<configuration><packageSources><clear/></packageSources></configuration>", encoding="utf-8"
        )
        shutil.copyfile(TOOL, cls.root / TOOL.name)
        project = cls.root / "fixture"
        project.mkdir()
        (project / "Fixture.csproj").write_text("""
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup>
<TargetFramework>net10.0</TargetFramework><OutputType>WinExe</OutputType>
<PlatformTarget>x64</PlatformTarget><AssemblyName>Viora.Native.Windows</AssemblyName>
<Version>0.3.4</Version>
</PropertyGroup>
</Project>
""", encoding="utf-8")
        (project / "Program.cs").write_text("throw new System.Exception(\"Never run this fixture.\");", encoding="utf-8")
        for config in ("Debug", "Release"):
            result = cls.dotnet("publish", str(project / "Fixture.csproj"), "-c", config,
                                "-r", "win-x64", "--self-contained", "true", "-o", str(cls.root / config))
            if result.returncode:
                raise RuntimeError(result.stdout + result.stderr)
            output = cls.root / config
            shutil.copyfile(output / "hostfxr.dll", output / CORE)  # Test PE, not the Viora Rust implementation.

    @classmethod
    def dotnet(cls, *args):
        return subprocess.run(["dotnet", *args], cwd=cls.root, env=cls.env,
                              capture_output=True, text=True, timeout=120, check=False)

    def gate(self, stage, version=VERSION, extra=(), failure=None):
        result = self.dotnet("run", "--file", TOOL.name, "--", str(stage), version, *extra)
        if failure:
            self.assertNotEqual(result.returncode, 0, result)
            self.assertRegex(result.stderr, failure)
            self.assertEqual(result.stdout, "")
            return
        self.assertEqual(result.returncode, 0, result)
        return json.loads(result.stdout)

    def test_report_matches_real_release_and_never_claims_verification(self):
        stage = self.root / "Release"
        result = self.gate(stage)
        self.assertEqual(result, self.gate(stage))
        self.assertEqual(result["configuration"], "Release")
        self.assertEqual(result["signature_verification"], "not-verified")
        self.assertIsNone(result["signer_certificate_sha256"])
        self.assertEqual(result["exe_file_version"], VERSION if os.name == "nt" else None)
        independent = hashlib.sha256()
        for name, sha in sorted(result["files"].items()):
            self.assertEqual(sha, hashlib.sha256((stage / name).read_bytes()).hexdigest())
            independent.update(f"{sha}\0{name}\n".encode())
        self.assertEqual(independent.hexdigest(), result["tree_sha256"])

    def test_debug_and_unsigned_cannot_pass_signed_gate(self):
        debug = self.gate(self.root / "Debug")
        self.assertEqual(debug["configuration"], "Debug")
        self.assertEqual(debug["signature_verification"], "not-verified")
        self.gate(self.root / "Debug", extra=("--verify-signatures", "a" * 64, debug["tree_sha256"]),
                  failure="Expected Release|requires Windows")
        release = self.gate(self.root / "Release")
        self.gate(self.root / "Release", extra=("--verify-signatures", "a" * 64, release["tree_sha256"]),
                  failure="embedded Authenticode|requires Windows")
        if os.name == "nt":
            self.gate(self.root / "Release", extra=("--verify-signatures", "a" * 64, "b" * 64),
                      failure="differs from the trusted tree")

    def test_tree_changes_if_unsigned_dependency_or_asset_changes(self):
        stage = self.root / "Release"
        before = self.gate(stage)
        path = stage / "asset.dat"
        path.write_bytes(b"")
        self.addCleanup(path.unlink)
        after = self.gate(stage)
        self.assertNotEqual(before["tree_sha256"], after["tree_sha256"])
        self.assertEqual(after["files"]["asset.dat"], hashlib.sha256(b"").hexdigest())
        if os.name == "nt":
            self.gate(stage, extra=("--verify-signatures", "a" * 64, before["tree_sha256"]),
                      failure="differs from the trusted tree")

    def test_swapped_wrong_arch_and_missing_files_fail(self):
        stage = self.root / "Release"
        self.gate(stage, version="0.3.5.0", failure="managed identity")
        path = stage / CORE
        original = path.read_bytes()
        self.addCleanup(path.write_bytes, original)
        changed = bytearray(original)
        offset = struct.unpack_from("<I", original, 60)[0]
        struct.pack_into("<H", changed, offset + 4, 0xaa64)  # ARM64
        path.write_bytes(changed)
        self.gate(stage, failure=re.escape(CORE) + " is not the expected Windows x64 PE")
        path.unlink()
        self.gate(stage, failure="Missing nonempty " + re.escape(CORE))

    def test_stable_payload_never_accepted_even_when_empty(self):
        stage = self.root / "Release"
        mixed = stage / "VIORA.EXE"
        mixed.touch()
        self.addCleanup(mixed.unlink, missing_ok=True)
        self.gate(stage, failure="Stable Flutter entry found")
        mixed.unlink()
        mixed = stage / "flutter_assets"
        mixed.mkdir()
        self.addCleanup(mixed.rmdir)
        self.gate(stage, failure="Stable Flutter entry found")

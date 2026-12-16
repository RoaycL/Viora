import re
import unittest
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2] / "native" / "core"
C_TYPES = {
    "i32": "int32_t", "i64": "int64_t", "u32": "uint32_t",
    "*const u8": "const uint8_t*", "*mut u8": "uint8_t*",
}


class CHeaderContract(unittest.TestCase):
    def test_prototypes_match_rust_v1_exports(self):
        source = (ROOT / "src" / "abi.rs").read_text(encoding="utf-8")
        header = (ROOT / "include" / "viora_core.h").read_text(encoding="utf-8")
        header = re.sub(r"/\*.*?\*/", "", header, flags=re.S)
        rust = {}
        exports = re.findall(
            r'#\[no_mangle\]\s+pub (?:unsafe )?extern "C" fn (viora_\w+)'
            r'\(([^)]*)\)\s*->\s*([\w]+)\s*\{', source,
        )
        for name, args, result in exports:
            self.assertNotIn(name, rust)
            types = tuple(C_TYPES[arg.split(":", 1)[1].strip()]
                          for arg in args.split(",") if arg.strip())
            rust[name] = (C_TYPES[result], types)

        c = {}
        for result, name, args in re.findall(r"(?m)^([\w]+)\s+(viora_\w+)\(([^)]*)\);", header):
            self.assertNotIn(name, c)
            types = tuple(re.sub(r"\s*\*\s*", "*", " ".join(arg.split())).removesuffix(
                              re.search(r"\w+\s*$", arg).group()).rstrip()
                          for arg in args.split(",") if arg.strip() != "void")
            c[name] = (result, types)

        self.assertIn("viora_abi_version", rust)
        self.assertEqual(set(rust), set(c), "C header and Rust exports differ")
        for name, signature in rust.items():
            with self.subTest(symbol=name):
                self.assertEqual(signature, c[name])

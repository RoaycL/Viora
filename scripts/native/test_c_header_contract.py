import re
import subprocess
import sys
import unittest
from pathlib import Path
from tempfile import TemporaryDirectory


ROOT = Path(__file__).resolve().parents[2] / "native" / "core"
C_TYPES = {
    "i32": "int32_t", "i64": "int64_t", "u32": "uint32_t",
    "*const u8": "const uint8_t*", "*mut u8": "uint8_t*",
}

# Lex just enough Rust to walk item boundaries. Strings/chars/comments never
# create module declarations, braces, or exports. No third-party Rust parser.
TOKEN = re.compile(r"""(?P<skip>\s+|//[^\n]*)|(?P<comment>/\*)|
    (?P<raw>(?:b|c)?r(?P<hash>[\#]*)")|
    (?P<literal>(?:b|c)?"(?:\\.|[^"\\])*"|b?'(?:\\(?:u\{[\da-fA-F_]+\}|x[\da-fA-F]{2}|.)|[^'\\\n])')|
    ->|\w+|.""", re.S | re.X)
OPEN = {"(": ")", "{": "}", "[": "]"}


def tokens(text):
    out, pairs, stack, index = [], {}, [], 0
    while index < len(text):
        match = TOKEN.match(text, index)
        token = match.group()
        index = match.end()
        if match.group("skip"):
            continue
        if match.group("comment"):
            depth = 1
            for delimiter in re.finditer(r"/\*|\*/", text[index:]):
                depth += 1 if delimiter.group() == "/*" else -1
                if not depth:
                    index += delimiter.end()
                    break
            else:
                raise ValueError("unterminated Rust block comment")
            continue
        if match.group("raw"):
            end = '"' + match.group("hash")
            stop = text.find(end, index)
            if stop < 0:
                raise ValueError("unterminated Rust raw string")
            index = stop + len(end)
            token = "<raw-string>"
        if token in OPEN:
            stack.append((len(out), OPEN[token]))
        elif token in OPEN.values():
            if not stack or stack[-1][1] != token:
                raise ValueError("unmatched Rust delimiter")
            pairs[stack.pop()[0]] = len(out)
        out.append(token)
    if stack:
        raise ValueError("unclosed Rust delimiter")
    return out, pairs


def rust_exports(root):
    """The portable ABI uses regular mod name; or inline modules, not cfg-selected facades."""
    found, visited = {}, set()

    def read(path):
        if path.is_symlink() or not path.is_file() or path.resolve() != path.absolute():
            raise ValueError(f"invalid ABI module path: {path}")
        if path in visited:
            raise ValueError(f"duplicate ABI module path: {path}")
        visited.add(path)
        ts, pairs = tokens(path.read_text(encoding="utf-8"))
        directory = path.parent if path.name == "mod.rs" else path.with_suffix("")

        def walk(pos, stop, mod_dir):
            siblings = set()
            while pos < stop:
                attrs = []
                while pos < stop and ts[pos] == "#":
                    inner = ts[pos + 1] == "!"
                    opening = pos + (2 if inner else 1)
                    if ts[opening] != "[":
                        raise ValueError(f"unsupported ABI attribute: {path}")
                    end = pairs[opening]
                    attr = "".join(ts[opening + 1:end])
                    if inner:
                        if attr.startswith(("cfg", "path", "export_name")):
                            raise ValueError(f"unsupported inner ABI attribute: {attr}")
                    else:
                        attrs.append(attr)
                    pos = end + 1
                begin = pos
                while pos < stop and ts[pos] not in {";", "{"}:
                    pos = pairs.get(pos, pos) + 1
                if pos >= stop:
                    if begin != stop:
                        raise ValueError(f"unsupported ABI item in {path}")
                    break
                boundary = pos
                head = " ".join(ts[begin:boundary])
                pos = pairs.get(boundary, boundary) + 1
                if not head or "cfg(test)" in attrs or "test" in attrs:
                    continue
                module = re.fullmatch(r"(?:pub(?: \( [^)]* \))? )?mod (\w+)", head)
                if not module and re.match(r"(?:pub(?: \( [^)]* \))? )?mod\b", head):
                    raise ValueError(f"unsupported ABI module declaration in {path}: {head}")
                named_fn = re.search(r"\bfn (?:r # )?viora_\w+", head)
                if named_fn and any(a.startswith("cfg_attr") for a in attrs):
                    raise ValueError(f"unsupported conditional export in {path}: {head}")
                exported = ("no_mangle" in attrs or "unsafe(no_mangle)" in attrs) and named_fn
                if any("export_name" in a for a in attrs) or re.match(r"(?:\w+ : : )*\w+ !", head):
                    raise ValueError(f"explicitly support generated/renamed ABI items before adding them: {path}")
                if not module and ts[boundary] == "{" and any(
                        ts[i:i + 2] == ["#", "["] and any(t in {"no_mangle", "export_name"}
                            for t in ts[i + 2:pairs[i + 1]]) for i in range(boundary + 1, pos - 1)):
                    raise ValueError(f"nested export in unsupported ABI item in {path}: {head}")
                if not (module or exported):
                    continue
                if any(a.startswith(("cfg", "path=")) and a != "cfg(not(test))" for a in attrs):
                    raise ValueError(f"unsupported conditional/path for portable ABI item: {head}")
                if module:
                    name = module.group(1)
                    if name in siblings:
                        raise ValueError(f"duplicate ABI module {name} in {mod_dir}")
                    siblings.add(name)
                    if ts[boundary] == "{":
                        walk(boundary + 1, pos - 1, mod_dir / name)
                    else:
                        choices = [p for p in (mod_dir / (name + ".rs"), mod_dir / name / "mod.rs") if p.exists()]
                        if len(choices) != 1:
                            raise ValueError(f"missing or ambiguous ABI module {name} in {mod_dir}")
                        read(choices[0])
                    continue
                sig = re.fullmatch(r'pub (?:unsafe )?extern "C" fn (viora_\w+) \( (.*?)\) -> (\w+)', head)
                if not sig or ts[boundary] != "{":
                    raise ValueError(f"unsupported exported C signature: {head}")
                name, params, result = sig.groups()
                if name in found:
                    raise ValueError(f"duplicate Rust export: {name}")
                params = [a.split(":", 1)[1].strip().replace("* ", "*")
                          for a in params.split(",") if a.strip()]
                found[name] = (C_TYPES[result], tuple(C_TYPES[a] for a in params))

        walk(0, len(ts), directory)

    read(root.parent.resolve(strict=True) / root.name)
    return found


class CHeaderContract(unittest.TestCase):
    def check_contract(self, rust, header):
        header = re.sub(r"/\*.*?\*/|//[^\n]*", " ", header, flags=re.S)
        c, consumed = {}, set()
        for proto in re.finditer(r"(?m)^[ \t]*(\w+)\s+(viora_\w+)\s*\(([^()]*)\)\s*;", header):
            result, name, args = proto.groups()
            self.assertNotIn(name, c, f"duplicate C prototype: {name}")
            consumed.add(proto.start(2))
            types = tuple(re.sub(r"\s*\*\s*", "*", " ".join(arg.split())).removesuffix(
                              re.search(r"\w+\s*$", arg).group()).rstrip()
                          for arg in args.split(",") if arg.strip() != "void")
            c[name] = (result, types)
        # Qualifiers, macros, pointers or syntax not understood by this portable
        # header checker must not make a declaration disappear from the comparison.
        for use in re.finditer(r"\b(viora_\w+)\s*\(", header):
            self.assertIn(use.start(1), consumed, f"unsupported C declaration: {use.group(1)}")
        self.assertIn("viora_abi_version", rust)
        self.assertEqual(set(rust), set(c), "C header and Rust exports differ")
        for name, signature in rust.items():
            self.assertEqual(signature, c[name], f"C signature differs for {name}")


    def check_linked_names(self, rust, output):
        actual = set()
        for row in output.splitlines():
            parts = row.split()
            if parts and parts[0].startswith("viora_"):
                self.assertRegex(parts[0], r"^viora_\w+$", "unsupported versioned C export")
                self.assertEqual(parts[1:2], ["T"], f"not a public function: {parts[0]}")
                self.assertNotIn(parts[0], actual, f"duplicate linked C symbol: {parts[0]}")
                actual.add(parts[0])
        self.assertEqual(set(rust), actual, "linked library and source C exports differ")
        return len(actual)

    def test_prototypes_match_rust_v1_exports(self):
        self.check_contract(rust_exports(ROOT / "src" / "abi.rs"),
                            (ROOT / "include" / "viora_core.h").read_text(encoding="utf-8"))

    def test_only_declared_non_test_modules_contribute(self):
        base = '#[no_mangle] pub extern "C" fn viora_abi_version() -> u32 { 1 }'
        child = '#[no_mangle] pub unsafe extern "C" fn viora_x(x: *const u8, n: u32) -> i32 { 0 }'
        extra = '#[no_mangle] pub extern "C" fn viora_decoy() -> u32 { 0 }'
        with TemporaryDirectory() as td:
            root = Path(td) / "abi.rs"
            sub = root.with_suffix("")
            (sub / "layer").mkdir(parents=True)
            (sub / "unused.rs").write_text(extra)
            (sub / "layer" / "mod.rs").write_text('pub(crate) mod inner;')
            (sub / "layer" / "inner.rs").write_text(child)
            root.write_text(base + '\nmod layer; #[cfg(test)] mod no_such_file;'
                            '\n#[cfg(test)] mod local_tests {' + extra + '}'
                            '\nconst EXAMPLE: &str = r#" }; mod unused; "#; /* nested /* ; */ mod unused; */')
            found = rust_exports(root)
            header = "uint32_t viora_abi_version(void);\nint32_t viora_x(const uint8_t *x, uint32_t n);"
            self.check_contract(found, header)
            self.check_contract(found, "  " + header.replace("\n", "\n\t"))
            for wrong in (header.replace("uint32_t n", "int32_t n"),
                          header.replace("const uint8_t *x", "uint8_t *x"),
                          header.replace("int32_t viora_x", "uint32_t viora_x"),
                          header.replace("const uint8_t *x, uint32_t n", "uint32_t n, const uint8_t *x"),
                          header + "\n    " + header.splitlines()[0],
                          header + "\n   int32_t viora_extra(void);",
                          header + "\n const uint32_t viora_unparsed(void);", header.splitlines()[0]):
                with self.assertRaises(AssertionError):
                    self.check_contract(found, wrong)
            # An inline production module contributes; the inline cfg(test) module did not.
            root.write_text('#[cfg(not(test))] mod inline_prod {' + base + '} mod layer;')
            self.check_contract(rust_exports(root), header)
            (sub / "layer" / "inner.rs").write_text(child + "\n" + base)
            with self.assertRaisesRegex(ValueError, "duplicate Rust export"):
                rust_exports(root)

    def test_nested_and_actual_extra_exports_do_not_disappear(self):
        base = '#[no_mangle] pub extern "C" fn viora_base() -> u32 { 1 }'
        more = '#[no_mangle] pub extern "C" fn viora_extra() -> u32 { 2 }'
        with TemporaryDirectory() as td:
            root = Path(td) / "abi.rs"
            for outer in ("const _: () = { %s };", "struct S; impl S { %s }", "fn wrapper() { %s }"):
                root.write_text(base + "\n" + (outer % more))
                with self.assertRaisesRegex(ValueError, "nested export"):
                    rust_exports(root)
        rows = "viora_base T 1000 a\n"
        self.assertEqual(self.check_linked_names({"viora_base"}, rows), 1)
        for wrong in (rows + "viora_extra T 2000 a\n", "", rows + rows, rows.replace(" T ", " D ")):
            with self.assertRaises(AssertionError):
                self.check_linked_names({"viora_base"}, wrong)

    def test_module_resolution_fails_closed(self):
        with TemporaryDirectory() as td:
            root = Path(td) / "abi.rs"
            directory = root.with_suffix("")
            (directory / "part").mkdir(parents=True)
            root.write_text("mod part;")
            with self.assertRaisesRegex(ValueError, "missing or ambiguous"):
                rust_exports(root)
            for p in (directory / "part.rs", directory / "part" / "mod.rs"):
                p.touch()
            with self.assertRaisesRegex(ValueError, "missing or ambiguous"):
                rust_exports(root)
            root.write_text("mod both {} mod both {}")
            with self.assertRaisesRegex(ValueError, "duplicate ABI module"):
                rust_exports(root)
            for source in ["mod r#part;", '#[no_mangle] pub extern "C" fn r#viora_other() -> u32 { 0 }']:
                root.write_text(source)
                with self.assertRaisesRegex(ValueError, "unsupported"):
                    rust_exports(root)
            for attr in ['#[path="elsewhere.rs"]', '#[cfg(feature="future")]']:
                root.write_text(attr + " mod part;")
                with self.assertRaisesRegex(ValueError, "unsupported conditional/path"):
                    rust_exports(root)


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] != "--linked":
        raise SystemExit("Usage: test_c_header_contract.py --linked /path/to/Release/libviora_core.so")
    library = Path(sys.argv[2]).resolve(strict=True)
    checker = CHeaderContract()
    exported = rust_exports(ROOT / "src" / "abi.rs")
    checker.check_contract(exported, (ROOT / "include" / "viora_core.h").read_text(encoding="utf-8"))
    listing = subprocess.check_output(["nm", "-D", "--defined-only", "--format=posix", "--", str(library)], text=True)
    count = checker.check_linked_names(exported, listing)
    print(f"ABI_LINKED_NAMES_PASS {count} exports")

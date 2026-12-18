"""Synthetic tests for the screenshot gate. No desktop, account or video collection."""
import contextlib
import io
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import patch
from PIL import Image
import compare_windows_parity as gate


class ComparisonTests(unittest.TestCase):
    def setUp(self):
        self.old, self.new = Path("old"), Path("new")
        self.sha = "a" * 40
        self.meta = {"dpi": 96, "locale": "zh-CN", "text_scale_percent": 100, "client_only": True,
                     "fixture_sha256": "b" * 64, "scenario_sha256": "c" * 64}
        self.manifests = {self.old / "capture.json": dict(self.meta, commit=gate.STABLE),
                          self.new / "capture.json": dict(self.meta, commit=self.sha)}
        self.raw = {}
        self.assertEqual(len(list(gate.cases())), 14)
        self.addCleanup(patch.stopall)
        patch.object(gate, "SIZES", ((32, 18), (24, 14))).start()
        self.cases = list(gate.cases())
        for i, (key, size) in enumerate(self.cases):
            img = Image.new("RGB", size, (23, 87, 120))
            img.putpixel((3, 2), (i, 15, 60))
            self.raw[self.old / key] = self.raw[self.new / key] = self.png(img)

    @staticmethod
    def png(img):
        f = io.BytesIO()
        img.save(f, format="PNG")
        return f.getvalue()

    def check(self):
        def opened(path, *_, **__):
            if path not in self.raw:
                raise FileNotFoundError(path)
            return io.BytesIO(self.raw[path])
        argv = ["cmp", str(self.old), str(self.new), self.sha]
        with patch.object(Path, "open", opened), patch.object(
                Path, "read_text", lambda path, **_: json.dumps(self.manifests[path])), patch.object(
                sys, "argv", argv), contextlib.redirect_stdout(io.StringIO()) as stdout:
            return gate.main(), json.loads(stdout.getvalue())

    def test_complete_identical_then_single_pixel(self):
        rc, report = self.check()
        self.assertEqual((rc, len(report["frames"])), (0, 14))
        key = self.cases[0][0]
        path = self.new / key
        img = Image.open(io.BytesIO(self.raw[path])).convert("RGB")
        img.putpixel((20, 10), (250, 10, 20))
        self.raw[path] = self.png(img)
        rc, report = self.check()
        self.assertEqual((rc, report["frames"][key]["pixels_over_16"]), (1, 1))

    def test_incomplete_or_placeholder_fails(self):
        target = self.new / self.cases[0][0]
        del self.raw[target]
        with self.assertRaises(FileNotFoundError): self.check()
        self.raw[target] = self.raw[self.new / self.cases[1][0]]
        with self.assertRaisesRegex(ValueError, "duplicate"): self.check()
        self.raw[target] = self.raw[self.new / self.cases[-1][0]]
        with self.assertRaisesRegex(ValueError, "expected one"): self.check()
        self.raw[target] = self.png(Image.new("RGB", self.cases[0][1]))
        with self.assertRaisesRegex(ValueError, "solid-color"): self.check()

    def test_different_fixture_rejected_before_comparing(self):
        self.manifests[self.new / "capture.json"]["fixture_sha256"] = "d" * 64
        with self.assertRaisesRegex(ValueError, "fixture or scenario"): self.check()


if __name__ == "__main__":
    unittest.main()

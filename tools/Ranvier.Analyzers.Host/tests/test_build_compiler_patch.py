import hashlib
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[3]
HOST = ROOT / "tools/Ranvier.Analyzers.Host"
SPEC = importlib.util.spec_from_file_location("build_compiler", HOST / "build_compiler.py")
producer = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(producer)

ORIGINAL = {
    "src/A.fs": b"line1\nline2\nline3\nline4\nline5\nline6\nline7\nline8\n",
    "src/B.fsi": b"x\ny\n",
}
PATCHED = {
    "src/A.fs": b"line1\nLINE2\nline3\nline4\nline5\nline6\nline8\n",
    "src/B.fsi": b"x\ny\nz\n",
}
PATCH = (
    "--- a/src/A.fs\n+++ b/src/A.fs\n"
    "@@ -1,3 +1,3 @@\n line1\n-line2\n+LINE2\n line3\n"
    "@@ -6,3 +6,2 @@\n line6\n-line7\n line8\n"
    "--- a/src/B.fsi\n+++ b/src/B.fsi\n"
    "@@ -1,2 +1,3 @@\n x\n y\n+z\n"
).encode()


def sha256(content):
    return hashlib.sha256(content).hexdigest()


class ReviewedCompilerPatch(unittest.TestCase):
    def test_the_patch_covers_exactly_the_reviewed_sources(self):
        patch_bytes = (HOST / "compiler.patch").read_bytes()
        spec = json.loads((HOST / "vendor-spec.json").read_text())
        manifest = json.loads((HOST / "compiler-sources.json").read_text())
        self.assertEqual(sha256(patch_bytes), spec["sourceGuardSha256"])
        self.assertEqual(set(producer.parse_patch(patch_bytes)), set(producer.PATCHED_SOURCES))
        self.assertLessEqual(set(producer.PATCHED_SOURCES), set(manifest["gitBlobs"]))


class PatchApplication(unittest.TestCase):
    def apply(self, root, patch_bytes=PATCH, original=ORIGINAL, patched=PATCHED):
        (root / "compiler.patch").write_bytes(patch_bytes)
        source = root / "source"
        for name, content in original.items():
            (source / name).parent.mkdir(parents=True, exist_ok=True)
            (source / name).write_bytes(content)
        manifest = {"gitBlobs": {name: producer.git_blob(content) for name, content in original.items()}}
        spec = {"sourceGuardSha256": sha256(patch_bytes)}
        reviewed = {name: sha256(content) for name, content in patched.items()}
        with patch.object(producer, "ROOT", root), patch.object(producer, "PATCHED_SOURCES", reviewed):
            producer.apply_patch(source, spec, manifest)
            producer.apply_patch(source, spec, manifest)
        return source

    def test_every_hunk_applies_in_order_and_a_rerun_keeps_the_reviewed_bytes(self):
        with tempfile.TemporaryDirectory() as temporary:
            source = self.apply(Path(temporary))
            for name, content in PATCHED.items():
                self.assertEqual((source / name).read_bytes(), content)

    def test_a_source_that_differs_from_its_git_blob_fails_closed(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            manifest = {"gitBlobs": {name: producer.git_blob(content) for name, content in ORIGINAL.items()}}
            (root / "source/src").mkdir(parents=True)
            (root / "source/src/A.fs").write_bytes(ORIGINAL["src/A.fs"] + b"tampered\n")
            (root / "source/src/B.fsi").write_bytes(ORIGINAL["src/B.fsi"])
            (root / "compiler.patch").write_bytes(PATCH)
            reviewed = {name: sha256(content) for name, content in PATCHED.items()}
            with patch.object(producer, "ROOT", root), patch.object(producer, "PATCHED_SOURCES", reviewed), \
                 self.assertRaisesRegex(ValueError, "original Git blob: src/A.fs"):
                producer.apply_patch(root / "source", {"sourceGuardSha256": sha256(PATCH)}, manifest)

    def test_a_context_that_matches_twice_fails_closed(self):
        original = dict(ORIGINAL, **{"src/B.fsi": b"x\ny\nx\ny\n"})
        with tempfile.TemporaryDirectory() as temporary, \
             self.assertRaisesRegex(ValueError, "not unique: src/B.fsi"):
            self.apply(Path(temporary), original=original)

    def test_patched_bytes_that_differ_from_the_review_fail_closed(self):
        patched = dict(PATCHED, **{"src/B.fsi": b"x\ny\nw\n"})
        with tempfile.TemporaryDirectory() as temporary, \
             self.assertRaisesRegex(ValueError, "reviewed bytes: src/B.fsi"):
            self.apply(Path(temporary), patched=patched)

    def test_a_patch_file_outside_the_review_fails_closed(self):
        patched = {"src/A.fs": PATCHED["src/A.fs"]}
        with tempfile.TemporaryDirectory() as temporary, \
             self.assertRaisesRegex(ValueError, "differ from the reviewed patched sources"):
            self.apply(Path(temporary), patched=patched)

    def test_hunk_header_counts_bound_the_hunk_body(self):
        for malformed in (PATCH.replace(b"@@ -6,3 +6,2 @@", b"@@ -6,2 +6,1 @@"),
                          PATCH.replace(b"@@ -1,2 +1,3 @@", b"@@ -1,2 +1,2 @@"),
                          PATCH.replace(b"@@ -1,2 +1,3 @@", b"@@ -1,2 +1,4 @@")):
            with self.subTest(malformed=malformed), self.assertRaises(ValueError):
                producer.parse_patch(malformed)


if __name__ == "__main__":
    unittest.main(verbosity=2)

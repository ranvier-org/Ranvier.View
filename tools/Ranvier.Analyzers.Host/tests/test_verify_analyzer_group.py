"""Controls that reject incomplete full-group evidence."""

from __future__ import annotations

import json
from pathlib import Path
import runpy
import tempfile
import unittest
import zipfile

native = runpy.run_path(str(Path(__file__).with_name("native_qualification.py")))
harness = runpy.run_path(str(Path(__file__).with_name("test_consumer.py")), run_name="group_fixture")

class GroupVerifierControls(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="analyzer-group-verifier-")
        self.root = Path(self.temp.name).resolve()
        self.projects = [self.root / "src" / "One.fsproj", self.root / "src" / "Two.fsproj"]
        for project in self.projects:
            project.parent.mkdir(parents=True, exist_ok=True)
            project.write_text("<Project />", encoding="utf-8")
        self.report = self.root / "artifacts" / "analyzers" / "ranvier-library.sarif"
        self.report.parent.mkdir(parents=True)
        self._write_sarif()
        self.feed = self.root / "feed"
        self.feed.mkdir()
        self.cache = self.root / "cache"
        self.cache.mkdir()
        self.provenance = self.root / "provenance"
        self.provenance.mkdir()
        self.evidence = self.root / "verified"
        self.manifest = {
            "group": "library",
            "projects": [str(project.relative_to(self.root)) for project in self.projects],
            "excludeFiles": ["**/obj/**"],
        }
        self.arguments = [
            "--project", *(str(project) for project in self.projects),
            "--exclude-files", "**/obj/**",
            "-c", "Release",
            "--fail-on-type-errors",
            "--treat-as-error", "RAN*",
            "--code-root", str(self.root),
            "--report", str(self.report),
        ]
        harness["create_fake_feed"](self.feed)
        plan = harness["discover_private_packages"](self.feed)
        self.vendor = plan.manifest
        restored = self.cache / plan.host.package_id.lower() / plan.host.version
        with zipfile.ZipFile(plan.host.path) as package:
            package.extractall(restored)
        self.payload = restored / "tools/net10.0/any"
        (self.payload / "Ranvier.Analyzers.Host.dll").write_bytes(b"host fixture")
        self._write_receipt()

    def tearDown(self):
        self.temp.cleanup()

    def _write_sarif(self, *, successful=True, runs=True):
        document = {"version": "2.1.0", "runs": ([{
            "tool": {"driver": {"name": "Ionide.Analyzers.Cli"}},
            "invocations": [{"executionSuccessful": successful}],
            # Empty artifacts/results are valid when the analyzers produce no findings.
            "artifacts": [], "results": [],
        }] if runs else [])}
        self.report.write_text(json.dumps(document), encoding="utf-8")

    def _write_receipt(self, *, arguments=None):
        receipt = {key: self.vendor[key] for key in ("compilerVersion", "compilerPublicKeyToken", "compilerSha256",
                   "compilerSourceCommit", "sourceGuardSha256", "cliSourceCommit")}
        receipt.update(arguments=list(self.arguments if arguments is None else arguments), workingDirectory=str(self.root),
                       matched=True, processId=123, gcTotalAvailableMemoryBytes=4*1024**3, gcIsServer=False,
                       hostAssemblyPath=str(self.payload / "Ranvier.Analyzers.Host.dll"),
                       compilerAssemblyPath=str(self.payload / "FSharp.Compiler.Service.dll"))
        native["write_json"](self.provenance / "host-123.json", receipt)

    def _verify(self):
        return native["run"]("analyzer-verify-group", {
            "group": "library", "project-manifest": native["write_json"](self.root / "group.json", self.manifest),
            "project-root": self.root, "report": self.report, "feed": self.feed, "cache": self.cache,
            "provenance-dir": self.provenance, "evidence-dir": self.evidence}, self.evidence / "summary.json")

    def test_complete_group_and_restored_runtime_identity(self):
        result = self._verify()
        self.assertEqual(set(result["expectedProjects"]), {str(p) for p in self.projects})
        self.assertEqual(result["groupInvocationReceipt"], str((self.provenance / "host-123.json").resolve()))
        self.assertEqual(result["hostReceipts"][0]["gcTotalAvailableMemoryBytes"], 4*1024**3)
        self.assertEqual(result["compilerSha256"], self.vendor["compilerSha256"])
        (self.payload / "FSharp.Compiler.Service.dll").write_bytes(b"changed")
        with self.assertRaises(ValueError):
            self._verify()

    def test_successful_sarif_cannot_hide_missing_projects_filters_or_changed_exclusions(self):
        for args in (self.arguments[:2] + self.arguments[3:],
                     self.arguments + ["--exclude-projects", "Two.fsproj"],
                     ["different" if arg == "**/obj/**" else arg for arg in self.arguments]):
            with self.subTest(args=args), self.assertRaisesRegex(ValueError, "full-group CLI invocation"):
                self._write_receipt(arguments=args)
                self._verify()

    def test_invalid_or_unsuccessful_sarif_is_rejected(self):
        self._write_sarif(successful=False)
        with self.assertRaisesRegex(ValueError, "SARIF invocation"):
            self._verify()
        self._write_sarif(runs=False)
        with self.assertRaisesRegex(ValueError, "at least one run"):
            self._verify()

    def test_relative_project_arguments_cannot_use_another_working_directory(self):
        args = list(self.arguments)
        args[1:3] = [str(p.relative_to(self.root)) for p in self.projects]
        self._write_receipt(arguments=args)
        path = self.provenance / "host-123.json"
        receipt = json.loads(path.read_text(encoding="utf-8"))
        receipt["workingDirectory"] = str(self.root / "another-root")
        native["write_json"](path, receipt)
        with self.assertRaisesRegex(ValueError, "full-group CLI invocation"):
            self._verify()


if __name__ == "__main__":
    unittest.main(verbosity=2)

"""Exercise the native provider gate with retained logs and controlled child processes."""

import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[3]
TRANSCRIPT = Path(__file__).parent / "fixtures" / "expecto275-summary.log"


def provider(*args):
    wrapper = ["cmd", "/d", "/c", str(ROOT / "build.cmd")] if os.name == "nt" else [str(ROOT / "build.sh")]
    return subprocess.run([*wrapper, "analyzer-provider", *map(str, args)], cwd=ROOT,
                          capture_output=True, text=True, timeout=180)


class ProviderQualificationControls(unittest.TestCase):
    def test_exact_retained_transcript(self):
        result = provider("--validate-retained-log", TRANSCRIPT)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        counts = next(json.loads(line) for line in result.stdout.splitlines() if line.startswith("{"))
        self.assertEqual(counts, {"run": 275, "passed": 275, "ignored": 0, "failed": 0, "errored": 0})

    def test_rejects_incomplete_ambiguous_and_failing_transcripts(self):
        clean = re.sub(r"\x1b\[[0-?]*[ -/]*[@-~]", "", TRANSCRIPT.read_text(encoding="utf-8"))
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / "summary.log"
            for modified in [
                clean.replace("275 tests run", "274 tests run"), clean.replace("275 passed", "274 passed"),
                clean.replace("0 ignored", "1 ignored"), clean.replace("0 failed", "1 failed"),
                clean.replace("0 errored", "1 errored"), clean + clean, "no summary",
            ]:
                with self.subTest(modified=modified[-100:]):
                    path.write_text(modified, encoding="utf-8")
                    self.assertNotEqual(provider("--validate-retained-log", path).returncode, 0)

    def test_provider_receipt_process_and_target_directory(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            project = root / "Tests.fsproj"
            project.write_text("<Project />", encoding="utf-8")
            compiler = root / "bin/Release/net10.0/FSharp.Compiler.Service.dll"
            compiler.parent.mkdir(parents=True)
            compiler.write_bytes(b"private compiler test bytes")
            digest = hashlib.sha256(compiler.read_bytes()).hexdigest()
            receipt = {"compilerPath": str(compiler), "compilerVersion": "43.12.402.0",
                       "compilerPublicKeyToken": "", "compilerSha256": digest,
                       "expectedCompilerSha256": digest, "matches": True, "arguments": ["--sequenced"],
                       "gcTotalAvailableMemoryBytes": 4 * 1024**3, "gcIsServer": False,
                       "gcHeapHardLimitEnvironment": "0x100000000"}
            for case, changes, action in (
                ("pass", {}, ""), ("mismatch", {"matches": False}, ""),
                ("heap", {"gcTotalAvailableMemoryBytes": 1}, ""),
                ("outside", {"compilerPath": str(root / compiler.name)}, ""),
                ("exit", {}, "sys.exit(7)"), ("timeout", {}, "time.sleep(30)"),
            ):
                with self.subTest(case=case):
                    evidence = root / case
                    (root / "run").write_text(
                        "import json, os, sys, time\nfrom pathlib import Path\n"
                        "assert sys.argv[-1] == '--sequenced'\n"
                        "assert os.environ['DOTNET_GCHeapHardLimit'] == '0x100000000'\n"
                        f"assert os.environ['RANVIER_ANALYZER_TEST_COMPILER_SHA256'] == {digest!r}\n"
                        f"receipt = {dict(receipt, **changes)!r}\n"
                        "p = Path(os.environ['RANVIER_ANALYZER_TEST_PROVENANCE_DIR'])\n"
                        "(p / 'provider-one.json').write_text(json.dumps(receipt))\n"
                        f"print(Path({str(TRANSCRIPT)!r}).read_text(encoding='utf-8'), flush=True)\n"
                        + action, encoding="utf-8")
                    result = provider("--dotnet", sys.executable, "--project", project, "--evidence-dir", evidence,
                                      "--compiler-sha256", digest, "--timeout-seconds", "2" if case == "timeout" else "30")
                    self.assertEqual(result.returncode == 0, case == "pass", result.stdout + result.stderr)
                    record = json.loads((evidence / "provider-qualification.json").read_text(encoding="utf-8"))
                    self.assertEqual(record["passed"], case == "pass")
                    self.assertEqual(record["timedOut"], case == "timeout")
                    if case == "pass":
                        self.assertEqual(record["providerReceipt"]["value"], receipt)
                        self.assertEqual(record["logSha256"], hashlib.sha256(Path(record["logPath"]).read_bytes()).hexdigest())
                    elif case == "exit":
                        self.assertEqual(record["exitCode"], 7)


if __name__ == "__main__":
    unittest.main(verbosity=2)

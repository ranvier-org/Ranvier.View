"""Drive native qualification commands from external contract tests."""

import json
import os
from pathlib import Path
import subprocess


ROOT = Path(__file__).resolve().parents[3]


def write_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value), encoding="utf-8")
    return path


def run(command, options, output):
    launcher = ["cmd", "/d", "/c", str(ROOT / "build.cmd")] if os.name == "nt" else [str(ROOT / "build.sh")]
    args = [item for key, value in options.items() for item in ("--" + key, str(value))]
    result = subprocess.run([*launcher, command, *args, "--output", str(output)],
                            cwd=ROOT, text=True, capture_output=True, timeout=240)
    if result.returncode:
        raise ValueError(result.stderr + result.stdout)
    return json.loads(output.read_text(encoding="utf-8"))

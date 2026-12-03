"""Compatibility API used by the repository CI bootstrap action."""

import json
import os
from pathlib import Path
import subprocess
import tempfile


def build_repository_config(root_config, destination, private_feeds):
    root = Path(__file__).resolve().parents[3]
    launcher = ["cmd", "/d", "/c", str(root / "build.cmd")] if os.name == "nt" else [str(root / "build.sh")]
    with tempfile.TemporaryDirectory() as temp:
        spec = Path(temp) / "private-feeds.json"
        spec.write_text(json.dumps([dict(feed, path=str(Path(feed["path"]).resolve()))
                                    for feed in private_feeds]), encoding="utf-8")
        result = subprocess.run([*launcher, "analyzer-repository-feed", "--root-config", str(root_config.resolve()),
                                 "--output", str(destination.resolve()), "--private-feeds", str(spec)],
                                cwd=root, capture_output=True, text=True)
    if result.returncode:
        raise ValueError(result.stderr + result.stdout)
    return next(json.loads(line) for line in result.stdout.splitlines() if line.startswith("{"))

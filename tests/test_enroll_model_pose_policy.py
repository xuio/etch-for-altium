from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys


ROOT = Path(__file__).parents[1]
SCRIPT = ROOT / "scripts/enroll-model-pose-policy.py"


def test_declared_move_is_reenrolled_under_its_source_identity(tmp_path: Path) -> None:
    desired = tmp_path / "desired.json"
    policy = tmp_path / "policy.json"
    desired.write_text(json.dumps({
        "resources": [{
            "name": "NEW",
            "spec": {"primitives": [{
                "kind": "component-body",
                "model_sha256": "a" * 64,
                "model_rotation": [0, 0, 0],
            }]},
        }],
    }), encoding="utf-8")
    policy.write_text(json.dumps({
        "entries": {"OLD": {"release_name": "NEW", "status": "identity-retained"}},
    }), encoding="utf-8")

    subprocess.run([
        sys.executable, str(SCRIPT),
        "--desired", str(desired),
        "--policy", str(policy),
        "--baseline", "sha256:" + "b" * 64,
    ], check=True, capture_output=True, text=True)

    result = json.loads(policy.read_text(encoding="utf-8"))
    assert set(result["entries"]) == {"OLD"}
    assert result["entries"]["OLD"]["release_name"] == "NEW"
    assert result["coverage"] == {
        "modeled_bodies": 1,
        "enrolled_bodies": 1,
        "require_exact_native_census": True,
    }

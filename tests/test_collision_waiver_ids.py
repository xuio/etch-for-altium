"""multiboard.assembly.waivers.apply refuses a collision id that the last validation of the same MbaDoc (sha256) did not
report, and refuses every waiver when no validation of that exact file is recorded."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
HASH = "ab" * 32
REAL = "0123456789abcdef" * 4


def _ids(root: Path, *args: str) -> dict:
    run = subprocess.run(["dotnet", str(ensure_cli()), "collision-waiver-ids", "--root", str(root), *args],
                         capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def test_no_validation_recorded_means_not_validated(tmp_path):
    assert _ids(tmp_path, "--hash", HASH, "--request", REAL) == {"validated": False, "unknown": []}


def test_invented_ids_are_unknown_and_reported_ids_pass(tmp_path):
    assert _ids(tmp_path, "--hash", HASH, "--record", REAL, "--request", REAL)["unknown"] == []
    verdict = _ids(tmp_path, "--hash", HASH, "--request", REAL, "--request", "s3d-coverage-1")
    assert verdict == {"validated": True, "unknown": [1]}
    # The record is bound to the MbaDoc hash: another file revision has no validation.
    assert _ids(tmp_path, "--hash", "cd" * 32, "--request", REAL)["validated"] is False
    record = next((tmp_path / "multiboard-collisions").iterdir())
    assert record.name == HASH + ".json" and json.loads(record.read_text())["collision_ids"] == [REAL]


def test_apply_checks_ids_before_writing_and_validate_records_them():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/MultiBoardAssemblyActions.cs").read_text()
    apply = source[source.index("internal static object ApplyWaivers("):]
    check = apply.index("CollisionWaiverIds.UnknownIndexes(ServerConfig.Root, hash, requestedIds)")
    assert check < apply.index("File.WriteAllText(temporary")
    assert "throw new ApiException(409, CollisionWaiverIds.UnknownCode" in apply
    validate = source[source.index("internal static object Validate("):source.index("internal static object ApplyWaivers(")]
    assert "CollisionWaiverIds.Record(ServerConfig.Root, mbaHash, findings.Select(" in validate

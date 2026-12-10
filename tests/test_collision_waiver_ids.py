"""multiboard.assembly.waivers.apply refuses a collision id that the last validation of the same MbaDoc (sha256) did not
report, and refuses every waiver when no validation of that exact file is recorded."""
from __future__ import annotations

import json
import os
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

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


def test_a_corrupt_record_counts_as_no_validation(tmp_path):
    _ids(tmp_path, "--hash", HASH, "--record", REAL)
    (tmp_path / "multiboard-collisions" / (HASH + ".json")).write_text("{not json")
    assert _ids(tmp_path, "--hash", HASH, "--request", REAL) == {"validated": False, "unknown": []}
    (tmp_path / "multiboard-collisions" / (HASH + ".json")).write_text('{"schema": "org.etch.multiboard-collision-ids", "collision_ids": [1]}')
    assert _ids(tmp_path, "--hash", HASH, "--request", REAL)["validated"] is False


def test_only_the_newest_records_are_kept(tmp_path):
    folder = tmp_path / "multiboard-collisions"
    folder.mkdir()
    old = [f"{index:064x}" for index in range(64)]
    for age, digest in enumerate(old):
        path = folder / (digest + ".json")
        path.write_text(json.dumps({"schema": "org.etch.multiboard-collision-ids", "mbadoc_sha256": digest,
                                    "collision_ids": [REAL]}))
        os.utime(path, (1_000_000 + age, 1_000_000 + age))      # old[0] is the oldest
    _ids(tmp_path, "--hash", HASH, "--record", REAL)
    names = {path.name for path in folder.iterdir()}
    assert len(names) == 64 and HASH + ".json" in names and old[0] + ".json" not in names
    assert _ids(tmp_path, "--hash", old[0], "--request", REAL)["validated"] is False
    assert _ids(tmp_path, "--hash", old[1], "--request", REAL)["unknown"] == []

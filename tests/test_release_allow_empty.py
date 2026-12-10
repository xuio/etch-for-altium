"""release.run ledger: an expected_paths entry may declare allow_empty (P06 ruling); the ledger records it as
declared-empty, every other zero-byte artifact still fails. A failed release.run releases the documents it opened."""
import json
from pathlib import Path

from tests.providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"
H = "sha256:" + "0" * 64


def _request(root: Path, expected: list) -> dict:
    return {"schema": "org.etch.release-artifact-request", "version": "2.0.0", "run_id": "r1",
            "source": {"document_hashes": {}, "library_hashes": {}, "plan_hash": H, "provider_fingerprint": H},
            "generator": {"identity": "folder:Folder Structure", "settings_hash": H, "outjob_hash": H},
            "variant": None, "artifact_root": str(root), "started_utc": "t0", "finished_utc": "t1", "expected_paths": expected}


def test_declared_empty_artifact_is_recorded_and_undeclared_empty_still_fails(tmp_path):
    root = tmp_path / "out"
    root.mkdir()
    (root / "a.GTL").write_bytes(b"G04*\nM02*\n")
    (root / "macro.APR_LIB").write_bytes(b"")
    results = run_json("project-package", [
        {"op": "release-ledger", "request": _request(root, ["a.GTL", {"path": "macro.APR_LIB", "allow_empty": True}])},
        {"op": "release-ledger", "request": _request(root, ["a.GTL", "macro.APR_LIB"])},
        {"op": "release-ledger", "request": _request(root, [{"path": "a.GTL", "allow_empty": True}, {"path": "macro.APR_LIB", "allow_empty": False}])},
        {"op": "release-ledger", "request": _request(root, ["a.GTL", {"path": "macro.APR_LIB", "allow_empty": True, "x": 1}])},
    ])
    ledger = results[0]
    rows = {row["relative_path"]: row for row in ledger["artifacts"]}
    assert rows["macro.APR_LIB"]["bytes"] == 0 and rows["macro.APR_LIB"]["declared_empty"] is True
    assert "declared_empty" not in rows["a.GTL"]  # a non-empty file never carries the flag
    assert results[1] == {"error": "Zero-byte artifact: macro.APR_LIB"}
    assert results[2] == {"error": "Zero-byte artifact: macro.APR_LIB"}
    assert "error" in results[3]
    verified = run_json("project-package", [{"op": "verify-ledger", "ledger": ledger}])[0]
    assert verified["status"] == "verified" and verified["artifact_count"] == 2


def test_release_run_accepts_allow_empty_entries():
    text = (SRC / "Etch.Plugin" / "ReleaseActions.cs").read_text()
    assert '"allow_empty"' in text and "ExpectedEntries(" in text


def test_failed_release_run_releases_its_documents():
    # release.run retains the project documents like outjob.run only when it succeeded (warm-eligible); a failed
    # run falls through to the lifecycle close, so no document of the job stays open (no STALE_OPEN_DOCUMENT later).
    text = (SRC / "Etch.Plugin" / "DocumentLifecycle.cs").read_text()
    actions = text.split("private static readonly string[] Actions = [", 1)[1].split("]", 1)[0]
    assert '"outjob.run"' in actions and '"release.run"' in actions
    assert '!WarmDocuments.Eligible(_job.Action, state.Path) || actionOutcome == "succeeded"' in text

import hashlib
import json
import subprocess
from copy import deepcopy
from pathlib import Path

from etch_for_altium.library_state import content_hash


ROOT = Path(__file__).parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
ROLES = (
    "save-freshness", "lifecycle-plan", "lifecycle-approval", "lifecycle-apply",
    "lifecycle-second-plan", "fleet", "inbox", "history", "placement-solver",
    "placement-checker", "placement-review", "placement-intake", "native-carriers",
    "si-pi-manifest", "cam-capture",
)


def gate_manifest_hash(value: dict) -> str:
    payload = deepcopy(value)
    payload.pop("content_hash", None)
    payload.pop("candidate_root", None)
    payload.get("worker", {}).pop("process_id", None)
    for field in ("candidate_files", "production_files"):
        for row in payload.get(field, []): row.pop("path", None)
    return content_hash(payload)


def build_fixture(tmp_path: Path) -> Path:
    artifacts = []
    for role in ROLES:
        path = tmp_path / f"{role}.json"
        path.write_text(json.dumps({"schema": f"org.etch.test.{role}", "status": "passed", "binding": "same"}), encoding="utf-8")
        artifacts.append({"role": role, "path": path.name, "sha256": "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()})
    manifest = {
        "schema": "org.etch.operations-integrated-gate", "version": "1.0.0",
        "candidate_root": r"C:\Etch\canaries\etch-operations-m18\candidate",
        "source_commit": "a" * 40, "worker": {"sha256": "sha256:" + "b" * 64},
        "artifacts": artifacts,
        "assertions": [{"artifact_role": role, "pointer": "/status", "equals": "passed"} for role in ROLES],
        "bindings": [{"left_role": "lifecycle-plan", "left_pointer": "/binding", "right_role": "lifecycle-apply", "right_pointer": "/binding"}],
        "candidate_files": [{"path": r"C:\Etch\canaries\etch-operations-m18\candidate\Board.PcbDoc", "before_sha256": "sha256:" + "1" * 64, "after_sha256": "sha256:" + "2" * 64}],
        "production_files": [{"path": r"C:\Etch\production\Released.PcbLib", "before_sha256": "sha256:" + "3" * 64, "after_sha256": "sha256:" + "3" * 64}],
    }
    manifest["content_hash"] = gate_manifest_hash(manifest)
    path = tmp_path / "manifest.json"
    path.write_text(json.dumps(manifest), encoding="utf-8")
    return path


def run(path: Path, *, check: bool = True):
    return subprocess.run(["dotnet", str(CLI), "verify-operations-integrated-gate", "--input", str(path)], capture_output=True, text=True, check=check)


def test_integrated_gate_is_deterministic_and_altium_free(tmp_path: Path):
    path = build_fixture(tmp_path)
    first = json.loads(run(path).stdout)
    second = json.loads(run(path).stdout)
    assert first == second
    assert first["status"] == "passed"
    assert first["artifact_count"] == 15
    assert first["assertion_count"] == 15
    assert first["altium_required"] is False
    assert first["production_unchanged"] is True


def test_integrated_gate_fails_closed_on_artifact_tamper(tmp_path: Path):
    path = build_fixture(tmp_path)
    (tmp_path / "fleet.json").write_text('{"status":"changed"}', encoding="utf-8")
    result = run(path, check=False)
    assert result.returncode == 1
    assert "Artifact hash mismatch for fleet" in result.stderr


def test_integrated_gate_fails_closed_on_production_churn(tmp_path: Path):
    path = build_fixture(tmp_path)
    value = json.loads(path.read_text())
    value["production_files"][0]["after_sha256"] = "sha256:" + "4" * 64
    value["content_hash"] = gate_manifest_hash(value)
    path.write_text(json.dumps(value), encoding="utf-8")
    result = run(path, check=False)
    assert result.returncode == 1
    assert "Production hash changed" in result.stderr


def test_integrated_gate_fails_closed_on_semantic_mismatch(tmp_path: Path):
    path = build_fixture(tmp_path)
    value = json.loads(path.read_text())
    value["assertions"][0]["equals"] = "fresh"
    value["content_hash"] = gate_manifest_hash(value)
    path.write_text(json.dumps(value), encoding="utf-8")
    result = run(path, check=False)
    assert result.returncode == 1
    assert "Assertion failed" in result.stderr


def test_integrated_gate_identity_excludes_machine_local_locations(tmp_path: Path):
    path = build_fixture(tmp_path)
    first = json.loads(run(path).stdout)
    value = json.loads(path.read_text())
    value["candidate_root"] = r"D:\DifferentCheckout\candidate"
    value["worker"]["process_id"] = 98765
    value["candidate_files"][0]["path"] = r"D:\DifferentCheckout\candidate\Board.PcbDoc"
    value["production_files"][0]["path"] = r"D:\DifferentCheckout\production\Released.PcbLib"
    value["content_hash"] = gate_manifest_hash(value)
    path.write_text(json.dumps(value), encoding="utf-8")
    second = json.loads(run(path).stdout)
    assert second["manifest_hash"] == first["manifest_hash"]
    assert second["content_hash"] == first["content_hash"]

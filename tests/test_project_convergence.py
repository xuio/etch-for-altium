from __future__ import annotations

import hashlib
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
VOLATILE = {"content_hash", "generated_utc", "observed_utc", "applied_utc", "model_path", "native_path", "model_asset_sha256", "raw_sha256", "model_checksum", "unique_id"}


def canonical(value, key=None):
    if isinstance(value, dict):
        return {name: canonical(value[name], name) for name in sorted(value) if name not in VOLATILE}
    if isinstance(value, list):
        rows = [canonical(item, key) for item in value]
        if key in {"primitives", "approvals", "risks", "required_approvals", "ignore_changes"}:
            rows.sort(key=lambda row: json.dumps(row, sort_keys=True, separators=(",", ":")))
        elif key in {"resources", "operations"} and all(isinstance(row, dict) and "address" in row for row in rows):
            rows.sort(key=lambda row: row["address"])
        elif key == "blockers" and all(isinstance(row, dict) and "id" in row for row in rows):
            rows.sort(key=lambda row: row["id"])
        return rows
    return value


def stamp(value: dict) -> dict:
    payload = json.dumps(canonical(value), ensure_ascii=False, separators=(",", ":"))
    value["content_hash"] = "sha256:" + hashlib.sha256(payload.encode()).hexdigest()
    return value


def member_plan(address: str, changed: bool, tier: str = "low") -> dict:
    operations = [{"address": address, "action": "update", "required_tier": tier}] if changed else []
    return stamp({"schema": "org.etch.test-member-plan", "version": "1.0.0", "required_tier": tier,
                  "policy_hash": "sha256:" + "1" * 64, "provider_fingerprint": "sha256:" + "2" * 64,
                  "operations": operations, "blockers": [], "summary": {"change_count": len(operations)}})


def fixture(tmp_path: Path, active=True):
    pairs = [
        ("lib", "library", "library.state.plan", "library.state.apply"),
        ("sch", "schematic", "schematic.sheet_plan.plan", "schematic.sheet_plan.apply"),
        ("pcb", "board", "design.pcb.plan", "design.pcb.apply"),
        ("out", "output", "design.outjob.plan", "design.outjob.apply"),
    ]
    members = []
    index = {"plans": {}}
    for number, (identity, stage, plan_action, apply_action) in enumerate(pairs):
        plan_path = tmp_path / f"{identity}.plan.json"
        plan_path.write_text(json.dumps(member_plan(identity, active and identity == "sch", "elevated" if identity == "sch" else "low")))
        index["plans"][identity] = str(plan_path)
        members.append({"id": identity, "stage": stage, "depends_on": [] if number == 0 else [pairs[number - 1][0]],
                        "plan_action": plan_action, "apply_action": apply_action, "plan_params": {}, "apply_params": {},
                        "plan_output_path": str(plan_path), "resource_paths": [str(tmp_path / "candidate" / f"{identity}.native")]})
    request = {"schema": "org.etch.project-convergence-request", "version": "0.1.0-experimental", "project_id": "test", "members": members}
    request_path = tmp_path / "request.json"; request_path.write_text(json.dumps(request))
    index_path = tmp_path / "members.json"; index_path.write_text(json.dumps(index))
    return request_path, index_path


def run(*args):
    return subprocess.run(["dotnet", str(CLI), *args], check=False, capture_output=True, text=True)


def test_composite_plan_binds_explicit_graph_members_and_one_elevated_tier(tmp_path: Path):
    request, members = fixture(tmp_path); output = tmp_path / "composite.json"
    result = run("convergence-compose", "--request", str(request), "--members", str(members), "--output", str(output))
    assert result.returncode == 0, result.stderr
    plan = json.loads(output.read_text())
    assert plan["version"] == "0.1.0-experimental"
    assert [row["id"] for row in plan["dependency_graph"]] == ["lib", "sch", "pcb", "out"]
    assert [row["id"] for row in plan["active_members"]] == ["sch"]
    assert {row["id"] for row in plan["empty_members"]} == {"lib", "pcb", "out"}
    assert plan["required_tier"] == "elevated"
    assert run("convergence-verify", "--input", str(output)).returncode == 0
    plan["active_members"][0]["member_plan_hash"] = "sha256:" + "f" * 64
    output.write_text(json.dumps(plan))
    assert run("convergence-verify", "--input", str(output)).returncode != 0


def test_empty_second_composite_plan_is_explicit(tmp_path: Path):
    request, members = fixture(tmp_path, active=False); output = tmp_path / "second.json"
    assert run("convergence-compose", "--request", str(request), "--members", str(members), "--output", str(output)).returncode == 0
    plan = json.loads(output.read_text())
    assert plan["summary"]["empty"] is True
    assert plan["summary"]["active_member_count"] == 0
    assert len(plan["empty_members"]) == 4


def test_design_manifest_stamper_uses_path_independent_manifest_identity(tmp_path: Path):
    manifest = {
        "schema": "org.etch.design-manifest", "version": "2.0.0",
        "document_kind": "pcbdoc", "document_id": "pcbdoc:test",
        "native": {"path": r"C:\\one\\Board.PcbDoc", "sha256": "sha256:" + "1" * 64,
                   "provider_fingerprint": "sha256:" + "2" * 64},
        "policy_hash": "sha256:" + "3" * 64, "roots": {},
        "content_hash": "sha256:" + "0" * 64,
    }
    source = tmp_path / "manifest.json"; output = tmp_path / "stamped.json"
    source.write_text(json.dumps(manifest))
    first = run("stamp-design-manifest", "--input", str(source), "--output", str(output))
    assert first.returncode == 0, first.stderr
    first_hash = json.loads(output.read_text())["content_hash"]
    manifest["native"]["path"] = r"D:\\fresh-checkout\\Board.PcbDoc"
    source.write_text(json.dumps(manifest))
    second = run("stamp-design-manifest", "--input", str(source), "--output", str(output))
    assert second.returncode == 0, second.stderr
    assert json.loads(output.read_text())["content_hash"] == first_hash

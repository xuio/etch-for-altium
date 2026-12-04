from __future__ import annotations

import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.declared_moves import CAPABILITIES, plan, stamp
from etch_for_altium.design_merkle import qualified_hash
from providerdata_cli import LAZY_CLI  # noqa: E402


ROOT = Path(__file__).parents[1]
CLI = LAZY_CLI  # builds the Release ProviderDataCli on first use; skips without dotnet
PROVIDER = qualified_hash({"fixture": "m-t1-provider"})
PAYLOAD = qualified_hash({"semantic": "unchanged"})


def catalog(rows: list[dict]) -> dict:
    return stamp({"schema": "org.etch.resource-catalog", "version": "2.0.0",
                  "provider_fingerprint": PROVIDER, "resources": rows})


def row(kind: str, address: str, name: str, stable: str) -> dict:
    return {"address": address, "resource_kind": kind, "native_name": name,
            "stable_identity": stable, "semantic_payload_hash": PAYLOAD}


def move_set(before: dict, after: dict, moves: list[dict]) -> dict:
    return stamp({"schema": "org.etch.declared-move-set", "version": "2.0.0",
                  "provider_fingerprint": PROVIDER, "observed_root": before["content_hash"],
                  "desired_root": after["content_hash"], "moves": moves})


def declaration(kind: str, source: str, target: str, old: str, new: str, stable: str) -> dict:
    return {"id": "move-" + kind, "resource_kind": kind, "from_address": source,
            "to_address": target, "from_name": old, "to_name": new, "stable_identity": stable}


def test_dotnet_and_independent_python_reproduce_uniform_supported_move_plan(tmp_path: Path):
    supported = [kind for kind, capability in CAPABILITIES.items() if capability[0]]
    before_rows, after_rows, moves = [], [], []
    for index, kind in enumerate(supported):
        source = f"{kind}/old-{index}"
        target = f"{kind}/new-{index}" if CAPABILITIES[kind][1] else source
        stable = f"native:{kind}:{index}"
        before_rows.append(row(kind, source, "OLD_" + str(index), stable))
        after_rows.append(row(kind, target, "NEW_" + str(index), stable))
        moves.append(declaration(kind, source, target, "OLD_" + str(index), "NEW_" + str(index), stable))
    before, after = catalog(before_rows), catalog(after_rows); declarations = move_set(before, after, moves)
    expected = plan(before, after, declarations)
    for name, value in (("before", before), ("after", after), ("moves", declarations)):
        (tmp_path / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
    output = tmp_path / "plan.json"
    result = subprocess.run(["dotnet", str(CLI), "plan-declared-moves", "--observed", str(tmp_path / "before.json"),
                             "--desired", str(tmp_path / "after.json"), "--moves", str(tmp_path / "moves.json"), "--output", str(output)],
                            check=True, capture_output=True, text=True)
    native = json.loads(result.stdout)
    assert native == expected
    assert native["summary"] == {"move_count": len(supported), "blocker_count": 0, "supported_kind_count": len(supported)}


@pytest.mark.parametrize("kind", [kind for kind, capability in CAPABILITIES.items() if not capability[0]])
def test_native_identity_walls_are_explicit_and_fail_closed(kind: str):
    source, target, stable = f"{kind}/old", f"{kind}/new", "native:" + kind
    before, after = catalog([row(kind, source, "OLD", stable)]), catalog([row(kind, target, "NEW", stable)])
    result = plan(before, after, move_set(before, after, [declaration(kind, source, target, "OLD", "NEW", stable)]))
    assert result["summary"]["move_count"] == 0
    assert result["blockers"] == [{"id": "move-" + kind, "code": CAPABILITIES[kind][4],
                                    "from_address": source, "to_address": target, "detail": CAPABILITIES[kind][3]}]


def test_undeclared_identity_change_is_drift_not_delete_create():
    before = catalog([row("variant", "variant/old", "OLD", "uid:1")])
    after = catalog([row("variant", "variant/new", "NEW", "uid:1")])
    result = plan(before, after, move_set(before, after, []))
    assert [item["code"] for item in result["blockers"]] == ["UNDECLARED_IDENTITY_CHANGE"]
    assert result["operations"] == []


def test_declared_move_cannot_drop_a_continuity_surface():
    before = catalog([row("variant", "variant/stable", "OLD", "uid:1")])
    after = catalog([row("variant", "variant/stable", "NEW", "uid:1")])
    move = declaration("variant", "variant/stable", "variant/stable", "OLD", "NEW", "uid:1")
    move["continuity_surfaces"] = ["history", "receipt", "cache"]
    result = plan(before, after, move_set(before, after, [move]))
    assert [item["code"] for item in result["blockers"]] == ["CONTINUITY_SURFACE_SET_INCOMPLETE"]


def test_readback_and_continuity_commit_preserve_binding_identities(tmp_path: Path):
    before = catalog([row("variant", "variant/stable", "OLD", "uid:1")])
    after = catalog([row("variant", "variant/stable", "NEW", "uid:1")])
    declarations = move_set(before, after, [declaration("variant", "variant/stable", "variant/stable", "OLD", "NEW", "uid:1")])
    native_plan = plan(before, after, declarations)
    continuity = stamp({"schema": "org.etch.resource-continuity-state", "version": "2.0.0", "bindings": [
        {"surface": surface, "stable_identity": "uid:1", "resource_address": "variant/stable", "native_name": "OLD",
         "binding_hash": qualified_hash({"surface": surface, "original": True})}
        for surface in ("history", "blessing-ledger", "receipt", "cache")], "lineage": []})
    for name, value in (("plan", native_plan), ("after", after), ("state", continuity)):
        (tmp_path / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
    verification_path = tmp_path / "verification.json"
    subprocess.run(["dotnet", str(CLI), "verify-declared-moves", "--plan", str(tmp_path / "plan.json"),
                    "--observed-after", str(tmp_path / "after.json"), "--output", str(verification_path)], check=True, capture_output=True)
    output = tmp_path / "continuity-after.json"
    subprocess.run(["dotnet", str(CLI), "commit-declared-move-continuity", "--state", str(tmp_path / "state.json"),
                    "--plan", str(tmp_path / "plan.json"), "--verification", str(verification_path), "--output", str(output)], check=True, capture_output=True)
    committed = json.loads(output.read_text())
    assert {item["resource_address"] for item in committed["bindings"]} == {"variant/stable"}
    assert [item["binding_hash"] for item in committed["bindings"]] == [item["binding_hash"] for item in continuity["bindings"]]
    assert committed["previous_state_hash"] == continuity["content_hash"]
    assert committed["lineage"][0]["stable_identity"] == "uid:1"


def test_readback_rejects_unrelated_catalog_churn(tmp_path: Path):
    before = catalog([row("variant", "variant/stable", "OLD", "uid:1")])
    desired = catalog([row("variant", "variant/stable", "NEW", "uid:1")])
    declarations = move_set(before, desired, [declaration("variant", "variant/stable", "variant/stable", "OLD", "NEW", "uid:1")])
    native_plan = plan(before, desired, declarations)
    observed_after = catalog(desired["resources"] + [row("net", "net/unrelated", "UNRELATED", "net:2")])
    for name, value in (("plan", native_plan), ("after", observed_after)):
        (tmp_path / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "verify-declared-moves", "--plan", str(tmp_path / "plan.json"),
                             "--observed-after", str(tmp_path / "after.json")], capture_output=True, text=True)
    assert result.returncode == 3
    verification = json.loads(result.stdout)
    assert verification["status"] == "failed"
    assert [item["code"] for item in verification["errors"]] == ["POST_MOVE_CATALOG_ROOT_MISMATCH"]


def test_continuity_commit_requires_every_bound_surface(tmp_path: Path):
    before = catalog([row("variant", "variant/stable", "OLD", "uid:1")])
    after = catalog([row("variant", "variant/stable", "NEW", "uid:1")])
    native_plan = plan(before, after, move_set(before, after, [declaration("variant", "variant/stable", "variant/stable", "OLD", "NEW", "uid:1")]))
    continuity = stamp({"schema": "org.etch.resource-continuity-state", "version": "2.0.0", "bindings": [
        {"surface": surface, "stable_identity": "uid:1", "resource_address": "variant/stable", "native_name": "OLD",
         "binding_hash": qualified_hash({"surface": surface})}
        for surface in ("history", "receipt", "cache")], "lineage": []})
    for name, value in (("plan", native_plan), ("after", after), ("state", continuity)):
        (tmp_path / f"{name}.json").write_text(json.dumps(value), encoding="utf-8")
    verification = tmp_path / "verification.json"
    subprocess.run(["dotnet", str(CLI), "verify-declared-moves", "--plan", str(tmp_path / "plan.json"),
                    "--observed-after", str(tmp_path / "after.json"), "--output", str(verification)], check=True, capture_output=True)
    result = subprocess.run(["dotnet", str(CLI), "commit-declared-move-continuity", "--state", str(tmp_path / "state.json"),
                             "--plan", str(tmp_path / "plan.json"), "--verification", str(verification),
                             "--output", str(tmp_path / "continuity-after.json")], capture_output=True, text=True)
    assert result.returncode != 0
    assert "Continuity requires exactly one blessing-ledger binding" in result.stderr

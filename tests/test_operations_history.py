from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path
from copy import deepcopy

from etch_for_altium.approval_contract import create_decision
from etch_for_altium.library_state import content_hash
from etch_for_altium.operations_history import HistoryReader, history_hash_payload, project_snapshot_semantic_hash
from etch_for_altium.operations_server import EvidenceRoot, OperationsApplication, OperationsConfig
from etch_for_altium.etch_cli import main as etch_main

ROOT = Path(__file__).parents[1]


def _config(tmp_path: Path) -> tuple[OperationsConfig, Path]:
    root = tmp_path / "evidence"; root.mkdir()
    token = tmp_path / "token.txt"; token.write_text("x" * 32, encoding="utf-8")
    return OperationsConfig(
        bind="127.0.0.1", port=8770, roots=(EvidenceRoot("history", root.resolve()),),
        altium_url="http://127.0.0.1:8766", altium_token_file=token,
        max_entries=64, max_json_bytes=128_000, max_artifact_bytes=128_000,
    ), root


def _snapshot(path: Path, release: str, *, document_hash: str, net_name: str = "AUDIO_IN") -> None:
    state = {
        "schema": "org.etch.project-snapshot", "version": "1.1.0",
        "project_path": r"C:\Candidates\History\History.PrjPcb",
        "project_sha256": hashlib.sha256(("project-" + release).encode()).hexdigest(),
        "compiled": True, "needs_compile": False, "violation_count": 0,
        "documents": [{"path": r"C:\Candidates\History\Audio.SchDoc", "sha256": document_hash,
                       "kind": "SCH", "physical_document": True, "virtual_document": False}],
        "schematic_connectivity": {"nets": [{
            "name": net_name, "full_name": net_name, "harness_type": None,
            "pins": [
                {"designator": "R1", "pin": "1", "pin_name": "1", "sheet": "AUDIO", "inferred_from_harness": False},
                {"designator": "U1", "pin": "2", "pin_name": "IN", "sheet": "AUDIO", "inferred_from_harness": False},
            ],
        }]},
        "schematic_topology": {"changed": False, "resources": []},
        "variants": {"variants": []}, "harnesses": {"harnesses": []},
        "project_parameters": {"parameters": []}, "messages": {}, "authority": "native fixture snapshot",
    }
    value = {"release_id": release, "state": state}
    value["semantic_hash"] = project_snapshot_semantic_hash(value)
    path.write_text(json.dumps(value), encoding="utf-8")


def _lineage(root: Path, *, before_hash: str, after_hash: str, affected_nets: list[str], address: str) -> tuple[dict, Path]:
    capture = root / "native-after.png"
    capture.write_bytes(b"\x89PNG\r\n\x1a\n" + b"native painter fixture")
    plan = {
        "schema": "org.etch.history-test-plan", "version": "1.0.0",
        "target_path": r"C:\Candidates\History\Audio.SchDoc",
        "native_sha256": "sha256:" + before_hash,
        "policy_hash": "sha256:" + "2" * 64,
        "provider_fingerprint": "sha256:" + "3" * 64,
        "operations": [{"address": address, "action": "update", "risk": "low",
                        "affected_nets": affected_nets,
                        "changes": [{"path": "/name", "before": affected_nets[0] if affected_nets else "old", "after": affected_nets[-1] if affected_nets else "new"}]}],
        "blockers": [], "summary": {"operation_count": 1, "required_tier": "low"},
    }
    plan["content_hash"] = content_hash(plan)
    plan_path = root / "release.plan.json"; plan_path.write_text(json.dumps(plan), encoding="utf-8")
    decision = create_decision(
        plan, principal_identity="operator:history", principal_kind="operator",
        channel="cli", mode="operator-directed", tier="low", directive_ref=None,
        decision_unix_ms=1787429000000, assertion_hash="sha256:" + "4" * 64,
    )
    receipt = {
        "schema": "org.etch.history-test-apply-receipt", "version": "1.0.0", "status": "converged",
        "path": r"C:\Candidates\History\Audio.SchDoc", "plan_hash": plan["content_hash"],
        "native_sha256_before": before_hash, "native_sha256_after": after_hash,
        "decision": decision, "decision_hash": decision["content_hash"],
        "captures": [{"role": "after", "path": capture.name,
                      "sha256": hashlib.sha256(capture.read_bytes()).hexdigest(),
                      "source_sha256": after_hash, "authority": "Altium native painter capture"}],
    }
    receipt["content_hash"] = content_hash(receipt)
    receipt_path = root / "release.apply.receipt.json"; receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    return plan, receipt_path


def test_one_net_rename_has_minimal_blame_deterministic_notes_and_native_capture(tmp_path: Path):
    config, root = _config(tmp_path)
    before_hash = hashlib.sha256(b"before native").hexdigest()
    after_hash = hashlib.sha256(b"after native").hexdigest()
    before = root / "RevA1.snapshot.json"; after = root / "RevA2.snapshot.json"
    _snapshot(before, "RevA.1", document_hash=before_hash, net_name="AUDIO_IN")
    _snapshot(after, "RevA.2", document_hash=after_hash, net_name="AUDIO_INPUT")
    plan, _ = _lineage(root, before_hash=before_hash, after_hash=after_hash,
                       affected_nets=["AUDIO_IN", "AUDIO_INPUT"], address="schematic.net[AUDIO_IN]")
    first = HistoryReader(config).compare(str(before), str(after))
    second = HistoryReader(config).compare(str(before), str(after))
    assert first["status"] == "clean" and first["content_hash"] == second["content_hash"]
    assert first["release_notes_markdown"] == second["release_notes_markdown"]
    assert first["semantic_diff"]["summary"] == {
        "changed_documents": 1, "added_nets": 0, "removed_nets": 0,
        "renamed_nets": 1, "modified_nets": 0, "topology_changes": 0,
    }
    assert first["semantic_diff"]["net_changes"] == [{
        "change": "renamed", "before_name": "AUDIO_IN", "after_name": "AUDIO_INPUT",
        "pins": ["R1.1|1|AUDIO|harness=false", "U1.2|IN|AUDIO|harness=false"], "harness_type": None,
    }]
    assert len(first["resource_history"]) == len(first["net_blame"][0]["entries"]) == 1
    assert first["resource_history"][0]["plan_hash"] == plan["content_hash"]
    assert first["net_blame"][0]["entries"][0]["principal"] == {"identity": "operator:history", "kind": "operator"}
    assert len(first["native_captures"]) == 1 and first["native_captures"][0]["kind"] == "capture"
    assert "Renamed `AUDIO_IN` to `AUDIO_INPUT`." in first["release_notes_markdown"]


def test_one_resource_change_is_minimal_without_inventing_net_history(tmp_path: Path):
    config, root = _config(tmp_path)
    before_hash = hashlib.sha256(b"before resource").hexdigest()
    after_hash = hashlib.sha256(b"after resource").hexdigest()
    before = root / "RevB1.snapshot.json"; after = root / "RevB2.snapshot.json"
    _snapshot(before, "RevB.1", document_hash=before_hash)
    _snapshot(after, "RevB.2", document_hash=after_hash)
    _lineage(root, before_hash=before_hash, after_hash=after_hash,
             affected_nets=[], address="schematic.annotation[NOTE1]")
    history = HistoryReader(config).compare(str(before), str(after))
    assert history["status"] == "clean"
    assert len(history["semantic_diff"]["document_changes"]) == 1
    assert history["semantic_diff"]["net_changes"] == [] and history["net_blame"] == []
    assert [(row["address"], row["action"]) for row in history["resource_history"]] == [("schematic.annotation[NOTE1]", "update")]


def test_history_fails_closed_on_unattributed_net_and_dashboard_uses_same_reader(tmp_path: Path):
    config, root = _config(tmp_path)
    before_hash = hashlib.sha256(b"before unbound").hexdigest()
    after_hash = hashlib.sha256(b"after unbound").hexdigest()
    before = root / "RevC1.snapshot.json"; after = root / "RevC2.snapshot.json"
    _snapshot(before, "RevC.1", document_hash=before_hash, net_name="OLD")
    _snapshot(after, "RevC.2", document_hash=after_hash, net_name="NEW")
    _lineage(root, before_hash=before_hash, after_hash=after_hash,
             affected_nets=[], address="schematic.resource[unrelated]")
    reader = HistoryReader(config)
    catalog = reader.catalog()
    assert catalog["release_count"] == 2 and not catalog["integrity_findings"]
    before_id, after_id = [row["id"] for row in catalog["releases"]]
    app = OperationsApplication(config, bridge_factory=lambda: None)
    status, payload, _, _ = app.dispatch("GET", f"/api/v1/history?before={before_id}&after={after_id}", "127.0.0.1")
    result = json.loads(payload)
    assert status == 200 and result["status"] == "blocked"
    assert result["content_hash"] == reader.compare(before_id, after_id)["content_hash"]
    assert [finding["code"] for finding in result["findings"]] == ["NET_CHANGE_UNATTRIBUTED"]
    status, payload, _, _ = app.dispatch("GET", "/api/v1/history?before=only", "127.0.0.1")
    assert status == 400 and json.loads(payload)["error"]["code"] == "HISTORY_RELEASE_PAIR_REQUIRED"


def test_failed_apply_receipt_never_receives_blame_and_cli_uses_shared_reader(tmp_path: Path, capsys):
    config, root = _config(tmp_path)
    before_hash = hashlib.sha256(b"before failed").hexdigest()
    after_hash = hashlib.sha256(b"after failed").hexdigest()
    before = root / "RevD1.snapshot.json"; after = root / "RevD2.snapshot.json"
    _snapshot(before, "RevD.1", document_hash=before_hash, net_name="OLD_NET")
    _snapshot(after, "RevD.2", document_hash=after_hash, net_name="NEW_NET")
    _, receipt_path = _lineage(root, before_hash=before_hash, after_hash=after_hash,
                               affected_nets=["OLD_NET", "NEW_NET"], address="schematic.net[OLD_NET]")
    receipt = json.loads(receipt_path.read_text()); receipt["status"] = "rolled_back"
    receipt["content_hash"] = content_hash(receipt); receipt_path.write_text(json.dumps(receipt), encoding="utf-8")
    result = HistoryReader(config).compare(str(before), str(after))
    assert result["status"] == "blocked" and result["lineage"] == [] and result["resource_history"] == []
    assert {finding["code"] for finding in result["findings"]} == {"NET_CHANGE_UNATTRIBUTED", "DOCUMENT_CHANGE_UNATTRIBUTED"}

    config_path = tmp_path / "operations.json"
    config_path.write_text(json.dumps({
        "schema": "org.etch.operations-server-config", "version": "1.0.0",
        "bind": "127.0.0.1", "port": 8770,
        "roots": [{"name": "history", "path": str(root)}],
        "altium": {"url": "http://127.0.0.1:8766", "token_file": str(config.altium_token_file)},
        "max_entries": 64, "max_json_bytes": 128000, "max_artifact_bytes": 128000,
    }), encoding="utf-8")
    assert etch_main(["ops", "history", "--ops-config", str(config_path), "--before", str(before), "--after", str(after)]) == 3
    assert json.loads(capsys.readouterr().out)["content_hash"] == result["content_hash"]


def test_checked_in_minimal_release_history_fixtures_are_stable(tmp_path: Path):
    token = tmp_path / "token.txt"; token.write_text("x" * 32, encoding="utf-8")
    expected = {
        "one-net": ("sha256:e5c3a0d3fecb0c3716a6e8316d70eae8cd1d1ecceec1004cf0aa3bc0e2e4b389", 1, 1),
        "one-resource": ("sha256:0d2758c511b0015fc453b577453a818a93e65f95cacb5c57523de0e3a4e69d30", 1, 0),
    }
    for name, (digest, resources, nets) in expected.items():
        root = (ROOT / "fixtures/operations-history" / name).resolve()
        config = OperationsConfig(bind="127.0.0.1", port=8770, roots=(EvidenceRoot(name, root),),
                                  altium_url="http://127.0.0.1:8766", altium_token_file=token,
                                  max_entries=32, max_json_bytes=128_000, max_artifact_bytes=128_000)
        result = HistoryReader(config).compare(str(root / "before.snapshot.json"), str(root / "after.snapshot.json"))
        assert result["status"] == "clean" and result["content_hash"] == digest
        assert len(result["resource_history"]) == resources and len(result["semantic_diff"]["net_changes"]) == nets

        # Advisory filesystem metadata remains visible, but the exact canonical
        # pre-hash form structurally excludes the full volatile-key class.
        assert result["before"]["mtime_utc"]
        payload = history_hash_payload(result)
        keys: list[str] = []
        def collect(value):
            if isinstance(value, dict):
                keys.extend(value)
                for child in value.values(): collect(child)
            elif isinstance(value, list):
                for child in value: collect(child)
        collect(payload)
        denied = [key for key in keys if "mtime" in key.casefold() or "path" in key.casefold()
                  or "host" in key.casefold() or key in {"root", "id", "artifact_id", "receipt_id", "apply_receipt_id", "source_id", "source_receipt_id"}]
        assert denied == []

        # Git checkout mtimes and evidence-root names cannot change identity.
        original_times = {path: path.stat().st_mtime_ns for path in root.iterdir() if path.is_file()}
        try:
            for path in original_times:
                os.utime(path, ns=(1_700_000_000_000_000_000, 1_700_000_000_000_000_000))
            relocated = OperationsConfig(bind="127.0.0.1", port=8770,
                roots=(EvidenceRoot("different-checkout-root", root),),
                altium_url="http://127.0.0.1:8766", altium_token_file=token,
                max_entries=32, max_json_bytes=128_000, max_artifact_bytes=128_000)
            assert HistoryReader(relocated).compare(
                str(root / "before.snapshot.json"), str(root / "after.snapshot.json"))["content_hash"] == digest
        finally:
            for path, mtime in original_times.items():
                os.utime(path, ns=(mtime, mtime))


def test_project_snapshot_semantic_hash_is_checkout_location_independent():
    source = json.loads((ROOT / "fixtures/operations-history/one-net/before.snapshot.json").read_text())
    relocated = deepcopy(source)
    relocated["state"]["project_path"] = r"D:\FreshCheckout\OperationsHistory\History.PrjPcb"
    relocated["state"]["documents"][0]["path"] = r"D:\FreshCheckout\OperationsHistory\Audio.SchDoc"
    assert project_snapshot_semantic_hash(relocated) == project_snapshot_semantic_hash(source)

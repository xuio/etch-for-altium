from __future__ import annotations

import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium.library_state import content_hash
from etch_for_altium.approval_contract import create_decision
from etch_for_altium.operations_server import (
    ArtifactInventory,
    DecisionRelay,
    EvidenceRoot,
    FleetReader,
    InboxReader,
    OperationsApplication,
    OperationsConfig,
    RelayConfig,
    RelayFailure,
    TopConfirmationStore,
    is_loopback,
)


class FakeBridge:
    def health(self):
        return {
            "processId": 1234,
            "worker": {
                "ready": True,
                "generation": 7,
                "sha256": "a" * 64,
                "version": "0.6.1.0",
                "restart_required": False,
                "inflight_invocations": 0,
            },
            "dialog_policy": {
                "status": "ready",
                "hard_stop": False,
                "requires_operator_attention": False,
                "counters": {"crash_recovery": 2},
            },
        }

    def ready(self):
        return {
            "status": "ready",
            "process_id": 1234,
            "worker": {"ready": True, "generation": 7},
            "activity": {"status": "idle", "ready": True},
        }

    def sync_status(self):
        return {
            "documents": [{
                "path": "/candidate/Board.PcbDoc",
                "kind": "pcbdoc",
                "state": "fresh",
                "native_sha256": "b" * 64,
                "output_path": "/candidate/Board.assets/pcb-ir",
                "pull_action": "design.pcb.pull",
                "updated_utc": "2026-08-22T12:00:00Z",
                "receipt_path": "/candidate/pull.receipt.json",
                "job_id": "c" * 32,
            }],
        }


def fixture(tmp_path: Path) -> tuple[OperationsConfig, Path]:
    root = tmp_path / "evidence"
    root.mkdir()
    token = tmp_path / "token.txt"
    token.write_text("x" * 32, encoding="utf-8")
    config = OperationsConfig(
        bind="127.0.0.1",
        port=0,
        roots=(EvidenceRoot("evidence", root.resolve()),),
        altium_url="http://127.0.0.1:8766",
        altium_token_file=token,
        max_entries=32,
        max_json_bytes=32_768,
        max_artifact_bytes=32_768,
    )
    return config, root


def relay_fixture(tmp_path: Path) -> tuple[OperationsConfig, Path]:
    config, root = fixture(tmp_path)
    relay = root / "relay"
    relay.mkdir()
    return OperationsConfig(
        bind=config.bind,
        port=config.port,
        roots=config.roots,
        altium_url=config.altium_url,
        altium_token_file=config.altium_token_file,
        max_entries=config.max_entries,
        max_json_bytes=config.max_json_bytes,
        max_artifact_bytes=config.max_artifact_bytes,
        relay=RelayConfig(relay.resolve(), "operator:m5", "operator", r"C:\Etch\assertions\dashboard.json"),
    ), root


def write_evidence(root: Path) -> None:
    capture = root / "native.png"
    capture.write_bytes(b"\x89PNG\r\n\x1a\n" + b"native-painter")
    digest = hashlib.sha256(capture.read_bytes()).hexdigest()
    (root / "candidate.plan.json").write_text(json.dumps({
        "schema": "org.etch.test-plan", "status": "planned", "content_hash": "sha256:" + "1" * 64,
    }), encoding="utf-8")
    (root / "candidate.digest.json").write_text(json.dumps({
        "schema": "org.etch.test-digest", "status": "current",
    }), encoding="utf-8")
    (root / "candidate.apply.receipt.json").write_text(json.dumps({
        "schema": "org.etch.test-apply-receipt",
        "status": "converged",
        "path": "/candidate/Board.PcbDoc",
        "authority": "Altium native painter capture and managed apply",
        "captures": [{"path": "native.png", "sha256": digest}],
    }), encoding="utf-8")
    (root / "not-evidence.json").write_text('{"schema":"unrelated"}', encoding="utf-8")


def write_inbox_plan(root: Path, *, tier: str = "top") -> tuple[Path, dict]:
    native = root / "Candidate.PcbDoc"
    native.write_bytes(b"candidate native")
    captures = []
    for role in ("before", "after"):
        path = root / f"native-{role}.png"
        path.write_bytes(b"\x89PNG\r\n\x1a\n" + role.encode())
        captures.append({
            "role": role,
            "path": path.name,
            "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
            "authority": "Altium native painter capture",
            "source_sha256": "sha256:" + hashlib.sha256(native.read_bytes()).hexdigest(),
        })
    plan = {
        "schema": "org.etch.test-plan",
        "version": "1.0.0",
        "target_path": str(native),
        "native_sha256": "sha256:" + hashlib.sha256(native.read_bytes()).hexdigest(),
        "policy_hash": "sha256:" + "2" * 64,
        "provider_fingerprint": "sha256:" + "3" * 64,
        "operations": [{"address": "resource.one", "action": "update", "risk": tier, "changes": [{"path": "/x", "before": 1, "after": 2}]}],
        "blockers": [],
        "summary": {"operation_count": 1, "change_count": 1, "blocker_count": 0},
        "captures": captures,
    }
    plan["content_hash"] = content_hash(plan)
    path = root / "candidate.plan.json"
    path.write_text(json.dumps(plan), encoding="utf-8")
    return path, plan


def write_sch_layout_batch(root: Path) -> None:
    plan = {
        "schema": "org.etch.sheet-drawing-plan",
        "version": "0.1.1",
        "project": {"project_ref": "TEST", "page_key": "audio-17", "doc_name": "Audio.SchDoc"},
        "sheet": {},
        "objects": [],
        "expected_netlist": [{"net": "AUDIO_0V", "members": ["R1.2"], "scope": "local"}],
        "bindings": {},
    }
    (root / "audio-17.plan.json").write_text(json.dumps(plan), encoding="utf-8")
    folder = root / "audio-17"
    folder.mkdir()
    (folder / "expected-netlist.csv").write_text(
        "board,designator,pin_number,pin_name,net,sheet\nAUDIO,R1,2,2,AUDIO_0V,AUDIO-17\n",
        encoding="utf-8",
    )
    (folder / "REVIEW.md").write_text("# Native campaign review\n", encoding="utf-8")


def test_config_is_strict_and_rejects_remote_bind(tmp_path: Path):
    root = tmp_path / "evidence"
    root.mkdir()
    token = tmp_path / "token.txt"
    token.write_text("x" * 32, encoding="utf-8")
    base = {
        "schema": "org.etch.operations-server-config",
        "version": "1.0.0",
        "bind": "127.0.0.1",
        "port": 8770,
        "roots": [{"name": "repo-evidence", "path": str(root)}],
        "altium": {"url": "http://127.0.0.1:8766", "token_file": str(token)},
    }
    path = tmp_path / "ops.json"
    path.write_text(json.dumps(base), encoding="utf-8")
    loaded = OperationsConfig.load(path)
    assert loaded.bind == "127.0.0.1" and loaded.port == 8770
    for rejected in ("0.0.0.0", "192.168.10.2", "example.com"):
        base["bind"] = rejected
        path.write_text(json.dumps(base), encoding="utf-8")
        with pytest.raises(ValueError, match="loopback"):
            OperationsConfig.load(path)
    base["bind"] = "127.0.0.1"
    base["extra"] = True
    path.write_text(json.dumps(base), encoding="utf-8")
    with pytest.raises(ValueError, match="unknown"):
        OperationsConfig.load(path)
    assert is_loopback("127.0.0.1") and is_loopback("::1") and is_loopback("localhost")
    assert not is_loopback("0.0.0.0") and not is_loopback("10.0.0.5")


def test_config_relay_is_principal_bound_and_confined_to_evidence_root(tmp_path: Path):
    root = tmp_path / "evidence"
    root.mkdir()
    relay = root / "decisions"
    relay.mkdir()
    token = tmp_path / "token.txt"
    token.write_text("x" * 32, encoding="utf-8")
    value = {
        "schema": "org.etch.operations-server-config", "version": "1.0.0",
        "bind": "127.0.0.1", "port": 8770,
        "roots": [{"name": "evidence", "path": str(root)}],
        "altium": {"url": "http://127.0.0.1:8766", "token_file": str(token)},
        "relay": {"output_root": str(relay), "principal": "operator:dashboard", "principal_kind": "operator", "assertion_path": r"C:\Etch\assertions\dashboard.json"},
    }
    path = tmp_path / "ops.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    loaded = OperationsConfig.load(path)
    assert loaded.relay == RelayConfig(relay.resolve(), "operator:dashboard", "operator", r"C:\Etch\assertions\dashboard.json", 30.0)
    outside = tmp_path / "outside"
    outside.mkdir()
    value["relay"]["output_root"] = str(outside)
    path.write_text(json.dumps(value), encoding="utf-8")
    with pytest.raises(ValueError, match="inside an evidence root"):
        OperationsConfig.load(path)


def test_inventory_is_bounded_allowlisted_and_requires_native_hash_binding(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)
    outside = tmp_path / "outside.plan.json"
    outside.write_text('{"schema":"org.etch.outside-plan"}', encoding="utf-8")
    try:
        (root / "escape.plan.json").symlink_to(outside)
    except OSError:
        pass
    rows, findings = ArtifactInventory(config).scan()
    assert {row.kind for row in rows} == {"plan", "receipt", "digest", "capture"}
    assert not findings
    assert all(row.path != outside.resolve() for row in rows)
    capture = next(row for row in rows if row.kind == "capture")
    assert capture.sha256 == hashlib.sha256((root / "native.png").read_bytes()).hexdigest()
    receipt = json.loads((root / "candidate.apply.receipt.json").read_text())
    receipt["captures"][0]["sha256"] = "0" * 64
    (root / "candidate.apply.receipt.json").write_text(json.dumps(receipt), encoding="utf-8")
    rows, findings = ArtifactInventory(config).scan()
    assert not any(row.kind == "capture" for row in rows)
    assert [finding["code"] for finding in findings] == ["CAPTURE_HASH_MISMATCH"]


def test_fleet_reports_freshness_worker_and_last_receipts(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)
    fleet = FleetReader(config, lambda: FakeBridge()).read()
    assert fleet["altium"] == {"reachable": True, "ready": True, "error": None, "process_id": 1234}
    assert fleet["worker"]["generation"] == 7
    assert fleet["dialog_policy"]["counters"]["crash_recovery"] == 2
    assert fleet["operator_attention"] == []
    assert fleet["document_count"] == 1
    document = fleet["documents"][0]
    assert document["state"] == "fresh" and document["native_sha256"] == "b" * 64
    assert isinstance(document["mirror_age_seconds"], float)
    assert document["last_pull_receipt"] == "/candidate/pull.receipt.json"
    assert document["last_apply_receipt"]["relative_path"] == "candidate.apply.receipt.json"
    assert fleet["evidence"]["counts"] == {"plan": 1, "receipt": 1, "digest": 1, "capture": 1, "snapshot": 0}
    assert "no watcher" in fleet["authority"]


def test_fleet_and_inbox_surface_unknown_dialog_operator_attention(tmp_path: Path):
    class AttentionBridge(FakeBridge):
        def health(self):
            value = super().health()
            value["dialog_policy"] = {
                "status": "operator-attention", "hard_stop": True,
                "requires_operator_attention": True,
                "last_incident": {
                    "code": "DIALOG_POLICY_UNKNOWN", "classification": "blocked-unknown",
                    "dialogClass": "TUnknownDialog", "dialogTitle": "Unrecognized",
                    "fingerprintSha256": "sha256:" + "d" * 64,
                    "reason": "No approved fingerprint matched.", "receipt_available": True,
                },
            }
            return value

        def ready(self):
            raise RuntimeError("503 DIALOG_OPERATOR_ATTENTION")

    config, root = fixture(tmp_path)
    write_evidence(root)
    fleet = FleetReader(config, lambda: AttentionBridge()).read()
    assert fleet["altium"] == {
        "reachable": True, "ready": False,
        "error": {"code": "READY_UNAVAILABLE", "message": "503 DIALOG_OPERATOR_ATTENTION"},
        "process_id": 1234,
    }
    assert fleet["operator_attention"] == [{
        "code": "DIALOG_POLICY_UNKNOWN", "source": "altium-dialog-policy",
        "classification": "blocked-unknown", "dialog_class": "TUnknownDialog",
        "dialog_title": "Unrecognized", "fingerprint_sha256": "sha256:" + "d" * 64,
        "policy_id": None, "observed_utc": None,
        "reason": "No approved fingerprint matched.", "receipt_available": True,
    }]


def test_fleet_attributes_apply_only_to_receipts_authoritative_target(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)
    (root / "workspace.apply.receipt.json").write_text(json.dumps({
        "schema": "org.etch.workspace-apply-receipt",
        "status": "converged",
        "path": "/candidate/Managed.DsnWrk",
        "focused_document_before": "/candidate/Board.PcbDoc",
        "focused_document_restored": "/candidate/Board.PcbDoc",
    }), encoding="utf-8")
    fleet = FleetReader(config, lambda: FakeBridge()).read()
    document = fleet["documents"][0]
    assert document["last_apply_receipt"]["relative_path"] == "candidate.apply.receipt.json"


def test_fleet_fails_stale_when_current_native_hash_differs_from_sync_registry(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)
    native = tmp_path / "Changed.PcbDoc"
    native.write_bytes(b"new native bytes")

    class StaleBridge(FakeBridge):
        def sync_status(self):
            value = super().sync_status()
            value["documents"][0]["path"] = str(native)
            value["documents"][0]["native_sha256"] = "0" * 64
            return value

    fleet = FleetReader(config, lambda: StaleBridge()).read()
    document = fleet["documents"][0]
    assert document["state"] == "stale-native-hash"
    assert document["native_hash_matches"] is False
    assert document["current_native_sha256"] == hashlib.sha256(native.read_bytes()).hexdigest()
    assert fleet["freshness_findings"][0]["code"] == "MIRROR_NATIVE_HASH_STALE"


def test_fleet_survives_managed_host_absence_without_claiming_ready(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)

    def offline():
        raise ConnectionError("managed host unavailable")

    fleet = FleetReader(config, offline).read()
    assert fleet["altium"]["reachable"] is False
    assert fleet["altium"]["ready"] is False
    assert fleet["documents"] == []
    assert fleet["evidence"]["counts"]["receipt"] == 1


def test_http_application_is_loopback_read_only_and_serves_verified_artifacts(tmp_path: Path):
    config, root = fixture(tmp_path)
    write_evidence(root)
    before = {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in root.iterdir() if path.is_file()}
    app = OperationsApplication(config, lambda: FakeBridge())
    status, payload, media_type, _ = app.dispatch("GET", "/", "127.0.0.1")
    html = payload.decode()
    assert status == 200 and media_type.startswith("text/html") and "Fleet" in html and "typed etch CLI" in html
    status, payload, _, _ = app.dispatch("GET", "/api/v1/fleet", "::1")
    fleet = json.loads(payload)
    assert status == 200 and fleet["document_count"] == 1
    status, payload, _, _ = app.dispatch("GET", "/api/v1/artifacts?kind=capture", "127.0.0.1")
    index = json.loads(payload)
    assert status == 200 and index["count"] == 1
    artifact_id = index["artifacts"][0]["id"]
    status, payload, _, headers = app.dispatch("GET", "/api/v1/artifacts/" + artifact_id, "127.0.0.1")
    assert status == 200 and hashlib.sha256(payload).hexdigest() == headers["X-Etch-Sha256"]
    status, payload, _, headers = app.dispatch("POST", "/api/v1/fleet", "127.0.0.1")
    assert status == 405 and headers["Allow"] == "GET" and json.loads(payload)["error"]["code"] == "ROUTE_METHOD_NOT_ALLOWED"
    status, payload, _, _ = app.dispatch("GET", "/api/v1/fleet", "192.168.1.44")
    assert status == 403 and json.loads(payload)["error"]["code"] == "LOOPBACK_REQUIRED"
    after = {path.name: hashlib.sha256(path.read_bytes()).hexdigest() for path in root.iterdir() if path.is_file()}
    assert after == before


def test_inbox_requires_exact_native_binding_and_two_hash_bound_native_capture_roles(tmp_path: Path):
    config, root = relay_fixture(tmp_path)
    _, plan = write_inbox_plan(root)
    inbox = InboxReader(config).read()
    item = next(item for item in inbox["items"] if item["kind"] == "managed-plan")
    assert item["status"] == "pending" and item["actionable"] is True
    assert item["required_tier"] == "top"
    assert [capture["role"] for capture in item["captures"]] == ["before", "after"]
    assert item["plan"]["content_hash"] == plan["content_hash"]
    (root / "Candidate.PcbDoc").write_bytes(b"changed after plan")
    stale = InboxReader(config).read()
    item = next(item for item in stale["items"] if item["kind"] == "managed-plan")
    assert item["status"] == "blocked" and item["actionable"] is False
    assert "PLAN_NATIVE_HASH_STALE" in {finding["code"] for finding in item["blocking_findings"]}


def test_inbox_binds_host_target_path_and_orders_native_captures(tmp_path: Path):
    config, root = fixture(tmp_path)
    native = root / "candidate.PcbLib"; native.write_bytes(b"candidate pcblib")
    native_hash = "sha256:" + hashlib.sha256(native.read_bytes()).hexdigest()
    captures = []
    for role, view, payload in (("before", "top", b"native before"), ("after", "top", b"native candidate"),
                                ("other", "front", b"native front")):
        path = root / f"{role}-{view}.png"; path.write_bytes(b"\x89PNG\r\n\x1a\n" + payload)
        captures.append({"role": role, "view": view, "path": path.name,
                         "sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
                         "authority": "Altium native IPCB_GraphicalView.RenderToDC",
                         "source_sha256": native_hash})
    plan = {
        "schema": "org.etch.test-plan", "version": "0.1.0",
        "target_path": r"C:\Etch\canaries\candidate.PcbLib", "host_target_path": str(native),
        "native_sha256": native_hash, "required_tier": "elevated",
        "operations": [{"address": "library.model.J1.body", "action": "update", "risk": "elevated",
                        "changes": [{"path": "/transform", "before": {}, "after": {}}]}],
        "blockers": [], "captures": captures,
        "summary": {"operation_count": 1, "change_count": 1, "blocker_count": 0, "required_tier": "elevated"},
    }
    plan["content_hash"] = content_hash(plan)
    (root / "j1.plan.json").write_text(json.dumps(plan), encoding="utf-8")
    item = InboxReader(config).read()["items"][0]
    assert item["status"] == "blocked" and not item["blocking_findings"]  # relay disabled, evidence itself is clean
    assert item["required_tier"] == "elevated"
    assert [(row["role"], row["view"]) for row in item["captures"]] == [("before", "top"), ("after", "top"), ("other", "front")]


def test_inbox_serves_sch_layout_batch_text_and_exact_net_member_diff(tmp_path: Path):
    config, root = relay_fixture(tmp_path)
    write_sch_layout_batch(root)
    inbox_reader = InboxReader(config)
    inbox = inbox_reader.read()
    item = next(item for item in inbox["items"] if item["kind"] == "sch-layout-batch")
    assert item["status"] == "serve-only" and item["actionable"] is False
    assert item["semantic_diff"]["status"] == "clean"
    assert item["semantic_diff"]["embedded_member_count"] == item["semantic_diff"]["standalone_row_count"] == 1
    assert {value["name"] for value in item["text_files"]} == {"REVIEW.md", "expected-netlist.csv"}
    text_id = next(value["id"] for value in item["text_files"] if value["name"] == "expected-netlist.csv")
    payload, media_type, digest = inbox_reader.text_file(text_id)
    assert media_type.startswith("text/csv") and b"AUDIO_0V" in payload
    assert hashlib.sha256(payload).hexdigest() == digest


def test_top_tier_dashboard_uses_distinct_single_use_confirmation_and_only_typed_cli(tmp_path: Path):
    config, root = relay_fixture(tmp_path)
    _, plan = write_inbox_plan(root, tier="top")
    commands = []

    def runner(command, timeout):
        commands.append(command)
        if "review-plan" in command:
            plan_path = Path(command[command.index("review-plan") + 1])
            review_path = Path(command[command.index("--review") + 1])
            source = json.loads(plan_path.read_text())
            review = {"schema": "org.etch.plan-review", "version": "1.0.0", "status": "reviewable", "plan_hash": source["content_hash"]}
            review["content_hash"] = content_hash(review)
            review_path.write_text(json.dumps(review), encoding="utf-8")
            value = {"status": "reviewable", "plan_hash": source["content_hash"]}
        else:
            plan_path = Path(command[command.index("approve") + 1])
            approval_path = Path(command[command.index("--approval") + 1])
            source = json.loads(plan_path.read_text())
            decision = create_decision(source, principal_identity="operator:m5", principal_kind="operator",
                                       channel="dashboard", mode="operator-directed", tier="top",
                                       directive_ref="operator:dashboard-test", decision_unix_ms=1787410000000,
                                       assertion_hash="sha256:"+"4"*64)
            approval = {"schema": "org.etch.plan-approval", "version": "1.0.0", "status": "approved",
                        "plan_hash": source["content_hash"], "decision": decision,
                        "decision_hash": decision["content_hash"]}
            approval["content_hash"] = content_hash(approval)
            approval_path.write_text(json.dumps(approval), encoding="utf-8")
            value = {"status": "approved", "plan_hash": source["content_hash"], "altium_object_model_touched": False}
        return __import__("subprocess").CompletedProcess(command, 0, json.dumps(value), "")

    inbox = InboxReader(config)
    item = next(item for item in inbox.read()["items"] if item["kind"] == "managed-plan")
    confirmations = TopConfirmationStore()
    challenge = confirmations.issue(item["id"], plan["content_hash"])
    result = DecisionRelay(config, inbox, runner).decide(item["id"], {
        "action": "approve",
        "expected_plan_hash": plan["content_hash"],
        "confirmation_token": challenge["confirmation_token"],
        "directive_ref": "operator:dashboard-test",
    }, confirmations)
    assert result["status"] == "approved" and result["principal"] == "operator:m5" and result["channel"] == "dashboard"
    assert len(commands) == 2 and "review-plan" in commands[0] and "approve" in commands[1]
    assert "--tier" in commands[1] and commands[1][commands[1].index("--tier") + 1] == "top"
    assert commands[1][commands[1].index("--assertion") + 1] == r"C:\Etch\assertions\dashboard.json"
    assert "--principal" not in commands[1] and "--mode" not in commands[1]
    assert "--directive-ref" in commands[1]
    with pytest.raises(RelayFailure, match="already used"):
        confirmations.consume(challenge["confirmation_token"], item["id"], plan["content_hash"])


def test_http_inbox_top_confirmation_rejects_wrong_media_and_blocked_items(tmp_path: Path):
    config, root = relay_fixture(tmp_path)
    _, plan = write_inbox_plan(root, tier="top")
    app = OperationsApplication(config, lambda: FakeBridge())
    item = next(item for item in json.loads(app.dispatch("GET", "/api/v1/inbox", "127.0.0.1")[1])["items"] if item["kind"] == "managed-plan")
    body = json.dumps({"expected_plan_hash": plan["content_hash"]}).encode()
    status, payload, _, _ = app.dispatch("POST", f"/api/v1/inbox/{item['id']}/confirm-top", "127.0.0.1", body, "text/plain")
    assert status == 415 and json.loads(payload)["error"]["code"] == "JSON_CONTENT_TYPE_REQUIRED"
    status, payload, _, _ = app.dispatch("POST", f"/api/v1/inbox/{item['id']}/confirm-top", "127.0.0.1", body, "application/json")
    assert status == 200 and json.loads(payload)["single_use"] is True
    (root / "native-after.png").unlink()
    status, payload, _, _ = app.dispatch("POST", f"/api/v1/inbox/{item['id']}/confirm-top", "127.0.0.1", body, "application/json")
    assert status == 409 and json.loads(payload)["error"]["code"] == "TOP_CONFIRMATION_BLOCKED"

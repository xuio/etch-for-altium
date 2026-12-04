import json
import subprocess
from pathlib import Path


ROOT = Path(__file__).parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def run_contract(*args: str, check: bool = True):
    result = subprocess.run(
        ["dotnet", str(CLI), "sync-document-contract", *args],
        check=check,
        capture_output=True,
        text=True,
    )
    return result, json.loads(result.stdout)


def test_sync_contract_covers_every_managed_document_kind_and_known_blockers():
    _, contract = run_contract()
    assert contract["schema"] == "org.etch.document-sync-contract"
    rows = {row["kind"]: row for row in contract["contracts"]}
    assert {
        "schlib": "library.refresh",
        "pcblib": "library.refresh",
        "schdoc": "schematic.refresh",
        "pcbdoc": "design.pcb.pull",
        "project": "project.snapshot",
        "outjob": "design.outjob.pull",
        "draftsman": "design.draftsman.pull",
        "workspace": "design.workspace.pull",
        "multiboard-assembly": "design.mba.pull",
    } == {kind: rows[kind]["pull_action"] for kind in rows if rows[kind]["managed"]}
    assert {kind: rows[kind]["blocker_code"] for kind in rows if not rows[kind]["managed"]} == {
        "multiboard-schematic": "NO_MANAGED_PULL_ACTION",
        "multiboard-project": "NO_MANAGED_PULL_ACTION",
        "library-package": "NO_LOSSLESS_PROJECT_MIRROR",
    }
    assert contract["save_callback_policy"] == "classify and enqueue only; never pull inline"
    assert contract["unknown_policy"] == "fail-closed"


def test_sync_classification_has_casefolded_stable_identity_and_debounce_key(tmp_path):
    lower = tmp_path / "candidate.PcbDoc"
    upper = tmp_path / "CANDIDATE.PCBDOC"
    _, first = run_contract("--path", str(lower))
    _, second = run_contract("--path", str(upper))
    a = first["classification"]
    b = second["classification"]
    assert a["kind"] == b["kind"] == "pcbdoc"
    assert a["managed"] is True and a["enqueue_only"] is True
    assert a["pull_action"] == "design.pcb.pull"
    assert a["stable_identity"] == b["stable_identity"]
    assert a["debounce_key"] == b["debounce_key"]


def test_debounce_key_binds_stable_identity_and_native_hash(tmp_path):
    path = tmp_path / "event.PcbDoc"
    path.write_bytes(b"first")
    _, first = run_contract("--path", str(path))
    path.write_bytes(b"second")
    _, second = run_contract("--path", str(path))
    a = first["classification"]
    b = second["classification"]
    assert a["stable_identity"] == b["stable_identity"]
    assert a["native_sha256"] != b["native_sha256"]
    assert a["debounce_key"] != b["debounce_key"]
    assert a["debounce_key_template"] == "sha256(stable_identity_hash + NUL + native_sha256)"


def test_sync_classification_fails_closed_for_unknown_document(tmp_path):
    result, report = run_contract("--path", str(tmp_path / "unknown.foo"), check=False)
    assert result.returncode == 3
    classification = report["classification"]
    assert classification["managed"] is False
    assert classification["blocker_code"] == "UNSUPPORTED_DOCUMENT_KIND"

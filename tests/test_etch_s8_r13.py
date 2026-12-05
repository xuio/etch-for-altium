"""S8-R13: small etch gaps found by the GIF lanes, R10 and R12 (the routed-length reason is in test_recheck_math_core)."""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_ops, etch_snapshot
from etch_for_altium.managed_bridge import ManagedBridgeError

ROOT = Path(__file__).resolve().parents[1]
SAMPLE = Path(__file__).parent / "fixtures" / "design-state-sample.json"


def _settings(tmp_path):
    return etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})


# --------------------------------------------------------------------------- 1: fetch with no local file yet

class _HostCopy:
    def __init__(self, payload: bytes):
        self.payload, self.downloads = payload, []

    def download_artifact(self, native, sha256, destination):
        self.downloads.append(native)
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(self.payload)
        return {"path": str(destination), "sha256": sha256}


def test_fetch_cli_accepts_a_library_that_is_not_here_yet(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    args = argparse.Namespace(command="fetch", path="libs/new.PcbLib")
    etch_cli._require_input_paths(args)                 # old: InputPathError PATH_NOT_FOUND
    with pytest.raises(etch_daily.InputPathError):      # other commands still refuse a missing input
        etch_cli._require_input_paths(argparse.Namespace(command="pull", path="libs/new.PcbLib"))


def test_fetch_downloads_a_missing_local_file_without_overwrite_local(tmp_path, monkeypatch):
    payload = b"host library"
    remote = hashlib.sha256(payload).hexdigest()
    bridge = _HostCopy(payload)
    stager = etch_daily.Stager(bridge, _settings(tmp_path), log=lambda line: None)
    monkeypatch.setattr(stager, "remote_sha256", lambda native: remote)
    local = tmp_path / "libs" / "new.PcbLib"
    result = etch_daily.fetch_library(stager, local)
    assert result["changed"] is True and local.read_bytes() == payload and len(bridge.downloads) == 1
    # a different local file (never synced) is still protected
    local.write_bytes(b"edited here")
    stager.manifest.set(etch_daily.slot_path(stager.settings, local), "0" * 64, local)
    with pytest.raises(etch_daily.SlotConflict):
        etch_daily.fetch_library(stager, local)


# --------------------------------------------------------------------------- 2: render --only renders every part

def test_schlib_render_defaults_to_every_part_of_the_symbol():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/RenderActions.cs").read_text(encoding="utf-8")
    body = source[source.index("private static object RenderSchLib("):source.index("private static object RenderSchComponentVector(")]
    assert 'var parts = IntValue(entry, "parts", 1, 1, 256);' not in body          # old: part 1 unless "parts" given
    assert "GetState_PartCountNoPart0()" in body and "var parts = partCounts[entryIndex];" in body


def test_render_only_leaves_the_part_count_to_the_host(tmp_path):
    seen = {}

    class Host:
        def render_library(self, library, output, **options):
            seen.update(options)
            return {"captures": []}

    etch_ops.render(Host(), "C:\\w\\conn.SchLib", "C:\\w\\out", only=["RELAY"], log=lambda line: None)
    assert seen["symbols"] == [{"name": "RELAY"}]
    etch_ops.render(Host(), "C:\\w\\conn.SchLib", "C:\\w\\out", options={"symbols": [{"name": "RELAY", "parts": 2}]},
                    log=lambda line: None)
    assert seen["symbols"] == [{"name": "RELAY", "parts": 2}]                    # an explicit count still wins


# --------------------------------------------------------------------------- 3: plan counts agree with auto-approval

def test_a_risk_row_is_not_counted_as_blocked():
    plan = {"operations": [
        {"action": "blocked", "address": "footprint/RELAY", "before_hash": None, "after_hash": "sha256:b",
         "required_approvals": [{"address": "footprint/RELAY", "risk": "pad-geometry", "before_hash": None,
                                 "after_hash": "sha256:b"}]},
        {"action": "no-op", "address": "footprint/OTHER"}]}
    summary = etch_daily.summarize_plan(plan)
    value = etch_ops.plan_summary_value(summary)
    assert "blocked" not in value["counts"]                                   # old: {"blocked": 1, ...}
    assert value["counts"]["electrical-risk"] == 1 == value["electrical_risk_count"]
    assert value["blocker_count"] == 0 and summary["unchanged"] == 1
    hard = etch_daily.summarize_plan({"operations": [{"action": "blocked", "address": "x", "reason": "prevent_destroy"}]})
    assert hard["counts"] == {"blocked": 1} and len(hard["hard_blockers"]) == 1
    assert "1 electrical-risk" in etch_daily.format_plan(summary)[0] and "BLOCKED" not in etch_daily.format_plan(summary)[0]


# --------------------------------------------------------------------------- 4: snapshot design-state as a file

class _BigBoard:
    def __init__(self, result):
        self.payload, self.params = json.dumps(result).encode(), None

    def call(self, action, params):
        assert action == "design.state.inspect"
        self.params = params
        if "artifact_path" not in params:
            raise ManagedBridgeError(413, {"error": {"code": "RESULT_TOO_LARGE", "message": "over the 16 MiB job limit"}})
        return {"result": {"artifact": {"path": params["artifact_path"], "bytes": len(self.payload),
                                        "sha256": hashlib.sha256(self.payload).hexdigest()}, "response_embedded": False}}

    def download_artifact(self, native, sha256, destination):
        destination.write_bytes(self.payload)
        return {"path": str(destination), "sha256": sha256}


def test_snapshot_design_state_scope_uses_the_file_result(tmp_path):
    settings = _settings(tmp_path)
    bridge = _BigBoard(json.loads(SAMPLE.read_text()))
    (tmp_path / "snap" / "scopes").mkdir(parents=True)
    (tmp_path / "Board.PrjPcb").write_text("[Design]\n")
    scope = etch_snapshot.plan_scopes(tmp_path / "Board.PrjPcb", "C:\\w\\Board.PrjPcb", "C:\\w")[0]
    records = etch_snapshot._run_scope(bridge, scope, tmp_path / "snap", lambda line: None, settings=settings)
    assert records["design-state"]["status"] == "ok" and records["export"]["status"] == "ok"   # old: RESULT_TOO_LARGE
    assert bridge.params["artifact_path"].endswith("\\design-state.json") and "C:\\w\\" not in bridge.params["artifact_path"]
    assert records["design-state"]["params"] == scope.params                   # the recorded plan is unchanged

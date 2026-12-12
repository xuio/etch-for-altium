"""AUTH2F (review auth2): rule names compare case-insensitively like Altium (H1), ownership needs the recorded
fingerprint (M1), a failed state write after pcb.rules.apply is an explicit error (M2), the state version is bumped
(M3), the state file bytes match the C# twin for non-ASCII names (L1), the state I/O itself is tested (L2) and a
malformed board-rule row is refused (L4)."""
from __future__ import annotations

import copy
import hashlib
import json
from pathlib import Path
from types import SimpleNamespace
import unicodedata

import pytest

from etch_for_altium import etch_board, etch_board_place, etch_daily, project_state
from test_etch_board import CURRENT, HOST_PCB, HOST_PROJECT, _HostBridge, _host_stager, _state_host


def _rule(name, kind, **extra):
    return {"name": name, "kind": kind, "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
            "properties": {"tolerance_nm": 0}, **extra}


def _row(rule):
    return project_state.board_rule_row("Main.PcbDoc", {**rule, **etch_board.rule_identity(rule)})


def _file(*rules, **extra):
    return {"schema": etch_board.SCHEMA, "rules": list(rules), **extra}


BOARD = {"stackup": [], "rules": [_rule("Clearance", "clearance"), _rule("Hv", "clearance"),
                                  _rule("MyClr", "clearance"), _rule("Mine", "width"), _rule("Width", "width")],
         "classes": [], "impedance_profiles": [], "drill_pairs": []}
KEEP = [_rule("Clearance", "clearance"), _rule("Hv", "clearance"), _rule("MyClr", "clearance"), _rule("Width", "width")]


# H1: case-insensitive names
@pytest.mark.parametrize("name", ["clearance", "myclr", "WIDTH"])
def test_h1_case_only_match_of_a_rule_etch_did_not_create_is_refused(name):
    board_name = {"clearance": "Clearance", "myclr": "MyClr", "WIDTH": "Width"}[name]
    rules = [rule for rule in KEEP if rule["name"] != board_name] + [_rule(name, BOARD["rules"][0]["kind"]
                                                                          if name != "WIDTH" else "width")]
    with pytest.raises(ValueError, match=f"RULE_NAME_CASE_CONFLICT.*{name} \\(board: {board_name}\\)"):
        etch_board.plan(BOARD, _file(*rules, _rule("Mine", "width")), {"Mine": _row(_rule("Mine", "width"))})


def test_h1_default_is_never_adopted_or_removed_across_two_applies():
    """The review's sequence: `clearance` over the default `Clearance` (plus another clearance rule) is refused, so
    nothing is recorded; a later file without it keeps it."""
    with pytest.raises(ValueError, match="RULE_NAME_CASE_CONFLICT"):
        etch_board.plan(BOARD, _file(_rule("clearance", "clearance"), *KEEP[1:]), {})
    changes = etch_board.plan(BOARD, _file(*KEEP[1:], _rule("Mine", "width")), {})
    assert "rules" not in changes


def test_h1_a_rule_etch_created_may_change_case_and_is_renamed_not_removed():
    owned = {"Mine": _row(_rule("Mine", "width"))}
    changes = etch_board.plan(BOARD, _file(*KEEP, _rule("MINE", "width")), owned)
    assert [rule["name"] for rule in changes["rules"]["write"]] == ["MINE"]
    assert changes["rules"]["remove"] == [] and changes["rules"]["renamed"] == {"Mine": "MINE"}


def test_h1_owned_row_matches_the_board_rule_case_insensitively():
    owned = {"mine": project_state.board_rule_row("Main.PcbDoc", {"name": "mine", **etch_board.rule_identity(
        _rule("Mine", "width"))})}
    changes = etch_board.plan(BOARD, _file(*KEEP), owned)
    assert changes["rules"]["remove"] == ["Mine"]


def test_h1_default_name_check_ignores_case():
    board = {**BOARD, "rules": [_rule("width", "width"), _rule("W2", "width")]}
    changes = etch_board.plan(board, _file(_rule("W2", "width")), {"width": _row(_rule("width", "width"))})
    assert "rules" not in changes


def test_h1_file_names_equal_up_to_case_are_refused():
    with pytest.raises(ValueError, match="RULE_NAME_CASE_CONFLICT: the file declares Hv and HV"):
        etch_board.plan(BOARD, _file(*KEEP, _rule("HV", "clearance")), {})


def test_h1_remove_rules_matches_case_insensitively():
    changes = etch_board.plan(BOARD, _file(*KEEP[:2], KEEP[3], remove_rules=["myclr"]), {})
    assert changes["rules"]["remove"] == ["MyClr"]


def test_h1_non_ascii_names_compare_like_the_host():
    assert etch_board.rule_key("Abstand_ü") == etch_board.rule_key("ABSTAND_Ü")
    assert etch_board.rule_key(unicodedata.normalize("NFD", "Ü")) == etch_board.rule_key("Ü")
    assert etch_board.rule_key("ß") != etch_board.rule_key("SS")   # OrdinalIgnoreCase: no multi-character folding


# M1: fingerprint
def test_m1_rule_re_scoped_by_hand_is_kept_and_reported_as_drift():
    owned = {"Mine": _row(_rule("Mine", "width"))}
    board = copy.deepcopy(BOARD)
    board["rules"][3]["scope1"] = "InNet('VBUS')"
    changes = etch_board.plan(board, _file(*KEEP), owned)
    assert "rules" not in changes
    assert any(line.startswith("BOARD_RULE_DRIFT") and "Mine" in line for line in changes["warnings"])


def test_m1_fingerprint_reads_the_stored_and_the_file_scope_form_alike():
    stored = _rule("Mine", "Width", scope1="InNet('VBUS')")
    assert _row(stored)["fingerprint"] == _row({**stored, "kind": "width"})["fingerprint"]
    assert etch_board.rule_identity(stored)["kind"] == "width"


def test_m1_stale_row_is_cleared_by_an_apply_without_rule_changes(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    writes = _state_host(monkeypatch, {"Gone": {"name": "Gone", "kind": "width"}})
    setup = tmp_path / "Bench.board.json"
    setup.write_text(json.dumps(CURRENT))
    summary = etch_board.apply(_HostBridge(), stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup)
    assert not summary["changes"] and writes == [(HOST_PCB, [], ["Gone"])]
    etch_board.apply(_HostBridge(), stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup, dry_run=True)
    assert len(writes) == 1   # a dry run writes no state


# M2: a failed state write is an explicit error
def test_m2_failed_state_write_names_the_created_rules_and_the_recovery(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    _state_host(monkeypatch, {})

    def broken(self, native_pcb, created, removed):
        raise OSError("upload hash conflict")
    monkeypatch.setattr(etch_board_place.BridgeHost, "write_board_rules", broken)
    desired = copy.deepcopy(CURRENT)
    desired["rules"] = desired["rules"] + [{**desired["rules"][0], "name": "New"}]
    setup = tmp_path / "Bench.board.json"
    setup.write_text(json.dumps(desired))
    bridge = _HostBridge()
    with pytest.raises(ValueError, match="BOARD_RULE_STATE_NOT_RECORDED.*upload hash conflict.*not recorded: New.*"
                                         "Recovery.*remove_rules.*applied: rules"):
        etch_board.apply(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup)
    assert [action for action, _params in bridge.calls].count("pcb.rules.apply") == 1


# M3: version
def test_m3_new_build_reads_a_1_0_0_file_and_writes_the_new_version(tmp_path):
    old = {**project_state.empty_state(), "version": "1.0.0"}
    path = tmp_path / "state.json"
    path.write_text(json.dumps(old), encoding="utf-8")
    loaded = project_state.load(path)
    project_state.write(path, project_state.with_board_rules(loaded, "Main.PcbDoc", [_rule("A", "width")], []))
    assert json.loads(path.read_text(encoding="utf-8"))["version"] == project_state.VERSION == "1.1.0"


def test_m3_a_newer_file_is_refused_with_an_update_hint():
    with pytest.raises(ValueError, match="PROJECT_STATE_INVALID: project state version '9.0.0'.*update the etch CLI"):
        project_state.validate({**project_state.empty_state(), "version": "9.0.0"})


def test_m3_old_reader_refuses_the_new_file():
    """A build from before 1.1.0 compares the version exactly (its validate), so it refuses a file this build wrote."""
    new = json.loads(project_state.canonical(project_state.empty_state()))
    assert new["version"] != "1.0.0"


# L4: malformed rows
@pytest.mark.parametrize("drop", ["name", "pcb", "fingerprint"])
def test_l4_malformed_board_rule_row_is_refused(drop):
    row = _row(_rule("A", "width"))
    del row[drop]
    with pytest.raises(ValueError, match="PROJECT_STATE_INVALID: board-rule row"):
        project_state.validate({**project_state.empty_state(), "resources": [row]})


def test_l4_board_rule_row_address_must_match():
    row = {**_row(_rule("A", "width")), "address": "board-rule/main.pcbdoc/B"}
    with pytest.raises(ValueError, match="PROJECT_STATE_INVALID: board-rule row"):
        project_state.validate({**project_state.empty_state(), "resources": [row]})


# L2: the state I/O (BridgeHost.board_rules / write_board_rules)
def test_l2_local_state_round_trip_created_then_removed(tmp_path):
    (tmp_path / "P.PrjPcb").write_text("")
    pcb = str(tmp_path / "Main.PcbDoc")
    host = etch_board_place.BridgeHost(None, SimpleNamespace(mode="local"), None)
    assert host.board_rules(pcb) == {}
    first = host.write_board_rules(pcb, [_rule("A", "width")], [])
    assert first and set(host.board_rules(pcb)) == {"A"}
    assert (tmp_path / ".etch" / "state.json").is_file()
    assert host.write_board_rules(pcb, [_rule("A", "width")], []) is None   # no change, no write
    assert host.write_board_rules(pcb, [], ["A"]) and host.board_rules(pcb) == {}


class _Store:
    """A host file store: remote_sha256, download_artifact and upload_artifact over a dict."""

    def __init__(self):
        self.files: dict[str, bytes] = {}
        self.uploads: list[tuple[str, bool, str | None]] = []

    def sha(self, native):
        data = self.files.get(native)
        return None if data is None else hashlib.sha256(data).hexdigest()

    def download_artifact(self, native, digest, target):
        assert digest == self.sha(native)
        Path(target).parent.mkdir(parents=True, exist_ok=True)
        Path(target).write_bytes(self.files[native])

    def upload_artifact(self, source, native, overwrite, expected_current_sha256=None):
        assert overwrite == (native in self.files) and expected_current_sha256 == self.sha(native)
        self.uploads.append((native, overwrite, expected_current_sha256))
        self.files[native] = Path(source).read_bytes()


def test_l2_remote_state_round_trip_and_no_project(tmp_path, monkeypatch):
    store = _Store()
    monkeypatch.setattr(etch_daily.Stager, "remote_sha256", lambda self, native: store.sha(native))
    settings = SimpleNamespace(mode="remote", state_dir=tmp_path)
    pcb = "C:\\W\\B1\\B1.PcbDoc"
    assert etch_board_place.BridgeHost(store, settings, None).write_board_rules(pcb, [_rule("A", "width")], []) is None
    host = etch_board_place.BridgeHost(store, settings, "C:\\W\\B1\\B1.PrjPcb")
    assert host.board_rules(pcb) == {}
    assert host.write_board_rules(pcb, [_rule("A", "width")], [])
    assert store.uploads[-1][1:] == (False, None)   # a missing file is created
    assert set(host.board_rules(pcb)) == {"A"}
    assert host.write_board_rules(pcb, [], ["A"]) and store.uploads[-1][1] is True
    assert host.board_rules(pcb) == {}

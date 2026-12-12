import copy
import json

import pytest

from etch_for_altium import etch_board, project_state

CURRENT = {
    "schema": etch_board.SCHEMA,
    "stackup": [{"name": "Top Layer", "layer_id": 1, "copper_thickness_nm": 35560,
                 "dielectric": {"material": "FR-4", "height_nm": 320040, "dielectric_constant": 4.8}},
                {"name": "Bottom Layer", "layer_id": 32, "copper_thickness_nm": 35560, "dielectric": None}],
    "rules": [{"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
               "properties": {"gap_nm": 177800}},
              {"name": "Old", "kind": "clearance", "scope1": "All", "scope2": "All", "enabled": True, "comment": "",
               "properties": {"gap_nm": 100000}}],
    "classes": [{"kind": "upsert-net-class", "name": "PWR", "members": ["GND", "VCC"]}],
    "impedance_profiles": [{"name": "SE50", "kind": "single-ended", "target_ohms": 50, "tolerance_percent": 10,
                            "trace_width_nm": 299999, "trace_gap_nm": None, "signal_layers": ["Top Layer"],
                            "reference_layers": ["Bottom Layer"], "coplanar": False, "uniform": True}],
    "drill_pairs": [{"start_layer": "Top Layer", "stop_layer": "Bottom Layer", "kind": "regular", "inverted": False,
                     "substack_ids": ["{A}"]}],
}



def _old_row():
    """AUTH2F M1: the row etch recorded when it created CURRENT's rule Old (fingerprint = kind + scopes)."""
    old = next(rule for rule in CURRENT["rules"] if rule["name"] == "Old")
    return project_state.board_rule_row("B1.PcbDoc", {**old, **etch_board.rule_identity(old)})

def test_unchanged_file_plans_nothing():
    desired = copy.deepcopy(CURRENT)
    desired["impedance_profiles"][0].update(trace_width_nm=300000, target_ohms=50.0)   # save/reopen rounding
    desired["classes"][0]["members"] = ["VCC", "GND"]
    assert etch_board.plan(CURRENT, desired) == {"warnings": []}


def test_changed_sections_only():
    desired = copy.deepcopy(CURRENT)
    desired["rules"][0]["properties"]["gap_nm"] = 200000
    desired["rules"] = [rule for rule in desired["rules"] if rule["name"] != "Old"]
    desired["classes"].append({"kind": "upsert-net-class", "name": "USB", "members": ["D_N", "D_P"]})
    desired["stackup"][0]["dielectric"]["dielectric_constant"] = 4.5
    changes = etch_board.plan(CURRENT, desired, {"Old": _old_row()})   # AUTH2: etch made Old
    assert [rule["name"] for rule in changes["rules"]["write"]] == ["Clearance"]
    assert changes["rules"]["remove"] == ["Old"]
    assert [row["name"] for row in changes["classes"]] == ["USB"]
    assert changes["stackup"][0]["dielectric"]["dielectric_constant"] == 4.5
    assert "impedance_profiles" not in changes and "drill_pairs" not in changes


def test_deleted_classes_and_profiles_only_warn():
    desired = copy.deepcopy(CURRENT)
    desired["classes"] = []
    desired["impedance_profiles"] = []
    changes = etch_board.plan(CURRENT, desired)
    assert set(changes) == {"warnings", "board_only"} and len(changes["warnings"]) == 1  # classes: board_only


def test_stackup_rename_at_same_count_is_refused():
    desired = copy.deepcopy(CURRENT)
    desired["stackup"][0]["name"] = "Renamed"
    with pytest.raises(ValueError, match="topology"):
        etch_board.plan(CURRENT, desired)


def test_stackup_layer_count_change_goes_to_the_writer_with_kinds():
    desired = copy.deepcopy(CURRENT)
    top, rest = desired["stackup"][0], desired["stackup"][1:]
    planes = [{"name": f"GND{n}", "layer_kind": f"eV6_InternalPlane{n}", "copper_thickness_nm": 17780, "dielectric": None}
              for n in (1, 2)]
    desired["stackup"] = [top, *planes, *rest]
    rows = etch_board.plan(CURRENT, desired)["stackup"]
    assert len(rows) == len(CURRENT["stackup"]) + 2
    assert [row.get("layer_kind") for row in rows[1:3]] == ["eV6_InternalPlane1", "eV6_InternalPlane2"]
    assert rows[0]["name"] == CURRENT["stackup"][0]["name"]


def test_profile_sent_without_readback_only_fields():
    desired = copy.deepcopy(CURRENT)
    desired["impedance_profiles"][0]["target_ohms"] = 45
    profile = etch_board.plan(CURRENT, desired)["impedance_profiles"][0]
    assert "uniform" not in profile and "trace_gap_nm" not in profile


# ----------------------------------------------------------------------------- resolving the PcbDoc (N5, N8)

from types import SimpleNamespace  # noqa: E402

from etch_for_altium import etch_daily  # noqa: E402


class _Bridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append((action, params))
        return {"result": {"stackup": [], "rules": []}}


def _project(tmp_path, *pcbs):
    folder = tmp_path / "proj"
    folder.mkdir()
    lines = []
    for index, rel in enumerate(pcbs, 1):
        (folder / rel).parent.mkdir(parents=True, exist_ok=True)
        (folder / rel).write_bytes(b"pcb")
        lines.append(f"[Document{index}]\nDocumentPath={rel.replace('/', chr(92))}\n")
    (folder / "P.PrjPcb").write_text("".join(lines))
    return folder


def _stage(monkeypatch):
    staged = []
    monkeypatch.setattr(etch_daily, "stage_project",
                        lambda stager, project, **kw: staged.append(kw) or {"project": "C:\\W\\P.PrjPcb", "directory": "C:\\W"})
    return staged, SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W"))


def test_pull_finds_a_pcbdoc_in_a_subfolder_and_keeps_it_in_the_host_path(tmp_path, monkeypatch):
    folder = _project(tmp_path, "Layout/Board.PcbDoc")
    staged, stager = _stage(monkeypatch)
    bridge = _Bridge()
    summary = etch_board.pull(bridge, stager, str(folder / "P.PrjPcb"))
    native = bridge.calls[0][1]["path"]
    assert native == etch_daily.slot_path(stager.settings, folder / "Layout" / "Board.PcbDoc")
    assert native.endswith("Layout\\Board.PcbDoc")
    assert summary["file"] == str(folder / "Layout" / "Board.board-setup.json")
    assert staged == [{"allow_missing_libraries": True}]  # read-only pull tolerates a missing library


def test_pcb_flag_takes_a_name_or_relative_path_and_errors_list_the_pcbdocs(tmp_path):
    folder = _project(tmp_path, "Layout/A.PcbDoc", "Alt/B.PcbDoc")
    project = folder / "P.PrjPcb"
    assert etch_board.find_pcbdoc(project, "b.pcbdoc") == (folder / "Alt" / "B.PcbDoc").resolve()
    assert etch_board.find_pcbdoc(project, "Layout\\A.PcbDoc") == (folder / "Layout" / "A.PcbDoc").resolve()
    with pytest.raises(ValueError, match="Layout/A.PcbDoc, Alt/B.PcbDoc"):
        etch_board.find_pcbdoc(project, None)
    with pytest.raises(ValueError, match="no PcbDoc matches --pcb C.PcbDoc.*Layout/A.PcbDoc"):
        etch_board.find_pcbdoc(project, "C.PcbDoc")


def test_apply_stays_strict_about_missing_libraries(tmp_path, monkeypatch):
    folder = _project(tmp_path, "Board.PcbDoc")
    staged, stager = _stage(monkeypatch)
    setup = tmp_path / "setup.json"
    setup.write_text('{"schema": "other"}')
    with pytest.raises(ValueError, match="is not an"):
        etch_board.apply(_Bridge(), stager, str(folder / "P.PrjPcb"), setup=setup)
    assert staged == [{"allow_missing_libraries": False}]


def _host_shape():
    """CURRENT as the host's pcb.board_setup.inspect projects it (the 0.3 mm width is coordinate 118110)."""
    current = copy.deepcopy(CURRENT)
    current["rules"].append({"name": "Holes", "kind": "max-min-hole-size", "scope1": "InNetClass('PWR')", "scope2": "All",
                             "enabled": False, "comment": "fab", "properties": {"min_nm": 200000, "max_nm": 6300000}})
    return current


def test_pull_writes_the_short_readable_form():
    short = etch_board.compact(_host_shape())
    assert short["stackup"] == [
        {"name": "Top Layer", "copper_thickness": "0.03556mm",
         "dielectric": {"material": "FR-4", "thickness": "0.32004mm", "dielectric_constant": 4.8}},
        {"name": "Bottom Layer", "copper_thickness": "0.03556mm"}]
    assert short["rules"][0] == {"name": "Clearance", "kind": "Clearance", "properties": {"gap": "0.1778mm"}}
    assert short["rules"][2] == {"name": "Holes", "kind": "MaxMinHoleSize", "scope1": "InNetClass('PWR')", "enabled": False,
                                 "comment": "fab", "properties": {"min": "0.2mm", "max": "6.3mm"}}
    assert short["classes"] == [{"kind": "net", "name": "PWR", "members": ["GND", "VCC"]}]
    profile = short["impedance_profiles"][0]
    assert profile["trace_width"] == "0.3mm" and "trace_gap_nm" not in profile and "trace_gap" not in profile
    assert short["drill_pairs"] == [{"start_layer": "Top Layer", "stop_layer": "Bottom Layer", "kind": "regular"}]


def test_short_old_and_mixed_forms_expand_to_the_host_shape_and_plan_nothing():
    current = _host_shape()
    short = json.loads(json.dumps(etch_board.compact(current)))       # through JSON text, as the file is read back
    assert etch_board.expand(short, current) == current
    assert etch_board.plan(current, short) == {"warnings": []}
    assert etch_board.plan(current, copy.deepcopy(current)) == {"warnings": []}   # the 1.8.0 form
    mixed = copy.deepcopy(short)
    mixed["rules"][0].update(kind="eRule_Clearance", properties={"gap_nm": 177800})
    mixed["rules"][2]["kind"] = "max-min-hole-size"
    mixed["stackup"][0]["dielectric"] = {"material": "FR-4", "height_nm": 320040, "dielectric_constant": 4.8}
    mixed["stackup"][1]["copper_thickness"] = "1.4mil"
    mixed["classes"][0]["kind"] = "upsert-net-class"
    assert etch_board.plan(current, mixed) == {"warnings": []}


def test_short_form_edit_is_sent_in_the_writer_shape():
    current = _host_shape()
    short = etch_board.compact(current)
    short["rules"][0]["properties"]["gap"] = "8mil"
    short["impedance_profiles"][0]["trace_width"] = "0.25mm"
    changes = etch_board.plan(current, short)
    assert changes["rules"] == {"write": [{**current["rules"][0], "properties": {"gap_nm": 203200}}], "remove": []}
    assert changes["impedance_profiles"][0]["trace_width_nm"] == 250000
    with pytest.raises(ValueError, match="gap and gap_nm"):
        etch_board.expand({"rules": [{"name": "C", "kind": "Clearance", "properties": {"gap": "1mm", "gap_nm": 1}}]})


def test_mask_and_silk_rules_pull_with_altium_kind_names_and_round_trip():
    current = copy.deepcopy(CURRENT)
    current["rules"] = [
        {"name": "Sliver", "kind": "minimum-solder-mask-sliver", "scope1": "All", "scope2": "All", "enabled": True,
         "comment": "", "properties": {"min_sliver_nm": 101600}},
        {"name": "SilkMask", "kind": "silk-to-solder-mask-clearance", "scope1": "IsPad", "scope2": "All", "enabled": True,
         "comment": "", "properties": {"gap_nm": 50800, "clearance_to_exposed_copper": True}},
        {"name": "SilkSilk", "kind": "silk-to-silk-clearance", "scope1": "All", "scope2": "All", "enabled": True,
         "comment": "", "properties": {"gap_nm": 152400}}]
    short = etch_board.compact(current)
    assert [rule["kind"] for rule in short["rules"]] == [
        "MinimumSolderMaskSliver", "SilkToSolderMaskClearance", "SilkToSilkClearance"]
    assert short["rules"][0]["properties"] == {"min_sliver": "0.1016mm"}
    assert short["rules"][1]["properties"] == {"gap": "0.0508mm", "clearance_to_exposed_copper": True}
    restored = etch_board.expand(short, current)
    assert restored["rules"] == current["rules"]
    for spelling in ("eRule_MinimumSolderMaskSliver", "minimum-solder-mask-sliver", "Minimum Solder Mask Sliver"):
        assert etch_board.expand({"rules": [{"name": "S", "kind": spelling}]})["rules"][0]["kind"] == "minimum-solder-mask-sliver"


def test_board_outline_clearance_pulls_and_round_trips():
    # B14: the pulled rule (pcb.rules.apply shape) compacts to the Altium kind name and expands back unchanged.
    current = copy.deepcopy(CURRENT)
    current["rules"] = [
        {"name": "BoardOutline", "kind": "board-outline-clearance", "scope1": "All", "scope2": "All", "enabled": True,
         "comment": "", "properties": {"gap_nm": 250000}}]
    short = etch_board.compact(current)
    assert short["rules"][0]["kind"] == "BoardOutlineClearance"
    assert short["rules"][0]["properties"] == {"gap": "0.25mm"}
    assert etch_board.expand(short, current)["rules"] == current["rules"]
    for spelling in ("eRule_BoardOutlineClearance", "board-outline-clearance", "Board Outline Clearance"):
        assert etch_board.expand({"rules": [{"name": "B", "kind": spelling}]})["rules"][0]["kind"] == "board-outline-clearance"

def _book_with(section: str, field: str, value) -> dict:
    if section == "rules":
        return {"rules": [{"name": "C", "kind": "Clearance", "properties": {field: value}}]}
    if section == "stackup":
        if field == "thickness":
            return {"stackup": [{"name": "Core", "dielectric": {"material": "FR-4", "thickness": value}}]}
        return {"stackup": [{"name": "Top Layer", field: value}]}
    return {"impedance_profiles": [{"name": "P", field: value}]}


BOOK_LENGTHS = ([("rules", name) for name in sorted(etch_board._RULE_LENGTHS)]
                + [("impedance_profiles", name) for name in sorted(etch_board._PROFILE_LENGTHS)]
                + [("stackup", "copper_thickness"), ("stackup", "thickness")])


@pytest.mark.parametrize("section,field", BOOK_LENGTHS)
@pytest.mark.parametrize("bare", [0.2, 35, "0.2", " 8 "])
def test_board_book_refuses_bare_lengths_with_the_field_path(section, field, bare):
    """H170: every book length is a string with a unit; a bare number is BARE_LENGTH, never an implicit mm."""
    with pytest.raises(ValueError, match=rf"{field}\b.*has no unit") as caught:
        etch_board.expand(_book_with(section, field, bare))
    assert caught.value.code == "BARE_LENGTH"


@pytest.mark.parametrize("section,field", BOOK_LENGTHS)
def test_board_book_reads_unit_strings_as_nm_on_the_altium_grid(section, field):
    for text, nm in (("0.2mm", 200000), ("8mil", 203200), ("0.0508mm", 50800), ("35um", 35001)):
        expanded = etch_board.expand(_book_with(section, field, text))
        row = (expanded["rules"][0]["properties"] if section == "rules" else expanded[section][0])
        got = row["dielectric"]["height_nm"] if field == "thickness" else row[field + "_nm"]
        assert got == nm, (field, text, got)


@pytest.mark.parametrize("value,code", [(True, "LENGTH_SYNTAX"), ("1e-3mm", "LENGTH_SYNTAX"), ("2ft", "LENGTH_UNIT_UNKNOWN"),
                                        ("0.0001mil", "QUANTITY_PRECISION"), ("0.2 mm", None)])
def test_board_book_length_codes(value, code):
    book = _book_with("rules", "gap", value)
    if code is None:
        assert etch_board.expand(book)["rules"][0]["properties"] == {"gap_nm": 200000}
        return
    with pytest.raises(ValueError, match=r"rules\[0\]\.properties\.gap \(rule 'C'\)") as caught:
        etch_board.expand(book)
    assert caught.value.code == code


# BOARD-HOSTPATH1: `etch board pull|apply` take a host .PrjPcb like `etch outputs` and `project complete --prjpcb`.
HOST_PROJECT = "C:\\Etch\\instances\\w\\B1\\B1.PrjPcb"
HOST_PCB = "C:\\Etch\\instances\\w\\B1\\B1.PcbDoc"


class _HostBridge(_Bridge):
    def __init__(self, documents=("B1.SchDoc", "B1.PcbDoc")):
        super().__init__()
        self.documents = [f"C:\\Etch\\instances\\w\\B1\\{name}" for name in documents]

    def call(self, action, params):
        self.calls.append((action, params))
        if action == "project.inspect":
            return {"result": {"projects": [{"path": HOST_PROJECT, "documents": [{"path": p} for p in self.documents]}]}}
        if action == "pcb.board_setup.inspect":
            return {"result": copy.deepcopy(CURRENT)}
        return {"result": {}}


def _host_stager(monkeypatch):
    def refuse(*args, **kwargs):
        raise AssertionError("a host project is neither staged nor pulled")
    monkeypatch.setattr(etch_daily, "stage_project", refuse)
    monkeypatch.setattr(etch_daily, "pull_project", refuse)
    monkeypatch.setattr(etch_daily, "is_host_path", lambda path: etch_daily.is_native_path(path))
    return SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W"), remote_sha256=lambda native: "ab" * 32)


def test_host_pull_reaches_the_bridge_with_the_host_pcbdoc_and_writes_file(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    bridge = _HostBridge()
    out = tmp_path / "setup.json"
    summary = etch_board.pull(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", out=out)
    assert bridge.calls == [("pcb.board_setup.inspect", {"path": HOST_PCB})]
    assert summary["file"] == str(out) and json.loads(out.read_text())["pcb"] == "B1.PcbDoc"


def test_host_pull_finds_the_one_pcbdoc_the_host_project_lists_and_writes_to_the_caller_dir(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    monkeypatch.setenv("ETCH_CALLER_CWD", str(tmp_path))
    bridge = _HostBridge()
    summary = etch_board.pull(bridge, stager, HOST_PROJECT)
    assert ("pcb.board_setup.inspect", {"path": HOST_PCB}) in bridge.calls
    assert summary["file"] == str(tmp_path / "B1.board-setup.json")


def test_host_pull_refuses_several_pcbdocs_without_pcb(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    with pytest.raises(etch_daily.InputError, match="etch board on a host project needs --pcb.*A.PcbDoc"):
        etch_board.pull(_HostBridge(("A.PcbDoc", "B.PcbDoc")), stager, HOST_PROJECT, out=tmp_path / "x.json")


def test_host_pcb_flag_takes_a_relative_or_a_host_path(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    bridge = _HostBridge()
    etch_board.pull(bridge, stager, HOST_PROJECT, pcb="Layout/B1.PcbDoc", out=tmp_path / "a.json")
    etch_board.pull(bridge, stager, HOST_PROJECT, pcb="D:\\Other\\X.PcbDoc", out=tmp_path / "b.json")
    assert [params["path"] for _action, params in bridge.calls] == [
        "C:\\Etch\\instances\\w\\B1\\Layout\\B1.PcbDoc", "D:\\Other\\X.PcbDoc"]


def _state_host(monkeypatch, owned):
    """AUTH2: the project state's board-rule rows without a real state file; returns the recorded writes."""
    from etch_for_altium import etch_board_place
    writes = []
    monkeypatch.setattr(etch_board_place.BridgeHost, "board_rules", lambda self, native_pcb: dict(owned))
    monkeypatch.setattr(etch_board_place.BridgeHost, "write_board_rules",
                        lambda self, native_pcb, created, removed: writes.append(
                            (native_pcb, [rule["name"] for rule in created], removed)) or "sha256:" + "0" * 64)
    return writes


def test_host_apply_writes_through_the_host_path_and_pulls_nothing(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    writes = _state_host(monkeypatch, {"Old": _old_row(),
                                       "Gone": {"name": "Gone", "kind": "width"}})
    bridge = _HostBridge()
    desired = copy.deepcopy(CURRENT)
    desired["rules"] = desired["rules"][:1]
    setup = tmp_path / "Bench.board.json"
    setup.write_text(json.dumps(desired))
    summary = etch_board.apply(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup)
    assert summary["applied"] == ["rules"] and summary["pcb"] == HOST_PCB and "pulled" not in summary
    rules = [params for action, params in bridge.calls if action == "pcb.rules.apply"]
    assert rules[0]["path"] == HOST_PCB and rules[0]["remove"] == ["Old"]
    # AUTH2: the removed rule's row and the row of a rule no longer on the board are dropped; nothing created
    assert writes == [(HOST_PCB, [], ["Gone", "Old"])] and summary["state_hash"] == "sha256:" + "0" * 64


def test_host_apply_records_a_rule_etch_created_and_keeps_a_user_rule(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    writes = _state_host(monkeypatch, {})
    bridge = _HostBridge()
    desired = copy.deepcopy(CURRENT)
    desired["rules"] = desired["rules"][:1] + [{**desired["rules"][0], "name": "New"}]
    setup = tmp_path / "Bench.board.json"
    setup.write_text(json.dumps(desired))
    summary = etch_board.apply(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup)
    rules = [params for action, params in bridge.calls if action == "pcb.rules.apply"]
    assert [rule["name"] for rule in rules[0]["rules"]] == ["New"] and "remove" not in rules[0]
    assert writes == [(HOST_PCB, ["New"], [])]
    assert any(line.startswith("BOARD_RULE_KEPT_NATIVE") and "Old" in line for line in summary["warnings"])


def test_host_apply_dry_run_reads_the_default_file_from_the_caller_dir(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    _state_host(monkeypatch, {})
    monkeypatch.setenv("ETCH_CALLER_CWD", str(tmp_path))
    (tmp_path / "B1.board-setup.json").write_text(json.dumps(CURRENT))
    summary = etch_board.apply(_HostBridge(), stager, HOST_PROJECT, dry_run=True)
    assert summary["changes"] == {} and summary["file"] == str(tmp_path / "B1.board-setup.json")


def test_host_path_that_is_not_a_prjpcb_is_refused(monkeypatch):
    stager = _host_stager(monkeypatch)
    with pytest.raises(ValueError, match="takes the local or host .PrjPcb"):
        etch_board.pull(_HostBridge(), stager, HOST_PCB)


def test_unknown_relative_project_keeps_the_local_refusal(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    bridge = _Bridge()
    with pytest.raises(FileNotFoundError):
        etch_board.pull(bridge, SimpleNamespace(settings=None), "nope/P.PrjPcb")
    assert bridge.calls == []


def test_mcp_board_passes_a_host_project_through(monkeypatch):
    from etch_for_altium import mcp_server
    seen = []
    monkeypatch.setattr(etch_board, "pull", lambda bridge, stager, project, **kw: seen.append((project, kw)) or {"file": "f"})
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: None)
    reply = mcp_server._daily_board(object(), {"mode": "pull", "project": HOST_PROJECT, "pcb": "B1.PcbDoc"}, print)
    assert reply["exit_code"] == 0 and seen == [(HOST_PROJECT, {"pcb": "B1.PcbDoc", "out": None})]
    tool = next(item for item in mcp_server.TOOLS if item["name"] == "etch_board")
    assert "host" in tool["inputSchema"]["properties"]["project"]["description"]


def _rules_change(tmp_path, monkeypatch):
    _state_host(monkeypatch, {"Old": _old_row()})
    desired = copy.deepcopy(CURRENT)
    desired["rules"] = desired["rules"][:1]
    setup = tmp_path / "Bench.board.json"
    setup.write_text(json.dumps(desired))
    return setup


def test_apply_with_the_reviewed_plan_hash_binds_the_first_write_to_the_reviewed_pcb(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    setup = _rules_change(tmp_path, monkeypatch)
    reviewed = etch_board.apply(_HostBridge(), stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup, dry_run=True)
    assert len(reviewed["plan_hash"]) == 64 and reviewed["plan_hash"] in "\n".join(etch_board.format_apply(reviewed))
    bridge = _HostBridge()
    summary = etch_board.apply(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup,
                               expected_plan_hash=reviewed["plan_hash"].upper())
    rules = [params for action, params in bridge.calls if action == "pcb.rules.apply"]
    assert rules[0]["expected_sha256"] == "ab" * 32 and summary["applied"] == ["rules"]
    assert any("reviewed plan hash" in line and "checked" in line for line in etch_board.format_apply(summary))


def test_apply_refuses_board_plan_stale_when_the_board_changed_since_review(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    setup = _rules_change(tmp_path, monkeypatch)
    reviewed = etch_board.apply(_HostBridge(), stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup, dry_run=True)
    stager.remote_sha256 = lambda native: "cd" * 32          # someone saved the PcbDoc after the review
    bridge = _HostBridge()
    with pytest.raises(ValueError, match="BOARD_PLAN_STALE"):
        etch_board.apply(bridge, stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=setup, expected_plan_hash=reviewed["plan_hash"])
    assert not [action for action, _ in bridge.calls if action.endswith(".apply")]


def test_apply_without_a_reviewed_hash_says_so(tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    summary = etch_board.apply(_HostBridge(), stager, HOST_PROJECT, pcb="B1.PcbDoc", setup=_rules_change(tmp_path, monkeypatch))
    assert any("no reviewed plan hash checked" in line for line in etch_board.format_apply(summary))


def test_board_cli_refuses_expected_plan_hash_with_dry_run():
    from etch_for_altium import etch_cli
    with pytest.raises(SystemExit):
        etch_cli.main(["board", "apply", HOST_PROJECT, "--dry-run", "--expected-plan-hash", "a" * 64])

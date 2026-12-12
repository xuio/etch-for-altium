"""NETCLASSEN1: a net class's own enabled state.

pcb.connectivity upsert-net-class takes an optional ``enabled`` (object API SetState_Enabled); pcb.routing.context
reports it as ``net_classes_enabled`` {class: bool} beside the unchanged ``net_classes`` {class: [nets]}. Offline,
copper_check reads the state and drc_rules treats an InNetClass scope of a DISABLED class per
DISABLED_NET_CLASS_SCOPE: "undecided" (until the native behaviour is measured) keeps such a rule native only."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import copper_check, drc_rules
from etch_for_altium.design.compiler import board_setup
from test_copper_check import write
from test_copper_check_classes import NATIVE, NETS, A, classes_file, pairs
from test_drc_rules import rul

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _section(text: str, start: str, end: str) -> str:
    begin = text.index(start)
    return text[begin:text.index(end, begin)]


def _run(tmp_path, records, context, classes=None):
    cp, xp = write(tmp_path, NETS, [])
    ctx = json.loads(open(xp).read())
    ctx.update(context)
    open(xp, "w").write(json.dumps(ctx))
    out = tmp_path / "all.json"
    kw = {"net_classes": classes_file(tmp_path, classes)} if classes is not None else {}
    v = copper_check.check_files([cp], [xp], rules=rul(tmp_path, *records), out=str(out), **kw)
    full = json.loads(out.read_text())
    rows = [r for r in full["rows"] if r["class"] == "Clearance"]
    return v, rows, (full.get("undecided") or {}).get("rows", [])


# --- input shapes -------------------------------------------------------------------------------------------------

def test_states_from_routing_context_map_and_envelope():
    ctx = {"net_classes": NATIVE, "net_classes_enabled": {"LED": False, "PWR": True, "OLD": None}}
    assert copper_check.net_class_states_of([ctx]) == {"LED": False, "PWR": True}  # null = unknown, left out
    assert copper_check.net_class_states_of([{"status": "succeeded", "result": ctx}]) == {"LED": False, "PWR": True}


def test_states_from_rows_and_table():
    rows = {"net_classes": [{"name": "LED", "members": ["LED_G"], "enabled": False}, {"name": "PWR", "members": ["V5"]}]}
    table = {"net_classes": {"columns": ["class", "nets", "enabled"], "rows": [["LED", ["LED_G"], True]]}}
    assert copper_check.net_class_states_of([rows]) == {"LED": False}
    assert copper_check.net_class_states_of([rows, table]) == {"LED": True}  # later input wins


def test_states_from_pull_classes_net_kind_only():
    pull = {"status": "succeeded", "result": {"classes": [
        {"name": "LED", "class_kind": "net", "members": ["LED_G", "LED_R"], "enabled": False},
        {"name": "PARTS", "class_kind": "component", "members": ["U1"], "enabled": False}]}}
    assert copper_check.net_class_states_of([pull]) == {"LED": False}


def test_old_context_without_states_reads_as_enabled():
    assert copper_check.net_class_states_of([{"net_classes": NATIVE}, "x", None]) == {}


# --- drc_rules: a disabled class --------------------------------------------------------------------------------

def test_disabled_class_rule_is_native_only_undecided(tmp_path):
    assert drc_rules.DISABLED_NET_CLASS_SCOPE == "undecided"
    v, rows, und = _run(tmp_path, A, {"net_classes": NATIVE, "net_classes_enabled": {"LED": False}})
    assert rows == [] and ("LED_G", "LED_R") in pairs(und) and v["ok"] is False  # as a class missing from the context
    reasons = [n["reason"] for n in v["coverage"]["native_only"] if n["rule"] == "CLS_A"]
    assert reasons == ["net class 'LED' is disabled: native InNetClass behaviour undecided"]


def test_enabled_class_rule_still_decides(tmp_path):  # CALIB11 A unchanged when the state is true
    _, rows, und = _run(tmp_path, A, {"net_classes": NATIVE, "net_classes_enabled": {"LED": True}})
    assert pairs(rows) == [("LED_G", "LED_R")] and {r["rule"] for r in rows} == {"CLS_A"} and und == []


def test_class_file_state_overrides_the_context(tmp_path):
    ctx = {"net_classes": NATIVE, "net_classes_enabled": {"LED": False}}
    cls = {"net_classes": [{"name": "LED", "members": ["LED_G", "LED_R"], "enabled": True}]}
    _, rows, und = _run(tmp_path, A, ctx, classes=cls)
    assert pairs(rows) == [("LED_G", "LED_R")] and und == []


def test_empty_mode_disabled_class_matches_no_net(tmp_path, monkeypatch):
    monkeypatch.setattr(drc_rules, "DISABLED_NET_CLASS_SCOPE", "empty")
    v, rows, und = _run(tmp_path, A, {"net_classes": NATIVE, "net_classes_enabled": {"LED": False}})
    assert rows == [] and und == []  # CLS_A matches nothing; default 0.15 mm = the 0.15 mm gap: no row
    assert all(n["rule"] != "CLS_A" for n in v["coverage"]["native_only"])


def test_members_mode_ignores_the_state(tmp_path, monkeypatch):
    monkeypatch.setattr(drc_rules, "DISABLED_NET_CLASS_SCOPE", "members")
    _, rows, und = _run(tmp_path, A, {"net_classes": NATIVE, "net_classes_enabled": {"LED": False}})
    assert pairs(rows) == [("LED_G", "LED_R")] and und == []


# --- compiler + plugin source -------------------------------------------------------------------------------------

def test_compiler_passes_enabled_through_only_when_stated():
    header = {"unit": "mm", "net_classes": [{"name": "LED", "nets": ["LED_G", "LED_R"], "enabled": False},
                                            {"name": "PWR", "nets": ["V5"]}]}
    assert board_setup({"board": "B", "header": header})["classes"] == [
        {"kind": "upsert-net-class", "name": "LED", "members": ["LED_G", "LED_R"], "enabled": False},
        {"kind": "upsert-net-class", "name": "PWR", "members": ["V5"]}]


def test_validation_accepts_enabled_only_on_upsert_net_class():
    source = (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")
    net = _section(source, 'case "upsert-net-class":', 'case "upsert-component-class":')
    assert '"members", "unique_id", "enabled");' in net and 'JsonFields.Bool(operation, "enabled", true);' in net
    comp = _section(source, 'case "upsert-component-class":', "break;")
    assert '"enabled"' not in comp


def test_routing_context_reports_net_classes_enabled():
    source = (PLUGIN / "PcbRoutingPathActions.cs").read_text(encoding="utf-8")
    assert "net_classes_enabled" in source and "GetState_Enabled" in source


# --- etch board plan: enabled converges ---------------------------------------------------------------------------

def _board(enabled=None):
    import copy
    from test_etch_board import CURRENT
    board = copy.deepcopy(CURRENT)
    if enabled is not None:
        board["classes"][0]["enabled"] = enabled
    return board


def test_board_plan_enabled_true_equals_the_pulled_default():
    from etch_for_altium import etch_board
    assert "classes" not in etch_board.plan(_board(), _board(True))


def test_board_plan_reenables_a_session_disabled_class():
    from etch_for_altium import etch_board
    assert etch_board.plan(_board(False), _board())["classes"][0]["enabled"] is True  # file without enabled = enabled
    assert etch_board.plan(_board(False), _board(True))["classes"][0]["enabled"] is True


# --- NETCLASSPLAN1: offline `etch board plan` refuses enabled:false like the plugin plan -------------------------------

def _plugin_message() -> str:
    import re
    net = _validation_net_case()
    found = re.search(r'"NET_CLASS_ENABLED_NOT_PERSISTED",\s*"([^"]+)"', net)
    assert found, "plugin refusal message not found"
    return found.group(1)


def _refused(current, desired):
    import pytest
    from etch_for_altium import etch_board
    from etch_for_altium.library_form import FormError
    with pytest.raises(FormError) as caught:
        etch_board.plan(current, desired)
    return caught.value


def test_board_plan_refuses_enabled_false_with_the_plugin_code_and_text():
    for current in (_board(), _board(True), _board(False)):  # disable, and a pulled session-disabled class kept false
        error = _refused(current, _board(False))
        assert error.code == "NET_CLASS_ENABLED_NOT_PERSISTED"
        assert str(error) == _plugin_message()
        assert error.details == {"name": "PWR", "enabled": False}


def test_board_plan_refuses_enabled_false_for_a_new_class_in_short_form():
    desired = _board()
    desired["classes"].append({"kind": "net", "name": "NEW", "members": ["VCC"], "enabled": False})
    error = _refused(_board(), desired)
    assert error.code == "NET_CLASS_ENABLED_NOT_PERSISTED" and error.details["name"] == "NEW"


def test_board_plan_refusal_comes_before_any_section_is_planned():
    desired = _board(False)
    desired["rules"] = [{"name": "Clearance", "kind": "Clearance", "properties": {"gap": "0.2mm"}}]
    _refused(_board(), desired)  # a rules change in the same file does not get planned first


def test_board_plan_enabled_true_and_omitted_still_plan():
    from etch_for_altium import etch_board
    desired = _board(True)
    desired["classes"][0]["members"] = ["GND", "VCC", "VDD"]
    assert etch_board.plan(_board(), desired)["classes"][0]["enabled"] is True
    desired = _board()
    desired["classes"][0]["members"] = ["GND", "VCC", "VDD"]
    assert "enabled" not in etch_board.plan(_board(), desired)["classes"][0]


def test_board_plan_refusal_code_reaches_the_cli():
    from etch_for_altium import etch_cli
    assert etch_cli._error_code(_refused(_board(), _board(False))) == "NET_CLASS_ENABLED_NOT_PERSISTED"


def test_component_class_enabled_is_not_refused_by_the_net_rule():
    from etch_for_altium import etch_board
    desired = _board()
    desired["classes"].append({"kind": "component", "name": "CC", "members": ["U1"]})
    assert etch_board.plan(_board(), desired)["classes"][0]["name"] == "CC"


# --- NETCLASSEN1C: enabled:false sticks; readback mismatch carries the value read -------------------------------------

def _connectivity():
    return (PLUGIN / "ConnectivityActions.cs").read_text(encoding="utf-8")


def test_class_enabled_is_set_after_registration_and_members():
    upsert = _section(_connectivity(), 'var memberKind = kind == "upsert-net-class"', "var component = FindComponent(")
    assert "cls.SetState_Enabled(" not in upsert  # NETCLASSLIVE1: a bare set before AddPCBObject read back true
    added, members, state = (upsert.index(s) for s in ("board.AddPCBObject(cls);", "cls.AddMemberByName(member);", "SetClassEnabled(cls,"))
    assert added < members < state
    assert '(created || op.TryGetProperty("enabled", out _))' in upsert  # new class: true by default; existing: omitted = unchanged


def test_set_class_enabled_wraps_the_change_in_begin_end_modify():
    body = _section(_connectivity(), "internal static void SetClassEnabled(", "internal static object ClassEnabledStates(")
    order = [body.index(s) for s in ("cls.BeginModify();", "cls.SetState_Enabled(enabled);", "cls.SetState_Enabled_Direct(enabled);", "cls.EndModify();")]
    assert order == sorted(order)
    assert "finally { cls.EndModify(); }" in body and "if (cls.GetState_Enabled() != enabled)" in body


def test_readback_mismatch_names_field_expected_and_value_read():
    source = _connectivity()
    assert "Mismatch(kind, op);" not in source
    assert 'new { operation = op, field, expected, actual, states }' in source
    assert 'Mismatch(kind, op, "enabled", wantEnabled.GetBoolean(), cls.GetState_Enabled(), ClassEnabledStates(cls));' in source
    assert 'Mismatch(kind, op, "members",' in source
    states = _section(source, "internal static object ClassEnabledStates(", "private static object[] ClassMemoryStates(")
    for field in ("enabled", "enabled_direct", "enabled_vnet", "enabled_vcomponent", "enabled_vpolygon", "enabled_vcoordinate", "enabled_vdimension"):
        assert f"{field} = Read(" in states


def test_readback_mismatch_carries_class_states_before_the_save():
    source = _connectivity()
    assert "classMemory = ClassMemoryStates(board, operations);" in source
    assert source.index("classMemory = ClassMemoryStates(board, operations);") < source.index('document.DoSafeFileSave("")')
    assert "class_states_before_save = classMemory" in source


# --- NETCLASSEN3: enabled:false is session-only in Altium -> refused at plan time --------------------------------------

def _validation_net_case() -> str:
    source = _connectivity()
    validate = _section(source, "private static void ValidateOperations(", "private static void ValidateTargets(")
    return _section(validate, 'case "upsert-net-class":', 'case "upsert-component-class":')


def test_plan_refuses_enabled_false_before_the_document_is_read():
    # ValidateOperations runs in Plan before the PcbDoc opens, so a new class and an existing class are refused alike.
    net = _validation_net_case()
    assert '"NET_CLASS_ENABLED_NOT_PERSISTED"' in net
    assert 'enabledValue.ValueKind == JsonValueKind.False' in net
    assert "session" in net and "rule scope" in net
    plan = _section(_connectivity(), "internal static object Plan(", "IClientHelper.GetDocumentByPath(")
    assert "ValidateOperations(values, linksOnly);" in plan


def test_plan_refusal_does_not_touch_targets_or_enabled_true():
    source = _connectivity()
    targets = _section(source, "private static void ValidateTargets(", "private static void ValidatePostconditions(")
    assert "NET_CLASS_ENABLED_NOT_PERSISTED" not in targets
    net = _validation_net_case()
    assert '"members", "unique_id", "enabled");' in net and 'JsonFields.Bool(operation, "enabled", true);' in net
    assert net.count("NET_CLASS_ENABLED_NOT_PERSISTED") == 1  # only the false value; true and omitted pass as before


def test_apply_readback_rollback_stays_as_backstop():
    source = _connectivity()
    assert 'kind == "upsert-net-class" && op.TryGetProperty("enabled", out var wantEnabled)' in source
    assert "CONNECTIVITY_READBACK_MISMATCH" in source


def test_docs_say_class_enabled_is_session_only():
    doc = (Path(__file__).resolve().parents[1] / "docs" / "CLI-REFERENCE.md").read_text(encoding="utf-8")
    assert "NET_CLASS_ENABLED_NOT_PERSISTED" in doc and "session" in doc

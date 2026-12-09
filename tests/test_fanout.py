"""Source checks for pcb.routing.fanout.plan/apply (Altium's fanout engine on 1..16 components)."""

from pathlib import Path

PLUGIN = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
FANOUT = (PLUGIN / "PcbFanoutActions.cs").read_text()
ROUTE = (PLUGIN / "PcbInteractiveRouteActions.cs").read_text()
CATALOGUE = (PLUGIN / "CapabilityCatalog.cs").read_text()
WORKER = (PLUGIN.parent / "Etch.Worker/Etch.Worker.csproj").read_text()


def _body(source: str, start: str, end: str) -> str:
    return source[source.index(start):source.index(end, source.index(start))]


def test_registered_in_catalogue_and_worker():
    assert '"pcb.routing.fanout.plan", "routing", "available", false' in CATALOGUE
    assert '"pcb.routing.fanout.apply", "routing", "available", true' in CATALOGUE
    assert "PcbFanoutActions.cs" in WORKER


def test_scope_is_bounded_never_whole_board():
    parse = _body(FANOUT, "internal static Spec Parse(", "internal static object Apply(")
    assert "FANOUT_COMPONENTS_REQUIRED" in parse and "1..16" in parse
    assert "FANOUT_NETS_TOO_MANY" in parse
    for banned in ("Action=All", "PowerPlaneNets", "SignalNets", "SendInput", "SetCursorPos", "mouse_event"):
        assert banned not in FANOUT
    assert '["fanout"] = ("PCB:Fanout", "Action=Selected")' in ROUTE


def test_exactly_one_declared_dialog_ok_only():
    dialog = _body(FANOUT, "internal static ActionDialogPolicy.Allow Dialog(", "private static string SetBoxes(")
    assert dialog.count("new(") == 2  # the Allow and its Prepare step, nothing else
    assert '"TFanoutPropertiesDlg", "Fanout Options", "TXPBitBtn", "OK"' in dialog
    assert "FanoutOptionsAlias" in dialog
    assert "ControlActivation.ExactControlMouse" in dialog
    assert 'FanoutOptionsAlias = "sha256:9e20283267620f9027fcc2ab1ab0e792f87476b9c9f3f1252bbffa7b073fb634"' in FANOUT
    assert ROUTE.count("ActionDialogPolicy.Start(") == 1
    assert "[PcbFanoutActions.Dialog(fanout," in ROUTE
    # check boxes are toggled through UI Automation, failures cancel the dialog
    assert "TogglePattern" in FANOUT and "FANOUT_OPTION_STATE_FAILED" in FANOUT


def test_rules_are_restored_before_save_and_checked_after_reopen():
    run = _body(ROUTE, "internal static object Run(", "internal static string ItemId(")
    assert run.index("PcbFanoutActions.RemoveRule(") < run.index("PcbTopologyActions.SaveReopen(client, context)")
    after = run[run.index("PcbTopologyActions.SaveReopen(client, context)"):]
    assert after.count('"FANOUT_RULE_PERSISTED"') == 2
    assert "PcbFanoutActions.Changed(persisted, temporaryRule.Originals)" in after
    # originals come from the public SDK getters, restored via the setters
    values = _body(FANOUT, "internal static int[] Values(", "internal static string[] Changed(")
    for getter in ("GetState_FanoutStyle", "GetState_FanoutDirection", "GetState_BGAFanoutDirection", "GetState_BGAFanoutViaMode"):
        assert f"IPCB_FanoutControlRuleHelper.{getter}(rule)" in values
    assert "FANOUT_RULE_CLEANUP_FAILED" in FANOUT


def test_temporary_rule_is_scoped_to_the_components():
    add = _body(FANOUT, "internal static (string? Name, Dictionary<string, int[]> Originals) AddRule(", "private static void Set(")
    assert "InComponent(" in add and "spec.Components" in add
    assert "board.AddPCBObject(created)" in add


def test_plan_is_read_only():
    plan = _body(FANOUT, "internal static object Plan(", "internal static PCB.IPCB_Component Component(")
    assert "PCB_FANOUT_PLAN_MUTATED_FILE" in plan
    for banned in ("AddPCBObject", "RemovePCBObject", "SetState_", "SaveReopen", "DispatchGovernedCandidate"):
        assert banned not in plan


def test_other_net_copper_is_filtered_and_reported():
    run = _body(ROUTE, "internal static object Run(", "internal static string ItemId(")
    assert "fanout is { Nets.Length: > 0 }" in run and "removed_other_net_items" in run


def test_router_failures_carry_the_dialog_events():
    run = _body(ROUTE, "internal static object Run(", "internal static string ItemId(")
    for code in ("ROUTER_CREATED_NO_COPPER", "ROUTER_CHANGED_OTHER_COPPER"):
        line = next(l for l in run.splitlines() if f'"{code}"' in l)
        assert "fanout_dialog = fanoutDialog" in line and "fanout_filter = fanoutFilter" in line


def test_plan_counts_poured_pads_apart_from_pending():
    plan = _body(FANOUT, "internal static object Plan(", "internal static PCB.IPCB_Component Component(")
    assert '"polygon" or "region" or "fill"' in plan and "eV6_MultiLayer" in plan
    assert "else if (inPour) { counts[2]++; poured++; } else pending++;" in plan
    assert "pads_poured = poured" in plan and "poured = p.Value[2]" in plan


def test_apply_refuses_up_front_until_live_copper():
    apply = _body(FANOUT, "internal static object Apply(", "internal static object Plan(")
    refuse = apply.index('if (!ApplyEnabled)')
    assert refuse < apply.index("PcbInteractiveRouteActions.Run(") and "FANOUT_APPLY_NO_COPPER" in apply[refuse:]
    assert "internal static readonly bool ApplyEnabled = false;" in FANOUT
    assert "PcbTopologyActions.Open" not in apply[:refuse]

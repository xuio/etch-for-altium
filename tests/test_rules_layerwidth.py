"""pcb.rules.apply per-layer Width values (RULES-LAYERWIDTH): a width rule's `properties.layers` names signal layers
(board name, or TOPLAYER/BOTTOMLAYER/MIDLAYERn by the native layer id) with unit-string min/preferred/max; the values
go through the native IPCB_MaxMinWidthConstraint per-layer setters, unnamed layers keep their values, and the reply
reads every signal layer back after save/reopen. The Altium-free parse/check core runs in PluginCoreTests."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
RULES = PLUGIN / "PcbRuleActions.cs"
PLAN = PLUGIN / "RuleLayerWidthPlan.cs"


def _width_case() -> str:
    text = RULES.read_text(encoding="utf-8")
    start = text.index('case "width":')
    return text[start:text.index('case "differential-pairs-routing":', start)]


def test_width_properties_accept_layers():
    text = RULES.read_text(encoding="utf-8")
    fields = re.search(r'"width" => \[([^\]]*)\]', text)
    assert fields and '"layers"' in fields.group(1)


def test_plan_core_is_altium_free_and_parses_unit_strings():
    plan = PLAN.read_text(encoding="utf-8")
    assert "PCB." not in plan and "Altium" not in plan.replace("Altium-free", "")
    assert "JsonFields.LengthString" in plan          # H170: unit strings, bare numbers BARE_LENGTH
    for code in ("WIDTH_LAYERS_INVALID", "WIDTH_LAYER_NOT_SIGNAL", "PCB_LAYER_NOT_FOUND", "DUPLICATE_LAYER", "RULE_VALUE_OUT_OF_RANGE"):
        assert f'"{code}"' in plan, code


def test_width_case_writes_named_layers_through_native_setters():
    case = _width_case()
    assert "RuleLayerWidthPlan" in case
    for setter in ("SetState_MinWidth(", "SetState_FavoredWidth(", "SetState_MaxWidth("):
        assert case.count(setter) >= 2, setter    # every-layer base values and the named-layer values
    assert ".rul" not in case


def test_layers_resolve_through_the_stack_layer_resolver_before_the_backup():
    text = RULES.read_text(encoding="utf-8")
    apply = text[text.index("internal static object Apply("):text.index("internal sealed record PreparedScopes")]
    assert apply.index("PrepareLayerWidths(") < apply.index("var backup = Backup(path);")
    assert "RenderLayerResolver.StackLayer(" in (PLUGIN / "RoomActions.cs").read_text(encoding="utf-8")
    assert "RoomActions.StackLayerRows(" in text


def test_reply_reads_every_signal_layer_back_and_checks_kept_layers():
    text = RULES.read_text(encoding="utf-8")
    apply = text[text.index("internal static object Apply("):text.index("internal sealed record PreparedScopes")]
    assert "layer_widths" in apply
    assert "ExpectedLayerWidths(" in apply and "LayerWidthsMatch(" in apply


def test_new_codes_registered_and_documented():
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text(encoding="utf-8")
    doc = (ROOT / "docs/MANAGED-API.md").read_text(encoding="utf-8")
    for code in ("WIDTH_LAYERS_INVALID", "WIDTH_LAYER_NOT_SIGNAL"):
        assert f'"{code}"' in errors, code
        assert code in doc, code
    assert "layer_widths" in doc


def test_plugin_core_cases_cover_the_plan():
    program = (ROOT / "native/managed-plugin/tools/PluginCoreTests/Program.cs").read_text(encoding="utf-8")
    project = (ROOT / "native/managed-plugin/tools/PluginCoreTests/PluginCoreTests.csproj").read_text(encoding="utf-8")
    assert "RuleLayerWidthPlan.cs" in project
    assert len(re.findall(r'Case\("rule_layer_width_', program)) >= 5

"""Multi-channel design: schematic.channels.inspect/plan/apply (ChannelActions.cs) and its plan core (ChannelPlanCore)."""
from __future__ import annotations

import json
import shutil
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1] / "native/managed-plugin"
PLUGIN = ROOT / "src/Etch.Plugin"
SOURCE = (PLUGIN / "ChannelActions.cs").read_text()
CORE = (ROOT / "src/Etch.ProviderData/ChannelPlanCore.cs").read_text()
CLI = ROOT / "tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
ACTIONS = ("schematic.channels.inspect", "schematic.channels.plan", "schematic.channels.apply")
needs_cli = pytest.mark.skipif(not CLI.exists() or shutil.which("dotnet") is None, reason="ProviderDataCli Release build missing")


def test_registered_in_dispatch_worker_catalogue_and_mcp():
    dispatch = (PLUGIN / "ManagedActions.cs").read_text()
    catalogue = (PLUGIN / "CapabilityCatalog.cs").read_text()
    mcp = (ROOT.parents[1] / "src/etch_for_altium/etch_mcp_capabilities.py").read_text()
    assert "ChannelActions.cs" in (ROOT / "src/Etch.Worker/Etch.Worker.csproj").read_text()
    for action in ACTIONS:
        assert f'"{action}" => ChannelActions.' in dispatch, action
        assert f'new("{action}",' in catalogue, action
        assert f"'{action}'" in mcp, action


def test_public_typed_routes_only():
    for forbidden in ("ReOverlay", "File.WriteAllText", "File.WriteAllBytes", "SendInput", "PostMessage", "GetMethod(",
                      "InvokeMember", "RunProcess", "ExecuteSelected("):
        assert forbidden not in SOURCE, forbidden
    for setter in ("SetChannelRoomNamingStyle(", "SetChannelDesignatorFormat(", "SetChannelRoomLevelSeperator("):
        assert f"wsm.{setter}" in SOURCE, setter
    assert "IDocumentHelper.DM_PhysicalDocument(logical, p)" in SOURCE


def test_apply_is_plan_bound_compiles_and_rolls_back():
    body = SOURCE[SOURCE.index("internal static object Apply("):]
    body = body[:body.index("\n    }\n")]
    assert '"CHANNELS_PLAN_STALE"' in body and "FixedHash(expected, planHash)" in body
    assert '"CHANNELS_PLAN_BLOCKED"' in body
    assert "DoSafeFileSave" in body and "wsm.Save();" in body
    assert '"CHANNELS_SECOND_PLAN_NOT_EMPTY"' in body and '"CHANNELS_COMPILED_COUNT_MISMATCH"' in body
    assert "File.Copy(backup, path, true);" in body


def test_compiled_count_mismatch_rolls_back_restores_and_drops_the_project():
    body = SOURCE[SOURCE.index("internal static object Apply("):]
    body = body[:body.index("\n    }\n")]
    try_at, catch_at = body.index("        try\n"), body.index("catch (Exception error)")
    # The project is reloaded from the saved files before the compile, and the count check sits inside the try.
    reload_at, compile_at = body.index('phase = "reload-project";'), body.index('phase = "compile";')
    mismatch_at = body.index('"CHANNELS_COMPILED_COUNT_MISMATCH"')
    assert try_at < reload_at < compile_at < mismatch_at < catch_at
    rollback = body[catch_at:]
    restore_at, verify_at = rollback.index("File.Copy(backup, path, true);"), rollback.index("restored hash mismatch")
    clean_at, close_at = rollback.index("prj.SetModified(false);"), rollback.index("DM_CloseProject(projectPath);")
    # Restore, verify the hashes, then drop the clean in-memory project so the next action reads the restored file.
    assert restore_at < verify_at < clean_at < close_at
    assert '"CHANNELS_APPLY_ROLLED_BACK"' in rollback and '"ROLLBACK_FAILED"' in rollback


def test_repeat_change_refuses_open_project_documents_before_writing():
    body = SOURCE[SOURCE.index("internal static object Apply("):]
    body = body[:body.index("\n    }\n")]
    # Taken before the action opens anything; refused before the first backup; the reload only for a Repeat change.
    assert body.index("var openBefore") < body.index("ObservedSheets(") < body.index('"CHANNELS_PROJECT_DOCUMENTS_OPEN"') < body.index("ReusableBlockActions.Backup")
    assert "if (documents.Length != 0 && openBefore.Length != 0)" in body
    reload = body[body.index('phase = "reload-project";'):body.index('phase = "compile";')]
    assert "if (documents.Length != 0)" in reload and "DM_CloseProject(projectPath)" in reload


def _plan(spec: dict) -> dict:
    out = subprocess.run(["dotnet", str(CLI), "channel-plan", "--spec", "/dev/stdin"], input=json.dumps(spec),
                         capture_output=True, text=True, check=True)
    return json.loads(out.stdout)


@needs_cli
def test_repeat_parsing():
    parsed = _plan({"desired": {}, "observed": {}, "parse": ["Repeat(DIG,1,2)", " repeat ( a_1 , 0 , 3 ) ",
                                                              "Repeat(1X,1,2)", "Repeat(A,3,1)", "DIG"]})["parsed"]
    assert parsed[0] == {"name": "DIG", "first": 1, "last": 2, "count": 2, "text": "Repeat(DIG,1,2)"}
    assert parsed[1]["text"] == "Repeat(a_1,0,3)" and parsed[1]["count"] == 4
    assert parsed[2:] == [None, None, None]


OBSERVED = {"channels": [{"document": "Top.SchDoc", "path": "C:\\w\\Top.SchDoc", "stable_id": "CH", "designator": "IN"}],
            "naming": {"room_naming_style": "FlatNumericWithNames", "designator_format": "$Component_$RoomName",
                       "room_level_separator": "_"}}


@needs_cli
def test_plan_sets_repeat_and_naming_and_is_empty_when_converged():
    desired = {"channels": [{"document": "Top.SchDoc", "stable_id": "CH", "name": "IN", "first": 1, "last": 2}],
               "naming": {"room_naming_style": "flatalphawithnames", "designator_format": "$Component_$ChannelAlpha"}}
    body = _plan({"desired": desired, "observed": OBSERVED})
    assert body["blockers"] == []
    repeat, style, fmt = body["operations"]
    assert (repeat["after"], repeat["channel_count_before"], repeat["channel_count_after"]) == ("Repeat(IN,1,2)", 1, 2)
    assert (style["field"], style["after"]) == ("room_naming_style", "FlatAlphaWithNames")
    assert fmt["after"] == "$Component_$ChannelAlpha"
    converged = {"channels": [dict(OBSERVED["channels"][0], designator="Repeat( IN ,1,2)")],
                 "naming": {"room_naming_style": "FlatAlphaWithNames", "designator_format": "$Component_$ChannelAlpha",
                            "room_level_separator": "_"}}
    assert _plan({"desired": desired, "observed": converged})["operations"] == []


@needs_cli
def test_plan_blocks_unknown_symbols_bad_specs_and_styles():
    desired = {"channels": [{"document": "Top.SchDoc", "stable_id": "NOPE", "name": "X", "first": 1, "last": 2},
                            {"document": "Top.SchDoc", "stable_id": "CH", "name": "9X", "first": 1, "last": 2}],
               "naming": {"room_naming_style": "Spiral", "designator_format": ""}}
    codes = [row["code"] for row in _plan({"desired": desired, "observed": OBSERVED})["blockers"]]
    assert codes == ["CHANNEL_SHEET_SYMBOL_NOT_FOUND", "CHANNEL_SPEC_INVALID", "CHANNEL_ROOM_NAMING_STYLE_UNKNOWN",
                     "CHANNEL_DESIGNATOR_FORMAT_EMPTY"]


@needs_cli
def test_single_removes_the_repeat():
    observed = {"channels": [dict(OBSERVED["channels"][0], designator="Repeat(IN,1,4)")], "naming": OBSERVED["naming"]}
    op, = _plan({"desired": {"channels": [{"document": "Top.SchDoc", "stable_id": "CH", "single": True}]},
                 "observed": observed})["operations"]
    assert (op["after"], op["channel_count_after"]) == ("IN", 1)


@needs_cli
def test_rooms_turn_on_class_generation_per_child_sheet():
    observed = dict(OBSERVED, rooms={"Channel.SchDoc": False, "Other.SchDoc": True})
    desired = {"rooms": {"Channel.SchDoc": True, "Other.SchDoc": True, "Missing.SchDoc": True, "Bad.SchDoc": "yes"}}
    body = _plan({"desired": desired, "observed": observed})
    op, = body["operations"]
    assert (op["kind"], op["document"], op["before"], op["after"]) == ("document-class-generation", "Channel.SchDoc", False, True)
    assert [row["code"] for row in body["blockers"]] == ["CHANNEL_ROOMS_SPEC_INVALID", "CHANNEL_ROOMS_DOCUMENT_NOT_IN_PROJECT"]
    converged = dict(OBSERVED, rooms={"Channel.SchDoc": True})
    assert _plan({"desired": {"rooms": {"Channel.SchDoc": True}}, "observed": converged})["operations"] == []


def test_rooms_use_the_public_class_generation_setters():
    assert "wsm.DM_DocumentClassGenerationOptions(path)" in SOURCE
    assert "options.SetCompClassAutoEnabled(true);" in SOURCE and "options.SetCompClassAutoRoomEnabled(rooms);" in SOURCE
    assert "options.GetCompClassAutoEnabled() && options.GetCompClassAutoRoomEnabled()" in SOURCE


def test_core_style_order_matches_altium_enum():
    assert '["FlatNumericWithNames", "FlatAlphaWithNames", "NumericNamePath", "AlphaNamePath", "MixedNamePath"]' in CORE

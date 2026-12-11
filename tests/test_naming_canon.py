"""Naming canon (IFACE D4): canonical action and param names, the old names kept as aliases. The table is generated
from src/etch_for_altium/etch_naming.py; a new off-canon action name or param spelling fails here; every alias
behaves like its canonical name on MCP (etch_exec, etch_exec_read, etch_call) and on `etch call`."""
from __future__ import annotations

import importlib.util
import json
from pathlib import Path
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_actions, etch_cli, etch_daily, etch_mcp_catalog as catalog, etch_naming as naming
from etch_for_altium.mcp_server import PROFILES
from test_mcp_server import call, daily_server

ROOT = Path(__file__).resolve().parents[1]


def _table(actions=None, params=None):
    rows = [row["action"] for row in etch_actions.catalogue()] if actions is None else actions
    return naming.build_table(rows, etch_actions.params() if params is None else params, set(catalog.LEGACY_ACTIONS))


def test_generated_alias_table_is_current_and_the_canon_holds():
    assert json.loads((ROOT / "generated/action-aliases.json").read_text(encoding="utf-8")) == _table()
    assert naming.check_table(_table()) == []
    spec = importlib.util.spec_from_file_location("generate_api_surface", ROOT / "scripts/generate_api_surface.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    rows = module.actions(ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    assert module.action_aliases(rows, params, ROOT) == (ROOT / "generated/action-aliases.json").read_text(encoding="utf-8")


def test_every_catalogue_name_is_canonical_renamed_or_pending():
    table = naming.table()
    for name in (row["action"] for row in etch_actions.catalogue()):
        assert naming.is_canonical(name) or name in table["actions"] or name in naming.PENDING_ACTIONS, name
    for old, canonical in table["actions"].items():
        assert naming.is_canonical(canonical) and canonical not in catalog._catalogue_rows(), (old, canonical)
        assert old not in catalog.LEGACY_ACTIONS
    assert len(set(table["actions"].values())) == len(table["actions"])
    for name, aliases in table["params"].items():
        fields = etch_actions.params()[name]["params"]
        assert set(aliases) <= set(fields) and not set(aliases.values()) & set(fields), name


@pytest.mark.parametrize("name, expected", [
    ("pcb.widget.validate", None),                  # synonym: renamed by the rules, not a failure
    ("pcb.widget.create", "off the canon"),         # no canonical synonym for the ending
    ("sch.widget.inspect", None),                   # old domain word: renamed to schematic.widget.inspect
    ("pcb.room.verify", "off the canon"),           # canonical pcb.room.check would be taken twice
])
def test_a_new_off_canon_action_name_fails(name, expected):
    rows = [row["action"] for row in etch_actions.catalogue()] + [name]
    if name == "pcb.room.verify":
        rows.append("pcb.room.check")
    problems = naming.check_table(_table(rows))
    if expected is None:
        assert problems == [] and _table(rows)["actions"][name] != name
    else:
        assert any(name in problem and expected in problem for problem in problems), problems


@pytest.mark.parametrize("field, failing", [
    ("out_folder", True), ("source_file_path", False), ("board_filepath", True), ("target_directory", False),
    ("library_dir", False), ("project_path", False),
])
def test_a_new_path_param_spelling_fails_unless_canonical_or_aliased(field, failing):
    params = {**etch_actions.params(), "pcb.widget.apply": {"params": {field: {"type": "string"}}}}
    rows = [row["action"] for row in etch_actions.catalogue()] + ["pcb.widget.apply"]
    problems = naming.check_table(_table(rows, params))
    assert bool(problems) == failing, problems


def test_resolve_maps_canonical_names_and_warns_on_old_ones():
    assert naming.resolve("pcb.drc.check", {"project": "p", "out_dir": "o"}) == (
        "pcb.drc", {"project": "p", "out_dir": "o"}, [])        # pcb.drc has no project_path: params unchanged
    wire, params, warnings = naming.resolve("bom.apply", {"project": "p", "if_hash": "h", "other": 1})
    assert (wire, params, warnings) == ("bom.apply", {"project_path": "p", "expected_plan_hash": "h", "other": 1}, [])
    wire, params, warnings = naming.resolve("bom.apply", {"project_path": "p"})
    assert params == {"project_path": "p"} and [item["code"] for item in warnings] == ["PARAM_DEPRECATED"]
    assert warnings[0]["replacement"] == "project" and warnings[0]["removal"] == "next minor"
    with pytest.raises(etch_daily.InputError):
        naming.resolve("bom.apply", {"project_path": "p", "project": "p"})
    assert naming.resolve("check", {"path": "x"}) == ("check", {"path": "x"}, [])      # verbs pass through
    assert naming.resolve("bom.apply", None) == ("bom.apply", None, [])


def test_a_declared_plan_hash_is_the_actions_own_param_not_an_old_if_hash():
    # COPPER-PLANHASH1C: plan_hash (host echo of the plan) is not a spelling of if_hash; expected_plan_hash still is.
    for name in ("design.pcb.copper.apply", "release.run"):
        assert "plan_hash" not in naming.param_aliases(name)
    params = {"path": "b.PcbDoc", "plan_hash": "sha256:" + "a" * 64, "nets_hash": "sha256:" + "b" * 64}
    assert naming.resolve("design.pcb.copper.apply", params) == ("design.pcb.copper.apply", params, [])
    widget = {**etch_actions.params(), "pcb.widget.apply": {"params": {"plan_hash": {"type": "string"}}}}
    rows = [row["action"] for row in etch_actions.catalogue()] + ["pcb.widget.apply"]
    built = _table(rows, widget)
    assert "pcb.widget.apply" not in built["params"] and naming.check_table(built) == []
    assert built["params"]["bom.apply"]["expected_plan_hash"] == "if_hash"


def test_search_and_describe_show_canonical_names_and_hide_old_ones():
    default = catalog.search(PROFILES["all"], "drc", limit=100)
    names = {row["name"] for row in default["results"]}
    assert "pcb.drc.check" in names and "pcb.drc" not in names
    legacy = catalog.search(PROFILES["all"], "drc", limit=100, include_legacy=True)
    old = next(row for row in legacy["results"] if row["name"] == "pcb.drc")
    assert old["hidden"] == "legacy alias: use pcb.drc.check"
    value = catalog.describe("pcb.drc.check", PROFILES["all"])
    assert value["name"] == "pcb.drc.check" and value["aliases"]["name"] == "pcb.drc" and "deprecated" not in value
    assert catalog.describe("pcb.drc", PROFILES["all"])["deprecated"] == {"replacement": "pcb.drc.check",
                                                                         "removal": "next minor"}
    bom = catalog.describe("bom.apply", PROFILES["all"])
    assert "project" in bom["params"] and "project_path" not in bom["params"]
    assert bom["aliases"]["params"]["project_path"] == "project"
    assert etch_actions.describe("pcb.drc.check")["action"] == "pcb.drc.check"           # `etch describe` text path


def _daily():
    daily = Mock()
    daily.job_warnings = []
    daily.call_job.side_effect = lambda action, params=None, idempotency_key=None: {
        "status": "succeeded", "result": {"ok": True}}
    return daily


def _mcp(tool, name, params):
    daily = _daily()
    server, _ = daily_server(daily)
    arguments = {"action": name, "params": params} if tool == "etch_call" else {"name": name, "params": params}
    value = call(server, tool, arguments)["value"]
    ran = daily.call_job.call_args[0][:2] if daily.call_job.called else None
    error = (value.get("error") or {}).get("code") if isinstance(value.get("error"), dict) else None
    codes = [item["code"] for item in value.get("warnings") or [] if isinstance(item, dict)]
    return ran, error, codes


def _cli(monkeypatch, tmp_path, capsys, name, params):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    daily = _daily()
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: daily)
    etch_cli.main(["call", name, "--params", json.dumps(params)])
    captured = capsys.readouterr()
    ran = daily.call_job.call_args[0][:2] if daily.call_job.called else None
    return ran, [code for code in ("ACTION_DEPRECATED", "PARAM_DEPRECATED") if code in captured.err]


@pytest.mark.parametrize("old, canonical", sorted(json.loads(
    (ROOT / "generated/action-aliases.json").read_text(encoding="utf-8"))["actions"].items()))
def test_alias_parity_on_mcp_and_etch_call(old, canonical, monkeypatch, tmp_path, capsys):
    for tool in ("etch_exec_read", "etch_exec", "etch_call"):
        new_ran, new_error, new_codes = _mcp(tool, canonical, {})
        old_ran, old_error, old_codes = _mcp(tool, old, {})
        assert (new_ran, new_error) == (old_ran, old_error), (tool, canonical)
        assert new_ran in (None, (old, {})), (tool, new_ran)
        assert "ACTION_DEPRECATED" not in new_codes
        assert ("ACTION_DEPRECATED" in old_codes) == (old_ran is not None), (tool, old_codes)
    new_ran, new_err = _cli(monkeypatch, tmp_path, capsys, canonical, {})
    old_ran, old_err = _cli(monkeypatch, tmp_path, capsys, old, {})
    assert new_ran == old_ran and new_ran in (None, (old, {})) and new_err == []
    assert old_err == (["ACTION_DEPRECATED"] if old_ran else old_err)


@pytest.mark.parametrize("old_param, canonical_param", sorted({
    (old, new) for aliases in json.loads((ROOT / "generated/action-aliases.json").read_text(encoding="utf-8"))
    ["params"].values() for old, new in aliases.items()}))
def test_param_alias_parity_on_mcp_and_etch_call(old_param, canonical_param, monkeypatch, tmp_path, capsys):
    table = naming.table()
    # table["params"] is keyed by wire names; a renamed action (multiboard.assembly.validate -> .check) is called by
    # its canonical name here, so only PARAM_DEPRECATED is expected (calling the wire name adds ACTION_DEPRECATED)
    wires = [wire for wire, aliases in table["params"].items() if aliases.get(old_param) == canonical_param]
    for wire in wires:          # the first action of this alias that runs with a single string param
        name = naming.canonical_name(wire)
        ran, error, codes = _mcp("etch_exec", name, {canonical_param: "C:/w/x"})
        if ran is not None:
            break
    else:
        pytest.skip(f"no action with {old_param} runs on a single param")
    assert ran == (wire, {old_param: "C:/w/x"}) and codes == []
    old_ran, old_error, codes = _mcp("etch_exec", name, {old_param: "C:/w/x"})
    assert old_ran == ran and codes == ["PARAM_DEPRECATED"]
    assert _mcp("etch_call", name, {canonical_param: "C:/w/x"}) == (ran, None, [])
    assert _mcp("etch_call", name, {old_param: "C:/w/x"}) == (ran, None, ["PARAM_DEPRECATED"])
    cli_ran, cli_err = _cli(monkeypatch, tmp_path, capsys, name, {canonical_param: "C:/w/x"})
    assert cli_ran == ran and cli_err == []
    cli_ran, cli_err = _cli(monkeypatch, tmp_path, capsys, name, {old_param: "C:/w/x"})
    assert cli_ran == ran and cli_err == ["PARAM_DEPRECATED"]


def test_mcp_etch_call_maps_canonical_params_before_its_declared_param_check():
    """The etch_call tool's nested-action check sees wire names (was: canonical params refused UNDECLARED)."""
    ran, error, _ = _mcp("etch_call", "multiboard.assembly.check", {"scratch_dir": "C:/w/x"})
    assert (ran, error) == (("multiboard.assembly.validate", {"scratch_directory": "C:/w/x"}), None)
    ran, error, _ = _mcp("etch_call", "multiboard.assembly.check",
                         {"scratch_dir": "C:/w/x", "scratch_directory": "C:/w/y"})
    assert ran is None and error == "INVALID"

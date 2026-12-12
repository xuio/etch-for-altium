"""CLI parity: every MCP tool, catalogue action and raw host tool has a CLI twin with the same parameters.

Known gaps are listed below with a reason. The test fails on a NEW gap (a tool or param without a CLI spelling, a
CLI command that is neither a catalogue verb nor CLI_ONLY) and on a STALE entry (a listed gap that is closed now:
delete its line)."""
from __future__ import annotations

import json
from pathlib import Path
from unittest.mock import Mock

import pytest

import cli_mcp_parity_map as surface
from etch_for_altium import etch_cli, etch_cli_ux as ux, etch_mcp_catalog as catalog, etch_mcp_cli_schema as cli_schema, mcp_server

_SPELLING = "same value, CLI spells it differently (singular/repeated flag, positional or sub-verb); audited 2026-12"
_ROUTE = "selects another route that is its own CLI verb or report mode; audited 2026-12"
_NEGATED = "boolean MCP param `x` is the negated CLI flag `--no-x` (same switch, default on)"
_POLICY = "reached through `etch call system.process_policy.inspect --params` (the params object)"

KNOWN_GAPS: dict[tuple[str, str], str] = {
    ("etch_apply_copper", "drc"): _NEGATED,
    ("etch_apply", "approval_path"): _ROUTE, ("etch_apply", "attribution_ledger_path"): _ROUTE,
    ("etch_apply", "desired_bundle_path"): _ROUTE, ("etch_apply", "plan_path"): _ROUTE,
    ("etch_board", "mode"): _SPELLING, ("etch_mcad", "mode"): _SPELLING, ("etch_state", "mode"): _SPELLING, ("etch_mcad", "step"): _SPELLING,
    ("etch_check", "contract_path"): _ROUTE, ("etch_check", "design"): _ROUTE,
    ("etch_check", "index_path"): _ROUTE, ("etch_check", "options"): _ROUTE, ("etch_check", "previous_report_path"): _ROUTE,
    ("etch_check", "report_path"): _ROUTE, ("etch_check", "verify"): _ROUTE, ("etch_check", "verify_bundles"): _ROUTE,
    ("etch_check", "verify_native"): _ROUTE,
    ("etch_clean", "older_than_days"): _SPELLING,
    ("etch_describe", "names"): "CLI takes several names as positionals (etch describe a b)",
    ("etch_design_review_queue", "render_result_paths"): _SPELLING,
    ("etch_dialog", "action"): _SPELLING,
    ("etch_eco", "deny_kinds"): _SPELLING,
    ("etch_open", "compile"): "CLI has the inverse flag --no-compile",
    ("etch_process_policy_inspect", "artifact_path"): _POLICY, ("etch_process_policy_inspect", "probe_action"): _POLICY,
    ("etch_process_policy_inspect", "probe_process"): _POLICY,
    ("etch_project_complete", "board"): _SPELLING,
    ("etch_render", "library"): "CLI takes the library or document as one positional",
    ("etch_selection", "objects"): _SPELLING, ("etch_selection", "snapshot_id"): _SPELLING,
    ("etch_sheets", "apply"): _SPELLING, ("etch_sheets", "book"): _SPELLING, ("etch_sheets", "mode"): _SPELLING,
    ("etch_sheets", "pages"): _SPELLING,
    ("etch_spatial", "query"): _SPELLING, ("etch_spatial", "snapshot"): _SPELLING, ("etch_spatial", "verbose"): _SPELLING,
    ("etch_spice", "ports"): _SPELLING, ("etch_spice", "sheets"): _SPELLING,
    ("etch_trace", "nets"): _SPELLING, ("etch_trace", "parts"): _SPELLING,
    ("etch_view", "project"): _SPELLING, ("etch_view", "target"): _SPELLING,
}

_ADMIN = "installer / host administration run by the person, never an MCP route"
#: CLI commands that are not catalogue verbs (MCP reaches them otherwise, or a reason why not).
CLI_ONLY: dict[str, str] = {
    "setup": _ADMIN, "uninstall": _ADMIN, "plugin package": _ADMIN, "mcp config": _ADMIN, "mcp install": _ADMIN,
    "mcp uninstall": _ADMIN, "mcp access": _ADMIN, "skills install": _ADMIN, "skills uninstall": _ADMIN,
    "completion": _ADMIN, "dev": _ADMIN, "update": _ADMIN,
    "call": "twin of etch_exec / etch_exec_read / etch_call / etch_submit",
    "run": "twin of etch_code (MCP profile hybrid+code, the default)",
    "recovery": "twin of etch_recovery (also `etch host recovery`)",
    "host": "twin of the raw MCP host tools", "profile": "twin of etch_profile / etch_profile_control",
    "adopt": "alias of `etch import` (twin of etch_import)",
    "api stubs": "writes typed stub files on this machine; the MCP twin is etch_describe sections=[\"stub\"]",
    "evidence replay": "operator step (ruling 2026-12-09): --execute runs a candidate's recorded commands on this "
                       "machine; never an MCP route",
}


def test_every_mcp_tool_and_param_has_a_cli_twin_or_a_listed_reason():
    found = surface.gaps()
    new = sorted(set(found) - set(KNOWN_GAPS))
    stale = sorted(set(KNOWN_GAPS) - set(found))
    assert not new, f"MCP params without a CLI spelling (add the flag, or list it with a reason): {new}"
    assert not stale, f"closed gaps still listed in KNOWN_GAPS (delete them): {stale}"
    assert all(param != "*" for _, param in found), "every MCP tool needs a CLI twin"


def test_every_cli_command_is_a_catalogue_verb_or_cli_only():
    verbs = set(catalog.VERBS)
    # the private lab verbs (etch_lab, present only with the private overlay) are never public CLI surface
    loose = sorted(path for path in surface.commands()
                   if path.split()[0] not in ux.PRIVATE_COMMANDS
                   and path not in verbs and not any(verb.startswith(path + " ") or path.startswith(verb + " ")
                                                    for verb in verbs))
    assert sorted(set(loose) - set(CLI_ONLY)) == [], "CLI commands missing from VERBS and CLI_ONLY"
    assert sorted(set(CLI_ONLY) - set(loose)) == [], "stale CLI_ONLY entries"


def test_every_raw_host_tool_is_an_etch_host_subcommand():
    choices = set(next(action for action in surface.node("host")._actions if action.dest == "tool").choices)
    assert choices == {name.removeprefix("etch_").replace("_", "-") for name in catalog.RAW_TOOLS}


def test_every_catalogue_action_parses_through_etch_call_with_the_mcp_exec_flags():
    exec_flags = surface.names(surface.node("call"))
    for tool in ("etch_exec", "etch_exec_read"):
        params = surface.tools()[tool]
        assert {surface.NAME_MAP[tool].get(param, param) for param in params} <= exec_flags, tool
    assert {"read_only", "idempotency_key", "fields", "compact"} <= exec_flags
    parser = etch_cli.build_parser()     # one parser for every action: parse_args leaves the parser unchanged
    for action in catalog._catalogue_rows():
        parser.parse_args(["call", action, "--params", "{}"])


def test_etch_host_runs_the_mcp_handler_with_the_tool_schema(monkeypatch, capsys):
    bridge = Mock()
    bridge.wait_idle.return_value = {"idle": True}
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: bridge)
    assert etch_cli.main(["host", "wait-idle", "--args", json.dumps({"timeout_ms": 500})]) == 0
    assert json.loads(capsys.readouterr().out) == {"idle": True}
    bridge.wait_idle.assert_called_once_with(timeout_ms=500, stable_ms=250)
    with pytest.raises(ValueError, match="unknown bogus"):
        mcp_server.McpServer(bridge).run_host_tool("etch_wait_idle", {"bogus": 1})
    with pytest.raises(ValueError, match="missing job_id"):
        mcp_server.McpServer(bridge).run_host_tool("etch_artifacts", {})


def test_etch_call_read_only_refuses_a_writing_action_before_the_host(monkeypatch, capsys):
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: Mock())
    writer = next(name for name in catalog._catalogue_rows()
                  if (catalog.declaration("action", name) or {}).get("effect") == "write-design")
    assert etch_cli.main(["call", writer, "--read-only", "--params", "{}"]) == 2
    assert json.loads(capsys.readouterr().out)["exit_code"] == 2


def _mcp_text(tool: str, arguments: dict) -> str:
    reply = mcp_server.McpServer(Mock(), profile="all")._call_tool({"name": tool, "arguments": arguments})
    return reply["content"][0]["text"]


def _cli_text(argv: list[str], capsys) -> str:
    assert etch_cli.main(argv) == 0, argv
    return capsys.readouterr().out.rstrip("\n")


@pytest.mark.parametrize("query, kind, read_only, limit", [
    ("drc", None, None, 12), ("pour stitch", "action", None, 5), (None, "tool", True, 40), ("bom", "verb", False, 3)])
def test_search_json_is_the_etch_search_reply_byte_for_byte(query, kind, read_only, limit, capsys):
    argv = ["search", *(query or "").split(), "--limit", str(limit), "--json"] + (["--kind", kind] if kind else []) \
        + ({True: ["--read-only"], False: ["--writes"], None: []}[read_only])
    assert _cli_text(argv, capsys) == _mcp_text("etch_search", {"query": query, "kind": kind, "read_only": read_only,
                                                                 "limit": limit})


def test_describe_json_is_the_etch_describe_reply_for_every_name(capsys, monkeypatch, tmp_path):
    """(d)+(e): one implementation behind both surfaces, every verb, action, raw tool and direct tool."""
    monkeypatch.setenv("HOME", str(tmp_path))          # MCP spills of big verbose replies land here
    # Every etch_cli.main call builds the whole parser; argparse asks the terminal size for each argument. Under
    # pytest stdout is not a terminal, so that is always the 80x24 fallback: give it directly (~10 % of this test).
    monkeypatch.setenv("COLUMNS", "80")
    monkeypatch.setenv("LINES", "24")
    rows = catalog.entries(mcp_server.PROFILES["all"])
    names = [row["name"] for row in rows] + ["etch_open", "etch_check", "design.pcb"]
    assert len(rows) > 200
    for name in names:
        for verbose in (False, True):
            cli = _cli_text(["describe", name, "--json"] + (["--verbose"] if verbose else []), capsys)
            mcp = _mcp_text("etch_describe", {"name": name, "verbose": verbose})
            if '"result_inline":false' in mcp:      # the MCP inline cap spilled it; the CLI prints it whole
                spilled = json.loads(mcp)["result_file"]["local_path"]
                assert json.loads(cli) == json.loads(Path(spilled).read_text(encoding="utf-8")), name
                continue
            assert cli == mcp, name


def test_search_and_describe_take_effect_and_read_only_from_the_catalogue_declaration():
    """One source: a search row's read_only and its describe entry's effect + read_only all come from the declared
    effect (pcb.drc is write-host; its native mutating=false flag no longer contradicts it)."""
    for row in catalog.entries(mcp_server.PROFILES["all"]):
        effect = (catalog.declaration(row["kind"], row["name"]) or {}).get("effect")
        described = catalog.describe(row["name"], mcp_server.PROFILES["all"])
        assert effect and row["read_only"] == (effect == "read"), row["name"]
        assert (described["effect"], described["read_only"]) == (effect, row["read_only"]), row["name"]
        assert "mutating" not in described, row["name"]
    for row in mcp_server.search_reply({"limit": 100000, "include_hidden": True})["results"]:
        if row.get("members"):             # a pull/plan/apply set: read_only only when every member reads
            members = catalog.triad_members(row["name"], mcp_server.PROFILES["all"])
            assert row["read_only"] == all(catalog.describe(name, mcp_server.PROFILES["all"])["read_only"]
                                           for name in members), row["name"]
    drc = catalog.describe("pcb.drc", mcp_server.PROFILES["all"])
    assert (drc["effect"], drc["read_only"]) == ("write-host", False)


def test_reuse_apply_is_an_mcp_write_design_verb_refused_read_only_and_restricted(tmp_path, monkeypatch):
    """Ruling 2026-12-09: reuse apply reaches MCP as a write-design verb; read-only and restricted mode refuse it
    (restricted: the user's step, with the CLI command to run); full mode allows it."""
    monkeypatch.chdir(tmp_path)
    for name in ("p.json", "b.json"):
        (tmp_path / name).write_text("{}", encoding="utf-8")
    params = {"plan": "p.json", "book": "b.json", "pcb": "C:\\W\\T.PcbDoc", "project": "C:\\W\\T.PrjPcb"}
    assert catalog.declaration("verb", "reuse apply")["effect"] == "write-design"
    assert not catalog.VERBS["reuse apply"]
    assert isinstance(catalog.authorize(catalog.Call("verb", "reuse apply", params), "full"), catalog.Allowed)
    for mode in ("read-only", "restricted"):
        refusal = catalog.authorize(catalog.Call("verb", "reuse apply", params), mode)
        assert isinstance(refusal, catalog.Refusal), mode
    assert "etch reuse apply" in catalog.HUMAN_ONLY["reuse apply"]
    etch_cli.build_parser().parse_args(["reuse", "apply", "p.json", "--pcb", "T.PcbDoc", "--project", "T.PrjPcb",
                                        "--book", "b.json"])


def test_status_input_is_the_offline_drift_report_like_etch_status_input_path(monkeypatch, tmp_path, capsys):
    from etch_for_altium import dotnet_core
    seen = {}
    monkeypatch.setattr(dotnet_core, "project_status",
                        lambda source, output, cached_only=False: seen.update(src=source, cached=cached_only) or {"status": "clean"})
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: pytest.fail("offline status must not reach the host"))
    source = tmp_path / "in.json"
    source.write_text("{}", encoding="utf-8")
    assert etch_cli.main(["status", "--input", str(source), "--cached-only"]) == 0
    assert seen["cached"] is True and json.loads(capsys.readouterr().out) == {"status": "clean"}
    assert etch_cli.main(["status", "--cached-only"]) == 2          # offline flags need --input


#: CLI flags with no MCP param on the direct tool, one reason each. A new CLI flag must reach the
#: MCP schema or be added here with a reason; delete entries as they close.
_VERB_ROUTE = "declared on the twin verb or its sub-verb: reachable with this name through etch_exec; the direct tool keeps the common subset"
_METAVAR = "the metavar of a CLI flag whose value is an MCP param (or a twin verb param) under another name"
_SPELLING_R = "same value under another spelling (positional selector of the tool's action/mode param)"
_SUBVERB = "the CLI sub-verb selector; the MCP tool is that sub-verb itself"
_TEST_ONLY = "fault injection for tests (hidden flag); refused on every MCP route"
REVERSE_BASELINE: dict[str, dict[str, str]] = {
    'etch_actions': {'live': _VERB_ROUTE},  # CAPS-LIVE1: host list; the direct tool stays offline
    'etch_apply_copper': {'no_drc': _NEGATED},
    'etch_board': {'overwrite_host': _VERB_ROUTE, 'fault_after': _TEST_ONLY},  # POURCONV1: board place --fault-after
    'etch_state': {'discard': _SPELLING, 'status': _SPELLING},  # STATERESTORE2: MCP mode=status|discard
    'etch_clean': {'older_than': _VERB_ROUTE},
    'etch_copper_check': {'board': 'PLANEAUTO1B: CLI host read of the complete routing context; the MCP twin stays offline (files only)'},
    'etch_code': {'info': 'in-script etch_api.session.info() (a CLI session outlives the process, so it is also a flag)',
                  'reset': 'in-script etch_api.session.reset() (CLI: also forgets a session without running a script)'},
    'etch_convergence_apply': {'fault_before_member': _TEST_ONLY},
    'etch_describe': {'schema': 'CLI shorthand for sections ["schema"] (typed JSON Schemas only)',
                      'stub': 'CLI shorthand of sections=["stub"] (prints the stub text instead of JSON)'},
    'etch_design_review_queue': {'render_result': _VERB_ROUTE},
    'etch_dialog': {'dialog_action': _SPELLING_R},
    'etch_diff': {'against': _VERB_ROUTE, 'limit': _VERB_ROUTE, 'review': _VERB_ROUTE, 'review_size': _VERB_ROUTE},
    'etch_eco': {'deny_kind': _VERB_ROUTE, 'overwrite_host': _VERB_ROUTE},
    'etch_export': {'no_cache': _VERB_ROUTE},
    'etch_ipc': {'pad_shape': _VERB_ROUTE},
    'etch_job': {'cancel': _VERB_ROUTE, 'job_timeout': _VERB_ROUTE, 'wait': _VERB_ROUTE,
                 'reply_inline': 'CLI print only: MCP replies keep the 32 KiB cap and page result_file (BATCH-FIX1)'},
    'etch_mcad': {'no_step': _VERB_ROUTE, 'overwrite_host': _VERB_ROUTE, 'vias': _VERB_ROUTE},
    'etch_open': {'no_compile': _VERB_ROUTE},
    'etch_outputs': {'strict_outputs': _VERB_ROUTE},
    'etch_plan': {'assets': _VERB_ROUTE, 'desired_positional': _VERB_ROUTE, 'no_restamp': _VERB_ROUTE, 'overwrite_host': _VERB_ROUTE, 'release': _VERB_ROUTE},
    'etch_pull': {'reply_inline': 'CLI print only: MCP replies keep the 32 KiB cap and page result_file (BATCH-FIX1)'},
    'etch_project_complete': {'overwrite_host': _VERB_ROUTE, 'overwrite_local': _VERB_ROUTE, 'project': _VERB_ROUTE, 'project_mode': _SUBVERB},
    'etch_project_pull': {'footprint_library': _VERB_ROUTE, 'outjob_template': _VERB_ROUTE, 'overwrite_host': _VERB_ROUTE, 'pcb_template': _VERB_ROUTE,
                          'prjpcb': _VERB_ROUTE, 'project_mode': _SUBVERB},
    'etch_query': {'mirror_join': _VERB_ROUTE},
    'etch_render': {'camera_distance': _VERB_ROUTE, 'camera_fov': _VERB_ROUTE, 'release': _VERB_ROUTE},
    'etch_selection': {'selection_id': _VERB_ROUTE},
    'etch_sheets': {'allow_warning': _VERB_ROUTE, 'items': _VERB_ROUTE, 'overwrite_host': _VERB_ROUTE, 'sheets_mode': _SPELLING_R},
    'etch_show': {'drc_result': _VERB_ROUTE, 'index': _VERB_ROUTE},
    'etch_spatial': {'allow_stale_pour_rows': _VERB_ROUTE, 'allow_violations': _VERB_ROUTE, 'angles': _VERB_ROUTE, 'annotations': _VERB_ROUTE, 'area_nm': _VERB_ROUTE, 'component': _VERB_ROUTE, 'count': _VERB_ROUTE, 'drawing_profile': _VERB_ROUTE, 'dry_run': _VERB_ROUTE, 'end_nm': _VERB_ROUTE, 'include': _VERB_ROUTE, 'include_pours': _VERB_ROUTE, 'input': _VERB_ROUTE, 'layer': _VERB_ROUTE, 'max_bands': _VERB_ROUTE, 'max_escape_nm': _VERB_ROUTE, 'max_rows': _VERB_ROUTE, 'net_class': _VERB_ROUTE, 'no_drc': _VERB_ROUTE, 'no_quality': _VERB_ROUTE, 'no_repour': _VERB_ROUTE, 'out': _VERB_ROUTE, 'pad': _VERB_ROUTE, 'pads': _VERB_ROUTE, 'pairs': _VERB_ROUTE, 'paths': _VERB_ROUTE, 'pcb': _VERB_ROUTE, 'plan': _VERB_ROUTE, 'plan_out': _VERB_ROUTE, 'prefix': _VERB_ROUTE, 'project': _VERB_ROUTE, 'repour_all': _VERB_ROUTE, 'replace': _VERB_ROUTE, 'route_mode': _VERB_ROUTE, 'search_nm': _VERB_ROUTE, 'spec': _VERB_ROUTE, 'start_nm': _VERB_ROUTE, 'step_nm': _VERB_ROUTE, 'stitch_mode': _VERB_ROUTE, 'tented': _VERB_ROUTE, 'via_nm': _VERB_ROUTE, 'width_nm': _VERB_ROUTE},
    'etch_spice': {'out': _VERB_ROUTE, 'port': _VERB_ROUTE, 'sheet': _VERB_ROUTE},
    'etch_summary': {'no_erc': _VERB_ROUTE},
    'etch_trace': {'net': _VERB_ROUTE, 'part': _VERB_ROUTE},
    'etch_view': {'no_cache': _VERB_ROUTE, 'operands': _VERB_ROUTE},
}


def test_every_cli_flag_of_a_twin_is_an_mcp_param_or_listed():
    found = {tool: set(names) for tool, names in surface.reverse_gaps().items()}
    new = {tool: sorted(names - set(REVERSE_BASELINE.get(tool, {}))) for tool, names in found.items()}
    stale = {tool: sorted(set(names) - found.get(tool, set())) for tool, names in REVERSE_BASELINE.items()}
    assert not {k: v for k, v in new.items() if v}, "CLI flags without an MCP param (add it or list it)"
    assert not {k: v for k, v in stale.items() if v}, "closed reverse gaps still listed (delete them)"


def test_a_cli_param_matches_by_dest_long_flag_or_positional_metavar_never_by_an_option_metavar():
    """One param is one argparse action: `--older-than DAYS` is the param older_than, not a param `days`."""
    import argparse
    parser = argparse.ArgumentParser()
    parser.add_argument("inputs", metavar="CSV", nargs="+")
    parser.add_argument("--older-than", type=int, metavar="DAYS")
    parser.add_argument("--budget-bytes", dest="budget", metavar="KEY[,KEY]")
    assert dict(surface.params(parser)[1:]) == {"inputs": {"inputs", "csv"}, "older_than": {"older_than"},
                                                 "budget": {"budget", "budget_bytes"}}
    assert surface.norm("PROJECT|TARGET") == "project_target" and surface.norm("X1,Y1,X2,Y2") == "x1_y1_x2_y2"


def test_every_verb_route_reason_is_true():
    """A _VERB_ROUTE entry names a flag the twin verb (or one of its sub-verbs) really declares."""
    for tool, flags in REVERSE_BASELINE.items():
        verb = surface.twin(tool)
        for flag in (flag for flag, reason in flags.items() if reason == _VERB_ROUTE):
            assert any((name == verb or name.startswith(verb + " ")) and flag in decl.get("params", {})
                       for name, decl in catalog.caps.VERBS.items()), (tool, flag)


def test_mcp_apply_takes_the_cli_release_no_restamp_and_full_flags(monkeypatch):
    from etch_for_altium import etch_ops
    seen = {}
    monkeypatch.setattr(etch_ops, "apply_library", lambda *a, **k: seen.update(k) or ({"status": "clean"}, [], 0))
    mcp_server._daily_apply(Mock(), {"library": "a.PcbLib", "desired": "d.json", "release": True, "no_restamp": True,
                                     "full": True, "options": {"x": 1}}, lambda line: None)
    assert (seen["release"], seen["no_restamp"], seen["full"], seen["options"]) == (True, True, True, {"x": 1})


def _literal_properties():
    """(tool, param, literal value node) of every daily/hybrid tool literal in mcp_server's source."""
    import ast
    import inspect
    tree, seen = ast.parse(inspect.getsource(mcp_server)), set()
    for stmt in tree.body:
        if isinstance(stmt, ast.Assign) and isinstance(stmt.value, ast.List) and \
                stmt.targets[0].id in ("DAILY_TOOLS", "HYBRID_TOOLS") and stmt.targets[0].id not in seen:
            seen.add(stmt.targets[0].id)
            for tool in stmt.value.elts:
                fields = dict(zip([key.value for key in tool.keys], tool.values))
                call = fields.get("inputSchema")
                if isinstance(call, ast.Call) and call.args and isinstance(call.args[0], ast.Dict):
                    for key, value in zip(call.args[0].keys, call.args[0].values):
                        yield fields["name"].value, key.value, value
    assert seen == {"DAILY_TOOLS", "HYBRID_TOOLS"}


def _cli_action(tool: str, param: str):
    path = surface.twin(tool)
    if path is None or param in cli_schema.MCP_SHAPE.get(tool, {}):
        return None
    return next((a for a in cli_schema.actions(surface.node(path)) if cli_schema.matches(param, cli_schema.spellings(a))), None)


def test_daily_and_hybrid_param_types_have_one_source_the_cli_argparse():
    """A CLI-backed param of a direct tool carries no hand type (type/items/enum come from argparse); a hand type
    there would be dead and drift from the CLI."""
    import ast
    typed = []
    for tool, param, value in _literal_properties():
        if _cli_action(tool, param) is None:
            continue
        keys = set(getattr(mcp_server, value.id)) if isinstance(value, ast.Name) else \
            {k.value for k in value.keys if isinstance(k, ast.Constant)} if isinstance(value, ast.Dict) else {"type"}
        if keys & set(cli_schema._TYPE_KEYS):
            typed.append((tool, param))
    assert not typed, "hand-typed CLI-backed params (drop the type; argparse is the source)"
    for profile in (mcp_server.HYBRID_TOOLS, mcp_server.DAILY_TOOLS):
        for tool in profile:
            for param, spec in tool["inputSchema"].get("properties", {}).items():
                action = _cli_action(tool["name"], param)
                if action is not None:
                    assert {k: v for k, v in spec.items() if k in cli_schema._TYPE_KEYS} == cli_schema.derive(action)


def test_every_mcp_shape_exception_is_real():
    """An MCP_SHAPE entry names a CLI-backed direct-tool param whose MCP shape really differs from the CLI value."""
    served = {(tool["name"], param): spec for profile in (mcp_server.HYBRID_TOOLS, mcp_server.DAILY_TOOLS)
              for tool in profile for param, spec in tool["inputSchema"].get("properties", {}).items()}
    for tool, listed in cli_schema.MCP_SHAPE.items():
        for param in listed:
            spec = served[(tool, param)]
            action = next(a for a in cli_schema.actions(surface.node(surface.twin(tool)))
                          if cli_schema.matches(param, cli_schema.spellings(a)))
            assert {k: v for k, v in spec.items() if k in cli_schema._TYPE_KEYS} != cli_schema.derive(action), (tool, param)


def test_derive_maps_argparse_actions_to_json_schema_types():
    import argparse
    parser = argparse.ArgumentParser()
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--limit", type=int)
    parser.add_argument("--only", action="append", choices=("a", "b"))
    parser.add_argument("inputs", nargs="+")
    parser.add_argument("--mode", choices=("x", "y"))
    assert [cli_schema.derive(a) for a in cli_schema.actions(parser)[1:]] == [
        {"type": "boolean"}, {"type": "integer"}, {"type": "array", "items": {"enum": ["a", "b"]}},
        {"type": "array", "items": {"type": "string"}}, {"enum": ["x", "y"]}]


def test_describe_batch_and_sections_are_the_same_json_on_both_surfaces(capsys):
    """names=[...] (CLI: several positionals) and sections=[...] (CLI: --sections) give one reply; an unknown name
    is an error entry, the others still come back; a triad row name describes its members."""
    names = ["pcb.query", "sync", "etch_pull"]
    cli = _cli_text(["describe", *names, "--sections", "params", "example", "--verbose", "--json"], capsys)
    mcp = _mcp_text("etch_describe", {"names": names, "sections": ["params", "example"], "verbose": True})
    assert cli == mcp
    value = json.loads(mcp)
    assert value["count"] == 3 and [row["name"] for row in value["results"]] == names
    assert all(set(row) <= {"name", "kind", "read_only", "effect", "params", "example", "sections_absent"}
               for row in value["results"])
    mixed = mcp_server.describe_reply({"names": ["pcb.query", "zz.nope"]})
    assert mixed["results"][1]["error"]["code"] in ("UNKNOWN_NAME", "UNDECLARED") and "params" in mixed["results"][0]
    triad = mcp_server.describe_reply({"name": "design.pcb"})
    assert triad["members"] == ["design.pcb.pull", "design.pcb.plan", "design.pcb.apply"]


def test_verbose_describe_stays_near_4kb_and_names_what_it_left_out():
    """A verbose entry over the cap drops its largest sections (omitted + a sections= hint); sections= returns one."""
    sizes = {}
    for row in catalog.entries(mcp_server.PROFILES["all"]):
        value = mcp_server.describe_reply({"name": row["name"], "verbose": True})
        sizes[row["name"]] = len(json.dumps(value, separators=(",", ":")).encode())
        if "sections=" in str(value.get("more", "")):
            again = mcp_server.describe_reply({"name": row["name"], "sections": [value["omitted"][0]]})
            assert value["omitted"][0] in again or "sections_absent" in again, row["name"]
    over = {name: size for name, size in sizes.items() if size > mcp_server.DESCRIBE_VERBOSE_CAP + 1024}
    assert not over, over


def test_short_describe_and_search_texts_fit_120_chars():
    """Descriptions, summaries and param help in search rows and the short describe stay within 120 chars; the
    full texts (and guarantees) come with verbose."""
    long = []
    for row in mcp_server.search_reply({"limit": 100000, "include_hidden": True})["results"]:
        long += [row["name"]] if len(row["summary"]) > mcp_server.SHORT_TEXT_CHARS else []
    for row in catalog.entries(mcp_server.PROFILES["all"]) + [{"name": "etch_open"}, {"name": "etch_check"}]:
        value = mcp_server.describe_reply({"name": row["name"]})
        texts = [value.get("description"), value.get("summary")]
        params = value.get("params") or []
        texts += [item.get("help") or item.get("description") for item in
                  (params if isinstance(params, list) else params.values()) if isinstance(item, dict)]
        long += [row["name"] for text in texts if isinstance(text, str) and len(text) > mcp_server.SHORT_TEXT_CHARS]
        assert "guarantees" not in value, row["name"]
    assert not long, sorted(set(long))


def test_describe_stub_is_the_same_json_on_both_surfaces_and_the_text_view_prints_the_stub(capsys):
    """`etch describe <name> --stub --json` == etch_describe sections=["stub"]; without --json only the stub text."""
    cli = _cli_text(["describe", "altium.selection.get", "pcb.query", "--stub", "--json"], capsys)
    mcp = _mcp_text("etch_describe", {"names": ["altium.selection.get", "pcb.query"], "sections": ["stub"]})
    assert cli == mcp
    rows = json.loads(mcp)["results"]
    assert rows[0]["stub"].startswith("# altium.selection.get  effect=read\ndef altium_selection_get(*, ")
    assert etch_cli.main(["describe", "altium.selection.get", "--stub"]) == 0
    assert capsys.readouterr().out.strip() == rows[0]["stub"].strip()


PLAN_ID = "pl-pcb-20261209T061500-0a1b2c3d"


@pytest.mark.parametrize("tool, path, params", [
    ("etch_apply", "apply", {"plan_id", "strict"}), ("etch_plan", "release plan", {"strict"}),
    ("etch_review_plan", "release review-plan", {"plan_id"}),
])
def test_plan_handle_params_are_on_both_surfaces(tool, path, params):
    mcp = next(t for t in mcp_server.TOOLS if t["name"] == tool)["inputSchema"]
    assert params <= set(mcp["properties"]) and not params & set(mcp.get("required", ())), tool
    assert params <= surface.names(surface.node(path)), path


@pytest.mark.parametrize("argv, method, args, kwargs", [
    (["release", "apply", "--plan-id", PLAN_ID, "--strict"], "apply_plan_id", (PLAN_ID,), {"strict": True}),
    (["release", "apply", "--plan-id", PLAN_ID, "--approval", "C:\\a.json"], "apply_plan_id", (PLAN_ID,),
     {"approval_path": "C:\\a.json"}),
    (["apply", "--plan-id", PLAN_ID], "apply_plan_id", (PLAN_ID,), {}),
    (["release", "review-plan", "--plan-id", PLAN_ID, "--review", "C:\\r.json"], "review_plan_id", (PLAN_ID,),
     {"review_path": "C:\\r.json"}),
])
def test_cli_plan_id_routes_to_the_stored_plan(monkeypatch, capsys, argv, method, args, kwargs):
    bridge = Mock()
    getattr(bridge, method).return_value = {"status": "ok", "plan_id": PLAN_ID}
    monkeypatch.setattr(etch_cli, "_bridge", lambda _args: bridge)
    assert etch_cli.main(argv) == 0
    getattr(bridge, method).assert_called_once_with(*args, **kwargs)
    assert PLAN_ID in capsys.readouterr().out


def test_cli_without_plan_id_keeps_the_classic_required_flags(monkeypatch, capsys):
    monkeypatch.setattr(etch_cli, "_bridge", lambda _args: Mock())
    assert etch_cli.main(["release", "review-plan", "C:\\p.json"]) != 0
    assert "--review required without --plan-id" in capsys.readouterr().err + capsys.readouterr().out


def test_release_plan_strict_reaches_the_plan_call(monkeypatch, tmp_path):
    desired = tmp_path / "d.json"
    desired.write_text("{}", encoding="utf-8")
    bridge = Mock()
    bridge.plan_design_pcb.return_value = {"plan_id": PLAN_ID}
    monkeypatch.setattr(etch_cli, "_bridge", lambda _args: bridge)
    assert etch_cli.main(["release", "plan", "C:\\b.PcbDoc", str(desired), "--strict"]) == 0
    assert bridge.plan_design_pcb.call_args.kwargs == {"strict": True}


@pytest.mark.parametrize("tool, arguments, method, kwargs", [
    ("etch_apply", {"plan_id": PLAN_ID, "strict": True}, "apply_plan_id", {"strict": True}),
    ("etch_review_plan", {"plan_id": PLAN_ID, "review_path": "C:\\r.json"}, "review_plan_id", {"review_path": "C:\\r.json"}),
])
def test_mcp_plan_id_routes_to_the_stored_plan(tool, arguments, method, kwargs):
    bridge = Mock()
    handler = {"etch_apply": mcp_server._etch_apply, "etch_review": mcp_server._etch_review,
               "etch_review_plan": mcp_server._etch_review_plan}[tool]
    handler(bridge, arguments)
    getattr(bridge, method).assert_called_once_with(PLAN_ID, **kwargs)
    with pytest.raises(ValueError, match="required without plan_id"):
        handler(Mock(), {})


def test_spice_dialect_choices_cover_every_dialect_and_alias():
    from etch_for_altium import etch_circuit
    assert set(etch_circuit.DIALECT_CHOICES) == {*etch_circuit.DIALECTS, *etch_circuit.DIALECT_ALIASES}

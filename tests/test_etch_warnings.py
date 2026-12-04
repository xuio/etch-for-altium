"""Recheck N9: long warnings once per scope then a short code; clearance summarises; island:/class: selectors."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_cli, etch_spatial as sp, etch_warnings
from test_etch_spatial import bare, pad, track

LONG = "WARNING: snapshot abc was taken without 2 missing project libraries (" + "x" * 300 + "); data may be incomplete"


def test_long_warning_full_once_per_scope_then_a_short_code(tmp_path):
    first = etch_warnings.compact([LONG, "short one"], scope="abc", state_dir=tmp_path)
    code = etch_warnings.code_for(LONG)
    assert first[0].startswith(LONG) and code in first[0] and first[1] == "short one"
    again = etch_warnings.compact([LONG, "short one"], scope="abc", state_dir=tmp_path)
    assert len(again[0]) < 200 and code in again[0] and "describe-warning" in again[0] and code.startswith("SNAP-LIBS-")
    assert etch_warnings.compact([LONG], scope="other", state_dir=tmp_path)[0].startswith(LONG)   # new scope: full
    assert etch_warnings.compact([LONG], scope="abc", state_dir=tmp_path, verbose=True) == [LONG]
    assert etch_warnings.describe(code, tmp_path) == LONG
    assert etch_warnings.describe("../../etc", tmp_path) is None
    assert etch_warnings.compact([LONG], scope="abc", state_dir=None) == [LONG]               # no state: never dropped


def test_describe_warning_cli(tmp_path, monkeypatch, capsys):
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path))
    etch_warnings.compact([LONG], scope="abc", state_dir=tmp_path)
    code = etch_warnings.code_for(LONG)
    assert etch_cli.main(["describe-warning", code]) == 0 and capsys.readouterr().out.strip() == LONG
    assert etch_cli.main(["describe-warning", "SNAP-LIBS-000000"]) == 2
    assert "UNKNOWN_WARNING" in capsys.readouterr().err


def _two_island_design():
    comp = {"comment": "", "description": "", "library_reference": "", "footprint": "", "fitted": True, "parameters": {}}
    return {"components": {"R1": {**comp, "parameters": {"Value": "10k"}}, "C1": {**comp, "parameters": {"Value": "1n"}},
                           "R2": {**comp, "parameters": {"Value": "0R"}}},
            "nets": {"GND": ["R1.1", "C1.1"], "SIG": ["R1.2"], "HV": ["C1.2", "R2.1"], "HV_GND": ["R2.2"]},
            "classes": {"pcb": [{"kind": 0, "name": "Mains", "members": ["HV", "HV_GND"]},
                                {"kind": 1, "name": "Parts", "members": ["R1"]}]}}


def _geometry():
    g = bare()
    g["pads"] = [pad("R1", "1", "GND", 0, 0), pad("R1", "2", "SIG", 2, 0), pad("C1", "1", "GND", 0, 5),
                 pad("C1", "2", "HV", 3, 5), pad("R2", "1", "HV", 6, 5), pad("R2", "2", "HV_GND", 8, 5)]
    g["tracks"] = [track("t", "HV", "Top Layer", (3, 5), (6, 5))]
    return g


def test_clearance_island_and_class_selectors_and_summary():
    design = _two_island_design()
    by_island = sp.clearance(_geometry(), "island:HV", "island:GND", design=design)
    by_class = sp.clearance(_geometry(), "class:mains", "GND,SIG", design=design)
    assert by_island["from_nets_count"] == 2 and sorted(by_island["from_nets"]) == ["HV", "HV_GND"]
    assert by_island["per_layer"] == by_class["per_layer"] and by_island["query"]["from"] == "island:HV"
    assert by_class["selectors"][0]["classes"] == ["Mains"]
    with pytest.raises(sp.SpatialError, match="need the design export"):
        sp.clearance(_geometry(), "island:HV", "GND")
    with pytest.raises(sp.SpatialError, match="no PCB net class"):
        sp.clearance(_geometry(), "class:Parts", "GND", design=design)


def test_clearance_does_not_echo_a_long_pasted_net_list():
    g = bare()
    names = [f"NET_{i:03d}" for i in range(114)]
    g["pads"] = [pad(f"U{i}", "1", n, i * 2.0, 0) for i, n in enumerate(names)] + [pad("J1", "1", "GND", 0, 10)]
    value = sp.clearance(g, ",".join(names), "GND")
    assert value["from_nets_count"] == 114 and len(value["from_nets"]) == sp.NETS_SHOWN
    assert len(json.dumps(value["query"])) < 250 and "(114 names)" in value["query"]["from"]


def test_cli_state_expires_and_mcp_session_is_per_process(tmp_path):
    t0 = 1_000_000.0
    assert etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, now=t0)[0].startswith(LONG)
    assert "describe-warning" in etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, now=t0 + 60)[0]
    later = t0 + etch_warnings.CLI_SESSION_S + 1                                          # a new CLI session
    assert etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, now=later)[0].startswith(LONG)
    first, second = etch_warnings.Session(), etch_warnings.Session()
    assert etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, session=first)[0].startswith(LONG)
    assert "describe-warning" in etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, session=first)[0]
    assert etch_warnings.compact([LONG], scope="s", state_dir=tmp_path, session=second)[0].startswith(LONG)
    assert etch_warnings.describe(etch_warnings.code_for(LONG), None, session=first) == LONG


def test_mcp_describe_warning_tool_and_design_warnings_are_returned(monkeypatch):
    from etch_for_altium import mcp_server
    monkeypatch.setattr(mcp_server, "WARNING_SESSION", etch_warnings.Session())
    etch_warnings.compact([LONG], scope="x", state_dir=None, session=mcp_server.WARNING_SESSION)
    code = etch_warnings.code_for(LONG)
    server = mcp_server.McpServer(object(), lambda: (_ for _ in ()).throw(AssertionError("host")), profile="all")
    reply = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                           "params": {"name": "etch_describe_warning", "arguments": {"code": code}}})
    assert json.loads(reply["result"]["content"][0]["text"])["text"] == LONG
    design = sp.Design(_two_island_design(), source="snapshot h1", pcb_sha256={"abc"}, warnings=[LONG])
    monkeypatch.setattr(sp, "load_design", lambda *a, **k: design)
    monkeypatch.setattr(sp, "load_geometry", lambda *a, **k: (_geometry(), {"source": "saved"}))
    value = mcp_server._daily_spatial(None, {"query": "clearance", "source": "g.json", "source_nets": ["island:HV"],
                                             "target_nets": ["GND"], "snapshot": "h1"}, lambda m: None)
    assert any(LONG in w for w in value["warnings"]) and "design_warnings" not in value


def test_selectors_match_exactly_report_settings_and_check_the_revision():
    design = _two_island_design()
    design["nets"]["D[0]"] = ["R1.3"]                       # island member with glob characters
    g = _geometry()
    g["pads"] += [pad("R1", "3", "D[0]", 1, 1), pad("U9", "1", "D0", 30, 30)]
    value = sp.clearance(g, "island:GND", "HV", design=sp.Design(design, source="snapshot h1", pcb_sha256={"abc"},
                                                                  r_bridge=2e6, rules_label="r.yaml"))
    nets = set(value["from_nets"])
    assert "D[0]" in nets and "D0" not in nets                 # exact, never fnmatch
    assert value["island_settings"] == {"r_bridge_ohm": 2e6, "rules": "r.yaml", "design": "snapshot h1"}
    assert value["status"] == "complete"
    other = sp.clearance(g, "island:GND", "HV", design=sp.Design(design, source="snapshot h2", pcb_sha256={"def"}))
    assert other["status"] == "indeterminate" and any("another revision" in r for r in other["indeterminate_reasons"])
    unknown = sp.clearance(g, "island:GND", "HV", design=design)
    assert any("cannot check" in w for w in unknown["warnings"])
    with pytest.raises(sp.SpatialError, match="no island"):
        sp.clearance(g, "island:NOPE", "HV", design=design)
    twin = {"components": {"C1": design["components"]["C1"]}, "nets": {"HV": ["C1.1"], "hv": ["C1.2"], "GND": []}}
    g2 = bare()
    g2["pads"] = [pad("C1", "1", "HV", 0, 0), pad("C1", "2", "hv", 5, 0)]
    with pytest.raises(sp.SpatialError, match="ambiguous"):
        sp.clearance(g2, "island:Hv", "hv", design=twin)

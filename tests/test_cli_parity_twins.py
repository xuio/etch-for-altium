"""CLI twins of MCP params closed in the parity audit: same params, same compact output."""
from __future__ import annotations

import json
from unittest.mock import Mock

from etch_for_altium import etch_cli, etch_daily, etch_islands, etch_live, etch_ops, mcp_server


def _first_json(text: str):
    return json.JSONDecoder().raw_decode(text[text.index("{"):])[0]


def _summary() -> dict:
    return {"passed": False, "compiled": True, "errors": 50, "warnings": 0,
            "messages": [{"text": f"m{n}", "severity": "error", "document": "a.SchDoc"} for n in range(50)],
            "drc": [{"pcb": "a.PcbDoc", "passed": False, "violations": 30, "by_rule": {"r": 30},
                     "rows": [{"rule": "r", "n": n} for n in range(30)]}]}


def _patch_check(monkeypatch):
    monkeypatch.setattr(etch_ops, "check", lambda *a, **k: _summary())
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: Mock())
    monkeypatch.setattr(etch_daily, "Stager", lambda *a, **k: Mock())
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: Mock())


def test_check_json_is_the_mcp_reply_compact_and_full(monkeypatch, capsys, tmp_path):
    _patch_check(monkeypatch)
    project = tmp_path / "p.PrjPcb"
    project.write_text("", encoding="utf-8")
    for cli, mcp in ((["--json"], {}), (["--json", "--limit", "5"], {"limit": 5}), (["--json", "--full"], {"full": True})):
        assert etch_cli.main(["check", str(project), *cli]) == 3
        printed = _first_json(capsys.readouterr().out)
        assert printed == mcp_server._daily_check(Mock(), {"project": str(project), **mcp}, Mock()), cli
    assert len(printed["messages"]) == 50 and "messages_truncated" not in printed
    compact = mcp_server.shape_check(_summary())
    assert len(compact["messages"]) == 40 and compact["messages_truncated"] == 10
    assert len(compact["drc"][0]["rows"]) == 20 and compact["message_count"] == 50


def test_show_violation_inline_or_file(monkeypatch, capsys, tmp_path):
    seen = []
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: Mock())
    monkeypatch.setattr(etch_live, "show_target", lambda document, **kw: seen.append(kw["violation"]) or {"t": 1})
    monkeypatch.setattr(etch_live, "show", lambda bridge, document, target, keep_open=False: {"shown": True})
    row = {"rule": "Clearance", "objects": ["a", "b"]}
    (tmp_path / "v.json").write_text(json.dumps(row), encoding="utf-8")
    for given in (json.dumps(row), str(tmp_path / "v.json")):
        assert etch_cli.main(["show", "C:/x/a.PcbDoc", "--violation", given]) == 0
    assert seen == [row, row]
    assert _first_json(capsys.readouterr().out) == {"shown": True}


def test_export_sections_matches_the_mcp_filter(monkeypatch, capsys, tmp_path):
    project = tmp_path / "p.PrjPcb"
    project.write_text("", encoding="utf-8")
    document = {"schema": "s", "version": 1, "components": [{"designator": "R1"}], "nets": [{"name": "GND"}], "bom": []}
    monkeypatch.delenv("ETCH_SNAPSHOT", raising=False)
    monkeypatch.setattr(etch_ops, "export", lambda *a, **k: document)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: Mock())
    monkeypatch.setattr(etch_daily, "Stager", lambda *a, **k: Mock())
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})
    etch_cli.main(["export", str(project), "--sections", "components", "--sections", "bom"])
    printed = _first_json(capsys.readouterr().out)
    assert printed == mcp_server.export_sections(document, ["components", "bom"])
    assert set(printed) == {"schema", "version", "components", "bom"}


def test_islands_sections_matches_the_mcp_filter(monkeypatch, capsys, tmp_path):
    (tmp_path / "x.json").write_text("{}", encoding="utf-8")
    report = {"schema": "s", "version": 1, "main_island": 0, "islands": [1], "barriers": [2], "warnings": [],
              "review": [{"ground_merge": True}, {"ground_merge": False}]}
    monkeypatch.setattr(etch_cli, "_load_export", lambda args, project: {})
    monkeypatch.setattr(etch_islands, "analyse", lambda *a, **k: report)
    assert etch_cli.main(["islands", str(tmp_path / "x.json"), "--json", "--sections", "islands"]) == 0
    printed = _first_json(capsys.readouterr().out)
    assert printed == mcp_server.island_sections(report, ["islands"])
    assert "barriers" not in printed and printed["review"] == [{"ground_merge": True}]


def test_digest_and_query_accept_the_mcp_param_names():
    parser = etch_cli.build_parser()
    args = parser.parse_args(["digest", "--report", "r", "--budget-bytes", "9", "--policy-path", "p", "--capture-directory", "c"])
    assert (args.budget, str(args.policy_file), str(args.capture_dir)) == (9, "p", "c")
    args = parser.parse_args(["query", "--report", "r", "--kind", "new-since", "--previous-report", "old"])
    assert args.previous == "old"

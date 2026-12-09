"""Legacy direct writers (IFACE D3 step 1): hidden from search by default, still callable with an ACTION_DEPRECATED
warning on MCP and `etch call` alike, and describe names the replacement."""
from __future__ import annotations

import json
from unittest.mock import Mock

import pytest

from etch_for_altium import etch_actions, etch_cli, etch_mcp_catalog as catalog
from etch_for_altium.mcp_server import PROFILES
from test_mcp_server import call, daily_server

LEGACY = ("outjob.apply", "variant.apply", "draftsman.apply", "library.plan")


def _rows():
    return {row["action"]: row for row in etch_actions.catalogue()}


def test_every_legacy_alias_has_a_promoted_replacement_in_the_catalogue():
    rows = _rows()
    assert set(catalog.LEGACY_ACTIONS) == set(LEGACY)
    for name, legacy in catalog.LEGACY_ACTIONS.items():
        assert name in rows, name                                      # the alias itself stays in the catalogue
        for step in (legacy["replacement"], legacy["then"]):
            assert str(rows[step]["maturity"]).startswith("available"), step
    # harness.apply has no plan/apply or IR replacement yet (the schematic IR route is D3 step 2): not hidden.
    assert "harness.apply" not in catalog.LEGACY_ACTIONS


def _names(value):
    out = set()
    for row in value["results"]:
        out.add(row["name"])
        out.update(f"{row['name']}.{member.split('(')[0]}" for member in row.get("members", []))
    return out


def test_search_hides_legacy_aliases_and_counts_them_by_reason():
    value = catalog.search(PROFILES["all"], "outjob", limit=1000)
    assert "outjob.apply" not in _names(value)
    assert value["hidden"]["legacy"] >= 1 and "include_legacy" in value["hidden_hint"]
    assert set(value["hidden"]) <= {"not_promoted", "overlay_absent", "legacy"}
    shown = catalog.search(PROFILES["all"], "outjob", limit=1000, include_legacy=True)
    assert "outjob.apply" in _names(shown) and "legacy" not in shown.get("hidden", {})
    row = next(row for row in shown["results"] if row["name"] == "outjob.apply")
    assert row["hidden"] == "legacy alias: use design.outjob.plan"
    every = catalog.search(PROFILES["all"], "outjob", limit=1000, include_hidden=True)
    assert "hidden" not in every and "outjob.apply" in _names(every)


def test_full_listing_counts_and_set_with_a_legacy_member():
    default = catalog.search(PROFILES["all"], None, limit=100000)
    legacy = catalog.search(PROFILES["all"], None, limit=100000, include_legacy=True)
    # outjob.apply is the only promoted alias outside a set; library.plan sits in the library plan/apply set and
    # variant.apply / draftsman.apply are not promoted (counted as not_promoted, also with include_legacy).
    assert default["hidden"]["legacy"] == 2 + 24      # + the old names of the promoted canonical renames
    assert default["count"] + 1 + 24 == legacy["count"]
    assert legacy["hidden"]["not_promoted"] == default["hidden"]["not_promoted"]
    # The full listing is cut by the reply cap (which rows fit depends on the loaded overlay), so look the
    # library rows up with a narrowed query.
    narrowed = catalog.search(PROFILES["all"], "library", limit=100000, include_legacy=True)
    library = next(row for row in narrowed["results"] if row["name"] == "library")
    assert library["hidden_members"] == {"plan": "legacy alias: use library.state.plan"}
    narrowed = catalog.search(PROFILES["all"], "library", limit=100000)
    plain = next(row for row in narrowed["results"] if row["name"] == "library.apply")
    assert "members" not in plain


def test_describe_names_the_replacement():
    value = catalog.describe("outjob.apply", PROFILES["all"])
    assert value["deprecated"] == {"replacement": "design.outjob.plan", "then": "design.outjob.apply",
                                   "removal": "next minor"}
    assert "deprecated" not in catalog.describe("design.outjob.apply", PROFILES["all"])


def _daily():
    daily = Mock()
    daily.job_warnings = []
    daily.call_job.side_effect = lambda action, params=None, idempotency_key=None: {
        "status": "succeeded", "result": {"ok": True}, "warnings": ["own: note"]}
    return daily


@pytest.mark.parametrize("tool", ["etch_call", "etch_exec"])
def test_mcp_call_of_a_legacy_alias_runs_and_warns(tool):
    daily = _daily()
    server, _ = daily_server(daily)
    arguments = {"action": "library.plan"} if tool == "etch_call" else {"name": "library.plan", "params": {}}
    value = call(server, tool, arguments)["value"]
    assert daily.call_job.call_args[0][0] == "library.plan"
    first = value["warnings"][0]
    assert first["code"] == "ACTION_DEPRECATED" and first["replacement"] == "library.state.plan"
    assert first["next"] == {"mcp": "etch_exec name=library.state.plan", "cli": "etch call library.state.plan"}
    assert "own: note" in value["warnings"]
    plain = call(server, "etch_call", {"action": "library.apply"})["value"]
    assert not any(isinstance(item, dict) for item in plain.get("warnings", []))


def test_etch_call_cli_warns_the_same_way(tmp_path, monkeypatch, capsys):
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    daily = _daily()
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: daily)
    code = etch_cli.main(["call", "outjob.apply", "--params", "{}"])
    captured = capsys.readouterr()
    assert code == 0
    job = json.loads(captured.out)
    assert job["warnings"][0] == catalog.deprecation_warning("outjob.apply")
    assert "ACTION_DEPRECATED" in captured.err and "design.outjob.plan" in captured.err


def test_cli_search_include_legacy(capsys):
    assert etch_cli.main(["search", "outjob", "--limit", "1000"]) == 0
    out = capsys.readouterr().out
    assert not any(line.startswith("outjob.apply") for line in out.splitlines())
    assert "3 legacy" in out and "--include-legacy" in out      # outjob.apply + the renamed outjob/design.mba names
    assert etch_cli.main(["search", "outjob", "--limit", "1000", "--include-legacy"]) == 0
    assert any(line.startswith("outjob.apply") for line in capsys.readouterr().out.splitlines())

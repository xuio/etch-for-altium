"""Product error codes instead of VALUEERROR, readback rollback causes, user-step commands and the doctor's
server proof row. Each test fails on the code before the fix."""
from __future__ import annotations

import io
import os
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import MagicMock, patch

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_mcp_catalog, etch_ops, etch_platform, mcp_server
from etch_for_altium.library_state import DESCRIPTION_WHITESPACE_REASON, plan, state_from_observed
from test_library_state import bundle, resource
from test_mcp_server import Recorder, call

NATIVE = Path(__file__).parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"


# --------------------------------------------------------------------------- product codes (no VALUEERROR)

def _code(excinfo) -> str:
    return etch_cli._error_code(excinfo.value)


def test_new_pcblib_without_template_is_template_required(tmp_path):
    with pytest.raises(ValueError) as raised:
        etch_daily.new_library(None, tmp_path / "x.PcbLib")
    assert _code(raised) == "TEMPLATE_REQUIRED" and "--template" in str(raised.value)


def test_fetch_without_a_host_copy_is_host_copy_not_found(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_daily, "slot_path", lambda settings, local: r"C:\Etch\work\_local\abc\x.PcbLib")
    stager = SimpleNamespace(settings=None, remote_sha256=lambda native: None)
    with pytest.raises(ValueError) as raised:
        etch_daily.fetch_library(stager, tmp_path / "x.PcbLib")
    assert _code(raised) == "HOST_COPY_NOT_FOUND"


@pytest.mark.parametrize("kind", ["../../.ssh", "IntLib", ""])
def test_bundle_library_kind_is_checked_without_assets(tmp_path, kind):
    desired = tmp_path / "desired.json"
    desired.write_text("{}")
    with pytest.raises(ValueError) as raised:
        etch_daily.find_asset_root({"library_kind": kind, "assets": []}, desired, None, None)
    assert _code(raised) == "LIBRARY_KIND_INVALID"
    assert etch_daily.find_asset_root({"library_kind": "PcbLib", "assets": []}, desired, None, None) is None
    assert etch_daily.find_asset_root({"assets": []}, desired, None, None) is None


def test_sheets_restore_without_pages_is_pages_required():
    with pytest.raises(ValueError) as raised:
        mcp_server._daily_sheets(None, {"mode": "restore", "project": r"C:\Etch\p\p.PrjPcb"}, lambda line: None)
    assert _code(raised) == "PAGES_REQUIRED" and "restore" in str(raised.value)


def test_pull_of_a_host_path_without_bundle_is_bundle_required(monkeypatch):
    monkeypatch.setenv("ETCH_ERRORS", "json")
    bridge = MagicMock()
    bridge.base_url = "http://127.0.0.1:8766"
    stdout, stderr = io.StringIO(), io.StringIO()
    with patch("etch_for_altium.etch_cli._bridge", return_value=bridge), redirect_stdout(stdout), redirect_stderr(stderr):
        code = etch_cli.main(["pull", r"C:\lib.PcbLib"])
    assert code == 2
    assert '"BUNDLE_REQUIRED"' in stderr.getvalue() and "VALUEERROR" not in stderr.getvalue()


def test_user_reachable_entry_points_raise_no_bare_value_error_at_the_fixed_sites():
    """The sites converted here stay converted (a bare ValueError reaches the user as VALUEERROR)."""
    root = Path(etch_daily.__file__).parent
    texts = {name: (root / name).read_text(encoding="utf-8") for name in ("etch_cli.py", "mcp_server.py", "etch_daily.py")}
    for name, needle in (("etch_daily.py", "a new PcbLib needs --template"), ("etch_daily.py", "no host working copy"),
                         ("etch_daily.py", "library_kind must be one of"), ("etch_cli.py", "needs --bundle"),
                         ("mcp_server.py", "needs pages"), ("etch_cli.py", "etch evidence check requires")):
        line = next(line for line in texts[name].splitlines() if needle in line)
        assert "ValueError(" not in line and "VALUEERROR" not in line, (name, line)


# --------------------------------------------------------------------------- readback rollback and plan whitespace

def _described(description: str) -> dict:
    row = resource()
    row["spec"]["description"] = description
    return row


@pytest.mark.parametrize("description", [" it2", "it2 ", "it2\t"])
def test_plan_blocks_a_description_altium_would_trim(description):
    observed = bundle([_described("old")])
    result = plan(bundle([_described(description)]), observed, state_from_observed(observed, lineage="t"))
    assert [op["action"] for op in result["operations"]] == ["blocked"]
    assert result["operations"][0]["reason"] == DESCRIPTION_WHITESPACE_REASON
    created = plan(bundle([_described(description)]), bundle([]))
    assert [op["action"] for op in created["operations"]] == ["blocked"]


def test_plan_keeps_an_unchanged_or_trimmed_description():
    observed = bundle([_described(" kept")])
    row = _described(" kept")
    row["spec"]["width_pm"] = 101
    changed = bundle([row])
    assert [op["action"] for op in plan(changed, observed, state_from_observed(observed, lineage="t"))["operations"]] == ["update"]
    trimmed = plan(bundle([_described("it2 description")]), bundle([_described("old")]),
                   state_from_observed(bundle([_described("old")]), lineage="t"))
    assert [op["action"] for op in trimmed["operations"]] == ["update"]


def test_native_planner_blocks_the_same_descriptions():
    source = (NATIVE / "LibraryStateActions.cs").read_text(encoding="utf-8")
    assert "description != description.Trim(DescriptionTrim)" in source
    assert DESCRIPTION_WHITESPACE_REASON in source
    assert "[' ', '\\t', '\\r', '\\n']" in source and repr(" \t\r\n")[1:-1] in Path(
        etch_daily.__file__).with_name("library_state.py").read_text(encoding="utf-8")


def test_readback_rollback_names_the_inner_code_and_field():
    mutation = (NATIVE / "LibraryMutationActions.cs").read_text(encoding="utf-8")
    state = (NATIVE / "LibraryStateActions.cs").read_text(encoding="utf-8")
    # The readback mismatch says which footprint and field, not only the footprint name.
    assert '"LIBRARY_COMPONENT_PROPERTY_MISMATCH", operation.Name,' not in mutation
    assert 'field = "description"' in mutation
    # The native rollback message carries the inner code; the library-state rollback lifts it to the top.
    assert 'with {applyCode} ({applyError.Message})' in mutation
    assert "apply_code = rootCode" in state and "field = rootField" in state


# --------------------------------------------------------------------------- user-step commands

@pytest.mark.usefixtures("restricted_mcp")
def test_restricted_upload_overwrite_names_a_command(monkeypatch):
    recorder = Recorder(monkeypatch, profile="all")
    result = call(recorder.server, "etch_upload_artifact",
                  {"source": "a.json", "native_path": r"C:\Etch\work\a.json", "overwrite": True})
    value = result["value"]
    assert value["error"]["code"] == "USER_STEP"
    assert value["command"].startswith("cmd /c copy /Y ") and value["command"].endswith('"C:\\Etch\\work\\a.json"')


def test_clean_force_user_step_names_a_command():
    assert etch_mcp_catalog.human_command_for("etch_clean", None, "clean-force") == "etch clean --yes --force"


@pytest.mark.parametrize("windows", [True, False])
def test_user_step_commands_quote_for_the_client_shell(monkeypatch, windows):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: windows)
    value = etch_mcp_catalog.risk_stop({"status": "blocked", "reason": "electrical-risk approval required"},
                                       r"C:\Etch\my lib\a.PcbLib", r"C:\Etch\desired.json")
    if windows:
        assert value["command"] == r'etch apply "C:\Etch\my lib\a.PcbLib" C:\Etch\desired.json'
        assert "'" not in value["command"]
    else:
        assert value["command"] == "etch apply 'C:\\Etch\\my lib\\a.PcbLib' 'C:\\Etch\\desired.json'"


def test_windows_quoting_doubles_embedded_quotes_and_quotes_shell_characters(monkeypatch):
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)
    assert etch_platform.quote_arg("") == '""'
    assert etch_platform.quote_arg(r"C:\a\b.json") == r"C:\a\b.json"
    assert etch_platform.quote_arg('{"a": 1}') == '"{""a"": 1}"'
    assert etch_platform.quote_arg("a&b") == '"a&b"'
    assert etch_platform.command_line(["apply", "x y"]) == 'apply "x y"'


# --------------------------------------------------------------------------- doctor: server proof row

def test_doctor_has_a_server_proof_row_when_tls_proves_the_listener():
    rows = []
    settings = SimpleNamespace(url="https://127.0.0.1:8766", ca_file=os.devnull)
    result = etch_ops.server_proof_row(lambda: pytest.fail("no bridge needed"), settings,
                                       lambda status, check, detail, hint="": rows.append((status, check, detail)))
    assert result is None
    assert rows and rows[0][0] == "ok" and rows[0][1] == "server proof" and "not needed" in rows[0][2]

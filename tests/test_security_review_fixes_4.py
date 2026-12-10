"""Fixes from the fourth security confirmation and the queued follow-ups.

Each test is the review's attack (or a lint that keeps the fix in place) and fails on the code before the fix.
"""
from __future__ import annotations

import io
import json
import os
import re
from pathlib import Path
from types import SimpleNamespace

import pytest

from etch_for_altium import etch_daily, etch_mcp_catalog, etch_ops, mcp_server
from etch_for_altium.etch_cli_ux import ErrorFormat
from etch_for_altium.etch_mcp_catalog import PolicyRefusal
from providerdata_cli import run_json

ROOT = Path(__file__).parents[1]
SRC = ROOT / "src" / "etch_for_altium"
NATIVE = ROOT / "native" / "managed-plugin" / "src"


@pytest.fixture
def roots(monkeypatch, tmp_path):
    artifacts = tmp_path / "artifacts"
    artifacts.mkdir()
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: os.path.realpath(artifacts))
    project = tmp_path / "home" / "proj"
    project.mkdir(parents=True)
    monkeypatch.chdir(project)
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    return project, tmp_path / "home"


# --------------------------------------------------------------------------- A1: find_asset_root traversal

def _bundle(kind, path="id_rsa"):
    return {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": kind, "assets": [{"path": path}]}


@pytest.mark.parametrize("kind", ["../../.ssh", "/home/alice/.ssh", "../secret", "PcbLib/../../x", "IntLib"])
def test_library_kind_outside_pcblib_schlib_is_refused(roots, kind):
    project, home = roots
    (home / ".ssh").mkdir()
    (home / ".ssh" / "id_rsa").write_text("secret")
    desired = project / "desired.json"
    desired.write_text("{}")
    with pytest.raises(ValueError, match="library_kind must be one of"):
        etch_daily.find_asset_root(_bundle(kind), desired, None, None)


def test_parent_assets_folder_is_not_searched_under_mcp(roots, monkeypatch):
    project, home = roots
    (home / "assets" / "pcblib").mkdir(parents=True)
    (home / "assets" / "pcblib" / "m.step").write_text("x")
    desired = project / "desired.json"
    desired.write_text("{}")
    # The CLI keeps the ../assets/<kind> convenience ...
    assert etch_daily.find_asset_root(_bundle("PcbLib", "m.step"), desired, None, None) == home / "assets" / "pcblib"
    # ... MCP searches beside the bundle only (the old code found the folder outside the project).
    monkeypatch.setenv(etch_mcp_catalog.CONFINE_ENV, "1")
    with pytest.raises(ValueError, match="cannot find the 1 model assets"):
        etch_daily.find_asset_root(_bundle("PcbLib", "m.step"), desired, None, None)


class _Stager:
    slot_reset = True
    uploaded_bytes = 0

    def __init__(self):
        self.manifest = SimpleNamespace(get=lambda key: None, set_many=lambda rows: None)
        self.sent = []
        self.bridge = SimpleNamespace(upload_artifact=lambda local, native, **kw: self.sent.append(str(local)))

    _require_content = staticmethod(etch_daily.Stager._require_content)

    def remote_sha256(self, native):
        return None


def test_stage_assets_confines_every_asset_file_under_mcp(roots, monkeypatch):
    project, home = roots
    (home / "secret.txt").write_text("secret")
    (project / "ok.step").write_text("x")
    monkeypatch.setenv(etch_mcp_catalog.CONFINE_ENV, "1")
    stager = _Stager()
    # An explicit --assets root outside the project (or any other route to stage_assets) is refused per file.
    with pytest.raises(PolicyRefusal) as refused:
        etch_daily.stage_assets(stager, {"assets": [{"path": "secret.txt"}]}, home, "C:\\Etch\\a")
    assert refused.value.code == "PATH_OUTSIDE_ROOTS" and stager.sent == []
    assert etch_daily.stage_assets(stager, {"assets": [{"path": "ok.step"}]}, project, "C:\\Etch\\a")["asset_count"] == 1
    monkeypatch.delenv(etch_mcp_catalog.CONFINE_ENV)
    assert etch_daily.stage_assets(_Stager(), {"assets": [{"path": "secret.txt"}]}, home, "C:\\Etch\\a")["asset_count"] == 1


def test_mcp_server_sets_confinement_and_json_errors_for_children(monkeypatch):
    seen = {}

    def fake_run(argv, **kw):
        seen.update(kw["env"])
        return SimpleNamespace(returncode=0, stdout="", stderr="")

    monkeypatch.setenv("ETCH_ERRORS", "human")
    monkeypatch.delenv(etch_mcp_catalog.CONFINE_ENV, raising=False)
    monkeypatch.setattr("subprocess.run", fake_run)
    mcp_server.run_cli(["status"], timeout_s=5)
    assert seen[etch_mcp_catalog.CONFINE_ENV] == "1" and seen["ETCH_ERRORS"] == "json"
    main = (SRC / "mcp_server.py").read_text()
    assert "os.environ[etch_mcp_catalog.CONFINE_ENV]=\"1\"" in main[main.index("def main("):]


# --------------------------------------------------------------------------- A2: loopback-base CIDR

def test_loopback_base_cidr_with_a_short_prefix_counts_as_remote():
    cases = [
        {"allowed": ["127.0.0.1/1"], "signed": False},       # admits 0.0.0.0-127.255.255.255
        {"allowed": ["127.0.0.0/7"], "signed": False},
        {"allowed": ["::1/1"], "signed": False},
        {"allowed": ["::1/127"], "signed": False},
        {"allowed": ["127.0.0.1/+8"], "signed": False},       # not plain digits
        {"allowed": ["127.0.0.1/0"], "signed": False},
        {"allowed": ["127.0.0.1/33"], "signed": False},
        {"allowed": ["::ffff:127.0.0.1"], "signed": False},
        {"allowed": ["127.0.0.0/8", "127.0.0.1/32", "127.1.2.3", "::1", "::1/128"], "signed": False},
    ]
    results = run_json("remote-signing-check", cases)
    assert all(r and "RequireSignedRequests must be true" in r for r in results[:8]), results
    assert results[8] is None
    facts = [{"allowed_clients": case["allowed"], "signed": False} for case in cases]
    assert [bool(etch_ops.remote_clients_without_signing(f)) for f in facts] == [True] * 8 + [False]


def test_allowed_entry_matching_fails_closed_on_bad_prefixes():
    cases = [("127.0.0.1/1", "10.0.0.5", True, False), ("192.0.2.0/24", "192.0.2.77", True, False),
             ("192.0.2.0/24", "192.0.3.1", False, False), ("192.0.2.0/0", "192.0.2.1", False, False),
             ("192.0.2.0/33", "192.0.2.1", False, False), ("192.0.2.0/ 24", "192.0.2.1", False, False),
             ("192.0.2.0/+24", "192.0.2.1", False, False), ("192.0.2.0/-1", "192.0.2.1", False, False),
             ("192.0.2.0/", "192.0.2.1", False, False), ("::1/1", "2001:db8::1", True, False),
             ("::1", "::1", True, True), ("127.0.0.0/8", "127.9.9.9", True, True), ("x/8", "10.0.0.1", False, False)]
    got = run_json("client-entry-check", [{"entry": e, "address": a} for e, a, _, _ in cases])
    assert [(g["matches"], g["loopback_only"]) for g in got] == [(m, lo) for _, _, m, lo in cases]
    server = (NATIVE / "Etch.Plugin" / "ServerConfig.cs").read_text()
    assert "RequestSignatureCore.ClientEntryMatches(value, address)" in server


# --------------------------------------------------------------------------- A3: native bypasses

def test_exchange_command_parameters_may_not_name_files_or_folders():
    names = ["FileName", "filename", "OutputFile", "ImportFile", " OutputPath", "TargetFolder", "ExportDir",
             "Directory", "Units", "Origin", "DisableDialog", "ExportProfile"]
    assert run_json("process-parameter-check", names) == [True] * 8 + [False] * 4
    exchange = (NATIVE / "Etch.Plugin" / "PcbExchangeActions.cs").read_text()
    guard = exchange[exchange.index("private static void ValidateCommandParameters("):exchange.index("private static string Parameters(")]
    assert "IsPathProcessParameter(pair.Name)" in guard and "COMMAND_PARAMETER_PATH_FORBIDDEN" in guard
    body = exchange[exchange.index("private static string Parameters("):]
    assert body.index("ValidateCommandParameters(request);") < body.index("defaults[pair.Name] =")


def test_written_outputs_formerly_listed_as_inputs_are_design_guarded():
    core = (NATIVE / "Etch.ProviderData" / "OutputFolderCore.cs").read_text()
    body = core[core.index("DesignGuardedActionOutputKeys ="):core.index("};", core.index("DesignGuardedActionOutputKeys ="))]
    for action, key, file, needle in [
            ("design.pin_swap_option.set", "preference_result_path", "SwapOptimizerActions.cs",
             'RefuseDesignFile(resultPath, "preference_result_path")'),
            ("library.import", "adoption_report_path", "LibraryStateActions.cs",
             'RefuseDesignFile(reportPath, "adoption_report_path")'),
            ("schema.migration.rollback", "rollback_receipt_path", "SchemaMigrationActions.cs",
             'RefuseDesignFile(output, "rollback_receipt_path")')]:
        assert re.search(rf'\["{re.escape(action)}"\]\s*=\s*\[[^\]]*"{key}"', body), action
        assert needle in (NATIVE / "Etch.Plugin" / file).read_text(), file
    r8 = (ROOT / "tests" / "test_security_review_fixes_3.py").read_text()
    for listed in ("design.pin_swap_option.set:preference_result_path", "library.import:adoption_report_path",
                   "schema.migration.rollback:rollback_receipt_path"):
        assert listed not in r8                     # no longer waved through as a read-only input


# --------------------------------------------------------------------------- A5: ETCH_ERRORS

def test_etch_errors_human_never_overrides_json_or_a_pipe(monkeypatch):
    monkeypatch.setenv("ETCH_ERRORS", "human")
    monkeypatch.setattr(ErrorFormat, "force_json", False)
    assert ErrorFormat.json_mode(io.StringIO()) is True                 # a pipe gets the envelope
    monkeypatch.setattr(ErrorFormat, "force_json", True)
    tty = SimpleNamespace(isatty=lambda: True)
    assert ErrorFormat.json_mode(tty) is True                          # --json wins
    monkeypatch.setattr(ErrorFormat, "force_json", False)
    assert ErrorFormat.json_mode(tty) is False                         # a terminal prints lines


# --------------------------------------------------------------------------- B9: etch_render highlight reply

def test_mcp_render_reply_carries_highlight_match_count_and_cleanup(monkeypatch, tmp_path):
    from etch_for_altium import etch_render_doc
    manifest = {"output_directory": str(tmp_path), "documents": [
        {"document": "C:\\Etch\\b\\B.PcbDoc", "files": [{"file": "B.png"}],
         "highlight": {"match_count": 7, "cleanup_proven": True}},
        {"document": "C:\\Etch\\b\\C.PcbDoc", "files": [], "highlight": None}]}
    monkeypatch.setattr(etch_render_doc, "render_documents", lambda *a, **k: manifest)
    value = mcp_server._render_document(object(), {"document": "C:\\Etch\\b\\B.PrjPcb", "net": "VDD"}, lambda line: None)
    assert value["highlights"] == [{"document": "C:\\Etch\\b\\B.PcbDoc", "match_count": 7, "cleanup_proven": True}]


# --------------------------------------------------------------------------- A5: lint over every module + helpers

def _bridge_helpers() -> dict[str, set[str]]:
    """ManagedBridge method -> the native actions it calls with a literal name (self.call/call_job/submit)."""
    import ast
    tree = ast.parse((SRC / "managed_bridge.py").read_text())
    helpers: dict[str, set[str]] = {}
    for cls in (node for node in tree.body if isinstance(node, ast.ClassDef) and node.name == "ManagedBridge"):
        for method in (node for node in cls.body if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))):
            for inner in ast.walk(method):
                if isinstance(inner, ast.Call) and getattr(inner.func, "attr", "") in ("call", "call_job", "submit") \
                        and inner.args and isinstance(inner.args[0], ast.Constant) and isinstance(inner.args[0].value, str):
                    helpers.setdefault(method.name, set()).add(inner.args[0].value)
    return helpers


def _calls_with_helpers(path: Path, helpers: dict[str, set[str]]) -> dict[str, set[str]]:
    import ast
    found: dict[str, set[str]] = {}
    for node in ast.walk(ast.parse(path.read_text())):
        if not isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
            continue
        for inner in ast.walk(node):
            if not isinstance(inner, ast.Call):
                continue
            attr = getattr(inner.func, "attr", "")
            if attr in ("call", "call_job", "submit") and inner.args and isinstance(inner.args[0], ast.Constant) \
                    and isinstance(inner.args[0].value, str):
                found.setdefault(node.name, set()).add(inner.args[0].value)
            elif attr in helpers and path.name != "managed_bridge.py":
                found.setdefault(node.name, set()).update(helpers[attr])
    return found


def test_lint_covers_every_module_and_the_managed_bridge_helpers():
    """The earlier wrapper lint scanned three files and only literal .call(): every module counts now, and a call through a
    ManagedBridge helper (bridge.plan_library_state -> library.state.plan) counts as calling its action. A person-only
    action reached by any client function must be mapped in _WRAPPERS (and declared in ``reaches``)."""
    from etch_for_altium import etch_mcp_capabilities as caps
    from test_security_review_fixes_3 import _WRAPPERS
    # Reviewed callers: the CLI dispatcher and the generated client run only what the user typed (MCP reaches
    # them through declared verbs, which carry their own user step); apply/converge stop at electrical-risk rows in
    # restricted mode (risk_stop); selftest declares its library.converge;
    # _host_handlers is the raw tool table (each row a forwarder, checked separately).
    reviewed = {("etch_cli.py", "_main"), ("etch_model.py", "apply"),
                ("etch_ops.py", "apply_library"), ("etch_ops.py", "converge"), ("mcp_server.py", "_host_handlers"),
                # etch_settings.apply runs only from the `settings set` verb, which declares its altium.settings.apply reach
                ("etch_settings.py", "apply")}
    helpers = _bridge_helpers()
    assert helpers["plan_library_state"] == {"library.state.plan"}
    person_only = {name for name in etch_mcp_catalog.HUMAN_ONLY if name in caps.ACTIONS}
    unmapped = []
    for path in sorted(SRC.glob("*.py")):
        for function, actions in _calls_with_helpers(path, helpers).items():
            sensitive = actions & person_only
            if path.name in ("managed_bridge.py", "generated_client.py") or not sensitive \
                    or (path.name, function) in reviewed:
                continue
            names = _WRAPPERS.get((path.name, function))
            if names is None:
                unmapped.append((path.name, function, sorted(sensitive)))
                continue
            for kind, name in names:
                decl = etch_mcp_catalog.declaration(kind, name)
                if decl.get("restricted"):
                    continue
                declared = {str(row[0]) for row in decl.get("reaches") or ()}
                assert sensitive <= declared, (path.name, function, name, sensitive - declared)
    assert unmapped == [], unmapped


# --------------------------------------------------------------------------- A4/A5: read-only model and input paths

def test_read_only_refuses_library_plan_and_review_and_allows_daily_project_check(tmp_path, monkeypatch):
    from etch_for_altium.etch_mcp_catalog import Allowed, Call, Refusal, authorize
    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    desired = tmp_path / "desired.json"
    desired.write_text("{}")
    plan = authorize(Call("tool", "etch_plan", {"path": "C:\\Etch\\p\\lib.PcbLib", "desired_bundle_path": str(desired)}),
                     "read-only")
    assert isinstance(plan, Refusal) and plan.code == "READ_ONLY"          # old: allowed, wrote .provider-cache
    for action in ("library.state.plan", "library.state.review"):
        assert etch_mcp_catalog.declaration("action", action)["effect"] == "write-host"
    assert isinstance(authorize(Call("tool", "etch_check", {"project": "C:\\Etch\\p\\B.PrjPcb"}), "read-only"), Allowed)
    drc = authorize(Call("tool", "etch_check", {"project": "C:\\Etch\\p\\B.PrjPcb", "drc": True}), "read-only")
    assert isinstance(drc, Refusal) and drc.code == "READ_ONLY"


def test_local_mode_render_outputs_go_to_the_scratch_root_not_the_design_folder():
    from etch_for_altium import etch_render_doc
    local = SimpleNamespace(mode="local", host_work_root="C:\\Users\\u\\AppData\\Local\\etch\\work")
    remote = SimpleNamespace(mode="remote", host_work_root="C:\\Etch\\work")
    root = etch_render_doc.staged_output_root(local, "C:\\Etch\\proj", "C:\\Etch\\proj\\B.PrjPcb")
    assert root.startswith(local.host_work_root) and "C:\\Etch\\proj" not in root
    assert etch_render_doc.staged_output_root(remote, "C:\\Etch\\work\\proj", "x") == "C:\\Etch\\work\\proj\\.etch-render"
    ops = (SRC / "etch_ops.py").read_text()
    assert 'ntpath.join(ntpath.dirname(staged.native), ".etch-render"' not in ops


def test_read_only_digest_run_does_not_transcode(monkeypatch):
    monkeypatch.setenv(etch_mcp_catalog.CONFINE_ENV, "1")
    monkeypatch.setenv(etch_mcp_catalog.READ_ONLY_RUN_ENV, "1")
    assert etch_mcp_catalog.read_only_run()
    monkeypatch.delenv(etch_mcp_catalog.CONFINE_ENV)
    assert not etch_mcp_catalog.read_only_run()                         # the CLI user's own digest still transcodes
    cli = (SRC / "etch_cli.py").read_text()
    assert "bind_native_captures(index, args.capture_dir, transcode=not read_only_run())" in cli


@pytest.mark.parametrize("argv", [["view", "netlist", "missing.PrjPcb"], ["import", "missing.PcbLib", "--desired", "d.json", "--state", "s.json", "--adoption-report", "a.json"],
                                  ["release", "plan", "C:\\Etch\\a.SchDoc", "--desired", "missing.json"],
                                  ["sheets", "keep", "p1", "--project", "missing.PrjPcb"]])
def test_missing_local_inputs_fail_before_the_host(argv, tmp_path, monkeypatch, capsys):
    from etch_for_altium import etch_cli
    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr(etch_daily, "load_settings", lambda *a, **k: (_ for _ in ()).throw(AssertionError("host")))
    code = etch_cli.main(argv)
    assert code != 0 and "file not found: missing" in capsys.readouterr().err

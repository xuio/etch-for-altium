"""Fixes from the third security confirmation.

Each test is the review's attack or a lint that keeps the fix in place. There is no pwsh or ISCC on the build Mac:
the PowerShell and Inno parts are checked statically (as R4, R7 and S7 did).
"""
from __future__ import annotations

import ast
import json
import os
import re
from pathlib import Path

import pytest

from etch_for_altium import etch_mcp_catalog, etch_ops, etch_remote, mcp_server, schematic_surfaces
from etch_for_altium import etch_mcp_capabilities as caps
from etch_for_altium.etch_mcp_catalog import ACCESS_MODES, Allowed, Call, Refusal, authorize
from test_mcp_server import Recorder, call

ROOT = Path(__file__).parents[1]
WINDOWS = ROOT / "windows"
SRC = ROOT / "src" / "etch_for_altium"
NATIVE = ROOT / "native" / "managed-plugin" / "src"
ISS = (WINDOWS / "installer" / "etch-for-altium.iss").read_text()
# the twelve elevated writers plus the three scripts the third confirmation found without the block.
ELEVATED_WRITERS = ["etch-dev-install-host", "etch-dev-reload", "run-managed-plugin-install", "install-plugin",
                    "deploy-managed-worker", "invoke-managed-action", "start-managed-altium", "etch-m0-restart-altium",
                    "install-offline-workstation", "new-managed-api-certificate", "configure-managed-http-listener",
                    "set-server-json-keys", "rollback-managed-plugin", "install-release", "uninstall-managed-plugin"]
# The export leaves out the internal lab script (export-manifest.json), so a standalone checkout lacks it.
DEV_ONLY_WRITERS = {"etch-m0-restart-altium"}
ELEVATED_WRITERS = [n for n in ELEVATED_WRITERS if n not in DEV_ONLY_WRITERS or (WINDOWS / f"{n}.ps1").is_file()]


def _ps(name: str) -> str:
    return (WINDOWS / f"{name}.ps1").read_text()


def _block(text: str) -> str:
    return text[text.index("# >>> etch-nofollow"):text.index("# <<< etch-nofollow")]


def _refused(decision, *codes):
    return isinstance(decision, Refusal) and (not codes or decision.code in codes)


def _json(path: Path, value) -> str:
    path.write_text(json.dumps(value))
    return str(path)


@pytest.fixture
def roots(monkeypatch, tmp_path):
    artifacts = tmp_path / "artifacts"
    artifacts.mkdir()
    monkeypatch.setattr(etch_mcp_catalog, "artifact_root", lambda: os.path.realpath(artifacts))
    project = tmp_path / "project"
    project.mkdir()
    monkeypatch.chdir(project)
    monkeypatch.setattr("etch_for_altium.etch_daily.local_allowed_roots", lambda: [])
    monkeypatch.setenv("ETCH_MCP_ROOTS", "")
    outside = tmp_path / "outside"
    outside.mkdir()
    return project, outside, artifacts


# --------------------------------------------------------------------------- 1: reparse-safe final move

def test_every_elevated_writer_carries_the_same_block_with_a_reparse_safe_move():
    blocks = {name: _block(_ps(name)) for name in ELEVATED_WRITERS}
    reference = blocks["install-plugin"]
    assert all(block == reference for block in blocks.values()), [n for n, b in blocks.items() if b != reference]
    move = reference[reference.index("function Move-EtchFileNoFollow("):reference.index("function Write-EtchFileNoFollow(")]
    assert "MoveFileExW($Source,$full,9)" in move                       # REPLACE_EXISTING | WRITE_THROUGH, no copy
    assert "[IO.FileAttributes]::Directory" in move and "Assert-EtchNoLink $Destination" in move
    write = reference[reference.index("function Write-EtchFileNoFollow("):]
    assert "Move-EtchFileNoFollow $temporary $full" in write and "Move-Item" not in write


def test_no_elevated_writer_uses_file_replace_or_move_item_force():
    # Old code: [IO.File]::Replace (ReplaceFileW follows a planted link) and Move-Item -Force (moves into a planted
    # folder or junction) on runtime-user-writable paths.
    for name in ELEVATED_WRITERS:
        code = "\n".join(line for line in _ps(name).splitlines() if not line.lstrip().startswith("#"))
        assert "[IO.File]::Replace(" not in code, name
        assert not re.search(r"Move-Item[^\n]*-Force", code), name
        assert "[IO.File]::Move(" not in code, name


def test_server_json_retry_loops_recheck_links_on_every_attempt():
    for name, loop_start in (("set-server-json-keys", "for ($attempt = 1; ; $attempt++)"),
                             ("configure-managed-http-listener", "for($attempt=1;;$attempt++)")):
        text = _ps(name)
        loop = text[text.index(loop_start):]
        loop = loop[:loop.index("}\n", loop.index("Move-EtchFileNoFollow"))]
        assert "Move-EtchFileNoFollow $temporary" in loop, name


# --------------------------------------------------------------------------- 2: admin-only receipts, more scripts

def test_certificate_receipt_defaults_to_the_admin_only_root():
    assert etch_remote.CERT_RECEIPT == r"C:\ProgramData\Etch\receipts\managed-api-certificate.json"
    assert "[string]$ReceiptPath='C:\\ProgramData\\Etch\\receipts\\managed-api-certificate.json'" in \
        _ps("new-managed-api-certificate")


def test_deploy_worker_checks_elevation_before_any_default():
    text = _ps("deploy-managed-worker")
    elevated = text.index("$elevated=([Security.Principal.WindowsPrincipal]")
    assert "if($InstanceId-ne'default'-and-not$EvidencePath){$EvidencePath=Join-Path $configRoot" not in text
    default = text.index("if(-not $EvidencePath){", elevated)
    branch = text[default:text.index("\n}\n", default)]
    assert branch.index("if($elevated)") < branch.index("Join-Path $configRoot")
    assert '"instances\\$InstanceId"' in branch and "'Etch\\receipts'" in branch


def test_rollback_install_release_and_uninstall_write_without_following_links():
    rollback, release, uninstall = _ps("rollback-managed-plugin"), _ps("install-release"), _ps("uninstall-managed-plugin")
    assert "Set-Content -LiteralPath $OutputReceipt" not in rollback and "Write-EtchTextNoFollow $OutputReceipt" in rollback
    assert "Copy-Item -LiteralPath $backup -Destination $registry -Force" not in rollback + uninstall
    assert "Set-Content -LiteralPath" not in release and "Write-EtchTextNoFollow $activePath" in release
    assert "Write-EtchTextNoFollow $receiptPath" in release and "New-EtchDirectoryNoLink $releases" in release
    assert "XmlWriter]::Create($registry" not in uninstall and "Write-EtchFileNoFollow $registry" in uninstall
    assert "Copy-EtchFileNoFollow $registry $backup" in uninstall
    assert "Remove-Item -LiteralPath $releases -Recurse" not in uninstall and "rd /s /q" in uninstall


# --------------------------------------------------------------------------- 3: native design-file backstop

_OUTPUT_KEY = re.compile(r"(^|_)(report|receipt|journal|ledger|html|output|destination|manifest|summary|snapshot|"
                         r"registry|netlist|pdf|review|queue)(_[a-z]+)*_path$")


def _native_keys() -> dict[str, set[str]]:
    found: dict[str, set[str]] = {}
    for path in NATIVE.rglob("*.cs"):
        for match in re.finditer(r'JsonFields\.Only\(\s*\w+\s*,\s*"([^"]+?) params"\s*,([^;]*?)\);', path.read_text(), re.S):
            action = match.group(1).replace(" compiled", "")
            for key in re.findall(r'"([a-z0-9_]+)"', match.group(2)):
                found.setdefault(key, set()).add(action)
    return found


def _cs_list(text: str, name: str) -> set[str]:
    start = text.index(f"{name} =")
    return set(re.findall(r'"([^"]+)"', text[start:text.index(";", start)]))


def _cs_map(text: str, name: str) -> dict[str, set[str]]:
    start = text.index(f"{name} =")
    body = text[start:text.index("};", start)]
    return {action: set(re.findall(r'"([^"]+)"', keys)) for action, keys in re.findall(r'\["([^"]+)"\]\s*=\s*\[([^\]]*)\]', body)}


def test_every_caller_named_native_output_key_is_design_guarded():
    core = (NATIVE / "Etch.ProviderData" / "OutputFolderCore.cs").read_text()
    shared = _cs_list(core, "DesignGuardedOutputKeys")
    own, targets = _cs_map(core, "DesignGuardedActionOutputKeys"), _cs_map(core, "DesignTargetOutputKeys")
    missing = []
    for key, actions in sorted(_native_keys().items()):
        if not _OUTPUT_KEY.search(key) or key in shared:
            continue
        for action in sorted(actions):
            if key not in own.get(action, set()) | targets.get(action, set()):
                missing.append(f"{action}:{key}")
    # Inputs whose name looks like an output (read, never written): reviewed and listed here.
    reviewed_inputs = {"design.check:mba_bundle_path", "library.model_transform.apply:preview_receipt_path",
                       "project.compile.explain:previous_snapshot_path", "project.compile_incremental:previous_snapshot_path",
                       "system.upgrade_gate.run:behavioral_receipt_path",
                       "design.pcb.apply:approval_ledger_path", "design.pcb.plan:approval_ledger_path",
                       "design.variant.apply:approval_ledger_path", "design.variant.delete:approval_ledger_path",
                       "design.variant.delete_plan:approval_ledger_path", "design.variant.plan:approval_ledger_path"}
    assert sorted(set(missing) - reviewed_inputs) == []
    assert {"report_path", "review_html_path", "receipt_path", "journal_path"} <= shared
    assert own["library.template.apply"] == {"output_path"} and own["library.schema.apply"] == {"destination_path"}
    assert own["library.model_transform.export_probe"] == own["library.model_transform.board_export_probe"] == {"output_path"}
    assert '".PrjPcbStructure"' in core[core.index("DesignFileExtensions ="):core.index(";", core.index("DesignFileExtensions ="))]


def test_dispatch_checks_the_action_specific_keys_and_writers_refuse_directly():
    managed = (NATIVE / "Etch.Plugin" / "ManagedActions.cs").read_text()
    assert "OutputFolders.RefuseDesignOutputs(action, parameters);" in managed
    assert "OutputFolderCore.GuardedOutputKeys(action)" in (NATIVE / "Etch.Plugin" / "OutputFolders.cs").read_text()
    for file, needles in {"PcbEcoStateActions.cs": ['RefuseDesignFile(reportPath, "report_path")'],
                          "PcbEcoActions.cs": ['RefuseDesignFile(reportPath, "report_path")'],
                          "ProjectReviewActions.cs": ['RefuseDesignFile(reviewHtmlPath, "review_html_path")'],
                          "LibrarySchemaActions.cs": ['RefuseDesignFile(output, "output_path")',
                                                      'RefuseDesignFile(destination, "destination_path")',
                                                      'RefuseDesignFile(receiptPath, "receipt_path")'],
                          "LibraryModelActions.cs": ['RefuseDesignFile(output, "output_path")']}.items():
        text = (NATIVE / "Etch.Plugin" / file).read_text()
        for needle in needles:
            assert needle in text, (file, needle)


# --------------------------------------------------------------------------- 4: read-only and etch_exec_read

def test_read_only_refuses_etch_check_drc_and_the_legacy_native_checks(roots):
    project, _, artifacts = roots
    report = str(artifacts / "r.json")
    for params in ({"project": "C:\\Etch\\p\\B.PrjPcb", "drc": True},
                   {"path": "C:\\Etch\\p\\B.SchDoc", "index_path": _json(project / "i.json", {}), "report_path": report},
                   {"design": True, "path": "C:\\Etch\\p\\B.PrjPcb", "report_path": report}):
        assert _refused(authorize(Call("tool", "etch_check", params), "read-only"), "READ_ONLY"), params
        assert _refused(authorize(Call("tool", "etch_check", params), "full", read_only_route=True), "NOT_READ_ONLY")
    assert _refused(authorize(Call("verb", "check", {"path": "C:\\Etch\\p\\B.PrjPcb", "drc": True}), "read-only"),
                    "READ_ONLY")
    # Verifying a saved report runs nothing on the host: still fine in read-only.
    verified = {"verify": True, "report_path": _json(artifacts / "rep.json", {}), "index_path": _json(project / "ix.json", {})}
    assert isinstance(authorize(Call("tool", "etch_check", verified), "read-only"), Allowed)
    assert isinstance(authorize(Call("tool", "etch_check", {"project": "C:\\Etch\\p\\B.PrjPcb", "drc": True}), "full"),
                      Allowed)


def test_eco_preview_and_describe_write_no_default_report_outside_the_work_root():
    # Superseded the earlier write-host decision: the default report moved from the plugin config root into etch's
    # work root (WorkRoot\_eco-reports), so both are read again; a caller-named report_path is still a host output.
    for action in ("pcb.eco.preview", "pcb.eco.describe"):
        assert caps.ACTIONS[action]["effect"] == "read"
        params = {"project_path": "C:\\Etch\\p\\B.PrjPcb", "pcb_path": "C:\\Etch\\p\\B.PcbDoc"}
        assert isinstance(authorize(Call("action", action, params), "read-only"), Allowed)
        params["report_path"] = "C:\\Etch\\p\\r.txt"
        assert _refused(authorize(Call("action", action, params), "read-only"), "READ_ONLY")


def test_forwarding_tools_cannot_hand_a_host_action_an_output_in_read_only(roots):
    _, _, artifacts = roots
    inside = str(artifacts / "x.json")                   # allowed for a local tool output, but the host writes it
    cases = [("etch_cross_probe", {"project_path": "p.PrjPcb", "pcb_path": "p.PcbDoc", "sync_artifact_path": inside,
                                   "difference_id": "d", "artifact_path": inside}),
             ("etch_review_plan", {"plan_path": "plan.json", "review_path": inside}),
             ("etch_import", {"path": "a.PcbLib", "desired_bundle_path": inside, "state_path": inside,
                              "adoption_report_path": inside})]
    for name, params in cases:
        assert caps.TOOLS[name].get("forwards"), name
        assert _refused(authorize(Call("tool", name, params), "read-only"), "READ_ONLY"), name
    # Every forwarded action exists and takes the tool's params.
    for name, decl in caps.TOOLS.items():
        if decl.get("forwards"):
            action = caps.ACTIONS[decl["forwards"]]
            assert all(key in action["params"] or etch_mcp_catalog._role(spec) == "options"
                       for key, spec in decl["params"].items()), name


# --------------------------------------------------------------------------- 5: wrappers inherit person-only steps

@pytest.mark.parametrize("kind,name,params", [
    ("tool", "etch_sheets", {"mode": "keep", "project": "p.PrjPcb", "pages": ["A"]}),
    ("verb", "sheets keep", {"project": "p.PrjPcb"}),
    ("tool", "etch_project_complete", {"board": "board.json"}),
    ("verb", "project complete", {"project": "board.json"}),
    ("verb", "upgrade check", {}),
])
def test_restricted_wrappers_stop_with_user_step(kind, name, params):
    decision = authorize(Call(kind, name, params), "restricted")
    assert _refused(decision, "USER_STEP"), decision


def test_restricted_wrapper_step_is_conditional_where_the_wrapper_is():
    assert not _refused(authorize(Call("tool", "etch_sheets", {"mode": "restore", "project": "p.PrjPcb"}),
                                  "restricted"), "USER_STEP")


_WRAPPERS = {   # function that calls a person-only or host-writing native action -> the names that reach it
    ("etch_ops.py", "sheets_keep"): {("verb", "sheets keep"), ("tool", "etch_sheets")},
    ("etch_ops.py", "_apply_links"): {("verb", "sheets apply"), ("tool", "etch_sheets")},
    ("etch_ops.py", "project_complete"): {("verb", "project complete"), ("tool", "etch_project_complete")},
    ("etch_ops.py", "_complete_staged"): {("verb", "project complete"), ("tool", "etch_project_complete")},
    ("etch_upgrade.py", "check"): {("verb", "upgrade check")},
    ("etch_ops.py", "check"): {("verb", "check")},
    ("mcp_server.py", "_etch_check"): {("tool", "etch_check")},
    # clean removes only fully pulled slots; --force (unpulled edits) is its own user step (clean-force).
    ("etch_ops.py", "clean"): {("verb", "clean"), ("tool", "etch_clean")},
    # clean --backups: work.backups.run; backups is its own user step (clean) on the verb and the tool (DOCSTATE1D).
    ("etch_ops.py", "clean_backups"): {("verb", "clean"), ("tool", "etch_clean")},
    # selftest: a no-op library.converge on its own fixture library (declared, was a reviewed exception)
    ("etch_ops.py", "selftest"): {("verb", "selftest"), ("tool", "etch_selftest")},
}


def _literal_calls(path: Path) -> dict[str, set[str]]:
    tree = ast.parse(path.read_text())
    found: dict[str, set[str]] = {}
    for node in ast.walk(tree):
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
            for inner in ast.walk(node):
                if isinstance(inner, ast.Call) and getattr(inner.func, "attr", "") in ("call", "call_job", "submit") \
                        and inner.args and isinstance(inner.args[0], ast.Constant) and isinstance(inner.args[0].value, str):
                    found.setdefault(node.name, set()).add(inner.args[0].value)
    return found


def test_lint_every_wrapper_declares_the_person_only_and_host_writing_actions_it_runs():
    """A new client function that calls a person-only or host-writing native action must be mapped here, and every
    name that reaches it must declare the action in ``reaches`` (or be a writer itself)."""
    person_only = {name for name in etch_mcp_catalog.HUMAN_ONLY if name in caps.ACTIONS}
    host_writers = {name for name, decl in caps.ACTIONS.items() if decl["effect"] in ("write-host", "approve")}
    for file in ("etch_ops.py", "etch_upgrade.py", "mcp_server.py"):
        for function, actions in _literal_calls(SRC / file).items():
            sensitive = actions & (person_only | host_writers)
            if not sensitive:
                continue
            names = _WRAPPERS.get((file, function))
            if (file, function) == ("mcp_server.py", "_host_handlers"):   # the raw tool table: each row is a forwarder
                forwarded = {str(decl.get("forwards")) for decl in caps.TOOLS.values()}
                assert sensitive <= forwarded, sensitive - forwarded
                continue
            if names is None:
                # Only reachable through write names (no read or restricted-mode bypass): reviewed, not mapped.
                assert sensitive <= host_writers - person_only, (file, function, sensitive)
                continue
            for kind, name in names:
                decl = etch_mcp_catalog.declaration(kind, name)
                declared = {str(row[0]) for row in decl.get("reaches") or ()}
                if decl.get("restricted"):          # the wrapper's own user step gates it (reviewed)
                    continue
                for action in sensitive:
                    if action in person_only or decl["effect"] == "read":
                        assert action in declared, (file, function, name, action)


# --------------------------------------------------------------------------- 6: embedded paths and traversal

def test_digest_index_capture_directory_is_confined(roots):
    project, outside, _ = roots
    index = _json(project / "index.json", {"capture_directory": str(outside), "sheets": []})
    for mode in ACCESS_MODES:
        assert _refused(authorize(Call("tool", "etch_digest", {"index_path": index, "report_path": "r.json"}), mode),
                        "PATH_OUTSIDE_ROOTS"), mode
        assert _refused(authorize(Call("verb", "digest", {"index": index, "report": "r.json"}), mode),
                        "PATH_OUTSIDE_ROOTS"), mode


def test_native_sha256_names_only_a_capture_file(tmp_path):
    (tmp_path / "caps").mkdir()
    with pytest.raises(ValueError, match="64-digit hex"):
        schematic_surfaces.bind_native_captures({"sheets": [{"native_sha256": "../../secret/.ssh/id_rsa"}]},
                                                tmp_path / "caps")
    good = "a" * 64
    (tmp_path / "caps" / f"{good}.emf").write_bytes(b"emf")
    index = {"sheets": [{"native_sha256": good}]}
    assert schematic_surfaces.bind_native_captures(index, tmp_path / "caps", transcode=False) == index
    assert not (tmp_path / "caps" / f"{good}.svg").exists()                 # read-only: nothing is written
    # No capture folder named: the current folder is never walked.
    assert schematic_surfaces.bind_native_captures({"sheets": [{"native_sha256": "x"}]}) == {"sheets": [{"native_sha256": "x"}]}


def test_desired_bundle_assets_are_confined_and_never_design_files(roots):
    project, outside, _ = roots
    escaping = _json(project / "desired.json", {"assets": [{"path": str(outside / "m.step")}]})
    design = _json(project / "desired2.json", {"assets": [{"path": str(project / "X.PcbDoc")}]})
    for kind, name, key in (("tool", "etch_apply", "desired_bundle_path"), ("verb", "apply", "desired"),
                            ("verb", "release plan", "desired")):
        base = {"path": "a.PcbLib"} if kind == "verb" else {"path": "a.PcbLib", "approval_path": "ap.json"}
        assert _refused(authorize(Call(kind, name, {**base, key: escaping}), "full"), "PATH_OUTSIDE_ROOTS"), name
        assert _refused(authorize(Call(kind, name, {**base, key: design}), "full"), "DESIGN_FILE"), name


@pytest.mark.parametrize("board", [{"project": "../x/B.PrjPcb"}, {"project": "B.PrjPcb", "pcb": {"file": "..\\..\\A.PcbDoc"}},
                                   {"project": "B.PrjPcb", "outjob": {"file": "C:\\Etch\\x.OutJob"}},
                                   {"project": "B.PrjPcb", "book_target": "../Top.SchDoc"}])
def test_project_complete_refuses_traversal_in_board_names(tmp_path, board):
    path = tmp_path / "board.json"
    path.write_text(json.dumps(board))
    with pytest.raises(ValueError, match="board.json"):
        etch_ops.project_complete(None, None, path, pcb_template=None, outjob_template=None, log=print)


# --------------------------------------------------------------------------- 7: authorize before lookup

@pytest.mark.parametrize("tool", ["etch_exec", "etch_exec_read"])
def test_etch_exec_authorizes_before_lookup(monkeypatch, tool):
    recorder = Recorder(monkeypatch)
    value = call(recorder.server, tool, {"name": "test.host.approve", "params": {}})["value"]
    assert value["error"]["code"] == "TEST_ONLY" and not recorder.ran()
    value = call(recorder.server, tool, {"name": "doctor", "params": ["x"]})["value"]
    assert value["error"]["code"] == "INVALID" and not recorder.ran()


# --------------------------------------------------------------------------- 8: minor hardening

def test_protect_tree_walks_each_child_before_each_icacls():
    text = _ps("install-plugin")
    loop = text[text.index("# Each child subtree is walked again right before EACH icacls"):]
    loop = loop[:loop.index("\n        }\n")]
    assert loop.count("$null=Get-EtchTreeEntries $child.FullName;& $run") == 2


def test_installer_refuses_runtime_user_metacharacters():
    function = ISS[ISS.index("function IsValidRuntimeUser("):ISS.index("function AccessParam(")]
    assert "(C = '.') or (C = '_') or (C = '$') or (C = ' ') or (C = '-') or (C = '\\')" in function
    assert "Pos('\\', Copy(Value, Slash + 1, Length(Value))) > 0" in function     # exactly one backslash
    assert "not IsValidRuntimeUser(RuntimeUser)" in ISS
    assert not any(line.lstrip().startswith("#") for line in ISS[ISS.index("[Code]"):].splitlines())

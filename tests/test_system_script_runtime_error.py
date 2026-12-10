"""system.script.apply route and run-time errors (P13-SCRIPT-ERR1).

Live on par6 (P13-RESTART-LIVE3 / P13-WRAPERR-LIVE4 / P13-OKFREE-LIVE5): RunScript on a standalone script (no
ProjectName) raised Altium's 'Error' TMessageForm (fingerprint sha256:f54db8d2...) and hung the job; the same .pas/.js/.vbs
inside a single-member .PrjScr ran. A script that fails at run time raises the same modal ~3.6 s after the start; WM_CLOSE
cleared it but left the job running. So apply (1) wraps a standalone script in a temporary single-member .PrjScr beside
it and removes it after the run, also on failure, and (2) runs under an ActionDialogPolicy that allows only that Error
modal and presses its OK button by BM_CLICK, answering 422 SCRIPT_RUNTIME_ERROR with the receipt written.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_errors
from test_copper_inspect import CLI

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/SystemScriptActions.cs").read_text(encoding="utf-8")
APPLY = SOURCE[SOURCE.index("internal static object Apply("):SOURCE.index("internal static IReadOnlySet<string> LoadAllowlist()")]
ERROR_FP = "sha256:f54db8d227ee6ba57473318125200bcc7029bfd5f59762def3d1d6013c90d31c"


def wrapper(script_file: str) -> subprocess.CompletedProcess[str]:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    return subprocess.run(["dotnet", str(CLI), "script-wrapper", "--script-file", script_file], text=True, capture_output=True)


def test_wrapper_text_is_the_live_single_member_prjscr_shape():
    result = wrapper(r"C:\AltiumAutomation\canaries\par6\EtchP14E.pas")
    assert result.returncode == 0, result.stderr
    assert json.loads(result.stdout)["text"] == (
        "[Design]\r\nVersion=1.0\r\n[Document1]\r\nDocumentPath=C:\\AltiumAutomation\\canaries\\par6\\EtchP14E.pas\r\n")


@pytest.mark.parametrize("name", ["", "EtchP14E.pas", r"sub\x.pas", r"\\server\share\x.pas", "C:x.pas", r"C:\a\..\x.pas",
                                  r"C:\a\.\x.pas", r"C:\a\\x.pas", "C:/a/x.pas", r"C:\a\x.pas:ads", "C:\\x.pas\r\n[Document2]",
                                  r"C:\a\x=1.pas", r" C:\a\x.pas"])
def test_wrapper_member_must_be_an_absolute_drive_rooted_path(name: str):
    result = wrapper(name)
    assert result.returncode != 0 and "must be an absolute drive-rooted script path" in result.stderr


def test_standalone_script_runs_inside_a_temporary_wrapper_that_is_removed_also_on_failure():
    assert "ScriptReceiptCore.WrapperProject(Path.GetFullPath(script))" in APPLY
    # in the job's own scratch folder under the instance work root (absolute DocumentPath), never beside the user's
    # script (ruling main 10:23), never the planned project when one exists
    assert 'internal const string WrapperFolder = "_script-runs";' in SOURCE
    # per run: the reloadable Worker (where the action runs) has no job id
    assert 'Path.Combine(ServerConfig.DailyWorkRoot, WrapperFolder, "run-" + Guid.NewGuid().ToString("N"))' in APPLY
    assert "Path.GetDirectoryName(script)" not in APPLY and "if (plannedProject is null)" in APPLY
    # the project RunScript opens (planned, else the wrapper) is the one leased to the job before the run (rule
    # doc-lease-script-project-before-runscript, P13-SCRIPT-ERR3); the before/after pull still reads the planned project
    assert "var project = plannedProject ?? wrapperPath!;" in APPLY
    lease = APPLY.index("AutomationModule.LeaseDocumentPaths(ScriptDocuments(script, project));")
    write = APPLY.index("File.WriteAllText(wrapperPath")
    dispatch = APPLY.index('NativeProcessPolicy.Dispatch(client, "ScriptingSystem:RunScript"')
    assert write < APPLY.index("var project = plannedProject ?? wrapperPath!;") < lease < dispatch
    assert APPLY.count("Pull(client, config, plannedProject, target)") == 2
    assert '"ProjectName=" + project + "|"' in APPLY and '(project is null ? "" : "ProjectName="' not in APPLY
    cleanup = APPLY[APPLY.index("finally", dispatch):]
    assert "RemoveWrapper(client, wrapperPath)" in cleanup[:400]
    helper = SOURCE[SOURCE.index("private static bool RemoveWrapper("):]
    helper = helper[:helper.index("\n    }") + 6]
    assert "GetModified()" in helper and "IClientHelper.CloseDocument" in helper and "File.Delete(path)" in helper
    assert "Directory.Delete(folder)" in helper   # the emptied job scratch folder goes too
    receipt = APPLY[APPLY.index("var receipt = new JsonObject"):APPLY.index("ApprovalAttributionActions.Attach(")]
    assert '["script_wrapper"]' in receipt


def test_run_is_guarded_by_a_policy_that_only_presses_ok_on_the_script_error_modal():
    assert f'private const string ScriptErrorAlias = "{ERROR_FP}";' in SOURCE
    allow = SOURCE[SOURCE.index("internal static readonly ActionDialogPolicy.Allow[] ScriptErrorOnly"):]
    allow = allow[:allow.index("];") + 2]
    assert 'new(ScriptErrorAlias, "TMessageForm", "Error", "TXPBitBtn", "OK")' in allow
    assert allow.count("new(") == 1 and "Activation" not in allow   # default ButtonMessage = BM_CLICK, nothing else
    start = APPLY.index('ActionDialogPolicy.Start("system.script.apply", ScriptErrorOnly,')
    dispatch = APPLY.index('NativeProcessPolicy.Dispatch(client, "ScriptingSystem:RunScript"')
    assert start < dispatch < APPLY.index("policy.Complete(")
    assert 'Status == "handled"' in APPLY
    raise_at = APPLY.index('throw new ApiException(422, "SCRIPT_RUNTIME_ERROR"')
    assert APPLY.index("File.WriteAllText(receiptPath") < raise_at
    receipt = APPLY[APPLY.index("var receipt = new JsonObject"):APPLY.index("ApprovalAttributionActions.Attach(")]
    assert '["runtime_error_dialog"]' in receipt and '["process_error"] = error' in receipt
    assert '["documents"] = Diff(before, after)' in receipt   # partial side effects on the targeted documents
    assert "Sign" not in allow and "WindowClose" not in APPLY


def test_the_alias_is_the_audited_one_button_error_profile():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text(encoding="utf-8"))
    rows = [row for row in profiles["profiles"] if ERROR_FP in row["aliases"]]
    assert len(rows) == 1 and rows[0]["class_name"] == "TMessageForm" and rows[0]["normalized_title"] == "Error"
    assert '["TXPBitBtn","","TXPExtPanel","OK"]' in rows[0]["skeleton"]


def test_runtime_error_code_is_registered_and_listed():
    retryable, kind, reason = etch_errors.CODES["SCRIPT_RUNTIME_ERROR"]
    assert retryable is False and "receipt" in reason
    hints = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    assert hints["system.script.apply"]["errors"]["SCRIPT_RUNTIME_ERROR"] == 422
    assert "SCRIPT_RUNTIME_ERROR" in (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")

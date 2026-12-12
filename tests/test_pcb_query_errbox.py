"""pcb.query never leaves an Altium Error box (PCBQUERY-ERRBOX1): provably bad expressions are refused before any
Altium call (422 PCB_QUERY_EXPRESSION_INVALID with reason + position), and the native evaluation runs inside a
declared dialog policy whose only entry is AD26's TMessageForm 'Error' box (OK), answered as 422 PCB_QUERY_ALTIUM_ERROR."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "QueryActions.cs").read_text(encoding="utf-8")
ERROR_BOX = "sha256:f54db8d227ee6ba57473318125200bcc7029bfd5f59762def3d1d6013c90d31c"

BAD = {
    "": ("empty", 0),
    "   ": ("empty", 0),
    "(IsVia And InNet('GND')": ("unbalanced_parenthesis", 0),
    "IsVia And InNet('GND'))": ("unbalanced_parenthesis", 22),
    "InNet('GND)": ("unbalanced_quote", 6),
    'Name = "R15': ("unbalanced_quote", 7),
    "IsVia And": ("missing_operand", 6),
    "And IsVia": ("missing_operand", 0),
    "IsVia And Or IsPad": ("missing_operand", 10),
    "(IsVia Or ) And IsPad": ("missing_operand", 7),
    "IsVia And ()": ("empty_group", 10),
    "IsSchComponent And Name = 'R15'": ("unknown_identifier", 0),
    "IsPad Or iswire": ("unknown_identifier", 9),
}

GOOD = [
    "(IsComponent And Name = 'R15') Or (IsPolygon And InNet('GND'))",   # job fbc6aaeb: lexically fine
    "IsVia",
    "InNet('GND')",
    "IsPad And Not IsVia",
    "IsTrack And Width > 10mil",
    "HoleSize >= 0.3mm And IsVia",
    "InNet('it''s')",
    "Name Like 'R*' Or Name = \"C1\"",
    "OnLayer('Top Layer') And (IsTrack Or IsArc)",
    "InComponent('U1')",
]


def _precheck(expressions: list[str], tmp_path: Path) -> list[dict | None]:
    spec = tmp_path / "spec.json"
    spec.write_text(json.dumps({"expressions": expressions}), encoding="utf-8")
    run = subprocess.run(["dotnet", str(ensure_cli()), "pcb-query-precheck", "--spec", str(spec)],
                         capture_output=True, text=True, timeout=120)
    assert run.returncode == 0, run.stderr
    return json.loads(run.stdout)["results"]


def test_bad_expressions_are_refused_with_reason_and_position(tmp_path: Path) -> None:
    results = _precheck(list(BAD), tmp_path)
    for (expression, (reason, position)), result in zip(BAD.items(), results):
        assert result is not None, expression
        assert (result["reason"], result["position"]) == (reason, position), (expression, result)
        assert result["message"]
    assert results[-2]["suggestion"] == "IsComponent" and results[-1]["suggestion"] == "IsTrack"


def test_valid_expressions_pass_the_precheck(tmp_path: Path) -> None:
    assert _precheck(GOOD, tmp_path) == [None] * len(GOOD)


def _pcb() -> str:
    return SOURCE[SOURCE.index("internal static object Pcb("):SOURCE.index("private static void RestoreSelection(")]


def test_precheck_runs_before_any_altium_call() -> None:
    pcb = _pcb()
    check = pcb.index("PcbQueryPrecheckCore.Check(expression)")
    refusal = pcb.index('new ApiException(422, "PCB_QUERY_EXPRESSION_INVALID"')
    assert check < refusal < pcb.index("AutomationModule.LeaseDocumentPaths") < pcb.index("WorkspaceActions.OpenShownDocument(client, \"PCB\"")
    assert "reason = failure.Reason" in pcb and "position = failure.Position" in pcb


def test_native_evaluation_runs_inside_the_error_box_policy() -> None:
    pcb = _pcb()
    start = pcb.index('ActionDialogPolicy.Start("pcb.query"')
    assert start < pcb.index("manager.IsExpressionValid(") < pcb.index("manager.HighlightByExpression(")
    assert f'PcbErrorBoxAlias = "{ERROR_BOX}"' in SOURCE
    # TXPBitBtn ignores BM_CLICK: OK must be pressed via UIA Invoke (RECOVER1, job 96359276 REMAINED_OPEN).
    assert 'new ActionDialogPolicy.Allow(PcbErrorBoxAlias, "TMessageForm", "Error", "TXPBitBtn", "OK", ActionDialogPolicy.ControlActivation.UiaInvoke)' in pcb
    complete = pcb.index("policy.Complete(")
    assert complete > pcb.index("manager.HighlightByExpression(")
    altium = pcb.index('new ApiException(422, "PCB_QUERY_ALTIUM_ERROR"')
    assert altium > complete and altium < pcb.index('"PCB_QUERY_EVALUATION_FAILED"')
    assert "dialog_class = box.DialogClass" in pcb and "dialog_title = box.DialogTitle" in pcb
    # The selection snapshot is restored even when the box was answered.
    assert pcb.index("finally { RestoreSelection(objects, snapshot); }") > altium


def test_error_box_identity_is_the_audited_ok_only_message_form() -> None:
    identities = json.loads((ROOT / "config/dialog-structural-identities.json").read_text(encoding="utf-8"))
    profile = next(p for p in identities["profiles"] if ERROR_BOX in p["aliases"])
    assert (profile["class_name"], profile["normalized_title"]) == ("TMessageForm", "Error")
    buttons = [entry for entry in profile["skeleton"] if entry.startswith('["TXPBitBtn"')]
    assert buttons == ['["TXPBitBtn","","TXPExtPanel","OK"]']


def test_catalog_and_registry_name_both_codes() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    line = next(row for row in catalog.splitlines() if 'new("pcb.query"' in row)
    assert "PCB_QUERY_EXPRESSION_INVALID" in line and "PCB_QUERY_ALTIUM_ERROR" in line
    from etch_for_altium import etch_errors
    assert etch_errors.resolve("PCB_QUERY_EXPRESSION_INVALID")[1] == "describe"
    assert etch_errors.CODES["PCB_QUERY_ALTIUM_ERROR"][0] is False


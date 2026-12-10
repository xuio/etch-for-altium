"""An OutJob validation run reports proven findings; every doubtful case fails the run.

Validation outputs (DRC, ERC, differences, footprint comparison, ...) write what they find to Altium's Messages panel,
often as errors. outjob.run turns new native errors into NATIVE_MESSAGES_ERROR. The run stays succeeded with
result.validation_findings only when every new error is proven to be a finding of this run: the run ran exactly one
validation output (one per container, refused at plan time otherwise), it wrote a fresh report file, the Messages
delta was read completely, every row's class is exactly [Error] or [Warning] (a [Fatal Error] row, an empty, unknown
or [Violation] class fails the run; the severity is never taken from the text), and each row's source is the member's
own generator or view name (never the OutJob display name). For ERC, a Compiler row also counts when its document's
full path is one of the run project's documents; a bare file name or a document of another project never does. BOM Checks
writes each BOM violation with its configured severity, so its [Fatal Error] rows count when they are BOM violation rows
(source BOM, callback ActiveBOM:CrossProbeWithDesignators, the project's own .BomDoc as full path). These tests feed the decision through the ProviderData CLI
(the same ValidationFindingsCore.Apply the host dispatcher calls) and check the run outcome and the result.
"""
from __future__ import annotations

import copy
import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PROJECT_PATH = r"C:\w\Demo.PrjPcb"
PROJECT = ("[Document1]\r\nDocumentPath=Board.SchDoc\r\n[Document2]\r\nDocumentPath=Layout\\Board.PcbDoc\r\n"
           "[Document3]\r\nDocumentPath=..\\Shared\\Power.SchDoc\r\n")
HTML = {"path": r"C:\w\out\Board.html", "bytes": 11802, "sha256": "a" * 64}
STATUS = {"path": r"C:\w\out\Status Report.Txt", "bytes": 167, "sha256": "b" * 64}


def run_result(output: str, generator: str, files: list[dict] | None = None, accepted: bool = True) -> dict:
    return {"status": "succeeded", "output_medium": "Check", "native_results": [{"output": output, "generator": generator, "accepted": accepted}],
            "files": [HTML, STATUS] if files is None else files}


def err(cls: str, source: str, text: str, document: str = "", callback: str | None = None) -> dict:
    row = {"message_class": cls, "source": source, "text": text, "document": document}
    if callback is not None:
        row["callback_process"] = callback
    return row


FOOTPRINT = err("[Fatal Error]", "Footprint Comparison Report", "Footprint Comparison Validation failed")
DRC_ERROR = err("[Error]", "Design Rules Check", "Clearance Constraint: Between Pad R1-1 and Track", r"C:\w\Layout\Board.PcbDoc")
DRC_FAIL = err("[Fatal Error]", "Design Rules Check", r"Cannot open file C:\w\Board.PcbDoc")
OUTPUT_GENERATOR = err("[Error]", "Output Generator", "Cannot create output file")
COMPILER_OWN = err("[Error]", "Compiler", "Duplicate Net Names Bus Slice N000-1[7..0]", r"C:\w\Board.SchDoc")
COMPILER_OTHER = err("[Error]", "Compiler", "Net NetC1_2 has no driving source", r"C:\w\Other.SchDoc")
COMPILER_FATAL = err("[Fatal Error]", "Compiler", "Sheet symbol references missing file", r"C:\w\Board.SchDoc")
ERC = ("Electrical Rules Check", "ERC")
# BOM Checks rows as captured live (Harness_Demo_PCB_A / Harness_Demo_Prj, Altium 26.12): BOM_Violations, native generator "BOM".
BOM_RUN = ("BOM Checks", "BOM")
BOM_PROJECT = PROJECT + "[Document4]\r\nDocumentPath=Demo.BomDoc\r\n"
CROSS_PROBE = "ActiveBOM:CrossProbeWithDesignators"
BOM_NO_SOLUTIONS = err("[Fatal Error]", "BOM", "No solutions", r"C:\w\Demo.BomDoc", CROSS_PROBE)
BOM_AMBIGUOUS = err("[Fatal Error]", "BOM", "Ambiguous component parameters", r"C:\w\Demo.BomDoc", CROSS_PROBE)
BOM = {"project_text": BOM_PROJECT}


def decide(tmp_path: Path, result: dict, errors: list[dict], *, action: str = "outjob.run", count: int | None = None, truncated: bool = False,
           project_path: str = PROJECT_PATH, project_text: str = PROJECT) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    data = {"action": action, "action_result": result, "new_error_count": len(errors) if count is None else count,
            "truncated": truncated, "new_errors": errors, "project_text": project_text, "project_path": project_path}
    path = tmp_path / "input.json"
    path.write_text(json.dumps(data))
    run = subprocess.run(["dotnet", str(CLI), "validation-findings", "--input", str(path)], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


CASES = [
    # (id, result, errors, kwargs, expected reason or None = run stays succeeded)
    ("drc-error-row-with-fresh-report", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {}, None),
    ("own-warning-row", run_result("Design Rules Check", "DRC"), [dict(DRC_ERROR, message_class=" [Warning] ")], {}, None),
    # A [Fatal Error] row never counts, own source or not; it fails the run.
    ("footprint-fatal-row-fails", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {}, "fatal_error_row"),
    ("drc-fatal-with-fresh-report-fails", run_result("Design Rules Check", "DRC"), [DRC_FAIL], {}, "fatal_error_row"),
    # The class is matched exactly; the text never sets the severity.
    ("erc-compiler-empty-class-fatal-text", run_result(*ERC), [dict(COMPILER_OWN, message_class="", text="Fatal Error: cannot open sheet")], {}, "message_class_not_proven"),
    ("erc-compiler-unknown-class", run_result(*ERC), [dict(COMPILER_OWN, message_class="[Hint]")], {}, "message_class_not_proven"),
    ("erc-compiler-violation-class", run_result(*ERC), [dict(COMPILER_OWN, message_class="[Violation]")], {}, "message_class_not_proven"),
    ("own-source-empty-class", run_result("Design Rules Check", "DRC"), [dict(DRC_ERROR, message_class="")], {}, "message_class_not_proven"),
    ("erc-compiler-warning-of-own-project", run_result(*ERC), [dict(COMPILER_OWN, message_class="[Warning]")], {}, None),
    # Membership by full normalized path against the run project's own documents, never by file name.
    ("erc-compiler-same-name-other-folder", run_result(*ERC), [dict(COMPILER_OWN, document=r"C:\other\Board.SchDoc")], {}, "error_not_from_validation_output"),
    ("erc-compiler-bare-file-name", run_result(*ERC), [dict(COMPILER_OWN, document="Board.SchDoc")], {}, "error_not_from_validation_output"),
    ("erc-compiler-path-case-and-slashes", run_result(*ERC), [dict(COMPILER_OWN, document="c:/W/layout/./BOARD.pcbdoc")], {}, None),
    ("erc-compiler-document-outside-project-folder", run_result(*ERC), [dict(COMPILER_OWN, document=r"C:\Shared\Power.SchDoc")], {}, None),
    ("erc-compiler-device-path", run_result(*ERC), [dict(COMPILER_OWN, document=r"\\?\C:\w\Board.SchDoc")], {}, "error_not_from_validation_output"),
    ("A-display-name-is-not-a-source", run_result("Output Generator", "DRC"), [OUTPUT_GENERATOR], {}, "error_not_from_validation_output"),
    ("B-drc-named-compiler-without-erc", run_result("Compiler", "DRC"), [COMPILER_OWN], {}, "error_not_from_validation_output"),
    ("C-erc-compiler-error-of-own-project", run_result("Electrical Rules Check", "ERC"), [COMPILER_OWN], {}, None),
    ("C-erc-compiler-error-of-other-project", run_result("Electrical Rules Check", "ERC"), [COMPILER_OTHER], {}, "error_not_from_validation_output"),
    ("C-erc-compiler-fatal-error", run_result("Electrical Rules Check", "ERC"), [COMPILER_FATAL], {}, "fatal_error_row"),
    ("C-erc-compiler-row-without-document", run_result("Electrical Rules Check", "ERC"), [dict(COMPILER_OWN, document="")], {}, "error_not_from_validation_output"),
    # A fatal row wins over a missing report (main ruling 02:13): it is the more specific cause.
    ("D-generator-failure-without-report", run_result("Design Rules Check", "DRC", files=[STATUS]), [DRC_FAIL], {}, "fatal_error_row"),
    ("D-empty-report-is-not-fresh", run_result("Design Rules Check", "DRC", files=[dict(HTML, bytes=0), STATUS]), [DRC_FAIL], {}, "fatal_error_row"),
    ("D-footprint-fatal-without-report", run_result("Footprint Comparison Report", "FootprintComparison", files=[STATUS]), [FOOTPRINT], {}, "fatal_error_row"),
    ("D-error-row-without-report", run_result("Design Rules Check", "DRC", files=[STATUS]), [DRC_ERROR], {}, "no_fresh_report"),
    ("D-empty-error-report-is-not-fresh", run_result("Design Rules Check", "DRC", files=[dict(HTML, bytes=0), STATUS]), [DRC_ERROR], {}, "no_fresh_report"),
    ("truncated-delta", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {"truncated": True}, "messages_incomplete"),
    # The row sample is capped, so more new errors than rows means rows were not captured; the decision fails it even
    # when the truncated flag was not set.
    ("uncaptured-error-rows", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {"count": 3}, "messages_incomplete"),
    ("uncaptured-rows-flagged-truncated", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {"count": 3, "truncated": True}, "messages_incomplete"),
    # The project file's own path roots its documents: a drive-root or UNC project works; a relative or empty path
    # cannot root anything, so a compiler row never matches.
    ("erc-compiler-drive-root-project", run_result(*ERC), [dict(COMPILER_OWN, document=r"C:\Board.SchDoc")], {"project_path": r"C:\Demo.PrjPcb"}, None),
    ("erc-compiler-unc-project", run_result(*ERC), [dict(COMPILER_OWN, document=r"\\srv\share\w\Board.SchDoc")], {"project_path": r"\\srv\share\w\Demo.PrjPcb"}, None),
    ("erc-compiler-relative-project-path", run_result(*ERC), [dict(COMPILER_OWN, document=r"w\Board.SchDoc")], {"project_path": r"w\Demo.PrjPcb"}, "error_not_from_validation_output"),
    ("erc-compiler-empty-project-path", run_result(*ERC), [COMPILER_OWN], {"project_path": ""}, "error_not_from_validation_output"),
    ("erc-compiler-nt-object-path", run_result(*ERC), [dict(COMPILER_OWN, document=r"\??\C:\w\Board.SchDoc")], {}, "error_not_from_validation_output"),
    ("erc-compiler-nt-object-path-unc-form", run_result(*ERC), [dict(COMPILER_OWN, document=r"\\??\C:\w\Board.SchDoc")], {}, "error_not_from_validation_output"),
    ("several-validation-outputs", dict(run_result("Design Rules Check", "DRC"), native_results=[
        {"output": "Design Rules Check", "generator": "DRC", "accepted": True},
        {"output": "Footprint Comparison Report", "generator": "FootprintComparison", "accepted": True}]), [FOOTPRINT], {}, "not_single_validation_output"),
    ("rejected-validation-output", run_result("Footprint Comparison Report", "FootprintComparison", accepted=False), [FOOTPRINT], {}, "not_single_validation_output"),
    ("pdf-run-compiler-errors", dict(run_result("__container__", "pdf"), files=[{"path": r"C:\w\out\Job.PDF", "bytes": 870330}]), [COMPILER_OWN, COMPILER_OWN], {}, "not_single_validation_output"),
    ("one-foreign-error-fails-all", run_result("Design Rules Check", "DRC"), [DRC_ERROR, OUTPUT_GENERATOR], {}, "error_not_from_validation_output"),
    ("run-not-succeeded", dict(run_result("Design Rules Check", "DRC"), status="failed"), [DRC_ERROR], {}, "run_not_succeeded"),
    # BOM Checks: a [Fatal Error] row is a finding only as a BOM violation row of the project's own BomDoc.
    ("bom-fatal-violation-rows", run_result(*BOM_RUN), [BOM_AMBIGUOUS, BOM_NO_SOLUTIONS], BOM, None),
    ("bom-error-row", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, message_class="[Error]")], BOM, None),
    ("bom-fatal-without-callback", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, callback_process="")], BOM, "fatal_error_row"),
    ("bom-fatal-other-callback", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, callback_process="ActiveBOM:Open")], BOM, "fatal_error_row"),
    ("bom-fatal-bomdoc-not-in-project", run_result(*BOM_RUN), [BOM_NO_SOLUTIONS], {}, "fatal_error_row"),
    ("bom-fatal-bare-document", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, document="Demo.BomDoc")], BOM, "fatal_error_row"),
    ("bom-fatal-non-bomdoc-document", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, document=r"C:\w\Board.SchDoc")], BOM, "fatal_error_row"),
    ("bom-fatal-view-name-source", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, source="BOM Checks")], BOM, "fatal_error_row"),
    ("bom-fatal-output-generator", run_result(*BOM_RUN), [dict(BOM_NO_SOLUTIONS, source="Output Generator")], BOM, "fatal_error_row"),
    ("bom-fatal-without-report", run_result(*BOM_RUN, files=[STATUS]), [BOM_NO_SOLUTIONS], BOM, "no_fresh_report"),
    ("drc-fatal-with-bom-callback", run_result("Design Rules Check", "DRC"), [dict(BOM_NO_SOLUTIONS, source="Design Rules Check")], BOM, "fatal_error_row"),
    ("release-run", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {"action": "release.run"}, "not_outjob_run"),
    ("package-compile", run_result("Design Rules Check", "DRC"), [DRC_ERROR], {"action": "library.package.compile"}, "not_outjob_run"),
]


@pytest.mark.parametrize("result,errors,kwargs,reason", [case[1:] for case in CASES], ids=[case[0] for case in CASES])
def test_run_outcome(tmp_path: Path, result: dict, errors: list[dict], kwargs: dict, reason: str | None) -> None:
    out = decide(tmp_path, copy.deepcopy(result), errors, **kwargs)
    assert out["reason"] == reason
    assert out["run_fails"] is (reason is not None)
    if reason is not None:
        assert "validation_findings" not in (out["result"] or {})


def test_kept_run_returns_its_result_with_the_findings(tmp_path: Path) -> None:
    result = run_result("Design Rules Check", "DRC")
    out = decide(tmp_path, copy.deepcopy(result), [DRC_ERROR])
    kept = out["result"]
    assert {key: value for key, value in kept.items() if key != "validation_findings"} == result
    findings = kept["validation_findings"]
    assert findings["count"] == 1 and findings["output_type"] == "drc" and findings["authority"] == "native_messages"
    assert findings["reports"] == [HTML["path"]]
    assert findings["findings"] == [{"source": "Design Rules Check", "message_class": "[Error]", "text": DRC_ERROR["text"], "document": DRC_ERROR["document"]}]


def test_bom_violation_rows_keep_their_fatal_class(tmp_path: Path) -> None:
    out = decide(tmp_path, run_result(*BOM_RUN), [BOM_AMBIGUOUS, BOM_NO_SOLUTIONS], project_text=BOM_PROJECT)
    findings = out["result"]["validation_findings"]
    assert findings["count"] == 2 and findings["output_type"] == "bom-checks"
    assert [(row["message_class"], row["source"], row["text"]) for row in findings["findings"]] == [
        ("[Fatal Error]", "BOM", "Ambiguous component parameters"), ("[Fatal Error]", "BOM", "No solutions")]

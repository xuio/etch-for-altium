"""An OutJob validation run reports proven findings; every doubtful case fails the run.

Validation outputs (DRC, ERC, differences, footprint comparison, ...) write what they find to Altium's Messages panel,
often as errors. outjob.run turns new native errors into NATIVE_MESSAGES_ERROR. The run stays succeeded with
result.validation_findings only when every new error is proven to be a finding of this run: the run ran exactly one
validation output (one per container, refused at plan time otherwise), it wrote a fresh report file, the Messages
delta was read completely, and each error's source is the member's own generator or view name (never the OutJob
display name). For ERC, a compiler [Error] whose document belongs to the run's project also counts; a compiler
[Fatal Error] or a row from another project never does. These tests feed the decision through the ProviderData CLI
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
PROJECT = "[Document1]\r\nDocumentPath=Board.SchDoc\r\n[Document2]\r\nDocumentPath=Layout\\Board.PcbDoc\r\n"
HTML = {"path": r"C:\w\out\Board.html", "bytes": 11802, "sha256": "a" * 64}
STATUS = {"path": r"C:\w\out\Status Report.Txt", "bytes": 167, "sha256": "b" * 64}


def run_result(output: str, generator: str, files: list[dict] | None = None, accepted: bool = True) -> dict:
    return {"status": "succeeded", "output_medium": "Check", "native_results": [{"output": output, "generator": generator, "accepted": accepted}],
            "files": [HTML, STATUS] if files is None else files}


def err(cls: str, source: str, text: str, document: str = "") -> dict:
    return {"message_class": cls, "source": source, "text": text, "document": document}


FOOTPRINT = err("[Fatal Error]", "Footprint Comparison Report", "Footprint Comparison Validation failed")
DRC_FAIL = err("[Fatal Error]", "Design Rules Check", r"Cannot open file C:\w\Board.PcbDoc")
OUTPUT_GENERATOR = err("[Error]", "Output Generator", "Cannot create output file")
COMPILER_OWN = err("[Error]", "Compiler", "Duplicate Net Names Bus Slice N000-1[7..0]", "Board.SchDoc")
COMPILER_OTHER = err("[Error]", "Compiler", "Net NetC1_2 has no driving source", "Other.SchDoc")
COMPILER_FATAL = err("[Fatal Error]", "Compiler", "Sheet symbol references missing file", "Board.SchDoc")


def decide(tmp_path: Path, result: dict, errors: list[dict], *, action: str = "outjob.run", count: int | None = None, truncated: bool = False) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    data = {"action": action, "action_result": result, "new_error_count": len(errors) if count is None else count,
            "truncated": truncated, "new_errors": errors, "project_text": PROJECT}
    path = tmp_path / "input.json"
    path.write_text(json.dumps(data))
    run = subprocess.run(["dotnet", str(CLI), "validation-findings", "--input", str(path)], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


CASES = [
    # (id, result, errors, kwargs, expected reason or None = run stays succeeded)
    ("footprint-finding-with-fresh-report", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {}, None),
    ("A-display-name-is-not-a-source", run_result("Output Generator", "DRC"), [OUTPUT_GENERATOR], {}, "error_not_from_validation_output"),
    ("B-drc-named-compiler-without-erc", run_result("Compiler", "DRC"), [COMPILER_OWN], {}, "error_not_from_validation_output"),
    ("C-erc-compiler-error-of-own-project", run_result("Electrical Rules Check", "ERC"), [COMPILER_OWN], {}, None),
    ("C-erc-compiler-error-of-other-project", run_result("Electrical Rules Check", "ERC"), [COMPILER_OTHER], {}, "error_not_from_validation_output"),
    ("C-erc-compiler-fatal-error", run_result("Electrical Rules Check", "ERC"), [COMPILER_FATAL], {}, "error_not_from_validation_output"),
    ("C-erc-compiler-row-without-document", run_result("Electrical Rules Check", "ERC"), [dict(COMPILER_OWN, document="")], {}, "error_not_from_validation_output"),
    ("D-generator-failure-without-report", run_result("Design Rules Check", "DRC", files=[STATUS]), [DRC_FAIL], {}, "no_fresh_report"),
    ("D-empty-report-is-not-fresh", run_result("Design Rules Check", "DRC", files=[dict(HTML, bytes=0), STATUS]), [DRC_FAIL], {}, "no_fresh_report"),
    ("truncated-delta", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {"truncated": True}, "messages_incomplete"),
    ("uncaptured-error-rows", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {"count": 3}, "messages_incomplete"),
    ("several-validation-outputs", dict(run_result("Design Rules Check", "DRC"), native_results=[
        {"output": "Design Rules Check", "generator": "DRC", "accepted": True},
        {"output": "Footprint Comparison Report", "generator": "FootprintComparison", "accepted": True}]), [FOOTPRINT], {}, "not_single_validation_output"),
    ("rejected-validation-output", run_result("Footprint Comparison Report", "FootprintComparison", accepted=False), [FOOTPRINT], {}, "not_single_validation_output"),
    ("pdf-run-compiler-errors", dict(run_result("__container__", "pdf"), files=[{"path": r"C:\w\out\Job.PDF", "bytes": 870330}]), [COMPILER_OWN, COMPILER_OWN], {}, "not_single_validation_output"),
    ("one-foreign-error-fails-all", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT, OUTPUT_GENERATOR], {}, "error_not_from_validation_output"),
    ("run-not-succeeded", dict(run_result("Footprint Comparison Report", "FootprintComparison"), status="failed"), [FOOTPRINT], {}, "run_not_succeeded"),
    ("release-run", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {"action": "release.run"}, "not_outjob_run"),
    ("package-compile", run_result("Footprint Comparison Report", "FootprintComparison"), [FOOTPRINT], {"action": "library.package.compile"}, "not_outjob_run"),
]


@pytest.mark.parametrize("result,errors,kwargs,reason", [case[1:] for case in CASES], ids=[case[0] for case in CASES])
def test_run_outcome(tmp_path: Path, result: dict, errors: list[dict], kwargs: dict, reason: str | None) -> None:
    out = decide(tmp_path, copy.deepcopy(result), errors, **kwargs)
    assert out["reason"] == reason
    assert out["run_fails"] is (reason is not None)
    if reason is not None:
        assert "validation_findings" not in (out["result"] or {})


def test_kept_run_returns_its_result_with_the_findings(tmp_path: Path) -> None:
    result = run_result("Footprint Comparison Report", "FootprintComparison")
    out = decide(tmp_path, copy.deepcopy(result), [FOOTPRINT])
    kept = out["result"]
    assert {key: value for key, value in kept.items() if key != "validation_findings"} == result
    findings = kept["validation_findings"]
    assert findings["count"] == 1 and findings["output_type"] == "footprint-comparison" and findings["authority"] == "native_messages"
    assert findings["reports"] == [HTML["path"]]
    assert findings["findings"] == [{"source": "Footprint Comparison Report", "message_class": "[Fatal Error]", "text": "Footprint Comparison Validation failed", "document": None}]

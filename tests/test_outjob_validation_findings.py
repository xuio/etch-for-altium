"""An OutJob validation run reports its findings; it does not fail because it found something.

Validation outputs (DRC, ERC, differences, footprint comparison, ...) write what they find to Altium's Messages panel,
often as errors: a footprint comparison with differences logs "[Fatal Error] Footprint Comparison Validation failed".
outjob.run used to turn any new native error into NATIVE_MESSAGES_ERROR, so a validation run on a design with findings
was reported as failed although its files were written. Now, when every new native error comes from a validation output
of that same run, the run stays succeeded and the errors come back as result.validation_findings. Any other new error
(a compiler error during a PDF run, an output generator failure) or an error row that was not captured still fails.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
DISPATCHER = ROOT / "native/managed-plugin/src/Etch.Plugin/MainThreadDispatcher.cs"

VALIDATION_RESULT = {
    "status": "succeeded",
    "output_medium": "Validation",
    "native_results": [
        {"output": "Design Rules Check", "generator": "DRC", "accepted": True},
        {"output": "Electrical Rules Check", "generator": "ERC", "accepted": True},
        {"output": "Differences Report", "generator": "DiffReport", "accepted": True},
        {"output": "Footprint Comparison Report", "generator": "FootprintComparison", "accepted": True},
    ],
}
PDF_RESULT = {
    "status": "succeeded",
    "output_medium": "Assembly PDF",
    "native_results": [{"output": "__container__", "generator": "pdf", "accepted": False}],
}
FOOTPRINT = {"message_class": "[Fatal Error]", "source": "Footprint Comparison Report", "text": "Footprint Comparison Validation failed", "document": ""}
ERC = {"message_class": "[Error]", "source": "Compiler", "text": "Duplicate Net Names Bus Slice N000-1[7..0] (Inferred)", "document": "Board.PcbDoc"}
GENERATOR = {"message_class": "[Error]", "source": "Output Generator", "text": "Cannot create output file", "document": ""}


def classify(tmp_path: Path, action: str, result: dict, errors: list[dict], count: int | None = None) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    data = {"action": action, "action_result": result, "new_error_count": len(errors) if count is None else count, "new_errors": errors}
    path = tmp_path / "input.json"
    path.write_text(json.dumps(data))
    run = subprocess.run(["dotnet", str(CLI), "validation-findings", "--input", str(path)], capture_output=True, text=True, check=True)
    return json.loads(run.stdout)


def test_footprint_comparison_error_is_a_finding_and_the_run_succeeds(tmp_path: Path) -> None:
    out = classify(tmp_path, "outjob.run", VALIDATION_RESULT, [FOOTPRINT])
    assert out["run_fails"] is False
    findings = out["validation_findings"]
    assert findings["count"] == 1 and findings["authority"] == "native_messages"
    assert findings["findings"] == [{"source": "Footprint Comparison Report", "message_class": "[Fatal Error]", "text": "Footprint Comparison Validation failed", "document": None}]


def test_erc_violations_are_compiler_messages_and_count_as_findings_when_erc_ran(tmp_path: Path) -> None:
    out = classify(tmp_path, "outjob.run", VALIDATION_RESULT, [FOOTPRINT, ERC])
    assert out["run_fails"] is False and out["validation_findings"]["count"] == 2
    without_erc = dict(VALIDATION_RESULT, native_results=[row for row in VALIDATION_RESULT["native_results"] if row["generator"] != "ERC"])
    assert classify(tmp_path, "outjob.run", without_erc, [ERC])["run_fails"] is True


def test_compiler_errors_during_a_pdf_run_still_fail(tmp_path: Path) -> None:
    out = classify(tmp_path, "outjob.run", PDF_RESULT, [ERC, ERC])
    assert out == {"run_fails": True, "validation_findings": None}


def test_an_error_from_another_source_fails_the_whole_run(tmp_path: Path) -> None:
    assert classify(tmp_path, "outjob.run", VALIDATION_RESULT, [FOOTPRINT, GENERATOR])["run_fails"] is True


def test_uncaptured_error_rows_fail_closed(tmp_path: Path) -> None:
    assert classify(tmp_path, "outjob.run", VALIDATION_RESULT, [FOOTPRINT], count=3)["run_fails"] is True


def test_rejected_validation_output_is_not_a_finding_source(tmp_path: Path) -> None:
    rejected = dict(VALIDATION_RESULT, native_results=[{"output": "Footprint Comparison Report", "generator": "FootprintComparison", "accepted": False}])
    assert classify(tmp_path, "outjob.run", rejected, [FOOTPRINT])["run_fails"] is True


@pytest.mark.parametrize("action", ["release.run", "library.package.compile"])
def test_other_actions_keep_failing_on_native_errors(tmp_path: Path, action: str) -> None:
    assert classify(tmp_path, action, VALIDATION_RESULT, [FOOTPRINT])["run_fails"] is True


def test_dispatcher_consults_the_classifier_before_failing_the_run() -> None:
    text = DISPATCHER.read_text()
    check = text.index("job.Messages.Delta.NewErrorCount > 0")
    assert "!TryReportValidationFindings(job, ref nativeResult)" in text[check:check + 200]
    assert 'node["validation_findings"] = findings;' in text

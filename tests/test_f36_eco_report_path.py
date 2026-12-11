"""F36: pcb.eco.preview / pcb.eco.describe name report_path only for a report file this call wrote.

Altium's comparator (ProjectHelper.DoCompare) writes its report only when there are differences; a converged
preview (difference_count 0) leaves no file, so the result must not name one.
"""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _method(text: str, signature: str) -> str:
    start = text.index(signature)
    end = text.find("\n    }\n", start)
    return text[start:end]


def _catalog_description(action: str) -> str:
    return next(row for row in _read(PLUGIN / "CapabilityCatalog.cs").splitlines() if f'new("{action}",' in row)


def test_preview_returns_report_path_only_when_this_call_wrote_the_file():
    text = _read(PLUGIN / "PcbEcoActions.cs")
    core = _method(text, "private static object PreviewCore(")
    assert "report_path = reportPath," not in core   # never the bare planned path
    assert "report_path = reportWritten ? reportPath : null," in core
    # The stamp is taken before DoCompare, so a stale file left at a caller-supplied path does not count.
    before = core.index("var reportStamp = ReportStamp(reportPath);")
    assert before < core.index("new ProjectHelper().DoCompare(")
    assert core.index("var reportWritten = ReportWritten(reportPath, reportStamp);") > core.index("new ProjectHelper().DoCompare(")
    written = _method(text, "internal static bool ReportWritten(")
    assert "File.Exists(path)" in written and "GetLastWriteTimeUtc" in written


def test_catalog_says_the_report_is_written_only_when_there_are_differences():
    for action in ("pcb.eco.preview", "pcb.eco.describe"):
        line = _catalog_description(action)
        assert "only when there are differences" in line, action
        assert "report_path is null" in line, action
        assert "and returns that path as report_path." not in line, action


def test_upgrade_gate_baseline_carries_the_new_side_file_text():
    baseline = _read(ROOT / "config" / "upgrade-gate-baseline.json")
    assert baseline.count("only when there are differences") >= 2

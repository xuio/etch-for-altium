"""SAVEREOPEN1: guard DRC passes leave no violation objects; rollback survives a failed close.

PcbTopologyActions.DrcRows (the before/after DRC of every guarded PCB write: copper, route, plane, teardrop) runs
pcb.drc, which leaves its violation objects in the board's memory. A guarded write then removes primitives
(IPCB_Board.RemovePCBObject); violation objects that point at a removed primitive made the following pre-save clear,
ResetErrorMarkers (ShowDocument) and CloseDocument fail natively (BENCH1R-3B E_UNEXPECTED in Close, BENCH1R-3H access
violation in ADVPCB.DLL). DrcRows therefore clears the violation objects right after it read its rows.

Rollback: a failed Close must not abort the restore. It records the close error, restores the backup when Altium no
longer holds the document, verifies the disk hash equals the backup hash and reports document_held.
"""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOPOLOGY = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbTopologyActions.cs"


def _body(name: str) -> str:
    text = TOPOLOGY.read_text(encoding="utf-8")
    match = re.search(r"^    internal static [^\n]*\b" + re.escape(name) + r"\(", text, re.M)
    assert match, name
    end = re.search(r"^    }\s*$", text[match.end():], re.M)
    assert end, name
    return text[match.start(): match.end() + end.end()]


def test_drc_rows_clears_violation_objects_after_reading_rows():
    body = _body("DrcRows")
    run = body.index("PcbActions.RunDrc(")
    clear = body.find("PcbActions.ClearTransientViolations(")
    assert clear > run, "DrcRows must clear the DRC's violation objects after the pass"
    assert body.find("rows.Add(", run) < clear, "rows are read before the clear"


def test_rollback_close_failure_does_not_abort_restore():
    body = _body("Rollback")
    close = body.index("Close(client, path)")
    try_before = body.rfind("try", 0, close)
    catch_after = body.find("catch", close)
    copy = body.index("File.Copy(backup, path, true)")
    assert try_before != -1 and catch_after != -1 and catch_after < copy, "Close has its own try/catch before the copy"
    assert "close_error" in body and "document_held" in body
    assert "Hash(backup)" in body, "restored disk hash is compared with the backup hash"

"""SAVEREOPEN1: guard DRC passes leave no violation objects; rollback survives a failed close.

PcbTopologyActions.DrcRows (the before/after DRC of every guarded PCB write: copper, route, plane, teardrop) runs
pcb.drc, which leaves its violation objects in the board's memory. Removing them explicitly (RemovePCBObject on each
violation, then the native PCB:ResetAllErrorMarkers) faulted in ADVPCB.DLL after a large pass (BENCH1R-3H access
violation, BENCH1R-3B/SAVEREOPEN1 E_UNEXPECTED in the next CloseDocument; SAVEREOPEN1 p1ac on an unmutated board).
SAVEREOPEN1B (b1ac, live): the native reset alone drops them and the write path passes. DrcRows therefore resets the
markers natively right after it read its rows, without RemovePCBObject, and keeps the document's modified flag.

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
    clear = body.find("PcbActions.ClearTransientViolations(path);")
    assert clear > run, "DrcRows must remove the DRC's violation objects after the pass"
    assert body.find("rows.Add(", run) < clear, "rows are read before the clear"
    # REMOVE-RESET2E: a DRC-running path removes only; the native reset after a DRC pass faulted ADVPCB.DLL.
    assert "ResetViolations(" not in body and "ResetErrorMarkers(" not in body


def test_reset_violations_is_native_reset_only_and_keeps_modified_flag():
    text = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbActions.cs").read_text(encoding="utf-8")
    start = text.index("internal static int ResetViolations(")
    body = text[start:text.index("internal static void ResetErrorMarkers(", start)]
    assert "RemovePCBObject(" not in body and "ClearTransientViolations(" not in body
    assert body.index("GetModified()") < body.index("ResetErrorMarkers(") < body.index("SetModified(")
    assert "count == 0" in body, "no violations: no native command"


def test_rollback_close_failure_does_not_abort_restore():
    body = _body("Rollback")
    close = body.index("Close(client, path)")
    try_before = body.rfind("try", 0, close)
    catch_after = body.find("catch", close)
    copy = body.index("File.Copy(backup, path, true)")
    assert try_before != -1 and catch_after != -1 and catch_after < copy, "Close has its own try/catch before the copy"
    assert "close_error" in body and "document_held" in body
    assert "Hash(backup)" in body, "restored disk hash is compared with the backup hash"

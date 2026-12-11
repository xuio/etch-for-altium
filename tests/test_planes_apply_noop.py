"""BATCH-FIX2 bug 2 (PLANE-NET1C jobs 4eeeecee/3a05f75d): a pcb.planes.apply that changes nothing saved anyway and
changed the PcbDoc hash. A no-change apply now writes nothing: no save, the modified flag cleared, the disk hash
checked equal to the input, reply status "unchanged" with saved false."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOPO = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "PcbTopologyActions.cs"


def _body() -> str:
    text = TOPO.read_text(encoding="utf-8")
    start = text.index("internal static object PlanesApply(")
    nxt = re.compile(r"^    (?:internal|private|public) static ", re.M).search(text, start + 10)
    return text[start:nxt.start() if nxt else len(text)]


def test_noop_apply_returns_before_the_save():
    body = _body()
    unchanged = body.find('status = "unchanged"')
    assert unchanged != -1, "no-change branch missing"
    assert unchanged < body.index("SaveReopen(client, context)"), "the no-change reply must come before the save"
    assert -1 < body.find("if (changes == 0)") < unchanged


def test_noop_reply_says_not_saved_and_checks_the_disk_hash():
    body = _body()
    reply = body[body.index('status = "unchanged"'):]
    reply = reply[:reply.index("};")]
    assert "saved = false" in reply and "output_sha256 = inputSha" in reply
    assert "SetModified(false)" in body and "PLANES_NOOP_FILE_CHANGED" in body


def test_every_mutating_branch_counts_a_change():
    body = _body()
    assert body.count("changes++") >= 4  # internal-plane assign/repair, split-region assign, stale delete, migrate
    assert 'status = "applied"' in body and "saved = true" in body

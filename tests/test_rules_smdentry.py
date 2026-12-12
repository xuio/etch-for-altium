"""RULESKINDSMD1: an SMD Entry rule (.RUL kind SMDEntry) no longer blocks pcb.rules.export, and copper check
lists it as native only (never a silent drop).

CALIB19 (job ec8a688a): the S board's export failed RULES_EXPORT_KIND_UNQUALIFIED "Rule kinds not in the kind
table: SMDEntry". Native kind eRule_SMDPADEntry, label "SMD Entry" and the getters GetState_Can_Side/_Corner/
_AnyAngle/_IgnoreFirstCorner come from the AD26 interop (static); the .RUL value keys below are illustrative
(unverified): drc_rules keeps any non-common key as a value.
"""

from __future__ import annotations

import re
from pathlib import Path

from etch_for_altium import copper_check, drc_rules
from test_copper_check import CALIB_C1_RUL, CLEAN_PADS, clean_nets, write

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SMD_ENTRY = ("|RULEKIND=SMDEntry|SCOPE1EXPRESSION=All|SCOPE2EXPRESSION=All|NAME=SMDEntry|ENABLED=TRUE|PRIORITY=1"
             "|SIDE=TRUE|CORNER=FALSE|ANYANGLE=FALSE|IGNOREFIRSTCORNER=FALSE\r\n")


def _rul(tmp_path: Path) -> str:
    rul = tmp_path / "smdentry.rul"
    rul.write_bytes(open(CALIB_C1_RUL, "rb").read() + SMD_ENTRY.encode("latin-1"))
    return str(rul)


def test_smdentry_is_in_the_export_kind_table() -> None:
    text = (PLUGIN / "RulFileProjection.cs").read_text(encoding="utf-8")
    rows = {k: (n, c, l) for k, n, c, l in re.findall(r'\["(\w+)"\] = \("(eRule_\w+)", \("([^"]+)", "([^"]+)"\)\)', text)}
    assert rows.get("SMDEntry") == ("eRule_SMDPADEntry", "SMT", "SMD Entry")


def test_smdentry_pull_reads_its_native_fields() -> None:
    text = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    line = text[text.index('"eRule_SMDPADEntry" =>'):].split("},", 1)[0]
    for field, getter in (("side", "Can_Side"), ("corner", "Can_Corner"), ("any_angle", "Can_AnyAngle"),
                          ("ignore_first_corner", "Can_IgnoreFirstCorner")):
        assert f"{field} = ((PCB.IPCB_SMDPADEntryConstraint)value).GetState_{getter}()" in line


def test_smdentry_rule_is_native_only_with_its_reason(tmp_path: Path) -> None:
    rs = drc_rules.load(_rul(tmp_path))
    entry = [n for n in rs.native_only if n["kind"] == "SMDEntry"]
    assert entry == [{"rule": "SMDEntry", "kind": "SMDEntry", "reason": "rule kind SMDEntry not checked offline"}]


def test_copper_check_runs_with_smdentry_in_rules(tmp_path: Path) -> None:
    cp, xp = write(tmp_path, clean_nets(), CLEAN_PADS)
    base = copper_check.check_files([cp], [xp], top=50, rules=str(CALIB_C1_RUL))
    v = copper_check.check_files([cp], [xp], top=50, rules=_rul(tmp_path))
    assert v["counts"] == base["counts"] and v["ok"] == base["ok"]
    assert v["coverage"]["checked_classes"] == base["coverage"]["checked_classes"]
    assert {"rule": "SMDEntry", "kind": "SMDEntry", "reason": "rule kind SMDEntry not checked offline"} \
        in v["coverage"]["native_only"]

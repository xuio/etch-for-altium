"""REPOURFAULT1: design.pcb.apply's test-only fault points are a closed list, and `after-repour` fires after a real repour.

REPOURLIVE1 found that an unknown `fault_after` was ignored (the apply went through, so a rollback test proved nothing)
and that no point could fail after the move/route repour (repour_overlap) and before the save.
"""
from __future__ import annotations

import json
from pathlib import Path
import re

import pytest

from etch_for_altium import etch_board_place, etch_cli

ROOT = Path(__file__).resolve().parents[1]
CS = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "DesignPcbStateActions.cs"


def _apply_body() -> str:
    text = CS.read_text(encoding="utf-8")
    start = text.index("internal static object Apply(IClient client, JsonElement parameters)")
    return text[start:text.index("catch (Exception error)", start)]


def test_fault_points_are_one_closed_list_in_worker_and_host():
    text = CS.read_text(encoding="utf-8")
    match = re.search(r"internal static readonly string\[\] FaultPoints = \[(.*?)\];", text)
    assert match, "DesignPcbStateActions.FaultPoints missing"
    assert tuple(re.findall(r'"([^"]+)"', match.group(1))) == etch_board_place.FAULT_POINTS == ("first-setter", "after-repour")
    body = _apply_body()
    check = body.index("!FaultPoints.Contains(requestedFault, StringComparer.Ordinal)")
    assert body.index('"PCB_APPLY_FAULT_INVALID"') > check


def test_unknown_fault_is_refused_before_any_write():
    body = _apply_body()
    refusal = body.index('throw new ApiException(400, "PCB_APPLY_FAULT_INVALID"')
    assert body.index('"fault_after"') < refusal, "fault_after must pass the unknown-field guard first"
    for write in ("ServerConfig.Load()", "OutputFolders.Prepare(", "ProviderStateLock.Acquire(", "StampWrite(journalPath, journal)"):
        assert refusal < body.index(write), write


def test_after_repour_fires_after_a_real_repour_and_before_the_save_inside_the_rollback():
    body = _apply_body()
    repour = body.index("repoured = PcbCopperApplyActions.RepourOverlapping(board, pours, changedCopper);")
    fires = body.index('if (faultAfter == "after-repour" && repoured.Count != 0)')
    injected = body.index('"INJECTED_FAULT"', fires)
    not_reached = body.index("AfterRepourNotReached(faultAfter);", injected)
    save = body.index('document.DoSafeFileSave("")')
    assert repour < fires < injected < not_reached < save, "after-repour: after repour_overlap, before the save"
    assert "try" in body[:repour], "inside the apply try, so the catch rolls back"


def test_refusal_codes_are_registered_and_documented():
    from etch_for_altium.etch_errors import CODES  # noqa: PLC0415

    docs = (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
    for code in ("PCB_APPLY_FAULT_INVALID", "PCB_APPLY_FAULT_NOT_REACHED"):
        assert code in CODES and f"`{code}`" in docs, code
    params = json.loads((ROOT / "generated" / "action-params.json").read_text(encoding="utf-8"))["actions"]["design.pcb.apply"]
    assert params["errors"].get("PCB_APPLY_FAULT_INVALID") == 400
    assert "PCB_APPLY_FAULT_NOT_REACHED" not in params["errors"], "test-only private step, not an action error"
    hook = CS.read_text(encoding="utf-8")
    hook = hook[hook.index("private static void AfterRepourNotReached("):]
    assert '"PCB_APPLY_FAULT_NOT_REACHED"' in hook[:hook.index("private static void Fault(")]
    cli = (ROOT / "docs" / "CLI-REFERENCE.md").read_text(encoding="utf-8")
    assert "`--fault-after first-setter|after-repour`" in cli and "PCB_APPLY_FAULT_INVALID" in cli


@pytest.mark.parametrize("point", etch_board_place.FAULT_POINTS)
def test_cli_accepts_each_fault_point(point):
    args = etch_cli.build_parser().parse_args(["board", "place", "B.PrjPcb", "--fault-after", point])
    assert args.fault_after == point


@pytest.mark.parametrize("bad", ["repour_overlap", "after_repour", "save"])
def test_cli_refuses_other_names(bad):
    with pytest.raises(SystemExit):
        etch_cli.build_parser().parse_args(["board", "place", "B.PrjPcb", "--fault-after", bad])

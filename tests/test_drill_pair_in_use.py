"""pcb.drill_pairs.apply replace mode refuses, before the backup, to drop a drill pair that vias still use
(DRILL-PAIR-REMOVE-USED): AD26 re-creates the pair of every used span on save, so the removal only failed at
readback. The decision is DrillPairRemovalCore.UsedRemovals (driven through ProviderDataCli); the action wiring and
the registry/doc entries are source assertions."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"
DRILL = (POC / "PcbDrillActions.cs").read_text()
HOLE = (POC / "PcbHoleActions.cs").read_text()


def _blocked(existing: list[str], requested: list[str], used: list[str]) -> list[dict]:
    args = ["dotnet", str(ensure_cli()), "drill-pair-removal"]
    for flag, values in (("--existing", existing), ("--requested", requested), ("--used", used)):
        for value in values:
            args += [flag, value]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)["blocked"]


def test_a_dropped_pair_that_vias_use_is_blocked_with_its_via_count():
    blocked = _blocked(["Top Layer|Bottom Layer|regular|true", "Top Layer|int1_power|regular|false"],
                       ["Top Layer|Bottom Layer|regular"], ["Top Layer|Bottom Layer|7", "Top Layer|int1_power|1"])
    assert blocked == [{"start_layer": "Top Layer", "stop_layer": "int1_power", "kind": "regular", "via_count": 1}]


def test_unused_platform_backdrill_and_still_covered_pairs_are_not_blocked():
    existing = ["Top Layer|Bottom Layer|regular|true", "Top Layer|L2|microvia|false", "L3|Bottom Layer|regular|false",
                "Top Layer|L3|backdrill|false"]
    # The L2 span stays covered by a requested pair given in the other layer order and case; L3~Bottom has no vias;
    # vias never use a backdrill pair, so its span count does not hold it.
    used = ["Top Layer|Bottom Layer|4", "l2|TOP LAYER|3", "Top Layer|L3|2"]
    assert _blocked(existing, ["L2|Top Layer|regular"], used) == []


def test_a_requested_backdrill_pair_does_not_keep_a_used_span():
    blocked = _blocked(["Top Layer|L2|regular|false"], ["Top Layer|L2|backdrill"], ["Top Layer|L2|2"])
    assert [(item["stop_layer"], item["via_count"]) for item in blocked] == [("L2", 2)]


def test_apply_refuses_in_use_removals_before_the_backup():
    body = DRILL[DRILL.index("internal static object Apply("):DRILL.index("private sealed record Context(")]
    check = body.index("DrillPairRemovalCore.UsedRemovals(")
    assert body.index('mode == "replace"') < check < body.index("var backup = Backup(context.Path);")
    assert 'throw new ApiException(409, "DRILL_PAIR_IN_USE"' in body
    assert "PcbHoleActions.UsedSpanCounts(context.Board)" in body
    assert "internal static Dictionary<string, int> UsedSpanCounts(PCB.IPCB_Board board)" in HOLE


def test_in_use_code_is_registered_and_documented():
    from etch_for_altium import etch_errors
    assert "DRILL_PAIR_IN_USE" in etch_errors.CODES
    assert "DRILL_PAIR_IN_USE" in (ROOT / "docs/ERROR-CODES.md").read_text()
    assert "DRILL_PAIR_IN_USE" in (ROOT / "docs/MANAGED-API.md").read_text()
    assert "DRILL_PAIR_IN_USE" in (ROOT / "CHANGELOG.md").read_text()

"""bom.apply and outjob.activebom.create are promoted; bom.apply's variant route stays seed-only and fails early."""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _maturity(action: str) -> str:
    rows = json.loads((ROOT / "generated/actions.json").read_text())
    rows = rows["actions"] if isinstance(rows, dict) else rows
    return next(row["maturity"] for row in rows if row["action"] == action)


def test_both_actions_are_promoted():
    assert _maturity("bom.apply") == "available"
    assert _maturity("outjob.activebom.create") == "available"
    fixture = json.loads((ROOT / "config/upgrade-gate-fixture.json").read_text())["actions"]
    assert {"bom.apply", "outjob.activebom.create"} <= set(fixture)


def test_variant_updates_are_refused_before_any_write():
    source = (PLUGIN / "BomActions.cs").read_text()
    apply = source[source.index('"bom.apply params"'):]
    guard = apply.index("BOM_VARIANT_UPDATES_CANARY_ONLY")
    assert 'HasRootSegment(Path.GetFullPath(projectPath), "canaries")' in apply[:guard + 400]
    assert guard < apply.index("Backup(p)")
    assert guard < apply.index("DoSafeFileSave")

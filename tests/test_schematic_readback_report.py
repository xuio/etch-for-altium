"""schematic.apply read-back report (B8): a SCHEMATIC_READBACK_MISMATCH names EVERY mismatched id, and for each one
the native id and the object the reopened sheet actually holds there (by UniqueId, else at the expected location).
The SDK-free rule (SchematicReadbackReportCore) is checked on values through ProviderDataCli
`schematic-readback-report`; the Altium-bound wiring in SchematicActions gets a static check."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
ACTIONS = ROOT / "native/managed-plugin/src/Etch.Plugin/SchematicActions.cs"


def report(tmp_path: Path, mismatches: list, readback: list) -> dict:
    cli = ensure_cli()
    path = tmp_path / "readback-report-input.json"
    path.write_text(json.dumps({"mismatches": mismatches, "readback": readback}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(cli), "schematic-readback-report", "--input", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def primitive(unique_id: str, kind: str, x: int, y: int, **specific) -> dict:
    return {"unique_id": unique_id, "location": {"x": x, "y": y}, "specific": {"kind": kind, **specific}}


def test_two_mismatched_ids_give_two_entries_with_native_id_and_object(tmp_path: Path) -> None:
    vbus = primitive("Q7", "power-port", 1000, 2000, text="VBUS")
    wire = primitive("W1", "wire", 50, 60)
    readback = [vbus, wire, primitive("X9", "label", 1000, 2000, text="other")]
    out = report(tmp_path, [
        # P80 vanished: the reopened sheet holds the VBUS port at P80's place under another native id.
        {"id": "P80", "kind": "power-port", "action": "create", "expected": {"at_internal": [1000, 2000], "text": "VBUS"}, "found_by_id": None},
        # W1 kept its id but reads back different geometry.
        {"id": "W1", "kind": "wire", "action": "create", "expected": {"at_internal": [10, 20]}, "found_by_id": wire},
    ], readback)
    assert out["mismatch_count"] == 2
    assert out["mismatches_omitted"] == 0
    first, second = out["mismatches"]
    assert set(first) >= {"id", "kind", "expected", "found_native_id", "found_object"}
    assert (first["id"], first["kind"], first["found_native_id"], first["found_by"]) == ("P80", "power-port", "Q7", "location")
    assert first["found_object"] == vbus
    assert first["expected"] == {"at_internal": [1000, 2000], "text": "VBUS"}
    assert (second["id"], second["found_native_id"], second["found_by"]) == ("W1", "W1", "unique_id")
    assert second["found_object"] == wire


def test_nothing_at_the_place_reports_null(tmp_path: Path) -> None:
    out = report(tmp_path, [{"id": "P1", "kind": "power-port", "action": "create", "expected": {"at_internal": [5, 5]}, "found_by_id": None}],
                 [primitive("A", "wire", 6, 5)])
    entry = out["mismatches"][0]
    assert entry["found_native_id"] is None and entry["found_object"] is None and entry["found_by"] is None


def test_same_kind_wins_over_other_objects_at_the_place(tmp_path: Path) -> None:
    out = report(tmp_path, [{"id": "P2", "kind": "power-port", "action": "create", "expected": {"at_internal": [7, 8]}, "found_by_id": None}],
                 [primitive("J1", "junction", 7, 8), primitive("P9", "power_port", 7, 8)])
    assert out["mismatches"][0]["found_native_id"] == "P9"


def test_cap_twenty_plus_omitted_count(tmp_path: Path) -> None:
    mismatches = [{"id": f"P{i}", "kind": "power-port", "action": "create", "expected": {"at_internal": [i, i]}, "found_by_id": None} for i in range(23)]
    out = report(tmp_path, mismatches, [])
    assert out["mismatch_count"] == 23
    assert len(out["mismatches"]) == 20
    assert out["mismatches_omitted"] == 3
    assert [entry["id"] for entry in out["mismatches"]] == [f"P{i}" for i in range(20)]


def test_apply_collects_every_mismatch_before_throwing() -> None:
    text = ACTIONS.read_text(encoding="utf-8")
    validate = text[text.index('phase = "validate-readback";'):text.index("var focusedReadback")]
    # The loop collects; the one throw comes after it and carries the core's report.
    assert "SchematicReadbackReportCore.Report(" in validate
    assert validate.count('"SCHEMATIC_READBACK_MISMATCH"') == 1
    assert validate.index('"SCHEMATIC_READBACK_MISMATCH"') > validate.index("mismatches.Add(")

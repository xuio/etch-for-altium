"""system.script.apply receipt rows on values (ScriptReceiptCore via ProviderDataCli script-receipt-diff): a script that
edits an open document without PreProcess/PostProcess leaves the file bytes and the modified flag unchanged, so only the
per-document primitive count + content fingerprint can show the edit (live SCRIPT8 variant A: 27 -> 28 primitives in
memory, receipt changed 0)."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from test_copper_inspect import CLI

DOC = r"C:\Etch\instances\par8\EtchProbeTarget\probe.SchDoc"
SHA = "00031268" + "0" * 56
BASE = [f"Parameter|{i}|Name=P{i}" for i in range(27)]


def diff(tmp_path: Path, before: list[dict], after: list[dict]) -> dict:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "rows.json"
    path.write_text(json.dumps({"before": before, "after": after}), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "script-receipt-diff", "--spec", str(path)], text=True, capture_output=True)
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def row(primitives: list[str] | None, modified: bool = False) -> dict:
    return {"path": DOC, "sha256": SHA, "modified": modified, "primitives": primitives}


def test_unregistered_in_memory_edit_shows_changed_1(tmp_path):
    # Variant A: Doc.AddSchObject without PreProcess/SCHM_PrimitiveRegistration/PostProcess: same bytes, flag stays false.
    out = diff(tmp_path, [row(BASE)], [row(BASE + ["Parameter|27|Name=EtchProbe"])])
    assert out["unchanged"] == 0 and len(out["changed"]) == 1
    change = out["changed"][0]
    assert change["before"]["primitives"] == 27 and change["after"]["primitives"] == 28
    assert change["before"]["fingerprint"] != change["after"]["fingerprint"]
    assert change["fields"] == ["primitives", "fingerprint"]


def test_same_count_property_edit_changes_only_the_fingerprint(tmp_path):
    edited = BASE[:-1] + ["Parameter|26|Name=Renamed"]
    change = diff(tmp_path, [row(BASE)], [row(edited)])["changed"][0]
    assert change["before"]["primitives"] == change["after"]["primitives"] == 27
    assert change["fields"] == ["fingerprint"]


def test_iteration_order_alone_is_not_a_change_and_unread_documents_stay_null(tmp_path):
    out = diff(tmp_path, [row(BASE), {"path": DOC + ".pas", "sha256": SHA, "modified": False}],
               [row(list(reversed(BASE))), {"path": DOC + ".pas", "sha256": SHA, "modified": False}])
    assert out["changed"] == [] and out["unchanged"] == 2


def test_registered_edit_lists_the_flag_with_the_content_fields(tmp_path):
    change = diff(tmp_path, [row(BASE)], [row(BASE + ["Parameter|27|Name=EtchProbe"], modified=True)])["changed"][0]
    assert change["fields"] == ["modified", "primitives", "fingerprint"]


def test_fingerprint_is_compact(tmp_path):
    import re
    change = diff(tmp_path, [row(BASE)], [row(BASE[:5])])["changed"][0]
    for side in ("before", "after"):
        assert re.fullmatch(r"sha256:[0-9a-f]{16}", change[side]["fingerprint"])


def sch_row(objects: list[dict]) -> dict:
    return {"path": DOC, "sha256": SHA, "modified": False, "sch_objects": objects}


def sheet(time_text: str, title_raw: str = "Probe") -> list[dict]:
    # A CurrentTime system parameter: Altium's identifier/description show the EVALUATED time, the stored text is "=CurrentTime".
    return [
        {"object_id": "eParameter", "unique_id": "AAAA", "x": 100, "y": 200, "identifier": time_text, "raw_text": "=CurrentTime"},
        {"object_id": "eLabel", "unique_id": "BBBB", "x": 300, "y": 400, "identifier": title_raw, "raw_text": title_raw},
        {"object_id": "eWire", "unique_id": "CCCC", "x": 0, "y": 0, "identifier": "Wire", "raw_text": None},
    ]


def test_evaluated_system_parameter_text_is_not_a_change(tmp_path):
    # SCRIPT-LIVE flag 1: two reads of an UNCHANGED sheet one second apart ("9:37:23 AM" vs "9:37:24 AM") gave changed 1.
    out = diff(tmp_path, [sch_row(sheet("9:37:23 AM"))], [sch_row(sheet("9:37:24 AM"))])
    assert out["changed"] == [] and out["unchanged"] == 1


def test_raw_text_edit_at_same_count_changes_only_the_fingerprint(tmp_path):
    change = diff(tmp_path, [sch_row(sheet("9:37:23 AM"))], [sch_row(sheet("9:37:23 AM", "Probe2"))])["changed"][0]
    assert change["before"]["primitives"] == change["after"]["primitives"] == 3
    assert change["fields"] == ["fingerprint"]


def wire_sheet(middle: tuple[int, int]) -> list[dict]:
    # SCRIPT-FP-GEOM: a 3-vertex wire keys on its location (first vertex) + identifier, so moving the MIDDLE vertex
    # (same count, same location) was invisible (live SCRIPT-LIVE3 f18a35f0: changed 0). Non-text kinds add raw geometry.
    wire = {"object_id": "eWire", "unique_id": "CCCC", "x": 1000, "y": 1000, "identifier": "Wire", "raw_text": None,
            "vertices": [[1000, 1000], list(middle), [2000, 1000]]}
    arc = {"object_id": "eArc", "unique_id": "DDDD", "x": 0, "y": 0, "identifier": "Arc", "raw_text": None,
           "vertices": [], "scalars": [100, 0.0, 90.0]}
    return sheet("9:37:23 AM")[:2] + [wire, arc]


def test_moved_middle_wire_vertex_at_same_count_changes_the_fingerprint(tmp_path):
    change = diff(tmp_path, [sch_row(wire_sheet((1500, 1000)))], [sch_row(wire_sheet((1500, 1200)))])["changed"][0]
    assert change["before"]["primitives"] == change["after"]["primitives"] == 4
    assert change["fields"] == ["fingerprint"]


def test_identical_geometry_keeps_the_fingerprint(tmp_path):
    out = diff(tmp_path, [sch_row(wire_sheet((1500, 1000)))], [sch_row(wire_sheet((1500, 1000)))])
    assert out["changed"] == [] and out["unchanged"] == 1


# SCRIPT-GEOM2: the remaining non-text SCH kinds. The kind -> geometry read lives in the Altium-bound plugin
# (SystemScriptActions.SchGeometry), the key format in ScriptReceiptCore; each group checks both: the plugin reads the
# kind's geometry, and a same-count geometry change moves the fingerprint while identical geometry keeps it.
PLUGIN = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "SystemScriptActions.cs"

GEOMETRY_GROUPS = {
    # group: (object ids the plugin must key, sample object id, before geometry, after geometry)
    "vertices": (["eSignalHarness", "eBlanket"], "eSignalHarness",
                 {"vertices": [[1000, 1000], [1500, 1000], [2000, 1000]]}, {"vertices": [[1000, 1000], [1500, 1300], [2000, 1000]]}),
    "bezier": (["eBezier"], "eBezier",
               {"vertices": [[0, 0], [100, 400], [300, 400], [400, 0]]}, {"vertices": [[0, 0], [100, 500], [300, 400], [400, 0]]}),
    "image": (["eImage"], "eImage", {"vertices": [[2000, 1500]]}, {"vertices": [[2400, 1500]]}),
    "round-rectangle": (["eRoundRectangle"], "eRoundRectangle",
                        {"vertices": [[2000, 1500]], "scalars": [200, 200]}, {"vertices": [[2000, 1500]], "scalars": [300, 200]}),
    "pie": (["ePie"], "ePie", {"vertices": [], "scalars": [500, 0.0, 90.0]}, {"vertices": [], "scalars": [500, 0.0, 135.0]}),
}


def schgeometry_switch() -> str:
    source = PLUGIN.read_text(encoding="utf-8")
    start = source.index("private static string? SchGeometry(")
    return source[start:source.index("static string Corner(", start)]


def geometry_sheet(object_id: str, geometry: dict) -> list[dict]:
    shape = {"object_id": object_id, "unique_id": "EEEE", "x": 1000, "y": 1000, "identifier": object_id[1:], "raw_text": None, **geometry}
    return sheet("9:37:23 AM")[:2] + [shape]


@pytest.mark.parametrize("group", sorted(GEOMETRY_GROUPS))
def test_remaining_kind_geometry_change_at_same_count_changes_the_fingerprint(tmp_path, group):
    kinds, sample, before, after = GEOMETRY_GROUPS[group]
    switch = schgeometry_switch()
    assert [k for k in kinds if f'"{k}"' not in switch] == [], f"SchGeometry does not key {group}"
    change = diff(tmp_path, [sch_row(geometry_sheet(sample, before))], [sch_row(geometry_sheet(sample, after))])["changed"][0]
    assert change["before"]["primitives"] == change["after"]["primitives"] == 3
    assert change["fields"] == ["fingerprint"]
    same = diff(tmp_path, [sch_row(geometry_sheet(sample, before))], [sch_row(geometry_sheet(sample, dict(before)))])
    assert same["changed"] == [] and same["unchanged"] == 1


def test_circle_is_keyed_as_ellipse():
    # SCH TObjectId has no circle kind (a circle is an eEllipse with equal radii); ellipse radii are keyed since SCRIPT-GEOM.
    assert '"eEllipse"' in schgeometry_switch() and '"eCircle"' not in schgeometry_switch()

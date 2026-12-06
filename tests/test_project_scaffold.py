from etch_for_altium.project_scaffold import PLAN_SCHEMA, plan_scaffold
from etch_for_altium.schematic_state import WIRE_GRID_NM


def _desired(template: str = "blank.SchDoc") -> dict:
    return {
        "schema": "org.etch.project-scaffold",
        "version": "1.0.0",
        "project": {
            "name": "ScaffoldDemo",
            "options": {"allow_sheet_entry_net_names": True},
            "class_generation": {},
            "connection_matrix": ["N" * 17] * 17,
        },
        "documents": [
            {
                "id": "top",
                "kind": "schdoc",
                "file": "Top.SchDoc",
                "template": template,
                "sheet_blocks": [{
                    "name": "CHILDA",
                    "file_name": "ChildA.SchDoc",
                    "at_nm": [30000000, 20000000],
                    "size_nm": [30000000, 20000000],
                    "entries": [{"name": "AUDIO_L", "offset_nm": 2540000, "side": "left", "io_type": "output"}],
                }],
            },
            {"id": "childa", "kind": "schdoc", "file": "ChildA.SchDoc", "template": template,
             "ports": [{"name": "AUDIO_L", "at_nm": [60000000, 20000000]}]},
        ],
    }


def test_first_plan_is_policy_a4_and_not_empty():
    plan = plan_scaffold(_desired(), "/tmp/empty-scaffold")
    assert plan["schema"] == PLAN_SCHEMA
    assert plan["summary"]["empty"] is False
    assert plan["summary"]["approval_class"] == "scaffolding"
    sheets = [row for row in plan["operations"] if row["action"] == "create-sheet"]
    assert {row["sheet"]["style"] for row in sheets} == {"A4"}
    assert all(row["sheet"]["use_custom"] is False for row in sheets)


def test_orphan_child_port_fails_closed():
    desired = _desired()
    desired["documents"][1]["ports"].append({"name": "ORPHAN", "at_nm": [60960000, 40640000]})
    try:
        plan_scaffold(desired, "/tmp/empty-scaffold")
    except ValueError as exc:
        assert "missing parent sheet entries" in str(exc)
        assert "ORPHAN" in str(exc)
    else:
        raise AssertionError("orphan child port must fail closed")


def test_filled_ports_snap_to_wire_grid():
    desired = _desired()
    desired["documents"][1]["ports"][0]["at_nm"] = [60000000, 20000000]
    plan = plan_scaffold(desired, "/tmp/empty-scaffold")
    port = plan["desired"]["documents"][1]["ports"][0]
    assert port["at_nm"][0] % WIRE_GRID_NM == 0
    assert port["at_nm"][1] % WIRE_GRID_NM == 0


def test_pcbdoc_and_outjob_are_planned_as_native_template_documents():
    desired = _desired()
    desired["documents"].extend([
        {"id": "pcb", "kind": "pcbdoc", "file": "Board.PcbDoc", "template": "blank.PcbDoc",
         "vertices_nm": [[0, 0], [50_000_000, 0], [50_000_000, 30_000_000], [0, 30_000_000], [0, 0]]},
        {"id": "outputs", "kind": "outjob", "file": "Assembly.OutJob", "template": "Assembly.OutJob"},
    ])
    plan = plan_scaffold(desired, "/tmp/empty-scaffold")
    assert [row["action"] for row in plan["operations"] if row["action"].startswith("create-")] == [
        "create-project", "create-sheet", "create-sheet-symbol", "create-sheet", "create-pcb", "create-outjob"
    ]
    assert plan["operations"][-2]["vertices_nm"][-1] == [0, 0]


def test_pcbdoc_without_outline_fails_closed():
    desired = _desired()
    desired["documents"].append({"id": "pcb", "kind": "pcbdoc", "file": "Board.PcbDoc", "template": "blank.PcbDoc"})
    try:
        plan_scaffold(desired, "/tmp/empty-scaffold")
    except ValueError as exc:
        assert "vertices_nm" in str(exc)
    else:
        raise AssertionError("pcbdoc without explicit outline must fail closed")


def test_second_plan_is_empty_when_destination_matches(tmp_path):
    desired = _desired()
    dest = tmp_path / "scaffold"
    dest.mkdir()
    (dest / "ScaffoldDemo.PrjPcb").write_text("[Design]\n", encoding="utf-8")
    (dest / "Top.SchDoc").write_bytes(b"sch")
    (dest / "ChildA.SchDoc").write_bytes(b"sch")
    first = plan_scaffold(desired, dest)
    second = plan_scaffold(first["desired"], dest, observed={"desired_hash": first["desired_hash"]})
    assert second["summary"]["empty"] is True
    assert second["operations"] == []


def test_readable_lengths_and_dielectric_constant_plan_like_the_nm_form():
    from etch_for_altium.project_scaffold import expand
    readable = _desired()
    block = readable["documents"][0]["sheet_blocks"][0]
    block["at"], block["size"] = ["30mm", "20mm"], [block.pop("size_nm")[0] / 1e6, "787.4015748mil"]
    block.pop("at_nm")
    block["entries"][0]["offset"] = "100mil"
    del block["entries"][0]["offset_nm"]
    readable["documents"][1]["ports"][0] = {"name": "AUDIO_L", "at": ["60mm", "20mm"]}
    pcb = {"id": "pcb", "kind": "pcbdoc", "file": "B.PcbDoc", "template": "t.PcbDoc",
           "vertices": [["0mm", "0mm"], ["10mm", "0mm"], ["10mm", "10mm"], ["0mm", "0mm"]],
           "stackup": {"layers": [{"copper_thickness": "1.4mil", "dielectric_thickness": "0.1mm", "dielectric_constant": 4.2}]}}
    readable["documents"].append(pcb)
    nm = _desired()
    nm["documents"].append({**{k: v for k, v in pcb.items() if k not in ("vertices", "stackup")},
                            "vertices_nm": [[0, 0], [10000000, 0], [10000000, 10000000], [0, 0]],
                            "stackup": {"layers": [{"copper_thickness_nm": 35560, "dielectric_thickness_nm": 100000,
                                                    "dielectric_constant_ppm": 4200000}]}})
    assert expand(readable) == nm and expand(nm) == nm
    assert plan_scaffold(readable, "/tmp/empty-scaffold")["desired_hash"] == plan_scaffold(nm, "/tmp/empty-scaffold")["desired_hash"]


def _mm_form() -> dict:
    desired = _desired()
    block = desired["documents"][0]["sheet_blocks"][0]
    block["at_mm"], block["size_mm"] = [30, 20], [30, 20]
    del block["at_nm"], block["size_nm"]
    block["entries"][0]["offset_mm"] = 2.54
    del block["entries"][0]["offset_nm"]
    desired["documents"][1]["ports"][0] = {"name": "AUDIO_L", "at_mm": [60, 20]}
    for document in desired["documents"]:
        del document["template"]            # Altium creates the documents itself
    desired["documents"].append({"id": "pcb", "kind": "pcbdoc", "file": "B.PcbDoc",
                                 "vertices_mm": [[0, 0], [10, 0], [10, 10], [0, 0]]})
    return desired


def test_mm_keys_expand_to_the_nm_form_and_templates_are_optional():
    from etch_for_altium.project_scaffold import expand
    expanded = expand(_mm_form())
    block = expanded["documents"][0]["sheet_blocks"][0]
    assert block["at_nm"] == [30000000, 20000000] and block["entries"][0]["offset_nm"] == 2540000
    assert expanded["documents"][2]["vertices_nm"] == [[0, 0], [10000000, 0], [10000000, 10000000], [0, 0]]
    plan = plan_scaffold(_mm_form(), "/tmp/empty-scaffold")
    assert [op.get("template") for op in plan["operations"] if op["action"].startswith("create-") and "file" in op] == [None, None, None]


def test_duplicate_length_spellings_fail_closed():
    import pytest
    from etch_for_altium.library_form import FormError
    from etch_for_altium.project_scaffold import expand
    desired = _mm_form()
    desired["documents"][2]["vertices_nm"] = [[0, 0]]
    with pytest.raises(FormError):
        expand(desired)


def test_every_client_path_sends_the_expanded_form():
    from etch_for_altium.project_scaffold import expand, expand_request
    params = {"destination": "C:/w/p", "desired": _mm_form()}
    sent = expand_request("project.scaffold.plan", params)
    assert sent["desired"] == expand(_mm_form()) and params["desired"] == _mm_form()   # the caller's dict is untouched
    assert expand_request("project.scaffold.apply", params)["desired"] == sent["desired"]
    assert expand_request("schematic.apply", params) is params
    from pathlib import Path
    bridge = (Path(__file__).resolve().parents[1] / "src/etch_for_altium/managed_bridge.py").read_text()
    assert '"params": expand_request(action, params) or {}' in bridge


def test_schema_accepts_mm_nm_and_unit_forms_without_templates():
    import json
    import re
    from pathlib import Path
    schema = json.loads((Path(__file__).resolve().parents[1] / "schemas/project-scaffold.schema.json").read_text())
    defs = schema["$defs"]
    for kind in ("schdoc", "pcbdoc", "outjob"):
        assert "template" not in defs[kind]["required"] and "template" in defs[kind]["properties"]
    pcb = defs["pcbdoc"]
    assert "vertices_nm" not in pcb["required"]
    assert {"anyOf": [{"required": ["vertices_nm"]}, {"required": ["vertices"]}, {"required": ["vertices_mm"]}]} in pcb["allOf"]
    assert {"vertices", "vertices_mm", "vertices_nm"} <= set(pcb["properties"])
    pattern = re.compile(defs["length"]["oneOf"][1]["pattern"])
    assert all(pattern.match(text) for text in ("1.6mm", "200mil", "0.1in", "30", " 2.54 MM "))
    assert not pattern.match("1.6 furlong")

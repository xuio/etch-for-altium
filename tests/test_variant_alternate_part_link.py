"""Alternate variations keep their alternate part name next to the library link (ALT-PART-NULL-READBACK), and the
compiled multipart identity conflict names every identity it saw (ALT-MULTIPART-CONFLICT diagnostic).

Live evidence (par4, E1-VARIANTS11, apply 3a04588f, rolled back): after save/reopen the alternate R7 -> Res1 read back
with a valid library link (SpiritLevel_2E.SchLib / Res1 / CR2012-0805) but DM_AlternatePart empty. The writer set the
alternate part before it wrote the library link; writing the link left the part name empty. The writer now sets the
part name again after the link, so Altium's native state is complete. The codec keeps failing closed on an empty
alternate part (no relaxation).

The same snapshot raised COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT "R7" with only the designator as detail, so the
second identity was not observable. The H4 check is unchanged; only its detail now lists every identity."""
from __future__ import annotations

import json
from pathlib import Path
import re
import subprocess

import pytest

from test_variant_comment_echo import CLI, SHA, _component

ROOT = Path(__file__).resolve().parents[1]
STATE = (ROOT / "native/managed-plugin/src/Etch.Plugin/VariantStateActions.cs").read_text()
MIRROR = (ROOT / "native/managed-plugin/src/Etch.Plugin/VariantMirrorActions.cs").read_text()

# Verbatim from the applied snapshot of apply 3a04588f (E1-VARIANTS11, applied11.json, variant Alt11).
LIVE_R7 = {"physical_designator": "R7", "unique_id": "\\RXRCHMUW", "kind": "alternate", "alternate_part": None,
           "calculated_alternate_part": "", "reference_group_option": "", "parameters": {},
           "alternate_link": {"identifier_kind": 2, "library_identifier": "SpiritLevel_2E.SchLib", "symbol_reference": "Res1",
                              "design_item_id": "Res1", "source_library": "SpiritLevel_2E.SchLib", "database_table": None,
                              "vault_guid": None, "item_guid": None, "revision_guid": None, "footprint": "CR2012-0805",
                              "same_footprint": True, "display": "", "valid": True, "linked_to_vault": False}}


def _body(source: str, name: str) -> str:
    start = source.index(name)
    depth, i = 0, source.index("{", start)
    for j in range(i, len(source)):
        depth += {"{": 1, "}": -1}.get(source[j], 0)
        if depth == 0:
            return source[start : j + 1]
    raise AssertionError(name)


def _snapshot(variation: dict) -> dict:
    return {"schema": "org.etch.project-variants-native-snapshot", "version": "2.0.0", "document_id": "board",
            "project_path": "C:\\work\\board\\Board.PrjPcb", "native_sha256": SHA, "compiled": True, "violation_count": 0,
            "source_dependencies": [{"relative_path": "Board.SchDoc", "sha256": SHA}],
            "components": [_component("R7", "RXRCHMUW")],
            "variants": [{"name": "Alt11", "description": None, "internal_name": "Variant", "unique_id": "HBXRPWDH",
                          "parameters": {}, "allow_variation_past_mask": False, "allow_fabrication_outputs": False,
                          "overwrite_schematic_symbol": False, "overwrite_pcb_footprint": False,
                          "variations": [variation]}],
            "blockers": []}


def _project(tmp_path: Path, snapshot: dict) -> dict:
    path = tmp_path / "snapshot.json"
    path.write_text(json.dumps(snapshot), encoding="utf-8")
    result = subprocess.run(["dotnet", str(CLI), "project-variant-snapshot", "--snapshot", str(path)],
                            capture_output=True, text=True, check=True)
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_live_alternate_with_valid_link_but_empty_part_still_fails_closed(tmp_path):
    projected = _project(tmp_path, _snapshot(dict(LIVE_R7)))
    assert projected["complete"] is False
    assert [(b["code"], b["detail"]) for b in projected["blockers"]] == [("COMPONENT_VARIATION_ALTERNATE_INVALID", "Alt11:R7 alternate_part=empty link=valid")]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_live_alternate_with_part_name_and_valid_link_projects_clean(tmp_path):
    projected = _project(tmp_path, _snapshot(dict(LIVE_R7, alternate_part="Res1")))
    assert projected["blockers"] == [] and projected["complete"] is True
    rows = [row for row in projected["resources"] if row["resource_type"] == "component-variation"]
    assert [row["spec"]["alternate_part"] for row in rows] == ["Res1"]


def test_writer_sets_the_alternate_part_name_after_the_library_link():
    link = _body(STATE, "private static void ApplyAlternateLink(")
    assert "DM_SetAlternatePart(" in link, "the alternate part name must be written together with the link"
    assert link.index("DM_SetAlternateLibraryLink(") < link.rindex("DM_SetAlternatePart(")
    calls = re.findall(r"ApplyAlternateLink\(variation,[^;]*;", STATE)
    assert calls and all('spec["alternate_part"]' in call for call in calls), calls


def test_multipart_conflict_detail_lists_every_identity():
    start = MIRROR.index('"COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT"')
    statement = MIRROR[MIRROR.rindex("\n", 0, start) : MIRROR.index(";", start)]
    assert "group.Key" in statement and "identities" in statement, statement
    # The H4 guard stays: one identity per designator; the base (unsuffixed) row is kept, else the first row.
    assert "if (identities.Length != 1)" in MIRROR
    assert "components.Add(kept.DeepClone());" in MIRROR and "?? group.First();" in MIRROR

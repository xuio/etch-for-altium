"""Altium enum values that etch writes to files or returns to clients carry the member name next to the number
(``layer_kind`` beside ``layer_id``, ``object_kind`` beside ``object_id``). Readers prefer the name, so a file written
under one Altium numbering reads correctly under a renumbered Altium; the number is a fallback only for files without
a name. The renumbered round trip itself runs in native/managed-plugin/tools/AltiumEnumTests
(tests/test_altium_enum_lookup.py)."""
import copy
import json
import os
import shutil
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import etch_board
from etch_for_altium.pcb_mirror import project
from monorepo_files import require  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CODEC = ROOT / "native/managed-plugin/src/Etch.ProviderData/PcbMirrorCodec.cs"
SNAPSHOT = ROOT / "tests/fixtures/receipts/etch-d3-m4-pcb-native-snapshot.json"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def _collections(snapshot):
    return project(snapshot)["bundle_input"]["collections"]


def _resource(snapshot, address):
    return next(row for rows in _collections(snapshot).values() for row in rows if row["address"] == address)


def _with_kinds(snapshot):
    named = copy.deepcopy(snapshot)
    for layer in named["layers"]:
        layer["layer_kind"] = "eV6_TopLayer" if layer["layer_id"] == 1 else "eV6_BottomLayer" if layer["layer_id"] == 32 else f"eV6_MidLayer{layer['layer_id'] - 1}"
    named["via_profiles"] = [{"name": "THROUGH", "hole_nm": 300_000, "mode": 0,
                              "stack": [{"layer_id": 1, "layer_kind": "eV6_TopLayer", "layer_name": "Top Layer", "diameter_nm": 600_000}]}]
    return named


def _without_kinds(named):
    plain = copy.deepcopy(named)
    for layer in plain["layers"]:
        layer.pop("layer_kind", None)
    for profile in plain.get("via_profiles", []):
        for row in profile["stack"]:
            row.pop("layer_kind", None)
    return plain


def test_mirror_ir_keeps_its_shape_when_snapshots_carry_layer_kind():
    named = _with_kinds(json.loads(require(SNAPSHOT).read_text()))
    assert _collections(named) == _collections(_without_kinds(named))
    stack = _resource(named, "pcb/layer-stack/physical")["spec"]["layers"]
    assert stack and all("layer_kind" not in row for row in stack)


def test_legacy_plane_role_reads_the_member_name_first():
    snapshot = json.loads(require(SNAPSHOT).read_text())
    plane, signal = copy.deepcopy(snapshot["layers"][0]), copy.deepcopy(snapshot["layers"][0])
    # Numbers from another numbering: the name decides; without a name the old 39..54 range still applies.
    plane.update(index=0, layer_id=2, layer_kind="eV6_InternalPlane1", name="Plane")
    signal.update(index=1, layer_id=40, layer_kind="eV6_MidLayer1", name="Signal")
    legacy = copy.deepcopy(snapshot["layers"][0])
    legacy.update(index=2, layer_id=40, name="Legacy")
    legacy.pop("layer_kind", None)
    snapshot["layers"] = [plane, signal, legacy]
    roles = {row["name"]: row["role"] for row in _resource(snapshot, "pcb/layer-stack/physical")["spec"]["layers"]}
    assert roles == {"Plane": "internal-plane", "Signal": "signal", "Legacy": "internal-plane"}


@pytest.mark.skipif(not CLI.exists() or shutil.which("dotnet") is None, reason="ProviderDataCli Release build missing")
def test_csharp_mirror_codec_keeps_ir_shape_with_layer_kind(tmp_path):
    named = _with_kinds(json.loads(require(SNAPSHOT).read_text()))
    manifests = []
    for label, snapshot in (("named", named), ("plain", _without_kinds(named))):
        source = tmp_path / f"{label}.json"
        source.write_text(json.dumps(snapshot))
        output = tmp_path / label
        subprocess.run(["dotnet", str(CLI), "project-pcb-snapshot", "--snapshot", str(source), "--output", str(output)],
                       check=True, capture_output=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
        manifests.append((output / "manifest.json").read_text())
    assert manifests[0] == manifests[1]


def test_board_short_form_drops_and_restores_layer_kind():
    current = {"stackup": [{"name": "Top Layer", "layer_id": 1, "layer_kind": "eV6_TopLayer", "copper_thickness_nm": 35560, "dielectric": None}]}
    short = etch_board.compact(current)
    assert "layer_kind" not in short["stackup"][0] and "layer_id" not in short["stackup"][0]
    restored = etch_board.expand(short, current)
    assert restored["stackup"][0]["layer_kind"] == "eV6_TopLayer" and restored["stackup"][0]["layer_id"] == 1
    # A long-form file written under another numbering keeps its number but gains the board's name for the layer.
    old = etch_board.expand({"stackup": [{"name": "Top Layer", "layer_id": 7, "copper_thickness_nm": 35560, "dielectric": None}]}, current)
    assert old["stackup"][0]["layer_kind"] == "eV6_TopLayer"


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


@pytest.mark.parametrize(("file", "needle"), [
    ("PcbMirrorActions.cs", '["object_kind"] = AltiumKinds.PcbObject((int)objectId)'),
    ("PcbMirrorActions.cs", '["layer_kind"] = AltiumKinds.Layer((int)layerId)'),
    ("PcbMirrorActions.cs", '["layer_kind"] = AltiumKinds.Layer((int)PCB.IPCB_PrimitiveHelper.GetState_Layer(value))'),
    ("PcbMirrorActions.cs", '["layer_kind"] = AltiumKinds.Layer(Convert.ToInt64(layer.GetID()))'),
    ("PcbKeepoutState.cs", '["layer_kind"] = AltiumKinds.Layer(layerId)'),
    ("LibraryActions.cs", "object_kind = AltiumKinds.PcbObject((int)objectId)"),
    ("LibraryActions.cs", "layer_kind = AltiumKinds.Layer((int)value.Internal_GetState_Layer())"),
    ("LibraryActions.cs", "object_kind = AltiumKinds.SchObject((int)objectId)"),
    ("LibraryActions.cs", '["object_kind"] = AltiumKinds.SchObject(objectId)'),
    ("SchematicStateActions.cs", '["object_kind"] = AltiumKinds.SchObject(objectId)'),
    ("PcbCopperActions.cs", '["object_kind"] = AltiumKinds.PcbObject(region.Internal_GetState_ObjectID())'),
    ("PcbActions.cs", "object_kind = AltiumKinds.PcbObject(objectId)"),
    ("PcbActions.cs", "object_kind = AltiumKinds.PcbObject(violation.Internal_GetState_ObjectID())"),
    ("PcbStackupActions.cs", "layer_kind = AltiumKinds.Layer(layer.LayerId)"),
])
def test_written_altium_numbers_carry_the_member_name(file, needle):
    assert needle in _source(file)


def test_readers_prefer_the_member_name():
    show = _source("ShowActions.cs")
    assert 'StoredObjectId(primitive) is int storedId' in show and '"object_kind"' in show
    assert 'objectId.GetInt32() != match.Internal_GetState_ObjectID()' not in show
    library = _source("LibraryMutationActions.cs")
    assert 'AltiumKinds.Read<PCB.TV6_Layer>(common, "layer_kind", "layer_id")' in library
    assert 'common.GetProperty("layer_id").GetInt32()' not in library
    stackup = _source("PcbStackupActions.cs")
    assert 'AltiumKinds.Read<PCB.TV6_Layer>(spec, "layer_kind", "layer_id")' in stackup
    assert 'RequiredInt(specs[index], "layer_id")' not in stackup
    keepout = _source("PcbKeepoutState.cs")
    assert 'if (spec["layer_id"] is not null)' in keepout
    codec = CODEC.read_text(encoding="utf-8")
    assert "IsLegacyInternalPlane(layer)" in codec and 'layer.Remove("layer_kind")' in codec


def test_worker_links_the_kind_helper():
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\AltiumKinds.cs"' in worker

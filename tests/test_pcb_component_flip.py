"""Component side changes (DPCB-FLIP1): the SDK-free FlipCore (ProviderDataCli component-flip-plan) and the native
writers that use it. AD26 normalizes FlippedOnLayer to false on reopen and keeps the Bottom Layer, so the side is bottom
when the flag OR the layer says so. Live failures this covers: pcb.components.swap.apply left a reopened bottom part on
the bottom when the plan moved it to the top (flag-only test; jobs dcdf3517, 15a8fd04), and design.pcb side bottom on a
0 deg part read back 180 deg after reopen (raw layer + flag write without the native flip; jobs a0c9327f, 1e895394).
A side change is Altium's native flip (FlipComponent: layer + mirror, rotation t -> 180 - t), then the declared
rotation is written, so readback compares side and rotation literally."""
import json
import re
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import LAZY_CLI as CLI

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
DEG = 1_000_000


def plan(tmp_path, **data):
    path = tmp_path / "flip.json"
    path.write_text(json.dumps(data))
    done = subprocess.run(["dotnet", str(CLI), "component-flip-plan", "--input", str(path)], text=True, capture_output=True)
    assert done.returncode in (0, 2), done.stderr
    return json.loads(done.stdout) if done.returncode == 0 else {"error": done.stderr.strip()}


def test_reopened_bottom_part_moving_to_top_is_flipped(tmp_path):
    # dcdf3517 / 15a8fd04: R1 reopened as Bottom Layer with FlippedOnLayer false; plan wants it on top.
    result = plan(tmp_path, flipped_on_layer=False, bottom_layer=True, side="top", rotation_udeg=180 * DEG)
    assert result["side_now"] == "bottom" and result["mirrored_now"] is True
    assert result["flip"] is True and result["side_after"] == "top" and result["mirrored_after"] is False
    assert result["write_rotation_udeg"] == 180 * DEG


def test_part_already_on_declared_side_is_not_flipped_again(tmp_path):
    for flag, layer in ((False, True), (True, True), (True, False)):
        result = plan(tmp_path, flipped_on_layer=flag, bottom_layer=layer, side="bottom", rotation_udeg=270 * DEG)
        assert result["side_now"] == "bottom" and result["flip"] is False and result["flip_rotation_udeg"] is None
    top = plan(tmp_path, flipped_on_layer=False, bottom_layer=False, side="top", rotation_udeg=90 * DEG)
    assert top["side_now"] == "top" and top["flip"] is False and top["mirrored_now"] is False


@pytest.mark.parametrize("now,flipped", [(0, 180), (270, 270), (90, 90), (180, 0), (45, 135), (-90, 270)])
def test_altium_flip_rotation_is_180_minus_t(tmp_path, now, flipped):
    # a0c9327f / 1e895394: C1 0 deg read back 180 deg on the bottom, R1 270 deg unchanged.
    result = plan(tmp_path, flipped_on_layer=False, bottom_layer=False, side="bottom", rotation_udeg=0, rotation_now_udeg=now * DEG)
    assert result["flip"] is True and result["flip_rotation_udeg"] == flipped * DEG
    assert result["write_rotation_udeg"] == 0


def test_invalid_side_is_refused(tmp_path):
    assert plan(tmp_path, side="inner", rotation_udeg=0)["error"].startswith("COMPONENT_SIDE_INVALID")
    assert plan(tmp_path, side="top")["error"].startswith("COMPONENT_ROTATION_REQUIRED")


def body(path, signature):
    text = path.read_text()
    start = text.index(signature)
    end = text.find("\n    }\n", start)
    return text[start:end]


def test_writers_flip_only_through_the_shared_native_helper():
    swap = (PLUGIN / "PcbComponentSwapActions.cs").read_text()
    helper = body(PLUGIN / "PcbComponentSwapActions.cs", "internal static void SetSideAndRotation(")
    assert "FlipCore.NeedsFlip(component.GetState_FlippedOnLayer(), BottomLayer(component), side)" in helper
    assert "component.FlipComponent();" in helper and "COMPONENT_FLIP_FAILED" in helper
    assert helper.index("FlipComponent") < helper.index("SetState_Rotation")
    assert swap.count("FlipComponent()") == 1, "only SetSideAndRotation may flip"
    assert "SetSideAndRotation(component" in body(PLUGIN / "PcbComponentSwapActions.cs", "static void SetPose(")
    design = (PLUGIN / "DesignPcbStateActions.cs").read_text()
    assert "PcbComponentSwapActions.SetSideAndRotation(component" in design
    assert not re.search(r"component\.SetState_FlippedOnLayer\(", design), "raw flag writes skip Altium's native flip"


def test_side_reader_and_inspect_report_layer_and_mirror():
    mirror = body(PLUGIN / "PcbMirrorActions.cs", "internal static JsonObject Component(")
    assert 'PcbComponentSwapActions.Side(value) == "bottom"' in mirror
    inspect = (PLUGIN / "PcbComponentStateActions.cs").read_text()
    assert "PcbComponentSwapActions.AddSideFields(record, native)" in inspect
    assert '"layer", "mirrored", "flipped_on_layer"' in inspect
    fields = body(PLUGIN / "PcbComponentSwapActions.cs", "internal static void AddSideFields(")
    for key in ('record["layer"]', 'record["mirrored"]', 'record["flipped_on_layer"]'):
        assert key in fields

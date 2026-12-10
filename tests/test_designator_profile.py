"""H188: the PCB designator default of every creation site comes from the drawing profile (board.designator.visible).

Precedence: an explicit per-call parameter > the active profile > false. Creation sites only: pcb.silkscreen.apply
without designator_visibility changes nothing. The bridge fills the parameter and echoes the profile in the reply.
"""
import json
from pathlib import Path

import jsonschema

from etch_for_altium import drawing_profile as dp
from etch_for_altium.managed_bridge import ManagedBridge

ROOT = Path(__file__).resolve().parents[1]
ROOMS = ROOT / "native/managed-plugin/src/Etch.Plugin/RoomActions.cs"
SITES = ("pcb.eco_from_schematic", "design.snippet.place.apply", "pcb.room.apply", "pcb.room.verify")


def _profile(tmp_path, visible: bool) -> dp.DrawingProfile:
    path = tmp_path / "profile.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.0.0", "name": "user-shown", "extends": "etch-default",
                                "board": {"designator": {"visible": visible}}}))
    return dp.load(path)


def test_etch_default_hides_at_every_creation_site():
    default = dp.load(dp.DEFAULT)
    assert dp.designator_visible(default) is False
    for action in SITES:
        params, used = dp.designator_defaults(action, {"path": "x"}, default)
        assert params == {"path": "x", "show_designators": False}
        assert used == {"name": default.name, "hash": default.hash}


def test_user_profile_extending_etch_default_shows(tmp_path):
    shown = _profile(tmp_path, True)
    assert dp.designator_visible(shown) is True
    assert shown.get("board.designator.text_height_mm") == 1.0          # the rest of board.designator is inherited
    for action in SITES:
        params, used = dp.designator_defaults(action, None, shown)
        assert params == {"show_designators": True} and used == {"name": "user-shown", "hash": shown.hash}


def test_per_call_param_beats_the_profile(tmp_path):
    shown = _profile(tmp_path, True)
    for action in SITES:
        params, used = dp.designator_defaults(action, {"show_designators": False}, shown)
        assert params == {"show_designators": False} and used is None


def test_silkscreen_and_other_actions_are_not_sites(tmp_path):
    shown = _profile(tmp_path, True)
    for action in ("pcb.silkscreen.apply", "pcb.silkscreen.plan", "design.pcb.apply", "pcb.inspect"):
        params = {"path": "x"}
        assert dp.designator_defaults(action, params, shown) == (params, None)


def test_room_apply_and_verify_share_one_overlay_default():
    rooms = ROOMS.read_text(encoding="utf-8")
    for action in ("pcb.room.apply params", "pcb.room.verify params"):
        only = rooms[rooms.index(f'"{action}"'):]
        assert '"show_designators"' in only[:only.index(";")]
    assert rooms.count("PcbDesignatorVisibility.ShowParameter(parameters)") == 2
    assert rooms.count("DesignatorVisibilityCore.OverlayDefault(name, showDesignators)") == 2
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    for action in SITES:
        assert "show_designators" in params[action]["params"], action


def test_schema_and_default_profile_carry_the_rule():
    schema = json.loads((ROOT / "schemas/drawing-profile.schema.json").read_text(encoding="utf-8"))
    rule = schema["properties"]["board"]["properties"]["designator"]["properties"]["visible"]
    assert rule["type"] == "boolean"
    document = json.loads((ROOT / "src/etch_for_altium/profiles/etch-default.json").read_text(encoding="utf-8"))
    assert document["board"]["designator"]["visible"] is False
    jsonschema.validate(document, schema)
    assert "board.designator.visible" in (ROOT / "docs/DRAWING-PROFILE.md").read_text(encoding="utf-8")


def test_bridge_fills_the_default_and_echoes_the_profile(monkeypatch, tmp_path):
    shown = _profile(tmp_path, True)
    monkeypatch.setattr(dp, "_ACTIVE", shown)
    bridge = ManagedBridge.__new__(ManagedBridge)
    sent: list[dict] = []
    for name, value in {"on_submit": None, "detach": False,
                        "submit": lambda action, params, idempotency_key=None: sent.append(params) or {"id": "j1"},
                        "wait_job": lambda job_id: {"id": job_id, "status": "succeeded", "result": {"ok": True}}}.items():
        object.__setattr__(bridge, name, value)                       # frozen dataclass: no Altium, no transport
    reply = bridge.call("pcb.eco_from_schematic", {"project_path": "p"})
    assert sent[-1] == {"project_path": "p", "show_designators": True}
    assert reply["designator_profile"] == {"name": "user-shown", "hash": shown.hash}
    reply = bridge.call("pcb.eco_from_schematic", {"project_path": "p", "show_designators": False})
    assert sent[-1]["show_designators"] is False and "designator_profile" not in reply
    reply = bridge.call("pcb.silkscreen.apply", {"path": "x"})
    assert sent[-1] == {"path": "x"} and "designator_profile" not in reply

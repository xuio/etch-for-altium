"""A pulled free region/fill with ``geometry.name: null`` must apply (C04-TEXT3 live finding, Flag 1).

Pull writes ``name: null`` for an unnamed region. Plan accepted a create from such a template, but apply passed the
null through to RoomActions, whose ``JsonFields.String(props, "name")`` refuses a non-string ("name must be a string."),
so the transaction rolled back. Rule: a null name means "no name" and is omitted from the apply properties.
"""
from __future__ import annotations

from pathlib import Path

SOURCE = (Path(__file__).resolve().parents[1]
          / "native/managed-plugin/src/Etch.Plugin/PcbFreePrimitiveState.cs").read_text(encoding="utf-8")
ROOM = (Path(__file__).resolve().parents[1]
        / "native/managed-plugin/src/Etch.Plugin/RoomActions.cs").read_text(encoding="utf-8")


def _properties() -> str:
    start = SOURCE.index("private static JsonObject Properties(")
    return SOURCE[start:SOURCE.index("return props;", start)]


def test_room_actions_refuse_a_non_string_name_so_apply_must_not_pass_null():
    # Guard the premise: RoomActions reads name via JsonFields.String, which rejects JSON null.
    assert 'JsonFields.String(props, "name")' in ROOM


def test_free_primitive_apply_omits_a_null_name():
    body = _properties()
    assert 'props["name"] is null' in body and 'props.Remove("name")' in body, \
        "Properties() must drop geometry.name when it is JSON null (pulled unnamed region), else apply rolls back"

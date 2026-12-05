"""Older SchLib symbol IR that Altium 26 cannot hold as written: repeated designator/Comment texts,
text area colours, and SchLib-local font IDs. Each case once rolled a whole library apply back after
the write (primitive readback mismatch or remaining drift) instead of being handled up front."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import library_state
from test_etch_daily_cli import WORK, _repo, actions, env, host, run  # noqa: F401  (fixtures)

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"
GREY = library_state.DEFAULT_SCH_TEXT_AREA_COLOR


def _text(kind, name, value, uid, **extra):
    primitive = {"kind": kind, "name": name, "value": value, "unique_id": uid, "part": 0, "color": 8388608,
                 "area_color": GREY, "font_id": 1, "autoposition": True, "at_internal": [0, 0], "read_only_state": 0}
    primitive.update(extra)
    return primitive


def _bundle(*primitives, name="BT1"):
    return {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "SchLib",
            "assets": [], "resources": [{"name": name, "spec": {"implementations": [], "primitives": list(primitives)}}]}


def _spec(document):
    return document["resources"][0]["spec"]["primitives"]


def test_repeated_designator_and_comment_collapse_to_the_first_copy():
    document = _bundle(_text("designator", "Designator", "BT?", "a", read_only_state=1),
                       _text("parameter", "Comment", "BS-12", "b"),
                       _text("parameter", "Comment", "BS-12", "c", at_internal=[0, -3]),
                       _text("designator", "Designator", "BT?", "d", read_only_state=0),
                       _text("parameter", "Signal Role", "PASSIVE", "e", part=1),
                       _text("parameter", "Signal Role", "PASSIVE", "f", part=1))
    lines = library_state.migrate_symbol_ir(document)
    assert [p["unique_id"] for p in _spec(document)] == ["a", "b", "e", "f"]   # ordinary parameters may repeat
    assert _spec(document)[0]["read_only_state"] == 1
    assert any("2 repeated designator/Comment text(s) removed" in line and "BT1 comment" in line for line in lines)
    assert library_state.symbol_ir_refusals(document) == []
    assert library_state.migrate_symbol_ir(document) == []   # idempotent


def test_repeated_comment_with_another_value_is_refused_not_dropped():
    document = _bundle(_text("parameter", "Comment", "A", "a"), _text("parameter", "Comment", "B", "b"))
    library_state.migrate_symbol_ir(document)
    assert [p["value"] for p in _spec(document)] == ["A", "B"]
    [(code, message)] = library_state.symbol_ir_refusals(document)
    assert code == "SYMBOL_DUPLICATE_BUILTIN_TEXT" and "BT1 comment" in message


def test_text_area_colour_is_altiums_default_and_graphics_keep_theirs():
    rectangle = {"kind": "rectangle", "unique_id": "r", "part": 1, "area_color": 0}
    document = _bundle(_text("parameter", "Comment", "*", "a", area_color=0, part=-1),
                       _text("parameter", "Populate", "YES", "b", area_color=255), rectangle)
    lines = library_state.migrate_symbol_ir(document)
    assert [p["area_color"] for p in _spec(document)] == [GREY, GREY, 0]
    assert any(line.startswith("2 text area colour(s) set to Altium's default 12632256") for line in lines)


def test_schlib_local_font_id_is_refused_with_a_code():
    document = _bundle(_text("parameter", "Note", "x", "a", font_id=3),
                       {"kind": "label", "unique_id": "b", "part": 1, "font_id": 2, "font_spec": dict(library_state.DEFAULT_SCH_FONT_SPEC)})
    library_state.migrate_symbol_ir(document)
    [(code, message)] = library_state.symbol_ir_refusals(document)
    assert code == "SCHLIB_FONT_ID_UNRESOLVED" and "BT1 parameter Note (font_id 3)" in message and "font_spec" in message


def test_apply_refuses_an_unresolved_font_before_staging(host, env, capsys):
    root, _, _ = _repo(env)
    library = root / "hardware" / "altium" / "work" / "sym.SchLib"
    library.write_bytes(b"native-schlib-v1")
    desired = root / "hardware" / "altium" / "library-ir" / "desired" / "sym.schlib.json"
    document = _bundle(_text("parameter", "Note", "x", "a", font_id=3))
    desired.write_text(json.dumps({**document, "content_hash": "sha256:" + "0" * 64}), encoding="utf-8")
    assert run(host, env, "apply", str(library), str(desired)) != 0
    err = capsys.readouterr().err
    assert "SCHLIB_FONT_ID_UNRESOLVED" in err
    assert (WORK + "\\hardware\\altium\\library-ir\\desired\\sym.schlib.json").lower() not in host.files
    assert not [name for name in actions(host) if name.startswith("library.")]


def test_native_symbol_parse_refuses_a_second_designator_or_comment():
    source = (NATIVE / "SchLibMutationActions.cs").read_text(encoding="utf-8")
    assert '"SYMBOL_DUPLICATE_BUILTIN_TEXT"' in source


def test_text_without_a_value_gets_the_empty_value_altium_reads_back():
    bare = _text("parameter", "SILK", None, "a")
    del bare["value"]
    document = _bundle(bare, _text("parameter", "Value", "10u", "b"))
    lines = library_state.migrate_symbol_ir(document)
    assert [p["value"] for p in _spec(document)] == ["", "10u"]
    assert any(line.startswith("1 text(s) without a value given the empty value") for line in lines)


def test_no_dead_post_write_duplicate_cleanup_is_left_in_the_schlib_writer():
    """Repeated designator/Comment texts are collapsed up front (above), so the writer keeps no unused post-write pass
    that would delete the copies after the fact."""
    text = (NATIVE / "SchLibMutationActions.cs").read_text(encoding="utf-8")
    assert "RemoveRegistrationSpecialDuplicates" not in text

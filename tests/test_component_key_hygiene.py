"""Component key hygiene (OWN-2, OWNERSHIP-DESIGN section 6 item 2; owner H165/H167: designators are never keys).

- schematic.component_links accepts a `designator` selector instead of `stable_id`: it resolves to exactly one
  component UniqueID (a designator used twice is refused), and the plan reply names uid + designator. The resolution
  core is Altium-free (ComponentSelectorCore) and reached here through the ProviderDataCli.
- Sheet-drawing books: a symbol or sheet symbol whose id equals its designator is refused BOOK_ID_IS_DESIGNATOR in
  book version 0.3.0; 0.1.x/0.2.0 books keep planning with a non-blocking warning (count + first 5 ids) (ruling 14:54).
- PCB mirror: a component whose only key is its source designator is reported as reviewed, not as a stable identity.
"""

from __future__ import annotations

import copy
import json
import subprocess
from pathlib import Path

import pytest

from providerdata_cli import LAZY_CLI

ROOT = Path(__file__).resolve().parents[1]
DEMO_BOOK = ROOT / "examples/demo-usb-ldo/EtchDemo.book.json"


def _cli(tmp_path: Path, command: str, **files: object) -> tuple[int, dict]:
    args = ["dotnet", str(LAZY_CLI), command]
    for name, value in files.items():
        path = tmp_path / f"{name}.json"
        path.write_text(json.dumps(value), encoding="utf-8")
        args += ["--" + name.replace("_", "-"), str(path)]
    result = subprocess.run(args, capture_output=True, text=True)
    assert result.stdout.strip(), result.stderr
    return result.returncode, json.loads(result.stdout)


# Top-like sheet: UniqueIDs are opaque, designators are what a user types.
TOP = [{"stable_id": "QWERTYUI", "designator": "R1"}, {"stable_id": "ASDFGHJK", "designator": "U1"},
       {"stable_id": "ZXCVBNMA", "designator": "C3"}]


def test_component_links_designator_selector_returns_the_uid(tmp_path: Path) -> None:
    rc, reply = _cli(tmp_path, "resolve-component-selectors", components=TOP,
                     operations=[{"designator": "U1", "library_path": "C:/lib/a.SchLib"},
                                 {"stable_id": "qwertyui", "library_path": "C:/lib/b.SchLib"}])
    assert rc == 0, reply
    assert reply["operations"] == [{"stable_id": "ASDFGHJK", "library_path": "C:/lib/a.SchLib"},
                                   {"stable_id": "qwertyui", "library_path": "C:/lib/b.SchLib"}]
    assert reply["resolved"] == [{"stable_id": "ASDFGHJK", "designator": "U1", "selector": "designator"},
                                 {"stable_id": "QWERTYUI", "designator": "R1", "selector": "stable_id"}]


def test_component_links_designator_selector_refuses_ambiguity_and_bad_selectors(tmp_path: Path) -> None:
    twice = TOP + [{"stable_id": "POIUYTRE", "designator": "U1"}]
    rc, reply = _cli(tmp_path, "resolve-component-selectors", components=twice, operations=[{"designator": "U1", "library_path": "x"}])
    assert rc == 3 and reply["error_code"] == "SCHEMATIC_DESIGNATOR_AMBIGUOUS"
    assert reply["candidates"] == ["ASDFGHJK", "POIUYTRE"]
    rc, reply = _cli(tmp_path, "resolve-component-selectors", components=TOP, operations=[{"designator": "R9", "library_path": "x"}])
    assert rc == 3 and reply["error_code"] == "SCHEMATIC_COMPONENT_NOT_FOUND"
    rc, reply = _cli(tmp_path, "resolve-component-selectors", components=TOP,
                     operations=[{"designator": "R1", "stable_id": "QWERTYUI", "library_path": "x"}])
    assert rc == 3 and reply["error_code"] == "COMPONENT_SELECTOR_INVALID"


def _book(version: str) -> dict:
    book = json.loads(DEMO_BOOK.read_text(encoding="utf-8"))
    book["version"] = version
    return book


def _designator_ids(book: dict) -> list[str]:
    sheets = [book["objects"]] + [child["objects"] for child in book.get("children", [])]
    return [row["id"] for objects in sheets for row in objects
            if row.get("kind") in ("symbol", "sheet_symbol") and row.get("id") == row.get("designator")]


def test_book_0_3_0_with_designator_ids_is_refused(tmp_path: Path) -> None:
    book = _book("0.3.0")
    rc, result = _cli(tmp_path, "validate-sheet-plan", plan=book)
    assert rc == 3 and result["status"] == "invalid"
    refused = sorted(row["object_id"] for row in result["violations"] if row["code"] == "BOOK_ID_IS_DESIGNATOR")
    assert refused == sorted(_designator_ids(book)) and len(refused) == 16
    assert {row["code"] for row in result["violations"]} == {"BOOK_ID_IS_DESIGNATOR"}


def test_book_0_3_0_with_instance_path_ids_is_valid(tmp_path: Path) -> None:
    book = _book("0.3.0")
    renames = {old: "inst/" + old.lower() for old in _designator_ids(book)}
    text = json.dumps(book)
    for old, new in renames.items():
        text = text.replace(f'"id": "{old}"', f'"id": "{new}"')
    rc, result = _cli(tmp_path, "validate-sheet-plan", plan=json.loads(text))
    assert rc == 0, result["violations"][:5]
    assert "warnings" not in result


def test_book_0_2_0_plans_with_the_warning(tmp_path: Path) -> None:
    book = _book("0.2.0")
    ids = _designator_ids(book)
    rc, result = _cli(tmp_path, "validate-sheet-plan", plan=book)
    assert rc == 0 and result["status"] == "valid"
    [warning] = result["warnings"]
    assert warning["code"] == "BOOK_ID_IS_DESIGNATOR" and warning["severity"] == "warning"
    assert warning["count"] == len(ids) == 16 and warning["ids"] == ids[:5]
    rc, plan = _cli(tmp_path, "plan-sheet-book", desired=book)
    assert rc == 0 and plan["warnings"] == [warning]
    # Everything but the warning (and the hash over it) is what the book planned before.
    stripped = copy.deepcopy(plan)
    stripped.pop("warnings"), stripped.pop("content_hash")
    assert stripped["summary"]["create"] > 0 and stripped["source_plan_hash"].startswith("sha256:")


def test_pcb_mirror_designator_only_key_is_reviewed_not_identity() -> None:
    for path in ("native/managed-plugin/src/Etch.ProviderData/PcbMirrorCodec.cs", "src/etch_for_altium/pcb_mirror.py"):
        text = (ROOT / path).read_text(encoding="utf-8")
        assert "COMPONENT_KEY_DESIGNATOR_ONLY" in text, path
        assert "designator only (reviewed): not a stable identity" in text, path


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_designator_only_component_is_reviewed(engine: str, tmp_path: Path) -> None:
    from test_board_only_component_key import _component, _components, _loss, _pull
    linked = _component("U1", "AAAAAAAA", True)
    by_designator = _component("R7", "BBBBBBBB", True) | {"correlation_key": "designator:R7", "source_unique_id": ""}
    root = _pull(engine, tmp_path, "d", [linked, by_designator])
    loss = _loss(root)
    addresses = _components(root)
    assert set(addresses) == {"U1", "R7"} and loss["blockers"] == []
    codes = {(row["code"], row["address"]) for row in loss["reviewed_observe_only"]}
    assert ("COMPONENT_KEY_DESIGNATOR_ONLY", addresses["R7"]) in codes
    assert not any(code == "COMPONENT_KEY_DESIGNATOR_ONLY" and address == addresses["U1"] for code, address in codes)

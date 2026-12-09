"""Rows owned by board-only and unkeyable components (SL1KEY2, follow-up of SL1KEY1).

Flag 2: a keepout, dimension or pad endpoint owned by a board-only component carries the same board-only key as the
component (the host's PcbMirrorActions.ComponentKey and both codec twins share PcbMirrorCodec.BoardOnlyKey), so the
rows resolve to the component's address.
Flag 1: a component with no key at all (no schematic link, no board UniqueID, no designator) no longer makes the whole
board observe-only: only that component and the rows it owns are observe-only, and the loss report names it.
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI

LOGO_KEY = "board-only:uid:LOGO5UID"


def _component(designator: str, unique_id: str, *, linked: bool = False, host_key: str = "") -> dict:
    return {"correlation_key": ("source-uid:S" + designator) if linked else host_key, "designator": designator,
            "comment": "c", "source_designator": designator if linked else "",
            "source_unique_id": ("S" + designator) if linked else "", "source_hierarchical_path": "",
            "source_library": None, "source_reference": None, "library_address": "observe:unknown", "side": "top",
            "at_nm": [1_000_000, 2_000_000], "rotation_udeg": 0, "locked": True, "unique_id": unique_id}


def _keepout(x_nm: int, component_key: str | None, union_index: int = 0) -> dict:
    row = {"unique_id": "", "family": "track", "ownership_index": union_index, "source_mode": "is-keepout",
           "keepout_class": "routing", "layer_id": 1, "layer_name": "Top Layer", "locked": False,
           "geometry": {"start_nm": [x_nm, 9_000_000], "end_nm": [x_nm + 3_000_000, 9_000_000], "width_nm": 200_000}}
    if component_key is not None:
        row["component_key"] = component_key
    return row


def _snapshot(rows: dict) -> dict:
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}), **rows}


def _pull(engine: str, tmp_path: Path, name: str, rows: dict) -> Path:
    out = tmp_path / name
    if engine == "python":
        source = project(_snapshot(rows), None)["bundle_input"]
        build_bundle(source, out)
        return out
    snapshot = tmp_path / f"{name}-snapshot.json"
    snapshot.write_text(json.dumps(_snapshot(rows)))
    result = subprocess.run(["dotnet", str(LAZY_CLI), "project-pcb-snapshot", "--snapshot", str(snapshot), "--output", str(out)],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return out


def _collections(root: Path) -> dict:
    return read_collections(root / "manifest.json", root)


def _loss(root: Path) -> dict:
    found: list[dict] = []

    def walk(node) -> None:
        if isinstance(node, dict):
            if node.get("schema") == "org.etch.design-loss-report":
                found.append(node)
            for value in node.values():
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)
    for path in sorted(root.rglob("*")):
        if path.is_file():
            try:
                walk(json.loads(path.read_text()))
            except (UnicodeDecodeError, ValueError):
                pass
    assert found, "no loss report in bundle"
    return found[0]


def _board(logo: dict, owner_key: str) -> dict:
    return {"components": [_component("R1", "R1UID", linked=True), logo],
            "nets": [{"name": "GND", "endpoints": [{"component_key": "source-uid:SR1", "pad": "1"},
                                                   {"component_key": owner_key, "pad": "1"}]}],
            "keepouts": [_keepout(1_000_000, None), _keepout(5_000_000, owner_key, union_index=0x6B4F0ABC)]}


@pytest.mark.parametrize("engine", ["python", "csharp"])
@pytest.mark.parametrize("host_key", ["", LOGO_KEY])  # older host (empty component key) and current host
def test_rows_of_a_board_only_owner_resolve_to_its_address(engine: str, host_key: str, tmp_path: Path) -> None:
    root = _pull(engine, tmp_path, "b", _board(_component("Logo5", "LOGO5UID", host_key=host_key), LOGO_KEY))
    collections = _collections(root)
    logo = next(row for row in collections["components"] if row["spec"]["designator"] == "Logo5")
    assert logo["spec"]["source_link"]["correlation_key"] == LOGO_KEY
    owned = [row for row in collections["keepouts"] if "component_key" in row["altium"]]
    assert [(row["altium"]["component_key"], row["ownership"]) for row in owned] == [(LOGO_KEY, "observe")]
    gnd = next(row for row in collections["nets"] if row["spec"].get("net_name") == "GND")
    assert logo["address"] + "/pad/1" in json.dumps(gnd["spec"])
    assert _loss(root)["complete"] is True


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_unkeyable_component_is_observe_only_not_the_board(engine: str, tmp_path: Path) -> None:
    root = _pull(engine, tmp_path, "u", _board(_component("", ""), ""))
    loss = _loss(root)
    assert loss["complete"] is True and loss["blockers"] == []
    named = [row for row in loss["reviewed_observe_only"] if row["code"] == "COMPONENT_IDENTITY_UNAVAILABLE"]
    assert len(named) == 1 and "1000000" in named[0]["review"] and "2000000" in named[0]["review"]
    assert any(row["code"] == "NET_ENDPOINT_OWNER_UNKEYED" for row in loss["reviewed_observe_only"])
    collections = _collections(root)
    assert [row["spec"]["designator"] for row in collections["components"]] == ["R1"]
    owned = [row for row in collections["keepouts"] if row["spec"]["geometry"]["start_nm"][0] == 5_000_000]
    assert [row["ownership"] for row in owned] == ["observe"]
    assert any(row["code"] == "KEEPOUT_OWNER_UNKEYED" and row["address"] == owned[0]["address"]
               for row in loss["reviewed_observe_only"])


def test_twins_agree_on_unkeyable_owner(tmp_path: Path) -> None:
    rows = _board(_component("", ""), "")
    py, cs = _pull("python", tmp_path, "py", rows), _pull("csharp", tmp_path, "cs", rows)
    assert _loss(py) == _loss(cs)
    assert {k: [r["address"] for r in v] for k, v in _collections(py).items()} == \
        {k: [r["address"] for r in v] for k, v in _collections(cs).items()}

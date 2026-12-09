"""Board-only components (SL1KEY1, finding SL1-LOGO-NO-KEY).

A component placed straight from a footprint library (a logo, fiducial, mounting hole) has no schematic link: no
source UniqueID, hierarchy or source designator. It used to raise COMPONENT_IDENTITY_UNAVAILABLE, which made the whole
board's loss report incomplete (observe-only, no plan). Both twins (pcb_mirror.py / PcbMirrorCodec.cs) now key such a
component from its native board UniqueID (else its designator), report it as board-only, and keep the board complete.
A component with no schematic link, no board UniqueID and no designator is observe-only on its own (SL1KEY2).
"""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI


def _component(designator: str, unique_id: str, linked: bool) -> dict:
    return {"correlation_key": ("source-uid:S" + designator) if linked else "", "designator": designator, "comment": "c",
            "source_designator": designator if linked else "", "source_unique_id": ("S" + designator) if linked else "",
            "source_hierarchical_path": "", "source_library": None, "source_reference": None,
            "library_address": "observe:unknown", "side": "top", "at_nm": [1_000_000, 2_000_000], "rotation_udeg": 0,
            "locked": True, "unique_id": unique_id}


def _snapshot(components: list[dict]) -> dict:
    rows = {"components": components}
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}), **rows}


def _pull(engine: str, tmp_path: Path, name: str, components: list[dict], prior: Path | None = None) -> Path:
    out = tmp_path / name
    if engine == "python":
        prior_collections = json.loads((prior / "source.json").read_text())["collections"] if prior is not None else None
        source = project(_snapshot(components), prior_collections)["bundle_input"]
        build_bundle(source, out)
        (out / "source.json").write_text(json.dumps(source))
        return out
    snapshot = tmp_path / f"{name}-snapshot.json"
    snapshot.write_text(json.dumps(_snapshot(components)))
    args = ["project-pcb-snapshot", "--snapshot", snapshot, "--output", out]
    if prior is not None:
        args += ["--prior-manifest", prior / "manifest.json", "--prior-objects", prior]
    result = subprocess.run(["dotnet", str(LAZY_CLI), *map(str, args)], capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return out


def _components(root: Path) -> dict[str, str]:
    collections = read_collections(root / "manifest.json", root)
    return {row["spec"]["designator"]: row["address"] for row in collections.get("components", [])}


def _loss(root: Path) -> dict:
    found: list[dict] = []

    def walk(node):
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


BOARD = [_component("U1", "AAAAAAAA", True), _component("Logo5", "TQCXRENH", False)]


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_board_only_component_is_keyed_and_board_stays_complete(engine: str, tmp_path: Path) -> None:
    first = _pull(engine, tmp_path, "first", BOARD)
    loss = _loss(first)
    assert loss["complete"] is True and loss["blockers"] == []
    addresses = _components(first)
    assert set(addresses) == {"U1", "Logo5"}
    assert any(row["code"] == "COMPONENT_BOARD_ONLY" and row["address"] == addresses["Logo5"]
               for row in loss["reviewed_observe_only"])
    # Deterministic: same address on a re-pull with the prior bundle and with the rows reversed.
    again = _pull(engine, tmp_path, "again", BOARD, prior=first)
    assert (again / "manifest.json").read_bytes() == (first / "manifest.json").read_bytes()
    assert _components(_pull(engine, tmp_path, "rev", list(reversed(BOARD)))) == addresses


def test_twins_agree_on_board_only_addresses(tmp_path: Path) -> None:
    py, cs = _pull("python", tmp_path, "py", BOARD), _pull("csharp", tmp_path, "cs", BOARD)
    assert _components(py) == _components(cs)
    assert _loss(py) == _loss(cs)


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_board_only_without_uid_uses_designator(engine: str, tmp_path: Path) -> None:
    root = _pull(engine, tmp_path, "d", [_component("FID1", "", False)])
    assert _loss(root)["complete"] is True and "FID1" in _components(root)


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_component_with_nothing_to_key_is_observe_only(engine: str, tmp_path: Path) -> None:
    # SL1KEY2: only that component is observe-only (named in the loss report); the board stays complete.
    root = _pull(engine, tmp_path, "n", [_component("", "", False)])
    loss = _loss(root)
    assert loss["complete"] is True and loss["blockers"] == []
    assert [row["code"] for row in loss["reviewed_observe_only"]] == ["COMPONENT_IDENTITY_UNAVAILABLE"]

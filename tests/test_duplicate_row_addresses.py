"""Identical native rows whose address is a row hash (guides, polygons, dimensions, keepouts) get distinct stable addresses.

A classic board can carry byte-identical primitives without a native UniqueID to tell them apart; the pull used to mint
the same address twice and fail with a duplicate key. Both twins share one rule (PcbMirrorCodec.DistinctAddresses /
pcb_mirror._distinct_addresses).
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI

FAMILIES = ("guides", "polygons", "dimensions", "keepouts")


def _guide(x_nm: int) -> dict:
    return {"kind": "line", "layer_name": "Mechanical 1", "start_nm": [x_nm, 0], "end_nm": [x_nm, 5_000_000]}


def _polygon(x_nm: int) -> dict:
    boundary = [[x_nm, 0], [x_nm + 1_000_000, 0], [x_nm + 1_000_000, 1_000_000]]
    return {"semantic_key": qualified_hash({"polygon": boundary})[:20], "name": "GND_POUR", "net_name": "GND", "layer_name": "Top Layer",
            "unique_id": "", "boundary": boundary, "pour_settings": {"pour_index": 1}, "shelved": False}


def _dimension(x_nm: int) -> dict:
    return {"unique_id": "", "ownership_index": 0, "kind": "linear", "layer_name": "Mechanical 1", "locked": False,
            "geometry": {"references_nm": [[x_nm, 0], [x_nm + 2_000_000, 0]], "text_height_nm": 1_000_000}}


def _keepout(x_nm: int) -> dict:
    return {"unique_id": "", "ownership_index": 0, "family": "track", "source_mode": "board", "keepout_class": "all",
            "layer_id": 1, "layer_name": "Top Layer", "locked": False,
            "geometry": {"start_nm": [x_nm, 0], "end_nm": [x_nm, 3_000_000], "width_nm": 200_000}}


def _rows(reverse: bool = False) -> dict[str, list[dict]]:
    rows = {"guides": [_guide(1_000_000), _guide(1_000_000), _guide(9_000_000)],
            "polygons": [_polygon(0), _polygon(0), _polygon(5_000_000)],
            "dimensions": [_dimension(0), _dimension(0), _dimension(7_000_000)],
            "keepouts": [_keepout(2_000_000), _keepout(2_000_000), _keepout(8_000_000)]}
    return {name: list(reversed(value)) if reverse else value for name, value in rows.items()}


def _snapshot(rows: dict[str, list[dict]]) -> dict:
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}), **rows}


def _pull(engine: str, tmp_path: Path, name: str, rows: dict, prior: Path | None = None) -> Path:
    out = tmp_path / name
    if engine == "python":
        prior_collections = json.loads((prior / "source.json").read_text())["collections"] if prior is not None else None
        source = project(_snapshot(rows), prior_collections)["bundle_input"]
        build_bundle(source, out)
        (out / "source.json").write_text(json.dumps(source))
        return out
    snapshot = tmp_path / f"{name}-snapshot.json"
    snapshot.write_text(json.dumps(_snapshot(rows)))
    args = ["project-pcb-snapshot", "--snapshot", snapshot, "--output", out]
    if prior is not None:
        args += ["--prior-manifest", prior / "manifest.json", "--prior-objects", prior]
    result = subprocess.run(["dotnet", str(LAZY_CLI), *map(str, args)], capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return out


def _addresses(root: Path) -> dict[str, list[str]]:
    collections = read_collections(root / "manifest.json", root)
    return {family: sorted(row["address"] for row in collections.get(family, []) if row["resource_type"] == family[:-1])
            for family in FAMILIES}


@pytest.mark.parametrize("engine", ["python", "csharp"])
def test_identical_rows_get_distinct_addresses_stable_across_order_and_repull(engine: str, tmp_path: Path):
    first = _pull(engine, tmp_path, "first", _rows())
    addresses = _addresses(first)
    for family in FAMILIES:
        assert len(addresses[family]) == 3 and len(set(addresses[family])) == 3, family
    assert _addresses(_pull(engine, tmp_path, "reversed", _rows(reverse=True))) == addresses
    again = _pull(engine, tmp_path, "again", _rows(), prior=first)
    assert (again / "manifest.json").read_bytes() == (first / "manifest.json").read_bytes()


def test_both_twins_agree_and_report_each_disambiguated_row(tmp_path: Path):
    assert _addresses(_pull("python", tmp_path, "py", _rows())) == _addresses(_pull("csharp", tmp_path, "cs", _rows()))
    reviewed = project(_snapshot(_rows()))["bundle_input"]
    codes = sorted(row["code"] for row in _reviewed(reviewed))
    assert codes == ["DIMENSION_DUPLICATE_DISAMBIGUATED", "GUIDE_DUPLICATE_DISAMBIGUATED",
                     "KEEPOUT_DUPLICATE_DISAMBIGUATED", "POLYGON_DUPLICATE_DISAMBIGUATED"]


def _reviewed(bundle_input: dict) -> list[dict]:
    found: list[dict] = []

    def walk(node):
        if isinstance(node, dict):
            if isinstance(node.get("reviewed_observe_only"), list):
                found.extend(row for row in node["reviewed_observe_only"] if row.get("code", "").endswith("_DUPLICATE_DISAMBIGUATED"))
            for value in node.values():
                walk(value)
        elif isinstance(node, list):
            for value in node:
                walk(value)
    walk(bundle_input)
    return found


# MACFIX item 3: the C# store's NFC step (Normalize(FormC)) throws "invalid Unicode code points" on U+FFFE but
# accepts U+FFFF (measured, .NET 10 ICU). The Python store refuses exactly U+FFFE with a coded error and accepts U+FFFF.
@pytest.mark.parametrize("char,refused", [("\ufffe", True), ("\uffff", False)])
def test_twins_agree_on_noncharacters_fffe_ffff(tmp_path: Path, char: str, refused: bool) -> None:
    from etch_for_altium import design_merkle
    rows: dict = {family: [] for family in FAMILIES}
    rows["guides"] = [{**_guide(1_000_000), "layer_name": "G " + char + " x"}]
    if refused:
        with pytest.raises(ValueError, match="INVALID_UNICODE_CODE_POINTS"):
            _pull("python", tmp_path, "py", rows)
        with pytest.raises(ValueError, match="INVALID_UNICODE_CODE_POINTS"):
            design_merkle.canonical_bytes({"k" + char: 1})  # keys too
    else:
        _pull("python", tmp_path, "py", rows)
        design_merkle.canonical_bytes({"k" + char: 1})
    snapshot = tmp_path / "cs-snapshot.json"
    rows["guides"] = [{**_guide(1_000_000), "layer_name": "G @BAD@ x"}]  # spliced: the Python snapshot hash refuses U+FFFE
    snapshot.write_text(json.dumps(_snapshot(rows)).replace("@BAD@", json.dumps(char)[1:-1]))
    result = subprocess.run(["dotnet", str(LAZY_CLI), "project-pcb-snapshot", "--snapshot", str(snapshot),
                             "--output", str(tmp_path / "cs")], capture_output=True, text=True)
    if refused:
        assert result.returncode != 0 and "invalid Unicode code points" in result.stdout + result.stderr
    else:
        assert result.returncode == 0, result.stdout + result.stderr

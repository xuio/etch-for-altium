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

from etch_for_altium.design_merkle import build_bundle, canonical_bytes, qualified_hash, read_collections, verify_bundle
from etch_for_altium.pcb_mirror import (SNAPSHOT_SCHEMA, VERSION, _canonical_seed, _dimension_ownership_index,
                                       _keepout_ownership_index, project)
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


# ADOPT3: an adopted (provider-owned) row claims its recorded address before an unowned identical twin can take it.
OWNED_FAMILIES = {"keepouts": (_keepout, _keepout_ownership_index), "dimensions": (_dimension, _dimension_ownership_index)}


@pytest.mark.parametrize("engine", ["python", "csharp"])
@pytest.mark.parametrize("family", sorted(OWNED_FAMILIES))
def test_owned_row_keeps_its_address_against_an_identical_unowned_twin(engine: str, family: str, tmp_path: Path):
    make, ownership_index = OWNED_FAMILIES[family]
    rows = {name: [] for name in FAMILIES}
    rows[family] = [make(4_000_000), make(4_000_000)]
    first = _pull(engine, tmp_path, "first", rows)
    pulled = _addresses(first)[family]
    assert len(set(pulled)) == 2
    for target in pulled:
        for stamped in (0, 1):
            adopted = {name: [dict(row) for row in value] for name, value in rows.items()}
            adopted[family][stamped]["ownership_index"] = ownership_index(target)
            name = f"adopt-{pulled.index(target)}-{stamped}"
            again = _pull(engine, tmp_path, name, adopted, prior=first)
            resources = {row["address"]: row for row in read_collections(again / "manifest.json", again).get(family, [])
                         if row["resource_type"] == family[:-1]}
            assert sorted(resources) == pulled, (name, sorted(resources))
            assert resources[target]["ownership"] == "managed", (name, resources[target]["ownership"])
            assert [row["ownership"] for row in resources.values()].count("managed") == 1, name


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


# Seed escaping (SEEDESC): both twins must mint the same address for rows with non-ASCII or HTML-sensitive text.
# Non-BMP text (emoji) rides along: both content stores escape it as an uppercase surrogate pair (SEEDESC3 F1).
TEXTS = ("Lötstopp Äußen", "禁止区域 铜", "<GND&\"+3V3'>`", "tab\there\\x", "plain ascii", "emoji 😀 \U0010FFFF\u2028\u00a0\x7f")
_PLAIN = "".join(chr(code) for code in range(0x20, 0x7F) if chr(code) not in "\"&'+<>\\`")


def _text_rows() -> dict[str, list[dict]]:
    rows: dict[str, list[dict]] = {family: [] for family in FAMILIES}
    for index, text in enumerate(TEXTS):
        x_nm = (index + 1) * 10_000_000
        polygon = {key: value for key, value in _polygon(x_nm).items() if key != "semantic_key"}
        for _ in range(2):  # a duplicate pair per text exercises the occurrence mint too
            rows["guides"].append({**_guide(x_nm), "layer_name": text})
            rows["polygons"].append({**polygon, "net_name": text})
            rows["dimensions"].append({**_dimension(x_nm), "layer_name": text})
            rows["keepouts"].append({**_keepout(x_nm), "layer_name": text})
    return rows


def test_twins_agree_on_non_ascii_and_html_sensitive_text(tmp_path: Path):
    python = _addresses(_pull("python", tmp_path, "py", _text_rows()))
    assert all(len(set(python[family])) == 2 * len(TEXTS) for family in FAMILIES), python
    assert python == _addresses(_pull("csharp", tmp_path, "cs", _text_rows()))


def test_seed_escapes_like_system_text_json_default_encoder():
    assert _canonical_seed({"a": "ä中\U0001F600"}) == '{"a":"\\u00E4\\u4E2D\\uD83D\\uDE00"}'
    assert _canonical_seed(["\"&'+<>`\\/", "\n\r\t\b\f\x01\x7f"]) == \
        '["\\u0022\\u0026\\u0027\\u002B\\u003C\\u003E\\u0060\\\\/","\\n\\r\\t\\b\\f\\u0001\\u007F"]'


def test_seed_unchanged_for_plain_ascii_rows():
    """Plain printable-ASCII rows keep the pre-SEEDESC seed, so their minted addresses do not move."""
    corpus = [row for rows in (_rows(), _text_rows()) for family in rows.values() for row in family
              if set(json.dumps(row, ensure_ascii=False)) <= set(_PLAIN + '"')]
    corpus += [{"name": _PLAIN[i:] + _PLAIN[:i], "n": [i, i / 7 + 0.5, True, None], "nested": {"k": _PLAIN[::-1]}}
               for i in range(0, len(_PLAIN), 5)]
    assert len(corpus) > 30
    for row in corpus:
        assert _canonical_seed(row) == json.dumps(row, ensure_ascii=False, separators=(",", ":"))


# SEEDESC2 F2/F3: rule mint and empty polygon semantic_key follow the plugin (reference twin).
def _rule(name: str, native_kind) -> dict:
    row = {"name": name, "rule_kind": "eRule_Clearance", "priority": 1, "enabled": True, "scope1": "All", "scope2": "All",
           "constraints": {}, "native_storage": {}}
    return row if native_kind is None else {**row, "native_kind": native_kind}


def test_twins_agree_on_rule_and_empty_semantic_key_addresses(tmp_path: Path) -> None:
    rows: dict = {family: [] for family in FAMILIES}
    rows["polygons"] = [{**_polygon(0), "semantic_key": ""}, {**_polygon(4_000_000), "semantic_key": ""}]
    rows["rules"] = [_rule("INT KIND", 0), _rule("STR KIND", "eRule_Clearance"), _rule("NO KIND", None)]
    py_root, cs_root = _pull("python", tmp_path, "py", rows), _pull("dotnet", tmp_path, "cs", rows)
    assert _addresses(py_root) == _addresses(cs_root)
    py_rules, cs_rules = _rule_addresses(py_root), _rule_addresses(cs_root)
    assert len(cs_rules) == 3 and py_rules == cs_rules


def _rule_addresses(root: Path) -> list[str]:
    collections = read_collections(root / "manifest.json", root)
    return sorted(row["address"] for rows in collections.values() for row in rows
                  if isinstance(row, dict) and str(row.get("address", "")).startswith("pcb/rule/"))


# SEEDESC3 F4: snapshot numbers in json.dumps text (1e-05, 2.0, 1e+16) seed like a live .NET double in both twins.
# No twin pull with floats: both content stores reject floating-point numbers (IR v2), so F4 cannot move a stored
# row; the unit pin below holds the .NET text (PcbMirrorCodec.WriteSeed is its C# side).


def test_float_seed_is_dotnet_double_text_and_plain_rows_keep_their_seed() -> None:
    expected = {1e-05: "1E-05", 2.5e-07: "2.5E-07", 1e15: "1000000000000000", 1e16: "10000000000000000", 1.2345e17: "1.2345E+17",
                1e300: "1E+300", 90.0: "90", 0.0001: "0.0001", -0.0: "-0", 123456789012345.67: "123456789012345.67", 0.5: "0.5",
                5e-324: "5E-324", 1.7976931348623157e308: "1.7976931348623157E+308", 12345678901234568.0: "12345678901234568",
                -0.00012: "-0.00012", -1.5e-7: "-1.5E-07"}  # values from a .NET 10 probe (JsonValue.Create(double).ToJsonString)
    assert {value: _canonical_seed(value) for value in expected} == expected
    row = {**_keepout(1_000_000), "probe": 0.5}  # floats whose repr already equals the .NET text keep the old seed
    assert _canonical_seed(row) == json.dumps(row, separators=(",", ":"))


# SEEDESC3 F1: the Python content store writes the same bytes as the C# store (UnsafeRelaxedJsonEscaping).
MERKLE_TEXT = ("R \x01\x1f\x7f\x85\u00a0\u00ad\u200b\u2028\u2029\ufeff\ue000\u0378\u3000 \U0001F600\U0010FFFF"
               " é中 \" \\ & < + ` ' \n\t\b\f\r")


def test_twins_write_identical_merkle_objects_for_escaped_text(tmp_path: Path) -> None:
    rows: dict = {family: [] for family in FAMILIES}
    rows["rules"] = [_rule(MERKLE_TEXT, 0)]
    rows["guides"] = [{**_guide(1_000_000), "layer_name": MERKLE_TEXT}]
    py_root, cs_root = _pull("python", tmp_path, "py", rows), _pull("dotnet", tmp_path, "cs", rows)

    def objects(root: Path) -> set[str]:
        return {path.name for path in (root / "objects").rglob("*") if path.is_file()}

    assert objects(py_root) == objects(cs_root)
    assert verify_bundle(cs_root / "manifest.json", cs_root)["status"] == "verified"
    collections = read_collections(cs_root / "manifest.json", cs_root)
    assert chr(0x1F600) in json.dumps(collections, ensure_ascii=False)  # Python reads the C#-written emoji object
    assert canonical_bytes({"k": MERKLE_TEXT}) == ('{"k":"R \\u0001\\u001F\\u007F\\u0085\\u00A0\u00ad\u200b\\u2028\\u2029\\uFEFF\\uE000'
                                                   '\\u0378\\u3000 \\uD83D\\uDE00\\uDBFF\\uDFFF é中 \\" \\\\ & < + ` \' '
                                                   '\\n\\t\\b\\f\\r"}').encode()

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

"""Schematic drawing defaults that make etch sheets look like Altium's own (F16-F19, F21).

The host-side code needs Altium to run; these tests pin the native contract in the source and
check the AD-free validator. Each item was also proven live with an Altium render.
"""
from __future__ import annotations

import json
import re
import subprocess
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def _source(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def test_sheet_plan_wires_use_altium_default_widths() -> None:
    # F16: Smallest (0) wires render as vanishing hairlines; Altium places wires/buses at Small (1)
    # and signal harnesses at Medium (2).
    source = _source("SheetDrawingPlanActions.cs")
    block = source[source.index('case "signal_harness":'):source.index('case "harness_connector":')]
    assert 'result["line_width"] = kind == "signal_harness" ? 2 : 1;' in block


def test_text_frames_are_sized_from_the_document_font() -> None:
    # F21: frames sized from a small requested font clipped their own text.
    source = _source("SheetDrawingPlanActions.cs")
    assert "var glyph = Math.Max(font, 100) * 10_000;" in source
    assert "var height = glyph * 3 / 2;" in source


def test_sheet_symbol_keeps_altium_fill_and_places_its_labels() -> None:
    # F17: no forced unfilled body; name above the top-left corner, file name below the bottom-left.
    source = _source("ReusableBlockActions.cs")
    create = source[source.index("private static SCH.ISch_SheetSymbol CreateSheetSymbol"):source.index("private static SheetSymbolReadback SheetSymbolDetail")]
    assert "SetState_IsSolid(false)" not in create
    assert "SheetSymbolLabelLocations(spec.AtNm[0], spec.AtNm[1], spec.SizeNm[1])" in create
    assert create.count("SetState_Location(") == 3  # symbol, sheet name, file name
    assert "SheetNameRiseNm = 40 * 25_400" in source
    assert "SheetFileNameDropNm = 100 * 25_400" in source


def test_books_write_per_document_title_blocks() -> None:
    # F18: per-sheet title blocks are written as document parameters plus "=Name" strings.
    book = _source("SheetDrawingBookActions.cs")
    assert "SHEET_TITLE_BLOCK_NOT_PROMOTED" not in book
    assert "SchematicDocumentActions.ApplyTitleBlock(" in book
    assert '["set_title_block"] = document["created"]' in book
    writer = _source("SchematicDocumentActions.cs")
    positions = dict(re.findall(r'\["(\w+)"\] = \((\d+, \d+)\)', writer))
    assert set(positions) == {"Title", "DocumentNumber", "Revision", "SheetNumber", "SheetTotal", "DrawnBy"}
    assert 'label.SetState_Text("=" + pair.Key);' in writer
    assert "TITLE_BLOCK_READBACK_MISMATCH" in writer
    # IDs must differ per document: Altium replaces UniqueIDs repeated across a project.
    assert "document = Path.GetFileName(path).ToUpperInvariant()" in writer


def test_project_parameters_accept_prefixed_hashes() -> None:
    # F19: "sha256:<hex>" from other receipts is accepted as well as bare hex.
    source = _source("ProjectParameterActions.cs")
    # FINDFIX5: the shared normalizer strips the prefix (any case); a malformed value is HASH_INVALID.
    assert 'FileSha256.Bare(Required(parameters, "expected_sha256"))' in source
    core = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.ProviderData/PluginReliabilityCore.cs").read_text(encoding="utf-8")
    assert 'text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? text[7..] : text' in core


def test_sheet_plan_title_block_accepts_number_and_drawn_by() -> None:
    assert CLI.exists(), f"Build ProviderDataCli first: {CLI}"
    plan = {
        "schema": "org.etch.sheet-drawing-plan", "version": "0.1.1",
        "project": {"project_ref": "TEST", "page_key": "TEST-1", "doc_name": "Test.SchDoc"},
        "sheet": {"format": "A4", "orientation": "landscape",
                  "title_block": {"Title": "T", "DocumentNumber": "D-1", "Revision": "A", "SheetNumber": "1",
                                  "SheetTotal": "1", "DrawnBy": "etch"}},
        "objects": [{"kind": "wire", "id": "W", "vertices": [{"x": 0, "y": 0}, {"x": 1000000, "y": 0}]}],
        "expected_netlist": [{"net": "A", "members": ["R1.1"], "scope": "local"}],
        "bindings": {"schlib_content_hash": "sha256:" + "1" * 64, "prior_sheet_state": "new"},
    }
    with tempfile.TemporaryDirectory() as directory:
        path = Path(directory) / "plan.json"
        path.write_text(json.dumps(plan), encoding="utf-8")
        completed = subprocess.run(["dotnet", str(CLI), "validate-sheet-plan", "--plan", str(path)],
                                   text=True, capture_output=True, check=False)
    report = json.loads(completed.stdout)
    assert not [issue for issue in report.get("issues", []) if "title_block" in json.dumps(issue)], report
    # The unreleased 0.2.0 draft schema is not part of every checkout; check it where it exists.
    schemas = [ROOT / "docs/sheet-drawing-plan.schema.json"]
    schemas += [path for path in [ROOT / "docs/sheet-drawing-plan-0.2.0.draft.schema.json"] if path.exists()]
    for schema in schemas:
        text = schema.read_text(encoding="utf-8")
        assert '"DocumentNumber": {"type":"string"}' in text and '"DrawnBy": {"type":"string"}' in text


def test_power_port_styles_use_altium_enum_names_and_read_back() -> None:
    # The hand-written table was off by one against TPowerObjectStyle (Circle, Arrow, Bar, Wave, GndPower,
    # GndSignal, GndEarth): "bar" drew a circle and "power_gnd" a wave. Names now resolve through the SDK enum.
    source = _source("SchematicActions.cs")
    for plan, native in (("circle", "ePowerCircle"), ("arrow", "ePowerArrow"), ("bar", "ePowerBar"), ("wave", "ePowerWave"),
                         ("power_gnd", "ePowerGndPower"), ("signal_gnd", "ePowerGndSignal"), ("earth", "ePowerGndEarth")):
        assert f'"{plan}" => (int)AltiumEnum.Value<SCH.TPowerObjectStyle>("{native}")' in source
    assert '"wave" => 2' not in source and '"power_gnd" => 3' not in source
    assert 'PowerStyle(RequiredString(properties, "style_name")) != specific.GetProperty("style").GetInt32()' in source


def test_omitted_line_width_keeps_altiums_default() -> None:
    # F10: schematic.apply forced Smallest whenever a request left the width out.
    source = _source("SchematicActions.cs")
    lines = source.splitlines()
    writes = [index for index, line in enumerate(lines) if "SetState_LineWidth(" in line and '"line_width"' in line]
    assert len(writes) == 6  # wire/bus, line/bus entry, rectangle/text/image, signal harness, harness connector, blanket
    assert all('TryGetProperty("line_width"' in lines[index - 1] for index in writes)

from __future__ import annotations

import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import pytest

pytestmark = pytest.mark.monorepo  # reads monorepo files outside this tree (tests/conftest.py)


ROOT = Path(__file__).resolve().parents[3]
SCRIPT = ROOT / "hardware/altium/scripts/build_native_footprint_overview.py"
NORMALIZER = ROOT / "tools/altium-automation/scripts/normalize-schematic-svgs.py"


def test_symbol_overview_keeps_native_png_and_svg_as_distinct_selectable_sources():
    with TemporaryDirectory() as temporary:
        root = Path(temporary)
        renders = root / "footprints"
        symbols = root / "symbols"
        components = root / "components"
        for directory in (renders, symbols, components):
            directory.mkdir()
        (symbols / "U-TEST--part-1--2d.png").write_bytes(b"png")
        (symbols / "U-TEST--part-1--2d.svg").write_text("<svg/>", encoding="utf-8")
        (components / "symbols.csv").write_text("symbol_name,footprint\nU-TEST,\n", encoding="utf-8")
        output = root / "overview.html"
        absent_report = root / "absent-schlib-report.json"
        subprocess.run([
            sys.executable, str(SCRIPT), str(renders), "--symbol-directory", str(symbols),
            "--components-directory", str(components), "--output", str(output),
            "--schlib-report", str(absent_report),
        ], check=True, capture_output=True, text=True)
        html = output.read_text(encoding="utf-8")
        assert '"url":"symbols/U-TEST--part-1--2d.png"' in html
        assert '"vector_url":"symbols/U-TEST--part-1--2d.svg"' in html
        assert "renderSource.value==='vector'&&Boolean(view.vector_url)" in html
        assert "view.group==='symbol'?'NATIVE SCHEMATIC SVG':'TYPED-IR SVG'" in html


def test_schematic_svg_normalizer_refreshes_hash_bound_vector_report_and_is_idempotent():
    with TemporaryDirectory() as temporary:
        root = Path(temporary)
        svg = root / "U-TEST--part-1--2d.svg"
        emf = svg.with_suffix(".emf")
        svg.write_text(
            '<svg xmlns="http://www.w3.org/2000/svg" width="20" height="10">'
            '<g transform="matrix(0.0625 0 0 0.0625 0 0)">'
            '<path stroke="#800000" stroke-width="16" d="M0 0L10 0"/></g></svg>',
            encoding="utf-8")
        emf.write_bytes(b"native")
        report = root / "report.json"
        report.write_text(json.dumps({
            "vectors": [{"name": "U-TEST", "part": 1, "svg": {"path": "old.svg"}}],
            "svg": [{"path": "old/U-TEST--part-1--2d.svg"}],
        }), encoding="utf-8")
        first = subprocess.run([
            sys.executable, str(NORMALIZER), str(root), "--report", str(report),
        ], check=True, capture_output=True, text=True)
        first_result = json.loads(first.stdout)
        assert first_result["changed_svg_count"] == 1
        updated = json.loads(report.read_text(encoding="utf-8"))
        assert updated["vectors"][0]["svg"]["sha256"] == __import__("hashlib").sha256(svg.read_bytes()).hexdigest()
        assert updated["vectors"][0]["svg"]["cosmetic_stroke_count"] == 1
        assert updated["vectors"][0]["local_emf_path"] == str(emf)
        second = subprocess.run([
            sys.executable, str(NORMALIZER), str(root), "--report", str(report),
        ], check=True, capture_output=True, text=True)
        assert json.loads(second.stdout)["changed_svg_count"] == 0

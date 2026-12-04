import csv
import json
from pathlib import Path
import subprocess

from etch_for_altium.library_quality import _local_reference_exists, validate
import pytest


def _write_csv(path, rows):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("w", encoding="utf-8", newline="") as handle:
        writer = csv.DictWriter(handle, fieldnames=rows[0])
        writer.writeheader(); writer.writerows(rows)


def _fixture(tmp_path):
    root = tmp_path
    _write_csv(root/"components"/"footprints.csv", [{
        "output_name":"FP", "source_kind":"manual", "source_name":"FP",
        "reuse_policy":"exact_clone", "status":"APPROVED", "notes":"governed",
    }])
    _write_csv(root/"components"/"symbols.csv", [{
        "symbol_name":"U-X", "status":"APPROVED", "source":"manual reference",
        "datasheet":"", "manual_symbol":"X", "pin_table":"", "footprint":"FP",
    }])
    for name in ("passive-components.csv", "exact-components.csv"):
        _write_csv(root/"components"/name, [{"symbol_name":"unused", "status":"RETIRED"}])
    (root/"components"/"symbol-layout-policy.json").write_text(json.dumps({
        "sheet_contract":{"width_mil":16500,"height_mil":11700,"margin_mil":500,
                          "maximum_body_width_mil":3000,
                          "maximum_body_height_mil":10700}}))
    pcb={"resources":[{"name":"FP","address":"pcblib.footprint.fp","spec":{}}]}
    sch={"resources":[{"name":"U-X","address":"schlib.symbol.u-x","spec":{
        "part_count":1,"primitives":[{"kind":"rectangle","part":1,"display_mode":0,
        "at_internal":[0,-2_000_000],"corner_internal":[10_000_000,0]}],
        "implementations":[{"model_type":"PCBLIB","model_name":"FP"}]}}]}
    return root,pcb,sch


def test_whole_library_quality_accepts_traceable_sheet_fit(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    report=validate(pcb,sch,root)
    assert report["status"]=="passed"
    assert report["census"]["largest_symbol_width_mil"]==1000


def test_whole_library_quality_fails_closed_on_oversize_and_missing_binding(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    body=sch["resources"][0]["spec"]["primitives"][0]
    body["corner_internal"]=[31_000_000,0]
    sch["resources"][0]["spec"]["implementations"][0]["model_name"]="MISSING"
    report=validate(pcb,sch,root)
    assert report["status"]=="failed"
    assert {item["check"] for item in report["findings"]}=={"symbol_sheet_fit","traceability"}


def test_line_art_passive_is_measured_without_requiring_a_rectangle(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    sch["resources"][0]["spec"]["primitives"]=[
        {"kind":"pin","part":1,"at_internal":[0,0],"length_internal":1_000_000},
        {"kind":"line","part":1,"x1_internal":1_000_000,"y1_internal":0,
         "x2_internal":2_000_000,"y2_internal":0},
    ]
    report=validate(pcb,sch,root)
    assert report["status"]=="passed"
    assert report["symbol_fit_census"][0]["body_kind"]=="line-art"


def test_incomplete_nonapproved_registry_row_is_ignored(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    # DictReader represents omitted trailing columns as None.  Provisional rows
    # must not crash a whole-library gate merely because they do not populate
    # release-only columns such as status yet.
    (root/"components"/"passive-components.csv").write_text(
        "symbol_name,source_kind,status\nR-INCOMPLETE,manual\n",
        encoding="utf-8",
    )
    assert validate(pcb,sch,root)["status"]=="passed"


def test_hash_bound_compiler_contribution_can_trace_a_derived_footprint_name(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    (root/"components"/"footprints.csv").write_text(
        "output_name,source_kind,source_name,reuse_policy,status,notes\n",
        encoding="utf-8",
    )
    report=validate(pcb,sch,root,{"contributions":[{
        "resource":"pcblib.footprint.fp",
        "source":"validation/remediation.md#E17",
        "source_kind":"release-remediation",
    }]})
    assert report["status"]=="passed"


def test_native_contribution_requires_hash_bound_origin(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    report=validate(pcb,sch,root,{"contributions":[{
        "source":"native-reference-schlib", "source_kind":"exact-reference-clone",
        "resource":"schlib.symbol.u-x", "source_name":"X",
    }]})
    assert report["status"]=="failed"
    finding=next(item for item in report["findings"]
                 if item.get("reason")=="native contribution lacks hash-bound provenance")
    assert finding["missing_fields"]==["source_bundle_hash","source_resource_hash"]


def test_native_generator_requires_input_and_baseline_hashes(tmp_path):
    root,pcb,sch=_fixture(tmp_path)
    report=validate(pcb,sch,root,{"contributions":[{
        "source":"native-generator-baseline", "source_kind":"ipc-generator-baseline",
        "resource":"pcblib.footprint.fp", "input_hash":"sha256:input",
    }]})
    finding=next(item for item in report["findings"]
                 if item.get("reason")=="native generator contribution lacks hash-bound provenance")
    assert finding["missing_fields"]==["baseline_bundle_hash"]


def test_native_contribution_keyed_on_mechanism_still_requires_hashes(tmp_path):
    # [ADJUDICATION-2026-09-03 V2] after the citation re-emit, `source` carries the
    # AUTHORITY and the clone marker moved to `mechanism`.  Without this test the
    # provenance rule can silently stop firing the next time the shape moves.
    root,pcb,sch=_fixture(tmp_path)
    report=validate(pcb,sch,root,{"contributions":[{
        "source":"components/exact-components.csv@f79311d9 PRECAP-2026-09-01",
        "mechanism":"native-reference-schlib", "source_kind":"exact-reference-clone",
        "resource":"schlib.symbol.u-x", "source_name":"X",
    }]})
    assert report["status"]=="failed"
    finding=next(item for item in report["findings"]
                 if item.get("reason")=="native contribution lacks hash-bound provenance")
    assert finding["missing_fields"]==["source_bundle_hash","source_resource_hash"]


def test_native_generator_keyed_on_mechanism_still_requires_hashes(tmp_path):
    # Same guard for the generator-baseline branch, which moved from an equality
    # test on `source` to membership across (source, mechanism).
    root,pcb,sch=_fixture(tmp_path)
    report=validate(pcb,sch,root,{"contributions":[{
        "source":"components/footprints.csv@abc12345 EXAMPLE-2026-01-01",
        "mechanism":"native-generator-baseline", "source_kind":"ipc-generator-baseline",
        "resource":"pcblib.footprint.fp", "input_hash":"sha256:input",
    }]})
    finding=next(item for item in report["findings"]
                 if item.get("reason")=="native generator contribution lacks hash-bound provenance")
    assert finding["missing_fields"]==["baseline_bundle_hash"]


@pytest.mark.monorepo
def test_path_at_commit_provenance_resolves_without_treating_tag_as_filename():
    repo_root = Path(__file__).parents[3]
    source_root = repo_root / "hardware" / "altium"
    commit = subprocess.run(
        ["git", "-C", str(repo_root), "rev-parse", "--short=8", "HEAD"],
        check=True, capture_output=True, text=True,
    ).stdout.strip()
    assert _local_reference_exists(
        source_root,
        f"components/exact-components.csv@{commit} V15-2026-09-03",
    )
    assert not _local_reference_exists(
        source_root,
        "components/exact-components.csv@deadbeef V15-2026-09-03",
    )


@pytest.mark.monorepo
def test_step_path_at_commit_provenance_resolves_like_other_governed_assets():
    repo_root = Path(__file__).parents[3]
    source_root = repo_root / "hardware" / "altium"
    commit = subprocess.run(
        ["git", "-C", str(repo_root), "rev-parse", "--short=8", "HEAD"],
        check=True, capture_output=True, text=True,
    ).stdout.strip()
    assert _local_reference_exists(
        source_root,
        f"sources/approved-bom/models/Vishay-IHSR4040DZ.step@{commit} V15-2026-09-04",
    )

"""Whole-library presentation and traceability gates for canonical IR."""

from __future__ import annotations

import csv
import json
from pathlib import Path
import re
import subprocess

from .library_state import content_hash


def _rows(path: Path) -> list[dict[str, str]]:
    with path.open(encoding="utf-8-sig", newline="") as handle:
        return list(csv.DictReader(handle))


def _layout(profile=None) -> dict:
    """Where the library's registries live (drawing profile ``gates.library_source_layout``)."""
    from . import drawing_profile
    return (profile or drawing_profile.active()).get("gates.library_source_layout")


def _approved_symbol_rows(source_root: Path, layout: dict | None = None) -> dict[str, list[dict[str, str]]]:
    layout = layout or _layout()
    result: dict[str, list[dict[str, str]]] = {}
    for relative in layout["symbol_registries"]:
        for row in _rows(source_root / relative):
            if (row.get("status") or "").strip().upper() == "APPROVED":
                result.setdefault((row.get("symbol_name") or "").strip(), []).append(row)
    return result


def exact_clone_symbols(source_root: Path, layout: dict | None = None) -> set[str]:
    """Approved symbols the registries mark as exact library copies (the layout's ``exact_clone_marker_column``
    is non-empty); the symbol lint judges these only by the clone policy."""
    layout = layout or _layout()
    column = layout.get("exact_clone_marker_column")
    if not column: return set()
    return {name for name, rows in _approved_symbol_rows(source_root, layout).items()
            if name and any((row.get(column) or "").strip() for row in rows)}


def _approved_footprint_rows(source_root: Path, layout: dict | None = None) -> dict[str, dict[str, str]]:
    layout = layout or _layout()
    return {
        row["output_name"].strip(): row
        for row in _rows(source_root / layout["footprint_registry"])
        if (row.get("status") or "").strip().upper() == "APPROVED"
    }


def _primitive_points(item: dict) -> list[tuple[int, int]]:
    points: list[tuple[int, int]] = []
    for field in ("at_internal", "corner_internal", "center_internal", "location_internal"):
        value = item.get(field)
        if isinstance(value, list) and len(value) >= 2:
            points.append((int(value[0]), int(value[1])))
    for x_field, y_field in (("x_internal", "y_internal"),
                             ("x1_internal", "y1_internal"),
                             ("x2_internal", "y2_internal")):
        if x_field in item and y_field in item:
            points.append((int(item[x_field]), int(item[y_field])))
    # Pin direction conventions vary by object generation.  A conservative
    # symmetric envelope includes the full pin length without relying on UI
    # orientation semantics and can only make the sheet-fit gate stricter.
    if item.get("kind") == "pin" and points:
        length = int(item.get("length_internal", 0))
        x, y = points[0]
        points.extend(((x-length, y), (x+length, y), (x, y-length), (x, y+length)))
    return points


def _repo_relative_prefix(source_root: Path) -> str | None:
    """'<library root relative to its git repo>/' so repo-relative references resolve too."""
    root = source_root.resolve()
    for parent in (root, *root.parents):
        if (parent / ".git").exists():
            relative = root.relative_to(parent).as_posix()
            return None if relative == "." else relative + "/"
    return None


def _local_reference_exists(source_root: Path, reference: str, layout: dict | None = None) -> bool:
    roots = tuple((layout or _layout())["local_reference_roots"])
    value = reference.split("#", 1)[0].strip()
    if not value or "://" in value:
        return True
    if value.startswith("native-"):
        return False
    prefix = _repo_relative_prefix(source_root)
    if prefix and value.startswith(prefix):
        value = value.removeprefix(prefix)
    commit = None
    tagged = re.match(
        r"^(.+?\.(?:csv|json|md|pdf|step))@([0-9a-f]{8,40})(?:\s+.*)?$",
        value,
        re.IGNORECASE,
    )
    if tagged:
        value, commit = tagged.group(1), tagged.group(2).lower()
    match = re.match(r"^(.+?\.(?:csv|json|md|pdf|step))(?:\s+.*)?$", value, re.IGNORECASE)
    if match:
        value = match.group(1)
    if value.startswith(roots):
        if not (source_root / value).exists():
            return False
        if commit is not None:
            resolved = subprocess.run(
                ["git", "-C", str(source_root), "rev-parse", "--verify", f"{commit}^{{commit}}"],
                capture_output=True,
                text=True,
                timeout=30,
            )
            return resolved.returncode == 0
        return True
    return True


def _sheet_contract(source_root: Path, layout: dict, profile=None) -> dict:
    """The sheet contract (page size, margin, body caps): the layout's sheet-contract file when it names one,
    else the drawing profile (sheet.page, symbol.body, symbol.envelope)."""
    from . import drawing_profile
    if layout.get("sheet_contract_file"):
        return json.loads((source_root / layout["sheet_contract_file"]).read_text(encoding="utf-8-sig"))["sheet_contract"]
    p = profile or drawing_profile.active()
    return {**p.get("sheet.page"), "maximum_body_width_mil": p.get("symbol.body.maximum_width_mil"),
            "maximum_body_height_mil": p.get("symbol.envelope.maximum_body_height_mil")}


def validate(pcblib: dict, schlib: dict, source_root: Path,
             compilation_report: dict | None = None, profile=None) -> dict:
    layout = _layout(profile)
    sheet = _sheet_contract(source_root, layout, profile)
    maximum_width, maximum_height = int(sheet["maximum_body_width_mil"]), int(sheet["maximum_body_height_mil"])
    sheet_width = int(sheet["width_mil"]) - 2 * int(sheet["margin_mil"])
    footprints = {item["name"]: item for item in pcblib.get("resources", [])}
    symbols = {item["name"]: item for item in schlib.get("resources", [])}
    footprint_rows = _approved_footprint_rows(source_root, layout)
    symbol_rows = _approved_symbol_rows(source_root, layout)
    contributed_addresses = {
        str(item.get("resource", ""))
        for item in (compilation_report or {}).get("contributions", [])
        if item.get("resource")
    }
    findings: list[dict] = []
    fit_census: list[dict] = []

    for name, resource in sorted(symbols.items()):
        part_count = int(resource["spec"].get("part_count", 1))
        rectangles = [item for item in resource["spec"].get("primitives", [])
                      if item.get("kind") == "rectangle"
                      and int(item.get("display_mode", 0)) == 0]
        by_part = {int(item.get("part", 1)): item for item in rectangles}
        for part in range(1, part_count + 1):
            body = by_part.get(part)
            if body is None:
                points = [point for item in resource["spec"].get("primitives", [])
                          if int(item.get("part", part)) in {0, part}
                          for point in _primitive_points(item)]
                if not points:
                    findings.append({"resource": name, "check": "symbol_sheet_fit",
                                     "part": part, "reason": "symbol part has no measurable primitives"})
                    continue
                width = (max(x for x, _ in points)-min(x for x, _ in points)) // 10000
                height = (max(y for _, y in points)-min(y for _, y in points)) // 10000
                fit_census.append({"symbol": name, "part": part,
                                   "width_mil": width, "height_mil": height,
                                   "body_kind": "line-art"})
                if width > sheet_width or height > maximum_height:
                    findings.append({"resource": name, "check": "symbol_sheet_fit",
                                     "part": part, "width_mil": width, "height_mil": height,
                                     "maximum_width_mil": sheet_width,
                                     "maximum_height_mil": maximum_height,
                                     "body_kind": "line-art"})
                continue
            at, corner = body.get("at_internal"), body.get("corner_internal")
            if not at or not corner:
                findings.append({"resource": name, "check": "symbol_sheet_fit",
                                 "part": part, "reason": "body has no rectangular bounds"})
                continue
            width = abs(int(corner[0]) - int(at[0])) // 10000
            height = abs(int(corner[1]) - int(at[1])) // 10000
            fit_census.append({"symbol": name, "part": part,
                               "width_mil": width, "height_mil": height,
                               "body_kind": "rectangle"})
            if width > maximum_width or height > maximum_height:
                findings.append({"resource": name, "check": "symbol_sheet_fit",
                                 "part": part, "width_mil": width, "height_mil": height,
                                 "maximum_width_mil": maximum_width,
                                 "maximum_height_mil": maximum_height})

    for name, resource in sorted(footprints.items()):
        row = footprint_rows.get(name)
        if row is None and resource.get("address") not in contributed_addresses:
            findings.append({"resource": name, "check": "traceability",
                             "reason": "no APPROVED footprint registry row"})
            continue
        if row is None:
            # Derived/remediated resources can be release-traceable through the
            # hash-bound compiler contribution ledger without requiring a
            # second, stale registry alias for the emitted name.
            continue
        missing = [field for field in ("source_kind", "source_name", "reuse_policy", "notes")
                   if not row.get(field, "").strip()]
        if missing:
            findings.append({"resource": name, "check": "traceability",
                             "reason": "incomplete footprint registry provenance",
                             "missing_fields": missing})

    for name, resource in sorted(symbols.items()):
        rows = symbol_rows.get(name, [])
        if not rows:
            findings.append({"resource": name, "check": "traceability",
                             "reason": "no APPROVED symbol registry row"})
            continue
        row = rows[0]
        if not any(row.get(field, "").strip() for field in ("source", "datasheet", "manual_symbol")):
            findings.append({"resource": name, "check": "traceability",
                             "reason": "symbol has no governed source, datasheet, or manual baseline"})
        pin_table = row.get("pin_table", "").strip()
        pin_path = source_root / (pin_table if pin_table.startswith("pins/")
                                  else "pins/" + pin_table)
        if pin_table and not pin_path.is_file():
            findings.append({"resource": name, "check": "traceability",
                             "reason": "pin table path does not resolve", "path": pin_table})
        for implementation in resource["spec"].get("implementations", []):
            if str(implementation.get("model_type", "")).upper() != "PCBLIB":
                continue
            model = str(implementation.get("model_name", "")).strip()
            if not model or model not in footprints:
                findings.append({"resource": name, "check": "traceability",
                                 "reason": "PCBLIB implementation does not resolve",
                                 "model_name": model})

    contribution_counts: dict[str, int] = {}
    unresolved_sources: list[str] = []
    if compilation_report is not None:
        for contribution in compilation_report.get("contributions", []):
            address = str(contribution.get("resource", ""))
            if address:
                contribution_counts[address] = contribution_counts.get(address, 0) + 1
            source = str(contribution.get("source", ""))
            # [ADJUDICATION-2026-09-03 V2] `source` now carries the AUTHORITY (a
            # governed path@commit), so the mechanism moved to its own field; the
            # hash-bound provenance rule keys on either, or it would silently stop
            # firing for exact-reference clones the moment the citation improved.
            mechanism = str(contribution.get("mechanism", ""))
            native = tuple(
                t for t in (source, mechanism)
                if t.startswith(("native-reference-", "native-symbol-baseline"))
            )
            if native:
                source = native[0]
                required = ("source_name", "source_bundle_hash", "source_resource_hash")
                missing = [field for field in required if not contribution.get(field)]
                if missing:
                    findings.append({"resource": address or "source-compilation.report",
                                     "check": "traceability",
                                     "reason": "native contribution lacks hash-bound provenance",
                                     "source": source, "missing_fields": missing})
            elif "native-generator-baseline" in (source, mechanism):
                missing = []
                if not contribution.get("baseline_bundle_hash"):
                    missing.append("baseline_bundle_hash")
                if not (contribution.get("input_hash") or contribution.get("model_sha256")):
                    missing.append("input_hash|model_sha256")
                if missing:
                    findings.append({"resource": address or "source-compilation.report",
                                     "check": "traceability",
                                     "reason": "native generator contribution lacks hash-bound provenance",
                                     "source": source, "missing_fields": missing})
            elif source and not _local_reference_exists(source_root, source, layout):
                unresolved_sources.append(source)
        for source in sorted(set(unresolved_sources)):
            findings.append({"resource": "source-compilation.report", "check": "traceability",
                             "reason": "contribution source path does not resolve", "path": source})

    report = {
        "schema": "org.etch.library-quality-gate", "version": "1.0.0",
        "status": "passed" if not findings else "failed",
        "pcblib_hash": content_hash(pcblib), "schlib_hash": content_hash(schlib),
        "sheet_contract": sheet,
        "census": {"footprints": len(footprints), "symbols": len(symbols),
                   "symbol_parts": len(fit_census),
                   "largest_symbol_width_mil": max((x["width_mil"] for x in fit_census), default=0),
                   "largest_symbol_height_mil": max((x["height_mil"] for x in fit_census), default=0),
                   "contribution_bound_resources": len(contribution_counts)},
        "symbol_fit_census": fit_census,
        "findings": findings,
    }
    report["content_hash"] = content_hash(report)
    return report

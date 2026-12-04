"""Obligation-first library release audit.

Unlike inventory traceability, this walks from the governed review register to
the resulting artifacts.  An obligation may only close through a proven change
or an explicit, hash-bound blocked receipt.
"""

from __future__ import annotations

import csv
import json
import re
from decimal import Decimal
from pathlib import Path
from typing import Any

from .library_state import content_hash

IU_PER_MM = Decimal("393700.7874015748")
REGISTER_ID_RE = re.compile(r"(?<![A-Za-z0-9.\-])([VEGO]\d{1,2}[a-z]?)(?![.\d])")
REGISTER_BULLET_RE = re.compile(r"^-\s+([VEGO]\d{1,2}[a-z]?)\b")
REGISTER_RANGE_RE = re.compile(r"\b([VEGO])(\d{1,2})\s*[-–]\s*(?:[VEGO])?(\d{1,2})\b")


def _portable_numbers(value: Any) -> Any:
    """Represent policy decimals as canonical strings without weakening IR rules."""
    if isinstance(value, dict):
        return {key: _portable_numbers(item) for key, item in value.items()}
    if isinstance(value, list):
        return [_portable_numbers(item) for item in value]
    if isinstance(value, float):
        return format(Decimal(str(value)), "f")
    return value


def _artifact_hash(value: dict) -> str:
    return str(value.get("content_hash") or content_hash(_portable_numbers(value)))


def _mm(value: Any) -> Decimal:
    return Decimal(str(value)) / IU_PER_MM


def _resource(bundle: dict, name: str) -> dict | None:
    return next((item for item in bundle.get("resources", []) if item.get("name") == name), None)


def _near(actual: Decimal, expected: Any, tolerance: Any) -> bool:
    return abs(actual - Decimal(str(expected))) <= Decimal(str(tolerance))


def markdown_register_items(paths: list[Path]) -> dict[str, dict[str, Any]]:
    """Parse the governed markdown obligation universe deterministically.

    This intentionally mirrors the independent gate's public ID grammar.  A
    primary bullet and every cross-cited/ranged V/E/G/O id are obligations;
    omitting a citation from the generated audit is therefore impossible.
    """
    items: dict[str, dict[str, Any]] = {}

    def add(identifier: str, path: Path, block: str, primary: bool) -> None:
        row = items.setdefault(identifier, {
            "id": identifier, "source_registers": [], "primary": False,
            "source_text": [],
        })
        source = path.as_posix()
        if source not in row["source_registers"]:
            row["source_registers"].append(source)
        if block not in row["source_text"]:
            row["source_text"].append(block)
        row["primary"] = row["primary"] or primary

    for path in sorted(paths, key=lambda item: item.as_posix()):
        lines = path.read_text(encoding="utf-8-sig").splitlines()
        blocks: list[str] = []
        current: list[str] = []
        for line in lines:
            if line.startswith("- "):
                if current:
                    blocks.append("\n".join(current))
                current = [line]
            elif line.startswith("#"):
                if current:
                    blocks.append("\n".join(current))
                    current = []
            elif current:
                current.append(line)
        if current:
            blocks.append("\n".join(current))
        for block in blocks:
            match = REGISTER_BULLET_RE.match(block)
            primary_id = match.group(1) if match else None
            if primary_id:
                add(primary_id, path, block, True)
            cited = set(REGISTER_ID_RE.findall(block))
            for prefix, first, last in REGISTER_RANGE_RE.findall(block):
                lo, hi = int(first), int(last)
                if 0 < lo <= hi <= 40:
                    cited.update(f"{prefix}{number}" for number in range(lo, hi + 1))
            for identifier in sorted(cited):
                if identifier != primary_id:
                    add(identifier, path, block, False)
    return dict(sorted(items.items()))


def build_markdown_register(paths: list[Path], release: str, receipt: str,
                            dispositions: dict[str, dict[str, Any]] | None = None) -> dict:
    """Build the release register from markdown plus explicit dispositions.

    Missing dispositions fail closed as blocked-with-receipt records.  They
    remain visible per item and cannot accidentally be mistaken for changes.
    """
    dispositions = dispositions or {}
    items = markdown_register_items(paths)
    obligations = []
    for identifier, source in items.items():
        disposition = dict(dispositions.get(identifier, {}))
        outcome = disposition.pop("outcome", "blocked-with-receipt")
        resources = disposition.pop("resources", ["__library__"])
        row = {
            "id": identifier,
            "outcome": outcome,
            "resources": resources,
            "source_registers": source["source_registers"],
            "primary": source["primary"],
            "assertions": disposition.pop("assertions", []),
        }
        if outcome == "blocked-with-receipt":
            row["receipt"] = disposition.pop("receipt", receipt)
        row.update(disposition)
        obligations.append(row)
    return {
        "schema": "org.etch.library-release-obligations",
        "version": "1.1.0",
        "release": release,
        "source_register": [path.as_posix() for path in sorted(paths)],
        "policy": {
            "allowed_outcomes": ["changed", "blocked-with-receipt"],
            "closure_by_deletion": False,
            "closure_by_classification": False,
        },
        "obligations": obligations,
    }


def _bbox(primitives: list[dict]) -> tuple[Decimal, Decimal, Decimal, Decimal] | None:
    points: list[tuple[Decimal, Decimal]] = []
    for item in primitives:
        if item.get("kind") != "track":
            continue
        points.extend(((_mm(item["x1_internal"]), _mm(item["y1_internal"])),
                       (_mm(item["x2_internal"]), _mm(item["y2_internal"]))))
    if not points:
        return None
    return (min(x for x, _ in points), min(y for _, y in points),
            max(x for x, _ in points), max(y for _, y in points))


def _approved_symbols(source_root: Path) -> dict[str, dict[str, str]]:
    result: dict[str, dict[str, str]] = {}
    for filename in ("symbols.csv", "passive-components.csv", "exact-components.csv"):
        with (source_root / "components" / filename).open(encoding="utf-8-sig", newline="") as handle:
            for row in csv.DictReader(handle):
                if row.get("status", "").strip().upper() == "APPROVED":
                    result[row["symbol_name"].strip()] = row
    return result


def _assert_one(kind: str, assertion: dict, resource_name: str, pcblib: dict,
                schlib: dict, footprint_quality: dict, pose_report: dict,
                source_root: Path) -> tuple[bool, dict]:
    footprint = _resource(pcblib, resource_name)
    symbol = _resource(schlib, resource_name)
    tolerance = assertion.get("tolerance_mm", 0)
    if kind == "resource_present":
        found = footprint is not None or symbol is not None
        return found, {"footprint": footprint is not None, "symbol": symbol is not None}
    if kind == "footprint_quality_minimum_silk_clearance":
        row = footprint_quality.get("results", {}).get(resource_name, {})
        actual = row.get("minimum_silk_clearance_mm")
        passed = actual is not None and Decimal(str(actual)) >= Decimal(str(assertion["minimum_mm"]))
        return passed, {"actual_mm": actual, "minimum_mm": assertion["minimum_mm"]}
    if kind == "filled_circle":
        matches = [] if footprint is None else [item for item in footprint["spec"].get("primitives", [])
            if item.get("kind") == "arc" and item.get("layer") == assertion["layer"]
            and str(item.get("start_deg")) in {"0", "0.0"}
            and str(item.get("end_deg")) in {"360", "360.0"}]
        expected_x, expected_y = assertion["center_mm"]
        for item in matches:
            radius = _mm(item["radius_internal"])
            width = _mm(item["width_internal"])
            diameter = 2 * (radius + width / 2)
            if (_near(_mm(item["center_x_internal"]), expected_x, tolerance)
                    and _near(_mm(item["center_y_internal"]), expected_y, tolerance)
                    and _near(diameter, assertion["diameter_mm"], tolerance)):
                return True, {"matched_unique_id": item.get("unique_id"), "diameter_mm": str(diameter)}
        return False, {"candidate_count": len(matches)}
    if kind in {"closed_track_outline", "track_outline_bbox"}:
        primitives = [] if footprint is None else [item for item in footprint["spec"].get("primitives", [])
            if item.get("kind") == "track" and item.get("layer") == assertion["layer"]]
        if kind == "closed_track_outline":
            primitives = [item for item in primitives
                          if _near(_mm(item.get("width_internal", 0)), assertion["width_mm"], tolerance)]
        actual = _bbox(primitives)
        expected = tuple(Decimal(str(x)) for x in assertion["bbox_mm"])
        passed = actual is not None and all(_near(a, e, tolerance) for a, e in zip(actual, expected))
        return passed, {"actual_bbox_mm": None if actual is None else [str(x) for x in actual],
                        "expected_bbox_mm": assertion["bbox_mm"]}
    if kind == "symbol_pin_name":
        pins = [] if symbol is None else [item for item in symbol["spec"].get("primitives", [])
            if item.get("kind") == "pin" and str(item.get("designator")) == str(assertion["designator"])]
        actual = sorted({str(item.get("name", "")) for item in pins})
        return actual == [assertion["name"]], {"actual_names": actual, "expected_name": assertion["name"]}
    if kind == "explicit_paste":
        primitives = [] if footprint is None else footprint["spec"].get("primitives", [])
        pads = [item for item in primitives if item.get("kind") == "pad"
                and str(item.get("designator")) == str(assertion["pad"])]
        apertures = [item for item in primitives if item.get("layer") == "TopPaste"]
        sizes = sorted((abs(_mm(item.get("width_internal", 0))),
                        abs(_mm(item.get("length_internal", 0)))) for item in apertures)
        expected = sorted(Decimal(str(x)) for x in assertion["aperture_size_mm"])
        size_ok = len(sizes) == assertion["aperture_count"] and all(
            _near(a, b, tolerance) for a, b in zip(sorted(sizes[0]), expected))
        pad_ok = len(pads) == 1 and pads[0].get("paste_mask_enabled") is assertion["pad_paste_enabled"]
        return pad_ok and size_ok, {"pad_count": len(pads), "aperture_sizes_mm": [[str(x), str(y)] for x, y in sizes]}
    if kind == "pose_policy_checked":
        raw_results = pose_report.get("results", {})
        rows = raw_results if isinstance(raw_results, dict) else {
            item.get("footprint"): item for item in raw_results}
        row = rows.get(resource_name)
        forbidden = set(assertion.get("forbid_classifications", []))
        actual = None if row is None else row.get("center_delta_mm")
        if isinstance(actual, dict):
            magnitude = max(abs(Decimal(str(actual.get("x", 0)))), abs(Decimal(str(actual.get("y", 0)))))
        elif isinstance(actual, list):
            magnitude = max(abs(Decimal(str(x))) for x in actual)
        else:
            magnitude = Decimal("Infinity")
        classification = None if row is None else row.get("classification", row.get("status"))
        matching_findings = [item for item in pose_report.get("findings", [])
                             if item.get("footprint") == resource_name]
        passed = (row is not None and classification not in forbidden
                  and magnitude <= Decimal(str(assertion["maximum_center_delta_mm"]))
                  and not matching_findings)
        return passed, {"classification": classification,
                        "center_delta_mm": actual, "finding_count": len(matching_findings)}
    if kind == "governed_silk_exceptions":
        policy = json.loads((source_root / "footprints" / "manufacturing-policy.json").read_text(encoding="utf-8-sig"))
        entries = policy.get("silkscreen", {}).get("per_resource_clearance_exceptions", {})
        required = {"minimum_clearance_mm", "reason", "citation", "operator_ruling", "approved_by", "approved_date"}
        invalid = {name: sorted(required - set(value)) for name, value in entries.items()
                   if not isinstance(value, dict) or required - set(value)}
        return not invalid, {"exception_count": len(entries), "invalid": invalid}
    if kind == "approved_symbol_registry_row":
        row = _approved_symbols(source_root).get(resource_name)
        governed = row is not None and any(row.get(field, "").strip()
            for field in ("source", "datasheet", "manual_symbol", "notes"))
        return governed, {"row_found": row is not None, "status": None if row is None else row.get("status")}
    return False, {"reason": f"unsupported assertion kind {kind}"}


def validate(register: dict, pcblib: dict, schlib: dict, footprint_quality: dict,
             pose_report: dict, source_root: Path) -> dict:
    allowed = set(register.get("policy", {}).get("allowed_outcomes", []))
    findings: list[dict] = []
    outcomes: list[dict] = []
    seen: set[str] = set()
    policy = register.get("policy", {})
    for obligation in register.get("obligations", []):
        identifier = str(obligation.get("id", "")).strip()
        outcome = obligation.get("outcome")
        item_findings: list[dict] = []
        if not identifier or identifier in seen:
            item_findings.append({"reason": "missing or duplicate obligation id"})
        seen.add(identifier)
        if outcome not in allowed:
            item_findings.append({"reason": "outcome is not allowed", "outcome": outcome})
        resources = obligation.get("resources")
        if not isinstance(resources, list) or not resources:
            item_findings.append({"reason": "obligation has no explicit resources"})
            resources = []
        if outcome == "changed" and not policy.get("closure_by_deletion", True):
            shipped = {item.get("name") for item in pcblib.get("resources", [])}
            shipped.update(item.get("name") for item in schlib.get("resources", []))
            deleted = sorted(name for name in resources
                             if name != "__library__" and name not in shipped)
            if deleted:
                item_findings.append({"reason": "closure by deletion is forbidden",
                                      "missing_resources": deleted})
        if outcome == "blocked-with-receipt":
            receipt_path = obligation.get("receipt")
            if not receipt_path or not (source_root.parent.parent / receipt_path).is_file():
                item_findings.append({"reason": "blocked obligation lacks a resolving receipt", "receipt": receipt_path})
        assertions_out = []
        for assertion in obligation.get("assertions", []):
            for resource_name in resources:
                if resource_name == "__library__" or assertion["kind"] in {"governed_silk_exceptions"}:
                    targets = [resource_name]
                else:
                    targets = [resource_name]
                for target in targets:
                    passed, evidence = _assert_one(assertion["kind"], assertion, target,
                                                   pcblib, schlib, footprint_quality,
                                                   pose_report, source_root)
                    record = {"resource": target, "kind": assertion["kind"],
                              "status": "passed" if passed else "failed", "evidence": evidence}
                    assertions_out.append(record)
                    if not passed:
                        item_findings.append(record)
                    if (outcome == "changed"
                            and not policy.get("closure_by_classification", True)
                            and assertion["kind"] == "pose_policy_checked"
                            and evidence.get("classification") in set(
                                assertion.get("forbid_classifications", []))):
                        item_findings.append({"reason": "closure by classification is forbidden",
                                              "resource": target,
                                              "classification": evidence.get("classification")})
        if outcome == "changed" and not obligation.get("assertions"):
            item_findings.append({"reason": "changed outcome has no machine assertion"})
        record = {"id": identifier, "outcome": outcome,
                  "status": "passed" if not item_findings else "failed",
                  "resources": resources, "assertions": assertions_out,
                  "findings": item_findings}
        outcomes.append(record)
        findings.extend({"obligation": identifier, **item} for item in item_findings)
    if not register.get("obligations"):
        findings.append({"obligation": None, "reason": "obligation register is empty"})
    report = {
        "schema": "org.etch.goal-completion-audit", "version": "1.0.0",
        "release": register.get("release"), "source_register": register.get("source_register"),
        "register_hash": content_hash(_portable_numbers(register)), "pcblib_hash": _artifact_hash(pcblib),
        "schlib_hash": _artifact_hash(schlib), "footprint_quality_hash": _artifact_hash(footprint_quality),
        "pose_report_hash": _artifact_hash(pose_report),
        "status": "passed" if not findings else "failed",
        "obligation_count": len(outcomes), "outcomes": outcomes, "findings": findings,
    }
    report = _portable_numbers(report)
    report["content_hash"] = content_hash(report)
    return report

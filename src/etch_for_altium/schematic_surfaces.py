from __future__ import annotations

"""Host-side schematic LLM surfaces: digest, queries. Pictures are native captures."""

import hashlib
import re
import json
from collections import defaultdict
from pathlib import Path
from typing import Any

from .ir_namespace import matches
from .library_state import content_hash
from .schematic_state import (
    BUNDLE_SCHEMA,
    CHECK_SCHEMA,
    CONTRACT_SCHEMA,
    INDEX_SCHEMA,
    identity_key,
    load,
    new_since,
    verify_document,
    verify_report,
)


DIGEST_SCHEMA = "org.etch.schematic-digest"
QUERY_SCHEMA = "org.etch.schematic-query"
SVG_SCHEMA = "org.etch.schematic-svg"
VERSION = "1.0.0"
DIGEST_VERSION = "2.0.0"
DEFAULT_DIGEST_BUDGET = 65536
ATTENTION_PREVIEW_LIMIT = 8
COORD_PER_MIL = 10_000
SPILL_HINTS = {
    "designators": "query pins-of / net-of by designator; list is in designators.json",
    "net_names": "query net-of by compiled net name; list is in net_names.json",
    "port_names": "query inter-sheet; list is in port_names.json",
    "harness_names": "query inter-sheet; list is in harness_names.json",
    "loss_blockers": "see loss_blockers.json",
}


_HEX64 = re.compile(r"[0-9A-Fa-f]{64}")


def bind_native_captures(index: dict[str, Any], capture_dir: str | Path | None = None, *,
                         transcode: bool = True) -> dict[str, Any]:
    """Prefer native or EMF-transcoded SVG; PNG only when no vector file exists.

    Off-VM. Does not invent pixels. Restamp the index when a served capture hash
    changes so digests bind to the file a reviewer actually opens. ``native_sha256`` names the capture file, so it
    must be a bare 64-digit hex hash (no separators, no ``..``). ``transcode=False`` writes nothing (read-only MCP).
    """
    named = capture_dir or index.get("capture_directory")
    if not named:                                   # Path("") is the current folder: no capture folder, nothing bound
        return index
    directory = Path(named)
    if not directory.is_dir():
        return index
    changed = False
    for sheet in index.get("sheets") or []:
        source = str(sheet.get("native_sha256") or "")
        if not source:
            continue
        if not _HEX64.fullmatch(source):
            raise ValueError("index sheet native_sha256 must be a 64-digit hex sha256 (it names the capture file)")
        emf = directory / f"{source}.emf"
        svg = directory / f"{source}.svg"
        png = directory / f"{source}.png"
        if transcode and emf.is_file() and not svg.is_file():
            try:
                _transcode_emf(emf, svg)
            except RuntimeError:
                pass
        served = svg if svg.is_file() else png if png.is_file() else None
        if served is None:
            continue
        digest = "sha256:" + hashlib.sha256(served.read_bytes()).hexdigest()
        fmt = "svg" if served.suffix.lower() == ".svg" else "png"
        if sheet.get("capture_hash") != digest or sheet.get("capture_format") != fmt:
            sheet["capture_hash"] = digest
            sheet["capture_path"] = str(served)
            sheet["capture_format"] = fmt
            changed = True
    if changed:
        index.pop("content_hash", None)
        index["content_hash"] = content_hash(index)
    return index


def _transcode_emf(emf_path: Path, svg_path: Path) -> None:
    import os
    import shutil
    import subprocess
    executable = os.environ.get("ALTIUM_EMF2SVG") or shutil.which("emf2svg-conv")
    if not executable:
        raise RuntimeError("native EMF capture requires emf2svg-conv; set ALTIUM_EMF2SVG")
    process = subprocess.run(
        [executable, "-i", str(emf_path), "-o", str(svg_path)],
        capture_output=True, text=True, timeout=30, check=False,
    )
    if process.returncode != 0 or not svg_path.is_file():
        raise RuntimeError(f"EMF-to-SVG conversion failed for {emf_path}: {process.stderr.strip()}")


def _capture_hashes(index: dict[str, Any]) -> dict[str, str]:
    return {
        sheet["name"]: sheet["capture_hash"]
        for sheet in index.get("sheets") or []
        if sheet.get("name") and sheet.get("capture_hash")
    }


def digest(
    index: dict[str, Any],
    bundles: list[dict[str, Any]],
    report: dict[str, Any],
    contract: dict[str, Any] | None = None,
    captures: dict[str, str] | None = None,
    *,
    budget_bytes: int = DEFAULT_DIGEST_BUDGET,
    policy: dict[str, Any] | None = None,
    artifact_dir: str | Path | None = None,
) -> dict[str, Any]:
    if policy and policy.get("digest_budget_bytes") is not None:
        budget_bytes = int(policy["digest_budget_bytes"])
    if budget_bytes <= 0:
        raise ValueError("digest budget must be positive")
    verify_document(index)
    verify_report(report, index, contract)
    for bundle in bundles:
        verify_document(bundle)
    designators = _designators(bundles)
    nets = _net_names(contract)
    ports = sorted(_ports(bundles))
    harnesses = sorted(_harnesses(bundles))
    loss = _loss(bundles)
    capture_hashes = dict(sorted((captures or _capture_hashes(index)).items()))
    artifacts = {
        "designators": designators,
        "net_names": nets,
        "port_names": ports,
        "harness_names": harnesses,
        "loss_blockers": loss,
    }
    spilled = []
    target = Path(artifact_dir) if artifact_dir else None
    if target:
        target.mkdir(parents=True, exist_ok=True)
    for name, value in artifacts.items():
        filename = f"{name}.json"
        if target:
            dump(target / filename, {
                "schema": f"{DIGEST_SCHEMA}-{name}",
                "version": DIGEST_VERSION,
                "index_hash": index["content_hash"],
                name: value,
            })
        spilled.append({
            "name": name,
            "count": len(value),
            "artifact": filename,
            "query": SPILL_HINTS[name],
        })
    document = {
        "schema": DIGEST_SCHEMA,
        "version": DIGEST_VERSION,
        "index_hash": index["content_hash"],
        "report_hash": report["content_hash"],
        "compiled_contract_hash": report.get("compiled_contract_hash"),
        "sheet_count": len(index["sheets"]),
        "sheets": [
            {"name": sheet["name"], "bundle_hash": sheet["bundle_hash"], "resource_count": sheet.get("resource_count"),
             "complete": sheet.get("complete"), "capture_hash": capture_hashes.get(sheet["name"]),
             "capture_format": sheet.get("capture_format")}
            for sheet in index["sheets"]
        ],
        "counts": {
            "designators": len(designators),
            "nets": len(nets),
            "ports": len(ports),
            "harnesses": len(harnesses),
            "loss_blockers": len(loss),
        },
        "erc": {
            "native_message_count": report["native_message_count"],
            "addressed": report["addressed"],
            "unresolved": report["unresolved"],
            "ambiguous": report.get("ambiguous", 0),
            "requires_attention": report.get("requires_attention", False),
        },
        "requires_attention_preview": _attention_preview(report),
        "spilled": spilled,
        "capture_hashes": capture_hashes,
        "authority": "tier-1 host digest; pictures are native painter captures; big lists are declared spilled artifacts, never silently dropped",
    }
    payload = _canonical_bytes(document)
    if len(payload) > budget_bytes:
        raise DigestBudgetError(budget_bytes, len(payload), [row["name"] for row in spilled] + ["tier-1"])
    document["content_hash"] = content_hash(document)
    return document


def query(kind: str, *, index: dict[str, Any], bundles: list[dict[str, Any]],
          report: dict[str, Any], contract: dict[str, Any] | None = None,
          name: str | None = None, previous: dict[str, Any] | None = None,
          mirror_join: str | None = None) -> dict[str, Any]:
    verify_document(index)
    verify_report(report, index, contract)
    for bundle in bundles:
        verify_document(bundle)
    if kind == "net-of":
        answer = _query_net_of(name, bundles, contract)
    elif kind == "pins-of":
        answer = _query_pins_of(name, bundles, contract, join=mirror_join)
    elif kind == "inter-sheet":
        answer = _query_inter_sheet(bundles, contract)
    elif kind == "new-since":
        if previous is None:
            raise ValueError("new-since requires a previous check report")
        added = new_since(report, previous)
        answer = {"count": len(added), "rows": added, "identity_keys": [identity_key(row) for row in added]}
    else:
        raise ValueError(f"unsupported query kind: {kind}")
    result = {
        "schema": QUERY_SCHEMA,
        "version": VERSION,
        "kind": kind,
        "name": name,
        "index_hash": index["content_hash"],
        "report_hash": report["content_hash"],
        "answer": answer,
        "altium_required": False,
        "authority": "host query over pulled IR plus compiled contract; no live UI",
    }
    result["content_hash"] = content_hash(result)
    return result


def render_debug_skeleton(bundle: dict[str, Any]) -> str:
    """Non-shipping debug skeleton. Never a digest or review-folder picture."""
    if not matches(bundle.get("schema"), BUNDLE_SCHEMA):
        raise ValueError("render_debug_skeleton requires org.etch.schematic-bundle")
    verify_document(bundle)
    resources = sorted(bundle["resources"], key=lambda item: item["address"])
    points: list[tuple[float, float]] = []
    elements: list[str] = []
    for resource in resources:
        spec = resource.get("spec") or {}
        kind = resource.get("kind") or spec.get("kind") or "other"
        elements.extend(_svg_elements(kind, resource["address"], spec, points))
    if points:
        xs = [x for x, _ in points]
        ys = [y for _, y in points]
        min_x, max_x = min(xs) - 10, max(xs) + 10
        min_y, max_y = min(ys) - 10, max(ys) + 10
    else:
        min_x, min_y, max_x, max_y = 0.0, 0.0, 100.0, 100.0
    width = _fmt(max_x - min_x)
    height = _fmt(max_y - min_y)
    body = [
        f'<svg xmlns="http://www.w3.org/2000/svg" viewBox="{_fmt(min_x)} {_fmt(min_y)} {width} {height}" '
        f'width="{width}" height="{height}" data-sheet="{_escape(bundle["sheet_name"])}" data-schema="{SVG_SCHEMA}">',
        f'<g data-bundle-hash="{_escape(bundle["content_hash"])}">',
        *elements,
        "</g>",
        "</svg>",
        "",
    ]
    return "\n".join(body)


class DigestBudgetError(ValueError):
    def __init__(self, budget: int, actual: int, spilled: list[str]):
        self.budget = budget
        self.actual = actual
        self.spilled = spilled
        super().__init__(
            f"digest exceeds budget ({actual} > {budget} bytes); spilled queryable artifacts: {', '.join(spilled)}"
        )


def load_project(index_path: str | Path, report_path: str | Path | None = None,
                 contract_path: str | Path | None = None) -> tuple[dict[str, Any], list[dict[str, Any]], dict[str, Any] | None, dict[str, Any] | None]:
    index = load(index_path)
    verify_document(index)
    bundles = [load(sheet["bundle_path"]) for sheet in index["sheets"]]
    report = load(report_path) if report_path else None
    contract = load(contract_path) if contract_path else None
    return index, bundles, report, contract


def _designators(bundles: list[dict[str, Any]]) -> list[dict[str, str]]:
    rows = []
    for bundle in bundles:
        for resource in bundle["resources"]:
            if resource.get("kind") != "component":
                continue
            spec = resource.get("spec") or {}
            designator = spec.get("designator") or resource.get("name")
            rows.append({
                "designator": str(designator),
                "address": resource["address"],
                "sheet": bundle["sheet_name"],
                "bundle_hash": bundle["content_hash"],
                "unique_id": spec.get("unique_id"),
            })
    rows.sort(key=lambda item: (item["designator"], item["sheet"], item["address"]))
    return rows


def _net_names(contract: dict[str, Any] | None) -> list[str]:
    if contract is None:
        return []
    verify_document(contract)
    connectivity = contract.get("connectivity") or {}
    names = []
    for net in connectivity.get("nets") or []:
        name = net.get("full_name") or net.get("name")
        if name:
            names.append(str(name))
    return sorted(set(names))


def _ports(bundles: list[dict[str, Any]]) -> set[str]:
    names: set[str] = set()
    for bundle in bundles:
        for resource in bundle["resources"]:
            if resource.get("kind") != "port":
                continue
            spec = resource.get("spec") or {}
            name = spec.get("name")
            if name:
                names.add(str(name))
    return names


def _harnesses(bundles: list[dict[str, Any]]) -> set[str]:
    names: set[str] = set()
    for bundle in bundles:
        for resource in bundle["resources"]:
            if resource.get("kind") not in {"harness-connector", "signal-harness"}:
                continue
            spec = resource.get("spec") or {}
            name = spec.get("name") or spec.get("harness_type")
            if name:
                names.add(str(name))
    return names


def _loss(bundles: list[dict[str, Any]]) -> list[dict[str, Any]]:
    rows = []
    for bundle in bundles:
        for blocker in (bundle.get("loss_report") or {}).get("blockers") or []:
            rows.append({"sheet": bundle["sheet_name"], **blocker})
    rows.sort(key=lambda item: (item.get("sheet", ""), item.get("id", ""), item.get("code", "")))
    return rows


def _query_net_of(name: str | None, bundles: list[dict[str, Any]], contract: dict[str, Any] | None) -> dict[str, Any]:
    if not name:
        raise ValueError("net-of requires --name")
    if contract is None:
        raise ValueError("net-of requires a compiled contract")
    designator_hits = [row for row in _designators(bundles) if row["designator"] == name]
    if len(designator_hits) > 1:
        raise ValueError(f"ambiguous designator: {name} occurs on {len(designator_hits)} components")
    nets = (contract.get("connectivity") or {}).get("nets") or []
    if designator_hits:
        matched = []
        for net in nets:
            pins = [pin for pin in net.get("pins") or [] if _designator_matches(pin, name)]
            if pins:
                matched.append({"net": net.get("full_name") or net.get("name"), "pins": pins})
        return {"designator": name, "nets": matched, "component": designator_hits[0]}
    named = [net for net in nets if (net.get("full_name") or net.get("name")) == name]
    if len(named) > 1:
        flattened = [net for net in named if not net.get("local")]
        candidates = flattened or named

        def _weight(net: dict[str, Any]) -> int:
            return int(net.get("port_count") or 0) + int(net.get("sheet_entry_count") or 0) + int(net.get("pin_count") or 0)

        def _pin_key(net: dict[str, Any]) -> tuple[str, ...]:
            keys = []
            for pin in net.get("pins") or []:
                keys.append(str(pin.get("unique_id") or pin.get("designator") or pin.get("name") or pin.get("pin") or ""))
            return tuple(sorted(keys))

        richest = max(_weight(net) for net in candidates)
        winners = [net for net in candidates if _weight(net) == richest]
        if len(winners) == 1 or len({_pin_key(net) for net in winners}) == 1:
            named = [winners[0]]
        else:
            raise ValueError(f"ambiguous net name: {name}")
    if not named:
        raise ValueError(f"net or designator not found: {name}")
    return {"net": named[0].get("full_name") or named[0].get("name"), "pins": named[0].get("pins") or []}


def _query_pins_of(name: str | None, bundles: list[dict[str, Any]], contract: dict[str, Any] | None,
                   join: str | None = None) -> dict[str, Any]:
    if not name:
        raise ValueError("pins-of requires --designator/--name")
    hits = [row for row in _designators(bundles) if row["designator"] == name]
    if len(hits) > 1:
        raise ValueError(f"ambiguous designator: {name}")
    if not hits:
        raise ValueError(f"designator not found: {name}")
    compiled_pins = []
    if contract is not None:
        for net in (contract.get("connectivity") or {}).get("nets") or []:
            for pin in net.get("pins") or []:
                if _designator_matches(pin, name):
                    compiled_pins.append({"net": net.get("full_name") or net.get("name"), **pin})
    owner = hits[0].get("unique_id") or _component_unique_id(bundles, hits[0])
    sheet_pins = []
    for bundle in bundles:
        if bundle["sheet_name"] != hits[0]["sheet"]:
            continue
        for resource in bundle["resources"]:
            if resource.get("kind") != "pin":
                continue
            spec = resource.get("spec") or {}
            sheet_pins.append({"address": resource["address"], "designator": spec.get("designator"),
                               "name": spec.get("name"), "owner_unique_id": spec.get("owner_unique_id"),
                               "spec": spec})
    owned = [pin for pin in sheet_pins if owner and _owner_matches(pin.get("owner_unique_id"), owner)]
    if join != "unique-name" and owned:
        mirror_pins = [{"address": pin["address"], "designator": pin["designator"], "name": pin["name"],
                        "owner_unique_id": pin["owner_unique_id"]} for pin in owned]
        return {
            "designator": name,
            "component": hits[0],
            "mirror_pins": mirror_pins,
            "compiled_pins": compiled_pins,
            "mirror_join": "owner UniqueID",
            "unresolved_mirror_pins": [],
        }
    wanted = {(str(pin.get("pin")), str(pin.get("pin_name"))) for pin in compiled_pins}
    candidates: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    for pin in sheet_pins:
        key = (str(pin.get("designator")), str(pin.get("name")))
        if wanted and key not in wanted:
            continue
        if not wanted:
            continue
        candidates[key].append({k: pin[k] for k in ("address", "designator", "name")})
    mirror_pins = []
    unresolved_mirror = []
    for key in sorted(wanted):
        rows = candidates.get(key) or []
        if len(rows) == 1:
            mirror_pins.append(rows[0])
        else:
            unresolved_mirror.append({"pin": key[0], "name": key[1], "matches": len(rows)})
    return {
        "designator": name,
        "component": hits[0],
        "mirror_pins": mirror_pins,
        "compiled_pins": compiled_pins,
        "mirror_join": "compiled pin number+name uniqueness; owner UniqueID absent",
        "unresolved_mirror_pins": unresolved_mirror,
    }


def _query_inter_sheet(bundles: list[dict[str, Any]], contract: dict[str, Any] | None) -> dict[str, Any]:
    ports: dict[str, list[dict[str, str]]] = defaultdict(list)
    harnesses: dict[str, list[dict[str, str]]] = defaultdict(list)
    for bundle in bundles:
        for resource in bundle["resources"]:
            spec = resource.get("spec") or {}
            if resource.get("kind") == "port" and spec.get("name"):
                ports[str(spec["name"])].append({"sheet": bundle["sheet_name"], "address": resource["address"]})
            if resource.get("kind") == "sheet-entry" and spec.get("name"):
                ports[str(spec["name"])].append({"sheet": bundle["sheet_name"], "address": resource["address"], "kind": "sheet-entry"})
            if resource.get("kind") == "sheet-symbol":
                for entry in spec.get("entries") or []:
                    if entry.get("name"):
                        ports[str(entry["name"])].append({
                            "sheet": bundle["sheet_name"],
                            "address": resource["address"],
                            "kind": "sheet-entry",
                            "entry": entry.get("name"),
                        })
            if resource.get("kind") in {"harness-connector", "signal-harness"}:
                label = spec.get("name") or spec.get("harness_type")
                if label:
                    harnesses[str(label)].append({"sheet": bundle["sheet_name"], "address": resource["address"], "kind": resource["kind"]})
    inter_ports = {name: rows for name, rows in ports.items() if len({row["sheet"] for row in rows}) > 1}
    inter_harness = {name: rows for name, rows in harnesses.items() if len({row["sheet"] for row in rows}) > 1}
    compiled_sheet_entries = []
    if contract is not None:
        for net in (contract.get("connectivity") or {}).get("nets") or []:
            if int(net.get("sheet_entry_count") or 0) > 0 or int(net.get("port_count") or 0) > 0:
                compiled_sheet_entries.append({
                    "net": net.get("full_name") or net.get("name"),
                    "port_count": net.get("port_count"),
                    "sheet_entry_count": net.get("sheet_entry_count"),
                    "harness_type": net.get("harness_type"),
                })
    empty = not inter_ports and not inter_harness and not compiled_sheet_entries
    return {
        "ports": dict(sorted(inter_ports.items())),
        "harnesses": dict(sorted(inter_harness.items())),
        "compiled_sheet_entries": compiled_sheet_entries,
        "empty": empty,
        "empty_reason": (
            "compiled contract has no ports, sheet entries, or cross-sheet harnesses"
            if empty else None
        ),
    }


def _attention_preview(report: dict[str, Any]) -> list[dict[str, Any]]:
    rows = []
    for row in report.get("rows") or []:
        if not row.get("requires_attention"):
            continue
        identity = row.get("identity") or {}
        rows.append({
            "status": row.get("status"),
            "severity": row.get("severity"),
            "text": row.get("text"),
            "ir_address": identity.get("ir_address"),
            "native_unique_id": identity.get("native_unique_id"),
        })
        if len(rows) >= ATTENTION_PREVIEW_LIMIT:
            break
    return rows


def _component_unique_id(bundles: list[dict[str, Any]], hit: dict[str, Any]) -> str | None:
    for bundle in bundles:
        if bundle["sheet_name"] != hit["sheet"]:
            continue
        for resource in bundle["resources"]:
            if resource.get("address") == hit["address"]:
                return (resource.get("spec") or {}).get("unique_id")
    return None


def _owner_matches(owner: Any, unique_id: str) -> bool:
    if not owner or not unique_id:
        return False
    left, right = str(owner).lstrip("\\"), str(unique_id).lstrip("\\")
    return left == right


def _designator_matches(pin: dict[str, Any], name: str) -> bool:
    for field in ("designator", "logical_designator"):
        value = pin.get(field)
        if value == name:
            return True
        if isinstance(value, str) and value.split("-", 1)[0] == name:
            return True
    return False


def _svg_elements(kind: str, address: str, spec: dict[str, Any], points: list[tuple[float, float]]) -> list[str]:
    color = _color(spec.get("color"))
    location = _xy(spec)
    vertices = [_point(item) for item in spec.get("vertices") or []]
    corner = _point(spec.get("corner")) if spec.get("corner") else None
    collected = [item for item in [location, corner, *vertices] if item is not None]
    points.extend(collected)
    attr = f'data-address="{_escape(address)}" data-kind="{_escape(kind)}"'
    if kind in {"wire", "bus", "polyline", "polygon", "blanket", "signal-harness"} and len(vertices) >= 2:
        d = "M " + " L ".join(f"{_fmt(x)} {_fmt(y)}" for x, y in vertices)
        fill = color if kind == "polygon" and spec.get("solid") else "none"
        return [f'<path {attr} d="{d}" fill="{fill}" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if kind in {"line", "bus-entry"} and location and corner:
        return [f'<line {attr} x1="{_fmt(location[0])}" y1="{_fmt(location[1])}" x2="{_fmt(corner[0])}" y2="{_fmt(corner[1])}" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if kind in {"rectangle", "image"} and location and corner:
        x, y = min(location[0], corner[0]), min(location[1], corner[1])
        w, h = abs(corner[0] - location[0]), abs(corner[1] - location[1])
        fill = color if spec.get("solid") else "none"
        return [f'<rect {attr} x="{_fmt(x)}" y="{_fmt(y)}" width="{_fmt(w)}" height="{_fmt(h)}" fill="{fill}" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if kind == "arc" and location:
        radius = _mil(spec.get("radius_internal") or 0)
        return [f'<circle {attr} cx="{_fmt(location[0])}" cy="{_fmt(location[1])}" r="{_fmt(radius)}" fill="none" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if kind == "ellipse" and location:
        rx = _mil(spec.get("radius_internal") or 0)
        ry = _mil(spec.get("secondary_radius_internal") or spec.get("radius_internal") or 0)
        return [f'<ellipse {attr} cx="{_fmt(location[0])}" cy="{_fmt(location[1])}" rx="{_fmt(rx)}" ry="{_fmt(ry)}" fill="none" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if kind == "junction" and location:
        return [f'<circle {attr} cx="{_fmt(location[0])}" cy="{_fmt(location[1])}" r="2" fill="{color}"/>']
    if kind == "pin" and location:
        length = _mil(spec.get("length_internal") or 0)
        orientation = int(spec.get("orientation") or 0)
        dx, dy = {0: (length, 0.0), 1: (0.0, -length), 2: (-length, 0.0), 3: (0.0, length)}.get(orientation, (length, 0.0))
        end = (location[0] + dx, location[1] + dy)
        points.append(end)
        return [f'<line {attr} x1="{_fmt(location[0])}" y1="{_fmt(location[1])}" x2="{_fmt(end[0])}" y2="{_fmt(end[1])}" stroke="{color}" stroke-width="{_width(spec)}"/>']
    if location:
        text = spec.get("text") or spec.get("name") or spec.get("designator") or kind
        return [
            f'<g {attr}>',
            f'<circle cx="{_fmt(location[0])}" cy="{_fmt(location[1])}" r="1.5" fill="{color}"/>',
            f'<text x="{_fmt(location[0] + 2)}" y="{_fmt(location[1] - 2)}" font-size="8" fill="{color}">{_escape(str(text))}</text>',
            "</g>",
        ]
    return []


def _xy(spec: dict[str, Any]) -> tuple[float, float] | None:
    if "x_internal" not in spec or "y_internal" not in spec:
        return None
    return (_mil(spec["x_internal"]), -_mil(spec["y_internal"]))


def _point(value: Any) -> tuple[float, float] | None:
    if not isinstance(value, dict) or "X" not in value or "Y" not in value:
        return None
    return (_mil(value["X"]), -_mil(value["Y"]))


def _mil(value: Any) -> float:
    return float(value) / COORD_PER_MIL


def _fmt(value: float) -> str:
    return f"{value:.3f}"


def _width(spec: dict[str, Any]) -> str:
    raw = spec.get("line_width")
    if raw is None:
        return "0.8"
    return _fmt(max(0.2, float(raw) / 10.0))


def _color(value: Any) -> str:
    if value is None:
        return "#1a1a1a"
    number = int(value)
    red, green, blue = number & 255, (number >> 8) & 255, (number >> 16) & 255
    return f"#{red:02x}{green:02x}{blue:02x}"


def _escape(value: str) -> str:
    return value.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;").replace('"', "&quot;")


def _canonical_bytes(value: Any) -> bytes:
    return json.dumps(value, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")


def _spill_list(document: dict[str, Any], budget: int) -> list[str]:
    spilled = []
    for name in ("designators", "net_names", "port_names", "harness_names", "sheets", "capture_hashes", "loss_blockers"):
        probe = {key: value for key, value in document.items() if key != name}
        if len(_canonical_bytes(probe)) <= budget:
            spilled.append(name)
    if not spilled:
        spilled = ["designators", "net_names", "sheets"]
    return spilled


def dump(path: str | Path, document: dict[str, Any]) -> None:
    Path(path).write_text(json.dumps(document, indent=2, sort_keys=True) + "\n", encoding="utf-8")

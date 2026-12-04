from __future__ import annotations

"""Reproducible AI-review bundles rooted in Altium-native visual and typed evidence."""

from datetime import datetime, timezone
from html import escape
import hashlib
import json
from pathlib import Path, PureWindowsPath
from typing import Iterable

from .artifacts import artifact_record, atomic_json, sha256
from .rendering import inspect_png
from .schema_ids import matches as schema_matches


SCHEMA = "org.etch.altium-visual-review"


def _utcnow() -> str:
    return datetime.now(timezone.utc).isoformat()


def _receipts(value: object) -> Iterable[dict]:
    if isinstance(value, dict):
        if isinstance(value.get("path"), str) and isinstance(value.get("sha256"), str):
            yield value
        for child in value.values():
            yield from _receipts(child)
    elif isinstance(value, list):
        for child in value:
            yield from _receipts(child)


def download_native_bundle(bridge, native_result: dict, root: Path) -> dict:
    """Download every content-addressed native artifact without trusting shared-folder state."""
    root.mkdir(parents=True, exist_ok=True)
    downloaded: list[dict] = []
    seen: set[tuple[str, str]] = set()
    for receipt in _receipts(native_result):
        key = (receipt["path"], receipt["sha256"].lower())
        if key in seen:
            continue
        seen.add(key)
        name = Path(receipt["path"]).name
        destination = root / name
        if destination.exists() and sha256(destination).lower() != key[1]:
            destination = root / f"{destination.stem}-{key[1][:12]}{destination.suffix}"
        downloaded.append({**bridge.download_artifact(key[0], key[1], destination),
                           "native_path": key[0]})
    return {"count": len(downloaded), "artifacts": downloaded}


def run_visual_inspection(bridge, *, native_path: str, native_output_directory: str,
                          native_manifest_path: str, native_semantic_path: str,
                          local_output: Path, **options) -> dict:
    """Run the complete native capture/readback/download/QA workflow."""
    native_result = bridge.visual_inspect(
        native_path, native_output_directory, native_manifest_path,
        native_semantic_path, **options)
    downloaded = download_native_bundle(bridge, native_result, local_output)
    by_native = {item["native_path"]: Path(item["path"])
                 for item in downloaded["artifacts"]}
    try:
        manifest_local = by_native[native_manifest_path]
        semantic_local = by_native[native_semantic_path]
    except KeyError as exc:
        raise RuntimeError(f"native visual result omitted required artifact {exc.args[0]}") from exc
    manifest = json.loads(manifest_local.read_text(encoding="utf-8"))
    semantic = json.loads(semantic_local.read_text(encoding="utf-8"))
    capture_paths = []
    for receipt in _receipts(manifest.get("render")):
        if str(receipt.get("path", "")).lower().endswith(".png"):
            local = by_native.get(receipt["path"])
            if local is None:
                raise RuntimeError(f"native render capture was not downloaded: {receipt['path']}")
            capture_paths.append(local)
    bundle = build_review_bundle(manifest, semantic, capture_paths, local_output,
                                 native_manifest_artifact=manifest_local)
    return {"native": native_result, "downloads": downloaded, "review_bundle": bundle,
            "review_bundle_path": str(local_output / "visual-review-bundle.json"),
            "gallery_path": str(local_output / "index.html")}


def run_visual_change_review(bridge, *, before: dict, mutate, after: dict,
                             output: Path) -> dict:
    """Capture before/after native evidence around one caller-supplied mutation."""
    before_result = run_visual_inspection(bridge, local_output=output / "before", **before)
    mutation_result = mutate()
    after_result = run_visual_inspection(bridge, local_output=output / "after", **after)
    comparison = compare_review_bundles(
        Path(before_result["review_bundle_path"]), Path(after_result["review_bundle_path"]))
    comparison_path = output / "visual-change-comparison.json"
    atomic_json(comparison_path, comparison)
    return {"before": before_result, "mutation": mutation_result, "after": after_result,
            "comparison": comparison, "comparison_path": str(comparison_path),
            "review_required": True}


def diagnostic_focus_targets(report: dict, *, maximum: int = 100) -> list[dict]:
    """Normalize compiler/ERC/DRC records into exact native editor focus requests."""
    if maximum < 1 or maximum > 1000:
        raise ValueError("maximum must be 1..1000")
    records = report.get("diagnostics", report.get("findings", report.get("violations", [])))
    targets: list[dict] = []
    for index, item in enumerate(records):
        if not isinstance(item, dict): continue
        path = item.get("document_path") or item.get("document") or item.get("path")
        ids = item.get("object_ids") or item.get("unique_ids") or []
        if not ids and isinstance(item.get("candidates"), list):
            ids = [candidate.get("unique_id") for candidate in item["candidates"]
                   if isinstance(candidate, dict)]
        if isinstance(item.get("unique_id"), str): ids = [*ids, item["unique_id"]]
        ids = list(dict.fromkeys(value for value in ids if isinstance(value, str) and value))
        if not isinstance(path, str) or not path or not ids: continue
        targets.append({"diagnostic_id": item.get("diagnostic_id", item.get("id", f"diagnostic-{index + 1}")),
                        "document_path": path, "selected_unique_ids": ids,
                        "layers": item.get("layers", []), "message": item.get("message"),
                        "severity": item.get("severity"),
                        "resolution_status": item.get("resolution_status", "resolved"),
                        "authority": "diagnostic native UniqueID to Altium Zoom Selected"})
        if len(targets) >= maximum: break
    return targets


def run_diagnostic_visual_review(bridge, *, report: dict, native_root: str,
                                 local_root: Path, maximum: int = 100) -> dict:
    """Cross-probe diagnostics and emit one hash-bound native review bundle per target."""
    results = []
    for index, target in enumerate(diagnostic_focus_targets(report, maximum=maximum), 1):
        stem = f"diagnostic-{index:04d}"
        native_output = str(PureWindowsPath(native_root) / stem / "captures")
        native_manifest = str(PureWindowsPath(native_root) / stem / "native-manifest.json")
        native_semantic = str(PureWindowsPath(native_root) / stem / "native-semantic.json")
        result = run_visual_inspection(bridge, native_path=target["document_path"],
            native_output_directory=native_output, native_manifest_path=native_manifest,
            native_semantic_path=native_semantic, local_output=local_root / stem,
            selected_unique_ids=target["selected_unique_ids"], views=["2d"],
            layers=target["layers"], target_label=str(target["diagnostic_id"]))
        results.append({"target": target, "result": result})
    manifest = {"schema": SCHEMA + "-diagnostic-cross-probe", "version": "1.0.0",
                "target_count": len(results), "results": results,
                "authority": "native diagnostic identities plus Altium editor captures"}
    local_root.mkdir(parents=True, exist_ok=True)
    atomic_json(local_root / "diagnostic-cross-probe.json", manifest)
    return manifest


def build_agent_review_queue(*, diagnostics: dict, output: Path,
                             visual_reviews: list[dict] | None = None,
                             semantic_diff: dict | None = None,
                             waivers: list[dict] | None = None,
                             design_state_diff: dict | None = None,
                             bom_diff: dict | None = None,
                             eco_description: dict | None = None,
                             multiboard_validation: dict | None = None) -> dict:
    """Build a deterministic queue joining native diagnostics, visuals, diffs and waivers."""
    visual_reviews = visual_reviews or []
    waivers = waivers or []
    waiver_by_id: dict[str, dict] = {}
    for waiver in waivers:
        diagnostic_id = str(waiver.get("diagnostic_id") or "").strip()
        reason = str(waiver.get("reason") or "").strip()
        reviewer = str(waiver.get("reviewer") or "").strip()
        if not diagnostic_id or not reason or not reviewer:
            raise ValueError("each waiver requires diagnostic_id, reason and reviewer")
        if diagnostic_id in waiver_by_id:
            raise ValueError(f"duplicate waiver for diagnostic {diagnostic_id}")
        waiver_by_id[diagnostic_id] = waiver
    visual_by_id = {
        str(item.get("diagnostic_id") or item.get("target", {}).get("diagnostic_id")): item
        for item in visual_reviews
        if item.get("diagnostic_id") or item.get("target", {}).get("diagnostic_id")
    }
    records = diagnostics.get("diagnostics", diagnostics.get("findings", []))
    items: list[dict] = []
    for index, diagnostic in enumerate(records):
        if not isinstance(diagnostic, dict):
            continue
        diagnostic_id = str(diagnostic.get("diagnostic_id") or diagnostic.get("id") or
                            f"diagnostic-{index + 1}")
        visual = visual_by_id.get(diagnostic_id)
        waiver = waiver_by_id.get(diagnostic_id)
        resolution = diagnostic.get("resolution_status", "unresolved")
        state = "waived" if waiver else "ready" if visual and resolution == "resolved" else "needs-evidence"
        items.append({"diagnostic_id": diagnostic_id,
                      "severity": diagnostic.get("severity", "unknown"),
                      "message": diagnostic.get("text", diagnostic.get("message")),
                      "document_path": diagnostic.get("document_path"),
                      "resolution_status": resolution,
                      "native_candidates": diagnostic.get("candidates", []),
                      "visual_review": visual,
                      "waiver": waiver,
                      "state": state})
    unknown_waivers = sorted(set(waiver_by_id) - {item["diagnostic_id"] for item in items})
    if unknown_waivers:
        raise ValueError(f"waivers reference unknown diagnostics: {', '.join(unknown_waivers)}")
    supplemental = {"design_state_diff": design_state_diff, "bom_diff": bom_diff,
                    "eco_description": eco_description,
                    "multiboard_validation": multiboard_validation}
    for family, report in supplemental.items():
        if not report:
            continue
        records = report.get("changes", report.get("differences", report.get("findings", [])))
        for index, record in enumerate(records):
            item_id = str(record.get("collision_id") or record.get("difference_id") or
                          record.get("designator") or f"{family}-{index + 1}")
            items.append({"diagnostic_id": item_id, "family": family,
                          "severity": record.get("severity", "review"),
                          "message": record.get("message", record.get("kind", family)),
                          "record": record, "state": "needs-evidence"})
    payload = {"schema": SCHEMA + "-agent-review-queue", "version": "2.0.0",
               "generated_utc": _utcnow(), "diagnostics_sha256": hashlib.sha256(
                   json.dumps(diagnostics, sort_keys=True, separators=(",", ":")).encode()).hexdigest(),
               "semantic_diff": semantic_diff, **supplemental, "items": items,
               "summary": {"total": len(items),
                           "ready": sum(item["state"] == "ready" for item in items),
                           "waived": sum(item["state"] == "waived" for item in items),
                           "needs_evidence": sum(item["state"] == "needs-evidence" for item in items)},
               "production_passed": bool(items) and all(item["state"] in {"ready", "waived"} for item in items),
               "authority": "Altium-native diagnostics and canvases plus hash-bound semantic diffs and explicit reasoned waivers"}
    output.mkdir(parents=True, exist_ok=True)
    target = output / "agent-review-queue.json"
    atomic_json(target, payload)
    payload["queue_artifact"] = artifact_record(target, root=output)
    return payload


def record_change_review(before_bundle: Path, after_bundle: Path, comparison_path: Path,
                         receipt_path: Path, *, reviewer: str, decision: str,
                         findings: list[dict] | None = None) -> dict:
    """Approve a mutation only when its exact before, after and comparison artifacts agree."""
    comparison = json.loads(comparison_path.read_text(encoding="utf-8"))
    if comparison.get("before_sha256") != sha256(before_bundle) or comparison.get("after_sha256") != sha256(after_bundle):
        raise ValueError("visual comparison is stale")
    ordinary = record_review(after_bundle, receipt_path, reviewer=reviewer,
                             decision=decision, findings=findings)
    receipt = {**ordinary, "schema": SCHEMA + "-change-receipt",
               "before_bundle_sha256": sha256(before_bundle),
               "after_bundle_sha256": sha256(after_bundle),
               "comparison_sha256": sha256(comparison_path)}
    atomic_json(receipt_path, receipt); return receipt


def verify_change_review(before_bundle: Path, after_bundle: Path, comparison_path: Path,
                         receipt_path: Path) -> dict:
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    comparison = json.loads(comparison_path.read_text(encoding="utf-8"))
    valid = (schema_matches(receipt.get("schema"), SCHEMA + "-change-receipt") and
             receipt.get("before_bundle_sha256") == sha256(before_bundle) and
             receipt.get("after_bundle_sha256") == sha256(after_bundle) and
             receipt.get("comparison_sha256") == sha256(comparison_path) and
             comparison.get("before_sha256") == sha256(before_bundle) and
             comparison.get("after_sha256") == sha256(after_bundle) and
             receipt.get("decision") == "pass" and bool(str(receipt.get("reviewer") or "").strip()))
    return {"valid": valid, "production_passed": valid,
            "before_sha256": receipt.get("before_bundle_sha256"),
            "after_sha256": receipt.get("after_bundle_sha256")}


def create_tiles(source: Path, root: Path, *, columns: int = 2, rows: int = 2,
                 overlap: float = .08) -> list[dict]:
    """Create lossless review crops; these remain explicitly derived from a native capture."""
    if columns < 1 or rows < 1 or columns * rows > 64:
        raise ValueError("tile grid must contain between 1 and 64 tiles")
    if not 0 <= overlap < .5:
        raise ValueError("overlap must be in [0, .5)")
    try:
        from PIL import Image
    except ImportError as exc:
        raise RuntimeError("Pillow is required for visual-inspection tiling") from exc
    root.mkdir(parents=True, exist_ok=True)
    result: list[dict] = []
    with Image.open(source) as image:
        width, height = image.size
        cell_w, cell_h = width / columns, height / rows
        for row in range(rows):
            for column in range(columns):
                x0 = max(0, round(column * cell_w - cell_w * overlap))
                y0 = max(0, round(row * cell_h - cell_h * overlap))
                x1 = min(width, round((column + 1) * cell_w + cell_w * overlap))
                y1 = min(height, round((row + 1) * cell_h + cell_h * overlap))
                target = root / f"{source.stem}-r{row + 1}c{column + 1}.png"
                image.crop((x0, y0, x1, y1)).save(target, "PNG")
                result.append({**artifact_record(target, root=root),
                               "derived_from": source.name, "crop_px": [x0, y0, x1, y1],
                               "authority": "derived lossless crop of Altium-native canvas"})
    return result


def _native_semantic_findings(semantic: dict) -> list[dict]:
    findings: list[dict] = []
    warnings = semantic.get("inspection_warnings") or []
    for warning in warnings:
        findings.append({"severity": "error", "code": "native-inspection-incomplete",
                         "details": warning})
    for component in semantic.get("components") or []:
        primitives = component.get("primitives") or []
        if semantic.get("kind") == "PcbLib" and primitives:
            from .footprint_validation import validate_footprint
            pads, tracks, bodies = [], [], []
            for primitive in primitives:
                common = primitive.get("common") or {}
                specific = primitive.get("specific") or primitive
                kind = specific.get("kind")
                if kind == "pad":
                    shape = str(specific.get("top_shape_name") or specific.get("top_shape") or "")
                    pads.append({"designator": specific.get("name"),
                                 "x_coord": specific.get("x_internal"), "y_coord": specific.get("y_internal"),
                                 "x_size_coord": specific.get("top_x_internal"),
                                 "y_size_coord": specific.get("top_y_internal"),
                                 "rotation_deg": specific.get("rotation_deg"),
                                 "hole_coord": specific.get("hole_size_internal"),
                                 "top_shape": shape.removeprefix("e")})
                elif kind == "track":
                    layer = str(common.get("layer_name") or common.get("layer_id"))
                    layer = {"eV6_TopOverlay": "Top Overlay",
                             "eV6_BottomOverlay": "Bottom Overlay"}.get(layer, layer)
                    tracks.append({"x1_coord": specific.get("x1_internal"),
                                   "y1_coord": specific.get("y1_internal"),
                                   "x2_coord": specific.get("x2_internal"),
                                   "y2_coord": specific.get("y2_internal"),
                                   "width_coord": specific.get("width_internal"),
                                   "layer": layer})
                elif kind == "component-body":
                    bodies.append(specific)
            validation = validate_footprint({
                "name": component.get("pattern"), "pads": pads, "tracks": tracks,
                "bodies": bodies, "completeness": {"tracks": True, "bodies": True}},
                {"require_complete": False})
            for finding in validation["findings"]:
                findings.append({**finding, "component": component.get("pattern"),
                                 "source": "native-footprint-validator"})
        pins: list[dict] = []
        identifiers: list[str] = []
        for primitive in primitives:
            common = primitive.get("common") or {}
            specific = primitive.get("specific") or primitive
            identifier = common.get("unique_id") or common.get("identifier")
            if identifier:
                identifiers.append(str(identifier))
            if specific.get("kind") == "pin":
                pins.append(specific)
        duplicates = sorted({value for value in identifiers if identifiers.count(value) > 1})
        if duplicates:
            findings.append({"severity": "error", "code": "duplicate-native-unique-id",
                             "component": component.get("name"), "values": duplicates})
        for pin in pins:
            name = str(pin.get("name") or "")
            designator = str(pin.get("designator") or "")
            if not name:
                findings.append({"severity": "error", "code": "blank-pin-name",
                                 "component": component.get("name"), "pin": designator})
            elif name != name.upper():
                findings.append({"severity": "error", "code": "pin-name-not-uppercase",
                                 "component": component.get("name"), "pin": designator,
                                 "name": name})
            if not designator:
                findings.append({"severity": "error", "code": "blank-pin-designator",
                                 "component": component.get("name"), "name": name})
            length = pin.get("length_mil")
            if length is not None and round(float(length)) not in {100, 200, 300}:
                findings.append({"severity": "error", "code": "unsupported-pin-length",
                                 "component": component.get("name"), "pin": designator,
                                 "length_mil": length})
    return findings


def _image_findings(records: list[dict]) -> list[dict]:
    findings: list[dict] = []
    for record in records:
        qa = record["qa"]
        if qa.get("blank") is True:
            findings.append({"severity": "error", "code": "blank-native-capture",
                             "capture": record["artifact"]["name"]})
        if qa.get("possibly_clipped") is True:
            framed = qa.get("frame_likely") is True
            findings.append({"severity": "warning" if framed else "error",
                             "code": "native-editor-frame-reaches-edge" if framed else "native-capture-clipped",
                             "capture": record["artifact"]["name"],
                             "edge_margin_px": qa.get("edge_margin_px")})
    return findings


def build_review_bundle(native_manifest: dict, semantic: dict, capture_paths: list[Path],
                        output: Path, *, make_tiles: bool = True,
                        tile_columns: int = 2, tile_rows: int = 2,
                        native_manifest_artifact: Path | None = None) -> dict:
    """Combine native evidence, deterministic QA and optional crops into one review contract."""
    output.mkdir(parents=True, exist_ok=True)
    captures: list[dict] = []
    tiles: list[dict] = []
    native_mapping = native_manifest.get("render", {}).get("pixel_mapping")
    for path in capture_paths:
        if path.suffix.lower() != ".png":
            continue
        local = artifact_record(path, root=output if path.is_relative_to(output) else None)
        native_ok = bool(native_mapping) and not (isinstance(native_mapping, dict) and "error" in native_mapping)
        mapping = native_mapping if native_ok else {
            "mode": "target-scoped",
            "native_unique_ids": native_manifest.get("render", {}).get("selected_unique_ids", []),
            "primitive_pixel_bounds": None,
            "reason": "exact mapping is available only for one focused native PcbDoc 2D capture"}
        if not native_ok and isinstance(native_mapping, dict) and "error" in native_mapping:
            mapping = {**mapping, "native_mapping_error": native_mapping}
        captures.append({"artifact": local, "qa": inspect_png(path),
                         "pixel_mapping": mapping})
        if make_tiles:
            tiles.extend(create_tiles(path, output / "tiles", columns=tile_columns,
                                      rows=tile_rows))
    findings = _image_findings(captures) + _native_semantic_findings(semantic)
    errors = [finding for finding in findings if finding["severity"] == "error"]
    manifest_hash = (sha256(native_manifest_artifact) if native_manifest_artifact else
                     hashlib.sha256(json.dumps(native_manifest, sort_keys=True,
                                               separators=(",", ":")).encode()).hexdigest())
    payload = {"schema": SCHEMA, "version": "1.0.0", "generated_utc": _utcnow(),
               "native_manifest": native_manifest,
               "native_manifest_sha256": manifest_hash,
               "native_manifest_hash_mode": "artifact-bytes" if native_manifest_artifact else "canonical-json",
               "source": native_manifest.get("source"), "captures": captures,
               "derived_tiles": tiles, "semantic": semantic,
               "deterministic_findings": findings,
               "quality": {"passed": not errors, "error_count": len(errors),
                           "warning_count": len(findings) - len(errors)},
               "review": {"status": "unreviewed"},
               "authority": {"visual": "Altium-native editor canvas",
                             "semantic": "typed Altium state",
                             "derived": "lossless crops and deterministic checks only"}}
    target = output / "visual-review-bundle.json"
    atomic_json(target, payload)
    payload["bundle_artifact"] = artifact_record(target, root=output)
    _write_gallery(output, payload)
    return payload


def _write_gallery(root: Path, bundle: dict) -> Path:
    cards = []
    for record in bundle["captures"]:
        path = Path(record["artifact"]["path"])
        try: name = path.relative_to(root).as_posix()
        except ValueError: name = path.as_uri()
        cards.append(f'<figure><a href="{escape(name)}"><img src="{escape(name)}"></a>'
                     f'<figcaption>{escape(path.name)}</figcaption></figure>')
    for record in bundle["derived_tiles"]:
        name = Path(record["path"]).relative_to(root).as_posix()
        cards.append(f'<figure class="tile"><a href="{escape(name)}"><img src="{escape(name)}"></a>'
                     f'<figcaption>{escape(record["name"])}</figcaption></figure>')
    findings = escape(json.dumps(bundle["deterministic_findings"], indent=2))
    page = ("<!doctype html><meta charset=utf-8><title>Altium visual review</title>"
            "<style>body{font:14px system-ui;margin:20px;background:#202124;color:#eee}"
            "main{display:grid;grid-template-columns:repeat(auto-fill,minmax(360px,1fr));gap:14px}"
            "figure{margin:0;padding:10px;background:#303134}img{width:100%;height:320px;object-fit:contain;background:white}"
            "pre{white-space:pre-wrap}.tile img{height:240px}</style><h1>Altium native visual review</h1>"
            f"<p>Source: {escape(str(bundle.get('source')))}</p><pre>{findings}</pre><main>{''.join(cards)}</main>")
    target = root / "index.html"
    target.write_text(page, encoding="utf-8")
    return target


def record_review(bundle_path: Path, receipt_path: Path, *, reviewer: str, decision: str,
                  findings: list[dict] | None = None, waivers: list[dict] | None = None) -> dict:
    if decision not in {"pass", "fail", "needs-work"}:
        raise ValueError("decision must be pass, fail or needs-work")
    if not reviewer.strip():
        raise ValueError("reviewer must not be blank")
    waivers = waivers or []
    for waiver in waivers:
        if not waiver.get("finding_code") or not str(waiver.get("reason") or "").strip():
            raise ValueError("each waiver requires finding_code and a non-empty reason")
    bundle = json.loads(bundle_path.read_text(encoding="utf-8"))
    if decision == "pass" and bundle.get("native_manifest_hash_mode") != "artifact-bytes":
        raise ValueError("pass requires an exact native manifest artifact-byte hash")
    receipt = {"schema": SCHEMA + "-receipt", "version": "1.0.0",
               "reviewed_utc": _utcnow(), "reviewer": reviewer, "decision": decision,
               "bundle_sha256": sha256(bundle_path), "source": bundle.get("source"),
               "findings": findings or [], "waivers": waivers}
    atomic_json(receipt_path, receipt)
    return receipt


def verify_review_receipt(bundle_path: Path, receipt_path: Path) -> dict:
    receipt = json.loads(receipt_path.read_text(encoding="utf-8"))
    bundle = json.loads(bundle_path.read_text(encoding="utf-8"))
    waivers_valid = all(item.get("finding_code") and str(item.get("reason") or "").strip()
                        for item in receipt.get("waivers", []))
    valid = (schema_matches(receipt.get("schema"), SCHEMA + "-receipt") and
             receipt.get("bundle_sha256") == sha256(bundle_path) and
             receipt.get("decision") in {"pass", "fail", "needs-work"} and
             bool(str(receipt.get("reviewer") or "").strip()) and waivers_valid)
    return {"valid": valid, "decision": receipt.get("decision"),
            "production_passed": valid and receipt.get("decision") == "pass" and
                                 bundle.get("native_manifest_hash_mode") == "artifact-bytes",
            "bundle_sha256": receipt.get("bundle_sha256")}


def compare_review_bundles(before_path: Path, after_path: Path) -> dict:
    before = json.loads(before_path.read_text(encoding="utf-8"))
    after = json.loads(after_path.read_text(encoding="utf-8"))
    def hashes(bundle: dict) -> dict[str, str | None]:
        return {record["artifact"]["name"]: record["qa"].get("perceptual_hash")
                for record in bundle.get("captures", [])}
    left, right = hashes(before), hashes(after)
    names = sorted(set(left) | set(right))
    changes = []
    for name in names:
        old, new = left.get(name), right.get(name)
        distance = None
        if old and new:
            distance = (int(old, 16) ^ int(new, 16)).bit_count()
        changes.append({"capture": name, "before": old, "after": new,
                        "perceptual_hamming": distance,
                        "changed": old != new})
    return {"schema": SCHEMA + "-comparison", "version": "1.0.0",
            "before_sha256": sha256(before_path), "after_sha256": sha256(after_path),
            "source_changed": before.get("source", {}).get("sha256") != after.get("source", {}).get("sha256"),
            "changes": changes, "changed_capture_count": sum(item["changed"] for item in changes)}

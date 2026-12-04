from __future__ import annotations

"""Host-only design check, digest, query, and agent-review surfaces."""

from html import escape
import hashlib
import json
from pathlib import Path
from typing import Any
from urllib.parse import quote

from .design_merkle import qualified_hash, verify_bundle
from .library_state import dump


REPORT_SCHEMA = "org.etch.design-check-report"
DIGEST_SCHEMA = "org.etch.design-digest"
QUERY_SCHEMA = "org.etch.design-query"
REVIEW_SCHEMA = "org.etch.design-review-queue"
VERSION = "2.0.0"
DEFAULT_BUDGET = 65536


def load(path: str | Path) -> dict[str, Any]:
    raw = Path(path).read_bytes()
    if raw.startswith(b"\xef\xbb\xbf"):
        raise ValueError(f"BOM is forbidden: {path}")
    value = json.loads(raw)
    if not isinstance(value, dict):
        raise ValueError(f"JSON document must be an object: {path}")
    return value


def verify_report(report: dict[str, Any], *, verify_native: bool = False,
                  verify_bundles: bool = False) -> dict[str, Any]:
    if report.get("schema") != REPORT_SCHEMA or report.get("version") != VERSION:
        raise ValueError(f"expected {REPORT_SCHEMA} {VERSION}")
    supplied = report.get("content_hash")
    actual = qualified_hash(report)
    if supplied != actual:
        raise ValueError(f"design-check report hash stale: supplied={supplied} actual={actual}")
    for row in report.get("child_pcb_bundles") or []:
        attestation = row.get("verified") or {}
        if attestation.get("status") != "verified" or attestation.get("manifest_hash") != row.get("manifest_hash"):
            raise ValueError(f"child bundle verification attestation is invalid: {row.get('path')}")
        if verify_bundles:
            root = Path(row["path"])
            verified = verify_bundle(root / "manifest.json", root)
            if verified["manifest_hash"] != row.get("manifest_hash"):
                raise ValueError(f"child bundle hash stale: {root}")
    if verify_native:
        import hashlib
        for path_key, hash_key in (("project_path", "project_sha256"), ("pcb_path", "pcb_sha256")):
            path = Path(report[path_key])
            current = "sha256:" + hashlib.sha256(path.read_bytes()).hexdigest()
            if current != report.get(hash_key):
                raise ValueError(f"native source hash stale: {path}")
    return {
        "status": "verified",
        "report_hash": supplied,
        "finding_count": len(report.get("findings") or []),
        "capture_request_count": len(report.get("capture_requests") or []),
        "bundle_attestation_count": len(report.get("child_pcb_bundles") or []),
        "deep_bundle_verification": verify_bundles,
        "altium_required": False,
    }


def digest(report: dict[str, Any], *, budget_bytes: int = DEFAULT_BUDGET) -> dict[str, Any]:
    if budget_bytes <= 0:
        raise ValueError("digest budget must be positive")
    verify_report(report)
    messages = _messages(report)
    document = {
        "schema": DIGEST_SCHEMA,
        "version": VERSION,
        "report_hash": report["content_hash"],
        "status": report.get("status"),
        "project": {"path": report.get("project_path"), "sha256": report.get("project_sha256")},
        "pcb": {"path": report.get("pcb_path"), "sha256": report.get("pcb_sha256")},
        "counts": {
            "findings": len(report.get("findings") or []),
            "messages": len(messages),
            "message_errors": sum(row.get("severity") == "error" for row in messages),
            "eco_differences": int((report.get("eco_sync") or {}).get("difference_count") or 0),
            "drc_violations": int((report.get("pcb_drc") or {}).get("violation_count") or 0),
            "mba_unwaived_collisions": int((report.get("mba_validation") or {}).get("unwaived_collision_count") or 0),
        },
        "cross_document": {
            "eco": _select(report.get("eco_sync"), "difference_count", "preview_hash", "project_sha256", "pcb_sha256"),
            "pcb_mba": report.get("mba_sync"),
        },
        "attention": list(report.get("findings") or [])[:32],
        "capture_requests": report.get("capture_requests") or [],
        "authority": "bounded host projection of a hash-verified native design-check report",
    }
    document["content_hash"] = qualified_hash(document)
    size = len(json.dumps(document, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8"))
    if size > budget_bytes:
        raise ValueError(f"design digest exceeds budget: actual={size} budget={budget_bytes}")
    document["bytes"] = size
    document["content_hash"] = qualified_hash(document)
    return document


def query(kind: str, report: dict[str, Any], *, name: str | None = None,
          previous: dict[str, Any] | None = None) -> dict[str, Any]:
    verify_report(report)
    if kind == "finding":
        rows = [row for row in report.get("findings") or [] if not name or name in {row.get("id"), row.get("code"), row.get("scope")}]
    elif kind == "message":
        needle = (name or "").casefold()
        rows = [row for row in _messages(report) if not needle or needle in str(row.get("text") or "").casefold() or needle == str(row.get("severity") or "").casefold()]
    elif kind == "cross-document":
        rows = [{"kind": "schematic-pcb", "state": report.get("eco_sync")}, {"kind": "pcb-mba", "state": report.get("mba_sync")}]
    elif kind == "capture":
        rows = list(report.get("capture_requests") or [])
    elif kind == "new-since":
        if previous is None:
            raise ValueError("new-since requires a previous report")
        verify_report(previous)
        old = {_identity(row) for row in previous.get("findings") or []}
        rows = [row for row in report.get("findings") or [] if _identity(row) not in old]
    else:
        raise ValueError(f"unsupported design query: {kind}")
    result = {"schema": QUERY_SCHEMA, "version": VERSION, "kind": kind, "name": name,
              "report_hash": report["content_hash"], "count": len(rows), "rows": rows,
              "authority": "host query over a hash-verified native design-check report"}
    result["content_hash"] = qualified_hash(result)
    return result


def review_queue(report: dict[str, Any], render_results: list[dict[str, Any]],
                 output_json: str | Path, output_html: str | Path) -> dict[str, Any]:
    verify_report(report)
    queue_root = Path(output_json).resolve().parent
    requested = {row["path"]: row["source_sha256"] for row in report.get("capture_requests") or []}
    captures: list[dict[str, Any]] = []
    for result in render_results:
        path = result.get("path")
        if path not in requested:
            raise ValueError(f"capture is not selected by this report: {path}")
        source = str(result.get("source_sha256") or "")
        source = source if source.startswith("sha256:") else "sha256:" + source
        if source != requested[path]:
            raise ValueError(f"stale native capture for {path}: expected={requested[path]} actual={source}")
        for row in result.get("captures") or []:
            capture_path = Path(row["path"])
            if not capture_path.is_file():
                raise ValueError(f"capture file is missing: {capture_path}")
            supplied_capture_hash = _qualified(str(row.get("sha256") or ""))
            actual_capture_hash = "sha256:" + hashlib.sha256(capture_path.read_bytes()).hexdigest()
            if supplied_capture_hash != actual_capture_hash:
                raise ValueError(
                    f"native capture hash stale: {capture_path}: "
                    f"expected={supplied_capture_hash} actual={actual_capture_hash}"
                )
            try:
                stored_path = capture_path.resolve().relative_to(queue_root).as_posix()
            except ValueError:
                stored_path = str(capture_path.resolve())
            captures.append({"document": path, "source_sha256": source, "view": row.get("view"),
                             "layer": row.get("layer"), "path": stored_path,
                             "sha256": actual_capture_hash, "stable": row.get("stable")})
    queue = {"schema": REVIEW_SCHEMA, "version": VERSION, "report_hash": report["content_hash"],
             "status": "attention" if report.get("findings") else "ready", "findings": report.get("findings") or [],
             "messages": _messages(report), "cross_document": {"eco": report.get("eco_sync"), "pcb_mba": report.get("mba_sync")},
             "captures": captures, "waivers": (report.get("mba_validation") or {}).get("findings") or [],
             "authority": "hash-bound native diagnostics and native Altium captures; no UI-focus identity"}
    queue["content_hash"] = qualified_hash(queue)
    dump(output_json, queue)
    Path(output_html).write_text(_html(queue), encoding="utf-8")
    return queue


def _messages(report: dict[str, Any]) -> list[dict[str, Any]]:
    node = report.get("messages") or {}
    return list(node.get("messages") or []) if isinstance(node, dict) else []


def _select(value: Any, *keys: str) -> Any:
    if not isinstance(value, dict):
        return value
    return {key: value.get(key) for key in keys}


def _identity(row: dict[str, Any]) -> str:
    return str(row.get("id") or f"{row.get('code')}|{row.get('scope')}|{row.get('path')}")


def _qualified(value: str) -> str:
    return value if value.startswith("sha256:") else "sha256:" + value


def _html(queue: dict[str, Any]) -> str:
    finding_rows = "".join(f"<tr><td>{escape(str(row.get('code') or ''))}</td><td>{escape(str(row.get('scope') or ''))}</td><td>{escape(str(row.get('path') or ''))}</td></tr>" for row in queue["findings"])
    def source(row: dict[str, Any]) -> str:
        path = Path(row["path"])
        return path.as_uri() if path.is_absolute() else quote(path.as_posix())
    cards = "".join(f"<figure><img loading='lazy' src='{escape(source(row))}'><figcaption>{escape(str(row.get('view') or row.get('layer') or 'capture'))}</figcaption></figure>" for row in queue["captures"])
    return """<!doctype html><meta charset='utf-8'><title>etch design review</title><style>body{font:14px system-ui;margin:24px;background:#111;color:#eee}table{border-collapse:collapse;width:100%}td,th{border:1px solid #555;padding:6px;text-align:left}section{margin:24px 0}figure{display:inline-block;width:46%;vertical-align:top}img{max-width:100%;background:white}code{color:#9ee}</style>""" + f"<h1>Design review queue</h1><p><code>{escape(queue['report_hash'])}</code></p><section><h2>Findings</h2><table><tr><th>Code</th><th>Scope</th><th>Path</th></tr>{finding_rows}</table></section><section><h2>Native captures</h2>{cards}</section>"

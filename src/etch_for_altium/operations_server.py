from __future__ import annotations

"""Loopback-only, read-on-request Operations dashboard host.

This module is deliberately not a design data plane.  It inventories bounded,
allowlisted evidence and asks the existing managed bridge for runtime status.
It has no watcher, renderer, Altium mutation, decision, or apply implementation;
decision requests spawn the same typed CLI used by every other client.
"""

from dataclasses import dataclass
from datetime import datetime, timezone
import csv
import hashlib
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import ipaddress
import json
import mimetypes
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import threading
import time
from typing import Any, Callable, Iterable
from urllib.parse import parse_qs, urlparse

from .etch_platform import python_module_command
from .managed_bridge import ManagedBridge


CONFIG_SCHEMA = "org.etch.operations-server-config"
CONFIG_VERSION = "1.0.0"
_ROOT_NAME = re.compile(r"^[a-z][a-z0-9-]{0,47}$")
_CAPTURE_SUFFIXES = {".png", ".svg", ".jpg", ".jpeg", ".webp"}
_JSON_SUFFIXES = {".json"}
_ALLOWED_CONFIG_KEYS = {
    "schema", "version", "bind", "port", "roots", "altium",
    "relay", "max_entries", "max_json_bytes", "max_artifact_bytes",
}


def _utc(value: float | None = None) -> str:
    moment = datetime.fromtimestamp(value, tz=timezone.utc) if value is not None else datetime.now(timezone.utc)
    return moment.isoformat().replace("+00:00", "Z")


def is_loopback(value: str) -> bool:
    if value.lower() == "localhost":
        return True
    try:
        return ipaddress.ip_address(value.split("%", 1)[0]).is_loopback
    except ValueError:
        return False


@dataclass(frozen=True)
class EvidenceRoot:
    name: str
    path: Path


@dataclass(frozen=True)
class RelayConfig:
    output_root: Path
    principal: str
    principal_kind: str
    assertion_path: str
    timeout_seconds: float = 30.0


@dataclass(frozen=True)
class OperationsConfig:
    bind: str
    port: int
    roots: tuple[EvidenceRoot, ...]
    altium_url: str
    altium_token_file: Path
    altium_timeout_seconds: float = 3.0
    max_entries: int = 4000
    max_json_bytes: int = 4 * 1024 * 1024
    max_artifact_bytes: int = 64 * 1024 * 1024
    relay: RelayConfig | None = None

    @classmethod
    def load(cls, path: str | Path) -> "OperationsConfig":
        config_path = Path(path)
        raw = json.loads(config_path.read_text(encoding="utf-8-sig"))
        if not isinstance(raw, dict):
            raise ValueError("operations config must be an object")
        unknown = sorted(set(raw) - _ALLOWED_CONFIG_KEYS)
        if unknown:
            raise ValueError("unknown operations config fields: " + ", ".join(unknown))
        if raw.get("schema") != CONFIG_SCHEMA or raw.get("version") != CONFIG_VERSION:
            raise ValueError(f"operations config must be {CONFIG_SCHEMA} {CONFIG_VERSION}")
        bind = str(raw.get("bind", "127.0.0.1"))
        if not is_loopback(bind):
            raise ValueError("operations server bind must be an explicit loopback address")
        bind = "127.0.0.1" if bind.lower() == "localhost" else bind
        port = raw.get("port")
        if not isinstance(port, int) or isinstance(port, bool) or not 1 <= port <= 65535:
            raise ValueError("operations server port must be an integer from 1 through 65535")
        root_rows = raw.get("roots")
        if not isinstance(root_rows, list) or not root_rows:
            raise ValueError("operations server requires at least one evidence root")
        roots: list[EvidenceRoot] = []
        names: set[str] = set()
        for row in root_rows:
            if not isinstance(row, dict) or set(row) != {"name", "path"}:
                raise ValueError("each evidence root requires exactly name and path")
            name = row["name"]
            if not isinstance(name, str) or not _ROOT_NAME.fullmatch(name) or name in names:
                raise ValueError(f"invalid or duplicate evidence root name: {name!r}")
            supplied = Path(row["path"])
            if not supplied.is_absolute() or supplied.is_symlink():
                raise ValueError(f"evidence root must be an explicit non-symlink directory: {supplied}")
            resolved = supplied.resolve(strict=True)
            if not resolved.is_dir():
                raise ValueError(f"evidence root is not a directory: {resolved}")
            roots.append(EvidenceRoot(name, resolved))
            names.add(name)
        altium = raw.get("altium")
        if not isinstance(altium, dict) or set(altium) - {"url", "token_file", "timeout_seconds"}:
            raise ValueError("altium config requires url/token_file and optional timeout_seconds")
        url = altium.get("url")
        token_file = altium.get("token_file")
        if not isinstance(url, str) or urlparse(url).scheme != "http" or not is_loopback(urlparse(url).hostname or ""):
            raise ValueError("Altium URL must use HTTP on an explicit loopback host")
        if not isinstance(token_file, str) or not Path(token_file).is_absolute():
            raise ValueError("Altium token_file must be an explicit absolute path")
        timeout = altium.get("timeout_seconds", 3.0)
        if not isinstance(timeout, (int, float)) or isinstance(timeout, bool) or not 0.1 <= float(timeout) <= 30:
            raise ValueError("Altium timeout_seconds must be between 0.1 and 30")
        limits = {
            "max_entries": (raw.get("max_entries", 4000), 1, 100_000),
            "max_json_bytes": (raw.get("max_json_bytes", 4 * 1024 * 1024), 1024, 64 * 1024 * 1024),
            "max_artifact_bytes": (raw.get("max_artifact_bytes", 64 * 1024 * 1024), 1024, 512 * 1024 * 1024),
        }
        checked: dict[str, int] = {}
        for name, (value, low, high) in limits.items():
            if not isinstance(value, int) or isinstance(value, bool) or not low <= value <= high:
                raise ValueError(f"{name} must be an integer from {low} through {high}")
            checked[name] = value
        relay_value = raw.get("relay")
        relay = None
        if relay_value is not None:
            if not isinstance(relay_value, dict) or set(relay_value) - {"output_root", "principal", "principal_kind", "assertion_path", "timeout_seconds"}:
                raise ValueError("relay config requires output_root/principal/principal_kind/assertion_path and optional timeout_seconds")
            output_value = relay_value.get("output_root")
            principal = relay_value.get("principal")
            principal_kind = relay_value.get("principal_kind")
            assertion_path = relay_value.get("assertion_path")
            if not isinstance(output_value, str) or not Path(output_value).is_absolute():
                raise ValueError("relay output_root must be an explicit absolute path")
            output_root = Path(output_value)
            if output_root.is_symlink():
                raise ValueError("relay output_root cannot be a symlink")
            output_root = output_root.resolve(strict=True)
            if not output_root.is_dir() or not any(output_root.is_relative_to(root.path) for root in roots):
                raise ValueError("relay output_root must be an existing directory inside an evidence root")
            if not isinstance(principal, str) or not principal.strip() or len(principal) > 128:
                raise ValueError("relay principal must be a non-empty string of at most 128 characters")
            if principal_kind != "operator":
                raise ValueError("dashboard relay principal_kind must be operator")
            if not isinstance(assertion_path, str) or not assertion_path.strip():
                raise ValueError("dashboard relay assertion_path must be a non-empty native path")
            relay_timeout = relay_value.get("timeout_seconds", 30.0)
            if not isinstance(relay_timeout, (int, float)) or isinstance(relay_timeout, bool) or not 1 <= float(relay_timeout) <= 120:
                raise ValueError("relay timeout_seconds must be between 1 and 120")
            relay = RelayConfig(output_root, principal.strip(), principal_kind, assertion_path.strip(), float(relay_timeout))
        return cls(
            bind=bind, port=port, roots=tuple(roots), altium_url=url,
            altium_token_file=Path(token_file), altium_timeout_seconds=float(timeout),
            relay=relay, **checked,
        )

    def bridge(self) -> ManagedBridge:
        token = self.altium_token_file.read_text(encoding="utf-8-sig").strip()
        if len(token) < 16:
            raise ValueError("Altium token file is empty or invalid")
        return ManagedBridge(self.altium_url, token, self.altium_timeout_seconds)


@dataclass(frozen=True)
class IndexedArtifact:
    id: str
    root: str
    relative_path: str
    path: Path
    kind: str
    media_type: str
    size: int
    mtime_utc: str
    sha256: str
    schema: str | None = None
    status: str | None = None
    content_hash: str | None = None
    parsed: Any = None

    def public(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "root": self.root,
            "relative_path": self.relative_path,
            "kind": self.kind,
            "media_type": self.media_type,
            "bytes": self.size,
            "mtime_utc": self.mtime_utc,
            "sha256": self.sha256,
            "schema": self.schema,
            "status": self.status,
            "content_hash": self.content_hash,
        }


class ArtifactInventory:
    def __init__(self, config: OperationsConfig):
        self.config = config

    def scan(self) -> tuple[list[IndexedArtifact], list[dict[str, Any]]]:
        files: list[tuple[EvidenceRoot, Path]] = []
        findings: list[dict[str, Any]] = []
        for root in self.config.roots:
            for path in self._walk(root):
                files.append((root, path))
                if len(files) > self.config.max_entries:
                    raise ValueError(f"evidence inventory exceeds max_entries={self.config.max_entries}")
        json_rows: list[IndexedArtifact] = []
        capture_candidates: dict[Path, tuple[EvidenceRoot, Path]] = {}
        for root, path in files:
            suffix = path.suffix.lower()
            if suffix in _CAPTURE_SUFFIXES:
                capture_candidates[path.resolve()] = (root, path)
                continue
            if suffix not in _JSON_SUFFIXES:
                continue
            try:
                size = path.stat().st_size
                if size > self.config.max_json_bytes:
                    findings.append(self._finding(root, path, "JSON_SIZE_LIMIT", f"{size} > {self.config.max_json_bytes}"))
                    continue
                parsed = json.loads(path.read_text(encoding="utf-8-sig"))
                if not isinstance(parsed, dict):
                    findings.append(self._finding(root, path, "JSON_ROOT_NOT_OBJECT", "JSON evidence root must be an object"))
                    continue
                kind = self._json_kind(path, parsed)
                if kind is None:
                    continue
                json_rows.append(self._row(root, path, kind, "application/json", parsed))
            except (OSError, UnicodeError, json.JSONDecodeError) as exc:
                findings.append(self._finding(root, path, "JSON_PARSE_FAILED", str(exc)))
        capture_refs: dict[Path, list[dict[str, Any]]] = {}
        for row in json_rows:
            self._capture_refs(row, row.parsed, capture_refs)
        capture_rows: list[IndexedArtifact] = []
        for resolved, references in sorted(capture_refs.items(), key=lambda item: str(item[0]).casefold()):
            candidate = capture_candidates.get(resolved)
            if candidate is None:
                findings.append({"code": "CAPTURE_MISSING", "path": str(resolved), "references": references})
                continue
            root, path = candidate
            size = path.stat().st_size
            if size > self.config.max_artifact_bytes:
                findings.append(self._finding(root, path, "CAPTURE_SIZE_LIMIT", f"{size} > {self.config.max_artifact_bytes}"))
                continue
            actual = self._sha(path)
            expected = {ref["sha256"].removeprefix("sha256:").lower() for ref in references}
            if expected != {actual}:
                findings.append(self._finding(root, path, "CAPTURE_HASH_MISMATCH", f"expected={sorted(expected)} actual={actual}"))
                continue
            capture_rows.append(self._row(root, path, "capture", mimetypes.guess_type(path.name)[0] or "application/octet-stream"))
        rows = sorted(json_rows + capture_rows, key=lambda item: (item.kind, item.root, item.relative_path.casefold()))
        return rows, sorted(findings, key=lambda item: (item.get("code", ""), item.get("root", ""), item.get("relative_path", item.get("path", ""))))

    def by_id(self, artifact_id: str) -> IndexedArtifact | None:
        rows, _ = self.scan()
        return next((row for row in rows if row.id == artifact_id), None)

    def _walk(self, root: EvidenceRoot) -> Iterable[Path]:
        pending = [root.path]
        while pending:
            directory = pending.pop()
            with os.scandir(directory) as entries:
                for entry in sorted(entries, key=lambda value: value.name.casefold(), reverse=True):
                    if entry.is_symlink():
                        continue
                    path = Path(entry.path)
                    if entry.is_dir(follow_symlinks=False):
                        pending.append(path)
                    elif entry.is_file(follow_symlinks=False):
                        yield path

    @staticmethod
    def _json_kind(path: Path, value: dict[str, Any]) -> str | None:
        schema = str(value.get("schema", "")).lower()
        state_schema = str(value.get("state", {}).get("schema", "")).lower() if isinstance(value.get("state"), dict) else ""
        name = path.name.lower()
        if schema == "org.etch.project-snapshot" or state_schema == "org.etch.project-snapshot":
            return "snapshot"
        if schema == "org.etch.design-cross-probe":
            return "cross-probe"
        if schema == "org.etch.project-status":
            return "status"
        if "receipt" in schema or ".receipt." in name or name.endswith("receipt.json"):
            return "receipt"
        if "digest" in schema or ".digest." in name or name.endswith("digest.json"):
            return "digest"
        if "plan-review" in schema or name.endswith(".review.json"):
            return "review"
        if "plan-approval" in schema or name.endswith(".approval.json"):
            return "approval"
        if "plan-rejection" in schema or name.endswith(".rejection.json"):
            return "rejection"
        if "plan" in schema or ".plan." in name or name.endswith("plan.json"):
            return "plan"
        return None

    def _row(self, root: EvidenceRoot, path: Path, kind: str, media_type: str, parsed: Any = None) -> IndexedArtifact:
        relative = path.resolve().relative_to(root.path).as_posix()
        artifact_id = hashlib.sha256((root.name + "\0" + relative).encode()).hexdigest()
        stat = path.stat()
        return IndexedArtifact(
            artifact_id, root.name, relative, path.resolve(), kind, media_type,
            stat.st_size, _utc(stat.st_mtime), self._sha(path),
            str(parsed.get("schema")) if isinstance(parsed, dict) and parsed.get("schema") is not None else None,
            str(parsed.get("status")) if isinstance(parsed, dict) and parsed.get("status") is not None else None,
            str(parsed.get("content_hash")) if isinstance(parsed, dict) and parsed.get("content_hash") is not None else None,
            parsed,
        )

    def _capture_refs(self, source: IndexedArtifact, value: Any, output: dict[Path, list[dict[str, Any]]], native: bool = False) -> None:
        if isinstance(value, dict):
            context = native or any("native" in str(value.get(key, "")).lower() for key in ("authority", "backend", "source_of_truth", "renderer"))
            path_value = value.get("path") or value.get("output_path") or value.get("capture_path")
            digest = value.get("sha256")
            if context and isinstance(path_value, str) and isinstance(digest, str) and Path(path_value).suffix.lower() in _CAPTURE_SUFFIXES:
                candidate = Path(path_value)
                if not candidate.is_absolute():
                    candidate = source.path.parent / candidate
                try:
                    resolved = candidate.resolve()
                    if any(resolved.is_relative_to(root.path) for root in self.config.roots):
                        output.setdefault(resolved, []).append({"source_id": source.id, "sha256": digest})
                except OSError:
                    pass
            for child in value.values():
                self._capture_refs(source, child, output, context)
        elif isinstance(value, list):
            for child in value:
                self._capture_refs(source, child, output, native)

    @staticmethod
    def _sha(path: Path) -> str:
        digest = hashlib.sha256()
        with path.open("rb") as handle:
            for chunk in iter(lambda: handle.read(1024 * 1024), b""):
                digest.update(chunk)
        return digest.hexdigest()

    @staticmethod
    def _finding(root: EvidenceRoot, path: Path, code: str, detail: str) -> dict[str, Any]:
        return {"code": code, "root": root.name, "relative_path": path.resolve().relative_to(root.path).as_posix(), "detail": detail}


class FleetReader:
    def __init__(self, config: OperationsConfig, bridge_factory: Callable[[], ManagedBridge] | None = None):
        self.config = config
        self.inventory = ArtifactInventory(config)
        self.bridge_factory = bridge_factory or config.bridge

    def read(self) -> dict[str, Any]:
        rows, findings = self.inventory.scan()
        receipts = [row for row in rows if row.kind == "receipt"]
        try:
            bridge = self.bridge_factory()
            health = bridge.health()
            reachable = True
            error = None
        except Exception as exc:  # fleet is observational; host absence is state, not server failure
            health, ready, sync = {}, {}, {"documents": []}
            reachable = False
            error = {"code": type(exc).__name__, "message": str(exc)[:512]}
        if reachable:
            try:
                ready = bridge.ready()
            except Exception as exc:
                ready = {}
                error = {"code": "READY_UNAVAILABLE", "message": str(exc)[:512]}
            try:
                sync = bridge.sync_status()
            except Exception as exc:
                sync = {"documents": []}
                if error is None:
                    error = {"code": "SYNC_STATUS_UNAVAILABLE", "message": str(exc)[:512]}
        documents = []
        freshness_findings = []
        now = datetime.now(timezone.utc)
        for value in sync.get("documents", []) if isinstance(sync, dict) else []:
            if not isinstance(value, dict) or not isinstance(value.get("path"), str):
                continue
            updated = self._parse_time(value.get("updated_utc"))
            current_native_sha256 = self._current_native_sha256(value["path"])
            recorded_native_sha256 = value.get("native_sha256")
            native_hash_matches = None
            state = value.get("state")
            if current_native_sha256 is not None and isinstance(recorded_native_sha256, str):
                native_hash_matches = current_native_sha256.casefold() == recorded_native_sha256.removeprefix("sha256:").casefold()
                if not native_hash_matches:
                    state = "stale-native-hash"
                    freshness_findings.append({
                        "code": "MIRROR_NATIVE_HASH_STALE",
                        "path": value["path"],
                        "recorded_native_sha256": recorded_native_sha256,
                        "current_native_sha256": current_native_sha256,
                    })
            documents.append({
                "path": value["path"],
                "kind": value.get("kind"),
                "state": state,
                "native_sha256": recorded_native_sha256,
                "current_native_sha256": current_native_sha256,
                "native_hash_matches": native_hash_matches,
                "mirror_path": value.get("output_path"),
                "pull_action": value.get("pull_action"),
                "updated_utc": value.get("updated_utc"),
                "mirror_age_seconds": round(max(0.0, (now - updated).total_seconds()), 3) if updated else None,
                "last_pull_receipt": value.get("receipt_path"),
                "last_apply_receipt": self._last_apply(value["path"], receipts),
                "job_id": value.get("job_id"),
            })
        worker = health.get("worker", {}) if isinstance(health, dict) else {}
        dialog_policy = health.get("dialog_policy", {}) if isinstance(health, dict) else {}
        if not isinstance(dialog_policy, dict):
            dialog_policy = {}
        lifecycle = health.get("lifecycle", {}) if isinstance(health, dict) else {}
        if not isinstance(lifecycle, dict):
            lifecycle = {}
        operator_attention = []
        if dialog_policy.get("requires_operator_attention") is True:
            incident = dialog_policy.get("last_incident") if isinstance(dialog_policy.get("last_incident"), dict) else {}
            operator_attention.append({
                "code": incident.get("code") or incident.get("Code") or "DIALOG_OPERATOR_ATTENTION",
                "source": "altium-dialog-policy",
                "classification": incident.get("classification") or incident.get("Classification"),
                "dialog_class": incident.get("dialogClass") or incident.get("dialog_class") or incident.get("DialogClass"),
                "dialog_title": incident.get("dialogTitle") or incident.get("dialog_title") or incident.get("DialogTitle"),
                "fingerprint_sha256": incident.get("fingerprintSha256") or incident.get("fingerprint_sha256") or incident.get("FingerprintSha256"),
                "policy_id": incident.get("policyId") or incident.get("policy_id") or incident.get("PolicyId"),
                "observed_utc": incident.get("observedUtc") or incident.get("observed_utc") or incident.get("ObservedUtc"),
                "reason": incident.get("reason") or incident.get("Reason"),
                "receipt_available": incident.get("receipt_available"),
            })
        if lifecycle.get("restart_required") is True:
            operator_attention.append({
                "code": "WORKER_RESTART_REQUIRED",
                "source": "altium-document-lifecycle",
                "reason": "The configured hot-reload generation budget is exhausted.",
                "retained_worker_generations": lifecycle.get("retained_worker_generations"),
                "worker_reload_budget": lifecycle.get("worker_reload_budget"),
            })
        last_lifecycle = lifecycle.get("last_event") if isinstance(lifecycle.get("last_event"), dict) else {}
        if last_lifecycle.get("kind") == "health.lifecycle.failed":
            operator_attention.append({
                "code": "DOCUMENT_LIFECYCLE_FAILED",
                "source": "altium-document-lifecycle",
                "reason": "The most recent native job did not converge its document/resource lifecycle.",
                "event": last_lifecycle,
            })
        ready_activity = ready.get("activity", {}) if isinstance(ready, dict) else {}
        native_ready = bool(
            isinstance(ready, dict)
            and (
                ready.get("status") == "ready"
                or ready.get("ready") is True
                or (isinstance(ready_activity, dict) and ready_activity.get("ready") is True)
            )
        )
        process_id = None
        if isinstance(ready, dict):
            process_id = ready.get("process_id") or ready.get("processId")
        if process_id is None and isinstance(health, dict):
            process_id = health.get("processId") or health.get("process_id")
        return {
            "schema": "org.etch.operations-fleet",
            "version": "1.0.0",
            "generated_utc": _utc(),
            "altium": {
                "reachable": reachable,
                "ready": native_ready,
                "error": error,
                "process_id": process_id,
            },
            "worker": {
                "ready": worker.get("ready"),
                "generation": worker.get("generation"),
                "sha256": worker.get("sha256"),
                "version": worker.get("version"),
                "restart_required": worker.get("restart_required"),
                "inflight_invocations": worker.get("inflight_invocations"),
            },
            "dialog_policy": dialog_policy,
            "lifecycle": lifecycle,
            "operator_attention": operator_attention,
            "documents": sorted(documents, key=lambda row: (str(row.get("kind")), row["path"].casefold())),
            "document_count": len(documents),
            "evidence": {
                "counts": {kind: sum(row.kind == kind for row in rows) for kind in ("plan", "receipt", "digest", "capture", "snapshot")},
                "integrity_findings": findings,
            },
            "freshness_findings": sorted(freshness_findings, key=lambda row: row["path"].casefold()),
            "authority": "on-request managed-host health/save-sync/dialog-policy status plus bounded allowlisted receipt inventory; no watcher and no design rendering",
        }

    @staticmethod
    def _parse_time(value: Any) -> datetime | None:
        if not isinstance(value, str):
            return None
        try:
            return datetime.fromisoformat(value.replace("Z", "+00:00")).astimezone(timezone.utc)
        except ValueError:
            return None

    @staticmethod
    def _current_native_sha256(path: str) -> str | None:
        candidate = Path(path)
        try:
            if not candidate.is_file() or candidate.is_symlink():
                return None
            return ArtifactInventory._sha(candidate)
        except OSError:
            return None

    @staticmethod
    def _last_apply(document_path: str, receipts: list[IndexedArtifact]) -> dict[str, Any] | None:
        target = FleetReader._portable_path(document_path)
        matches: list[IndexedArtifact] = []
        for row in receipts:
            text = json.dumps(row.parsed, ensure_ascii=False, separators=(",", ":"))
            if "apply" not in row.relative_path.lower() and '"status":"converged"' not in text:
                continue
            # Apply receipts bind their mutation target in the top-level path.
            # Other path fields describe focus restoration, captures, or source
            # documents and must never attribute an apply to those documents.
            receipt_path = row.parsed.get("path") if isinstance(row.parsed, dict) else None
            if isinstance(receipt_path, str) and FleetReader._portable_path(receipt_path) == target:
                matches.append(row)
        if not matches:
            return None
        chosen = max(matches, key=lambda row: row.mtime_utc)
        return {"artifact_id": chosen.id, "root": chosen.root, "relative_path": chosen.relative_path, "sha256": chosen.sha256, "status": chosen.status}

    @staticmethod
    def _portable_path(value: str) -> str:
        """Compare native paths deterministically even when the host is macOS."""
        return value.replace("\\", "/").rstrip("/").casefold()


_TIER_ORDER = {"low": 0, "elevated": 1, "top": 2}
_NETLIST_HEADER = ["board", "designator", "pin_number", "pin_name", "net", "sheet"]
_PLAIN_NET = re.compile(r"^[A-Z0-9_+\-]+$")
_OVERBAR_NET = re.compile(r"^(?:[A-Z0-9_+\-]\\)+$")


class InboxReader:
    """Build one current, fail-closed review view from immutable evidence."""

    def __init__(self, config: OperationsConfig):
        self.config = config
        self.inventory = ArtifactInventory(config)

    def read(self) -> dict[str, Any]:
        rows, integrity = self.inventory.scan()
        captures = {row.path: row for row in rows if row.kind == "capture"}
        decisions: dict[str, list[IndexedArtifact]] = {}
        for row in rows:
            if row.kind in {"approval", "rejection"} and isinstance(row.parsed, dict):
                plan_hash = row.parsed.get("plan_hash")
                if isinstance(plan_hash, str):
                    decisions.setdefault(plan_hash, []).append(row)
        batch_files = self._batch_files()
        items = []
        for row in rows:
            if row.kind != "plan" or not isinstance(row.parsed, dict):
                continue
            item = self._item(row, captures, decisions, batch_files)
            if item is not None:
                items.append(item)
        items.sort(key=lambda item: (item["status"] != "pending", item["batch"].casefold(), item["plan"]["relative_path"].casefold()))
        return {
            "schema": "org.etch.operations-inbox",
            "version": "1.0.0",
            "generated_utc": _utc(),
            "relay_enabled": self.config.relay is not None,
            "principal": self.config.relay.principal if self.config.relay else None,
            "channel": "dashboard" if self.config.relay else None,
            "item_count": len(items),
            "pending_count": sum(item["status"] == "pending" for item in items),
            "blocked_count": sum(item["status"] == "blocked" for item in items),
            "serve_only_count": sum(item["status"] == "serve-only" for item in items),
            "items": items,
            "integrity_findings": integrity,
            "authority": "current hash-bound plans, text contracts and native captures; decisions relay only through typed etch CLI",
        }

    def find(self, artifact_id: str) -> dict[str, Any] | None:
        return next((item for item in self.read()["items"] if item["id"] == artifact_id), None)

    def _item(
        self,
        row: IndexedArtifact,
        captures: dict[Path, IndexedArtifact],
        decisions: dict[str, list[IndexedArtifact]],
        batch_files: dict[str, list[dict[str, Any]]],
    ) -> dict[str, Any] | None:
        plan = row.parsed
        schema = str(plan.get("schema") or "")
        managed = isinstance(plan.get("operations"), list) and isinstance(plan.get("blockers"), list)
        sch_layout = schema == "org.etch.sheet-drawing-plan"
        if not managed and not sch_layout:
            return None
        supplied_hash = plan.get("content_hash")
        plan_hash = supplied_hash if isinstance(supplied_hash, str) else "sha256:" + row.sha256
        batch = self._batch_name(row)
        plan_public = {**row.public(), "content_hash": plan_hash}
        if sch_layout:
            files = batch_files.get(batch, [])
            semantic = self._netlist_diff(plan, files)
            return {
                "id": row.id,
                "kind": "sch-layout-batch",
                "batch": batch,
                "status": "serve-only",
                "actionable": False,
                "required_tier": None,
                "plan": plan_public,
                "summary": {"object_count": len(plan.get("objects") or []), "expected_net_count": len(plan.get("expected_netlist") or [])},
                "semantic_diff": semantic,
                "captures": [],
                "text_files": [{key: value for key, value in file.items() if key != "path"} for file in files],
                "blocking_findings": [] if semantic["status"] == "clean" else [{"code": "EXPECTED_NETLIST_PAIR_NOT_CLEAN", "detail": semantic["status"]}],
                "decision": None,
                "reason": "sch-layout campaign folders are served for review; their generator owns apply and etch does not reinterpret SVG as native capture",
            }
        findings: list[dict[str, Any]] = []
        try:
            from .library_state import content_hash
            actual_hash = content_hash(plan)
        except (TypeError, ValueError) as exc:
            actual_hash = None
            findings.append({"code": "PLAN_CANONICALIZATION_FAILED", "detail": str(exc)})
        if not isinstance(supplied_hash, str) or actual_hash != supplied_hash:
            findings.append({"code": "PLAN_HASH_STALE", "expected": supplied_hash, "actual": actual_hash})
        operations = plan.get("operations") or []
        blockers = plan.get("blockers") or []
        if not operations:
            findings.append({"code": "PLAN_EMPTY", "detail": "there is no decision to make"})
        if blockers:
            findings.append({"code": "PLAN_BLOCKED", "count": len(blockers)})
        tier = self._required_tier(plan, findings)
        self._native_binding(plan, findings)
        capture_rows = self._captures(row, captures, findings)
        role_counts = {role: sum(capture["role"] == role for capture in capture_rows) for role in ("before", "after")}
        for role in ("before", "after"):
            if role_counts[role] == 0:
                findings.append({"code": "NATIVE_CAPTURE_ROLE_MISSING", "role": role})
            elif role_counts[role] != 1:
                findings.append({"code": "NATIVE_CAPTURE_ROLE_AMBIGUOUS", "role": role, "count": role_counts[role]})
        expected_native = plan.get("native_sha256")
        for capture in capture_rows:
            source_bound = isinstance(expected_native, str) and capture.get("source_sha256") == expected_native
            plan_bound = capture.get("plan_hash") == plan_hash
            if not source_bound and not plan_bound:
                findings.append({"code": "NATIVE_CAPTURE_PLAN_BINDING_MISSING", "role": capture["role"], "relative_path": capture["relative_path"]})
        decision = self._latest_decision(decisions.get(plan_hash, []), findings)
        actionable = not findings and decision is None and tier is not None and self.config.relay is not None
        status = decision["status"] if decision else "pending" if actionable else "blocked"
        return {
            "id": row.id,
            "kind": "managed-plan",
            "batch": batch,
            "status": status,
            "actionable": actionable,
            "required_tier": tier,
            "plan": plan_public,
            "summary": plan.get("summary") or {"operation_count": len(operations), "blocker_count": len(blockers)},
            "semantic_diff": {"status": "available", "operations": operations},
            "captures": capture_rows,
            "text_files": [],
            "blocking_findings": findings,
            "decision": decision,
        }

    @staticmethod
    def _required_tier(plan: dict[str, Any], findings: list[dict[str, Any]]) -> str | None:
        risk_tier = {"electrical": "top", "electrical-risk": "top", "drill": "top", "layer-role": "top",
                     "pad-designator": "top", "pin-number": "top", "pin-pad-map": "top", "plating": "top",
                     "mechanical": "elevated", "layout-risk": "elevated"}
        values: list[str] = []
        for source in (plan, plan.get("summary") if isinstance(plan.get("summary"), dict) else {}):
            for key in ("approval_tier", "required_tier", "tier"):
                if isinstance(source.get(key), str):
                    lowered = source[key].lower(); values.append(risk_tier.get(lowered, lowered))
        for operation in plan.get("operations") or []:
            if not isinstance(operation, dict):
                findings.append({"code": "PLAN_OPERATION_INVALID"})
                continue
            explicit = operation.get("approval_tier") or operation.get("required_tier")
            risk = operation.get("risk")
            value = explicit if isinstance(explicit, str) else risk
            if isinstance(value, str):
                lowered = value.lower(); values.append(risk_tier.get(lowered, lowered))
            else:
                findings.append({"code": "PLAN_RISK_TIER_MISSING", "address": operation.get("address")})
        unknown = sorted(set(values) - set(_TIER_ORDER))
        if unknown:
            findings.append({"code": "PLAN_RISK_TIER_UNKNOWN", "values": unknown})
            return None
        return max(values, key=lambda value: _TIER_ORDER[value]) if values else None

    @staticmethod
    def _native_binding(plan: dict[str, Any], findings: list[dict[str, Any]]) -> None:
        target = next((plan.get(key) for key in ("target_path", "path", "native_path") if isinstance(plan.get(key), str)), None)
        expected = plan.get("native_sha256")
        if target is None:
            findings.append({"code": "PLAN_TARGET_UNBOUND"})
            return
        host_target = plan.get("host_target_path")
        path = Path(host_target) if isinstance(host_target, str) and host_target else Path(target)
        if expected is None and bool((plan.get("summary") or {}).get("create_document")):
            if path.exists():
                findings.append({"code": "PLAN_CREATE_TARGET_EXISTS", "path": target})
            return
        if not isinstance(expected, str):
            findings.append({"code": "PLAN_NATIVE_HASH_UNBOUND", "path": target})
            return
        current = FleetReader._current_native_sha256(str(path))
        if current is None:
            findings.append({"code": "PLAN_TARGET_UNREADABLE", "path": target, "host_target_path": host_target})
        elif current.casefold() != expected.removeprefix("sha256:").casefold():
            findings.append({"code": "PLAN_NATIVE_HASH_STALE", "path": target, "expected": expected, "actual": "sha256:" + current})

    def _captures(self, source: IndexedArtifact, rows: dict[Path, IndexedArtifact], findings: list[dict[str, Any]]) -> list[dict[str, Any]]:
        result = []
        for descriptor in self._capture_descriptors(source):
            row = rows.get(descriptor["path"])
            if row is None:
                findings.append({"code": "NATIVE_CAPTURE_MISSING_OR_STALE", "role": descriptor["role"], "path": str(descriptor["path"])})
                continue
            result.append({**row.public(), "role": descriptor["role"], "view": descriptor.get("view"),
                           "source_sha256": descriptor.get("source_sha256"), "plan_hash": descriptor.get("plan_hash")})
        role_order = {"before": 0, "after": 1, "other": 2}
        result.sort(key=lambda value: (role_order.get(value["role"], 9), value["relative_path"].casefold()))
        return result

    def _capture_descriptors(self, source: IndexedArtifact) -> list[dict[str, Any]]:
        result: list[dict[str, Any]] = []

        def walk(value: Any, native: bool = False, parent: str = "") -> None:
            if isinstance(value, dict):
                context = native or any("native" in str(value.get(key, "")).lower() for key in ("authority", "backend", "source_of_truth", "renderer"))
                path_value = value.get("path") or value.get("output_path") or value.get("capture_path")
                digest = value.get("sha256")
                if context and isinstance(path_value, str) and isinstance(digest, str) and Path(path_value).suffix.lower() in _CAPTURE_SUFFIXES:
                    candidate = Path(path_value)
                    if not candidate.is_absolute():
                        candidate = source.path.parent / candidate
                    try:
                        candidate = candidate.resolve()
                    except OSError:
                        candidate = Path(path_value)
                    hint = " ".join(str(value.get(key, "")) for key in ("role", "stage", "name", "view")) + " " + parent
                    role = "before" if "before" in hint.lower() else "after" if "after" in hint.lower() else "other"
                    result.append({"path": candidate, "sha256": digest, "role": role, "view": value.get("view"),
                                   "source_sha256": value.get("source_sha256"), "plan_hash": value.get("plan_hash")})
                for key, child in value.items():
                    walk(child, context, str(key))
            elif isinstance(value, list):
                for child in value:
                    walk(child, native, parent)

        walk(source.parsed)
        unique = {(value["path"], value["role"], value["sha256"]): value for value in result}
        return list(unique.values())

    @staticmethod
    def _latest_decision(rows: list[IndexedArtifact], findings: list[dict[str, Any]]) -> dict[str, Any] | None:
        if not rows:
            return None
        valid = []
        from .library_state import content_hash
        for row in rows:
            supplied = row.parsed.get("content_hash") if isinstance(row.parsed, dict) else None
            try:
                actual = content_hash(row.parsed)
            except (TypeError, ValueError) as exc:
                findings.append({"code": "DECISION_CANONICALIZATION_FAILED", "relative_path": row.relative_path, "detail": str(exc)})
                continue
            if supplied != actual:
                findings.append({"code": "DECISION_HASH_STALE", "relative_path": row.relative_path, "expected": supplied, "actual": actual})
                continue
            valid.append(row)
        if not valid:
            return None
        chosen = max(valid, key=lambda row: row.mtime_utc)
        decision = chosen.parsed.get("decision") if isinstance(chosen.parsed.get("decision"), dict) else chosen.parsed
        principal = decision.get("principal") if isinstance(decision, dict) else None
        if isinstance(principal, dict):
            principal = principal.get("identity")
        return {"status": chosen.status or chosen.kind.replace("ion", "ed"), "artifact": chosen.public(), "principal": principal, "channel": decision.get("channel") if isinstance(decision, dict) else None}

    def _batch_files(self) -> dict[str, list[dict[str, Any]]]:
        result: dict[str, list[dict[str, Any]]] = {}
        count = 0
        for root in self.config.roots:
            for path in self.inventory._walk(root):
                count += 1
                if count > self.config.max_entries:
                    raise ValueError(f"batch file inventory exceeds max_entries={self.config.max_entries}")
                if path.name not in {"expected-netlist.csv", "REVIEW.md"}:
                    continue
                size = path.stat().st_size
                if size > self.config.max_artifact_bytes:
                    continue
                batch = path.parent.name
                result.setdefault(batch, []).append({
                    "id": hashlib.sha256((root.name + "\0text\0" + path.resolve().relative_to(root.path).as_posix()).encode()).hexdigest(),
                    "root": root.name,
                    "relative_path": path.resolve().relative_to(root.path).as_posix(),
                    "path": str(path.resolve()),
                    "name": path.name,
                    "media_type": "text/csv; charset=utf-8" if path.suffix.lower() == ".csv" else "text/markdown; charset=utf-8",
                    "bytes": size,
                    "sha256": ArtifactInventory._sha(path),
                })
        for files in result.values():
            files.sort(key=lambda value: value["name"])
        return result

    @staticmethod
    def _batch_name(row: IndexedArtifact) -> str:
        name = row.path.name
        return name[:-10] if name.lower().endswith(".plan.json") else row.path.parent.name

    @staticmethod
    def _netlist_diff(plan: dict[str, Any], files: list[dict[str, Any]]) -> dict[str, Any]:
        candidates = [value for value in files if value["name"] == "expected-netlist.csv"]
        if len(candidates) != 1:
            return {"status": "unavailable" if not candidates else "ambiguous", "csv_count": len(candidates)}
        try:
            path = Path(candidates[0]["path"])
            with path.open(newline="", encoding="utf-8-sig") as handle:
                lines = [line for line in handle if line.strip() and not line.lstrip().startswith("#")]
            reader = csv.DictReader(lines)
            if reader.fieldnames != _NETLIST_HEADER:
                raise ValueError("header must be exactly " + ",".join(_NETLIST_HEADER))
            csv_rows = []
            errors = []
            for number, row in enumerate(reader, 2):
                if None in row or any(row.get(field) is None for field in _NETLIST_HEADER):
                    raise ValueError(f"malformed row {number}")
                clean = {field: str(row[field]).strip() for field in _NETLIST_HEADER}
                if any(not clean[field] or clean[field].upper() in {"TBD", "TODO", "UNKNOWN", "?"} for field in _NETLIST_HEADER):
                    errors.append(f"row {number}: empty or unresolved field")
                if not (_PLAIN_NET.fullmatch(clean["net"]) or _OVERBAR_NET.fullmatch(clean["net"])):
                    errors.append(f"row {number}: net is not normative uppercase/plain-or-overbar")
                csv_rows.append((clean["net"], clean["designator"] + "." + clean["pin_number"]))
            embedded = []
            for net in plan.get("expected_netlist") or []:
                if not isinstance(net, dict) or not isinstance(net.get("net"), str) or not isinstance(net.get("members"), list):
                    errors.append("embedded expected_netlist shape invalid")
                    continue
                embedded.extend((net["net"], member) for member in net["members"] if isinstance(member, str) and not member.startswith(("port:", "power:")))
            csv_set, embedded_set = set(csv_rows), set(embedded)
            if len(csv_set) != len(csv_rows):
                errors.append("standalone CSV contains duplicate net/member rows")
            if len(embedded_set) != len(embedded):
                errors.append("embedded plan contains duplicate net/member rows")
            missing = sorted(embedded_set - csv_set)
            extra = sorted(csv_set - embedded_set)
            status = "clean" if not errors and not missing and not extra else "different"
            return {
                "status": status,
                "field_rules": "board,designator,pin_number,pin_name,net,sheet; connectivity projection compares exact net + designator.pin_number",
                "embedded_member_count": len(embedded),
                "standalone_row_count": len(csv_rows),
                "missing_from_csv_count": len(missing),
                "unexpected_in_csv_count": len(extra),
                "missing_from_csv": missing[:100],
                "unexpected_in_csv": extra[:100],
                "errors": errors[:100],
                "csv": {key: value for key, value in candidates[0].items() if key != "path"},
            }
        except (OSError, UnicodeError, csv.Error, ValueError) as exc:
            return {"status": "invalid", "error": str(exc), "csv": {key: value for key, value in candidates[0].items() if key != "path"}}

    def text_file(self, artifact_id: str) -> tuple[bytes, str, str] | None:
        for files in self._batch_files().values():
            for value in files:
                if value["id"] != artifact_id:
                    continue
                path = Path(value["path"])
                payload = path.read_bytes()
                if hashlib.sha256(payload).hexdigest() != value["sha256"]:
                    raise ValueError("batch text file changed during read")
                return payload, value["media_type"], value["sha256"]
        return None


class ProjectStatusReader:
    """Dashboard adapter over hash-bound reports verified by the shared .NET core."""

    def __init__(self, config: OperationsConfig):
        self.inventory = ArtifactInventory(config)

    def read(self) -> dict[str, Any]:
        from .dotnet_core import verify_project_status
        rows, inventory_findings = self.inventory.scan()
        reports: list[dict[str, Any]] = []
        findings = list(inventory_findings)
        for row in (item for item in rows if item.kind == "status"):
            try:
                verified = verify_project_status(row.path)
                value = row.parsed
                reports.append({
                    "artifact": row.public(),
                    "status": value["status"],
                    "content_hash": verified["content_hash"],
                    "project_id": value["canonical"]["project_id"],
                    "summary": value["canonical"]["summary"],
                    "resources": value["canonical"]["resources"],
                    "sync": value["canonical"]["sync"],
                    "caches": value["canonical"]["caches"],
                    "calibrations": value["canonical"]["calibrations"],
                    "native_contact": value.get("advisory", {}).get("native_contact"),
                })
            except (KeyError, RuntimeError, ValueError) as exc:
                findings.append({"code": "PROJECT_STATUS_VERIFY_FAILED", "root": row.root, "relative_path": row.relative_path, "detail": str(exc)[:512]})
        reports.sort(key=lambda value: (str(value["project_id"]).casefold(), str(value["content_hash"])))
        return {
            "schema": "org.etch.operations-project-status", "version": "0.1.0",
            "report_count": len(reports), "reports": reports,
            "integrity_findings": sorted(findings, key=lambda value: (value.get("code", ""), value.get("relative_path", ""))),
            "authority": "shared .NET project-status verifier over bounded evidence; dashboard contains no status domain logic",
        }


class RelayFailure(RuntimeError):
    def __init__(self, code: str, message: str, status: HTTPStatus = HTTPStatus.CONFLICT):
        super().__init__(message)
        self.code = code
        self.status = status


class TopConfirmationStore:
    def __init__(self, ttl_seconds: float = 120.0):
        self.ttl_seconds = ttl_seconds
        self._lock = threading.Lock()
        self._tokens: dict[str, tuple[str, str, float]] = {}

    def issue(self, item_id: str, plan_hash: str) -> dict[str, Any]:
        token = secrets.token_urlsafe(32)
        expires = time.time() + self.ttl_seconds
        with self._lock:
            self._tokens[token] = (item_id, plan_hash, expires)
        return {"confirmation_token": token, "expires_utc": _utc(expires), "plan_hash": plan_hash, "single_use": True}

    def consume(self, token: str, item_id: str, plan_hash: str) -> None:
        with self._lock:
            value = self._tokens.pop(token, None)
        if value is None or value[0] != item_id or value[1] != plan_hash or value[2] < time.time():
            raise RelayFailure("TOP_CONFIRMATION_INVALID", "top-tier confirmation is missing, stale, mismatched, or already used")


class DecisionRelay:
    """Invoke the same typed CLI as every other client; never write decisions."""

    def __init__(self, config: OperationsConfig, inbox: InboxReader, runner: Callable[[list[str], float], subprocess.CompletedProcess[str]] | None = None):
        self.config = config
        self.inbox = inbox
        self.runner = runner or self._run

    @staticmethod
    def _run(command: list[str], timeout: float) -> subprocess.CompletedProcess[str]:
        return subprocess.run(command, capture_output=True, text=True, timeout=timeout, check=False)

    def decide(self, item_id: str, body: dict[str, Any], confirmations: TopConfirmationStore) -> dict[str, Any]:
        relay = self.config.relay
        if relay is None:
            raise RelayFailure("RELAY_DISABLED", "dashboard decision relay is not configured", HTTPStatus.SERVICE_UNAVAILABLE)
        if set(body) - {"action", "expected_plan_hash", "reason", "directive_ref", "confirmation_token"}:
            raise RelayFailure("DECISION_FIELDS_UNKNOWN", "decision request contains unknown fields", HTTPStatus.BAD_REQUEST)
        item = self.inbox.find(item_id)
        if item is None:
            raise RelayFailure("INBOX_ITEM_NOT_FOUND", item_id, HTTPStatus.NOT_FOUND)
        action = body.get("action")
        if action not in {"approve", "reject"}:
            raise RelayFailure("DECISION_ACTION_INVALID", str(action), HTTPStatus.BAD_REQUEST)
        plan_hash = item["plan"]["content_hash"]
        if body.get("expected_plan_hash") != plan_hash:
            raise RelayFailure("PLAN_EXPECTATION_STALE", "decision does not bind the current plan hash")
        if not item["actionable"]:
            raise RelayFailure("INBOX_ITEM_BLOCKED", json.dumps(item["blocking_findings"], separators=(",", ":"))[:1024])
        tier = item["required_tier"]
        directive = body.get("directive_ref")
        if action == "approve" and tier == "top":
            token = body.get("confirmation_token")
            if not isinstance(token, str):
                raise RelayFailure("TOP_CONFIRMATION_REQUIRED", "top-tier approval requires a separate confirmation step")
            confirmations.consume(token, item_id, plan_hash)
            if not isinstance(directive, str) or not directive.strip():
                raise RelayFailure("TOP_TIER_DIRECTIVE_REQUIRED", "top-tier approval requires directive_ref")
        reason = body.get("reason")
        if action == "reject" and (not isinstance(reason, str) or not reason.strip()):
            raise RelayFailure("REJECTION_REASON_REQUIRED", "rejection requires a reason", HTTPStatus.BAD_REQUEST)
        plan_path = item["plan"]["relative_path"]
        source = next(root.path / plan_path for root in self.config.roots if root.name == item["plan"]["root"])
        stem = plan_hash.removeprefix("sha256:")
        review_path = relay.output_root / f"{stem}.review.json"
        review = self._invoke(["review-plan", str(source), "--review", str(review_path)], relay.timeout_seconds)
        if review.get("status") != "reviewable" or review.get("plan_hash") != plan_hash:
            raise RelayFailure("CLI_REVIEW_RESULT_MISMATCH", json.dumps(review, separators=(",", ":"))[:1024], HTTPStatus.BAD_GATEWAY)
        self._verify_sidecar(review_path, "org.etch.plan-review", plan_hash, None)
        suffix = secrets.token_hex(8)
        if action == "approve":
            output = relay.output_root / f"{stem}.{suffix}.approval.json"
            args = ["approve", str(source), "--review", str(review_path), "--approval", str(output), "--tier", tier, "--assertion", relay.assertion_path]
            if directive:
                args += ["--directive-ref", str(directive)]
        else:
            output = relay.output_root / f"{stem}.{suffix}.rejection.json"
            args = ["reject", str(source), "--review", str(review_path), "--rejection", str(output), "--principal", relay.principal, "--channel", "dashboard", "--reason", reason.strip()]
            if directive:
                args += ["--directive-ref", str(directive)]
        result = self._invoke(args, relay.timeout_seconds)
        expected_status = "approved" if action == "approve" else "rejected"
        if result.get("status") != expected_status or result.get("plan_hash") != plan_hash:
            raise RelayFailure("CLI_DECISION_RESULT_MISMATCH", json.dumps(result, separators=(",", ":"))[:1024], HTTPStatus.BAD_GATEWAY)
        self._verify_sidecar(output, "org.etch.plan-approval" if action == "approve" else "org.etch.plan-rejection", plan_hash, relay.principal)
        return {"status": result.get("status"), "action": action, "plan_hash": plan_hash, "tier": tier, "principal": relay.principal, "channel": "dashboard", "sidecar": str(output), "cli_result": result}

    @staticmethod
    def _verify_sidecar(path: Path, schema: str, plan_hash: str, principal: str | None) -> None:
        from .library_state import content_hash
        try:
            value = json.loads(path.read_text(encoding="utf-8-sig"))
        except (OSError, UnicodeError, json.JSONDecodeError) as exc:
            raise RelayFailure("CLI_SIDECAR_MISSING", str(exc), HTTPStatus.BAD_GATEWAY) from exc
        supplied = value.get("content_hash") if isinstance(value, dict) else None
        try:
            actual = content_hash(value)
        except (TypeError, ValueError) as exc:
            raise RelayFailure("CLI_SIDECAR_INVALID", str(exc), HTTPStatus.BAD_GATEWAY) from exc
        if not isinstance(value, dict) or value.get("schema") != schema or value.get("plan_hash") != plan_hash or supplied != actual:
            raise RelayFailure("CLI_SIDECAR_MISMATCH", f"path={path}; schema={value.get('schema') if isinstance(value, dict) else None}; supplied={supplied}; actual={actual}", HTTPStatus.BAD_GATEWAY)
        if principal is not None:
            decision = value.get("decision")
            if not isinstance(decision, dict):
                raise RelayFailure("CLI_SIDECAR_DECISION_MISSING", str(path), HTTPStatus.BAD_GATEWAY)
            try:
                from .approval_contract import verify_decision
                verify_decision(decision)
            except ValueError as exc:
                raise RelayFailure("CLI_SIDECAR_DECISION_INVALID", str(exc), HTTPStatus.BAD_GATEWAY) from exc
            asserted = decision.get("principal")
            if (not isinstance(asserted, dict) or asserted.get("identity") != principal
                    or asserted.get("kind") != "operator" or decision.get("channel") != "dashboard"
                    or decision.get("mode") != "operator-directed" or decision.get("plan_hash") != plan_hash
                    or value.get("decision_hash") != decision.get("content_hash")):
                raise RelayFailure("CLI_SIDECAR_IDENTITY_MISMATCH", str(path), HTTPStatus.BAD_GATEWAY)

    def _invoke(self, arguments: list[str], timeout: float) -> dict[str, Any]:
        command = [
            *python_module_command("etch_for_altium.etch_cli"),
            "--url", self.config.altium_url,
            "--token-file", str(self.config.altium_token_file),
            "--timeout", str(timeout),
            *arguments,
        ]
        try:
            result = self.runner(command, timeout)
        except (OSError, subprocess.TimeoutExpired) as exc:
            raise RelayFailure("CLI_RELAY_FAILED", str(exc), HTTPStatus.BAD_GATEWAY) from exc
        if result.returncode != 0:
            raise RelayFailure("CLI_RELAY_REJECTED", (result.stderr or result.stdout)[-2048:], HTTPStatus.BAD_GATEWAY)
        if len(result.stdout.encode("utf-8")) > 1024 * 1024:
            raise RelayFailure("CLI_RESULT_TOO_LARGE", "typed CLI result exceeded 1 MiB", HTTPStatus.BAD_GATEWAY)
        try:
            value = json.loads(result.stdout)
        except json.JSONDecodeError as exc:
            raise RelayFailure("CLI_RESULT_INVALID", str(exc), HTTPStatus.BAD_GATEWAY) from exc
        if not isinstance(value, dict):
            raise RelayFailure("CLI_RESULT_INVALID", "typed CLI result was not an object", HTTPStatus.BAD_GATEWAY)
        return value


_INDEX_HTML = """<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>etch Operations</title><style>
:root{color-scheme:dark;font:14px system-ui,sans-serif;background:#101318;color:#e7edf5}*{box-sizing:border-box}body{margin:0}header{padding:16px 24px;border-bottom:1px solid #2d3540;display:flex;gap:24px;align-items:center}h1{font-size:18px;margin:0}nav{display:flex;gap:8px}button{background:#273140;color:#e7edf5;border:1px solid #465366;border-radius:6px;padding:7px 12px;cursor:pointer}button.primary{background:#246b3b}button.danger{background:#762d32}button:disabled{opacity:.45;cursor:not-allowed}main{padding:24px}.tab[hidden]{display:none}.cards{display:grid;grid-template-columns:repeat(4,minmax(140px,1fr));gap:12px;margin-bottom:20px}.card,table,.batch{background:#171c23;border:1px solid #2d3540;border-radius:8px}.card{padding:14px}.label{color:#9badc2;font-size:12px}.value{font-size:20px;margin-top:6px}table{width:100%;border-collapse:collapse;overflow:hidden}th,td{text-align:left;padding:10px;border-bottom:1px solid #2d3540}th{color:#9badc2}.ok{color:#7bd88f}.bad{color:#ff7b72}.muted{color:#9badc2}code,pre{font-size:12px}.batch{padding:16px;margin:0 0 16px}.batch h2{font-size:16px;margin:0 0 6px}.meta{display:flex;gap:14px;flex-wrap:wrap;color:#9badc2}.captures{display:grid;grid-template-columns:1fr 1fr;gap:12px;margin:14px 0}.captures figure{margin:0;background:#0c0f13;border:1px solid #2d3540}.captures img{display:block;width:100%;height:360px;object-fit:contain;background:#fff}.captures figcaption{padding:8px}.actions{display:flex;gap:8px;margin-top:12px}.findings{color:#ff9a92}pre{white-space:pre-wrap;max-height:260px;overflow:auto;background:#0c0f13;padding:10px}.text-files a{color:#9ecbff;margin-right:12px}footer{padding:18px 24px;color:#77879a}@media(max-width:900px){.cards,.captures{grid-template-columns:1fr 1fr}.captures img{height:260px}}@media(max-width:600px){.cards,.captures{grid-template-columns:1fr}}
</style></head><body><header><h1>etch Operations</h1><nav><button data-tab="inbox">Inbox</button><button data-tab="status">Status</button><button data-tab="history">History</button><button data-tab="cross-probe">Cross-probe</button><button data-tab="fleet">Fleet</button></nav></header><main>
<section id="inbox-tab" class="tab"><div class="cards"><div class="card"><div class="label">Pending</div><div class="value" id="pending">…</div></div><div class="card"><div class="label">Blocked</div><div class="value" id="blocked">…</div></div><div class="card"><div class="label">sch-layout folders</div><div class="value" id="serve-only">…</div></div><div class="card"><div class="label">Decision principal</div><div class="value" id="principal">…</div></div></div><div id="operator-attention"></div><div id="inbox"></div></section>
<section id="history-tab" class="tab" hidden><article class="batch"><h2>Release comparison</h2><div class="actions"><select id="history-before"></select><span>→</span><select id="history-after"></select><button id="history-load">Compare</button></div><div id="history-result"></div></article></section>
<section id="cross-probe-tab" class="tab" hidden><article class="batch"><h2>Sync cross-probe evidence</h2><p class="muted">Exact hash-bound semantic resolution; captures are ancillary.</p><div id="cross-probe"></div></article></section>
<section id="status-tab" class="tab" hidden><article class="batch"><h2>Project drift status</h2><p class="muted">Hash-bound shared-.NET composition; native contact is stated per report.</p><div id="project-status"></div></article></section>
<section id="fleet-tab" class="tab" hidden><div class="cards"><div class="card"><div class="label">Altium</div><div class="value" id="altium">…</div></div><div class="card"><div class="label">Worker generation</div><div class="value" id="worker">…</div></div><div class="card"><div class="label">Managed documents</div><div class="value" id="documents">…</div></div><div class="card"><div class="label">Evidence findings</div><div class="value" id="findings">…</div></div></div><table><thead><tr><th>Kind</th><th>Document</th><th>State</th><th>Mirror age</th><th>Native hash</th><th>Last pull</th><th>Last apply</th></tr></thead><tbody id="fleet"></tbody></table></section>
</main><footer>Every view is read on request. Captures are native and hash-bound. Decisions execute the typed etch CLI; this server never renders or applies design content.</footer><script>
const esc=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const api=async(path,options={})=>{const r=await fetch(path,{cache:'no-store',...options});const t=await r.text();let d;try{d=JSON.parse(t)}catch{d={error:{message:t}}}if(!r.ok)throw new Error(d.error?.code+': '+d.error?.message);return d};
async function loadFleet(){const d=await api('/api/v1/fleet');document.querySelector('#altium').innerHTML=d.altium.ready?'<span class="ok">ready</span>':d.altium.reachable?'<span class="bad">busy</span>':'<span class="bad">offline</span>';document.querySelector('#worker').textContent=d.worker.generation??'—';document.querySelector('#documents').textContent=d.document_count;document.querySelector('#findings').textContent=d.evidence.integrity_findings.length+d.freshness_findings.length+(d.operator_attention||[]).length;document.querySelector('#fleet').innerHTML=d.documents.map(x=>`<tr><td>${esc(x.kind)}</td><td><code>${esc(x.path)}</code></td><td class="${['fresh','self-write-suppressed'].includes(x.state)?'ok':'bad'}">${esc(x.state)}</td><td>${x.mirror_age_seconds==null?'—':esc(x.mirror_age_seconds+' s')}</td><td><code>${esc((x.current_native_sha256||x.native_sha256||'').slice(0,12))}</code></td><td>${esc(x.last_pull_receipt||'—')}</td><td>${esc(x.last_apply_receipt?.relative_path||'—')}</td></tr>`).join('')}
function itemHtml(x){const caps=x.captures.map(c=>`<figure><img loading="lazy" src="/api/v1/artifacts/${esc(c.id)}"><figcaption>${esc(c.role)}${c.view?' · '+esc(c.view):''} · <code>${esc(c.sha256.slice(0,12))}</code></figcaption></figure>`).join('');const files=x.text_files.map(f=>`<a href="/api/v1/inbox-files/${esc(f.id)}" target="_blank">${esc(f.name)}</a>`).join('');const findings=x.blocking_findings.length?`<div class="findings"><strong>Blocked:</strong><pre>${esc(JSON.stringify(x.blocking_findings,null,2))}</pre></div>`:'';const controls=x.actionable?`<div class="actions"><button class="primary" data-action="approve" data-id="${x.id}" data-hash="${esc(x.plan.content_hash)}" data-tier="${esc(x.required_tier)}">Approve ${esc(x.required_tier)}</button><button class="danger" data-action="reject" data-id="${x.id}" data-hash="${esc(x.plan.content_hash)}">Reject</button></div>`:'';return `<article class="batch"><h2>${esc(x.batch)}</h2><div class="meta"><span>${esc(x.kind)}</span><span class="${x.status==='pending'?'ok':x.status==='blocked'?'bad':'muted'}">${esc(x.status)}</span><code>${esc(x.plan.content_hash)}</code></div><div class="text-files">${files}</div>${findings}<div class="captures">${caps}</div><details><summary>Semantic diff</summary><pre>${esc(JSON.stringify(x.semantic_diff,null,2))}</pre></details>${controls}</article>`}
async function loadInbox(){const d=await api('/api/v1/inbox');document.querySelector('#pending').textContent=d.pending_count;document.querySelector('#blocked').textContent=d.blocked_count;document.querySelector('#serve-only').textContent=d.serve_only_count;document.querySelector('#principal').textContent=d.principal?d.principal+' via dashboard':'relay disabled';document.querySelector('#operator-attention').innerHTML=(d.operator_attention||[]).map(x=>`<article class="batch findings"><h2>Operator attention</h2><pre>${esc(JSON.stringify(x,null,2))}</pre></article>`).join('');document.querySelector('#inbox').innerHTML=d.items.map(itemHtml).join('')||'<p class="muted">No inbox batches.</p>';document.querySelectorAll('[data-action]').forEach(b=>b.addEventListener('click',decide))}
async function loadHistory(){const d=await api('/api/v1/history');const options=d.releases.map(x=>`<option value="${esc(x.id)}">${esc(x.release_id)}</option>`).join('');document.querySelector('#history-before').innerHTML=options;document.querySelector('#history-after').innerHTML=options;if(d.releases.length>1){document.querySelector('#history-before').selectedIndex=d.releases.length-2;document.querySelector('#history-after').selectedIndex=d.releases.length-1}else document.querySelector('#history-result').innerHTML='<p class="muted">At least two cached native release snapshots are required.</p>'}
async function compareHistory(){const before=document.querySelector('#history-before').value,after=document.querySelector('#history-after').value;if(!before||!after)return;const d=await api(`/api/v1/history?before=${encodeURIComponent(before)}&after=${encodeURIComponent(after)}`);document.querySelector('#history-result').innerHTML=`<div class="meta"><span class="${d.status==='clean'?'ok':'bad'}">${esc(d.status)}</span><code>${esc(d.content_hash)}</code></div><details open><summary>Release notes</summary><pre>${esc(d.release_notes_markdown)}</pre></details><details><summary>Semantic diff</summary><pre>${esc(JSON.stringify(d.semantic_diff,null,2))}</pre></details><details><summary>Net blame</summary><pre>${esc(JSON.stringify(d.net_blame,null,2))}</pre></details><details><summary>Lineage and native captures</summary><pre>${esc(JSON.stringify({lineage:d.lineage,native_captures:d.native_captures},null,2))}</pre></details>`}
async function loadCrossProbe(){const d=await api('/api/v1/artifacts?kind=cross-probe');const rows=await Promise.all(d.artifacts.map(async x=>({meta:x,value:await api('/api/v1/artifacts/'+x.id)})));document.querySelector('#cross-probe').innerHTML=rows.map(x=>`<article class="batch"><div class="meta"><span class="${x.value.canonical?.resolution_status==='resolved'?'ok':'bad'}">${esc(x.value.canonical?.resolution_status)}</span><code>${esc(x.value.content_hash)}</code><span>${esc(x.meta.relative_path)}</span></div><pre>${esc(JSON.stringify(x.value.canonical,null,2))}</pre></article>`).join('')||'<p class="muted">No cross-probe receipts.</p>'}
async function loadStatus(){const d=await api('/api/v1/status');document.querySelector('#project-status').innerHTML=d.reports.map(x=>`<article class="batch"><div class="meta"><strong>${esc(x.project_id)}</strong><span class="${x.status==='clean'?'ok':'bad'}">${esc(x.status)}</span><code>${esc(x.content_hash)}</code></div><pre>${esc(JSON.stringify({summary:x.summary,resources:x.resources,sync:x.sync,caches:x.caches,calibrations:x.calibrations,native_contact:x.native_contact},null,2))}</pre></article>`).join('')||'<p class="muted">No project-status reports.</p>'}
async function decide(e){const b=e.currentTarget,action=b.dataset.action,id=b.dataset.id,hash=b.dataset.hash,tier=b.dataset.tier;let payload={action,expected_plan_hash:hash};if(action==='reject'){const reason=prompt('Reason for rejection');if(!reason)return;payload.reason=reason}else if(tier==='top'){if(!confirm('Confirm this TOP-tier approval as the configured operator principal. Continue?'))return;const challenge=await api(`/api/v1/inbox/${id}/confirm-top`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expected_plan_hash:hash})});const directive=prompt('Authorizing operator directive reference');if(!directive)return;payload.confirmation_token=challenge.confirmation_token;payload.directive_ref=directive}else if(!confirm(`Approve this ${tier} plan?`))return;b.disabled=true;try{await api(`/api/v1/inbox/${id}/decision`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload)});await loadInbox()}catch(err){alert(err.message);b.disabled=false}}
document.querySelector('#history-load').addEventListener('click',compareHistory);document.querySelectorAll('[data-tab]').forEach(b=>b.addEventListener('click',()=>{document.querySelectorAll('.tab').forEach(s=>s.hidden=s.id!==b.dataset.tab+'-tab');if(b.dataset.tab==='fleet')loadFleet();else if(b.dataset.tab==='status')loadStatus();else if(b.dataset.tab==='history')loadHistory();else if(b.dataset.tab==='cross-probe')loadCrossProbe();else loadInbox()}));
loadInbox().catch(e=>{document.querySelector('#inbox').innerHTML=`<p class="bad">${esc(e.message)}</p>`});
</script></body></html>"""


class OperationsApplication:
    """Pure request router so policy can be tested without opening a socket."""

    def __init__(self, config: OperationsConfig, bridge_factory: Callable[[], ManagedBridge] | None = None,
                 relay_runner: Callable[[list[str], float], subprocess.CompletedProcess[str]] | None = None):
        self.config = config
        self.inventory = ArtifactInventory(config)
        self.fleet_reader = FleetReader(config, bridge_factory)
        self.status_reader = ProjectStatusReader(config)
        self.inbox_reader = InboxReader(config)
        from .operations_history import HistoryReader
        self.history_reader = HistoryReader(config)
        self.relay = DecisionRelay(config, self.inbox_reader, relay_runner)
        self.confirmations = TopConfirmationStore()

    def dispatch(self, method: str, target: str, client_ip: str, body: bytes = b"",
                 content_type: str | None = None) -> tuple[HTTPStatus, bytes, str, dict[str, str]]:
        if not is_loopback(client_ip):
            return self._json(HTTPStatus.FORBIDDEN, "LOOPBACK_REQUIRED", "remote clients are rejected")
        route = urlparse(target)
        top_match = re.fullmatch(r"/api/v1/inbox/([0-9a-f]{64})/confirm-top", route.path)
        decision_match = re.fullmatch(r"/api/v1/inbox/([0-9a-f]{64})/decision", route.path)
        if method == "POST" and (top_match or decision_match):
            if content_type is not None and content_type.split(";", 1)[0].strip().lower() != "application/json":
                return self._json(HTTPStatus.UNSUPPORTED_MEDIA_TYPE, "JSON_CONTENT_TYPE_REQUIRED", "decision requests require application/json")
            try:
                value = json.loads(body or b"{}")
                if not isinstance(value, dict):
                    raise ValueError("request JSON must be an object")
                item_id = (top_match or decision_match).group(1)  # type: ignore[union-attr]
                if top_match:
                    if set(value) != {"expected_plan_hash"}:
                        raise RelayFailure("TOP_CONFIRM_FIELDS_INVALID", "top confirmation requires exactly expected_plan_hash", HTTPStatus.BAD_REQUEST)
                    item = self.inbox_reader.find(item_id)
                    if item is None:
                        raise RelayFailure("INBOX_ITEM_NOT_FOUND", item_id, HTTPStatus.NOT_FOUND)
                    if not item["actionable"] or item["required_tier"] != "top" or value["expected_plan_hash"] != item["plan"]["content_hash"]:
                        raise RelayFailure("TOP_CONFIRMATION_BLOCKED", "item is stale, blocked, non-top-tier, or hash-mismatched")
                    return self._value(HTTPStatus.OK, self.confirmations.issue(item_id, item["plan"]["content_hash"]))
                return self._value(HTTPStatus.OK, self.relay.decide(item_id, value, self.confirmations))
            except (json.JSONDecodeError, UnicodeError, ValueError) as exc:
                return self._json(HTTPStatus.BAD_REQUEST, "REQUEST_JSON_INVALID", str(exc)[:512])
            except RelayFailure as exc:
                return self._json(exc.status, exc.code, str(exc)[:2048])
        if method != "GET":
            status, payload, media_type, headers = self._json(HTTPStatus.METHOD_NOT_ALLOWED, "ROUTE_METHOD_NOT_ALLOWED", "this route does not accept the supplied method")
            headers["Allow"] = "GET"
            return status, payload, media_type, headers
        if route.path == "/":
            return HTTPStatus.OK, _INDEX_HTML.encode(), "text/html; charset=utf-8", {}
        if route.path == "/api/v1/health":
            return self._value(HTTPStatus.OK, {"schema": "org.etch.operations-server-health", "version": "1.0.0", "status": "ok", "bind": self.config.bind, "port": self.config.port, "read_only_evidence": True, "decision_relay": self.config.relay is not None, "direct_design_writes": False, "watcher": False})
        if route.path == "/api/v1/fleet":
            return self._value(HTTPStatus.OK, self.fleet_reader.read())
        if route.path == "/api/v1/status":
            return self._value(HTTPStatus.OK, self.status_reader.read())
        if route.path == "/api/v1/inbox":
            value = self.inbox_reader.read()
            fleet = self.fleet_reader.read()
            attention = fleet.get("operator_attention", []) if isinstance(fleet, dict) else []
            return self._value(HTTPStatus.OK, {
                **value,
                "operator_attention": attention,
                "operator_attention_count": len(attention),
            })
        if route.path == "/api/v1/history":
            query = parse_qs(route.query)
            before, after = query.get("before", []), query.get("after", [])
            try:
                if not before and not after:
                    return self._value(HTTPStatus.OK, self.history_reader.catalog())
                if len(before) != 1 or len(after) != 1:
                    return self._json(HTTPStatus.BAD_REQUEST, "HISTORY_RELEASE_PAIR_REQUIRED", "history comparison requires exactly one before and after release")
                return self._value(HTTPStatus.OK, self.history_reader.compare(before[0], after[0]))
            except ValueError as exc:
                return self._json(HTTPStatus.CONFLICT, "HISTORY_DERIVATION_FAILED", str(exc)[:2048])
        text_prefix = "/api/v1/inbox-files/"
        if route.path.startswith(text_prefix):
            artifact_id = route.path[len(text_prefix):]
            if not re.fullmatch(r"[0-9a-f]{64}", artifact_id):
                return self._json(HTTPStatus.BAD_REQUEST, "INBOX_FILE_ID_INVALID", artifact_id[:128])
            value = self.inbox_reader.text_file(artifact_id)
            if value is None:
                return self._json(HTTPStatus.NOT_FOUND, "INBOX_FILE_NOT_FOUND", artifact_id)
            payload, media_type, digest = value
            return HTTPStatus.OK, payload, media_type, {"ETag": '"sha256:' + digest + '"', "X-Etch-Sha256": digest}
        if route.path == "/api/v1/artifacts":
            kind = parse_qs(route.query).get("kind", [None])[0]
            if kind not in {None, "plan", "receipt", "digest", "capture", "snapshot", "review", "approval", "rejection", "cross-probe", "status"}:
                return self._json(HTTPStatus.BAD_REQUEST, "ARTIFACT_KIND_INVALID", str(kind))
            rows, findings = self.inventory.scan()
            selected = [row.public() for row in rows if kind is None or row.kind == kind]
            return self._value(HTTPStatus.OK, {"schema": "org.etch.operations-artifact-index", "version": "1.0.0", "generated_utc": _utc(), "kind": kind, "count": len(selected), "artifacts": selected, "integrity_findings": findings})
        prefix = "/api/v1/artifacts/"
        if route.path.startswith(prefix):
            artifact_id = route.path[len(prefix):]
            if not re.fullmatch(r"[0-9a-f]{64}", artifact_id):
                return self._json(HTTPStatus.BAD_REQUEST, "ARTIFACT_ID_INVALID", artifact_id[:128])
            row = self.inventory.by_id(artifact_id)
            if row is None:
                return self._json(HTTPStatus.NOT_FOUND, "ARTIFACT_NOT_FOUND", artifact_id)
            limit = self.config.max_json_bytes if row.kind != "capture" else self.config.max_artifact_bytes
            if row.size > limit:
                return self._json(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, "ARTIFACT_SIZE_LIMIT", str(row.size))
            payload = row.path.read_bytes()
            if hashlib.sha256(payload).hexdigest() != row.sha256:
                return self._json(HTTPStatus.CONFLICT, "ARTIFACT_CHANGED_DURING_READ", artifact_id)
            return HTTPStatus.OK, payload, row.media_type, {"ETag": '"sha256:' + row.sha256 + '"', "X-Etch-Sha256": row.sha256}
        return self._json(HTTPStatus.NOT_FOUND, "ROUTE_NOT_FOUND", route.path[:256])

    @staticmethod
    def _value(status: HTTPStatus, value: Any) -> tuple[HTTPStatus, bytes, str, dict[str, str]]:
        return status, json.dumps(value, ensure_ascii=False, separators=(",", ":"), default=str).encode(), "application/json; charset=utf-8", {}

    @classmethod
    def _json(cls, status: HTTPStatus, code: str, message: str) -> tuple[HTTPStatus, bytes, str, dict[str, str]]:
        return cls._value(status, {"error": {"code": code, "message": message}})


class OperationsHttpServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = False

    def __init__(self, config: OperationsConfig, bridge_factory: Callable[[], ManagedBridge] | None = None,
                 relay_runner: Callable[[list[str], float], subprocess.CompletedProcess[str]] | None = None):
        self.config = config
        self.app = OperationsApplication(config, bridge_factory, relay_runner)
        super().__init__((config.bind, config.port), OperationsHandler)


class OperationsHandler(BaseHTTPRequestHandler):
    server: OperationsHttpServer
    protocol_version = "HTTP/1.1"

    def do_GET(self) -> None:  # noqa: N802
        self._dispatch("GET")

    def do_POST(self) -> None:  # noqa: N802
        self._dispatch("POST")

    def do_PUT(self) -> None:  # noqa: N802
        self._dispatch("PUT")

    def do_PATCH(self) -> None:  # noqa: N802
        self._dispatch("PATCH")

    def do_DELETE(self) -> None:  # noqa: N802
        self._dispatch("DELETE")

    def _dispatch(self, method: str) -> None:
        try:
            body = b""
            content_type = self.headers.get("Content-Type")
            if method == "POST":
                if self.headers.get("Transfer-Encoding"):
                    raise ValueError("chunked decision requests are not accepted")
                raw_length = self.headers.get("Content-Length")
                if raw_length is None or not raw_length.isdigit():
                    raise ValueError("decision request requires Content-Length")
                length = int(raw_length)
                if length > 32 * 1024:
                    status, payload, media_type, extra = OperationsApplication._json(HTTPStatus.REQUEST_ENTITY_TOO_LARGE, "REQUEST_BODY_TOO_LARGE", str(length))
                    self._bytes(status, payload, media_type, extra)
                    return
                body = self.rfile.read(length)
                if len(body) != length:
                    raise ValueError("decision request body ended early")
            status, payload, media_type, extra = self.server.app.dispatch(method, self.path, self.client_address[0], body, content_type)
        except (OSError, ValueError, json.JSONDecodeError) as exc:
            status, payload, media_type, extra = OperationsApplication._json(HTTPStatus.CONFLICT, "EVIDENCE_READ_FAILED", str(exc)[:512])
        self._bytes(status, payload, media_type, extra)

    def _bytes(self, status: HTTPStatus, payload: bytes, media_type: str, extra: dict[str, str] | None = None) -> None:
        self.send_response(status)
        headers = {
            "Content-Type": media_type,
            "Content-Length": str(len(payload)),
            "Cache-Control": "no-store",
            "Content-Security-Policy": "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'",
            "Cross-Origin-Resource-Policy": "same-origin",
            "Referrer-Policy": "no-referrer",
            "X-Content-Type-Options": "nosniff",
            "X-Frame-Options": "DENY",
        }
        headers.update(extra or {})
        for key, value in headers.items():
            self.send_header(key, value)
        self.end_headers()
        self.wfile.write(payload)

    def log_message(self, format: str, *args: Any) -> None:
        return


def serve(config: OperationsConfig, bridge_factory: Callable[[], ManagedBridge] | None = None,
          relay_runner: Callable[[list[str], float], subprocess.CompletedProcess[str]] | None = None) -> None:
    server = OperationsHttpServer(config, bridge_factory, relay_runner)
    try:
        server.serve_forever(poll_interval=0.25)
    finally:
        server.server_close()

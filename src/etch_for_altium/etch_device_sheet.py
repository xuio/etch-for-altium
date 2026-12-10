"""Device sheets (U04): list a project's device-sheet folders and sheets, plan and apply a device-sheet symbol.

A device sheet is an ordinary SchDoc kept in a device-sheet folder (project options ``[DeviceSheetFolderN]`` in the
PrjPcb, or Preferences > Data Management > Device Sheets). A schematic references it through a sheet symbol whose
file name is the device sheet's file name and whose symbol type is ``eSheetSymbolType_DeviceSheet`` (AD26 SDK
``SCH.ISch_SheetSymbol.SetState_SymbolType`` / ``SCH.TSheetSymbolType``); the sheet itself stays read-only and is
never added to the project. Placement goes through the hash-bound ``schematic.block.apply`` (mode ``device-sheet``).
Workspace/vault device sheets (``eSheetSymbolType_DesignItem``) need a sign-in and are not driven.
"""

from __future__ import annotations

import hashlib
import json
import os
import re
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

PLAN_SCHEMA = "org.etch.device-sheet-plan"
VERSION = "1.0.0"
_SECTION = re.compile(r"^\[(DeviceSheetFolder\d+|Document\d+)\]\s*$", re.IGNORECASE)
_SHA = re.compile(r"^[0-9a-f]{64}$")


class DeviceSheetError(ValueError):
    """A device-sheet request that cannot be listed, planned or applied; ``code`` names the reason."""

    def __init__(self, code: str, message: str, **details: Any):
        super().__init__(f"{code}: {message}")
        self.code, self.details = code, details


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _canonical(value: Any) -> str:
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def _host_absolute(reference: str) -> bool:
    return PureWindowsPath(reference).is_absolute() and os.name != "nt"


def _local(base: Path, reference: str, host_map: dict[str, str] | None = None) -> Path | None:
    """Local path of a PrjPcb reference; ``None`` for an absolute host (Windows) path no ``host_map`` prefix covers.

    Altium writes ``[DeviceSheetFolderN] Path`` as an absolute host path; off Windows such a path is never resolved
    against the current directory: it maps through the longest matching ``host_map`` prefix (case-free) or stays host-only.
    """
    if _host_absolute(reference):
        parts = [part.casefold() for part in PureWindowsPath(reference).parts]
        best: tuple[int, Path] | None = None
        for host, local in (host_map or {}).items():
            prefix = [part.casefold() for part in PureWindowsPath(host).parts]
            if parts[:len(prefix)] == prefix and (best is None or len(prefix) > best[0]):
                best = (len(prefix), Path(local))
        if best is None:
            return None
        return best[1].joinpath(*PureWindowsPath(reference).parts[best[0]:]).resolve()
    if PureWindowsPath(reference).is_absolute() or Path(reference).is_absolute():
        return Path(reference)
    parts = PureWindowsPath(reference).parts if "\\" in reference else Path(reference).parts
    return base.joinpath(*parts).resolve()


def project_sections(project: Path) -> dict[str, dict[str, str]]:
    """The ``[DeviceSheetFolderN]`` and ``[DocumentN]`` sections of a PrjPcb (text read; the file is never written)."""
    if not project.is_file():
        raise DeviceSheetError("DEVICE_SHEET_PROJECT_NOT_FOUND", f"no project file at {project}", project=str(project))
    sections: dict[str, dict[str, str]] = {}
    current: dict[str, str] | None = None
    for line in project.read_text(encoding="utf-8-sig", errors="replace").splitlines():
        match = _SECTION.match(line.strip())
        if match:
            current = sections.setdefault(match.group(1), {})
        elif line.startswith("["):
            current = None
        elif current is not None and "=" in line:
            key, _, value = line.partition("=")
            current[key.strip()] = value.strip()
    return sections


def list_sheets(project: Path, *, host_map: dict[str, str] | None = None) -> dict:
    """Device-sheet folders of the project (in project order) and every SchDoc they hold, with lower-case sha256."""
    project = Path(project).resolve()
    sections = project_sections(project)
    folders, sheets = [], []
    for key in sorted((k for k in sections if k.lower().startswith("devicesheetfolder")), key=lambda k: int(k[17:])):
        reference = sections[key].get("Path", "")
        subfolders = sections[key].get("IncludeSubFolders", "0").strip() == "1"
        folder = _local(project.parent, reference, host_map)
        folders.append({"source": key, "path": reference, "include_subfolders": subfolders, "host_only": folder is None,
                        "exists": folder is not None and folder.is_dir()})
        if folder is None or not folder.is_dir():
            continue
        found = folder.rglob("*") if subfolders else folder.glob("*")
        for item in sorted(found):
            if item.is_file() and item.suffix.lower() == ".schdoc":
                sheets.append({"name": item.name, "folder": key, "path": str(item), "sha256": _sha256(item)})
    documents = {_local(project.parent, v.get("DocumentPath", ""), host_map) for k, v in sections.items()
                 if k.lower().startswith("document") and v.get("DocumentPath")}
    for sheet in sheets:
        sheet["in_project"] = Path(sheet["path"]) in documents
    return {"project": str(project), "folders": folders, "sheets": sheets}


def plan(project: Path, *, sheet: str, target: str, target_sha256: str, at_nm: list[int], size_nm: list[int],
         stable_id: str, name: str | None = None, host_map: dict[str, str] | None = None) -> dict:
    """A sealed plan placing one device-sheet symbol on ``target`` (bound to its sha256 and the sheet's sha256)."""
    if not _SHA.match(target_sha256 or ""):
        raise DeviceSheetError("DEVICE_SHEET_HASH_INVALID", "target sha256 must be 64 lower-case hex digits",
                               target_sha256=target_sha256)
    if len(at_nm) != 2 or len(size_nm) != 2 or min(size_nm) <= 0:
        raise DeviceSheetError("DEVICE_SHEET_GEOMETRY_INVALID", "at_nm is [x,y]; size_nm is [w,h] > 0",
                               at_nm=at_nm, size_nm=size_nm)
    listing = list_sheets(project, host_map=host_map)
    matches = [item for item in listing["sheets"] if item["name"].lower() == sheet.lower()]
    unmapped = [f["path"] for f in listing["folders"] if f["host_only"]]
    if not matches and unmapped:
        raise DeviceSheetError("DEVICE_SHEET_HOST_PATH_UNMAPPED", f"{sheet} not found; device-sheet folders on the host "
                               "need --host-map HOST=LOCAL to be read here", sheet=sheet, unmapped=unmapped)
    if not matches:
        raise DeviceSheetError("DEVICE_SHEET_NOT_FOUND", f"{sheet} is in no device-sheet folder of the project",
                               sheet=sheet, folders=[f["path"] for f in listing["folders"]])
    if len({item["sha256"] for item in matches}) > 1:
        raise DeviceSheetError("DEVICE_SHEET_AMBIGUOUS", f"{sheet} exists with different content in several folders",
                               sheet=sheet, paths=[item["path"] for item in matches])
    chosen = matches[0]
    if chosen["in_project"]:
        raise DeviceSheetError("DEVICE_SHEET_IN_PROJECT", f"{sheet} is a project document; a device sheet stays a "
                               "read-only reference outside the project", sheet=sheet, path=chosen["path"])
    instance = {"stable_id": stable_id, "mode": "device-sheet", "name": name or Path(chosen["name"]).stem,
                "file_name": chosen["name"], "at_nm": [int(v) for v in at_nm], "size_nm": [int(v) for v in size_nm]}
    body = {"schema": PLAN_SCHEMA, "version": VERSION, "project": listing["project"],
            "sheet": {"name": chosen["name"], "folder": chosen["folder"], "sha256": chosen["sha256"]},
            "target": {"path": target, "sha256": target_sha256}, "instance": instance}
    if host_map:
        body["host_map"] = dict(host_map)
    body["plan_sha256"] = hashlib.sha256(_canonical(body).encode()).hexdigest()
    return body


def check(plan_doc: dict, *, receipt: str, current_sha256: str, if_hash: str | None = None) -> dict:
    """Refuse a tampered, unconfirmed or stale plan; return the ``schematic.block.apply`` parameters."""
    if plan_doc.get("schema") != PLAN_SCHEMA:
        raise DeviceSheetError("DEVICE_SHEET_PLAN_SCHEMA", "not a device-sheet plan", schema=plan_doc.get("schema"))
    body = {k: v for k, v in plan_doc.items() if k != "plan_sha256"}
    sealed = hashlib.sha256(_canonical(body).encode()).hexdigest()
    if sealed != plan_doc.get("plan_sha256"):
        raise DeviceSheetError("DEVICE_SHEET_PLAN_HASH_MISMATCH", "plan was edited after planning",
                               expected=plan_doc.get("plan_sha256"), actual=sealed)
    if receipt != sealed:
        raise DeviceSheetError("DEVICE_SHEET_RECEIPT_MISMATCH", "receipt is not this plan's plan_sha256",
                               expected=sealed, receipt=receipt)
    bound = plan_doc["target"]["sha256"]
    if if_hash is not None and if_hash.lower() != bound:
        raise DeviceSheetError("DEVICE_SHEET_IF_HASH_MISMATCH", "if_hash differs from the plan's target hash",
                               expected=bound, if_hash=if_hash)
    if (current_sha256 or "").lower() != bound:
        raise DeviceSheetError("DEVICE_SHEET_PLAN_STALE", "target SchDoc changed after planning",
                               expected=bound, actual_sha256=current_sha256)
    sheets = [s for s in list_sheets(Path(plan_doc["project"]), host_map=plan_doc.get("host_map"))["sheets"]
              if s["name"].lower() == plan_doc["sheet"]["name"].lower()]
    if not sheets or any(s["sha256"] != plan_doc["sheet"]["sha256"] for s in sheets):
        raise DeviceSheetError("DEVICE_SHEET_CHANGED", "the device sheet changed or vanished after planning",
                               expected=plan_doc["sheet"]["sha256"], actual=[s["sha256"] for s in sheets])
    return {"path": plan_doc["target"]["path"], "expected_sha256": bound, "instances": [plan_doc["instance"]]}


def apply(bridge: Any, plan_doc: dict, *, receipt: str, current_sha256: Callable[[], str],
          if_hash: str | None = None, dry_run: bool = False) -> dict:
    params = check(plan_doc, receipt=receipt, current_sha256=current_sha256(), if_hash=if_hash)
    if dry_run:
        return {"status": "dry-run", "plan_sha256": receipt, "call": "schematic.block.apply", "params": params}
    result = bridge.call("schematic.block.apply", params)
    return {"status": "applied", "plan_sha256": receipt, "result": result}

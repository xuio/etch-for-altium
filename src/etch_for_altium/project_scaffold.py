from __future__ import annotations

"""Hash-bound project scaffolding plan. Native apply copies a trusted template or, without one, lets Altium create the
document (its own new-document route); etch never fabricates Altium binaries."""

from pathlib import Path
from typing import Any

from .etch_policy import load_policy, sheet_format
from .library_form import FormError, length_to_nm
from .library_state import content_hash
from .schematic_state import load, snap_wire_grid

SCHEMA = "org.etch.project-scaffold"
PLAN_SCHEMA = "org.etch.project-scaffold-plan"
VERSION = "1.0.0"
APPROVAL_CLASS = "scaffolding"


def plan_scaffold(
    desired: dict[str, Any],
    destination: str | Path,
    *,
    policy: dict[str, Any] | None = None,
    observed: dict[str, Any] | None = None,
) -> dict[str, Any]:
    if desired.get("schema") != SCHEMA or desired.get("version") != VERSION:
        raise ValueError("desired must be org.etch.project-scaffold 1.0.0")
    desired = expand(desired)
    policy = policy or load_policy()
    filled = _fill(desired, policy)
    _validate_hierarchy(filled)
    dest = Path(destination)
    operations: list[dict[str, Any]] = []
    if observed and observed.get("desired_hash") == content_hash(filled) and _destination_present(dest, filled):
        action = "preserve"
        reason = "destination already matches the applied scaffold"
    else:
        action = "create"
        reason = "empty destination; copy trusted templates and apply policy sheet format"
        operations.append({"action": "create-project", "name": filled["project"]["name"], "reason": reason})
        for document in filled["documents"]:
            kind = document["kind"]
            if kind == "schdoc":
                fmt = sheet_format(policy, document.get("document_options"))
                operations.append({
                    "action": "create-sheet",
                    "id": document["id"],
                    "file": document["file"],
                    "template": document.get("template"),
                    "sheet": fmt,
                    "reason": reason,
                })
                for block in document.get("sheet_blocks") or []:
                    operations.append({
                        "action": "create-sheet-symbol",
                        "sheet": document["file"],
                        "name": block["name"],
                        "file_name": block["file_name"],
                        "entry_count": len(block.get("entries") or []),
                        "reason": "hierarchical sheet symbol with entries",
                    })
            elif kind == "pcbdoc":
                vertices = document.get("vertices_nm")
                if not isinstance(vertices, list) or len(vertices) < 4 or vertices[0] != vertices[-1]:
                    raise ValueError(f"pcbdoc {document['id']} requires a closed board-outline vertices_nm ring")
                operations.append({
                    "action": "create-pcb",
                    "id": document["id"],
                    "file": document["file"],
                    "template": document.get("template"),
                    "vertices_nm": vertices,
                    "reason": "trusted PcbDoc template plus native board-shape initialization",
                })
            elif kind == "outjob":
                operations.append({
                    "action": "create-outjob",
                    "id": document["id"],
                    "file": document["file"],
                    "template": document.get("template"),
                    "reason": "trusted OutJob template; managed OutJob plan/apply owns subsequent intent",
                })
            else:
                raise ValueError(f"unsupported scaffold document kind: {kind}")
    document = {
        "schema": PLAN_SCHEMA,
        "version": VERSION,
        "destination": str(dest),
        "desired": filled,
        "desired_hash": content_hash(filled),
        "operations": operations,
        "summary": {
            "operation_count": len(operations),
            "empty": len(operations) == 0,
            "approval_class": APPROVAL_CLASS,
            "allow_apply_on_clean_plan": bool((policy.get("approval_tiers") or {}).get("allow_apply_on_clean_plan", True)),
        },
        "authority": "host-side scaffold plan; native trusted-template initialization for SchDoc/PcbDoc/OutJob; etch does not fabricate Altium binaries",
    }
    document["content_hash"] = content_hash(document)
    return document


#: Length fields written without the ``_nm`` suffix (``"200mil"``, ``"1.6mm"``); the ``*_nm`` integers stay valid.
_LENGTHS = ("at", "size", "vertices", "offset", "custom_width", "custom_height", "snap_grid", "visible_grid",
            "copper_thickness", "dielectric_thickness")


def _nm_fields(row: Any, where: str) -> None:
    if isinstance(row, list):
        for index, item in enumerate(row):
            _nm_fields(item, f"{where}[{index}]")
        return
    if not isinstance(row, dict):
        return
    for key in list(row):
        base = key[:-3] if key.endswith("_mm") and key[:-3] in _LENGTHS else key
        if base in _LENGTHS:
            if sum(name in row for name in (base, base + "_mm", base + "_nm")) > 1:
                raise FormError("FIELD_DUPLICATE", f"{where}: set one of {base}, {base}_mm and {base}_nm")
            # A bare number is mm, so `vertices_mm: [[0, 0], [50, 0], ...]` and `vertices: [["0mm", "0mm"], ...]` agree.
            row[base + "_nm"] = length_to_nm(row.pop(key), f"{where}.{key}")
        elif key == "dielectric_constant":
            if "dielectric_constant_ppm" in row:
                raise FormError("FIELD_DUPLICATE", f"{where}: both dielectric_constant and dielectric_constant_ppm are set")
            value = row.pop(key)
            if isinstance(value, bool) or not isinstance(value, (int, float)):
                raise FormError("DIELECTRIC_CONSTANT_INVALID", f"{where}.dielectric_constant: a number such as 4.2, not {value!r}")
            row["dielectric_constant_ppm"] = round(value * 1_000_000)
        elif isinstance(row[key], (dict, list)):
            _nm_fields(row[key], f"{where}.{key}")


def expand(desired: dict[str, Any]) -> dict[str, Any]:
    """Readable lengths (``"at": ["200mil", "100mil"]``) and ``dielectric_constant`` -> the ``*_nm`` /
    ``dielectric_constant_ppm`` form the planner hashes and the host reads. The ``_nm`` form passes unchanged."""
    from copy import deepcopy
    result = deepcopy(desired)
    _nm_fields(result.get("documents") or [], "documents")
    return result


#: Actions whose ``desired`` is a project scaffold: every client path (CLI, MCP passthrough, ``etch call``) sends the
#: expanded ``*_nm`` form, so the short form hashes the same on plan and apply whichever entry point is used.
SCAFFOLD_ACTIONS = ("project.scaffold.plan", "project.scaffold.apply")


def expand_request(action: str, params: dict[str, Any] | None) -> dict[str, Any] | None:
    """``params`` with a scaffold ``desired`` expanded (a new dict); any other action or shape unchanged."""
    if action not in SCAFFOLD_ACTIONS or not isinstance(params, dict) or not isinstance(params.get("desired"), dict):
        return params
    if params["desired"].get("schema") != SCHEMA:
        return params
    return {**params, "desired": expand(params["desired"])}


def load_desired(path: str | Path) -> dict[str, Any]:
    document = load(path)
    if document.get("schema") != SCHEMA:
        raise ValueError(f"scaffold desired schema must be {SCHEMA}")
    return document


def _fill(desired: dict[str, Any], policy: dict[str, Any]) -> dict[str, Any]:
    filled = {
        "schema": SCHEMA,
        "version": VERSION,
        "project": desired["project"],
        "documents": [],
    }
    for document in desired["documents"]:
        item = dict(document)
        if item.get("kind") == "schdoc":
            options = dict(item.get("document_options") or {})
            fmt = sheet_format(policy, options)
            options["sheet_style"] = fmt["style"]
            options["orientation"] = fmt["orientation"]
            if fmt["use_custom"]:
                options["use_custom"] = True
                options["custom_width_nm"] = fmt["custom_width_nm"]
                options["custom_height_nm"] = fmt["custom_height_nm"]
            else:
                options["use_custom"] = False
            item["document_options"] = options
            _snap_document(item)
        filled["documents"].append(item)
    return filled


def _snap_point(values: list[Any] | None) -> list[int] | None:
    if not values:
        return values
    return [snap_wire_grid(int(values[0])), snap_wire_grid(int(values[1]))]


def _snap_document(document: dict[str, Any]) -> None:
    if document.get("at_nm"):
        document["at_nm"] = _snap_point(document["at_nm"])
    for port in document.get("ports") or []:
        if port.get("at_nm"):
            port["at_nm"] = _snap_point(port["at_nm"])
    for block in document.get("sheet_blocks") or []:
        if block.get("at_nm"):
            block["at_nm"] = _snap_point(block["at_nm"])
        if block.get("size_nm"):
            block["size_nm"] = _snap_point(block["size_nm"])
        for entry in block.get("entries") or []:
            if "offset_nm" in entry:
                entry["offset_nm"] = snap_wire_grid(int(entry["offset_nm"]))


def _validate_hierarchy(desired: dict[str, Any]) -> None:
    """Child ports need a parent sheet entry; same-name ports on many sheets are a span."""
    documents = {item["id"]: item for item in desired.get("documents") or []}
    file_to_id = {item["file"]: item["id"] for item in documents.values()}
    child_ports: dict[str, set[str]] = {}
    parent_entries: dict[str, set[str]] = {}
    port_sheets: dict[str, set[str]] = {}
    for document in documents.values():
        names = {str(port["name"]) for port in document.get("ports") or [] if port.get("name")}
        child_ports[document["file"]] = names
        for name in names:
            port_sheets.setdefault(name, set()).add(document["file"])
        for block in document.get("sheet_blocks") or []:
            child_file = str(block.get("file_name") or "")
            entries = {str(entry["name"]) for entry in block.get("entries") or [] if entry.get("name")}
            parent_entries.setdefault(child_file, set()).update(entries)
    missing = []
    for child_file, names in child_ports.items():
        if child_file not in file_to_id:
            continue
        is_child = any(
            str(block.get("file_name") or "") == child_file
            for document in documents.values()
            for block in document.get("sheet_blocks") or []
        )
        if not is_child:
            continue
        orphans = sorted(names - parent_entries.get(child_file, set()))
        if orphans:
            missing.append(f"{child_file}: {', '.join(orphans)}")
    if missing:
        raise ValueError("child-sheet ports missing parent sheet entries: " + "; ".join(missing))
    for name, files in port_sheets.items():
        if len(files) < 2:
            continue
        children = [
            child_file for child_file in files
            if any(
                str(block.get("file_name") or "") == child_file
                for document in documents.values()
                for block in document.get("sheet_blocks") or []
            )
        ]
        for child_file in children:
            if name not in parent_entries.get(child_file, set()):
                raise ValueError(
                    f"port {name} is planted on multiple sheets without hierarchical sheet entries on {child_file}"
                )


def _destination_present(destination: Path, desired: dict[str, Any]) -> bool:
    project = destination / f"{desired['project']['name']}.PrjPcb"
    if not project.is_file():
        return False
    return all((destination / document["file"]).is_file() for document in desired["documents"])

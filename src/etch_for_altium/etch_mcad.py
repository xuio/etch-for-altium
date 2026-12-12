"""``etch mcad export`` / ``etch mcad import``: the Altium side of the enclosure (MCAD) loop.

etch does not talk to any MCAD tool. It writes and reads a neutral exchange file
(``org.etch.mcad-exchange``, documented in docs/MCAD-EXCHANGE.md) plus a board STEP with holes; a separate
mechanical tool consumes the export and produces the file ``import`` reads.

Frame: millimetres relative to the PcbDoc's board origin, +x right, +y up, seen from the top.
Ownership: objects etch writes on import are "mcad"-owned (native unique id ``mcad:<kind>:<id>``).
Import replaces the mcad-owned objects of each section present in the file and never touches
ECAD-owned ones; rows marked ``"owner": "ecad"`` in the file are ignored.
"""
from __future__ import annotations

import json
import math
import shutil
from pathlib import Path
from typing import Callable

from . import etch_board, etch_daily, etch_ops
from .managed_bridge import ManagedBridge

SCHEMA = "org.etch.mcad-exchange"
VERSION = "1.0.0"
SECTIONS = ("outline", "cutouts", "holes", "keepouts", "height_zones")
_ZONE_PREFIX = "MCAD_H_"
_NM = 1_000_000


def _result(value: dict) -> dict:
    return value.get("result", value)


def _mm(value: int | float) -> float:
    return round(value / _NM, 6)


def _nm(value: float) -> int:
    return round(float(value) * _NM)


def _owned(unique_id: str) -> str:
    """The exchange id of an mcad-owned object (``mcad:hole:MH1`` -> ``MH1``), else the native id."""
    parts = unique_id.split(":", 2)
    return parts[2] if len(parts) == 3 and parts[0] == "mcad" else unique_id


# --------------------------------------------------------------------------- native -> exchange

def to_exchange(native: dict, pcb_name: str) -> dict:
    ox, oy = native["origin_nm"]

    def at(point) -> list[float]:
        return [_mm(point[0] - ox), _mm(point[1] - oy)]

    def ring(points) -> list[list[float]]:
        return [at(point) for point in points]

    outline = []
    for segment in native.get("outline") or []:
        if segment["kind"] == "line":
            outline.append({"type": "line", "start": at(segment["vertex_nm"])})
            continue
        center = segment["center_nm"]
        radius = segment["radius_nm"]
        a1, a2 = segment["start_angle_udeg"] / 1e6, segment["end_angle_udeg"] / 1e6
        p1 = (center[0] + radius * math.cos(math.radians(a1)), center[1] + radius * math.sin(math.radians(a1)))
        p2 = (center[0] + radius * math.cos(math.radians(a2)), center[1] + radius * math.sin(math.radians(a2)))
        start = segment["vertex_nm"]
        end = p2 if math.dist(start, p1) <= math.dist(start, p2) else p1
        outline.append({"type": "arc", "start": at(start), "end": at(end), "center": at(center), "radius": _mm(radius),
                        "start_angle": a1, "end_angle": a2})
    cutouts = []
    for row in native.get("cutouts") or []:
        contours = (row["detail"].get("geometry") or {}).get("contours") or []
        outer = next((contour["points_nm"] for contour in contours if not contour.get("hole")), [])
        cutouts.append({"id": _owned(row["unique_id"]), "owner": row["owner"], "polygon": ring(outer)})
    holes = [{"id": _owned(row["unique_id"]), "owner": row["owner"], "kind": row["kind"],
              **({"designator": row["designator"], "pad": row["pad"]} if row.get("designator") else {}),
              **({"net": row["net"]} if row.get("net") else {}),
              "at": at(row["at_nm"]), "diameter": _mm(row["hole_nm"]), "plated": bool(row["plated"]),
              "pad_diameter": _mm(row["pad_nm"]),
              **({"slot_length": _mm(row["slot_length_nm"]), "slot_rotation": row.get("hole_rotation_deg")}
                 if row.get("slot_length_nm") else {})}
             for row in native.get("holes") or []]
    components = []
    for row in native.get("components") or []:
        x0, y0, x1, y1 = row["bounds_nm"]
        components.append({"designator": row["designator"], "footprint": row.get("footprint", ""),
                           "comment": row.get("comment", ""), "side": row["side"], "at": at(row["at_nm"]),
                           "rotation": round(row["rotation_udeg"] / 1e6, 6), "height": _mm(row["height_nm"]),
                           "bounds": [*at((x0, y0)), *at((x1, y1))], "locked": bool(row.get("locked"))})
    keepouts = []
    for row in native.get("keepouts") or []:
        geometry = row.get("geometry") or {}
        entry = {"id": _owned(row.get("unique_id") or ""), "owner": row["owner"], "layer": row.get("layer_name"),
                 "kind": row.get("keepout_class")}
        if row.get("family") == "region":
            outer = next((contour["points_nm"] for contour in geometry.get("contours") or [] if not contour.get("hole")), [])
            entry["polygon"] = ring(outer)
        elif row.get("family") == "track":
            entry["line"] = {"start": at(geometry["start_nm"]), "end": at(geometry["end_nm"]), "width": _mm(geometry["width_nm"])}
        elif row.get("family") == "arc":
            entry["arc"] = {"center": at(geometry["center_nm"]), "radius": _mm(geometry["radius_nm"]),
                            "start_angle": geometry["start_angle_udeg"] / 1e6, "end_angle": geometry["end_angle_udeg"] / 1e6,
                            "width": _mm(geometry["line_width_nm"])}
        else:
            entry["native"] = {"family": row.get("family"), "geometry_nm": geometry}
        keepouts.append(entry)
    height_zones = [{"id": row["room"][len(_ZONE_PREFIX):] if row["owner"] == "mcad" else row["room"], "owner": row["owner"],
                     "side": row["side"], "polygon": ring(row["points_nm"]), "max_height": _mm(row["max_height_nm"]),
                     "min_height": _mm(row["min_height_nm"])}
                    for row in native.get("height_zones") or []]
    return {
        "schema": SCHEMA, "version": VERSION,
        "source": {"tool": "altium", "pcb": pcb_name, "sha256": native.get("sha256")},
        "units": "mm", "frame": "board origin; +x right, +y up, viewed from top",
        "board": {"thickness": _mm(native.get("thickness_nm") or 0), "outline": outline},
        "cutouts": cutouts, "holes": holes, "components": components, "keepouts": keepouts,
        "height_zones": height_zones,
    }


# --------------------------------------------------------------------------- exchange -> native

def to_native(exchange: dict, origin_nm: list[int], sections: tuple[str, ...] = SECTIONS) -> dict:
    """``pcb.mcad.apply`` sections from an exchange file. Only sections present in the file are sent."""
    if exchange.get("schema") != SCHEMA:
        raise ValueError(f"not an {SCHEMA} file")
    if exchange.get("units", "mm") != "mm":
        raise ValueError("only units=mm is supported")
    ox, oy = origin_nm

    def at(point) -> list[int]:
        return [_nm(point[0]) + ox, _nm(point[1]) + oy]

    def mine(rows) -> list[dict]:
        return [row for row in rows or [] if row.get("owner", "mcad") != "ecad"]

    params: dict = {}
    board = exchange.get("board") or {}
    if "outline" in sections and board.get("outline"):
        segments = []
        for segment in board["outline"]:
            if segment["type"] == "line":
                segments.append({"kind": "line", "vertex_nm": at(segment["start"])})
            elif segment["type"] == "arc":
                segments.append({"kind": "arc", "vertex_nm": at(segment["start"]), "center_nm": at(segment["center"]),
                                 "radius_nm": _nm(segment["radius"]), "start_angle_udeg": round(segment["start_angle"] * 1e6),
                                 "end_angle_udeg": round(segment["end_angle"] * 1e6)})
            else:
                raise ValueError(f"outline segment type {segment['type']!r} (line or arc)")
        params["outline"] = segments
    if "cutouts" in sections and "cutouts" in exchange:
        params["cutouts"] = [{"id": str(row["id"]), "points_nm": [at(point) for point in row["polygon"]]}
                             for row in mine(exchange["cutouts"])]
    if "holes" in sections and "holes" in exchange:
        params["holes"] = [{"id": str(row["id"]), "at_nm": at(row["at"]), "hole_nm": _nm(row["diameter"]),
                            "pad_nm": _nm(row.get("pad_diameter") or row["diameter"]), "plated": bool(row.get("plated", False))}
                           for row in mine(exchange["holes"]) if row.get("kind", "free-pad") == "free-pad"]
    if "keepouts" in sections and "keepouts" in exchange:
        params["keepouts"] = [{"id": str(row["id"]), "points_nm": [at(point) for point in row["polygon"]],
                               "layer": row.get("layer") or "Keep-Out Layer"}
                              for row in mine(exchange["keepouts"]) if row.get("polygon")]
    if "height_zones" in sections and "height_zones" in exchange:
        params["height_zones"] = [{"id": str(row["id"]), "points_nm": [at(point) for point in row["polygon"]],
                                   "side": row.get("side", "top"), "max_height_nm": _nm(row["max_height"]),
                                   "min_height_nm": _nm(row.get("min_height", 0))}
                                  for row in mine(exchange["height_zones"])]
    return params


def _same_outline(a: list[dict], b: list[dict]) -> bool:
    def key(segment: dict) -> tuple:
        return tuple((k, tuple(v) if isinstance(v, list) else v) for k, v in sorted(segment.items()) if v is not None)

    def close(x: tuple, y: tuple) -> bool:
        if len(x) != len(y):
            return False
        for (kx, vx), (ky, vy) in zip(x, y):
            if kx != ky:
                return False
            if isinstance(vx, tuple):
                if any(abs(p - q) > 10 for p, q in zip(vx, vy)):
                    return False
            elif isinstance(vx, (int, float)) and not isinstance(vx, bool):
                if abs(vx - vy) > (1000 if kx.endswith("_udeg") else 10):
                    return False
            elif vx != vy:
                return False
        return True

    return len(a) == len(b) and all(close(key(x), key(y)) for x, y in zip(a, b))


# --------------------------------------------------------------------------- verbs

def _resolve(stager: etch_daily.Stager, project: str, pcb: str | None) -> tuple[Path, Path, str]:
    """(local project, local PcbDoc, host PcbDoc) for a local .PrjPcb, staging it (``export`` needs local files)."""
    local = Path(project).expanduser().resolve()
    if local.suffix.lower() != ".prjpcb":
        raise ValueError("etch mcad takes the local .PrjPcb (use --pcb when it has several PcbDocs)")
    local_pcb = etch_board.find_pcbdoc(local, pcb, verb="etch mcad")
    etch_daily.stage_project(stager, local)
    return local, local_pcb, etch_daily.slot_path(stager.settings, local_pcb)


def _resolve_import(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, pcb: str | None) -> tuple[bool, str]:
    """(local?, host PcbDoc) for ``import``: a local .PrjPcb is staged as before; a host .PrjPcb (``C:\\...`` given on
    a Mac/Linux client) is used in place like ``etch board`` (BOARD-HOSTPATH1): --pcb project-relative or a host
    path, else the one PcbDoc project.inspect lists (none or several refuse); nothing is staged or pulled back."""
    if not project.lower().endswith(".prjpcb"):
        raise ValueError("etch mcad import takes the local or host .PrjPcb (use --pcb when it has several PcbDocs)")
    if etch_daily.is_host_path(project) and not etch_daily.is_local_file(project):
        return False, etch_board._host_pcbdoc(bridge, project, pcb, verb="etch mcad")
    return True, _resolve(stager, project, pcb)[2]


def _board_step(bridge: ManagedBridge, stager: etch_daily.Stager, local: Path, destination: Path,
                log: Callable[[str], None]) -> list[Path]:
    """Board STEP with all pad holes, from the project's stock Assembly OutJob.

    Runs its ExportSTEP outputer with a per-run configuration override (``pcb.mcad.export_step``),
    so the OutJob file stays the unchanged stock template. A missing OutJob is copied in from the
    template folder (``etch_ops.outjob_templates``: ETCH_OUTJOB_TEMPLATES) and attached through Altium.
    """
    found = sorted(local.parent.glob("*Assembly*.OutJob"))
    if len(found) > 1:
        raise ValueError(f"{local.parent} has several *Assembly*.OutJob files; keep one")
    if not found:
        templates = etch_ops.outjob_templates()
        template = templates / "Assembly.OutJob" if templates else None
        if template is None or not template.is_file():
            raise ValueError(f"{local.parent} has no *Assembly*.OutJob: add one to the project (or set "
                             "ETCH_OUTJOB_TEMPLATES to a folder with Assembly.OutJob)")
        target = local.parent / f"{local.stem}-Assembly.OutJob"
        shutil.copyfile(template, target)
        log(f"added {target.name} from {template}")
        found = [target]
    staged = etch_daily.stage_project(stager, local)
    native_outjob = f"{staged['directory']}\\{found[0].name}"
    project_text = local.read_bytes().decode("utf-8-sig", errors="replace")
    if f"DocumentPath={found[0].name}".lower() not in project_text.lower():
        bridge.call("outjob.attach", {"project_path": staged["project"], "path": native_outjob,
                                      "expected_project_sha256": stager.remote_sha256(staged["project"])})
        etch_daily.pull_project(stager, local)
        log(f"attached {found[0].name} to the project; the updated project file was pulled back")
    host_output = f"{staged['directory']}\\Project Outputs for {local.stem}\\MCAD"
    result = bridge.call("pcb.mcad.export_step", {"project_path": staged["project"], "outjob_path": native_outjob,
                                                   "output_directory": host_output})
    result = result.get("result", result)
    downloaded = []
    for item in result.get("files") or []:
        path = str(item["path"])
        if not path.lower().endswith((".step", ".stp")):
            continue
        target = destination / path.rsplit("\\", 1)[-1]
        bridge.download_artifact(path, item["sha256"], target)
        downloaded.append(target)
    return downloaded


def export(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
           destination: Path | None = None, step: bool = True, include_vias: bool = False,
           log: Callable[[str], None] = lambda _line: None) -> dict:
    """Write ``<PcbDoc stem>.mcad.json`` (and the board STEP) for the mechanical side."""
    local, local_pcb, native_pcb = _resolve(stager, project, pcb)
    destination = destination or etch_daily.caller_path(Path("etch-outputs") / local.stem / "MCAD")
    destination.mkdir(parents=True, exist_ok=True)
    native = _result(bridge.call("pcb.mcad.inspect", {"path": native_pcb, "include_vias": include_vias}))
    exchange = to_exchange(native, local_pcb.name)
    summary: dict = {"directory": str(destination), "files": []}
    if step:
        for path in _board_step(bridge, stager, local, destination, log):
            summary["files"].append(str(path))
            exchange.setdefault("step", path.relative_to(destination).as_posix())
    target = destination / f"{local_pcb.stem}.mcad.json"
    target.write_text(json.dumps(exchange, indent=2) + "\n", encoding="utf-8")
    summary["files"].append(str(target))
    summary["exchange"] = str(target)
    summary["counts"] = {"outline_segments": len(exchange["board"]["outline"]), "cutouts": len(exchange["cutouts"]),
                         "height_zones": len(exchange["height_zones"]),
                         "holes": len(exchange["holes"]), "components": len(exchange["components"]),
                         "keepouts": len(exchange["keepouts"])}
    return summary


def import_(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, exchange_path: Path, *,
            pcb: str | None = None, sections: tuple[str, ...] = SECTIONS, dry_run: bool = False,
            log: Callable[[str], None] = lambda _line: None) -> dict:
    """Apply outline/cutouts/holes/keepouts from an exchange file to the PcbDoc, then pull a local project back."""
    exchange = json.loads(exchange_path.read_text(encoding="utf-8"))
    local, native_pcb = _resolve_import(bridge, stager, project, pcb)
    native = _result(bridge.call("pcb.mcad.inspect", {"path": native_pcb}))
    params = to_native(exchange, native["origin_nm"], sections)
    if "outline" in params and _same_outline(params["outline"], native.get("outline") or []):
        del params["outline"]
    # mcad-owned objects already on the board, in the same shape (ECAD-owned rows are filtered by to_native)
    current = to_native(to_exchange(native, ""), native["origin_nm"], ("cutouts", "holes", "keepouts", "height_zones"))
    for section in ("cutouts", "holes", "keepouts", "height_zones"):
        if section in params and etch_board.same(_by_id(params[section]), _by_id(current.get(section) or [])):
            del params[section]
    summary = {"pcb": native_pcb, "dry_run": dry_run,
               "changes": {section: len(value) for section, value in params.items()}, "applied": False}
    if dry_run or not params:
        return summary
    result = _result(bridge.call("pcb.mcad.apply", {"path": native_pcb, "expected_sha256": stager.remote_sha256(native_pcb),
                                                    **params}))
    log(f"applied {', '.join(f'{k} {v}' for k, v in result.get('counts', {}).items())}")
    summary["applied"] = True
    summary["counts"] = result.get("counts")
    if local:          # a host project has no local copy to pull back into
        summary["pulled"] = etch_daily.pull_project(stager, Path(project))
    return summary


def _by_id(rows: list[dict]) -> dict[str, dict]:
    """Rows keyed by id, for a comparison that allows the writers' 10 nm save/reopen quantization."""
    return {row["id"]: row for row in rows}


def format_import(summary: dict) -> list[str]:
    if not summary["changes"]:
        return ["board already matches the exchange file"]
    verb = "would change" if summary["dry_run"] else "changed"
    return [f"{verb}: " + ", ".join(f"{section} ({count})" for section, count in summary["changes"].items())]

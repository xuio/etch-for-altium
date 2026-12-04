from __future__ import annotations

"""Fail-closed canonical SchDoc IR adapter for the promoted managed AD26 writer."""

from pathlib import Path
from typing import Any

from .native_units import nm_to_coord
from .schematic_ir import validate_schematic


PROMOTED_TYPES = {"wire", "bus", "junction", "net-label", "power-port", "port",
                  "no-connect", "line", "rectangle", "text", "image"}


def _point(value: list[int]) -> list[int]:
    return [nm_to_coord(value[0]), nm_to_coord(value[1])]


def _bounds(props: dict, kind: str) -> tuple[list[int], list[int]]:
    if "bounds_nm" in props:
        value = props["bounds_nm"]
        if not isinstance(value, list) or len(value) != 4:
            raise ValueError(f"{kind} bounds_nm must contain four integers")
        return _point(value[:2]), _point(value[2:])
    at = props.get("at_nm")
    size = props.get("size_nm")
    style = props.get("style", {})
    if size is None and isinstance(style, dict) and "width_nm" in style and "height_nm" in style:
        size = [style["width_nm"], style["height_nm"]]
    if not isinstance(at, list) or not isinstance(size, list) or len(size) != 2:
        raise ValueError(f"{kind} requires bounds_nm or at_nm plus size_nm")
    return _point(at), _point([at[0] + size[0], at[1] + size[1]])


def _style(props: dict) -> dict:
    style = props.get("style", {})
    if not isinstance(style, dict):
        raise ValueError("style must be an object")
    result: dict[str, Any] = {"line_width": int(style.get("line_width", 0))}
    for source, target in (("color_native", "color"), ("area_color_native", "area_color"),
                           ("solid", "solid"), ("transparent", "transparent")):
        if source in style: result[target] = style[source]
    return result


def _asset_path(props: dict, *, asset_root: Path | None,
                asset_native_paths: dict[str, str] | None) -> str:
    asset = props.get("asset")
    if not isinstance(asset, dict) or not isinstance(asset.get("path"), str):
        raise ValueError("image requires asset.path")
    relative = asset["path"]
    if asset_native_paths and relative in asset_native_paths:
        native = asset_native_paths[relative]
    else:
        if asset_root is None:
            raise ValueError("image requires asset_root or asset_native_paths")
        local = (asset_root / relative).resolve()
        if not local.is_file(): raise ValueError(f"image asset not found: {relative}")
        native = str(local)
    return native


def resource_to_operation(resource: dict, *, action: str, asset_root: Path | None = None,
                          asset_native_paths: dict[str, str] | None = None) -> dict:
    kind = resource.get("type")
    if kind not in PROMOTED_TYPES:
        raise ValueError(f"managed SchDoc writer does not promote resource type: {kind}")
    props = resource.get("properties", {})
    stable_id = props.get("native_unique_id") or props.get("stable_id")
    if not isinstance(stable_id, str) or not stable_id:
        raise ValueError(f"{kind} requires stable_id or native_unique_id")
    if stable_id.startswith("altium:"): stable_id = stable_id.split(":", 1)[1]
    if action == "delete":
        return {"action": action, "stable_id": stable_id, "kind": kind}
    native: dict[str, Any] = {}
    if kind in {"wire", "bus"}:
        native = {"vertices_internal": [_point(value) for value in props["vertices_nm"]], **_style(props)}
    elif kind in {"junction", "net-label", "power-port", "port", "no-connect"}:
        native["at_internal"] = _point(props["at_nm"])
        if kind == "net-label": native["text"] = props["text"]
        if kind in {"power-port", "port"}: native["name"] = props["name"]
        if kind == "port":
            native.update(width_internal=nm_to_coord(props.get("width_nm", 2_540_000)),
                          height_internal=nm_to_coord(props.get("height_nm", 1_270_000)),
                          auto_size=bool(props.get("auto_size", True)))
    elif kind == "line":
        vertices = props.get("vertices_nm")
        if not isinstance(vertices, list) or len(vertices) != 2:
            raise ValueError("line requires exactly two vertices_nm")
        native = {"at_internal": _point(vertices[0]), "corner_internal": _point(vertices[1]), **_style(props)}
    else:
        at, corner = _bounds(props, kind)
        native = {"at_internal": at, "corner_internal": corner, **_style(props)}
        if kind == "text":
            native.update(text=props["text"], word_wrap=bool(props.get("word_wrap", True)),
                          show_border=bool(props.get("show_border", True)))
        if kind == "image":
            native.update(file_path=_asset_path(props, asset_root=asset_root,
                                                asset_native_paths=asset_native_paths),
                          keep_aspect=bool(props.get("keep_aspect", True)))
    return {"action": action, "stable_id": stable_id, "kind": kind, "properties": native}


def managed_schematic_request(path: str, expected_sha256: str, document: dict, *,
                              asset_root: Path | None = None,
                              asset_native_paths: dict[str, str] | None = None,
                              operation: str = "create", allow_delete: bool = False) -> dict:
    validation = validate_schematic(document)
    if not validation["valid"]:
        raise ValueError(f"invalid schematic IR: {validation['errors']}")
    if operation not in {"create", "update", "delete"}:
        raise ValueError("operation must be create, update, or delete")
    operations = [resource_to_operation(item, action=operation, asset_root=asset_root,
                                        asset_native_paths=asset_native_paths)
                  for item in document["resources"]]
    if not operations: raise ValueError("schematic IR has no resources")
    return {"path": path, "expected_sha256": expected_sha256, "operations": operations,
            "allow_delete": allow_delete}

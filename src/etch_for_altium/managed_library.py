from __future__ import annotations

"""Loss-aware Footprint IR to managed AD26 PcbLib operations.

Altium remains the source of truth: callers must still inspect and render the
saved PcbLib. This adapter never approximates an unsupported IR construct.
"""

import hashlib
from pathlib import Path

from .ecad_ir import validate
from .native_units import mean_nm_to_coord, nm_to_coord


DEFAULT_LAYER_MAP = {
    "copper.top": "TopLayer",
    "copper.bottom": "BottomLayer",
    "copper.multilayer": "MultiLayer",
    "silkscreen.top": "TopOverlay",
    "silkscreen.bottom": "BottomOverlay",
    "paste.top": "TopPaste",
    "paste.bottom": "BottomPaste",
    "mask.top": "TopSolder",
    "mask.bottom": "BottomSolder",
    "assembly.top": "Mechanical1",
    "assembly.bottom": "Mechanical2",
    "courtyard.top": "Mechanical15",
    "courtyard.bottom": "Mechanical16",
    "mechanical": "Mechanical13",
}


def _layer(name: str, layer_map: dict[str, str]) -> str:
    try:
        return layer_map[name]
    except KeyError as exc:
        raise ValueError(f"managed AD26 layer mapping is required for {name!r}") from exc


def _angle(item: dict, field: str = "rotation_udeg") -> int:
    value = item.get(field, 0)
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError(f"{field} must be integer microdegrees")
    return value


def _shape(shape: dict) -> tuple[str, int, int]:
    kind = shape["kind"]
    if kind == "circle":
        diameter = nm_to_coord(shape["diameter_nm"])
        return "round", diameter, diameter
    if kind == "rect":
        x, y = map(nm_to_coord, shape["size_nm"])
        return "rectangular", x, y
    if kind == "octagon":
        x, y = map(nm_to_coord, shape["size_nm"])
        return "octagonal", x, y
    raise ValueError(f"managed AD26 pad shape is not yet losslessly supported: {kind}")


def _expansion(padstack: dict, name: str) -> tuple[str, int]:
    value = padstack[name]
    mode = value["mode"]
    if mode not in {"rule", "manual", "none"}:
        raise ValueError(f"managed AD26 writer does not support {name} mode {mode!r}")
    if mode in {"rule", "none"} and value["value_nm"] != 0:
        raise ValueError(f"{mode} {name} must have zero explicit expansion")
    if mode == "none":
        raise ValueError(f"managed AD26 PcbLib factory does not support explicit {name} none mode")
    return mode, nm_to_coord(value["value_nm"])


def _asset_path(asset: dict, asset_root: Path) -> Path:
    path = (asset_root / asset["path"]).resolve()
    root = asset_root.resolve()
    if path != root and root not in path.parents:
        raise ValueError(f"asset escapes its bundle root: {asset['path']}")
    if not path.is_file():
        raise FileNotFoundError(path)
    actual = hashlib.sha256(path.read_bytes()).hexdigest()
    if actual != asset["sha256"]:
        raise ValueError(f"asset hash mismatch for {asset['id']}: {actual}")
    return path


def _average_nm_to_coord(first: int, second: int) -> int:
    if any(isinstance(value, bool) or not isinstance(value, int) for value in (first, second)):
        raise TypeError("Altium coordinate inputs must be integer nanometre values")
    return mean_nm_to_coord(first, second)


def footprint_ir_to_managed_operation(
    document: dict,
    *,
    asset_root: Path,
    asset_native_paths: dict[str, str] | None = None,
    layer_map: dict[str, str] | None = None,
    action: str = "create",
) -> dict:
    report = validate(document, asset_root=asset_root)
    if not report["valid"]:
        errors = [f"{item['path']}: {item['message']}" for item in report["issues"] if item["severity"] == "error"]
        raise ValueError("invalid footprint IR: " + "; ".join(errors))
    if action not in {"create", "update"}:
        raise ValueError("managed footprint IR action must be create or update")
    layers = {**DEFAULT_LAYER_MAP, **(layer_map or {})}
    padstacks = {item["id"]: item for item in document["padstacks"]}
    primitives: list[dict] = []
    for item in document["primitives"]:
        kind = item["type"]
        common = {
            "unique_id": item["id"],
            "layer": _layer(item["layer"], layers),
            "locked": item.get("locked", False),
            "keepout": item.get("keepout", False),
        }
        if item.get("altium"):
            raise ValueError(f"managed writer cannot yet prove Altium property envelope for {item['id']}")
        if kind == "pad":
            padstack = padstacks[item["padstack_id"]]
            if padstack.get("altium"):
                raise ValueError(f"managed writer cannot yet prove Altium padstack envelope for {padstack['id']}")
            solder_mode, solder_expansion = _expansion(padstack, "solder_mask")
            paste_mode, paste_expansion = _expansion(padstack, "paste_mask")
            shape, x_size, y_size = _shape(padstack["copper"])
            drill = padstack.get("drill")
            if drill and drill.get("shape", "round") != "round":
                raise ValueError(f"managed writer cannot yet prove non-round drill for {padstack['id']}")
            primitives.append({
                **common, "kind": "pad", "designator": item["designator"],
                "x_internal": nm_to_coord(item["at_nm"][0]), "y_internal": nm_to_coord(item["at_nm"][1]),
                "x_size_internal": x_size, "y_size_internal": y_size,
                "shape": shape, "rotation_udeg": _angle(item),
                "solder_mask_expansion_mode": solder_mode,
                "solder_mask_expansion_internal": solder_expansion,
                "paste_mask_expansion_mode": paste_mode,
                "paste_mask_expansion_internal": paste_expansion,
                "hole_size_internal": nm_to_coord(drill["diameter_nm"]) if drill else 0,
                "plated": drill.get("plated", False) if drill else False,
            })
        elif kind == "line":
            primitives.append({
                **common, "kind": "track",
                "x1_internal": nm_to_coord(item["start_nm"][0]), "y1_internal": nm_to_coord(item["start_nm"][1]),
                "x2_internal": nm_to_coord(item["end_nm"][0]), "y2_internal": nm_to_coord(item["end_nm"][1]),
                "width_internal": nm_to_coord(item["width_nm"]),
            })
        elif kind == "arc":
            primitives.append({
                **common, "kind": "arc",
                "center_x_internal": nm_to_coord(item["center_nm"][0]), "center_y_internal": nm_to_coord(item["center_nm"][1]),
                "radius_internal": nm_to_coord(item["radius_nm"]), "width_internal": nm_to_coord(item["width_nm"]),
                "start_udeg": _angle(item, "start_udeg"), "end_udeg": _angle(item, "start_udeg") + _angle(item, "sweep_udeg"),
            })
        elif kind == "fill":
            x1, y1 = item["corner1_nm"]; x2, y2 = item["corner2_nm"]
            primitives.append({
                **common, "kind": "fill",
                "location_x_internal": _average_nm_to_coord(x1, x2), "location_y_internal": _average_nm_to_coord(y1, y2),
                "width_internal": nm_to_coord(abs(y2 - y1)), "length_internal": nm_to_coord(abs(x2 - x1)),
                "rotation_udeg": _angle(item),
            })
        elif kind == "text":
            primitives.append({
                **common, "kind": "text", "text": item["text"],
                "x_internal": nm_to_coord(item["at_nm"][0]), "y_internal": nm_to_coord(item["at_nm"][1]),
                "size_internal": nm_to_coord(item["height_nm"]), "width_internal": nm_to_coord(item["stroke_nm"]),
                "rotation_udeg": _angle(item), "font_name": item.get("font", "Arial"),
                "mirror": item.get("mirrored", False), "bold": item.get("bold", False), "italic": item.get("italic", False),
                "inverted": item.get("inverted", False),
            })
        else:
            raise ValueError(f"managed AD26 primitive is not yet losslessly supported: {kind}")

    assets = {item["id"]: item for item in document["assets"]}
    for body in document["bodies"]:
        if body.get("altium"):
            raise ValueError(f"managed writer cannot yet prove Altium body envelope for {body['id']}")
        if body["at_nm"][:2] != [0, 0] or body["rotation_udeg"] != [0, 0, 0]:
            raise ValueError(f"managed writer cannot yet prove STEP XY/rotation transform for {body['id']}")
        asset = assets[body["asset_id"]]
        if asset["kind"] != "step":
            raise ValueError(f"component body asset must be STEP: {asset['id']}")
        rgba = body["color_rgba"]
        color = rgba[0] | rgba[1] << 8 | rgba[2] << 16
        local_asset = _asset_path(asset, asset_root)
        if asset_native_paths is None:
            native_path = str(local_asset)
        else:
            try:
                native_path = asset_native_paths[asset["id"]]
            except KeyError as exc:
                raise ValueError(f"native Altium path is required for asset {asset['id']}") from exc
            if not isinstance(native_path, str) or not native_path.strip():
                raise ValueError(f"native Altium path is invalid for asset {asset['id']}")
        primitives.append({
            "kind": "component-body", "unique_id": body["id"], "layer": "TopLayer",
            "model_path": native_path,
            "standoff_height_internal": nm_to_coord(body.get("standoff_height_nm", body["at_nm"][2])),
            "override_color": True, "color_3d": color,
        })
    return {
        "action": action,
        "name": document["name"],
        "description": document.get("description", "Imported from Footprint IR"),
        "primitives": primitives,
    }


def managed_apply_request(path: str, expected_sha256: str, document: dict, *, asset_root: Path,
                          asset_native_paths: dict[str, str] | None = None,
                          layer_map: dict[str, str] | None = None, action: str = "create") -> dict:
    return {
        "path": path,
        "expected_sha256": expected_sha256,
        "operations": [footprint_ir_to_managed_operation(
            document, asset_root=asset_root, asset_native_paths=asset_native_paths,
            layer_map=layer_map, action=action)],
    }

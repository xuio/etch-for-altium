from __future__ import annotations

from pathlib import Path

from .library_ir import content_hash, load, validate_release


def plan_release(manifest_path: Path, bundle_root: Path) -> dict:
    manifest = load(manifest_path)
    report = validate_release(manifest, root=bundle_root)
    if not report["valid"]:
        raise ValueError("release manifest is invalid: " + "; ".join(
            f"{item['path']}: {item['message']}" for item in report["issues"]
            if item["severity"] == "error"))
    components = []
    symbols, footprints = {}, {}
    for reference in manifest["components"]:
        component = load(bundle_root / reference["path"])
        symbols[component["symbol"]["content_hash"]] = component["symbol"]["path"]
        for footprint in component["footprints"]:
            footprints[footprint["content_hash"]] = footprint["path"]
        components.append({"id": component["id"], "name": component["name"],
                           "manifest": reference["path"], "manifest_hash": reference["content_hash"],
                           "symbol": component["symbol"], "footprints": component["footprints"],
                           "pin_map_count": len(component["pin_map"]),
                           "jlc_channels": sorted({item["channel"] for item in component["sourcing"]
                                                   if item["status"] in {"available", "qualified"}})})
    return {"valid": True, "release_id": manifest["id"], "release_hash": content_hash(manifest),
            "production_approved": manifest["production_approved"], "outputs": manifest["outputs"],
            "components": components, "unique_symbols": list(sorted(symbols.values())),
            "unique_footprints": list(sorted(footprints.values())), "gates": manifest["gates"],
            "generation_route": "existing-proven-Altium-library-builder",
            "direct_native_writer_allowed": False,
            "acceptance_sequence": ["validate IR and hashes", "generate/stage SchLib and PcbLib",
                                    "native inspect every component", "render every symbol part and footprint view",
                                    "compile LibPkg", "verify fresh IntLib hash"]}

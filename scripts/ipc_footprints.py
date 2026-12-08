"""IPC wizard footprints shared by the test boards (examples/test-boards/ipc-common).

``ipc-common/test-boards-<family>.csv`` are the inputs of Altium's IPC Compliant Footprint batch generator; the
``.observed.json`` bundles beside them are the generated libraries pulled with etch (``etch ipc <csv...>`` then the
pulled bundles of the downloaded PcbLibs). Each footprint keeps the generator's land pattern and its 3D model; the
drawing profile's pad shape (``footprint.pad_shape``) is applied on the way in (a no-op for the generator's leaded
and no-lead lands, which already come out rounded).
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
COMMON = ROOT / "examples" / "test-boards" / "ipc-common"
CHIP_PREFIXES = ("RESC", "CAPC", "LEDC", "INDC")


def load(names: set[str]) -> tuple[list[dict], dict[str, str]]:
    """The named footprints (profile pad shape applied) and their STEP texts by sha256."""
    from etch_for_altium import pad_convention
    resources, texts = [], {}
    for path in sorted(COMMON.glob("*.observed.json")):
        bundle = json.loads(path.read_text(encoding="utf-8"))
        bundle["resources"] = [r for r in bundle["resources"] if r.get("kind") == "footprint" and r["name"] in names]
        if not bundle["resources"]:
            continue
        shaped, _changes = pad_convention.apply_to_bundle(bundle)
        for resource in shaped["resources"]:
            # A test-board footprint carries no .Designator string (the board places the reference text).
            resource["spec"]["primitives"] = [p for p in resource["spec"]["primitives"]
                                              if not (p["kind"] == "text" and ".designator" in str(p.get("text", "")).lower())]
            chip = resource["name"].startswith(CHIP_PREFIXES)
            for p in resource["spec"]["primitives"]:
                if chip and p["kind"] == "pad":
                    # Chip passives keep square-corner lands (footprint.square_corner_chip_sizes); the generator's
                    # 25 % rounded rectangles also read back in a different pad mode on this host.
                    p["shape"] = "rectangular"
                    p.pop("corner_radius", None)
                # Pulled ids are derived from the primitive and repeat across footprints of one generated library
                # (the 0603 C and LED lands); the target library assigns its own.
                p.pop("unique_id", None)
                if p["kind"] == "component-body" and p.get("model_sha256"):
                    sha = p["model_sha256"]
                    texts[sha] = (path.parent / (path.stem + ".assets") / f"{sha}.step").read_text(encoding="utf-8")
            resources.append(resource)
    missing = names - {r["name"] for r in resources}
    if missing:
        raise SystemExit(f"IPC footprints missing from {COMMON}: {sorted(missing)}")
    return resources, texts

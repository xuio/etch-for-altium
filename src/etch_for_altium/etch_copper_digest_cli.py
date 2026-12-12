"""CLI/MCP entry for `etch copper digest` and `etch copper freemap` (offline; see copper_digest)."""
from __future__ import annotations

import argparse
from typing import Any
import sys

from . import copper_digest
from . import etch_cli_ux as ux


def _names(text: str | None) -> list[str]:
    return [n.strip() for n in (text or "").split(",") if n.strip()]


def _run(args: argparse.Namespace, limit: int | None = None) -> str:
    board = copper_digest.load_files(args.context, args.copper)
    if args.command == "copper freemap":
        return copper_digest.freemap(board, args.layer, args.region_nm, args.width_nm, args.clearance_nm, args.net,
                                     args.step_nm)
    cap = limit if limit is not None else args.limit
    page = args.page if limit is None else 1
    if cap < 1 or args.max_bytes < 256 or page < 1:
        raise copper_digest.DigestInputError("ARGUMENT_INVALID",
                                             "--limit and --page must be >= 1 and --max-bytes >= 256")
    if args.nets is not None:
        return copper_digest.query_nets(board, _names(args.nets), cap, page)
    if args.parts is not None:
        return copper_digest.query_parts(board, _names(args.parts), cap, page)
    if args.region_nm is not None:
        return copper_digest.query_region(board, args.region_nm, cap, args.layer, page)
    return copper_digest.digest(board, args.max_bytes if limit is None else 1 << 30)


def main(args: argparse.Namespace) -> int:
    try:
        text = _run(args)
        if args.out:
            full = text if args.command == "copper freemap" else _run(args, limit=1 << 30)
            with open(args.out, "w", encoding="utf-8") as handle:
                handle.write(full + "\n")
    except copper_digest.DigestInputError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "DIGEST_INPUT_INVALID", "message": str(exc)}})
        return 2
    print(text)
    return 0


CHECK_OPTIONS = ("clearance", "hole_gap", "mask_sliver", "mask_expansion", "via_mask_expansion", "pair_gap",
                 "pair_max_uncoupled", "tented", "plane_net", "pair", "pair_end", "pair_total", "pad_pairs",
                 "via_in_pad_ok", "net", "rules", "drc_options", "net_classes")


FANOUT_OPTIONS = ("sides", "pattern", "nets", "tent", "ep_tent", "via_diameter", "via_hole", "width", "clearance",
                  "ep_pitch", "arc_radius", "mask_expansion", "via_mask_expansion", "mask_sliver", "hole_gap",
                  "rules")


def fanout_main(args: argparse.Namespace) -> int:
    """`etch copper fanout`: exit 0 all sites planned, 1 refused sites/rows, 2 refused input (twin: etch_copper_fanout)."""
    import json
    from . import copper_check, copper_fanout
    from .etch_lengths import LengthError
    try:
        value = copper_fanout.plan_files(args.context, args.part, out=args.out, copper=args.copper,
                                         **{k: getattr(args, k) for k in FANOUT_OPTIONS})
    except (copper_fanout.FanoutError, copper_check.CopperCheckError, LengthError) as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "COPPER_CHECK_INPUT_INVALID", "message": str(exc)}})
        return 2
    print(json.dumps(value, indent=1))
    return 0 if value["ok"] else 1


FEAS_OPTIONS = ("grid", "margin", "escape", "gap_max", "budget")


def feasibility_main(args: argparse.Namespace) -> int:
    """`etch copper feasibility`: advisory routability report (ROUTE-FEAS1); exit 0 with a report (findings never
    fail), 2 refused input."""
    import json
    from . import copper_check
    from .design import DesignError
    from .design.feasibility import route_feasibility
    from .etch_lengths import LengthError
    try:
        ctx = copper_check._load(args.context, "context")[0]
        copper = [copper_check._load(p, "copper")[0] for p in args.copper]
        edges = None
        if args.edge:
            edges = []
            for text in args.edge:
                parts = text.split(":")
                if len(parts) != 3 or not all(parts):
                    raise DesignError("ROUTE_FEAS_INPUT", f"--edge {text!r}: expected NET:END:END, e.g. GND:U1.3:C4.1")
                edges.append(tuple(parts))
        rep = route_feasibility(ctx, copper, nets=args.nets or None, skip_nets=args.skip_nets, edges=edges,
                                **{k: getattr(args, k) for k in FEAS_OPTIONS if getattr(args, k) is not None})
    except (DesignError, copper_check.CopperCheckError, LengthError) as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "ROUTE_FEAS_INPUT", "message": str(exc)}})
        return 2
    if args.out:
        with open(args.out, "w", encoding="utf-8") as fh:
            json.dump(rep, fh, indent=1, sort_keys=True)
        print(rep["text"])
    else:
        print(json.dumps(rep, indent=1, sort_keys=True))
    return 0


def whatif_main(args: argparse.Namespace) -> int:
    """`etch copper whatif`: advisory placement what-if (ROUTE-FEAS2); exit 0 with a report, 2 refused input."""
    import json
    from . import copper_check
    from .design import DesignError
    from .design.feasibility import placement_whatif
    from .etch_lengths import LengthError
    try:
        ctx = copper_check._load(args.context, "context")[0]
        copper = [copper_check._load(p, "copper")[0] for p in args.copper]
        moves = []
        for text in args.move:
            ref, _, vals = text.partition(":")
            nums = vals.split(",") if vals else []
            if not ref or len(nums) not in (2, 3):
                raise DesignError("ROUTE_WHATIF_INPUT", f"--move {text!r}: expected REF:DX,DY[,ROT], e.g. U1:1.5,0,90")
            moves.append(dict(zip(("dx_mm", "dy_mm", "rotate"), nums), ref=ref))
        opts = {k: getattr(args, k) for k in ("cell", "crossing", "top") if getattr(args, k) is not None}
        rep = placement_whatif(ctx, copper, moves=moves, nets=args.nets or None, skip_nets=args.skip_nets,
                               hint=args.hint, **opts)
    except (DesignError, copper_check.CopperCheckError, LengthError) as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "ROUTE_WHATIF_INPUT", "message": str(exc)}})
        return 2
    if args.out:
        with open(args.out, "w", encoding="utf-8") as fh:
            json.dump(rep, fh, indent=1, sort_keys=True)
        print(rep["text"])
    else:
        print(json.dumps(rep, indent=1, sort_keys=True))
    return 0


def check_main(args: argparse.Namespace, bridge_factory: Any = None) -> int:
    """`etch copper check`: exit 0 clean, 1 blocking rows, 2 refused input (twin: etch_copper_check). ``--board``:
    the routing context is read from the host here, complete (etch_ops.read_complete, PLANEAUTO1B)."""
    import json
    from . import copper_check
    from .etch_lengths import LengthError
    try:
        hosted = []
        if getattr(args, "board", None):
            from . import etch_daily, etch_ops
            job = etch_ops.read_complete(bridge_factory(), etch_daily.load_settings(), "pcb.routing.context",
                                         {"path": args.board})
            hosted = [(args.board, {"action": "pcb.routing.context", **job} if isinstance(job, dict) else job)]
        value = copper_check.check_files(args.copper, args.context, top=args.top, out=args.out, host_contexts=hosted,
                                         **{k: getattr(args, k) for k in CHECK_OPTIONS})
    except (copper_check.CopperCheckError, LengthError) as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "COPPER_CHECK_INPUT_INVALID", "message": str(exc)}})
        return 2
    print(json.dumps(value, indent=1))
    if value.get("coverage"):
        print(f"coverage: {value['coverage']['summary']}", file=sys.stderr)
    return 0 if value["ok"] else 1


PREVIEW_OPTIONS = ("check", "region", "focus_net", "focus_violations", "layer", "margin", "diff", "html", "max_move")


def preview_main(args: argparse.Namespace) -> int:
    """`etch copper preview`: exit 0 written, 2 refused input (twin: etch_copper_preview)."""
    import json
    from . import copper_preview
    from .etch_lengths import LengthError
    try:
        value = copper_preview.run(args.copper, args.context, out_dir=args.out, rasterize=args.png,
                                             **{k: getattr(args, k) for k in PREVIEW_OPTIONS})
    except (copper_preview.CopperPreviewError, LengthError) as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}})
        return 2
    except OSError as exc:
        ux.emit_error({"error": {"code": "COPPER_PREVIEW_INPUT_INVALID", "message": str(exc)}})
        return 2
    print(json.dumps(value, indent=1))
    return 0

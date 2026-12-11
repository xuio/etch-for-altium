"""CLI/MCP entry for `etch copper digest` and `etch copper freemap` (offline; see copper_digest)."""
from __future__ import annotations

import argparse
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
                 "via_in_pad_ok", "net", "rules", "drc_options")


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


def check_main(args: argparse.Namespace) -> int:
    """`etch copper check`: exit 0 clean, 1 blocking rows, 2 refused input (twin: etch_copper_check)."""
    import json
    from . import copper_check
    from .etch_lengths import LengthError
    try:
        value = copper_check.check_files(args.copper, args.context, top=args.top, out=args.out,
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

"""Vision-facing etch HTTP CLI. Data-plane hashing stays on the .NET `etch` assembly."""

from __future__ import annotations

import argparse
import dataclasses
import json
import ntpath
import os
from pathlib import Path
import sys
import tempfile
from typing import Any, Callable, NamedTuple

from .etch_product import env_get, env_has
from . import etch_cli_ux as ux
from . import etch_async, etch_actions, etch_board, etch_board_place, etch_lengths, etch_ibis, etch_circuit, etch_daily, design_sparse, etch_design, etch_islands, etch_mcad, etch_netquery, etch_ops, etch_render_doc, etch_resources, etch_snapshot, etch_views, etch_warnings
from .etch_client import _print as _print_full, url_given
from .managed_bridge import JobDetached, JobInterrupted, JobWaitTimeout, ManagedBridgeError
from .schematic_state import DRC_NOT_IN_DOMAIN
from .schematic_surfaces import DigestBudgetError
from .artifacts import sha256_matches

try:  # internal lab verbs: a top-level package of the private ops repository (ops/python on PYTHONPATH)
    import etch_lab
except ImportError:  # pragma: no cover - public package
    etch_lab = None



def _error_code(exc: BaseException) -> str:
    """Stable error code of a client-side exception: its ``code`` attribute, else a registered code that starts its
    message (``"BOARD_PLACE_OFF_BOARD: ..."``, a plain ValueError), else the class name."""
    code = getattr(exc, "code", None)
    if isinstance(code, str) and code:
        return code
    from . import etch_errors
    head = str(exc).split(":", 1)[0] if isinstance(exc, ValueError) else ""
    return head if head in etch_errors.CODES else type(exc).__name__.upper()

class _PendingLength(NamedTuple):
    """A length option's raw text until :func:`_resolve_lengths` parses it (so a refusal carries its error code)."""
    option: str
    text: str
    count: int
    sep: str


def _length_arg(option: str, count: int = 1, sep: str = ",") -> Callable[[str], _PendingLength]:
    """argparse ``type`` for a length option (H170): the text must state its unit ("0.2mm", "8mil"); a list option
    takes ``count`` such lengths separated by ``sep``. The value becomes integer nm in :func:`_resolve_lengths`."""
    def length(text: str) -> _PendingLength:
        return _PendingLength(option, text, count, sep)
    return length


def _resolve_lengths(args: argparse.Namespace) -> None:
    """Every pending length option -> integer nm (a list option -> list of nm); a bare number is ``BARE_LENGTH``
    naming the option, other refusals carry the ``etch_lengths`` codes."""
    for dest, value in list(vars(args).items()):
        if isinstance(value, _PendingLength):
            setattr(args, dest, etch_lengths.parse_length(value.text, value.option) if value.count == 1 else
                    etch_lengths.parse_length_list(value.text, value.option, value.count, value.sep))


def _mm_each(values: list[int]) -> list[float]:
    return [nm / 1_000_000 for nm in values]


def _mm(nm: int | None) -> float | None:
    """Integer nm -> mm for the helpers whose parameter names state mm."""
    return None if nm is None else nm / 1_000_000


#: `etch --inline` for this run (set by main); ETCH_REPLY_INLINE=1 does the same for every run.
_INLINE_RUN = [False]


def _wait_limit(args: argparse.Namespace) -> float | None:
    """The client's job-wait limit: --wait-seconds (handle on timeout) or --wait-timeout (error on timeout)."""
    seconds = getattr(args, "wait_seconds", None)
    if seconds is None:
        return getattr(args, "wait_timeout", None)
    if getattr(args, "wait_timeout", None) is not None:
        raise etch_daily.InputError("ARGUMENT_INVALID", "--wait-seconds and --wait-timeout exclude each other")
    args.wait_seconds = etch_async.wait_seconds(seconds)
    return args.wait_seconds


def _print(value: object) -> None:
    """Every CLI JSON reply under the one inline cap of the MCP replies (etch_ops.reply_inline_max_bytes()): over it
    the spill shape is printed instead (result_file, counts and first rows, paging hint). `etch --inline` or
    ETCH_REPLY_INLINE=1 prints it in full."""
    if _INLINE_RUN[0] or etch_ops.reply_inline_forced() or not isinstance(value, (dict, list)):
        _print_full(value)
        return
    from .mcp_server import capped_value
    reply, _failed, _spilled = capped_value(value)
    _print_full(reply)


def _print_capped(value: object, inline: bool) -> int:
    """`etch call` / `etch host` output under the same inline cap as the MCP reply; --inline prints it all."""
    from . import etch_errors
    value = etch_errors.annotate(value)
    if inline or _INLINE_RUN[0] or etch_ops.reply_inline_forced():
        _print_full(value)
        return 0
    from .mcp_server import capped_value
    reply, failed, _spilled = capped_value(value)
    _print_full(reply)
    return 1 if failed else 0


def _options(raw: str | None, path: Path | None) -> dict:
    text = path.read_text(encoding="utf-8-sig") if path else (raw or "{}")
    value = json.loads(text)
    if not isinstance(value, dict):
        raise etch_daily.InputError("ARGUMENT_INVALID", "options must decode to an object")
    return value


def _caller_path(path: Path) -> Path:
    """CHURN-1: see ``etch_daily.caller_path`` (ETCH_CALLER_CWD when set, else the cwd)."""
    return etch_daily.caller_path(path)


def _caller_out(args: Any) -> Any:
    """RECEIPTFIX1: a relative local ``--out`` (any command) resolves against the caller's directory like
    ``_caller_path``; absolute and host (Windows-looking) paths stay as given; the value keeps its str/Path type."""
    out = getattr(args, "out", None)
    if isinstance(out, (str, Path)) and str(out) and not etch_daily.is_host_path(str(out)):
        resolved = _caller_path(Path(out).expanduser())
        args.out = resolved if isinstance(out, Path) else str(resolved)
    return args

# CALLERPATH1: argparse dests that name a local (or host) input file/dir, or an output file/dir given as --output etc.
_CALLER_INPUTS = frozenset({
    "actual", "approval", "args_file", "assets", "block", "book", "bundle", "candidate_directory", "capture_dir",
    "config", "desired", "desired_positional", "draft", "drc_result", "exchange", "file", "html", "input", "inputs",
    "last_applied", "moved_pads", "observed", "options_file", "output", "params_file", "path", "pcblib_state",
    "placement", "placements", "plan", "policy_file", "pours", "prior_state", "project", "record", "render_result",
    "repo_root", "report", "request", "review", "rooms", "schlib_state", "snapshot", "spec", "state", "symbols",
    "template", "work_dir"})
# Dests that may also hold a non-path value (a preset, a source name, a library name): a str is moved only when the
# file is in the caller's directory (a type=Path value always names a file).
_CALLER_INPUTS_IF_PRESENT = frozenset({"source", "library"})


def _caller_inputs(args: Any) -> Any:
    """CALLERPATH1: under a wrapper that changed directory (``ETCH_CALLER_CWD`` set), every relative local file/dir
    option resolves against the caller's directory, like ``--out`` (RECEIPTFIX1). Absolute and host (Windows-looking)
    paths stay as given; values keep their str/Path type; lists are resolved item by item. Without ETCH_CALLER_CWD
    nothing changes (a relative path already resolves against the cwd)."""
    if not os.environ.get("ETCH_CALLER_CWD"):
        return args

    def resolve(value: Any, if_present: bool) -> Any:
        if not isinstance(value, (str, Path)) or not str(value) or etch_daily.is_host_path(str(value)):
            return value
        path = Path(value).expanduser()
        if path.is_absolute():
            return value
        resolved = etch_daily.caller_path(path)
        if if_present and not isinstance(value, Path) and not resolved.exists():
            return value
        return resolved if isinstance(value, Path) else str(resolved)
    for dest, value in list(vars(args).items()):
        if dest in _CALLER_INPUTS or dest in _CALLER_INPUTS_IF_PRESENT:
            present = dest in _CALLER_INPUTS_IF_PRESENT
            setattr(args, dest, [resolve(item, present) for item in value] if isinstance(value, list)
                    else resolve(value, present))
    return args



def _pull_kind(path: str) -> str:
    lower = path.lower()
    if lower.endswith((".pcblib", ".schlib")):
        return "library"
    if lower.endswith(".schdoc"):
        return "sheet"
    if lower.endswith(".pcbdoc"):
        return "pcb"
    if lower.endswith(".mbadoc"):
        return "mba"
    if lower.endswith(".outjob"):
        return "outjob"
    if lower.endswith(".pcbdwf"):
        return "draftsman"
    if lower.endswith(".dsnwrk"):
        return "workspace"
    if lower.endswith(".prjpcb"):
        return "project"
    raise etch_daily.unsupported_path(path, "etch pull", (".PcbDoc", ".SchDoc", ".PcbLib", ".SchLib", ".PrjPcb",
                                                          ".MbaDoc", ".OutJob", ".PcbDwf", ".DsnWrk"))


def _schematic_desired(path: str) -> bool:
    from .ir_namespace import matches
    from .schematic_state import BUNDLE_SCHEMA, load
    try:
        return matches(load(path).get("schema"), BUNDLE_SCHEMA)
    except (OSError, ValueError, json.JSONDecodeError, KeyError):
        return False


# --------------------------------------------------------------------------- daily mode

def _add_staging_flags(parser: argparse.ArgumentParser, *, restamp: bool = True, assets: bool = True) -> None:
    parser.add_argument("--release", action="store_true",
                        help="Release strictness: no restamp, electrical risks block, render findings fail")
    parser.add_argument("--overwrite-host", action="store_true",
                        help="Replace a host slot copy that changed since this machine last synced it")
    if restamp:
        parser.add_argument("--no-restamp", action="store_true",
                            help="Never rewrite a stale desired-bundle content_hash client-side")
    if assets:
        parser.add_argument("--assets", type=Path, help="Local directory holding the desired bundle's model assets")


def _schematic_scope(args: argparse.Namespace, kind: str) -> None:
    """``etch pull --scope schematic``: only a SchDoc (bundle) or a PrjPcb (index + one bundle per sheet)."""
    if getattr(args, "scope", None) == "schematic" and kind not in {"sheet", "project"}:
        raise etch_daily.InputError("ARGUMENT_INVALID", "etch pull --scope schematic takes a .SchDoc or .PrjPcb")


def _state_dir() -> Path | None:
    try:
        return etch_daily.load_settings().state_dir
    except (ValueError, OSError):
        return None


def _warn(args: argparse.Namespace, lines: list[str], scope: str | None) -> None:
    """Print warnings on stderr; a long one already shown for this scope (snapshot handle) becomes a short code
    (``etch describe-warning CODE``; ``etch --verbose`` / ETCH_VERBOSE=1 prints every one in full)."""
    for line in etch_warnings.compact(lines, scope=scope, state_dir=_state_dir(), verbose=getattr(args, "verbose", False)):
        print(line, file=sys.stderr)


def _describe_warning(args: argparse.Namespace) -> int:
    text = etch_warnings.describe(args.code, _state_dir())
    if text is None:
        ux.emit_error({"error": {"code": "UNKNOWN_WARNING", "message": f"no warning {args.code!r} recorded on this "
                                    "machine (codes look like SNAP-LIBS-3f2a1c; rerun the command with --verbose)"}}, indent=None)
        return 2
    print(text)
    return 0


def _empty_export_exit(document: dict) -> int:
    """An export with 0 components is printed but is not a success (exit 1, never cached; see etch_ops.export)."""
    if document.get("components"):
        return 0
    print("WARNING: the export has 0 components (empty design state; nothing was cached); exit 1", file=sys.stderr)
    return etch_snapshot.EMPTY_EXIT


def _load_export(args: argparse.Namespace, project: str | None) -> dict:
    """A snapshot's stored export (``--snapshot``/ETCH_SNAPSHOT, no host), a saved export .json (no host) or a
    fresh/cached ``etch export``; snapshot and partial-export warnings go to stderr."""
    handle = etch_snapshot.handle_from(args)
    if handle:
        read = etch_snapshot.read_export(etch_daily.load_settings(), handle, operand=project)
        _warn(args, read.warnings, read.handle)
        document = read.document
        args._snapshot_exit = read.exit_code
    elif not project:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "name the project (.PrjPcb), a saved export (.json) or --snapshot HANDLE")
    elif project.lower().endswith(".json"):
        document = json.loads(Path(project).expanduser().read_text(encoding="utf-8"))
    else:
        bridge = _bridge(args)
        document = etch_ops.export(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), project,
                                   use_cache=not args.no_cache)
    document = etch_design.upgrade(document)       # a saved or stored export of an earlier version reads as current
    for line in etch_ops.partial_warnings(document):
        print(line, file=sys.stderr)
    return document


def _json_object(text: str, flag: str) -> dict:
    """A JSON object given inline or as a path to a JSON file."""
    path = Path(text).expanduser()
    inline = text.lstrip().startswith(("{", "["))
    if not inline and not path.is_file() and (path.suffix.lower() == ".json" or "/" in text or "\\" in text):
        raise ValueError(f"{flag}: file not found: {text}")
    value = json.loads(path.read_text(encoding="utf-8-sig") if not inline and path.is_file() else text)
    if not isinstance(value, dict):
        raise ValueError(f"{flag} needs a JSON object")
    return value


def _islands(args: argparse.Namespace) -> int:
    """``etch islands``: DC-separated net groups and what bridges them (over the design export)."""
    try:
        document = _load_export(args, args.project)
        report = etch_islands.analyse(document, r_bridge=etch_islands.parse_threshold(args.r_bridge),
                                      rules=etch_islands.load_rules(args.rules), main=args.main)
    except etch_snapshot.SnapshotError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}}, indent=None)
        return 2
    except (etch_islands.IslandsError, ValueError, OSError) as exc:
        ux.emit_error({"error": {"code": "ISLANDS_" + type(exc).__name__.upper(), "message": str(exc)}}, indent=None)
        return 2
    if args.json:
        from .mcp_server import island_sections
        _print(island_sections(report, args.sections))
    else:
        print("\n".join(etch_islands.format_text(report)))
    return getattr(args, "_snapshot_exit", 0)


def _netq_error(exc: BaseException) -> int:
    code = (exc.code if isinstance(exc, etch_snapshot.SnapshotError) else "QUERY_INVALID"
            if isinstance(exc, etch_netquery.QueryError) else "QUERY_INPUT_" + type(exc).__name__.upper())
    ux.emit_error({"error": {"code": code, "message": str(exc)}}, indent=None)
    return 2


def _ask_design(args: argparse.Namespace) -> int:
    """``etch ask``: a declarative read-only question over the compiled design (export, saved .json or snapshot)."""
    try:
        document = _load_export(args, args.project)
        result = etch_netquery.query(document, args.source, where=args.where or [],
                                     select=[name.strip() for name in args.select.split(",")] if args.select else None,
                                     limit=args.limit, variant=args.variant, sort=args.sort, group_by=args.group_by)
    except (etch_snapshot.SnapshotError, ValueError, OSError) as exc:
        return _netq_error(exc)
    if args.json:
        _print(result)
    else:
        print("\n".join(etch_netquery.format_text(result)))
    return getattr(args, "_snapshot_exit", 0)


def _erc_read(args: argparse.Namespace, project: str) -> dict:
    """The ERC configuration: a saved ``project.options.pull`` .json (no host) or a live native read of the project."""
    if project.lower().endswith(".json"):
        return etch_netquery.erc_config(json.loads(Path(project).expanduser().read_text(encoding="utf-8")))
    bridge = _bridge(args)
    return etch_ops.erc_config(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), project)


def _summary(args: argparse.Namespace) -> int:
    """``etch summary``: one-call project overview; folds in the ERC configuration of a live project."""
    try:
        document = _load_export(args, args.project)
        erc = None
        if args.erc:
            erc = _erc_read(args, args.erc)
        elif (args.project or "").lower().endswith(".prjpcb") and not etch_snapshot.handle_from(args) and not args.no_erc:
            erc = _erc_read(args, args.project)
        result = etch_netquery.summary(document, erc=erc)
    except (etch_snapshot.SnapshotError, ValueError, OSError) as exc:
        return _netq_error(exc)
    if args.json:
        _print(result)
    else:
        print("\n".join(etch_netquery.format_summary(result)))
    return getattr(args, "_snapshot_exit", 0)


def _erc_config(args: argparse.Namespace) -> int:
    """``etch erc-config``: the project's ERC levels and connection matrix (native read, no compile)."""
    try:
        result = _erc_read(args, args.project)
    except (ValueError, OSError) as exc:
        return _netq_error(exc)
    if args.json:
        _print(result)
    else:
        print("\n".join(etch_netquery.format_erc(result, all_rows=args.all)))
    return 0


def _snapshot_operand(parser: argparse.ArgumentParser) -> None:
    """``--snapshot HANDLE`` on a subcommand that reads the export (as islands/view/export): no host contact."""
    parser.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                        help="read the export of this `etch snapshot` handle; never contacts Altium (also ETCH_SNAPSHOT)")


def _circuit_error(exc: BaseException) -> int:
    if isinstance(exc, etch_snapshot.SnapshotError):
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}}, indent=None)
        return 2
    ux.emit_error({"error": {"code": "CIRCUIT_" + type(exc).__name__.upper(), "message": str(exc)}}, indent=None)
    return 2


def _trace_args(args: argparse.Namespace) -> dict:
    return {"through": args.through, "stop": args.stop, "max_fanout": args.max_fanout, "stop_kinds": args.stop_kinds}


def _trace(args: argparse.Namespace) -> int:
    """``etch trace``: parts and nets within N part-hops of a net/part, stopping at supply/ground nets."""
    try:
        document = _load_export(args, args.project)
        report = etch_circuit.trace(document, nets=args.net, parts=args.part, depth=args.depth, **_trace_args(args))
    except (ValueError, OSError) as exc:
        return _circuit_error(exc)
    if args.json:
        _print(report)
    else:
        print("\n".join(etch_circuit.format_trace(report)))
    return getattr(args, "_snapshot_exit", 0)


def _spice(args: argparse.Namespace) -> int:
    """``etch spice``: a SPICE sub-circuit of a selection (values from the BOM, never invented)."""
    try:
        etch_circuit.canonical_dialect(args.dialect)
        document = _load_export(args, args.project)
        result = etch_circuit.spice(document, parts=args.parts, nets=args.nets, depth=args.depth, sheets=args.sheet,
                                    ground=args.ground, name=args.name, dialect=args.dialect, ports=args.port,
                                    close=args.close, leak=args.leak, **_trace_args(args))
    except (ValueError, OSError) as exc:
        return _circuit_error(exc)
    if args.out:
        Path(args.out).expanduser().write_text(result["netlist"], encoding="utf-8")
    if args.json:
        _print(result)
    elif not args.out:
        sys.stdout.write(result["netlist"])
    for row in result["review"]:
        print(f"REVIEW {row.get('designator', '-')} [{row['kind']}] {row['issue']}", file=sys.stderr)
    if result["incomplete"] and not args.allow_incomplete:
        print(f"etch spice: incomplete netlist ({sum(r['kind'] in etch_circuit.INCOMPLETE_KINDS for r in result['review'])} "
              "parts left out); pass --allow-incomplete to accept", file=sys.stderr)
        return etch_circuit.INCOMPLETE_EXIT
    return getattr(args, "_snapshot_exit", 0)


def _view(args: argparse.Namespace) -> int:
    """``etch view``: one compact view of the design export (a saved export .json needs no host)."""
    try:
        project, target = etch_views.split_operands(args.operands)
        handle = etch_snapshot.handle_from(args)
        exit_code = 0
        if handle:
            read = etch_snapshot.read_export(etch_daily.load_settings(), handle, operand=project)
            _warn(args, read.warnings, read.handle)
            document, exit_code = read.document, read.exit_code
        elif project is None:
            raise etch_views.ViewError("name the project (.PrjPcb), a saved export (.json) or --snapshot HANDLE")
        elif project.lower().endswith(".json"):
            document = json.loads(Path(project).expanduser().read_text(encoding="utf-8"))
        else:
            bridge = _bridge(args)
            document = etch_ops.export(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), project,
                                       use_cache=not args.no_cache)
        document = etch_design.upgrade(document)
        # A partial export (live or saved) still renders, but never silently as if it were complete.
        for line in etch_ops.partial_warnings(document):
            print(line, file=sys.stderr)
        if document.get("partial") and not document.get("failed_scopes"):
            print("WARNING: this export is partial (a design scope could not be read); the view may be incomplete",
                  file=sys.stderr)
        filters = etch_views.Filters(sheet=args.sheet, net=args.net_glob, part=args.part_glob, fitted_only=args.fitted_only)
        text = etch_views.render(document, args.kind, target=target, within=_mm(args.within_nm), filters=filters, fmt=args.view_format)
    except etch_snapshot.SnapshotError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc)}}, indent=None)
        return 2
    except (etch_views.ViewError, OSError, json.JSONDecodeError) as exc:
        ux.emit_error({"error": {"code": "VIEW_" + type(exc).__name__.upper(), "message": str(exc)}}, indent=None)
        return 2
    if text:
        print(text)
    return exit_code


def _snapshot_read(args: argparse.Namespace) -> int:
    """``etch snapshot --list`` / ``--show [H]`` / ``--scope NAME`` / ``--prune``: stored data only, no host."""
    settings = etch_daily.load_settings()
    if args.prune:
        result = etch_snapshot.prune(settings, args.project, keep=args.keep)
        if args.json or not sys.stdout.isatty():
            _print(result)
        else:
            etch_daily.emit_lines([f"pruned {len(result['removed'])} snapshot(s), kept {len(result['kept'])}"
                                   f"{', swept ' + str(len(result['swept'])) + ' leftover(s)' if result['swept'] else ''}"]
                                  + [f"  removed {name}" for name in result["removed"]])
        return 0
    if args.list:
        rows = etch_snapshot.listing(settings)
        if args.json or not sys.stdout.isatty():
            _print(rows)
        else:
            etch_daily.emit_lines([f"{row['handle']} {row['status']} {row['project']} {row['created_at']}" for row in rows]
                                  or ["no snapshots"])
        return 0
    handle = args.show_handle or args.project or etch_snapshot.handle_from(args)
    if not handle:
        raise etch_snapshot.SnapshotError("SNAPSHOT_NOT_FOUND", "name a project to snapshot, or a handle (--show H / ETCH_SNAPSHOT)")
    snapshot = etch_snapshot.open_snapshot(settings, handle)
    if args.scope:
        _warn(args, snapshot.warnings(), snapshot.handle)
        _print(snapshot.scope(args.scope))
        return 0
    summary = snapshot.summary()
    if args.json or not sys.stdout.isatty():
        _print(summary)
    else:
        etch_daily.emit_lines(etch_snapshot.summary_lines(summary))
    return 0


def _design_compile(args: argparse.Namespace) -> int:
    """``etch design compile``: a design source .py -> canonical project IR JSON, offline (no host, no Altium).

    IR-2: when parts bind Symbol/Footprint objects, the splitter also writes one library bundle per library
    (``<library>.desired.json``) and the link data (``<board>.links.json``) next to the IR.
    """
    from .design import DesignError, canonical_bytes, compile_file, split_documents
    try:
        warnings: list[str] = []
        ir = compile_file(str(args.source), warnings=warnings)
    except DesignError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc).splitlines()[0], "findings": exc.findings}})
        return 1
    except (OSError, SyntaxError, ImportError) as exc:
        ux.emit_error({"error": {"code": "DESIGN_SOURCE_UNREADABLE", "message": f"{args.source}: {exc}"}})
        return 2
    files = {args.out: canonical_bytes(ir) + b"\n"}
    for name, doc in split_documents(ir).items():
        if args.out.parent / name == args.out:
            ux.emit_error({"error": {"code": "DESIGN_CHECK_FAILED", "message": f"-o {args.out} collides with the split "
                                     f"document {name}; choose another IR file name", "findings": []}})
            return 1
        files[args.out.parent / name] = canonical_bytes(doc) + b"\n"
    summary = {"out": str(args.out), "content_hash": ir["content_hash"], "parts": len(ir.get("parts") or {}),
               "nets": len(ir.get("netlist") or []), "documents": sorted(p.name for p in files if p != args.out)}
    if warnings:
        summary["warnings"] = warnings
    if args.check:
        stale = [str(p) for p, data in files.items() if (p.read_bytes() if p.is_file() else None) != data]
        if stale:
            ux.emit_error({"error": {"code": "DESIGN_IR_STALE", "message": f"{stale[0]} is missing or differs from the "
                                     f"compiled source; rerun without --check", "content_hash": ir["content_hash"],
                                     "stale": stale}})
            return 1
        _print({**summary, "check": "current"})
        return 0
    args.out.parent.mkdir(parents=True, exist_ok=True)
    for path, data in files.items():
        path.write_bytes(data)
    _print(summary)
    return 0


def _device_sheet(args: argparse.Namespace, bridge=None) -> int:
    """U04 device sheets: list (offline), plan (offline, sealed), apply (hash-bound schematic.block.apply)."""
    from . import etch_device_sheet
    try:
        host_map: dict[str, str] = {}
        for item in getattr(args, "host_map", None) or []:
            host, sep, local = item.partition("=")
            if not sep or not host.strip() or not local.strip():
                raise etch_device_sheet.DeviceSheetError("DEVICE_SHEET_HOST_MAP_INVALID", "--host-map takes HOST=LOCAL",
                                                         value=item)
            host_map[host.strip()] = local.strip()
        if args.device_sheet_mode == "list":
            _print(etch_device_sheet.list_sheets(args.project, host_map=host_map))
            return 0
        if args.device_sheet_mode == "plan":
            value = etch_device_sheet.plan(args.project, sheet=args.sheet, target=args.target,
                                           target_sha256=args.target_sha256, at_nm=json.loads(args.at_nm),
                                           size_nm=json.loads(args.size_nm), stable_id=args.stable_id, name=args.name,
                                           host_map=host_map)
            args.out.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")
            _print({"plan_sha256": value["plan_sha256"], "sheet": value["sheet"], "target": value["target"]})
            return 0
        stager = etch_daily.Stager(bridge, etch_daily.load_settings())
        plan_doc = json.loads(args.plan.read_text(encoding="utf-8"))
        _print(etch_device_sheet.apply(bridge, plan_doc, receipt=args.receipt, if_hash=args.if_hash, dry_run=args.dry_run,
                                       current_sha256=lambda: stager.remote_sha256(plan_doc["target"]["path"])))
        return 0
    except etch_device_sheet.DeviceSheetError as error:
        _print({"error": {"code": error.code, "message": str(error), "details": error.details}})
        return 2


def _reuse(args: argparse.Namespace, bridge) -> int:
    from . import etch_reuse
    log = lambda line: print(line, file=sys.stderr)  # noqa: E731
    try:
        if args.reuse_mode == "capture":
            block = etch_reuse.live_capture(bridge, pcb=args.pcb, book=etch_reuse.load_json(args.book), page_key=args.page,
                                            anchor=args.anchor, block_id=args.block_id, margin_nm=round(args.margin_mm * 1_000_000))
            etch_reuse.write_json(args.out, block)
            _print({"block": str(args.out), "block_sha256": block["block_sha256"], "parts": block["schematic"]["designators"],
                    "copper": len(block["pcb"]["copper"]), "nets": block["pcb"]["nets"]})
            return 0
        if args.reuse_mode == "plan":
            value = etch_reuse.live_plan(bridge, etch_reuse.verify_block(etch_reuse.load_json(args.block)),
                                         etch_reuse.load_json(args.book), pcb=args.pcb,
                                         placements=json.loads(args.placements.read_text()))
            etch_reuse.write_json(args.out, value)
            if args.json or not sys.stdout.isatty():
                _print({k: value[k] for k in ("plan_sha256", "empty", "book_changed", "applicable", "conflicts", "instances")})
            etch_daily.emit_lines(etch_reuse.format_plan(value))
            return 3 if value["conflicts"] else 0
        if args.reuse_mode == "pcb-plan":
            value = etch_reuse.live_pcb_plan(bridge, etch_reuse.verify_block(etch_reuse.load_json(args.block)), pcb=args.pcb,
                                             placements=json.loads(args.placements.read_text()))
            etch_reuse.write_json(args.out, value)
            _print({k: value[k] for k in ("plan_sha256", "empty", "applicable", "conflicts", "target")})
            return 3 if value["conflicts"] else 0
        if args.reuse_mode == "pcb-apply":
            stager = etch_daily.Stager(bridge, etch_daily.load_settings())
            _print(etch_reuse.live_pcb_apply(bridge, etch_reuse.load_json(args.plan), pcb=args.pcb, receipt=args.receipt,
                                             current_sha256=lambda: stager.remote_sha256(args.pcb), if_hash=args.if_hash,
                                             dry_run=args.dry_run, allow_locked=args.allow_locked))
            return 0
        stager = etch_daily.Stager(bridge, etch_daily.load_settings())
        _print(etch_reuse.live_apply(bridge, stager, etch_reuse.load_json(args.plan), pcb=args.pcb, project=args.project,
                                     target=args.target, book_path=str(args.book), library=args.library,
                                     library_hashes=args.library_hashes, template=args.template, log=log,
                                     allow_locked=args.allow_locked, sheets=etch_ops.sheets, eco=etch_ops.eco))
        return 0
    except etch_reuse.ReuseError as error:
        _print({"error": {"code": error.code, "message": str(error), "details": error.details}})
        return 2


def _bridge(args: argparse.Namespace):
    """Client for the host: etch config/env fill url + token; waits never time out a healthy job.
    Refused (SNAPSHOT_UNSUPPORTED) while a snapshot handle is selected."""
    etch_snapshot.refuse_live(args, f"etch {getattr(args, 'command', None) or 'this command'}")
    def announce(job: dict) -> None:
        print(f"etch: job {job.get('id')} {job.get('action') or ''} {job.get('status') or ''}".rstrip(), file=sys.stderr)

    bridge = etch_daily.configured_bridge(args, wait_timeout_s=_wait_limit(args),
                                          cancel_on_interrupt=True, detach=bool(getattr(args, "detach", False)),
                                          on_submit=announce,
                                          on_warning=lambda text: print(f"etch: WARNING: {text}", file=sys.stderr))
    if not getattr(args, "json", False) and dataclasses.is_dataclass(bridge):
        # Job progress while waiting: a redrawn bar with the ETA on a TTY, plain lines when piped, nothing with --json.
        from . import etch_progress
        quiet = dataclasses.replace(bridge, on_submit=None, on_poll=None, detach=False)
        fallback = etch_daily.ActivityProgress(lambda: quiet) if sys.stderr.isatty() else None
        bridge = dataclasses.replace(bridge, on_poll=etch_progress.JobProgressDisplay(fallback=fallback))
    _warn_version_mismatch(bridge, args)
    return bridge


_VERSION_CHECKED = False


def _warn_version_mismatch(bridge, args: argparse.Namespace) -> None:
    """Ordinary commands print one WARNING line when client and host versions differ; never fails a command."""
    global _VERSION_CHECKED
    if _VERSION_CHECKED or getattr(args, "command", None) in {"doctor", "dev", "upgrade"} or os.environ.get("ETCH_NO_VERSION_CHECK"):
        return
    _VERSION_CHECKED = True
    try:
        line = etch_ops.version_warning(bridge, etch_daily.load_settings().state_dir)
    except Exception:
        return
    if line:
        print(line, file=sys.stderr)


def _with(bridge, **changes):
    return dataclasses.replace(bridge, **changes) if dataclasses.is_dataclass(bridge) else bridge


def _access_log_lines(value: dict) -> list[str]:
    """`etch log` as a short table: time, client, action, read/change, targets (file names), result, ms."""
    lines = ["etch changes are PAUSED in Altium's etch panel (reads still work)"] if value.get("paused") else []
    rows = value.get("rows") or []
    if not rows:
        return lines + ["access log is empty"]
    for row in rows:
        client = row.get("client") or "other"
        if row.get("client_label"):
            client += f" ({row['client_label']})"
        remote = str(row.get("remote") or "")
        if remote and not (remote.startswith("127.") or remote in ("::1", "::ffff:127.0.0.1")):
            client += f" @{remote}"   # a remote client: show where the request came from
        targets = ", ".join(str(t).replace("\\", "/").rsplit("/", 1)[-1] for t in row.get("targets") or [])
        lines.append(f"{str(row.get('time_utc', ''))[:19]}  {client:<10} {row.get('action', ''):<32} {row.get('kind', ''):<6} "
                     f"{row.get('result', ''):<24} {row.get('duration_ms', 0):>8.0f} ms  {targets}".rstrip())
    return lines


def _profile_command(args: argparse.Namespace) -> int:
    """`etch profile start|stop|status|report|trace|clear` (docs/PROFILING.md)."""
    from .etch_profile import report_lines, write_trace
    bridge = _bridge(args)
    top = max(1, min(args.top, 500))
    action = args.profile_action
    if action == "start":
        value = bridge.profile_start(scope=args.scope, max_events=args.max_events, include_details=args.details)
        _emit(value, report_lines(value, top=0)[:2] + ["profiling started; `etch profile report` reads it, `etch profile stop` ends it"], args)
    elif action == "stop":
        value = bridge.profile_stop()
        _emit(value, report_lines(value, top=top), args)
    elif action in ("status", "report"):
        value = bridge.profile_status(top=top, jobs=args.job)
        _emit(value, report_lines(value, top=top) if action == "report" else report_lines(value, top=top)[:2], args)
    elif action == "trace":
        out = write_trace(args.out or _caller_path(Path("etch-profile-trace.json")), bridge.profile_trace(jobs=args.job))
        value = {"trace": str(out), "events": len(json.loads(out.read_text(encoding="utf-8")).get("traceEvents") or [])}
        _emit(value, [f"wrote {out} ({value['events']} trace events; open in https://ui.perfetto.dev or speedscope)"], args)
    else:
        value = bridge.profile_clear()
        _emit(value, ["profiler stopped and cleared"], args)
    return 0


def _profile_flags(argv: list[str]) -> tuple[bool, Path | None, list[str]]:
    """`etch <command> ... --profile [--profile-trace FILE]`: the flags are taken out anywhere before ``--``."""
    rest: list[str] = []
    profile, trace = False, None
    items = iter(enumerate(argv))
    for index, value in items:
        if value == "--":
            rest += argv[index:]
            break
        if value == "--profile":
            profile = True
        elif value == "--profile-trace" or value.startswith("--profile-trace="):
            profile = True
            if "=" in value:
                trace = Path(value.split("=", 1)[1])
            else:
                nxt = next(items, None)
                trace = Path(nxt[1]) if nxt else None
        else:
            rest.append(value)
    return profile, trace, rest


def _profiled_main(argv: list[str], trace_path: Path | None) -> int:
    """Start profiling (unless a session already runs), run the command, stop, print the report for its jobs on stderr."""
    from .etch_profile import CLIENT, merge_trace, report_lines, write_trace
    try:
        args, _ = _main(argv, parser_only=True).parse_known_args(argv)
        args.url_explicit = url_given(argv) or env_has("ETCH_URL")
        bridge = etch_daily.configured_bridge(args)
        already = bool(bridge.profile_status(top=1).get("enabled"))
        if not already:
            bridge.profile_start()
    except (SystemExit, Exception) as exc:   # noqa: BLE001 - profiling must never stop the command itself
        _note(f"--profile: profiling unavailable ({getattr(exc, 'code', None) or exc}); running without it")
        return _main(argv)
    CLIENT.start()
    try:
        return _main(argv)
    finally:
        CLIENT.stop()
        try:
            if not already:
                bridge.profile_stop()
            jobs = list(CLIENT.job_ids) or None
            report = bridge.profile_status(top=15, jobs=jobs)
            print("\n".join(["", "etch profile:"] + report_lines(report, client=CLIENT.summary(), top=15)), file=sys.stderr)
            if trace_path is not None:
                write_trace(trace_path, merge_trace(bridge.profile_trace(jobs=jobs), CLIENT.trace_events()))
                print(f"etch profile: trace written to {trace_path}", file=sys.stderr)
        except Exception as exc:   # noqa: BLE001
            _note(f"--profile: could not read the profile ({exc})")


def _emit(value: dict, lines: list[str], args: argparse.Namespace) -> None:
    if getattr(args, "json", False) or not sys.stdout.isatty():
        _print(value)
    else:
        for line in lines:
            print(line)


def _note(message: str) -> None:
    print("etch: " + message, file=sys.stderr)


def _prepare_library(args: argparse.Namespace, bridge, options: dict, *, restamp: bool) -> etch_ops.PreparedLibrary:
    """Resolve library + desired to host paths: stage local files, restamp stale desired hashes."""
    return etch_ops.prepare_library(bridge, args.path, args.desired, options, restamp=restamp,
                                    overwrite_host=getattr(args, "overwrite_host", False),
                                    assets=getattr(args, "assets", None), log=_note)


PLAN_ID_HELP = "Stored plan id (plan_id of a plan reply); path, bundles, plan file and hash resolve server-side"
STRICT_APPLY_HELP = "Refuse any document change since the plan (no scope rebase)"


def _need(args: argparse.Namespace, *names: str) -> None:
    """Without --plan-id the classic path/file flags stay required."""
    missing = [name for name in names if not getattr(args, name, None)]
    if missing:
        flags = ", ".join(name if name == "path" else "--" + name.replace("_", "-") for name in missing)
        raise etch_daily.InputError("ARGUMENT_INVALID", f"{flags} required without --plan-id")


def _plan_id_options(args: argparse.Namespace) -> dict:
    options = _options(args.options, args.options_file)
    if getattr(args, "strict", False):
        options["strict"] = True
    return options


def _daily_apply(args: argparse.Namespace, bridge) -> int:
    if args.plan_id:
        _print(bridge.apply_plan_id(args.plan_id, **_plan_id_options(args)))
        return 0
    _need(args, "path", "desired")
    def show_plan(summary: dict, strict: bool) -> None:
        etch_daily.emit_lines(etch_daily.format_plan(summary, color=sys.stderr.isatty(), strict=strict,
                                                     specs=etch_daily.desired_specs(args.desired)))

    value, lines, code = etch_ops.apply_library(
        bridge, args.path, args.desired, options=_options(args.options, args.options_file), dry_run=args.dry_run,
        require_risk_approval=args.require_risk_approval, release=args.release, no_restamp=args.no_restamp,
        overwrite_host=args.overwrite_host, assets=args.assets, detach=args.detach, full=args.full,
        log=_note, on_plan=show_plan)
    _emit(value, lines, args)
    return code


def _staged_plan(args: argparse.Namespace, bridge, options: dict) -> dict:
    """``etch release plan`` for a library: stage local files, then print the compact diff to stderr."""
    waiter = _with(bridge, detach=False) if (etch_daily.is_local_file(args.path) or
                                             etch_daily.is_local_file(args.desired)) else bridge
    prepared = _prepare_library(args, waiter, options, restamp=not (args.no_restamp or args.release))
    try:
        value = waiter.plan_library_state(prepared.library, prepared.desired, **{**options, **prepared.extra})
        from . import library_sparse
        library_sparse.refuse_violations(value, prepared.notes.get("patch"))
        summary = etch_daily.summarize_plan(value)
        etch_daily.emit_lines(etch_daily.format_plan(summary, color=sys.stderr.isatty(), strict=args.release,
                                                     specs=etch_daily.desired_specs(args.desired)))
        if prepared.notes["staged"] or prepared.notes["restamped"]:
            value = {**value, "staged": prepared.notes["staged"], "restamped": prepared.notes["restamped"]}
        return value
    finally:
        prepared.cleanup()


_DOCUMENT_RENDER_FLAGS = ("part", "net", "region", "region_absolute", "layers", "size", "all_sheets", "pdf", "force", "drc",
                          "violation", "highlight_part", "net_class", "component_class", "query", "highlight_mode")


def _render(args: argparse.Namespace, bridge) -> tuple[dict, int]:
    if etch_render_doc.is_document(args.path):
        if args.only or args.strict or args.detach or getattr(args, "camera_distance", None) is not None or getattr(args, "camera_fov", None) is not None:
            raise etch_daily.InputError("ARGUMENT_INVALID", "--only/--strict/--detach/--camera-distance/--camera-fov apply to library renders, not documents")
        parts = [item.strip() for raw in args.part for item in raw.split(",") if item.strip()]
        try:
            views = etch_render_doc.document_views(getattr(args, "views", None), _options(args.options, args.options_file))
        except ValueError as exc:
            raise etch_daily.InputError("ARGUMENT_INVALID", str(exc)) from None
        value = etch_render_doc.render_documents(
            _with(bridge, detach=False), args.path, args.output_directory, size=etch_render_doc.parse_size(args.size),
            layers=etch_render_doc.parse_layers(args.layers), parts=parts, margin=_mm(args.margin_nm), net=args.net,
            region=etch_render_doc.parse_region(args.region), region_absolute=args.region_absolute,
            all_sheets=args.all_sheets, pdf=args.pdf,
            force=args.force, overwrite_host=args.overwrite_host, log=_note, drc=getattr(args, "drc", False),
            violation=getattr(args, "violation", None), projection=getattr(args, "projection", None),
            highlight_parts=getattr(args, "highlight_part", None), net_classes=getattr(args, "net_class", None),
            component_classes=getattr(args, "component_class", None), query=getattr(args, "query", None),
            highlight_mode=getattr(args, "highlight_mode", None), views=views)
        return value, 0
    used = [flag for flag in _DOCUMENT_RENDER_FLAGS if getattr(args, flag, None)]
    if used:
        raise etch_daily.InputError("ARGUMENT_INVALID", "--" + ", --".join(flag.replace("_", "-") for flag in used) + " apply to SchDoc/PcbDoc/PrjPcb renders")
    options = _options(args.options, args.options_file)
    if getattr(args, "views", None):
        if options.get("views"):
            raise etch_daily.InputError("ARGUMENT_INVALID", "pass the views once: --views or --options '{\"views\": [...]}', not both")
        try:
            options = dict(options, views=etch_render_doc.parse_views(args.views))
        except ValueError as exc:
            raise etch_daily.InputError("ARGUMENT_INVALID", str(exc)) from None
    for flag, key in (("camera_distance", "camera_distance"), ("camera_fov", "camera_fov_deg")):
        if getattr(args, flag, None) is not None:
            options = dict(options or {}, **{key: getattr(args, flag)})
    return etch_ops.render(bridge, args.path, args.output_directory, only=args.only,
                           options=options, strict=args.strict or args.release,
                           overwrite_host=args.overwrite_host, detach=args.detach, projection=getattr(args, "projection", None), log=_note)


def _status_lines(value: dict) -> list[str]:
    documents = value.get("documents") or []
    lines = [f"host sync status: {len(documents)} document(s)"
             + (f", focused {value['focused']}" if value.get("focused") else "")]
    if isinstance(value.get("loaded_build"), dict):
        lines.append(etch_ops.loaded_build_line(value["loaded_build"]))
    setting = value.get("export_on_save")
    if isinstance(setting, dict):
        waiting = f", waiting: {setting['waiting_reason']}" if setting.get("waiting_reason") else ""
        lines.append(f"export on save: {'on' if setting.get('enabled') else 'off'} ({setting.get('source')}; "
                     f"server.json {setting.get('key') or 'exportOnSave'}), {setting.get('pending') or 0} pending{waiting}")
    for row in documents:
        job = f"  job {row['job_id']}" if row.get("job_id") else ""
        lines.append(f"  {str(row.get('state')):<10} {str(row.get('kind')):<8} {row.get('path')}"
                     f"  {row.get('updated_utc') or ''}{job}".rstrip())
        if row.get("error"):
            lines.append(f"             error: {row['error']}")
        if row.get("note"):
            lines.append(f"             note: {row['note']}")
    return lines


def _hint(exc: BaseException, args: argparse.Namespace) -> str | None:
    return etch_daily.error_hint(exc, url=getattr(args, "url", etch_daily.DEFAULT_URL), timeout=getattr(args, "timeout", 30))


#: The verbs `etch --help` shows, grouped (owner decision 2026-09-26: a short daily surface; groups 2026-12-05).
CORE_COMMANDS = ux.VISIBLE_COMMANDS


#: Inputs that may be a local file or an absolute host path (etch_daily.require_input_path), per command.
#: Not ``fetch``: its path is where the host copy lands, and a missing local file is simply fetched.
_INPUT_PATHS = {"check": ("path",), "sync": ("project",), "eco": ("project",), "outputs": ("project",),
                "render": ("path",), "pull": ("path",), "apply": ("path", "desired", "desired_positional"),
                "export": ("project",), "islands": ("project",), "ask": ("project",), "summary": ("project",),
                "erc-config": ("project",), "trace": ("project",), "spice": ("project",),
                "snapshot": ("project",), "find": ("document",), "show": ("document",), "open": ("project",),
                "board": ("project",), "state": ("project",), "mcad": ("project", "exchange"), "project": ("project", "prjpcb", "footprint_library"), "diff": ("project", "against"),
                **{f"pcb {name}": ("source",) for name in ("geometry", "under", "gaps", "net", "clearance", "distance",
                                                          "pair", "reference")},
                "pcb copper-at": ("input",), "pcb place-audit": ("source", "annotations"), "copper digest": ("context", "copper"), "copper freemap": ("context", "copper"), "copper check": ("copper", "context", "rules", "drc_options", "net_classes"), "copper fanout": ("context", "copper"), "copper feasibility": ("context", "copper"), "copper whatif": ("context", "copper"), "model": ("library",), "ipc": ("inputs",), "sheets": ("project", "links", "footprint_library"),
                "import": ("path",), "adopt": ("path",), "release verify": ("bundle",), "release review-plan": ("plan",),
                # release plan/apply/review and evidence check: the design path may be absent (an offline plan of a
                # bundle, a saved-report check); their bundle and plan inputs must exist
                "release plan": ("desired", "desired_positional"), "release apply": ("desired", "desired_positional", "plan"),
                "release review": ("plan",), "drift": ("input",), "status": ("input",), "lint": ("path",), "cross-probe": ("project",),
                "upgrade-gate-run": ("project",)}


#: Inputs these protocol verbs pass to the plugin unchanged: they must be absolute host paths (nothing is staged).
_HOST_ONLY_PATHS = {"cross-probe": ("project", "pcb"), "upgrade-gate-run": ("project", "pcb", "pcblib", "schlib"),
                    "swap-optimize-probe": ("project", "pcb"), "pin-swap-option-set": ("pcb",), "pcb stitch": ("pcb",), "pcb route": ("pcb",)}


def _require_input_paths(args: argparse.Namespace) -> None:
    """A missing relative/POSIX input fails here ("file not found") instead of reaching the host."""
    if getattr(args, "snapshot_handle", None):
        return
    if args.command == "view":                  # the project operand (.PrjPcb or a saved export .json)
        from .etch_views import ViewError, split_operands
        try:
            project = split_operands(list(getattr(args, "operands", None) or []))[0]
        except ViewError:
            project = None                      # _view reports the operand error itself
        if project is not None:
            etch_daily.require_input_path(project)
    for name in _INPUT_PATHS.get(args.command, ()):
        value = getattr(args, name, None)
        for item in value if isinstance(value, list) else [value]:
            if item is not None:
                etch_daily.require_input_path(str(item))
    for name in _HOST_ONLY_PATHS.get(args.command, ()):
        etch_daily.require_host_path(getattr(args, name, None), name)


def _ask(prompt: str) -> str:
    return input(prompt) if sys.stdin.isatty() else ""


def _install_commands(args: argparse.Namespace) -> int:
    """``etch setup`` / ``uninstall`` / ``plugin package`` / ``mcp config|install`` (no host connection needed)."""
    from . import etch_mcp_config, etch_setup, etch_skills
    from .etch_setup import SetupError
    try:
        if args.command == "skills":
            value = etch_skills.run(args, log=(lambda line: print(line, file=sys.stderr)) if args.json else print)
            if args.json:
                _print(value)
            return 0
        if args.command == "mcp":
            value = etch_mcp_config.run(args, confirm=lambda prompt: _ask(prompt).strip().lower() in ("y", "yes"))
            if getattr(args, "json", False):
                _print(value)
            return 0
        if args.command == "plugin":
            output = Path(args.output) if args.output else etch_setup.TOOL_ROOT / "dist" / f"{etch_setup.product.PACKAGE_PREFIX}-{etch_setup.__version__}.zip"
            version = args.altium_version
            if not version and etch_setup.etch_platform.is_windows():
                installs = etch_setup.detect_altium()
                version = installs[0].version if len(installs) == 1 else None
            value = etch_setup.package(output, build_output=Path(args.build_output) if args.build_output else None,
                                       stamp=Path(args.stamp) if args.stamp else None, altium_version=version, release=args.release)
            _print({key: value[key] for key in ("zip", "zip_sha256", "etch_version", "altium_versions")}
                   | {"files": len(value["files"]), "altium_modules": len(value["altium_modules"])})
            return 0
        quiet = getattr(args, "json", False)
        log = (lambda line: print(line, file=sys.stderr)) if quiet else print
        if args.command == "uninstall":
            value = etch_setup.uninstall(args, log=log)
            _print(value)
            return 0
        else:
            value = etch_setup.setup(args, log=log, ask=_ask if sys.stdin.isatty() else None,
                                     doctor=lambda: etch_ops.doctor(lambda: _bridge(args)))
        if quiet:
            _print(value)
        return int(value.get("exit_code", 0)) if isinstance(value, dict) else 0
    except SetupError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc), "hint": exc.hint}})
        return 2
    except (ValueError, OSError, RuntimeError) as exc:
        ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
        return 2


def _update_command(args: argparse.Namespace) -> int:
    """``etch update ...`` (no host connection). The background run (scheduled task, pythonw) never prints."""
    from . import etch_update
    try:
        return etch_update.run_cli(args, emit=_print, ask=_ask)
    except etch_update.UpdateError as exc:
        ux.emit_error({"error": {"code": exc.code, "message": str(exc), "hint": exc.hint}})
        return 2
    except (OSError, ValueError) as exc:
        ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
        return 2


def main(argv: list[str] | None = None) -> int:
    from .etch_instances import instance_context
    from .etch_platform import configure_stdio
    configure_stdio()
    selector = argparse.ArgumentParser(add_help=False)
    selector.add_argument("--instance", default=os.environ.get("ETCH_INSTANCE"))
    selector.add_argument("--local", action="store_true")
    selector.add_argument("--remote", action="store_true")
    selector.add_argument("--color", default=None)
    selector.add_argument("--json", dest="json_errors", action="store_true")
    selector.add_argument("--inline", dest="reply_inline", action="store_true")
    selected, _ = selector.parse_known_args(argv)
    _INLINE_RUN[0] = bool(selected.reply_inline)
    ux.Colour.configure(selected.color)
    ux.ErrorFormat.configure(selected)
    if selected.local or selected.remote:       # same as ETCH_MODE; wins over the config file
        os.environ["ETCH_MODE"] = "local" if selected.local else "remote"
    profile, profile_trace, argv = _profile_flags(list(argv) if argv is not None else sys.argv[1:])
    from . import etch_errors
    words = [word for word in argv if not word.startswith("-")]
    token = etch_errors.CALL_NAME.set(words[0] if words else "")    # the verb an error's next call names
    try:
        with instance_context(selected.instance):
            return _profiled_main(argv, profile_trace) if profile else _main(argv)
    except ValueError as exc:
        code = getattr(exc, "code", None) or "INSTANCE_CONFIG_INVALID"
        ux.emit_error({"error": {"code": code, "message": str(exc)}}, hint=etch_daily.error_hint(exc), indent=None)
        return 2
    finally:
        etch_errors.CALL_NAME.reset(token)        # in-process runs (etch_exec) never leak it into later replies
        _INLINE_RUN[0] = False


#: Command groups whose subcommands are dispatched by their full path (`pcb gaps`, `release apply`, ...).
_PATH_GROUPS = {"pcb": "pcb_command", "cam": "cam_command", "release": "release_command", "batch": "batch_command",
                "device-sheet": "device_sheet_mode", "design": "design_command", "copper": "copper_command"}
_EVIDENCE_PATHS = {"check", "sync-verify", "sync-replay"}


def _leaf_parsers(sub: argparse._SubParsersAction):
    """Every top-level command parser, plus the subcommands of the path-dispatched groups (they take the globals too)."""
    for name, parser in sub.choices.items():
        yield parser
        if name in _PATH_GROUPS or name == "evidence":
            yield from _group_leaves(parser, only=_EVIDENCE_PATHS if name == "evidence" else None)


def _group_leaves(parser: argparse.ArgumentParser, only: set[str] | None = None):
    for action in parser._actions:
        if isinstance(action, argparse._SubParsersAction):
            for name, child in action.choices.items():
                if only is not None and name not in only:
                    continue
                if name in _PATH_GROUPS:
                    yield from _group_leaves(child)
                else:
                    yield child


def _command_path(args: argparse.Namespace) -> str:
    """`pcb gaps`, `release batch apply`, `evidence check`: the dispatch key; other commands keep their name."""
    words = [args.command]
    while words[-1] in _PATH_GROUPS and getattr(args, _PATH_GROUPS[words[-1]], None):
        words.append(getattr(args, _PATH_GROUPS[words[-1]]))
    if args.command == "evidence" and getattr(args, "evidence_command", None) in _EVIDENCE_PATHS:
        words.append(args.evidence_command)
    return " ".join(words)


def _run_script(bridge: Any, args: argparse.Namespace) -> int:
    """`etch run`: the CLI twin of MCP etch_code (same sandbox, caps and read-only guard as etch_call --read-only)."""
    from . import etch_code, etch_mcp_catalog, etch_naming
    from .mcp_server import _shape_job
    name = getattr(args, "session", None)
    bad = None
    if (args.reset or args.info) and name is None:
        bad = "--reset and --info need --session NAME"
    elif name is not None and not etch_code.SESSION_NAME_RE.fullmatch(name):
        bad = f"--session must be 1-{etch_code.SESSION_NAME_CHARS} of letters, digits, '.', '_', '-'"
    elif args.script is None and not (args.reset or args.info):
        bad = "a script file (or - for stdin) is required"
    if bad:
        print(f"etch run: CODE_BAD_PARAMS: {bad}", file=sys.stderr)
        return 2
    sessions = etch_code.FileCodeSessions(etch_code.session_dir()) if name is not None else None
    if args.info:
        _print(sessions.info(name))
        return 0
    if args.reset:
        gone = sessions.reset(name)
        if args.script is None:
            _print({"session": name, "reset": gone})
            return 0
    script = sys.stdin.read() if args.script == "-" else Path(args.script).read_text(encoding="utf-8")
    settings = etch_daily.load_settings()

    def call_host(action: str, params: dict[str, Any]) -> Any:
        wire, params, notices = etch_naming.resolve(action, params)
        try:
            params = etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", wire, params), "read-only",
                                              read_only_route=True)
        except etch_mcp_catalog.PolicyRefusal as exc:
            raise etch_code.CodeCallRefused(exc.code, exc.text) from None
        job = etch_ops.call_job_file_result(bridge, settings, wire, params, inline=False, idempotency_key=None,
                                            warnings=notices)
        return _shape_job(job, {"verbose": False, "fields": [], "name": wire})

    envelope = etch_code.run_script(script, call_host=call_host, max_calls=args.max_calls, sessions=sessions,
                                    session=name, fingerprint=lambda: etch_code.workspace_fingerprint(
                                        bridge.call("workspace.inspect", {})), fingerprint_mode=args.fingerprint,
                                    skills=etch_code.CodeSkills(etch_code.skills_dir()))
    if args.json or not sys.stdout.isatty():
        _print(envelope)
    else:
        if (envelope.get("session") or {}).get("cleared"):
            print(f"etch run: session {name} started empty ({envelope['session']['cleared']})", file=sys.stderr)
        if envelope.get("stdout"):
            print(envelope["stdout"], end="" if envelope["stdout"].endswith("\n") else "\n")
        if envelope.get("ok"):
            _print(envelope.get("result"))
        else:
            print(f"etch run: {envelope['error']['code']}: {envelope['error']['message']}", file=sys.stderr)
    return 0 if envelope.get("ok") else (2 if (envelope.get("error") or {}).get("code") in
                                         ("CODE_BAD_PARAMS", "CODE_RUNTIME_MISSING") else 1)

def _verb_inline(sub_parser: argparse.ArgumentParser) -> None:
    """BATCH-FIX1: `--inline` also after the verb (`etch pull ... --inline`, `etch job <id> --inline`): the same flag as
    the global `etch --inline`, so one size rule decides on every path (see etch_ops.REPLY_INLINE_MAX_BYTES)."""
    sub_parser.add_argument("--inline", dest="reply_inline", action="store_true", default=argparse.SUPPRESS,
                            help="print the reply in full even over 32 KiB (the global `etch --inline`; default: a "
                                 "summary and the result_file of the full reply)")


def build_parser() -> argparse.ArgumentParser:
    """The full `etch` argument parser (no side effects); tests parse documented command lines with it."""
    return _main([], parser_only=True)


#: Environment variables the parser reads while it is built (option defaults). The parser is built once per process and
#: rebuilt only when one of these (or the lab verbs module) changes; a build costs ~30 ms.
_PARSER_ENV = ("ETCH_URL", "ETCH_TOKEN_FILE", "ETCH_SERVER_CONFIG", "ETCH_TIMEOUT", "ETCH_VERBOSE", "ETCH_SNAPSHOT")
#: [(key, (parser, subparsers action))] of the last build; one slot, so changed variables never pile up parsers.
_PARSER_CACHE: list[Any] = [None]


def _parser_parts() -> tuple[ux.EtchParser, argparse._SubParsersAction]:
    """The cached (root parser, its subparsers action); built on first use and when a build input changed."""
    key = (tuple(os.environ.get(name) for name in _PARSER_ENV), id(etch_lab), id(ux.EtchParser))
    cached = _PARSER_CACHE[0]
    if cached is None or cached[0] != key:
        cached = _PARSER_CACHE[0] = (key, _build_parser_parts())
    return cached[1]


def _build_parser_parts() -> tuple[ux.EtchParser, argparse._SubParsersAction]:
    from . import __version__, etch_code
    parser = ux.EtchParser(
        prog="etch",
        usage="etch [global options] COMMAND [args]",
        description="etch drives Altium Designer from the command line: libraries as files, project checks, "
                    "renders and design questions.",
        formatter_class=ux.EtchFormatter,
    )
    parser.add_argument("--version", action="version", version=f"etch {__version__}")
    parser.add_argument("--help-all", action="store_true",
                        help="Show this help with the release, evidence and lab commands too")
    default_url = env_get("ETCH_URL", "http://127.0.0.1:8766")
    parser.add_argument("--url", default=default_url)
    parser.add_argument("--instance", default=None, help="Named etch profile/process (default preserves the existing endpoint)")
    parser.add_argument("--token-file", default=env_get("ETCH_TOKEN_FILE"))
    parser.add_argument("--config", default=env_get("ETCH_SERVER_CONFIG"))
    parser.add_argument("--json", dest="json_errors", action="store_true",
                        help="Print errors as the full JSON envelope (default on a terminal: one line + hint; "
                             "pipes, agents and scripts always get JSON; also ETCH_ERRORS=json|human)")
    parser.add_argument("--inline", dest="reply_inline", action="store_true",
                        help="Print JSON replies in full; by default a reply over 32 KiB (ETCH_REPLY_INLINE_MAX_BYTES) "
                             "is written to the etch state folder and the spill shape is printed (result_file, counts, "
                             "first rows, paging hint; page it with `etch result`). Also ETCH_REPLY_INLINE=1")
    parser.add_argument("--color", choices=("auto", "always", "never"), default=None,
                        help="Colour on a terminal (default auto; honours NO_COLOR, FORCE_COLOR, TERM=dumb)")
    parser.add_argument("--timeout", type=float, default=float(env_get("ETCH_TIMEOUT", "30")),
                        help="Per-request socket timeout in seconds (default 30); job waits are separate")
    parser.add_argument("--verbose", action="store_true", default=os.environ.get("ETCH_VERBOSE") == "1",
                        help="Print every long warning in full (default: in full once per snapshot/geometry, then as a "
                             "short code; `etch describe-warning CODE` expands one; also ETCH_VERBOSE=1)")
    parser.add_argument("--wait-timeout", type=float, default=None,
                        help="Stop waiting for a job after this many seconds (default: wait until it finishes)")
    parser.add_argument("--detach", action="store_true",
                        help="Submit the (final) job, print its id and return without waiting")
    parser.add_argument("--wait-seconds", type=float, default=None,
                        help="Wait at most this many seconds (0 = none, max 600), then print a running job handle "
                             "{job_id, status: running, eta_s} and exit 0; the job goes on (`etch job <id> --wait`)")
    parser.add_argument("--profile", action="store_true",
                        help="Profile this command in the plugin and print where the time went on stderr (also after the "
                             "command; docs/PROFILING.md)")
    parser.add_argument("--profile-trace", type=Path, metavar="FILE",
                        help="With --profile: also write a Chrome trace (plugin + client) to FILE")
    parser.add_argument("--snapshot", dest="snapshot_handle", default=os.environ.get("ETCH_SNAPSHOT"),
                        help="Offline mode: read from this `etch snapshot` handle (also ETCH_SNAPSHOT); commands that "
                             "need live Altium fail with SNAPSHOT_UNSUPPORTED instead of contacting the host")
    mode_group = parser.add_mutually_exclusive_group()
    mode_group.add_argument("--local", action="store_true",
                            help="Same Windows machine as Altium: no ssh/tunnel/staging (also ETCH_MODE=local)")
    mode_group.add_argument("--remote", action="store_true",
                            help="Altium on a separate host reached over https (also ETCH_MODE=remote)")
    sub = parser.add_subparsers(dest="command", required=True, metavar="COMMAND", help=argparse.SUPPRESS, prog="etch")
    parser.visible_commands = CORE_COMMANDS
    from . import etch_mcp_config, etch_setup, etch_skills
    etch_setup.add_arguments(sub)
    etch_mcp_config.add_arguments(sub)
    etch_skills.add_arguments(sub)

    completion_p = sub.add_parser("completion", help="Print a shell completion script generated from this parser "
                                  "(zsh, bash, powershell; default: the current shell)")
    completion_p.add_argument("shell", nargs="?", choices=ux.SHELLS, help="zsh, bash or powershell")
    dialog_p = sub.add_parser("dialog", help="Dialog policy health; dismiss a blocking Altium dialog; or clear the latch")
    dialog_p.add_argument("dialog_action", choices=("status", "dismiss", "clear"))
    settings_p = sub.add_parser("settings", help="Read or change reviewed Altium preferences (Advanced Settings, PCB/SCH editor)")
    settings_sub = settings_p.add_subparsers(dest="settings_command", required=True)
    settings_get = settings_sub.add_parser("get", help="Print the reviewed preferences and their fingerprints")
    settings_get.add_argument("keys", nargs="*", help="only these keys")
    settings_get.add_argument("--engine", action="store_true", help="only the geometry/rule/multi-board engine settings")
    settings_get.add_argument("--json", action="store_true")
    settings_set = settings_sub.add_parser("set", help="Change preferences: [section/]key=value ... (close other Altium instances first)")
    settings_set.add_argument("assignments", nargs="+")
    settings_set.add_argument("--dry-run", action="store_true", help="only show the planned changes")
    actions_p = sub.add_parser("actions", help="List the managed actions (name, read/mutating, maturity, summary) by family; no host")
    actions_p.add_argument("filter", nargs="?", help="substring of the action name or description")
    actions_p.add_argument("--family", help="only this family, e.g. pcb, schematic, render")
    actions_p.add_argument("--read-only", action="store_true", help="leave out mutating actions")
    actions_p.add_argument("--live", action="store_true",
                           help="ask the host (GET /v1/capabilities): count per state, every non-available action with "
                                "its reasons; rc 1 on an unavailable-altium-incompatible action or a state that differs "
                                "from generated/actions.json")
    actions_p.add_argument("--json", action="store_true")
    search_p = sub.add_parser("search", help="Find verbs, native actions and raw host tools (the etch_search rows: name, "
                                            "kind, read_only, summary); no host")
    search_p.add_argument("query", nargs="*", help="words that must all match (synonyms count)")
    search_p.add_argument("--kind", choices=["verb", "action", "tool"], help="only this kind of row")
    search_p.add_argument("--limit", type=int, default=12, help="rows (default 12)")
    search_p.add_argument("--include-hidden", action="store_true",
                          help="also rows not callable here (not promoted, or needing the private overlay)")
    search_p.add_argument("--include-legacy", action="store_true",
                          help="also the legacy aliases (old direct writers kept for one release)")
    search_ro = search_p.add_mutually_exclusive_group()
    search_ro.add_argument("--read-only", dest="read_only", action="store_const", const=True, default=None,
                           help="only read-only rows")
    search_ro.add_argument("--writes", dest="read_only", action="store_const", const=False, help="only writing rows")
    search_p.add_argument("--json", action="store_true")
    describe_p = sub.add_parser("describe", help="Params (types, required, defaults, allowed values) and an example call "
                                                "for one verb, action or tool (the etch_describe reply); no host")
    describe_p.add_argument("name", metavar="name", nargs="+",
                            help="etch search names or direct tools (etch_open); several give {count, results}")
    describe_p.add_argument("--sections", nargs="+", metavar="KEY",
                            help="keep only these keys of each entry (e.g. params example errors)")
    describe_p.add_argument("--verbose", action="store_true", help="add the error codes and source notes")
    describe_p.add_argument("--schema", action="store_true", help="only the typed JSON Schemas of params and result "
                                                                   "(etch_describe sections=[\"schema\"])")
    describe_p.add_argument("--stub", action="store_true",
                            help="the typed Python stub of each action (preview; same as --sections stub)")
    describe_p.add_argument("--json", action="store_true")
    api_p = sub.add_parser("api", help="Typed Python stubs of the action catalogue (preview); no host")
    api_sub = api_p.add_subparsers(dest="api_command", required=True)
    api_stubs = api_sub.add_parser("stubs", help="Write etch_api/<family>.pyi (one function per action) under --out")
    api_stubs.add_argument("--out", required=True, metavar="DIR", help="folder that gets the etch_api/ package")
    api_stubs.add_argument("--json", action="store_true")
    ibis_p = sub.add_parser("ibis-check", help="Check an IBIS file on this machine: components, models, pin table and "
                                              "pin-map mismatches against a symbol's pins; no host")
    ibis_p.add_argument("file", help="the .ibs file")
    ibis_p.add_argument("--component", help="IBIS [Component] name (required when the file has several)")
    ibis_p.add_argument("--pins", help="the symbol's pin designators, comma-separated (e.g. 1,2,3,4,5)")
    ibis_p.add_argument("--json", action="store_true")
    describe_warning_p = sub.add_parser("describe-warning", help="Full text of a warning printed as a short code "
                                                                  "(e.g. SNAP-LIBS-3f2a1c); no host")
    describe_warning_p.add_argument("code")
    run_p = sub.add_parser("run", help="Run a read-only Python script of etch calls in a sandbox (code mode; needs Deno "
                                       "and ETCH_PYODIDE_DIR)")
    run_p.add_argument("script", nargs="?", help="script file (- = stdin); etch_api.<family>.<function>(**params), set `result`; "
                                        "find actions in the script with etch_api.search('words') and etch_api.help(name)")
    run_p.add_argument("--max-calls", type=int, default=etch_code.DEFAULT_MAX_CALLS,
                       help=f"etch calls allowed (default {etch_code.DEFAULT_MAX_CALLS}, max {etch_code.MAX_CALLS_LIMIT}, MCP max_calls)")
    run_p.add_argument("--json", action="store_true", help="print the full reply envelope")
    run_p.add_argument("--session", metavar="NAME",
                       help="REPL session (MCP session): keep variables, defs and imports for the next `etch run "
                            "--session NAME`; files under the etch cache, cleared by any etch write, a change of the "
                            f"open documents, {etch_code.SESSION_IDLE_S // 60} min idle, or more than "
                            f"{etch_code.SESSION_MAX} sessions (least recently used goes); name: letters, digits, . _ -")
    run_p.add_argument("--reset", action="store_true", help="forget the session's state first (alone: just forget it)")
    run_p.add_argument("--info", action="store_true", help="print the session's runs, size and limits; runs nothing")
    run_p.add_argument("--fingerprint", choices=etch_code.FINGERPRINT_MODES, default="workspace",
                       help="session reset on a change of the open documents: workspace (default) reads "
                            "workspace.inspect before the run; off never reads it (writes and idle still clear)")
    call_p = sub.add_parser("call", help="Run any managed action and print its job result")
    call_p.add_argument("action")
    call_p.add_argument("--params", help="JSON object")
    call_p.add_argument("--params-file", type=Path)
    call_p.add_argument("--inline", action="store_true",
                        help="print the reply in full even over 32 KiB, and a file result even over 16 MiB (default: "
                             "a summary and the path of the full reply, as MCP)")
    call_p.add_argument("--read-only", action="store_true",
                        help="refuse unless the action is read-only and writes no file (MCP etch_exec_read)")
    call_p.add_argument("--idempotency-key", help="makes a retry of the same call safe (MCP idempotency_key)")
    call_p.add_argument("--fields", nargs="+", metavar="KEY",
                        help="keep only these result keys (implies --compact; MCP fields)")
    call_p.add_argument("--compact", action="store_true",
                        help="the MCP reply shape: no envelope bookkeeping or empty keys (default: the full job, "
                             "MCP verbose)")
    from .etch_mcp_catalog import RAW_TOOLS
    host_p = sub.add_parser("host", help="Run one raw host tool (health, activity, artifacts, ...) with the MCP tool's "
                                         "parameters; prints its JSON result")
    host_p.add_argument("tool", choices=sorted(name.removeprefix("etch_").replace("_", "-") for name in RAW_TOOLS))
    host_p.add_argument("--args", help="JSON object of the tool's parameters (as etch_describe etch_<tool> lists)")
    host_p.add_argument("--args-file", type=Path)
    host_p.add_argument("--inline", action="store_true",
                        help="print the reply in full even over 32 KiB (default: a summary and the path of the full reply)")
    find_p = sub.add_parser("find", help="Find objects in a host PcbDoc/SchDoc with Altium's own query language (pcb.query/sch.query)")
    find_p.add_argument("document", help="host path of the .PcbDoc or .SchDoc")
    find_p.add_argument("expression", help="e.g. \"InNet('GND') and IsPad\" or IsSchComponent")
    find_p.add_argument("--limit", type=int)
    find_p.add_argument("--json", action="store_true")
    find_p.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                        help="find needs live Altium: with an `etch snapshot` handle here (or ETCH_SNAPSHOT) it is "
                             "refused (SNAPSHOT_UNSUPPORTED) and never contacts the host")
    snapshot_p = sub.add_parser("snapshot", help="Read a project once (read-only scopes) and store the results on this machine "
                                                 "under its file hashes; prints a handle for offline reads")
    snapshot_p.add_argument("project", nargs="?", help="Local .PrjPcb to snapshot (omit with --show/--scope/--list)")
    snapshot_p.add_argument("--refresh", action="store_true", help="Re-read even when a complete snapshot of these files exists")
    snapshot_p.add_argument("--show", dest="show_handle", nargs="?", const="", default=None,
                            metavar="HANDLE", help="Summary of a snapshot (default: --snapshot / ETCH_SNAPSHOT)")
    snapshot_p.add_argument("--scope", help="Print one stored scope's JSON, e.g. export, design-state, copper:<PcbDoc>")
    snapshot_p.add_argument("--list", action="store_true", help="List the snapshots on this client")
    snapshot_p.add_argument("--prune", action="store_true",
                            help="Delete all but the newest --keep snapshots per project (only PROJECT's when named) and "
                                 "leftover temporary directories; no host")
    snapshot_p.add_argument("--keep", type=int, default=etch_snapshot.DEFAULT_KEEP,
                            help=f"With --prune: snapshots kept per project (default {etch_snapshot.DEFAULT_KEEP})")
    snapshot_p.add_argument("--json", action="store_true")
    show_p = sub.add_parser("show", help="Select and frame one object in the operator's Altium editor (design.show)")
    show_p.add_argument("document", help="host path of the .PcbDoc or .SchDoc")
    show_target = show_p.add_mutually_exclusive_group(required=True)
    show_target.add_argument("--net")
    show_target.add_argument("--designator", help="a component; with --pad a pad (PCB) or pin (SCH)")
    show_target.add_argument("--pin", help="DESIGNATOR-PIN, e.g. U1-5 (U1.5 works too)")
    show_target.add_argument("--uid", help="unique id (with --kind for a PCB component/pad/net)")
    show_target.add_argument("--drc-result", type=Path, help="saved DRC result (JSON); with --index")
    show_target.add_argument("--record", type=Path, help="saved object record or locator (from find/selection)")
    show_target.add_argument("--violation", help="one DRC violation row as inline JSON or a JSON file")
    show_p.add_argument("--pad")
    show_p.add_argument("--kind", choices=("net", "pad", "component", "primitive", "schematic-pin", "schematic-component"))
    show_p.add_argument("--index", type=int, default=0, help="violations[] row of --drc-result (default 0)")
    show_p.add_argument("--keep-open", action="store_true", help="open the document if needed and keep it open")
    selection_p = sub.add_parser("selection", help="What the operator has selected in Altium's current view, as object records")
    selection_p.add_argument("--selection-id", help="re-read a page of an earlier selection (its snapshot_id)")
    selection_p.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                             help="selection needs live Altium: an `etch snapshot` handle here (or ETCH_SNAPSHOT) is "
                                  "refused (SNAPSHOT_UNSUPPORTED); use --selection-id for an earlier selection page")
    selection_p.add_argument("--page", type=int)
    selection_p.add_argument("--page-size", type=int)
    selection_p.add_argument("--validate", metavar="SNAPSHOT_OR_FILE",
                             help="re-check a snapshot id, or a saved selection/find result, against the open documents")
    selection_p.add_argument("--json", action="store_true")
    open_p = sub.add_parser("open", help="Open a host project as an operator would (shown, compiled) and keep it open")
    open_p.add_argument("project", help="host path of the .PrjPcb")
    open_p.add_argument("--no-compile", action="store_true")
    open_p.add_argument("--close", action="store_true", help="close the project instead")
    outputs_p = sub.add_parser("outputs", help="Run an OutJob container on the host and download the generated files")
    outputs_p.add_argument("project")
    outputs_p.add_argument("--package", choices=("fab", "assembly", "manufacturing", "docs", "all"),
                           help="Standard outputs: fab = Gerber/NC drill/ODB++/IPC-2581 (+ copper-layer check), assembly = "
                                "pick&place/STEP/BOM, manufacturing = fab + assembly, docs = schematic/assembly/fabrication PDFs. "
                                "CHANGES PROJECT FILES on first use: a missing Fabrication/Assembly OutJob is made through Altium "
                                "(or added from --templates DIR) and bound into the .PrjPcb (needs --allow-project-changes)")
    outputs_p.add_argument("--templates", metavar="DIR",
                           help="Folder with template OutJobs (Fabrication.OutJob, Assembly.OutJob) to use instead of the "
                                "OutJobs etch makes through Altium (default: $ETCH_OUTJOB_TEMPLATES; local projects only)")
    outputs_p.add_argument("--allow-project-changes", action="store_true",
                           help="Let --package add a missing template OutJob to the local project and bind an unbound "
                                "medium (changes the OutJob and the .PrjPcb)")
    outputs_p.add_argument("--outjob", help="OutJob file (a bare name is the project's own)")
    outputs_p.add_argument("--medium", help="OutJob output container / medium name")
    outputs_p.add_argument("--kind", default="folder", choices=("folder", "pdf"))
    outputs_p.add_argument("--out", type=Path, help="Local destination (default ./etch-outputs/<project stem>)")
    outputs_p.add_argument("--strict-outputs", action="store_true",
                           help="Fail when an installed Altium exporter is broken instead of skipping that output with a "
                                "warning (today: IPC-2581 on Altium builds whose IPC2581 extension cannot run)")
    sync_p = sub.add_parser("sync", help="Daily round trip: pull host changes, compile (+DRC), ECO preview/apply, optional outputs")
    sync_p.add_argument("project", help="Local .PrjPcb")
    sync_p.add_argument("--drc", action="store_true", help="Also run native DRC")
    sync_p.add_argument("--apply-eco", action="store_true", help="Apply the schematic -> PCB ECO (daily work root; "
                        "release plugin only, a source build shows and plans ECOs)")
    sync_p.add_argument("--outputs", choices=("fab", "assembly", "manufacturing", "docs", "all"),
                        help="Also generate this output package")
    sync_p.add_argument("--out", type=Path, help="Output destination (default ./etch-outputs/<project stem>)")
    sync_p.add_argument("--allow-project-changes", action="store_true",
                        help="With --outputs: let a missing OutJob be made through Altium (or added from $ETCH_OUTJOB_TEMPLATES) and an unbound medium be "
                             "bound into the .PrjPcb (changes the local project)")
    sync_p.add_argument("--json", action="store_true")
    clean_p = sub.add_parser("clean", help="List stale host work-root slots; --yes removes them")
    clean_p.add_argument("--older-than", type=float, default=14.0, metavar="DAYS", help="Slots untouched for this many days (default 14)")
    clean_p.add_argument("--yes", action="store_true", help="Remove the listed slots")
    clean_p.add_argument("--force", action="store_true", help="Also remove slots with unpulled or unknown host-side content")
    clean_p.add_argument("--backups", metavar="HOST_PATH",
                         help="Instead: list older .etch-backups copies beside this host design file or folder "
                              "(work.backups.run); --yes deletes them. Never automatic")
    clean_p.add_argument("--keep", type=int, default=1, metavar="N",
                         help="With --backups: newest backups kept per document (default 1, minimum 1)")
    clean_p.add_argument("--protect", action="append", default=[], metavar="FILE",
                         help="With --backups: a receipt JSON or copper state whose backups (and checkpoint index) "
                              "must stay; repeatable. Sidecar receipts/journals beside the design are always honoured")
    clean_p.add_argument("--json", action="store_true")
    doctor_p = sub.add_parser("doctor", help="Check config, network, TLS, auth/signing, Altium readiness and host hygiene")
    doctor_p.add_argument("--json", action="store_true")
    eco_p = sub.add_parser("eco", help="Show schematic -> PCB differences for a project; --apply updates the PCB",
                           description="Show schematic -> PCB differences for a project; --apply updates the PCB. Note: "
                                       "the release plugin applies ECOs; a plugin built from this source shows and plans them (--apply returns 501 OPTIONAL_RE_NOT_IN_BUILD there; use Altium's Design > Update PCB).")
    eco_p.add_argument("project", help="Local .PrjPcb (staged to the host) or host project path")
    eco_p.add_argument("--pcb", help="PcbDoc name (needed when the project has several, or for a host project)")
    eco_p.add_argument("--to", choices=("pcb", "schematic"), default="pcb",
                       help="pcb (default): schematic -> PCB update; schematic: back-annotate PCB changes into the schematics")
    eco_p.add_argument("--apply", action="store_true", help="Apply the plan just shown (daily work root only) and pull the changed files back")
    eco_p.add_argument("--only", action="append", help="Apply only this difference id (repeatable)")
    eco_p.add_argument("--deny-kind", action="append", help="Leave differences of this kind unapplied (repeatable)")
    eco_p.add_argument("--expected-plan-hash", metavar="HASH",
                       help="--apply: the plan hash `etch eco` printed (same --only/--deny-kind/--to); a schematic or PCB "
                            "changed since then refuses ECO_PLAN_STALE (without it --apply re-plans and applies the fresh plan)")
    eco_p.add_argument("--limit", type=int, default=60, help="Rows in the table")
    eco_p.add_argument("--json", action="store_true", help="Print the JSON summary")
    eco_p.add_argument("--overwrite-host", action="store_true", help="Replace host-side edits of the project with the local files")
    board_p = sub.add_parser("board", help="Board setup as a JSON file: pull stackup/rules/classes/impedance/drill pairs, edit, apply")
    board_sub = board_p.add_subparsers(dest="board_mode", required=True)
    for mode, text in (("pull", "Write <PcbDoc>.board-setup.json beside the PcbDoc"),
                       ("apply", "Apply the edited file: only changed sections are written, then the PcbDoc is pulled back")):
        mode_p = board_sub.add_parser(mode, help=text)
        mode_p.add_argument("project", help="Local or host .PrjPcb (host: used in place, nothing pulled back)")
        mode_p.add_argument("--pcb", help="PcbDoc name when the project has several")
        mode_p.add_argument("--file", type=Path, help="Board-setup file (default <PcbDoc stem>.board-setup.json "
                                                      "beside the PcbDoc; host project: in the current directory)")
        mode_p.add_argument("--overwrite-host", action="store_true", help="Replace host-side edits of the project with the local files")
        if mode == "apply":
            mode_p.add_argument("--dry-run", action="store_true", help="Only show which sections would change")
            mode_p.add_argument("--json", action="store_true")
            mode_p.add_argument("--expected-plan-hash", metavar="HASH",
                                help="the plan hash `--dry-run` printed; a PcbDoc or setup file changed since then refuses "
                                     "BOARD_PLAN_STALE (without it apply re-plans and applies the fresh plan)")
    place_p = board_sub.add_parser("place", help="Write a compiled Board's placement/rooms/pours: pull, bind, plan, apply")
    place_p.add_argument("project", help="Local or host .PrjPcb (host: used in place, nothing pulled back)")
    place_p.add_argument("--pcb", help="PcbDoc name when the project has several")
    place_p.add_argument("--placement", type=Path, help="<board>.placement.json from a compiled design (status declared)")
    place_p.add_argument("--rooms", type=Path, help="<board>.rooms.json from a compiled design")
    place_p.add_argument("--pours", type=Path, help="<board>.pours.json from a compiled design")
    place_p.add_argument("--overwrite-host", action="store_true", help="Replace host-side edits of the project with the local files")
    place_p.add_argument("--dry-run", action="store_true", help="Only show what would change; write nothing")
    place_p.add_argument("--fault-after", dest="fault_after", default=None, choices=list(etch_board_place.FAULT_POINTS), help=argparse.SUPPRESS)  # test-only (POURCONV1, REPOURFAULT1)
    place_p.add_argument("--json", action="store_true")
    state_p = sub.add_parser("state", help="Project state file (.etch/state.json) recovery")
    state_sub = state_p.add_subparsers(dest="state_mode", required=True)
    restore_p = state_sub.add_parser("restore", help="Write back the pre-apply state a failed place kept")
    restore_p.add_argument("project", help="Local or host .PrjPcb (the one `etch board place` ran on)")
    restore_p.add_argument("--pcb", help="PcbDoc name when the project has several")
    restore_p.add_argument("--snapshot", help="Snapshot file (default: the one the journal names)")
    restore_how = restore_p.add_mutually_exclusive_group()
    restore_how.add_argument("--status", action="store_true",
                             help="Read only: journal, snapshot + PcbDoc hashes, what a restore would do")
    restore_how.add_argument("--discard", action="store_true",
                             help="List the kept journal + snapshot; --yes removes them (state file untouched)")
    restore_p.add_argument("--yes", action="store_true", help="With --discard: remove the listed files")
    restore_p.add_argument("--json", action="store_true")
    mcad_p = sub.add_parser("mcad", help="Enclosure loop, Altium side: export board STEP + exchange JSON; import outline/cutouts/holes/keepouts")
    mcad_sub = mcad_p.add_subparsers(dest="mcad_mode", required=True)
    mcad_export = mcad_sub.add_parser("export", help="Write <PcbDoc>.mcad.json (outline, cutouts, holes, components, keepouts) and the board STEP")
    mcad_export.add_argument("project", help="Local .PrjPcb")
    mcad_export.add_argument("--pcb", help="PcbDoc name when the project has several")
    mcad_export.add_argument("--out", type=Path, help="Destination folder (default ./etch-outputs/<project stem>/MCAD)")
    mcad_export.add_argument("--no-step", action="store_true", help="Only the exchange JSON")
    mcad_export.add_argument("--vias", action="store_true", help="Also list vias as holes")
    mcad_export.add_argument("--overwrite-host", action="store_true")
    mcad_import = mcad_sub.add_parser("import", help="Apply an org.etch.mcad-exchange file (from the mechanical side) to the PcbDoc")
    mcad_import.add_argument("project", help="Local or host .PrjPcb (host: used in place, nothing pulled back)")
    mcad_import.add_argument("exchange", type=Path, help="Exchange JSON")
    mcad_import.add_argument("--pcb", help="PcbDoc name when the project has several")
    mcad_import.add_argument("--only", action="append", choices=("outline", "cutouts", "holes", "keepouts", "height_zones"),
                             help="Import only this section (repeatable)")
    mcad_import.add_argument("--dry-run", action="store_true")
    mcad_import.add_argument("--overwrite-host", action="store_true")
    mcad_import.add_argument("--json", action="store_true")
    export_p = sub.add_parser("export", help="Write the design as JSON: components, placement, nets, BOM, board, stackup, rules")
    export_p.add_argument("project", nargs="?", help="Local .PrjPcb (staged to the host) or host project path (omit with --snapshot)")
    export_p.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                        help="read from this `etch snapshot` handle; never contacts Altium (also ETCH_SNAPSHOT)")
    export_p.add_argument("--out", help="Write here instead of stdout")
    export_p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    export_p.add_argument("--sections", type=lambda text: [part.strip() for part in text.split(",") if part.strip()], action="extend", metavar="KEY[,KEY]",
                          help="Only these top-level keys (e.g. components,nets); --out still gets the whole document")
    view_p = sub.add_parser("view", help="Compact design views from the export: netlist, parts, placement, stackup, "
                                         "part DES, net NAME, near DES --within MM")
    view_p.add_argument("kind", choices=etch_views.KINDS)
    view_p.add_argument("operands", nargs="*", metavar="PROJECT|TARGET",
                        help="Local .PrjPcb (or a saved `etch export` .json; nothing with --snapshot) and, for part/net/near, "
                             "the designator or net name")
    view_p.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                        help="read from this `etch snapshot` handle; never contacts Altium (also ETCH_SNAPSHOT)")
    view_p.add_argument("--within", dest="within_nm", type=_length_arg("--within"), metavar="LENGTH", help="near: centre distance with a unit, e.g. 5mm")
    view_p.add_argument("--sheet", help="Only parts on matching sheets (glob, SchDoc file name)")
    view_p.add_argument("--net", dest="net_glob", help="Only nets matching this glob (parts/placement: parts touching them)")
    view_p.add_argument("--part", dest="part_glob", help="Only parts matching this designator glob (netlist: nets touching them)")
    view_p.add_argument("--fitted-only", action="store_true", help="Leave out parts that are not fitted")
    view_p.add_argument("--format", dest="view_format", choices=etch_views.FORMATS, default="text")
    view_p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    pcb_p = sub.add_parser("pcb", help="Copper queries over the board: gaps, clearance, pairs, one net, parts, "
                                       "reference copper (spatial queries over cached geometry)")
    pcb_sub = pcb_p.add_subparsers(dest="pcb_command", required=True)
    copper_at_p = pcb_sub.add_parser("copper-at", help="Is a pad covered by copper of one net on one layer? From a saved pcb.copper.inspect result; no host")
    copper_at_p.add_argument("input", help="pcb.copper.inspect job result JSON with include pads + polygons/regions/fills")
    copper_at_p.add_argument("--pad", required=True, help="DESIGNATOR-PIN, e.g. U500-21 (U500.21 works too)")
    copper_at_p.add_argument("--layer", required=True, help="Board layer name as in layer_stack, e.g. L2")
    copper_at_p.add_argument("--net", required=True, help="Net whose copper counts, e.g. GND")
    copper_at_p.add_argument("--project", action="store_true",
                             help="Evaluate an SMD pad on a layer it has no copper on, projected (copper under its footprint, "
                                  "e.g. a reference plane); without it such a pad is indeterminate")
    route_p = pcb_sub.add_parser("route", help="Routing helpers (etch does not route): context, quality, plan (read-only check) or apply paths you choose",
                                 description="context: unrouted connections, dominant width/clearance/via/diff-pair rules per net, layers, pads "
                                             "and nearby copper as compact tables. plan: expand a batch of paths (corner styles any/45/45-arc/90/"
                                             "90-arc/rounded, differential pair, bus, one-pad escape) with rule widths and vias, check them read-only "
                                             "with Altium's scoped clearance rules and list only the violations. apply: write the plan through "
                                             "the topology writer under the batch's prefix (hash-bound; replaces only that batch) and report the DRC delta, "
                                             "unrouted connections per net and the quality rows of the batch's nets. quality: read-only metrics "
                                             "per net, net class and pair (length vs Manhattan, vias, corners, stubs, neck-downs, skew, gaps). corridors: per "
                                             "layer, the free bands for a straight track between two points (rule width and clearance, own-net copper "
                                             "is no obstacle). vias: legal via sites next to pads ranked by escape length (rule via, clearance, "
                                             "escape track, mask slivers).")
    route_p.add_argument("route_mode", choices=("context", "quality", "corridors", "vias", "plan", "apply"), help="context | quality | corridors | vias | plan | apply")
    route_p.add_argument("pcb", nargs="?", help="Host path of the PcbDoc (context, quality, corridors, vias, plan)")
    route_p.add_argument("--from", dest="start_nm", type=_length_arg("--from", 2), metavar="X,Y", help="corridors: X,Y start of the straight track (board frame), e.g. 10mm,5mm")
    route_p.add_argument("--to", dest="end_nm", type=_length_arg("--to", 2), metavar="X,Y", help="corridors: X,Y end of the track, e.g. 20mm,5mm")
    route_p.add_argument("--net", help="corridors: the net routed (its copper is no obstacle; its width rule is the default width)")
    route_p.add_argument("--layers", help="corridors: comma list of signal layers (default all)")
    route_p.add_argument("--width", dest="width_nm", type=_length_arg("--width"), metavar="LENGTH", help="corridors, vias: track width, e.g. 0.2mm (default: the net's width rule)")
    route_p.add_argument("--search", dest="search_nm", type=_length_arg("--search"), metavar="LENGTH", help="corridors: offsets searched on each side of the line (default 2mm, max 25mm)")
    route_p.add_argument("--max-bands", type=int, help="corridors: bands per layer, nearest the line first (default 3)")
    route_p.add_argument("--pads", help="vias: comma list of pad refs (a pad row: earlier pads' first sites are obstacles for later ones)")
    route_p.add_argument("--count", type=int, help="vias: sites per pad (default 3)")
    route_p.add_argument("--max-escape", dest="max_escape_nm", type=_length_arg("--max-escape"), metavar="LENGTH", help="vias: furthest via centre from the pad edge (default 2mm)")
    route_p.add_argument("--step", dest="step_nm", type=_length_arg("--step"), metavar="LENGTH", help="vias: search step along each direction (default 0.05mm)")
    route_p.add_argument("--via", dest="via_nm", type=_length_arg("--via", 2, "/"), metavar="D/H", help="vias: DIAMETER/HOLE, e.g. 0.6mm/0.3mm (default: the net's via style rule)")
    route_p.add_argument("--layer", help="vias: layer of the escape track (default: the pad's layer)")
    route_p.add_argument("--angles", help="vias: comma list of escape directions in degrees (default 0,45,...,315)")
    route_p.add_argument("--tented", choices=("yes", "no"), help="vias: whether new vias are tented (default: like most vias on the board)")
    route_p.add_argument("--include-pours", action="store_true", help="corridors, vias: treat poured copper as an obstacle (default: skipped, a repour clears it)")
    route_p.add_argument("--nets", help="context: comma-separated nets")
    route_p.add_argument("--net-class", help="context: a net class")
    route_p.add_argument("--component", help="context: component designator(s), comma-separated (their nets and pads, one read)")
    route_p.add_argument("--area", dest="area_nm", type=_length_arg("--area", 4), metavar="L,B,R,T", help="context, quality: l,b,r,t in the board frame, e.g. 0mm,0mm,20mm,10mm (context: links and obstacles inside; quality: copper inside)")
    route_p.add_argument("--pairs", help="quality: extra differential pairs POS/NEG[,POS/NEG...] (the board's pair objects are always included)")
    route_p.add_argument("--include", help="context: comma list of layers,rules,connections,pads,obstacles (default all)")
    route_p.add_argument("--max-rows", type=int, default=400, help="context: rows per table (default 400)")
    route_p.add_argument("--paths", help="plan: JSON batch {batch, defaults, paths:[{id, net|pair|bus|escape, layer, style, points, ...}]}")
    route_p.add_argument("--plan", help="apply: the plan file `etch pcb route plan --out` wrote")
    route_p.add_argument("--allow-violations", action="store_true", help="apply: write a plan that still lists violations")
    route_p.add_argument("--replace", action="store_true", help="apply: replace the routes the batch already owns on the board")
    route_p.add_argument("--no-repour", action="store_true", help="apply: do not repour (default: repour only the pours the written copper "
                         "overlaps, before the DRC gate; refused together with --no-drc for a plan checked without poured copper)")
    route_p.add_argument("--repour-all", action="store_true", help="apply: repour every polygon on the board instead of only the touched ones")
    route_p.add_argument("--no-drc", action="store_true", help="apply: skip the DRC gate (default: new DRC rows the plan did not declare roll the write back)")
    route_p.add_argument("--allow-stale-pour-rows", action="store_true", help="apply: accept DRC rows that repouring stale pours adds (default: such a write is refused, STALE_POUR_DRC_ROWS, and rolled back)")
    route_p.add_argument("--no-quality", action="store_true", help="apply: skip the quality rows of the batch's nets")
    route_p.add_argument("--out", help="Write the context/plan/result JSON here")
    route_p.add_argument("--json", action="store_true", help="Full JSON instead of the compact text")
    stitch_p = pcb_sub.add_parser("stitch", help="Via stitching over pours from a spec: plan (read-only), apply the plan, or remove the group",
                                  description="plan: the desired etch-owned vias for a net (grid/staggered stitching over its pours, a polygon "
                                              "or the board) clear of other-net copper, pads, keepouts, "
                                              "component bounds and the board edge, landing in own-net copper on every layer; hash-bound. "
                                              "apply: writes exactly that plan as etch-owned vias (hash-bound, backup/rollback) and repours. "
                                              "remove: deletes every via of the group (prefix). Via fences along a net and via shields around a region: "
                                              "the via fence plan and apply actions (listed by etch actions).")
    stitch_p.add_argument("stitch_mode", choices=("plan", "apply", "remove"),
                          help="plan (read-only, prints/writes the plan), apply (writes a plan), remove (deletes the group)")
    stitch_p.add_argument("pcb", nargs="?", help="Host path of the PcbDoc (plan, remove)")
    stitch_p.add_argument("--spec", help="plan: JSON/YAML spec {net, via:{diameter_mm, hole_mm}, stitch:{region, pitch_mm, pattern}, ...}")
    stitch_p.add_argument("--plan", help="apply: the plan file `etch pcb stitch plan --out` wrote")
    stitch_p.add_argument("--out", help="Write the plan/result JSON here")
    stitch_p.add_argument("--net", help="remove: the stitched net")
    stitch_p.add_argument("--prefix", help="remove: the group's managed prefix (default stitch-<net>)")
    stitch_p.add_argument("--dry-run", action="store_true", help="remove: print the removal plan only")
    stitch_p.add_argument("--no-repour", action="store_true", help="apply/remove: do not repour (default: repour only the pours the added or "
                          "removed vias overlap, before the DRC gate)")
    stitch_p.add_argument("--repour-all", action="store_true", help="apply/remove: repour every polygon on the board instead of only the touched ones")
    stitch_p.add_argument("--no-drc", action="store_true", help="apply/remove: skip the DRC gate (default: a write that adds DRC rows is rolled back and refused)")
    stitch_p.add_argument("--allow-stale-pour-rows", action="store_true", help="apply/remove: accept DRC rows that repouring stale pours adds (default: such a write is refused, STALE_POUR_DRC_ROWS, and rolled back)")
    stitch_p.add_argument("--json", action="store_true", help="Full JSON (with the route list)")
    spatial_help = "pcb.copper.inspect result .json (no host) or a .PcbDoc (host path or local; fetched once read-only, cached by file SHA-256)"
    spatial_exit = "exit 0 = complete, 3 = printed but indeterminate (see indeterminate_reasons) or geometry truncated/unverified, 2 = usage/input error"
    geometry_p = pcb_sub.add_parser("geometry", help="Fetch + cache the whole board's copper geometry for these queries (one read-only host job)", epilog=spatial_exit)
    geometry_p.add_argument("source", help=spatial_help)
    geometry_p.add_argument("--no-cache", action="store_true", help="Refetch even when cached")
    spatial = {}
    for name, text in (("under", "Nets and copper kinds inside a part's outline (+margin) on one layer"),
                       ("gaps", "Copper gaps to other nets within a distance of a net, per layer: min gap, location, parallel length"),
                       ("net", "One net: length per layer, vias, width range, pads, pour share"),
                       ("clearance", "Smallest copper gap per layer between two net sets (names, globs, @ground, @supply)"),
                       ("distance", "Pad-to-pad straight distance and routed length over the net's copper"),
                       ("pair", "Two nets as a pair: coupled/uncoupled length, gap stats, loop area estimate"),
                       ("reference", "Adjacent-layer reference copper under a net's tracks and where it is interrupted")):
        spatial_p = pcb_sub.add_parser(name, help=text, epilog=spatial_exit)
        spatial_p.add_argument("source", help=spatial_help)
        spatial_p.add_argument("--json", action="store_true", help="Full JSON result")
        spatial_p.add_argument("--no-cache", action="store_true", help="Refetch the geometry even when cached")
        spatial[name] = spatial_p
    audit_p = pcb_sub.add_parser("place-audit", help="Advisory placement audit: decoupling, passive sizes, channels, escape (exit 0 with findings)",
                                 epilog="thresholds: drawing profile placement.decoupling.* / passive_size / channels.* / escape.*")
    audit_p.add_argument("source", help=spatial_help)
    audit_p.add_argument("--annotations", help="JSON {\"parts\": {\"C5\": {\"value\": \"100nF\", \"size_reason\": \"bulk\"}}}")
    audit_p.add_argument("--drawing-profile", metavar="NAME_OR_FILE", help="Drawing profile for the thresholds (default: the active profile)")
    audit_p.add_argument("--plan-out", metavar="PATH", help="Also write placement-plan.json (channels, congestion, escape) to PATH")
    audit_p.add_argument("--json", action="store_true", help="Full JSON result")
    audit_p.add_argument("--no-cache", action="store_true", help="Refetch the geometry even when cached")
    spatial["under"].add_argument("--part", required=True, help="Designator(s), comma separated: the area is the union of their boxes")
    spatial["under"].add_argument("--layer", required=True, help="Layer name or L1..Ln (stack order)")
    spatial["under"].add_argument("--margin", dest="margin_nm", type=_length_arg("--margin"), metavar="LENGTH", default=0, help="added around each part box, with a unit, e.g. 0.5mm (default 0mm)")
    spatial["gaps"].add_argument("--net", required=True)
    spatial["gaps"].add_argument("--within", dest="within_nm", type=_length_arg("--within"), metavar="LENGTH", required=True, help="edge to edge, with a unit, e.g. 0.5mm")
    spatial["gaps"].add_argument("--layer", help="Comma list of layers (default: every layer the net uses)")
    spatial["gaps"].add_argument("--plan-view", action="store_true", help="Also count copper on other layers, projected (plan-view distance)")
    spatial["gaps"].add_argument("--kinds", help="Only these neighbour kinds: track,arc,pad,via,pour,region,fill (default all)")
    spatial["net"].add_argument("--net", required=True)
    selector_help = ("Nets: comma list of names/globs, @ground, @supply, island:<id|name|member net> (an `etch islands` "
                     "island), class:<net class glob>; island:/class: read the design from --design or --snapshot")
    spatial["clearance"].add_argument("--from", dest="source_nets", required=True, help=selector_help)
    spatial["clearance"].add_argument("--to", dest="target_nets", required=True, help=selector_help)
    spatial["clearance"].add_argument("--design", help="Saved `etch export` .json for island:/class: selectors (default: --snapshot)")
    spatial["clearance"].add_argument("--rules", help="island: selectors: the `etch islands --rules` file (JSON/YAML)")
    spatial["clearance"].add_argument("--r-bridge", help="island: selectors: the `etch islands --r-bridge` threshold (default 1M)")
    spatial["clearance"].add_argument("--layer", help="Comma list of layers (default: all)")
    spatial["distance"].add_argument("--from", dest="from_pad", required=True, help="DESIGNATOR-PIN, e.g. U1-5 (U1.5 works too)")
    spatial["distance"].add_argument("--to", dest="to_pad", required=True, help="DESIGNATOR-PIN, e.g. U1-5 (U1.5 works too)")
    spatial["pair"].add_argument("--nets", required=True, help="A,B")
    spatial["pair"].add_argument("--coupled-within", dest="coupled_within_nm", type=_length_arg("--coupled-within"), metavar="LENGTH", help="edge gap that counts as coupled, with a unit, e.g. 0.3mm (default 3 x widest track)")
    spatial["pair"].add_argument("--layer", help="Comma list of layers (default: all)")
    spatial["reference"].add_argument("--net", required=True)
    spatial["reference"].add_argument("--reference-nets", required=True,
                                      help="Reference nets: comma list of names/globs or @ground (name-based); copper of any other net is an interruption")

    cam_p = sub.add_parser("cam", help="CAM checks over the board's copper or its fab package (netlist compare)")
    cam_sub = cam_p.add_subparsers(dest="cam_command", required=True)

    copper_grp = sub.add_parser("copper", help="Offline copper context for routing lanes: board digest, capped queries, freemap")
    copper_sub = copper_grp.add_subparsers(dest="copper_command", required=True)
    ctx_help = "Routing context reply as written by etch pcb route context (JSON)"
    cu_help = "Copper pull reply as written (etch pull, copper scope, --members: tracks, arcs, vias)"
    digest_p = copper_sub.add_parser("digest", help="~2 kB board digest (layers, rules, parts, nets) or a capped query; no host")
    digest_p.add_argument("context", help=ctx_help)
    digest_p.add_argument("--copper", metavar="COPPER_JSON", help=cu_help)
    digest_p.add_argument("--nets", metavar="A,B", help="Query: pads, rules, open connections and copper of these nets")
    digest_p.add_argument("--parts", nargs="?", const="", metavar="A,B", help="Query: every part (no value) or these parts' pads")
    digest_p.add_argument("--region", dest="region_nm", type=_length_arg("--region", 4), metavar="X0,Y0,X1,Y1",
                          help="Query: pads, tracks and vias in this box (board frame), e.g. 24mm,18mm,36mm,20mm")
    digest_p.add_argument("--layer", help="With --region: only this layer (and Multi-Layer pads)")
    digest_p.add_argument("--limit", type=int, default=40, help="Query row cap (default 40); a cut is marked TRUNCATED")
    digest_p.add_argument("--page", type=int, default=1, help="Query page (1-based, --limit rows each); a cut names the next page")
    digest_p.add_argument("--max-bytes", type=int, default=2048, help="Digest byte cap (default 2048)")
    digest_p.add_argument("--out", metavar="FILE", help="Also write the uncapped text here")
    freemap_p = copper_sub.add_parser("freemap", help="ASCII free-space map of a region on one layer: legal centreline "
                                      "intervals per row for a track width + clearance; no host")
    freemap_p.add_argument("context", help=ctx_help)
    freemap_p.add_argument("--copper", metavar="COPPER_JSON", help=cu_help)
    freemap_p.add_argument("--layer", required=True, help="Signal layer as in the context, e.g. 'Top Layer'")
    freemap_p.add_argument("--region", dest="region_nm", required=True, type=_length_arg("--region", 4),
                           metavar="X0,Y0,X1,Y1", help="Box (board frame) with units, e.g. 24mm,18mm,36mm,20mm")
    freemap_p.add_argument("--width", dest="width_nm", required=True, type=_length_arg("--width"), metavar="LENGTH",
                           help="Track width with a unit, e.g. 0.2mm")
    freemap_p.add_argument("--clearance", dest="clearance_nm", type=_length_arg("--clearance"), metavar="LENGTH",
                           help="Clearance with a unit; default the net's (else the largest) context clearance rule")
    freemap_p.add_argument("--net", help="The net being routed: its own pads and copper do not block")
    freemap_p.add_argument("--step", dest="step_nm", type=_length_arg("--step"), metavar="LENGTH",
                           help="Row step with a unit; default fits the region in 12 rows")
    freemap_p.add_argument("--out", metavar="FILE", help="Also write the map here")
    check_p = copper_sub.add_parser("check", help="Offline copper check (native DRC kinds): clearance, via in SMD pad, "
                                    "hole-to-hole, mask slivers, unrouted nets, diff pairs; capped rows; no host")
    check_p.add_argument("copper", nargs="+", metavar="COPPER_JSON", help=cu_help + " or a copper IR bundle")
    check_p.add_argument("--context", action="append", default=[], metavar="JSON",
                         help="Routing context and/or via-sites reply (pads, layers, rules, mask); repeatable")
    check_p.add_argument("--board", metavar="PCBDOC",
                         help="Also read the routing context of this host PcbDoc, complete (not paged; max 20000 rows)")
    for flag, what in (("--clearance", "Clearance for every pair (default: per-net context rules, else 0.254mm)"),
                       ("--hole-gap", "Minimum hole-to-hole gap (default 0.254mm)"),
                       ("--mask-sliver", "Minimum solder mask sliver (default: context, else 0.254mm)"),
                       ("--mask-expansion", "Pad mask expansion (default: context, else 0.1016mm)"),
                       ("--via-mask-expansion", "Via mask expansion (default: context, else the pad expansion)"),
                       ("--pair-gap", "Diff-pair edge gap counted as coupled (default: the clearance)"),
                       ("--pair-max-uncoupled", "Max uncoupled length of a pair (through-path)")):
        check_p.add_argument(flag, metavar="LENGTH", help=what + "; a length with a unit, e.g. 0.15mm")
    check_p.add_argument("--tented", action=argparse.BooleanOptionalAction, default=None,
                         help="Treat every via as tented (default: the context's mask.tented; per-via tent_top/bottom)")
    check_p.add_argument("--plane-net", action="append", default=[], metavar="NET",
                         help="Plane net: drilled objects reaching a context plane layer join it; repeatable")
    check_p.add_argument("--pair", action="append", default=[], metavar="P,N", help="Diff pair to measure; repeatable")
    check_p.add_argument("--pair-end", action="append", default=[], metavar="NET=PAD_A,PAD_B",
                         help="Through-path end pads of a pair net (default: the farthest pad pair); repeatable")
    check_p.add_argument("--pair-total", action="store_true", help="Also report uncoupled over the total length")
    check_p.add_argument("--pad-pairs", action="store_true", help="Also judge pad pairs within one component (two components: always)")
    check_p.add_argument("--via-in-pad-ok", action="append", default=[], metavar="PAD",
                         help="Pad whose vias are intended (EP via array): ViasUnderSMD rows non-blocking; repeatable")
    check_p.add_argument("--net", action="append", default=[], metavar="NET", help="Only these nets; repeatable")
    check_p.add_argument("--rules", metavar="RUL", help="Board rules export (.RUL): limits and scopes from the "
                         "board; coverage names rules checked natively only")
    check_p.add_argument("--drc-options", metavar="PCB_DRC_JSON", help="Native DRC reply (JSON): rules off in the "
                         "native batch DRC give no rows (needs --rules)")
    check_p.add_argument("--net-classes", metavar="JSON", help="Net class members for InNetClass rule scopes "
                         "(needs --rules): {\"net_classes\": {CLASS: [NET, ...]}} or a copper pull reply (etch pull); "
                         "overrides the context's classes per class")
    check_p.add_argument("--top", type=int, default=5, help="Rows in the reply (default 5, max 50); cut marked")
    check_p.add_argument("--out", metavar="FILE", help="Also write every row here (JSON)")
    feas_p = copper_sub.add_parser("feasibility", help="Routability report (offline, advisory): gap capacity, pin "
                                   "escape, per-edge path yes/no with the wall objects; never draws copper",
                                   epilog="exit 0 = report written (findings are advisory), 2 = usage/input error")
    feas_p.add_argument("context", metavar="CONTEXT_JSON",
                        help="Routing context JSON from etch pcb route context (pads, layers, rules, outline)")
    feas_p.add_argument("--copper", action="append", default=[], metavar="COPPER_JSON",
                        help="Copper IR on the board (obstacles; its nets' joined pads are not open); repeatable")
    feas_p.add_argument("--net", dest="nets", action="append", default=[], metavar="NET", help="Only these nets; repeatable")
    feas_p.add_argument("--skip-net", dest="skip_nets", action="append", default=[], metavar="NET",
                        help="Leave this net out (e.g. GND on a plane); repeatable")
    feas_p.add_argument("--edge", action="append", default=[], metavar="NET:END:END",
                        help="Check this connection instead of the open ratsnest edges; an end is a pad, a via of "
                        "the net as named in the copper ('NET via K') or a via site via@X,Y in mm; repeatable")
    feas_p.add_argument("--grid", metavar="LENGTH", help="Search grid (default 0.1mm)")
    feas_p.add_argument("--margin", metavar="LENGTH", help="Search margin around the edge box (default 3mm)")
    feas_p.add_argument("--escape", metavar="LENGTH", help="Pin-escape search radius (default 1.5mm)")
    feas_p.add_argument("--gap-max", dest="gap_max", metavar="LENGTH", help="Widest gap measured (default 1.5mm)")
    feas_p.add_argument("--budget", type=int, metavar="N", help="Search nodes per edge (default 60000)")
    feas_p.add_argument("--out", metavar="FILE", help="Write the JSON report here and print the text table")
    wi_p = copper_sub.add_parser("whatif", help="Placement what-if (offline, advisory): ratsnest length, crossings "
                                 "and score per proposed part move or rotation, rotation hint, congestion map; "
                                 "moves nothing", epilog="exit 0 = report written (advisory), 2 = usage/input error")
    wi_p.add_argument("context", metavar="CONTEXT_JSON",
                      help="Routing context JSON from etch pcb route context (pads, layers, rules, outline)")
    wi_p.add_argument("--copper", action="append", default=[], metavar="COPPER_JSON",
                      help="Copper IR on the board (stays in place; leave out for a pads-only ratsnest); repeatable")
    wi_p.add_argument("--move", action="append", default=[], metavar="REF:DX,DY[,ROT]",
                      help="Proposed move of one part in mm, rotation in degrees counter-clockwise, e.g. U1:1.5,0,90; "
                      "each move is scored alone; repeatable")
    wi_p.add_argument("--net", dest="nets", action="append", default=[], metavar="NET", help="Only these nets; repeatable")
    wi_p.add_argument("--skip-net", dest="skip_nets", action="append", default=[], metavar="NET",
                      help="Leave this net out (e.g. GND on a plane); repeatable")
    wi_p.add_argument("--cell", metavar="LENGTH", help="Congestion map cell size (default 2mm)")
    wi_p.add_argument("--crossing", metavar="LENGTH", help="Score of one ratsnest crossing as length (default 2mm)")
    wi_p.add_argument("--top", type=int, metavar="N", help="Busiest congestion cells listed (default 20)")
    wi_p.add_argument("--no-hint", dest="hint", action="store_false", help="Skip the best-of-4 rotation hint")
    wi_p.add_argument("--out", metavar="FILE", help="Write the JSON report here and print the text table")
    fanout_p = copper_sub.add_parser("fanout", help="Fanout sites for one part (offline): dog-bone, alternate escape "
                                     "or EP via array as copper IR; sites the copper check rejects are refused; no host",
                                     epilog="exit 0 = all sites planned, 1 = refused sites, 2 = usage/input error")
    fanout_p.add_argument("context", nargs="+", metavar="CONTEXT_JSON",
                          help="Routing context and/or via-sites reply (pads, layers, rules, mask)")
    fanout_p.add_argument("--part", required=True, action="append", metavar="PART",
                          help="Designator, e.g. U1; repeat for several parts in one plan (shared nets once)")
    fanout_p.add_argument("--side", dest="sides", action="append", default=[], choices=("W", "E", "S", "N", "EP"),
                          help="Only this pad side (EP = exposed pad); repeatable; default all")
    fanout_p.add_argument("--pattern", default="auto", choices=("auto", "dogbone", "alternate", "via-array"),
                          help="auto: via-array on the EP, alternate below via+clearance pitch, else dogbone")
    fanout_p.add_argument("--net", dest="nets", action="append", default=[], metavar="NET",
                          help="Only pins of this net; repeatable")
    fanout_p.add_argument("--tent", default="none", choices=("none", "top", "bottom", "both", "auto"),
                          help="Via tenting (TENT-1); auto tents a side only where its mask would make a sliver")
    fanout_p.add_argument("--ep-tent", default="bottom", choices=("none", "top", "bottom", "both"),
                          help="Tenting of the EP via array (default bottom)")
    fanout_p.add_argument("--copper", action="append", default=[], metavar="COPPER_JSON",
                          help="Existing copper (pull-copper reply or IR) the sites must clear; repeatable")
    fanout_p.add_argument("--via-diameter", metavar="LENGTH", help="Via diameter (default: the net's RoutingVias rule); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--via-hole", metavar="LENGTH", help="Via hole (default: the rule); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--width", metavar="LENGTH", help="Stub width (default: the net's Width rule, else 0.2mm); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--clearance", metavar="LENGTH", help="Clearance (default: context rules); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--ep-pitch", metavar="LENGTH", help="Exposed-pad via array pitch (default 1mm); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--arc-radius", metavar="LENGTH", help="Corner arc radius (default 2x width); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--mask-expansion", metavar="LENGTH", help="Pad mask expansion (default: context); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--via-mask-expansion", metavar="LENGTH", help="Via mask expansion (default: context); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--mask-sliver", metavar="LENGTH", help="Minimum mask sliver (default: context); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--rules", metavar="RUL", help="Board rules export (.RUL): Width rules judge each stub by "
                          "net, layer and region; sets the mask sliver (not with --mask-sliver)")
    fanout_p.add_argument("--hole-gap", metavar="LENGTH", help="Minimum hole-to-hole gap (default 0.254mm); a length with a unit, e.g. 0.15mm")
    fanout_p.add_argument("--out", metavar="FILE", help="Write the copper IR bundle here (reply keeps summaries)")
    preview_p = copper_sub.add_parser("preview", help="Offline copper render: SVG (data-id/data-net) + 1024 px PNG "
                                      "crops in Altium colours, numbered check violations; no host")
    preview_p.add_argument("copper", nargs="*", metavar="COPPER_JSON", help=cu_help + " or a copper IR bundle "
                           "(not with --diff)")
    preview_p.add_argument("--context", action="append", default=[], metavar="JSON",
                           help="Routing context (pads, layers); repeatable")
    preview_p.add_argument("--check", metavar="JSON", help="`etch copper check` reply or --out file: numbered markers")
    preview_p.add_argument("--out", required=True, metavar="DIR", help="Directory for preview.svg and the crops")
    preview_p.add_argument("--region", metavar="X1,Y1,X2,Y2", help="Crop box, lengths with units (0mm,0mm,5mm,5mm)")
    preview_p.add_argument("--focus-net", action="append", default=[], metavar="NET", help="Crop around a net; repeatable")
    preview_p.add_argument("--focus-violations", action="store_true", help="One crop per located check row (max 20)")
    preview_p.add_argument("--layer", action="append", default=[], metavar="LAYER",
                           help="Draw only these layers (+ Multi-Layer, spanning vias); repeatable")
    preview_p.add_argument("--margin", metavar="LENGTH", help="Margin around nets/violations (default 1mm)")
    preview_p.add_argument("--no-png", dest="png", action="store_false", help="Write SVG crops only")
    preview_p.add_argument("--diff", nargs=2, metavar=("BEFORE", "AFTER"), help="Diff render per layer: BEFORE copper "
                           "(or a routing context = none), AFTER copper or a copper plan; added green, removed red, "
                           "moved/changed amber")
    preview_p.add_argument("--html", action="store_true", help="With --diff: also write DIR/diff.html (owner page)")
    preview_p.add_argument("--max-move", metavar="LENGTH", help="With --diff: largest shift still called moved "
                           "(default 2mm)")
    cam_compare_p = cam_sub.add_parser(
        "compare", help="Netlist compare: copper (the fab package's Gerber + NC drill, or the board database) against the "
                        "board's pads or an IPC-D-356 file; lists opens, shorts and pads without copper. Read-only",
        epilog="exit 0 = match, 1 = differences, 3 = indeterminate (see indeterminate_reasons), 2 = usage/input error")
    cam_compare_p.add_argument("source", help=spatial_help)
    cam_compare_p.add_argument("--fab", metavar="DIR", help="Fab package directory (RS-274X copper Gerbers + Excellon drill, "
                               "e.g. from `etch outputs`); default: the board's own copper database")
    cam_compare_p.add_argument("--ipc356", metavar="FILE", help="Reference netlist from an IPC-D-356/356A file instead of the board's pads")
    cam_compare_p.add_argument("--resolution", dest="resolution_nm", type=_length_arg("--resolution"), metavar="LENGTH", help="Raster resolution with a unit, e.g. 0.02mm (default 0.02mm)")
    cam_compare_p.add_argument("--json", action="store_true", help="Full JSON result")
    cam_compare_p.add_argument("--no-cache", action="store_true", help="Refetch the board geometry even when cached")
    islands_p = sub.add_parser("islands", help="Galvanic islands: net groups without a DC path between them, and the "
                                               "parts (caps, isolators, transformers, high-value resistors) that bridge them")
    islands_p.add_argument("project", nargs="?",
                           help="Local .PrjPcb, host project path, or a saved `etch export` .json (no host); omit with --snapshot")
    islands_p.add_argument("--snapshot", dest="snapshot_handle", default=argparse.SUPPRESS,
                           help="read the export of this `etch snapshot` handle; never contacts Altium (also ETCH_SNAPSHOT)")
    islands_p.add_argument("--r-bridge", default="1M", help="Resistors at or above this value bridge instead of merging (default 1M)")
    islands_p.add_argument("--rules", help="JSON/YAML {designator|glob|lib:|comment:|description:|mpn: glob -> kind or "
                                           "merge|bridge|connector|open}; wins over the ETCH_ISOLATION part parameter")
    islands_p.add_argument("--main", help="Net whose island is the reference (default: the island holding GND)")
    islands_p.add_argument("--json", action="store_true", help="Full report: islands, barriers, bridges, every part's kind/role/reason")
    islands_p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    islands_p.add_argument("--sections", type=lambda text: [part.strip() for part in text.split(",") if part.strip()], action="extend", metavar="KEY[,KEY]",
                           help="--json: only these report keys (warnings and ground-merge review rows always stay)")
    ask_p = sub.add_parser("ask", help="Declarative questions over the compiled nets: unconnected pins, drivers, rails, "
                                       "pins of a net, parts by parameter, classes, pairs, sheets, variants")
    ask_p.add_argument("source", help=f"{', '.join(etch_netquery.SOURCES)} or a preset: "
                                      + "; ".join(f"{name} ({text})" for name, (_s, _w, _f, text) in etch_netquery.PRESETS.items()))
    ask_p.add_argument("project", nargs="?",
                       help="Local .PrjPcb, host project path, or a saved `etch export` .json (no host); omit with --snapshot")
    _snapshot_operand(ask_p)
    ask_p.add_argument("--where", action="append", metavar="FIELD OP VALUE",
                       help="Filter, repeatable (all must hold): = != < <= > >= ~ (glob); a|b = any of; list fields match "
                            "any item, < > compare their length; param.<name> reads a part parameter")
    ask_p.add_argument("--select", help="Comma list of fields to return (* = all)")
    ask_p.add_argument("--group-by", help="One row per value of this field with count and members (a part inventory)")
    ask_p.add_argument("--sort", help="Sort by this field (-field = descending)")
    ask_p.add_argument("--variant", help="Apply this variant: Not Fitted parts leave every net, alternates replace the part number")
    ask_p.add_argument("--limit", type=int, default=etch_netquery.DEFAULT_LIMIT, help="Rows returned (default 50; 0 = all)")
    ask_p.add_argument("--json", action="store_true", help="JSON result")
    ask_p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    summary_p = sub.add_parser("summary", help="Project overview: sheets, counts, part kinds, rails, classes, pairs, variants, "
                                               "parameters, compile state, ERC configuration")
    summary_p.add_argument("project", nargs="?",
                           help="Local .PrjPcb, host project path, or a saved `etch export` .json (no host); omit with --snapshot")
    _snapshot_operand(summary_p)
    summary_p.add_argument("--erc", metavar="PROJECT_OR_JSON", help="Read the ERC configuration from this project or saved "
                                                                    "project-options .json (default: the live project)")
    summary_p.add_argument("--no-erc", action="store_true", help="Skip the ERC configuration read")
    summary_p.add_argument("--json", action="store_true", help="JSON result")
    summary_p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    result_p = sub.add_parser("result", help="Page through a result that was too large to print (its result_file path)")
    result_p.add_argument("path", help="result_file.local_path of the reply (under the etch state folder)")
    result_p.add_argument("--key", help="dotted path of the list to page (default: the longest list), e.g. result.violations")
    result_p.add_argument("--cursor", help="next_cursor of the previous page")
    result_p.add_argument("--limit", type=int, help="rows per page (1-1000, default 50; a page also stops at half the reply cap)")
    erc_p = sub.add_parser("erc-config", help="ERC configuration: each violation type's level and the connection matrix "
                                              "(native read, no compile)")
    erc_p.add_argument("project", help="Local .PrjPcb, host project path, or a saved project-options .json (no host)")
    erc_p.add_argument("--all", action="store_true", help="List every violation type, not only errors and fatals")
    erc_p.add_argument("--json", action="store_true", help="JSON result")
    def trace_stops(p: argparse.ArgumentParser) -> None:
        p.add_argument("--through", action="append", help="Supply/ground-like nets to walk through anyway (glob, comma list)")
        p.add_argument("--stop", action="append", help="Extra nets to stop at (glob, comma list)")
        p.add_argument("--max-fanout", type=int, default=0, help="Stop at nets with more pins than this (0 = no limit)")
        p.add_argument("--stop-kinds", action="append", help="Include parts of these kinds but do not walk past them "
                                                               "(default ic,connector; 'none' walks through every part)")
        p.add_argument("--no-cache", action="store_true", help="Re-read the design even when an export of these files is cached")
    trace_p = sub.add_parser("trace", help="Parts and nets within N part-hops of a net or part, stopping at supply/ground nets")
    trace_p.add_argument("project", nargs="?",
                         help="Local .PrjPcb, host project path, or a saved `etch export` .json (no host); omit with --snapshot")
    _snapshot_operand(trace_p)
    trace_p.add_argument("--net", action="append", help="Start net(s) (glob, comma list)")
    trace_p.add_argument("--part", action="append", help="Start part(s): designator glob or comment:/value:/lib: glob")
    trace_p.add_argument("--depth", type=int, default=2, help="Part hops (default 2)")
    trace_p.add_argument("--json", action="store_true", help="Full report: parts, nets, stops with reasons")
    trace_stops(trace_p)
    spice_p = sub.add_parser("spice", help="SPICE sub-circuit of parts/nets/sheets: R/L/C values from the BOM, "
                                           "ICs as .subckt stubs, cut nets as ports (exit 3 if incomplete)")
    spice_p.add_argument("project", nargs="?",
                         help="Local .PrjPcb, host project path, or a saved `etch export` .json (no host); omit with --snapshot")
    _snapshot_operand(spice_p)
    spice_p.add_argument("--parts", action="append", help="Parts (designator glob or comment:/value:/lib: glob, comma list)")
    spice_p.add_argument("--nets", action="append", help="Nets: the parts within --depth hops (like etch trace)")
    spice_p.add_argument("--depth", type=int, default=1, help="Part hops for --nets (default 1: parts on the nets)")
    spice_p.add_argument("--sheet", action="append", help="All parts on matching sheets (SchDoc glob)")
    spice_p.add_argument("--ground", action="append", help="Net(s) mapped to node 0 (default: the plain ground net)")
    spice_p.add_argument("--name", default="ETCH_SELECTION", help="Wrapper .subckt name")
    spice_p.add_argument("--port", action="append", help="Also expose these selection nets as ports (probe/drive points)")
    spice_p.add_argument("--close", action="append", help="Jumpers (designator glob, comma list) to model as closed "
                                                          "0 V links; other jumpers are left open and reviewed")
    spice_p.add_argument("--leak", type=float, help="Add a resistor of this value (e.g. 1e12) from every node to 0 "
                                                     "so floating nodes do not make .op singular (bench aid)")
    spice_p.add_argument("--dialect", default="ltspice", choices=etch_circuit.DIALECT_CHOICES, help="ltspice (default; fastspice is an alias), ngspice, spice3, xyce")
    spice_p.add_argument("--out", help="Write the netlist here (stdout otherwise)")
    spice_p.add_argument("--allow-incomplete", action="store_true", help="Exit 0 even when parts were left out (DNP, no value, open jumper)")
    spice_p.add_argument("--json", action="store_true", help="Model + review + netlist text as JSON")
    trace_stops(spice_p)
    diff_p = sub.add_parser("diff", help="Semantic design diff between git revisions: parts, placement, nets, BOM, board")
    diff_p.add_argument("project", help="Local .PrjPcb inside a git checkout")
    diff_p.add_argument("--from", dest="before", default="HEAD", help="Older revision (default HEAD)")
    diff_p.add_argument("--to", dest="after", help="Newer revision (default: the working tree)")
    diff_p.add_argument("--limit", type=int, default=40, help="Rows per section")
    diff_p.add_argument("--json", action="store_true", help="Print the JSON diff")
    diff_p.add_argument("--allow-partial", action="store_true",
                        help="Diff even when an export is partial (its failed scopes are listed, not diffed reliably)")
    diff_p.add_argument("--against", metavar="PROJECT",
                        help="Compare PROJECT as it is with this second project (local or host path, e.g. a copy with a "
                             "planned change) instead of git revisions")
    diff_p.add_argument("--review", metavar="DIR",
                        help="Also write one review artifact into this local directory: review.html + review.json + "
                             "Altium renders (2D with the changed parts/nets highlighted, Bottom Layer, 3D) of both "
                             "boards, the copper route delta and the DRC delta (read-only on both boards)")
    diff_p.add_argument("--review-size", metavar="WxH", help="Render size for --review (default 1200x800)")
    ipc_p = sub.add_parser("ipc", help="Generate footprints with Altium's IPC batch generator and download the new PcbLibs")
    ipc_p.add_argument("inputs", nargs="+", help="IPC batch input files (CSV/XLSX), local or host paths")
    ipc_p.add_argument("--out", type=Path, help="Local destination (default ./etch-ipc/<first input stem>)")
    ipc_p.add_argument("--per-footprint", action="store_true", help="One PcbLib per footprint instead of per input file")
    ipc_p.add_argument("--no-3d", action="store_true", help="Skip native 3D body generation")
    ipc_p.add_argument("--probe", action="store_true", help="Only open and close Altium's batch dialog (no generation)")
    ipc_p.add_argument("--pad-shape", choices=("profile", "wizard"), default="profile",
                       help="profile (default): rounded lands on IC lead families and QFN/DFN signal pins, rectangular "
                            "on SOT/SOD/DPAK/passives and the exposed pad (drawing profile footprint.pad_shape); wizard: "
                            "keep the generator's lands")
    sheets_p = sub.add_parser("sheets", help="plan/apply an sch-layout sheet book; keep/restore hand-edited pages (PLAN_STALE)")
    sheets_p.add_argument("sheets_mode", choices=("plan", "apply", "keep", "restore"))
    sheets_p.add_argument("items", nargs="+", help="plan/apply: the book JSON; keep/restore: page keys, e.g. DIGITAL; "
                                                   "lint: host SchDoc paths")
    sheets_p.add_argument("--project", required=True, help=".PrjPcb (local project folder is staged, or a host path)")
    sheets_p.add_argument("--target", default="Top.SchDoc", help="Top sheet of the book (name in the project folder or host path)")
    sheets_p.add_argument("--library", help="plan/apply: published SchLib the book binds to")
    sheets_p.add_argument("--library-hashes", help="plan/apply: library publication record the book binds to")
    sheets_p.add_argument("--template", help="plan/apply: blank SchDoc for new sheets (default: Altium new document)")
    sheets_p.add_argument("--links", help="apply: <board>.links.json from etch design compile; writes each placed part's "
                                          "footprint library link in the same run (also when the book has no changes)")
    sheets_p.add_argument("--footprint-library", action="append", default=[], metavar="PCBLIB",
                          help="apply --links: a PcbLib the links name (repeatable; default <pcblib>.PcbLib beside --library)")
    sheets_p.add_argument("--allow-warning", action="append", default=[], metavar="KIND",
                          help="apply: an Altium compile WARNING kind this book accepts (repeatable), for example "
                               "eError_NetsWithNoDrivingSource; the blocking error lists the kinds. Errors are never allowed")
    sheets_p.add_argument("--expected-plan-hash", metavar="HASH",
                          help="apply: the plan hash `etch sheets plan` printed; a book, library or sheet changed since "
                               "then refuses PLAN_STALE (without it apply re-plans and applies the fresh plan)")
    sheets_p.add_argument("--expected-links-digest", metavar="DIGEST",
                          help="apply --links: the links digest `etch sheets plan --links` printed; links, book pages or "
                               "PcbLibs changed since then refuse LINKS_PLAN_STALE before any link write")
    sheets_p.add_argument("--overwrite-host", action="store_true", help="Replace host files changed since the last sync")
    sheets_p.add_argument("--json", action="store_true")
    design_p = sub.add_parser("design", help="Typed Python design source: compile to IR (offline)")
    design_sub = design_p.add_subparsers(dest="design_command", required=True)
    design_compile = design_sub.add_parser("compile", help="Compile a design .py to canonical IR JSON (offline)")
    design_compile.add_argument("source", type=Path, help="Design source .py defining one Board class")
    design_compile.add_argument("-o", "--out", type=Path, required=True, help="IR JSON to write (canonical bytes)")
    design_compile.add_argument("--check", action="store_true",
                                help="Write nothing; exit 1 unless --out already holds exactly the compiled bytes")
    design_compile.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    dsheet_p = sub.add_parser("device-sheet", help="Device sheets (U04): list a project's device-sheet folders, plan and place a device-sheet symbol")
    dsheet_sub = dsheet_p.add_subparsers(dest="device_sheet_mode", required=True)
    dsheet_list = dsheet_sub.add_parser("list", help="List device-sheet folders and SchDocs of a local PrjPcb (read-only)")
    dsheet_list.add_argument("project", type=Path, help="PrjPcb with [DeviceSheetFolderN] entries")
    dsheet_list.add_argument("--json", action="store_true")
    dsheet_list.add_argument("--host-map", action="append", default=[], metavar="HOST=LOCAL",
                            help="Map an absolute host folder prefix (as Altium writes it in the PrjPcb) to a local folder; repeatable")
    dsheet_plan = dsheet_sub.add_parser("plan", help="Plan one device-sheet symbol on a SchDoc (read-only; sealed plan_sha256)")
    dsheet_plan.add_argument("project", type=Path, help="PrjPcb with [DeviceSheetFolderN] entries")
    dsheet_plan.add_argument("--sheet", required=True, help="Device sheet file name, e.g. PowerIn.SchDoc")
    dsheet_plan.add_argument("--target", required=True, help="Target SchDoc (host path)")
    dsheet_plan.add_argument("--target-sha256", required=True, help="Target SchDoc sha256 (lower case)")
    dsheet_plan.add_argument("--at-nm", required=True, help="JSON [x, y] top-left in nm")
    dsheet_plan.add_argument("--size-nm", required=True, help="JSON [w, h] in nm")
    dsheet_plan.add_argument("--stable-id", required=True, help="Stable id of the new sheet symbol")
    dsheet_plan.add_argument("--name", help="Sheet symbol name (default: the sheet's stem)")
    dsheet_plan.add_argument("--out", type=Path, required=True, help="Plan file to write (plan_sha256 is the receipt)")
    dsheet_plan.add_argument("--json", action="store_true")
    dsheet_plan.add_argument("--host-map", action="append", default=[], metavar="HOST=LOCAL",
                            help="Map an absolute host folder prefix (as Altium writes it in the PrjPcb) to a local folder; repeatable")
    dsheet_apply = dsheet_sub.add_parser("apply", help="Place a planned device-sheet symbol through schematic.block.apply")
    dsheet_apply.add_argument("plan", type=Path, help="Plan file from etch device-sheet plan")
    dsheet_apply.add_argument("--receipt", required=True, help="The plan's plan_sha256")
    dsheet_apply.add_argument("--if-hash", help="Refuse unless this is the SchDoc sha256 the plan was made against")
    dsheet_apply.add_argument("--dry-run", action="store_true", help="Check plan, receipt, sheet and target hash; write nothing")
    dsheet_apply.add_argument("--json", action="store_true")
    reuse_p = sub.add_parser("reuse", help="Reusable design blocks: capture a sheet + its layout, place it again with new designators and nets")
    reuse_sub = reuse_p.add_subparsers(dest="reuse_mode", required=True)
    reuse_capture = reuse_sub.add_parser("capture", help="Capture a book page and its parts, placement and copper (read-only)")
    reuse_capture.add_argument("pcb", help="Source PcbDoc (host path)")
    reuse_capture.add_argument("--book", type=Path, required=True, help="Sheet book that drew the source sheets")
    reuse_capture.add_argument("--page", required=True, help="Page key of the block's sheet, e.g. SENSOR")
    reuse_capture.add_argument("--anchor", required=True, help="Anchor part; placements give its position")
    reuse_capture.add_argument("--block-id", help="Block name (default: the page's child id)")
    reuse_capture.add_argument("--margin-mm", type=float, default=1.5, help="Copper capture margin around the block's pads")
    reuse_capture.add_argument("--out", type=Path, required=True, help="Block file to write")
    reuse_plan = reuse_sub.add_parser("plan", help="Plan placing a block into a target book and board")
    reuse_plan.add_argument("pcb", help="Target PcbDoc (host path)")
    reuse_plan.add_argument("--block", type=Path, required=True, help="Block file from etch reuse capture")
    reuse_plan.add_argument("--book", type=Path, required=True, help="Sheet book that drew the target sheets")
    reuse_plan.add_argument("--placements", type=Path, required=True,
                            help="JSON list: instance, sheet_at {x,y}, at_nm [x,y], rotation, nets {block: target}, designators, no_erc")
    reuse_plan.add_argument("--out", type=Path, required=True, help="Plan file to write")
    reuse_plan.add_argument("--json", action="store_true")
    reuse_apply = reuse_sub.add_parser("apply", help="Apply a reuse plan: sheets, ECO, placement and copper, repour, verify")
    reuse_apply.add_argument("plan", type=Path, help="Plan file from etch reuse plan")
    reuse_apply.add_argument("--pcb", required=True, help="Target PcbDoc (host path)")
    reuse_apply.add_argument("--project", required=True, help="Target .PrjPcb (host path)")
    reuse_apply.add_argument("--book", type=Path, required=True, help="The book the plan was made against")
    reuse_apply.add_argument("--target", default="Top.SchDoc", help="Top sheet of the book")
    reuse_apply.add_argument("--library", help="Published SchLib the book binds to")
    reuse_apply.add_argument("--library-hashes", help="Library publication record the book binds to")
    reuse_apply.add_argument("--template", help="Trusted SchDoc template for new sheets")
    reuse_apply.add_argument("--allow-locked", action="store_true",
                             help="Also move block parts that were already on the board and are locked (recorded in the result)")
    reuse_pcb_plan = reuse_sub.add_parser("pcb-plan", help="Plan a block's layout onto parts already on the board (read-only, PCB only)")
    reuse_pcb_plan.add_argument("pcb", help="Target PcbDoc (host path)")
    reuse_pcb_plan.add_argument("--block", type=Path, required=True, help="Block file from etch reuse capture")
    reuse_pcb_plan.add_argument("--placements", type=Path, required=True,
                                help="JSON list: instance, at_nm [x,y], rotation, designators {block: board} (all block parts), nets {block: target}")
    reuse_pcb_plan.add_argument("--out", type=Path, required=True, help="PCB plan file to write (plan_sha256 is the receipt)")
    reuse_pcb_plan.add_argument("--json", action="store_true")
    reuse_pcb_apply = reuse_sub.add_parser("pcb-apply", help="Apply a PCB reuse plan: placement and copper, repour, verify, silk")
    reuse_pcb_apply.add_argument("plan", type=Path, help="Plan file from etch reuse pcb-plan")
    reuse_pcb_apply.add_argument("--pcb", required=True, help="Target PcbDoc (host path)")
    reuse_pcb_apply.add_argument("--receipt", required=True, help="The plan's plan_sha256 (from pcb-plan)")
    reuse_pcb_apply.add_argument("--if-hash", help="Refuse unless this is the PcbDoc sha256 the plan was made against")
    reuse_pcb_apply.add_argument("--dry-run", action="store_true", help="Check plan, receipt and target hash; write nothing")
    reuse_pcb_apply.add_argument("--allow-locked", action="store_true", help="Also move mapped parts that are locked")
    project_p = sub.add_parser("project", help="pull: changed project files from the host slot; complete: add PcbDoc/OutJob/parameters from altium/<board>/board.json or an emitted <board>.board.json (--prjpcb)")
    project_p.add_argument("project_mode", choices=("pull", "complete"))
    project_p.add_argument("project", help=".PrjPcb (pull) or board.json (complete)")
    project_p.add_argument("--pcb-template", help="complete: trusted PcbDoc stackup/rules template (overrides board.json)")
    project_p.add_argument("--outjob-template", help="complete: OutJob template (overrides board.json)")
    project_p.add_argument("--prjpcb", help="complete with an emitted <board>.board.json: the .PrjPcb to complete (local or host)")
    project_p.add_argument("--footprint-library", action="append", default=[], metavar="PCBLIB",
                           help="complete: a PcbLib the <board>.links.json beside board.json names; added as a project member")
    project_p.add_argument("--overwrite-host", action="store_true", help="complete: replace host files changed since the last sync")
    project_p.add_argument("--overwrite-local", action="store_true", help="Replace local files changed since the last sync")
    fetch_p = sub.add_parser("fetch", help="Download the host working copy of a local library over it (after --detach or Ctrl-C)")
    fetch_p.add_argument("path")
    fetch_p.add_argument("--overwrite-local", action="store_true", help="Replace a local file that changed since the last sync")
    new_p = sub.add_parser("new", help="Create an empty library with Altium's native API: a SchLib needs nothing, "
                                         "a PcbLib needs --template (a native PcbLib on the host to copy and clear)")
    new_p.add_argument("path")
    new_p.add_argument("--template", help="Host path of a native library to copy and clear (required for a PcbLib)")
    new_p.add_argument("--overwrite", action="store_true", help="Replace an existing local file or host working copy")
    dev_p = sub.add_parser("dev", help="Ship the plugin source to the host: reload = worker hot reload, install = host release + Altium restart")
    dev_p.add_argument("dev_mode", choices=("reload", "install"))
    dev_p.add_argument("--previous", action="store_true",
                       help="install only: put the selected (named) instance back on its previous host build, "
                            "or on the shared build when it has none")
    model_p = sub.add_parser("model", help="3D model placement, LLM in the loop: inspect a footprint, preview candidate "
                             "transforms as Altium renders (--coarse: all 24 orientations), apply a previewed one")
    model_p.add_argument("model_action", choices=("inspect", "preview", "apply"))
    model_p.add_argument("library", type=Path, help="local PcbLib")
    model_p.add_argument("footprint", nargs="?", help="footprint (inspect/preview; apply with --receipt/--id)")
    model_p.add_argument("--coarse", action="store_true", help="preview all 24 axis-aligned orientations, seated, front and top "
                         "views in one contact sheet")
    model_p.add_argument("--set", action="append", default=[], metavar="ID=JSON",
                         help='candidate: fields over the current transform, e.g. \'fix1={"model_rotation_deg":[90,0,180],"origin_mm":[0,0.25]}\' '
                              '(the whole ID=JSON in single quotes works in zsh, bash and PowerShell 7.3+; '
                              'Windows PowerShell 5.1 needs the inner quotes doubled: ""model_rotation_deg"")')
    model_p.add_argument("--views", nargs="+", choices=("top", "front", "right", "2d", "bottom"))
    model_p.add_argument("--zoom", action="append", default=[], metavar="NAME=VIEW:A,B:SPAN",
                         help="zoomed capture for every candidate, on a pad or coordinates: pin1=top:pad=1:1.5mm or "
                              "end=front:-9.8mm,0mm:3mm[:0.02mm] (coordinates on the view's axes, each with a unit: "
                              "top/bottom x,y; front x,height; right y,height; then visible width; optional grid step)")
    model_p.add_argument("--grid", dest="grid_nm", type=_length_arg("--grid"), metavar="LENGTH", help="grid step for all overlays, with a unit, e.g. 0.5mm (default: finer automatically when zoomed in)")
    model_p.add_argument("--body", help="body_unique_id when the footprint has several 3D bodies")
    model_p.add_argument("--seat", choices=("none", "center", "center-bottom"),
                         help="preview: move each candidate's body centre onto the pad-field centre (and its bottom onto "
                              "the board); default center-bottom with --coarse, none otherwise")
    model_p.add_argument("--receipt", help="apply: preview receipt (local copy or host path)")
    model_p.add_argument("--id", dest="preview_id", help="apply: preview id to apply")
    model_p.add_argument("--plan", type=Path, help='apply: JSON list [{"receipt": ..., "id": ...}] applied in one guarded write')
    upgrade_p = sub.add_parser("upgrade", help="After an Altium update: check (self test: qualifies writes on this "
                               "Altium build), status (per-family qualification), qualify --manual (your own override)")
    upgrade_p.add_argument("upgrade_action", choices=("check", "status", "qualify"))
    upgrade_p.add_argument("--manual", action="store_true", help="qualify: record a manual qualification (required)")
    upgrade_p.add_argument("--family", action="append", default=[], help="check: run only this family; qualify: family to qualify (repeatable)")
    upgrade_p.add_argument("--all", action="store_true", help="qualify: every family of this Altium build")
    upgrade_p.add_argument("--reason", help="qualify --manual: why you trust this Altium build (required)")
    upgrade_p.add_argument("--revoke", action="store_true", help="qualify: remove your own manual records for this Altium build whose families are all named by --family (or every one with --all); a dry run without --yes")
    upgrade_p.add_argument("--record", action="append", default=[], help="qualify --revoke: remove only this record (id or recorded-at from the dry run; repeatable); an unknown id is refused")
    upgrade_p.add_argument("--yes", action="store_true", help="qualify --revoke: remove the listed records (without it, only list them)")
    upgrade_p.add_argument("--json", action="store_true", help="check: print the full summary as JSON")
    update_p = sub.add_parser("update", help="Updates of the Windows installer install: check, install (verified), "
                              "auto on|off|status (daily check), skip X.Y.Z, bindings FILE (offline signed binding update)")
    update_p.add_argument("update_action", choices=("check", "install", "auto", "skip", "bindings"))
    update_p.add_argument("version", nargs="?", help="skip: the version to skip; auto: on, off or status; "
                          "bindings: the downloaded etch-native-bindings.json")
    update_p.add_argument("--json", action="store_true")
    update_p.add_argument("--yes", action="store_true", help="install: do not ask before downloading and installing")
    update_p.add_argument("--forget", action="store_true",
                          help="auto off: also delete the updater's state and downloads of this account (uninstall)")
    update_p.add_argument("--background", action="store_true", help=argparse.SUPPRESS)
    selftest_p = sub.add_parser("selftest", help="Live host smoke test: readiness, dialog latch, catalog parity, fixture refresh/converge/render")
    selftest_p.add_argument("--json", action="store_true")
    status = sub.add_parser("status", help="Live host library sync status (--input: the offline drift report, as `etch drift`)")
    status.add_argument("--input", type=Path, help="offline: compose the project drift report from this input (no Altium)")
    status.add_argument("--output", type=Path, help="offline: write the drift report here")
    status.add_argument("--cached-only", action="store_true", help="offline: freshness/cache evidence only, no native files")
    status.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    log_p = sub.add_parser("log", help="Show the plugin's access log (who ran what in Altium, newest first)")
    log_p.add_argument("--limit", type=int, default=30, help="Rows to show (1-1000, default 30)")
    log_p.add_argument("--since", help="Only rows at or after this ISO 8601 time")
    log_p.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    profile_p = sub.add_parser("profile", help="Optional plugin profiling: start, stop, status, report, Chrome trace, clear "
                                               "(docs/PROFILING.md; any command also takes --profile)")
    profile_p.add_argument("profile_action", choices=("start", "stop", "status", "report", "trace", "clear"))
    profile_p.add_argument("--scope", action="append", metavar="ACTION",
                           help="start: profile only jobs of this action (repeatable; default: everything)")
    profile_p.add_argument("--max-events", type=int, help="start: ring size (1000-2000000, default 200000)")
    profile_p.add_argument("--details", action="store_true",
                           help="start: keep span details (enumerated words, numbers, hashed path tags; never design data)")
    profile_p.add_argument("--top", type=int, default=15, help="status/report: rows to show (1-500, default 15)")
    profile_p.add_argument("--job", action="append", metavar="ID", help="report/trace: only these jobs (repeatable)")
    profile_p.add_argument("--out", type=Path, help="trace: write the Chrome trace JSON here (default etch-profile-trace.json)")
    profile_p.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    lint_p = sub.add_parser("lint", help="Check SchLib/PcbLib parts or a drawn sheet against the drawing rules",
                            description="Lint every symbol of a SchLib or every footprint of a PcbLib (Altium's native "
                                        "read-back: the library is pulled first) or of a library bundle JSON (offline), "
                                        "or check a drawn .SchDoc "
                                        "against the sheet layout contract (docs/SYMBOL-STYLE.md, docs/SHEET-STYLE.md). "
                                        "Exit 0 clean, 4 violations.")
    lint_p.add_argument("path", help="A local .SchLib or .PcbLib, a library bundle .json (desired or pulled), or a .SchDoc host path")
    lint_p.add_argument("--svg", help="Sheets: Altium's SVG export of the same sheet (from etch render) for the text checks")
    lint_p.add_argument("--symbols", type=Path, metavar="LIB_BUNDLE_JSON",
                        help="Sheets: SchLib bundle JSON (pulled or desired) whose symbol bodies and pins feed the "
                             "advisory layout rows (text over body/pin, overlapping parts)")
    lint_p.add_argument("--drawing-profile", metavar="NAME_OR_FILE",
                        help="Drawing rules to judge by: a built-in profile name or a profile JSON file (default: "
                             ".etch/profile.json of the project, else etch-default; docs/DRAWING-PROFILE.md)")
    lint_p.add_argument("--overwrite-host", action="store_true",
                        help="Replace a host working copy that changed since the last sync")
    lint_p.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    drift = sub.add_parser("drift", help="Hash-bound project drift report from a status input file; no Altium")
    drift.add_argument("--input", type=Path, required=True, help="Compose the offline project drift report from this input")
    drift.add_argument("--output", type=Path)
    drift.add_argument("--cached-only", action="store_true", help="Use freshness/cache evidence without reading native files")

    job = sub.add_parser("job", help="Show, follow or cancel a host job (e.g. after --detach or a wait timeout)")
    job.add_argument("id")
    job_mode = job.add_mutually_exclusive_group()
    job_mode.add_argument("--wait", action="store_true")
    job_mode.add_argument("--cancel", action="store_true")
    job.add_argument("--timeout", dest="job_timeout", type=float, default=None,
                     help="With --wait: wait at most this many seconds (max 600), then print the running handle again")
    _verb_inline(job)

    sub.add_parser("recovery", help="Show the host's startup recovery: interrupted jobs, their restart rollback, stale document locks")

    evidence = sub.add_parser("evidence", help="Lean release evidence: plan, build, lock, replay, budget; hash-bound checks; sync artifacts")
    evidence_sub = evidence.add_subparsers(dest="evidence_command", required=True)
    evidence_plan = evidence_sub.add_parser("plan", help="Select changed resources and deterministic controls")
    evidence_plan.add_argument("--baseline", type=Path, required=True)
    evidence_plan.add_argument("--pcblib-state", type=Path, required=True)
    evidence_plan.add_argument("--schlib-state", type=Path, required=True)
    evidence_plan.add_argument("--control-count", type=int, default=10)
    evidence_plan.add_argument("--output", type=Path, required=True)
    evidence_build = evidence_sub.add_parser("build", help="Build a self-contained lean review bundle")
    evidence_build.add_argument("--request", type=Path, required=True)
    evidence_build.add_argument("--output", type=Path, required=True)
    evidence_lock = evidence_sub.add_parser("lock", help="Bind exact gate argv, inputs, outputs, and tools")
    evidence_lock.add_argument("--request", type=Path, required=True)
    evidence_lock.add_argument("--repo-root", type=Path, required=True)
    evidence_lock.add_argument("--output", type=Path, required=True)
    evidence_replay = evidence_sub.add_parser(
        "replay", help="Show (default) or, with --execute, run the locked gates in a fresh local clone")
    evidence_replay.add_argument("candidate_directory", type=Path)
    evidence_replay.add_argument(
        "--execute", action="store_true",
        help="Run the commands. They include scripts from the candidate's own repository (python-script/python-module "
             "templates), so this is only safe on candidates you trust. Without it, only print the commands")
    evidence_budget = evidence_sub.add_parser("budget", help="Verify the committed-evidence file and byte budgets")
    evidence_budget.add_argument("candidate_directory", type=Path)
    evidence_budget.add_argument("--maximum-files", type=int, default=500)
    evidence_budget.add_argument("--maximum-bytes", type=int, default=12 * 1024 * 1024)
    evidence_budget.add_argument("--output", type=Path)
    evidence_check = evidence_sub.add_parser(
        "check", help="Hash-bound schematic or design checks (report, index, contract); --verify a saved report")
    evidence_check.add_argument("path", nargs="?")
    evidence_check.add_argument("--report", required=True, help="Hash-bound report path")
    evidence_check.add_argument("--index")
    evidence_check.add_argument("--contract")
    evidence_check.add_argument("--drc", action="store_true", help="With --design, also run the native PCB DRC")
    evidence_check.add_argument("--verify", action="store_true", help="Host-only: verify a saved report against current hashes")
    evidence_check.add_argument("--verify-native", action="store_true", help="With --verify --design, also hash locally accessible native files")
    evidence_check.add_argument("--verify-bundles", action="store_true", help="With --verify --design, recursively reopen locally accessible child bundles")
    evidence_check.add_argument("--previous", help="With --verify, emit new-since-last-check as an identity query")
    evidence_check.add_argument("--design", action="store_true", help="Domain 3: compile + ECO + PCB DRC + PcbDoc/MbaDoc sync")
    evidence_check.add_argument("--options", default="{}")
    evidence_check.add_argument("--options-file", type=Path)
    sync_verify = evidence_sub.add_parser("sync-verify", help="Independently verify a saved native sync artifact without Altium")
    sync_verify.add_argument("artifact")
    sync_replay = evidence_sub.add_parser("sync-replay", help="Verify and replay a cached native sync artifact without Altium")
    sync_replay.add_argument("artifact")
    sync_replay.add_argument("--output", type=Path)

    convergence = sub.add_parser("convergence", help="Plan or apply one whole-project dependency graph")
    convergence_sub = convergence.add_subparsers(dest="convergence_command", required=True)
    convergence_plan = convergence_sub.add_parser("plan", help="Run every declared member planner and emit one composite plan")
    convergence_plan.add_argument("request")
    convergence_plan.add_argument("--plan", required=True)
    convergence_plan.add_argument("--receipt")
    convergence_apply = convergence_sub.add_parser("apply", help="Apply one exact approved composite plan serially")
    convergence_apply.add_argument("request")
    convergence_apply.add_argument("--plan", required=True)
    convergence_apply.add_argument("--expected-plan-hash", required=True)
    convergence_apply.add_argument("--approval", required=True)
    convergence_apply.add_argument("--attribution-ledger", required=True)
    convergence_apply.add_argument("--receipt", required=True)
    convergence_apply.add_argument("--rollback-on-failure", action="store_true")
    convergence_apply.add_argument("--fault-before-member", help=argparse.SUPPRESS)  # test-only fault injection

    pull = sub.add_parser("pull", help="Export exact library or schematic native state (a local library is staged and its bundle + assets downloaded)")
    pull.add_argument("path")
    pull.add_argument("--bundle", help="Bundle path (required for a host path; default for a local library: <stem>.observed.json beside it)")
    pull.add_argument("--overwrite-host", action="store_true", help="Replace a host working copy that changed since the last sync")
    pull.add_argument("--options", default="{}")
    pull.add_argument("--options-file", type=Path)
    _verb_inline(pull)
    pull.add_argument("--scope", choices=("pcb.copper", "schematic"),
                      help="PcbDoc: scoped copper pull (preview), returns copper resources; schematic: SchDoc/PrjPcb observe bundle only")
    pull.add_argument("--select", action="append", help="PcbDoc: one copper net address (repeatable); the address form is in the copper desired state docs. "
                      "Local library, or host PcbDoc dimensions/keepouts/text/fill/region/board-setup layers/rules/classes/xsignals: "
                      "a resource address, name or glob (repeatable); the reply lists just those resources")
    pull.add_argument("--only", type=Path, metavar="FILE", help="Local library or host PcbDoc with --select: write the selected resources as a patch "
                      "file bound to this pull; edit it and pass it to `etch apply` / `etch release plan` (resources it does not name stay as they are)")
    pull.add_argument("--members", action="store_true", help="Scoped copper pull: include normalized members, not only summaries")
    pull.add_argument("--grid-nm", type=int, default=10, help="Scoped copper pull: coordinate rounding grid in nm")
    pull.add_argument("--full", action="store_true",
                      help="Scoped copper pull: full reply (board-wide dirty_addresses list + members), not the compact one")
    pull.add_argument(
        "--background",
        action="store_true",
        help="Submit the library refresh and return the job id; recycle the worker after idle",
    )
    pull.add_argument(
        "--no-recycle",
        action="store_true",
        help="With --background, do not schedule worker recycle after the job",
    )

    for name, help_text in (
        ("import", "Adopt a native library into desired/state without mutation"),
        ("adopt", "Alias of import"),
    ):
        item = sub.add_parser(name, help=help_text)
        item.add_argument("path")
        item.add_argument("--desired", "--desired-bundle-path", dest="desired", required=True)
        item.add_argument("--state", required=True)
        item.add_argument("--adoption-report", required=True)
        item.add_argument("--options", default="{}")
        item.add_argument("--options-file", type=Path)

    release = sub.add_parser("release", help="Release flow: plan, review, approve or reject, apply, attribution, verify, batch")
    release_sub = release.add_subparsers(dest="release_command", required=True)
    plan = release_sub.add_parser("plan", help="Create a hash-bound library or schematic plan")
    plan.add_argument("path")
    plan.add_argument("desired_positional", nargs="?", metavar="desired")
    plan.add_argument("--desired", "--desired-bundle-path", dest="desired", help="the desired bundle (etch_plan desired_bundle_path)")
    plan.add_argument("--options", default="{}")
    plan.add_argument("--options-file", type=Path)
    plan.add_argument("--strict", action="store_true",
                      help="Bind the plan to the whole-document hash (any later edit refuses apply) instead of its scope")
    plan.add_argument("--scope", choices=("schematic",),
                      help="schematic: three-way SchDoc plan (last applied / desired / observed); desired = schematic.apply "
                           "params, a sheet plan or a schematic-desired document")
    plan.add_argument("--observed", type=Path, help="--scope schematic: local observe bundle (etch pull --scope schematic)")
    plan.add_argument("--last-applied", type=Path, help="--scope schematic: last-applied record (default: none)")
    plan.add_argument("--on-drift", choices=("block", "overwrite", "adopt"), default="block",
                      help="--scope schematic: a managed object changed natively since the last apply")
    plan.add_argument("--out", type=Path, help="--scope schematic: write the full plan here")
    _add_staging_flags(plan)

    verify = release_sub.add_parser("verify", help="Verify a saved etch bundle hash without Altium")
    verify.add_argument("bundle")

    cross_probe = sub.add_parser("cross-probe", help="Resolve a native sync difference to exact schematic and PCB objects")
    cross_probe.add_argument("project")
    cross_probe.add_argument("--pcb", required=True)
    cross_probe.add_argument("--sync-artifact", required=True)
    cross_probe.add_argument("--difference-id", required=True)
    cross_probe.add_argument("--artifact", required=True)
    cross_probe.add_argument("--capture-directory")
    cross_probe.add_argument("--width", type=int, default=1600, metavar="PX", help="capture width in px (default 1600)")
    cross_probe.add_argument("--height", type=int, default=1000, metavar="PX", help="capture height in px (default 1000)")

    # No prefix matching: "--plan" must not silently become "--plan-id" (the daily apply has no plan file).
    apply = sub.add_parser(
        "apply", allow_abbrev=False, help="Converge a library to desired state (daily), or apply a stored plan by --plan-id",
        description="Plan, print the diff and electrical-risk table, then one converge job with the plan's "
                    "risk approvals inline. Local files are staged to their host slot and the converged library "
                    "is written back. An approved release plan is applied with `etch release apply`; "
                    "--plan-id ID applies a stored plan (path and desired come from the plan).")
    apply.add_argument("path", nargs="?")
    apply.add_argument("desired_positional", nargs="?", metavar="desired")
    apply.add_argument("--desired")
    apply.add_argument("--options", default="{}")
    apply.add_argument("--options-file", type=Path)
    apply.add_argument("--dry-run", action="store_true", help="Plan and print only; never converge")
    apply.add_argument("--require-risk-approval", action="store_true",
                       help="Stop (exit 3) instead of auto-approving electrical-risk rows")
    apply.add_argument("--full", action="store_true", help="Include the full plan and converge result in the JSON")
    apply.add_argument("--json", action="store_true", help="Print JSON even on a terminal")
    apply.add_argument("--plan-id", help=PLAN_ID_HELP)
    apply.add_argument("--strict", action="store_true", help=STRICT_APPLY_HELP)
    _add_staging_flags(apply)

    release_apply = release_sub.add_parser(
        "apply", help="Apply an exact approved plan (audited release chain)",
        description="Runs the audited release apply chain for one approved plan: --plan P --approval A "
                    "--attribution-ledger L, or --plan-id ID (every bound path from the stored plan).")
    release_apply.add_argument("path", nargs="?")
    release_apply.add_argument("desired_positional", nargs="?", metavar="desired")
    release_apply.add_argument("--desired")
    release_apply.add_argument("--plan", help="Exact approved plan (required without --plan-id)")
    release_apply.add_argument("--approval", help="Required without --plan-id")
    release_apply.add_argument("--attribution-ledger", help="Required without --plan-id")
    release_apply.add_argument("--plan-id", help=PLAN_ID_HELP)
    release_apply.add_argument("--strict", action="store_true", help=STRICT_APPLY_HELP)
    release_apply.add_argument("--options", default="{}")
    release_apply.add_argument("--options-file", type=Path)

    review = release_sub.add_parser("review", help="Stale-check a saved plan and render affected resources")
    review.add_argument("path")
    review.add_argument("--desired", "--desired-bundle-path", dest="desired", required=True)
    review.add_argument("--plan", required=True)
    review.add_argument("--review", required=True)
    review.add_argument("--output", "--output-directory", dest="output", required=True)
    review.add_argument("--options", default="{}")
    review.add_argument("--options-file", type=Path)

    review_plan = release_sub.add_parser("review-plan", help="Hash-check and summarize any managed plan without UI")
    review_plan.add_argument("plan", nargs="?")
    review_plan.add_argument("--review", help="Required without --plan-id (defaults into the plan folder with it)")
    review_plan.add_argument("--plan-id", help=PLAN_ID_HELP)

    approve = release_sub.add_parser("approve", help="Issue an exact hash-bound headless plan approval")
    approve.add_argument("plan")
    approve.add_argument("--review", required=True)
    approve.add_argument("--approval", required=True)
    approve.add_argument("--tier", required=True, choices=("low", "elevated", "top"))
    approve.add_argument("--assertion", required=True, help="Native path to a plugin-pinned channel principal assertion")
    approve.add_argument("--directive-ref")

    reject = release_sub.add_parser("reject", help="Issue an exact hash-bound headless plan rejection")
    reject.add_argument("plan")
    reject.add_argument("--review", required=True)
    reject.add_argument("--rejection", required=True)
    reject.add_argument("--principal", required=True)
    reject.add_argument("--channel", required=True)
    reject.add_argument("--reason", required=True)
    reject.add_argument("--directive-ref")

    attribution = release_sub.add_parser("attribution", help="Query complete approval lineage from an apply receipt")
    attribution.add_argument("receipt")

    render = sub.add_parser("render", help="Render a PcbLib/SchLib, or a SchDoc/PcbDoc/whole PrjPcb, into images on this machine",
                            description="Libraries: one batch render job. Documents (.SchDoc/.PcbDoc/.PrjPcb, local or host "
                                        "path): one render job per document; captures are downloaded "
                                        "hash-verified with a manifest.json (default ./etch-render/<stem>/). A local "
                                        "document is staged with its project; nothing local is modified.")
    render.add_argument("path")
    render.add_argument("output_directory", nargs="?",
                        help="Host output directory (host-path library) or local directory for downloaded captures "
                             "(local library or any document; default ./etch-render/<library or document stem>)")
    render.add_argument("--part", action="append", default=[], metavar="DESIGNATORS",
                        help="PcbDoc: frame these components (U500 or U500,C505; repeatable): their bounds + --margin; "
                             "SchDoc: crop the sheet to their bounds + --margin")
    render.add_argument("--margin", dest="margin_nm", type=_length_arg("--margin"), metavar="LENGTH", default=3_000_000, help="around --part bounds, with a unit, e.g. 3mm (default 3mm)")
    render.add_argument("--net", help="PcbDoc: highlight this net (net-color, the rest dimmed); combinable with --part/--region; "
                                      "with another focus flag or --highlight-mode it joins that query as InNet('<net>')")
    render.add_argument("--highlight-part", action="append", default=[], metavar="DESIGNATORS",
                        help="PcbDoc: highlight these components (InComponent; U1 or U1,C5; repeatable), the rest dimmed")
    render.add_argument("--net-class", action="append", default=[], metavar="NAME",
                        help="PcbDoc: highlight the nets of this net class (InNetClass, e.g. 'All Nets'; repeatable)")
    render.add_argument("--component-class", action="append", default=[], metavar="NAME",
                        help="PcbDoc: highlight the components of this component class (InComponentClass; repeatable)")
    render.add_argument("--query", metavar="EXPR",
                        help="Highlight what this Altium query matches (PcbDoc: e.g. \"IsVia or OnLayer('Top Layer')\"; "
                             "SchDoc: schematic query, filter highlight); joined with the other focus flags by Or")
    render.add_argument("--highlight-mode", choices=etch_render_doc.HIGHLIGHT_MODES,
                        help="Altium's highlight method for the focus: dim (default: the rest dimmed), filter, dim-thicken, "
                             "graph-thicken (SchDoc: filter only)")
    render.add_argument("--region", metavar="X1,Y1,X2,Y2",
                        help="PcbDoc: frame this area relative to the board origin, each coordinate with a unit, e.g. 10mm,20mm,40mm,45mm (the frame of etch export placement, "
                             "etch view and copper geometry; --region-absolute for absolute coordinates); "
                             "SchDoc: crop to this sheet area (+y up)")
    render.add_argument("--region-absolute", action="store_true",
                        help="PcbDoc: --region is in absolute board coordinates (the frame etch find reports bounds_mm in)")
    render.add_argument("--layers", action="append", default=[], metavar="NAMES",
                        help="PcbDoc: single-layer captures, comma-separated: " + ", ".join(etch_render_doc.LAYER_NAMES)
                             + ", or any copper layer of the board's stack by name (e.g. GND_L02), Mid-Layer n, "
                             "Internal Plane n, or L<n> (n-th copper layer from the top); with --part/--region each "
                             "layer is framed on that area")
    render.add_argument("--size", metavar="WxH", help="Capture size in pixels (width 640-4096, height 480-4096; default 1600x1000)")
    render.add_argument("--all-sheets", action="store_true",
                        help="PrjPcb: also render every SchDoc (one PNG per sheet); a PrjPcb otherwise renders its PcbDocs")
    render.add_argument("--pdf", action="store_true", help="Documents: also assemble all PNGs into <stem>.pdf (Pillow, on this machine)")
    render.add_argument("--force", action="store_true", help="Documents: bypass the host capture cache")
    render.add_argument("--drc", action="store_true",
                        help="PcbDoc: run Altium's DRC first and show Altium's own violation display (DRC error and detail "
                             "markers, e.g. the Net Antennae marker) in the capture; the violations are cleared afterwards")
    render.add_argument("--violation", type=int, metavar="N",
                        help="PcbDoc: frame DRC violation N (1-based, the order of etch check --drc rows) + --margin, "
                             "with Altium's violation display (implies --drc)")
    render.add_argument("--camera-distance", type=float, metavar="FACTOR",
                        help="PcbLib --projection perspective: camera distance relative to Altium's own camera (e.g. 3 = three "
                             "times as far, a flatter view; the verified fit keeps the framing)")
    render.add_argument("--camera-fov", type=float, metavar="DEG",
                        help="PcbLib --projection perspective: Altium's camera field of view in degrees (1-120)")
    render.add_argument("--projection", choices=("orthographic", "perspective"),
                        help="3D views (PcbLib and PcbDoc): Altium's own 3D projection; default orthographic")
    render.add_argument("--views", action="append", default=[], metavar="NAMES",
                        help="PcbLib/PcbDoc: Altium's own cameras, comma-separated: " + ", ".join(etch_render_doc.VIEW_NAMES)
                             + " (iso = isometric; default one 2d capture; same as --options '{\"views\": [...]}'); "
                             "PcbDoc: not with --part/--region/--violation or a highlight focus")
    render.add_argument("--only", action="append", default=[], metavar="NAME",
                        help="Render only this footprint/symbol (repeatable; required for SchLib; a symbol renders all its parts)")
    render.add_argument("--strict", action="store_true", help="Fail (exit 3) on render quality findings")
    render.add_argument("--options", default="{}")
    render.add_argument("--options-file", type=Path)
    _add_staging_flags(render, restamp=False, assets=False)

    check = sub.add_parser("check", help="Compile/ERC (+ --drc) a project and print findings "
                                         "(the hash-bound checks are `etch evidence check`)")
    check.add_argument("path")
    check.add_argument("--pcb", action="append", help="Host project: PcbDoc(s) for --drc")
    check.add_argument("--limit", type=int, help="Rows per section (default 40 messages, 20 DRC rows per board)")
    check.add_argument("--full", action="store_true", help="Every message and DRC row (the JSON is compact otherwise)")
    check.add_argument("--json", action="store_true", help="Print the JSON summary")
    check.add_argument("--drc", action="store_true")

    digest_p = sub.add_parser("digest", help="Bounded host digest of pulled sheets + check report (Domain 2 M3)")
    digest_p.add_argument("--index")
    digest_p.add_argument("--report", required=True)
    digest_p.add_argument("--contract")
    digest_p.add_argument("--output")
    digest_p.add_argument("--budget", "--budget-bytes", type=int)
    digest_p.add_argument("--policy-file", "--policy-path", type=Path)
    digest_p.add_argument("--capture-dir", "--capture-directory", type=Path,
                          help="Optional override; default is the index capture_directory")
    digest_p.add_argument("--design", action="store_true", help="Digest an org.etch.design-check-report")

    query_p = sub.add_parser("query", help="Host connectivity query over the mirror + compiled contract")
    query_p.add_argument("--index")
    query_p.add_argument("--report", required=True)
    query_p.add_argument("--contract")
    query_p.add_argument("--kind", required=True, choices=("net-of", "pins-of", "inter-sheet", "new-since", "finding", "message", "cross-document", "capture"))
    query_p.add_argument("--name")
    query_p.add_argument("--previous", "--previous-report", help="earlier report for kind new-since")
    query_p.add_argument("--mirror-join", choices=("auto", "owner", "unique-name"))
    query_p.add_argument("--design", action="store_true", help="Query an org.etch.design-check-report")

    copper_p = sub.add_parser("plan-copper", help="Three-way copper plan (preview, output only): desired/actual/last applied")
    copper_p.add_argument("--desired", required=True)
    copper_p.add_argument("--actual", required=True)
    copper_p.add_argument("--prior-state", help="Last applied copper resources")
    copper_p.add_argument("--output", help="Write the full plan here")
    copper_p.add_argument("--resolve", action="append", default=[], metavar="ADDRESS=adopt|revert",
                          help='Resolve one drift op, e.g. pcb.copper.net["GND"]=adopt (repeatable)')
    copper_p.add_argument("--full", action="store_true", help="Print member lists, not only counts")
    copper_p.add_argument("--moved-pads", help="Pad nets of the parts a place moved ({part, pad, net} rows or a reply with moved_pads): drift on those nets plans board wins")

    copper_a = sub.add_parser("apply-copper", help="Apply an applicable copper plan to a candidate PcbDoc (plan hash + fresh re-pull checked, verified, rollback)")
    copper_a.add_argument("path", help="Host path of the candidate PcbDoc")
    copper_a.add_argument("--plan", required=True, help="Full plan file (plan-copper --output)")
    copper_a.add_argument("--plan-hash", required=True)
    copper_a.add_argument("--desired", required=True)
    copper_a.add_argument("--state", help="Last-applied copper state: read if present, written after a verified apply")
    copper_a.add_argument("--work-dir", help="Local receipt directory (default <plan dir>/copper-apply); the re-pull bundle goes beside the PcbDoc on the host (.etch-copper-apply)")
    copper_a.add_argument("--no-drc", action="store_true", help="Skip the before/after DRC delta")
    copper_a.add_argument("--drc-mode", choices=("report", "gate"), default="report", help="report keeps the write and lists new DRC rows; gate restores on rows outside accepted_drc")
    copper_a.add_argument("--drc-allowed-new", type=int, default=None, help="gate only: uncovered new rows still accepted")
    copper_a.add_argument("--partial", action="store_true", help="Land the nets that pass; failing nets come back as failed_nets (board-level failures still roll back)")

    copper_a.add_argument("--checkpoint-keep", type=int, default=10, help="Checkpoints kept beside --state after clean steps (0: none)")

    copper_k = sub.add_parser("rollback-copper", help="Roll copper + state back to the last clean checkpoint (hash-verified)")
    copper_k.add_argument("--state", required=True, help="Last-applied copper state file the checkpoints belong to")
    copper_k.add_argument("--checkpoint", help="Checkpoint id (default: the last one)")
    copper_k.add_argument("--force", action="store_true", help="Discard a board change made outside etch since the last step")
    copper_k.add_argument("--list", action="store_true", help="List the kept checkpoints; no board call")

    copper_r = sub.add_parser("restore-copper", help="Undo one apply-copper from its receipt (hash-checked backup restore + state reset)")
    copper_r.add_argument("--receipt", required=True, help="Receipt file of the apply (reply receipt_path)")

    review_q = sub.add_parser("review-queue", help="Build a hash-bound agent review queue from native design diagnostics and captures")
    review_q.add_argument("--report", required=True)
    review_q.add_argument("--render-result", action="append", default=[])
    review_q.add_argument("--output", required=True)
    review_q.add_argument("--html", required=True)

    batch = release_sub.add_parser("batch", help="Compile or apply a multi-library release")
    batch_sub = batch.add_subparsers(dest="batch_command", required=True)
    compile_p = batch_sub.add_parser("compile", help="Compile a multi-library release manifest from a draft")
    compile_p.add_argument("draft")
    compile_p.add_argument("--output", required=True)
    apply_p = batch_sub.add_parser("apply", help="Apply a compiled multi-library release manifest: the first run plans every "
                                 "library and stops for approvals; approve each plan, then run it again to apply and publish")
    apply_p.add_argument("manifest")
    apply_p.add_argument("--journal", required=True)

    if etch_lab is not None:
        etch_lab.add_arguments(sub)

    for subparser in _leaf_parsers(sub):
        subparser.add_argument("--instance", default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        # Let the wait flags follow the verb too (`etch apply ... --detach`).
        subparser.add_argument("--wait-timeout", type=float, default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        subparser.add_argument("--detach", action="store_true", default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        subparser.add_argument("--wait-seconds", type=float, default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        # Global output flags after the verb too (`etch render X --color never`); a verb's own --json wins.
        subparser.add_argument("--color", choices=("auto", "always", "never"), default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        # --profile / --profile-trace are taken out of argv by main() before parsing; declared so help and docs know them.
        subparser.add_argument("--profile", action="store_true", default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        subparser.add_argument("--profile-trace", type=Path, default=argparse.SUPPRESS, help=argparse.SUPPRESS)
        if "--json" not in subparser._option_string_actions:
            subparser.add_argument("--json", dest="json_errors", action="store_true", default=argparse.SUPPRESS,
                                   help=argparse.SUPPRESS)
    ux.polish(parser, sub)
    return parser, sub


def _main(argv: list[str] | None = None, *, parser_only: bool = False) -> Any:
    parser, sub = _parser_parts()
    if parser_only:
        return parser

    effective_argv = list(argv) if argv is not None else sys.argv[1:]
    help_all = "--help-all" in effective_argv
    if help_all:
        effective_argv = ["--help" if value == "--help-all" else value for value in effective_argv]
    # Daily help lists the grouped core verbs; every other command still runs, it is only not listed. The parser is
    # shared (built once per process), so the block is set for this parse only and the previous value comes back.
    previous_block = parser.command_block
    parser.command_block = ux.command_block(sub, include_hidden=help_all)
    try:
        args = _caller_inputs(_caller_out(parser.parse_args(effective_argv)))
        if getattr(args, "command", None) == "pull" and isinstance(getattr(args, "only", None), Path):
            args.only = _caller_path(args.only)
        # CLI-PATH1: a relative local `etch new` path resolves against the caller too (a host path stays as given).
        if getattr(args, "command", None) == "new" and not etch_daily.is_host_path(args.path):
            args.path = str(_caller_path(Path(args.path)))
        # CLI-PATH1: the library.refresh job of `pull --background` reads the bundle on the host; a local path would
        # only fail there (PATH_NOT_ALLOWED) after the submit, so it is refused here, before any host call.
        if (getattr(args, "command", None) == "pull" and getattr(args, "background", False) and args.bundle
                and not etch_daily.is_native_path(args.bundle)):
            raise etch_daily.InputError("ARGUMENT_INVALID", f"etch pull --background needs a host --bundle path "
                                        f"(C:\\...), not a local one: {args.bundle}")
    finally:
        parser.command_block = previous_block
    ux.Colour.configure(getattr(args, "color", None))
    ux.ErrorFormat.configure(args)
    args.url_explicit = url_given(effective_argv) or env_has("ETCH_URL")
    args.command = _command_path(args)
    if args.command in ("device-sheet list", "device-sheet plan"):
        return _device_sheet(args)
    if args.command == "design compile":
        return _design_compile(args)
    if args.command == "ibis-check":
        try:
            result = etch_ibis.check(args.file, component=args.component,
                                     pins=[pin.strip() for pin in args.pins.split(",") if pin.strip()] if args.pins else None)
        except (OSError, ValueError) as error:
            print(f"etch ibis-check: {error}", file=sys.stderr)
            return 2
        if args.json or not sys.stdout.isatty():
            _print(result)
        else:
            print("\n".join(etch_ibis.format_check(result)))
        return 0 if result["ok"] else 1
    if args.command == "completion":
        shell = args.shell or ux.detect_shell()
        if shell is None:
            parser.error("etch completion: name the shell: etch completion zsh|bash|powershell")
        sys.stdout.write(ux.completion_script(build_parser(), shell))
        return 0
    if args.command in {"setup", "uninstall", "plugin", "mcp", "skills"}:
        return _install_commands(args)
    if args.command == "update":
        return _update_command(args)
    try:
        _require_input_paths(args)
        _resolve_lengths(args)
    except ValueError as exc:
        return _report_error(exc, args)
    etch_daily.localize_args(args)
    if args.command == "sheets" and getattr(args, "expected_plan_hash", None) and args.sheets_mode != "apply":
        parser.error("--expected-plan-hash is for etch sheets apply only")
    if args.command == "sheets" and getattr(args, "expected_links_digest", None) and (
            args.sheets_mode != "apply" or not args.links):
        parser.error("--expected-links-digest is for etch sheets apply --links only")
    if args.command == "eco" and getattr(args, "expected_plan_hash", None) and not args.apply:
        parser.error("--expected-plan-hash is for etch eco --apply only")
    if (args.command == "board" and getattr(args, "expected_plan_hash", None)
            and (getattr(args, "board_mode", None) != "apply" or args.dry_run)):
        parser.error("--expected-plan-hash is for etch board apply without --dry-run only")
    if args.command in {"apply", "release plan", "release apply"}:
        if args.desired and args.desired_positional and args.desired != args.desired_positional:
            parser.error("give the desired bundle once (positional or --desired)")
        args.desired = args.desired or args.desired_positional
        if not args.desired and not getattr(args, "plan_id", None):
            parser.error(f"etch {args.command} needs a desired bundle: etch {args.command} <library> <desired>")
        if getattr(args, "scope", None) == "schematic":
            if not args.observed:
                parser.error("etch release plan --scope schematic needs --observed <bundle> (etch pull --scope schematic)")
            from . import schematic_plan_ir as schematic_ir
            try:
                _print(schematic_ir.plan_files(args.path, Path(args.desired), args.observed, args.last_applied,
                                               args.on_drift, args.out))
            except (OSError, ValueError) as exc:
                _print({"error": {"code": "SCHEMATIC_PLAN_INVALID", "message": str(exc)}})
                return 2
            return 0

    if etch_lab is not None and args.command in etch_lab.OFFLINE_COMMANDS:
        return etch_lab.run_offline(args, _print, _error_code)

    if args.command == "check":
        try:
            bridge = _bridge(args)
            summary = etch_ops.check(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), args.path,
                                     drc=args.drc, pcbs=args.pcb)
        except _HANDLED as exc:
            return _report_error(exc, args)
        if args.json or not sys.stdout.isatty():
            from .mcp_server import shape_check
            _print(shape_check(summary, limit=args.limit, full=args.full))
        etch_daily.emit_lines(ux.colour_summary(etch_ops.format_check(
            summary, limit=max(len(summary["messages"]), 1) if args.full else args.limit or 40)))
        return 0 if summary["passed"] else 3
    if args.command == "evidence check":
        if args.drc and not args.design:
            ux.emit_error({"error": {"code": "NOT_IN_DOMAIN_2", "message": DRC_NOT_IN_DOMAIN}})
            return 2
        if args.verify:
            try:
                if args.design:
                    from .design_surfaces import load as load_design, query as design_query, verify_report as verify_design
                    report = load_design(args.report)
                    value = verify_design(report, verify_native=args.verify_native, verify_bundles=args.verify_bundles)
                    if args.previous:
                        value["new_since"] = design_query("new-since", report, previous=load_design(args.previous))["rows"]
                        value["new_since_count"] = len(value["new_since"])
                    _print(value)
                    return 0
                from .schematic_state import load, new_since, verify_report
                if not args.index:
                    raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch evidence check --verify requires --index")
                report = load(args.report)
                index = load(args.index)
                contract = load(args.contract) if args.contract else None
                value = verify_report(report, index, contract)
                if args.previous:
                    value["new_since"] = new_since(report, load(args.previous))
                    value["new_since_count"] = len(value["new_since"])
                _print(value)
                return 0
            except (ValueError, OSError, json.JSONDecodeError, KeyError) as exc:
                ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
                return 2
        if args.design and not args.path:
            ux.emit_error({"error": {"code": "ARGUMENT_REQUIRED", "message": "etch evidence check --design requires a project path"}})
            return 2
        if not args.design and (not args.path or not args.index):
            ux.emit_error({"error": {"code": "ARGUMENT_REQUIRED", "message": "etch evidence check requires a project path and --index unless --verify"}})
            return 2

    if args.command == "review-queue":
        try:
            from .design_surfaces import load as load_design, review_queue
            value = review_queue(load_design(args.report), [load_design(path) for path in args.render_result], args.output, args.html)
            _print(value)
            return 0
        except (ValueError, OSError, json.JSONDecodeError, KeyError) as exc:
            ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
            return 2

    if args.command in {"digest", "query"}:
        try:
            if args.design:
                from .design_surfaces import digest as design_digest, load as load_design, query as design_query
                report = load_design(args.report)
                if args.command == "digest":
                    value = design_digest(report, budget_bytes=args.budget or 65536)
                    if args.output:
                        from .library_state import dump
                        dump(args.output, value)
                else:
                    value = design_query(args.kind, report, name=args.name, previous=load_design(args.previous) if args.previous else None)
                _print(value)
                return 0
            if not args.index:
                raise etch_daily.InputError("ARGUMENT_REQUIRED", f"etch {args.command} requires --index unless --design")
            from .library_state import dump
            from .schematic_state import load
            from .schematic_surfaces import bind_native_captures, digest, query
            index = load(args.index)
            report = load(args.report)
            contract = load(args.contract) if getattr(args, "contract", None) else None
            bundles = [load(sheet["bundle_path"]) for sheet in index["sheets"]]
            if args.command == "digest":
                policy = _options(None, args.policy_file) if args.policy_file else {}
                from .etch_mcp_catalog import read_only_run
                # read-only MCP (or etch_exec_read): no EMF -> SVG transcode beside the captures
                bind_native_captures(index, args.capture_dir, transcode=not read_only_run())
                artifact_dir = Path(args.output).parent if args.output else None
                value = digest(index, bundles, report, contract,
                               budget_bytes=args.budget or policy.get("digest_budget_bytes") or 65536,
                               policy=policy, artifact_dir=artifact_dir)
                if args.output:
                    dump(args.output, value)
                _print(value)
                return 0
            value = query(args.kind, index=index, bundles=bundles, report=report, contract=contract,
                          name=args.name, previous=load(args.previous) if args.previous else None,
                          mirror_join=None if not args.mirror_join or args.mirror_join == "auto" else args.mirror_join)
            _print(value)
            return 0
        except DigestBudgetError as exc:
            ux.emit_error({"error": {"code": "DIGEST_BUDGET_EXCEEDED", "message": str(exc),
                                        "budget": exc.budget, "actual": exc.actual, "spilled": exc.spilled}})
            return 2
        except (ValueError, OSError, json.JSONDecodeError, KeyError) as exc:
            ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
            return 2

    if args.command == "plan-copper":
        try:
            from .copper_ir import plan_files
            value = plan_files(args.desired, args.actual, args.prior_state, args.resolve, args.full, args.output,
                               args.moved_pads)
        except (ValueError, OSError, KeyError) as exc:
            ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
            return 2
        _print(value)
        return 0 if value["applicable"] else 1

    if args.command == "release verify":
        try:
            from .schematic_state import load, verify_document
            from .library_state import BUNDLE_SCHEMA as LIBRARY_BUNDLE, content_hash
            from .ir_namespace import matches
            document = load(args.bundle)
            if matches(document.get("schema"), LIBRARY_BUNDLE):
                supplied = document.get("content_hash")
                actual = content_hash(document)
                if supplied != actual:
                    raise ValueError(f"library hash stale: the supplied content_hash is not {actual}")
                value = {"status": "verified", "schema": document.get("schema"), "content_hash": actual, "altium_required": False}
            else:
                value = verify_document(document)
            _print(value)
            return 0
        except (ValueError, OSError, json.JSONDecodeError) as exc:
            ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
            return 2

    if args.command in {"evidence sync-verify", "evidence sync-replay"}:
        try:
            from .sync_result import dump, load, replay, verify
            artifact = load(args.artifact)
            if args.command == "evidence sync-verify":
                verified = verify(artifact)
                value = {"status": "verified", "content_hash": verified["content_hash"],
                         "in_sync": verified["in_sync"], "difference_count": verified["difference_count"],
                         "altium_required": False}
            else:
                value = replay(artifact)
                if args.output:
                    dump(args.output, value)
            _print(value)
            return 0
        except (ValueError, OSError, json.JSONDecodeError, KeyError) as exc:
            ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
            return 2

    if args.command == "release plan":
        options = _options(args.options, args.options_file)
        if _schematic_desired(args.desired):
            try:
                from .schematic_state import load, plan_observe
                desired = load(args.desired)
                observed = load(options["observed_bundle_path"]) if options.get("observed_bundle_path") else desired
                _print(plan_observe(desired, observed))
                return 0
            except (ValueError, OSError, json.JSONDecodeError) as exc:
                ux.emit_error({"error": {"code": _error_code(exc), "message": str(exc)}})
                return 2

    try:
        if args.command == "view":
            return _view(args)
        if args.command == "copper check":
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.check_main(args, lambda: _bridge(args))
        if args.command == "copper feasibility":
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.feasibility_main(args)
        if args.command == "copper whatif":
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.whatif_main(args)
        if args.command == "copper fanout":
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.fanout_main(args)
        if args.command == "copper preview":
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.preview_main(args)
        if args.command in ("copper digest", "copper freemap"):
            from . import etch_copper_digest_cli
            return etch_copper_digest_cli.main(args)
        if args.command == "pcb copper-at":
            from . import etch_copper_at
            try:
                return etch_copper_at.main(args)
            except (ValueError, OSError, json.JSONDecodeError) as exc:
                ux.emit_error({"error": {"code": "COPPER_AT_INPUT_INVALID", "message": str(exc)}})
                return 2
        if args.command == "islands":
            return _islands(args)
        if args.command == "ask":
            return _ask_design(args)
        if args.command == "summary":
            return _summary(args)
        if args.command == "result":
            from .etch_result_pages import page
            try:
                _print(page(args.path, key=args.key, cursor=args.cursor, limit=args.limit))
            except etch_daily.InputError as exc:
                ux.emit_error({"error": {"code": exc.code, "message": str(exc)}}, indent=None)
                return 2
            return 0
        if args.command == "erc-config":
            return _erc_config(args)
        if args.command == "snapshot" and (args.list or args.prune or args.show_handle is not None or args.scope
                                           or not (args.project or "").lower().endswith(".prjpcb")):
            return _snapshot_read(args)
        if args.command == "export" and etch_snapshot.handle_from(args):
            read = etch_snapshot.read_export(etch_daily.load_settings(), etch_snapshot.handle_from(args), operand=args.project)
            _warn(args, read.warnings, read.handle)
            if args.out:
                Path(args.out).write_text(json.dumps(read.document, indent=2) + "\n", encoding="utf-8")
            else:
                from .mcp_server import export_sections
                _print(export_sections(read.document, args.sections))
            return read.exit_code
        if args.command == "trace":
            return _trace(args)
        if args.command == "spice":
            return _spice(args)
        if args.command == "pcb route":
            from . import etch_routing_paths
            try:
                return etch_routing_paths.run(args, lambda: _bridge(args))
            except (etch_routing_paths.RouteError, ValueError, OSError, json.JSONDecodeError) as exc:
                ux.emit_error({"error": {"code": "ROUTE_" + type(exc).__name__.upper(), "message": str(exc)}})
                return 2
        if args.command == "pcb stitch":
            from . import etch_stitching
            try:
                return etch_stitching.run(args, lambda: _bridge(args))
            except (etch_stitching.StitchError, ValueError, OSError, json.JSONDecodeError) as exc:
                error = {"code": "STITCH_" + type(exc).__name__.upper(), "message": str(exc)}
                if isinstance(getattr(exc, "detail", None), dict):   # undone / PARTIAL_APPLY: status, fence_refusal, grid_backup, drc
                    error["details"] = exc.detail
                ux.emit_error({"error": error})
                return 2
        if args.command.startswith("cam "):
            from . import etch_cam_compare, etch_spatial
            try:
                return etch_cam_compare.run(args, lambda: _bridge(args))
            except (etch_cam_compare.CamError, etch_spatial.SpatialError, ValueError, OSError, json.JSONDecodeError) as exc:
                ux.emit_error({"error": {"code": "CAM_" + type(exc).__name__.upper(), "message": str(exc)}})
                return 2
        if args.command.startswith("pcb "):
            from . import etch_spatial
            try:
                if args.command == "pcb place-audit":
                    from . import place_audit
                    return place_audit.run(args, lambda: _bridge(args))
                return etch_spatial.run(args, lambda: _bridge(args))
            except (etch_spatial.SpatialError, ValueError, OSError, json.JSONDecodeError) as exc:
                ux.emit_error({"error": {"code": "SPATIAL_" + type(exc).__name__.upper(), "message": str(exc)}})
                return 2
        if args.command == "actions":
            if args.live:
                value = etch_actions.live_report(_bridge(args).capabilities())
                etch_actions.emit(value, etch_actions.live_lines(value), args.json)
                return 0 if value["ok"] else 1
            value = etch_actions.listing(args.filter, family=args.family, read_only=args.read_only)
            etch_actions.emit(value, etch_actions.listing_lines(value), args.json)
            return 0
        if args.command == "api":
            from . import etch_stubs
            value = etch_stubs.write(args.out)
            etch_actions.emit(value, [f"wrote {value['files']} stub files ({value['functions']} functions, "
                                      f"{value['families']} families) to {value['out_dir']}"], args.json)
            return 0
        if args.command == "describe-warning":
            return _describe_warning(args)
        if args.command in ("search", "describe"):
            from . import mcp_server
            try:
                if args.command == "search":
                    value = mcp_server.search_reply({"query": " ".join(args.query) or None, "kind": args.kind,
                                                     "limit": args.limit, "read_only": args.read_only,
                                                     "include_hidden": args.include_hidden,
                                                     "include_legacy": args.include_legacy})
                    lines = [f"{row.get('sig') or row['name'] + ' ' + '|'.join(row['members'])}  {row['kind']}  "
                             f"{'read' if row['read_only'] else 'write'}  {row['summary']}"
                             + (f"  [hidden: {row['hidden']}]" if row.get("hidden") else "")
                             for row in value.get("results", [])]
                    lines += [f"... {value['truncated']} more (--limit)"] if value.get("truncated") else []
                    hidden = value.get("hidden") or {}
                    lines += [f"({sum(hidden.values())} hidden: "
                              + ", ".join(f"{count} {code.replace('_', ' ')}" for code, count in hidden.items())
                              + ("; --include-legacy, " if "legacy" in hidden else "; ")
                              + "--include-hidden)"] if hidden else []
                else:
                    one = {"name": args.name[0]} if len(args.name) == 1 else {"names": args.name}
                    sections = [*(args.sections or []), *(["schema"] if args.schema else []),
                                *(["stub"] if args.stub and "stub" not in (args.sections or []) else [])]
                    value = mcp_server.describe_reply({**one, "verbose": args.verbose, "sections": sections or None})
                    entries = [entry for row in value.get("results", [value]) for entry in row.get("results", [row])]
                    lines = (etch_actions.describe_lines(etch_actions.describe(args.name[0]))
                             if value.get("kind") == "action" and not sections
                             else [entry.get("stub") or f"# {entry.get('name')}: no stub (not a canonical action)"
                                   for entry in entries] if args.stub and not args.sections and not args.schema
                             else [json.dumps(value, indent=1, ensure_ascii=False)])
            except (KeyError, ValueError, etch_daily.InputError) as exc:
                ux.emit_error({"error": {"code": "UNKNOWN_ACTION", "message": str(exc).strip("'")}})
                return 2
            etch_actions.emit(value, lines, args.json)
            return 0
        if args.command == "dev":
            etch_snapshot.refuse_live(args, "etch dev")
            etch_resources.require_source_checkout("etch dev")
            _print(etch_ops.dev_deploy(args.dev_mode, instance_id=etch_daily.load_settings().instance_id,
                                         previous=args.previous))
            return 0
        if args.command == "doctor":
            etch_snapshot.refuse_live(args, "etch doctor")
            checks = etch_ops.doctor(lambda: _bridge(args))
            if args.json or not sys.stdout.isatty():
                _print(checks)
            etch_daily.emit_lines(ux.doctor_lines(checks) if ux.Colour.enabled(sys.stderr) else etch_ops.format_doctor(checks))
            return 1 if any(check["status"] == "fail" for check in checks) else 0
        if args.command in {"find", "show", "selection", "open"}:
            from . import etch_live
            bridge = _bridge(args)
            if args.command == "find":
                result = etch_live.find(bridge, args.document, args.expression, limit=args.limit)
                if args.json or not sys.stdout.isatty():
                    _print(result)
                else:
                    etch_daily.emit_lines(etch_live.format_find(result))
                return 0
            if args.command == "show":
                record = json.loads(args.record.read_text(encoding="utf-8-sig")) if args.record else None
                violation = (etch_live.drc_violation(args.drc_result, args.index) if args.drc_result
                             else _json_object(args.violation, "--violation") if args.violation else None)
                target = etch_live.show_target(args.document, net=args.net, designator=args.designator, pad=args.pad, pin=args.pin,
                                               uid=args.uid, kind=args.kind, violation=violation, record=record)
                _print(etch_live.show(bridge, args.document, target, keep_open=args.keep_open))
                return 0
            if args.command == "selection":
                if args.validate:
                    candidate = Path(args.validate)
                    result = (etch_live.validate(bridge, objects=etch_live.selection_objects(candidate)) if candidate.is_file()
                              else etch_live.validate(bridge, snapshot_id=args.validate))
                    _print(result)
                    return 0
                result = etch_live.selection(bridge, snapshot_id=args.selection_id, page=args.page, page_size=args.page_size)
                if args.json or not sys.stdout.isatty():
                    _print(result)
                else:
                    etch_daily.emit_lines(etch_live.format_selection(result))
                return 0
            _print(etch_live.close_project(bridge, args.project) if args.close
                   else etch_live.open_project(bridge, args.project, compile=not args.no_compile))
            return 0
        if args.command in {"dialog", "call", "run", "host", "selftest", "snapshot", "upgrade", "model", "fetch", "new", "outputs", "ipc", "sheets", "project", "eco", "clean", "sync",
                            "export", "diff", "board", "state", "mcad", "settings", "reuse", "device-sheet apply"}:
            if args.command == "upgrade" and args.upgrade_action == "check":   # names every missing input, stages nothing
                from . import etch_upgrade
                etch_upgrade.preflight()
                etch_upgrade.validate_families(args.family or None)
            bridge = _bridge(args)
            if args.command == "settings":
                from . import etch_settings
                if args.settings_command == "get":
                    census = etch_settings.get(bridge, engine_only=args.engine)
                    if args.json or not sys.stdout.isatty():
                        _print(census)
                    else:
                        etch_daily.emit_lines(etch_settings.format_census(census, keys=args.keys))
                    return 0
                changes = etch_settings.plan(etch_settings.get(bridge), args.assignments)
                etch_daily.emit_lines(etch_settings.format_changes(changes))
                if args.dry_run or not changes:
                    return 0
                result = etch_settings.apply(bridge, changes)
                print(f"{result['status']}; Altium saves preferences when it exits normally", file=sys.stderr)
                if not sys.stdout.isatty():
                    _print(result)
                return 0
            if args.command == "device-sheet apply":
                return _device_sheet(args, bridge)
            if args.command == "reuse":
                return _reuse(args, bridge)
            if args.command == "mcad":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
                log = lambda line: print(line, file=sys.stderr)  # noqa: E731
                if args.mcad_mode == "export":
                    _print(etch_mcad.export(bridge, stager, args.project, pcb=args.pcb, destination=args.out,
                                            step=not args.no_step, include_vias=args.vias, log=log))
                    return 0
                summary = etch_mcad.import_(bridge, stager, args.project, args.exchange, pcb=args.pcb,
                                            sections=tuple(args.only) if args.only else etch_mcad.SECTIONS,
                                            dry_run=args.dry_run, log=log)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_mcad.format_import(summary))
                return 0
            if args.command == "state":
                mode = "status" if args.status else "discard" if args.discard else "restore"
                summary = etch_board_place.run_restore(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()),
                                                       args.project, pcb=args.pcb, mode=mode, yes=args.yes,
                                                       snapshot=_caller_path(args.snapshot) if args.snapshot else None)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                formatter = {"status": etch_board_place.format_status,
                             "discard": etch_board_place.format_discard}.get(mode, etch_board_place.format_restore)
                etch_daily.emit_lines(formatter(summary))
                return 0
            if args.command == "board":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
                if args.board_mode == "pull":
                    _print(etch_board.pull(bridge, stager, args.project, pcb=args.pcb,
                                           out=_caller_path(args.file) if args.file else None))
                    return 0
                if args.board_mode == "place":
                    summary = etch_board_place.run(bridge, stager, args.project, pcb=args.pcb,
                                                   placement=_caller_path(args.placement) if args.placement else None,
                                                   rooms=_caller_path(args.rooms) if args.rooms else None,
                                                   pours=_caller_path(args.pours) if args.pours else None,
                                                   dry_run=args.dry_run, log=lambda line: print(line, file=sys.stderr),
                                                   fault_after=args.fault_after)
                    if args.json or not sys.stdout.isatty():
                        _print(summary)
                    etch_daily.emit_lines(etch_board_place.format_place(summary))
                    return 0
                summary = etch_board.apply(bridge, stager, args.project, pcb=args.pcb,
                                           setup=_caller_path(args.file) if args.file else None, dry_run=args.dry_run,
                                           log=lambda line: print(line, file=sys.stderr),
                                           expected_plan_hash=args.expected_plan_hash)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_board.format_apply(summary))
                return 0
            if args.command == "snapshot":
                manifest = etch_snapshot.create(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), args.project,
                                                refresh=args.refresh, log=lambda line: print(line, file=sys.stderr))
                summary = {**etch_snapshot.Snapshot(etch_snapshot.resolve(etch_daily.load_settings(), manifest["handle"])).summary(),
                           "reused": manifest.get("reused", False)}
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                else:
                    etch_daily.emit_lines(etch_snapshot.summary_lines(summary))
                return 0
            if args.command == "export":
                if not args.project:
                    raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch export needs the project (.PrjPcb) or --snapshot HANDLE")
                document = etch_ops.export(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), args.project,
                                           use_cache=not args.no_cache)
                for line in etch_ops.partial_warnings(document):
                    print(line, file=sys.stderr)
                if args.out:
                    Path(args.out).write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
                    print(f"{len(document['components'])} components, {len(document['nets'])} nets -> {args.out}", file=sys.stderr)
                else:
                    from .mcp_server import export_sections
                    _print(export_sections(document, args.sections))
                return _empty_export_exit(document)
            if args.command == "diff":
                if args.review and etch_daily.is_host_path(args.review):
                    raise etch_daily.InputError("ARGUMENT_INVALID", "--review writes into a directory on this machine, "
                                                                    "not a host path")
                changes = etch_ops.diff(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), args.project,
                                        before=args.before, after=args.after, log=lambda line: print(line, file=sys.stderr),
                                        allow_partial=args.allow_partial, against=args.against, review=args.review,
                                        review_size=etch_render_doc.parse_size(args.review_size))
                for line in etch_ops.diff_partial_warnings(changes):
                    print(line, file=sys.stderr)
                if args.json or not sys.stdout.isatty():
                    _print(changes)
                etch_daily.emit_lines(etch_design.format_diff(changes, limit=args.limit))
                if changes.get("review"):
                    print(f"review: {Path(changes['review']['directory']) / 'review.html'} "
                          f"({changes['review']['images']} image(s))", file=sys.stderr)
                return 0
            if args.command == "sync":
                summary = etch_ops.sync(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()), args.project, drc=args.drc,
                                        apply_eco=args.apply_eco, outputs_package=args.outputs, destination=args.out,
                                        log=lambda line: print(line, file=sys.stderr),
                                        allow_project_changes=args.allow_project_changes)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_ops.format_sync(summary))
                return 0 if summary["passed"] else 3
            if args.command == "clean" and args.backups:
                summary = etch_ops.clean_backups(bridge, args.backups, keep=args.keep, yes=args.yes,
                                                  protect=args.protect)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_ops.format_clean_backups(summary))
                return 0 if not summary.get("failed") else 3
            if args.command == "clean":
                summary = etch_ops.clean(bridge, etch_daily.Stager(bridge, etch_daily.load_settings()),
                                         older_than_days=args.older_than, yes=args.yes, force=args.force)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_ops.format_clean(summary))
                return 0
            if args.command == "eco":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
                summary = etch_ops.eco(bridge, stager, args.project, pcb=args.pcb, apply=args.apply, only=args.only,
                                       deny_kinds=args.deny_kind, to=args.to, log=lambda line: print(line, file=sys.stderr),
                                       expected_plan_hash=args.expected_plan_hash)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_ops.format_eco(summary, limit=args.limit))
                return 3 if summary["blockers"] or (args.apply and summary["selected"] and not summary["applied"]) else 0
            if args.command == "project":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=getattr(args, "overwrite_host", False))
                if args.project_mode == "complete":
                    _print(etch_ops.project_complete(bridge, stager, Path(args.project), pcb_template=args.pcb_template,
                                                     outjob_template=args.outjob_template,
                                                     log=lambda line: print(line, file=sys.stderr),
                                                     prjpcb=args.prjpcb, footprint_libraries=args.footprint_library))
                    return 0
                _print(etch_daily.pull_project(stager, Path(args.project), overwrite_local=args.overwrite_local))
                return 0
            if args.command == "sheets":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
                if args.sheets_mode in ("keep", "restore"):
                    handler = etch_ops.sheets_keep if args.sheets_mode == "keep" else etch_ops.sheets_restore
                    _print(handler(bridge, stager, args.items, project=args.project, target=args.target))
                    return 0
                # --template is optional: without it Altium creates each new page itself (new-document route).
                if len(args.items) != 1 or not (args.library and args.library_hashes):
                    parser.error("etch sheets plan|apply needs one book plus --library and --library-hashes")
                summary = etch_ops.sheets(bridge, stager, args.items[0], project=args.project, target=args.target,
                                          library=args.library, library_hashes=args.library_hashes,
                                          template=args.template, apply=args.sheets_mode == "apply",
                                          log=lambda line: print(line, file=sys.stderr),
                                          allow_warnings=args.allow_warning, links=args.links,
                                          footprint_libraries=args.footprint_library,
                                          expected_plan_hash=args.expected_plan_hash,
                                          expected_links_digest=args.expected_links_digest)
                if args.json or not sys.stdout.isatty():
                    _print(summary)
                etch_daily.emit_lines(etch_ops.format_sheets(summary))
                return 3 if summary["blockers"] or (summary.get("links") or {}).get("refused") else 0
            if args.command in {"outputs", "ipc"}:
                stager = etch_daily.Stager(bridge, etch_daily.load_settings())
                if args.command == "outputs" and args.package:
                    stem = Path(args.project.replace("\\", "/")).stem
                    value = etch_ops.output_package(bridge, stager, args.project, args.package,
                                                    destination=args.out or _caller_path(Path("etch-outputs") / stem),
                                                    log=lambda line: print(line, file=sys.stderr),
                                                    allow_project_changes=args.allow_project_changes,
                                                    templates=args.templates, strict=args.strict_outputs)
                    if not sys.stdout.isatty():
                        _print(value)
                    etch_daily.emit_lines([f"{run['medium']}: {len(run['files'])} file(s) -> "
                                           f"{Path(run['files'][0]['file']).parent if run['files'] else '-'}"
                                           for run in value["outputs"]])
                    return 0 if value["passed"] else 3
                if args.command == "outputs":
                    if not args.outjob:
                        parser.error("etch outputs needs --package fab|assembly|manufacturing|docs|all or --outjob NAME [--medium M]")
                    stem = Path(args.project.replace("\\", "/")).stem
                    _print(etch_ops.outputs(bridge, stager, args.project, args.outjob, medium=args.medium, kind=args.kind,
                                            destination=args.out or _caller_path(Path("etch-outputs") / stem),
                                            strict=args.strict_outputs, log=lambda line: print(line, file=sys.stderr)))
                else:
                    stem = Path(args.inputs[0].replace("\\", "/")).stem
                    _print(etch_ops.ipc(bridge, stager, args.inputs, destination=args.out or _caller_path(Path("etch-ipc") / stem),
                                        per_footprint=args.per_footprint, no_3d=args.no_3d, probe=args.probe,
                                        pad_shape=args.pad_shape, log=lambda line: print(line, file=sys.stderr)))
                return 0
            if args.command == "new":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite)
                _print(etch_daily.new_library(stager, Path(args.path), template=args.template, overwrite=args.overwrite))
                return 0
            if args.command == "fetch":
                stager = etch_daily.Stager(bridge, etch_daily.load_settings())
                _print(etch_daily.fetch_library(stager, Path(args.path), overwrite_local=args.overwrite_local))
                return 0
            if args.command == "dialog":
                _print(etch_ops.dialog(bridge, args.dialog_action))
                return 0
            if args.command == "model":
                from . import etch_model
                log = lambda line: print("etch: " + line, file=sys.stderr)  # noqa: E731
                if args.model_action in ("inspect", "preview") and not args.footprint:
                    raise etch_daily.InputError("ARGUMENT_REQUIRED", f"{args.model_action} needs a footprint")
                if args.model_action == "inspect":
                    _print(etch_model.inspect(bridge, args.library, args.footprint))
                elif args.model_action == "preview":
                    candidates = []
                    for item in args.set:
                        name, _, fields = item.partition("=")
                        candidates.append({"id": name, "fields": json.loads(fields)})
                    zooms = []
                    for item in args.zoom:
                        name, _, spec = item.partition("=")
                        view, center, span, *grid = spec.split(":")
                        target = ({"pad": center.split("=", 1)[1]} if center.startswith("pad=")
                                  else {"center_mm": _mm_each(etch_lengths.parse_length_list(center, "--zoom", 2))})
                        zooms.append({"name": name, "view": view, "span_mm": _mm(etch_lengths.parse_length(span, "--zoom")),
                                      **target, **({"grid_mm": _mm(etch_lengths.parse_length(grid[0], "--zoom"))} if grid else {})})
                    _print(etch_model.preview(bridge, args.library, args.footprint, etch_daily.load_settings().state_dir, log,
                                              coarse=args.coarse, candidates=candidates, body=args.body, views=args.views, seat=args.seat,
                                              zooms=zooms, grid_mm=_mm(args.grid_nm)))
                else:
                    if args.plan:
                        picks = json.loads(args.plan.read_text(encoding="utf-8"))
                    elif args.receipt and args.preview_id:
                        picks = [{"receipt": args.receipt, "id": args.preview_id}]
                    else:
                        raise etch_daily.InputError("ARGUMENT_REQUIRED", "apply needs --plan, or --receipt and --id")
                    _print(etch_model.apply(bridge, args.library, picks))
                return 0
            if args.command == "upgrade" and args.upgrade_action in ("status", "qualify"):
                from . import etch_compat
                return etch_compat.run_cli(args, bridge, emit=_print)
            if args.command == "upgrade":
                result = etch_upgrade.check(bridge, etch_daily.load_settings().state_dir,
                                            lambda line: print(line, file=sys.stderr), families=args.family or None)
                if args.json or not sys.stdout.isatty():
                    _print(result)
                else:
                    print(etch_upgrade.format_summary(result))
                return 0 if result["status"] == "passed" else 1
            if args.command == "host":
                from .mcp_server import McpServer
                value = McpServer(bridge).run_host_tool("etch_" + args.tool.replace("-", "_"), _options(args.args, args.args_file))
                return _print_capped(value, args.inline)
            if args.command == "run":
                return _run_script(bridge, args)
            if args.command == "call":
                from . import etch_errors, etch_naming
                etch_errors.CALL_NAME.set(args.action)      # error replies name this action in their next call
                args.action, params, notices = etch_naming.resolve(args.action, _options(args.params, args.params_file))
                if args.read_only:      # the same guard as MCP etch_exec_read; the CLI user has full access
                    from . import etch_mcp_catalog
                    try:
                        params = etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", args.action, params), "full",
                                                          read_only_route=True)
                    except etch_mcp_catalog.PolicyRefusal as exc:
                        _print({"error": {"code": exc.code, "message": exc.text.replace("call etch_exec instead",
                                                                                       "run it without --read-only")},
                                "exit_code": 2})
                        return 2
                job = etch_ops.call_job_file_result(bridge, etch_daily.load_settings(), args.action, params,
                                                    inline=args.inline, idempotency_key=args.idempotency_key,
                                                    warnings=notices)
                if args.compact or args.fields:
                    from .mcp_server import _shape_job
                    job = _shape_job(job, {"verbose": False, "fields": list(args.fields or []), "name": args.action})
                if job.get("result_inline") is False:
                    print("etch call: " + job["hint"], file=sys.stderr)
                for warning in job.get("warnings") or []:
                    if isinstance(warning, dict) and warning.get("code") in ("ACTION_DEPRECATED", "PARAM_DEPRECATED"):
                        print(f"etch call: {warning['code']}: {warning['message']}", file=sys.stderr)
                return _print_capped(job, args.inline)
            result = etch_ops.selftest(bridge, etch_daily.load_settings(), lambda line: print(line, file=sys.stderr))
            if args.json or not sys.stdout.isatty():
                _print(result)
            print("selftest " + ("passed" if result["passed"] else "FAILED"), file=sys.stderr)
            return 0 if result["passed"] else 1
        if args.command == "evidence":
            from .dotnet_core import run_provider_cli
            if args.evidence_command == "plan":
                command = ["evidence-plan", "--baseline", str(args.baseline),
                           "--pcblib-state", str(args.pcblib_state),
                           "--schlib-state", str(args.schlib_state),
                           "--control-count", str(args.control_count), "--output", str(args.output)]
                value = run_provider_cli(command)
            elif args.evidence_command == "build":
                value = run_provider_cli(["evidence-build", "--request", str(args.request),
                                          "--output", str(args.output)])
            elif args.evidence_command == "lock":
                value = run_provider_cli(["evidence-lock-build", "--request", str(args.request),
                                          "--repo-root", str(args.repo_root), "--output", str(args.output)])
            elif args.evidence_command == "replay":
                plan = run_provider_cli(["evidence-replay", "--candidate", str(args.candidate_directory)])
                if args.execute:
                    print("WARNING: " + str(plan.get("warning") or "evidence replay --execute runs scripts from the "
                          "candidate's own repository; run it only on candidates you trust."), file=sys.stderr)
                for command in plan.get("commands", []):
                    print(("running: " if args.execute else "would run: ") + str(command.get("display")), file=sys.stderr)
                if args.execute:
                    value = run_provider_cli(["evidence-replay", "--candidate", str(args.candidate_directory),
                                              "--execute", "1"], accepted_exit_codes=(0, 3))
                else:
                    print("not executed: re-run with --execute to run these commands", file=sys.stderr)
                    value = plan
            else:
                command = ["evidence-budget-verify", "--candidate", str(args.candidate_directory),
                           "--maximum-files", str(args.maximum_files), "--maximum-bytes", str(args.maximum_bytes)]
                if args.output:
                    command += ["--output", str(args.output)]
                value = run_provider_cli(command, accepted_exit_codes=(0, 3))
            _print(value)
            return 0 if value.get("status") not in {"failed"} else 3
        if args.command == "status" and args.input is None and (args.output or args.cached_only):
            raise etch_daily.InputError("ARGUMENT_INVALID", "--output and --cached-only need --input (the offline drift report)")
        if args.command == "status" and args.input is None:
            bridge = _bridge(args)
            value = bridge.sync_status()
            value = dict(value, loaded_build=etch_ops.loaded_build_of(bridge))
            _emit(value, _status_lines(value), args)
            return 0
        if args.command == "log":
            value = _bridge(args).access_log(max(1, min(args.limit, 1000)), args.since)
            _emit(value, _access_log_lines(value), args)
            return 0
        if args.command == "profile":
            return _profile_command(args)
        if args.command == "lint":
            from . import drawing_profile
            try:
                drawing_profile.activate(getattr(args, "drawing_profile", None),
                                         start=Path(args.path).parent if not str(args.path).lower().endswith(".schdoc") else None)
            except drawing_profile.ProfileError as error:
                raise etch_daily.InputError("ARGUMENT_INVALID", str(error)) from error
        if args.command == "lint" and not str(args.path).lower().endswith((".schlib", ".schdoc", ".pcblib")):
            from .symbol_lint import lint_library_bundle
            value, lines = lint_library_bundle(json.loads(Path(args.path).read_text(encoding="utf-8")))
            _emit(value, lines, args)
            return 0 if value["status"] == "clean" else 4
        if args.command in ("drift", "status"):
            from .dotnet_core import project_status
            value = project_status(args.input, args.output, cached_only=args.cached_only)
            _print(value)
            return 0 if value["status"] == "clean" else 4
        if etch_lab is not None and args.command in etch_lab.OPS_COMMANDS:
            return etch_lab.run_ops(args, _print)
        if args.command == "release batch compile":
            from .library_release import compile_manifest
            from .library_state import dump, load
            result = compile_manifest(load(args.draft))
            dump(args.output, result)
            _print(result)
            return 0

        if args.command == "pull" and not args.bundle and not etch_daily.is_local_file(args.path):
            # B28: a host-path pull needs a host bundle path; refuse before the bridge is made, naming the fix.
            from pathlib import PureWindowsPath
            host = PureWindowsPath(args.path)
            ux.emit_error({"error": {"code": "BUNDLE_REQUIRED", "message": "etch pull of a host path needs --bundle "
                                     f"<host bundle path>, e.g. --bundle \"{host.parent / '.etch-pull' / host.stem}\""}})
            return 2
        bridge = _bridge(args)
        if args.command == "apply-copper":
            from . import copper_apply
            try:
                value = copper_apply.apply_files(bridge, args.path, args.plan, args.plan_hash, args.desired, state=args.state,
                                                 work_dir=args.work_dir, drc=not args.no_drc,
                                                 drc_mode=args.drc_mode, drc_allowed_new=args.drc_allowed_new,
                                                 partial=args.partial, checkpoint_keep=args.checkpoint_keep)
            except copper_apply.CopperApplyError as exc:
                ux.emit_error({"error": {"code": exc.code, "message": str(exc), "details": exc.details}})
                return 2
            for line in copper_apply.blocked_text(value):  # RECEIPTFIX1: name each blocked net in the text too
                print(line, file=sys.stderr)
            _print(value)
            return 0
        if args.command == "rollback-copper":
            from . import copper_apply, copper_checkpoint
            try:
                value = copper_checkpoint.listing(args.state) if args.list else \
                    copper_checkpoint.rollback(bridge, args.state, checkpoint=args.checkpoint, force=args.force)
            except copper_apply.CopperApplyError as exc:
                ux.emit_error({"error": {"code": exc.code, "message": str(exc), "details": exc.details}})
                return 2
            _print(value)
            return 0
        if args.command == "restore-copper":
            from . import copper_apply
            try:
                value = copper_apply.restore(bridge, args.receipt)
            except copper_apply.CopperApplyError as exc:
                ux.emit_error({"error": {"code": exc.code, "message": str(exc), "details": exc.details}})
                return 2
            _print(value)
            return 0
        if args.command == "apply":
            return _daily_apply(args, bridge)
        if args.command == "render":
            value, code = _render(args, bridge)
            _print(value)
            return code
        if args.command == "job":
            if args.cancel:
                value = bridge.cancel_job(args.id)
            elif args.wait:
                if args.job_timeout is not None:
                    args.wait_seconds = etch_async.wait_seconds(args.job_timeout)
                    bridge = _with(bridge, wait_timeout_s=args.wait_seconds)
                value = bridge.wait_job(args.id)
                _print(value)
                return 0 if value.get("status") == "succeeded" else 1
            else:
                value = bridge.get_job(args.id)
            _print(value)
            return 0
        if args.command == "recovery":
            _print(bridge.recovery())
            return 0
        if args.command == "convergence":
            if args.convergence_command == "plan":
                params = {"request_path": args.request, "plan_path": args.plan}
                if args.receipt: params["receipt_path"] = args.receipt
                value = bridge.call("project.convergence.plan", params)
            else:
                params = {"request_path": args.request, "plan_path": args.plan,
                          "expected_plan_hash": args.expected_plan_hash, "approval_path": args.approval,
                          "attribution_ledger_path": args.attribution_ledger, "receipt_path": args.receipt,
                          "rollback_on_failure": args.rollback_on_failure}
                if args.fault_before_member: params["fault_before_member"] = args.fault_before_member
                value = bridge.call("project.convergence.apply", params)
        elif etch_lab is not None and args.command in etch_lab.BRIDGE_COMMANDS:
            value = etch_lab.run_bridge(args, bridge)
        elif args.command == "cross-probe":
            params = {"project_path": args.project, "pcb_path": args.pcb,
                      "sync_artifact_path": args.sync_artifact, "difference_id": args.difference_id,
                      "artifact_path": args.artifact, "width": args.width, "height": args.height}
            if args.capture_directory:
                params["capture_directory"] = args.capture_directory
            value = bridge.call("design.cross_probe.inspect", params)
        elif args.command == "lint" and str(args.path).lower().endswith(".schdoc"):
            from . import etch_sheet_lint
            inspected = bridge.call("schematic.inspect", {"path": args.path, "include_primitives": True, "page_limit": 5000})
            svg = Path(args.svg).read_text(encoding="utf-8") if args.svg else None
            from . import sch_layout_lint
            symbols = (sch_layout_lint.symbols_from_bundle(json.loads(args.symbols.read_text(encoding="utf-8")))
                       if args.symbols else None)
            sheet_name = ntpath.basename(str(args.path))
            value = {**etch_sheet_lint.lint(inspected.get("primitives") or [], svg, symbols=symbols, sheet_name=sheet_name),
                     "document": args.path, "text_checks": svg is not None}
            _emit(value, etch_sheet_lint.format_findings(value), args)
            return 0 if value["status"] == "clean" else 4
        elif args.command == "lint":
            from .symbol_lint import lint_library_bundle
            local = Path(args.path)
            stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
            observed = local.with_name(local.stem + ".observed.json")
            etch_daily.pull_library(stager, local, observed)
            value, lines = lint_library_bundle(json.loads(observed.read_text(encoding="utf-8")))
            value = {**value, "bundle": str(observed)}
            _emit(value, lines, args)
            return 0 if value["status"] == "clean" else 4
        elif args.command == "pull" and etch_daily.is_local_file(args.path):
            local = Path(args.path)
            stager = etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=args.overwrite_host)
            bundle_local = Path(args.bundle) if args.bundle else local.with_name(local.stem + ".observed.json")
            local_kind = _pull_kind(str(local))
            if args.only and local_kind != "library":
                raise etch_daily.InputError("ARGUMENT_INVALID", "--only writes a library patch file; pull a .PcbLib/.SchLib")
            if args.select and local_kind != "library":
                raise etch_daily.InputError("SELECT_UNSUPPORTED", f"--select is not supported for a local {local.suffix} pull; "
                                            "sparse pulls cover .PcbLib/.SchLib and host .PcbDoc")
            _schematic_scope(args, local_kind)
            if local_kind == "sheet":
                value = etch_daily.pull_sheet(stager, local, bundle_local)
            elif local_kind != "library":
                raise etch_daily.InputError("ARGUMENT_INVALID", f"etch pull of a local {local.suffix} is not supported; "
                                            "pass the host path with --bundle <host bundle path>")
            else:
                value = etch_daily.pull_library(stager, local, bundle_local)
                from . import library_sparse
                value = {**value, **library_sparse.pull_extras(bundle_local, local, args.select, args.only)}
        elif args.command == "pull":
            if not args.bundle:
                raise etch_daily.InputError("BUNDLE_REQUIRED", "etch pull of a host path needs --bundle <host bundle path>")
            options = _options(args.options, args.options_file)
            kind = _pull_kind(args.path)
            if (args.select or args.only) and kind != "pcb":
                raise etch_daily.InputError("SELECT_UNSUPPORTED", f"--select/--only are not supported for a host {kind} pull; "
                                            "sparse pulls cover a local .PcbLib/.SchLib and a host .PcbDoc")
            _schematic_scope(args, kind)
            if args.background and kind != "library":
                raise etch_daily.InputError("ARGUMENT_INVALID", "etch pull --background is the library session-end path only")
            if args.background:
                if not args.no_recycle:
                    options = {**options, "recycle_after": True}
                # A complete SchLib pull publishes the record a sheet book binds to, as the foreground local pull
                # does: <library folder>\published\library-hashes.json keyed by the host library path (the job
                # writes it on the host, so `etch sheets --library-hashes <that host path>` binds to it).
                published = None
                if args.path.lower().endswith(".schlib") and "publication_registry_path" not in options:
                    published = ntpath.join(ntpath.dirname(args.path), "published", "library-hashes.json")
                    options = {**options, "publication_registry_path": published, "publication_library_key": args.path}
                job = bridge.submit("library.refresh", {
                    "path": args.path, "bundle_path": args.bundle, **options,
                })
                job_id = job.get("id")
                value = {
                    **({"library_hashes": published} if published else {}),
                    "status": "accepted",
                    "job_id": job_id,
                    "background": True,
                    "recycle_after": not args.no_recycle,
                    "path": args.path,
                    "bundle_path": args.bundle,
                    "resume_uri": f"{bridge.base_url.rstrip('/')}/v1/jobs/{job_id}",
                    "authority": (
                        "operator-triggered session-end pull; no watcher; "
                        "worker recycle scheduled after dispatcher idle"
                    ),
                }
            elif kind == "sheet":
                value = bridge.call("schematic.refresh", {
                    "path": args.path, "bundle_path": args.bundle, **options,
                })
            elif kind == "project":
                value = bridge.call("schematic.project.refresh", {
                    "path": args.path, "index_path": args.bundle, **options,
                })
                from .library_state import dump
                from .schematic_state import load as load_document
                from .schematic_surfaces import bind_native_captures
                index = load_document(args.bundle)
                bind_native_captures(index, options.get("capture_directory"))
                dump(args.bundle, index)
                value = {**value, "index_hash": index["content_hash"], "capture_directory": index.get("capture_directory")}
            elif kind == "pcb" and args.select and not design_sparse.is_copper_select(args.scope, args.select):
                # Sparse resource pull: the host writes the whole root; the reply and patch name only the selection.
                # Remote mode mirrors the host root into a client folder first (reply key `mirror`).
                value = design_sparse.pull(bridge, args.path, args.bundle, args.select, args.only, options)
            elif kind == "pcb":
                from . import copper_ir
                if args.only:
                    raise etch_daily.InputError("ARGUMENT_INVALID", "--only writes a patch of non-copper resources; "
                                                "a scoped copper pull has no patch file")
                select = copper_ir.pull_select(args.scope, args.select)
                value = bridge.call("design.pcb.pull", {
                    "path": args.path, "output_directory": args.bundle, **options, **({"select": select} if select else {}),
                })
                if select:
                    value = copper_ir.pull_reply(value, select, members=args.members, grid_nm=args.grid_nm,
                                                  full=args.full)
            elif kind == "mba":
                value = bridge.call("design.mba.pull", {
                    "path": args.path, "output_directory": args.bundle, **options,
                })
            elif kind == "outjob":
                value = bridge.call("design.outjob.pull", {
                    "path": args.path, "output_directory": args.bundle, **options,
                })
            elif kind == "draftsman":
                value = bridge.call("design.draftsman.pull", {
                    "path": args.path, "output_directory": args.bundle, **options,
                })
            elif kind == "workspace":
                value = bridge.call("design.workspace.pull", {
                    "path": args.path, "output_directory": args.bundle, **options,
                })
            else:
                value = bridge.refresh_library_state(args.path, args.bundle, **options)
        elif args.command in {"import", "adopt"}:
            value = bridge.import_library_state(
                args.path, args.desired, args.state, args.adoption_report,
                **_options(args.options, args.options_file),
            )
        elif args.command == "release plan":
            options = _plan_id_options(args)
            if args.path.lower().endswith((".pcblib", ".schlib")):
                value = _staged_plan(args, bridge, options)
                _print(value)
                return 0
            if args.path.lower().endswith(".pcbdoc"):
                desired, named = design_sparse.resolve(args.desired, bridge)
                value = bridge.plan_design_pcb(args.path, desired, **design_sparse.plan_options(args.desired, options))
                design_sparse.refuse_violations(value, named)
                if follows := design_sparse.follow_ops(args.desired):
                    value["component_follow_ops"] = follows
            else:
                value = (bridge.plan_design_pcb(args.path, args.desired, **options)
                     if args.path.lower().endswith(".pcbdoc")
                     else bridge.plan_design_outjob(args.path, args.desired, **options)
                     if args.path.lower().endswith(".outjob")
                     else bridge.plan_design_draftsman(args.path, args.desired, **options)
                     if args.path.lower().endswith(".pcbdwf")
                     else bridge.plan_design_workspace(args.path, args.desired, **options)
                     if args.path.lower().endswith(".dsnwrk")
                     else bridge.plan_library_state(args.path, args.desired, **options))
        elif args.command == "release apply" and args.plan_id:
            options = _plan_id_options(args)
            for key, flag in (("approval_path", args.approval), ("attribution_ledger_path", args.attribution_ledger),
                              ("plan_path", args.plan), ("path", args.path), ("desired_bundle_path", args.desired)):
                if flag:
                    options[key] = flag
            value = bridge.apply_plan_id(args.plan_id, **options)
        elif args.command == "release apply":
            _need(args, "path", "desired", "plan", "approval", "attribution_ledger")
            options = _plan_id_options(args)
            options.pop("plan_path", None)
            options["approval_path"] = args.approval
            options["attribution_ledger_path"] = args.attribution_ledger
            if args.path.lower().endswith(".pcbdoc"):
                # A patch re-merges to the same root hash the plan was bound to; the host checks the binding.
                args.desired = design_sparse.resolve(args.desired, bridge)[0]
            value = (bridge.apply_design_pcb(args.path, args.desired, args.plan, **options)
                     if args.path.lower().endswith(".pcbdoc")
                     else bridge.apply_design_outjob(args.path, args.desired, args.plan, **options)
                     if args.path.lower().endswith(".outjob")
                     else bridge.apply_design_draftsman(args.path, args.desired, args.plan, **options)
                     if args.path.lower().endswith(".pcbdwf")
                     else bridge.apply_design_workspace(args.path, args.desired, args.plan, **options)
                     if args.path.lower().endswith(".dsnwrk")
                     else bridge.apply_library_state(args.path, args.desired, args.plan, **options))
        elif args.command == "release review-plan" and args.plan_id:
            value = bridge.review_plan_id(args.plan_id, **({"review_path": args.review} if args.review else {}))
        elif args.command == "release review":
            _need(args, "path", "desired", "plan", "review", "output")
            value = bridge.review_library_state(
                args.path, args.desired, args.plan, args.review, args.output,
                **_options(args.options, args.options_file),
            )
        elif args.command == "release review-plan":
            _need(args, "plan", "review")
            value = bridge.call("plan.review", {"plan_path": args.plan, "review_path": args.review})
        elif args.command == "release approve":
            params = {"plan_path": args.plan, "review_path": args.review,
                      "approval_path": args.approval, "tier": args.tier,
                      "assertion_path": args.assertion}
            if args.directive_ref:
                params["directive_ref"] = args.directive_ref
            value = bridge.call("plan.approve", params)
        elif args.command == "release reject":
            params = {"plan_path": args.plan, "review_path": args.review,
                      "rejection_path": args.rejection, "principal": args.principal,
                      "channel": args.channel, "reason": args.reason}
            if args.directive_ref:
                params["directive_ref"] = args.directive_ref
            value = bridge.call("plan.reject", params)
        elif args.command == "release attribution":
            value = bridge.call("plan.attribution.query", {"receipt_path": args.receipt})
        elif args.command == "evidence check":
            if args.design:
                options = _options(args.options, args.options_file)
                params = {"project_path": args.path, "report_path": args.report, **options}
                if args.drc:
                    params["run_drc"] = True
                value = bridge.call("design.check", params)
            else:
                params = {"path": args.path, "index_path": args.index, "report_path": args.report}
                if args.contract:
                    params["contract_path"] = args.contract
                value = bridge.call("schematic.check", params)
                from .library_state import content_hash, dump
                from .schematic_state import load as load_document
                report = load_document(args.report)
                supplied_hash = report.get("content_hash")
                canonical = dict(report)
                canonical.pop("content_hash", None)
                expected_hash = content_hash(canonical)
                if supplied_hash is None:
                    report["content_hash"] = expected_hash
                    dump(args.report, report)
                elif not sha256_matches(supplied_hash, expected_hash):
                    raise ValueError("native schematic check report hash does not match canonical content")
                value = {**value, "report_hash": report["content_hash"], "report_path": args.report}
        elif args.command == "release batch apply":
            from .library_release import execute
            from .library_state import load
            value = execute(load(args.manifest), bridge.call_job, journal_path=Path(args.journal))
        else:
            raise AssertionError(args.command)
        from . import etch_errors
        _print(etch_errors.with_next(value, args.command))       # pull/plan/review name the usual next call
        return 0
    except _HANDLED as exc:
        return _report_error(exc, args)

#: Failures every verb reports the same way (hint line, exit 124 for a job-wait timeout, 130 on interrupt).
_HANDLED = (JobDetached, JobInterrupted, KeyboardInterrupt, ManagedBridgeError, ValueError, RuntimeError,
            TimeoutError, OSError)


def _report_error(exc: BaseException, args: argparse.Namespace) -> int:
    """Print a failure of any verb (stdout for a detached job, stderr otherwise) and return its exit code."""
    if isinstance(exc, JobDetached):
        detached = exc
        _print({"status": "accepted", "detached": True, "job_id": detached.job_id,
                "action": detached.job.get("action"), "job_status": detached.job.get("status"),
                "resume": f"etch job {detached.job_id} --wait",
                "resume_uri": f"{args.url.rstrip('/')}/v1/jobs/{detached.job_id}"})
        return 0
    if isinstance(exc, JobInterrupted):
        interrupted = exc
        state = (interrupted.cancel or {}).get("status") or "cancel requested"
        detail = f" (cancel failed: {interrupted.cancel_error})" if interrupted.cancel_error else ""
        print(f"etch: interrupted; job {interrupted.job_id}: {state}{detail}", file=sys.stderr)
        if state not in ("canceled", "succeeded", "failed", "interrupted"):
            # The server cancels queued jobs only; a running job finishes on the host.
            print(f"etch: the job keeps running on the host and local files were NOT updated; "
                  f"wait with `etch job {interrupted.job_id} --wait`, then re-run the command "
                  f"(add --overwrite-host if staging refuses the changed host copy)", file=sys.stderr)
        return 130
    if isinstance(exc, KeyboardInterrupt):
        print("etch: interrupted", file=sys.stderr)
        return 130
    payload = exc.payload if isinstance(exc, ManagedBridgeError) else {
        "error": {"code": _error_code(exc), "message": str(exc)}
    }
    if isinstance(exc, JobWaitTimeout) and getattr(args, "wait_seconds", None) is not None:
        # --wait-seconds: the running handle is the answer, not a failure (the job goes on on the host).
        _print(etch_async.running_handle(exc.job_id, exc.job, elapsed_s=exc.waited_s,
                                         next_hint=f"etch job {exc.job_id} --wait"))
        return 0
    if isinstance(exc, JobWaitTimeout):
        payload = {"error": {"code": "JOB_WAIT_TIMEOUT", "message": str(exc), "job_id": exc.job_id,
                             "job_status": exc.job.get("status")}}
    if isinstance(payload, dict) and isinstance(payload.get("error"), dict):
        # OBS1: the HTTP status the bridge actually returned (null: no bridge reply, e.g. a local refusal).
        payload = dict(payload, error=dict(payload["error"], http_status=getattr(exc, "http_status", None)))
    ux.emit_error(payload, hint=_hint(exc, args))
    return 124 if isinstance(exc, JobWaitTimeout) else 2


if __name__ == "__main__":
    raise SystemExit(main())

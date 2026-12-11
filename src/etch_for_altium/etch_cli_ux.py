"""The human side of the `etch` CLI: grouped help, did-you-mean, argument help and examples, error lines,
colour and shell completion.

Nothing here changes machine output: JSON on stdout is never coloured, and errors stay the JSON envelope
whenever stderr is not a terminal (agents, the MCP server and scripts read it) or ``--json`` is given.
"""

from __future__ import annotations

import argparse
import difflib
import json
import os
from pathlib import Path
import re
import sys
from typing import Any, Iterable, TextIO

# --------------------------------------------------------------------------- command groups

#: Visible commands grouped for `etch --help` (display order) with one short line each.
GROUPS: tuple[tuple[str, tuple[tuple[str, str], ...]], ...] = (
    ("Everyday", (
        ("status", "Library sync status on the host"),
        ("pull", "Export a library's or schematic's native state to files"),
        ("apply", "Make a library match its desired state"),
        ("fetch", "Download the host copy of a library over the local one"),
        ("render", "Render a library, sheet, board or project to images"),
        ("check", "Compile and ERC a project (+ DRC); print the findings"),
        ("sync", "Daily round trip: pull, compile, ECO, outputs"),
        ("diff", "Design diff between two git revisions"),
        ("eco", "Schematic-to-PCB differences; --apply updates the PCB"),
        ("outputs", "Run an OutJob on the host and download the files"),
        ("open", "Open a project in Altium and keep it open"),
    )),
    ("Project and board files", (
        ("project", "Pull changed project files; complete a project from board.json"),
        ("board", "Board setup (stackup, rules, classes) as a JSON file"),
        ("mcad", "Enclosure exchange: board STEP out, outline and holes in"),
        ("sheets", "Plan and apply a schematic sheet book; keep hand edits"),
        ("reuse", "Reusable blocks: capture a sheet + layout, place it again"),
        ("drift", "Hash-bound project drift report (no Altium)"),
    )),
    ("Libraries", (
        ("new", "Create an empty SchLib (or a PcbLib from a template)"),
        ("ipc", "Generate footprints with Altium's IPC footprint generator"),
        ("model", "Place 3D models: inspect, preview, apply"),
        ("lint", "Check SchLib/PcbLib parts or a drawn sheet against the drawing rules"),
    )),
    ("Ask the design", (
        ("export", "Write the design as JSON: parts, nets, BOM, board"),
        ("view", "Compact views: netlist, parts, placement, one part or net"),
        ("trace", "Parts and nets a few hops from a net or part"),
        ("islands", "Galvanic islands and the parts that bridge them"),
        ("ask", "Questions over the compiled nets: drivers, open pins, rails, classes"),
        ("summary", "Project overview: sheets, counts, kinds, rails, ERC setup"),
        ("erc-config", "ERC levels and connection matrix of a project"),
        ("spice", "SPICE sub-circuit of selected parts, nets or sheets"),
        ("find", "Find objects with Altium's query language"),
        ("show", "Select and zoom to one object in Altium"),
        ("selection", "What is selected in Altium right now"),
        ("snapshot", "Read a project once; answer later without Altium"),
        ("result", "Page through a result too large to print"),
        ("pcb", "Copper queries: gaps, clearance, pairs, one net, parts"),
        ("copper", "Offline copper: board digest, freemap, DRC-style check"),
    )),
    ("Setup and health", (
        ("setup", "Install or repair the plugin; configure this client"),
        ("doctor", "Check config, network, auth and Altium readiness"),
        ("upgrade", "Confirm etch works with the installed Altium"),
        ("mcp", "Configure the etch MCP server for an agent client"),
        ("skills", "Install the etch agent skills"),
        ("completion", "Print a shell completion script (zsh, bash, PowerShell)"),
        ("clean", "List or remove stale host work folders"),
        ("uninstall", "Remove the plugin and etch's files"),
    )),
    ("Advanced", (
        ("job", "Show, follow or cancel a host job"),
        ("recovery", "Startup recovery: interrupted jobs and their restart rollback"),
        ("actions", "List the plugin's actions"),
        ("search", "Find verbs, actions and host tools by words"),
        ("describe", "Parameters and an example call for one verb, action or tool"),
        ("api", "Typed Python stubs of the action catalogue (preview)"),
        ("call", "Run any plugin action directly"),
        ("run", "Run a read-only Python script of etch calls (code mode)"),
        ("dialog", "Dialog watch status; dismiss a blocking dialog"),
        ("settings", "Read or change reviewed Altium preferences"),
        ("plugin", "Package the plugin zip"),
        ("dev", "Ship plugin source to the host (development)"),
        ("selftest", "Live smoke test against the host"),
    )),
)

VISIBLE_COMMANDS: tuple[str, ...] = tuple(name for _title, rows in GROUPS for name, _text in rows)
SHORT_HELP: dict[str, str] = {name: text for _title, rows in GROUPS for name, text in rows}

#: Hidden commands that `etch --help-all` lists under "Release and evidence"; every other hidden one is lab/internal.
RELEASE_COMMANDS = ("release", "evidence", "convergence", "digest", "query", "review-queue", "plan-copper", "apply-copper", "rollback-copper", "restore-copper")
#: Internal lab verbs (top-level package etch_lab of the private ops repository): never listed, not even by `--help-all`.
PRIVATE_COMMANDS = ("ops", "occ-probe-verify", "model-transform-roundtrip-verify", "placement-group",
                    "swap-optimize-probe", "pin-swap-option-set", "upgrade-gate-fingerprint", "upgrade-gate-status",
                    "upgrade-gate-run", "svg")

#: Real command lines shown at the end of each command's help (portable: same text in zsh, bash and PowerShell).
EXAMPLES: dict[str, tuple[str, ...]] = {
    "status": ("etch status",),
    "drift": ("etch drift --input status-input.json --output drift.json",),
    "pull": ("etch pull libs/work/mylib.PcbLib",),
    "apply": ("etch apply libs/work/mylib.PcbLib libs/desired/mylib.pcblib.json --dry-run",
              "etch apply libs/work/mylib.PcbLib libs/desired/mylib.pcblib.json"),
    "fetch": ("etch fetch libs/work/mylib.PcbLib",),
    "new": ("etch new libs/work/mylib.SchLib", "etch new libs/work/mylib.PcbLib --template C:\\Etch\\templates\\empty.PcbLib"),
    "render": ("etch render libs/work/mylib.PcbLib --only SOD-323",
               "etch render boards/main/Main.PrjPcb --all-sheets"),
    "check": ("etch check boards/main/Main.PrjPcb --drc",
              "etch check 'C:\\Etch\\main\\Main.PrjPcb'"),
    "sync": ("etch sync boards/main/Main.PrjPcb --drc --apply-eco",),
    "diff": ("etch diff boards/main/Main.PrjPcb --from HEAD~3 --to HEAD",
             "etch diff boards/main/Main.PrjPcb --against plan/Main.PrjPcb --review review/"),
    "eco": ("etch eco boards/main/Main.PrjPcb", "etch eco boards/main/Main.PrjPcb --apply"),
    "outputs": ("etch outputs boards/main/Main.PrjPcb --package fab",),
    "open": ("etch open 'C:\\Etch\\main\\Main.PrjPcb'",),
    "project": ("etch project pull boards/main/Main.PrjPcb", "etch project complete boards/main/board.json"),
    "board": ("etch board pull boards/main/Main.PrjPcb", "etch board apply boards/main/Main.PrjPcb --dry-run"),
    "mcad": ("etch mcad export boards/main/Main.PrjPcb",
             "etch mcad import boards/main/Main.PrjPcb from-mcad.json --only holes --dry-run"),
    "sheets": ("etch sheets plan book.json --project boards/main/Main.PrjPcb",
               "etch sheets restore DIGITAL --project boards/main/Main.PrjPcb"),
    "reuse": ("etch reuse capture C:\\Work\\Src\\Src.PcbDoc --book src.book.json --page SENSOR --anchor U2 --out sensor.block.json",
              "etch reuse plan C:\\Work\\Dst\\Dst.PcbDoc --block sensor.block.json --book dst.book.json --placements place.json --out reuse.plan.json"),
    "ipc": ("etch ipc footprints/out/QFN-batch.csv",),
    "model": ("etch model inspect libs/work/mylib.PcbLib SOT-23",
              "etch model preview libs/work/mylib.PcbLib SOT-23 --coarse"),
    "lint": ("etch lint libs/work/mylib.SchLib",
             "etch lint C:\\Work\\Board\\Power.SchDoc --svg etch-render/Power/Power--sch-region-sheet.svg"),
    "export": ("etch export boards/main/Main.PrjPcb --out design.json",),
    "view": ("etch view netlist boards/main/Main.PrjPcb", "etch view part boards/main/Main.PrjPcb U5"),
    "trace": ("etch trace boards/main/Main.PrjPcb --net VBUS --depth 2",),
    "islands": ("etch islands boards/main/Main.PrjPcb",),
    "ask": ("etch ask multi-driver boards/main/Main.PrjPcb", "etch ask pins Main.json --where net=SCL --select pin,name,type,value"),
    "summary": ("etch summary boards/main/Main.PrjPcb",),
    "result": ("etch result ~/.cache/etch/results/mcp/0123abcd4567.json --key components --limit 20",),
    "erc-config": ("etch erc-config boards/main/Main.PrjPcb --all",),
    "spice": ("etch spice boards/main/Main.PrjPcb --nets VREF --out vref.cir",),
    "find": ("etch find 'C:\\Etch\\main\\Main.PcbDoc' \"InNet('GND') and IsPad\"",),
    "show": ("etch show 'C:\\Etch\\main\\Main.PcbDoc' --net GND",),
    "selection": ("etch selection --json",),
    "snapshot": ("etch snapshot boards/main/Main.PrjPcb", "etch snapshot --list"),
    "pcb": ("etch pcb geometry boards/main/Main.PcbDoc",
            "etch pcb gaps boards/main/Main.PcbDoc --net CLK --within 0.5mm"),
    "pcb geometry": ("etch pcb geometry boards/main/Main.PcbDoc",),
    "pcb copper-at": ("etch pcb copper-at copper.json --pad U5.21 --layer L2 --net GND",),
    "copper": ("etch copper digest ctx.json --copper copper.json --nets CC1",
               "etch copper check copper.json --context ctx.json --context vias.json"),
    "copper digest": ("etch copper digest ctx.json --copper copper.json",
                      "etch copper digest ctx.json --region 24mm,17mm,36mm,21mm"),
    "copper check": ("etch copper check copper.json --context ctx.json --context vias.json",
                     "etch copper check copper.json --context ctx.json --pair USB_D_P,USB_D_N --pair-max-uncoupled 12mm"),
    "copper feasibility": ("etch copper feasibility ctx.json --copper board.ir.json --out feas.json",
                           "etch copper feasibility ctx.json --copper board.ir.json --edge USB_D_P:X1.6:U1.21"),
    "copper whatif": ("etch copper whatif ctx.json --move U1:0,0,90 --move Y1:-1.5,0",
                      "etch copper whatif ctx.json --copper board.ir.json --skip-net GND --out whatif.json"),
    "copper fanout": ("etch copper fanout ctx.json vias.json --part U1 --out fanout.json",
                      "etch copper fanout ctx.json --part U2 --side N --pattern alternate --tent auto --width 0.15mm"),
    "copper freemap": ("etch copper freemap ctx.json --copper copper.json --layer 'Top Layer' --region 24mm,18mm,36mm,20mm --width 0.2mm",),
    "pcb stitch": ("etch pcb stitch plan 'C:\\Etch\\main\\Main.PcbDoc' --spec gnd-stitch.json --out plan.json",
                   "etch pcb stitch apply --plan plan.json"),
    "pcb route": ("etch pcb route plan 'C:\\Etch\\main\\Main.PcbDoc' --paths batch.json --out plan.json",
                  "etch pcb route apply --plan plan.json"),
    "pcb under": ("etch pcb under boards/main/Main.PcbDoc --part U5 --layer L2",),
    "pcb gaps": ("etch pcb gaps boards/main/Main.PcbDoc --net CLK --within 0.5mm",),
    "pcb net": ("etch pcb net boards/main/Main.PcbDoc --net VBUS",),
    "pcb clearance": ("etch pcb clearance boards/main/Main.PcbDoc --from @supply --to @ground",),
    "pcb distance": ("etch pcb distance boards/main/Main.PcbDoc --from U5.1 --to C3.2",),
    "pcb pair": ("etch pcb pair boards/main/Main.PcbDoc --nets USB_DP,USB_DN",),
    "pcb reference": ("etch pcb reference boards/main/Main.PcbDoc --net CLK --reference-nets @ground",),
    "setup": ("etch setup --plugin-zip etch-plugin-1.8.10.zip", "etch setup --allow-remote 192.168.1.20"),
    "doctor": ("etch doctor",),
    "upgrade": ("etch upgrade check",),
    "mcp": ("etch mcp install --client claude-code", "etch mcp access read-only"),
    "skills": ("etch skills install --dir ~/.claude/skills",),
    "completion": ("etch completion zsh > \"${fpath[1]}/_etch\"",
                   "etch completion powershell | Out-String | Invoke-Expression"),
    "clean": ("etch clean", "etch clean --older-than 30 --yes"),
    "uninstall": ("etch uninstall --dry-run",),
    "job": ("etch job JOB_ID --wait", "etch job JOB_ID --cancel"),
    "recovery": ("etch recovery",),
    "actions": ("etch actions pcb",),
    "search": ("etch search drc --kind action", "etch search --kind tool --json"),
    "describe": ("etch describe pcb.query", "etch describe check --verbose --json"),
    "api": ("etch api stubs --out ./typings",),
    "run": ("etch run script.py --json", "etch run script.py --max-calls 8"),
    "call": ("etch call design.state.export --params-file params.json",),
    "dialog": ("etch dialog status",),
    "settings": ("etch settings get", "etch settings set PCB/SnapToCenter=true"),
    "plugin": ("etch plugin package",),
    "dev": ("etch dev reload",),
    "selftest": ("etch selftest",),
}

#: Help for arguments that were registered without one: "<command path> <dest>", then plain "<dest>".
ARG_HELP: dict[str, str] = {
    "url": "Plugin listener URL (default from the etch config, ETCH_URL, or http://127.0.0.1:8766)",
    "token_file": "File holding the client token (also ETCH_TOKEN_FILE)",
    "config": "The plugin's server.json, for local mode on the Altium machine (also ETCH_SERVER_CONFIG)",
    "options": "Extra options as a JSON object",
    "options_file": "Extra options from a JSON file",
    "json": "Print the full result as JSON",
    "dry_run": "Show what would change; write nothing",
    "overwrite_host": "Replace a host copy that changed since the last pull",
    "drift output": "Write the drift report here",
    "apply path": "The library (or project) to converge: a local file or an absolute host path",
    "apply desired_positional": "The desired-state bundle (JSON)",
    "apply desired": "The desired-state bundle (same as the second positional)",
    "release apply path": "The library (or design document) the approved plan converges",
    "release apply desired_positional": "The desired-state bundle (JSON)",
    "release apply desired": "The desired-state bundle (same as the second positional)",
    "release apply approval": "The approval record",
    "release apply attribution_ledger": "The attribution ledger to append to",
    "pull path": "Library or schematic: a local file or an absolute host path",
    "fetch path": "The local library to overwrite with the host working copy",
    "new path": "The local .SchLib or .PcbLib to create (it must not exist unless --overwrite)",
    "render path": "Library, sheet, board or project: a local file or an absolute host path",
    "render output_directory": "Where to write the images (default next to the input)",
    "check path": "The project: a local .PrjPcb or an absolute host path",
    "check drc": "Also run the native design rule check",
    "evidence check path": "The SchDoc (with --index) or project (with --design)",
    "evidence check index": "The index file",
    "evidence check contract": "The contract file",
    "view kind": "Which view",
    "view view_format": "Output format (default text)",
    "sheets sheets_mode": "plan, apply, keep or restore",
    "project project_mode": "pull or complete",
    "outputs project": "The project: a local .PrjPcb or an absolute host path",
    "outputs kind": "Download a folder of files or one PDF (default folder)",
    "pcb gaps net": "The net to measure from",
    "pcb net net": "The net to summarise",
    "pcb reference net": "The net whose reference copper is checked",
    "find limit": "Return at most this many objects",
    "show net": "A net to select",
    "show pad": "With --designator: the pad (PCB) or pin (SCH)",
    "show kind": "Object kind of --uid",
    "selection page": "Page number of a large selection",
    "selection page_size": "Objects per page",
    "open no_compile": "Open without compiling",
    "job id": "The job id that etch printed",
    "job wait": "Wait until the job finishes",
    "job cancel": "Cancel the job (a running job finishes on the host)",
    "describe action": "Action name, e.g. pcb.query",
    "call action": "Action name, e.g. design.state.export",
    "call params_file": "Action parameters from a JSON file (portable across shells)",
    "dialog dialog_action": "status, dismiss or clear",
    "dev dev_mode": "reload (worker hot reload) or install (host release + Altium restart)",
    "upgrade upgrade_action": "check: run the canary and confirm this Altium build",
    "model model_action": "inspect, preview or apply",
    "model views": "Views to capture",
    "settings set assignments": "[section/]key=value pairs",
    "uninstall altium": "Altium version prefix or install folder when several are installed",
    "mcp config client": "Agent client to print the entry for",
    "mcp install client": "Agent client to install the entry into",
    "mcp access mode": "full, restricted or read-only (omit to show the current mode)",
}

#: Positional metavars for user help (dest names are kept for the MCP catalogue and code).
METAVARS: dict[str, str] = {
    "apply path": "LIBRARY", "apply desired_positional": "DESIRED", "pull path": "LIBRARY", "fetch path": "LIBRARY", "new path": "LIBRARY",
    "render path": "DOCUMENT", "render output_directory": "OUT_DIR", "check path": "PROJECT", "sync project": "PROJECT",
    "eco project": "PROJECT", "export project": "PROJECT", "islands project": "PROJECT", "trace project": "PROJECT",
    "spice project": "PROJECT", "diff project": "PROJECT", "outputs project": "PROJECT", "open project": "PROJECT",
    "snapshot project": "PROJECT", "find document": "DOCUMENT", "find expression": "QUERY", "show document": "DOCUMENT",
    "pcb copper-at input": "COPPER_JSON", "copper digest context": "CONTEXT_JSON", "copper freemap context": "CONTEXT_JSON", "copper check copper": "COPPER_JSON", "copper fanout context": "CONTEXT_JSON", "copper feasibility context": "CONTEXT_JSON", "copper whatif context": "CONTEXT_JSON", "pcb geometry source": "PCB", "pcb under source": "PCB",
    "pcb gaps source": "PCB", "pcb net source": "PCB", "pcb clearance source": "PCB", "pcb distance source": "PCB",
    "pcb pair source": "PCB", "pcb reference source": "PCB", "pcb stitch pcb": "PCB", "pcb route pcb": "PCB", "release apply path": "LIBRARY",
    "release apply desired_positional": "DESIRED", "evidence check path": "DOCUMENT", "ipc inputs": "CSV", "job id": "JOB_ID", "describe action": "ACTION",
    "call action": "ACTION", "actions filter": "FILTER", "model library": "LIBRARY", "model footprint": "FOOTPRINT",
    "project project": "PROJECT", "sheets items": "ITEM", "settings get keys": "KEY", "settings set assignments": "KEY=VALUE",
    "board pull project": "PROJECT", "board apply project": "PROJECT", "board place project": "PROJECT", "mcad export project": "PROJECT",
    "mcad import project": "PROJECT", "mcad import exchange": "EXCHANGE_JSON",
}

_ROOT_METAVARS = {"instance": "NAME", "token_file": "FILE", "config": "FILE", "timeout": "SECONDS",
                  "wait_timeout": "SECONDS", "snapshot_handle": "HANDLE"}

#: Internal names that help text shows in user terms (they stay in `etch describe` and the docs).
_PLAIN = (("pcb.copper.inspect", "copper-inspect"), (" (pcb.query/sch.query)", ""), (" (design.show)", ""),
          ("Domain 3: compile", "Compile"), (" (Domain 2 M3)", ""))

# --------------------------------------------------------------------------- colour


class Colour:
    """ANSI colour, decided once per stream: TTY only, NO_COLOR / FORCE_COLOR / CLICOLOR_FORCE / TERM=dumb,
    and ``--color auto|always|never`` (wins over the environment)."""

    mode = "auto"
    _cache: dict[int, bool] = {}

    @classmethod
    def configure(cls, mode: str | None) -> None:
        cls.mode = mode or os.environ.get("ETCH_COLOR", "auto") or "auto"
        cls._cache = {}

    @classmethod
    def enabled(cls, stream: TextIO | None = None) -> bool:
        stream = stream or sys.stdout
        key = id(stream)
        if key not in cls._cache:
            cls._cache[key] = _decide(cls.mode, stream)
        return cls._cache[key]


def _decide(mode: str, stream: Any) -> bool:
    if mode == "never":
        return False
    forced = mode == "always"
    if not forced:
        if os.environ.get("NO_COLOR"):
            return False
        forced = os.environ.get("FORCE_COLOR", "") not in ("", "0") or os.environ.get("CLICOLOR_FORCE", "") not in ("", "0")
    if not forced:
        if os.environ.get("TERM") == "dumb":
            return False
        try:
            if not stream.isatty():
                return False
        except (AttributeError, ValueError, OSError):
            return False
    if sys.platform == "win32":
        ok = _enable_windows_vt(stream)
        return ok or (forced and not _is_console(stream))   # legacy console: never raw escape codes
    return True


def _is_console(stream: Any) -> bool:
    try:
        return bool(stream.isatty())
    except (AttributeError, ValueError, OSError):
        return False


def _enable_windows_vt(stream: Any) -> bool:
    """Windows Terminal / conhost (PowerShell 5.1, pwsh): turn on VT processing; False on a legacy console."""
    try:
        import ctypes
        import msvcrt
        handle = msvcrt.get_osfhandle(stream.fileno())
        kernel32 = ctypes.windll.kernel32  # type: ignore[attr-defined]
        mode = ctypes.c_uint32()
        if not kernel32.GetConsoleMode(handle, ctypes.byref(mode)):
            return False
        if mode.value & 0x0004:
            return True
        return bool(kernel32.SetConsoleMode(handle, mode.value | 0x0004))
    except Exception:  # noqa: BLE001 - no console, no ctypes, a pipe: no colour
        return False


_CODES = {"red": "31", "green": "32", "yellow": "33", "bold": "1", "dim": "2", "cyan": "36"}


def paint(text: str, style: str, stream: TextIO | None = None) -> str:
    if not text or not Colour.enabled(stream):
        return text
    codes = ";".join(_CODES[part] for part in style.split("+"))
    return f"\x1b[{codes}m{text}\x1b[0m"


def can_encode(text: str, stream: Any) -> bool:
    """False when the console code page (cp1252, cp437 ...) cannot show ``text``: print an ASCII form instead."""
    encoding = getattr(stream, "encoding", None) or "ascii"
    try:
        text.encode(encoding)
        return True
    except (UnicodeEncodeError, LookupError):
        return False


def symbols(stream: Any) -> dict[str, str]:
    if can_encode("✓✗", stream):
        return {"ok": "✓", "fail": "✗", "warn": "!", "skip": "-"}
    return {"ok": "ok", "fail": "x", "warn": "!", "skip": "-"}


_STATUS_STYLE = {"ok": "green", "pass": "green", "passed": "green", "warn": "yellow", "fail": "red", "failed": "red"}


def doctor_summary(checks: list[dict]) -> str:
    """The last doctor line: "all good" only when no row fails or warns."""
    failed = sum(check.get("status") == "fail" for check in checks)
    warned = sum(check.get("status") == "warn" for check in checks)
    if failed:
        return f"{failed} problem(s)" + (f", {warned} warning(s)" if warned else "")
    return f"no problems, {warned} warning(s)" if warned else "all good"


def doctor_lines(checks: list[dict], stream: TextIO | None = None) -> list[str]:
    """`etch doctor` rows with coloured ✓/✗ marks (only used when colour is on; else the plain table)."""
    stream = stream or sys.stderr
    marks = symbols(stream)
    lines = []
    for check in checks:
        status = str(check.get("status"))
        mark = paint(marks.get(status, status), _STATUS_STYLE.get(status, "dim"), stream)
        lines.append(f"{mark}  {check['check']:<14} {check['detail']}")
        if check.get("hint"):
            lines.append(paint(f"   -> {check['hint']}", "dim", stream))
    failed = sum(check.get("status") == "fail" for check in checks)
    warned = sum(check.get("status") == "warn" for check in checks)
    summary = doctor_summary(checks)
    lines.append("doctor: " + paint(summary, "red" if failed else "yellow" if warned else "green", stream))
    return lines


_COUNT = re.compile(r"\b(\d+) (error|warning|violation)\(s\)")
_VERDICT = re.compile(r"\b(ok|passed|FAILED)\b")


def colour_summary(lines: Iterable[str], stream: TextIO | None = None) -> list[str]:
    """Colour the counts and verdicts of a check/DRC summary (non-zero errors red, warnings yellow)."""
    stream = stream or sys.stderr
    if not Colour.enabled(stream):
        return list(lines)

    def count(match: re.Match) -> str:
        number, kind = int(match.group(1)), match.group(2)
        style = "dim" if number == 0 else ("yellow" if kind == "warning" else "red")
        return paint(match.group(0), style, stream)

    def verdict(match: re.Match) -> str:
        return paint(match.group(0), "red" if match.group(0) == "FAILED" else "green", stream)

    out = []
    for line in lines:
        if line.startswith("  "):
            out.append(line)
            continue
        out.append(_VERDICT.sub(verdict, _COUNT.sub(count, line)))
    return out


# --------------------------------------------------------------------------- errors


class ErrorFormat:
    """Errors print as one human line (+ hint) on a terminal and as the JSON envelope otherwise.

    JSON when: ``--json`` (global or the command's own), ``--verbose``, ``ETCH_ERRORS=json``, or stderr is not a
    terminal (agents, the MCP server, scripts and tests read the envelope). ``ETCH_ERRORS=human`` asks for lines on
    a terminal only: it never overrides ``--json``/``--verbose`` or a non-terminal stderr (pipes and MCP always get
    the envelope).
    """

    force_json = False

    @classmethod
    def configure(cls, args: argparse.Namespace | None) -> None:
        cls.force_json = bool(args is not None and (getattr(args, "json_errors", False) or getattr(args, "json", False)
                                                    or getattr(args, "verbose", False)))

    @classmethod
    def json_mode(cls, stream: Any = None) -> bool:
        forced = os.environ.get("ETCH_ERRORS", "").strip().lower()
        if forced == "json" or cls.force_json:
            return True
        return not _is_console(stream or sys.stderr)    # ETCH_ERRORS=human: a terminal prints lines anyway


_SKIP_FIELDS = {"code", "message", "details", "hint", "retryable", "next"}


def error_lines(payload: Any, hint: str | None = None, *, stream: TextIO | None = None) -> list[str]:
    """``error CODE: message`` + scalar context fields + ``hint:`` (the human rendering of an error envelope)."""
    stream = stream or sys.stderr
    error = payload.get("error") if isinstance(payload, dict) else None
    if not isinstance(error, dict):
        error = {"code": "ERROR", "message": str(payload)}
    code = str(error.get("code") or "ERROR")
    message = str(error.get("message") or "").strip()
    lines = [paint("error", "red+bold", stream) + " " + paint(code, "bold", stream) + (f": {message}" if message else "")]
    for key, value in error.items():
        if key in _SKIP_FIELDS or isinstance(value, (dict, list)) or value is None:
            continue
        lines.append(paint(f"  {key.replace('_', ' ')}: {value}", "dim", stream))
    if error.get("details") not in (None, {}, [], ""):
        lines.append(paint("  (details: run again with --json)", "dim", stream))
    hint = hint or (error.get("hint") if isinstance(error.get("hint"), str) else None)
    if not hint and isinstance(payload, dict) and isinstance(payload.get("hint"), str):
        hint = payload["hint"]            # the shared registry hint (etch_errors.hint), as the MCP reply carries it
    details = error.get("details")
    if not hint and isinstance(details, dict) and isinstance(details.get("hint"), str):
        hint = details["hint"]            # a host error that carries its own hint (e.g. an unknown bundle schema)
    if hint:
        lines.append(paint("hint:", "yellow", stream) + " " + hint)
    if isinstance(error.get("next"), dict) and error["next"].get("cli"):
        lines.append(paint("next:", "yellow", stream) + " " + str(error["next"]["cli"]))
    return lines


def emit_error(payload: Any, *, hint: str | None = None, indent: int | None = 2, stream: TextIO | None = None) -> None:
    """Print one failure: the JSON envelope (+ ``etch: <hint>``) for machines, or the human lines on a terminal."""
    stream = stream or sys.stderr
    from . import etch_errors
    payload = etch_errors.annotate(payload)     # retryable + next from the error registry
    if ErrorFormat.json_mode(stream):
        print(json.dumps(payload, indent=indent, default=str), file=stream)
        if hint:
            print("etch: " + hint, file=stream)
        return
    for line in error_lines(payload, hint, stream=stream):
        print(line, file=stream)


# --------------------------------------------------------------------------- help formatting


class EtchFormatter(argparse.HelpFormatter):
    """Wraps prose; keeps a paragraph whose lines are indented (examples, tables) exactly as written."""

    def _fill_text(self, text: str, width: int, indent: str) -> str:
        paragraphs = text.split("\n\n")
        out = []
        for paragraph in paragraphs:
            if any(line.startswith("  ") for line in paragraph.splitlines()):
                out.append("\n".join(indent + line for line in paragraph.splitlines()))
            else:
                out.append(super()._fill_text(paragraph, width, indent))
        return "\n\n".join(out)


class EtchParser(argparse.ArgumentParser):
    """argparse with a grouped command list (root) and did-you-mean for unknown commands and actions."""

    command_block: str | None = None
    visible_commands: tuple[str, ...] | None = None

    def format_help(self) -> str:
        if not self.command_block:
            return super().format_help()
        formatter = self._get_formatter()
        formatter.add_usage(self.usage, self._actions, self._mutually_exclusive_groups)
        formatter.add_text(self.description)
        head = formatter.format_help()
        formatter = self._get_formatter()
        for group in self._action_groups:
            formatter.start_section(group.title)
            formatter.add_text(group.description)
            formatter.add_arguments(group._group_actions)
            formatter.end_section()
        formatter.add_text(self.epilog)
        return head + "\n" + self.command_block + "\n" + formatter.format_help()

    def _check_value(self, action: argparse.Action, value: Any) -> None:
        choices = action.choices
        if (choices is not None and not action.option_strings and isinstance(value, str) and value not in choices
                and all(isinstance(choice, str) for choice in choices)):
            nested: dict[str, list[str]] = {}
            if isinstance(action, argparse._SubParsersAction):
                visible = list(self.visible_commands or (item.dest for item in action._choices_actions))
                noun = "command" if self.visible_commands else "subcommand"
                if self.visible_commands:
                    nested = group_subcommands(action, [*visible, *RELEASE_COMMANDS])
            else:
                visible, noun = list(choices), "action"
            self.exit(2, unknown_message(self.prog, noun, value, visible, nested))
        super()._check_value(action, value)


#: Bare names of commands that moved into a group and have no close match to their new subcommand name
#: (2026-12-05 regroup). Names with a close match (geometry, approve, under, clearance) need no entry.
RENAMED_COMMANDS = {"near": "pcb gaps"}


def group_subcommands(action: argparse._SubParsersAction, groups: list[str]) -> dict[str, list[str]]:
    """Subcommand name -> the ``group sub`` paths that have it, for the given command groups."""
    found: dict[str, list[str]] = {}
    for group in groups:
        parser = action.choices.get(group)
        for inner in (getattr(parser, "_actions", None) or []):
            if isinstance(inner, argparse._SubParsersAction):
                for name in inner.choices:
                    found.setdefault(name, []).append(f"{group} {name}")
    return found


def _moved_command(value: str, nested: dict[str, list[str]], *, fuzzy: bool) -> str | None:
    """The ``group sub`` path a bare old name moved to: the explicit map or an exact subcommand name that only one
    group has; with ``fuzzy``, a close (0.8) unique subcommand name."""
    if value in RENAMED_COMMANDS:
        return RENAMED_COMMANDS[value]
    names = difflib.get_close_matches(value, list(nested), n=1, cutoff=0.8) if fuzzy else [value]
    return next((nested[name][0] for name in names if len(nested.get(name, ())) == 1), None)


def unknown_message(prog: str, noun: str, value: str, visible: list[str],
                    nested: dict[str, list[str]] | None = None) -> str:
    """Exact moved name first (`etch geometry` -> `etch pcb geometry`), then a close visible command, then a close
    subcommand of a group."""
    nested = nested or {}
    moved = _moved_command(value, nested, fuzzy=False)
    close = [] if moved else difflib.get_close_matches(value, visible, n=1, cutoff=0.6)
    if not moved and not close:
        moved = _moved_command(value, nested, fuzzy=True)
    line = f"{prog}: error: unknown {noun} '{value}'."
    if moved:
        line += f" Did you mean '{prog} {moved}'?"
    elif close:
        line += f" Did you mean '{close[0]}'?"
    elif noun == "action":
        line += " Choose from: " + ", ".join(visible) + "."
    return line + f"\nrun `{prog} --help` for the list\n"


def _first_clause(text: str | None, limit: int = 62) -> str:
    text = (text or "").split("; ")[0].split(" (")[0].strip()
    return text if len(text) <= limit else text[: limit - 3].rsplit(" ", 1)[0] + "..."


def command_block(sub: argparse._SubParsersAction, *, include_hidden: bool, stream: TextIO | None = None) -> str:
    """The grouped `Commands` section of `etch --help` (`--help-all` adds release and lab commands)."""
    stream = stream or sys.stdout
    long_help = {action.dest: action.help for action in sub._choices_actions}
    sections = [(title, list(rows)) for title, rows in GROUPS]
    if include_hidden:
        hidden = [name for name in sub.choices if name not in SHORT_HELP]
        release = [(name, _first_clause(long_help.get(name))) for name in RELEASE_COMMANDS if name in sub.choices]
        lab = [(name, _first_clause(long_help.get(name))) for name in hidden
               if name not in RELEASE_COMMANDS and name not in PRIVATE_COMMANDS]
        sections += [("Release and evidence", release), ("Lab and internal", lab)]
    width = max(len(name) for _title, rows in sections for name, _text in rows) + 2
    lines: list[str] = []
    for title, rows in sections:
        rows = [(name, text) for name, text in rows if name in sub.choices]
        if not rows:
            continue
        lines.append(paint(title + ":", "bold", stream))
        lines += [f"  {name:<{width}}{text}" for name, text in rows]
        lines.append("")
    hint = ("`etch COMMAND --help` shows a command's options and examples."
            + ("" if include_hidden else "\n`etch --help-all` also lists the release, evidence and lab commands."))
    return "\n".join(lines) + paint(hint, "dim", stream) + "\n"


def _walk(parser: argparse.ArgumentParser, path: str):
    yield path, parser
    for action in parser._actions:
        if isinstance(action, argparse._SubParsersAction):
            for name, child in action.choices.items():
                yield from _walk(child, f"{path} {name}".strip())


def polish(parser: argparse.ArgumentParser, sub: argparse._SubParsersAction) -> None:
    """Formatter, descriptions, plain help text, argument help, metavars and examples for every command."""
    long_help = {}
    for action in sub._choices_actions:
        for old, new in _PLAIN:
            action.help = (action.help or "").replace(old, new)
        long_help[action.dest] = action.help
    parser.formatter_class = EtchFormatter
    for path, child in _walk(parser, ""):
        child.formatter_class = EtchFormatter
        if not path:
            continue
        if child.description is None:
            child.description = long_help.get(path) if " " not in path else None
        if path in EXAMPLES:
            examples = "examples:\n" + "\n".join("  " + line for line in EXAMPLES[path])
            child.epilog = f"{child.epilog}\n\n{examples}" if child.epilog else examples
        for action in child._actions:
            if isinstance(action, (argparse._HelpAction, argparse._SubParsersAction)) or action.help is argparse.SUPPRESS:
                if isinstance(action, argparse._SubParsersAction):
                    if action.metavar is None:
                        action.metavar = "SUBCOMMAND"
                    for choice in action._choices_actions:
                        for old, new in _PLAIN:
                            choice.help = (choice.help or "").replace(old, new)
                continue
            if isinstance(action.help, str):
                for old, new in _PLAIN:
                    action.help = action.help.replace(old, new)
            if not action.help:
                action.help = ARG_HELP.get(f"{path} {action.dest}") or ARG_HELP.get(action.dest)
            if not action.option_strings and action.metavar is None and f"{path} {action.dest}" in METAVARS \
                    and action.choices is None:
                action.metavar = METAVARS[f"{path} {action.dest}"]
    parser._optionals.title = "global options"
    for action in parser._actions:
        if not action.help and not isinstance(action, argparse._SubParsersAction):
            action.help = ARG_HELP.get(action.dest)
        if action.option_strings and action.metavar is None and action.dest in _ROOT_METAVARS:
            action.metavar = _ROOT_METAVARS[action.dest]


# --------------------------------------------------------------------------- shell completion

SHELLS = ("zsh", "bash", "powershell")

#: File extensions completed for path arguments (by "<command> <dest>", then plain dest).
_EXTENSIONS: dict[str, tuple[str, ...]] = {
    "path": (".PrjPcb", ".PcbLib", ".SchLib", ".SchDoc", ".PcbDoc", ".json"),
    "project": (".PrjPcb", ".json"), "library": (".PcbLib", ".SchLib"), "document": (".PcbDoc", ".SchDoc"),
    "source": (".PcbDoc", ".json"), "input": (".json",), "desired": (".json",), "desired_positional": (".json",),
    "options_file": (".json",), "params_file": (".json",), "exchange": (".json",), "rules": (".json", ".yaml", ".yml"),
    "design": (".json",), "receipt": (".json",), "plan": (".json",), "drc_result": (".json",), "record": (".json",),
    "pcb": (".PcbDoc",), "outjob": (".OutJob",), "inputs": (".csv",), "plugin_zip": (".zip",),
    "render path": (".PrjPcb", ".PcbLib", ".SchLib", ".SchDoc", ".PcbDoc"), "check path": (".PrjPcb",),
    "apply path": (".PcbLib", ".SchLib"), "pull path": (".PcbLib", ".SchLib", ".SchDoc", ".PrjPcb"),
    "fetch path": (".PcbLib", ".SchLib"), "new path": (".PcbLib", ".SchLib"), "sync project": (".PrjPcb",), "eco project": (".PrjPcb",),
    "outputs project": (".PrjPcb",), "open project": (".PrjPcb",), "diff project": (".PrjPcb",),
    "snapshot project": (".PrjPcb",), "project project": (".PrjPcb", ".json"),
}
_DIR_DESTS = {"out", "output_directory", "dir", "templates", "root", "build_output"}
_ANY_FILE_DESTS = {"output", "report", "index", "contract", "token_file", "config", "stamp", "intent", "params_file"}


def _value_kind(path: str, action: argparse.Action) -> tuple[str, tuple[str, ...]]:
    """("choices"|"files"|"dirs"|"value"|"flag", data) for one argument."""
    if action.nargs == 0:
        return "flag", ()
    if action.choices is not None and all(isinstance(choice, str) for choice in action.choices):
        return "choices", tuple(action.choices)
    key = f"{path.split()[0] if path else ''} {action.dest}".strip()
    if key in _EXTENSIONS:
        return "files", _EXTENSIONS[key]
    if action.dest in _EXTENSIONS:
        return "files", _EXTENSIONS[action.dest]
    if action.dest in _DIR_DESTS:
        return "dirs", ()
    if action.dest in _ANY_FILE_DESTS or action.type is Path:
        return "files", ()
    return "value", ()


def completion_tree(parser: argparse.ArgumentParser, *, visible: tuple[str, ...] = VISIBLE_COMMANDS) -> dict:
    """{path: node} for every visible command path ("" = root): options, positionals, subcommands."""
    tree: dict[str, dict] = {}

    def visit(path: str, node_parser: argparse.ArgumentParser, summary: str) -> None:
        node: dict[str, Any] = {"summary": summary, "options": [], "positionals": [], "subs": []}
        tree[path] = node
        for action in node_parser._actions:
            if isinstance(action, argparse._SubParsersAction):
                helps = {item.dest: item.help for item in action._choices_actions}
                names = sorted(action.choices, key=lambda item: visible.index(item) if item in visible else len(visible)) \
                    if not path else list(action.choices)
                for name in names:
                    child = action.choices[name]
                    if not path and name not in visible:
                        continue
                    if path and name not in helps:
                        continue
                    text = SHORT_HELP.get(name) if not path else _first_clause(helps.get(name))
                    node["subs"].append((name, text or ""))
                    visit(f"{path} {name}".strip(), child, text or "")
                continue
            if action.help is argparse.SUPPRESS:
                continue
            kind, data = _value_kind(path, action)
            entry = {"help": _first_clause(action.help or "", 70), "kind": kind, "data": data, "nargs": action.nargs}
            if action.option_strings:
                node["options"].append({**entry, "flags": [flag for flag in action.option_strings if flag.startswith("--") or flag == "-h"]})
            else:
                node["positionals"].append({**entry, "name": action.dest})
    visit("", parser, "")
    return tree


def _zsh_quote(text: str) -> str:
    return re.sub(r"[\[\]:'\\`$]", "", text)


def _zsh_spec(option: dict) -> list[str]:
    help_text = _zsh_quote(option["help"])
    if option["kind"] == "flag":
        return [f"'{flag}[{help_text}]'" for flag in option["flags"]]
    action = {"choices": "(" + " ".join(option["data"]) + ")", "dirs": "_files -/", "value": " "}.get(option["kind"])
    if option["kind"] == "files":
        action = _zsh_files(option["data"])
    repeat = "*" if option["nargs"] in ("*", "+") else ""
    return [f"'{repeat}{flag}=[{help_text}]:value:{action}'" for flag in option["flags"]]


def _zsh_files(extensions: tuple[str, ...]) -> str:
    if not extensions:
        return "_files"
    return "_files -g \"*.(" + "|".join(ext.lstrip(".") for ext in extensions) + ")(-.)\""


def zsh_script(tree: dict) -> str:
    out = ["#compdef etch", "# etch zsh completion, generated from the etch argument parser (`etch completion zsh`).", ""]
    names = sorted(tree)
    for path in names:
        node = tree[path]
        func = "_etch" + ("__" + re.sub(r"[^A-Za-z0-9]", "_", path.replace(" ", "__")) if path else "")
        specs: list[str] = []
        for option in node["options"]:
            specs += _zsh_spec(option)
        if node["subs"]:
            specs += ["'1: :->sub'", "'*:: :->args'"]
        else:
            for index, positional in enumerate(node["positionals"], 1):
                kind = positional["kind"]
                action = {"choices": "(" + " ".join(positional["data"]) + ")", "dirs": "_files -/", "value": " "}.get(kind) \
                    or _zsh_files(positional["data"])
                label = _zsh_quote(positional["name"])
                if positional["nargs"] in ("*", "+"):
                    specs.append(f"'*:{label}:{action}'")
                elif positional["nargs"] == "?":
                    specs.append(f"'::{label}:{action}'")
                else:
                    specs.append(f"'{index}:{label}:{action}'")
        out.append(f"{func}() {{")
        out.append("  local curcontext=\"$curcontext\" state line ret=1")
        out.append("  typeset -A opt_args")
        out.append("  _arguments -C -s \\")
        out += [f"    {spec} \\" for spec in specs]
        out.append("    && ret=0")
        if node["subs"]:
            entries = " ".join("'" + name + ":" + _zsh_quote(text) + "'" for name, text in node["subs"])
            out.append("  case $state in")
            out.append(f"    sub) local -a subs; subs=({entries}); _describe -t commands 'etch command' subs && ret=0 ;;")
            out.append("    args)")
            out.append("      case $line[1] in")
            for name, _text in node["subs"]:
                child = f"{path} {name}".strip()
                child_func = "_etch__" + re.sub(r"[^A-Za-z0-9]", "_", child.replace(" ", "__"))
                out.append(f"        {name}) {child_func} && ret=0 ;;")
            out.append("      esac ;;")
            out.append("  esac")
        out.append("  return ret")
        out.append("}")
        out.append("")
    out.append('if [ "$funcstack[1]" = "_etch" ]; then _etch "$@"; else compdef _etch etch; fi')
    return "\n".join(out) + "\n"


def bash_script(tree: dict) -> str:
    out = ["# etch bash completion, generated from the etch argument parser (`etch completion bash`).",
           "# Load it with: source <(etch completion bash)", "_etch() {",
           "  local cur prev path word i",
           "  cur=\"${COMP_WORDS[COMP_CWORD]}\"; prev=\"${COMP_WORDS[COMP_CWORD-1]}\"; path=\"\"",
           "  for ((i=1; i<COMP_CWORD; i++)); do",
           "    word=\"${COMP_WORDS[i]}\"; [[ $word == -* ]] && continue",
           "    case \"$path|$word\" in"]
    for path in sorted(tree):
        for name, _text in tree[path]["subs"]:
            child = f"{path} {name}".strip()
            out.append(f"      '{path}|{name}') path='{child}' ;;")
    out += ["    esac", "  done", "  local opts='' subs='' value='' exts=''", "  case \"$path\" in"]
    for path in sorted(tree):
        node = tree[path]
        flags = " ".join(flag for option in node["options"] for flag in option["flags"])
        subs = " ".join(name for name, _text in node["subs"])
        out.append(f"    '{path}') opts='{flags}'; subs='{subs}'")
        cases = []
        for option in node["options"]:
            if option["kind"] in ("choices", "files", "dirs", "value"):
                data = " ".join(option["data"])
                for flag in option["flags"]:
                    cases.append(f"        {flag}) value='{option['kind']}'; exts='{data}' ;;")
        if cases:
            out.append("      case \"$prev\" in")
            out += cases
            out.append("      esac")
        positional = next((item for item in node["positionals"]), None)
        if positional and not node["subs"] and positional["kind"] in ("files", "choices"):
            out.append(f"      [[ -z $value ]] && [[ $cur != -* ]] && {{ value='pos-{positional['kind']}'; "
                       f"exts='{' '.join(positional['data'])}'; }}")
        out.append("      ;;")
    out += ["  esac",
            "  case \"$value\" in",
            "    choices|pos-choices) COMPREPLY=($(compgen -W \"$exts\" -- \"$cur\")); return ;;",
            "    dirs) COMPREPLY=($(compgen -d -- \"$cur\")); return ;;",
            "    value) return ;;",
            "    files|pos-files)",
            "      if [[ -n $exts ]]; then local ext pattern=''; for ext in $exts; do pattern+=\"${pattern:+|}*${ext}\"; done",
            "        COMPREPLY=($(compgen -d -- \"$cur\") $(compgen -f -X \"!@($pattern)\" -- \"$cur\"))",
            "      else COMPREPLY=($(compgen -f -- \"$cur\")); fi; return ;;",
            "  esac",
            "  if [[ $cur == -* ]]; then COMPREPLY=($(compgen -W \"$opts\" -- \"$cur\"))",
            "  elif [[ -n $subs ]]; then COMPREPLY=($(compgen -W \"$subs\" -- \"$cur\"))",
            "  else COMPREPLY=($(compgen -f -- \"$cur\")); fi",
            "}",
            "shopt -s extglob 2>/dev/null",
            "complete -o filenames -F _etch etch"]
    return "\n".join(out) + "\n"


def _ps_quote(text: str) -> str:
    return "'" + text.replace("'", "''") + "'"


def _ps_pairs(pairs: list[tuple[str, str]]) -> str:
    """An array of 2-element arrays; a single pair gets the unary comma so PowerShell does not flatten it."""
    items = [f"@({_ps_quote(first)}, {_ps_quote(second)})" for first, second in pairs]
    return "@(" + ("," if len(items) == 1 else "") + ", ".join(items) + ")"


def _ps_strings(values: Iterable[str]) -> str:
    return "@(" + ", ".join(_ps_quote(item) for item in values) + ")"


def powershell_script(tree: dict) -> str:
    rows = []
    for path in sorted(tree):
        node = tree[path]
        subs = _ps_pairs([(name, text or name) for name, text in node["subs"]])
        opts = _ps_pairs([(flag, option["help"] or flag) for option in node["options"] for flag in option["flags"]])
        values = "@{" + "; ".join(f"{_ps_quote(flag)} = @({_ps_quote(option['kind'])}, {_ps_strings(option['data'])})"
                                  for option in node["options"] if option["kind"] != "flag" for flag in option["flags"]) + "}"
        positional = next(iter(node["positionals"]), None)
        pos = "$null" if positional is None or node["subs"] else (
            f"@({_ps_quote(positional['kind'])}, {_ps_strings(positional['data'])})")
        rows.append(f"    {_ps_quote(path)} = @{{ Subs = {subs}; Opts = {opts}; Values = {values}; Pos = {pos} }}")
    tree_text = "\n".join(rows)
    return f"""# etch PowerShell completion, generated from the etch argument parser (`etch completion powershell`).
# Add to your profile:  etch completion powershell | Out-String | Invoke-Expression
$global:EtchCompletionTree = @{{
{tree_text}
}}

function global:EtchCompleteFiles([string]$word, $extensions) {{
    $base = $word.Trim("'", '"')
    $items = @(Get-ChildItem -Path ($base + '*') -Force -ErrorAction SilentlyContinue)
    foreach ($item in $items) {{
        if (-not $item.PSIsContainer -and $extensions.Count -gt 0 -and
            -not ($extensions | Where-Object {{ $item.Name.EndsWith($_, [System.StringComparison]::OrdinalIgnoreCase) }})) {{ continue }}
        $text = if ($base -match '[\\\\/]') {{ Join-Path (Split-Path $base -Parent) $item.Name }} else {{ $item.Name }}
        if ($item.PSIsContainer) {{ $text += [System.IO.Path]::DirectorySeparatorChar }}
        $quoted = if ($text -match '[\\s''`$&(){{}};,]') {{ "'" + $text.Replace("'", "''") + "'" }} else {{ $text }}
        [System.Management.Automation.CompletionResult]::new($quoted, $item.Name, 'ProviderItem', $text)
    }}
}}

Register-ArgumentCompleter -Native -CommandName etch, etch.exe -ScriptBlock {{
    param($wordToComplete, $commandAst, $cursorPosition)
    $tree = $global:EtchCompletionTree
    # Words before the one being completed (that one ends at the cursor).
    $words = @($commandAst.CommandElements | Select-Object -Skip 1 |
        Where-Object {{ $_.Extent.EndOffset -lt $cursorPosition }} | ForEach-Object {{ $_.Extent.Text }})
    $path = ''
    $prev = $null
    foreach ($w in $words) {{
        $node = $tree[$path]
        if (-not $w.StartsWith('-')) {{
            $hit = $node.Subs | Where-Object {{ $_[0] -eq $w }}
            if ($hit) {{ $path = ($path + ' ' + $w).Trim() }}
        }}
        $prev = $w
    }}
    $node = $tree[$path]
    if ($prev -and $node.Values.ContainsKey($prev)) {{
        $spec = $node.Values[$prev]
        switch ($spec[0]) {{
            'choices' {{ $spec[1] | Where-Object {{ $_ -like "$wordToComplete*" }} | ForEach-Object {{
                [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_) }}; return }}
            'files' {{ EtchCompleteFiles $wordToComplete $spec[1]; return }}
            'dirs' {{ EtchCompleteFiles $wordToComplete @('/'); return }}
            default {{ return }}
        }}
    }}
    if ($wordToComplete.StartsWith('-')) {{
        $node.Opts | Where-Object {{ $_[0] -like "$wordToComplete*" }} | ForEach-Object {{
            [System.Management.Automation.CompletionResult]::new($_[0], $_[0], 'ParameterName', $_[1]) }}
        return
    }}
    if ($node.Subs.Count -gt 0) {{
        $node.Subs | Where-Object {{ $_[0] -like "$wordToComplete*" }} | ForEach-Object {{
            [System.Management.Automation.CompletionResult]::new($_[0], $_[0], 'Command', $_[1]) }}
        return
    }}
    if ($node.Pos -and $node.Pos[0] -eq 'choices') {{
        $node.Pos[1] | Where-Object {{ $_ -like "$wordToComplete*" }} | ForEach-Object {{
            [System.Management.Automation.CompletionResult]::new($_, $_, 'ParameterValue', $_) }}
        return
    }}
    $extensions = if ($node.Pos -and $node.Pos[0] -eq 'files') {{ $node.Pos[1] }} else {{ @() }}
    EtchCompleteFiles $wordToComplete $extensions
}}
"""


def detect_shell(environ: dict[str, str] | None = None, platform: str | None = None) -> str | None:
    """The calling shell for `etch completion` without an argument: PowerShell on Windows, else $SHELL."""
    environ = dict(os.environ if environ is None else environ)
    platform = platform or sys.platform
    if platform == "win32":
        return "powershell" if environ.get("PSModulePath") else None
    if environ.get("PSModulePath") and "pwsh" in environ.get("SHELL", "") + environ.get("_", ""):
        return "powershell"
    shell = os.path.basename(environ.get("SHELL", ""))
    return shell if shell in ("zsh", "bash") else ("powershell" if shell in ("pwsh", "powershell") else None)


def completion_script(parser: argparse.ArgumentParser, shell: str) -> str:
    tree = completion_tree(parser)
    return {"zsh": zsh_script, "bash": bash_script, "powershell": powershell_script}[shell](tree)

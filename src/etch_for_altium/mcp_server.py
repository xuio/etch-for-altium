from __future__ import annotations
from .etch_product import env_get, env_has

"""Dependency-free stdio MCP adapter for the authenticated managed Altium API."""

import argparse
import atexit
import contextvars
import dataclasses
import hashlib
import json
import os
import re
from pathlib import Path
import sys
import threading
import time
from typing import Any, Callable

from . import __version__, etch_actions, etch_board, etch_board_place, etch_circuit, etch_daily, etch_islands, etch_mcad, etch_netquery, etch_ops, etch_snapshot, etch_spatial, etch_views, etch_warnings
from . import etch_async, etch_errors, etch_lengths, etch_mcp_catalog, etch_mcp_cli_schema, etch_naming, etch_paging, etch_platform, etch_schemas
from .managed_bridge import LEGACY_WAIT, JobWaitTimeout, ManagedBridge, ManagedBridgeError

PROTOCOL_VERSION = "2025-11-25"
SERVER_VERSION = __version__


def _schema(properties: dict[str, Any] | None = None, required: list[str] | None = None,
            *, additional: bool = False) -> dict[str, Any]:
    value: dict[str, Any] = {"type": "object", "properties": properties or {},
                             "additionalProperties": additional}
    if required:
        value["required"] = required
    return value


#: Seconds a call waits before it answers with a job handle (etch_exec/etch_exec_read; every tool accepts it).
_WAIT = {"type": "number", "minimum": 0, "maximum": 600}
_SNAPSHOT_READ = (" snapshot (or ETCH_SNAPSHOT in the server environment) reads a stored `etch snapshot` handle "
                  "instead: no host contact at all, snapshot warnings in warnings, exit_code 1 when its export is empty.")
_SNAPSHOT_ARG = {"description": "`etch snapshot` handle (hex prefix); read offline, never the host"}
_LOCAL_PATHS = (" Local paths are staged to their stable host slot; relative paths resolve against the MCP "
                "server's working directory, so prefer absolute paths.")
_STRINGS = {"type": "array", "items": {"type": "string"}}

#: Daily tools first: they mirror the ``etch`` CLI verbs one to one (same shared cores, same
#: etch config in ~/.config/etch). Tools that predate them keep their old argument shape as
#: a second mode, selected exactly as the CLI selects it.
DAILY_TOOLS = [
    {"name": "etch_apply", "description": (
        "DAILY (library + desired), like `etch apply`: converge a PcbLib/SchLib to a desired bundle. A stale desired "
        "content_hash is restamped; over MCP electrical-risk rows always block (exit_code 3, status blocked, risks and "
        "the `etch apply` command for the user in command): ask the user to run it. Without risk rows one "
        "library.converge runs and the converged library is written back "
        "over the local file. Canonical libraries under the configured release_paths are refused unless dry_run: work on "
        "copies in the configured work_paths. Returns status, plan counts, changes, risks, blockers and exit_code (0 ok, 3 blocked). "
        "RELEASE (path + desired_bundle_path + plan_path + approval_path + attribution_ledger_path): apply an exact "
        "approved library or PcbDoc plan transactionally, then re-export and prove convergence. PLAN ID (plan_id from a "
        "plan reply): apply the stored plan; path, bundles, plan file and hash resolve server-side; an out-of-scope "
        "document edit since the plan rebases it (new plan hash) unless strict." + _LOCAL_PATHS),
     "inputSchema": _schema({
         "library": {"description": "Daily: working-copy .PcbLib/.SchLib (local file or host path)"},
         "desired": {"description": "Daily: desired library bundle JSON (local file or host path)"},
         "dry_run": {"description": "Daily: plan and report only, never converge"},
         "require_risk_approval": {"description": "Daily: always on over MCP (risk rows block, exit_code 3)"},
         "assets": {"description": "Daily: local directory holding the desired bundle's model assets"},
         "overwrite_host": {"description": "Daily: replace a host slot copy that changed since this machine last synced it"},
         "options": {"type": "object"},
         "path": {}, "desired_bundle_path": {"type": "string"}, "plan_path": {"type": "string"},
         "approval_path": {"type": "string"}, "attribution_ledger_path": {"type": "string"},
         "plan_id": {"description": "Stored plan id from a plan reply (replaces path, bundle and plan_path)"},
         "strict": {"description": "With plan_id: refuse any document change since the plan (no scope rebase)"}})},
    {"name": "etch_pull", "description": (
        "DAILY (library), like `etch pull <local lib>`: observe a local working-copy library on the host and download the "
        "observed bundle (default <stem>.observed.json beside it) plus model assets into <bundle stem>.assets/, ready to "
        "edit and pass to etch_apply as desired. HOST PATH (path + bundle_path): export exact whole-library or design "
        "native state with a fail-closed loss report; background submits and returns the job id, recycle is scheduled "
        "after idle unless no_recycle. PcbDoc scope=pcb.copper + select=['pcb.copper.net[\"GND\"]']: only those "
        "nets' normalized copper resources (summary; members=true adds members; board-wide dirty_addresses as a "
        "count unless full=true; preview). PcbDoc select=[address|name|glob] of dimensions, keepouts/text/fill/region, "
        "board-setup layers or rules/classes/xsignals: lists just those (bundle_path must be readable here); "
        "only=<file> writes them as a patch; etch_plan/etch_apply desired_bundle_path=<patch> changes only them." + _LOCAL_PATHS),
     "inputSchema": _schema({
         "library": {"description": "Daily: local .PcbLib/.SchLib working copy"},
         "bundle": {"description": "Daily: local bundle path (default <stem>.observed.json beside the library)"},
         "only": {"description": "Daily, with select (resource addresses, names or globs): write those resources as a "
                                 "patch file bound to this pull; etch_apply desired=<it> changes only them"},
         "overwrite_host": {},
         "path": {}, "bundle_path": {}, "options": {"type": "object"},
         "background": {}, "no_recycle": {},
         "scope": {}, "select": {}, "members": {}, "grid_nm": {}, "full": {}})},
    {"name": "etch_fetch", "description": (
        "Like `etch fetch`: download the host slot's working copy of a local library over the local file (after an "
        "interrupted apply). Refuses a local file changed since the last sync unless overwrite_local." + _LOCAL_PATHS),
     "inputSchema": _schema({"library": {}, "overwrite_local": {}}, ["library"])},
    {"name": "etch_sheets", "description": (
        "Like `etch sheets plan|apply`: plan (apply=false) or apply an sch-layout sheet book into a project (a local "
        "project folder is staged). Returns per-page operations and blockers; PLAN_STALE means a sheet was edited by "
        "hand since the last apply (nothing is applied, exit_code 3). Apply pulls changed files back into the local "
        "project folder." + _LOCAL_PATHS),
     "inputSchema": _schema({
         "book": {"type": "string", "description": "sch-layout book plan JSON"},
         "project": {"description": ".PrjPcb (local file or host path)"},
         "target": {"description": "Top sheet name or host path (default Top.SchDoc)"},
         "library": {"description": "Published SchLib the book binds to"},
         "library_hashes": {"description": "Library publication record the book binds to"},
         "template": {"description": "Blank SchDoc for new sheets (default: Altium creates them)"},
         "apply": {"type": "boolean"},
         "mode": {"type": "string", "enum": ["plan", "apply", "keep", "restore"],
                  "description": "keep: accept hand edits on `pages` as the new baseline; restore: put the last applied version back (book/library/template not needed)"},
         "pages": _STRINGS,
         "links": {"description": "apply: <board>.links.json from etch design compile; also writes each placed part's "
                                  "footprint library link (also when the book has no changes)"},
         "footprint_library": {"description": "PcbLibs the links name (matched by file stem; default <name>.PcbLib "
                                              "beside library)"},
         "expected_plan_hash": {"description": "apply: plan_hash of the reviewed plan; a book, library or sheet changed "
                                               "since then refuses PLAN_STALE (without it apply applies the fresh plan)"},
         "expected_links_digest": {"description": "apply with links: links_digest of the reviewed plan; links, book "
                                                  "pages or PcbLibs changed since then refuse LINKS_PLAN_STALE before "
                                                  "any link write (the book step stays applied)"}},
         ["project"])},
    {"name": "etch_project_pull", "description": (
        "Like `etch project pull`: download changed and newly generated project documents from the host slot into the "
        "local project folder (git is the review gate). Local files edited since their last sync are reported as "
        "conflicts and kept unless overwrite_local." + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {}, "overwrite_local": {}}, ["project"])},
    {"name": "etch_project_complete", "description": (
        "Like `etch project complete`: add the PcbDoc (initialized from a trusted template and the board.json outline), "
        "OutJob (when a template exists) and project parameters that a sheet-book-created board project lacks, then "
        "pull the changed files back. Reads altium/<board>/board.json, or an emitted <board>.board.json with prjpcb; "
        "steps already done are skipped." + _LOCAL_PATHS),
     "inputSchema": _schema({"board": {"type": "string", "description": "altium/<board>/board.json or <board>.board.json"},
                             "pcb_template": {}, "outjob_template": {},
                             "prjpcb": {"description": "with an emitted <board>.board.json: the .PrjPcb to complete "
                                                       "(local or host)"},
                             "footprint_library": {"description": "PcbLibs the <board>.links.json beside board names; "
                                                                  "added as project members"}}, ["board"])},
    {"name": "etch_sync", "description": (
        "Like `etch sync`: the daily project round trip for a local .PrjPcb: pull host-side changes (local edits kept), "
        "compile/ERC (drc adds native DRC), schematic -> PCB ECO preview (apply_eco applies it), optional outputs package "
        "(fab|assembly|manufacturing|docs|all; allow_project_changes lets it make/bind OutJobs in the local project, default false). "
        "One summary; exit_code 3 when something needs attention." + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {}, "drc": {}, "apply_eco": {},
                             "outputs": {}, "out": {},
                             "allow_project_changes": {"default": False}}, ["project"])},
    {"name": "etch_doctor", "description": (
        "Like `etch doctor`: config files, network, TLS certificate, worker/reload budget, clock skew, Altium readiness and "
        "dialog latch, token + request signing, host work-root size. checks[] with status ok|warn|fail and a fix hint; "
        "exit_code 1 if any check failed."),
     "inputSchema": _schema({})},
    {"name": "etch_clean", "description": (
        "Like `etch clean`: list host work-root slots untouched for older_than_days (default 14) that are safe to remove; "
        "yes=true removes them. Slots with documents open in Altium, or (unless force) design files that differ from what "
        "this machine last synced, are kept with a reason. backups (like `etch clean --backups`): instead list older "
        ".etch-backups copies beside this host design file or folder, keeping the newest keep (default 1) per document; "
        "yes=true deletes them. Backups a sidecar receipt/journal or a protect file (receipt JSON or copper state, its "
        "checkpoint index too) names are always kept."),
     "inputSchema": _schema({"older_than_days": {"type": "number", "minimum": 0}, "yes": {},
                             "force": {},
                             "backups": {"description": "Host design file or folder (work.backups.run); a user step "
                                                        "(clean) in restricted mode"},
                             "keep": {"description": "With backups: newest backups kept per document (default 1, minimum 1)"},
                             "protect": {"description": "With backups: receipt JSON or copper state files whose backups "
                                                        "must stay"}})},
    {"name": "etch_board", "description": (
        "Like `etch board pull|apply`: a PcbDoc's board setup (stackup materials, design rules, net/component classes, "
        "impedance profiles, drill pairs) as <PcbDoc stem>.board-setup.json beside the PcbDoc. mode=pull writes the file; "
        "mode=apply compares it with the board and writes only changed sections through the typed writers (rules missing "
        "from the file are removed; classes/profiles are only upserted), then pulls the PcbDoc back. dry_run lists the "
        "changes. A host .PrjPcb (C:\\...) is used in place: file defaults to the cwd, nothing is pulled back. "
        "mode=place (like `etch board place`) writes a compiled Board's placement (placement: <board>.placement.json) "
        "and rooms (rooms: <board>.rooms.json) and pours (pours: <board>.pours.json): pull, bind (parts in place, equal rooms "
        "and equal pours drop out), design.pcb.plan, "
        "then design.pcb.apply unless dry_run." + _LOCAL_PATHS),
     "inputSchema": _schema({"mode": {"enum": ["pull", "apply", "place"]}, "project": {"description": "Local or host .PrjPcb"},
                             "pcb": {}, "file": {}, "placement": {}, "rooms": {}, "pours": {}, "dry_run": {},
                             "expected_plan_hash": {"description": "mode=apply: plan_hash of the reviewed dry_run; a PcbDoc or "
                                                                   "setup file changed since then refuses BOARD_PLAN_STALE"}},
                            ["mode", "project"])},
    {"name": "etch_mcad", "description": (
        "Like `etch mcad export|import`: the Altium side of the enclosure loop through a neutral exchange file "
        "(org.etch.mcad-exchange, mm from the board origin; docs/MCAD-EXCHANGE.md). mode=export writes <PcbDoc>.mcad.json "
        "(outline with arcs, board cutouts, drilled holes, component placement/height/bounds, keepouts) and the board STEP "
        "(holes included) to out (default ./etch-outputs/<stem>/MCAD). mode=import applies outline, cutouts, free-pad "
        "mounting holes and keepout regions from exchange; each section present replaces only mcad-owned objects; only "
        "limits sections; dry_run lists changes. mode=import also takes a host .PrjPcb (C:\\...) in place: nothing "
        "is pulled back." + _LOCAL_PATHS),
     "inputSchema": _schema({"mode": {"enum": ["export", "import"]},
                             "project": {"description": "Local .PrjPcb (import: local or host)"},
                             "pcb": {}, "out": {}, "step": {"type": "boolean"},
                             "exchange": {}, "only": {}, "dry_run": {}},
                            ["mode", "project"])},
    {"name": "etch_state", "description": (
        "Like `etch state restore [--status|--discard]`: the pre-apply project state a failed board place kept when its "
        "PcbDoc rolled back but the state restore failed (state.pre-apply.json + state.restore-journal.json beside "
        "the state file). mode=status reads only: journal present, snapshot path + recorded and actual sha256, the "
        "journal's PcbDoc sha256 against the current one, and what a restore would do (would=restore|refuse|nothing, "
        "refusal code). mode=restore writes the snapshot back only when both hashes still match, then removes both "
        "files. mode=discard lists both files (path + sha256) and removes them only with yes=true; the state file is "
        "never touched. Refusals: STATE_RESTORE_NO_JOURNAL, _SNAPSHOT_MISSING, _SNAPSHOT_MISMATCH, _PCBDOC_CHANGED."
        + _LOCAL_PATHS),
     "inputSchema": _schema({"mode": {"enum": ["restore", "status", "discard"]},
                             "project": {"description": "Local or host .PrjPcb (the one `etch board place` ran on)"},
                             "pcb": {}, "snapshot": {}, "yes": {}},
                            ["mode", "project"])},
    {"name": "etch_export", "description": (
        "Like `etch export`: the design as structured JSON (org.etch.design-export): components with comment, footprint, "
        "parameters, fitted and PCB placement/height; nets as designator.pin lists; grouped BOM; board outline, stackup, "
        "rules, classes, diff pairs. One host read, cached by the project's file content. sections limits the reply to "
        "some top-level keys (components, nets, bom, board, classes, project); partial + failed_scopes are always kept "
        "when a design scope could not be read." + _SNAPSHOT_READ + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local file or host path); omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG,
                             "sections": {}, "out": {"description": "Also write the full JSON here"}},
                            [])},
    {"name": "etch_view", "description": (
        "Like `etch view`: one compact view of the design export (netlist, parts, placement, stackup, part/net/near "
        "TARGET) as text, tsv or json. project is a .PrjPcb (one export, cached) or a saved export .json (no host)."
        + _SNAPSHOT_READ + _LOCAL_PATHS),
     "inputSchema": _schema({"kind": {},
                             "project": {"type": "string", "description": ".PrjPcb or saved export .json; omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG, "target": {"type": "string", "description": "part/net/near target"},
                             "within": {}, "sheet": {}, "net": {},
                             "part": {}, "fitted_only": {},
                             "format": {}},
                            ["kind"])},
    {"name": "etch_islands", "description": (
        "Like `etch islands`: galvanic islands over the design export. Groups nets joined by DC paths (resistors below "
        "r_bridge, 0 ohm, beads, inductors, fuses, diodes, non-isolating ICs) and reports what bridges the groups "
        "(capacitors, high-value resistors, transformers, optocouplers, isolators, magnetics) with kind and value, "
        "connector pins per island, and an island -> bridged-to summary. Every part's kind/role/reason is returned; "
        "rules (designator/glob/lib:/comment:/description:/mpn: -> kind or merge|bridge|connector|open) and the part "
        "parameter ETCH_ISOLATION override the classification. A saved export .json needs no host." + _SNAPSHOT_READ
        + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local or host path) or a saved export .json; "
                                                                          "omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG,
                             "r_bridge": {"description": "Resistor bridge threshold, default 1M"},
                             "rules": {"type": "object", "description": "pattern -> kind or role (wins over rules_path)"},
                             "rules_path": {"description": "JSON/YAML rules file"},
                             "main": {"description": "Reference net (default GND)"},
                             "no_cache": {"description": "Re-read the design even when an export is cached"},
                             "sections": {}},
                            [])},
    {"name": "etch_ask", "description": (
        "Like `etch ask`: a declarative read-only question over the compiled design (nets, pins, parts, classes, "
        "diff_pairs, sheets, variants) - filters, field selection and grouping, no code. Presets: "
        + "; ".join(f"{name} = {text}" for name, (_s, _w, _f, text) in etch_netquery.PRESETS.items())
        + ". where: 'FIELD OP VALUE' (all must hold; = != < <= > >= ~glob; a|b any of; list fields match any item and "
        "< > compare their length; param.<name> on parts). A net's `pins` field joins its pins with part kind, value "
        "and electrical type; `drivers` counts Output/IO/OpenCollector/Power pins. variant applies Not Fitted parts and "
        "alternates. group_by returns one row per value (a part inventory). Results stop at limit (default 50) with a "
        "refine hint. Run etch_summary first to learn the sheets, rails, classes and parameter names." + _SNAPSHOT_READ
        + _LOCAL_PATHS),
     "inputSchema": _schema({"source": {"description": "nets|pins|parts|classes|diff_pairs|sheets|variants or a preset"},
                             "project": {"description": ".PrjPcb (local or host path) or a saved export .json; "
                                                                          "omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG, "where": {}, "select": _STRINGS,
                             "group_by": {}, "sort": {"description": "field, -field = descending"},
                             "variant": {}, "limit": {"description": "default 50, 0 = all"},
                             "no_cache": {"description": "Re-read the design even when an export is cached"}},
                            ["source"])},
    {"name": "etch_summary", "description": (
        "Like `etch summary`: one-call orientation - sheet hierarchy, component/net/pin counts, a part-kind histogram "
        "with the reasons, power rails, net/component classes, diff pairs, variants, parameter names, compile state "
        "(stale = Altium reported the project needs a compile) and, for a live project, the ERC configuration counts. "
        "Call it first, then ask (etch_ask; hybrid: etch_exec_read name=ask)." + _SNAPSHOT_READ + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local or host path) or a saved export .json; "
                                                                          "omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG,
                             "erc": {"type": "boolean", "description": "Read the ERC configuration (default: true for a .PrjPcb)"},
                             "no_cache": {"description": "Re-read the design even when an export is cached"}},
                            [])},
    {"name": "etch_erc_config", "description": (
        "Like `etch erc-config`: the project's ERC configuration read natively from the project options (no compile, "
        "nothing written): every violation type with its level (fatal/error/warning/no_report), the disabled ones, and "
        "the connection matrix (pin/port/sheet-entry type pairs) with the cells that report. A saved project-options "
        ".json needs no host." + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local or host path) or saved project-options .json"},
                             "all": {"description": "Every violation row (default: errors and fatals plus counts)"}},
                            ["project"])},
    {"name": "etch_trace", "description": (
        "Like `etch trace`: the parts and nets within `depth` part-hops of start nets/parts over the design export, "
        "stopping at supply/ground-like nets (name-classified; every stop is listed with its reason). through/stop "
        "override the stops, stop_kinds (default ic, connector; ['none'] walks through) includes those parts without walking past them. A saved "
        "export .json needs no host." + _SNAPSHOT_READ + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local or host path) or a saved export .json; "
                                                                          "omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG,
                             "nets": _STRINGS, "parts": _STRINGS,
                             "depth": {"description": "Part hops, default 2"},
                             "through": {}, "stop": {}, "stop_kinds": {},
                             "max_fanout": {"description": "Stop at nets with more pins (0 = no limit)"},
                             "no_cache": {"description": "Re-read the design even when an export is cached"}},
                            [])},
    {"name": "etch_spatial", "description": (
        "Like `etch pcb geometry|under|gaps|net|clearance|distance|pair|reference`: spatial questions over the board's "
        "copper (pcb.copper.inspect; one read-only host fetch, cached by PcbDoc SHA-256 + worker build). source is a .PcbDoc "
        "(host path or local, staged) or a saved pcb.copper.inspect result .json (no host). query picks the question: "
        "geometry (fetch/cache + counts), under (part + one layer [+ margin]), gaps (net + within [+ layers, plan_view, kinds]), "
        "net (net), clearance (source_nets -> target_nets: names/globs/@ground/@supply [+ layers]), distance "
        "(from_pad -> to_pad, DESIGNATOR-PIN), pair (nets [A,B] [+ coupled_within, layers]), reference (net + reference_nets). "
        "Distances in mm. status 'indeterminate' (exit_code 3) lists indeterminate_reasons: the numbers are bounds, not facts. "
        "No snapshot handle for the geometry: snapshots store the design export, not copper geometry; clearance source_nets/"
        "target_nets also take island:<id|name|member net> and class:<net class glob>, read from design (saved export "
        ".json) or snapshot. A long warning already returned for this geometry comes back as a short code (verbose=true: "
        "in full)." + _LOCAL_PATHS),
     "inputSchema": _schema({"query": {"enum": list(etch_spatial.QUERIES)},
                             "source": {"description": ".PcbDoc (host or local) or saved pcb.copper.inspect .json"},
                             "part": _STRINGS, "layers": _STRINGS,
                             "margin": {"description": "under: length with unit around each part box, e.g. \"0.5mm\" (default 0)"},
                             "net": {},
                             "within": {"description": "near: length with unit edge to edge, e.g. \"0.2mm\""},
                             "plan_view": {"description": "near: also copper on other layers, projected"},
                             "kinds": {"type": "array", "items": {"enum": sorted(etch_spatial.NEAR_KINDS)},
                                       "description": "near: only these neighbour kinds"},
                             "source_nets": _STRINGS, "target_nets": _STRINGS,
                             "from_pad": {"description": "distance: DESIGNATOR-PIN"},
                             "to_pad": {"description": "distance: DESIGNATOR-PIN"},
                             "nets": _STRINGS,
                             "coupled_within": {"description": "pair: length with unit, edge gap counted as coupled, e.g. \"0.2mm\""},
                             "reference_nets": _STRINGS,
                             "design": {"description": "clearance: saved export .json for island:/class: selectors"},
                             "r_bridge": {"description": "island: selectors: resistor bridge threshold (default 1M)"},
                             "rules": {"type": "object", "description": "island: selectors: pattern -> kind or role (as etch_islands)"},
                             "rules_path": {"description": "island: selectors: JSON/YAML rules file"},
                             "snapshot": {"type": "string", **_SNAPSHOT_ARG},
                             "verbose": {"type": "boolean", "description": "Every long warning in full"},
                             "no_cache": {"description": "Refetch the geometry even when cached"}},
                            ["query", "source"])},
    {"name": "etch_spice", "description": (
        "Like `etch spice`: a SPICE sub-circuit (.subckt with the cut nets as ports) of parts / nets+depth / sheets. "
        "R/L/C values come only from the BOM value (never invented); DNP or unparseable parts are left out and listed "
        "in review (incomplete=true, exit_code 3 unless allow_incomplete); jumpers are open unless named in close; ICs and multi-pin parts are empty .subckt "
        "stubs with pins p<number>; the plain ground net maps to node 0. dialect: ltspice (default; fastspice alias), "
        "ngspice, spice3, xyce. Deterministic text, returned in `netlist` (read-only: nothing is written)." + _SNAPSHOT_READ
        + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local or host path) or a saved export .json; "
                                                                          "omit with snapshot"},
                             "snapshot": _SNAPSHOT_ARG,
                             "parts": {}, "nets": {}, "sheets": _STRINGS, "ground": {}, "ports": _STRINGS, "close": {},
                             "leak": {"description": "Resistor (ohm, e.g. 1e12) from every node to 0"},
                             "depth": {"description": "Part hops for nets, default 1"},
                             "through": {}, "stop": {}, "stop_kinds": {},
                             "max_fanout": {"description": "Stop at nets with more pins (0 = no limit)"},
                             "name": {"description": "Wrapper .subckt name"},
                             "dialect": {},
                             "allow_incomplete": {},
                             "no_cache": {"description": "Re-read the design even when an export is cached"}},
                            [])},
    {"name": "etch_diff", "description": (
        "Like `etch diff`: semantic design diff of a local .PrjPcb between two git revisions (from default HEAD, to "
        "default the working tree): components added/removed/changed, moved parts, net pin changes, BOM lines, board "
        "sections changed. Git LFS content is resolved; each revision is exported once and cached. A partial export on "
        "either side is refused (EXPORT_PARTIAL) unless allow_partial=true, which adds partial + failed_scopes." + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {}, "from": {}, "to": {},
                             "allow_partial": {"default": False}},
                            ["project"])},
    {"name": "etch_eco", "description": (
        "DAILY, like `etch eco`: compare a project's schematics with its PcbDoc through Altium's native comparator and "
        "return every difference (id, kind, designator, decision) plus blockers. apply=true applies exactly that plan "
        "(PcbDoc must be in the daily work root, i.e. a staged local project) and pulls the changed PCB back; only lists "
        "difference ids or 12-char prefixes to apply, deny_kinds leaves kinds unapplied. exit_code 0, 3 blocked/not applied."
        + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {"description": ".PrjPcb (local file or host path)"},
                             "pcb": {"description": "PcbDoc name when the project has several"},
                             "apply": {}, "only": {}, "deny_kinds": _STRINGS,
                             "to": {"description": "schematic = back-annotate PCB changes"},
                             "limit": {"minimum": 1, "description": "Operations returned (default 60)"},
                             "expected_plan_hash": {"description": "apply: plan_hash of the reviewed plan (same only/deny_kinds/to); "
                                                                   "a schematic or PCB changed since then refuses ECO_PLAN_STALE"}},
                            ["project"])},
    {"name": "etch_check", "description": (
        "DAILY (project), like `etch check`: compile a .PrjPcb (a local project folder is staged) and return ERC "
        "error/warning counts and the first `limit` messages; drc also runs native batch DRC per PcbDoc (pcb lists host "
        "PcbDoc paths, required for a host-path project) with violations by rule. passed + exit_code (0 passed, 3 failed). "
        "REPORT (report_path ...): hash-bound schematic ERC or project/ECO/PCB-DRC design check; verify is host-only."
        + _LOCAL_PATHS),
     "inputSchema": _schema({
         "project": {"description": "Daily: .PrjPcb (local file or host path)"},
         "drc": {}, "pcb": {},
         "limit": {"minimum": 1, "description": "Daily: messages and DRC rows per PcbDoc returned "
                                                                   "(default 40 messages, 20 rows)"},
         "full": {"description": "Daily: every message and DRC row"},
         "path": {}, "index_path": {"type": "string"}, "report_path": {"type": "string"},
         "contract_path": {"type": "string"}, "verify": {"type": "boolean"}, "verify_native": {"type": "boolean"},
         "verify_bundles": {"type": "boolean"}, "design": {"type": "boolean"}, "options": {"type": "object"},
         "previous_report_path": {"type": "string"}})},
    {"name": "etch_render", "description": (
        "DAILY (library), like `etch render`: render a PcbLib/SchLib through Altium's native painters; a local library is "
        "staged and its PNGs downloaded to output_directory (default ./etch-render/<stem>), a host-path library renders "
        "into a host output_directory. only = footprint/symbol names (required for SchLib). Render QA findings are "
        "warnings unless strict (exit_code 3). Returns capture list, local paths and the QA summary. DOCUMENT (document: "
        "SchDoc/PcbDoc/PrjPcb; part/net/region/layers/size/all_sheets/pdf and the highlight focus highlight_part/net_class/"
        "component_class/query/highlight_mode, views as `etch render`): PNGs + manifest.json locally. "
        "RAW (path + output_directory): native batch render with options, full result." + _LOCAL_PATHS),
     "inputSchema": _schema({
         "library": {"type": "string", "description": "Daily: .PcbLib/.SchLib (local file or host path)"},
         "document": {"description": "Daily: .SchDoc/.PcbDoc/.PrjPcb (local or host path) instead of library"},
         "only": {}, "strict": {}, "overwrite_host": {},
         "part": {}, "net": {}, "region": {}, "region_absolute": {},
         "layers": {}, "size": {}, "all_sheets": {}, "pdf": {},
         "force": {}, "margin": {"description": "part/net framing: length with unit around the target, e.g. \"3mm\" (default 3mm)"},
         "drc": {"description": "PcbDoc: run Altium's DRC and show its own violation markers"},
         "violation": {"description": "PcbDoc: frame DRC violation N (1-based, etch check --drc order); implies drc"},
         "projection": {"description": "3D views: Altium's own projection (default orthographic)"},
         "highlight_part": {}, "net_class": {}, "component_class": {},
         "query": {"description": "Highlight what this Altium query matches (SchDoc: schematic query)"},
         "highlight_mode": {"description": "Altium's highlight method for the focus (default dim; SchDoc: filter)"},
         "views": {"description": "PcbLib/PcbDoc: Altium's own cameras (2d, top, bottom, front, back, left, right, isometric); "
                                  "default one 2d capture"},
         "output_directory": {}, "options": {"type": "object"}, "path": {}})},
    {"name": "etch_ipc", "description": (
        "Like `etch ipc`: run Altium's IPC footprint batch generator on CSV/XLSX inputs (local files are staged) and "
        "download the generated PcbLib(s) to out (default ./etch-ipc/<first input stem>). per_footprint = one PcbLib "
        "per footprint; no_3d skips native 3D bodies; probe only opens and closes the batch dialog." + _LOCAL_PATHS),
     "inputSchema": _schema({"inputs": {}, "out": {}, "per_footprint": {},
                             "no_3d": {}, "probe": {}}, ["inputs"])},
    {"name": "etch_outputs", "description": (
        "Like `etch outputs`: package fab|assembly|manufacturing|docs|all runs the standard fabrication (Gerber, NC drill, ODB++, IPC-2581; "
        "copper_check compares copper Gerbers with the board's copper layers, exit_code 3 if any are missing), assembly "
        "(pick and place, STEP, BOM; manufacturing = fab + assembly) and docs (schematic, assembly and fabrication PDFs) media "
        "of a local or host project; a missing Fabrication/Assembly OutJob is made through Altium (outjob.outputs.apply; or "
        "copied from templates / $ETCH_OUTJOB_TEMPLATES for a local project) and "
        "binding it on first use (needs allow_project_changes=true, default false: "
        "it changes the local OutJob/.PrjPcb); or run one OutJob container (outjob, a bare name = the project's own; medium; kind "
        "folder|pdf). Local project folders are staged; files are downloaded to out (default ./etch-outputs/<project stem>)."
        + _LOCAL_PATHS),
     "inputSchema": _schema({"project": {}, "package": {},
                             "outjob": {}, "medium": {},
                             "kind": {}, "out": {},
                             "templates": {"description": "Folder of OutJob templates for package"},
                             "allow_project_changes": {"default": False}}, ["project"])},
    {"name": "etch_selftest", "description": (
        "Like `etch selftest` (~8 s): host health/readiness, dialog latch, action-catalog parity with generated/actions.json, "
        "then a disposable fixture stage/refresh/no-op converge/render. passed, per-step results, exit_code (1 on failure)."),
     "inputSchema": _schema()},
    {"name": "etch_dialog", "description": (
        "Like `etch dialog`: dialog-policy health (status); dismiss a blocking Altium dialog on the host desktop "
        "(its own Cancel/OK/Close/No, never Sign in/Yes/Save) with screenshots, then clear the latch (dismiss); or "
        "clear the hard-stop latch (clear). Daily tools also dismiss blocking dialogs by themselves."),
     "inputSchema": _schema({"action": {"enum": ["status", "dismiss", "clear"]}})},
    {"name": "etch_status", "description": (
        "LIVE (no input_path), like `etch status`: the host's library sync registry (documents, sync state, running job "
        "ids). OFFLINE (input_path), like `etch drift`: compose the shared .NET project-wide drift report from "
        "cached/native-file evidence without touching the Altium object model."),
     "inputSchema": _schema({"input_path": {}, "output_path": {}, "cached_only": {}})},
    {"name": "etch_find", "description": (
        "LIVE, like `etch find`: find objects in a host .PcbDoc/.SchDoc with Altium's own query language (pcb.query: "
        "e.g. \"InNet('GND') and IsPad\"; sch.query: e.g. IsSchComponent). Read-only; returns object records "
        "(kind, designator, pad, net, layer, bounds_mm, locator) usable by etch_show and etch_selection validate."),
     "inputSchema": _schema({"document": {"description": "host path of the .PcbDoc or .SchDoc (a local file is staged into its host slot)"},
                             "expression": {}, "limit": {"minimum": 1, "maximum": 5000}},
                            ["document", "expression"])},
    {"name": "etch_show", "description": (
        "LIVE, like `etch show`: select and frame one object in the operator's Altium editor so they can see it. "
        "Exactly one of net, designator (+pad: PCB pad / SCH pin), pin (U1.5), uid (+kind), violation (a pcb.drc "
        "violations[] row) or record (an object record/locator from etch_find or etch_selection). keep_open opens a "
        "document that is not open and keeps it open. Changes only the view and selection, never the document."),
     "inputSchema": _schema({"document": {"description": "host path of the .PcbDoc or .SchDoc (a local file is staged into its host slot)"},
                             "net": {}, "designator": {}, "pad": {},
                             "pin": {}, "uid": {},
                             "kind": {},
                             "violation": {"type": "object"}, "record": {"type": "object"}, "keep_open": {}},
                            ["document"])},
    {"name": "etch_selection", "description": (
        "LIVE, like `etch selection`: what the operator has selected in Altium's current view (PcbDoc or SchDoc), as "
        "object records with a snapshot_id; schematic components map to their PCB footprints when the project is open "
        "(etch_open). validate=true re-checks a snapshot_id or objects (records/locators) against the open documents "
        "and fails SELECTION_STALE when anything changed; use it before acting on an older selection."),
     "inputSchema": _schema({"snapshot_id": {"type": "string"}, "page": {"minimum": 1},
                             "page_size": {"minimum": 1}, "validate": {"type": "boolean"},
                             "objects": {"type": "array", "items": {"type": "object"}}})},
    {"name": "etch_open", "description": (
        "LIVE, like `etch open`: open a host .PrjPcb as an operator would (shown in Projects, schematic and PCB loaded, "
        "compiled unless compile=false) and keep it open after the job; close=true closes it instead."),
     "inputSchema": _schema({"project": {"description": "host path of the .PrjPcb (a local project is staged into its host slot)"},
                             "compile": {"type": "boolean"}, "close": {}}, ["project"])},
    {"name": "etch_call", "description": "Like `etch call`: submit any promoted native action through the daily host client and wait for its durable terminal receipt; returns the full job (a result file over 16 MiB comes back as result_file.local_path, not inline). An idempotency key is generated when none is given; pass one to make a mutation retry-safe.", "inputSchema": _schema({"action": {}, "params": {"type": "object"}, "idempotency_key": {}}, ["action"])},
    {"name": "etch_describe_warning", "description": (
        "Full text of a long warning that came back as a short code (e.g. SNAP-LIBS-3f2a1c): long warnings are "
        "returned in full once per server session, then abbreviated."),
     "inputSchema": _schema({"code": {}}, ["code"])},
]

#: Param types of the daily tools come from their `etch` verbs' argparse (etch_mcp_cli_schema, single source).
DAILY_TOOLS = [etch_mcp_cli_schema.generated(tool, etch_mcp_catalog._parser(), etch_mcp_catalog.VERBS)
               for tool in DAILY_TOOLS]

TOOLS = [
    *DAILY_TOOLS,
    {"name": "etch_health", "description": "Read the in-process Altium host health without dispatching native work.", "inputSchema": _schema()},
    {"name": "etch_profile", "description": "Read the plugin profiler (`etch profile status|report`, docs/PROFILING.md): on/off, event counts, "
                                            "the top spans by self time, the per-action breakdown and the measured profiler overhead. "
                                            "job limits the report to those job ids. Read-only; starting and stopping is etch_profile_control.",
     "inputSchema": _schema({"top": {"type": "integer", "minimum": 1, "maximum": 500},
                             "job": {"type": "array", "items": {"type": "string"}, "maxItems": 100}})},
    {"name": "etch_profile_control", "description": "Start, stop or clear the plugin profiler (`etch profile start|stop|clear`). Full MCP "
                                                    "access only. Never a design write; scope limits it to jobs of those actions.",
     "inputSchema": _schema({"op": {"type": "string", "enum": ["start", "stop", "clear"]},
                             "scope": {"type": "array", "items": {"type": "string"}, "maxItems": 64},
                             "max_events": {"type": "integer", "minimum": 1000, "maximum": 2000000},
                             "include_details": {"type": "boolean"}}, ["op"])},
    {"name": "etch_convergence_plan", "description": "Run the declared library-to-output member planners serially and emit one hash-bound whole-project composite plan.", "inputSchema": _schema({"request_path": {"type": "string"}, "plan_path": {"type": "string"}, "receipt_path": {"type": "string"}}, ["request_path", "plan_path"])},
    {"name": "etch_convergence_apply", "description": "Apply one exact ELEVATED-or-higher whole-project plan through existing gated member transactions; stop at the first failure.", "inputSchema": _schema({"request_path": {"type": "string"}, "plan_path": {"type": "string"}, "expected_plan_hash": {"type": "string"}, "approval_path": {"type": "string"}, "attribution_ledger_path": {"type": "string"}, "receipt_path": {"type": "string"}, "rollback_on_failure": {"type": "boolean"}}, ["request_path", "plan_path", "expected_plan_hash", "approval_path", "attribution_ledger_path", "receipt_path"])},
    {"name": "etch_actions", "description": "Like `etch actions`: list managed actions by family as [name, flags (r/w + maturity), one-line summary]; filter matches name or description. No Altium; start here, then etch_describe.", "inputSchema": _schema({"filter": {"type": "string"}, "family": {"type": "string"}, "read_only": {"type": "boolean"}})},
    {"name": "etch_describe", "description": "Like `etch describe`: one action's params (type, required, default, allowed values), error codes and an example etch_call, derived from the handler source. No Altium.", "inputSchema": _schema({"action": {"type": "string"}, "sections": {"type": "array", "items": {"enum": ["schema"]}}}, ["action"])},
    {"name": "etch_capabilities", "description": "List promoted native Altium actions and mutation metadata.", "inputSchema": _schema()},
    {"name": "etch_activity", "description": "Read native Altium loading, modal, queue, progress and message state.", "inputSchema": _schema()},
    {"name": "etch_wait_idle", "description": "Wait for stable native Altium readiness without CPU or UI heuristics.", "inputSchema": _schema({"timeout_ms": {"type": "integer", "minimum": 0, "maximum": 60000}, "stable_ms": {"type": "integer", "minimum": 0, "maximum": 5000}})},
    {"name": "etch_recovery", "description": "Read crash-recovery journals and stale document-lock recovery.", "inputSchema": _schema()},
    {"name": "etch_submit", "description": "Submit a promoted native action without waiting.", "inputSchema": _schema({"action": {"type": "string"}, "params": {"type": "object"}, "idempotency_key": {"type": "string"}}, ["action"])},
    {"name": "etch_job", "description": "Read a host job or a call that answered {job_id, status: running}; wait_seconds (default 0) waits for the end: the call's own final reply, else the handle again. While running, progress {label, done, total, rate, eta_s, ...}.", "inputSchema": _schema({"job_id": {"type": "string", "pattern": "^[0-9a-fA-F]{32}$"}, "wait_seconds": _WAIT}, ["job_id"])},
    {"name": "etch_cancel", "description": "Cancel a queued job (also one behind a running handle); running native calls fail closed as not cancellable.", "inputSchema": _schema({"job_id": {"type": "string"}}, ["job_id"])},
    {"name": "etch_replay", "description": "Explicitly replay a terminal immutable job journal with a fresh idempotency key.", "inputSchema": _schema({"job_id": {"type": "string"}, "idempotency_key": {"type": "string"}}, ["job_id", "idempotency_key"])},
    {"name": "etch_artifacts", "description": "List opaque hash-bound artifacts attached to a managed job.", "inputSchema": _schema({"job_id": {"type": "string"}}, ["job_id"])},
    {"name": "etch_download_artifact", "description": "Download and verify one opaque job artifact to the MCP host.", "inputSchema": _schema({"job_id": {"type": "string"}, "artifact_id": {"type": "string"}, "destination": {"type": "string"}}, ["job_id", "artifact_id", "destination"])},
    {"name": "etch_upload_artifact", "description": "Atomically stage a hash-verified host file inside Altium's allowlisted workspace.", "inputSchema": _schema({"source": {"type": "string"}, "native_path": {"type": "string"}, "overwrite": {"type": "boolean"}, "expected_current_sha256": {"type": "string"}}, ["source", "native_path"])},
    {"name": "etch_stage_library_bundle", "description": "Stage a portable canonical library bundle and every binary asset, resolving provider-local paths without changing semantic identity.", "inputSchema": _schema({"bundle": {"type": "string"}, "native_bundle_path": {"type": "string"}, "native_asset_directory": {"type": "string"}, "asset_directory": {"type": "string"}, "overwrite": {"type": "boolean"}}, ["bundle", "native_bundle_path", "native_asset_directory"])},
    {"name": "etch_capture_ui", "description": "Capture the live native Altium window or active dialog for visual review.", "inputSchema": _schema({"destination": {"type": "string"}, "target": {"enum": ["window", "dialog"]}, "width": {"type": "integer"}, "height": {"type": "integer"}}, ["destination"])},
    {"name": "etch_digest", "description": "Bounded host digest of a schematic or design check report. No Altium. A schematic report needs index_path (the pulled sheet index; it cannot be derived from the report); a design check report needs design: true and no index.", "inputSchema": _schema({"index_path": {"type": "string", "description": "Pulled sheet index; required unless design is true"}, "report_path": {"type": "string"}, "contract_path": {"type": "string"}, "output_path": {"type": "string"}, "budget_bytes": {"type": "integer"}, "policy_path": {"type": "string"}, "capture_directory": {"type": "string"}, "design": {"type": "boolean"}}, ["report_path"])},
    {"name": "etch_query", "description": "Host query over a schematic mirror or design check report. No Altium. A schematic mirror needs index_path; a design check report needs design: true and no index.", "inputSchema": _schema({"index_path": {"type": "string", "description": "Pulled sheet index; required unless design is true"}, "report_path": {"type": "string"}, "contract_path": {"type": "string"}, "kind": {"enum": ["net-of", "pins-of", "inter-sheet", "new-since", "finding", "message", "cross-document", "capture"]}, "name": {"type": "string"}, "previous_report_path": {"type": "string"}, "design": {"type": "boolean"}}, ["report_path", "kind"])},
    {"name": "etch_design_review_queue", "description": "Build an interactive hash-bound agent review queue from native diagnostics and capture results.", "inputSchema": _schema({"report_path": {"type": "string"}, "render_result_paths": {"type": "array", "items": {"type": "string"}}, "output_path": {"type": "string"}, "html_path": {"type": "string"}}, ["report_path", "output_path", "html_path"])},
    {"name": "etch_copper_check", "description": "Offline copper check (no Altium), rows named as native DRC kinds: "
     "Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver, UnRoutedNet, DiffPairsRouting, DanglingVia, "
     "ShortCircuit, Width, NetAntennae (with rules), StalePour (advisory: repour). "
     "Lengths need units ('0.15mm'). rules: a pcb.rules.export .RUL file sets limits/scopes (coverage lists native-only "
     "rules); drc_options: a pcb.drc reply; net_classes: class members (JSON) for InNetClass scopes. Pairs an "
     "unresolved higher-priority rule may judge are listed as undecided (never ok). Reply: counts + top rows (capped, truncated marked); out writes every row.",
     "inputSchema": _schema({"copper": {"type": "array", "items": {"type": "string"}}, "context": {"type": "array", "items": {"type": "string"}},
                             "rules": {"type": "string"}, "drc_options": {"type": "string"},
                             "net_classes": {"type": "string"},
                             **{k: {"type": "string"} for k in ("clearance", "hole_gap", "mask_sliver", "mask_expansion",
                                                                "via_mask_expansion", "pair_gap", "pair_max_uncoupled")},
                             **{k: {"type": "array", "items": {"type": "string"}} for k in ("plane_net", "pair", "pair_end", "via_in_pad_ok", "net")},
                             **{k: {"type": "boolean"} for k in ("tented", "pair_total", "pad_pairs")},
                             "top": {"type": "integer"}, "out": {"type": "string"}}, ["copper"])},
    {"name": "etch_copper_fanout", "description": "Fanout sites for one part, or several in one plan (part as a list: one resource per net, earlier parts' sites are "
     "obstacles for later ones), offline, no Altium: dog-bone, alternate "
     "escape (fine pitch, 45 degree legs + arcs) or an exposed-pad via array, emitted as copper IR. A site whose stub or "
     "via the copper check rejects (Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver, ShortCircuit) "
     "is refused with FANOUT_SITE_REFUSED naming pin, rule, measured/required. Lengths need units ('0.15mm'). "
     "tent auto tents a via side only where its mask would make a sliver. out writes the IR bundle. A site outside the "
     "context's obstacle_area_mm is refused (FANOUT_CONTEXT_UNCOVERED). copper takes a stored pull reply as is. "
     "rules: a pcb.rules.export .RUL file; its Width rules judge each stub (net, layer, InRegion) and set the mask "
     "sliver (not with mask_sliver: FANOUT_RULES_CONFLICT).",
     "inputSchema": _schema({"context": {"type": "array", "items": {"type": "string"}}, "part": {"anyOf": [{"type": "string"}, {"type": "array", "items": {"type": "string"}}]},
                             **{k: {"type": "array", "items": {"type": "string"}} for k in ("sides", "nets", "copper")},
                             **{k: {"type": "string"} for k in ("pattern", "tent", "ep_tent", "via_diameter", "via_hole",
                                                                "width", "clearance", "ep_pitch", "arc_radius",
                                                                "mask_expansion", "via_mask_expansion", "mask_sliver",
                                                                "hole_gap", "out", "rules")}}, ["context", "part"])},
    {"name": "etch_copper_preview", "description": "Offline copper render (no Altium) of the files etch_copper_check reads: "
     "preview.svg (data-id = check object labels, data-net) + 1024 px PNG crops (region: 4 lengths with units; "
     "focus_net; focus_violations) in Altium colours, mm grid, pad names, markers numbered as the check rows (check). "
     "diff=[BEFORE, AFTER]: per-layer diff (added/removed/moved/changed; max_move; html page).",
     "inputSchema": _schema({"copper": {"type": "array", "items": {"type": "string"}}, "context": {"type": "array", "items": {"type": "string"}},
                             "out": {"type": "string"}, "check": {"type": "string"}, "region": {"type": "string"},
                             "margin": {"type": "string"}, "focus_violations": {"type": "boolean"}, "png": {"type": "boolean"},
                             "html": {"type": "boolean"}, "max_move": {"type": "string"},
                             **{k: {"type": "array", "items": {"type": "string"}} for k in ("focus_net", "layer", "diff")}}, ["out"])},
    {"name": "etch_plan_copper", "description": "Three-way copper plan (preview, output only; no Altium): desired vs actual "
     "copper bundles vs last applied. Drift ops need resolve ADDRESS=adopt|revert; moved_pads = board wins "
     "on moved parts' pad nets; compact counts unless full.",
     "inputSchema": _schema({"desired": {"type": "string"}, "actual": {"type": "string"}, "prior_state": {"type": "string"},
                             "resolve": {"type": "array", "items": {"type": "string"}}, "full": {"type": "boolean"},
                             "output": {"type": "string"}, "moved_pads": {"type": "string"}}, ["desired", "actual"])},
    {"name": "etch_apply_copper", "description": "Apply an applicable copper plan (etch_plan_copper output file) to a candidate "
     "PcbDoc: plan_hash + fresh scoped re-pull must match (PLAN_STALE), native write, normalized readback = desired else "
     "byte-exact rollback; writes the last-applied state and a receipt. adopt resolutions change only the IR. partial: land "
     "the nets that pass, failing nets come back as failed_nets (board-level failures still roll back).",
     "inputSchema": _schema({"path": {"type": "string"}, "plan": {"type": "string"}, "plan_hash": {"type": "string"},
                             "desired": {"type": "string"}, "state": {"type": "string"}, "work_dir": {"type": "string"},
                             "drc": {"type": "boolean"}, "drc_mode": {"type": "string", "enum": ["report", "gate"]},
                             "drc_allowed_new": {"type": "integer"}, "partial": {"type": "boolean"},
                             "checkpoint_keep": {"type": "integer"}},
                            ["path", "plan", "plan_hash", "desired"])},
    {"name": "etch_rollback_copper", "description": "Roll board copper and the last-applied state back to the last clean "
     "checkpoint (or checkpoint id) kept by etch_apply_copper with a state file: hash-checked native restore + re-pull "
     "verify; a board changed outside etch is refused (COPPER_CHECKPOINT_BOARD_DIRTY) unless force. list: show checkpoints.",
     "inputSchema": _schema({"state": {"type": "string"}, "checkpoint": {"type": "string"}, "force": {"type": "boolean"},
                             "list": {"type": "boolean"}}, ["state"])},
    {"name": "etch_restore_copper", "description": "Undo one etch_apply_copper from its receipt (reply receipt_path): native "
     "restore of the sidecar backup only while the board still has the written bytes (else COPPER_RESTORE_BOARD_CHANGED), "
     "then the last-applied state goes back to its prior content.",
     "inputSchema": _schema({"receipt": {"type": "string"}}, ["receipt"])},
    {"name": "etch_cross_probe", "description": "Resolve one hash-bound native sync difference to exact live schematic and PCB objects; optional captures use the resolved UniqueIDs.", "inputSchema": _schema({"project_path": {"type": "string"}, "pcb_path": {"type": "string"}, "sync_artifact_path": {"type": "string"}, "difference_id": {"type": "string"}, "artifact_path": {"type": "string"}, "capture_directory": {"type": "string"}, "width": {"type": "integer"}, "height": {"type": "integer"}}, ["project_path", "pcb_path", "sync_artifact_path", "difference_id", "artifact_path"])},
    {"name": "etch_process_policy_inspect", "description": "Inspect the centralized interactive-process exclusion policy or run a declared fail-closed policy probe without dispatching Altium.", "inputSchema": _schema({"probe_process": {"type": "string"}, "probe_action": {"type": "string"}, "artifact_path": {"type": "string"}})},
    {"name": "etch_import", "description": "Adopt a complete native library into desired and state bundles with explicit ownership and zero native mutation.", "inputSchema": _schema({"path": {"type": "string"}, "desired_bundle_path": {"type": "string"}, "state_path": {"type": "string"}, "adoption_report_path": {"type": "string"}, "options": {"type": "object"}}, ["path", "desired_bundle_path", "state_path", "adoption_report_path"])},
    {"name": "etch_plan", "description": "Create a hash-bound library or PcbDoc IR-v2 semantic plan; PcbDoc planning is side-effect free.", "inputSchema": _schema({"path": {"type": "string"}, "desired_bundle_path": {"type": "string"}, "options": {"type": "object"}, "strict": {"type": "boolean"}, "scope": {"type": "string", "enum": ["schematic"]}, "observed": {"type": "string"}, "last_applied": {"type": "string"}, "on_drift": {"type": "string", "enum": ["block", "overwrite", "adopt"]}, "out": {"type": "string"}}, ["path", "desired_bundle_path"])},
    {"name": "etch_review", "description": "Stale-check a saved library plan and natively render only affected existing resources.", "inputSchema": _schema({"path": {"type": "string"}, "desired_bundle_path": {"type": "string"}, "plan_path": {"type": "string"}, "review_path": {"type": "string"}, "output_directory": {"type": "string"}, "options": {"type": "object"}}, ["path", "desired_bundle_path", "plan_path", "review_path", "output_directory"])},
    {"name": "etch_review_plan", "description": "Hash-check and summarize any managed plan without Altium UI (plan_path + review_path, or plan_id).", "inputSchema": _schema({"plan_path": {"type": "string"}, "review_path": {"type": "string"}, "plan_id": {"type": "string"}})},
    {"name": "etch_approve", "description": "Issue an exact plan/policy/provider-bound approval from a plugin-pinned channel principal assertion.", "inputSchema": _schema({"plan_path": {"type": "string"}, "review_path": {"type": "string"}, "approval_path": {"type": "string"}, "tier": {"enum": ["low", "elevated", "top"]}, "assertion_path": {"type": "string"}, "directive_ref": {"type": "string"}}, ["plan_path", "review_path", "approval_path", "tier", "assertion_path"])},
    {"name": "etch_reject", "description": "Issue an exact hash-bound rejection sidecar with principal, channel and reason.", "inputSchema": _schema({"plan_path": {"type": "string"}, "review_path": {"type": "string"}, "rejection_path": {"type": "string"}, "principal": {"type": "string"}, "channel": {"type": "string"}, "reason": {"type": "string"}, "directive_ref": {"type": "string"}}, ["plan_path", "review_path", "rejection_path", "principal", "channel", "reason"])},
    {"name": "etch_attribution", "description": "Query complete principal/channel/directive/hash lineage from an apply receipt without Altium state access.", "inputSchema": _schema({"receipt_path": {"type": "string"}}, ["receipt_path"])},
    {"name": "etch_converge", "description": "Autonomously refresh, plan, stage, apply, verify and publish desired library state.", "inputSchema": _schema({"path": {"type": "string"}, "desired_bundle_path": {"type": "string"}, "options": {"type": "object"}}, ["path", "desired_bundle_path"])},
    {"name": "etch_recover", "description": "Inspect or roll back durable whole-library transaction journals.", "inputSchema": _schema({"path": {"type": "string"}, "mode": {"enum": ["inspect", "rollback"]}}, ["path"])},
    {"name": "etch_capture_generator", "description": "Capture a native generator result and exact inputs as a content-addressed baseline bundle.", "inputSchema": _schema({"path": {"type": "string"}, "bundle_path": {"type": "string"}, "inputs": {"type": "object"}, "options": {"type": "object"}}, ["path", "bundle_path", "inputs"])},
    {"name": "etch_release", "description": "Compile SchLib/PcbLib desired bundles into a dependency-ordered, pin-pad-validated release graph.", "inputSchema": _schema({"draft": {"type": "string"}, "output": {"type": "string"}}, ["draft", "output"])},
    {"name": "etch_apply_release", "description": "Run or resume a serial multi-library candidate convergence and all-or-rollback native publication. The first call plans every library and returns phase awaiting_approval; approve each plan into its approval_path (etch_approve), then call again to apply and publish.", "inputSchema": _schema({"manifest": {"type": "string"}, "journal": {"type": "string"}}, ["manifest", "journal"])},
]


# --------------------------------------------------------------------------- hybrid surface (default)
# About 8 direct daily tools plus one catalog (etch_search/etch_describe) and two executors. Every other
# capability (client verbs, native actions, raw host tools) is reached through the catalog; ETCH_MCP_PROFILE=all
# or --all-tools lists the full legacy set instead.

_ADD = {"readOnlyHint": False, "destructiveHint": False}
_DESTRUCTIVE = {"readOnlyHint": False, "destructiveHint": True}
_PATH = {"type": "string"}
_BOOL = {"type": "boolean"}

HYBRID_TOOLS = [
    {"name": "etch_status", "description": "Host library sync registry: documents, sync state, running jobs (`etch status`). "
                                           "Start here; setup problems: etch_exec_read name=doctor. input_path: the "
                                           "offline project drift report instead (`etch drift`, no Altium).",
     "inputSchema": _schema({"input_path": {}, "cached_only": {}})},
    {"name": "etch_pull", "description": "Observe a local PcbLib/SchLib on the host; write <stem>.observed.json + assets "
                                         "beside it, ready to edit as desired for etch_apply (`etch pull`).",
     "inputSchema": _schema({"library": {}, "bundle": {}, "overwrite_host": {}, "select": {}, "only": {}}, ["library"])},
    {"name": "etch_apply", "description": "Converge a local PcbLib/SchLib to a desired bundle and write it back (`etch apply`). "
                                          "dry_run plans only; exit_code 3 = blocked. Release paths are refused.",
     "inputSchema": _schema({"library": {}, "desired": {}, "dry_run": {}, "require_risk_approval": {},
                             "assets": {}, "overwrite_host": {}, "options": {"type": "object"},
                             "release": {"description": "release strictness: no restamp, risks block"},
                             "no_restamp": {}, "full": {"description": "full plan + converge result"}},
                            ["library", "desired"])},
    {"name": "etch_check", "description": "Compile/ERC a .PrjPcb (drc: + native DRC); counts, DRC by rule and the first "
                                          "rows (limit; full = all), exit_code 3 = failed (`etch check`).",
     "inputSchema": _schema({"project": {}, "drc": {}, "pcb": {}, "limit": {},
                             "full": {}}, ["project"])},
    {"name": "etch_render", "description": "Render a library (only = names) or a document (SchDoc/PcbDoc/PrjPcb; "
                                           "part/net/region l,b,r,t with units e.g. 0mm,0mm,20mm,10mm/layers/size WxH px) to local PNGs (`etch render`).",
     "inputSchema": _schema({"library": _PATH, "document": {}, "output_directory": {}, "only": {},
                             "strict": {}, "part": {}, "net": {}, "region": {}, "layers": {},
                             "size": {}, "all_sheets": {}, "pdf": {}})},
    {"name": "etch_find", "description": "Query a host PcbDoc/SchDoc with Altium's query language, e.g. "
                                         "\"InNet('GND') and IsPad\"; object records for etch_show (`etch find`).",
     "inputSchema": _schema({"document": {}, "expression": {}, "limit": {}}, ["document", "expression"])},
    {"name": "etch_show", "description": "Select and frame one object in the operator's editor: net, designator(+pad), "
                                         "pin U1.5, uid or record from etch_find. View only (`etch show`).",
     "inputSchema": _schema({"document": {}, "net": {}, "designator": {}, "pad": {}, "pin": {},
                             "uid": {}, "record": {"type": "object"}, "keep_open": {}}, ["document"])},
    {"name": "etch_plan", "description": "Hash-bound plan of a library or PcbDoc against a desired bundle; no change (`etch release plan`).",
     "inputSchema": _schema({"path": {}, "desired_bundle_path": {}, "options": {"type": "object"},
                             "strict": {"description": "bind to the whole-document hash, not the plan scope"},
                             "scope": {"description": "schematic: offline three-way SchDoc plan"},
                             "observed": {"description": "scope schematic: local observe bundle"},
                             "last_applied": {"description": "scope schematic: last-applied record"},
                             "on_drift": {"description": "scope schematic: block, overwrite or adopt native drift"},
                             "out": {"description": "scope schematic: write the full plan here"}},
                            ["path", "desired_bundle_path"])},
    {"name": "etch_review", "description": "Stale-check a saved library plan and render only affected resources (`etch release review`).",
     "inputSchema": _schema({"path": {}, "desired_bundle_path": {}, "plan_path": {}, "review_path": {},
                             "output_directory": {}}, ["path", "desired_bundle_path", "plan_path", "review_path",
                                                          "output_directory"])},
]

HYBRID_TOOLS = [etch_mcp_cli_schema.generated(tool, etch_mcp_catalog._parser(), etch_mcp_catalog.VERBS)
                for tool in HYBRID_TOOLS]

# Compiled-design orientation is the one direct read beyond the daily verbs (about 0.3k tokens); ask (about 0.6k)
# and erc-config stay in the catalog (etch_exec_read name=ask / erc-config) to keep the default surface small.
HYBRID_TOOLS.insert(1, next(tool for tool in DAILY_TOOLS if tool["name"] == "etch_summary"))
# A call that outlives its wait answers with a job handle; these two follow or cancel it directly.
HYBRID_TOOLS.extend(tool for tool in TOOLS if tool["name"] in ("etch_job", "etch_cancel"))

#: etch_describe sections (`etch describe <name> --schema`): "schema" = the typed JSON Schemas of params and result.
DESCRIBE_SECTIONS = ("schema",)


META_TOOLS = [
    {"name": "etch_search", "description": "Find anything else: client verbs (sync, eco, islands, spatial, model...), "
                                           "native actions and raw host tools. Rows: name, kind, read_only, summary.",
     "inputSchema": _schema({"query": _PATH, "read_only": _BOOL, "kind": {"enum": ["verb", "action", "tool"]},
                             "limit": {"type": "integer", "description": "rows (default 12)"},
                             "include_hidden": _BOOL, "include_legacy": _BOOL})},
    {"name": "etch_describe", "description": "Params (type, required, default, choices) and an example call for one "
                                             "etch_search name or direct tool (names: several); verbose adds errors "
                                             "and notes; sections keeps only those keys (stub: typed Python stub; "
                                             "[\"schema\"]: the typed JSON Schemas of params and result only).",
     "inputSchema": _schema({"name": _PATH, "names": _STRINGS, "sections": _STRINGS, "verbose": _BOOL})},
    {"name": "etch_exec_read", "description": "Run one read-only catalog name with params; mutating names are refused. "
                                              "fields keeps only these result keys; verbose returns the full job.",
     "inputSchema": _schema({"name": _PATH, "params": {"type": "object"}, "fields": _STRINGS, "verbose": _BOOL,
                             "wait_seconds": _WAIT}, ["name"])},
    {"name": "etch_exec", "description": "Run one catalog name that may change documents. idempotency_key (native "
                                         "actions) makes a retry safe; fields/verbose as etch_exec_read.",
     "inputSchema": _schema({"name": _PATH, "params": {"type": "object"}, "idempotency_key": _PATH, "fields": _STRINGS,
                             "verbose": _BOOL, "wait_seconds": _WAIT}, ["name"])},
]

def _watch_writes(bridge: Any, hook: Callable[[str, dict[str, Any]], Any]) -> None:
    """Set ManagedBridge.before_submit (test doubles without the field are left alone). ManagedBridge is a frozen
    dataclass and the hook field is compare=False (not in eq/hash), so it is set like a frozen __post_init__ would."""
    try:
        watched = hasattr(bridge, "before_submit")
    except Exception:  # a double that refuses every attribute (no host client at all) gets no hook either
        return
    if watched:
        object.__setattr__(bridge._bridge if isinstance(bridge, _LiveGuard) else bridge, "before_submit", hook)


def _code_family_map() -> str:
    """The etch_api family list of the etch_code description, generated from the catalogue (names + action counts)."""
    from .etch_code import surface
    families = surface()[0]
    return "Families: " + ", ".join(f"{name} {len(fns)}" for name, fns in sorted(families.items())) + "."


#: Code mode (default profile hybrid+code; ETCH_MCP_PROFILE=hybrid or --profile hybrid lists the plain hybrid set):
#: one read-only sandboxed script per call, listed IN ADDITION to every hybrid tool.
CODE_TOOLS = [
    {"name": "etch_code", "description": "Run a short read-only Python script in a sandbox (Pyodide on Deno; no network, "
                                         "files or processes). Use it for >=3 etch calls, for filtering or aggregating "
                                         "large replies and for loops; use a normal tool for a single lookup or change. "
                                         "etch_api is pre-bound (no import needed): "
                                         "etch_api.<family>.<function>(**params) runs one read-only catalogue action "
                                         "(names as etch_describe sections=[\"stub\"]) and returns its compact reply in "
                                         "full (never a result_file); etch_api.gather(f.defer(**p), ...) runs "
                                         "independent reads concurrently (plans one at a time, not in gather); set `result` to answer. Writes are refused "
                                         "(CODE_WRITE_REFUSED). Find actions INSIDE the script, no extra tool call: "
                                         "etch_api.search('words', family=None, detail='desc') and "
                                         "etch_api.help(name) (signature, return format; local, not counted); every "
                                         "function also has __signature__/__doc__. " + _code_family_map() + " "
                                         "For one lookup use etch_find, etch_show, etch_summary or etch_exec_read. "
                                         "Keep output small: filter in code, print etch_api.summarize(obj), fields=[...] on big reads. "
                                         "REPL: variables, defs and imports are kept for the next run of the same `session` "
                                         "(default \"default\"); cleared on any etch write, a workspace change, 30 min idle; "
                                         "reply.session.cleared says why; etch_api.session.reset()/info(); fingerprint \"off\" skips the workspace read. "
                                         "Saved snippets: etch_api.skills.save(name, code, doc)/run/load/list/delete (search() family \"skills\"). "
                                         "Caps: max_calls (default 64, max 200), 120 s, 64 KB output; reply: ok, result, stdout, "
                                         "error, calls, trace, session.",
     "inputSchema": _schema({"script": _PATH, "max_calls": {"type": "integer", "minimum": 1, "maximum": 200,
                                                           "description": "etch calls allowed (default 64)"},
                             "session": {"type": "string", "maxLength": 64,
                                         "description": "REPL session name (default \"default\"): variables, defs "
                                                        "and imports are kept for the next run of the same session"},
                             "fingerprint": {"type": "string", "enum": ["workspace", "off"],
                                             "description": "session reset on a workspace change: \"workspace\" "
                                                            "(default) reads workspace.inspect before the run; "
                                                            "\"off\" never reads it (writes and idle still clear)"}},
                            ["script"])},
]

#: Legacy tools that only add to files (no overwrite of design content); every other non-read-only tool
#: is annotated destructive.
_ADDITIVE = {"etch_pull", "etch_render", "etch_show", "etch_open", "etch_ipc", "etch_selftest", "etch_capture_ui",
             "etch_download_artifact", "etch_project_complete"}


def _annotated(tool: dict[str, Any]) -> dict[str, Any]:
    """readOnlyHint from the capability declaration: effect read and no param that can write (an output-path,
    write-flag or options param), so the hint holds for every argument (F9)."""
    decl = etch_mcp_catalog.caps.TOOLS[tool["name"]]
    if decl["effect"] == "read" and not any(etch_mcp_catalog._role(spec) in (*etch_mcp_catalog._WRITE_ROLES, "options",
                                                                              "restricted-flag")
                                            for spec in decl["params"].values()):
        return {**tool, "annotations": {"readOnlyHint": True}}
    return {**tool, "annotations": _ADD if tool["name"] in _ADDITIVE else _DESTRUCTIVE}


def _all_tools() -> list[dict[str, Any]]:
    meta = {tool["name"]: tool for tool in META_TOOLS}
    listed = [_annotated(meta.get(tool["name"], tool)) for tool in TOOLS]
    return listed + [_annotated(tool) for tool in META_TOOLS if tool["name"] not in {row["name"] for row in listed}]


#: Every profile's hints come from the declarations (_annotated), never from hand-written literals (quality 5).
PROFILES = {"hybrid": [_annotated(tool) for tool in HYBRID_TOOLS + META_TOOLS], "all": _all_tools()}
PROFILES["hybrid+code"] = PROFILES["hybrid"] + [_annotated(tool) for tool in CODE_TOOLS]
INSTRUCTIONS = (
    "etch drives Altium on a host. The direct tools cover daily work (etch_status first; etch_summary first for a project's "
    "design questions, then etch_exec_read name=ask; pull/apply libraries, check, render, find/show, plan/review) and return compact JSON with exit_code. For everything else use etch_search, "
    "then etch_describe, then etch_exec_read (read-only, writes no file) or etch_exec (writes files or changes "
    "documents; keep idempotency keys). Search rows: sig = name(required params); a row with members is a "
    "pull/plan/apply set (call <name>.<member>, verbs '<name> <member>'); rows not callable here and legacy aliases are hidden "
    "(include_hidden, include_legacy); 'user step:' rows are run by the user. etch_describe takes names=[...] and sections=[...]; "
    "native action params are read from the handler source (hints, not a schema; unknown fields fail with "
    "UNKNOWN_FIELD). A USER_STEP refusal (restricted access) means the user runs that step: "
    "ask them to run the etch command the refusal names. A READ_ONLY refusal means the user set read-only access: "
    "read, check and render only (renders go to etch's artifact folder). Design files change only through the daily "
    "verbs. Local "
    "paths must stay inside the project folder or the allowed roots. A call still running after wait_seconds (default 25, "
    "0 = at once, every tool accepts it) answers {job_id, status: running, eta_s}; follow it with etch_job job_id "
    "wait_seconds=N (the final reply is the call's own) or stop a queued one with etch_cancel.")

def _etch_status(arguments: dict[str, Any]) -> dict[str, Any]:
    from .dotnet_core import project_status
    return project_status(arguments["input_path"], arguments.get("output_path"), cached_only=arguments.get("cached_only", False))

def _etch_check(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    if arguments.get("design"):
        from .design_surfaces import load as load_design, query as design_query, verify_report as verify_design
        if arguments.get("verify"):
            report = load_design(arguments["report_path"])
            value = verify_design(report, verify_native=bool(arguments.get("verify_native")), verify_bundles=bool(arguments.get("verify_bundles")))
            if arguments.get("previous_report_path"):
                value["new_since"] = design_query("new-since", report, previous=load_design(arguments["previous_report_path"]))["rows"]
            return value
        if not arguments.get("path"):
            raise etch_daily.InputError("ARGUMENT_REQUIRED", "design-check etch_check requires path")
        params = {"project_path": arguments["path"], "report_path": arguments["report_path"], **dict(arguments.get("options") or {})}
        if arguments.get("drc"):
            params["run_drc"] = True
        return bridge.call("design.check", params)
    from .schematic_state import DRC_NOT_IN_DOMAIN, load, new_since, verify_report
    if arguments.get("drc"):
        raise ValueError(DRC_NOT_IN_DOMAIN)
    if arguments.get("verify"):
        report = load(arguments["report_path"])
        index = load(arguments["index_path"])
        contract = load(arguments["contract_path"]) if arguments.get("contract_path") else None
        value = verify_report(report, index, contract)
        if arguments.get("previous_report_path"):
            value["new_since"] = new_since(report, load(arguments["previous_report_path"]))
            value["new_since_count"] = len(value["new_since"])
        return value
    if not arguments.get("path") or not arguments.get("index_path"):
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch_check requires path and index_path unless verify")
    params = {"path": arguments["path"], "index_path": arguments["index_path"], "report_path": arguments["report_path"]}
    if arguments.get("contract_path"):
        params["contract_path"] = arguments["contract_path"]
    return bridge.call("schematic.check", params)


def _offline_report(read: Callable[[], dict[str, Any]]) -> dict[str, Any]:
    """Offline report tools (etch_digest, etch_query, etch_design_review_queue): a bad input is a product refusal
    (PATH_NOT_FOUND, PATH_NOT_READABLE, INVALID_REPORT), never a JSON-RPC error with raw errno text."""
    try:
        return read()
    except etch_daily.InputError:
        raise
    except (FileNotFoundError, IsADirectoryError, NotADirectoryError) as exc:
        raise etch_daily.InputError("PATH_NOT_FOUND", f"file not found: {exc.filename or 'an input file'}") from None
    except PermissionError as exc:
        raise etch_daily.InputError("PATH_NOT_READABLE", f"cannot read: {exc.filename or 'an input file'}") from None
    except KeyError as exc:
        raise etch_daily.InputError("INVALID_REPORT", f"an input report is missing the field {exc.args[0]!r}"
                                    if exc.args else "an input report is incomplete") from None
    except (TypeError, ValueError) as exc:
        raise etch_daily.InputError("INVALID_REPORT", f"an input report is not valid: {exc}") from None


def _etch_apply_copper(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch apply-copper` (same function, same reply)."""
    from . import copper_apply
    return copper_apply.apply_files(bridge, arguments["path"], arguments["plan"], arguments["plan_hash"], arguments["desired"],
                                    state=arguments.get("state"), work_dir=arguments.get("work_dir"),
                                    drc=arguments.get("drc", True), drc_mode=arguments.get("drc_mode", "report"),
                                    drc_allowed_new=None if arguments.get("drc_allowed_new") is None else int(arguments["drc_allowed_new"]),
                                    partial=bool(arguments.get("partial", False)),
                                    checkpoint_keep=int(arguments.get("checkpoint_keep", 10)))


def _etch_rollback_copper(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch rollback-copper` (same functions, same reply)."""
    from . import copper_checkpoint
    if arguments.get("list"):
        return copper_checkpoint.listing(arguments["state"])
    return copper_checkpoint.rollback(bridge, arguments["state"], checkpoint=arguments.get("checkpoint"),
                                      force=bool(arguments.get("force", False)))


def _etch_restore_copper(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch restore-copper` (same function, same reply)."""
    from . import copper_apply
    return copper_apply.restore(bridge, arguments["receipt"])


def _etch_copper_check(arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch copper check` (same function, same reply)."""
    from .copper_check import check_files
    from .etch_copper_digest_cli import CHECK_OPTIONS
    from .etch_lengths import LengthError
    try:
        return check_files(arguments["copper"], arguments.get("context") or (), top=arguments.get("top", 5),
                           out=arguments.get("out"), **{k: arguments.get(k) for k in CHECK_OPTIONS})
    except LengthError as exc:  # keep BARE_LENGTH/FLOAT_QUANTITY (H169-H171), not INVALID_REPORT
        raise etch_daily.InputError(exc.code, str(exc)) from None


def _etch_copper_fanout(arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch copper fanout` (same function, same reply)."""
    from .copper_fanout import plan_files
    from .etch_copper_digest_cli import FANOUT_OPTIONS
    from .etch_lengths import LengthError
    try:
        return plan_files(arguments["context"], arguments["part"], out=arguments.get("out"),
                          copper=arguments.get("copper") or (), **{k: arguments.get(k) for k in FANOUT_OPTIONS})
    except LengthError as exc:  # keep BARE_LENGTH/FLOAT_QUANTITY (H169-H171), not INVALID_REPORT
        raise etch_daily.InputError(exc.code, str(exc)) from None


def _etch_copper_preview(arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch copper preview` (same function, same reply)."""
    from .copper_preview import run
    from .etch_copper_digest_cli import PREVIEW_OPTIONS
    from .etch_lengths import LengthError
    try:
        return run(arguments.get("copper") or (), arguments.get("context") or (), out_dir=arguments["out"],
                             rasterize=arguments.get("png", True), **{k: arguments.get(k) for k in PREVIEW_OPTIONS})
    except LengthError as exc:  # keep BARE_LENGTH/FLOAT_QUANTITY (H169-H171)
        raise etch_daily.InputError(exc.code, str(exc)) from None


def _etch_plan_copper(arguments: dict[str, Any]) -> dict[str, Any]:
    """Twin of `etch plan-copper` / `altium-ir plan-copper` (same function, same reply)."""
    from .copper_ir import plan_files
    return plan_files(arguments["desired"], arguments["actual"], arguments.get("prior_state"),
                      arguments.get("resolve") or (), bool(arguments.get("full")), arguments.get("output"),
                      arguments.get("moved_pads"))


def _require_index(tool: str, arguments: dict[str, Any]) -> None:
    """A schematic report is read against its pulled sheet index, which the report does not name (only its hash)."""
    if not arguments.get("index_path"):
        raise etch_daily.InputError("ARGUMENT_REQUIRED", f"{tool} needs index_path (the pulled sheet index) for a "
                                    "schematic report; pass design: true for a design check report")


def _etch_digest(arguments: dict[str, Any]) -> dict[str, Any]:
    if arguments.get("design"):
        from .design_surfaces import digest as design_digest, load as load_design
        value = design_digest(load_design(arguments["report_path"]), budget_bytes=arguments.get("budget_bytes") or 65536)
        if arguments.get("output_path"):
            from .library_state import dump
            dump(arguments["output_path"], value)
        return value
    _require_index("etch_digest", arguments)
    from .library_state import dump
    from .schematic_state import load
    from .schematic_surfaces import digest
    index = load(arguments["index_path"])
    report = load(arguments["report_path"])
    contract = load(arguments["contract_path"]) if arguments.get("contract_path") else None
    bundles = [load(sheet["bundle_path"]) for sheet in index["sheets"]]
    policy = json.loads(Path(arguments["policy_path"]).read_text(encoding="utf-8-sig")) if arguments.get("policy_path") else {}
    from .schematic_surfaces import bind_native_captures
    # Read-only MCP access transcodes nothing (no .svg is written beside the captures).
    bind_native_captures(index, arguments.get("capture_directory"),
                         transcode=etch_mcp_catalog.access_mode() != "read-only")
    output = arguments.get("output_path")
    value = digest(index, bundles, report, contract,
                   budget_bytes=arguments.get("budget_bytes") or policy.get("digest_budget_bytes") or 65536,
                   policy=policy, artifact_dir=Path(output).parent if output else None)
    if arguments.get("output_path"):
        dump(arguments["output_path"], value)
    return value


def _etch_query(arguments: dict[str, Any]) -> dict[str, Any]:
    if arguments.get("design"):
        from .design_surfaces import load as load_design, query as design_query
        return design_query(arguments["kind"], load_design(arguments["report_path"]), name=arguments.get("name"), previous=load_design(arguments["previous_report_path"]) if arguments.get("previous_report_path") else None)
    _require_index("etch_query", arguments)
    from .schematic_state import load
    from .schematic_surfaces import query
    index = load(arguments["index_path"])
    report = load(arguments["report_path"])
    contract = load(arguments["contract_path"]) if arguments.get("contract_path") else None
    bundles = [load(sheet["bundle_path"]) for sheet in index["sheets"]]
    previous = load(arguments["previous_report_path"]) if arguments.get("previous_report_path") else None
    return query(arguments["kind"], index=index, bundles=bundles, report=report, contract=contract,
                 name=arguments.get("name"), previous=previous)


def _etch_design_review_queue(arguments: dict[str, Any]) -> dict[str, Any]:
    from .design_surfaces import load as load_design, review_queue
    return review_queue(load_design(arguments["report_path"]), [load_design(path) for path in arguments.get("render_result_paths") or []], arguments["output_path"], arguments["html_path"])


def _etch_pull(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    options = dict(arguments.get("options") or {})
    lower = arguments["path"].lower()
    if not lower.endswith((".pcblib", ".schlib")):
        if arguments.get("background"):
            raise etch_daily.InputError("ARGUMENT_INVALID", "etch_pull background mode is the library session-end path only")
        action = (
            "design.pcb.pull" if lower.endswith(".pcbdoc") else
            "design.mba.pull" if lower.endswith(".mbadoc") else
            "design.outjob.pull" if lower.endswith(".outjob") else
            "design.draftsman.pull" if lower.endswith(".pcbdwf") else
            "design.workspace.pull" if lower.endswith(".dsnwrk") else None
        )
        if action is None:
            raise etch_daily.unsupported_path(arguments["path"], "etch_pull", (".PcbDoc", ".PcbLib", ".SchLib", ".MbaDoc",
                                                                                ".OutJob", ".PcbDwf", ".DsnWrk"))
        from . import copper_ir, design_sparse
        selectors = _strings(arguments.get("select"))
        if (selectors or arguments.get("only")) and action != "design.pcb.pull":
            raise etch_daily.InputError("SELECT_UNSUPPORTED", "etch_pull select/only is for a PcbDoc or a local library only")
        if action == "design.pcb.pull" and selectors and not design_sparse.is_copper_select(arguments.get("scope"), selectors):
            return design_sparse.pull(bridge, arguments["path"], arguments["bundle_path"], selectors,
                                      _local(arguments.get("only")), options)
        if arguments.get("only"):
            raise etch_daily.InputError("ARGUMENT_INVALID", "only writes a patch of non-copper resources; a scoped copper pull has none")
        select = copper_ir.pull_select(arguments.get("scope"), arguments.get("select"))
        if select and action != "design.pcb.pull":
            raise etch_daily.InputError("ARGUMENT_INVALID", "etch_pull scope/select is for a PcbDoc only")
        value = bridge.call(action, {
            "path": arguments["path"], "output_directory": arguments["bundle_path"], **options,
            **({"select": select} if select else {}),
        })
        return copper_ir.pull_reply(value, select, members=bool(arguments.get("members")),
                                    grid_nm=arguments.get("grid_nm") or copper_ir.DEFAULT_GRID_NM,
                                    full=bool(arguments.get("full"))) if select else value
    if arguments.get("background"):
        if not arguments.get("no_recycle"):
            options["recycle_after"] = True
        job = bridge.submit("library.refresh", {
            "path": arguments["path"], "bundle_path": arguments["bundle_path"], **options,
        })
        job_id = job.get("id")
        return {
            "status": "accepted",
            "job_id": job_id,
            "background": True,
            "recycle_after": not arguments.get("no_recycle"),
            "path": arguments["path"],
            "bundle_path": arguments["bundle_path"],
            "resume_uri": f"{bridge.base_url.rstrip('/')}/v1/jobs/{job_id}",
            "authority": (
                "operator-triggered session-end pull; no watcher; "
                "worker recycle scheduled after dispatcher idle"
            ),
        }
    return bridge.refresh_library_state(arguments["path"], arguments["bundle_path"], **options)


def _required(arguments: dict[str, Any], *names: str) -> None:
    missing = [name for name in names if not arguments.get(name)]
    if missing:
        raise ValueError(f"{', '.join(missing)} required without plan_id")


def _etch_plan(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    if arguments.get("scope") == "schematic":       # same as `etch release plan --scope schematic` (offline)
        from . import schematic_plan_ir as schematic_ir
        if not arguments.get("observed"):
            raise ValueError("etch_plan scope=schematic needs observed (the bundle of etch pull --scope schematic)")
        return schematic_ir.plan_files(arguments["path"], Path(arguments["desired_bundle_path"]),
                                       Path(arguments["observed"]),
                                       Path(arguments["last_applied"]) if arguments.get("last_applied") else None,
                                       arguments.get("on_drift") or "block",
                                       Path(arguments["out"]) if arguments.get("out") else None)
    options = dict(arguments.get("options") or {})
    if arguments.get("strict"):
        options["strict"] = True
    if arguments["path"].lower().endswith(".pcbdoc"):
        from . import design_sparse
        desired, named = design_sparse.resolve(arguments["desired_bundle_path"], bridge)
        value = bridge.plan_design_pcb(arguments["path"], desired,
                                       **design_sparse.plan_options(arguments["desired_bundle_path"], options))
        design_sparse.refuse_violations(value, named)
        if follows := design_sparse.follow_ops(arguments["desired_bundle_path"]):
            value["component_follow_ops"] = follows
        return value
    if arguments["path"].lower().endswith(".outjob"):
        return bridge.plan_design_outjob(arguments["path"], arguments["desired_bundle_path"], **options)
    if arguments["path"].lower().endswith(".pcbdwf"):
        return bridge.plan_design_draftsman(arguments["path"], arguments["desired_bundle_path"], **options)
    if arguments["path"].lower().endswith(".dsnwrk"):
        return bridge.plan_design_workspace(arguments["path"], arguments["desired_bundle_path"], **options)
    return bridge.plan_library_state(arguments["path"], arguments["desired_bundle_path"], **options)


def _etch_apply(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    options = dict(arguments.get("options") or {})
    if arguments.get("strict"):
        options["strict"] = True
    if arguments.get("plan_id"):
        options.update({key: arguments[key] for key in ("path", "desired_bundle_path", "plan_path", "approval_path",
                                                         "attribution_ledger_path") if arguments.get(key)})
        return bridge.apply_plan_id(arguments["plan_id"], **options)
    _required(arguments, "path", "desired_bundle_path", "plan_path", "approval_path", "attribution_ledger_path")
    options.pop("plan_path", None)
    options["approval_path"] = arguments["approval_path"]
    options["attribution_ledger_path"] = arguments["attribution_ledger_path"]
    if arguments["path"].lower().endswith(".pcbdoc"):
        from . import design_sparse
        desired = design_sparse.resolve(arguments["desired_bundle_path"], bridge)[0]
        return bridge.apply_design_pcb(arguments["path"], desired, arguments["plan_path"], **options)
    if arguments["path"].lower().endswith(".outjob"):
        return bridge.apply_design_outjob(arguments["path"], arguments["desired_bundle_path"], arguments["plan_path"], **options)
    if arguments["path"].lower().endswith(".pcbdwf"):
        return bridge.apply_design_draftsman(arguments["path"], arguments["desired_bundle_path"], arguments["plan_path"], **options)
    if arguments["path"].lower().endswith(".dsnwrk"):
        return bridge.apply_design_workspace(arguments["path"], arguments["desired_bundle_path"], arguments["plan_path"], **options)
    return bridge.apply_library_state(arguments["path"], arguments["desired_bundle_path"], arguments["plan_path"], **options)


# --------------------------------------------------------------------------- daily tools
# Thin adapters over the same etch_ops/etch_daily cores the `etch` CLI calls. Each returns a
# compact JSON summary with the CLI's exit code as ``exit_code``; staging notes land in ``log``.

_LIST_LIMIT = 50
Log = Callable[[str], None]


def _cap(value: dict[str, Any], key: str, limit: int = _LIST_LIMIT) -> None:
    rows = list(value.get(key) or [])
    value[key] = rows[:limit]
    if len(rows) > limit:
        value[f"{key}_truncated"] = len(rows) - limit


def _strings(value: Any) -> list[str]:
    return [value] if isinstance(value, str) else [str(item) for item in value or []]


def _local(value: str | None) -> Path | None:
    return Path(value).expanduser() if value else None


def _stager(bridge: Any, log: Log, *, overwrite_host: bool = False) -> etch_daily.Stager:
    return etch_daily.Stager(bridge, etch_daily.load_settings(), overwrite_host=overwrite_host, log=log)


def _etch_review(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    _required(arguments, "path", "desired_bundle_path", "plan_path", "review_path", "output_directory")
    return bridge.review_library_state(arguments["path"], arguments["desired_bundle_path"], arguments["plan_path"],
                                       arguments["review_path"], arguments["output_directory"],
                                       **arguments.get("options", {}))


def _etch_review_plan(bridge: ManagedBridge, arguments: dict[str, Any]) -> dict[str, Any]:
    if arguments.get("plan_id"):
        return bridge.review_plan_id(arguments["plan_id"], **({"review_path": arguments["review_path"]}
                                                             if arguments.get("review_path") else {}))
    _required(arguments, "plan_path", "review_path")
    return bridge.call("plan.review", {"plan_path": arguments["plan_path"], "review_path": arguments["review_path"]})


def _daily_apply(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    # F2 bypass: over MCP electrical-risk rows always stop for the user (never auto-approved).
    arguments = etch_mcp_catalog.force_risk_approval(arguments)
    seen: dict[str, Any] = {}
    value, _, code = etch_ops.apply_library(
        bridge, arguments["library"], arguments["desired"], options=arguments.get("options"),
        dry_run=bool(arguments.get("dry_run")), require_risk_approval=not arguments.get("dry_run"),   # dry run never converges
        overwrite_host=bool(arguments.get("overwrite_host")), assets=_local(arguments.get("assets")), log=log,
        release=bool(arguments.get("release")), no_restamp=bool(arguments.get("no_restamp")),
        full=bool(arguments.get("full")), on_plan=lambda summary, strict: seen.update(summary=summary, strict=strict))
    summary = seen.get("summary")
    if summary is not None:
        value["changes"] = [{key: operation[key] for key in ("action", "address", "from_address") if operation.get(key)}
                            for operation in summary["changes"]]
        value["risks"] = summary["approvals"]
        value["risk_policy"] = ("dry run: nothing approved or written" if arguments.get("dry_run")
                                else "blocking (MCP never approves electrical-risk rows)")
        value["blockers"] = [{key: operation.get(key) for key in ("action", "address", "reason")}
                             for operation in summary["hard_blockers"]]
        for key in ("changes", "risks", "blockers"):
            _cap(value, key)
    value["exit_code"] = code
    return etch_mcp_catalog.risk_stop(value, arguments["library"], arguments["desired"])


def _daily_pull(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    library = arguments["library"]
    if not etch_daily.is_client_file(library):
        raise etch_daily.InputError("ARGUMENT_INVALID", f"not a local library file: {library}. For a library on the host call etch_exec "
                                  "name=pull params={path: <host library>, bundle: <host .json path>}")
    local = Path(library).expanduser()
    if (arguments.get("select") or arguments.get("only")) and local.suffix.lower() not in {".pcblib", ".schlib"}:
        raise etch_daily.InputError("SELECT_UNSUPPORTED", f"select/only is not supported for a local {local.suffix} pull; "
                                    "sparse pulls cover .PcbLib/.SchLib and host .PcbDoc")
    bundle = _local(arguments.get("bundle")) or local.with_name(local.stem + ".observed.json")
    stager = _stager(bridge, log, overwrite_host=bool(arguments.get("overwrite_host")))
    from . import library_sparse
    value = etch_daily.pull_library(stager, local, bundle)
    only = _local(arguments.get("only"))
    return {**value, **library_sparse.pull_extras(bundle, local, _strings(arguments.get("select")), only), "exit_code": 0}


def _daily_fetch(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    value = etch_daily.fetch_library(_stager(bridge, log), Path(arguments["library"]).expanduser(),
                                     overwrite_local=bool(arguments.get("overwrite_local")))
    return {**value, "exit_code": 0}


def _daily_sheets(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    mode = arguments.get("mode") or ("apply" if arguments.get("apply") else "plan")
    if mode in ("keep", "restore"):
        pages = _strings(arguments.get("pages"))
        if not pages:
            raise etch_daily.InputError("PAGES_REQUIRED", f"sheets mode={mode} needs pages (page keys such as DIGITAL)")
        handler = etch_ops.sheets_keep if mode == "keep" else etch_ops.sheets_restore
        value = handler(bridge, _stager(bridge, log), pages, project=arguments["project"],
                        target=arguments.get("target") or "Top.SchDoc")
        return {**value, "exit_code": 0}
    for key in ("book", "library", "library_hashes"):
        if not arguments.get(key):
            raise etch_daily.InputError("ARGUMENT_REQUIRED", f"{mode} needs {key}")
    if arguments.get("expected_plan_hash") and mode != "apply":
        raise etch_daily.InputError("ARGUMENT_NOT_ALLOWED", "expected_plan_hash is for mode=apply only")
    if arguments.get("expected_links_digest") and (mode != "apply" or not arguments.get("links")):
        raise etch_daily.InputError("ARGUMENT_NOT_ALLOWED", "expected_links_digest is for mode=apply with links only")
    arguments = {**arguments, "apply": mode == "apply"}
    summary = etch_ops.sheets(bridge, _stager(bridge, log), arguments["book"], project=arguments["project"],
                              target=arguments.get("target") or "Top.SchDoc", library=arguments["library"],
                              library_hashes=arguments["library_hashes"], template=arguments.get("template"),
                              apply=bool(arguments.get("apply")), log=log, links=arguments.get("links"),
                              footprint_libraries=_strings(arguments.get("footprint_library")),
                              expected_plan_hash=arguments.get("expected_plan_hash"),
                              expected_links_digest=arguments.get("expected_links_digest"))
    return {**summary, "exit_code": 3 if summary["blockers"] or (summary.get("links") or {}).get("refused") else 0}


def _daily_project_pull(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    value = etch_daily.pull_project(_stager(bridge, log), Path(arguments["project"]).expanduser(),
                                    overwrite_local=bool(arguments.get("overwrite_local")))
    return {**value, "exit_code": 0}


def _daily_project_complete(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    value = etch_ops.project_complete(bridge, _stager(bridge, log), Path(arguments["board"]).expanduser(),
                                      pcb_template=arguments.get("pcb_template"),
                                      outjob_template=arguments.get("outjob_template"), log=log,
                                      prjpcb=arguments.get("prjpcb"),
                                      footprint_libraries=_strings(arguments.get("footprint_library")))
    return {**value, "exit_code": 0}


def _daily_check(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    pcbs = _strings(arguments.get("pcb")) or None
    summary = etch_ops.check(bridge, _stager(bridge, log), project, drc=bool(arguments.get("drc")), pcbs=pcbs)
    return shape_check(summary, limit=arguments.get("limit"), full=bool(arguments.get("full")))


def shape_check(summary: dict[str, Any], *, limit: int | None = None, full: bool = False) -> dict[str, Any]:
    """The compact check reply of etch_check and `etch check --json`: first `limit` rows (40 messages, 20 DRC rows per
    board by default) plus counts and hints; full keeps every row."""
    value = {**summary, "message_count": len(summary["messages"]), "exit_code": 0 if summary["passed"] else 3}
    if not full:
        limit = int(limit or 0)
        _cap(value, "messages", limit or 40)
        if value.get("messages_truncated"):
            value["messages_hint"] = "full=true (or a larger limit) returns every message"
        for board in value.get("drc") or []:
            _cap(board, "rows", limit or 20)
            if board.get("rows_truncated"):
                board["rows_hint"] = "full=true (or a larger limit) returns every row; by_rule counts them all"
    return value


def _daily_sync(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    summary = etch_ops.sync(bridge, _stager(bridge, log), project, drc=bool(arguments.get("drc")),
                            apply_eco=bool(arguments.get("apply_eco")), outputs_package=arguments.get("outputs"),
                            destination=_local(arguments.get("out")), log=log,
                            allow_project_changes=bool(arguments.get("allow_project_changes")))
    return {**summary, "exit_code": 0 if summary["passed"] else 3}


def _daily_doctor(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    checks = etch_ops.doctor(lambda: bridge)
    return {"checks": checks, "exit_code": 1 if any(check["status"] == "fail" for check in checks) else 0}


def _daily_clean(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    if arguments.get("backups"):
        try:
            summary = etch_ops.clean_backups(bridge, str(arguments["backups"]), keep=int(arguments.get("keep", 1)),
                                             yes=bool(arguments.get("yes")), protect=list(arguments.get("protect") or []))
        except ValueError as exc:
            raise etch_daily.InputError("ARGUMENT_INVALID", str(exc)) from exc
        return {**summary, "lines": etch_ops.format_clean_backups(summary),
                "exit_code": 0 if not summary.get("failed") else 3}
    summary = etch_ops.clean(bridge, _stager(bridge, log), older_than_days=float(arguments.get("older_than_days", 14.0)),
                             yes=bool(arguments.get("yes")), force=bool(arguments.get("force")))
    return {**summary, "exit_code": 0}


def _daily_board(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    if arguments.get("expected_plan_hash") and (arguments["mode"] != "apply" or arguments.get("dry_run")):
        raise etch_daily.InputError("ARGUMENT_NOT_ALLOWED", "expected_plan_hash is for mode=apply without dry_run only")
    etch_ops.require_resolvable(project)
    setup = Path(arguments["file"]).expanduser() if arguments.get("file") else None
    if arguments["mode"] == "place":
        def _path(key: str) -> Path | None:
            return Path(arguments[key]).expanduser() if arguments.get(key) else None
        summary = etch_board_place.run(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"),
                                       placement=_path("placement"), rooms=_path("rooms"), pours=_path("pours"),
                                       dry_run=bool(arguments.get("dry_run")), log=log)
        return {**summary, "lines": etch_board_place.format_place(summary), "exit_code": 0}
    if arguments["mode"] == "pull":
        return {**etch_board.pull(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"), out=setup), "exit_code": 0}
    summary = etch_board.apply(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"), setup=setup,
                               dry_run=bool(arguments.get("dry_run")), log=log,
                               expected_plan_hash=arguments.get("expected_plan_hash"))
    return {**summary, "exit_code": 0}


def _daily_mcad(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    if arguments["mode"] == "export":
        out = Path(arguments["out"]).expanduser() if arguments.get("out") else None
        return {**etch_mcad.export(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"), destination=out,
                                   step=arguments.get("step", True), log=log), "exit_code": 0}
    if not arguments.get("exchange"):
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "mode=import needs exchange (the org.etch.mcad-exchange JSON)")
    only = tuple(_strings(arguments.get("only"))) or etch_mcad.SECTIONS
    summary = etch_mcad.import_(bridge, _stager(bridge, log), project, Path(arguments["exchange"]).expanduser(),
                                pcb=arguments.get("pcb"), sections=only, dry_run=bool(arguments.get("dry_run")), log=log)
    return {**summary, "exit_code": 0}


def _daily_state(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    """STATERESTORE2: MCP twin of `etch state restore [--status|--discard [--yes]]`."""
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    snapshot = Path(arguments["snapshot"]).expanduser() if arguments.get("snapshot") else None
    summary = etch_board_place.run_restore(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"),
                                           snapshot=snapshot, mode=arguments.get("mode") or "restore",
                                           yes=bool(arguments.get("yes")))
    return {**summary, "exit_code": 0}


def _snapshot_handle(arguments: dict[str, Any]) -> str | None:
    return str(arguments.get("snapshot") or "").strip() or etch_snapshot.handle_from(None)


def _snapshot_export(arguments: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any]]:
    """The stored export of the snapshot handle (argument or ETCH_SNAPSHOT) and the reply extras."""
    read = etch_snapshot.read_export(etch_daily.load_settings(), _snapshot_handle(arguments), operand=arguments.get("project"))
    return read.document, {"snapshot": read.handle, "warnings": read.warnings, "exit_code": read.exit_code}


def _design_document(bridge: Any, arguments: dict[str, Any], log: Log, *, use_cache: bool = True) -> tuple[dict, dict]:
    """The export for view/islands: a snapshot (offline), a saved .json (offline) or a live/cached export."""
    if _snapshot_handle(arguments):
        return _snapshot_export(arguments)
    project = arguments.get("project")
    if not project:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "name project (.PrjPcb or saved export .json) or snapshot")
    if str(project).lower().endswith(".json"):
        from .etch_design import upgrade
        return upgrade(json.loads(Path(project).expanduser().read_text(encoding="utf-8"))), {"exit_code": 0}
    etch_ops.require_resolvable(project)
    return etch_ops.export(bridge, _stager(bridge, log), project, use_cache=use_cache), {"exit_code": 0}


def _daily_view(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    document, extras = _design_document(bridge, arguments, log)
    filters = etch_views.Filters(sheet=arguments.get("sheet"), net=arguments.get("net"), part=arguments.get("part"),
                                 fitted_only=bool(arguments.get("fitted_only")))
    text = etch_views.render(document, arguments["kind"], target=arguments.get("target"), within=arguments.get("within"),
                             filters=filters, fmt=arguments.get("format") or "text")
    warnings = list(extras.pop("warnings", [])) + etch_ops.partial_warnings(document)
    return {"text": text, **({"warnings": warnings} if warnings else {}), **extras}


def _daily_export(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    if _snapshot_handle(arguments):
        document, extras = _snapshot_export(arguments)
    else:
        project = arguments.get("project")
        if not project:
            raise etch_daily.InputError("ARGUMENT_REQUIRED", "name project (.PrjPcb) or snapshot")
        etch_ops.require_resolvable(project)
        document, extras = etch_ops.export(bridge, _stager(bridge, log), project), {"exit_code": 0}
    if arguments.get("out"):
        Path(arguments["out"]).expanduser().write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    return {**export_sections(document, arguments.get("sections")), **extras}


def export_sections(document: dict[str, Any], sections: Any) -> dict[str, Any]:
    """The sections filter of etch_export and `etch export --sections` (no sections = the whole document)."""
    sections = _strings(sections)
    # partial/failed_scopes always survive the sections filter: a filtered partial export must not read as complete.
    return {key: item for key, item in document.items()
            if not sections or key in sections or key in ("schema", "version", "content_sha256", "partial", "failed_scopes")}


def _daily_ask(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    document, extras = _design_document(bridge, arguments, log, use_cache=not arguments.get("no_cache"))
    limit = arguments.get("limit")
    result = etch_netquery.query(document, str(arguments["source"]), where=_strings(arguments.get("where")),
                                 select=_strings(arguments.get("select")) or None, group_by=arguments.get("group_by"),
                                 sort=arguments.get("sort"), variant=arguments.get("variant"),
                                 limit=etch_netquery.DEFAULT_LIMIT if limit is None else int(limit))
    warnings = list(extras.pop("warnings", []) or []) + etch_ops.partial_warnings(document)
    return {**result, **({"warnings": warnings} if warnings else {}), **extras}


def _erc_document(bridge: Any, project: str, log: Log) -> dict:
    if str(project).lower().endswith(".json"):
        return etch_netquery.erc_config(json.loads(Path(project).expanduser().read_text(encoding="utf-8")))
    etch_ops.require_resolvable(project)
    return etch_ops.erc_config(bridge, _stager(bridge, log), project)


def _daily_summary(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    document, extras = _design_document(bridge, arguments, log, use_cache=not arguments.get("no_cache"))
    project = str(arguments.get("project") or "")
    live = project.lower().endswith(".prjpcb") and not _snapshot_handle(arguments)
    erc = _erc_document(bridge, project, log) if arguments.get("erc", live) and live else None
    warnings = list(extras.pop("warnings", []) or []) + etch_ops.partial_warnings(document)
    return {**etch_netquery.summary(document, erc=erc), **({"warnings": warnings} if warnings else {}), **extras}


def _daily_erc_config(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    result = _erc_document(bridge, str(arguments["project"]), log)
    if not arguments.get("all"):
        result = {**result, "severity": [row for row in result["severity"] if row["level"] in ("error", "fatal")],
                  "severity_rows": "errors and fatals only (all=true for every row)"}
    return result


def _daily_islands(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    document, extras = _design_document(bridge, arguments, log, use_cache=not arguments.get("no_cache"))
    # Inline ``rules`` replace a ``rules_path`` entry with the same pattern; precedence between different patterns is
    # etch_islands.classify_parts (exact designator > most specific glob; equally specific conflicts raise).
    rules = etch_islands.load_rules(arguments.get("rules_path")) + \
        [(str(key), str(value).strip().lower()) for key, value in (arguments.get("rules") or {}).items()]
    report = etch_islands.analyse(document, r_bridge=etch_islands.parse_threshold(arguments.get("r_bridge") or "1M"),
                                  rules=rules, main=arguments.get("main"))
    value = island_sections(report, arguments.get("sections"))
    if extras.get("warnings"):
        value["warnings"] = list(value.get("warnings") or []) + extras["warnings"]
    return {**value, "text": etch_islands.format_text(report), "snapshot": extras.get("snapshot"),
            "exit_code": extras["exit_code"]}


def island_sections(report: dict[str, Any], sections: Any) -> dict[str, Any]:
    """The sections filter of etch_islands and `etch islands --sections` (no sections = the whole report)."""
    sections = _strings(sections)
    # warnings and ground-merge review rows (hidden merges across a barrier) survive every sections filter.
    value = {key: item for key, item in report.items()
             if not sections or key in sections or key in ("schema", "version", "main_island", "partial", "failed_scopes",
                                                            "warnings")}
    if sections and "review" not in sections:
        value["review"] = [row for row in report["review"] if row.get("ground_merge")]
    return value


def _trace_args(arguments: dict[str, Any]) -> dict:
    return {"through": _strings(arguments.get("through")), "stop": _strings(arguments.get("stop")),
            "stop_kinds": _strings(arguments.get("stop_kinds")), "max_fanout": int(arguments.get("max_fanout") or 0)}


def _daily_trace(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    document, extras = _design_document(bridge, arguments, log, use_cache=not arguments.get("no_cache"))
    report = etch_circuit.trace(document, nets=_strings(arguments.get("nets")),
                                parts=_strings(arguments.get("parts")), depth=int(arguments.get("depth", 2)),
                                **_trace_args(arguments))
    return {**report, "text": etch_circuit.format_trace(report), **extras}


#: Long warnings in full once per MCP server process, then as a short code (etch_describe_warning expands it).
WARNING_SESSION = etch_warnings.Session()


def _state_dir() -> Path | None:
    try:
        return etch_daily.load_settings().state_dir
    except (ValueError, OSError):
        return None


def _daily_describe_warning(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    text = etch_warnings.describe(str(arguments.get("code") or ""), _state_dir(), session=WARNING_SESSION)
    if text is None:
        raise etch_daily.InputError("WARNING_NOT_FOUND", f"no warning {arguments.get('code')!r} seen by this server or recorded on this machine")
    return {"code": arguments["code"], "text": text, "exit_code": 0}


def _length_mm(arguments: dict[str, Any], key: str, default: float | None) -> float | None:
    """A length argument (H170: a string with its unit, e.g. "0.5mm") -> mm; a bare number is BARE_LENGTH."""
    if arguments.get(key) is None:
        return default
    value = arguments[key]
    if isinstance(value, (int, float)) and not isinstance(value, bool):      # any JSON number has no unit (U3 ruling a)
        raise etch_daily.InputError("BARE_LENGTH", f"{key}: {value} has no unit; write e.g. '{value}mm' or '{value}mil'")
    try:
        return etch_lengths.parse_length(value, key) / 1_000_000
    except etch_lengths.LengthError as exc:
        raise etch_daily.InputError(exc.code, str(exc)) from None


def _daily_spatial(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    query = arguments["query"]
    if query not in etch_spatial.QUERIES:
        raise etch_daily.InputError("ARGUMENT_INVALID", f"query must be one of {', '.join(etch_spatial.QUERIES)}")
    result, provenance = etch_spatial.load_geometry(str(arguments["source"]), bridge_factory=(lambda: bridge) if bridge else None,
                                                    no_cache=bool(arguments.get("no_cache")), log=log)
    params = {key: value for key, value in arguments.items() if key not in (
        "query", "source", "layers", "no_cache", "design", "snapshot", "verbose", "rules", "rules_path", "r_bridge")}
    params["layer"] = arguments.get("layers")
    for key in ("margin", "within", "coupled_within"):      # H170: unit strings in, queries take mm
        if params.get(key) is not None:
            params[key] = _length_mm(arguments, key, None)
    specs = [str(t) for key in ("source_nets", "target_nets") for t in _strings(arguments.get(key))]
    verbose = bool(arguments.get("verbose"))
    if any(t.partition(":")[0].lower() in etch_spatial.SELECTOR_KINDS for spec in specs for t in spec.split(",")):
        from types import SimpleNamespace
        params["design_document"] = etch_spatial.load_design(
            arguments.get("design"), SimpleNamespace(snapshot_handle=arguments.get("snapshot")),
            r_bridge=arguments.get("r_bridge"), rules=arguments.get("rules"), rules_path=arguments.get("rules_path"))
    value, code = etch_spatial.answer(result, provenance, query, params)
    if query != "geometry":
        value["warnings"] = etch_spatial._compact_warnings(value, result, verbose=verbose, session=WARNING_SESSION)
        design = params.get("design_document")
        if value.get("design_warnings") and design is not None:     # MCP: never lost on stderr
            value["warnings"] = etch_warnings.compact(value.pop("design_warnings"), scope=design.source.split()[-1],
                                                      state_dir=_state_dir(), verbose=verbose,
                                                      session=WARNING_SESSION) + value["warnings"]
    text = None if query == "geometry" else "\n".join(etch_spatial.format_text(value))
    return {**value, **({"text": text} if text else {}), "exit_code": code}


def _daily_spice(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    etch_circuit.canonical_dialect(arguments.get("dialect"))
    document, extras = _design_document(bridge, arguments, log, use_cache=not arguments.get("no_cache"))
    result = etch_circuit.spice(document, parts=_strings(arguments.get("parts")),
                                nets=_strings(arguments.get("nets")), sheets=_strings(arguments.get("sheets")),
                                depth=int(arguments.get("depth", 1)), ground=_strings(arguments.get("ground")),
                                name=arguments.get("name") or "ETCH_SELECTION", dialect=arguments.get("dialect") or "ltspice", ports=_strings(arguments.get("ports")),
                                close=_strings(arguments.get("close")),
                                leak=float(arguments["leak"]) if arguments.get("leak") is not None else None,
                                **_trace_args(arguments))
    failed = result["incomplete"] and not arguments.get("allow_incomplete")
    return {**result, **extras, "exit_code": etch_circuit.INCOMPLETE_EXIT if failed else extras.get("exit_code", 0)}


def _daily_diff(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    changes = etch_ops.diff(bridge, _stager(bridge, log), project, before=arguments.get("from") or "HEAD",
                            after=arguments.get("to"), log=log, allow_partial=bool(arguments.get("allow_partial")))
    return {**changes, "exit_code": 0}


def _daily_eco(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    apply = bool(arguments.get("apply"))
    if arguments.get("expected_plan_hash") and not apply:
        raise etch_daily.InputError("ARGUMENT_NOT_ALLOWED", "expected_plan_hash is for apply=true only")
    summary = etch_ops.eco(bridge, _stager(bridge, log), project, pcb=arguments.get("pcb"), apply=apply,
                           only=_strings(arguments.get("only")) or None,
                           deny_kinds=_strings(arguments.get("deny_kinds")) or None, to=arguments.get("to") or "pcb", log=log,
                           expected_plan_hash=arguments.get("expected_plan_hash"))
    blocked = bool(summary["blockers"]) or (apply and summary["selected"] and not summary["applied"])
    value = {**summary, "operation_count": len(summary["operations"]), "exit_code": 3 if blocked else 0}
    _cap(value, "operations", int(arguments.get("limit") or 60))
    return value


def _render_document(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    """A SchDoc/PcbDoc/PrjPcb through the same core as `etch render <document>`; PNGs land in a local folder."""
    from . import etch_render_doc
    document = arguments["document"]
    if not etch_render_doc.is_document(document):
        raise etch_daily.InputError("ARGUMENT_INVALID", f"document must be a .SchDoc, .PcbDoc or .PrjPcb: {document} (libraries: pass library)")
    etch_ops.require_resolvable(document)
    parts = [item.strip() for raw in _strings(arguments.get("part")) for item in raw.split(",") if item.strip()]
    try:
        views = etch_render_doc.document_views(_strings(arguments.get("views")), arguments.get("options"))
    except ValueError as exc:
        raise etch_daily.InputError("ARGUMENT_INVALID", str(exc)) from None
    manifest = etch_render_doc.render_documents(
        bridge, document, arguments.get("output_directory"), size=etch_render_doc.parse_size(arguments.get("size")),
        layers=etch_render_doc.parse_layers(_strings(arguments.get("layers"))), parts=parts,
        margin=_length_mm(arguments, "margin", 3.0), net=arguments.get("net"),
        region=etch_render_doc.parse_region(arguments.get("region"), "region"), region_absolute=bool(arguments.get("region_absolute")),
        all_sheets=bool(arguments.get("all_sheets")), pdf=bool(arguments.get("pdf")), force=bool(arguments.get("force")),
        overwrite_host=bool(arguments.get("overwrite_host")), log=log, drc=bool(arguments.get("drc")),
        violation=arguments.get("violation"), projection=arguments.get("projection"),
        highlight_parts=_strings(arguments.get("highlight_part")), net_classes=_strings(arguments.get("net_class")),
        component_classes=_strings(arguments.get("component_class")), query=arguments.get("query"),
        highlight_mode=arguments.get("highlight_mode"), views=views)
    files = [{"document": item["document"], "file": entry["file"]} for item in manifest["documents"] for entry in item["files"]]
    value = {"target": document, "local_output_directory": manifest["output_directory"],
             "manifest": str(Path(manifest["output_directory"]) / "manifest.json"), "file_count": len(files), "files": files}
    for key in ("pdf", "skipped_documents"):
        if manifest.get(key):
            value[key] = manifest[key]
    highlights = [{"document": item["document"], **item["highlight"]} for item in manifest["documents"]
                  if item.get("highlight")]
    if highlights:                      # --net: matches and whether the native highlight was proven cleared
        value["highlights"] = highlights
    drcs = [{"document": item["document"], **item["drc"]} for item in manifest["documents"] if item.get("drc")]
    if drcs:                            # drc/violation: Altium's violation display was shown and cleared
        value["drc"] = drcs
    _cap(value, "files")
    return {**value, "exit_code": 0}


def _daily_render(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    if arguments.get("document"):
        return _render_document(bridge, arguments, log)
    library = arguments["library"]
    etch_ops.require_resolvable(library)
    options = arguments.get("options")
    if arguments.get("views"):
        from . import etch_render_doc
        if (options or {}).get("views"):
            raise etch_daily.InputError("ARGUMENT_INVALID", "pass the views once: views or options.views, not both")
        try:
            options = dict(options or {}, views=etch_render_doc.parse_views(_strings(arguments["views"])))
        except ValueError as exc:
            raise etch_daily.InputError("ARGUMENT_INVALID", str(exc)) from None
    result, code = etch_ops.render(
        bridge, library, arguments.get("output_directory"), only=_strings(arguments.get("only")),
        options=options, strict=bool(arguments.get("strict")),
        overwrite_host=bool(arguments.get("overwrite_host")), projection=arguments.get("projection"), log=log)
    value = {key: result[key] for key in ("status", "kind", "path", "capture_count", "downloaded_count",
                                          "local_output_directory") if key in result}
    value["captures"] = [{"name": capture.get("name"), "view": capture.get("view"), "layer": capture.get("layer"),
                          "file": capture.get("local_path") or capture.get("path")}
                         for capture in result.get("captures") or []]
    _cap(value, "captures")
    quality = dict(result.get("quality") or {})
    if "findings" in quality:
        _cap(quality, "findings")
    value.update(quality=quality, exit_code=code)
    return value


def _daily_ipc(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    inputs = _strings(arguments["inputs"])
    if not inputs:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch_ipc needs at least one input file")
    for item in inputs:
        etch_ops.require_resolvable(item)
    destination = _local(arguments.get("out")) or Path("etch-ipc") / Path(inputs[0].replace("\\", "/")).stem
    value = etch_ops.ipc(bridge, _stager(bridge, log), inputs, destination=destination,
                         per_footprint=bool(arguments.get("per_footprint")), no_3d=bool(arguments.get("no_3d")),
                         probe=bool(arguments.get("probe")), log=log)
    _cap(value, "libraries")
    return {**value, "exit_code": 0}


def _daily_outputs(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    project = arguments["project"]
    etch_ops.require_resolvable(project)
    destination = _local(arguments.get("out")) or Path("etch-outputs") / Path(project.replace("\\", "/")).stem
    if arguments.get("package"):
        value = etch_ops.output_package(bridge, _stager(bridge, log), project, arguments["package"],
                                        destination=destination, log=log,
                                        allow_project_changes=bool(arguments.get("allow_project_changes")),
                                        templates=arguments.get("templates"))
        return {**value, "exit_code": 0 if value["passed"] else 3}
    outjob = arguments.get("outjob")
    if not outjob:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch_outputs needs package or outjob")
    if "/" in outjob or "\\" in outjob:
        etch_ops.require_resolvable(outjob)
    value = etch_ops.outputs(bridge, _stager(bridge, log), project, outjob, medium=arguments.get("medium"),
                             kind=arguments.get("kind") or "folder", destination=destination)
    value["file_count"] = len(value.get("files") or [])
    _cap(value, "files")
    return {**value, "exit_code": 0}


def _daily_selftest(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    # The per-step lines the CLI prints repeat ``steps``; keep them out of ``log``.
    value = etch_ops.selftest(bridge, etch_daily.load_settings(), lambda line: None)
    return {**value, "exit_code": 0 if value["passed"] else 1}


def _daily_dialog(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    action = arguments.get("action") or "status"
    if action not in ("status", "dismiss", "clear"):
        raise etch_daily.InputError("ARGUMENT_INVALID", "etch_dialog action is status, dismiss or clear")
    return {**etch_ops.dialog(bridge, action), "exit_code": 0}


def _daily_find(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    from . import etch_live
    return etch_live.find(bridge, arguments["document"], arguments["expression"], limit=arguments.get("limit"))


def _daily_show(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    from . import etch_live
    target = etch_live.show_target(arguments["document"], **{key: arguments.get(key) for key in
                                                            ("net", "designator", "pad", "pin", "uid", "kind", "violation", "record")})
    return etch_live.show(bridge, arguments["document"], target, keep_open=bool(arguments.get("keep_open")))


def _daily_selection(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    from . import etch_live
    if arguments.get("validate"):
        return etch_live.validate(bridge, snapshot_id=arguments.get("snapshot_id"), objects=arguments.get("objects"))
    if arguments.get("objects") is not None:
        raise etch_daily.InputError("ARGUMENT_INVALID", "objects belong to validate=true")
    return etch_live.selection(bridge, snapshot_id=arguments.get("snapshot_id"), page=arguments.get("page"),
                               page_size=arguments.get("page_size"))


def _daily_open(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    from . import etch_live
    if arguments.get("close"):
        return etch_live.close_project(bridge, arguments["project"])
    return etch_live.open_project(bridge, arguments["project"], compile=arguments.get("compile", True))


def _host_paths(arguments: dict[str, Any], *names: str) -> dict[str, Any]:
    """``arguments`` unchanged once each named design path is an absolute host path (these tools stage nothing)."""
    for name in names:
        etch_daily.require_host_path(arguments.get(name), name)
    return arguments


def _daily_call(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    # The escape hatch returns the full job, exactly as `etch call` prints it.
    if "warnings" in arguments:         # etch_exec: already mapped to the wire name (etch_naming.resolve)
        action, params, notices = str(arguments["action"]), arguments.get("params"), arguments["warnings"]
    else:                               # etch_call: a canonical name/param maps to the wire name first
        action, params, notices = etch_naming.resolve(str(arguments["action"]), arguments.get("params"))
    etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", action, params or {}))
    # Actions with very large results (etch_ops.FILE_RESULT_ACTIONS) come back as a downloaded, sha256-checked file;
    # over 16 MiB the reply names the local copy (result_file.local_path) instead of carrying the result.
    return etch_ops.call_job_file_result(bridge, etch_daily.load_settings(), action, params,
                                         idempotency_key=arguments.get("idempotency_key"), warnings=notices)


def _daily_status(bridge: Any, arguments: dict[str, Any], log: Log) -> dict[str, Any]:
    if arguments.get("output_path") or arguments.get("cached_only"):
        raise etch_daily.InputError("ARGUMENT_INVALID", "output_path and cached_only belong to the offline report: pass input_path")
    value = dict(bridge.sync_status())
    value["document_count"] = len(value.get("documents") or [])
    _cap(value, "documents", 100)
    return {**value, "exit_code": 0}


#: tool -> (daily-mode predicate over the arguments, adapter). Other argument shapes fall
#: through to the pre-daily handlers unchanged.
DAILY_ROUTES: dict[str, tuple[Callable[[dict[str, Any]], bool], Callable[[Any, dict[str, Any], Log], dict[str, Any]]]] = {
    "etch_apply": (lambda arguments: "library" in arguments, _daily_apply),
    "etch_pull": (lambda arguments: "library" in arguments,
                  lambda bridge, arguments, log: etch_errors.with_next(_daily_pull(bridge, arguments, log), "pull")),
    "etch_fetch": (lambda arguments: True, _daily_fetch),
    "etch_sheets": (lambda arguments: True, _daily_sheets),
    "etch_project_pull": (lambda arguments: True, _daily_project_pull),
    "etch_project_complete": (lambda arguments: True, _daily_project_complete),
    "etch_sync": (lambda arguments: True, _daily_sync),
    "etch_doctor": (lambda arguments: True, _daily_doctor),
    "etch_clean": (lambda arguments: True, _daily_clean),
    "etch_eco": (lambda arguments: True, _daily_eco),
    "etch_board": (lambda arguments: True, _daily_board),
    "etch_mcad": (lambda arguments: True, _daily_mcad),
    "etch_state": (lambda arguments: True, _daily_state),
    "etch_export": (lambda arguments: True, _daily_export),
    "etch_islands": (lambda arguments: True, _daily_islands),
    "etch_ask": (lambda arguments: True, _daily_ask),
    "etch_summary": (lambda arguments: True, _daily_summary),
    "etch_erc_config": (lambda arguments: True, _daily_erc_config),
    "etch_view": (lambda arguments: True, _daily_view),
    "etch_trace": (lambda arguments: True, _daily_trace),
    "etch_spatial": (lambda arguments: True, _daily_spatial),
    "etch_spice": (lambda arguments: True, _daily_spice),
    "etch_describe_warning": (lambda arguments: True, _daily_describe_warning),
    "etch_diff": (lambda arguments: True, _daily_diff),
    "etch_check": (lambda arguments: "project" in arguments, _daily_check),
    "etch_render": (lambda arguments: "library" in arguments or "document" in arguments, _daily_render),
    "etch_ipc": (lambda arguments: True, _daily_ipc),
    "etch_outputs": (lambda arguments: True, _daily_outputs),
    "etch_selftest": (lambda arguments: True, _daily_selftest),
    "etch_dialog": (lambda arguments: True, _daily_dialog),
    "etch_status": (lambda arguments: not arguments.get("input_path"), _daily_status),
    "etch_find": (lambda arguments: True, _daily_find),
    "etch_show": (lambda arguments: True, _daily_show),
    "etch_selection": (lambda arguments: True, _daily_selection),
    "etch_open": (lambda arguments: True, _daily_open),
    "etch_call": (lambda arguments: True, _daily_call),
}


#: Daily tools that read a snapshot offline when a handle is given: no host client is built for them.
SNAPSHOT_READERS = {_daily_view, _daily_export, _daily_islands, _daily_trace, _daily_spice, _daily_ask, _daily_summary}


def _daily_error(exc: BaseException, bridge: Any) -> dict[str, Any]:
    if isinstance(exc, ManagedBridgeError):
        payload = exc.payload if isinstance(exc.payload, dict) else {"error": exc.payload}
        value: dict[str, Any] = {"status": exc.status, **payload}
    else:
        code = getattr(exc, "code", None)
        value = {"error": {"code": code if isinstance(code, str) and code else type(exc).__name__.upper(), "message": str(exc)}}
    url = getattr(bridge, "base_url", None)
    hint = etch_daily.error_hint(exc, url=url if isinstance(url, str) else etch_daily.DEFAULT_URL,
                                 timeout=getattr(bridge, "timeout_s", 30) if bridge is not None else 30)
    if hint:
        value["hint"] = hint
    if getattr(exc, "pcb_inferred", None):
        value["pcb_inferred"] = exc.pcb_inferred
    value["exit_code"] = 124 if isinstance(exc, JobWaitTimeout) else 2
    return value


def daily_bridge_factory(url: str, *, url_explicit: bool, token_file: str | None) -> Callable[[], ManagedBridge]:
    """The CLI's configured client (etch config, signing, CA, idempotency, unbounded healthy waits), built on first use."""
    def build() -> ManagedBridge:
        namespace = argparse.Namespace(url=url, url_explicit=url_explicit, token_file=token_file,
                                       config=env_get("ETCH_SERVER_CONFIG"),
                                       timeout=float(env_get("ETCH_TIMEOUT", "30")))
        return etch_daily.configured_bridge(namespace, wait_timeout_s=None)
    return build


RESOURCES = [
    {"uri": "etch://capabilities", "name": "capabilities", "title": "Altium native capabilities", "mimeType": "application/json"},
    {"uri": "etch://activity", "name": "activity", "title": "Live Altium activity", "mimeType": "application/json"},
    {"uri": "etch://recovery", "name": "recovery", "title": "Altium recovery state", "mimeType": "application/json"},
]


class _LiveGuard:
    """Wraps the raw bridge: while ETCH_SNAPSHOT is set every member is a function that refuses
    (SNAPSHOT_UNSUPPORTED) without touching the client and nothing can be set on it, so nothing reaches
    the host. The daily client is not wrapped: daily tools refuse explicitly before it is built or used
    (McpServer.daily_bridge and _call_daily), so no live path relies on this wrapper alone."""

    def __init__(self, bridge: Any):
        self.__dict__["_bridge"] = bridge

    def __getattr__(self, name: str) -> Any:
        if etch_snapshot.handle_from(None):
            def refused(*_args: Any, **_kwargs: Any) -> Any:
                etch_snapshot.refuse_live(None, f"the MCP tool behind {name}")
            return refused
        return getattr(self._bridge, name)

    def __setattr__(self, name: str, value: Any) -> None:
        etch_snapshot.refuse_live(None, f"setting {name} on the host client")
        setattr(self._bridge, name, value)


def _refusal_result(code: str, message: str, command: str | None = None) -> dict[str, Any]:
    """The one wire shape of a refusal on every route: the code in error.code (never repeated in the message);
    USER_STEP exits 3 and names the command the user runs, every other refusal exits 2."""
    value: dict[str, Any] = {"error": {"code": code, "message": message}, "exit_code": 3 if code == "USER_STEP" else 2}
    if command:
        value["command"] = command
    return _text_result(value, failed=True)


def _refused(refusal: Any) -> dict[str, Any]:
    """An authorize() Refusal or a PolicyRefusal as a tool error (one shape, see _refusal_result)."""
    message = refusal.message if isinstance(refusal, etch_mcp_catalog.Refusal) else refusal.text
    return _refusal_result(refusal.code, message, refusal.command)


#: Top-level reply fields an over-size reply keeps beside its file reference (small, and needed to read the outcome).
_KEPT_FIELDS = ("exit_code", "status", "id", "action", "partial", "failed_scopes", "warnings", "error", "log")


def _summary(value: dict[str, Any]) -> dict[str, Any]:
    """Shape of an over-size reply: list -> item count + the first rows (each small), object -> key count + key names,
    long text -> length, else the value."""
    def shape(item: Any) -> Any:
        if isinstance(item, list):
            head = [row for row in item[:3] if len(json.dumps(row, default=str)) <= 400]
            return {"items": len(item), **({"first": head} if head else {})}
        if isinstance(item, dict):
            return {"keys": len(item), "names": list(item)[:_LIST_LIMIT]}
        if isinstance(item, str) and len(item) > 200:
            return {"chars": len(item)}
        return item
    return {key: shape(item) for key, item in list(value.items())[:_LIST_LIMIT]}


def _file_reference(text: str) -> dict[str, Any] | None:
    """A reply over etch_ops.reply_inline_max_bytes() (32 KiB) stays on disk: written once to
    ``<state_dir>/results/mcp/<sha256[:12]>.json`` and named by path, bytes and sha256. None when it fits inline."""
    limit = etch_ops.reply_inline_max_bytes()
    if len(text) <= limit // 4:                       # at most 4 UTF-8 bytes per character: fits without encoding
        return None
    data = text.encode("utf-8")
    if len(data) <= limit:
        return None
    digest = hashlib.sha256(data).hexdigest()
    local = Path(etch_daily.load_settings().state_dir) / "results" / "mcp" / f"{digest[:12]}.json"
    local.parent.mkdir(parents=True, exist_ok=True)
    if not (local.is_file() and local.stat().st_size == len(data)):
        scratch = local.with_name(local.name + f".{os.getpid()}.tmp")
        scratch.write_bytes(data)
        os.replace(scratch, local)
    return {"local_path": str(local), "bytes": len(data), "sha256": digest, "media_type": "application/json"}


#: Set while etch_code proxies one host call: that reply goes to the script in full (the sandbox cannot read a spill
#: file); only the script's own envelope then passes the normal cap.
_CODE_HOST_CALL = contextvars.ContextVar("etch_code_host_call", default=False)


def capped_value(value: Any) -> tuple[Any, bool, bool]:
    """(reply, failed, spilled) of one reply under the inline cap: a reply over etch_ops.reply_inline_max_bytes()
    becomes the spill shape (small outcome fields, result_file naming the full reply on disk, result_inline false,
    summary with counts and the first rows of each list, paging hint). Every reply route shares it: MCP replies,
    `etch call` / `etch host` output and every CLI verb's JSON output, so all of them behave the same."""
    value = etch_errors.annotate(value)          # retryable + next from the error registry (no-op on success)
    if _CODE_HOST_CALL.get():
        return value, False, False
    text = json.dumps(value, separators=(",", ":"), default=str, ensure_ascii=False)
    try:
        reference = _file_reference(text)
    except (OSError, ValueError) as exc:          # fail closed: never send the over-size reply inline
        return {"error": {"code": "RESULT_TOO_LARGE", "message": f"the reply is over "
                          f"{etch_ops.size_text(etch_ops.reply_inline_max_bytes())} and could not be written to the "
                          f"etch state folder: {exc}"}}, True, True
    if reference is None:
        return value, False, False
    kept = {key: value[key] for key in _KEPT_FIELDS if isinstance(value, dict) and key in value}
    for key in ("warnings", "failed_scopes", "log"):
        if isinstance(kept.get(key), list):
            kept[key] = kept[key][:_LIST_LIMIT]
    return {**kept, "result_file": reference, "result_inline": False,
            "summary": _summary(value) if isinstance(value, dict) else {"type": type(value).__name__},
            "hint": etch_ops.spill_hint(reference["bytes"])}, False, True


def capped_reply(value: Any) -> tuple[str, bool]:
    """(JSON text, failed) of :func:`capped_value`: the MCP reply text."""
    reply, failed, spilled = capped_value(value)
    if not spilled:
        return json.dumps(reply, separators=(",", ":"), default=str, ensure_ascii=False), False
    return json.dumps(reply, separators=(",", ":"), default=str, ensure_ascii=False), failed


def search_reply(arguments: dict[str, Any]) -> dict[str, Any]:
    """etch_search and `etch search` (one implementation, the same rows)."""
    return etch_mcp_catalog.search(PROFILES["all"], arguments.get("query"), read_only=arguments.get("read_only"),
                                   kind=arguments.get("kind"),
                                   limit=int(12 if arguments.get("limit") is None else arguments["limit"]),
                                   include_hidden=bool(arguments.get("include_hidden")),
                                   include_legacy=bool(arguments.get("include_legacy")))


#: A verbose describe entry above this many bytes drops its largest sections (named in omitted; sections= gets them).
DESCRIBE_VERBOSE_CAP = 4096
#: Keys every describe entry keeps whatever sections= selects.
_DESCRIBE_CORE = ("name", "kind", "read_only", "effect")


def describe_reply(arguments: dict[str, Any], listed: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    """etch_describe and `etch describe` (one implementation): a direct tool of the listed profile gives its schema,
    every other name (verb, action, raw tool) its catalogue description; verbose adds errors and source notes.
    names=[...] describes several in one reply ({count, results}; an unknown name is an error entry, the rest
    still come back); sections=[...] keeps only those keys (verbose ones included); a verbose entry over
    DESCRIBE_VERBOSE_CAP bytes drops its largest sections and names them."""
    names = arguments.get("names")
    if names is not None:
        if isinstance(names, str) or not isinstance(names, list) or not names:
            raise etch_daily.InputError("ARGUMENT_INVALID", "etch_describe names must be a non-empty list of names")
        results = []
        for name in names:
            try:
                results.append(_describe_one({**arguments, "name": name}, listed))
            except etch_mcp_catalog.PolicyRefusal as exc:
                results.append({"name": name, "error": {"code": exc.code, "message": str(exc.args[0] if exc.args else exc)}})
            except (KeyError, ValueError) as exc:
                results.append({"name": name, "error": {"code": "UNKNOWN_NAME",
                                                        "message": str(exc.args[0] if exc.args else exc)}})
        return {"count": len(results), "results": results}
    return _describe_one(arguments, listed)


def _describe_one(arguments: dict[str, Any], listed: list[dict[str, Any]] | None) -> dict[str, Any]:
    target = arguments.get("name") or arguments.get("action")
    if not target:
        raise etch_daily.InputError("ARGUMENT_REQUIRED", "etch_describe needs name (or names)")
    sections = [str(key) for key in arguments.get("sections") or []]
    if set(sections) & set(DESCRIBE_SECTIONS):
        if len(sections) != 1:
            raise ValueError(f"sections {sections}: {', '.join(DESCRIBE_SECTIONS)} stands alone (typed JSON Schemas only)")
        return describe_schema(str(target))
    verbose = bool(arguments.get("verbose")) or bool(sections)
    direct = next((tool for tool in (PROFILES["all"] if listed is None else listed) if tool["name"] == target), None)
    if direct is not None and str(target) not in etch_mcp_catalog.RAW_TOOLS \
            and etch_mcp_catalog.kind_of(str(target)) in (None, "tool"):
        schema = direct.get("inputSchema") or {}
        value = {"name": target, "kind": "direct-tool", "description": direct.get("description"),
                 "params": schema.get("properties") or {}, "required": schema.get("required", []),
                 "call": f"call {target} directly (not through etch_exec)"}
        return _sections(value, sections, verbose)
    members = [] if etch_mcp_catalog.kind_of(str(target)) else etch_mcp_catalog.triad_members(str(target), PROFILES["all"])
    if members:            # a search row standing for a pull/plan/apply set: describe every member
        return {"name": target, "members": members,
                "results": [_sections(_with_stub(etch_mcp_catalog.describe(name, PROFILES["all"], verbose=verbose),
                                                 sections), sections, verbose)
                            for name in members]}
    return _sections(_with_stub(etch_mcp_catalog.describe(str(target), PROFILES["all"], verbose=verbose), sections),
                     sections, verbose)


def _with_stub(value: dict[str, Any], sections: list[str]) -> dict[str, Any]:
    """sections=["stub"]: an action entry gains its typed Python stub (etch_stubs; legacy aliases have none)."""
    if "stub" not in sections or value.get("kind") != "action":
        return value
    from . import etch_stubs
    text = etch_stubs.stub(str(value.get("name")))
    return value if text is None else {**value, "stub": text}


#: Longest description, summary or param help in search rows and the short describe (the full text is verbose).
SHORT_TEXT_CHARS = 120


def _clip(text: str) -> str:
    """The first sentence when it fits SHORT_TEXT_CHARS, else the text cut at a word with an ellipsis."""
    if len(text) <= SHORT_TEXT_CHARS:
        return text
    first = text.split(". ", 1)[0].rstrip(".")
    if len(first) <= SHORT_TEXT_CHARS:
        return first
    return text[:SHORT_TEXT_CHARS - 3].rsplit(" ", 1)[0].rstrip(",;:") + "..."


def _short(value: dict[str, Any]) -> dict[str, Any]:
    """Descriptions, summaries and param help clipped to SHORT_TEXT_CHARS (guarantees and full texts are verbose)."""
    value = {key: _clip(item) if key in ("description", "summary") and isinstance(item, str) else item
             for key, item in value.items()}
    params = value.get("params")
    if isinstance(params, list):
        value["params"] = [{**row, **({"help": _clip(row["help"])} if isinstance(row.get("help"), str) else {})}
                           for row in params]
    elif isinstance(params, dict):
        value["params"] = {key: ({**field, **{name: _clip(field[name]) for name in ("description", "help")
                                              if isinstance(field.get(name), str)}} if isinstance(field, dict) else field)
                           for key, field in params.items()}
    return value


def _sections(value: dict[str, Any], sections: list[str], verbose: bool) -> dict[str, Any]:
    """Keep the core keys plus ``sections`` (all keys when none); the short form clips texts (_short); a verbose
    entry over the cap drops its largest sections, largest first, and names them (omitted, more), then clips."""
    def size(item: Any) -> int:
        return len(json.dumps(item, separators=(",", ":"), ensure_ascii=False, default=str).encode("utf-8"))
    if sections:
        unknown = [key for key in sections if key not in value]
        value = {key: item for key, item in value.items() if key in _DESCRIBE_CORE or key in sections}
        if unknown:
            value["sections_absent"] = unknown
        return value
    if not verbose:
        return _short(value)
    if size(value) <= DESCRIBE_VERBOSE_CAP:
        return value
    value = dict(value)
    dropped: list[str] = []
    for key in sorted((key for key in value if key not in _DESCRIBE_CORE + ("description", "summary", "params")),
                      key=lambda key: -size(value[key])):
        dropped.append(key)
        value.pop(key)
        if size(value) <= DESCRIBE_VERBOSE_CAP - 120:
            break
    if size(value) > DESCRIBE_VERBOSE_CAP:
        value = _short(value)
        dropped.append("full texts")
    value["omitted"] = sorted(set(value.get("omitted") or []) | set(dropped))
    value["more"] = f"sections={json.dumps([key for key in dropped if key != 'full texts'] or ['params'])} returns them"
    return value


def describe_schema(target: str) -> dict[str, Any]:
    """{name, kind, schema: {$schema, params, result}}: a native action's params from generated/action-schemas.json,
    a client verb's from its argparse rows, a direct tool's from its inputSchema; result null = not catalogued yet."""
    kind = etch_mcp_catalog.kind_of(target)
    direct = next((tool for tool in PROFILES["all"] if tool["name"] == target), None)
    if kind is None and direct is None:
        etch_mcp_catalog.lookup(target, PROFILES["all"])            # raises with the close names
    tool_input = direct.get("inputSchema") if direct is not None and kind != "action" else None
    schema = etch_schemas.for_name(target, etch_schemas.document(), tool_input)
    return {"name": target, "kind": kind or "direct-tool", "schema": schema}


def _text_result(value: Any, *, failed: bool = False, images: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    """One copy of the result: compact JSON text (rendered by every client; no duplicate structuredContent).

    A reply over 16 MiB (a large board's etch_export, etch_exec_read of a big inspection, a spilled job result) is
    not sent inline: the text names the local file (result_file: local_path, bytes, sha256), says result_inline
    false, and carries a short summary plus the small outcome fields (exit_code, warnings, partial, ...)."""
    text, capped_failed = capped_reply(value)
    failed = failed or capped_failed
    result: dict[str, Any] = {"content": [{"type": "text", "text": text}, *(images or [])]}
    if failed:
        result["isError"] = True
    return result


#: Wall-clock cap for one client verb run by etch_exec (ETCH_MCP_EXEC_TIMEOUT seconds; host jobs that outlive
#: it keep running and can be followed with `etch job <id> --wait`).
EXEC_TIMEOUT_S = 3600.0


#: True while etch_exec_read runs a verb: the child may write nothing beside the user's files (READ_ONLY_RUN_ENV).
_READ_ONLY_RUN = contextvars.ContextVar("etch_read_only_run", default=False)


def run_cli(argv: list[str], *, timeout_s: float | None = None) -> tuple[int, str, str]:
    """Run one `etch` command in a child process (own stdio: nothing reaches the MCP stream; no stdin)."""
    import subprocess
    env = dict(os.environ)
    package_parent = str(Path(__file__).resolve().parents[1])
    env["PYTHONPATH"] = os.pathsep.join(item for item in (package_parent, env.get("PYTHONPATH")) if item)
    env["PYTHONIOENCODING"] = "utf-8"
    env["ETCH_ERRORS"] = "json"                         # the envelope, whatever the user's shell sets
    env["ETCH_REPLY_INLINE"] = "1"                      # full child output: shaped, then capped once by this server
    env[etch_mcp_catalog.CONFINE_ENV] = "1"            # helpers that find extra local files confine them (assets)
    env[etch_mcp_catalog.READ_ONLY_RUN_ENV] = "1" if _READ_ONLY_RUN.get() else ""   # etch_exec_read: no writes beside user files
    if timeout_s is None:
        try:
            timeout_s = float(env_get("ETCH_MCP_EXEC_TIMEOUT", "") or EXEC_TIMEOUT_S)
        except ValueError:
            timeout_s = EXEC_TIMEOUT_S
    try:
        process = subprocess.run(etch_platform.python_module_command("etch_for_altium.etch_cli", *argv), stdin=subprocess.DEVNULL,
                                 capture_output=True, text=True, encoding="utf-8", errors="replace", env=env,
                                 timeout=timeout_s)
    except subprocess.TimeoutExpired as exc:
        def text(data: Any) -> str:
            return data.decode("utf-8", "replace") if isinstance(data, bytes) else (data or "")
        error = {"error": {"code": "EXEC_TIMEOUT", "message": f"etch {' '.join(argv[:3])} still running after "
                           f"{timeout_s:.0f} s (ETCH_MCP_EXEC_TIMEOUT); a host job keeps running: follow it with "
                           f"`etch job <id> --wait` or etch_exec name=job"}}
        return 124, text(exc.stdout), text(exc.stderr).rstrip("\n") + "\n" + json.dumps(error) + "\n"
    return process.returncode, process.stdout, process.stderr


def _split_stderr(text: str) -> tuple[list[str], dict[str, Any] | None]:
    """CLI stderr -> (log lines, the JSON error object the CLI printed or an argparse usage error)."""
    lines = text.splitlines()
    for index in range(len(lines) - 1, -1, -1):
        if lines[index].lstrip().startswith("{"):
            try:
                error = json.loads("\n".join(lines[index:]))
            except ValueError:
                continue
            if isinstance(error, dict) and "error" in error:
                return lines[:index], error
    usage = [line for line in lines if line.startswith(("usage:", "etch ")) or line.startswith(" ")]
    message = next((line for line in reversed(lines) if ": error: " in line), None)
    if message is not None:
        return [line for line in lines if line not in usage and line != message], {
            "error": {"code": "USAGE", "message": message.split(": error: ", 1)[1]}}
    return lines, None


def _cli_result(code: int, out: str, err: str) -> dict[str, Any]:
    text = out.strip()
    try:
        parsed = json.loads(text) if text else None
    except ValueError:
        parsed = None
    value: dict[str, Any] = (parsed if isinstance(parsed, dict) else {"result": parsed} if parsed is not None
                             else {"text": text} if text else {})
    log, error = _split_stderr(err)
    if error is not None:
        value.setdefault("error", error["error"])
        for key in ("hint",):
            if error.get(key):
                value.setdefault(key, error[key])
    if any(line.strip() for line in log):
        value["log"] = [line.removeprefix("etch: ") for line in log if line.strip()][-_LIST_LIMIT:]
    value["exit_code"] = code
    return value


IMAGE_LIMIT = 4
IMAGE_BYTES = 1_000_000
IMAGE_EDGE = 1568


def _image_content(path: Path) -> dict[str, Any] | None:
    """A PNG as MCP image content, downscaled (Pillow) when over IMAGE_BYTES; None when it cannot fit."""
    import base64
    import io
    try:
        data = path.read_bytes()
    except OSError:
        return None
    if len(data) > IMAGE_BYTES:
        try:
            from PIL import Image
            image = Image.open(io.BytesIO(data))
            image.thumbnail((IMAGE_EDGE, IMAGE_EDGE))
            buffer = io.BytesIO()
            image.save(buffer, format="PNG", optimize=True)
            data = buffer.getvalue()
        except Exception:   # noqa: BLE001  (no Pillow / unreadable image: leave the image out, keep the path)
            return None
        if len(data) > IMAGE_BYTES:
            return None
    return {"type": "image", "data": base64.b64encode(data).decode("ascii"), "mimeType": "image/png"}


def _preview_images(value: dict[str, Any]) -> list[dict[str, Any]]:
    """model preview: the contact sheet(s), else each candidate's captures, as image content (size-capped)."""
    paths = [str(path) for path in value.get("contact_sheets") or []]
    if not paths:
        paths = [str(path) for row in value.get("previews") or [] for path in (row.get("captures") or {}).values()]
    images, omitted = [], []
    for path in paths:
        image = _image_content(Path(path)) if len(images) < IMAGE_LIMIT else None
        (images.append(image) if image is not None else omitted.append(path))
    if omitted:
        value["images_omitted"] = omitted
    return images


#: Job envelope keys a compact etch_exec reply leaves out (verbose returns them): host bookkeeping, not the outcome.
_JOB_NOISE = ("instance_id", "process_id", "startedUtc", "completedUtc", "timingsMs", "resultBytes",
              "cancellationRequested", "stream")


def _progress_line(line: str) -> bool:
    """Live progress lines (`progress <action> ...`) say nothing once the call has returned."""
    return str(line).startswith("progress ")


#: A file list longer than this is summarised in a compact verb reply (verbose lists every file).
FILE_LIST_LIMIT = 8


def _compact_files(files: list[Any]) -> Any:
    """A long [{file, bytes}] list -> count, folder, total bytes and the first names (the files are on disk)."""
    paths = [str(item.get("file")) for item in files if isinstance(item, dict) and item.get("file")]
    if len(files) <= FILE_LIST_LIMIT or len(paths) != len(files):
        return files
    try:            # the verb already ran: a list that cannot be summarised is returned unchanged, never an error
        folder = os.path.commonpath(paths) if len(set(map(os.path.dirname, paths))) > 1 else os.path.dirname(paths[0])
        first = [os.path.relpath(path, folder) for path in paths[:FILE_LIST_LIMIT // 2]]
        total = sum(int(item.get("bytes") or 0) for item in files)
    except (ValueError, TypeError):
        return files
    return {"count": len(files), "dir": folder, "bytes": total, "first": first, "more": "verbose=true lists every file"}


def _compact_verb(value: dict[str, Any]) -> dict[str, Any]:
    """Compact client-verb reply (default): long file lists summarised, live progress lines dropped."""
    value = dict(value)
    if isinstance(value.get("log"), list):
        value["log"] = [line for line in value["log"] if not _progress_line(line)]
        if not value["log"]:
            value.pop("log")
    for key, item in list(value.items()):
        if key == "files" and isinstance(item, list):
            value[key] = _compact_files(item)
        elif isinstance(item, list) and item and all(isinstance(row, dict) for row in item):
            value[key] = [{**row, "files": _compact_files(row["files"])} if isinstance(row.get("files"), list) else row
                          for row in item]
    return value


#: Keys `fields` never removes, at the top level and inside result: the outcome, partial success, approval
#: prompts and the receipts, backups and hashes that prove what was written.
_ALWAYS_KEPT = frozenset(_KEPT_FIELDS) | {"hint", "command", "user_step", "reason", "result_file", "result_inline",
                                         "paging", "columns_omitted"}


def _safety_key(key: str) -> bool:
    key = str(key).lower()
    return key.startswith(("risk", "receipt", "backup")) or "hash" in key or "sha256" in key


def _select_fields(value: dict[str, Any], fields: list[str]) -> dict[str, Any]:
    """Only the named keys of the result (the outcome keys always stay); the rest are named in fields_omitted."""
    keep = set(fields) | _ALWAYS_KEPT
    target = value.get("result") if isinstance(value.get("result"), dict) else value
    omitted = sorted(key for key in target if key not in keep and not _safety_key(key))
    chosen = {key: item for key, item in target.items() if key in keep or _safety_key(key)}
    if target is value:
        return {**chosen, "fields_omitted": omitted}
    return {**value, "result": chosen, "fields_omitted": omitted}


def _shape_job(value: dict[str, Any], shape: dict[str, Any]) -> dict[str, Any]:
    """Compact native job reply (default): no envelope bookkeeping or empty keys, a next-step hint on known
    errors, only `fields` of the result when given. verbose keeps the full job, exactly as `etch call` prints it."""
    if not shape.get("verbose"):
        kept = {key: item for key, item in value.items()
                if key not in _JOB_NOISE and not (item is None or (key in ("warnings", "progress") and not item))}
        dropped = sorted(key for key in value if key not in kept and value[key] not in (None, [], {}, ""))
        value = {**kept, **({"omitted": dropped, "more": "verbose=true"} if dropped else {})}
    value = etch_errors.annotate(value, name=str(shape.get("name") or ""))     # + the shared hint (CLI twin)
    fields = list(shape.get("fields") or [])
    if not shape.get("verbose") and isinstance(value.get("result"), dict):
        # Big multi-row reads come back columnar, locators only when fields names them (etch_paging.COLUMNAR).
        result, converted = etch_paging.columnar(value["result"], str(shape.get("name") or ""), fields)
        if converted:
            value = {**value, "result": result}
            if any(name in etch_paging.LOCATOR_KEYS for name in fields):
                fields += converted
    if fields:
        value = _select_fields(value, fields)
    return value


def _user_command(kind: str, name: str, params: dict[str, Any]) -> str:
    """The command the user runs for a call MCP refuses to make (a design-file write)."""
    if kind == "verb":
        try:
            return etch_mcp_catalog.human_command(name, params)
        except ValueError:
            pass
    return f"etch call {name} --params-file <params.json>"


_DAILY_BRIDGE_LOCK = threading.RLock()


class McpServer:
    def __init__(self, bridge: ManagedBridge, daily_bridge_factory: Callable[[], Any] | None = None, *,
                 profile: str = "hybrid", cli_args: list[str] | None = None):
        if profile not in PROFILES:
            raise etch_daily.InputError("ARGUMENT_INVALID", f"MCP profile must be one of {', '.join(PROFILES)}")
        self.bridge = _LiveGuard(bridge)
        self._daily_bridge_factory = daily_bridge_factory
        self._daily_bridge: Any = None
        self.profile = profile
        #: Global `etch` options the server was started with (--url/--token-file) for client verbs.
        self.cli_args = list(cli_args or [])
        #: Calls that answered with a running handle; etch_job/etch_cancel find them by id.
        self.pending = etch_async.PendingCalls()
        #: etch_code REPL sessions (built on the first etch_code call); every non-read job clears them.
        self._code_sessions: Any = None
        _watch_writes(bridge, self._job_submitted)

    @property
    def daily_bridge(self) -> Any:
        """The daily tools' client; built lazily so host-only tools work without host credentials."""
        with _DAILY_BRIDGE_LOCK:   # etch_api.gather calls arrive on several threads
            if self._daily_bridge is None:
                etch_snapshot.refuse_live(None, "building the daily host client")
                self._daily_bridge = self._daily_bridge_factory() if self._daily_bridge_factory else self.bridge
                if self._daily_bridge is not self.bridge:
                    _watch_writes(self._daily_bridge, self._job_submitted)
        return self._daily_bridge

    def handle(self, message: dict[str, Any]) -> dict[str, Any] | None:
        if message.get("jsonrpc") != "2.0":
            return self._error(message.get("id"), -32600, "Invalid JSON-RPC request")
        method = message.get("method")
        if method in {"notifications/initialized", "notifications/cancelled"}:
            return None
        if "id" not in message:
            return None
        request_id = message["id"]
        try:
            if method == "initialize":
                requested=(message.get("params") or {}).get("protocolVersion")
                version=requested if requested in {"2025-11-25", "2025-06-18"} else PROTOCOL_VERSION
                result={"protocolVersion": version, "capabilities": {"tools": {"listChanged": False}, "resources": {"subscribe": False, "listChanged": False}}, "serverInfo": {"name": "etch", "title": "etch", "version": SERVER_VERSION}, "instructions": INSTRUCTIONS}
            elif method == "ping": result={}
            elif method == "tools/list": result={"tools": self.listed_tools()}
            elif method == "tools/call": result=self._call_tool_waiting(message.get("params") or {})
            elif method == "resources/list": result={"resources": RESOURCES}
            elif method == "resources/read": result=self._read_resource(message.get("params") or {})
            elif method == "prompts/list": result={"prompts": []}
            else: return self._error(request_id, -32601, f"Method not found: {method}")
            return {"jsonrpc": "2.0", "id": request_id, "result": result}
        except etch_snapshot.SnapshotError as exc:
            return self._error(request_id, -32000, f"{exc.code}: {exc}")
        except (KeyError, TypeError, ValueError) as exc:
            return self._error(request_id, -32602, f"Invalid params: {exc}")
        except Exception as exc:
            return self._error(request_id, -32603, str(exc))

    def listed_tools(self) -> list[dict[str, Any]]:
        """The profile's tools; read-only access hides every tool whose declared effect writes."""
        tools = PROFILES[self.profile]
        if etch_mcp_catalog.access_mode() != "read-only":
            return tools
        return [tool for tool in tools if etch_mcp_catalog.caps.TOOLS[tool["name"]]["effect"] in ("read", "write-artifact")]

    def _call_tool(self, params: dict[str, Any], *, internal: bool = False) -> dict[str, Any]:
        name=params.get("name");arguments=params.get("arguments") or {}
        if not internal and name in {tool["name"] for tool in PROFILES[self.profile]} \
                and name not in {tool["name"] for tool in self.listed_tools()}:
            return _refused(etch_mcp_catalog.Refusal("READ_ONLY", f"{name} can change documents, files or host state; "
                                                     "MCP access is read-only (the user's setting: `etch mcp access`)"))
        if not internal and name not in {tool["name"] for tool in PROFILES[self.profile]}:
            # Unlisted names are reached through etch_exec (same policy checks), never by a direct call.
            raise KeyError(f"unknown tool {name}" + (" (hybrid profile: find it with etch_search and run it with "
                                                     "etch_exec)" if self.profile.startswith("hybrid") else ""))
        if name in ("etch_exec_read", "etch_exec", "etch_search", "etch_describe"):
            try:
                if name in ("etch_exec_read", "etch_exec"):
                    return self._exec(arguments, read_only=name == "etch_exec_read")
                if name == "etch_search":
                    return _text_result(search_reply(arguments))
                return _text_result(describe_reply(arguments, self.listed_tools()))
            except etch_mcp_catalog.PolicyRefusal as exc:
                return _refused(exc)
            except (KeyError, TypeError, ValueError) as exc:
                message = str(exc.args[0]) if exc.args else str(exc)
                return _text_result(etch_errors.annotate({"error": {"code": "INVALID_PARAMS", "message": message}, "exit_code": 2},
                                                         name=str(arguments.get("name") or arguments.get("action") or "")),
                                    failed=True)
        if not isinstance(arguments, dict):
            raise etch_daily.InputError("ARGUMENT_INVALID", "arguments must be an object")
        tool = next((tool for tool in PROFILES["all" if internal else self.profile] if tool["name"] == name), None)
        unknown = sorted(set(arguments) - set(((tool or {}).get("inputSchema") or {}).get("properties") or {}))
        if tool is not None and unknown:   # the listed schema of this profile is the tool's declared surface
            read = " is read-only and" if (tool.get("annotations") or {}).get("readOnlyHint") else ""
            accepted = ", ".join(sorted((tool.get("inputSchema") or {}).get("properties") or {}))
            return _refused(etch_mcp_catalog.Refusal("UNDECLARED", f"{name}{read} takes only its listed arguments; "
                                                     f"not: {', '.join(unknown)}; accepted: {accepted}"))
        decision = etch_mcp_catalog.authorize(etch_mcp_catalog.Call("tool", str(name), arguments))
        if isinstance(decision, etch_mcp_catalog.Refusal):
            return _refused(decision)
        arguments = decision.params      # risk-row rule (restricted) or read-only artifact folder applied
        if name == "etch_code":
            return self._code(arguments)
        route=DAILY_ROUTES.get(name)
        if route is not None and route[0](arguments):
            return self._call_daily(route[1], arguments)
        handlers = self._host_handlers(arguments)
        if name not in handlers:
            raise KeyError(f"unknown tool {name}")
        try:
            value = handlers[name]()
            return value.result if isinstance(value, _FinalReply) else _text_result(value)
        except etch_mcp_catalog.PolicyRefusal as exc:
            return _refused(exc)
        except etch_daily.InputError as exc:
            return _refusal_result(exc.code, str(exc))
        except ManagedBridgeError as exc:
            return _text_result({"status": exc.status, **exc.payload}, failed=True)

    def _call_tool_waiting(self, params: dict[str, Any]) -> dict[str, Any]:
        """tools/call: run the call on a worker thread; still running after wait_seconds (default 25, every tool
        accepts it) -> the running handle, the call goes on and etch_job returns its own reply later."""
        name = params.get("name")
        arguments = params.get("arguments")
        if not isinstance(arguments, dict) or name in _NO_HANDLE or (
                name in ("etch_exec", "etch_exec_read") and arguments.get("name") in _NO_HANDLE):
            return self._call_tool(params)
        arguments = dict(arguments)
        try:
            wait = etch_async.wait_seconds(arguments.pop("wait_seconds", None))
        except ValueError as exc:
            return _refusal_result("ARGUMENT_INVALID", str(exc))
        inner = dict(params, arguments=arguments)
        call, finished = self.pending.run(lambda: self._call_tool(inner), wait, name=str(name))
        if finished:
            return call.result()
        return _text_result(self._running(call))

    def _running(self, call: etch_async.PendingCall) -> dict[str, Any]:
        job = None
        if call.host_ids:
            try:
                job = self.bridge.get_job(call.host_ids[-1], compact=True)
            except Exception:   # noqa: BLE001  (progress is optional; the handle stands without it)
                job = None
        handle_id = call.handle_id
        return etch_async.running_handle(handle_id, job, elapsed_s=call.elapsed(),
                                         next_hint=f"etch_job job_id={handle_id} wait_seconds=25")

    def _job_tool(self, arguments: dict[str, Any]) -> Any:
        """etch_job: a call behind a running handle (its own final reply, or the handle again), else a host job
        (wait_seconds 0: as it is now; else waits up to that long for the end)."""
        job_id = str(arguments["job_id"])
        wait = etch_async.wait_seconds(arguments.get("wait_seconds"), default=0)
        call = self.pending.get(job_id)
        if call is not None:
            if call.done.wait(wait):
                try:
                    return _FinalReply(call.result())
                except Exception as exc:   # noqa: BLE001  (the call's own exception, as a failed reply)
                    code = getattr(exc, "code", None)
                    return _FinalReply(_text_result({"error": {"code": code if isinstance(code, str) and code else
                                                               type(exc).__name__.upper(), "message": str(exc)},
                                                     "exit_code": 2}, failed=True))
            return self._running(call)
        if wait <= 0:
            return self.bridge.get_job(job_id)
        if etch_snapshot.handle_from(None):
            return self.bridge.wait_job(job_id)          # refused: a snapshot is selected
        started = time.monotonic()
        try:
            return dataclasses.replace(_unguarded(self.bridge), wait_timeout_s=wait, on_poll=None).wait_job(job_id)
        except JobWaitTimeout as exc:
            return etch_async.running_handle(job_id, exc.job, elapsed_s=time.monotonic() - started,
                                             next_hint=f"etch_job job_id={job_id} wait_seconds=25")

    def _cancel_tool(self, arguments: dict[str, Any]) -> Any:
        """etch_cancel: the host cancels a queued job only (nothing ran yet: the one safe cancel point); a running
        native call fails closed on the host. A call behind a handle without a host job cannot be cancelled."""
        job_id = str(arguments["job_id"])
        call = self.pending.get(job_id)
        if call is None:
            return self.bridge.cancel_job(job_id)
        if call.done.is_set():
            raise etch_daily.InputError("JOB_NOT_CANCELLABLE", f"job {job_id} has finished; read its reply with etch_job")
        if not call.host_ids:
            raise etch_daily.InputError("JOB_NOT_CANCELLABLE", f"job {job_id} ({call.name}) has no host job to cancel "
                                        "(a client-side step is running); wait for it with etch_job")
        return self.bridge.cancel_job(call.host_ids[-1])

    def _host_handlers(self, arguments: dict[str, Any]) -> dict[str, Callable[[], Any]]:
        """Handlers of the hand-written tools; MCP (_call_tool) and `etch host` (run_host_tool) share them."""
        def compile_release():
            from .library_release import compile_manifest
            from .library_state import dump
            result=compile_manifest(json.loads(Path(arguments["draft"]).read_text(encoding="utf-8-sig")));dump(arguments["output"],result);return result
        def apply_release():
            from .library_release import execute
            from .library_state import load
            return execute(load(arguments["manifest"]),self.bridge.call_job,journal_path=Path(arguments["journal"]))
        return {
            "etch_health": self.bridge.health,
            "etch_profile": lambda: self.bridge.profile_status(top=int(arguments.get("top") or 30), jobs=arguments.get("job") or None),
            "etch_profile_control": lambda: (self.bridge.profile_start(scope=arguments.get("scope"), max_events=arguments.get("max_events"),
                                                                       include_details=bool(arguments.get("include_details")))
                                             if arguments["op"] == "start" else self.bridge.profile_stop() if arguments["op"] == "stop"
                                             else self.bridge.profile_clear()),
            "etch_status": lambda: _etch_status(arguments),
            "etch_convergence_plan": lambda: self.bridge.call("project.convergence.plan", {key: value for key, value in arguments.items() if value is not None}),
            "etch_convergence_apply": lambda: self.bridge.call("project.convergence.apply", {key: value for key, value in arguments.items() if value is not None}),
            "etch_capabilities": self.bridge.capabilities,
            "etch_activity": self.bridge.activity,
            "etch_wait_idle": lambda: self.bridge.wait_idle(timeout_ms=arguments.get("timeout_ms",30000),stable_ms=arguments.get("stable_ms",250)),
            "etch_recovery": self.bridge.recovery,
            "etch_submit": lambda: self.bridge.submit(arguments["action"],arguments.get("params"),idempotency_key=arguments.get("idempotency_key")),
            "etch_job": lambda: self._job_tool(arguments),
            "etch_cancel": lambda: self._cancel_tool(arguments),
            "etch_replay": lambda: self._guarded_replay(arguments),
            "etch_artifacts": lambda: self.bridge.job_artifacts(arguments["job_id"]),
            "etch_download_artifact": lambda: self.bridge.download_job_artifact(arguments["job_id"],arguments["artifact_id"],Path(arguments["destination"])),
            "etch_upload_artifact": lambda: self.bridge.upload_artifact(Path(arguments["source"]),arguments["native_path"],overwrite=arguments.get("overwrite",False),expected_current_sha256=arguments.get("expected_current_sha256")),
            "etch_stage_library_bundle": lambda: self.bridge.stage_library_bundle(Path(arguments["bundle"]),arguments["native_bundle_path"],arguments["native_asset_directory"],asset_directory=Path(arguments["asset_directory"]) if arguments.get("asset_directory") else None,overwrite=arguments.get("overwrite",False)),
            "etch_capture_ui": lambda: self.bridge.capture_ui(Path(arguments["destination"]),target=arguments.get("target","window"),width=arguments.get("width",1920),height=arguments.get("height",1200)),
            "etch_render": lambda: self.bridge.render_library(arguments["path"],arguments["output_directory"],**arguments.get("options",{})),
            "etch_pull": lambda: etch_errors.with_next(_etch_pull(self.bridge, arguments), "pull"),
            "etch_check": lambda: _etch_check(self.bridge, arguments),
            "etch_digest": lambda: _offline_report(lambda: _etch_digest(arguments)),
            "etch_query": lambda: _offline_report(lambda: _etch_query(arguments)),
            "etch_actions": lambda: etch_actions.listing(arguments.get("filter"), family=arguments.get("family"), read_only=bool(arguments.get("read_only"))),
            "etch_design_review_queue": lambda: _offline_report(lambda: _etch_design_review_queue(arguments)),
            "etch_plan_copper": lambda: _offline_report(lambda: _etch_plan_copper(arguments)),
            "etch_copper_check": lambda: _offline_report(lambda: _etch_copper_check(arguments)),
            "etch_copper_fanout": lambda: _offline_report(lambda: _etch_copper_fanout(arguments)),
            "etch_copper_preview": lambda: _offline_report(lambda: _etch_copper_preview(arguments)),
            "etch_apply_copper": lambda: _etch_apply_copper(self.bridge, arguments),
            "etch_restore_copper": lambda: _etch_restore_copper(self.bridge, arguments),
            "etch_rollback_copper": lambda: _etch_rollback_copper(self.bridge, arguments),
            "etch_cross_probe": lambda: self.bridge.call("design.cross_probe.inspect", _host_paths(
                {key: value for key, value in arguments.items() if value is not None}, "project_path", "pcb_path")),
            "etch_process_policy_inspect": lambda: self.bridge.call("system.process_policy.inspect", arguments),
            "etch_import": lambda: self.bridge.import_library_state(arguments["path"],arguments["desired_bundle_path"],arguments["state_path"],arguments["adoption_report_path"],**arguments.get("options",{})),
            "etch_adopt": lambda: self.bridge.import_library_state(arguments["path"],arguments["desired_bundle_path"],arguments["state_path"],arguments["adoption_report_path"],**arguments.get("options",{})),
            "etch_plan": lambda: etch_errors.with_next(_etch_plan(self.bridge, arguments), "plan"),
            "etch_review": lambda: etch_errors.with_next(_etch_review(self.bridge, arguments), "review"),
            "etch_review_plan": lambda: _etch_review_plan(self.bridge, arguments),
            "etch_approve": lambda: self.bridge.call("plan.approve", {key: value for key, value in arguments.items() if value is not None}),
            "etch_attribution": lambda: self.bridge.call("plan.attribution.query", {"receipt_path": arguments["receipt_path"]}),
            "etch_reject": lambda: self.bridge.call("plan.reject", {key: value for key, value in arguments.items() if value is not None}),
            "etch_apply": lambda: _etch_apply(self.bridge, arguments),
            "etch_converge": lambda: self.bridge.converge_library_state(arguments["path"],arguments["desired_bundle_path"],**arguments.get("options",{})),
            "etch_recover": lambda: self.bridge.recover_library_state(arguments["path"],mode=arguments.get("mode","inspect")),
            "etch_capture_generator": lambda: self.bridge.capture_library_generator(arguments["path"],arguments["bundle_path"],arguments["inputs"],**arguments.get("options",{})),
            "etch_release": compile_release,
            "etch_apply_release": apply_release,
        }

    def run_host_tool(self, name: str, arguments: dict[str, Any]) -> Any:
        """`etch host <tool>`: one raw host tool with the MCP tool's exact parameters (its CLI twin). The CLI user
        is the person, so the MCP access mode does not apply; unknown or missing arguments fail as over MCP."""
        tool = next((tool for tool in PROFILES["all"] if tool["name"] == name), None)
        if tool is None or name not in etch_mcp_catalog.RAW_TOOLS:
            raise etch_daily.InputError("ARGUMENT_INVALID", f"unknown host tool {name}")
        schema = tool.get("inputSchema") or {}
        unknown = sorted(set(arguments) - set(schema.get("properties") or {}))
        missing = sorted(set(schema.get("required") or []) - set(arguments))
        if unknown or missing:
            raise etch_daily.InputError("ARGUMENT_INVALID", f"{name}: unknown {', '.join(unknown) or '-'}; missing "
                                        f"{', '.join(missing) or '-'}; accepted: {', '.join(sorted(schema.get('properties') or {}))}")
        return self._host_handlers(arguments)[name]()

    def _guarded_replay(self, arguments: dict[str, Any]) -> Any:
        """A replay re-runs the journal's action: the same authorize as submitting it."""
        job = self.bridge.get_job(arguments["job_id"]) or {}
        etch_mcp_catalog.enforce(etch_mcp_catalog.Call("action", str(job.get("action")), job.get("params") or {}))
        return self.bridge.replay_job(arguments["job_id"], idempotency_key=arguments["idempotency_key"])

    def _job_submitted(self, action: str, _params: dict[str, Any]) -> None:
        """ManagedBridge.before_submit: a job whose declared effect is not "read" (or that has no declaration) may
        change the design, so every etch_code session drops its kept state (the next run says cleared: write), and
        so do the `etch run --session` files (this hook replaces the one configured_bridge set)."""
        from . import etch_code
        etch_code.clear_sessions_on_write(action)
        if self._code_sessions is None:
            return
        decl = etch_mcp_catalog.declaration("action", action)
        if decl is None or decl.get("effect") != "read":
            self._code_sessions.clear_all("write")

    def _code_fingerprint(self) -> str | None:
        """sha256 of the workspace.inspect reply (open projects/documents and their counts), volatile keys dropped."""
        from . import etch_code
        return etch_code.workspace_fingerprint(self.bridge.call("workspace.inspect", {}))

    def _code(self, arguments: dict[str, Any]) -> dict[str, Any]:
        """etch_code: run the script read-only; every proxied call passes the guard in read-only mode (wall 1, whatever
        the user's access setting), the sandbox host's own effect check (wall 2) and then etch_exec_read's route."""
        from . import etch_code

        def call_host(action: str, params: dict[str, Any]) -> Any:
            # canonical names/params map to the wire call first (as etch_exec_read does); the guard sees wire names
            wire, params, _notices = etch_naming.resolve(action, params)
            decision = etch_mcp_catalog.authorize(etch_mcp_catalog.Call(etch_mcp_catalog.kind_of(wire) or "action",
                                                                        wire, params), "read-only",
                                                  read_only_route=True)
            if isinstance(decision, etch_mcp_catalog.Refusal):
                raise etch_code.CodeCallRefused(decision.code, decision.message)
            token = _CODE_HOST_CALL.set(True)
            try:
                return _code_reply(self._exec({"name": wire, "params": decision.params}, read_only=True))
            finally:
                _CODE_HOST_CALL.reset(token)

        if getattr(self, "_code_pool", None) is None:
            # started on the first etch_code call (a server that never runs code keeps no runner); closed at exit
            self._code_pool = etch_code.RunnerPool()
            atexit.register(self._code_pool.close)
        if self._code_sessions is None:
            self._code_sessions = etch_code.CodeSessions()
        envelope = etch_code.run_script(arguments.get("script"), call_host=call_host,
                                        max_calls=etch_code.DEFAULT_MAX_CALLS if arguments.get("max_calls") is None
                                        else arguments["max_calls"], pool=self._code_pool,
                                        sessions=self._code_sessions, session=arguments.get("session"),
                                        fingerprint=self._code_fingerprint,
                                        fingerprint_mode=arguments.get("fingerprint") or "workspace",
                                        skills=etch_code.CodeSkills(etch_code.skills_dir()))
        return _text_result(envelope, failed=not envelope.get("ok"))

    def _exec(self, arguments: dict[str, Any], *, read_only: bool) -> dict[str, Any]:
        """etch_exec_read / etch_exec: authorize the name first (test.host -> TEST_ONLY, unknown -> UNDECLARED,
        non-object params -> INVALID, all with the guard's own codes), then look it up and run it on its own path."""
        params = arguments.get("params")
        params = {} if params is None else params
        # a canonical name/param maps to the plugin's wire name first: policy and the call see wire names only
        name, params, notices = etch_naming.resolve(str(arguments.get("name") or ""), params)
        kind = etch_mcp_catalog.kind_of(name)
        if kind is None and not name.startswith("test.host."):
            etch_mcp_catalog.lookup(name, PROFILES["all"])          # UNDECLARED, with close names as hints
        decision = etch_mcp_catalog.authorize(etch_mcp_catalog.Call(kind or "action", name, params),
                                              read_only_route=read_only)
        if isinstance(decision, etch_mcp_catalog.Refusal):
            if decision.code == "DESIGN_FILE" and not decision.command:
                decision = etch_mcp_catalog.Refusal(decision.code, decision.message + (
                    "; the user can run command" if kind == "verb" else
                    "; the user can run command after you write params to that JSON file"),
                    _user_command(kind or "action", name, params))
            return _refused(decision)
        params = decision.params
        entry = etch_mcp_catalog.lookup(name, PROFILES["all"])
        key = arguments.get("idempotency_key")
        shape = {"verbose": bool(arguments.get("verbose")), "fields": _strings(arguments.get("fields")), "name": name}
        if entry["kind"] == "action":
            return self._call_daily(_daily_call, {"action": name, "params": params, "idempotency_key": key,
                                                  "warnings": notices}, shape=shape)
        if key:
            raise etch_daily.InputError("ARGUMENT_INVALID", "idempotency_key applies to native actions; verbs and raw tools key their own jobs")
        if entry["kind"] == "tool":
            result = self._call_tool({"name": name, "arguments": params}, internal=True)
            ignored = [key for key in ("fields", "verbose") if arguments.get(key)]
            if ignored:
                try:
                    reply = json.loads(result["content"][0]["text"])
                    reply["ignored"] = f"{', '.join(ignored)}: raw host tools reply in full"
                    result["content"][0]["text"] = json.dumps(reply, separators=(",", ":"), default=str, ensure_ascii=False)
                except (KeyError, IndexError, TypeError, ValueError):
                    pass
            return result
        argv = [*self.cli_args, *etch_mcp_catalog.command_words(name), *etch_mcp_catalog.verb_argv(name, params)]
        token = _READ_ONLY_RUN.set(read_only)
        try:
            code, out, err = run_cli(argv)
        finally:
            _READ_ONLY_RUN.reset(token)
        value = etch_errors.annotate(_cli_result(code, out, err), name=name)
        if name == "apply" and isinstance(value, dict):      # first: the approval prompt is never shaped away
            value = etch_mcp_catalog.risk_stop(value, params.get("path"),
                                               params.get("desired_positional") or params.get("desired"))
        if not shape["verbose"] and isinstance(value, dict):
            value = _compact_verb(value)
        if shape["fields"] and isinstance(value, dict):
            value = _select_fields(value, shape["fields"])
        images = _preview_images(value) if name == "model preview" and code == 0 else []
        return _text_result(value, failed=code not in (0, 1, 3), images=images)

    def _call_daily(self, handler: Callable[[Any, dict[str, Any], Log], dict[str, Any]],
                    arguments: dict[str, Any], *, shape: dict[str, Any] | None = None) -> dict[str, Any]:
        log: list[str] = []
        bridge = None
        warnings: list[str] = []
        try:
            if handler is _daily_describe_warning or (handler in SNAPSHOT_READERS and _snapshot_handle(arguments)) or (
                    handler is _daily_spatial and str(arguments.get("source") or "").lower().endswith(".json")):
                value, failed = handler(None, arguments, log.append), False   # offline: no host client is built
            else:
                etch_snapshot.refuse_live(None, f"the MCP tool {getattr(handler, '__name__', 'tool')}")
                bridge = self.daily_bridge
                with etch_async.collect_warnings() as warnings:   # this call's host warnings only
                    value, failed = handler(bridge, arguments, log.append), False
        except (ManagedBridgeError, ValueError, RuntimeError, OSError) as exc:
            value, failed = _daily_error(exc, bridge), True
        if shape is not None and isinstance(value, dict):
            value = _shape_job(value, shape)
        if not (shape or {}).get("verbose"):
            log = [line for line in log if not _progress_line(line)]
        if log:
            value["log"] = log[-_LIST_LIMIT:]
        if warnings and isinstance(value, dict):
            # Host job warnings extend the tool's own warnings (snapshot/partial-export notes), never replace them.
            own = list(value.get("warnings") or [])
            value["warnings"] = own + [warning for warning in warnings if warning not in own]
        return _text_result(value, failed=failed)

    def _read_resource(self, params: dict[str, Any]) -> dict[str, Any]:
        uri=params["uri"]
        readers={"etch://capabilities":self.bridge.capabilities,"etch://activity":self.bridge.activity,"etch://recovery":self.bridge.recovery}
        if uri not in readers: raise KeyError(f"unknown resource {uri}")
        text=json.dumps(readers[uri](),indent=2,default=str)
        return {"contents": [{"uri": uri, "mimeType": "application/json", "text": text}]}

    @staticmethod
    def _error(request_id: Any, code: int, message: str) -> dict[str, Any]:
        return {"jsonrpc": "2.0", "id": request_id, "error": {"code": code, "message": message}}


#: Token of the raw client when no credentials are configured: host-only tools (offline etch_status, the
#: catalog) keep working; native calls fail authentication.
OFFLINE_TOKEN = "etch-status-offline-no-native-token"


#: Tools that never answer with a handle: they are quick, or they are the ones that follow handles.
_NO_HANDLE = frozenset({"etch_job", "etch_cancel", "etch_search", "etch_describe"})


class _FinalReply:
    """A ready MCP tool result (a finished call's own reply) that the dispatcher passes through unchanged."""

    def __init__(self, result: dict[str, Any]):
        self.result = result


def _unguarded(bridge: Any) -> Any:
    return object.__getattribute__(bridge, "_bridge") if isinstance(bridge, _LiveGuard) else bridge


def raw_bridge(url: str, *, url_explicit: bool, token_file: str | None) -> ManagedBridge:
    """The raw tools' client, configured exactly like the daily one (etch config or ETCH_*: url, token, signing
    secret, CA, instance; local mode: the plugin's server.json) in local AND remote mode, but with the raw
    tools' semantics: no automatic idempotency keys, full polls, the legacy wait. Without credentials it is
    an unauthenticated client so host-only tools still work."""
    try:
        timeout = float(env_get("ETCH_TIMEOUT", "240"))
    except ValueError:
        timeout = 240.0
    namespace = argparse.Namespace(url=url, url_explicit=url_explicit, token_file=token_file,
                                   config=env_get("ETCH_SERVER_CONFIG"), timeout=timeout)
    try:
        return etch_daily.configured_bridge(namespace, auto_idempotency=False, compact_poll=False,
                                            dialog_handler=None, wait_timeout_s=LEGACY_WAIT)
    except Exception:   # noqa: BLE001  (any config problem: start offline; the daily tools report it per call)
        return ManagedBridge(namespace.url, OFFLINE_TOKEN, timeout, env_get("ETCH_HMAC_SECRET") or None,
                             ca_file=env_get("ETCH_CA_FILE") or None)


def _code_reply(reply: dict[str, Any]) -> Any:
    """One proxied etch_code call's tool reply as the script's value; a refusal or error reply raises its code."""
    from .etch_code import CodeCallRefused
    try:
        value = json.loads(reply["content"][0]["text"])
    except (KeyError, IndexError, TypeError, ValueError):
        raise CodeCallRefused("CODE_HOST_ERROR", "the call returned no JSON reply") from None
    error = value.get("error") if isinstance(value, dict) else None
    if reply.get("isError") and isinstance(error, dict) and error.get("code"):
        raise CodeCallRefused(str(error["code"]), str(error.get("message") or ""))
    return value


#: Served when neither --profile/--all-tools nor ETCH_MCP_PROFILE chooses (H121: hybrid tools + etch_code).
DEFAULT_PROFILE = "hybrid+code"


def profile_from(argv_flag: bool, argv_profile: str | None = None) -> str:
    if argv_flag:
        return "all"
    wanted = (argv_profile or env_get("ETCH_MCP_PROFILE", "") or "").strip().lower()
    return wanted if wanted in PROFILES else DEFAULT_PROFILE


def main(argv: list[str] | None = None) -> int:
    from .etch_platform import configure_stdio
    configure_stdio((sys.stdin, sys.stdout), protocol=True)
    configure_stdio((sys.stderr,))
    parser=argparse.ArgumentParser(prog="etch-mcp")
    parser.add_argument("--url",default=env_get("ETCH_URL","http://127.0.0.1:8766"))
    parser.add_argument("--token-file",default=env_get("ETCH_TOKEN_FILE"))
    parser.add_argument("--all-tools",action="store_true",
                        help="list the full legacy tool set instead of the hybrid surface (also ETCH_MCP_PROFILE=all)")
    parser.add_argument("--profile",choices=sorted(PROFILES),default=None,
                        help="tool surface: hybrid+code (default: hybrid tools plus etch_code), hybrid (without "
                             "etch_code) or all (also ETCH_MCP_PROFILE)")
    effective_argv=list(argv) if argv is not None else sys.argv[1:]
    args=parser.parse_args(effective_argv)
    os.environ[etch_mcp_catalog.CONFINE_ENV]="1"      # in-process daily routes confine extra local files too
    os.environ["ETCH_CLIENT_KIND"]="mcp"              # the plugin's access log shows MCP requests (X-Etch-Client)
    url_given=any(item == "--url" or item.startswith("--url=") for item in effective_argv)
    url_explicit=url_given or env_has("ETCH_URL")
    bridge=raw_bridge(args.url, url_explicit=url_explicit, token_file=args.token_file)
    cli_args=(["--url", args.url] if url_given else []) + (
        ["--token-file", args.token_file] if args.token_file and not env_has("ETCH_TOKEN_FILE") else [])
    server=McpServer(bridge, daily_bridge_factory(args.url, url_explicit=url_explicit, token_file=args.token_file),
                     profile=profile_from(args.all_tools, args.profile), cli_args=cli_args)
    for line in sys.stdin:
        try:message=json.loads(line);response=server.handle(message)
        except Exception as exc:response={"jsonrpc":"2.0","id":None,"error":{"code":-32700,"message":f"Parse error: {exc}"}}
        if response is not None:
            sys.stdout.write(json.dumps(response,separators=(",",":"),default=str)+"\n");sys.stdout.flush()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

---
name: etch-core
description: Use etch to work with Altium Designer from the terminal or MCP - check health, see sync state, compile/ERC/DRC, render, view and export designs, pull and apply library changes. Use whenever a task touches Altium files (.PrjPcb, .SchDoc, .PcbDoc, .SchLib, .PcbLib) and etch is available.
---

# etch core

etch drives a running Altium Designer through its plugin. Altium does the CAD work; etch plans, applies
and reads back. The Windows PC running Altium is the *host*; where you run `etch` is the *client*.

## Start every session

1. `etch doctor` - every check with a fix hint. Stop and report if Altium or the plugin is not ready.
2. `etch status` - documents the plugin tracks and their state (`stale`, `queued`, `running`, `fresh`,
   `failed`, `self-write-suppressed` = etch's own write, nothing to do).

## Saves in Altium (export-on-save)

The user may be editing in Altium while you work. With export-on-save on (the default; `server.json`
`exportOnSave`, the **Export on save** checkbox in the **etch status** panel) a save there starts one
debounced background export (`queued` -> `running` -> `fresh`, or `failed` with an error; open libraries
are read in place and stay open; edited again before the export = **stale** with a reason). With
export-on-save off, a save only marks the document **stale** and the next `etch pull`/`etch apply` or
**Sync to etch** re-reads it. etch's own writes never trigger an export (`self-write-suppressed`).
Before you reason about a document the user just edited, check `etch status` and pull it again if it
is stale, queued or running.

## Daily verbs

```sh
etch check P.PrjPcb [--drc]             # compile/ERC (+ DRC) table; exit 3 on errors
etch render P.PrjPcb --all-sheets       # Altium's own renders -> ./etch-render/<stem>/
etch render L.PcbLib --only NAME        # one library item (--only is required for a SchLib)
etch export P.PrjPcb --out design.json  # parts, nets, placement, stackup, rules as JSON
etch view part U1 P.PrjPcb              # also: view net NAME, view near U1 P.PrjPcb --within 5mm, view parts|netlist
etch pull L.PcbLib                      # library -> L.observed.json (+ .assets/) to edit
etch apply L.PcbLib desired.json --dry-run   # diff + electrical-risk table; then without --dry-run
etch find B.PcbDoc "InNet('GND') and IsPad"  # Altium query language, read-only
etch actions <substring> --read-only    # find an action; then: etch describe <action>, etch call <action> --params '{}'
```

Prefer the CLI when you have a shell. Over MCP the daily verbs are direct tools (`etch_status`, `etch_pull`,
`etch_apply`, `etch_check`, `etch_render`, `etch_find`, `etch_show`, `etch_plan`, `etch_review`); every other
verb or action: `etch_search` -> `etch_describe` -> `etch_exec_read` (read-only) or `etch_exec` (mutating).
Pass absolute paths to MCP tools.

## Rules

- Read before you write: `--dry-run` first, show the user the diff and risk rows, then apply.
- Exit 3 means "stopped on purpose" (findings, conflict, protected deletion): report it, do not force.
- Do not edit Altium binary files yourself; change them only through `etch apply` or an action.
- Look at renders only when a picture decides something; prefer JSON views (`etch view`).
- Long jobs: `--detach` then `etch job <id> --wait`. Ctrl-C cancels a queued job only.
- A blocking Altium dialog shows up in `etch doctor`; `etch dialog status | dismiss` handles it.

Related skills: etch-library (new parts), etch-model-alignment (3D models), etch-review (design review).

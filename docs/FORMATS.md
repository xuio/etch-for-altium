# File formats: which ones are public, and one set of units and names

etch writes several JSON formats. These are the ones you read or edit; the rest are internal (receipts,
ledgers, registries, release gates) and may change without notice.

| Format | Written by | You | Reference |
|---|---|---|---|
| Library bundle `org.etch.library-bundle` 1.0.0 | `etch pull L.PcbLib` / `L.SchLib` | edit, `etch apply` | [LIBRARY-IR.md](LIBRARY-IR.md) |
| Board setup `org.etch.board-setup` (`<PcbDoc>.board-setup.json`) | `etch board pull` | edit, `etch board apply` (an absent section is left alone, `[]` removes what etch may remove; Altium default rules go only when named under `remove_rules` (an absent name is a no-op, the last rule of a kind Altium re-creates is refused); `BOARD_RULE_KEPT_NATIVE`) | [CLI-REFERENCE.md](CLI-REFERENCE.md) (`etch board`) |
| Board project file `board.json` | you | write, `etch project complete` | [CLI-REFERENCE.md](CLI-REFERENCE.md) (`etch project`) |
| Project scaffold `org.etch.project-scaffold` 1.0.0 | you | write, `project.scaffold.plan` | `schemas/project-scaffold.schema.json` |
| Design export `org.etch.design-export` 1.4.0, diff `org.etch.design-diff` 1.5.0 | `etch export`, `etch view`, `etch diff` | read | [CLI-REFERENCE.md](CLI-REFERENCE.md) (`etch export`) |
| `etch check`, `etch eco`, `etch sync` JSON (`--json`) | those commands | read | [CLI-REFERENCE.md](CLI-REFERENCE.md) |
| PCB pull: `pcb-resource` 2.0.0, `pcb-route-geometry` 2.0.0 | `etch pull X.PcbDoc` (host folder `pcb-ir/`) | read; edit for `etch release plan` | [MANAGED-API.md](MANAGED-API.md) |
| Schematic pull: `schematic-bundle` 1.0.0 | `etch pull X.SchDoc` | read; edit for `etch release plan` | [MANAGED-API.md](MANAGED-API.md) |

The PCB and schematic pulls are the public pull/apply formats for documents. They are an advanced,
host-side path, and they are written in Altium's full form for now (integers in Altium's internal unit or
nanometres). The desired-state graph `org.etch.desired-state` 1.0.0 (`pcb-ir.schema.json`,
`schematic-ir.schema.json`, nm and µdeg, resource key `type`) is the multi-board/API graph described in
[DESIRED-STATE.md](DESIRED-STATE.md); `etch pull` does not write it, despite the host folder name `pcb-ir/`.

## Units

| Where | Written | Accepted on input |
|---|---|---|
| Editable files, PCB side (footprints, board setup, `board.json`) | `"0.3mm"`: the shortest mm decimal that is exactly Altium's value | `mm`, `mil`, `in` (`"12mil"`, `"0.1in"`); a bare number is refused in board setup and library bundles (`BARE_LENGTH`) and read as mm elsewhere; the integer fields whose name states the unit (`*_internal`/`*_coord` Altium coordinates, `*_nm`) |
| Editable files, schematic side (symbols, scaffold sheets) | `"200mil"` (Altium's schematic grid) | the same as above |
| Read-only reports (`etch export`, `view`, `diff`, `check`) | plain numbers with the unit in the name: `_mm` on the board, `_mil` for schematic sheet positions | — |
| Angles | degrees (`"90"` in the library bundle, `rotation_deg` numbers in reports) | numbers or strings |
| Dielectric constant | `dielectric_constant: 4.2` | `dielectric_constant_ppm: 4200000` (older files) |
| Impedance | ohms as plain numbers (`target_ohms: 50`) | — |

PCB coordinates in the PCB pull are absolute (Altium's API frame). `etch export`, MCAD and
`etch render --region` use the board origin.

## Names

etch uses Altium's own names and concepts; other spellings are accepted on input wherever they used to be
written.

| Concept | Written | Also accepted |
|---|---|---|
| Layer | Altium's UI name: `Top Layer`, `Top Overlay`, `Multi-Layer`, `Mechanical 15`; a board writes its own (possibly renamed) layer names | the layer ID spelling `TopLayer`, `TopOverlay`, `MultiLayer`, `Mechanical15` |
| Pin | `R1-1` (as in Altium's netlists and DRC messages) | `R1.1` |
| Rule kind | Altium's kind without `eRule_`: `Clearance`, `MaxMinHoleSize`, `MaxMinWidth` | `eRule_Clearance`, the older `clearance`, `max-min-hole-size` |
| Dielectric | `thickness`, `dielectric_constant` (Layer Stack Manager) | `height_nm`, `dielectric_constant_ppm` |
| Copper | `copper_thickness` (`copper_thickness_mm` in reports) | `copper_thickness_nm` |
| Drill pair layers | `start_layer`, `stop_layer` | — |
| ECO/sync difference kind | `ExtraComponent` (no `eDifference_` prefix) | `eDifference_ExtraComponent` (`etch eco --deny-kind`) |
| Message level | `severity` | — |
| Point | `[x, y]` | — |
| Library enums | the names Altium's UI shows (`180 Degrees`, `Passive`) | the Altium number |

Every hashed file keeps its hash over the full (expanded) form, so the readable spellings above never change
a content hash or a plan.

## Project state file

`<project dir>/.etch/state.json` (see [DESIRED-STATE.md](DESIRED-STATE.md#project-state-file)) is one JSON object:
`schema` (`org.etch.project-state`), `version` (`1.1.0` since the `board-rule` rows; etch reads `1.0.0` and `1.1.0`
and always writes `1.1.0`; an older etch refuses a `1.1.0` file with `PROJECT_STATE_INVALID`, so update the CLI and
the host plugin together), `serial`, `resources` (rows sorted by `address`) and `content_hash`
(`sha256:` over the object without `content_hash`). It is written in canonical form (sorted keys, no spaces, UTF-8,
one trailing newline) through a temporary file; the Python CLI and the Windows host write the same bytes for the same
state, and a reader takes the hash from the file.

| Row `resource_type` | Written by | Meaning |
|---|---|---|
| `layer-stack`, `room`, `polygon` | `design.pcb.apply`, `etch board place --pours` | the board object etch manages (native id, name, last-applied spec or fingerprint) |
| `board-rule` | `etch board apply` | a design rule etch created on that PcbDoc: `name`, `kind`, `pcb` (PcbDoc base name, lower case: two same-named PcbDocs in different folders share rows), `fingerprint` (kind + scopes); address `board-rule/<pcb>/<name>`; names compare case-insensitively |

`etch board apply` removes a rule that is missing from the board-setup file only when a `board-rule` row records
it or the file names it under `remove_rules`; every other rule is native or user-made and stays
(`BOARD_RULE_KEPT_NATIVE`). A recorded rule renamed, re-kinded or re-scoped by hand is kept as a user rule
(`BOARD_RULE_DRIFT`). Every non-dry `apply` drops rows whose rule is gone; `etch board pull` stays read-only. Its
summary reports the new `state_hash` when the rows changed; when the rules were written but the state was not,
`apply` fails with `BOARD_RULE_STATE_NOT_RECORDED` after its other sections (the rules stay as user rules).

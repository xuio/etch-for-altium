# Changelog

All notable changes to etch are listed here. Versions follow the Python package, the plugin and the worker,
which always share one version number.

## Unreleased

- Routing context and copper readers no longer depend on what a board calls its Multi-Layer: pad holes, the context layer columns, tuning and topology obstacles, routing quality, DFM fix copper and churn pad capture test the layer id, so a renamed stack (e.g. `MultiLayer`) keeps its through-hole pads through-hole; the context writes the canonical `Multi-Layer` and a warning when a Multi-Layer pad has a hole size but no hole row, and `copper_check`/digest/preview map `MultiLayer` to `Multi-Layer` on read so older contexts work. Copper layers keep the board's own names (L1..L4), because the layers and rules tables, path apply and pull replies key on them; only fixed layers are canonical.
- Copper check judges HoleSize rules offline (HOLESIZE1B): drilled pads and vias against the highest-priority matching rule, max/min in whole internal units (equal passes), slots by length, percent mode on round pads; objects without native evidence (non-round pad or via under a percent rule, square hole, slot narrower than min) are counted in `coverage.hole_size.unprovable`, not undecided.

- Copper check counts the kinds a `pcb.drc` run switched on with `enable_kinds` as run (`main_pass.checked_kinds`, else batch kinds plus `enabled_kinds`) (DRCKINDS2); `ViasUnderSMD` gives one row per pad like native DRC (`vias` lists every via under it) and also flags a via touching the pad (gap 0), marked `touching` and `grid_limited` because native unit rounding decides an exact touch (row kept, blocking as usual); DiffPairsRouting rules are `native_only` ("diff-pair routing not checked offline").

- `pcb.rules.apply` accepts a rule kind in any case (`Clearance` -> `clearance`, reported in `kind_normalized`) instead of failing with an `UNKNOWN_FIELD` that listed no valid fields; an unknown kind (`rules[].kind`, `batch_check`) refuses `RULE_KIND_UNSUPPORTED` listing the valid kinds, a case-only clash `RULE_KIND_AMBIGUOUS` (RULESKIND1).
- `etch copper check` reads members pull copper (absolute) in the context's board frame (`board_origin_nm`): on boards with a non-zero origin every pad looked unconnected (CALIB17 S: 1482 false `UnRoutedNet`, now 0 = native). The reply states `frame` and `board_origin_mm` (`frame_assumed` for a context without frame); a board frame without origin is `COPPER_FRAME_UNKNOWN`, two origins `COPPER_FRAME_MISMATCH` (ORIGIN1).
- Copper check: a via whose only copper contact is one track/arc/pad/via and that touches no own-net pour/plane is a NetAntennae row (`contacts: 1`, VIAEND1/VIAEND2 live) unless it lies in a non-main island of its net (native silent on CALIB9A/MSTENDS1 C2; a ratsnest end in the main island keeps its row, VIAEND3B case b); coverage `vias_one_contact` and `one_contact_unrouted` (endpoint and island variant counts). A via where 3+ own-net tracks/arcs end is no DanglingVia, even on one layer (VIAEND3B).
- Copper check closes the MixSig4L DRC gaps (MIXGAPS1): no-net Multi-Layer pads short the netted SMD pads they overlap; shorts are judged in whole internal units, rows within one pull-grid step carry `grid_limited`/`grid_nm`; a via/via mask sliver is one `Multi-Layer` row; a free track/arc end is a NetAntennae row (`end: "free"`, `tracks_flagged`; only known pour shapes end it); a track whose end cap only overlaps a via is no Width neck.

- `design.show` and `workspace.show_document` now open and focus a Harness wiring diagram (`.WirDoc`) through the native show path (`design.show` target `{"kind": "document"}`, no selection); `.LdrDoc` and other unknown kinds are still refused (SHOWWIR1).

- `etch selftest` catalog parity counts test-flag actions (`test.host.*`, `available-test-only`) as test-only, not live-only; the `loaded_build` stamp fills `built_at` (commit time, deterministic) and `loaded_utc` (from `system.worker.status`) instead of null (OBS2).
- Copper pull reports the native pieces it folds into longer members (`folded_native`, `fold_warnings`; receipt `pull_folded`) instead of folding them silently (PULLTINY1).

### Added
- `pcb.routing.context` carries the board outline and its cutouts (`board_outline`, default include; outline segments
  as in `pcb.inspect`, cutout regions read natively), and `etch copper check --rules` judges copper against
  BoardOutlineClearance rules offline (tracks, arcs, vias, pads, pour edges; copper outside the board or inside a
  cutout counts as 0); `coverage.board_outline` says when the outline is missing; silk-to-outline stays native only
  (OUTLINECTX1).
- BoardOutlineClearance measures a pour's clearance arc around an outline or cutout corner to the true arc, as native
  DRC does (the host lists it as short edges that dip up to ~40 nm under the gap): the arc run is found with the
  pour's `arc_approximation_nm` (fallback 12.7 um) and rows from it name `arc_approx_nm` / `arc_approx_source`
  (OUTLINEARC1).
- `etch copper check` lists an advisory `StalePour` row (never blocking, never a `Clearance` row) for a pour whose
  poured pieces sit closer than its `Clearance` rule to other-net copper (poured under an older rule or before the
  copper moved; native DRC reports these as `Poly` clearance rows that vanish on repour); the hint says repour.
- `StalePour` measures a pour edge near a copper arc to the true arc outline, as native DRC does (the host lists
  the pour edge on an arc's centre side as tangent edges whose vertices stand out); the allowance is the pour's own
  `arc_approximation_nm` when the context lists it, else 12.7 um (Altium's default), named per row in
  `arc_approx_nm` / `arc_approx_source` (POURSTALE1C/1D).
- `pcb.routing.context` 1.1.0: exact integer IU columns (`iu_nm`; pad `x_iu`/`y_iu`/`size_x_iu`/`size_y_iu`/`hole_iu`/
  `hole_width_iu`/`corner_radius_iu`/`layers_iu`, obstacle `l_iu`..`t_iu`, pour `points_iu`) next to the unchanged 4-decimal
  mm columns. `etch copper check`, `copper digest` and `copper preview` read them first and report `pad_resolution_nm`
  (2.54 exact, 100 for a 1.0.0 context), so a 1 IU pad gap is no longer rounded away (PADNM1B).
- `pcb.routing.context` 1.2.0: pads carry their own (unrotated) size `pad_size_x`/`pad_size_y` (+ exact `_iu` twins),
  per-layer `layers` entries append the layer's own size (and `layers_iu` its IU). `etch copper check` models a pad at
  a non-orthogonal rotation as its own rotated outline, not its board-axis box (older contexts: the size is solved from
  the box), and a pad joins a pour piece by area (a spoke reaching its edge), not only at its centre (PADGEOM1).
- `etch copper check` with an exact IU context puts pad edges on whole IU (centre +- size // 2, as Altium does) and
  reports a ShortCircuit only for copper closer than half an IU, so a 1 IU pad gap is a Clearance row, not a short.
- `pcb.drc` takes `enable_kinds` (rule kind names): adds them to the batch DRC rule set for the main pass only,
  typed and read back, then restores and re-reads the board's own set; nothing is saved. `main_pass` reports
  `board_batch_rule_kinds`, `enabled_kinds` and `batch_rule_kinds_after` (DRCKINDS1).
- `pcb.connectivity.apply` `upsert-net-class` takes an optional `enabled` (the class object's own state; plan
  effect and readback show it; `etch board pull` writes `enabled: false` for a disabled net class), and
  `pcb.routing.context` reports `net_classes_enabled` {class: bool} beside `net_classes`. `etch copper check` keeps a
  rule that names a disabled class native only until the native behaviour is measured (NETCLASSEN1).
- `pcb.connectivity.apply` `upsert-net-class` sets `enabled` last (after the class is added to the board and its
  members are in) inside BeginModify/EndModify, falling back to the primitive's direct enabled flag; a
  `CONNECTIVITY_READBACK_MISMATCH` now names the `field`, the `expected` value and the `actual` value read, and for
  a class state also every enabled-family state, after the save and in memory before it.
- `etch clean --backups HOST_PATH [--keep N] [--protect FILE ...] [--yes]` (host action `work.backups.run`): explicit
  cleanup of `.etch-backups`, never automatic. Keeps the newest N `<file>.<timestamp>.bak` per document and lists (or
  with `--yes` deletes) older ones; never deletes a backup that a sidecar receipt/journal or a `--protect` receipt or
  copper state (checkpoint index) still names (`kept_referenced`); refusals `BACKUPS_*`. Docs: MANAGED-API.md
  retention table; COPPER-WORKFLOW.md same state file for `--prior-state` and `--state`, empty prior = drift.
- `etch copper check` refuses plane joins cut by another net's `PlaneClearance` void: with `--rules`, a plane-net
  via or through-hole pad that no `PlaneConnect` rule covers and whose copper is closer than `PlaneClearance`
  (default 0.2 mm) to an other-net drilled object crossing the plane is not joined there. The reply lists them
  under `coverage.plane_connect.refused` with the gap, clearance and rule; `PlaneClearance` is now read from the
  rules file (no longer native-only).
- `pcb.routing.context` carries the board's user net classes with their members (`net_classes`, default include;
  native class objects, All Nets superclass skipped), so `etch copper check` resolves `InNetClass` scopes from the
  context alone; `--net-classes` stays as a per-class override (CLSNATIVE1).
- `etch copper check --net-classes FILE` (MCP `net_classes`; also a context `net_classes` block or a pull reply's
  `classes`) resolves `InNetClass` rule scopes; a pair a higher-priority Clearance rule with an unresolved scope may
  judge is reported under `undecided` and keeps `ok` false (CLSCTX1, PRIOOPEN1; CALIB11 A/B, CALIB12 B2 = native).
- `etch copper check` with `--rules` judges via antennae and via necks as native DRC does (VIAROWS1 live S/T/U/V/K):
  a `NetAntennae` row for a via with no own-net track/arc end inside it (a pad or another via does not end it; an
  own-net pour/plane under it does: `coverage.net_antennae.pour_plane_silent`, pour vs plane unresolved), and a `Width` row (`neck: true`, objects `[via, track]`) when a
  track only touches a via from the side and the contact chord is under the rule's min (`CHECKCONNECTEDCOPPER=TRUE`).
- `etch status` and `etch selftest` report `loaded_build`: the build stamp of the worker the host actually
  loaded (from `/v1/health` `worker.build`), or `null` with a reason, plus `worker_generation` and the rule
  behind it (worker loads per Altium process; an Altium restart starts again at 1). Every CLI error envelope
  carries `error.http_status` (the host reply's HTTP status, also on failed job records; `null` without one).
- `etch copper check` `UnRoutedNet` rows follow the ratsnest: one row per minimum-spanning-tree line between a net's
  subnets (nearest pad/via centre or track end, deterministic ties), naming the object on each side and `mst_mm`,
  instead of every isolated group pointing at the main group's first object; the `join` hint follows the line.
- `etch copper check` joins a via or through-hole pad to a plane layer only where a `PlaneConnect` rule covers it
  (highest priority, scope as the rule matcher, style Direct or Relief), as Altium does: with `--rules`, a plane-net
  drilled object that no `PlaneConnect` rule covers gets no plane join (its pour joins stay) and its group shows as
  `UnRoutedNet`; a covered one joins whatever the `PlaneClearance` to other-net copper. The reply lists the
  uncovered objects under `coverage.plane_connect.unruled` (`objects_unruled`); without a rules file every one
  joins and a note says plane connect rules are unknown. `PlaneClearance` stays native-only.
- `etch copper check` derives plane nets from the board: `pcb.routing.context` `layers` gains a `net` column (the
  plane layer's net) and a `pours` table (`net`, `layer`, `pieces`; the net of the owning polygon, so region pieces
  read back without a net still count). Without `--plane-net` (now an override) these nets join drilled objects;
  the reply names them under `plane_nets` with their source. `--board PCBDOC` reads the routing context from the
  host complete (a cut reply is read once more with the reported total, max 20000 rows); `etch call` and MCP
  `etch_exec` replies stay paged.
- Test-only `fault_after: "save"` rollback canary on `schematic.document.set-sheet`, `schematic.pin_swap_groups.apply`,
  `pcb.impedance.apply`, `pcb.connectivity.apply` (and `pcb.component_links.apply`, same handler) and `outjob.apply`:
  the apply fails right after its save, so the job's rollback (restore, reload, `rollback_verified`) can be proven live.
- `etch state restore <project> --status | --discard [--yes]` and the MCP twin `etch_state` (`mode=restore|status|discard`, STATERESTORE2): `--status` reads only (journal present, snapshot path with recorded and actual sha256, journal PcbDoc sha256 against the current one, `would` = restore/refuse/nothing with the refusal code); `--discard` lists the kept journal + snapshot and removes them only with `--yes`, refusing with `STATE_RESTORE_NO_JOURNAL` when nothing is kept. The `state restore` CLI-only parity entry is gone.
- `etch state restore <project> [--pcb] [--snapshot <path>]` (STATERESTORE1): when `etch board place` rolled the PcbDoc back and the project state restore then failed, apply keeps the pre-apply state beside the state file (`.etch/state.pre-apply.json`; remote: beside the client working copy) with a journal (`state.restore-journal.json`: snapshot sha256, rolled-back PcbDoc sha256) and names both in the error. The command writes the snapshot back only when both hashes still match, else refuses with `STATE_RESTORE_NO_JOURNAL`, `STATE_RESTORE_SNAPSHOT_MISSING`, `STATE_RESTORE_SNAPSHOT_MISMATCH` or `STATE_RESTORE_PCBDOC_CHANGED` and writes nothing.
- `etch board place` carries declared copper with the moves: a placement file may list `routes: [{address, segments}]` (pcb/route/* of nets on the moved parts' pads); the moves and that copper plan and apply as one change set. A placement without `routes` plans exactly as before. New registered code `ROUTE_DECLARED_INVALID`.
- `design.pcb.apply` names the failing native step: the journal and a rolled-back error carry `failed_step`
  (index, phase, native call, setters done) and `error_site` (exception type and method); the save block is
  traced as SetModified, PcbPreSave.Clear + DoSafeFileSave
  (`error_site` separates the two), CloseDocument, OpenDocument.
- Route writer (H256): a part move carries its dependent copper as one change set. `design.pcb.apply` applies
  `pcb/route/<net>` updates (`route_delta` add/remove members) after the component moves under one journal rollback;
  C# twin `RouteWriterCore` plans the same operation and member order as Python (n:m re-cut segments converge,
  readback checks route deviation); `route_writer.declared_copper` takes the moved nets' copper from the placement
  file (`ROUTE_CHANGE_UNRELATED`, `ROUTE_DECLARED_INVALID`, `ROUTE_SEGMENT_KIND_INVALID`).
- Route writer plan blockers (review routew1): anything `design.pcb.apply` would refuse for a route is a plan
  blocker in both twins: `ROUTE_MEMBER_INVALID` (member fields, units, points, tenting, net),
  `ROUTE_OPERATION_UNSUPPORTED` (route create), `ROUTE_MEMBER_NET_UNKNOWN` (route net absent from a desired bundle
  that carries nets); a removed member matches one exact copper piece and never a kept member's copper.
- `pcb.readouts.inspect` stack group layer naming (RO-STACK5): each impedance row is named by Altium's own key, the row's
  `ILsmSdkTLId.GetLayerId()` = the LSM layer's `IXLibEntity.GetState_Id()`, so signal layers used as planes no longer leave
  every row unnamed; profiles list `board_layers_without_row` (with `used_as_reference`); 0 profiles = naming `not_applicable`.
- `pcb.readouts.inspect` stack group (H243, RO-STACK): `stack` reports the Layer Stack Manager solve per impedance
  profile and layer (solved width, gap, target and solver Z/Zdiff, error %, LSM delay) next to the board's
  GetSignalDelayPerMeter per signal layer. Read-only (never ApplyToPcb/Save/ShowDialog); a failed LSM step makes
  `stack.status` `unavailable` with the step and error. `impedance_at_routed_width_ohm` stays null (reason
  `solver_solves_width`: the SDK exposes calc-mode getters only).
- `pcb.readouts.inspect` board group (H243, RO-BOARD): `board` (schema `org.etch.pcb-readouts-board`) with Altium's
  Board Information totals (pads, vias, components, nets, unrouted connections after a refresh over every net), hole
  counts and minimum diameters (IPCB_ManufacturingInfo_Holes, `min_drill`) and polygon outline areas (`outline_area_mm2`: the OUTLINE area, not the poured copper,
  which `copper.inspect` reports; polygon `unique_id` may be null); an unavailable value is null with a `*_reason`, never 0. Its connectivity refresh may set the
  modified flag (board with open connections); the action is a read-only restore action (RO-BOARD4B).
- Multiboard preflight (SIGNIN-PRE3B): actions that load PrjMbd child projects natively refuse before any native call
  with 422 `MULTIBOARD_CHILD_PROJECT_MISSING` (a listed child `.PrjPcb` is missing) or 403 `ALTIUM_SIGN_IN_REQUIRED`
  (`subtype: preflight`; a Workspace-linked PrjMbd or child while Altium does not read signed in; without the overlay
  sign-in reader every linked project is refused). One shared helper (`MultiBoardPreflight`); `multiboard.project.create`
  is excluded.
- `pcb.readouts.inspect` (H242/H243, RO-NET): read-only Altium readouts per net (routed length from
  IPCB_Net2.RoutedLength64, signal length, signal delay, delay total, via count), per xSignal (IPCB_PinPair length,
  routed / unrouted length, delay total) and per differential pair (member lengths, skew from the native values, H207).
  Lengths as `*_nm` + `*_mm`, delays as `*_ps` (SDK seconds x 1e12, confirmed live: `delay_units.status` `confirmed`);
  -1 from SignalLength/SignalDelay (no single pad-to-pad path) and failed reads are null with a `*_reason`, never 0.
- Dialog incident records (BATCH-FIX20 F25a, schema 2.1.0): a TMessageForm's message text, read in process from the
  form's own non-button elements (title and button captions excluded), is reported as `dialog.native_text.message_text`,
  redacted like the title (paths and file names replaced) and bounded to 512 characters; other dialogs keep only the hash.
- Routability report via sites (ROUTE-FEAS4, advisory): `via_sites` lists, per SMD pad of an open edge, the legal
  via sites within `escape` (the net's via diameter and hole from the board rules; pad sizes in board orientation,
  never swapped for a rotated pad; contact with own-net pads allowed; clearance to other nets per rule): count,
  nearest site, and the blocker keys of each refused candidate (`ROUTE_FEAS_VIA_SITES` / `ROUTE_FEAS_NO_VIA_SITE`,
  `summary.no_via_site`).
- Routability report joint scoring (ROUTE-FEAS3, advisory): edges possible alone whose paths share one gate that fits
  fewer tracks, and of which one no longer routes with the other's path laid, get a `shared_gap` note each
  (`ROUTE_FEAS_SHARED_GAP`: the gate, its capacity and the other edges; `summary.shared_gap`). Every named object
  also carries a content key (`wall_keys`, `blocker_keys`, `between_keys`: net, kind, layer, geometry) that
  survives removals on a copy, unlike the member-index label.
- Read-only success replies name a cleared refresh-only modified flag: top-level `read_only_restored` lists the
  documents whose flag the read-only guard (or the job-level restore) cleared with file hash and design fingerprint
  unchanged; absent when nothing was cleared (BATCH-FIX10).
- Live action states (CAPS-LIVE1): `etch actions --live [--json]` reads the host's GET /v1/capabilities and prints
  the count per state plus every non-`available` action with its reasons; rc 1 on any `unavailable-altium-incompatible`
  action or a live state that differs from `generated/actions.json` (`test.host.*` reported, never a failure).
  `version_check` (`etch doctor` versions) now compares states, not only names: new status `state-drift` with a
  `state_drift` list (host vs client maturity); hosts that send no maturity are compared by name only.
- Version warning re-checks host states per Altium process (CAPS-LIVE2, CAPS-LIVE3): the cached one-line version
  warning is keyed on the worker build, the client catalogue and the host process identity from /v1/health
  (instance, process_id, worker generation, load time). A cache hit makes no GET /v1/capabilities call; a new
  process or worker generation fetches the capabilities once (shared with `version_check`), so a host state change
  after an Altium update or reload warns again. `etch doctor` and `etch actions --live` always re-check.
- Copper check fix hints (HINTS-1, H182): every violation row of `etch copper check` / `etch_copper_check` (top
  rows and `--out` rows) carries `hint`, one short fix naming the edit and its number (`widen X to >= 0.2 mm`,
  `move B by >= 0.0766 mm from A`; deficits rounded up to 0.1 um). Passing pair rows carry none.
- Placement what-if (ROUTE-FEAS2, advisory, offline): `design.feasibility.placement_whatif` and `etch copper whatif`
  score model-proposed part moves / rotations by ratsnest length and crossings (`ROUTE_WHATIF_GAIN` / `_LOSS` /
  `_NEUTRAL`, pad overlaps `ROUTE_WHATIF_OVERLAP`), give a best-of-4 rotation hint (never applied) and a congestion
  map of ratsnest lines per cell; nothing is moved or chosen. The routability report now names multi-net walls
  (`wall_nets`, a pair of nets whose copper together closes an edge) and takes via ends in `--edge`
  (`NET via K` or `via@X,Y`).
- Routability report (ROUTE-FEAS1, advisory, offline): `design.feasibility.route_feasibility(context, copper)` and
  `etch copper feasibility` report narrow gaps crossed by more open edges than tracks fit (`ROUTE_FEAS_GAP_OVER`,
  both bounding objects and nets), pads with no via escape (`ROUTE_FEAS_ESCAPE_BLOCKED`) and per open edge whether a
  path exists on the signal layers with vias (`ROUTE_FEAS_NO_PATH` names the wall: the routed copper of the one net whose removal opens the edge,
  `wall_net`); it reuses the
  `compile_routes` obstacle field and rules, never draws copper and never blocks.
- `Room(..., margin=length)` in the design DSL: the room is the rectangle around every member's pads (Place +
  library Footprint) plus the margin, rounded outward to the coordinate lattice; a member without that geometry is
  refused (`ROOM_MEMBER_GEOMETRY_UNKNOWN`), and a hand `rect=`/`polygon=` tighter than its placed members' pads
  compiles with the warning `ROOM_TIGHTER_THAN_MEMBERS` (BATCH-FIX5B).

### Changed
- `pcb.connectivity.plan`/`apply` refuse `upsert-net-class` with `enabled: false` at plan time
  (`NET_CLASS_ENABLED_NOT_PERSISTED`, new or existing class): Altium keeps a net class's enabled state only for the
  session and the saved PcbDoc has no field for it; use rule scope instead. `enabled: true` and omitted are unchanged;
  the apply-time readback rollback stays as a backstop (NETCLASSEN3).
- `etch board plan` (offline) refuses a desired net class with `enabled: false` before any section is planned, with
  the plugin's code `NET_CLASS_ENABLED_NOT_PERSISTED` and text (details: class name); `enabled: true` and omitted
  plan as before (NETCLASSPLAN1).

- `library.make_from_board` failures now answer `LIBRARY_MAKE_FROM_BOARD_ROLLED_BACK` (422) after restoring the
  displaced library (hash-checked), instead of rethrowing the raw error. The rolled-back replies of
  `library.model_transform.board_export_probe`, library transfer, `library.schema.apply` (migration and JSON) and
  `library.release.publish` now carry `rollback_verified`; every census rolled-back reply carries `reloaded`
  (`false` plus `reload_reason` where nothing is reopened, e.g. JSON files or release copies; `project.scaffold.apply`
  reports `true` only when a loaded document was really reloaded). Fifteen rolled-back sites that leave a backup now
  delete it after a verified rollback and name it (`backup_path`) when the rollback is not verified; success replies
  keep their backup. `schematic.sheet_book.apply` keeps its own cleanup.
- `harness.wiring.apply` failures now answer `HARNESS_WIRING_APPLY_ROLLED_BACK` (422) after restoring the WirDoc, with
  `rollback_verified`, `reloaded`, the failing `phase`, the original `code`/`details` and `backup_cleanup`/`backup_path`;
  the raw apply error is no longer rethrown and `HARNESS_WIRING_APPLY_FAILED` is gone. A verified rollback deletes its backup.
- Rolled-back applies (sheet format, port cross references, pin swap groups, impedance, connectivity, OutJob, PCB
  construction/maintenance/rules/import, BOM, Constraint Manager migration and rule write, SchLib) now delete the
  backup they made once the rollback is verified (`backup_cleanup.removed`); an unverified rollback keeps every
  backup and names it in `backup_path`.
- The same backup cleanup now covers rolled-back title-block, sheet, PcbDoc initialization, board-shape and ActiveBOM
  apply/create replies (each also reports `rollback_verified`), and a verified cleanup that leaves `.etch-backups`
  empty removes the folder; a folder that still holds other backups stays.
- Rolled-back schematic component-link, schematic, union, snippet and reusable-block applies now also delete
  their backup once the rollback is verified (`backup_cleanup`, `backup_path`); the component-link reply also
  reports `rollback_verified` and `reloaded`.
- `etch copper check`: pad-to-pad clearance between two components is judged by default (within one component it
  follows the Clearance rule's in-footprint flag); with plane layers in the context, a `--plane-net` via joins the
  plane only when its span covers a plane layer, else it can be a DanglingVia.
- `etch copper check` DanglingVia is an etch-only check and always advisory (`non_blocking`, never `ok: false`):
  Altium's Net Antennae rule does not flag vias, so it is no native twin (a `NetAntennae` rule is reported native
  only); rows carry `etch_only: true` and the reply's `coverage.dangling_via` says so with the count.
- `etch board apply` (AUTH2): a board rule missing from the board-setup file is removed only when etch created it
  or the file names it under `remove_rules`; native and user-made rules stay (`BOARD_RULE_KEPT_NATIVE`). Each rule
  `apply` creates is recorded as a `board-rule` row in `<project dir>/.etch/state.json` (remote mode: downloaded and
  uploaded by hash); the summary carries the new `state_hash`. A state without rows for the board removes nothing by
  omission and warns once. Docs: FORMATS.md "Project state file", DESIRED-STATE.md, CLI-REFERENCE.md.
- Project state `version` 1.1.0 (AUTH2F): `board-rule` rows; etch reads 1.0.0 and 1.1.0 and writes 1.1.0; an older
  etch refuses a 1.1.0 file (`PROJECT_STATE_INVALID`): the CLI and host plugin update together. Board rule names
  compare case-insensitively; a recorded rule changed by hand is kept (`BOARD_RULE_DRIFT` warning); a failed state
  write after the rules were applied fails `apply` with `BOARD_RULE_STATE_NOT_RECORDED`; Python and C# write
  the same canonical bytes.
- `plan-copper` (H255): after a place, the board wins on a moved part's pad nets: when desired is unchanged on
  that net, the drift is adopted into the state (`resolution: adopt`, `board_wins: true`, no board write, reported
  in `adopted_pad_nets`) instead of a conflict that needed `--resolve`; when desired changed it too, it stays a
  conflict and names the moved pads in `board_wins_candidate`.
  The moved parts are derived from the prior state's and the pull's `components` (at_nm, rotation_udeg mod 360
  degrees or side differs; a missing field is not a move; reported in `moved_pads`, with placed parts in
  `added_parts` and vanished ones in `removed_parts`); an apply that pulled no placements keeps the prior
  `components`; `--moved-pads` / MCP `moved_pads` is the explicit override. The scoped
  pull reply carries `copper_components` (parts with a pad on a pulled net) and `apply-copper` writes them as the
  state's `components`; a state from an older host has none and the plan names that gap. A desired
  `pad_nets` row naming another net for a moved pad keeps the conflict (`pad_net_disagreement`).
- `design.pcb.apply` move (CHURN-3): on a moved part's pad net, board copper away from the moved pads that Altium
  re-segments with a small drift (each changed segment matches one within 0.05 mm: ends, arc centre and radius, via
  centre; total length within 0.05 mm) is expected dependent rework, not UNRELATED_BOARD_CHURN. Receipt and reply list
  every pad-net change as `dependent_changes` (address, net, `change_kind` dragged/pad_drag/re_id, `max_deviation_nm`).
  A larger drift, a length change or a change on any other net stays churn.
- `design.pcb.apply` move (CHURN-4): an n:m re-cut on a pad net (removed and added segment counts differ, as when Altium
  replaces one of two fillet arcs) is accepted when each layer/width group has the same copper union within 0.05 mm
  (Hausdorff distance, free ends, total length). Every refused UNRELATED_BOARD_CHURN row names its `failed_check`.
- Routability report walls (ROUTE-FEAS3): `wall` names every piece of the wall net(s) on the opening path, not only
  the first object per step, and `wall_opens` says whether removing exactly those pieces opens the edge.

### Fixed
- Rules export kinds (RULESKINDSMD1): `pcb.rules.export` refused a board with an SMD Entry rule
  (`RULES_EXPORT_KIND_UNQUALIFIED`, kinds `SMDEntry`). The kind table now maps `SMDEntry` to `eRule_SMDPADEntry`
  (SMT / SMD Entry), and the board pull reads its `side`, `corner`, `any_angle` and `ignore_first_corner` flags.
  Copper check does not judge the kind offline: with `--rules`, an SMD Entry rule is listed under
  `coverage.native_only` ("rule kind SMDEntry not checked offline").
- A job no longer closes a PcbDoc it opened while another PcbDoc stays loaded, which left that other board stale
  (QFAULTDIAG2 trigger). The close waits (lease `job-deferred-pcb-close`, advisory `PCB_CLOSE_DEFERRED` plus a job
  warning) until a later job ends with no other PcbDoc loaded. Modified documents are never closed or reopened. The
  stale-board recovery below stays as the safety net (QFAULT4).
- A PcbDoc an earlier job kept open for a queued job is now closed through the same PcbDoc close deferral
  instead of directly (QFAULT4C).
- Windows install: an install no longer walks the whole data root (`C:\Etch`) when its ACL is already right
  (INSTSCAN1). `Protect-EtchTree` listed every entry below it on each run (`instances\` > 849k entries: 35 min and
  9.6 GB per install, the instance down meanwhile); the data root is now walked only while its root ACL must be
  repaired (then recursive icacls follow). The admin root is still checked on every run. ACEs are unchanged; the
  dry-run plan reports `tree_scan`.
- `pcb.query`, `pcb.rules.apply`, `design.pcb.apply` and `pcb.mcad.apply` now recover once from a stale PCB board
  (E_UNEXPECTED 0x8000FFFF at the expression manager's first call, step `validate` or `expression_probe`): when the
  board document is not modified and a loaded project owns it, etch closes and reopens that project, re-acquires the
  board and retries the step once. The reply carries `recovered: true` and `recovery: "project_reopen"`. A modified
  document is never reopened (the refusal names `recovery_skipped`); a failed reopen or retry returns the original
  refusal plus `recovery_failed`.
- `view_restored` now reports whether the focus is back on the view that was current at job start (true also when
  the queried document was that view); it is null only when no view was current. Native-failure refusals add
  `view_now` and `modified` to their context.
- `etch copper check`: an own-net track or arc in an isolated pour island no longer joins the rest of the net when
  the context names no plane layers (it also joined the net-wide plane node), so the island now shows as
  `UnRoutedNet` as in Altium (CALIB15 TWO/BR: native 2 / 1 rows, offline was 0 / 0; POURISLAND1).
- `etch copper check`: a pour joins per copper island and per layer (POURJOIN1B): separate islands of one pour and
  the same net's pours on other layers no longer join each other except through a via/TH pad reaching both, abutting
  region pieces count as one island, and an own-net track/arc lying in a poured island joins it (it was an island).
- `copper check`: an SMD pad inside an own-net poured piece on its layer is joined to the pour (a false offline
  `UnRoutedNet` on a 2-layer pour board where Altium reports the pad connected; CALIB13 P2D).
- `schematic.component_links.apply` no longer rolls back a non-canonical `library_path` / `footprint_library_path`
  (forward slashes, `..`): plan, apply and the post-save readback compare the same normalised path. Plan refuses a
  path whose file is not a library kind Altium accepts for the field (`LINK_LIBRARY_KIND_INVALID`; symbols: SchLib,
  IntLib, DbLib, SvnDbLib; footprints: PcbLib, IntLib).
- `etch copper check` joins a pour-net via or through-hole pad to a pour only where a poured piece covers it
  (POURJOIN1): `pcb.routing.context` now lists the poured region pieces per pour (`pours.shapes`, rings in board mm
  with a `hole` flag), and a via spanning the pour layer outside every piece (or in a void) stays an island
  (CALIB5 C2: offline 0 before, now 1 island = 3 native connection lines). `UnRoutedNet` rows list the isolated
  group (`island`, up to 8 objects); without shapes (older context, hatched pour) the join is kept and `notes`
  says `pour coverage unknown`.
- `etch copper check` joins a via or through-hole pad on a split plane to the net of the split region that holds
  it (SPLITPLANE1, CALIB18 B: a +1V0 via on a +1V0 split of a +3V3 plane was an antenna offline, native joined):
  `pcb.routing.context` now lists the plane splits (`splits` table: `net`, `layer`, `points` = outline in board
  mm). The smallest region holding the centre wins; a layer without split rows keeps its whole-layer net.
- `pcb.query` no longer fails with a bare "Catastrophic failure" on a PCB that was loaded before another PCB was
  opened as a free document: it now shows the target (your tabs stay), requires its view to be current, looks the
  board up fresh by path (`PCB_BOARD_PATH_MISMATCH` if Altium returns another board) and hands the focus back to
  your view afterwards (`view_restored`). A native fault reports the step, exception type and HRESULT.
  `pcb.rules.apply`, `design.pcb.apply` (rule resources) and `pcb.mcad.apply` (height zones) run the same check
  before their first write, so a stale board refuses cleanly instead of failing mid-write.
- Jobs that load a closed schematic sheet of an open project (schematic inspect, component links plan/apply,
  unions, cross-probe and 37 other load sites) no longer refuse it as modified before the job: Altium flags every
  member sheet modified on load, so these opens are now recorded as job-opened and closed unsaved afterwards. A held
  sheet release entry kept for a hash mismatch is dropped once its project is closed (`dropped-project-closed`) or
  a write job saved that sheet (`dropped-saved-by-write`).
- `workspace.close_project` reply (success and `error.details`) now carries the `held_release` walk its own job preflight ran (completed, kept entries) merged with the close's own walk, instead of null. A held-release ledger entry that stays is always outcome `kept` with a code (`HELD_SHEET_HASH_MISMATCH` for a changed/unreadable file, `HELD_SHEET_RELEASE_REFUSED` for a failed release) and its project; a job in another project no longer reports it as `refused`.
- SCH rollbacks of a SchDoc that was closed before the job: Altium kept the rolled-back sheet modified in memory while
  its project stayed open, so the next open found it modified and `workspace.close_project` refused. Altium releases
  that sheet only after the rollback job has ended, so the release is now deferred. After the restore the rollback
  checks the sheet once (no project close, nothing saved): clean, it reopens the sheet once to prove it; still
  modified, `rollback_verified` is false and `rollback_diag.held_release.sheet` reports `HELD_SHEET_STILL_MODIFIED`,
  `pending: true` and the recorded entry (sheet path, sha256 of the restored file, rollback job id, project). The next
  job on that instance, or `workspace.close_project`, then closes the sheet without saving and closes (and for a job,
  reopens) its project, but only while the file on disk still has the restored sha256; a changed file, another path or
  no entry is refused as before and nothing is discarded. Their replies list `held_release` and
  `held_release_completed` (the rollback job ids); `workspace.close_project` removes the entry only after its project
  close succeeded. The pending entries live in one file per project, `<project dir>/.etch/held-releases.json`
  (path, sha256, job id, project, time; written atomically), so the plugin's pre-job step, the action worker and a
  reloaded worker share them; the pre-job step checks every entry's sheet directly, even when the document census
  lists it closed and unmodified, and the entry records the real rollback job id. When the sheet is not loaded before
  the job, it is no longer loaded to read its modified flag (a held sheet can look clean on one load and modified on
  the next): every entry whose file still has the recorded sha256 is released as above, and the entry is removed only
  after that release succeeded. A failed release keeps the entry and refuses `workspace.close_project` and jobs on that
  project with `HELD_SHEET_RELEASE_REFUSED`. Only an entry whose sheet file no longer exists is dropped
  (`dropped-sheet-missing`); a changed file keeps its entry (`kept`, nothing discarded). Every job reply whose pre-job
  step read a ledger file, `workspace.inspect` included, carries `held_release` (ledger files, per-entry outcome); the
  rollback reply names the ledger file it wrote (`ledger_file`) and fails with `HELD_RELEASE_LEDGER_WRITE_FAILED` when
  the entry did not land in it. The job id reaches the action worker inside its
  parameters, so the entry records it without a separate host-to-worker call. After a completed release the sheets the project
  reopen brought back count clean again when they were clean before and their file still has the sha256 read before
  the project close (step `member-load-flag-cleared:<n>`; the flag is cleared, nothing is saved), and the same job's
  document check is rebuilt from scratch, so untouched sheets are no longer carried as modified. `schematic.unions`
  opens a sheet through the recorded open, so a read-only inspect of a rolled-back sheet that only came up modified
  from loading is closed unsaved at job end instead of being refused `MODIFIED_JOB_DOCUMENT_NOT_CLOSED`.
  If the project file or another open document has unsaved changes, nothing is closed and
  `rollback_diag.held_release` names those documents. `rollback_diag.held_release` reports the outcome of every SCH
  rollback; `SHEET_FORMAT_ROLLED_BACK` and `PIN_SWAP_GROUP_APPLY_ROLLED_BACK` now carry `rollback_diag`.
- Rollback replies of PCB construction, PCB maintenance, rule apply, native import, BOM apply, port cross reference, PvLib export and Constraint Manager board migration now carry `rollback_verified` and `reloaded` (per document for BOM and sheets); `library.apply` on a .SchLib takes a test-only `fault_after: "save"`; `pcb.impedance.apply` no longer runs PostProcess twice when it throws.
- `library.apply` now lists its test-only `fault_after` in the generated action params and schemas (the derivation keeps the handler's own reads next to a helper's accepted-field list); `pcb.export` declares `origin` and `units` for the native export formats.
- `SHEET_FORMAT_ROLLED_BACK`, `PIN_SWAP_GROUP_APPLY_ROLLED_BACK`, `IMPEDANCE_APPLY_ROLLED_BACK`,
  `CONNECTIVITY_APPLY_ROLLED_BACK` and `OUTJOB_APPLY_ROLLED_BACK` now carry `rollback_verified` and `reloaded`, like the
  other rollback replies. `pcb.impedance.apply` checks every profile (fields, signal/reference layer names, a reference
  other than the signal layer) before the backup and any write, so bad input is a `400` instead of a rollback.
  `pcb.connectivity.apply` / `pcb.component_links.apply` never run the PCB server PostProcess twice after it throws, and a
  failed PostProcess reports `PCB_POSTPROCESS_FAILED` with the exception type and HRESULT.
- Rolled-back stackup, MCAD, enclosure, rule import, OutJob outputs, channels, library, SchLib, parts/footprint
  update, model alignment and block hierarchy applies report `rollback_verified` and `reloaded` in their
  rollback details.
- A sheet drawing book apply no longer discards unsaved edits: when a target page or the project file is open
  with unsaved changes, it refuses with `UNSAVED_DOCUMENT_CHANGES` (listing every such document) before it writes
  anything. A rollback never clears, closes or reloads a page that had unsaved changes before the job.
- A rolled-back sheet drawing book apply reopens the book's project when it was open before the apply, so the
  pages come back inside it instead of as free documents; `rollback_project` reports the open state before and after,
  and `rollback_verified` is false when it differs. After a verified rollback the `.etch-book-backups` snapshot and
  the folders the apply created (when now empty) are removed; an unverified rollback keeps them and names the backup.
- A failed `project.scaffold.apply` or sheet drawing book apply gives every page back after its rollback:
  pages the job opened are closed, pages that were open before are reopened, the operator's focus is restored, and
  the rollback details carry `rollback_verified`.
- `etch sheets plan` prints the server change count as object operations + book-level items (new or changed page entries,
  project, apply order, harness definitions, expected netlist) and the plan hash; a plan with only book-level changes no
  longer prints "0 change(s)". `etch sheets apply --expected-plan-hash <hash>` applies only the reviewed plan (a book,
  library or sheet changed since then refuses PLAN_STALE); without it apply prints the applied plan hash and a note
  that no reviewed hash was checked. The plan hash covers host paths, so a plan for another folder never matches.
- `etch board apply --expected-plan-hash <hash>` and `etch eco --apply --expected-plan-hash <hash>` (MCP
  `expected_plan_hash`) apply only the reviewed plan: a PcbDoc or setup file changed since `etch board apply --dry-run`
  refuses BOARD_PLAN_STALE before any write; a design changed since `etch eco` refuses ECO_PLAN_STALE.
- `etch sheets plan --links` prints a links digest (page, designator, footprint library sha256 per link);
  `etch sheets apply --links --expected-links-digest <digest>` (MCP `expected_links_digest`) recomputes it after the
  book step and before the first link write: links, book pages or PcbLibs changed since the plan refuse
  LINKS_PLAN_STALE with no link written (the book step stays applied; re-plan, then apply --links again). Without it
  the reply notes "links not checked".
- A rolled-back schematic job (union apply, snippet place, and the other SchDoc applies that restore a backup)
  now reloads the SchDoc from the restored file, so the document is no longer left modified in memory
  after its bytes were restored; union, snippet and reusable-block rollback details carry `rollback_verified`. Snippet
  place checks unsaved changes before it opens a closed target (it refused a clean document before), and
  `workspace.close_documents` with `force_modified` reloads a SchDoc before closing it, or leaves it open
  with a `discard_warnings` entry.
- A rolled-back schematic job whose SchDoc was closed before the job no longer leaves the project holding a
  modified copy: the copy the job opened, and any modified copy the project still holds, is reloaded from the
  restored file and closed without saving. `rollback_verified` now reads the same document list as the job's
  document check (project-held copies included) and is false when it cannot prove a clean, correctly open or
  closed document; schematic apply rollback details now carry `rollback_verified` and `reloaded` too.
- SCH rollbacks (union, snippet, reusable block, schematic.apply) of a SchDoc that was closed before the job now reopen the path the way the next job does and only report `rollback_verified: true` when that reopen is clean (a modified reopen is reloaded from the restored file, cleared and closed, up to 3 times). The replies carry `rollback_diag` (copies held at the path, client state, reopen result, discard steps).
- A failed PCB initialize, impedance or board-shape apply, PCB ECO apply, room apply, schematic apply (operations, unions,
  pin-swap groups, component links, sheet setup, title block), harness wiring, connectivity, reusable block or snippet place
  rollback reopens a document that was open before the job (shown again if it was shown) as its own document kind.
- A failed SchLib, PcbLib, library model or library update apply, library initialize, project-wide sheet or port
  cross-reference change, channel apply, block sheet-from-symbol or sync, BOM apply or OutJob apply rollback reopens
  every document that was open before the job (shown again if it was shown).
- A failed BOM apply rollback now reports a sheet it could not reopen as a warning and a file it could not
  restore as `ROLLBACK_FAILED`, instead of hiding both.
- Under a wrapper that changes directory (`ETCH_CALLER_CWD` set), every relative file/dir input of the CLI resolves against the caller's folder like `--out`: `etch plan-copper --desired/--actual` no longer reports `COPPER_INPUT_NOT_FOUND` against the runner folder; also `--plan`, `--spec`, `--params-file`, `--options-file`, `--bundle`, `--output`, project and library paths (absolute and host paths unchanged); the default `etch-outputs/` folder of `etch sync` and `etch mcad export` lands in the caller's folder (CALLERPATH1).
- The copper apply receipt (`etch apply-copper`, also `--json`) names each net the plan blocked in `blocked_nets` with its `reason` and `codes` (e.g. `route_refused` / `ROUTE_VERIFY_SHORT`), not only under `unchanged_nets`, and the CLI prints one stderr line per blocked net.
- A relative `--out` of every CLI command (e.g. `etch pcb route context --out ctx.json`) and the default `etch-outputs/`, `etch-ipc/` and profile trace paths resolve against the caller's folder (`ETCH_CALLER_CWD`, else cwd), not the process cwd of a wrapper that changed directory.
- A failed `pcb.rules.apply`, PCB maintenance, construction, stackup apply or PCB import rollback reopens the board when it was open before the job (shown again, focus restored) instead of leaving it closed.
- `pcb.rules.import`, `pcb.mcad.apply` and `pcb.enclosure.apply` leave the operator's focus as they found it: the
  focused document at job start is recorded, and when the job's close/re-show cycle changed the focus it is focused
  again at the end through the foreground lease (a board open in the background next to a focused schematic no longer
  ends with no focused document). Unchanged focus or no focus at job start: no extra focus call.
- `etch board place --pours`: a re-declared pour whose outline reads back on the native 2.54 nm grid is no longer counted as "1 pour updated" when the plan has 0 operations; the pour binder compares `*_nm` lengths within half a native unit, as the planner does.
- `design.pcb.apply` repours the pours that overlap the copper a component move or route change touched (same
  selection as `design.pcb.copper.apply`: same layer, vias and through-hole pads on every layer, box overlap,
  shelved pours left alone). Before, only plans with polygon operations repoured, so a move left stale pour copper
  and new clearance violations. The receipt and reply list the pours in `repoured`; an apply with no copper change
  repours nothing.
- `design.pcb.apply` refuses an unknown test-only `fault_after` with `400 PCB_APPLY_FAULT_INVALID` before any journal or
  board write; before, any name other than `first-setter` was ignored and the apply went through, so a rollback test
  could pass without a fault. New fault point `after-repour` fires after the move/route repour repoured at least one
  pour and before the save, so the rollback has to undo a real repour; an apply that repoured none fails
  `PCB_APPLY_FAULT_NOT_REACHED` (rolled back). `etch board place --fault-after` accepts both points.
- Writes that re-analyse nets before their save (`design.pcb.apply` with moved components, room and library updates,
  connectivity, primitive, topology and convert writes) no longer change copper they do not own. Altium's
  `AnalyzeNet` re-fits track/arc joints across the whole net and splits tracks at T-junctions; the tracks, arcs and
  vias of the analysed nets are now read before it and restored exactly after. `design.pcb.apply` reports the
  restore in `reanalyze_geometry`.
- `pcb.maintenance.run` `reanalyze-nets` keeps unowned copper the same way (all nets, restore reported in
  `reanalyze_geometry`). Vias that could not be put back are listed (`kind`, `net`, `layer`, `x`, `y`) with the
  warning `REANALYZE_COPPER_NOT_RESTORED` in the `warnings` of `design.pcb.apply` and `pcb.maintenance.run`.
- Every PCB writer that re-analyses nets now reports `reanalyze_geometry` (not only `design.pcb.apply`). The
  restore also keeps each primitive's unique id, union, lock and keepout state, and the reported counts are
  checked against the copper read back after the restore.
- `pcb.rules.import` no longer closes a PcbDoc the operator had open: the open state is recorded before the job and
  given back at the end (reopened, shown again if it was shown), on success and on the restore path, so the job
  ends without `OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED`; a board the job opened is still closed. `pcb.enclosure.apply`
  and `pcb.mcad.apply` reopen an operator-open board after a rollback the same way.
- Route writer (H256): an approved route write whose copper reads back as the same copper (for example with swapped
  ends) no longer fails with `DESIGN_CONVERGENCE_FAILED`. The second plan is built without the approval ledger, so
  that route update carries its own "exact approval tuple is absent" blocker. Convergence now accepts exactly that
  blocker (the operation's own clone); any other blocker still fails. Same rule in both twins.
- `design.pcb.apply`: an update of a resource whose family cannot store ownership (for example the document
  origin with ownership `managed`) no longer rolls back with `DESIGN_CONVERGENCE_FAILED`. Its re-export reads
  `observe`, so the second plan holds only the `ADOPT_NOT_STORABLE` ownership adopt. Convergence now accepts that
  adopt for updated resources as it did for created ones; any other difference still fails. Same rule in both twins.
- Project state file: the Windows host's writer (`ProjectStateCore.Write`) now stores `content_hash` in the file
  like the Python CLI, so both write the same bytes and the Python reader finds the hash in a host-written file.
- `etch board place`: the CLI error code of a refused placement is the registered code its message starts with (`BOARD_PLACE_OFF_BOARD`, `BOARD_PLACE_OUT_OF_RANGE`, `PCBDOC_READ_ONLY`, `POUR_MOVED_UNKNOWN`), not `VALUEERROR`.
- Pour convergence (POURCONV1/2/3): a pour created from an off-grid outline (8000000 nm reads back 7999999 nm) now binds
  its state row, so the re-plan no longer blocks on `/ownership observe -> managed`; pour fingerprints count *_nm on the
  2.54 nm grid. Rows keyed by the old raw-outline fingerprint still bind (before grid-keyed rows, so each keeps its own
  pour) and every state write re-keys all of them, untouched pours too; the apply receipt reports `state.rekeyed_rows`.
- `pcb.query` (RECOVER1): AD26's modal "Error" box (TMessageForm, TXPBitBtn "OK") is now answered through UI Automation
  Invoke; BM_CLICK left it open (ACTION_DIALOG_REMAINED_OPEN) instead of the structured `PCB_QUERY_ALTIUM_ERROR` reply.
- `project.documents.compare` (RECOVER1): the read-only compare no longer leaves changed files or a blocking prompt.
  Compile rewrote `<stem>.PrjPcbStructure`: project side files (.PrjPcbStructure/.PrjPcbVariants/.PrjPcbSettings) are
  snapshotted and restored (or removed if created) and listed in `restored_project_files`; every logical document of both
  projects is hash-guarded and any other changed file fails with `COMPARE_MUTATED_FILE`. Projects the action loaded itself
  are closed unsaved inside the action (`closed_projects`, `resource_actuals.document_paths`); projects open before the
  call are never closed or saved; a failed close ends with `COMPARE_PROJECT_CLOSE_FAILED`. `DoCompare` can raise Altium's
  Yes/No "Confirm" box even with no modified document: any Yes/No "Confirm" of the audited structure (`60f9e9ff`) raised
  inside `DoCompare` is answered No (never Yes), and the call succeeds only if every answered box had the audited content
  fingerprint (`9c89d78d`). Any other dialog is answered No or closed with WM_CLOSE and fails the call with
  `COMPARE_UNEXPECTED_DIALOG` (class, title, fingerprint, action taken; the displayed text is not captured); a failed
  dialog policy fails it with `COMPARE_DIALOG_POLICY_FAILED`. Both errors still report the file check, restores and
  closes. The dialog policy lives as long as the compare (no fixed 10 min); if its observer dies, new modal windows are
  closed with WM_CLOSE (nothing pressed) and the job fails with `COMPARE_DIALOG_POLICY_FAILED`, listing each closed
  window (class, title, fingerprint), never success after such a close. A compare on a real project can take minutes (4 min 21 s
  live): wait on the job, not on a short client timeout.
- `etch board place` reads the board outline from the collection a pull writes it to (`board-geometrys`); it read
  `resources`, so on a real pull the off-board check never ran and a move 1 m off the board was applied. Without a
  readable outline the reply now carries the warning `BOARD_OUTLINE_UNAVAILABLE` (off-board check skipped).
- `etch board place` refuses a move whose part origin lies outside the board outline (`BOARD_PLACE_OFF_BOARD`; part
  extents and board cutouts are not checked) or, without an outline, whose origin is more than 100 in from 0 on either
  axis (`BOARD_PLACE_OUT_OF_RANGE`, a sanity limit), and a read-only PcbDoc (`PCBDOC_READ_ONLY`) before any Altium
  write; writing a read-only PcbDoc raised an Altium modal that blocked the host. Every action that writes a PcbDoc
  now refuses a read-only file the same way (one shared precondition, listed once in `common_errors`; actions that reach it
  through an internal helper, such as `pcb.eco_from_schematic` and `pcb.constraints.clearance.apply`, list it too).
- `copper check` plane connections with `--rules`: each via/through-hole pad of a plane net takes its `PlaneConnect`
  rule (`InRegion` at its centre); `NoConnect` no longer joins the plane, relief values are reported in
  `coverage.plane_connect` (not judged). `PlaneConnect` is no longer listed as a native-only pour kind.
- `copper check` truncated context: a context reply cut by paging (or a block with `total` above its rows) is listed in
  `coverage.truncated` and the report is never clean (`ok` false, exit 1).
- `copper check` mask coverage: `coverage.mask_expansion` labels each kind `flag`, `context` or `assumed default`,
  counts `objects_flag` apart and states `per_object_mode: not read` (a pad/via's own mask mode is judged by the rule).
- `copper check` pad shapes (OFFCHK2A): `pcb.routing.context` with `obstacles` lists every pad overlapping the obstacle
  area in its pads block (any net), with `corner_radius_mm` (rounded rectangle) and `layers` (copper layers whose pad
  differs from top, incl. removed pads); the check judges rounded corners and each differing layer by its own shape,
  and box-only pads give no MinimumSolderMaskSliver rows (`coverage.boxed` counts them).
- `copper check` mask slivers with `--rules` (OFFCHK1B): each pad/via takes its mask expansion and via tenting from
  the board's `SolderMaskExpansion` rule (highest-priority match) instead of the assumed 0.1016 mm, so a board with
  `EXPANSION=0` no longer gets false MinimumSolderMaskSliver rows; `coverage.mask_expansion` names the source.
- `copper check` (OFFCHK1): through-hole pads known only as obstacle bounding boxes (box incl. relief ring) give no
  ShortCircuit rows (as for Clearance; the note names them), and a truncated context adds a note.
- `etch board apply` keeps Altium's default-named rules (catch-all `PlaneConnect`, `PolygonConnect`, ...) when the file
  declares other rules of their kind; a new top-level `remove_rules` list names a default rule to remove explicitly.
  A `remove_rules` name that is no longer on the board is a reported no-op (a second apply of the same file changes
  nothing); naming every rule of a kind Altium re-creates on save/reopen is refused instead of silently kept; the
  catch-all `BoardOutlineClearance` is kept like the other defaults. The `BOARD_RULE_KEPT_NATIVE` warning names
  removable defaults and last-of-kind rules in separate clauses.
- `etch board place` restores the exact bytes of `.etch/state.json` (local or host) when the move or re-plan fails or
  the apply is refused before it starts, or the Worker reports it rolled back. When the apply outcome is unknown (lost
  connection, timeout, interrupted job, plugin restart mid-job, undecodable Worker reply, Ctrl-C) the state is kept and
  the error says it may be stale; a failing restore is attached to the original error instead of replacing it.
- `COPPER_TRACK_CONTAINED` names the contained tracks that already exist on the board (id, layer, coordinates) and
  says to keep only the longer track in the desired file, whichever of the two is on the board.
- Copper plan (R2): a route that design/route.py refused (e.g. ROUTE_VERIFY_SHORT) no longer reads as "delete the
  net's last good copper": `copper_ir.plan` emits a `blocked` op (reason route_refused, codes) and apply leaves that
  net and its state alone. Two resources with the same address are refused (COPPER_ADDRESS_DUPLICATE) instead of the
  later one silently replacing the earlier.
- Copper DRC reply (R5): `drc` carries the absolute `unrouted_total` / `unrouted` next to the delta and a `clean` flag
  (no new rows and nothing unrouted); `status` is `unrouted` when no rows were added but connections remain. A board
  write without a DRC report is no longer checkpointed as clean (`no_drc`).
- Copper DRC reply: `clean` now always equals `status == "clean"`; a native reply without `unrouted_total` (older
  worker) no longer reports `clean: false` forever. `unrouted_total` is board-wide. COPPER-WORKFLOW.md documents the
  `blocked` plan op (one refused path blocks the whole net).
- `etch check --drc`, `etch eco` and `etch sync` on a local project use the PcbDoc(s) the project lists (nested folders included), never an unlisted sibling; no listed or a missing listed PcbDoc is an error, not an empty passing DRC. Copper `accepted_drc` waivers match exactly (R1 never matches R10, Python and native) and are part of the copper plan hash: a waiver added, removed or edited after planning makes apply refuse with PLAN_STALE (reason accepted_drc_changed); re-plan. Behaviour change: on a row whose objects are or belong to components, an `object` waiver now matches only an exact designator or the row's full descriptor; pad-level (`X1-4`), partial-descriptor (`Pad R1-1`) or net-name waivers on such rows no longer match (they block or show in accepted_unmatched): rewrite them as the designator (`R1`) or the full descriptor.
- Document close (F37, F28 family): an `IClient.CloseDocument` that throws (MbaDoc E_UNEXPECTED 0x8000FFFF after a
  successful action) but leaves the document closed no longer fails the job with DOCUMENT_LIFECYCLE_FAILED. It is booked
  as the advisory lifecycle finding `DOCUMENT_CLOSE_THREW` (stage first-close-threw / first-close-threw-retried /
  retry-threw-closed / direct-close-threw, HRESULTs), a job warning and `actual.close_incident_count`, all readable without
  the profiler. A close still fails when the document stays open.
- `plan-copper` refuses a desired file with a track lying inside a longer same-net, same-layer, same-width
  track (`COPPER_TRACK_CONTAINED`, both member ids in the message; Altium kept only one and the apply failed
  `COPPER_APPLY_VERIFY_FAILED`); `compile_routes` drops such inner tracks and notes them (BATCH-FIX6).
- `apply-copper` repours every unshelved pour whose outline box overlaps the changed copper on its layer after
  the write and before the save and the after-DRC, and lists them in `repoured` (reply and receipt) (BATCH-FIX6).
- `apply-copper` with its DRC no longer fails "Object accessed after being destroyed": the plan, nets and pours come
  from a board walk taken after the before-DRC; the overlapping pours are marked invalid and repoured with
  `RepourAllPolygons` (no `IPCB_Polygon.Rebuild`); a native failure after the DRC is `COPPER_APPLY_STEP_FAILED`
  with `details.step` (rewalk, pour_scan, write, repour, save_reopen, readback) (BATCH-FIX6G).
- PCB-family documents shown in a job (BATCH-FIX23, F22/F28): `pcb.maintenance.run` no longer shows the PcbDoc
  for repour-all, reanalyze-nets or reset-error-markers (only gloss runs on the current view; the marker reset shows
  it itself). A PcbDoc, MbaDoc or PcbLib shown in a job is now followed by an idle pump, and every close of such a
  document in the same job (including the lifecycle finish) pumps until idle first and retries the close once.
  Before, a view built and closed in one main-thread pass could fault ADVPCB on the save/reopen close.
- ECO report side file (BATCH-FIX24 F32): the `pcb.eco.preview` and `pcb.eco.describe` catalog text now states that
  both write Altium's comparator report to `report_path` (default `<work root>\_eco-reports\<pcb>-<id>.txt`) and
  return that path as `report_path`.
- IntLib output (BATCH-FIX24 F33): `library.package.compile` refusal `INTLIB_OUTPUT_MISSING` names the IntLib Altium
  actually wrote (the LibPkg output path, else `Project Outputs for <name>`, fresh since the compile) in the message
  and as `native_output_path`, so the caller can retry with that `output_path`.
- Scaffold outline hint (BATCH-FIX24 F34): `project.scaffold.plan` refusal `PCB_OUTLINE_REQUIRED` says to set
  `desired.schema` to `org.etch.project-scaffold` (or pass `vertices_nm`) when `vertices_mm`/`vertices` arrive unconverted.
- Parallel host installs (BATCH-FIX24 F35): `etch-dev-install-host.ps1` and `etch-dev-reload.ps1` write one build log
  per instance (`last-build-<id>.log`) instead of the shared `last-build.log`; a per-instance install never walks
  another instance's `worker\shadow` folder, and the tree owner check skips entries that vanish mid-walk.
- Sign-in windows (BATCH-FIX21 F27, OWNER H240): a sign-in window is closed by WM_CLOSE with no input (at most the
  exact Cancel), the incident is recorded and the job fails with `ALTIUM_SIGN_IN_REQUIRED` and the hint to sign in
  to Altium yourself, then retry; no advisory pass, no resubmit. A parent dialog of an after-child chain that turns
  into a sign-in window now records the incident (`denied-closed`) before the action fails the same way.
- Upgrade families (BATCH-FIX21 F18): the `operations` limits said `plan.review` was not live-proven; it is
  (LIVE-SWEEP2, job 72eae6dc, reviewable, 0 blockers). The limits text now says so; the routes are unchanged.
- `bom.validate` (BATCH-FIX21 F29): a `bom_path` that is a native Altium `.BomDoc`, a spreadsheet or any
  extension other than `.csv`, `.json`, `.txt` or none was parsed as CSV and produced misleading findings. It is
  now refused `422 BOM_FORMAT_UNSUPPORTED` before the project is opened, with a pointer to `bom.export`.
- Relocated SchLib (BATCH-FIX22 F30): `schematic.sheet_plan.plan`/`apply` and `schematic.sheet_book.plan`/`apply` accept
  a library copied or moved away from its published path without editing the identity ledger (`library_hashes_path`):
  with no `library_key`, a path missing from the ledger is matched to the one published identity whose
  `native_sha256` equals the bound file's bytes (entries with those bytes must agree on `bundle_content_hash`). The
  result carries the advisory warning `LIBRARY_RELOCATED` (outside the plan hash); an explicit `library_key` still wins.
- Failed-job timings (BATCH-FIX22 F31): when an action throws, the dispatcher books the elapsed time on the stage
  that was open (`dispatch_preflight` or `native_action`) and restarts the stage timer, so `lifecycle_finish` no
  longer includes the action's own time.
- `project.compile_incremental` (BATCH-FIX20 F26): `previous_snapshot_path` is now marked required in the catalog,
  the generated params and the action schema (the call always refused without it, FIELD_REQUIRED); the param
  derivation counts a getter that reads its field with `?? throw` as required, which also marks
  `project.semantic_diff` `before_path`/`after_path` required.
- Compatibility summary (BATCH-FIX17 F21): `GET /v1/altium-compat` listed the family `test` of the overlay's
  test-only diagnostics, so `etch upgrade status` reported a phantom unqualified family. Families now come from
  `AltiumCompatCore.QualifiableFamilies`, which leaves out `available-test-only` capabilities.
- Paging (BATCH-FIX17 F19): reads without a native page (`pcb.routing.context`, `pcb.routing.quality` and the other
  limit-only reads) answered a truncated result with `next_page: null` and no way on. `result.paging` now adds
  `total` and `next_calls`, complete params sets that together cover every row: `area_mm` strips (ceil(total/limit),
  at most 16, along the longer side; boundary objects come back in both strips) for the routing reads, else one call
  with `limit` = total. The hint names both.
- Maintainer list (BATCH-FIX17 F18): `MAINTAINER_PROVEN` matches what was proven live on Altium 26.12.2.9:
  harness-multiboard covers `harness.document.inspect` + `harness.document.create` only (multiboard writes moved to
  its limits); new entries variant-bom (`design.variant.pull`, `bom.activebom.apply`, `design.variant.apply`),
  multiboard (`multiboard.native_types`, reads only) and project-state (`project.options.pull`). The signed
  `config/etch-altium-compat.json` follows at the next release build.
- Variant apply rollback (BATCH-FIX17 F23): a faulted `design.variant.apply` re-pulled into its `observed_bundle_path`
  input. The bundle's bytes are now kept before the apply (`InputFolderGuard`) and restored after the verification
  pull; the rollback fails unless the folder is byte-identical (journal `observed_bundle_rollback`).
- Sheet plan (BATCH-FIX17 F24): `schematic.sheet_plan.plan` returns an advisory `warnings` entry
  `NEW_SHEET_TOP_LEVEL` when a new sheet joins an existing project and no sheet symbol names it (it would compile as
  an extra top-level sheet). Never a blocker; outside the plan hash.
- Maintainer list (BATCH-FIX17 F18, QUALIFY-ALL2): harness-multiboard adds `multiboard.assembly.initialize`,
  draftsman adds `design.draftsman.pull` (a lossy read); new entries operations (`plan.attribution.query`;
  `plan.review` not live-proven), schematic-state (`schematic.refresh`) and state (`schema.inspect`).
- Project group switch (BATCH-FIX16, F17): `workspace.project_group.import`/`export` report the documents their
  `Import_FromFile` switch closed (`resource_actuals.workspace_switch_released_paths`: in-root documents open before
  and closed after, plus an unsaved previous "Project Group N.DsnWrk"), and the job lifecycle accepts exactly those as
  released instead of failing 422 DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED. Export now refuses 409
  PROJECT_GROUP_UNSAVED_CHANGES when an open document is modified, before writing the file.
- Project group export (BATCH-FIX19, F17b): the unsaved-document check ignores the current workspace .DsnWrk itself
  (workspace.open_project dirties it; the export writes it), so export after open_project, to a new path or in place
  with `if_hash`, no longer refuses 409; any other modified document still refuses PROJECT_GROUP_UNSAVED_CHANGES.
- `harness.inspect` (BATCH-FIX16, F20): harness design documents whose adapter does not implement
  `DM_HarnessConnectorCount`/`DM_HarnessNetCount` read those counts as null instead of failing 500.
- Tests (BATCH-FIX16): every test that builds or runs a .NET tool project holds its project lock, and the shared
  Etch.ProviderData lock first when the project references it (`tests/dotnet_build_lock.py`); the ProviderDataCli
  build in `providerdata_cli.ensure_cli` is locked and rechecked, so pytest-xdist workers no longer build one obj/ twice.
- OutJob runs (`outjob.run`, `schematic.export` and the other OutJob-backed exports) keep a bracketed file name in
  Status Report.Txt whole: `Generated File[[Project Physical Documents].dwg]` was cut at the first `]`, so a DWG
  Altium wrote failed 422 `REPORTED_OUTPUT_MISSING`. The `schematic.export` docs now state that `output_medium` is
  required (400 `FIELD_REQUIRED` without it).
- `schematic.sheet_plan.apply` adds a new sheet to an existing project: one SchDoc (template copy or Altium's native
  new sheet) through `IProject.DM_AddSourceDocument` and a native project save, instead of a whole-project scaffold
  that refused the non-empty project folder with DESTINATION_NOT_EMPTY (BATCH-FIX13 F13).
- A new candidate sheet without `template_path` is Altium's native new SchDoc (as `project.scaffold` makes it); the
  apply no longer fails TEMPLATE_REQUIRED at scaffold time (BATCH-FIX13 F11b).
- `schematic.sheet_plan.plan` accepts `template_path` and checks the new sheet's source at plan time: a non-.SchDoc
  template (e.g. AD26 .SchDot) is a TEMPLATE_INVALID blocker, a missing one TEMPLATE_NOT_FOUND; the reply's
  `new_sheet` names the source and whether the sheet joins the existing project (BATCH-FIX13 F8).
- AltiumEnumTests `lookup_cost_bounded` takes the fastest of 5 rounds, so a loaded host no longer fails the 200 ns
  bound on one slow round (BATCH-FIX13 F9).
- Parallel pytest workers run the PluginCoreTests build one at a time behind a file lock in its obj folder (no more
  IOException on PluginCoreTests.runtimeconfig.json under xdist) (BATCH-FIX13 F12).
- `schematic.sheet_plan.pull` returns the plan bound to the sheet it was pulled from (`bindings.prior_sheet_state` =
  the sidecar `sheet_state_hash`; reply adds `prior_sheet_state` and `pulled_plan_sha256`), so pull -> plan is a
  no-op plan instead of PLAN_STALE "prior_sheet_state=new but native/state already exists" (BATCH-FIX13B F15).
- Placement dry-run (PLACE-TOL1): `bind_declared` and `apply_placement_moves` (`etch board place`) compared poses in
  exact nanometres while design.pcb.plan tolerates half a native unit, so Altium's 1 nm readback rounding (declared
  24229999 nm, read 24230000) showed a phantom move. Both now use the planner's `design_plan.HALF_NATIVE_UNIT_NM` per
  axis; a real move (e.g. 0.01 mm) is still reported and rotations still compare exactly (modulo a turn).
- Compile guard (BATCH-FIX14, F7): `project.documents.compare` and every `CompileLeased` caller no longer refuse
  409 UNSAVED_DOCUMENT_CHANGES on a candidate sheet that the call's own project open or source load registered and
  Altium flagged modified on load; only a sheet open at invocation counts as user-open. The load-time flag is still
  checked (disk hash + primitive census) and cleared after compile.
- Read-only lifecycle (BATCH-FIX11): `schematic.pin.terminal.hunt`, `schematic.pin.terminal.svg.hunt` and
  `schematic.port_refs.inspect` record the sheets they open, so a sheet Altium flags modified during or after the open
  is closed unsaved by the job lifecycle instead of failing `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`;
  `design.state.inspect` may restore the modified flag its connectivity refresh sets (disk + design unchanged), like
  `pcb.connectivity.inspect`; `design.pcb.census` refuses a non-PcbDoc path (`INVALID_PCBDOC_EXTENSION`) instead of
  opening a PrjPcb as a board (that raised the physical-annotation Warning outside any dialog context).
- Project lookup (BATCH-FIX12 S1): the focused-project fallback of every project action and of project.compile
  never returns Altium's "Free Documents" container (404 PROJECT_NOT_FOUND, message names params.project_path); a
  string `params.project` without `project_path` is refused with 400 UNKNOWN_FIELD instead of silently using the
  focused project.
- schema.inspect / schema.migration.* and the `etch schema-*` CLI (BATCH-FIX12 S2): an input file that is not a JSON
  object (for example a .PrjPcb) is a 400 SCHEMA_INPUT_NOT_JSON naming the path, not ALTIUM_OPERATION_FAILED.
- project.scaffold.plan / .apply (BATCH-FIX12 S3): a desired document without project.name or a documents array
  (`desired: {}`) is a 400 SCAFFOLD_DESIRED_INVALID, not a KeyNotFound internal failure.
- design.route `pad()` (BATCH-FIX12): a bare pad name of a designator pin with several pads is refused with
  ROUTE_ANCHOR_AMBIGUOUS listing `X1.4#i (x, y)` candidates in mm (it silently took #0); `#i` is 0-based in ctx row
  order (pads rows, then obstacle rows) and a non-integer index is ROUTE_ANCHOR_SYNTAX. Note: copper_check and
  copper_digest name copies 1-based.
- copper_ir summary hash (BATCH-FIX12): the hash no longer depends on member order, so design.route output with kept
  input copper first and a re-normalized merge give the same hash. normalize documents that pads do not block a
  collinear join.
- `pcb.routing.quality` no longer fails READ_ONLY_INSPECTION_MUTATED_FILE on an unmodified board: its connectivity
  refresh only sets Altium's modified flag, which the read-only guard now clears (file hash unchanged) (BATCH-FIX10).
- Route compile (COMPILE-FILLET1/2): a fillet reduced to a sliver on a short leg (bench1r NRST: a 12.07 um arc
  on 5 um legs, which Altium re-cut) is now a plain corner when its radius or a leg piece it leaves is below
  0.1 mm (`DEFAULT_MIN_FEATURE_NM`, override `compile_routes(..., min_feature=)`); the reply lists such corners in
  `plain_corners`. Fillets of 0.1 mm and more are unchanged.
- Object records (BATCH-FIX8D): the polygon `name` lookup compared with `ePolygonObject`, which AD26's
  `PCB.TObjectId` does not have (`ePolyObject`); the surface probe then refused `pcb.query`, `design.show` and
  `altium.selection.get` (`enum-member-missing`). A guard test now scans every plugin source for the wrong name.
- Route DSL pair shove (BATCH-FIX8): a blocked pair refusal names exactly one blocker, the push-side one
  (`blocked by N3 track 0`); the resolver's own `blocked by` text (board outline, straight-leg hit) is dropped.
- `pcb.query` records (BATCH-FIX8): polygons, regions and rooms carry Altium's own object name as `name`
  (`org.etch.object-record` 1.3.0); the name is not in the fingerprint, so 1.2.0 locators still resolve.
- `pcb.routing.context` no longer fails `READ_ONLY_INSPECTION_MUTATED_FILE` on a freshly opened PcbDoc: its in-memory
  connectivity refresh (`ConnectivelyValidateNets`) sets Altium's modified flag, and the action now joins the read
  actions whose flag is cleared when the file hash and design fingerprint are unchanged. When the guard cannot clear
  a flag, its error evidence names why (`modified_flag_restore_refused`).
- One not-found code for the copper check (HINTS-1): a missing copper, context or rules file is `PATH_NOT_FOUND` on
  MCP too (was `COPPER_CHECK_INPUT_NOT_FOUND`, now removed), the same code the CLI input pre-check gives.
- `schematic.apply` / `schematic.plan` (and `harness.apply`, same parser) accept `if_hash` like the other apply actions (HINTS-1): `if_hash` or
  `expected_sha256` (one is required; both must name the same hash, else `INVALID_PARAMS`); the IR route
  (`ETCH_SCHEMATIC_IR=1`) checks either name against the observed sheet (`SCHDOC_HASH_STALE`).
- `copper.check` judges each track/arc by the highest-priority Width rule whose scope matches it, like native
  DRC: a segment crossing an `InRegion` rule's edge is judged by that rule alone, no longer also by the next
  matching rule (a 0.25 mm supply leg legal under a priority-1 region rule was reported against a broader
  priority-2 net rule; BATCH-FIX7).
- Build: the .NET SDK is pinned where byte identity matters, not repo-wide (no `global.json`; normal and gate builds
  keep any .NET 8+ SDK): `scripts/check_deterministic_build.sh` and `windows/build-plugin.ps1 -Release` select SDK
  8.0.424 explicitly (`ETCH_SDK_ROOT` / `-Dotnet`), print it and fail clearly without it; every build prints
  `ETCH_BUILD_SDK:` and stamps the SDK (`worker.build.sdk`). A Mac and a VM build of the same commit on that SDK give
  byte-identical Etch.Worker.dll and Etch.Plugin.dll (DET-BUILD6, DET-BUILD7).
- Removing an internal plane layer is now refused with `LAYER_REMOVE_PLANE_UNSUPPORTED` (plan blocker in
  `design.pcb.plan`, 409 in `pcb.stackup.apply` / `design.pcb.apply`; fix: remove it in Altium's Layer Stack
  Manager): live, the removal never survived save + reopen. The `LAYER_REMOVE_DROPS_PLANE_CONNECTIONS` warning and
  `operation.layer_removals` stay (STACK-REFUSE1).
- Removing an internal plane layer that still had split planes failed natively: the apply now deletes the layer's
  split planes before RemoveFromStack. The pull records them as `altium.properties.layer_removal` (nets, via/pad
  counts), and `design.pcb.plan` lists them (`operation.layer_removals`) with the warning
  `LAYER_REMOVE_DROPS_PLANE_CONNECTIONS` (nets whose vias/pads lose their plane connection; a warning, not a
  blocker). A pour on a signal layer still blocks with `LAYER_IN_USE` (STACK-APPLY8).
- Removing an internal plane layer (design.pcb.apply / pcb.stackup.apply) was always refused with `LAYER_IN_USE`,
  even for an empty plane: the in-use check counted Altium's derived split plane and its fill (the "Polygon Track"
  pullback border along the board outline and the "Polygon Region", both InPolygon). It now counts real objects
  (objects on the layer that are not polygon fill, blind/buried vias ending on it) and names them (`objects`, `object_count`). The pull
  records them as `layer_users` on the layer stack, so `design.pcb.plan` blocks the removal at plan time with the
  same `LAYER_IN_USE` message instead of planning it with 0 blockers (H215).
- `design.pcb.apply` renames a polygon pour in place: an `update` op now finds the native polygon by its observed
  (pre-apply) name and only a `create` uses the declared name (`PolygonApplyTarget`). Before, a rename created a
  second polygon with the same outline beside the old one, and the next plan showed a remove + adopt pair.
- Mirror pulls no longer delete the folder they pull from (PULL-SAFE1): `design.pcb.pull`, `design.mba.pull` and
  `design.variant.pull` replace `output_directory` (`--bundle`) on publish, and a pull whose bundle folder was the
  board's own folder deleted the board and its project. A shared check (`MirrorBundleTarget`, ProviderDataCli
  `mirror-bundle-target`) now refuses, before any read, a folder that is or contains the source document's folder,
  or a non-empty folder that is not an earlier bundle of the same `document_kind`: 409 `BUNDLE_OUTPUT_UNSAFE` with
  `reason` and `fix`, nothing moved or deleted. `design.mba.pull` also refuses a file as output
  (`BUNDLE_OUTPUT_NOT_DIRECTORY`), like the other two.
- The embedded build stamps (`Etch.NativeBuildStamp.txt`, `Etch.ReOverlay.Stamp.txt`) are written with LF on every
  OS (`EtchWriteLfFile`, `EtchLfFile.targets`): `WriteLinesToFile` wrote CRLF on Windows, so the same commit and
  toolchain gave a different plugin and worker hash on the VM than on a Mac (16 B in the resources; DET-BUILD4).
- Build: the SDK-generated sources (AssemblyInfo.cs, .AssemblyAttributes.cs, GlobalUsings.g.cs) are rewritten with LF before CoreCompile, so their PDB checksums, the PDB id and the MVID no longer depend on the build host's newline (DET-BUILD5). The build identity (system.ping and /v1/health worker.build) adds `sdk` and `ref_packs` (the .NET SDK and the resolved targeting packs, e.g. Microsoft.WindowsDesktop.App.Ref).
- `copper.check` judges a Width rule scoped `InRegion` (bare mil) offline by segment containment: a track or
  arc inside the region gets the region rule, one outside it the next matching rule, one crossing the edge both;
  such rules are no longer listed under `coverage.native_only`.
- A component class created from a room plan takes the member kind the pull resolved by name from the pulled
  component classes (they must agree, else the edit is refused); the SDK constant `COMPONENT_MEMBER_KIND` is only a
  logged fallback when no pulled class carries one (BATCH-FIX5B).
- An apply that plans 0 changes writes no `.etch-backups` copy (no write, no backup): `pcb.planes.apply` takes its
  backup only after it counted a change and its `unchanged` reply has `backup: null`; a disk change on that path is
  `PLANES_NOOP_FILE_CHANGED` (no save, no rollback), during the save path `PLANES_INPUT_CHANGED_BEFORE_SAVE`; the ECO
  apply's `no-op` reply has `backup: null` too, its backup is taken right before the native ECO write (BATCH-FIX4).
- `workspace.close_project` and `workspace.open_project` take `project` (the canonical name of the `project.*`
  actions; `project_path` stays a deprecated alias); close_project takes `project` or `project_handle`, neither is
  `PROJECT_PATH_REQUIRED`, and its schema no longer requires a path when a handle is given (BATCH-FIX4E).
- `workspace.close_project` given an `outside:<n>-<hash>` handle as `project` refuses with `PROJECT_HANDLE_AS_PATH`
  (pass it as `project_handle`) instead of `PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED`; `project_handle` is never
  path-checked (BATCH-FIX4E).
- The host's declared-path lease walk leaves a `workspace.close_project` `project` shaped exactly like an
  `outside:<n>-<16 hex>` handle to the action, so it now gets `PROJECT_HANDLE_AS_PATH` (400) instead of the walk's
  403 `PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED`; every other value, a real stream path included, is still checked (BATCH-FIX4G).
- The rules export writes a Width rule's per-layer values (`properties.layers`, each signal layer that differs from
  the first), not only the first layer's, and the board plan compares them, so export -> apply round-trips (BATCH-FIX4).
- The board plan matches a Width rule's layer entries through the board's stackup (layer id), so `BOTTOMLAYER`,
  `MIDLAYER1` or another spelling and the exported stack name (`Bottom Layer`) are one layer, not a change (BATCH-FIX4C).
- `pcb.planes.apply` with nothing to change (every layer already on its net, no region to repair) no longer saves:
  the PcbDoc keeps its hash, the reply is `status: unchanged`, `saved: false` (`saved: true` on a write); a disk
  hash change on that path is `PLANES_NOOP_FILE_CHANGED` (BATCH-FIX2, PLANE-NET1C).
- `plan_hash` is no longer an alias of `if_hash`: `design.pcb.copper.apply` and `release.run` declare it as their own
  param (the host's echo of the plan), so passing it no longer warns `PARAM_DEPRECATED`; `expected_plan_hash` keeps its alias.
- `design.pcb.copper.apply` checks the nets it received: the host sends `nets_hash` (canonical hash of the wire nets,
  `copper_apply.nets_hash`); the native write recomputes it and refuses a mismatch with `COPPER_PLAN_HASH_MISMATCH`
  (409) before the board is opened (`plan_hash` covers inputs+ops and stays a host-checked echo). The rollback block
  of `COPPER_APPLY_ROLLED_BACK` now echoes `expected_sha256` and states `byte_exact`. `fault_after` is declared
  `test-only` (was `value`).
- Route DSL (ROUTE-VERIFY1): `compile_routes` no longer emits copper that shorts or breaks clearance. With a
  `context`, every emitted path is checked against pads, keepouts, kept copper and earlier paths with the
  copper check's exact clearance. A clashing path is left out whole and listed in `reply["refused"]`
  (`ROUTE_VERIFY_SHORT` / `ROUTE_VERIFY_CLEARANCE`). Before, shorts surfaced only in a later copper check.
- `etch pull` and `etch job` take `--inline` after the verb too (`etch job <id> --inline`), as the global
  `etch --inline`: a scoped copper pull over 32 KiB is readable in full without opening the `result_file`. Before,
  argparse refused `--inline` after the verb. Callers of `etch --inline <verb>` are unchanged.

### Docs
- `workspace.close_project`: `project_handle` applies only for a project outside the work root; a project inside it
  has no handle and is closed by `project` (its path). The `PROJECT_HANDLE_NOT_FOUND` hint says so.
- One reply size rule (CLI-REFERENCE "Large replies"): a reply spills when its compact UTF-8 JSON is over 32 KiB on
  every path; the CLI prints indented JSON, so an inline print can be about 1.5x the cap.
- `copper check --rules` refuses `--clearance`/`--hole-gap`/`--mask-sliver`; `pcb.routing.context` needs `area_mm`
  (COPPER-WORKFLOW). `etch pull` of a host path needs a host `--bundle` (`PATH_NOT_ALLOWED`), `board pull` Width
  keys (`min`/`preferred`/`max`, `layers`), `etch ipc` observed.json is taken before the pad-shape pass, and
  `design compile -o` takes a file, not a directory (CLI-REFERENCE "Usage notes").

### Added
- Pours: a source-side `moved` block (`Board.moved()` returning `Moved(from_, to)`, written as `"moved"` into
  `<board>.pours.json`): `etch board place --pours` re-addresses the pour's project-state row (same fingerprint, state
  only, no board write for the move) instead of create + remove; refusals `POUR_MOVED_DECLARED`, `POUR_MOVED_UNKNOWN`,
  `POUR_MOVED_CONFLICT`, `POUR_MOVED_INVALID` (POUR-MOVED1).
- Pours: a `moved` block is shown in the plan and written only by apply (POUR-MOVED2): `--dry-run` lists the move and
  leaves the project state unchanged; apply writes the move in the same run as its board ops (expected-hash guarded),
  re-plans against the moved state and moves the rows back when the re-plan or apply fails.

- `compile_routes(..., keep_input_copper=True)` (ROUTE-KEEP1, default off): the input copper of the nets a run
  solves stays in place: an obstacle for other nets, joinable by its own net, returned first and unchanged in the
  net's resource; a new leg that clashes with it is refused per edge (ROUTE-VERIFY1), never a short. Callers that
  only add edges no longer re-declare old copper as fixed hand paths. Off, the reply is byte-identical.
- Pour rows bind by fingerprint everywhere (POUR-WRITE1G/1H): `project_state.bind_polygons` (C# `ProjectStateCore.BindPolygons`)
  binds each pulled pour to one state row, fingerprint first, then address; the overlay, `bind_pours(owned=<rows>)` and
  `after_apply(..., before=)` use it, so a rerun after apply plans nothing, a dropped pour removes only its own row, a
  board-side rename stays owned and an outline change updates the row fingerprint. `BridgeHost.owned` returns the rows
  (address -> row); ProviderDataCli `project-state-after-apply` takes `--before-manifest/--before-objects`.
- Pour adoption by source match (POUR-WRITE1D, H220): `etch board place --pours` makes every pour the source names owned on the next apply (an unchanged pour is a state-only `adopt`; summary `pours.adopt` / `pours.remove`); the CLI host reads the project state file on the host to know the owned pours; ownership never reads old `etch:` unique ids and the writer no longer stamps them on created polygons.
- POUR-WRITE1E (Flag 3 ruling, H165/H166): after an apply a created or adopted pour binds its state row by fingerprint (net + layer + outline, pour order for equal ones; `fingerprint` on the row), never by a pulled name or a re-derived address. `project-state-after-apply` takes `--desired-manifest`/`--desired-objects`.
- Pour ownership in the project state file (POUR-WRITE1C, H210 P2): `polygon` is a state-backed kind (row = address, name, last-applied hash; no marker), a deleted owned pour drops its row, and `bind_pours(owned=...)` removes an undeclared pour only when the state owns it.
- Route DSL (SHOVE-PAIR-ML1): a diff pair whose members have several auto legs joined by vias is shoved as
  one unit, leg by leg with the gap kept; the vias stay. A leg pair that cannot move refuses the whole pair
  (`pair <name> leg <k>: ...; blocked by <label>`, the first obstacle on the push side). The pair's own vias
  are obstacles for its centreline (no path back behind them). Before, only single-leg pairs without vias
  were shoved.
- Pours from source: `Board.pours()` returns `Pour("GND_BOTTOM", net="GND", layer="Bottom Layer",
  outline=board_margin("0.5mm"), order=1)` rows; `etch design compile` checks them against the stackup (signal
  layers) and the netlist and writes `<board>.pours.json` (`org.etch.pcb-pour-plan`). `etch board place --pours`
  (MCP `etch_board` `mode=place` `pours`) binds it to the pulled board by address, then name: create, update or
  no change, plus the `polygon-manager` order. New codes POUR_INVALID, POUR_DUPLICATE, POUR_ORDER_INVALID,
  POUR_NET_UNKNOWN, POUR_LAYER_INVALID, POUR_OUTLINE_UNKNOWN, POUR_MARGIN_TOO_LARGE, POUR_OUTSIDE_OUTLINE,
  POUR_AMBIGUOUS, POUR_PLAN_INVALID (docs/ERROR-CODES.md).
- Route DSL shove (`mode="shove"`): springback (a displaced route keeps its original leg outside the blocked span,
  `springback` in the record), propagation depth > 1 (`shove_limits={"max_depth": 1..8}`, `depth` per displaced
  route) and an offline DRC subset after each shove (clearance + width rule bounds, `drc` in the record; a
  violation falls back to walkaround). Default (walkaround) output is unchanged.
- Route DSL shove: `Routes(pairs=[DiffPair | (p, n)])` shoves a diff pair as one unit (the centreline is solved
  around the head, each member spliced at +-gap/2; records carry `pair`); the pair legs are recorded in the route
  lock like any leg. A malformed pair raises `ROUTE_SHOVE_PAIR`.
- `RULE_WIDTH_CCC_DEFAULT` warning (H213) in `etch design compile` (summary `warnings`, with source lines) and
  `etch board apply`: a scoped Width rule left at the `check_connected_copper` default while a competing Width rule
  that matches its objects sets it false. Warning only: exit code, plan and emitted files are unchanged.
- `etch board place <PrjPcb> --placement <board>.placement.json --rooms <board>.rooms.json [--dry-run]` writes a
  compiled Board's placement and rooms: pull, bind (each move gets the pulled position, rotation and side as `from`;
  parts already in place and equal rooms/classes drop out), `design.pcb.plan`, then `design.pcb.apply` by `plan_id`;
  unknown, ambiguous or twice-moved designators, a bad side, unknown class members, a room bound to another class
  and differing create-only room fields are refused. MCP twin: `etch_board` `mode=place` (`placement`, `rooms`)
  (IR-4C).
- Design sources declare placement and rooms: `Board.placement()` returns `Place(designator, x, y, rotation, side)`
  and `Board.rooms()` returns `Room(name, rect= | polygon=, members=, sheets=, side=)`; compile checks them against
  the netlist and the outline (`PLACE_UNKNOWN_DESIGNATOR`, `PLACE_DUPLICATE`, `PLACE_OUTSIDE_OUTLINE`,
  `ROOM_MEMBER_UNKNOWN`, `ROOM_SHEET_UNKNOWN`, `ROOM_DUPLICATE`, with the source line), snaps lengths to the
  coordinate lattice and emits `<board>.placement.json` (declared poses) and `<board>.rooms.json` (room-plan form).
- `pcb.stackup.apply` (and `etch board apply`) changes the copper layer count: a request with more or fewer rows adds
  or removes mid signal and internal-plane layers through the native layer stack (new rows give `layer_kind`), then
  sets names, copper and dielectrics with save + reopen readback; a layer native primitives use is refused with
  `LAYER_IN_USE` before any change. `design.pcb.apply` and `pcb.stackup.apply` share one helper for this
  (STACKUP-INIT1B).
- `etch sheets apply BOOK --links <board>.links.json [--footprint-library PCBLIB]` writes the compiled footprint
  library links per page (schematic.component_links plan + apply, hash-bound) in the same run, also when the book has
  no changes, and accepts the linked pages as the book baseline; `etch project complete <board>.board.json --prjpcb
  PRJPCB [--footprint-library PCBLIB]` takes the emitted board setup, initializes the PcbDoc from `<board>.mcad.json`
  (etch closes the outline) and adds the PcbDoc plus the links' PcbLibs as project members (DESIGN-EMIT2). docs/ECAD-IR.md "Flow from a compiled design to a PCB" lists
  the five commands from `etch design compile` to `etch eco` (DESIGN-EMIT2C).
- MCP: `etch_sheets` takes `links` and `footprint_library`, `etch_project_complete` takes `prjpcb` and
  `footprint_library`, with the same meaning and refusals as the CLI flags (DESIGN-EMIT2D).
- `etch sheets plan|apply`: `--template` is optional. Without it, new pages are created through Altium's
  new-document route (as `project.scaffold` does); live on AD26 both pages get the 100 mil snap grid. The
  single-sheet plan and the library actions still require a template.
- `etch pull --background <host .SchLib>` writes the publication record
  `<library folder>\published\library-hashes.json` on the host (reply `library_hashes`) like the foreground
  local pull, so `etch sheets --library-hashes` can bind to a background pull.
- `etch design compile` emits apply-ready board files next to the library bundles: `<board>.book.json` (sheet
  book from `Board.sheets()`, `Sheet.sheet_symbol`), `<board>.board.json` (board setup; rule scopes in Altium's
  stored mil form), `<board>.mcad.json` (outline + holes for `etch mcad import`), `<board>.pairs.json`
  (`pcb.diff_pairs` params) and `<board>.planes.json` (`pcb.planes.apply` internal planes). New codes
  `SHEETS_INVALID`, `SHEET_DUPLICATE`, `SHEET_UNKNOWN`, `SHEET_MISSING`, `MCAD_OUTLINE_KIND`.
- Matched Lengths rules: `pcb.rules.apply` accepts `tolerance` with units (or `tolerance_nm`) and the lengthener
  `style` by name (`90`, `45`, `mitered-90`, `round`); readback/export return the style name, re-appliable as a noop.
  `pcb.routing.quality` rules add a `matched_length` table from Altium's native routed length. New codes
  `MATCHED_LENGTH_TOLERANCE_REQUIRED`, `MATCHED_LENGTH_STYLE_UNKNOWN`, `DIFF_PAIR_NO_SIGNAL_LAYERS`.
- `pcb.rules.apply`: a re-apply whose rules already match the spec (same kind, readback criterion; no remove,
  batch_check or per-layer widths) is a `noop`: nothing is updated or saved and the file hash is unchanged.
  Known limit: a non-default Matched Lengths `style` does not survive save on AD26 and is rolled back.
- Route DSL shove (ROUTE-DSL1D-B): shove paths work with `lock=`; head legs lock as `^head`, displaced legs as
  `^by<head>` with `shoved_by` (a changed head or head area re-solves them, an unchanged run reuses every leg;
  reply `lock.shoved`). `Routes(modes=...)` takes the header's `NetClass` as key (a net key wins).
  `Routes(shove_limits=...)` (`max_routes` 4, `max_displacement` 5 mm, `max_depth` 1): over a limit the head falls
  back to walkaround with `limit` and the reason; displaced records add `displacement_nm`. New error
  `ROUTE_SHOVE_LIMIT`; `ROUTE_LOCK_MODE` now only for frozen/relock without a lock.
- Native differential-pair reads: Differential Pairs Routing rules are read per signal layer (min/preferred/max width
  and gap through Altium's per-layer getters, `layers[]` with `layer`/`layer_id`) in the rule readbacks,
  `pcb.diff_pairs.plan` and `pcb.inspect` (new `differential_pair` next to the impedance, with
  `max_uncoupled_nm`). `pcb.routing.quality` net rows add `routed_length` (Altium's native routed length, the value
  its rules and DRC use); pair rows give `routed_length_p/n` and `skew` from it (`skew_basis`), and keep the track
  sums as `track_length_p/n` and `track_skew`. The `diff_pair` rule table of `pcb.routing.quality` and
  `pcb.routing.context` has one row per net and layer with max width and gap (`layer: "*"` when all layers agree).
- Route DSL shove mode (opt-in): `Routes(mode="shove")`, `Routes(modes={net: mode})` or `path(..., mode="shove")`
  lets `.auto()` legs push earlier resolver-owned routes of other nets aside, one level, and move vias declared
  `.via(style, push=True)`; pads, keepouts, fixed paths, waypoints and other vias never move. A failed shove
  falls back to walkaround with a reason; the reply's `shove` records list displaced nets with length deltas and
  moved vias. Walkaround stays the default and byte-identical. New error ROUTE_MODE.
- Route DSL lock file: `compile_routes(..., lock=<name>.routes.lock.json)` stores each solved `auto()` leg with an
  input fingerprint (leg spec + obstacles in its area + clearances) and reuses it while the fingerprint holds,
  re-solving only changed legs (byte-identical to a fresh solve). `frozen=True` refuses a stale lock with
  ROUTE_LOCK_STALE naming the legs, `relock=True` re-solves all; new errors ROUTE_LOCK_INVALID, ROUTE_LOCK_MODE.
  The reply lists resolved/reused/stale legs and old vs new points for the preview diff.
- Route DSL resolver: `Path.auto(anchor, through=[...])` solves a leg by walking around obstacles and hugging
  them (pads, keepouts, existing copper, earlier paths, declared vias, inflated by clearance + half width). It is
  deterministic, uses 45-degree segments with arc corners, and adds no vias or layers. New errors
  ROUTE_UNSOLVABLE, ROUTE_SOLVE_BLOCKED, ROUTE_SOLVE_LIMIT, ROUTE_SOLVE_CONTEXT. Bench1: 17/18 nets, 0 new
  shorts/clearance rows. See docs/ROUTE-DSL.md.
- `etch copper fanout` / `etch_copper_fanout` (SITE-1): offline fanout sites for one part and side(s) as copper IR:
  dog-bone (leaded/SOIC/QFP), alternate escape (fine pitch: 2-4 staggered in-line via rows, each stub at its own
  net-class width, wide pins in row 0, 45 degree legs joined by arcs, H197; side pitch from distinct SMD pad positions) and an exposed-pad via array (tented bottom by default). Every stub and via is judged by the copper check;
  a site that would make a Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver or ShortCircuit row
  is refused with `FANOUT_SITE_REFUSED` naming pin, rule, against, measured/required. `--tent auto` tents a via side
  instead where its mask would make a sliver (TENT-1). Lengths with units (H169). Exit 0 planned, 1 refused, 2 input.
- Route DSL (`etch_for_altium.design`: `Routes`, `ViaStyle`, `Placement`, `compile_routes`, `pad`, `mark`, `at`):
  hand-drawn copper written as Python and compiled to copper IR for copper plan/apply and `etch copper check`.
  Paths are anchored to pads, every length has a unit, and the corner styles are 45/45-arc/90/90-arc/any. Bench1 signal copper
  takes 44 lines instead of 93, and style 45 reproduces the hand rows of the copper check. See docs/ROUTE-DSL.md.
- `etch pcb place-audit` (PLACE-AUDIT1B): routing channels between facing obstacles (capacity vs nets crossing,
  `PLACE_CHANNEL_CONGESTION`) and fine-pitch IC escape (top, via or blocked: `PLACE_ESCAPE_VIA`,
  `PLACE_ESCAPE_BLOCKED` naming the blocking pads). Assumed rules come from the new profile keys
  `placement.channels.*` and `placement.escape.*`; `--plan-out PATH` (MCP `plan_out`) writes
  `org.etch.placement-plan` (schemas/placement-plan.schema.json).
- `etch pcb place-audit` (PLACE-AUDIT1A3): a decoupling cap must serve a supply net (IC power pin, else
  `placement.decoupling.supply_net_patterns`); NRST and oscillator load caps are no longer decoupling caps.
- `etch pcb place-audit` (PLACE-AUDIT1A4): its five finding codes (DECOUPLING_*, PASSIVE_SIZE) are in
  docs/ERROR-CODES.md with a fix hint; over MCP `drawing_profile` is a confined input path.
- `etch pcb place-audit SOURCE` (PLACE-AUDIT1A): advisory decoupling-cap audit (served IC pin, edge distance, side,
  ground-via distance, smallest value nearest) and passive-size audit (R/C/L above `placement.passive_size.default`
  without a `size_reason`); new drawing-profile section `placement` (docs/DRAWING-PROFILE.md); exit 0 with findings.
- `etch copper preview --diff BEFORE AFTER` (VIEW-1B): per-layer diff render of two copper states (BEFORE copper or
  a routing context, AFTER copper or a copper plan): unchanged dimmed, added green, removed red, moved/changed amber;
  a pure move (same net/kind/layer/width within `--max-move`, default 2mm) is `moved` with its max displacement in
  mm, not added + removed. `--html` writes one self-contained owner page (inline SVG per layer, table of changed
  objects with length delta). MCP twin: `etch_copper_preview` `diff`/`html`/`max_move`.
- `etch copper preview` / `etch_copper_preview` (VIEW-1A): offline SVG (`data-id`/`data-net` per primitive)
  and 1024 px PNG crops (`--region` with units, `--focus-net`, `--focus-violations`) of the copper JSON that
  `etch copper check` reads, in Altium colours with an mm grid, pad names and violation markers numbered as the
  check rows. See docs/COPPER-WORKFLOW.md "Copper preview".
- `validate-sheet-plan` runs an offline schematic compile check (SCH-CHECK1): `NET_MULTIPLE_NAMES` when net
  labels, power ports, ports, sheet entries or harness members (carrier.entry) give one sheet net several names
  (Altium's eError_MultipleNamesForNet, BENCH1 B5/B6), and `HARNESS_FILE_NOT_SHEET_NAMED` when a harness
  definition file is not named after a sheet that holds its connector (B3). Findings name the sheet and object.
- `pcb.rules.apply` writes Board Outline Clearance rules (B14): kind `board-outline-clearance`
  (`eRule_BoardOutlineClearance`) with `gap_nm`, read back after close/reopen and pulled in the apply shape, so a
  board-setup round trip keeps it; it was `RULE_KIND_UNSUPPORTED` before. The design header compiles the kind
  without a register gap and `etch board` names it `BoardOutlineClearance`.
- `etch lint SHEET.SchDoc` reports advisory layout rows (SCH-LINT2B) under the new report key `advisory`:
  designator/comment text over a part body, pin, wire or other text, overlapping part bodies, and texts with
  autoposition off. Each row carries kind, sheet, designators, location in mil and a fix hint. Advisory only:
  status, errors and exit code are unchanged. New `--symbols LIB_BUNDLE_JSON` gives the symbol bodies and pins
  (placed rotate-then-flip); text boxes use an approximate font metric (65 mil per character, size pt x 10 mil).
- `pcb.rules.apply` width rules take per-layer values (RULES-LAYERWIDTH): `properties.layers` =
  `[{layer, min, preferred, max}]` (unit strings; board name or MIDLAYERn), written through the native per-layer
  setters; unnamed layers keep their values; reply `layer_widths` read back per signal layer after reopen. New codes
  `WIDTH_LAYERS_INVALID`, `WIDTH_LAYER_NOT_SIGNAL`.
- The PCB designator default lives in the drawing profile (H188, DESIG-PROFILE): rule `board.designator.visible`
  (etch-default false). The bridge fills `show_designators` from the active profile at the creation sites
  (`pcb.eco_from_schematic`, `design.snippet.place.apply`, `pcb.room.apply`/`pcb.room.verify` overlays) when the call
  omits it and echoes `designator_profile: {name, hash}`; an explicit param wins. `pcb.room.apply` and
  `pcb.room.verify` take `show_designators` for the overlay designator default.
- PCB designators are hidden by default (H187, DESIG-HIDE-DEFAULT): `pcb.eco_from_schematic` and
  `design.snippet.place.apply` hide the designators of components they create (`show_designators: true` opts in);
  a `design.pcb.apply` designator overlay without `visible` means hidden. `pcb.silkscreen.plan/apply` take
  `designator_visibility: hidden|shown` (all or the named `components`, read back after reopen;
  `DESIGNATOR_VISIBILITY_INVALID`, `COMPONENT_NOT_FOUND`, `SILKSCREEN_READBACK_MISMATCH`).
- Schematic save receipts report `output_content_sha256` next to `output_sha256` (SAVE-HASH): SHA-256 of the
  SchDoc with only the per-save volatile ids masked (CFB root CLSID, document UniqueID, PinUniqueId UniqueIDs), equal
  across two saves of the same op; `null` for a missing or non-compound file. Reported only; never an observe source,
  write guard or change detector (`if_hash`/`expected_sha256` stay the raw file SHA-256).
- `etch copper check --rules` also judges Width and ShortCircuit (DRC-1C). Width: each track/arc against its
  rule's value for the object's layer (`TOPLAYER_`/`BOTTOMLAYER_`/`MIDLAYERn_` `MINWIDTH`/`MAXWIDTH`), else
  `MINLIMIT`/`MAXLIMIT`; rows carry `limit` and `layer`. ShortCircuit: different-net copper touching on one layer
  (incl. pad/pad) unless the matching rule allows it; without `--rules` shorts still count. Objects a higher-priority
  rule outside the scope subset may match are left to native DRC. BENCH1: 0 native-only rows in every class.
- `schematic.inspect` and the schematic state encoder read a signal harness's type from its stored record
  (`ExportToParameters` field `HarnessType`) and no longer call `GetState_HarnessType`, which inferred a missing type
  and set the sheet's modified flag. A harness with no stored type reports `harness_type` null and
  `harness_type_absent` "not stored: ..." (INSPECT-DIRTY2).
- `schematic.inspect` names where a read dirtied the sheet (INSPECT-DIRTY): a `READ_ONLY_INSPECTION_MUTATED_FILE`
  error now carries `details.evidence.first_modified_flag_step` (primitive index, object id, getter step, last clean
  step). Live it pointed at the signal-harness type getter on a sheet whose harness type was not yet stored.
- Offline copper check with the board's rules (DRC-1, owner H183). `etch copper check --rules FILE.RUL` (and
  MCP `etch_copper_check` `rules`) judges Clearance, HoleToHoleClearance, MinimumSolderMaskSliver, ViasUnderSMD and
  UnRoutedNet with the highest-priority matching rule from a `pcb.rules.export` file through a scope subset (All,
  InNet, InNetClass, InComponent, OnLayer, IsVia, IsPad, And/Or); rows name their rule. Every reply carries
  `coverage` (checked classes, native-only rules with reasons, disabled rules); `--drc-options` (a `pcb.drc` reply)
  marks rules the native batch DRC does not run. BENCH1: 0 native-only rows vs native DRC.
- `design.pcb.apply` move: board tracks Altium drags or re-IDs on the moved part's own pad nets are accepted when
  the segment geometry is unchanged or every changed segment touches a moved pad (+0.01 mm); listed as receipt
  `pad_net_changes` (address, net, counts). All other churn stays UNRELATED_BOARD_CHURN (CHURN-1).
- `design.pcb.apply` move: on a moved part's pad net, a collinear re-split or merge of board tracks (same layer,
  width and ends; split point on the line within 0.01 mm) is a re-ID, not churn; `pad_net_changes` rows gain
  `collinear` (segments it explains). UNRELATED_BOARD_CHURN detail counts hidden rows (`pointers_more`,
  `addresses_more`) and the message says "and N more" (CHURN-2).
- `etch pull --only` with a relative path resolves against `ETCH_CALLER_CWD` (wrappers export it), else the
  cwd; a relative ETCH_CALLER_CWD is refused (CALLER_CWD_INVALID) (CHURN-1).
- Sparse PcbDoc patch: component family (OWN-7). `etch pull Board.PcbDoc --select C14 --only FILE` selects a
  placed component by designator; the patch moves, turns or flips it (`at` as unit strings, `rotation` in degrees,
  `side`), and `etch release plan/apply Board.PcbDoc FILE` plans one component update plus a
  `component_follow_ops` row per footprint copper resource that moves with it. Locked components, non-placement
  edits and ambiguous designators are refused with named codes (`PATCH_COMPONENT_LOCKED`,
  `PATCH_FIELD_NOT_WRITABLE`, `SELECT_DESIGNATOR_AMBIGUOUS`).

### Changed
- Deterministic Worker/Plugin build (DET-BUILD1): the same source built with the same arguments gives the same
  `Etch.Plugin.dll` / `Etch.Worker.dll` bytes, so a recorded dll hash proves which code an instance runs. The build
  time is no longer stamped by default (`worker.build.built_at` is null unless `-p:EtchBuildTimeUtc` is passed);
  the tree root is path-mapped to `/_/etch/` and SourceLink is off. `scripts/check_deterministic_build.sh` checks it.
- `etch board pull|apply` (and MCP `etch_board`) take a host `.PrjPcb` (`C:\...`) like `etch outputs`:
  the project is used in place (no staging, no pull back), `--pcb` is project-relative or a host path (default:
  the one PcbDoc the project lists), `--file` defaults to the current directory (BOARD-HOSTPATH1).
- `etch copper fanout` (SITE-1A9): a context whose `obstacle_area_mm` does not cover a site's area (via, stub,
  clearance) is refused with `FANOUT_CONTEXT_UNCOVERED` naming the area, never planned through unseen pads (a
  component-scoped context used to plan U1 vias through C9/C11). `--part` is repeatable (MCP `part` takes a list):
  several parts in one plan, earlier parts' sites are obstacles, one resource per net, `parts`/`shared_nets`.
- Copper inputs (`plan-copper --actual`, `copper fanout/check --copper`) accept the stored `design.pcb.pull` reply
  (spill shape with `result_file.local_path`, job envelope, raw `copper_routes`), normalized inside.
- `etch copper fanout` (SITE-1A8, owner H206): neck-down. A stub that does not fit at its net's preferred Width
  necks to the widest width that clears (never below the Width rule's min) for as short as needed from the pad, then
  runs at preferred width; sites report `neck` (count, width_mm, length_mm) and the reply lists `necks`. Adjacent
  0.5 mm-pitch power pins with min 0.2 / preferred 0.4 mm both get sites; min = preferred keeps the old refusal.
- `etch copper check` (COPPER-ARCROWS): one row per (class, rule, object pair) instead of one per arc chord sample.
  A merged row keeps the worst gap and its location and adds `samples`; counts and `blocking` count merged rows
  (a 45-arc Bench1 route: Clearance 47 -> 11, ShortCircuit 35 -> 8 rows, as many as distinct pairs).

### Fixed
- No caller mixes `RemovePCBObject` on violation objects with the native `ResetAllErrorMarkers` any more
  (REMOVE-RESET2). Every path that runs DRC clears its violations with the remove-only `ClearTransientViolations`:
  `pcb.drc` and its collision pass, the `render.document` `drc` cleanup, the component-state capture and the guard DRC
  rows of the guarded writes (modified flag kept). The native reset after a DRC pass faulted ADVPCB.DLL (REMOVE-RESET2D
  on a ~814-violation board; REMOVE-RESET2E: `render.document drc` on Bench1, also on main). The native reset stays
  for `pcb.maintenance reset-error-markers` and the pre-save clear, which run no DRC. `design.pcb.copper.apply` takes the test-only rollback canary
  `fault_after: "drc"` (`500 INJECTED_FAULT` after the after-pass guard DRC, byte-exact rollback; any other value, or
  `drc` false, is `400 COPPER_FAULT_AFTER_INVALID`).
- `etch design compile` checks the nets the header names again: the check read a key the IR does not have and
  never ran. A rule scope `InNet('...')`, net class member, diff pair net or plane net missing from the netlist is
  `HEADER_NET_UNKNOWN` with the source line of each header item (BATCH-FIX2).
- `etch design compile` refuses a Symbol with more than one current footprint model (`model_type` PCBLIB,
  `is_current` not False; the bundle form defaults it to True): `SYMBOL_CURRENT_MODEL_MULTIPLE` names the symbol
  and models with the source line. Altium keeps one current model, so such a symbol drifted on apply
  (BATCH-FIX3). The header net check now also has plane-net tests (H215).
- Internal planes: `design.pcb.apply` (layer stack `plane_net_address`) and `pcb.planes.apply internal_planes` set
  only the layer's plane net; the split-plane region Altium derives on that layer kept its old net or none through
  save/reopen, so vias of the plane net reported NetAntennae. Both writers now give the region(s) the plane net (a
  layer without split lines: its one region; with split lines: regions on no net or the old plane net), a layer
  already on its net still repairs its regions (`op: assign-regions`), the planes readback lists a region left off
  the net as `plane-region`, and the layer-stack snapshot reports such a plane as on no net so a plan re-applies it.
- Guarded PCB writes (copper, route, plane, teardrop apply), every PCB pre-save clear and `pcb.maintenance.run`
  `reset-error-markers` drop DRC violation objects
  through the native `PCB:ResetAllErrorMarkers` only. Removing them with `RemovePCBObject` before that reset faulted
  in ADVPCB.DLL after a large DRC pass (access violation, or E_UNEXPECTED in the next `CloseDocument`). The guard DRC
  resets right after it reads its rows and keeps the document's modified flag. Rollback no longer stops at a failed
  close: it restores the backup, checks the disk hash against the backup hash and reports `close_error`,
  `document_held`, `backup_sha256` and `disk_equals_backup`; a document Altium still holds is `ROLLBACK_FAILED`.
- `etch copper fanout` no longer sizes stubs from the net's Width rule alone: with `--rules FILE.RUL`
  (MCP `rules`) the board's Width rules judge each stub by net, layer and `InRegion` scope, so a region-scoped rule
  such as a power-pin neck rule is honoured instead of the board-wide width. Scopes it cannot judge offline or
  stubs that straddle conflicting rules are refused with FANOUT_RULE_SCOPE_UNSUPPORTED / FANOUT_RULE_SCOPE_STRADDLE
  (FANOUT_RULE_WIDTH out of range); the rules set the mask sliver (`--mask-sliver` with `--rules` is
  FANOUT_RULES_CONFLICT, a bad file FANOUT_RULES_INVALID).
- `etch board place --rooms` on a board without rooms no longer rolls back with DESIGN_CONVERGENCE_FAILED: a
  room etch creates no longer compares `native_rule_kind` (the host derives the confinement kind itself; a board
  with no room has no donor to copy it from, so the desired row said null and the readback blocked every new room).
- `etch board place --rooms` with several new rooms in one apply no longer fails with
  ROOM_PRIORITY_UNACHIEVABLE: the room edit model now writes creates in the native writer's order (deletes first,
  then rooms by ordinal address; each create lands at priority 1 and moves the others down) instead of the edit
  order, so the predicted priorities match the board.
- `etch board place` no longer fails at `design.pcb.plan` with FIELD_REQUIRED `observed_bundle_path`: the plan
  call now sends `observed_bundle_path` (the pull's host folder, the local pull root in local mode) and
  `migration_registry_fingerprint`. A test checks every bridge call the verb makes against the host's own
  action schema, so a stubbed bridge cannot hide a missing field again.

- `etch board apply` compares rules the way `pcb.rules.apply` rewrites them: unstated properties count as the
  writer's defaults, so a read-back board (Bench1R ir6) no longer plans 6 rule writes; board-only classes are
  reported `board-only` instead of a warning (RULE-COMPARE1).
- `etch board apply` (and `--dry-run`) refuses a rule priority outside 1..n of its kind (n = the kind's rules after the apply) or repeated within a kind with RULE_PRIORITY_INVALID before any write; `etch design compile` refuses the same in the source with its line. The stackup plan ignores `is_stiffener` false and a read-back type-0 dielectric where the file gives none, so an unchanged stackup plans 0 changes and is not re-saved (BOARD-PLAN-CHECK1).
- `pcb.rules.apply` (and `etch board apply`) accepts and writes rule `priority` instead of refusing it with
  `UNKNOWN_FIELD`: the rules of a kind are re-added in the requested order, the stored order is read back after
  save/reopen (`RULE_PRIORITY_READBACK_MISMATCH`), bad priorities are `RULE_PRIORITY_INVALID`; a priority change alone
  is a planned rule change, a file without `priority` keeps the board order (RULE-PRIORITY1).
- `etch board apply`: a section absent from the board-setup file (no `rules` key) no longer plans removing every
  rule of the board; it leaves that section untouched, and an explicit `[]` removes what etch may remove. The last
  rule of a kind Altium re-creates on save/reopen (its default rules, e.g. NetAntennae) is never planned for removal
  (that rolled back with RULE_READBACK_MISMATCH); it is kept with a `BOARD_RULE_KEPT_NATIVE` warning.
- `workspace.open_project` no longer leaves the SCH/PCB documents it loads flagged modified: loading set Altium's
  modified flag without any edit, so `etch board apply --dry-run` on a host project left its SchDocs modified and the
  next `close_project` refused (409 UNSAVED_DOCUMENT_CHANGES). For each document the job brought up it records the
  disk hash before the load and the in-memory fingerprint right after it, and clears a load-only flag without saving
  under the same rule as the ECO loader (after the load, after the compile, after idle); a document open at job start
  or changed on disk or in memory stays modified. The reply reports each case in `document_load_transient`.
- The board-setup emitter (`<board>.board.json`) writes rule scopes with the IR's unit-suffixed lengths instead
  of Altium's stored bare mil, which `etch board apply` -> `pcb.rules.apply` refused with
  `RULE_SCOPE_UNIT_REQUIRED`; the writer converts. A `Rule` scope with no Altium encoding is `RULE_SCOPE_INVALID`
  with its source line at compile, and `etch board apply` treats a pulled bare-mil scope and the source's
  unit-suffixed scope of the same region as equal (a 0.01 mm shift still writes the rule).
- `etch mcad import` (and MCP `etch_mcad` mode=import) takes a host `.PrjPcb` (`C:\...`) like `etch board`
  instead of failing with FileNotFoundError: the project is used in place (no staging, no pull back),
  `--pcb` is project-relative or a host path, else the one PcbDoc the project lists (MCAD-HOSTPATH1).
- `pcb.stackup.apply` readback no longer fails on lengths AD26 stores on its 2.54 nm coordinate grid: copper
  thickness and dielectric height requests are converted to the native coordinate the way the writer converts them,
  then compared exactly (35000 nm reads back as 35001 nm and passes; 35010 nm vs 35001 nm still fails
  `STACKUP_READBACK_MISMATCH`). The reply keeps the native values.
- `etch design compile` writes stackup rows in the form `pcb.stackup.apply` takes: `layer_kind` per layer (internal
  planes `eV6_InternalPlaneN`), dielectric `dielectric_constant`, `loss_tangent` and `type`. `Dielectric` now
  requires `loss_tangent` and `type` in the source (`HEADER_STACKUP_VALUE_MISSING` with the source line, no
  default); an internal plane as outer layer is refused.
- `pcb.eco.plan` (and every job using the ECO sheet loader) clears a load-only modified flag on the sheets it loaded under the
  same evidence rule as the apply job, then closes them, so a following `etch eco --apply` no longer finds them open before the job
  and refuses `UNSAVED_DOCUMENT_CHANGES`. Sheets open before the job are never cleared.
- `pcb.eco_from_schematic` (`etch eco --apply`) no longer refuses `UNSAVED_DOCUMENT_CHANGES` on a clean saved project whose sheets Altium marks modified on load alone: the job clears that flag without saving on sheets it loaded itself when disk hash and in-memory fingerprint are unchanged since the load, and reports each sheet in `sheet_load_transient`. A sheet that the job's own project open loaded (project not open at job start, sheet not open at job start) is recorded right after that open under the same rule; a refusal now carries `paths`, `project_open_at_job_start`, `sheet_load_routes` and `sheet_load_transient` in its details.
- `etch new <relative path>` resolves the path against the caller's folder (`ETCH_CALLER_CWD`, else the cwd), as
  `etch pull --only` does, so a wrapper that changes directory no longer writes the library into its own tree; a
  host path stays as given. `etch pull --background` refuses a local `--bundle` path before the submit
  (`ARGUMENT_INVALID`) instead of failing on the host with `PATH_NOT_ALLOWED` (CLI-PATH1).
- `validate-sheet-plan` refuses a net label that shares its name with a port on the same sheet but is not on the
  port's net (`PORT_LABEL_SAME_NAME`, SHEET-PORT3): Altium keeps the two apart (BENCH1R-1H: ERC DuplicateNets), while
  the offline naming model had joined them. `Sheet.attach` refuses the same pair (`SCH_PORT_LABEL_SAME_NAME`). The
  `SAME_SHEET_PORT_REUSE` hint now says "wire to the existing port" instead of pointing at net labels. The final
  Bench1 test book carries three such labels on MCU (L134, L136, L210); its test records them as findings.
- `Sheet.sheet_symbol` refuses a sheet entry whose side is not left/right or whose io_type is not input, output, bidirectional or unspecified (`SCH_SHEET_ENTRY`, with the fix in the message). Before, top/bottom failed only on a live apply (409 `SHEET_ENTRY_SIDE_NOT_PROMOTED`) and an unknown io_type silently became 0 in Altium.
- Sheet books from `Board.sheets()`: compile refuses a generated object id (W/L/P/PT + number) that equals a part key or sheet-symbol id case-insensitively (`SHEET_ID_COLLISION`), instead of emitting a book that validate-sheet-plan rejects with `DUPLICATE_ID`.
- `etch pull <local .SchLib>` now writes the library publication record the spec promises:
  `<library folder>/published/library-hashes.json` (`{host library path: {bundle_content_hash, native_sha256,
  published_utc}}`, other entries kept; complete exports only). Pass it to `etch sheets --library-hashes` with the
  same local SchLib as `--library`; no hand-written record needed. The background (`--background`) pull path does
  not write it.
- `etch sheets` (and `etch reuse apply`, `etch project complete` templates) refuse a relative local path that does
  not exist on this machine before anything is sent (`PATH_NOT_FOUND`, hint: use an absolute path), instead of
  letting the host resolve it against `C:\WINDOWS` and fail with `PATH_NOT_ALLOWED`. A plain template name
  (`blank.SchDoc`) still goes to the host template root. ECAD-IR.md lists the inputs and the offline
  `validate-sheet-plan` book check.
- Sheet books from `Board.sheets()`: object ids (P/W/L/PT counters) are now unique across the whole book, not per page. Altium keeps object UniqueIds unique across a project, so a second page reusing `P1`/`W1` got fresh ids on save and every power port and stub wire on it failed apply readback (SCHEMATIC_READBACK_MISMATCH, BENCH1R-1G POWER page). `validate-sheet-plan` now reports DUPLICATE_ID for an id another page already uses (case-insensitive), so the offline book check catches it before apply (SHEET-PWR1).
- `design.schematic` `Sheet.attach`: a port on an up/down pin is refused with `SCH_ATTACH` (names the sheet,
  port and pin; hint `side='left'` or `side='right'`) instead of emitting `"side": "down"`, which
  `validate-sheet-plan` refuses only after compile (ports face left/right only). A port `io` and a power `style`
  outside the plan core's values are refused at attach too.
- Offline mask sliver (SITE-1A14): with no mask facts in the context (default expansion assumed), a via whose
  default openings merge with a pad's is no longer taken as sliver-free: the web is also judged at zero expansion
  (par7 Bench1 USB_D_P via vs U3 pad: offline 0.1728 mm, native 0.173). The fanout sliver move no longer slides a
  via toward a pad until the assumed openings merge; it moves further or refuses the site.
- `etch copper fanout` (SITE-1A11): a fanout via whose mask opening leaves a blocking MinimumSolderMaskSliver
  row against a pad of any part is first moved outward along its stub (50 um steps, at most one via
  diameter; reply `moved` with pin, against, from/to and distance) and refused only when no position clears
  (the refusal carries `move_mm`). The judge uses the board's via mask expansion and sliver rule from the
  context (via style); tenting stays as given.
- Route resolver (ROUTE-DSL1B5): `compile_routes(copper=)` takes the whole board; the copper of nets this run solves
  is replaced, every other net's copper stays an obstacle (Bench1: hand NRST copper crossed by I2C.SDA). The reply
  names nets whose context pads the run's copper leaves apart (`open`, pad islands, plus a note).
- Offline DRC resolves a per-layer Width key (`MIDLAYER<n>_MAXWIDTH`, TOPLAYER, BOTTOMLAYER) by the native layer_id like
  Altium (MIDLAYER<n> = layer_id n+1), not by stack position: `pcb.routing.context` layers now carry `layer_id`
  (on a renamed MiniPC stack MIDLAYER4 is 12_int11, not 5_int4) (DRC-3M).
- `pcb.initialize` from a template now also clears the polygon pour regions without a UniqueID (they survived and
  gave Clearance rows far outside the new outline), and refuses with `PCB_INITIALIZE_CONTENT_OUTSIDE_OUTLINE`
  (count per object type) when any template primitive still lies outside the new outline (DRC-3M).
- The example generators no longer leave examples/ changed on a clean checkout: `generate_mixsig_board.py` keeps
  the `routing` block that `route_mixsig_board.py` adds to MixSig4L.board.json, `generate_bga6_book.py` writes no
  EtchBga6.book.json under examples/ without an output path, and the mixsig-4l and bga6 footprint STEP assets are
  regenerated from the IPC sources. tests/test_example_generators_drift.py runs the generators on a copy and fails
  on any drift (EXAMPLES-REGEN).
- The full MCP profile is now about 16.5k tokens (was documented as 14.7k; `etch_copper_preview` grew it). The
  figure in docs/CLIENTS-AND-MCP.md and the `etch mcp install --all-tools` help is updated (VIEW-1A3).
- `schematic.apply` harness connectors now place their type label (the harness type text) instead of
  leaving it at the sheet origin (0,0): an explicit `type_label_at_internal` wins; an `update` keeps the
  placed label's offset from the connector (and the connector location when it names none); otherwise the
  label sits 100 mil above the connector's top-left corner with native autoposition on. A label stranded at
  the origin by older applies is re-placed by the next update. The readback reports
  `type_label: {location, autoposition}`.
- `pcb.routing.context` pad rows report slot and square holes again (PADHOLE-FIX2): `hole_shape` came from
  the text of `Internal_GetState_HoleType()`, which is a number, so every hole read as `round` with
  `hole_width_mm` null and `copper_check` missed HoleToHoleClearance violations next to slots. The shape now comes
  from the `TExtendedHoleType` member name of the running Altium; slots carry their length and hole rotation.
- Per-layer rule values (`pcb.rules.create`/`update` Width `layers`, per-layer constraint fields) and their readback
  now take only signal layers (top, bottom, MidLayer1-30) by native layer id; planes no longer pass as signal
  layers through an interface type test that every Altium layer object answers with yes.
- `etch copper check` measures HoleToHoleClearance for pad holes too (PADHOLE-H2H): `pcb.routing.context` pad rows
  carry `hole_mm` (diameter or slot width), `hole_width_mm` (slot length), `hole_rotation_deg`, `plated` and
  `hole_shape` (`round`/`square`/`slot`; all null on SMD pads), and the check judges via/pad and pad/pad holes as it
  did via/via. A context without `hole_mm` keeps the via-only result and notes the through-hole pads not judged.
- `etch copper check` classifies a track's layer for per-layer Width values by its stack position (first signal
  layer TOPLAYER, last BOTTOMLAYER, n-th inner MIDLAYERn), not by the names "Top Layer"/"Bottom Layer"/"Mid-Layer n"
  (LAYERKEY): boards with user-named signal layers no longer shift every inner index by one.
- `etch copper check`: pads known only as context obstacle rows (not in the pads block) are no longer judged for
  Clearance by their bounding box when that box is not their copper (Multi-Layer pads, NPTH holes, single-layer pads of
  unknown shape); `notes` names them. Single-layer obstacle pads of known shape are still judged. On a 4-layer test
  board this removes 4 false Clearance rows (ETH_LED tracks vs X3.7/X3.NP), no native row lost.
- Saving a PcbDoc no longer writes DRC violation objects into the file (B29, DRC-MARKERS-SAVE): every etch document
  save runs one pre-save step (`PcbPreSave.Clear`) that removes the in-memory violation objects of a PcbDoc right
  before the native save; the reply of a job that saved a PcbDoc states `cleared_violation_count`. `pcb.drc` still
  leaves its markers in memory for `design.show`.
- The pre-save clear of a PcbDoc now really removes the violation objects (MARKERS-FIX): live, the reply claimed
  `cleared_violation_count` 155 while the reopened file still held 155. It now runs the `reset-error-markers` sequence
  (RemovePCBObject plus native `PCB:ResetAllErrorMarkers`), counts removed = before - after, and adds
  `pre_save_remaining_violation_count` plus `pre_save_warnings` when any remain. Boards without violations are untouched.
- `render.document` on a SchDoc (whole-sheet render, `focus: document`) no longer leaves the sheet modified in memory, which made a later `workspace.close_project` refuse with UNSAVED_DOCUMENT_CHANGES. Every SchDoc render now runs the read-only guard (from before the show when the sheet is already loaded): a flag-only mark is cleared when the file bytes and the in-memory fingerprint are unchanged, any real change fails RENDER_MUTATED_FILE. Guarded replies state `documents_modified_after` (empty unless the sheet was modified before the render).
- `workspace.close_documents` with `force_modified: true` closes a modified document without saving instead of failing ALTIUM_OPERATION_FAILED E_UNEXPECTED: the plain close raised Altium's save prompt, which the worker fails closed. The forced close now clears the modified flag first, then closes (decision `discard`); the reply lists `discarded_modified`, and a flag that does not clear fails DOCUMENT_DISCARD_FAILED with the document left open.
- `schematic.apply` component `update` keeps the designator/comment text justification (KEEPLOC-JUST): a
  rotation-only or text-only update no longer lets the re-mirror/orient steps change it; an update that changes
  `mirrored` follows Altium's native Mirror (the justification mirrors with the offset). The text specs take an
  optional `justification` (TTextJustification index 0..8, else 400 `INVALID_ATTACHED_TEXT_JUSTIFICATION`),
  checked by the post-save readback.
- `schematic.apply` component `update` keeps every field it does not name (APPLY-KEEPLOC): an update without
  `at_internal` keeps the location, rotation, mirror and the designator/comment text offsets instead of re-placing
  the part at (0,0); `library_path`/`lib_reference` are optional on update (both or neither); an explicit text
  `offset_internal` sets Autoposition false. See docs/MANAGED-API.md.
- `etch copper check` read a context saved as an `etch job` envelope as an empty context (0 pads, 2 layers, no mask), silently. It now reads the envelope's `result` and says so under `notes`; a failed envelope or a context with no known block is refused with `COPPER_CHECK_INPUT_INVALID` (DRC-4).
- `etch copper check --rules`: a Clearance rule scoped `InPolygon` no longer leaves every pair to native DRC. Tracks/arcs carry polygon ownership, vias and pads are never polygon primitives, so only polygon-owned strokes defer and all other objects go to the next rule (DRC-4).
- Mirrored schematic parts at rotation 90/270 (SCH-LINT2A): Altium rotates counter-clockwise first, then flips X
  (native pin-end readback, 80/80 pins). `pins()` (pin ends, directions, body box, text anchors) and the explicit
  `designator_text`/`comment_text` `offset_internal` of `schematic.apply` flipped first, so those parts came out
  as their mirrored rot 270/90 twin. `designator_text`/`comment_text` in the `schematic.apply` readback and
  `schematic.inspect` now also carry `justification` (native index) and `autoposition`, read only from a real
  designator/parameter (kind-checked via AltiumCast, SCH-MIRROR2; null otherwise).
- Symbol arcs: the IR uses `start_angle_deg`/`end_angle_deg` (lint L-FIELD flags `start_deg`/`end_deg`), SchLib arcs default `area_color` 12632256, sheet geometry bounds arcs exactly; BENCH1 S1 is a real push-button symbol.
- Error and receipt friction from the benchmark lanes (UX-1). `PATH_TYPE_UNSUPPORTED` (CLI `etch pull`, MCP
  `etch_pull`) quotes the full path, lists the pullable suffixes and, for a path without a suffix, says a shell
  `echo` stops at a backslash-c (a VM path through `\ckptlive` arrived cut; etch itself accepts it). A forced
  `rollback-copper` names the overwritten board as `discarded_sha256`. A scoped copper pull with nets in `missing`
  adds `copper.missing_hint` (plan-copper plans them as adds). A plan `preserve` of an edited `observe`/`imported`
  resource says to set `"ownership": "managed"`. Registry hints for `PATH_TYPE_UNSUPPORTED` and
  `INSPECTION_PARAMETER_RENAMED` (names `page_limit`).
- `etch copper check` / `etch_copper_check` match a native DRC of BENCH1 for mask slivers (109/109) and unrouted
  nets (28/28), 0 native-only rows (CHECK-2): nets with context pads but no copper are checked (UnRoutedNet per
  context connection), pad/pad mask slivers are checked by default (`--pad-pairs` now only adds pad/pad clearance),
  obstacle-only pads keep their shape (row shape, same-size sibling pad, round NPTH) and same-named obstacles
  (`X1.NP`, two NPTHs) are both kept; a context `rule_enabled` map drops disabled classes (`disabled_classes`).
- Sparse component patch: only the position lock (`locked`) refuses a move with `PATCH_COMPONENT_LOCKED`; Altium's
  "Lock Primitives" (`primitive_lock`, on by default) no longer blocks moving a placed component (BUILD5D).
- Copper apply via tenting persists (TENT-FIX1B/1C): Altium takes via tenting from the Solder Mask Expansion rule
  while a via is in Rule mask mode, so a via with `tent_top`/`tent_bottom` now gets the rule's current expansion as
  a manual value (same mask opening), Manual mask mode, then tenting. Such a via no longer follows later rule changes.
  A requested tent that does not read back fails closed with `COPPER_VIA_TENT_NOT_PERSISTED` (422, rolled back)
  carrying a per-stage trace (configured, added, reasserted, post_process, persisted).
- Copper apply gate rows by class (MASK-GATE1, H177 amending H173): every new DRC row in the apply reply has a `class`
  (`silk`, `mask_cross_net`, `mask_other`, `mask_unclassified`, `rule`) and `blocks`; `drc_mode gate` now refuses
  on `blocking_count` (unaccepted rows that block, plus rows past the native cap). Silk rows and same-net / pad-pad
  mask sliver rows no longer roll back a gated apply; a mask sliver between a via or track and a pad of another net
  still does unless `accepted_drc` names it. Report mode is unchanged apart from the new fields.
- Copper accepted rows and plan input (COPPER-MAP2, B26 + B28): an accepted_drc object entry also matches a row
  whose objects are that component or belong to it (receipt `primitives` carry `component`), so `Top`/`X1`
  counts the room row "Room Definition Between Component on TopLayer ..." as present; the native count and the
  host match share one rule. plan-copper takes the `etch pull --scope pcb.copper --members` reply as written
  (`copper.resources`), resolves relative paths against the working directory and refuses a missing or malformed
  input with `COPPER_INPUT_NOT_FOUND` / `COPPER_INPUT_INVALID` (no traceback). `etch pull` of a host path without
  `--bundle` is refused before any bridge call with an example bundle path. New codes `COPPER_INPUT_NOT_FOUND`,
  `COPPER_INPUT_INVALID`.
- Rule scope round trip (B24): a scope length read back as bare mil text (`InRegion(1051.1811, ...)`) could not be
  re-sent. A `mil` value with at most 4 decimals is an exact Altium coordinate and `pcb.rules.apply` accepts it (U1
  rounding rule); finer stays refused. The board pull returns scope lengths with an explicit `mil` suffix, so
  pull -> apply keeps the stored text.
- Scope guard (B22-GUARD): `pcb.rules.apply` warns `RULE_SCOPE_NOT_DRC_PROVEN` (not refuses) on a multi-term scope
  or an `InRegion*` term; prove such a scope with a DRC count on a copy.
- Rules export kinds (B19): `pcb.rules.export` failed `RULES_EXPORT_UNREADABLE` on `ViasUnderSMD`. One kind table now
  qualifies every rule kind the board pull knows; a kind missing from it fails `RULES_EXPORT_KIND_UNQUALIFIED` with
  `details.kinds`.
- Copper apply DRC mapping (COPPER-MAP, B25-B27): new DRC rows map to the IR members they hit from the native
  row objects (`design.pcb.copper.apply` receipt rows carry `primitives`: kind, net, bounds), so a Track-vs-Pad
  clearance row maps to the track; descriptor coordinates stay the fallback and now read the one end of an
  un-routed `Track on layer ... (x,y)`. A row that maps to nothing says why (`unmapped`). accepted_drc object
  entries are counted on the whole after-write DRC (new param `drc_accepted`, receipt `accepted_present`): an entry
  for a pre-existing row reports `present` and is no longer in `accepted_unmatched`. plan-copper refuses a
  summaries-only pull at input with `COPPER_PULL_SUMMARY_ONLY` (pull with `--members`). New codes
  `COPPER_DRC_ACCEPTED_INVALID`, `COPPER_PULL_SUMMARY_ONLY`.
- Copper apply verify (B23): `design.pcb.copper.apply` no longer fails `COPPER_APPLY_VERIFY_FAILED` on every
  net whose sizes are not whole AD26 coords (0.4 mm reads back as 399999 nm). Canonical copper members now
  grid-round `width_nm`, `diameter_nm` and `hole_diameter_nm` like coordinates; the native remove match accepts a
  size within half a grid. A verify failure now names, per net, the `missing`, `extra` and `changed` members
  (first 10, `changed` with `{field: [desired, actual]}`) and writes the full desired + readback member lists to
  `verify-<plan>.json` in the work dir (`verify_path`); `copper_apply.verify_readback` is the same check offline.
  Apply refuses `grid_nm` below 5 (`GRID_TOO_FINE`): a finer grid cannot read a native write back exactly.
- Library bundles refuse bare lengths (U4, H170): a short-form length such as `"x_size": 0.8` or `"0.8"` was read
  as mm on footprints and on symbols alike, so a symbol pin `"length": 200` became 200 mm instead of the 200 mil of
  Altium's schematic grid. Any number or unitless text in a length field is now `BARE_LENGTH`, naming the field
  path (`R.primitives[3].x_size`); text goes through the one length parser (whole nm or `QUANTITY_PRECISION`;
  `nm`/`um` accepted). Altium coordinates stay available as integers under a name that states them:
  `*_internal` (the host's full form) or the new `*_coord`; a string or float there is refused. Symbol
  coordinates that are not a whole nm in mil text are written as exact mm, so every pulled file reads back.
- Board setup lengths (U3, H170): `etch board apply` refuses a bare number in every length of
  `<PcbDoc>.board-setup.json` (35 rule properties, `trace_width`/`trace_gap`, `copper_thickness`, dielectric
  `thickness`) with `BARE_LENGTH` naming the field (`rules[0].properties.gap (rule 'C')`) instead of reading it
  as mm; unit text goes through the shared length parser (whole nm, else `QUANTITY_PRECISION`), then snaps to
  Altium's grid as before. `*_nm` integer fields are unchanged.
- Rule scopes in Altium's query unit (B17FIX3, B21): Altium reads bare query numbers as mil on every board, so a
  scope like `InRegion(25.4mm, ...)` on an mm board was stored as `InRegion(25.4, ...)` and meant 25.4 mil.
  `pcb.rules.apply` (and the other Configure sites) now store every unit-suffixed length as bare mil at Altium's
  0.0001 mil resolution (`InRegion(1000, 409.4488, 1322.8346, 732.2835)`), echo `display` in the board unit plus
  `rounding_nm`, and `design.pcb.plan` (C# and Python twins) compares stored bare text as mil.
- Plan twins (B17FIX2): the Python `design_plan` now compares rule `scope1`/`scope2` in normalized form with
  the observed board unit like the C# `DesignPlanCore.SameRuleScope`, so a unit-suffixed desired scope against the
  bare board-unit text Altium stores is no change, and both twins agree.
- Rule scopes (B17, B18 input side; H169/H170): `pcb.rules.apply`, `design.pcb.apply` and the MCAD height-zone
  rule never store an invalid scope again. Unit-suffixed lengths (mm, mil, um, in) are parsed to whole nm and
  written as bare numbers in the board unit (exact in mm; on a mil board rounded to Altium's 0.0001 mil, never
  refused); the reply echoes `scope1`/`scope2` `{input, stored, rounding_nm}` and `board_unit`. A bare region
  length is refused (`RULE_SCOPE_UNIT_REQUIRED`), as are unknown units, sub-nm lengths and scopes AD26 rejects
  (`RULE_SCOPE_INVALID` with line/char), all before any backup or change. `design.pcb.plan` compares rule scopes
  in normalized form, so a suffixed desired scope against Altium's bare stored text is no change.

### Added
- Copper checkpoints (CHECKPOINT-1, H182): every clean apply-copper step with `--state` keeps a checkpoint (board
  sha256 + state copy, last 10) beside the state file; new `etch rollback-copper --state` / `etch_rollback_copper`
  rolls board copper and state back to the last (or a named) checkpoint, hash-verified, refusing a board changed
  outside etch unless forced. New error codes `COPPER_CHECKPOINT_*`.
- Offline copper check ([docs/COPPER-WORKFLOW.md](docs/COPPER-WORKFLOW.md#copper-check)): `etch copper check`
  / `etch_copper_check` check pulled copper without Altium and name rows as native DRC kinds (Clearance,
  ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver, UnRoutedNet, DanglingVia, DiffPairsRouting with a
  pad-to-pad through-path uncoupled length); lengths need units; capped rows, `--out` for all; exit 0/1/2.
- Offline routing context (`etch copper`, [docs/CLI-REFERENCE.md](docs/CLI-REFERENCE.md)): `etch copper digest`
  prints a ~2 kB board digest from a saved `pcb.routing.context` reply (+ optional pull-copper reply); `--nets`,
  `--parts`, `--region` print capped rows (`--limit`, `--page N` with a `next: --page` hint on a cut);
  `etch copper freemap` prints the free intervals per row for a track width + clearance. Lengths need units.
- Copper apply partial mode (APPLY-PARTIAL1, H182): `etch apply-copper --partial` / MCP `partial: true` lands the nets
  that verify and returns per-net failures (op error, readback mismatch, gate DRC rows mapped to the net) as
  `failed_nets` rows (net, stage, code, reason, dropped ops) with `status: partial`; board-level failures still
  roll back the whole write. The state file records only landed nets, so the next plan shows the failed nets.
- Copper IR vias carry optional `tent_top` / `tent_bottom` (solder-mask tenting, default false = untented,
  absent = byte-identical old IR): plan shows a tent change as an `update` op, `design.pcb.copper.apply` sets the
  native via tenting and the pull reads it back; bad values fail with `COPPER_VIA_TENT_INVALID` (TENT-1).
- Iterative copper apply (H172, [docs/COPPER-WORKFLOW.md](docs/COPPER-WORKFLOW.md)): `etch apply-copper` /
  `etch_apply_copper` take `--drc-mode report|gate` (default `report`: a new DRC row keeps the write and the reply
  lists the new rows per rule with object, net address and member id; `gate` rolls back on rows outside the IR's
  `accepted_drc` list, `drc_allowed_new` is its gate-only alias). Integrity failures (verify, stale input, native
  error) roll back in both modes. New `etch restore-copper --receipt` / `etch_restore_copper` undoes one apply from
  its receipt (hash-checked; a board changed since the apply is refused with `COPPER_RESTORE_BOARD_CHANGED`). New
  codes `COPPER_DRC_MODE_INVALID`, `COPPER_DRC_MODE_CONFLICT`, `COPPER_DRC_ALLOWED_INVALID`,
  `COPPER_ACCEPTED_INVALID`, `COPPER_RESTORE_RECEIPT_INVALID`, `COPPER_RESTORE_BOARD_CHANGED`.
- `etch_for_altium.design.schematic` (1.9.0, SCH-TOOLS2, H168 item 1): offline schematic helpers on bound SchLib
  symbols. `pins()` (Q1) gives sheet-absolute pin ends, names, body box and text anchors (mirror = X flip, then
  CCW rotation); `Sheet.wire()` (G2) refuses off-grid, diagonal, zero, through-contact, overlapping and
  corner-on-wire paths, inserts T vertices, adds a junction only at 3 arms and refuses 4 (SCH_X_JOIN) with
  rollback; `Sheet.attach()` (G3) adds label/power/port/no_erc with stub. Typed `Length` only (BARE_LENGTH).
  17 new codes in the error registry; BENCH1 sheet-geometry.json fixture (150/150 pin ends on contacts).
- `etch_for_altium.design` (1.9.0, IR-1): typed Python design source (Part, Module, Net, Interface, Board,
  quantity helpers; floats rejected) and `compile_design`/`compile_file` to canonical IR (parts, netlist in the book
  `expected_netlist` row format, hierarchy, content hash, address -> file:line source map). Offline checks: pin
  unconnected without nc(), single-member net, duplicate net name, net name conflict, duplicate address/designator;
  source lint refuses file/clock/random/network imports and float literals. Example: examples/test-boards/bench1.
- `etch design compile <file.py> -o out.json [--check]` (1.9.0, IR-2A): compiles a design source offline to canonical
  IR JSON; `--check` writes nothing and exits 1 (`DESIGN_IR_STALE`) unless the file holds the compiled bytes. Offline
  check findings exit 1 with every finding; an unreadable source exits 2 (`DESIGN_SOURCE_UNREADABLE`). Unnamed nets
  get Altium's name `Net<designator>_<pin>` of the first member in natural order (C5 before C14), confirmed on Altium
  readback (`altium_auto_net_name`).
- Design source library parts (1.9.0, IR-2B): `Library`, `Symbol` and `Footprint` hold library resources in the
  existing `org.etch.library-bundle` resource form; a `Part` binds a Symbol and a Footprint together. The compiler
  adds `libraries` (one bundle per library, resources sorted by address, PcbLib STEP assets from the bodies) and
  `links` (instance path -> designator, symbol, SchLib, footprint, PcbLib) to the IR, and `etch design compile` splits
  them next to the IR as `<library>.desired.json` + `<board>.links.json` (`--check` covers them). Offline checks:
  SYMBOL_PINS_MISMATCH, FOOTPRINT_MODEL_UNBOUND, PAD_MAP_INCOMPLETE, LIBRARY_BINDING_INCOMPLETE,
  LIBRARY_RESOURCE_CONFLICT. Sibling imports of a design source are linted transitively. BENCH1 parts now bind
  `bench1_library.py`; the emitted bundles equal the BENCH1 library IR (`library-ir/`).
- Design source board header (1.9.0, IR-3): a `Board` declares `unit` first (mm|mil, required), then `Outline`,
  `Hole`, `Stackup` (`Copper`, `Dielectric`), `Rule`, `NetClass` and `DiffPair`; all lengths carry units, scopes
  keep unit-suffixed `InRegion` text. The compiler emits a canonical `header` (integer nm, sorted) with register
  `gaps` up front (B14 kinds) and refuses HEADER_UNIT_MISSING, HEADER_UNIT_LATE, HEADER_UNIT_INVALID,
  HEADER_ITEM_INVALID, HEADER_RULE_KIND_UNKNOWN, and a Dielectric after the last copper layer.
  `compare_applied` tables a header against an applied-header readback (equal at Altium coordinate rounding,
  `differs (B21)` for bare-number scopes, `ignored` for the V7 placeholder dielectric); Bench1: 15 equal,
  2 differs (B21), 1 ignored.
- Lengths with units, core (H170 U1): `etch_lengths.py` (Python) and `LengthCore.cs` (Etch.ProviderData) parse
  `<number><unit>` (nm, um, mm, mil, in) to exact integer nm, format nm back to the shortest exact decimal with
  its unit; bare numbers, floats, unknown units and inexact user text are refused with `BARE_LENGTH`,
  `FLOAT_QUANTITY`, `LENGTH_UNIT_UNKNOWN`, `LENGTH_SYNTAX`, `QUANTITY_PRECISION`, `LENGTH_OUT_OF_RANGE`. At the
  Altium boundary nm and Altium coordinates convert by rounding to nearest, ties away from zero (U1B):
  `format_for_altium` returns the rule text in the board unit, the stored coordinate and `rounding_nm`, and
  `parse_altium_length` reads Altium text back with rounding; strict variants refuse inexact values
  (`COORD_UNREPRESENTABLE`). Both twins pass the same 175 vectors (`tests/fixtures/length_vectors.json`). No call
  site uses them yet.
- Component key hygiene (OWN-2, H165): sheet book version 0.3.0 (the 0.2.0 schema plus the refusal
  `BOOK_ID_IS_DESIGNATOR` for symbol and sheet_symbol ids equal to their designator); 0.1.x/0.2.0 books plan
  with a non-blocking warning (count + first 5 ids). `schematic.component_links` plan accepts a `designator`
  selector (exactly one of `stable_id`/`designator`; must resolve to one uid; reply shows uid + designator; the
  plan keeps uids only; `COMPONENT_SELECTOR_INVALID`, `SCHEMATIC_DESIGNATOR_AMBIGUOUS`,
  `SCHEMATIC_COMPONENT_NOT_FOUND`). PCB mirror: a designator-only component key is reviewed
  (`COMPONENT_KEY_DESIGNATOR_ONLY`), not an identity; key, address and B11 lock rows unchanged.
- `dblib.create.apply` (gap LB1): creates a NEW local .DbLib through the public SDK (IClient.OpenNewDocument ->
  IDatabaseLibDocument.SetConnectionString with ACE OLEDB 16.0 on an existing Access file guarded by `if_hash`; mode
  `export_from_intlib` adds records through the IntLib export calls), saves, closes and reads it back through
  `dblib.inspect`. Refuses an existing file (`DBLIB_CREATE_EXISTS`), restores the database byte-exact and removes the
  partial .DbLib on failure. The field->parameter mapping has no public setter; Altium derives it from the tables.
- `library.component_report` (canary-only, gap L05, probe-only): Altium's library component report info on a
  candidate .SchLib/.PcbLib/.LibPkg copy through the typed SDK (SCH.IGetLibraryReportInfo on the SCH server; no process
  call, no dialog answered; an explicit refuse-any-window dialog policy closes any window unanswered and fails fast
  with `ACTION_DIALOG_UNKNOWN`, window title and class). `probe` reads title, component count and list; `if_hash`
  binds the source, whose bytes must stay unchanged (`REPORT_MUTATED_LIBRARY`); other sources refused
  (`LIBRARY_KIND_UNSUPPORTED`); an `.IntLib` is refused before any Altium call (`LIB_REPORT_INTLIB_NEEDS_SOURCE`:
  Altium prompts Extract/Install on it; pass the source .SchLib/.PcbLib). `run` returns 501
  `LIB_REPORT_GENERATE_UNAVAILABLE` after the `if_hash` check and before any Altium call, listing the 10 tested
  target/argument pairs: SCH.IGenerateReport is a dispatch interface and no reachable object implements it (each
  dispatched call answered "Interface not supported"); interface support is proved by a dispatched call under
  `AltiumCast.TryTyped`, never by a .NET type test (always true on IDispatch interfaces).
- `pcb.convert.plan`/`apply` (coverage C06): `explode-component` and `explode-polygon` free a component's or a
  polygon's primitives on the typed `IPCB_Group.FreePrimitives` and remove the emptied group; the plan lists the freed
  primitives (`freed`, `freed_count`, polygon `pour_style`), the reopen readback checks them per geometry key; wrong
  kind, locked or empty groups are refused (`CONVERT_SOURCE_KIND`, `CONVERT_SOURCE_LOCKED`, `CONVERT_GROUP_EMPTY`). The
  emptied group is removed only if `FreePrimitives` left it on the board; a failed apply rolls back at file level
  (close unsaved, restore the backup, hash-check, reopen; no PostProcess after a failed explode; `phase` names the step).
- `pcb.convert.apply` explode floor: an Altium exception inside an explode makes no further Altium call on the board
  (no save, close or reopen) and returns 500 `PCB_EXPLODE_INSTANCE_UNSAFE` with the backup path and the input, backup
  and file hashes; the host latches the hard-stop on any `*_INSTANCE_UNSAFE` worker error (health 503 until
  restart). Internal probe option `explode_route` (`free-primitives`, `free-primitives-unwrapped`, `typed-copy`).
- `pcb.convert.apply` explode route (C06 ruling, owner H160): `explode-component` defaults to the typed copy (a free,
  board-registered `Internal_Replicate` of every child primitive, then the component is removed; proven live with the
  reopen readback). `explode-polygon` is refused in plan and apply with 501 `CONVERT_EXPLODE_POLYGON_UNSUPPORTED`
  naming the tested route (`free-primitives`: Altium crash at close, rolled back) and the untested ones.
- `system.script.apply` runs a standalone script inside a temporary single-member `.PrjScr` in the job's own scratch
  folder (`<work root>\_script-runs\run-<32 hex>`, absolute `DocumentPath`, nothing written beside the script; leased to
  the job's document lifecycle before RunScript like a planned script project, closed and deleted with its run folder
  after the run, also on failure; receipt `script_wrapper`): RunScript on a bare script raised Altium's
  `Error` message and hung the job. The run is guarded by a dialog policy that answers only Altium's one-button
  `Error` message (`TMessageForm`, alias `sha256:f54db8d2...`) with `OK` (`BM_CLICK`) and replies 422
  `SCRIPT_RUNTIME_ERROR` with the receipt written (`process_error`, `runtime_error_dialog`, partial side effects in
  `documents`). Provider fingerprint 1.1.0: script plans written before this change are stale at apply.
- Sheet plans: `differential_pair_directive` now reaches the native apply (book and single sheet). It lowers to two
  schematic.apply `differential-pair` parameter sets (DifferentialPair=True), one per net, since Altium needs the
  directive on both nets; the plan object therefore requires `negative_at` (on-grid point on the negative net) next
  to `at` (positive net). Readback requires both (`<id>` and `<id>:negative`). Net class directives stay refused.
- `project.package.apply` `engine: "native"`: Altium's own Project Packager through the typed
  `IWSM_Workspace.DM_CreateProjectPackage` with a fixed managed `IProjectPackagerConfig` (no history, no generated
  outputs, no server unlink); no dialog allow-list, so any modal or new window fails closed (`PACKAGE_NATIVE_WINDOW`)
  and removes the archive; sources hashed before/after (`PACKAGE_MUTATED_FILE`); the zip is read back for the project
  and every member (`PACKAGE_NATIVE_INCOMPLETE`, `PACKAGE_NATIVE_ENTRY_UNSAFE`). The etch zip stays the default.
  Altium gets the archive name only (the zip is moved to `archive_path`); a 90 s watchdog aborts a hanging call
  (504 `PACKAGE_NATIVE_TIMEOUT`, windows closed, archive removed) and the receipt/error list the config getters
  Altium called. Opt-in; one name-only native call completed live (5-member zip, about 2 s, 9 config getters).
- `release.run` `expected_paths` entries may be `{"path", "allow_empty": true}`: that zero-byte artifact is recorded
  as `declared_empty` in the ledger (the verifier accepts zero bytes only with the flag); any other empty file still
  fails. A failed `release.run` now closes every document it opened (no `STALE_OPEN_DOCUMENT` afterwards). The
  host path guard no longer reads an `expected_paths` entry object's `path` as a host path (`PATH_NOT_ALLOWED`).
- `dblib.inspect` (gap LB1, database libraries): reads a local .DbLib through the public SDK (integrated library
  manager route first, client document fallback closed again): redacted connection string, tables with enabled flag,
  key, symbol/footprint/model fields and the field->parameter mapping, component count per table; SHA-256 before and
  after (`DBLIB_MUTATED_FILE`); SVNDbLib (`DBLIB_SVN_REFUSED`) and Workspace/vault (`DBLIB_VAULT_REFUSED`) refused.
  The mapping has no public setter, so creating a mapped DbLib stays out of scope.

- `pcb.via_types.apply` takes the test-only `fault_after: "save"` (VIA-TYPES-FAULT): after the native save/reopen it
  raises `VIA_TYPES_FORCED_FAULT` and rolls back to the backup, answering `422 PCB_VIA_TYPES_ROLLED_BACK` with a
  `rollback` receipt (`expected_sha256`, `restored_sha256`, `byte_exact`). Any other value is `400
  INVALID_FIELD_VALUE`. Every hash-bound PCB hole/via apply (via types, counterholes) now checks that the restored
  file hashes to `expected_sha256`; a mismatch is `500 ROLLBACK_FAILED` instead of a clean rollback.

- Variant apply fault point after the native save (VARIANT-APPLY-SAVE-FAULT): `design.variant.apply` accepts the
  test-only `fault_after: "save"` (after `DoSafeFileSave` + seal, before close/reopen) and rolls back byte-exact;
  any other `fault_after` than a positive setter count or `"save"` is `400 FAULT_AFTER_INVALID`. Native-save rollback
  (apply and delete) also removes top-level directories the operation created that are empty at rollback, such as
  an empty `History` folder (VARIANT-DELETE-HISTORY-DIR); the journal lists them in `removed_directories`.
- `library.cmplib.create.apply` save route (b) (CMPLIB-SAVE2): the library is written through a component-library
  document (`IComponentLibraryManager.CreateComponentLibrary(temp)` -> its component set -> `DoSafeChangeFileNameAndSave`),
  which is then closed; detached `SaveToFile` is gone. Live on par3 this route still fails with
  `LIBRARY_CMPLIB_SAVE_FAILED` (access violation in UnifiedComponent.DLL); no file is written, Altium stays ready.
  Each native step of the save now enters a named stage (create document, get/create component set, add components,
  set component set, save, close); `LIBRARY_CMPLIB_SAVE_FAILED` names it in `details.stage` and in the message (CMPLIB-SAVE4).
  `details.set_source` (document | created) says which component set the save used (CMPLIB-SAVE5).
- `library.cmplib.create.apply` save outcomes split (CMPLIB-SAVE1): `LIBRARY_CMPLIB_SAVE_FAILED` (422) now means SaveToFile
  returned false or raised; new `LIBRARY_CMPLIB_SAVE_NO_FILE` (422) means it returned true but no file exists at the temp path
  (named in the message). The temp name is plain (`etchtmp<id>.CmpLib`). The derived error list now includes the publish
  codes (`OUTPUT_EXISTS` 409, `LIBRARY_CMPLIB_LOAD_FAILED` 422, `LIBRARY_CMPLIB_READBACK_MISMATCH` 500).
- `library.cmplib.create.apply` (gap LB2, component libraries): writes a new local .CmpLib through the public SDK on a
  detached component set (`CreateComponentSet` -> `SaveToFile` to a unique temp file in `out_dir` -> reload into a fresh
  set and compare -> atomic move); params `out_dir`, `name` (*.CmpLib), optional `if_absent` (true only), optional `components` (id + string parameters);
  `OUTPUT_EXISTS` (409), new codes `LIBRARY_CMPLIB_SAVE_FAILED` and `LIBRARY_CMPLIB_READBACK_MISMATCH` (temp file
  deleted, target untouched); vault/GUID setters refused. `canary-required` until the live proof.
- `library.cmplib.inspect` (gap LB2, component libraries): reads a local .CmpLib through the public SDK on a detached
  component set (`IComponentSet.LoadFromFile`, no document, no UI): groups, component definitions with parameters,
  model choices/links and local part choices, required parameters/models; `if_hash`, `max_components`; lower-case
  SHA-256 before and after (`LIBRARY_CMPLIB_MUTATED_FILE`); Workspace/vault refused: URL-style paths such as
  `a365://...` stop at the shared path guard (`PATH_ALTERNATE_DATA_STREAM_NOT_ALLOWED`, 403) before the handler's own
  `LIBRARY_CMPLIB_VAULT_REFUSED`; a missing file is `LIBRARY_CMPLIB_FILE_REQUIRED` (404). Fail-closed paths proven live on
  par8 (file required, hash mismatch, load failed without dialog, vault path); the success path is not proven yet (no
  native .CmpLib fixture).

- Lifecycle hard cap K at run time: a private-memory sample over K during `design.annotation_swap.apply` aborts the
  apply at the next native-pass boundary with 507 `MEMORY_BUDGET_EXCEEDED_DURING_APPLY` after a byte-exact rollback.
  The lifecycle report's `restart_policy` adds `end_private_memory_bytes`, `memory_restart_required` (advisory: end
  over cfg) and `memory_restart_armed` (end over K); only an armed job sets `restart_required` and makes the next
  lifecycle preflight refuse with `MEMORY_RESTART_REQUIRED` until Altium is restarted.
- `design.annotation_swap.apply`: the journal now records `memory_steps` at the 8 native phases of the apply (private
  and managed MB, the last GC's per-generation sizes and fragmentation for gen0/gen1/gen2/LOH/POH, gen2 count, the size
  of the apply's own long-lived sheet readback and whether each context the apply dropped is still alive). No
  collection is forced. A lifecycle report that fails verification (for example over the memory ceiling) now stays
  on the job and shows in the compact `etch job` view once the job ends and in the archived job view.

- `schematic.export` (format `dwg`; `dxf` refused with 400 `SCH_EXPORT_FORMAT_UNSUPPORTED`): a SchDoc as AutoCAD DWG
  through a project OutJob's `AutoCAD dwg/dxf Schematic` output (new `outjob.outputs` member `mcad`/`schematic-dxf`);
  source hash checked unchanged, documents the run opens are declared and closed, fresh files need an AC10xx header
  (422 `SCH_EXPORT_NOT_DWG`) and are read back (bytes, sha256, acad_version, layers, entities). The outputer's virtual
  source document (server SCH, `[Project Physical Documents]`) and the OutJob document, when the run opened them and they
  are unmodified, are closed by the action itself (matched by exact name/path, not by folder). Not yet proven live.

- `pcb.components.rotation.plan` / `pcb.components.rotation.apply` (Altium's Optimize Selected Rotations): turn
  named or selected PCB parts in steps of 90 or 45 degrees to the rotation with the shortest ratsnest length (sum
  over the part's netted pins of the distance to the nearest same-net pin on another part); ties keep the current
  rotation and parts are revisited until stable, so a re-plan after apply is empty. The plan is read-only and
  hash-bound (SDK-free `RotationCore`, ProviderDataCli `components-rotation-plan`); apply checks the plan and file
  hashes, refuses locked parts, writes all rotations in one native transaction, safe-saves, reopens, reads every
  pose back and returns a before/after receipt; any failure restores the file byte for byte. Live proof pending.
- `cam.verify.dialog_probe` gains `command` (O06-DIALOG2): default `FileSaveBitmap`; the closed allow-list adds
  `GerberWrite`, `DrillSave`, `FileExportODB`, `FileExportIPCD356A` and `FileExportNetList` for a dialog census
  (open the CAM copy, run the command, fingerprint every new captioned dialog, close it with `WM_CLOSE`, all in one
  job; OK/Save never pressed). Other values: 400 `CAM_DIALOG_COMMAND_NOT_ALLOWED` before any document is opened.
- Schematic unions (S14): read-only `schematic.unions.inspect` lists each SchDoc `UnionIndex` group with its
  member records (read through the public `ExportToParameters` record; `all_objects` adds every top-level object
  with its `unique_id` and `locked`). `schematic.unions.plan` (read-only, `if_hash`) and `schematic.unions.apply`
  create unions from unique ids and break unions by index (`break_indexes`; the old name `break`, a Python keyword that
  broke the generated `etch_api` stub, is refused with `UNKNOWN_FIELD` and a hint; `fault_after` is test-only) through a typed UnionIndex setter resolved per object
  (COM `SCHInterfaces.IGraphicalObject` first, since the SDK iterator returns COM RCWs; engine
  `SchGraphicalObject` second), with backup, close/reopen readback and byte-exact rollback. New errors `UNION_*` (plan refusals) and
  `SCH_UNION_WRITE_UNAVAILABLE`, `SCH_UNION_READBACK_MISMATCH`, `SCH_UNION_APPLY_ROLLED_BACK`.
- `outjob.outputs.plan`/`apply` create four more outputs, all with Altium's defaults and no settings
  (`OUTPUT_SETTINGS_NOT_TYPED` refuses any): `report`/`gost-bom` (GOST BOM), and a new `export` family with
  `ansys-edb`, `save-as-export-pcb` and `save-as-export-schematic` (Altium's Universal Exporter). The Save As/Export
  format is not typed (`format` is refused); the apply readback of those two lists the outputer's `stored_parameters`.
- Fixed (OUTJOB-KINDS-FIX2, live findings): `save-as-export-pcb`/`-schematic` apply no longer rolls back with
  `OUTJOB_OUTPUT_NOT_READ_BACK` (Altium reads both back as `Universal Exporter`). `gost-bom` and `ansys-edb` are no
  longer offered: run live, GOST BOM failed with COMException "Interface not supported" and Ansys EDB opened a modal
  "Select Folder" window; `outjob.run` refuses a container holding either with `OUTJOB_OUTPUT_NOT_RUNNABLE`, whose
  `details.outputs` now carry a `reason` per output.
- Fixed (OUTJOB-KINDS-FIX1, live finding): `save-as-export-pcb`/`-schematic` are no longer offered: a new Save As/Export
  output stores no export format, and run live it generated no file ("Files Generated : 0") and raised a native
  error. `outjob.outputs.plan`/`apply` now refuse any not-runnable type (these two, `gost-bom`, `ansys-edb`) with 400
  `OUTJOB_OUTPUT_NOT_RUNNABLE` naming the reason, and `outjob.run` refuses a container holding a Save As/Export output.
- `etch upgrade qualify --manual --revoke` can remove single records (QUALIFY-REVOKE-NO-SELECT): the dry run lists a
  stable `id` per record (the record's own `id`, else `<recorded-at>-<8 hex>` over kind, by, families and reason), and
  `--record <id>` (repeatable; a recorded-at value naming exactly one record also works; usable with or without
  `--family`) removes only the named records. An unknown id, or one outside the `--family` scope, is refused with
  `ALTIUM_QUALIFICATION_RECORD` and the list of ids; without `--record` a revoke behaves as before. The same flag is
  reachable through `etch_exec` (`upgrade`), and a selective revoke reaches the plugin as op
  `revoke-manual-records` with `select` [{`at`, `families`, `reason`}] (older plugins refuse it).

- Dimension reference anchors and binding probe (C03-REF2): `pcb.primitives.inspect` dimension rows report
  `reference_anchors` (the raw native `Anchor` per reference, parallel to `references_nm`), and the opt-in
  `reference_probe=true` (with `kinds` including `dimension`; optional `probe_indices`, default -1..3, and
  `probe_tolerance_nm`, default 10000) adds per reference the arcs/tracks/pads/vias whose bounding box touches the
  point with the raw `References_IndexOf(primitive, k)` result. Read only (public SDK calls, inspect hash guard).
- PCB-side reuse blocks (U02): `etch reuse pcb-plan` plans an etch reuse block's layout onto parts already on the
  target board (block -> board designator map, net map, 0/90/180/270 rotation; schema `org.etch.reuse-pcb-plan`, sealed
  `plan_sha256` bound to the target PcbDoc sha256) and `etch reuse pcb-apply` applies it through the hash-bound
  `pcb.room.apply`, repours, verifies with `pcb.room.verify` and places silk. Apply needs `--receipt <plan_sha256>`,
  takes `--if-hash` and `--dry-run`, and refuses with stable codes (`REUSE_PCB_PLAN_SCHEMA`, `REUSE_PLAN_HASH_MISMATCH`,
  `REUSE_RECEIPT_MISMATCH`, `REUSE_IF_HASH_MISMATCH`, `REUSE_PLAN_STALE`, `REUSE_PCB_DESIGNATOR_MAP`,
  `REUSE_PCB_COMPONENT_MISSING`, `REUSE_PCB_DESIGNATOR_REUSED`, `REUSE_VERIFY_FAILED`). Altium's own
  `PCB:PlaceReuseBlock` places Workspace items and is not driven.

- Projects outside the work roots can be closed without revealing their paths (OUTSIDE-ROOT-NO-CLOSE):
  `workspace.inspect` lists them as `outside_work_root_projects` [{`handle`}] with opaque handles
  `outside:<n>-<hash>` (HMAC-SHA256 of the path under a per-worker random salt; no path, no file name), and
  `workspace.close_project` takes `project_handle` instead of `project_path` and closes that project without saving
  it (a modified project or member refuses with 409 `UNSAVED_DOCUMENT_CHANGES` and a count only). Result and errors
  carry the handle only; the released member documents reach the lifecycle as `resource_actuals.released_resource_hashes`.
  New errors: `PROJECT_HANDLE_INVALID` (400), `PROJECT_PATH_AND_HANDLE` (400), `PROJECT_HANDLE_NOT_FOUND` (404).
  Closing such a project also releases its open project document by hash, so the lifecycle records it as
  `operator-released-closed` instead of `OPERATOR_DOCUMENT_UNEXPECTEDLY_CLOSED`.
- Lifecycle receipts no longer name documents outside the work roots (RECEIPT-OUTSIDE-PATHS): `advisory.leases[].path`
  keeps paths inside the work roots and writes `outside:<hash>` (HMAC-SHA256 under a per-process random salt) for any
  other document.

- `library.cmplib.inspect` (gap LB2, component libraries): reads a local .CmpLib through the public SDK on a detached
  component set (`IComponentSet.LoadFromFile`, no document, no UI): groups, component definitions with parameters,
  model choices/links and local part choices, required parameters/models; `if_hash`, `max_components`; lower-case
  SHA-256 before and after (`LIBRARY_CMPLIB_MUTATED_FILE`); Workspace/vault refused (`LIBRARY_CMPLIB_VAULT_REFUSED`).
  Not yet proven live on a par instance; CmpLib writes are design-only.

- Pad/via libraries, read-only (F06-PVLIB1): `library.pvlib.inspect` lists a `.PvLib` file's templates (kind, sizes,
  revision, `template_sha256`) and `pcb.padvia_links.inspect` reports pad/via template links as linked, unlinked,
  out_of_date or missing_template. No library install, uninstall or edit. The PvLib document is read through a
  kind-checked cast (no Altium type test); another kind answers 422 `PVLIB_DOCUMENT_UNAVAILABLE`.

- `schematic.coords.round.plan` (S13-ROUND1, read-only): off-grid part, port, net label, junction, power object
  locations and wire vertices of a SchDoc against `grid` (default the document's snap grid), the snapped target per
  object, and the conflicts the snap would create (`SEGMENT_COLLAPSED`, `WIRE_OVERLAP`, `WIRE_NEW_TOUCH`); pure core
  `SchCoordRoundCore`, hash-guarded (`ROUND_PLAN_MUTATED_FILE`). The apply half is designed, not built.
- `schematic.coords.round.apply` (S13-ROUND3, write): {`path`, `if_hash` (required), `grid`?, `out_dir`?,
  `fault_after`? `save`|`readback`} re-plans on the live SchDoc; refuses `SHA256_MISMATCH` (409), `ROUND_CONFLICTS`,
  `ROUND_OBJECT_ID_AMBIGUOUS`, `UNSAVED_DOCUMENT_CHANGES`; noop without save when nothing is off grid; moves parts
  (`MoveToXY`), ports/labels/junctions/power (`SetState_Location`) and wire vertices (`SetState_Vertex`), safe-saves,
  reopens and verifies every target (`ROUND_READBACK_MISMATCH`); any failure restores the backup byte-exactly
  (`ROUND_APPLY_ROLLED_BACK`, else `ROLLBACK_FAILED`). Receipt `out_dir/round-receipt.json`. Fault hook also via
  `ETCH_FAULT_ROUND_AFTER_SAVE=1`. Core `SchCoordRoundCore.Decide/Verify/Restore` unit-tested; not live-proven.

- Project groups open and save natively: `workspace.project_group.import` (`path` to a saved `.DsnWrk`;
  409 `PROJECT_GROUP_UNSAVED_CHANGES` when an open document or the current workspace has unsaved changes; reads back
  the current workspace path and members) and `workspace.project_group.export` (`out_path`, optional `if_hash` of the
  current workspace file; 409 `PROJECT_GROUP_HASH_STALE` / `PROJECT_GROUP_OUT_EXISTS`; native export, reopen, and
  member readback, 422 `PROJECT_GROUP_READBACK_MISMATCH`). Both use `IWSM_Workspace.Import_FromFile`/`Export_ToFile`.
  `if_hash` matches with or without the `sha256:` prefix. Both report the previous and the new `.DsnWrk` in
  `resource_actuals.document_paths`; the job lifecycle expects exactly those to close / stay open (new lease
  ownership `job-retained-workspace`), any other close or open still fails `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`.
- Device sheets, follow-up (U04, DEVSHEET2): `schematic.block.apply` readback (and every sheet-symbol readback built from
  it) reports `mode: device-sheet` (or `design-item`) from the native SDK symbol type
  (`SCH.ISch_SheetSymbol.Internal_GetState_SymbolType`), so a device sheet no longer reads back as `hierarchical-sheet`;
  `schematic.block.apply` takes the test-only rollback canary `fault_after` (`save` | `readback`; refusals
  `SCHEMATIC_BLOCK_FORCED_FAULT` -> `SCHEMATIC_BLOCK_APPLY_ROLLED_BACK`, `SCHEMATIC_BLOCK_FAULT_INVALID`);
  `etch device-sheet list/plan --host-map HOST=LOCAL` maps the absolute host folder Altium writes in
  `[DeviceSheetFolderN] Path` to a local folder (sealed into the plan); an unmapped host folder is reported
  `host_only` and never resolved against the current directory (`DEVICE_SHEET_HOST_PATH_UNMAPPED`,
  `DEVICE_SHEET_HOST_MAP_INVALID`).
- Device sheets (U04): `etch device-sheet list <PrjPcb>` lists the project's `[DeviceSheetFolderN]` folders and their
  SchDocs (lower-case sha256, `in_project` flag); `etch device-sheet plan` writes a sealed plan (schema
  `org.etch.device-sheet-plan`, `plan_sha256` bound to the target SchDoc sha256 and the device sheet's sha256);
  `etch device-sheet apply` needs `--receipt <plan_sha256>`, takes `--if-hash` and `--dry-run`, and places the symbol
  through the hash-bound `schematic.block.apply`, whose new instance mode `device-sheet` sets the AD26 SDK symbol type
  `eSheetSymbolType_DeviceSheet`. Refusals: `DEVICE_SHEET_PROJECT_NOT_FOUND`, `DEVICE_SHEET_HASH_INVALID`,
  `DEVICE_SHEET_GEOMETRY_INVALID`, `DEVICE_SHEET_NOT_FOUND`, `DEVICE_SHEET_AMBIGUOUS`, `DEVICE_SHEET_IN_PROJECT`,
  `DEVICE_SHEET_PLAN_SCHEMA`, `DEVICE_SHEET_PLAN_HASH_MISMATCH`, `DEVICE_SHEET_RECEIPT_MISMATCH`,
  `DEVICE_SHEET_IF_HASH_MISMATCH`, `DEVICE_SHEET_PLAN_STALE`, `DEVICE_SHEET_CHANGED`. Workspace/vault device sheets
  (`eSheetSymbolType_DesignItem`) need a sign-in and are not driven.

- `pcb.jumpers.apply` (write-design, R15-JUMPER4): pad JumperIDs on one placed component and optional
  `set_kind: "jumper"`; save, close, reopen and native readback, byte-exact rollback on failure
  (`PCB_JUMPERS_APPLY_ROLLED_BACK`), `if_hash` guard (`PCB_JUMPERS_APPLY_STALE`), test-only `fault_after: "save"`.

- `pcb.jumpers.inspect` (read-only, R15-JUMPER1): jumper components, pads grouped by JumperID with the nets each
  jumper joins, per-net JumpersVisible and native subnet counts; guard code `PCB_JUMPERS_INSPECT_MUTATED_FILE`.
  Subnet jumpers are not inspectable (no public placed-track flag).

  out_of_date or missing_template. No library install, uninstall or edit.
- Pad/via library export (F06-PVLIB3/4): `library.pvlib.export` writes a board's pad/via templates to a new
  `.PvLib` (Altium-native create, `AddTemplate_1`, safe-save, reopen and readback); the source is guarded by
  `if_hash` and must stay byte-identical.

- `pcb.embedded_components.inspect` reports `flipped` per embedded component from the native
  FlippedOnLayer state or the mirrored designator text (AD26 resets FlippedOnLayer on reopen)
  (result 1.2.0); MANAGED-API notes that placement round trips are semantic.
- `pcb.embedded_components.apply` (X03): set inner-layer component placement, embed a component
  on an inner layer and add a board-level Cavity region; if_hash, refusals before change, save,
  reopen, empty native re-plan, byte-exact restore on mismatch (`fault_after: "readback"` canary).
  `embed_component` decides FlipComponent from the placement planned in the same call (an earlier
  `set_component_placement` counts), not the placement read before it.
- `pcb.embedded_components` inspect and apply skip internal planes by layer id before the signal-layer
  test (Altium answers every type test with yes); apply `fault_after` is a test-only param.
- `pcb.embedded_components.inspect` (X03, read-only): signal-layer component placement, Cavity
  regions (height, layer, owner, embedded-cavity flag) and components on inner signal layers.
  Designators are the component's own (unique per channel) with `source_designator` beside them
  (X03-DESIGNATOR-DUP, result 1.1.0).

- `pcb.constraints.schematic.plan` / `pcb.constraints.schematic.apply`: a user-facing plan/apply for the schematic
  constraints etch manages (Width rows per constraint net, comment `etch-schematic-constraint`), with `if_hash`, folder
  backup, same-manager re-plan readback, byte-exact rollback and the pre-add project restore on an empty set; the
  reply lists `reopened` documents. `pcb.constraints.schematic_probe.apply` replies list `reopened` as well.
- `pcb.constraints.schematic_probe.apply` (mutating write probe for schematic constraints, scratch copies): mode
  `add_width` adds one Width constraint to the flattened document's schematic constraint manager in the host
  exporter's order and saves it, mode `remove` deletes the constraints the probe added; needs `project` (the PrjPcb; canonical name, no `project_path` alias) with a matching
  `expected_sha256`, backs up the project folder and restores it byte-exact on failure. `pcb.constraints.inspect`
  stays read-only (the CSTRSCH5 `schematic_write_probe` parameter is gone).
- `pcb.constraints.schematic_probe.apply` takes an optional `net` (a constraint net name): `add_width` writes to and
  `remove` deletes the probe rows of that net only, so a remove can take one of several probe rows and keep the others.
  An unknown name fails with 422 `SCHEMATIC_CONSTRAINT_NET_NOT_FOUND` (lists the available nets); default stays the
  first net, else the "All Nets" class.
- `pcb.constraints.schematic_probe.apply` mode `remove` now saves the project file after it takes `Constraints.xml`
  off the project: before, the removal stayed in memory and the PrjPCB on disk still listed `Constraints.xml`. The
  saved file is checked; a leftover entry or a failed save fails with 422 `PROJECT_DOCUMENTS_NOT_SAVED` (rolled back).
- `pcb.constraints.schematic_probe.apply` mode `remove` takes `Constraints.xml` off the project while it is still open,
  then closes and deletes it, then saves the project: closing and deleting first left the entry in the saved PrjPCB
  (CSTRSCH24). A leftover that is not a source document fails with 422 `PROJECT_DOCUMENT_NOT_SOURCE` (rolled back);
  `PROJECT_DOCUMENTS_NOT_SAVED` details gain the PrjPCB hashes before and after the save.
- `pcb.constraints.schematic_probe.apply` mode `remove` restores the pre-add PrjPCB when Altium's own save writes
  `Constraints.xml` back into a migrated project (CSTRSCH25): `add_width`'s `baseline` gains `project_sha256` and
  `project_snapshot` (its own pre-add copy in the backup folder; both required by `remove`), and `remove` closes the
  project, copies that snapshot back byte-exact, reopens it and verifies hash, documents and the absent
  `Constraints.xml` (`project_restore` = `native_remove` or `backup_restore`). A snapshot outside the folder's
  backups or with another hash is 409 `SCHEMATIC_PROBE_SNAPSHOT_MISMATCH` before any write; a leftover after the
  save no longer fails with `PROJECT_DOCUMENTS_NOT_SAVED` (now only a failed save does). The `backup_restore`
  close no longer drops the operator's documents (CSTRSCH28): the project documents open before the close that were
  already open when the job started are reopened in order after the reload (documents the job opened stay closed);
  one that stays closed is 422 `PROJECT_RESTORE_REOPEN_FAILED` with its path. The `.PrjPcb` itself is never in that
  set (the project reload restores it).
- `schematic.junctions.cross.plan` / `.apply` (S13-JUNCTIONS, document mode; no typed Convert Cross-Junctions
  preference key exists): the plan lists 4-way wire crossings with/without junction (`SchCoordRoundCore.Crossings`);
  the apply {`path`, `if_hash`, `mode` `junction`|`unjunction`|`split_t`, `grid`?, `out_dir`?, `fault_after`?} adds or
  removes junctions or splits each junctioned crossing into two T junctions, refusing `CROSS_MODE_INVALID`,
  `CROSS_GRID_INVALID`, `CROSS_CONFLICTS`, `CROSS_OBJECT_ID_AMBIGUOUS`, `SHA256_MISMATCH`; safe-save, reopen readback of
  every wire and junction (`CROSS_READBACK_MISMATCH`), byte-exact rollback (`CROSS_APPLY_ROLLED_BACK`, else
  `ROLLBACK_FAILED`), receipt `out_dir/cross-receipt.json`, fault hook `ETCH_FAULT_CROSS_AFTER_SAVE=1`. Core
  `SchCrossJunctionCore` unit-tested; not live-proven.
- `pcb.room.plan` `op: "arrange"` (Arrange Rooms): rooms with their class members move as rigid blocks into a grid
  or row right of the board outline or inside `region_nm` (`spacing_mm`, `layout`); the plan lists each room's delta
  and the member `moves`, `apply_room_plan` writes them for `design.pcb.apply`. Fault hook
  `ETCH_FAULT_ARRANGE_AFTER_SAVE`. Live proof pending.
- `pcb.room.plan` `op: "slice"` now moves membership: the members right of the line leave the sliced room's
  component class (`update` with `add`/`remove` designator deltas) and join the new class (`create`, or `update` when
  it exists). An old class left empty is removed together with its room by default (a class still bound to a room
  cannot be deleted); `empty_class: "keep"` keeps it empty. Output adds `emptied_component_class`, `empty_class` and
  `already_sliced`. Re-planning an applied slice is `no-change` instead of `ROOM_NAME_TAKEN`, and repairs a slice
  that left members in the old class. `room_edits.apply_room_plan` applies class `update`/`remove` and room `remove`
  (rooms below move up one priority place) and refuses removing a class a room is still bound to. New errors:
  `ROOM_EMPTY_CLASS_INVALID`, `ROOM_SLICE_SAME_CLASS`.

- `etch upgrade qualify --manual --revoke` can remove single records (QUALIFY-REVOKE-NO-SELECT): the dry run lists a
  stable `id` per record (the record's own `id`, else `<recorded-at>-<8 hex>` over kind, by, families and reason), and
  `--record <id>` (repeatable; a recorded-at value naming exactly one record also works; usable with or without
  `--family`) removes only the named records. An unknown id, or one outside the `--family` scope, is refused with
  `ALTIUM_QUALIFICATION_RECORD` and the list of ids; without `--record` a revoke behaves as before. The same flag is
  reachable through `etch_exec` (`upgrade`), and a selective revoke reaches the plugin as op
  `revoke-manual-records` with `select` [{`at`, `families`, `reason`}] (older plugins refuse it).

- Governed dialogs record the pressed control (DIALOG-NAME-RECORD): the action driver's handled dialog event carries
  `invoked_control` {`name`, `automation_id`, `control_type`, `control_class`, `matched_by`, `activation`} (the
  control's own declared label only); `delegated-active-action` incidents carry the declared control the driver owns
  (`matched_by` `declared-allow-list`); `design.swap_optimizer.run` journal and receipt list `governed_dialogs` with
  each dialog's `invoked_control`, so the Results "OK" answer is quotable.
- `etch job <id>` (GET /v1/jobs/{id}) of a job interrupted by a host restart now shows its restart rollback as
  `restart_rollback` {status: restored | needs_attention | none, reason (e.g. changed_since_write, save_unconfirmed,
  ledger_unreadable), restored_paths}; GET /v1/recovery lists the same reason and restored_paths per job. New read-only
  `etch recovery` prints GET /v1/recovery (the CLI twin of the etch_recovery MCP tool; also `etch host recovery`).
- Worker build identity (WORKER-BUILD-SHA): `system.ping` `result.worker.build` and `/v1/health` `worker.build` report
  `commit` (full SHA, null when unknown), `dirty`, `kind` (`dev-reload`, `host-install`, `ci`, `release`, `unknown`)
  and `built_at`, stamped at build time as AssemblyMetadata (`BuildIdentity.targets`; `build-plugin.ps1 -BuildKind`,
  `etch dev` packs `etch-build-identity.json` from the developer checkout). No git call at run time.
- `design.draftsman.drawing.*` removes items explicitly (DRAFT-REMOVE1): a page's `remove` list names items by readback
  `id` and `kind`, pinned by the spec's `if_hash` (the drawing's `native_sha256`); the plan lists `remove_item`
  operations and `summary.removes`, apply removes them from the page's native `Items` collection. A stale hash, a
  missing id or a wrong kind refuses the whole plan (409); items the spec does not name still stay untouched.
  The apply's second plan (DRAFT-REMOVE2) checks the spec without its `remove` lists and `if_hash`, so a removal
  converges; sending the same remove list again is refused as stale (409 `DRAFTSMAN_DRAWING_IF_HASH_STALE`).
- `design.draftsman.drawing.*` places callouts and feature control frames (DRAFT-ANNOT2): kind `callout`
  (`target_mm`, `at_mm` tag point, `text`) through `CalloutDocumentItem` with a custom-text `CalloutTargets` anchor and
  a leader offset, and kind `fcf` (`target_mm`, `at_mm` frame point, `rows` of symbol, tolerance and up to three
  datums) through `FeatureControlFrameDocumentItem` rows and `FrameShift`; readback reports both, so a re-plan converges.
- `design.pin_swap_option.set` sets native PCB pad swap IDs per pad (PADSWAP-SET): `pad_swap_ids` =
  `[{designator, pad, swap_id_pad?, swap_id_part?}]` through `IPCB_Pad.SetState_SwapID_Pad/SwapID_Part` in the same
  native transaction as `EnablePinSwapping`; `plan_only` returns the per-pad from/to plan with no write; a missing
  pad refuses with `PCB_PAD_SWAP_PAD_NOT_FOUND` (also `_PAD_AMBIGUOUS`, `_IDS_INVALID`) before any write; after save
  the pads are read back (`PCB_PAD_SWAP_READBACK_FAILED`) and the receipt lists `pad_swap_changes`.
- `design.swap_optimizer.run` answers Altium's "Confirm Iterative Optimizer?" modal (SWAPOPT-ITERATIVE): new
  parameter `iterative` (bool, default `false` = No, a single pass; `true` = Yes); the audited dialog identity
  `sha256:02dce137...bac45` is declared in the action's dialog policy; journal, receipt and result record
  `iterative_confirm` (`requested`, `asked`, `answer`). Any other modal stays refused.

- Action dialog policy: Altium's control-less heads-up info overlay (`TForm_HeadsUpInfoTranslucent`, zero
  child windows and UI Automation elements) is recorded as a passive window (grant H88-B14C) instead of failing
  the action as ACTION_DIALOG_UNKNOWN (seen at save-board in `pcb.constraints.rule.apply`); variants with controls fail closed.
- `pcb.constraints.rule.plan` / `.apply` take `op` `delete`, which is refused on Constraint Manager boards with
  `CONSTRAINT_DELETE_CM_UNSUPPORTED` (422): the rule stays in the board's constraint data and comes back on the next
  open, and no public API removes it (`values` refused with `CONSTRAINT_DELETE_VALUES_FORBIDDEN`).
- `python -m etch_for_altium.variant_edit`: builds the desired `project-variants` bundle for `design.variant.plan`
  from a pulled bundle and a declarative edit (variant name, variant parameters, not-fitted/fitted designators,
  parameter variations). New variants get a unique ID derived from the name. Before, a real variant edit needed a
  hand-built Merkle bundle.

- `variant_edit` `alternates` (designator -> library reference): a library alternate whose alternate link (library,
  library reference, footprint) is copied from a component in the pull that uses that library reference; unknown or
  ambiguous references are refused. The repeat plan after `design.variant.apply` checks that the alternate link reads
  back valid with that library reference (before, it compared the component's own library reference, which stays the
  base part); the link's display and validity are Altium-derived. Docs name `if_hash` (not the deprecated
  `expected_plan_hash`) and `project` for `design.variant.apply` / `design.variant.delete`.

- `design.variant.pull` and the post-apply check of `design.variant.apply`: a fitted or not-fitted variation whose varied
  Comment Altium also reports as its alternate part is no longer a COMPONENT_VARIATION_ALTERNATE_INCONSISTENT loss
  blocker (before, a variant with a Comment parameter variation rolled back after apply). Other alternate-part text on a
  non-alternate variation still blocks.
- `design.variant.plan` and the post-apply check of `design.variant.apply`: the owning component's identity that the
  pull fills on a variation row (`/altium/properties/component/*`: footprint, library reference, designators, source
  library and document) is read-only. It no longer blocks a plan as "unpromoted variant fields" and no longer fails
  convergence (before, applying a new variation from `variant_edit` rolled back with VARIANT_CONVERGENCE_FAILED). A
  converged variation that requests an alternate part is blocked when its component's library reference differs
  from that alternate.

- `design.draftsman.drawing.plan/apply` place the remaining Draftsman tables:
  `transmission-line-table` (bound to the source board through its public
  constructor) and the generic `table`. `wiring-list` and `connection-table` are
  refused by name with `DRAFTSMAN_VIEW_KIND_UNSUPPORTED`: placing either makes
  Altium 26.12 raise a blocking Error dialog when the drawing updates from the board.
- `pcb.via_fence.plan` / `apply`: a fence or shield site that fails hole-to-hole or the
  solder-mask sliver against an earlier site of the same generator (a segment joint) is now
  moved along its path by the smallest shift (at most a quarter pitch, steps of 1/40 pitch)
  that passes every site check; it is dropped only when no shifted position passes
  (STITCH-D4 dropped it). Fence rows report `moved` (count per reason), `moved_count` and
  `moved_sample`; a re-plan computes the same positions.

- `ETCH_CLAUDE_DESKTOP_CONFIG` names the Claude Desktop config file that
  `etch mcp install --client claude-desktop` and the `etch doctor` `mcp roots`
  row use; unset, the per-OS default applies. The test suite points it, and
  the etch config, at a temp folder, so no test reads the user's own files.
- `etch spice --dialect` accepts only ltspice, fastspice, ngspice, spice3 and
  xyce (argparse choices); the MCP `etch_spice` enum derives from that list.
- Schematic IR plan path (SCHIR, D3 step 2, preview): `etch release plan <SchDoc> <desired> --scope schematic --observed <bundle>` (MCP `etch_plan` `scope=schematic`) builds an offline three-way plan (last applied / desired / observed) with addresses `schematic/<sheet>/<kind>/<id>` and `<parent>/entry/<id>` for sheet and harness entries, `--on-drift block|overwrite|adopt`, and the change set it applies. `etch pull --scope schematic` pulls a SchDoc or PrjPcb observe bundle. `ETCH_SCHEMATIC_IR=1` routes `schematic.apply` (etch call, MCP etch_call) through plan -> change set -> last-applied record; off by default until live-proven. Old `schematic.apply` params map to the same write.
- Schematic IR, step 2: `design.state.plan`/`design.state.apply` now plan and apply a given `change_set` also when the design-state scope values are unchanged (wire/label/port edits), and accept a change set without `desired_state_path` (change-set-only plan, same backup, rollback and reopen readback). The `ETCH_SCHEMATIC_IR=1` route now applies through `design.state` and also covers `harness.apply`. `schematic.sheet_plan.plan` and `schematic.sheet_book.plan` take `emit_change_set=true` and return a `producer` with a change set of `schematic.apply` children and the generator recorded per object; work a change set cannot express (new pages, sheet symbols, sheet options, blockers) withholds it. The three-way planner module is `schematic_plan_ir` (the 1.8.0 `schematic_ir` vocabulary module is unchanged). `schematic_state.plan_observe` now returns `no-op` for an unchanged managed object, like the host planner.
- `pcb.board_shape.apply` writes arcs: new `segments_nm` (ordered line/arc outline segments with centre, radius and
  start/end angles) next to `vertices_nm`, checked by exact close/reopen read-back with rollback. Changing straight
  edges of a filleted board keeps its fillets (before, every apply wrote straight edges only and dropped them). An
  outline equal to the current one is a no-op (`status: "unchanged"`, with `warnings` for a self-touching outline);
  shape checks guard writes only. `pcb.inspect` adds `board_outline_segments_nm` (native segment order, outside
  `native_state_hash`) and `board_outline_warnings`; `board_outline.outline_segments` uses them and falls back to
  `segments_from_readback` for read-backs without native order.
- `etch_code` saved skills: `etch_api.skills.save(name, code, doc)` / `run` / `load` / `list` / `delete`, a host
  store under the etch cache (`code-skills/`, one file per skill with a doc line; 16 KB, 200 skills). Saving never
  runs the code; `run` executes it inside the current script under its caps and read-only rule. `etch_api.search()`
  and `help()` list saved skills under the family `skills`.
- `etch_code` trace: each skill `save` / `delete` (a host-store write) appears in the run's `trace` as a host
  event (`host`, `skill`, `bytes`, `sha256` of the code, `after` = etch calls before it; never the code body).
  Host events do not count in `calls`.
- `etch_code` `fingerprint` argument / `etch run --fingerprint {workspace,off}`: `off` keeps a session without
  reading `workspace.inspect` (instances with a project the caller did not open); default unchanged.
- `etch_code` REPL sessions: optional `session` argument (default `"default"`); variables, defs, imports and read
  data are kept between runs of one MCP server and cleared on every non-read etch job, on a workspace fingerprint
  change, after 30 min idle, LRU above 8 sessions, or above 8 MB; the reply's `session` block says why.
  `etch_api.session.reset()` / `info()` in scripts. CLI twin: `etch run SCRIPT --session NAME` (files under the
  etch cache, shared by `etch` processes, cleared by any `etch` client's non-read job), `--info`, `--reset`.

### Changed
- Drawing profile etch-default 1.4.0, pad shape by family (owner H196): rounded lands only on IC lead families
  (SOIC/SOP/SSOP/TSSOP/MSOP/QSOP/SOJ, QFP, PLCC) and on QFN/DFN/SON/LCC signal pins; every other SMD package gets
  rectangular lands (SOT incl. SOT-89/SOT-223, SC70/SC88/SC89, SOD incl. SOD-123, DPAK/D2PAK, CFP, chip and molded
  passives). New keys `footprint.pad_shape.rounded_name_prefixes`, `rectangular_name_prefixes` (longest prefix wins),
  `ungoverned_name_prefixes` (BGA and connectors: USB, CONN, HDR, JST, DF40, TRS; pads left as the vendor made them) and `aspect_ratio_fallback` (`min_length_to_width` 2.5: a footprint whose name
  matches no list gets rounded lands when its median signal land length / width is >= 2.5, else rectangular); they
  replace `leaded_name_prefixes`, `no_lead_name_prefixes` and the H194 `rectangular_small` class. `etch lint`
  (`pad_shape`) flags wrong shapes both ways and `etch library ipc --pad-shape profile` rewrites both ways (summary
  `pads_rectangular` next to `pads_rounded`); the exposed pad stays rectangular, BGAs and through-hole pads are not
  governed, `exempt_footprints` still applies.
- Replies state their units (H170 U7A): `pcb.query` and MCP `etch_spatial` replies add a top-level
  `board_unit` (`mm`/`mil`) and an integer `<base>_nm` next to every `<base>_mm` (`pcb.copper.inspect`: `board_unit`); `library.inspect` on a
  PcbLib adds `<base>_nm` next to every `<base>_internal` plus `internal_unit: "altium_coord"`. Existing fields
  are unchanged. Shape change: `multiboard.assembly.mating_candidates` `ray_origin` is now `{x, y, z}` unit
  strings (`"12.5mm"`) instead of numbers, and a mate item's `ray_origin` must be unit strings (a number is
  `BARE_LENGTH`); `ray_direction` stays unitless.
- Action and MCP lengths need units (H170 U6): `schematic.coords.round.plan`/`.apply` and
  `schematic.junctions.cross.apply` `grid`, `multiboard.assembly.mating_candidates` `ray_radius` and the mate
  items' `ray_radius` (the candidates reply now gives it as `"1mm"`), and the MCP `etch_spatial` `margin`/`within`/
  `coupled_within` and `etch_render` `margin` take unit strings (`"100mil"`, `"0.5mm"`); any JSON number is refused
  with `BARE_LENGTH`. Pixel width/height stay px.
- CLI lengths need units (H170): every CLI length option (`--width`, `--max-escape`, `--margin`, `--grid`,
  `--region`, `--within`, `--search`, `--step`, `--coupled-within`, `--resolution`, `pcb route --from/--to/--via/--area`,
  `model --zoom`) and the MCP render `region` take unit strings (e.g. `0.2mm`, `8mil`, `0mm,0mm,20mm,10mm`); a bare
  number is refused with `BARE_LENGTH` naming the option. Values are whole nm internally; pixel options stay px.
- `design.pcb.plan`/`design.pcb.apply` keep layer-stack and room ownership in the project state file
  `<project dir>/.etch/state.json` (new optional params `state_path`, `import_state`) instead of `etch:` UniqueIDs
  (OWN-1). An adopt of these kinds is a state-only write (`status: "state-only"`, PcbDoc untouched); a create or
  update writes the state rows after readback and restores the previous bytes on rollback; a board with markers
  and no state rows refuses with 409 `STATE_IMPORT_REQUIRED` until `import_state: true`. Rooms no longer get an
  `etch:` marker. Docs: DESIRED-STATE.md "Project state file".
- `library.cmplib.create.apply` refuses before any native save (CMPLIB-CODEONLY, main 06:40): 422
  `LIBRARY_CMPLIB_SAVE_UNAVAILABLE`. No CmpLib save route works without the Workspace connection: detached `SaveToFile`
  returned false, the manager-made document save raised an access violation, and a client-registered CmpLib document
  (route A, CMPLIB-SAVE5, withdrawn) opened the Workspace "Connection" window. The request is still validated
  (400 codes, allowed `out_dir`) and the refusal's `details.plan` lists target, `target_exists`, `out_dir_exists` and
  each component id with its parameter count. The native save code is removed; the Altium-free publish protocol and its
  `details.stage` / `details.set_source` diagnostics stay in `CmpLibCreateCore` for a future route.

- `schematic.port_refs.apply` now also saves the project file natively (PrjPcb only, backup + byte-exact rollback),
  closes and reopens the project and reads the project cross reference flag and the ports back; `cross_refs_persisted`
  and `cross_ref_scope: project` are reported only when that readback after the reopen matches the mode (add: flag
  set and > 0 ports with a reference; remove: flag clear and 0), otherwise the scope stays `session`. New reply
  fields `project_saved`, `project_sha256_before/after`, `with_cross_ref_after_project_reload` and the read-only
  `project_cross_ref` state (also in `schematic.port_refs.inspect`). Live on Altium 26 (SL1 example copy): the saved
  project file keeps the cross reference settings but not the added-to-project flag, so after the reopen an add
  reads 0 ports and stays `session`; a remove reads 0 and reports `project` with its own note.
- `schematic.port_refs.apply` writes the project auto cross reference setting through the typed project interface
  (`IProjectProperties.DM_SetAutoCrossReferences`, add = 1, remove = 0) before the native project save, and restores
  the project file byte-exact from its backup when the readback after the reopen says not persisted (a save stays only
  when it carries a persisted change). New reply fields `project_restored`, `project_sha256_final`,
  `auto_cross_references_target` and `auto_cross_references_set`. The project interface is reached with a typed
  call (`AltiumCast.TryTyped`) instead of an `as` cast, without a type-test allow-list entry.
- `pcb.routing.process.apply` gloss/retrace on etch-owned copper (R10): a retrace that only removes owned copper on
  the selected nets (the sliver a gloss left) is applied with `removed_only: true` instead of rolling back with
  `ROUTER_CREATED_NO_COPPER`; a command that changes nothing fails with the new `ROUTER_NO_EFFECT` (422); other
  removals without new copper are still refused. The result gains `split_indices` (ownership index -> piece count
  after reopen; pieces are reported, not merged).
- `pcb.maintenance.run gloss-selected` takes `managed_prefix` + `nets` + `id` for etch-owned copper (runs the governed
  process gloss); an id-less selection is refused with a `hint` naming that route and `pcb.routing.process.apply`.
- Leaner `etch actions` text listing (LISTING-BUDGET): rows are unindented `name [flags] summary`, the summary drops
  words the row already shows (a leading `Read-only` on `[r]` rows; a leading verb that is a segment of the action
  name, with its article) and is capped at `LISTING_SUMMARY_CHARS` (58) in the format code. Full catalogue
  39981 -> 31645 bytes (418 actions), so ~100 more actions fit under the unchanged 40_000 budget. `--json` rows and
  catalogue text are unchanged.

- docs/MANAGED-API.md: the teardrop section tells apart apply's `native_count` (owned regions read back after
  the reopen) and inspect's `native_teardrop_count` (Altium TearDrop-flag primitives etch does not manage).
- `pcb.constraints.inspect` with `open_schematic_manager` also returns `manager_probe` (CSTRSCH2 diagnostic, read-only):
  a 10 s poll of `IDocument.DM_GetSchConstraintsManager` on every logical document while the CstrSCH view is open
  (`polled_ms`, `first_non_null_ms`), and for each opened view the manager lookup through its server document, its
  views and the workspace document for its file name, with the public interop interfaces each object answers to.
  `manager_probe.flattened` compiles the project and reads the manager from the flattened document
  (`IProject.DM_DocumentFlattened`), where Altium's own schematic constraint export takes it: `compiled`,
  `flattened_present`, `has_constraints_manager`, `constraint_manager_data_count` and the constraint sets (read-only,
  folder hashed before and after).
- Bundles: sparse design bundle uploads and downloads move objects in batches through the new `POST /v1/artifacts/batch/hashes`, `/v1/artifacts/batch/read` and `/v1/artifacts/batch/write` routes (one signed request per batch of up to 512 objects, 8 MiB read limit, SHA-256 checked per object on host and client, a write batch is checked in full before any object is written). A pull + plan + pull of a ~1250-object board now stays far below the host's 4096-requests-per-60-s replay cap. Older workers without the routes keep working through the single-object routes.
- Code mode: a cut-off reply (`truncated`) now also says how many bytes were cut, how many etch calls ran and what
  to do next (filter in code / print a summary); `CODE_TIMEOUT` gives the same, with `calls`. A plan call inside
  `etch_api.gather` is refused (`CODE_GATHER_WRITE`: gather runs in parallel and takes reads only); plans called one
  at a time work as before, writes stay `CODE_WRITE_REFUSED`. `etch_api.help` marks plans "not in gather".
- `design.annotation_swap`: swaps that start on the PCB (routes typed-pad-net, native-pin-pairs and
  selection-command) now need `schematic_update_method` "pin"; any other method is refused with the blocker
  `SCHEMATIC_UPDATE_METHOD_ROUTE_MISMATCH`. The native-normalize route keeps "net-label". With "pin", the
  sheet readback accepts a changed schematic pin only as the exact exchange of a declared swap pair; every
  other sheet change is still refused with `ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE`.
- Code mode: an `etch_code` script / `etch run` gets 64 etch calls by default (was 32); `max_calls` / `--max-calls`
  still accepts 1..200. The tool description and `etch run --help` give both numbers.
- The CLI builds its argument parser once per process instead of on every call (about 30 ms each); in-process
  callers such as the describe parity checks run much faster. It is rebuilt only when a variable that sets an
  option default changes (`ETCH_URL`, `ETCH_TOKEN_FILE`, `ETCH_SERVER_CONFIG`, `ETCH_TIMEOUT`, `ETCH_VERBOSE`,
  `ETCH_SNAPSHOT`). Help, errors and replies are unchanged.
- `pcb.via_fence.apply`: the result field `drc_delta` is replaced by the `drc` receipt (before/after counts, added rows by
  rule, allowed_new; the same fields as `pcb.routing.topology.apply`), and `drc: true` now refuses a regression.

### Fixed
- design.pcb plan/apply on a project without `.etch/state.json` (the first write) no longer fails with
  `PROJECT_STATE_INVALID` (B12): the C# empty state carried an in-memory int serial that the long-typed check
  refused. The serial is now read as any non-negative JSON integer (validate, after-apply, plan state section,
  apply reply); the Python twin also refuses a boolean serial, as JSON and C# do.
- Component `locked` is now the position lock (Altium "Locked", `IPCB_Primitive` Moveable) instead of the group's
  primitive lock; the primitive lock is a separate optional `primitive_lock` field (pull, plan, apply, schema). A part
  whose primitives are locked but whose position is free is now moved by the placement planner,
  `pcb.components.rotation.apply`, `pcb.groups.apply`, `pcb.groups.move` and `pcb.room.apply` (target components);
  each guard (`ROT_COMPONENT_LOCKED`, `GROUPS_COMPONENT_LOCKED`, `TARGET_COMPONENT_LOCKED`) reads the position lock,
  and a move clears and restores both locks. An IR written before the field existed omits `primitive_lock`: the plan
  ignores it and apply keeps the board's value; an old `locked: true` that meant the primitive lock shows as a plain
  `/spec/locked` change.
- A managed room created by `design.pcb.apply` no longer rolls back at convergence (BUILD5B2/B10): its ownership
  now lives in the project state file, so the re-exported room is managed and the second plan is empty instead of
  an `ADOPT_NOT_STORABLE` adopt. The same holds for a managed 2->4 layer stack (OWN-1).
- Route/copper write DRC delta (B15): the before/after passes run with the violation limit raised to 100000
  (restored and read back); a pass still at the limit gives a `capped` delta (non-unrouted rows + unrouted rows on
  the plan's nets, `excluded_count`) that is always refused, never accepted as clean. `plan-copper` with an empty
  actual writes the added nets into `actual_scope` and `apply-copper` re-pulls every written net (B16: no
  `PULL_HASH_MISSING`).
- `schematic.sheet_book.apply` with `allowed_compile_warnings` (CLI `etch sheets apply --allow-warning`) no longer
  fails `400 UNKNOWN_FIELD` at its internal re-plan: apply now removes the apply-only field before it calls the plan,
  as it already did for `expected_plan_hash`, `receipt_path` and `fault_after_page`. The plan request from the CLI
  never carries the field.
- A refused native ECO names why: `NATIVE_ECO_EXECUTION_REJECTED` details carry `failed_rows` (per refused row
  `index`, `kind`, `object`, `verb`, `status` and Altium's own `message`, e.g. `Add component: Footprint Not Found
  <name>`; at most 20) with `failed_row_count` and `failed_rows_omitted`, read by the public
  `PcbEcoActions.FailedModificationRows` (IModification2); was: only the code and per-row status.
- `schematic.apply` (also inside a `sheets apply` rollback journal): a `SCHEMATIC_READBACK_MISMATCH` now lists every mismatched id instead of the first one only. Each entry carries `id`, `kind`, `action`, `expected`, `found_native_id` and `found_object`: the read-back object with the planned UniqueId, else the one at the planned location (planned kind first). The list is capped at 20; `mismatches_omitted` counts the rest. `operation` and `actual` still describe the first mismatch.
- `design.pcb` apply with a managed layer stack (for example 2 layers to S-G-G-S) no longer rolls back with
  `DESIGN_CONVERGENCE_FAILED` (`ADOPT_NOT_STORABLE` on `layer-stack`): the layer stack joins component and polygon as a
  declared-ownership family. "managed" authorizes the write; the layers still compare by value after save.
- `etch device-sheet apply` is routed to the bridge (it stopped with `AssertionError(device-sheet apply)`).

- Generators (GEN-REGEN-3PASS): `scripts/generate_action_schemas.py` read `generated/action-params.json`, which
  `scripts/generate_api_surface.py` writes, so running it first left `generated/action-schemas.json` stale until a
  further pass. It now reads the params from the handler source through the same reader, so the two scripts run in
  either order and one run is final (`tests/test_action_schemas.py` fails if it reads the generated file again).
- Generators (GEN-ORDER2): `scripts/generate_action_schemas.py` took its result schemas from
  `generated/reply-schemas.json` (written by `scripts/generate_reply_schemas.py`, which took its action names from
  `generated/actions.json`), so a changed recorded reply needed the reply generator first. Both now read their
  sources directly: the results come from the recorded replies through the reply generator's own reader, the action
  names from `CapabilityCatalog.cs`, so the two run in either order relative to each other and to
  `scripts/generate_api_surface.py`.
- Generators (GEN-ORDER3): `scripts/param_drift.py` read `generated/action-params.json` (written by
  `scripts/generate_api_surface.py`), so a run before it wrote a stale `docs/param-drift.txt`. It now builds the
  params from the handler source with the same reader. `scripts/generate_capability_docs.py` and
  `scripts/generate_upgrade_gate_fixture.py` already read `CapabilityCatalog.cs` only and are now guarded by a
  test, so every generator reads sources, never another generator's output: one run of each, in any order, is final.
- `etch dialog dismiss` can close an untitled blocking dialog of a registered class (DIALOG-UNTITLED-DISMISS): the
  adapter, `system.dialog.dismiss` and `dismiss-altium-dialog.ps1` accept an empty title only for the exact classes
  in one shared list (now `TGoldenHintForm`, Altium's hint popup that latched a host as an unknown dialog); every
  other untitled dialog is still refused, and the adapter now also refuses a whitespace-only title like the plugin.

- Native document create (HARNESS-CLOSE): when Altium rejects the save of a new document
  (`NATIVE_DOCUMENT_SAVE_REJECTED`) or the save leaves no file (`NATIVE_DOCUMENT_SAVE_MISSING`), etch now closes the
  new document without saving instead of leaving it open; the error details add `new_document_closed` and
  `close_note` (why it stayed open, e.g. a modified flag that does not clear). The Draftsman apply rollback closes
  the drawing without saving (no save prompt) before it restores or deletes the file, and closes it again right
  before it deletes a drawing it created.
- Native document create (HARNESS-RECREATE): Altium keeps the key of a harness document (`.WirDoc`, `.LdrDoc`) it
  created, so creating the same path again in that Altium process fails "same key" and blocks every later create
  until a restart. etch now records each harness path it creates (per instance, keyed by the Altium process id and
  start time, so a Worker reload keeps it and a restart clears it) and refuses a re-create of a recorded path before
  any native call with 409 `ALTIUM_DOCUMENT_LIST_STALE` (`details.reason: "path_created_this_session"`,
  `preflight: true`, restart hint). A path that still exists keeps 409 `NATIVE_DOCUMENT_TARGET_EXISTS`.
- Native document create (HARNESS-STALE-PREVENT): before `OpenNewDocument`, etch now walks Altium's document lists
  and refuses with 409 `ALTIUM_DOCUMENT_LIST_STALE` (`details.stale_documents`, `preflight: true`, restart hint) when a
  listed harness document or the target itself is missing on disk, instead of letting the native call fail "same key".
  The `harness.document.create` rollback closes the new document through Altium before deleting it and keeps the file
  while Altium still lists it, so etch no longer creates the stale entry itself.
- `pcb.via_types.plan` / `.apply` match a requested via type with the board's existing drill pairs by the board's own
  layer names, in either layer order (VIA-TYPE-NAME-MATCH): `TopLayer` -> `BottomLayer` on a board that already has
  the regular `Top Layer` -> `Bottom Layer` type now plans 0 changes instead of a create that could never read back.
  Creates and `assign` spans carry the board's layer names.
- `pcb.drill_pairs.apply` replace mode refuses, before the backup, to drop a drill pair that vias still use
  (DRILL-PAIR-REMOVE-USED): `409 DRILL_PAIR_IN_USE` lists each such pair and its `via_count`. AD26 re-creates the
  pair of every used span on save, so the removal used to fail only at readback (`DRILL_PAIR_READBACK_MISMATCH`,
  rolled back).
- `design.workspace.apply` follows the candidate-target rule of `design.pcb.apply` (P10-EXEMPT1): without
  `approval_path`, outside a composite, a DsnWrk whose own path and every desired member project path are
  candidates (canaries or the daily work root, never a release root, no reparse segment) applies with no sealed
  approval (receipt `approval: "candidate-target"`, no attribution ledger entry). Any other target, a relative or
  empty member path, or a supplied approval keeps the sealed route unchanged.
- `design.workspace.apply` reopens the operator workspace at its original path (P10-FIX1,
  WORKSPACE-APPLY-OPERATOR-RESTORE): the copy under the journal directory is a content backup only (restore source
  only when the original has no file or changed during the job); a reopen that lands elsewhere fails
  `OPERATOR_WORKSPACE_PATH_DRIFT`; receipt `operator_workspace_reopened_at_original_path`. The job lifecycle declares
  `.dsnwrk` documents, and `workspace.inspect` reports `workspace_path` (below a work root only) and
  `workspace_in_work_root`.
- `design.workspace.apply` refuses an operator workspace without its own file on disk (P10-FIX2):
  `OPERATOR_WORKSPACE_UNSAVED` (409) before any change, instead of restoring from the journal backup copy and
  leaving that copy as Altium's current workspace.
- `design.variant.delete` / `delete_plan`: `expected_project_sha256` and `expected_plan_hash` accept bare lower-case
  hex like other actions (normalised to `sha256:<hex>`) instead of `HASH_INVALID` (VARIANT-DELETE-HASH-PREFIX).
- `design.variant.apply` and `design.variant.delete` declare the files the native save writes: a created or changed
  `<stem>.PrjPCBStructure` and new `History\*.Zip` files are listed in the receipt's `native_save_files`
  (`path`, `sha256`, `rule`, `change`) instead of failing delete with `VARIANT_DELETE_UNRELATED_FILE_CHANGE`
  (VARIANT-APPLY-STRUCTURE-FILE, VARIANT-RECEIPT-HISTORY-ZIP). Any other created, changed or removed file in the
  project folder still fails (new for apply: `VARIANT_APPLY_UNRELATED_FILE_CHANGE`, rolled back).
- Variant apply/delete rollback returns the native-save files to the pre-op snapshot: a changed
  `<stem>.PrjPCBStructure` is restored from bytes kept before the op, a created one and new `History\*.Zip` files are
  deleted (`native_save_rollback`: `restored`, `deleted`, `unrelated_clean`). Delete no longer ends in
  `VARIANT_ROLLBACK_FAILED` when the failed save had changed an existing structure file, and a rolled-back apply
  leaves no structure/history files behind. Unrelated changes are never touched by rollback.
- Docs: the native save rewrites the whole `.PrjPcb` on variant apply/delete (VARIANT-ROUNDTRIP-RESERIALIZE,
  accepted behaviour).

- `library.pvlib.export` accepts `if_hash` as `"sha256:<hex>"` (as etch prints hashes) or bare hex, any case;
  anything else is still refused with `PVLIB_EXPORT_SOURCE_HASH_MISMATCH`. A refusal after the source was opened
  (`PVLIB_EXPORT_NO_TEMPLATES` and every other failure) now closes the source board again when the call opened it.
- `design.pcb.apply` converges when it creates a via profile (or another resource whose ownership Altium cannot store): the re-export reads it back as observed, and that ownership-only difference no longer rolls the apply back with `DESIGN_CONVERGENCE_FAILED`. Any other difference still fails.

- Lifecycle memory ceiling is baseline-relative: C = min(K, max(cfg, open baseline + action headroom)) (headroom 13,504 MiB for `design.annotation_swap.apply`, 0 otherwise; `lifecycleMemoryHardCapBytes` K, default max(cfg, 18 GiB)). Writer and validator now apply one rule: over C the report is "failed", under C it is not rejected (the writer used to mark the overrun advisory while the validator rejected it). Report 1.2.0 records the cfg, baseline, headroom and cap; new `lifecycle-memory-ceiling` CLI command.

- `design.annotation_swap.apply` no longer rolls back a large swap as `ANNOTATION_SWAP_COMPILE_CHANGED_OBJECTS`
  when the final compile runs across a clock change that alters the width of the time text
  (SWAP-COMPILE-FALSE-CHANGE): a changed object whose only difference is its bounds is reported under
  `sheets[].clock_bounds_only` and not counted, only when it is a parameter or text string, the guarded compile
  permitted that unique id on that sheet as a clock-text change, and its fingerprint without bounds is equal.

- `design.annotation_swap.apply` no longer rolls back as `ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE` when Altium
  re-instantiates a sheet template on the apply's save/reopen and a parameter with byte-identical raw text comes back
  with another fingerprint (SWAP-TEMPLATE-REIDENTIFIED). The row is benign only on a sheet with a reidentified template,
  for the same parameter unique id, equal fingerprint without owner and bounds, and an owner that is unchanged or is
  that template's old -> new unique id; such rows and the template rows are listed in the receipt's
  `sheet_readback.benign_reidentified`. Every other difference still rolls back.

- `outjob.run` no longer succeeds when the run's Status Report names a generated file that is not on disk: every
  `Generated File[...]` in a fresh `Status Report.Txt` must exist under `out_dir`, else the run fails with 422
  `REPORTED_OUTPUT_MISSING` (`details.reason` `reported_output_missing`, `missing_files`, `status_report`). Altium
  reports a footprint-comparison html this way without writing it.

- `library.state.plan` no longer lists the symbol `implementations` provenance flags (`integrated_model`,
  `database_model`) in `property_changes` (S12-LINKS2): they are not persisted, not compared, and were shown as
  False->True rows next to a real link change. The drift decision is unchanged; a row added or removed whole is still
  listed whole.

- Library converge (S12 footprint-link flag drift): writing symbols whose footprint links carry
  `integrated_model`/`database_model` true into a SchLib refused with `LIBRARY_STATE_DRIFT_REMAINS`, because Altium
  resets both provenance flags on save (seen: 39 symbols into a new SchLib, 143 links, 31 symbols drifted). Plan,
  drift and collateral checks now leave these two flags out of symbol `implementations` rows (the model name, type,
  pin map, datafile links and other flags still compare); pull still writes what Altium reports, so content hashes
  do not change.

- ECO after a rollback (ANNOT3): a rolled-back `pcb.eco_from_schematic` restored the files, but Altium's loaded data
  model could keep the rolled-back schematic content, so the next `pcb.eco.plan` saw rolled-back designators and the
  apply refused `ECO_PLAN_STALE`. Restored sheets are now marked stale and the next ECO job on the project reloads
  them from disk and resets the compile time stamps. Not yet proven live.
- ECO after a rollback, root cause (ANNOT4): the rollback restored the files with `File.Copy`, which keeps the
  backup's older last-write time, so the restored sheets looked older than the copies Altium saved during the ECO and
  Altium served its loaded content for one more job (the first `pcb.eco.plan` after a rollback selected 0 and the
  apply refused `ECO_PLAN_STALE`). Restored files now get the restore time as last-write time.
- Back-annotation on board-level annotated projects (ANNOT3): `pcb.eco.plan` / `pcb.eco_from_schematic` refuse an
  `update-source` policy that can select designator differences when the project folder holds a `*.Annotation`
  file, with 409 `ECO_BOARD_LEVEL_ANNOTATION` before any sheet is loaded (was: apply, then roll back with
  `SCHDOC_NOT_MODIFIED_AFTER_BACK_ANNOTATION`).

- `design.pcb.apply` no longer refuses a lock/unlock-only component change with `UNRELATED_BOARD_CHURN` on
  `pcb/route/*` (PL4-LOCK-CHURN1): a component whose `at_nm`, `rotation_udeg` and `side` stay as observed only gets
  its lock flag written; it is no longer re-placed (which made Altium re-segment the board tracks on its pads) and
  its nets are not re-analysed. `SWAP_COMPONENT_LOCKED`, `GROUPS_COMPONENT_LOCKED` and `TARGET_COMPONENT_LOCKED` are
  `retryable: false` without the wait-idle `next` (a locked part is design state, not a busy host).

- `schematic.junctions.cross.apply` `split_t`: the new wire copies the source wire's colour and line width (typed
  `SetState_Color` / `SetState_LineWidth`) instead of Altium's default style (live finding S13-JUNCTIONS-LIVE1:
  8388608 / 1 vs 255 / 2); the reopen readback checks it (`style_mismatches`) and the reply lists `new_wires`.

- `pcb.room.plan` `op: "slice"` re-plans (live defects of the first slice proof): a slice line off Altium's coordinate
  lattice re-plans to `no-change` instead of `ROOM_NAME_TAKEN` (the snapped cut edge counts as on the line within one
  2.54 nm step); a re-plan after `empty_class: "keep"` is `no-change` (`already_sliced: "old-class-empty"`) instead of
  `ROOM_COMPONENT_CLASS_NO_BOARD_MEMBERS`; a `room-removed` no-change names `room`, `new_room`,
  `new_component_class` and adds a `note`, and an unknown room without an applied slice is `ROOM_NOT_FOUND` naming it.

- `project.documents.compare` false "identical" (P09-COMPARE-FALSEID1): etch passed both projects with `eCompareOnly`,
  so Altium ran its project netlist compare and ignored the two documents (live: a floating net label and an overlay
  text gave 0 differences). New `mode` parameter: `physical` (default) passes null projects and `eCompareOnlyPhysical`
  (document comparators), `logical` keeps the netlist compare; result field `compare_mode`. `identical` comes only from
  the difference count (`comparison_returned` stays a raw field); differences without a report fail with 500
  `COMPARE_REPORT_MISSING`, a missing report with 0 differences is normal.

- `cam.verify.inspect`, `cam.verify.capture` and `cam.verify.dialog_probe` lease the CAM input before opening it,
  so the Gerber/drill document is job-owned and the reply survives the lifecycle check (was
  `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` / `UNEXPECTED_DOCUMENT_OPENED` on 26.12).
- `cam.verify.inspect` and `cam.verify.capture` work on Altium 26.12.2.9 (O05-ABI-2612): the CAM viewer binding is
  now pinned per build (26.10.1.5 and 26.12.2.9); other builds still answer `CAM_NATIVE_ABI_UNVERIFIED` (412), whose
  detail now lists the bound builds.

- `pcb.query` error box (PCBQUERY-ERRBOX): an invalid expression no longer leaves Altium's modal "Error" box on the
  desktop. A lexical pre-check (empty, unbalanced quote/parenthesis, empty group, missing operand, schematic-only
  identifiers) refuses before any document is leased with 422 `PCB_QUERY_EXPRESSION_INVALID` (position, token,
  suggestion); other unknown keywords stay with the native check (400 `PCB_QUERY_INVALID`). The native validation and
  highlight run under an `ActionDialogPolicy` that allows only the OK button of that box and report 422
  `PCB_QUERY_ALTIUM_ERROR` with the dialog class and title.
- Schematic census, signal harness (SCH-HARNESS-READ1): a sheet holding a signal harness no longer makes `sheets apply`
  roll back at inspect-readback with 0x8000FFFF E_UNEXPECTED. Each signal-harness getter in the census, the state encoder
  and the script receipt now runs guarded; a failing getter is named in `read_errors` instead of aborting. AD 26.12
  throws from `ISchSignalHarness.GetState_HarnessType` (and the `IHarnessTypeHolder` route), so the line's harness type
  is reported absent with the reason; location, colors, vertices, line width and identifiers still read back.
- Harness connector primary contact (SCH-HARNESS-READ2): `primary_connection_position_internal` is measured along the
  exit edge, i.e. along the height for left/right entries and along the width for top/bottom entries (live AD 26.12:
  position 1000000 on a left-entry connector at (x, y) puts the tip at (x + w, y - 1000000)). etch had used the width
  for left/right entries, so the derived contact landed on the clamped bottom corner and a signal harness drawn to the
  edge middle missed it (ERC `eError_HarnessNetMissingHarnessType`). The derived default is now mid-edge (span / 2);
  the validation range follows the same axis.
- Native document create (HARNESS-DUPKEY): when Altium's own open-document list holds a stale entry,
  `IClient.OpenNewDocument` throws "An item with the same key has already been added" for every new document in that
  session (seen at `harness.document.create`); etch reported it as a bare 500 `ALTIUM_OPERATION_FAILED`. Every
  action that creates a native document (scaffold, PCB, harness, Draftsman, reusable blocks) now refuses with 409
  `ALTIUM_DOCUMENT_LIST_STALE` before any write; details carry `native_message`, `exception_type` and a restart hint
  (only an instance restart clears the list); the reply `hint` says to restart, not the generic `*_STALE` hash text
  (`ERROR_HINTS` now win over the suffix rule). Errors from the reloadable Worker now keep the Worker's
  `exception_type` in `details` for exceptions that are not etch's own (before, the host dropped it).
- `outjob.apply` `output_path` now persists: the container is taken out of release management
  (`ReleaseManaged{n}=0`, as Altium's own OutJobs with a chosen folder) and a folder under the project is stored
  relative to it; `""` hands the folder back to Altium. Before, Altium saved its default "Project Outputs for ..."
  folder and the apply failed with `OUTJOB_OUTPUT_PATH_NOT_PERSISTED`.
- Validation runs: a fatal row whose inline sample was trimmed now reports the fatal-row reason; only rows past the
  capture window or truncated counts mark the capture as incomplete.
- Validation runs (O03-MSGTRUNC1): the findings now judge every captured new error row, not the 64-row inline
  sample, so a complete capture with more new errors than the sample holds (a failing footprint comparison adds 67)
  no longer refuses with `messages_incomplete`; the inline `new_errors` sample in the job reply is unchanged.
- Validation runs: a `[Fatal Error]` row now reports `fatal_error_row` even when the run wrote no report (as a
  failing footprint comparison does); `no_fresh_report` is left for runs with neither a report nor a fatal row.
- `FIELD_REQUIRED`, `UNKNOWN_FIELD` and `INVALID_FIELD_TYPE` name the current parameter (`outjob.run` `out_dir`), not
  its wire name, in the message and `details.missing_fields`.
- An open harness project (`.PrjHar`) works with the job lifecycle and the workspace inventory (HARNESS-PRJ2):
  `workspace.close_project` on a `.PrjHar` no longer ends in `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`
  (`.prjhar` is now a declared lifecycle extension, so closing it is an intentional release), and
  `workspace.inspect` no longer fails with a 500 "not implemented" while one is open: the two document fields
  Altium's harness document adapter does not implement (`primary_implementation`, `harness_connector_count`)
  read null. Docs: wiring a WirDoc that an open `.PrjHar` owns is supported; a `.PrjPcb` stays 422 with the reason.
- `pcb.connectivity.apply` `assign-copper-nets` keeps free route copper without a unique id (B11-ASSIGN-READBACK): the
  re-net added such tracks to the net's member list (`net.AddPCBObject`) and the save dropped them, so the apply rolled
  back with CONNECTIVITY_READBACK_MISMATCH (no shape near the planned key after reopen); with `SetState_Net` alone the
  track survived but lost its net on save, also with a minted unique id plus net member. Such copper
  (`NetEditRulesCore.RecreateForNet`) (free tracks and arcs) is now replaced by a new object of the same geometry whose net is set before `board.AddPCBObject`; pads and
  identified primitives still take `SetState_Net` plus net member (`NetEditRulesCore.AddToNetMembers`). The receipt lists
  each re-netted primitive (`renetted`: old and new identity keys, net in memory before the save).
  AD26 splits such a replica where another track ends on it (live B11-FIX4): the readback accepts a planned straight
  track whose collinear pieces tile its rectangle and all carry the net (`NetEditRulesCore.SplitPieces`); a rolled-back
  apply's `memory_before_save` lists the copper found in each re-netted object's rectangle (`in_rect`).

- `pcb.constraints.schematic_probe.apply` mode `remove` no longer drops the project's other schematic constraints:
  it opened the manager transaction in removal mode (`StartTransaction(true)`), which deletes every row the
  transaction does not touch (live: 7 -> 0 while removing 1, the 6 saved "All Nets" rows lost). Both modes now
  use a normal transaction, and a write whose row count is not `total_before + added - removed` is rolled back
  byte-exact and fails `SCHEMATIC_PROBE_ROW_COUNT_MISMATCH` (inside `SCHEMATIC_PROBE_ROLLED_BACK`) (CSTRSCH18).

- Schematic constraint manager readback (`pcb.constraints.inspect`, flattened and per-document schematic managers) now lists
  `object_constraints`: constraints attached to nets, net classes, differential pair classes, xNet and xSignal
  classes, where `pcb.constraints.schematic_probe.apply` mode `add_width` writes; before, such constraints were
  invisible to the readback (CSTRSCH11).
- `pcb.constraints.schematic_probe.apply` declares the project folder's `Constraints.xml` (created by the first
  save of the schematic constraint manager and opened by Altium as a project document) before the write, so a
  committed write no longer fails reconciliation with `UNEXPECTED_DOCUMENT_OPENED`, and saves the PrjPcb the write
  marks modified, so the project closes without `UNSAVED_DOCUMENT_CHANGES`. The result reports `project_saved`,
  `project_sha256_after` and `constraints_xml` (CSTRSCH13).
- `pcb.constraints.schematic_probe.apply` counts on the write's own manager: the manager holds Altium-seeded
  "All Nets" defaults with no `Constraints.xml` on disk, so "no constraint left" never held and an unloaded manager
  read 0. `add_width` returns a `baseline` block (`constraints_xml_existed`, `project_documents`,
  `constraints_sha256`, `constraints_count`); `remove` takes it back as `params.baseline` (stateless, nothing stored
  on disk). Only with a baseline saying etch created the file, a consistent counter and a remaining set equal to
  the pre-add set row for row does remove delete `Constraints.xml` and take the documents add put on the project
  off it natively (`DM_RemoveSourceDocument`, saved; `PROJECT_DOCUMENTS_NOT_RESTORED` otherwise). Without a
  baseline it removes the constraint only (`constraints_xml.reason` `BASELINE_NOT_SUPPLIED`); a baseline that does
  not match the project is 409 `SCHEMATIC_PROBE_BASELINE_MISMATCH` before any write. The result adds
  `counter_consistent`, `remaining_equals_pre_add_baseline`, `project_documents_removed` and
  `constraints_remaining_after_view_close` (CSTRSCH15/16).
- `pcb.constraints.schematic_probe.apply` mode `remove` restores what the write created: once the schematic
  manager holds no constraint it discards Altium's document of `Constraints.xml` unsaved and deletes the file
  (inside the byte-exact rollback). The result adds `constraints_remaining`, `constraints_xml.deleted` and the
  project's declared documents before and after (`project_documents_before`/`_after`), the semantic PrjPcb
  comparison. Two branch test reds fixed: the object-constraint readback casts instead of an `as` type test on an
  Altium interface, and the dock-frame test follows the settled (re-sampling) call site (CSTRSCH14).
- Action dialog policy: a floating dock frame (`TClientBarControl`) that is owned by Altium but sampled while its
  owner is disabled for a moment (Altium closing a document) is re-sampled at most twice, 250 ms apart, before it
  fails closed as `ACTION_DIALOG_UNKNOWN`; unowned frames and denied titles still fail closed at once. Seen at the
  close phase of `pcb.constraints.schematic_probe.apply`.

- `draftsman.drawing.apply`: a failed apply that created the drawing now also undoes its registration in the project.
  The rollback no longer skipped the native removal when the project was loaded hidden, restores the `.PrjPcb` byte-exact
  from a backup if the native save differs, and sets `rollback_verified` only when the drawing, project and board hashes
  match their pre-apply values (else `DRAFTSMAN_ROLLBACK_FAILED`).
- `draftsman.drawing.apply`: a rollback now records which path restored the project (`rollback_path`: `native_remove`
  or `backup_restore`) in the journal and the 422 details, and removes the files the apply created next to the project
  or the drawing (for example a `.PrjPcb.<timestamp>.bak` or a new `.PrjPcbStructure`) plus its own backups, listed in
  `rollback_removed`. Only names absent from the pre-apply folder listing are deleted; a leftover fails the rollback
  with `DRAFTSMAN_ROLLBACK_FAILED`.
- `draftsman.drawing.apply`: a rollback now closes a project the apply loaded (only with 0 modified documents, else it
  stays open and the reason is recorded) before it removes the side files, so the `.PrjPcbStructure` Altium writes when
  the project unloads no longer reappears after the sweep; the folders are listed again after a 2 s settle. The journal
  and the 422 details record `rollback_project_close` (`closed`, `was-open`, `not-loaded` or `left-open: <reason>`).
- `pcb.rules.import` no longer refuses an unchanged board with `NATIVE_STATE_STALE` when `expected_sha256` or
  `expected_rules_file_sha256` is upper case or `sha256:`-prefixed (RULES-STALE1): both checks, and the
  `pcb.rules.export` check, now use the one hash normalization (`FileSha256.Matches`) like every other hash-bound check.
- Every action that checks a caller-supplied expected hash (`expected_sha256`, `expected_*_sha256`, `if_hash`,
  `expected_plan_hash` and plan `content_hash` bindings, about 130 managed sites plus the Python CLI checks) now accepts
  the hash upper case (as `Get-FileHash` prints it) or `sha256:`-prefixed, instead of refusing an unchanged file with
  `NATIVE_STATE_STALE` / `*_PLAN_STALE` (HASH-CASE-SWEEP; seen in `pcb.grids.apply`, JRNROLL-LIVE2). All of them use
  `FileSha256.Matches` (Python: `artifacts.sha256_matches`). Absent or empty values behave as before; a value that is
  not a SHA-256 is refused with the site's existing error code.
- `etch dev install` / `etch dev reload` no longer fail with `JSONDECODEERROR 'Extra data: line 4 column 20'` and drop
  the install summary (INSTALL-CLIENT-MULTIJSON): the client parsed the host script's stdout from its last `{`, which
  is the nested `host_build.instance_pins` object of the pretty-printed summary as soon as any instance has a host pin.
  The client now reads every top-level JSON value (`etch_platform.json_values`) and returns the last object as the
  summary, with earlier JSON values in `remote_events` and non-JSON lines (icacls/robocopy chatter) in
  `remote_diagnostics`; stdout with no JSON object keeps the output tail and names `summary_error`
  `DEV_DEPLOY_NO_SUMMARY` (exit code unchanged).
- Library form: pad-stack offsets (`offset_x/y`, `mid_offset_x/y`, `bottom_offset_x/y`) and
  `solder_mask_bottom_expansion` now take the short length form (`"0.12mm"`) like every other length, and pull
  writes them that way. Before, plan accepted the short name and converge rolled back with `UNKNOWN_FIELD` (F05-PADS).
- Harness wiring (HARNESS-WIRE-ENDPOINTS-NULL, closed): `harness.wiring.apply` failed its readback with
  `HARNESS_WIRING_READBACK_MISMATCH` (wire ends and pin wire lists empty) for a wiring diagram inside a `.PrjPcb`.
  Altium's harness engine connects wire ends only in a wiring diagram that belongs to a `.PrjHar` harness project or
  is a free document (Free Documents); in any other project the ends stay unconnected. `harness.wiring.apply` now
  refuses such a WirDoc before any write, and `harness.document.create` refuses `kind: wiring-diagram` with a
  `project_path` that is not a `.PrjHar`, both with 422 `HARNESS_WIRING_PROJECT_UNSUPPORTED` (details name the
  project and the supported homes). Create the WirDoc without `project_path` (a free document);
  `examples/test-boards/audio4/build_system.py` does so now. The readback still compiles the reopened document
  first and reports `readback.connectivity_compile` (a diagnostic; a free document needs no compile).
- PCB plans: a component declared `managed` with no other change is converged again (no op, no blocker). The
  ADOPT-NOOP rule planned it as an `adopt` and blocked it with `ADOPT_NOT_STORABLE`, so every board script that
  places components (e.g. `scripts/build_demo_board.py`) failed its second plan and rolled back. A component's
  ownership is declared by the desired state, never stored (the pull reads every component as `observe`); both
  planner twins agree. Other families that cannot store ownership still plan the blocker.
- PCB plans: polygons and the polygon manager declared `managed` with no other change are converged too
  (POLYGON-ADOPT-NOT-STORABLE). `scripts/build_demo_board.py` marks its ground pours and the polygon manager
  `managed`; the pull reads them back as `observe`, so the second plan blocked on three `ADOPT_NOT_STORABLE`
  ownership flips and the supply apply rolled back. Their ownership is declared like a component's; both planner
  twins agree. A real polygon edit is still an `update`.
- The health pre-check before a job submit on a named instance no longer fails a busy host after a fixed 5 s: it
  now waits min(client timeout, 15 s). When it does time out, the `CONNECTION_ERROR` message says "health
  pre-check timed out after N s; no job was submitted" instead of the bare socket text. The server identity
  (server-proof) health check follows the same rule: it waits min(client timeout, 15 s) instead of a fixed 5 s, and
  a timeout there says "server-proof health check timed out after N s; no job was submitted".
- `design.swap_optimizer.run` never opens Altium's pin-swap configuration dialog (SWAPOPT-MODAL): `discovery_only`
  now runs the leased compile and a native swap-information readback with no PinSwapper command; a real run refuses
  with `SWAP_OPTIMIZER_NO_SWAP_INFO` (no native call) when no component has pin swapping enabled and pad swap IDs;
  the configuration modal is declared Cancel-then-fail (`SWAP_OPTIMIZER_CONFIGURATION_DIALOG`) as a safety net.

- examples/audio4 system driver: reopens both board projects after every multi-board create and reuses an existing wiring diagram; `multiboard.inspect` leases the document it opens (no UNEXPECTED_DOCUMENT_OPENED on a PrjMbd).
- examples/audio4 system driver: creates the wiring diagram before the multi-board project (after a PrjMbd create, Altium reported the new SupplyCable.WirDoc twice).

- Errors: the `wait` next-call hint names `etch host wait-idle` (was `wait_idle`, which the CLI refuses); REPLAY_CACHE_FULL no longer points at wait-idle (the signed-request replay cache only empties as its 60 s window passes; retry after it). A test parses every CLI hint against the CLI. Bundle downloads stop at the first failed object instead of sending one request per remaining object.


- Install: the config tree checks no longer fail when another instance's runtime file (instances\<id>\document-locks\*.json) vanishes mid-walk (INSTALL-LOCKS-RACE: `dev install --previous` stopped with "Cannot find path ..." after the instance had already been stopped). Only "not found" is skipped; access denied and every other error stay fatal. The server.json ACL check walks the tree without `-Recurse` (which follows junctions in PowerShell 5.1).
- Generated action schemas now mark a param required when the action hands it to a core in a request object that
  refuses its absence (`vcs.refs.plan` operation), and list the fields an object param must carry when the action
  validates it (the `plan` of `pcb.room.verify`, `pcb.room.apply` and `pcb.cutouts.apply`: `plan_hash`, `operations`
  and the `instance_id`, `family`, `address` and `properties` of each operation). Other keys in such an object stay
  allowed. The action schema examples carry these fields.
- Generated action schemas now mark more params required the way the handlers already refuse them: a list
  refused when empty (`pcb.routing.fanout.plan/apply` components), an object field refused when missing or not an
  object (`pcb.geometry.distance` first/second, now typed object), a `.json` suffix check on a path read through a
  helper (six `project.review` report paths, now with a schema pattern), and a required-if resolved at a fixed
  `apply` dispatch (`schematic.block.sync.apply` expected hashes). Also newly required: `design.snippet.create.*`
  designators, `fpga.pins.compare` designator, `multiboard.project.create` child_projects, `project.import`
  source_paths, `release.run` expected_paths, `workspace.save_manually_edited_sheet` path/expected_disk_sha256.
  No param was renamed; the action schema examples carry the newly required fields.
- Generated action schemas also follow a core that hands the request object on to another core (up to three
  hops, cycles stop), so `vcs.refs.apply` now requires `operation` like `vcs.refs.plan`.
- Generated action schemas now list the canonical name of a renamed param (for example `project.snapshot`
  project) with the type, required-ness and conditions the old name had; the old name stays listed as a
  deprecated alias that is never required, and giving both names is refused in the schema as it is in the call.
  The MCP param guard accepts the canonical name; the action schema examples use it.
- Generated action schemas now express either-of params: when a handler refuses a call that gives none of two or
  more params (`if (a.Length == 0 && b is null) throw ...`), each of them is required unless another is given
  (`pcb.diff_pairs.plan/apply` patterns/pairs, `pcb.rules.apply` and `pcb.routing.constraints.apply`
  rules/remove/batch_check, `pcb.routing.corridors` net/width_mm, `schematic.block.plan` instances/delete_stable_ids).
  Old param names that still work with a PARAM_DEPRECATED warning (the param rename table) are marked
  `"deprecated": true` with the new name in the description (for example `project.snapshot` project_path).
- Generated action schemas (`etch describe`, action-schemas.json) now mark fields required that the handler always
  requires through a helper two or more unconditional calls deep (`design.snippet.create.plan/apply` snippet_dir), in an
  initializer argument of a base-level statement (`project.compile.explain` project_path, previous_snapshot_path), or
  through a getter that hands its field name to a throwing read (`project.options.plan/apply/pull` paths). 66 marks
  in 41 actions (`required`, a few `required_unless`); generic generator rules, no per-action cases. 35 examples updated.
- `etch dialog dismiss` (`system.dialog.dismiss`) can close a latched WPF dialog: the class check rejected every WPF host class (`HwndWrapper[<app-domain>;;<guid>]`) with `DIALOG_RECOVERY_CLASS_INVALID`. It now accepts exactly that shape (an 8-4-4-4-12 GUID, app-domain of letters, digits, `_ . -`) next to plain Win32 class names, and no longer accepts a class with a trailing newline. Main-window and account/license targets stay denied.
- Model staging re-uploads models whose host folder was deleted. The client's slot manifest used to skip every
  model it had staged before without asking the host, so after a scratch folder was removed nothing was sent and
  the next library apply failed `MODEL_NOT_FOUND`. Models the manifest trusts are now checked with one batch hash
  request (one probe per folder on hosts without batch routes); if any is missing, all are staged again.
- `etch dev install` / `etch dev reload`: a private overlay paired with an etch commit the tree does not contain now fails before anything is packed or sent (`OVERLAY_PAIR_MISMATCH`, naming both commits). The pair is the overlay checkout's latest `Pair etch <sha>` commit, which must be the tree's HEAD or an ancestor of it; before, a stale pair surfaced only as a host compiler error (CS0535). `ETCH_OVERLAY_PAIR_CHECK=0` skips the check.
- `etch dev install` / `etch dev reload`: a failed plugin build on the host now names its first compiler errors (up to 20 lines) and the path of the kept build log (`last-build.log` in the host's receipts folder) instead of only "Managed plugin build failed with exit code 1". `windows/build-plugin.ps1` keeps the full dotnet output (`-BuildLog` / `ETCH_BUILD_LOG`, default `obj\build-plugin.log`).
- Watchdog planned recycle closes Altium first: `run-managed-altium-watchdog.ps1` sends WM_CLOSE to X2 and
  waits up to `-GracefulExitSeconds` (default 30) before the force-kill fallback, and logs `planned-recycle-stop`
  (`close_sent`, `graceful`). After a force-kill the next X2 reopened a project closed before the recycle (Altium's
  per-user `LastWorkspace` still listed it); a normal exit gives Altium the chance to update that state.

- `etch dev install --instance <id>` refuses before stopping anything when the instance's registered shared build predates the host pin load-context fix and Altium loads it outside the default load context: that build never loads a host pin (health showed `source: instance-pin`, no registered build, the new pin `loaded: false` with no error), so the install used to restart Altium and then time out. The message asks for one shared install of a current build first.
- Restart rollback: the 31 native saves that sit inside an `if` or expression (save-result checks such as `if (!document.DoSafeFileSave(""))`) now seal their file in the rollback ledger right after a successful save, like the plain save statements, instead of only at action end (JRNROLL3). A host restart between such a save and the end of the action now restores the file to its backup bytes; before, it was only flagged `needs_attention` (`save_unconfirmed`). A failed save is still not sealed. A source-scan test fails on any new `DoSafeFileSave("")` call that is neither sealed on its line nor wrapped in `RestartRollbackCore.Sealed(...)`.
- A writing job interrupted by an Altium host restart no longer leaves its changed files behind silently (JOURNAL-NO-RESTART-ROLLBACK). Each native save a job records (today: project membership adds, e.g. a Draftsman drawing apply that adds the drawing to the PrjPCB) goes into the job's rollback ledger; at host start an interrupted job restores each file from its backup only while the file still has the hash the job wrote and the backup the hash before. A file changed since, or with a missing or different backup, is left as found and the job gets JOB_RESTART_ROLLBACK_NEEDS_ATTENTION; the result is in the job's `restart_rollback` and in `recovery.completed`.
- Restart rollback now covers every action that takes a byte backup before a native save (JRNROLL2), not only project membership adds: 67 backup sites in 55 action files track their backup in the job's rollback ledger (pending, with the pre-write hash), and each save seals it with the post-write hash (58 save call sites in 44 files, plus one seal when the action returns). At host start a sealed file is restored as before; a file that still has the backup's bytes is `unchanged`; a pending file that changed without a sealed save is never restored but flagged needs-attention (`save_unconfirmed`). Only the newest record per backup counts, so several saves after one backup restore to that backup.
- `variant_edit` alternates: the alternate's name is also written as the variation's varied `Comment` parameter.
  Every alternate in the research corpus (66/66) stores `ParamVariation Comment=<AlternatePart>`; an alternate
  written with no parameter variations read back with an empty AlternatePart after save and reopen
  (`COMPONENT_VARIATION_ALTERNATE_INVALID alternate_part=empty link=valid`).
- `variant_edit` alternates: the alternate is named by the linked part's Comment and linked by full library path
  (`identifier_kind` 3), both read from a `library.inspect` (`include_primitives`) result given as `--library`; Altium
  stores an alternate that way and read a by-name link back with an empty name (`COMPONENT_VARIATION_ALTERNATE_INVALID
  alternate_part=empty link=valid`). Without a matching inspect, or with no literal Comment, the edit is refused. The
  plan's alternate check compares the readback link with the desired link's symbol reference, not with the name.
- `design.variant.pull`: the compiled multipart identity check folds a `<uid>@<variant>` row onto `<uid>` when the
  suffix names a project variant (Altium lists an alternate's compiled copy that way; it is the same component). Two
  different base uids or sheets still raise COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT; the base row is kept.
- COMPONENT_VARIATION_ALTERNATE_INVALID detail names the failed condition (`alternate_part=empty|set
  link=missing|invalid|valid`), since a rolled-back apply keeps only the loss report.
- `design.variant.apply` writes an alternate variation's part name again after its library link (ALT-PART-NULL-READBACK).
  Writing the link left Altium's AlternatePart empty, so the reopened variation read back `alternate_part` null and
  the apply rolled back with COMPONENT_VARIATION_ALTERNATE_INVALID. The codec still fails closed on an empty part.
- `design.variant.pull`: the COMPILED_COMPONENT_MULTIPART_IDENTITY_CONFLICT blocker detail lists every
  (source path | source unique id | unique id) identity of the designator, not only the designator. The check itself
  is unchanged.
- Code mode: the "has no function" / `etch_api.help` hint names stub paths only (`workspace.workspace_inspect`),
  never the catalogue action name (`workspace.inspect`), which is not callable as `etch_api.workspace.inspect`.
- `scripts/import_action_replies.py` prunes stale fixtures only with `--prune`, and refuses it when `--logs`
  holds no replies (an empty log directory no longer deletes the committed fixtures).
- Code mode reference: inside an `etch_code` / `etch run` script, `etch_api.search(query, family=None, limit=5,
  detail="desc")` finds actions by name, description or parameter name and `etch_api.help(name)` gives the
  signature, kind (read/plan/apply/write), return format and description; both are local lookups that do not count
  against `max_calls`. Every `etch_api` function carries a generated `__signature__` and `__doc__` (from the action
  catalogue and the parameter hints, same rules as the typed stubs). An unknown function names the three closest
  actions; a bad-argument error adds the expected signature. The `etch_code` description points to these helpers
  and lists the action families.
- Maintainer list: the `system` hand proof now records its live job (`proof_job` =
  `1f42b6fa4c164534a4007914663bb7a8`, a sealed-approval no-op script apply on the 1.8.9 build), so
  `make_altium_compat_list.py --proven system` succeeds and writes `hand_proven.system.proof_job`.
- A sparse PcbDoc patch can delete managed resources it lists under `delete: [address, ...]` (plan shows delete ops).
  An observed or unknown address is refused (PATCH_DELETE_NOT_MANAGED, PATCH_DELETE_UNKNOWN); leaving a resource
  out of a patch still never deletes it.
- Code mode output budget: `etch_api.summarize(obj, depth=3, items=1, chars=1000)` returns a short shape summary
  (keys, list lengths, first item, long strings cut). `fields=[...]` on `pcb.inspect`, `pcb.copper.inspect` and
  `altium.selection.get` inside a script keeps only those reply keys (names from the recorded reply schemas, listed
  by `etch_api.help`); an unknown name is `UNKNOWN_FIELD` naming the valid fields. Safety keys are still lifted from
  the full reply.


- Per-instance host pins: a registered build that Altium loads outside the default assembly load context no longer
  counts as the pinned copy. Only the `etch-host-pin` context does; any other copy loads the pin, resolving Altium/.NET
  assemblies from its own context. `/v1/health` `host_build` quotes `load_context`, and a pin that is not loaded always
  carries an error (never `loaded: false, error: null`). `etch dev install --instance` fails as soon as the started
  instance reports that error instead of waiting for the timeout (HOSTPIN-NONDEFAULT).
- Hot-reload worker: when the host runs outside the default assembly load context (the registered build in a
  plugin context, or the `etch-host-pin` copy), the worker's context resolves Etch.Plugin, Altium and DXP assemblies
  through the host's own context (then the default one), so the worker binds the same copies as the host.
- Library converge (PcbLib): unnamed regions converge. Altium returns no name for an unnamed region; the readback
  compared that null to the planned `""` and rolled back with `LIBRARY_PRIMITIVE_READBACK_MISMATCH`. Pull now writes
  `""`, and a region `name` of `""` is accepted. Solder and paste mask modes and manual expansions on fills and
  regions converge and re-plan to no change (live). An integral number such as `60.0` in a desired bundle hashes
  like `60` on the host, so the plan is no longer `LIBRARY_BUNDLE_HASH_STALE`. `paste_mask_percent` on a fill,
  region or other non-pad primitive is refused with `LIBRARY_PASTE_PERCENT_PAD_ONLY` (Altium does not keep it).
- `pcb.via_fence.plan` / `apply`: a fence or shield site (new or moved) is now accepted only
  if its copper edge-to-edge gap to every accepted site and every board via (grid vias
  included), of ANY net, is at least the pair's dominant clearance rule gap, or the board's
  minimum clearance when no rule resolves; touching copper always fails (`copper_gap`
  reason). Before, two moved joint sites could end up touching (live: 0.600 mm apart with
  0.6 mm vias; merged mask openings hid the sliver) and the fence write was rolled back with
  `VIA_FENCE_DRC_REGRESSION` (+2 same-net via pairs).
- Install: a per-instance install that cannot read the running instance's health names the real restart (the instance's scheduled task `EtchInstance-<id>`) instead of a non-existent `etch instance-ctl`.
- Install: when the instance's health probe fails, `etch dev install` now quotes what it got (for example `HTTP 403 {"error":{"code":"CLIENT_ADDRESS_NOT_ALLOWED",...}}` or the timeout) instead of saying the health "does not answer"; the post-install readiness timeout quotes the last probe error too.
- Etch pause: `POST /v1/artifacts/batch/write` is refused while agent changes are paused, like the single-object `POST /v1/artifacts/content`; the batch reads still work.
- A writing job that fails a post-job check now lists every file its journal backed up in `declared_files`
  (not only the param-declared ones), and its `next_step` names the journal restore instead of a rollback
  action that does not exist.

- Draftsman (`design.draftsman.drawing.plan/apply`): a generic `table` placed an empty one-cell box. It now
  requires `rows` (1..64 rows of the same 1..32 string cells), apply writes them as Altium table cells, readback
  reports them, and Altium sizes the table from its cells (`size_mm` is refused for a table). A
  `transmission-line-table` on a board without layer-stack impedance profiles placed an empty 0 x 0 item; apply
  now refuses it and rolls back (422 `DRAFTSMAN_TRANSMISSION_LINES_NONE`, or 422
  `DRAFTSMAN_BOARD_DATA_UNAVAILABLE` when the board update left no layer-stack data).
- Draftsman (`design.draftsman.drawing.apply`): a new fabrication-view starts on the top layer, as Altium's own
  placement does; before, it had no active layer and drew the board outline only. The planner refuses section-view,
  detail-view and region-view by name with `DRAFTSMAN_VIEW_KIND_UNSUPPORTED` (no public constructor binds them to the
  board) instead of an unknown-kind error.
- Schematic ports (`schematic.plan` / `schematic.apply`): a port with `width_internal` and no `auto_size` is now a
  fixed-width port (`auto_size` resolves to false), so Altium keeps the width instead of auto-sizing it and the apply
  no longer rolls back on the readback. A fixed port without `width_internal` / `height_internal` now gets the native
  auto-size size (1,000,000 internal = 100 mil) instead of 100 (a flat sliver). `auto_size: true` with a
  `width_internal` above 1,000,000 (the readback floor seed) is refused at plan time with
  `PORT_WIDTH_IGNORED_BY_AUTO_SIZE`. Plan, apply and readback use one rule (`SchematicDirectivePlan.PortGeometry`).
- Logical connectivity (`logical.connectivity.apply`): ports now resolve their size through the same rule, so a
  port with `width_internal` above 1,000,000 and no `auto_size` is placed as a fixed-width port instead of being
  refused with `PORT_WIDTH_IGNORED_BY_AUTO_SIZE`; a port without a width keeps `auto_size: true`.
- Copper apply safety: the candidate rule (canary or daily work root) now runs before any document work.
  `design.pcb.copper.apply` checks the allowed path and candidate rule before it opens the PcbDoc, and its new
  `preflight: true` mode runs only that check. `etch apply-copper` / `etch_apply_copper` call the preflight
  first, so a refused board (403 `COPPER_APPLY_CANDIDATE_ONLY`) is never opened, re-pulled or given a pull bundle.
- `project.scaffold.plan`/`apply`: a relative `template` name (such as `blank.SchDoc`) now resolves under etch's
  template root `C:\Etch\templates` instead of the Altium process working folder (`C:\WINDOWS\system32`), where
  apply rolled back with `SCAFFOLD_APPLY_ROLLED_BACK`. A full path is kept as given. Plan now refuses a template
  outside the allowed roots (or a relative name that leaves the template root) with
  `SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS` and a missing one with `SCAFFOLD_TEMPLATE_NOT_FOUND`, and reports the
  resolved `template_path` per operation; apply checks every template before it creates the destination.
- `schematic.sheet_book.plan`/`apply`: the blank SchDoc `template_path` (and the per-page copy at apply) now uses the
  same template resolver as `project.scaffold`: a relative name resolves under `C:\Etch\templates`, may not leave it,
  a drive- or root-relative path is refused, and a template outside the allowed roots is refused at plan with
  `SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS`. The plan stores the resolved path; `TEMPLATE_NOT_FOUND` names it.
- `schematic.sheet_book.plan`/`apply`: a relative `template_path` (e.g. `blank.SchDoc`) no longer fails with
  `PATH_NOT_ALLOWED` naming `C:\WINDOWS\system32\...`: the host's generic path checks (document lease and the job
  lifecycle's start snapshot) now leave the template to the action's resolver, so `..` escapes and paths outside the allowed roots get `SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS` and
  an absent template gets `TEMPLATE_NOT_FOUND`. `C:\Etch\templates` is etch's built-in read-only template root for
  `project.scaffold` and the sheet book: templates there are read without the folder being an allowed root.
- `pcb.primitives.inspect` rows (compact, `full=true`, dimensions) carry `stable_id`, the id `pcb.unions.create`
  accepts in `stable_ids`, so free text, fills and regions can be put in a union without a topology read.
- `pcb.primitives.inspect` lists keepouts on request (`kinds: ["keepout"]`: free keepout tracks, arcs, fills and
  regions with `stable_id`), so keepout tracks and arcs can be named in `pcb.unions.create`.
- design.pcb adopt (`ownership: managed` on an observed resource) now also covers keepouts and dimensions: apply sets
  the etch UnionIndex in place (no remove/recreate). A keepout or dimension in a user union is refused with
  `ADOPT_UNION_FOREIGN`; `ADOPT_NOT_STORABLE` names the family and the reason.
- Adopting one of several identical keepouts or dimensions converges: on a re-pull, rows etch owns claim their
  recorded address before unowned identical twins (both codec twins), so the adopted row keeps its address and stays
  managed instead of being renamed and rolled back with `DESIGN_CONVERGENCE_FAILED`. PcbDoc codec 2.7.2: bundles
  cached under 2.7.1 miss the pull cache and are re-projected.
- A PcbDoc pull no longer reuses a cached bundle written before layer-set rows dropped `active_layer_id`: the codec
  fingerprint now names the layer-set projection (codec 2.7.1). The stale cache made the apply readback see 5
  layer-sets change (`active_layer_id` 60 -> null) and roll back an adopt-only apply with UNRELATED_BOARD_CHURN.
- Error replies whose next step is waiting for Altium now name `etch host wait-idle` (the CLI verb); they said
  `etch host wait_idle`, which the CLI refuses. A test parses every `next.cli` hint with the CLI.
- `design.pcb.apply` creates a free region or fill copied from a pulled one: the pulled `geometry.name: null`
  (unnamed) no longer fails the apply with INVALID_FIELD_TYPE and a rollback; a null name means no name.
- A sparse PcbDoc patch may add the first fill, region, keepout or dimension of a board without a hand-written
  `patch.collections` entry; the family's collection is used (was PATCH_RESOURCE_INVALID).
- Adopting an observed free text, fill or region (only `ownership: managed`, no other edit) plans one `adopt` op and
  apply stores the ownership (the re-pull reads managed); it planned 0 ops and dropped the claim. An adopt of a family
  that cannot store ownership plans a blocker ADOPT_NOT_STORABLE.
- `system.script.apply` receipt: each open SchDoc/PcbDoc of the targeted
  projects now also carries `primitives` (count) and `fingerprint`
  (`sha256:` + 16 hex over the document's primitives, order-free), read
  before and after the run. A script that edits a document without
  PreProcess/PostProcess leaves the file bytes and the modified flag
  unchanged; the receipt used to show such an edit as unchanged and now lists
  it under `changed`. Each `changed` entry names the differing `fields`.
  Schematic primitive keys use the raw stored text of labels, parameters and
  text frames (e.g. `=CurrentTime`), not the evaluated display text, so two
  reads of an unchanged sheet give the same fingerprint.
  Other documents keep `null` for both.
- Tests: the three host-pin installer harness tests that need Windows PowerShell are marked Windows-only, so
  Linux CI no longer fails on them; on Windows they run unchanged.
- `design.pcb.plan`: document, grid, guide, layer-set, dimension and text operations (and their approval tuples)
  now carry risk `low-risk`, the value the design-plan 2.0.0 schema allows; they said `low`, so such a plan failed
  schema validation. The required approval tier is unchanged (both values rank lowest). Plans with these operations
  get a new content hash: re-plan before apply. A test validates a full layer-set + text plan from both planners
  against the schema.
- `etch pcb stitch apply`: a refused fence write after the grid now returns its detail in the error envelope (`error.details`: `status` undone/partial_apply, `fence_refusal`, `grid_backup`, DRC before/after) on the CLI and through MCP; before, only the code and message came through.
- `pcb.via_fence` site check: a fence site whose solder mask opening would leave a sliver below the minimum against a board via (for example a grid via written by the same `etch pcb stitch apply`) is now skipped as `mask_sliver` by geometry; Altium's pair check missed it and the fence write was refused with 3 new MinimumSolderMaskSliver rows.
- `etch pcb stitch plan` after an apply no longer plans to delete the stitching vias that sit next to a pour tile seam. Altium returns a pour as tiles with straight seams, and a seam through a via's relief void made that void a notch in two tiles, so the planner saw no copper under the via (a 4-layer test board: 74 of 311 vias planned for deletion, a few new ones planned). The planner now joins the tiles back into one copper area before it checks the copper under a via. Plans for boards without stitching vias are unchanged.
- `pcb.routing.topology.apply` (also used by via stitching) with `drc` and a repour now compares the DRC after the write against a repoured baseline: the pours the write will touch are repoured first, so rows from stale pours are no longer blamed on the new copper; the receipt's `repour.baseline` reports them (`stale_pour_rows`).
- A route, stitch or teardrop apply whose repoured DRC baseline shows rows the board did not have before (stale pours, poured under older rules) is now refused with `STALE_POUR_DRC_ROWS` and the original restored, instead of leaving those rows on the board silently. Pass `allow_stale_pour_rows=true` (CLI `--allow-stale-pour-rows` on `etch pcb route apply` and `etch pcb stitch apply|remove`) to accept them. The compact stitch output now shows `repour.baseline`.
- `etch pcb stitch apply|remove` repoured every polygon on the board after the stitching write (`pcb.maintenance.run
  repour-all`, the same whole-board refresh that let a route apply go from 5 to 182 DRC rows) and never checked the DRC.
  The grid write (`pcb.routing.topology.apply`) and the fence write (`pcb.via_fence.apply`) now each carry the route-apply
  guard: only the pours the added or removed vias overlap are repoured (`--repour-all` keeps the old whole-board repour,
  `--no-repour` none) and a write that adds DRC rows is restored byte-exactly and refused (`ROUTING_DRC_REGRESSION`,
  `VIA_FENCE_DRC_REGRESSION`; `--no-drc` skips the gate). The result reports repoured/untouched pour counts and the DRC
  before/after per write. A fence refused after an applied grid undoes the grid: the vias the prefix owns are re-read, every
  via the grid write created must be there exactly once under its ownership index (and nothing else owned), then exactly
  those are removed by ownership index through the same guarded write (removal by the unique ids the create rows report
  failed live on a 311-via grid with `ROUTE_REMOVE_ID_NOT_OWNED`: vias get no persisted unique id, so the ids are gone
  after the grid write's save/reopen), the same pours are repoured, and the board is checked against the pre-apply state
  (DRC count not higher, and an IR hash of the touched scope that keys pours by outline/net/layer/settings and leaves
  their regenerated fill out); the apply fails as "undone", or as `PARTIAL_APPLY` with the remove command when the
  check fails.
- `pcb.routing.topology.apply`: create/replace rows report the new primitive's `unique_id`; new optional param
  `remove_unique_ids` removes exactly those primitives of the managed group (no routes, same repour/DRC guard and
  readback; ids not owned under the prefix are refused with `ROUTE_REMOVE_ID_NOT_OWNED` before any change; only ids read in the same session work: tracks/arcs/vias get fresh ids on every reopen, so `etch pcb stitch` no
  longer uses it). `PARTIAL_APPLY` messages and details name the native error code (`native_code`), not only the
  wrapper message.
- `pcb.via_fence.apply`: new optional params `repour` (none/touched/all, default none) and `drc_allowed_new`; `drc: true`
  is now a gate (rollback + `VIA_FENCE_DRC_REGRESSION`) instead of a report, and the result field `drc_delta` is
  replaced by the `drc` receipt (same fields as `pcb.routing.topology.apply`).
- `etch pcb route apply` saved a write whose DRC got worse (5 -> 182 rows on a 4-layer board) and only reported the delta;
  it also repoured every polygon on the board, so stale inner-plane pours the plan never touched were refreshed and saved.
  The repour and a DRC gate now run inside the one `pcb.routing.topology.apply` write (new optional params `repour`
  none/touched/all, `drc`, `drc_allowed_new`; direct callers keep the old behaviour by default): only the pours the
  written copper overlaps are repoured (receipt `repour` lists repoured/skipped pours, or says nothing was touched),
  `--repour-all` keeps the whole-board repour as an opt-in, and new DRC rows the plan did not declare restore the
  original file byte-exactly and fail with `ROUTING_DRC_REGRESSION` (inside `PCB_ROUTING_TOPOLOGY_ROLLED_BACK`).
- `pcb.routing.context` (and so `etch pcb route plan`) failed with `PCB_LAYER_NOT_FOUND "Top Layer"` on boards whose copper
  layers are renamed: the routing-via rule probe used the default "Top Layer"/"Bottom Layer" span and the stack lookup matched
  names only. One shared stack-layer lookup now serves via and test-point spans, via-span matching, drill pairs, plane-layer
  edits, the routing-context probes and the via-fence through-via test: the board's own layer name first, then the V6 names
  (Top Layer, Bottom Layer, Mid-Layer n, Internal Plane n) by layer id. `PCB_LAYER_NOT_FOUND` now lists the board's copper layer names.
- `pcb.drill_pairs.apply` on boards with renamed outer layers: the kept top-to-bottom platform pair is found by layer id,
  and a pair spec naming "Top Layer"/"Bottom Layer" matches the board's own layer names on readback. Stack layer kinds
  (signal/plane/other) now come from the layer id instead of an interface type test that always answers yes.
- `etch model apply`: a repeat apply that the host reports as `unchanged` (every body already holds its previewed transform) no longer downloads the library again; the local file keeps its bytes, the result now carries `status` (`applied` or `unchanged`), and an `unchanged` reply whose library hash moved is refused with a pull hint.
- `etch model preview` on a named instance writes its renders under that instance's work root (`<work>\canaries\model-preview`); the fixed shared folder was outside the instance's allowed roots and every preview failed with `PATH_NOT_ALLOWED`. The default instance keeps `C:\Etch\canaries\model-preview`.
- `workspace.inspect` lists only projects that lie below a granted work root. Projects opened elsewhere are counted in `outside_work_root_project_count`; `project_count` is the number listed, and `focused_project` / `focused_document` are null when they lie outside a work root.
- `system.servers` reports a requested name that has no known module file in `not_probed` (with `not_probed_reason`) instead of `unavailable`; `unavailable` now means a known module whose file is missing.
- A missing input file named in a `bulk.execute` item or reached by a `design.state.inspect` scope is reported as `FILE_NOT_FOUND` (404), like a direct call, instead of `ALTIUM_OPERATION_FAILED`.
- Content hashes: a JSON document whose plain objects carry a non-text `value`, `name` or `kind` (for example a drawing profile exception `{"value": 2600}`) now hashes instead of failing with `InvalidOperationException`; only parameter primitives still require a text `value`. Every hash that worked before is unchanged.
- `cam.verify.inspect`, `cam.verify.capture` and `cam.verify.dialog_probe` given an Altium design document (PcbDoc,
  SchDoc, project, library, OutJob, Draftsman or multi-board file) are now refused by the client with
  `CAM_INPUT_KIND_UNSUPPORTED` (409) before any job is queued on the host; the plugin keeps its own refusal.
- Sheet drawing book: the `TEMPLATE_NOT_FOUND` blocker says the template must be a blank `.SchDoc`, names the
  extension it got (a `.SchDot` sheet template is not accepted) and reports a missing file separately.
- `project.parameters.apply`: an `expected_sha256` that is not a SHA-256 (64 hex characters, bare or `sha256:<hex>`)
  is refused with `HASH_INVALID` (400) naming that form, instead of a misleading `NATIVE_STATE_STALE`.
- The lifecycle receipt of a job that opened documents records `advisory.memory_census` (Altium private memory after
  the job's documents are closed, and the managed heap), so repeated large jobs show their memory floor per run.
- pcb.initialize: `vertices_nm` (the board outline) is now a declared required parameter and a missing or non-array value is refused with FIELD_REQUIRED / VERTICES_REQUIRED before any file is created. Before, the call created and cleared the PcbDoc, then failed with a bare "The given key was not present in the dictionary." reported as PCB_INITIALIZE_ROLLED_BACK.
- `library.transfer.apply` (SchLib): a symbol whose native component copy came back without its pins
  and graphics (seen on a MOSFET symbol: 29 primitives in the source, 9 in the copy) is now repaired
  natively before saving: the missing ordinary children are copied one by one, as schematic placement
  already does. The transfer applies and verifies after reopen instead of rolling back.
- `library.transfer.apply` (SchLib): a `primitive-count-mismatch` difference now lists the counts by
  kind (`by_kind` rows `[kind, source, copy]`), each applied row reports `rehydrated_children` and
  `clone_by_kind`, and a rolled-back transfer includes the `applied` rows.
- `etch pull` of a board with a board-only component (a logo, fiducial or mounting hole placed from a footprint
  library, with no schematic link) no longer reports a loss that makes the whole board observe-only. Such a component
  is keyed by its native board UniqueID (else its designator) and reported as `COMPONENT_BOARD_ONLY`; the keepouts,
  dimensions, pads and footprint copper it owns carry the same key, so placement apply finds it. A component with no
  schematic link, no board UniqueID and no designator is observe-only on its own: the loss report names it under
  `reviewed_observe_only` (`COMPONENT_IDENTITY_UNAVAILABLE`, plus `KEEPOUT_OWNER_UNKEYED`, `DIMENSION_OWNER_UNKEYED`,
  `NET_ENDPOINT_OWNER_UNKEYED` for the rows it owns) and the rest of the board stays plannable. Because footprint
  copper of a board-only component now carries its component key, the segment hash of that copper changes once
  compared with a pull from an older worker; rows pulled by an older worker carry an empty key and are read as owned
  by an unkeyed component (observe-only with review notes), not as board-level keepouts.
- Schematic IR / compile guard: evaluated special strings (`=CurrentTime`,
  `=CurrentDate`, `=Time`, `=DocumentFullPathAndName` ...) no longer act as state. Text-bearing SCH IR records
  (labels, parameters, net labels, power ports, text frames) store and hash their raw text as `identifier` and no
  `description`, so two refreshes of an unchanged sheet give the same parameter address and the plan between them
  has 0 blockers (parameter addresses of earlier bundles change once). `schematic.inspect` primitive rows of text
  objects carry `raw_text`; the compile-transient guard compares it, so a clock that ticks between the identifier
  and description reads no longer fails with `COMPILE_TRANSIENT_NATIVE_DRIFT`.

- `project.documents.compare` no longer hangs Altium when both documents belong to one project: Altium's comparator
  raised a modal error on its main thread and the job never returned (could not be cancelled). Such a pair is now
  refused at once with 409 `COMPARE_SAME_PROJECT_UNSUPPORTED`; copy the project folder and pass the copy as
  `second_project_path` (two-project compares are unchanged).

- Read actions that load a project hidden no longer compile it with a bare `DM_Compile` on unloaded, unleased
  sheets (vacuous compiled graph, `UNEXPECTED_DOCUMENT_OPENED`): `bom.inspect`, `bom.validate`, `project.review`,
  `design.cross_probe.inspect`, `design.swap_optimizer.probe`, `project.documents.compare`, the upgrade gate, the
  xSignal-class read of PCB inspection, multi-board child connectors and the compiled pin-terminal reads now use the
  shared leased, guarded compile (`load_mode` loaded), as `project.compile.explain` does since COMPILE-EXPLAIN-DIVERGE.
- `project.compile.explain` / `project.compile_incremental` no longer fail on a freshly loaded project: a fresh snapshot gave `INCREMENTAL_COMPILE_DIVERGED` (the incremental snapshot came from unloaded sheets) and `verify_full: false` gave `UNEXPECTED_DOCUMENT_OPENED`. Full compiles now use the guarded `project.compile` route (sheets leased and loaded), and the new mode `full-native-sources-not-loaded` reports that case. `INCREMENTAL_COMPILE_DIVERGED` details now include `mode`.
- Write and apply actions that load a project hidden compile it the same way, inside their own action lease and in
  place (backup and journal order unchanged): `bom.apply`, `outjob.activebom.create`, `design.variant.pull`,
  `design.variant.apply`, `design.swap_optimizer.run`, `schematic.sheet_plan.apply` and
  `library.model_transform.board_export_probe` (COMPILE-UNLEASED).



- `design.variant.apply` keeps the project's current variant (it used to make the last managed variant current,
  so `design.variant.delete` then refused that variant with VARIANT_CURRENT_DELETE_DENIED). The current variant
  and the WasSelected flags are restored after the writes; the receipt quotes `current_variant_before` /
  `current_variant_after`; a changed current variant after reopen rolls back with VARIANT_CURRENT_NOT_RESTORED.

## 1.8.10 - 2026-12-09

### Added

- Copper apply (phase 2 of the copper desired state): `etch apply-copper` / MCP `etch_apply_copper`
  write an applicable copper plan to a candidate (canary or daily work root) PcbDoc through the new native
  action `design.pcb.copper.apply`. The plan hash must match the plan, the desired and last-applied bundles
  must still hash to the plan inputs, and a fresh scoped re-pull must hash to `inputs.actual` (else
  `PLAN_STALE`). Removed members delete every native piece they cover, added members are created as typed
  tracks/arcs/vias on the net in one batch; save, reopen, the touched nets' normalized hash must equal
  desired, else the file is restored byte-exactly (`COPPER_APPLY_VERIFY_FAILED`). Optional DRC delta
  (default on). The last-applied state is written only after a verified apply; `adopt` is IR-only. Plans
  now carry `actual_scope` (the compact plan shows `actual_scope_count`).
- Code mode (preview, read-only): MCP `etch_code {script, max_calls?}` behind `ETCH_MCP_PROFILE=hybrid+code` and its CLI twin `etch run <script> [--max-calls N] [--json]`. The script runs in Pyodide on Deno (no network, files, processes or host environment) and calls `etch_api.<family>.<function>(**params)` with the typed-stub names; every call passes the read-only guard and the `etch_exec_read` route, write effects are refused (`CODE_WRITE_REFUSED`); canonical names and params resolve to the wire call before the guard, `etch_api` is pre-bound, and each call's reply reaches the script in full (no `result_file` spill inside the sandbox; the script's own reply keeps the normal cap). Caps: 32 calls (up to 200), 120 s, 64 KB script and output; the reply carries a compact call trace and lifted safety fields. The runtime is optional and not shipped: `deno` on PATH (or `ETCH_DENO`) plus `ETCH_PYODIDE_DIR` = a Pyodide 0.28 dist folder (about 12 MB); without it the call answers `CODE_RUNTIME_MISSING`.
- Maintainer list: the `system` family has a hand-proof entry (`etch_upgrade_families.MAINTAINER_PROVEN`) for
  `system.script.plan` / `system.script.apply`. The self test never runs scripts (script apply always needs a sealed
  approval), so the proof is a live sealed-approval run on the release build. `make_altium_compat_list.py --proven
  system` is refused until that run's job id is recorded in `proof_job`; the entry then lists it under
  `hand_proven.system.proof_job`.
- `etch upgrade check`: self-test route cases `xsignals`, `fanout` and `snippet` (families routing and project)
  cover `pcb.xsignals.apply`, `pcb.routing.fanout.apply` (its no-copper refusal, board unchanged) and
  `design.snippet.create.apply` / `design.snippet.place.apply`, so a passing family receipt now covers these writes.
  `system.script.apply` has no route case: it always needs a sealed approval and the host script allowlist, which
  the self test never creates.
- `pcb.constraints.rule.plan` / `pcb.constraints.rule.apply` also write hole size (absolute mode), plane connect and
  polygon connect reliefs, plane clearance, solder and paste mask expansion (zero and negative values allowed), length,
  matched lengths, hole-to-hole, annular ring, mask sliver, silk-to-mask and silk-to-silk rules through their public
  setters; a hole-size rule in percent mode is refused (`CONSTRAINT_RULE_MODE_UNSUPPORTED`).
- `pcb.constraints.inspect` gains opt-in `open_schematic_manager` (needs `project_path`, Constraint Manager projects only): opens the schematic-side Constraint Manager with Altium's registered `ConstraintsManager2:OpenSchConstraintsManager`, reads every logical document's constraint manager again (`schematic_manager.readback`), closes the views it opened and fails with `READ_ONLY_INSPECTION_MUTATED_FILE` if any project-folder file changed. No dialog is admitted.
- `pcb.constraints.rule.plan/apply` take `op: "create"`: adds a missing Constraint Manager rule of the given `kind` (for example `minimum-annular-ring`, `matched-lengths`, `max-min-length`) through Altium's public rule factory, with the same backup, save, Constraint Manager sync, fresh-open readback and stale-hash refusal as an edit. A repeated create with the same values is `unchanged`; an existing rule with other values is refused (`CONSTRAINT_RULE_EXISTS`), never replaced. Classic boards keep using `pcb.rules.apply`.
- `design.draftsman.drawing.plan`/`apply`: `angular-dimension` items (`line1_mm`, `line2_mm`
  on two straight edges of a board view, `at_mm` text point). Each line point snaps to the
  closest board-view line within the snap distance, as Altium's own placement does; the
  dimension measures the angle of the sector between the two lines that holds `at_mm`, and
  its arc runs through `at_mm` around the lines' intersection. Parallel lines: 422
  `DRAFTSMAN_ANGULAR_LINES_PARALLEL`. A plan that moves a line re-sends `at_mm`.
- `design.draftsman.drawing.plan`/`apply`: `radial-dimension` items (`target_mm` on a hole,
  round pad or arc edge of a board view, `at_mm` text point, `value` `radius` | `diameter`).
  The target snaps to the closest arc within the snap distance as Altium's own placement does;
  the leader runs from the arc centre to `at_mm`. Only board-primitive arcs (outline corners,
  cutouts, holes, round pads) snap, not component outline graphics of an assembly view.
- `design.draftsman.drawing.plan/apply` offers `ordinate-dimension` (`origin_mm`,
  `points_mm` with 1-64 points, optional `at_mm`): apply snaps the origin and every
  point to board-view point snaps within 0.5 mm (as `linear-dimension`) and lays the
  zero line from the origin towards `at_mm` (0, 45 or 90 degree directions). The plan
  matches origin, points and `at_mm` within the same 0.5 mm. New dimensions also get
  the document font and black text for tolerances (the ordinate renderer needs both).
- Sparse library edits: `etch pull <lib> --select ADDR|NAME|GLOB` (repeatable; MCP `etch_pull`
  `select`) lists just the named resources of the pulled bundle, with unique ids shortened to an
  unambiguous prefix; `--only FILE` (MCP `only`) writes them as a patch file bound to the pull
  (bundle hash + library sha256). `etch apply` / `etch_apply` with a patch file merges it onto its base:
  unnamed resources plan as no-op, never delete; it always plans before it applies and refuses a stale
  base (`PATCH_BASE_STALE`, `PATCH_BASE_NOT_FOUND`) or a plan that touches an unnamed resource
  (`PATCH_SCOPE_VIOLATION`). The plain pull and its bundle bytes are unchanged.
- Sparse PcbDoc edits: `etch pull <host PcbDoc> --bundle DIR --select ADDR|NAME|GLOB [--only FILE]` (MCP `etch_pull`
  `select`/`only`) lists dimensions, keepouts/text/fill/region, board-setup layers and rules/classes/xsignals by
  resource address and writes a patch bound to the pulled root (manifest hash + native sha256). In remote mode the
  pull mirrors the host root into `<patch stem>.base/` beside the patch (without `--only`: the client state dir,
  `pcb-roots/`) over the artifact route, reply key `mirror: {objects, downloaded}`: the first pull of a board fetches
  every object, later pulls only the changed ones. Local mode still needs a readable `DIR` (`PATCH_BASE_UNREADABLE`).
  `etch release plan` / `etch_plan` (and apply) with the patch merge it onto that root into `<patch stem>.desired/`
  (unnamed resources plan as no-op, never delete); a remote-mode patch also checks the host root is unchanged and
  uploads the merged root to `<DIR>.<patch stem>.<hash>.desired` on the host (unchanged files are not re-sent). Both
  refuse a stale base or a plan beyond the patch, like the library path. Copper nets keep `--select pcb.copper.net[...]`; a selection of
  other resource types is `SELECT_FAMILY_UNSUPPORTED`.
- `design.annotation_swap`: differential pair-to-pair swaps (`mode: "pair"`) run on the `typed-pad-net` route too,
  with `routed_copper: "unroute"`, the DRC gate, sheet readback and byte-exact rollback of pin swaps. The pair
  contract is unchanged (two compiled pairs, one Pair Group, polarity kept). Part swaps stay on `native-normalize`.
- `design.annotation_swap.apply`: the receipt and the reply carry a top-level `unroute` block (`nets`, `removed`
  per object kind, `removed_total`); before, the counts were only in the journal's execution evidence.
- Library pull and converge round-trip pad stacks: `pad_mode` 1 and 2, full-stack inner layers
  (`stack_layers`, size and shape) and the pad's offset from the hole. Altium saves one offset per pad in every
  pad mode, so differing mid/bottom or per-layer offsets are refused (`PAD_OFFSET_ONE_PER_PAD`) instead of lost.
- Library pull and converge round-trip a pad's separate bottom solder mask expansion
  (`solder_mask_bottom_expansion_internal`) and paste sized by percent (`paste_mask_percent`). Before, pull dropped
  both silently. An absent field means off; the expansion Altium derives from a paste percent is not compared.
- `system.script.plan` / `system.script.apply`: the open-document pull covers only the script project and the optional
  `target_project_path`. Other open projects are only counted
  (`other_open_projects`): never listed, hashed or named. A targeted
  document outside the allowed roots refuses with
  `SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS`.
  The script plan has the shared plan shape (one `script.run` operation at
  tier `top`, empty `blockers`, `policy_hash`, `provider_fingerprint`), so
  `plan.review` and `plan.approve` accept it; apply refuses a plan written
  under another policy or provider (`SCRIPT_PLAN_STALE`).
  `system.script.apply` declares the script, its script project and the
  project's member scripts before `RunScript` opens them, so they are closed
  as job documents instead of failing the run with
  `UNEXPECTED_DOCUMENT_OPENED` after the script has already run.
- `design.pcb.pull` / `etch release plan` / `etch release apply`: free board text, fills and regions are now
  resources (`texts`, `fills`, `regions`; types `text`, `fill`, `region`) next to keepouts and dimensions.
  Pulled ones stay observed until adopted; managed ones are updated in place (UniqueID, font, mirror,
  justification and net kept), created, or deleted when planned; an observed one missing from desired is never
  deleted. The net is readback only. Text is low risk, fills and regions electrical risk. The PCB mirror codec
  moves to 2.7.0. New error `FREE_PRIMITIVE_UNION_FOREIGN`: the primitive sits in a union etch does not own.

### Fixed

- docs/ALTIUM-UPDATES.md: the self-test route table listed `eco`, `schematic-apply`, `library-apply` and `harness`
  as "none yet" although they have runners, and missed `silkscreen`, `unions`, `stitching` and `multiboard-system`.
  It now matches `etch_upgrade_families.ROUTES`, and a test keeps the two in step.
- Tests always run the checkout's own code: `tests/conftest.py` puts `src` and `tests` first on `sys.path` and on
  `PYTHONPATH`, so CLI subprocess tests no longer import an installed etch and pass on stale code
  (`tests/test_src_first.py`).
- Content store: lone surrogates in IR text are refused with `INVALID_UNICODE_CODE_POINTS` (InvalidUnicodeError),
  like U+FFFE, instead of a bare UnicodeEncodeError.
- `etch_compat.run_cli` drops its unused `ask` parameter.
- Python content store (`design_merkle`) refuses text containing U+FFFE with `INVALID_UNICODE_CODE_POINTS`,
  like the C# store (whose NFC step throws "invalid Unicode code points"; both accept U+FFFF), instead of
  writing objects C# cannot write.
- `multiboard.system.plan`: a failing module-outline read now leaves the
  overlap check with unlisted modules "not checked" (warning with the reason)
  instead of failing the plan.
- Tests: the `etch trace` / `etch spice` CLI subprocess tests import etch from
  the checkout (`PYTHONPATH=src`), so they pass without an installed package.
- `design.draftsman.drawing.apply`: a `linear-dimension`'s `at_mm` now places its
  dimension line and text at that sheet point. Altium keeps the point as an offset from
  the end anchor; apply wrote it as an absolute point, so the text rendered far off the
  sheet position while the readback reported `at_mm` unchanged. Apply writes the offset
  after snapping, the readback adds it back, and a plan that moves an end re-sends `at_mm`.
- `design.draftsman.drawing.apply`: a new `component-view` now draws its component. Apply
  converged but the view rendered empty in the drawing and its PDF export; apply now gives
  each new component view Altium's display settings from the Draftsman preferences, as
  Altium's own placement does.
- `design.draftsman.drawing.apply`: a new `component-view` without `size_mm` now takes its
  part's own extent (as Altium's component view renderer measures it); it took the whole
  board frame before, so the readback `size_mm` was the board size.
- `etch pull <local SchDoc> --select` (and `--select`/`--only` on host pulls other than a PcbDoc, MCP `etch_pull`
  likewise) silently ignored the selection; it is now refused with `SELECT_UNSUPPORTED`.
- `design.annotation_swap`: part swaps (`mode: "part"`) gather the pins of every gate of a multipart component.
  Each gate has its own unique id, so the plan target, the PCB pad map and the native writer used to see only
  one gate. Gates are joined by component designator (the gate suffix of the part id is stripped: U11A and U11B
  are U11, U1AA is part 27 of U1); the same key maps a gate without a PCB link to its PCB component.
- `design.pin_swap_option.set` accepts the same candidate targets as `design.pcb.apply` (`IsCandidateOrDaily`):
  the anchored canaries root or the instance's own work root, never a release root or a path through a reparse
  point. It used to accept only `<root>\canaries`, which a per-instance worker cannot reach, so PCB pin swapping
  could not be enabled on an instance copy (`PIN_SWAP_OPTION_CANDIDATE_ONLY`).
- `design.annotation_swap` plans and applies on hierarchical projects: a PCB component whose source unique id carries the sheet-symbol path (`SHEET\SUB\COMP`) now links to its schematic part by the leaf id when exactly one PCB component carries that leaf; repeated channels stay blocked with a "no unique schematic link" detail instead of thousands of `COMPONENT_LINK_INCOMPLETE` blockers. CLI twin `annotation-link-keys` (ProviderDataCli) for the mapping.
- `design.annotation_swap` links every gate of a multipart component through its one PCB-linked gate: the check compared the PCB designator ("U1") with the gate's full designator ("U1A") and reported each unlinked gate as `COMPONENT_LINK_INCOMPLETE` (37 on a 31-gate + 2-gate board). CLI twin `annotation-link-sibling` (ProviderDataCli). Apply looks up the swap target and its pad owners by the schematic key of their PCB source id, so a hierarchical board no longer rolls back at `configure-pcb-swap-metadata` with a missing `SHEET\COMP` key.
- `design.pin_swap_option.set` receipts are compact: `pin_pairs_manager` keeps `pin_pair_count`, a
  `pin_pairs_sha256` over every board pin pair and only the pairs on the target components
  (`touched_pin_pairs`). It used to list every pin pair on the board (10.8 MB for one component).
- Generic approval channel: a supplied `approval_path` that is not a string
  now refuses with 409 `APPROVAL_INPUT_INVALID`, as documented (was 400
  `FIELD_REQUIRED`).
- `design.snippet.place.apply`: a failed apply also removes the copies it had added to the open document
  before the file is restored.
- A layer-set spec that sets `active_layer_id` is now blocked at plan time (`design.pcb.plan`, `etch release plan`,
  MCP `etch_plan`; the .NET and Python planners agree): the blocker row carries `code`
  `PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE` and the plan summary lists it in `blocker_codes` (present only when a blocker
  has a code, so other plans keep their hash). Before, it planned one operation and the host refused it only at apply,
  with a rollback. `schemas/design-plan-2.0.0.schema.json` allows the two optional fields.
- `etch release plan <PcbDoc> --desired x.patch.json` and MCP `etch_plan` with a PcbDoc patch now fill the host's
  required `observed_bundle_path` (the root the patch was pulled from: `host_base` in remote mode, `base` locally)
  and `migration_registry_fingerprint` (this client's registry); explicit `--options` still win. Before, the host
  refused the plan with `FIELD_REQUIRED` unless both were passed by hand.
- PcbDoc apply of a sparse layer-set patch (B09): the host counted every observe-only layer set as a removal
  and refused with `PCB_LAYER_SET_DELETE_UNAVAILABLE` (byte-exact rollback). Only a set missing from the desired
  root is a removal now; the managed set is updated in place by name (`UpdateLayerSetV7`, no delete + create).
  An edit to one of Altium's built-in sets (`&All Layers`, `&Mechanical Layers`, ...), which Altium regenerates
  from the layer stack on save/reopen, is refused before any write with `PCB_LAYER_SET_BUILTIN_READONLY` (live: the
  in-place update did not survive reopen and failed late with `DESIGN_CONVERGENCE_FAILED`). Both codes are in
  ERROR-CODES.
- PCB layer-set resources no longer carry `active_layer_id`. Altium reads no per-set active layer back
  (`IPCB_BoardLayerSet` has only a name and a layer list); the host reported the board's current layer on every
  row, so an edit of that field could never read back. Pull drops it (also from older hosts' snapshots), and a
  desired spec that still sets it is refused with `PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE`. The write argument is
  derived: the board's current layer when the set includes it, else the set's first layer.
- A sparse `pull --select` reply (CLI and MCP) carries a `hint` when selected resources come back
  `"ownership": "observe"`: plan ignores edits to them until the patch sets `"ownership": "managed"`.
- CLI error output now carries the same `hint` as the MCP reply: `etch call`, `etch host` and the CLI error envelope
  (text and `--json`) show the fix-the-call hint for coded errors such as `FIELD_REQUIRED`, `UNKNOWN_FIELD`,
  `INVALID_FIELD_TYPE`, `*_EXTENSION_INVALID` and stale-hash refusals. One shared function (`etch_errors.hint`) feeds
  both surfaces; the hint names the describe call neutrally (`describe <action>`), the `next` field keeps the exact
  MCP and CLI twins. MCP capped replies now carry the hint too, not only compact `etch_exec` replies.

### Changed

- `etch upgrade qualify --manual --revoke` names its scope: `--family F`
  (repeatable; removes only your records whose families are all named, never a
  wildcard record) or `--all`. Without `--yes` it is a dry run that lists exactly
  the records it would remove and keep; the interactive prompt is gone. A scoped
  revoke reaches the plugin as op `revoke-manual-families` (older plugins refuse
  it instead of removing every family).
- `design.draftsman.drawing.plan/apply` offers `linear-dimension` again: apply snaps
  each end to the closest board-view point (outline vertex, pad or hole centre) within
  0.5 mm, so Altium renders and exports the dimension; the plan matches ends within the
  same 0.5 mm. No such point: 422 `DRAFTSMAN_ANCHOR_NOT_FOUND` with `details.nearest_mm`.
- `design.snippet.place.plan` / `.apply` are no longer marked "not yet proven": SchDoc and PcbDoc placement are
  proven on a live host.
- `design.snippet.create.apply` shows the source document through the foreground lease before it focuses the view,
  and its result has a `focus` field (`current`, `set` or `retried`).
- `design.snippet.place.apply` takes a test-only `fault_after` (number of copied objects) to prove that rollback.
- MCP default profile is now `hybrid+code`: `etch_code` is listed in addition to every hybrid tool (about 200 more
  tokens of tool definitions once). `etch-mcp --profile hybrid` (or `ETCH_MCP_PROFILE=hybrid`) lists the previous
  hybrid set; `--profile all` / `--all-tools` are unchanged. Guideline (in the tool description and
  `docs/CLIENTS-AND-MCP.md`): use `etch_code` for three or more etch calls, filtering or aggregating large replies and
  loops; use a normal tool for a single lookup or change. The CLI twin `etch run` is unchanged.
- Code mode start-up: the MCP server keeps one pre-started, never-used sandbox runner after its first `etch_code`
  call; a run takes it and the next one starts at once. Runners stay one-use (killed after their run, never put
  back). The envelope reports `runner: warm|cold`. `etch run` (one shot) starts its own runner as before.
- Code mode runners start from a Pyodide memory snapshot (taken once per Deno + Pyodide + runner build, right after
  load and before any user code, by a runner that only reads the dist and writes that one file; cached under
  `~/.cache/etch/code-sandbox/`). Each run still gets a new runner from the unchanged snapshot, so nothing a script
  sets survives into the next run. If the snapshot cannot be made the runner starts plainly;
  `ETCH_CODE_SNAPSHOT=0` turns it off.
- Code mode: `etch_api.gather(f.defer(**params), ...)` runs independent reads concurrently (up to 4 at a time) and
  returns the results in order; every call is checked (cap, catalogue, read-only) like a single call and counts
  against `max_calls`; `return_exceptions=True` keeps failed calls in place. Altium itself still runs jobs one at a
  time; what overlaps is HTTP, the plugin's result serialization and client-side shaping.

### Known issues

- `project.documents.compare` can report "Changed Simulation Model" differences
  (`ComponentSimulationModel`) between schematics that are identical, so a compare of two copies of the same
  project is not reported as identical. Check other difference kinds before trusting the result.
  `pcb.eco.describe` lists the same simulation-model differences on an unmodified copy.
- `schematic.block.sheet_from_symbol.apply` refuses an unsaved project or parent sheet; this refusal is covered by
  tests but not yet proven live in Altium.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.
- `etch_cancel` stops a job only while its host job is still queued; a running job is refused with
  `JOB_NOT_CANCELLABLE`.
- `multiboard.assembly.export` writes a 3D PDF only through Altium's 'Export File' save dialog, so `format: pdf3d`
  is refused with `MBA_EXPORT_FORMAT_DIALOG_BOUND`. Use STEP or Parasolid.
- `multiboard.erc.check` on Altium's Mini PC multi-board example returns status `errors`: the example's child
  projects use net names that do not match across boards (for example the DDR4 data nets). These are findings in the
  example, not a fault of the action.
- `multiboard.erc.check` can leave Altium's modified flag set on the system document (`modified_flag_restored: false`
  in the reply). The file on disk is unchanged; close the document without saving.
- Copper apply (`etch apply-copper`, `design.pcb.copper.apply`) is not yet proven live: on Altium's Mini PC WiFi
  example, widening one track of a three-track net failed the re-pull check (`COPPER_APPLY_VERIFY_FAILED`) and the
  board was restored byte-exact. Use `design.pcb.apply` for PCB state changes until copper apply is proven.

## 1.8.9 - 2026-12-09

### Added

- Copper desired state (preview): per-net copper resources at
  `pcb.copper.net["<net>"]` with normalized tracks, arcs and vias and a summary
  (length per layer, counts, hash). Editor-only changes (a split track or arc,
  reordering, reversed endpoints, new object ids) keep the hash. Scoped pull:
  `design.pcb.pull` `select`, `etch pull --scope pcb.copper --select ...` and
  `etch_pull` `scope`/`select` return only the chosen nets (summary by
  default, `members` for the full list); net names match case-insensitively
  as in Altium (`SELECT_AMBIGUOUS` when two nets differ only by case).
  `etch plan-copper`, MCP `etch_plan_copper` and `altium-ir plan-copper`
  build the same three-way plan (last applied / desired / actual); out-of-band edits show as
  drift with adopt or revert and block the plan until resolved. Plan output
  only; no copper is written yet.
- Copper plan normalizes every input on load with the pull normalizer, so a
  hand-written or LLM-edited desired state (split pieces, reversed ends, any
  order) plans as noop against the pulled copper; unknown member kinds and
  summary-only resources fail with `COPPER_RESOURCE_INVALID`.
- Scoped copper pull reply is compact by default: the board-wide
  `dirty_addresses` list becomes `dirty_address_count`; `etch pull --full` /
  `etch_pull` `full=true` returns the list (and members).
- `schematic.sheets.inspect/apply` `template_mode: "redraw"`: set, replace or remove a sheet's local `.SchDot` template so
  the drawn title block and sheet size follow (Altium's `Sch:ChangeCurrentTemplate`, silent, this document; removal through
  the object API). Inspect reports `template_objects`; default `reference` keeps the old file-reference-only behaviour.
- Process policy: `Sch:RemoveTemplate` and `Sch:UpdateCurrentTemplate` (modal even when Silent) are refused before
  invocation (`DIALOG_BOUND_PROCESS_EXCLUDED`). `schematic.sheets.apply` takes a test-only `fault_after` (`template`|`save`).
- `pcb.xsignals.plan` / `pcb.xsignals.apply`: list native xSignals and xSignal classes; create xSignals from
  explicit pins or between two components, rename, replace or delete them and set xSignal class members, hash-bound
  with save, reopen and re-plan. Classic and Constraint Manager boards, never converted.
- `pcb.room.plan` (read-only): computes room edits from the board. `op: "wrap"` fits an existing room to its class
  members or plans a new room (and, from `designators`, a new component class), as a rectangle or a convex hull with a
  margin; `op: "slice"` splits a room along a line into a new room and class. The edits go into a `design.pcb.pull`
  bundle (`etch_for_altium.room_edits.apply_room_plan`) and are written by `design.pcb.apply`, so they get its backup,
  receipt, rollback and second-plan check. Stale class members are skipped and listed in `members_not_on_board`.
- `pcb.routing.fanout.plan` (read-only): pads per net of 1..16 components with and without copper, pads joined by a same-net
  pour (`poured`, `pads_poured`, not pending), the Fanout Control rules in force and the options an apply would set; `noop`
  when no selected pad lacks copper.
- `pcb.routing.fanout.apply` is declared (options, scoped rule override with restore, the Fanout Options dialog, net filter,
  readback, DRC delta) but refuses up front with `FANOUT_APPLY_NO_COPPER`: in live Altium 26.10 runs the fanout command
  created no copper. Place fanout copper with `pcb.routing.topology.apply`.
- Router failures (`ROUTER_CREATED_NO_COPPER`, `ROUTER_CHANGED_OTHER_COPPER`) carry the dialog events and the net filter.
- `design.snippet.*`: local snippets (a snippet is a SchDoc or PcbDoc file in a
  local snippet folder; Workspace snippets are not used).
  `design.snippet.inspect` lists a folder (`snippet_dir`) (kind, size, SHA-256, no document
  opened). `design.snippet.create.plan` / `.apply` write a schematic snippet
  from named components through Altium's own snippet writer
  (`IServerDocumentHelper.CreateSnippetFile`, selection mode), hash-bound on
  the source, selection restored, source verified unchanged, native readback.
  PcbDoc sources: Altium's writer refuses them (`CanCreateSnippet` false), so
  the plan carries a warning and the apply fails closed with
  `SNIPPET_CREATE_UNSUPPORTED` and leaves no file.
  `design.snippet.place.plan` / `.apply` (experimental, not yet proven on a
  live host) copy the snippet's objects natively into a SchDoc/PcbDoc at
  `at_mm` (hash-bound, backup, save/reopen readback, byte-exact rollback;
  `designators=keep|reset`, reset schematic-only; PCB nets rebound by name).
  A snippet etch opens for a plan, readback or apply is closed again even when
  the step fails, and a snippet the caller had open stays open.
  CLI: `etch call design.snippet.<verb> --params '{...}'`.
- `system.script.plan` / `system.script.apply` (experimental): run one
  DelphiScript, VBScript or JScript entry procedure inside Altium. A script
  runs only when its SHA-256 is on the host's `script-allowlist.json` (no list:
  every script is refused). Apply needs a sealed approval on every target. Its
  receipt holds the script hash, the entry and a diff of the open documents.
  Hidden from a default MCP search; refused in read-only access; the user's
  step in restricted access.

### Fixed

- design.pcb.pull (Python twin): rule addresses and polygons with an empty semantic key now mint like the plugin (rule kind as JSON text, empty when absent; an empty semantic key is used as is). Only rows that already minted differently in the two twins move.
- design.pcb.pull: float values in row seeds are written as the plugin writes a double (1E-05, 90, -0); the CLI re-writes parsed snapshot numbers the same way. Both content stores reject floats in stored rows, so no stored address moves.
- Design content store (Python twin): object bytes now equal the plugin's for escaped text (controls, DEL and C1, non-BMP as uppercase surrogate pairs, unassigned and private-use code points, U+2028/2029, U+FEFF, non-ASCII spaces); keys sort in UTF-16 order like the plugin. Bundles holding such text get the plugin's object hashes.
- `design.pcb.pull` no longer fails with a duplicate address when two native classes share a name: the first keeps
  the plain address, later ones add the member kind and then a counter.
- `design.pcb.apply` creating a room: the new room gets priority 1 and existing rooms move down one place (Altium's
  own numbering); priorities are checked after all room writes instead of after each one.
- `etch pcb route apply` saved a write whose DRC got worse (5 -> 182 rows on a 4-layer board) and only reported the delta;
  it also repoured every polygon on the board, so stale inner-plane pours the plan never touched were refreshed and saved.
  The repour and a DRC gate now run inside the one `pcb.routing.topology.apply` write (new optional params `repour`
  none/touched/all, `drc`, `drc_allowed_new`; direct callers keep the old behaviour by default): only the pours the
  written copper overlaps are repoured (receipt `repour` lists repoured/skipped pours, or says nothing was touched),
  `--repour-all` keeps the whole-board repour as an opt-in, and new DRC rows the plan did not declare restore the
  original file byte-exactly and fail with `ROUTING_DRC_REGRESSION` (inside `PCB_ROUTING_TOPOLOGY_ROLLED_BACK`).
- `pcb.routing.context` (and so `etch pcb route plan`) failed with `PCB_LAYER_NOT_FOUND "Top Layer"` on boards whose copper
  layers are renamed: the routing-via rule probe used the default "Top Layer"/"Bottom Layer" span and the stack lookup matched
  names only. One shared stack-layer lookup now serves via and test-point spans, via-span matching, drill pairs, plane-layer
  edits, the routing-context probes and the via-fence through-via test: the board's own layer name first, then the V6 names
  (Top Layer, Bottom Layer, Mid-Layer n, Internal Plane n) by layer id. `PCB_LAYER_NOT_FOUND` now lists the board's copper layer names.
- `pcb.drill_pairs.apply` on boards with renamed outer layers: the kept top-to-bottom platform pair is found by layer id,
  and a pair spec naming "Top Layer"/"Bottom Layer" matches the board's own layer names on readback. Stack layer kinds
  (signal/plane/other) now come from the layer id instead of an interface type test that always answers yes.
- `design.pcb.pull`: a board with two identical keepouts (same shape and layer, no native UniqueID, e.g. inside one
  footprint) no longer fails with "An item with the same key has already been added". Each later occurrence gets a
  deterministic, stable address (same in any input order and on every re-pull of an unchanged board), is reported as
  `KEEPOUT_DUPLICATE_DISAMBIGUATED` in `reviewed_observe_only`, and is never dropped. A copied etch-written keepout
  keeps one managed address; the copy is observed. The keepout writer uses the same joint address rule as the pull.
- `design.pcb.pull`: identical dimensions, guides and polygons (same row hash, no native UniqueID to tell them
  apart) get the same shared address rule as keepouts (one helper, C# `PcbMirrorCodec.DistinctAddresses` + Python twin,
  same canonical order in both): later occurrences are reported as `DIMENSION_`/`GUIDE_`/`POLYGON_DUPLICATE_DISAMBIGUATED`.
  The dimension writer uses the joint rule too.
- `design.pcb.pull`: the Python twin now builds row-hash address seeds (keepout `k-`, dimension `d-`, polygon fallback,
  duplicate occurrence mints, canonical row order) exactly like the plugin: compact JSON in source key order, strings
  escaped as the System.Text.Json default encoder does (non-ASCII, `"&'+<>` and backtick as uppercase `\uXXXX`). Rows
  with umlauts, CJK or HTML-sensitive text (e.g. net `+3V3`) now get the same address in both engines. Plugin
  addresses are unchanged; plain printable-ASCII rows keep their address in both.

### Changed

- `design.pcb`: the resource and class kind for native From-Tos is now called `from-to`. The old name `xsignal`
  is still accepted in desired IR for one release and will then be removed. Resource addresses do not change.
- `design.annotation_swap.inspect` (and plan/apply, which read the same state) reads board-wide pad ownership in one
  board walk instead of one walk per component (24 min on a 1046-component board before); rows and order are
  unchanged, and boards with empty or duplicate pad/component unique ids keep the per-component scan.
- `design.annotation_swap.inspect` no longer caches board pad ownership across calls (the cache was keyed on the saved
  PcbDoc hash and missed unsaved edits); every inspect reads the open board, and plans drop `pad_state_cache_key`.

### Known issues

- `project.documents.compare` can report "Changed Simulation Model" differences
  (`ComponentSimulationModel`) between schematics that are identical, so a compare of two copies of the same
  project is not reported as identical. Check other difference kinds before trusting the result.
  `pcb.eco.describe` lists the same simulation-model differences on an unmodified copy.
- `schematic.block.sheet_from_symbol.apply` refuses an unsaved project or parent sheet; this refusal is covered by
  tests but not yet proven live in Altium.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.
- `etch_cancel` stops a job only while its host job is still queued; a running job is refused with
  `JOB_NOT_CANCELLABLE`.
- `multiboard.assembly.export` writes a 3D PDF only through Altium's 'Export File' save dialog, so `format: pdf3d`
  is refused with `MBA_EXPORT_FORMAT_DIALOG_BOUND`. Use STEP or Parasolid.
- `multiboard.erc.check` on Altium's Mini PC multi-board example returns status `errors`: the example's child
  projects use net names that do not match across boards (for example the DDR4 data nets). These are findings in the
  example, not a fault of the action.
- `multiboard.erc.check` can leave Altium's modified flag set on the system document (`modified_flag_restored: false`
  in the reply). The file on disk is unchanged; close the document without saving.

## 1.8.8 - 2026-12-09

### Added

- Library pull and converge round-trip custom pad shapes: pull writes a `custom_shapes` list (layer, shape kind, main contour and holes in the pad's own frame) on pads that have one, and converge writes free-polygon custom shapes and checks every point after save. Parametric custom kinds are read but refused on write (`PAD_CUSTOM_SHAPE_KIND_UNSUPPORTED`). Ordinary pads have no `custom_shapes` key, so their hashes are unchanged.
- `design.draftsman.drawing.plan/apply`: a page may name `sheet_template` (a
  Draftsman `*.DwsDot` sheet template on the Altium host); apply sets the
  sheet's properties and title block from it through Altium's Draftsman
  template and sheet services (op `set_sheet_template`), and the readback
  reports `sheet_template`, `sheet_size_mm` and `template_items` per page.
  Added sheets now come from Altium's own Add Sheet, which sizes them (A4
  landscape on 26.12). Proven on Altium 26.12: an ISO A3 template reads back
  420 x 297 mm with its title block.
- `design.draftsman.drawing.plan`: generated tables (`bom`, `drill-table`,
  `layer-stack-legend`) may go on any sheet; the planner no longer refuses them
  after the first sheet (`DRAFTSMAN_TABLE_FIRST_SHEET_ONLY` is gone). Proven on
  Altium 26.12 with all three on sheet 2, exported to PDF.
- `pcb.mechanical_layers.inspect` and `pcb.mechanical_layers.apply`: mechanical layers (enable, name, kind) and
  component layer pairs (add, remove, pair kind) as desired state through the object API. `dry_run` plans, an
  applied state re-plans empty; hash guard, save/reopen readback and rollback. Layers are addressed by their native
  identity (`Mechanical N`, from the V7 layer id) or their current name; a disabled layer is reached through the layer
  stack. A Mechanical N above 16 the board has never had is refused (`MECHANICAL_LAYER_NOT_CREATABLE`). A Top/Bottom layer kind on a layer
  that would stay unpaired is refused at plan time (`MECHANICAL_LAYER_KIND_NEEDS_PAIR`); a converged plan reports
  `unchanged` with `change_count` 0. A `remove_pairs` entry that would leave a layer with a Top/Bottom kind
  unpaired is refused the same way (`cause: remove_pair`). A kind change to a kind another mechanical layer already holds is refused
  (`MECHANICAL_LAYER_KIND_DUPLICATE`): AD26 keeps each kind on one layer only. Layer sets stay in
  `design.pcb` (layer-set resources).
- `pcb.constraints.rule.plan` / `pcb.constraints.rule.apply`: set millimetre values of one named clearance, width,
  routing via style or differential pairs routing rule on a Constraint Manager board, with the same backup, fresh-reopen
  readback, restore and refusals as `pcb.constraints.clearance.apply`. Width and differential pair values are written on
  every signal layer; min <= preferred <= max is checked. Read-back values are on Altium's coordinate grid (0.3 mm reads
  back as 299999 nm).
- Typed JSON Schemas per action: `generated/action-schemas.json` has a param schema for every managed action (from
  the handler-source params) and result schemas for `etch_ask`, `etch_summary`, `pcb.query` and `sch.query`;
  `etch describe <name> --schema` and MCP `etch_describe sections=["schema"]` return them (same JSON). One example
  per action plus recorded replies are checked by a contract test; `scripts/generate_action_schemas.py --check` runs in CI.
  Client verbs have param schemas generated from their CLI options (closed, checked against what `etch_exec` accepts);
  `outjob.inspect` has a result schema; `counts.results_need_capture` lists the read-set names still without one.
- `pcb.connectivity.plan`/`apply`: netlist editing - `merge-nets`, `remove-net`, `remove-empty-nets` and `assign-copper-nets`
  (netlist from connected copper; copper that touches two nets is listed as a conflict and left without a net).
- `pcb.convert.plan`/`apply`: pad-to-via (free through-hole pads), via-to-pad and outline (tracks or a circle around a
  primitive on a chosen layer), with safe-save, readback after close/reopen and rollback.
- `pcb.convert` operations name their source by exactly one of `unique_id`, `guid` or `fingerprint` (pcb.query locator
  fields). Vias and other free primitives have no unique id, and their guid changes on every open, so use
  `locator.fingerprint_sha256` for them.
- `pcb.primitives.inspect` lists board dimensions on request (`kinds: ["dimension"]`): one compact row per dimension
  with kind, layer, reference points, the measured value in the dimension's unit (angles in degrees; leader and
  center dimensions measure nothing), the displayed text, unit, unit style, lock and whether etch owns it;
  `full=true` returns the `design.pcb` dimension snapshot. The default kind list is unchanged. Dimensions are still
  written through `design.pcb` plan/apply.
- `pcb.board_regions.plan/apply` take `layer_stacks`, the full desired set of layer sub-stacks
  `[{name, flex?, layers?}]`: apply creates sub-stacks, sets their flex flag and enabled layers and
  removes unlisted ones through the master layer stack (a rename is a remove plus a create), then saves, reopens and re-plans to empty.
  The main sub-stack and sub-stacks still used by a board region are never removed; a region
  assignment to a new sub-stack is a second apply. Inspect lists each sub-stack's layers. Checked live
  on a WiFi example copy: a second (flex) sub-stack, a split line, and the new region assigned to it.
- Typed action stubs (preview): `generated/etch_api/<family>.pyi` has one
  keyword-only Python function per canonical action (param types, defaults and
  choices from the handler-derived hints; results `dict[str, Any]`; docstring =
  the catalogue summary, at most 120 characters; legacy aliases left out).
  `etch_describe sections=["stub"]` and `etch describe <name> --stub` return one
  stub, `etch api stubs --out <dir>` writes the package.
  `scripts/generate_api_surface.py --check` and a test fail when the committed
  stubs drift from the catalogue.
- `multiboard.erc.check`: runs Altium's own ERC of a multi-board project's system document (Run ERC as a process call with
  parameters, no dialog) and returns the Messages rows it added (severity, text, document, source) plus the project's
  compile violations, with a `clean` / `warnings` / `errors` status. Read-only: the system document and project bytes
  are checked before and after; the child projects Run ERC opens are declared up front and closed again.
- OutJob outputs: new validation member `bom-checks` (Altium's BOM Checks, `BOM_Violations`), which writes
  `BOM Checks-<project>.html`. A run of it returns the BOM violations as `validation_findings`. BOM Checks logs each
  violation with the severity set in the project's BOM check options, so its `[Fatal Error]` rows count as findings
  when they are BOM violation rows (source `BOM`, callback `ActiveBOM:CrossProbeWithDesignators`, document = the
  run project's own `.BomDoc`); every other `[Fatal Error]` row still fails the run.
- New diagnostic action `pcb.movie3d.probe`: runs `PCB:AddNewKeyFrame` on a PcbDoc by process call (no input
  events), reports the modified flags and file hashes and saves only on request.
- `pcb.board_regions.inspect/plan/apply`: rigid-flex board regions (name, layer sub-stack, flex,
  priority, 3D lock, bending lines), outline split lines and the layer sub-stacks. Plan/apply take
  `split_lines` (the full desired set, board-origin `from_mm`/`to_mm`) and/or `regions`
  `[{at_mm, layer_stack}]`. Apply creates split lines inside an outline modify block without
  `RebuildSplitBoardRegions` (its full rebuild drops API-created lines); Altium rebuilds the regions on
  reopen (live AD26: 1 line, 2 regions, re-plan empty). Deleting split lines works as a delete-all
  (`split_lines: []`): the apply rebuilds the board regions (live AD26: 0 lines, 1 region). Limits,
  refused at plan time: a delete that keeps or creates other lines (Altium's region rebuild drops
  them; delete all, then re-create in a second apply) and split-line changes together with `regions` in one request
  (split first, assign in a second apply). Region sub-stack assignment is live-proven since
  `layer_stacks` (see above). A readback mismatch now reports the in-memory and reopened state. Bending
  lines and rigid-flex mode stay in `pcb.construction.apply`.
- `pcb.layout.replicate.plan`: multi-channel layout replication (copy room formats). From a source room it plans each
  matched channel part's pose, the room shape and optionally the channel copper for the target rooms, applied with
  `pcb.room.apply`. Copper already on a target's mapped nets blocks the plan (`target-room-has-copper`).
- `schematic.block.sync.plan/apply`: synchronize the entries of a sheet symbol with the ports of its existing
  child sheet. Renames an entry or a port from an explicit `{entry, port, keep}` pair, fixes I/O types from the
  side you choose (`io_from`, or the side `direction` names), adds a port for each entry without one and an
  entry for each port without one (`direction` both / to_sheet / to_symbol). Nothing is deleted. Apply is bound
  to both file hashes, backs up and restores both sheets, re-plans as `unchanged` after close/reopen, and a
  repeat apply returns `unchanged`.
- Plan handles: every IR plan (`design.pcb`, `design.outjob`,
  `design.draftsman`, `design.workspace`, `design.variant`, `library.state`,
  `design.state`) returns a `plan_id` and a compact `plan_summary`; plan,
  review, approval and rejection files default into a server-side handle
  folder. Apply, `plan.review`, `plan.approve` and `plan.reject` take
  `plan_id` alone; the old `plan_path` + hash params keep working. Board,
  OutJob, Draftsman, workspace and variant plans bind to a scope hash over the
  objects they read or write: an edit outside that scope rebases the plan
  (new plan hash, so a sealed approval needs a fresh review), an edit inside
  refuses `PLAN_SCOPE_STALE` with the fresh hash and the re-plan call;
  `strict: true` keeps the whole-document hash. CLI: `etch release plan
  --strict`, `etch apply` / `etch release apply --plan-id`, `etch release
  review-plan --plan-id`; MCP `etch_plan`, `etch_apply`,
  `etch_review_plan` take the same params.

### Fixed

- Library converge: a footprint with a primitive at rotation 360 no longer ends in `LIBRARY_STATE_DRIFT_REMAINS`. Altium reads a stored 360 back as 0 after any save; plan, drift and untouched-resource checks now compare rotations modulo 360 (also -90 = 270). Pulled bundles and their content hashes are unchanged.
- Library converge: a footprint with an etch-written custom pad shape no longer makes a later converge of another footprint fail with `LIBRARY_COLLATERAL_CHANGE`. Altium resets the x/y size of a custom-shape pad layer on a later library save; plan, drift and untouched-resource checks now leave those size fields out for custom-shape layers and still compare the outline, position, layer and shape.
- Library bundles with a custom-shape pad (`shape: customshape`, as pull writes it) no longer fail `PAD_SHAPE_INVALID`
  when the Python side expands or hashes them (`etch status`, plan, restamp); the content hash equals the plugin's
  and the hashes of bundles without custom pads are unchanged. `custom` and `ecustomshape` are accepted as spellings.
- `scripts/generate_api_surface.py` fails (exit 1) and names file, line and text of every catalogue row it cannot
  parse; such a row used to be left out of `generated/actions.json`, `openapi.json` and `action-params.json` silently.
- Back-annotating PCB designators to the schematic (`pcb.eco_from_schematic` with an update-source plan) no longer
  rolls back when the renamed designators leave designator-derived differences (auto net names, component class
  members, re-keyed unselected differences) that only a forward ECO can take; they are reported as
  `follow_up_target_differences`. `PCB_ECO_APPLY_ROLLED_BACK` now includes the inner error's details
  (`apply_details`).
- Routing helper copper checks (path clearance, `pcb.via_fence` sites) read the net of poured polygon copper from its polygon:
  pour tracks, arcs and regions carry no net of their own, so same-net pour copper was treated as an obstacle and never
  as a connection.
- Library desired state (`library.refresh`, `library.plan`/`library.apply`) and
  the SchLib writer now carry a pin's IEEE symbols (`symbol_inner`,
  `symbol_inner_edge`, `symbol_outer`, `symbol_outer_edge`: dot, clock,
  active-low and the other Altium pin symbols). Before, the read left them
  out, so applying a library recreated such pins without them. The fields
  are left out when a pin has none, so existing bundles hash as before.
- The document lease now checks only parameters the catalogue declares as file paths (top-level or nested), so a
  hierarchy string such as a part's `source_hierarchical_path` is no longer refused as a path. Replication plans carry
  each target part's own `source_hierarchical_path` again. Out-of-root declared paths are still refused.
- `design.pcb.apply`: a desired state with no active layer set is accepted (more than one still refuses
  `PCB_LAYER_SET_ACTIVE_INVALID`). Before, every layer-set write had to make one set current, which reads back
  inactive after save/reopen on boards where no set is the unique visible-layer match, so the write always rolled
  back with `DESIGN_CONVERGENCE_FAILED`.

### Changed

- `pcb.via_fence.plan` / `pcb.via_fence.apply` are no longer experimental: a DRC-clean apply is proven on a poured
  board. Poured polygon copper counts as same-net contact, and with `drc: true` the DRC baseline runs before planning
  and the after-DRC before the readback re-plan.
- `schematic.plan` / `schematic.apply` documentation: a No ERC with a suppressed error subset (`suppress_all=false`,
  `error_kinds`) suppresses selectively in ERC, also after close and reload from disk, and `etch check` counts it under
  `suppressed`. The 1.8.5/1.8.6 note that subsets do not suppress selectively is withdrawn: a No ERC on a net label's
  hotspot attaches the label, so the floating net label warning is not raised at all (see docs/MANAGED-API.md).
- `multiboard.system.plan` warns when a planned connection uses an entry that another connection already uses
  (Altium accepts it; the plan stays valid).
- Counterhole apply compares DRC against a repoured baseline: it repours the open board before the edit
  (in memory; the file stays the backup), runs DRC on that, and refuses with `COUNTERHOLE_DRC_REGRESSION`
  only on violations above it. So boards whose pours do not clear pads (a repour alone adds shorts) can
  take counterholes. The receipt `drc` block reports `violations_before`, `violations_repoured_baseline`,
  `violations_after`, `compared_against`, `repour_only_by_violation` and `new_by_violation`. Tuning,
  teardrops and hole actions share one DRC-delta helper.
- `pcb.routing.tuning.apply` and `pcb.teardrops.apply` (repour `auto`) also compare DRC against a repoured
  baseline: the touched layers come from the plan (tuning: the planned items' layers; teardrops: each item's
  layer plus the layers of the owned regions it may replace or delete), the pours on them are repoured
  before the write for the baseline and again after it. The `drc` block adds `violations_repoured_baseline`
  and `compared_against`.
  Checked live on the NodeMCU fixture: teardrops and length tuning keep the DRC count, a repeat
  teardrop apply is a no-op that keeps the file, the tuning re-plan has no changes.
- The dialog policy registry admits Altium's "given key 'Advanced'" error box (exact fingerprint, close only, checked
  afterwards) during `pcb.constraints.rule.apply` too.
- `merge-nets` plans list the moved members (unique id, otherwise a geometry key), and the apply receipt returns them as
  `former_members`. A re-plan that passes them back is an empty plan once every member is on the target net.
  Without them, or when a member is on another net or gone, the re-plan still fails with `NET_NOT_FOUND`.
- A `pcb.convert` re-plan after apply returns an empty plan (`already_applied`) when the replacement object can still be
  found. Objects that do not keep their unique id after save are read back by geometry (`created_read_back_by_geometry`).
- via-to-pad records the via's solder mask and tenting (`via_mask` in the plan effect and the receipt); pad-to-via takes
  it back as `via_mask` and restores it, so a via round trip no longer opens a tented via.
- `pcb.connectivity.apply` and `pcb.convert.apply` write nothing when no operation changes the board (for example
  `assign-copper-nets` where every island is a conflict): `status: "unchanged"`, same file hash, no backup.
- `assign-copper-nets` gives nets to tracks, vias and pads only. Arcs and fills still carry the flood, but the plan
  lists their assignments under `unsupported_free_shape`, and the apply refuses such a job with
  `ASSIGN_COPPER_FREE_SHAPE_UNSUPPORTED` before it writes anything.
- Naming canon: every native action has one canonical name (ends with `inspect`, `pull`, `plan`, `apply`, `check`,
  `run`, `export`, `import` or `query`; one word per domain) and path params have canonical names (`path`, `project`,
  `out_dir`, `if_hash`). The client maps a canonical name to the plugin's action id before policy and the call, on
  MCP (`etch_exec`, `etch_exec_read`, `etch_call`) and `etch call` alike; search and describe show canonical names.
  The old names are hidden legacy aliases until the next minor release (`ACTION_DEPRECATED`, `PARAM_DEPRECATED`);
  a param given under both names is refused. `scripts/generate_api_surface.py` writes the table
  (`generated/action-aliases.json`), and `--check` also fails on a new off-canon name.

### Known issues

- `project.documents.compare` can report "Changed Simulation Model" differences
  (`ComponentSimulationModel`) between schematics that are identical, so a compare of two copies of the same
  project is not reported as identical. Check other difference kinds before trusting the result.
  `pcb.eco.describe` lists the same simulation-model differences on an unmodified copy.
- `schematic.block.sheet_from_symbol.apply` refuses an unsaved project or parent sheet; this refusal is covered by
  tests but not yet proven live in Altium.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.
- `etch_cancel` stops a job only while its host job is still queued; a running job is refused with
  `JOB_NOT_CANCELLABLE`.
- `multiboard.assembly.export` writes a 3D PDF only through Altium's 'Export File' save dialog, so `format: pdf3d`
  is refused with `MBA_EXPORT_FORMAT_DIALOG_BOUND`. Use STEP or Parasolid.
- `multiboard.erc.check` on Altium's Mini PC multi-board example returns status `errors`: the example's child
  projects use net names that do not match across boards (for example the DDR4 data nets). These are findings in the
  example, not a fault of the action.
- `multiboard.erc.check` can leave Altium's modified flag set on the system document (`modified_flag_restored: false`
  in the reply). The file on disk is unchanged; close the document without saving.

## 1.8.7 - 2026-12-09

### Added

- `project.documents.compare`: read-only comparison of two documents of one
  kind (SchDoc vs SchDoc, PcbDoc vs PcbDoc) through Altium's own document
  comparator (`IWSM_ProjectHelper.DoCompare` in compare-only mode, the engine
  behind Show Physical Differences) without opening the document chooser.
  Both projects are compiled, no ECO is created, and every document and
  project file is hashed before and after. Compact by default: counts by
  difference kind and one row per difference (id, kind, first-side name,
  second-side name, descriptor), capped by `max_rows` (default 200);
  `detail=true` returns the full typed difference records. Project vs PCB
  stays `design.sync.check`; etch snapshot diffs stay `project.semantic_diff`.
- `design.draftsman.drawing.plan/apply`: new item kinds `component-view` (`designator`) and the annotations
  `center-mark`, `datum-feature` (`label`) and `surface-finish` (`label` = first requirement), all through public
  Draftsman constructors. Annotations are placed by page-point anchors and read back by their anchor, so an applied
  spec plans nothing; `size_mm` is refused for them. Live on Altium 26.12.2.9: plan, apply and an empty second plan
  for a drawing with component-view, assembly-view, center-mark, datum-feature, surface-finish and note; its PDF shows
  the assembly view with the board and the three annotations. Known gap: a component-view applies and converges but
  is empty in the PDF.
- The planner refuses `realistic-view` and `projection-view` with `DRAFTSMAN_VIEW_KIND_UNSUPPORTED` (Altium reports an
  error for a placed realistic view after the save; a projection view's projection is not computed, so the drawing
  does not save) and `linear-dimension` with `DRAFTSMAN_ITEM_KIND_UNSUPPORTED` (between free sheet points Altium
  cannot render or export it; it needs view snap points, which this route does not offer). Existing items of these
  kinds are still read back.
- `etch search` (words, `--kind`, `--limit`, `--read-only`/`--writes`) returns the MCP `etch_search` rows.
- `etch describe` takes any verb, action, raw host tool or direct tool name and `--verbose`.
- `etch status --input/--output/--cached-only` gives the offline drift report, like MCP `etch_status input_path`.
- `release plan/review` and `import`/`adopt` accept `--desired-bundle-path`; `release review` accepts `--output-directory`.
- MCP `etch_apply` takes `release`, `no_restamp`, `full` and `options` (as `etch apply`).
- `lint`, `ibis-check`, `cam compare`, `reuse capture/plan` and `evidence plan/build/lock/budget` can be run through
  `etch_exec` / `etch_exec_read` (catalogue verbs with declared path roles).
- The CLI/MCP parity test checks both directions and compares `search`/`describe --json` with the MCP reply byte for byte.
- `reuse apply` can be run through `etch_exec` (a design write: read-only mode refuses it, restricted mode makes it
  the user's step with the command to run). `evidence replay` stays CLI-only.
- Error replies (MCP, `etch call`, verb `--json`, the CLI error envelope) carry `retryable` and `next` (the
  follow-up call as MCP and CLI) from one registry covering every emitted code; a `*_STALE` refusal also returns
  `fresh_hash`. Exit codes are unchanged. Reference: docs/ERROR-CODES.md.
- Successful `pull`, `release plan` and `release review` replies name the usual next call (`next`).
- Search rows carry `sig`, the name with its required params; a pull/plan/apply set is one row with `members`.
- `etch_describe names=[...]` and `sections=[...]` (CLI: `etch describe a b --sections KEY ...`); a set's prefix
  describes its members.
- `etch_search include_hidden` (CLI `--include-hidden`): rows not callable here (not promoted, or needing the
  private overlay) are hidden by default and counted in `hidden`.
- `outjob.outputs.plan`/`apply` family `mcad`: Parasolid, VRML, IDF and board DXF/DWG outputs in a `Folder Structure`
  container; `pcb.export` runs Parasolid, VRML and IDF through such an OutJob.
- `multiboard.assembly.export`: a multi-board assembly as STEP or Parasolid without a dialog.
- `pcb.via_types.inspect/plan/apply`: read via types (drill pairs) with their via counts, create types
  (regular, microvia, backdrill), create one type per used via span without one (`from_used`), and assign
  vias by net or `at_mm` to a span. Apply is hash-bound, saves, reopens and re-plans to empty.
- `pcb.holes.inspect`: per-hole back drilling (stop layers, unused stubs, oversize), pad and via
  counterholes, and the back-drilling rules; native probes that AD26 does not support are listed in
  `holes.probe_errors` instead of failing the call.
- `pcb.counterholes.plan/apply`: counterbore or countersink on plated or non-plated pad holes (top or
  bottom; diameter and depth or angle). Pads without counterholes get a new list from AD26's counterhole
  factory. Sizes match within 1 um on re-plan because AD26 stores them with a small conversion loss.
  Apply repours the board's polygons when it has any and runs DRC before and after; a new violation rolls
  the board back byte-exact and fails with `PCB_COUNTERHOLES_ROLLED_BACK` carrying `COUNTERHOLE_DRC_REGRESSION`
  as the native code (counts per violation kind in `native_details.drc`). The receipt lists `repoured`, `drc`
  and `native.counterhole_list_from` (the pad's existing list or the factory host that created one).
- `pcb.rules.apply` rule kind `back-drilling` (stub length, oversize tolerances optional, default 0).
- `pcb.unroute.plan` / `pcb.unroute.apply`: un-route by scope (all, nets, the connection between two pads, a component,
  a room). Deletes only free track, arc and via copper through the object API; component, net-less and native union
  copper is skipped and counted. Hash-bound, with save/close/reopen readback, optional DRC delta and a no-op re-plan.
- `pcb.via_fence.plan` / `pcb.via_fence.apply` (experimental): the one action for via fences (along a net's copper, one or both sides)
  and via shields (around a region outline). Generators record their parameters, so a re-plan regenerates the same
  vias; every site is checked before apply (copper clearance, hole-to-hole, solder-mask sliver, sites of the other
  generators of the plan, same-net copper contact) and skipped sites are reported (`strict` fails on any).
  `pcb.via_fence.plan` with `full: true` lists the sites.
- `pcb.pads.unused.plan` / `pcb.pads.unused.apply`: remove or restore unused inner-layer pad shapes of vias and
  through-hole pads through the pad stack, scoped by object kind and nets.
- `pcb.geometry.distance`: `method` (`auto`, `native`, `geometry`); the geometry method measures any copper primitive
  pair (arcs, vias, any pad shape, fills, regions) and point targets (`{point_nm: [x, y]}`); `auto` falls back to it
  when the native route rejects the pair. Output is compact by default with `elapsed_ms`; `full: true` restores the
  object records and authority labels.

### Fixed

- `bom.diff`: `before_sha256` and `after_sha256` are now the SHA-256 of the file bytes, so they match `bom.export`'s
  `sha256` for the same file. The canonical-content hashes moved to `before_content_sha256` and `after_content_sha256`
  (diff schema version 2.1.0).
- `multiboard.assembly.export` leases the MbaDoc before it opens it: the export wrote its file but the job failed with
  `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` because `.MbaDoc` paths were not counted as the call's own documents.
- `multiboard.assembly.export` refuses `format: pdf3d` with `MBA_EXPORT_FORMAT_DIALOG_BOUND` before any process call:
  Altium writes a 3D PDF of an assembly only through its 'Export File' save dialog, which the call used to open and
  leave waiting. Use STEP or Parasolid.
- `project.options.plan` failed with "The node must be of type 'JsonValue'" whenever a family with a table or
  nested object changed (for example the ERC severity table): changed families are now hashed as a neutral node,
  key-order independent.
- `bom.plan` no longer lists `expected_plan_hash` among its parameters; `bom.apply` has its own parameter list.
- Library pull and plan: a footprint 3D body pulled into a bundle no longer shows up as a model change in the next plan. Two exports of the same embedded STEP model differed in the writer's per-process product counter (`Open CASCADE STEP translator <version> <n>`), so the STEP model identity changed whenever pull and plan exported separately. The identity now ignores that counter (identity v2; the observed-state, model-checksum and identity caches move to new versions). Bundles pulled with the old identity still validate; their first plan after the upgrade lists each such body once as a model update.
- Library converge: an apply now refuses with `LIBRARY_COLLATERAL_CHANGE` when a footprint or symbol the plan did not touch reads back differently, and restores the original library byte-exact. The native save rewrites the whole library; on a legacy-format PcbLib (no `Library/Models` storage, e.g. older Altium examples) Altium upgrades every footprint and re-tessellates the arc outlines of extruded 3D bodies, which silently changed 3 untouched footprints of the Spirit Level example. The apply readback now observes the whole staged library instead of reusing the pre-apply state for untouched resources, so this is caught and the observed cache is never stale. Applies on large libraries take one full observation longer. Workaround for a legacy library: re-save it once in Altium, pull, then converge. The check is semantic: Altium assigns extruded 3D bodies a new model id and checksum on every save, so untouched footprints are never byte-identical in the file.
- Library converge: a footprint 3D body no longer fails `MODEL_HASH_MISMATCH` when the apply's own observation re-exported its STEP asset (same model, different writer counter). The raw asset hash now follows the file that was verified by its semantic identity.

### Changed

- `design.draftsman.drawing.export` refreshes a drawing it opened from its bound board before it writes the PDF (in
  memory: the drawing is closed unsaved and its bytes must stay unchanged), so board views are no longer exported
  empty. This needs the drawing's project open (`workspace.open_project`); otherwise the export answers 409
  `DRAFTSMAN_BOARD_PROJECT_NOT_OPEN`. A drawing with a linear dimension between free sheet points is refused before
  anything is written (422 `DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION`, with the item ids); any other failure is 422
  `DRAFTSMAN_EXPORT_FAILED` with the phase and the top of the stack, and no PDF is kept.
- The direct MCP tools' param types (type, items, enum) come from the matching `etch` verb's argparse: one source,
  a test fails when a hand-written type returns. Params whose MCP shape differs on purpose (inline object, JSON
  array, switch) are listed with a reason. `etch_mcad` `only` now lists the accepted sections, as the CLI does.
- The CLI/MCP parity test matches one CLI param by its name, long flag or positional placeholder, never by an
  option's value placeholder (`--older-than DAYS` is not a param `days`); the 30 unclassified entries closed.
- `etch_search` rows and `etch_describe` take `read_only` from the declared capability effect (one source); describe
  shows that `effect` and drops the native `mutating` flag that contradicted it for 18 actions (for example `pcb.drc`,
  which writes host state). `etch actions` uses the same effect for its r/w flag and `--read-only` filter.
- `etch describe <action> --json` prints the `etch_describe` reply: `name`, `kind` and `read_only` replace `action`, and
  the error codes and source notes need `--verbose` (the text output is unchanged).
- The inline reply cap now covers every CLI verb: the JSON a verb prints (`--json`, or any output on a pipe) over
  32 KiB becomes the same spill shape as the MCP reply (`result_file`, `result_inline: false`, a `summary` with list
  counts and the first rows, the paging hint for `etch result`). the global `--inline` flag or `ETCH_REPLY_INLINE=1`
  prints it in full. A job result over 16 MiB now carries `summary.bytes` and the same hint. Migration: a script that
  pipes a large reply (`etch export --json | jq .components`) gets the spill shape; add `--inline`, read
  `result_file.local_path`, or page it with `etch result`.
- One pagination shape on the native reads that page (`altium.selection.get`, `library.inspect`, `project.compile`,
  `project.compile_diagnostics`, `schematic.inspect`, `workspace.messages`, `pcb.copper.inspect`, `pcb.query`,
  `sch.query`, `pcb.routing.context`, `pcb.routing.quality`, `pcb.routing.paths.check`): `limit` (rows per page) and
  `page` (0-based) on `etch call` and MCP, and the result carries `paging` (`limit`, `page`, `truncated`,
  `next_page`, and a `hint` when rows were left out). Reads without a native offset take `limit` only; `page` above 0
  is refused with a hint to narrow the read. The old names (`page_size`, `page_limit`, `page_offset`, `max_rows`,
  `max_violations`) still work for one release and are named in `paging.aliases`; passing both names is
  `ARGUMENT_INVALID`.
- Compact replies (the MCP default, `etch call --compact` / `--fields`) of `pcb.query`, `sch.query`,
  `altium.selection.get`, `project.compile`, `project.compile_diagnostics` and `pcb.routing.paths.check` return their
  row lists as `{columns, rows}`, and object locators only when `fields` names `locator` (`columns_omitted` says
  so). On representative replies this cuts 73 % (200 query matches, 125 154 -> 34 827 bytes), 33 % (400 compile
  diagnostics, 72 629 -> 49 189) and 50 % (200 path violations, 31 545 -> 15 845). Migration: compact readers of
  `matches[i].net` look up the column index in `matches.columns`; `verbose` (or plain `etch call`) keeps the row
  objects and locators.
- Behaviour change: an MCP tool call that has not finished after `wait_seconds` (default 25, `0` = answer at once,
  capped at 600) now answers with a job handle `{job_id, status: "running", eta_s?, progress?}` instead of blocking;
  the call keeps running. `etch_job job_id=<id> wait_seconds=N` returns the final reply (same shape and size cap as
  the direct reply) or the handle again; `etch_cancel` cancels a handle whose host job is still queued and refuses
  others with `JOB_NOT_CANCELLABLE`. Every tool accepts `wait_seconds`; `etch_job`, `etch_cancel`, `etch_search` and
  `etch_describe` never hand out a handle. Writes keep their receipts and approvals. Set `wait_seconds` higher on a
  call to keep the old blocking behaviour.
- CLI: the global `--wait-seconds N` prints the same handle after N seconds (exit 0; not together with
  `--wait-timeout`); `etch job <id> --wait [--timeout N]` waits for it. Without the flag the CLI waits as before.
- Host job warnings in MCP replies belong to that call only (concurrent calls kept a shared list), and a bounded wait
  on the host's job stream ends at its deadline instead of up to 15 s later when no event arrives.
- `outjob.run` refuses a container holding a 3D PDF (`PDF3D`) output with `OUTJOB_OUTPUT_NOT_RUNNABLE`: run live it
  raised a blocking Altium error box. The board DXF refusal now names the `mcad`/`dxf` output that creates the route.
- Point selectors in these actions are `at_mm` `[x, y]` in board millimetres from the board origin, the
  frame `pcb.copper.inspect` reports; plan targets use the same frame.
- AD26 represents each pad counterhole as a net-less via-kind drill object (backdrill flag set). These
  objects are not vias: via lists and counts in `pcb.copper.inspect`, `pcb.via_types.*` (including
  `from_used`) and `pcb.holes.inspect` leave them out, and `pcb.holes.inspect` reports them per pad as
  `counterhole_drill`.
- On boards whose pours do not clear pads, repouring alone can add short-circuit violations; counterhole
  apply then refuses with `COUNTERHOLE_DRC_REGRESSION` even when the counterholes themselves add none.
  Check `native_details.drc` and the board's pour clearances.
- `etch pcb stitch` shield rows now run through `pcb.via_fence` (one fence generator per row). The shield rows are a
  compatibility alias for one release and are no longer suggested by search; `snap_mm` in a shield row is accepted and
  ignored (deprecated). Stitching over pours stays in `etch pcb stitch`.
- Action parameter hints (`generated/action-params.json`) now type object and array parameters that a handler checks
  by `ValueKind` (for example `scope` of `pcb.unroute.*`, `target` of `design.show`).
- `bom.plan` / `bom.apply` take `bulk` rules: match components by library reference, designator or sheet
  (glob, `|` alternatives) and set, remove or rename parameters across all project sheets in one plan.
  Rows list changed parameters only (`full` for all). CLI: `etch call bom.plan`.
- A parameter that is present with empty text now reads as `""` in plan rows; `old: null` means absent.
- `project.options.apply` on a project in a canaries folder applies without a sealed approval (same
  candidate-target rule as `design.pcb.apply`; receipt `approval: "candidate-target"`). A supplied
  `approval_path` is still checked; projects outside a canaries folder stay refused.
- Search hides the legacy direct writers (`outjob.apply`, `variant.apply`, `draftsman.apply`, `library.plan`) unless
  `include_legacy` (CLI `etch search --include-legacy`); `hidden` is now a count per reason (`not_promoted`,
  `overlay_absent`, `legacy`) instead of one number. A call of a legacy alias still works and its reply starts
  `warnings` with `ACTION_DEPRECATED` (`replacement`, `removal`, `next`), on MCP and `etch call` alike (the CLI also
  prints it on stderr); describe shows `deprecated: {replacement, then, removal: "next minor"}`.

### Known issues

- `project.documents.compare` can report "Changed Simulation Model" differences
  (`ComponentSimulationModel`) between schematics that are identical, so a compare of two copies of the same
  project is not reported as identical. Check other difference kinds before trusting the result.
- `schematic.block.sheet_from_symbol.apply` refuses an unsaved project or parent sheet; this refusal is covered by
  tests but not yet proven live in Altium.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.
- `etch_cancel` stops a job only while its host job is still queued; a running job is refused with
  `JOB_NOT_CANCELLABLE`.
- `multiboard.assembly.export` writes a 3D PDF only through Altium's 'Export File' save dialog, so `format: pdf3d`
  is refused with `MBA_EXPORT_FORMAT_DIALOG_BOUND`. Use STEP or Parasolid.

## 1.8.6 - 2026-12-09

### Added

- `pcb.primitives.inspect` and `pcb.primitives.apply`: list free PCB text, fills, regions and coordinates, and place,
  replace or remove keyed text, fills and solid regions through the object API. Keys live in a sidecar ledger; an
  unproven or colliding key is refused; a re-run with the same geometry changes nothing; every write is read back after
  save and reopen and rolled back on a mismatch. Layers are matched by native identity, so a mechanical layer the board
  renamed (for example Mechanical 1 shown as "Outline") works. Coordinates can be placed too (Altium default cross
  and text sizes unless given); they are now built complete before they are moved into place, so they survive save and
  reopen.
  The same build fix applies to the `coordinate` family of room geometry apply, which shares the geometry writer.
- `pcb.assembly_designators.apply`: one `.Designator` string per component on the Assembly Top/Bottom mechanical layer
  (or named layers), sized to the component and centred on its body in a second pass after the board has refreshed the
  text bounds (the first version centred against stale bounds and roughly doubled the position).
- `pcb.testpoints.release`: clears the testpoint flags that `pcb.testpoints.allocate` set. It takes the allocate
  `chosen` rows as returned (camelCase `netName`/`xNm`/`yNm`/`ownershipIndex`) or in snake_case, matches each row by
  net, position and a flag-free object family (a flagged via counts as a via), and refuses the whole plan with 409
  `TESTPOINT_RELEASE_REFUSED` when a row no longer matches. A repeat release is a no-op. Limit: etch does not mark the
  flags it sets, so a flag a human set on the same pad or via is cleared as well.
- Schematic hierarchy (sheet symbols and entries): `schematic.block.plan` is a read-only desired-state plan
  (create/update/unchanged/conflict per sheet symbol, field differences, the SchDoc hash for apply).
  `schematic.block.from_sheet` derives a sheet symbol from a child sheet's ports ("create sheet symbol from
  sheet"; outputs on the right, the rest on the left, 100 mil grid). `schematic.block.sheet_from_symbol.plan/apply`
  creates the child sheet named by a sheet symbol, one port per entry, and adds it to the project ("create sheet
  from sheet symbol"; parent hash-bound, project backup, rollback, close/reopen port readback). Public object
  API only, no process calls or dialogs. Every sheet these actions open is closed again before they return; a
  sheet that came up modified only because its project was loaded is closed without saving, and only when its
  file bytes and loaded contents are unchanged (reported as `job_opened_sheets`). Sheets that were already open
  are left as they were.
- `library.report` (canary-only): runs Altium's own library report on a saved candidate SchLib or PcbLib through the exact recorded Library Report Settings dialog (never opens the result, never adds it to a project, etch-chosen output, existing output refused without `overwrite`); `mode: "probe"` fingerprints and cancels every dialog. `style`: `document` (default, one `.doc` page plus the `.wmf` images it references) or `browser` (an HTML set: one page per component plus `.jpg` images). The result lists every file written; `OUTPUT_EXISTS` covers the report and every companion file unless `overwrite` (which deletes the whole previous set first). Altium's closing Information message is answered only after etch has verified that the report exists and the library bytes are unchanged. Live-proven on SchLib and PcbLib copies (both styles, repeat refused, overwrite). The file set is exactly `<stem>.<html|htm|doc>`, `<stem>_<n>.<ext>` and the images those pages reference, never a design file or any other file that only shares the stem (an `output_path` next to its source library can no longer put the library into the set that overwrite deletes); `output_path` naming a design file is refused (`OUTPUT_IS_DESIGN_FILE`).
- `library.make_from_board` (canary-only, free boards only): Altium's Make PCB Library; the new `<board>.PcbLib` is saved, closed, reopened from disk and compared with the board's footprint names; existing or open output refused (`OUTPUT_EXISTS` / `OUTPUT_OPEN`), boards named in a project in their folder refused (`BOARD_IN_PROJECT`). Live-proven on a board copy (run, repeat refused, in-project board refused).
- `design.annotation_swap.plan|apply`: a swap operation may declare `routed_copper: "unroute"` on the
  `typed-pad-net` route (default `refuse`). The plan lists the copper of the two swapped nets per net
  (`unroute_copper`: tracks, arcs, vias, locked routing, fills, regions, polygons) and binds it to the plan hash.
  Apply removes only free, unlocked tracks, arcs and vias of those nets, checks that none are left
  (`PCB_UNROUTE_INCOMPLETE`), then exchanges the pad nets; the swapped connections stay as ratsnest. The DRC
  gate accepts an extra un-routed-net violation only when the native rule kind is Un-Routed Net
  (`eRule_BrokenNets`), the net named in the native violation text (`description`, else `short_descriptor`;
  Altium 26 leaves `description` empty on these rows) is a planned unroute net, and both of its
  primitives are authorized pads of those nets (never by net alone); the gate result lists the exempted rows
  (`unroute_exemption`). A swap target whose schematic pins cannot be found refuses
  `PCB_SWAP_TARGET_PINS_MISSING`. A failed apply re-plans cold only after closing the sheets it reopened, and
  only when their disk bytes equal the recorded backup (else `ROLLBACK_HASH_MISMATCH`). New plan
  blockers: `TYPED_PAD_NET_CONNECTED_COPPER_UNSUPPORTED` (fill, region, polygon or polygon/component-owned
  copper on a swapped net), `PCB_SWAP_UNROUTE_LOCKED_ROUTING`, `ROUTED_COPPER_POLICY_INVALID`,
  `ROUTED_COPPER_UNROUTE_ROUTE_UNSUPPORTED`. Status: the plan side is checked on a live board; the rollback of a
  failed `unroute` apply is checked on a live board (byte-exact restore, re-plan hash and netlist equal, approval
  left unconsumed); successful `unroute` applies are checked on a live routed board (two pin pairs, tracks and vias
  removed, pad nets and schematic net labels exchanged, sync 0, DRC gate clean or baseline-nonregressed with the
  exempted rows listed, links verified), and a zero-operation re-plan of the result applies as `no-op`.
- `design.annotation_swap.plan|apply`: the clean-document check snapshots the user's unsaved state before etch
  resolves or compiles, and the swap compiles through `project.compile`'s guarded route: only volatile generated
  parameters may change (else `COMPILE_TRANSIENT_NATIVE_DRIFT`), disk bytes are checked and the transient modified
  flag is cleared, so the job leaves no sheet dirty. Plan reports `compile_effect` (per sheet, object-level, plus the
  guarded `transient_cleanup`; not in the plan hash) and now refuses `UNSAVED_DOCUMENT_CHANGES` like apply. Apply
  refuses `ANNOTATION_SWAP_COMPILE_CHANGED_OBJECTS` if etch's compile changed real sheet objects, and after the DRC
  closes, reopens and reads the sheets back: only net labels, wires and junctions may differ for swaps (a sheet
  template Altium re-instantiates on reopen under a new unique id with the same fingerprint and path is one
  `reidentified` row and allowed), else
  `ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE` (rollback path). A run that fails after its compile records the sheet
  as etch's own (never a user edit). Swap metadata skips footprint pads without a schematic pin (was
  `PCB_SWAP_PIN_PAD_MAP_AMBIGUOUS`). Known limits: the board itself is not compared object by object after apply;
  the record of etch-dirtied sheets is in-memory and lost on a worker reload.
- `design.annotation_swap.plan|apply`: new plan parameter `sync_preflight` (`refuse` default, or
  `keep-unrelated`, PCB-origin routes only). With `keep-unrelated`, differences that existed before the swap,
  can be fixed from the source side and do not change connectivity keep their stable IDs; Update Schematics
  skips exactly those and the post-sync check accepts only those. A connectivity difference still refuses.
  Errors: `SYNC_PREFLIGHT_POLICY_INVALID` (400), `SYNC_PREFLIGHT_POLICY_ROUTE_UNSUPPORTED` (409). Not yet
  proven by a live apply.
- CLI parity: `etch host <tool> --args '{...}'` runs each of the 18 raw MCP host tools (health, activity,
  wait-idle, recovery, replay, artifacts, upload/download-artifact, capture-ui, converge, recover, ...) with the MCP
  tool's exact parameters through the same handler. `etch call` gains `--read-only` (the etch_exec_read guard),
  `--idempotency-key`, `--compact` and `--fields` (the MCP reply shape); the default output is unchanged up to the
  inline reply cap (see Changed).
- `tests/test_cli_mcp_parity.py`: every MCP tool (all profiles) and param, every raw host tool and every catalogue
  action must have a CLI twin, and every CLI command must be a catalogue verb or listed CLI-only. The remaining
  differences are listed with a reason; the test fails on a new gap and on a listed gap that has been closed.
- CLI twins for the remaining MCP-only parameters: `etch check --full`, `etch show --violation` (one DRC violation
  row, inline JSON or a file), `etch export --sections` and `etch islands --json --sections` (same filter as MCP
  `sections`), and the MCP names as flag aliases: `etch digest --budget-bytes / --policy-path /
  --capture-directory`, `etch query --previous-report`. CLI and MCP call the same shaping functions.
- Paging over a result too large to print: `etch result <result_file.local_path> [--key a.b] [--cursor C]
  [--limit N]` and MCP `etch_exec_read name=result` (same params) return one page of rows of the list `key` (default:
  the longest list) with `total`, `offset`, `count` and `next_cursor` (null on the last page). `limit` is 1-1000
  (default 50) and a page also stops at half the inline cap, so every page fits inline. A cursor is bound to the
  file's sha256: a file rewritten since then is refused with `CURSOR_STALE`. Only files under the etch results
  folder (`<state dir>/results`) can be paged; MCP confines `path` to that folder alone (it is not added to the MCP
  roots) and refuses anything else, including links that point out of it, with `PATH_NOT_ALLOWED`. The summary of
  a spilled reply names the command.
- `pcb.constraints.clearance.plan` / `pcb.constraints.clearance.apply`: set the minimum of one named clearance constraint
  on a Constraint Manager board: writes the board's clearance rule object, then opens and saves the board's Constraint
  Manager so its constraint data follows, with fresh-reopen readback of the gap and the constraint data, folder backup and
  restore (`CONSTRAINT_MANAGER_SYNC_REVERTED` when the Constraint Manager save drops the change), and the same refusals
  as the other rule writers (classic projects/boards are never converted).
  Dialog policies may now bind one approved box to several named actions (`a|b` in `required_active_action`).
- `design.pcb` desired state now covers PCB dimensions: the pull reads every native dimension (linear, angular,
  radial, leader, datum, baseline, center and both diameter kinds) into a `dimensions` collection, and
  `design.pcb.plan`/`design.pcb.apply` (CLI `etch release plan`/`apply`) create, change and delete managed
  dimensions on any layer with a receipt and a save/reopen readback. Pulled dimensions stay observed until adopted.
  Angular dimensions carry their arc `radius_nm` and `sector`. The PcbDoc codec version is now 2.6.0.

### Fixed

- `pcb.teardrops.apply` and `pcb.testpoints.allocate` no longer save the board when every item is a no-op; the file
  hash stays unchanged.
- `pcb.teardrops.apply` repours the affected polygons, only those on the layers the teardrops touch (`repour`:
  `auto` default, or `never`; `repoured_polygons` counts them), and compares a DRC run
  before and after (`drc`, default on). A rise in violations rolls the change back and fails with
  `PCB_TEARDROP_TOPOLOGY_ROLLED_BACK` carrying `TEARDROP_DRC_REGRESSION` as the native code (rule names and counts in
  the details). Before, a teardrop into an unrepoured pour added a clearance violation silently.
- `library.model_transform.preview` records the body's current transform on the editor board, the frame that
  `library.model_transform.apply` compares in. A body whose model origin is not the footprint origin read [0, 0] in the
  preview receipt and its real offset during apply, so every apply refused with `MODEL_TRANSFORM_STALE` and rolled back.
- `library.model_transform.apply` writes nothing when every body already holds its desired transform: it returns
  `"status": "unchanged"` with the input bytes and no backup (the apply receipt now carries `status`). Before, a repeat
  run saved the library again.
  In a batch where some bodies already hold their transform, `change_count` now counts only the bodies written
  (before, every requested body).
- `library.model_transform.preview` and `library.model_transform.apply` refuse extruded, cylinder and sphere bodies with
  `MODEL_TRANSFORM_NOT_STEP_BODY` before anything is written; Altium keeps no model rotation on them, so the write read
  back unrotated and rolled back with `MODEL_TRANSFORM_WRITE_MISMATCH`.
- MCP hybrid surface: `etch_summary` is now a direct tool of the default profile (14 tools, about 1.9k tokens of
  definitions). `docs/CLIENTS-AND-MCP.md` listed `etch_summary`, `etch_ask` and `etch_erc_config` there although
  the profile lacked them; `ask` and `erc-config` stay catalog verbs (`etch_exec_read name=ask`), as the docs now
  say. The full profile is about 14.7k tokens, not 13k (docs, `etch mcp install --all-tools` help). A test keeps
  the documented tool count and token figures within 10 % of the measured definitions.
- `outjob.inspect` reports each container's output folder (`output_base_path`) from the saved OutJob; it read an
  empty value before. `outjob.apply` reads the folder back the same way after save and reopen.
- `outjob.apply` refuses a bad `output_path` (reserved device name, path outside the allowed roots) with its own code
  (`OUTPUT_PATH_RESERVED_NAME`, `PATH_NOT_ALLOWED`) before any backup or write, instead of `OUTJOB_APPLY_ROLLED_BACK`.
- `outjob.outputs.apply` no longer reports `UNEXPECTED_DOCUMENT_OPENED` when it adds a new OutJob to a project: the
  project's `.Annotation` file that the native project save opens is closed as part of the job.
- A refused `outjob.run` (for example `OUTJOB_OUTPUT_NOT_RUNNABLE`) no longer leaves an empty output folder: the
  folder is created only after every refusal.

### Changed

- `schematic.block.apply` skips instances that already equal the SchDoc; an apply where every instance is equal
  returns `status: "unchanged"` and saves nothing. Deleting an absent stable ID is no longer an error
  (desired state: already deleted).
- `schematic.plan` / `schematic.apply` documentation: linked images are live-proven (a linked image keeps only its
  path in the sheet and reads back `embedded=false` after reload); the No ERC suppressed error subset is stored and
  read back, but ERC does not suppress selectively (see docs/MANAGED-API.md).
- Inline reply cap: an MCP reply or `etch call` / `etch host` output over 32 KiB (was 16 MiB for MCP) is
  not returned inline. It comes back as the small outcome fields (exit_code, warnings, ...), a summary (top-level
  shape with list counts, the first rows and key names), `result_inline: false` and `result_file` (local path,
  bytes, sha256 of the full JSON under the etch state folder). `ETCH_REPLY_INLINE_MAX_BYTES` changes the cap;
  `etch call --inline` / `etch host --inline` print everything. MCP and CLI share one function (`capped_reply`).
  Migration: a script that reads `.result` from `etch call` output (`etch call X | jq .result`) gets no `result`
  for a reply over the cap, with exit code 0; add `--inline` or read `result_file`. If the full reply cannot be
  written to the etch state folder, the output is the error `RESULT_TOO_LARGE` and the exit code is 1.
- `etch check --json` (and the JSON on a pipe) is the compact reply of MCP `etch_check`: the first 40 messages and
  20 DRC rows per board with `*_truncated` counts and `message_count`; `--limit N` changes the row count and the new
  `--full` prints every row. The table keeps its 40-row default.

### Known issues

- `outjob.apply` `output_path`: on some OutJobs Altium does not save a new container output folder (the saved
  OutJob keeps Altium's own folder); the apply then fails with `OUTJOB_OUTPUT_PATH_NOT_PERSISTED` and restores the
  original. Use `outjob.run` `output_directory` for a per-run folder.
- `schematic.block.sheet_from_symbol.apply` refuses an unsaved project or parent sheet; this refusal is covered by
  tests but not yet proven live in Altium.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.

## 1.8.5 - 2026-12-09

### Added

- `pcb.routing.corridors` and `etch pcb route corridors`: a read-only free-corridor query. Per signal layer it lists the
  bands of offsets from a straight line between two points in which a track of the net's rule width keeps the
  clearance rule to other-net copper, keepouts and the board outline, with the bounding copper on each side, how many
  parallel tracks fit and a centreline re-checked with Altium's clearance check.
- `pcb.routing.vias.suggest` and `etch pcb route vias`: read-only via-site suggestions next to pads or a pad row,
  ranked by escape length: rule via size, clearance to other-net copper, a clear straight escape track and no solder
  mask sliver; each site is re-checked with Altium's clearance check, and earlier pads' first sites count as obstacles
  for later pads.
- `multiboard.system.plan` / `multiboard.system.apply`: a declarative system diagram for a multi-board project.
  Modules (child project, title, position, size) are created and bound to their child projects, filled by Import from
  child projects (entries are the child components with the parameter `System=Connector`) and joined by connections
  between module entries (`direct`, `wire`, `cable`, `harness`). Hash- and plan-bound, idempotent (an applied plan
  re-plans empty), close/reopen readback, byte-identical rollback; conflicts instead of rebinding or moving existing
  modules. Apply needs the optional overlay route (501 `OPTIONAL_RE_NOT_IN_BUILD` without it, 422
  `MULTIBOARD_SYSTEM_ROUTE_UNAVAILABLE` when the running Altium lacks a member it uses). Apply imports only what the
  new modules bring and leaves import differences already pending for existing modules; the plan lists them and its
  other warnings (child without connectors, kept board, overlap with unlisted modules). `multiboard.inspect` lists
  module entries and connection entry ends.
- `schematic.plan` / `schematic.apply`: schematic directives and annotation graphics. No ERC markers take
  suppress-all, active, symbol and rotation, and a suppressed error subset (stored and read back; selective ERC
  effect not proven); new kinds `differential-pair` (a parameter set with `DifferentialPair=True`), `compile-mask`
  and `note` (author, collapsed; always filled); blankets take collapsed and line style; text frames and notes take
  alignment, text margin and clipping; images can be linked instead of embedded (not live-proven). Apply checks the
  written fields against a native readback after save and reopen. `schematic.plan` `compare: true` re-plans
  against the saved sheet and reports `noop` for operations that are already in place; it refuses a sheet with
  unsaved edits.
- `schematic.pin_swap_groups.inspect` and `schematic.pin_swap_groups.apply`: read and set the swap groups of placed
  schematic pins (pin swap group, part swap group, part-pin mapping, differential-pair swap group), hash-bound, with
  safe-save, close/reopen readback and byte-exact rollback.
- `design.annotation_swap.plan|apply`: a swap operation may declare `routed_copper: "unroute"` on the
  `typed-pad-net` route. The tracks, arcs and vias of the two swapped nets are removed before the pad nets are
  exchanged, so the swapped connections are left as ratsnest. The apply DRC gate then accepts more un-routed-net
  violations only; every other rule must not get worse. The default stays `refuse`. The plan side is checked
  live; a swap apply with `unroute` is not yet live-proven.
- `pcb.reannotate.plan` / `.apply`: positional PCB re-annotation (top then bottom, processing order, start index),
  optionally written back to the project's schematic sheets in the same job, with readback after save and reopen,
  re-plan to empty and rollback. Schematic parts are matched to PCB components by the component link, not by
  designator; duplicate designators, links that are not one-to-one, unsynchronised designators and projects with
  board-level annotation (an `.Annotation` document) are refused before any write. Unnumbered duplicates (two
  `LOGO`) are refused when the schematic carries that designator (`REANNOTATE_AMBIGUOUS_DESIGNATOR`); a project SchDoc
  that does not exist is `SCHDOC_NOT_FOUND`.
- `schematic.annotate.plan` / `.apply`: annotate schematics through the object API: number unannotated parts, reset
  duplicate or all designators (with or without renumbering), four processing orders, start index, locked designators
  kept, scope = listed SchDocs or a project's SchDocs. The plan shows old and new designators; apply writes only the
  planned parts, reads them back after save and reopen, re-plans to empty and restores the backups on any mismatch.
  `reset_all` may regroup the parts of multi-part packages by position.
- Both annotation applies follow the candidate-target rule of `design.annotation_swap.apply`; outside candidate
  targets these applies are refused until approval support exists (`ANNOTATE_APPROVAL_REQUIRED`,
  `REANNOTATE_APPROVAL_REQUIRED`). Rollback reopens the documents that were open before the job and never closes
  a modified sheet with a save prompt; a failed restore still tries every file (`ROLLBACK_FAILED`, details
  `restored` / `failed`) and still reopens the restored documents that were open before (`reopened`). Job-opened documents are closed on success and on error; a close failure is a warning, also
  in the error details. Parts sharing one unique ID are refused by both plans (409 `ANNOTATE_DUPLICATE_STABLE_ID`).
- OutJob output families in `outjob.outputs.plan` / `apply`: `kind` `netlist` (19 formats), `report` (single pin
  nets, project hierarchy, test points with typed `units`/`formats`/`sides` settings),
  `validation` (DRC, ERC, differences, footprint comparison, configuration compliance, component states) and `print`
  (assembly, PCB, composite, drill, final, mask, power-plane and 3D prints of the board; harness wiring diagram and
  layout drawing), created from Altium's own registrations and read back. `outjob.apply` `output_path` sets the
  container's output folder (relative = under the project folder), read back by `outjob.inspect`; a relative folder
  that leaves the project folder (`OUTPUT_PATH_OUTSIDE_PROJECT`), a folder rooted without a drive
  (`OUTPUT_PATH_ROOTED_WITHOUT_DRIVE`), a drive-relative folder (`OUTPUT_PATH_DRIVE_RELATIVE`), a `\\?\` or `\\.\`
  device path (`OUTPUT_PATH_DEVICE_NAMESPACE`), a UNC folder without server or share (`OUTPUT_PATH_UNC_INCOMPLETE`),
  `..` above a drive or share root (`OUTPUT_PATH_ABOVE_ROOT`), a folder name ending in a space or dot
  (`OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE`), a character Windows does not allow in a name
  (`OUTPUT_PATH_INVALID_CHARACTER`) and a reserved device name such as `NUL` or `com1.txt`
  (`OUTPUT_PATH_RESERVED_NAME`) are refused; a drive root such as `C:\` stays rooted. A relative folder under a
  project folder that is not a full path is refused with `OUTPUT_PATH_PROJECT_FOLDER_UNROOTED`, and under one the path
  rules refuse with `OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED` (`details.project_folder`, `details.reason`).
  `outjob.outputs.plan` / `apply` refuse a second validation output in one container
  (`OUTJOB_VALIDATION_CONTAINER_SHARED`, two existing outputs of the same name count as two), because validation
  outputs in one folder overwrite each other's report.
- `outjob.run` of a single validation output stays succeeded and returns that output's new native errors as
  `validation_findings` when the run ran exactly one accepted validation output, every new error is that output's
  own finding and the output wrote a fresh, non-empty report; before, a validation run on a design with findings
  failed with `NATIVE_MESSAGES_ERROR`. Only rows whose Messages class is exactly `[Error]` or `[Warning]` count; a
  `[Fatal Error]` row (for example a footprint comparison's "Validation failed") or an empty or unknown class fails
  the run. An ERC compiler row counts only when its document's full path is one of the run project's documents.
  Truncated or uncaptured Messages rows still fail the run, and the failure names the reason in
  `details.validation_findings_refused`; an unexpected error while classifying fails the run with
  `classification_failed`.
- `schematic.port_refs.inspect` / `schematic.port_refs.apply`: read every port's cross reference text, and add or remove
  port cross references for the whole project through Altium's own Port Cross Reference command (hash-bound to the
  sheet set, in-session readback, rolled back on mismatch). Sheet-only scope is not offered. The cross references are
  session-only (live on 26.12, default preferences): after a reload they read back empty and Altium draws none, so a
  later `inspect` shows none and a repeated add counts every port in `changed_port_count`; results carry
  `cross_ref_scope: "session"` (apply: `cross_refs_persisted: false`).
- `schematic.sheets.inspect` / `schematic.sheets.apply`: number a project's sheets by an order rule (project, name or
  explicit list; `SheetNumber`, `SheetTotal`, optional `DocumentNumber` pattern), set shared title-block parameters and
  a local template file reference, hash-bound, saved, reopened and re-planned (noop when converged). The template write
  only changes the reference; the drawn template and sheet size are not refreshed. The unsaved-edits refusal is
  table-tested, not live-proven.

### Fixed

- `design.cross_probe.inspect` and `logical.connectivity.apply` no longer fail with `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` (`UNEXPECTED_DOCUMENT_OPENED`) after the native work succeeded: the project sheets the probe opens, the placement sheets, and the project documents compiled during an apply are now declared to the document lifecycle before they are opened.
- `pcb.geometry.distance` resolves a `pcb.query` locator after the board was closed and reopened: track and text GUIDs regenerate on every open, so an identity miss now falls back to the locator fingerprint as a geometry key (unique match resolves, several are ambiguous, none is not found). `resolved_by` names the route.
- `design.draftsman.drawing.apply` opens the given `project_path` before it updates an existing drawing and closes it again afterwards when it opened it; Draftsman reaches the bound board only through the open project. Without it, the update fails with `DRAFTSMAN_BOARD_PROJECT_NOT_OPEN` instead of a generic rollback.
- `pcb.export format=dxf`: without a project it refuses with `DXF_EXPORT_NEEDS_OUTJOB` before opening the board (26.12 registers no direct DXF export command); with `project_path` it runs an OutJob that holds an 'Export AutoCAD dwg/dxf PCB' output and reads every fresh file back with the installed DXF parser (a model-space entity or a layer besides 0 is required). This OutJob route is not yet proven live.
- `pcb.teardrops.inspect` also counts teardrops Altium generated itself (`native_teardrop_count`, by family and layer), separately from the etch-managed ones.
- `pcb.panel.inspect` no longer reports the board's own region of a non-rectangular board as a panel cutout.
- `pcb.drill_pairs.apply`: the catalogue, docs and the `DRILL_PAIR_SUBSTACK_REQUIRED` error say that every pair needs `substack_ids` and where to read them.
- `change_set.apply` ends every document after the reopen readback, also after a rollback: documents open before the apply stay open on success and are reopened on the restored file after a rollback; documents the apply opened are closed; Altium's reopen flag is cleared only while the file on disk is the committed (or restored) one. Each resource's end state is reported under `documents` (success) and in the rollback error details: `closed`, `open-saved`, `open-modified`, `not-open`, `closed-not-reopenable` (open before, no reopen route for its kind, closed to restore it after a rollback), `reopen-failed`, `close-failed`, `end-failed`. A failure at the end never undoes a committed write. Duplicate resource paths are refused (`DUPLICATE_RESOURCE_PATH`). Closing a project file can also close its other documents.
- `multiboard.inspect` closes unmodified documents that opening the MbsDoc pulled in (also when the read fails) and hands modified ones to the job lifecycle, reported under `dependencies` (`closed`, `leased`, `lease_error`), instead of failing with an unexpected open document.
- `multiboard.import_children` apply performs each selected difference through `IDifference.DoEcoAction` (all
  validated first). `Action_PerformECOs` opened the Engineering Change Order dialog, which a job cannot show, and failed
  with E_UNEXPECTED as soon as there was something to import.
- `design.show` accepted only PcbDoc and SchDoc, so `ipc_footprint.finalize_focused` could not be set up without the UI. It now focuses a PcbLib or SchLib and makes the named footprint (`kind: "footprint"`) or symbol (`kind: "symbol"`) current.
- `multiboard.assembly.waivers.apply` accepted any `collision_id`, including invented ones. It now accepts only ids reported by the last `multiboard.assembly.validate` of the same MbaDoc (`COLLISION_ID_UNKNOWN`, `COLLISION_VALIDATION_REQUIRED`).
- `system.fault_canary`, `system.upgrade_gate.run` and `altium.settings.apply` were owner-only by documentation alone. The host now refuses them with 403 `OWNER_APPROVAL_REQUIRED` unless the instance's `server.json` lists them in the new `ownerApprovedActions` key (default empty), and MCP restricted and read-only access never run them (`etch settings set` included).
- `etch upgrade status` and `etch doctor` report the write qualification the plugin enforces. In remote mode they
  used to lay the client's per-user record file (shared by every instance and etch version) over the plugin's
  answer, so a family could show as qualified while the plugin refused writes with `ALTIUM_FAMILY_UNQUALIFIED`.
  Every unqualified family now lists why (`why`: no maintainer list loaded, no list entry for this etch version on
  this Altium build, entry without the family, list not recorded by the plugin, no self-test or manual record);
  the status also names `maintainer_list` and `qualification_source`. A list the plugin refuses is reported
  instead of failing the status.
- `MODEL_ORIGIN_INVALID` and `MODEL_ROTATION_INVALID` name the field and the expected value.
- Docs: `vcs.push` works with a local bare repository as upstream on Altium 26.12 (the catalogue and docs said
  local push targets are rejected).
- `design.annotation_swap.*`: a multi-part component whose PCB link is carried by one of its parts no longer reports
  its other parts as unlinked (`COMPONENT_LINK_INCOMPLETE`); swap targets resolve to the linked PCB component.
- `schematic.refresh` (and the other read-only actions that open sheets) no longer fails with
  `MODIFIED_JOB_DOCUMENT_NOT_CLOSED` when Altium sets the modified flag of a sheet the job opened only after the action
  returned (seen on a sheet etch had written before). Every document a job's own open loads is now recorded, and the
  existing rule closes it without saving only when the file hash and the in-memory fingerprint are unchanged; a real
  change still fails the job.
- `bom.validate` reads etch's own `bom.export` JSON (schema `org.etch.bom`) as well as a CSV BOM; another JSON BOM
  is refused with `BOM_JSON_UNSUPPORTED`, a malformed one with `BOM_JSON_INVALID`. A grouped export (`grouped=true`)
  is refused with `BOM_JSON_UNSUPPORTED` and asks for `grouped=false` instead of reporting an empty BOM. The docs now
  say that `violation_count` is Altium's compiler message count (warnings included) and does not affect `passed`.
- A canceled IPC footprint batch now waits until Altium's generator stops writing (its batch window is gone and the
  output folder has been quiet for 8 s, at most 120 s) before it cleans: closing the dialog does not stop the
  generator, which wrote more libraries and the report after the earlier cleanup. The run's own `<library>.assets`
  caches are removed too, and the session shows `failed`/`canceled` only together with `outputCleanup`
  (now with `settleMs` and `settled`).
- A failed or canceled IPC footprint batch removes the output it wrote before it releases its slot, so a retry is
  no longer refused with `IPC_OUTPUT_DIRECTORY_NOT_EMPTY`; the session lists what was removed (`outputCleanup`), and
  that refusal now names the entries it found. Only what the batch produces is removed (the expected PcbLibs, `*.htm*`
  reports, `STEP Models` content), and only if created or changed since the run started; other files and every link
  stay and are listed as remaining, and a link target's attributes are never changed. The batch takes its slot before
  it checks that the folder is empty, so a run that ends in between cannot leave its output to a later cleanup.
- `project.review` lists `report_path`, `design_report_path`, `sync_artifact_path`, `visual_manifest_path`,
  `semantic_artifact_path` and `review_queue_path` as required (it always refused a review without them) and checks
  them up front; `visual_manifest_path` is catalogued as an output.
- Building against Altium 26.12 (a development build; releases still compile against 26.10.1.5 for .NET 8): the
  plugin and worker compile for the .NET runtime of the Altium they are built against (.NET 10 for 26.12), the
  surface manifest error names the first invalid operations, and `etch setup --from-source` and the Windows dev
  scripts pick up the framework folder the build wrote. `deploy-managed-worker.ps1 -SkipBuild` deploys the build
  for the target Altium's .NET runtime (new `-AltiumSystem`, or the installed versions when they agree) and refuses a
  missing or newer-runtime build; `etch setup --from-source --dry-run` shows the folder the real run deploys.
- `outjob.outputs.plan` / `apply` refuse a container in which two netlist or listing-report outputs write the same
  `<project>.<ext>` file (they overwrote each other; only the last file survived) with `OUTJOB_OUTPUT_FILE_SHARED`
  and `details.containers` (container -> extension -> output names). The Racal netlist and the component cross
  reference report are not offered: Altium accepts both but wrote no file live (19 netlist formats, 3 reports).
  The power-plane print set and the harness layout drawing print are not offered either: run live, each raised an
  Altium `Error` message box that blocks Altium until restart (9 prints). `outjob.run` refuses a container of an
  existing OutJob that holds either print with `OUTJOB_OUTPUT_NOT_RUNNABLE` (`details.outputs`) before it runs anything.
- `outjob.outputs.plan` on an existing OutJob planned one `add-container` per output when several new outputs went
  into the same missing container; it now plans it once.
- `outjob.apply` with a relative `output_path` (a folder under the project folder) or a reserved name such as `CON`
  failed with `PATH_NOT_ALLOWED` naming `C:\WINDOWS\system32\...`: the plugin's declared-document check resolved the
  folder against Altium's working directory before the action ran. It now leaves a relative `output_path` of
  `outjob.apply` to the action, which resolves it against the project folder and reports its own `OUTPUT_PATH_*`
  codes; a full path still goes through the allowed roots unchanged (plugin change).

### Changed

- `pcb.routing.context` pad rows give `size_x`/`size_y` as the copper extent along the board axes (rotation applied)
  and add `rotation` and `shape`; a pad name used by several pads of one component gets a `#1`, `#2`, ... suffix on each
  copy and a warning, and `etch pcb route plan` refuses the plain ref.
- Routing keepouts: `pcb.routing.paths.check` (and `etch pcb route plan`), `pcb.routing.corridors` and
  `pcb.routing.vias.suggest` treat Keep-Out-layer and Multi-Layer keepouts as obstacles on every signal layer and a
  keepout on a copper layer as an obstacle on that layer; keepouts on other layers are skipped. Keepout-flagged objects
  are no longer counted as copper. The routing helpers check `width_mm` (`WIDTH_INVALID`), `directions` (1..36 finite
  numbers, `DIRECTIONS_INVALID`) and `from_mm`/`to_mm` (`POINT_INVALID`); the via-site mask block reports the
  smallest via expansion, the largest sliver rule and the values per net (`by_net`).
  `pcb.routing.context` lists keepouts in its obstacle table (`keepout <family>`, layer `all` for Keep-Out-layer and
  Multi-Layer keepouts); via suggestions treat keepouts on internal planes as obstacles; the corridor pitch is read per
  layer.
- `etch pcb route plan` moves a path end that sits on a corner removed by another path's miter chamfer onto the
  chamfer, and notes the move.
- Host-changing actions are off by default. `etch settings set` (over MCP in restricted mode as well) and any tool that runs `system.upgrade_gate.run` or `system.fault_canary`, including upgrade-gate maintenance runs, need the instance's `server.json` to list the action in `ownerApprovedActions`; otherwise the host refuses with `OWNER_APPROVAL_REQUIRED`. `etch settings set --dry-run` only plans locally and needs nothing. Enable with `windows\set-server-json-keys.ps1` (see STANDALONE.md); no restart needed.
- `generated/action-params.json` follows the shared annotate transaction classes (also in ProviderData): the codes
  their methods throw and `[ErrorStatus(N)]` codes passed by the calling action are listed per action, and
  generation (and `--check`) fails when such a code reaches no action or an action passes a non-literal code.
  Calls are followed to any depth (each method once per action). `DOCUMENT_CLOSE_FAILED` is no longer listed as an
  error of the annotate applies (it is a warning), and `PCBDOC_OPEN_FAILED` is no longer listed on
  `schematic.annotate.apply`.

### Known issues

- `schematic.pin_swap_groups.apply` is not yet proven live in Altium; `schematic.pin_swap_groups.inspect` is.
- Port cross references added with `schematic.port_refs.apply` last for the Altium session only: Altium does not
  save them, so after a reload they read back empty and are no longer drawn.
- When `outjob.run` refuses a container (for example with `OUTJOB_OUTPUT_NOT_RUNNABLE`), it can leave an empty
  output folder behind.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.
- Per-instance plugin pins (`install-plugin.ps1 -InstanceId`) are not loaded by the host on current Altium
  versions; the instance keeps the shared build and `etch doctor` reports the pin as not loaded. Doctor may also
  label unpinned instances as `instance-pin`.

## 1.8.4 - 2026-12-08

### Added

- `pcb.routing.quality` and `etch pcb route quality`: a read-only routing quality report as raw metrics per net, net
  class and region (routed length against the Manhattan pad tree, vias, corners, acute corners, stubs, neck-downs,
  widths outside the width rule, unrouted connections) and per differential pair (length skew, coupled length, gaps),
  with the rule values used. `etch pcb route apply` now reports the DRC delta (keyed by rule and descriptor), the
  unrouted connections per net before and after, and the quality rows of the batch's nets; it repours all polygons
  before the second DRC (`--no-repour` skips that) and lists the polygons the batch crosses, warning about ones that
  do not repour.
  `pcb.routing.context` reads several components in one call (`components`), and `etch pcb route plan` reads all
  escape components at once instead of one call per component.
  `pcb.routing.process.apply` no longer touches a primitive reference after the router command (gloss and retrace
  replace the selected tracks), and gloss/retrace take `nets` to work on the copper a direct-placement batch owns.
  Context obstacles now list the copper of nets that only have a connection in the area, poured copper is left out
  of the context obstacles and the path check unless `include_pours` is set, and a batch's `defaults.via` size is
  applied to its via markers.
- MCP next steps: host errors carry a `hint` (a stale hash says to re-read or re-plan the document, a missing field
  names the field, a wrong rules-file extension names `.RUL`); a refused design-file write names the user's own command;
  an undeclared argument refusal lists the accepted arguments; `etch_pull` on a host path names the `pull` call to
  use; `etch_describe` describes direct tools and gives `symbol.placement.apply` (place a SchLib symbol on a
  sheet) a worked recipe; its example call names `etch_exec` when the example writes a file.
- Assembly-grade BOM output without a hand-configured OutJob. `outjob.outputs.apply` takes the new kinds
  `bom-report` (CSV) and `bom-report-xlsx` (Excel): Altium's BOM report with its report settings written by etch
  (designator, quantity, comment, value, footprint, manufacturer, part number, description; one line per value,
  footprint and part number; ActiveBOM part choices when the project has a BomDoc). Before, a new BOM report output
  had no settings and wrote no file. `etch outputs --package assembly|manufacturing` now makes both in the Assembly
  OutJob next to the Simple BOM, and reports `bom_check` (`assembly_grade`, report and Simple BOM files) with a
  `BOM_REPORT_MISSING` warning when only the Simple BOM was written (for example an older Assembly OutJob). An
  existing BOM report output of the same name that writes another format, opens the file or shows the export
  dialog is planned as `set-report` and corrected; the report files are found by the run's BOM report output names.
- `outjob.run` recognises BOM files named after any BOM output, not only "Bill of Materials".
- SchLib IR carries IEEE symbol glyphs (`ieee-symbol` primitives: glyph, orientation, mirror, line width, size)
  and symbol aliases (`aliases`), read, written and read back through Altium's API. A library with one of them no
  longer refuses the whole pull or apply (other primitives without a codec still block it). Aliases that clash with
  a symbol name or another alias, and glyph numbers outside Altium's list, are refused before any write.
- Routing helpers for a caller that routes itself (etch does not route; it checks and expands paths the caller
  chooses). `pcb.routing.context` (read-only) returns the unrouted connections with pad positions, the dominant
  width, clearance, routing-via and differential-pair rules per net and layer from Altium's rule engine, the copper
  layers, pads and nearby copper as compact tables. `pcb.routing.paths.check` (read-only) checks planned tracks, arcs
  and vias, built in memory and never added, against the board's copper and each other with the dominant clearance
  rule and returns only the violations. `etch pcb route context|plan|apply` expands a batch of paths in every corner
  style of the interactive router (Any Angle, 45, 45 with arc, 90, 90 with arc, rounded; arc radius, miter, bend
  side), differential pairs from one centreline at the pair rule's gap and width, multi-route/bus paths at a pitch and a
  one-pad escape stub; endpoints snap to pad centres, widths and vias follow the rules. The plan is hash-bound and
  applies through `pcb.routing.topology.apply` under the batch's own prefix, so a re-planned batch replaces only that
  batch.
- `pcb.rules.apply` writes and reads back `routing-via-style` (diameter and hole min/max/preferred, `via_style`),
  `plane-connect` (`connect_style` relief/direct/none, expansion, relief width, entries, air gap) and
  `plane-clearance` (`gap_nm`); `etch board pull/apply` carries them as `RoutingViaStyle`, `PowerPlaneConnectStyle`
  and `PowerPlaneClearance`.
- Added `pcb.routing.interactive.inspect` (read-only router preferences) and `pcb.routing.process.apply`: fanout of one component, ActiveRoute on the connections of 1 to 8 nets, and gloss or retrace of one owned route. Each runs as an Altium process call on a selection made through the API, with no keyboard or mouse input. The new copper becomes etch-owned and is checked by a DRC delta and a save/reopen readback. Any failure restores the board.
- `etch outputs --package manufacturing` (fab + assembly): one call from a board to Gerber, NC drill, ODB++, pick and
  place, board STEP and BOM, with the copper-layer check. A project without a Fabrication or Assembly OutJob no longer
  needs a template: with `--allow-project-changes` etch makes `<project>-Fabrication.OutJob` (Gerber + NC drill in
  `Fabrication`, ODB++ in `ODB`, IPC-2581 in `IPC2581`) and `<project>-Assembly.OutJob` (pick and place + STEP in
  `AssemblyData`, Simple BOM in `BOM`) through Altium's own new-document route and outputer factory
  (`outjob.outputs.apply`). `--templates DIR` still takes precedence for local projects. Host project paths work too.
  The extra `ODB` and `IPC2581` media run only when the OutJob declares them; an IPC-2581 refusal (broken exporter,
  negative planes) is a loud warning, not a failure.
- `outjob.outputs.plan/apply` kinds `odb`, `ipc-2581` (now created; `outjob.run` skips it while Altium's exporter
  cannot run) and `bom` (Altium's Simple BOM generator). A new `gerber` output plots the board's own copper layers
  (signal layers and internal planes from its layer stack) instead of the stock record's four.
- `pcb.export format=step` with `project_path`, `outjob_path` and `output_directory` exports through the project
  OutJob's ExportSTEP outputer (as `pcb.mcad.export_step`). Without them, on an Altium that registers no STEP export
  command, it refuses with `STEP_EXPORT_NEEDS_OUTJOB` (and the route) before the board is opened.
- Added component pre-grouping: `pcb.groups.derive` (read) proposes groups from the board netlist and component classes: an anchor IC or connector with the parts that serve it (regulator inductor, bootstrap, feedback and input/output capacitors; crystal and load capacitors; connector protection and filters; LED and resistor; decoupling spread over the rail pins; pull-ups, pull-downs and series parts), each with the pin it serves and a reason; parts with no honest owner (for example a rail shared by several channels) stay unassigned with the reason. `pcb.groups.plan` (read, hash-bound) places each accepted group's members beside the pins they serve, two-pin parts turned towards the pin, and drops the groups side by side into a caller rectangle (on or off the board); `pcb.groups.apply` writes exactly those poses with save/reopen readback, a DRC and component-clearance delta and rollback. Nothing is unioned or locked; locked parts move only with `allow_locked` and stay locked; a component class and room per group are opt-in. `pcb.groups.move` moves a selection rigidly.
- Drawing profile etch-default 1.3.0, pad shape (`footprint.pad_shape`): rounded (full-radius) lands on leaded SMD
  packages (SOIC, SOP/SSOP/TSSOP, QFP, SOT, SOD, DPAK ...) and on QFN/DFN/SON signal pins; the exposed pad stays
  rectangular. `etch lint` reports a `pad_shape` finding for a land that breaks the rule; `exempt_footprints` records
  exceptions with a reason. `etch ipc` applies the rule to the generated footprints by default (`--pad-shape profile`:
  the library is pulled, the governed pads are rounded and the library is applied natively; `--pad-shape wizard`
  keeps the generator's lands). The 3D source priority now puts the IPC generator's footprint and model first, a
  manufacturer STEP second and a detailed multi-solid body last.
- Six-layer BGA test board (`examples/test-boards/bga6`): a 196-ball FPGA and a 24-ball HyperBus DRAM, built through
  etch actions only (libraries, one-sheet schematic, six-layer stack, placement, rules, planes, designators); routing
  is still open. `to_bundle_resource` now writes multi-part symbols (every part's pins and graphics with their part
  number, plus `part_count`).

### Changed

- The bundled maintainer known-good list is serial 7: it adds 1.8.4 on Altium 26.12.2.9 with the same 17 families as 1.8.3 (Draftsman and the multi-board harness hand-proven).
- MCP replies are compact by default; the full reply is one flag away. `etch_check` returns the first 20 DRC rows
  per PcbDoc (`by_rule` still counts every violation; `limit` sets the number, `full: true` returns every row and
  message). `etch_exec` and `etch_exec_read` take `verbose` (the full job or verb reply, as before, including live
  progress lines) and `fields` (only these result keys); without `verbose` a job reply leaves out host bookkeeping
  (instance, process, start/end times, timings, result size) and names what it left out in `omitted`, verb file
  lists longer than 8 entries are summarised and live progress lines are dropped. `fields` never removes the
  outcome, partial-success, approval-prompt, receipt, backup or hash keys. `etch_describe` leaves an action's static
  notes, side-effect table and error list to `verbose: true` and names them in `omitted`.
- `etch check` (CLI and MCP) lists a compile message that Altium repeats as a violation once, per document and
  text, at the higher of the two severities. With `--drc` on a host project and no `--pcb`, it checks the PcbDoc
  the project lists (`pcb_inferred`) and refuses with the list when the project has none or several.
- `etch_search` matches every query word in the name, summary, description or option help, or a synonym of it,
  ranks name hits first and returns 12 rows by default; with no full match it returns the closest rows marked
  `match: "partial"`.
- Over MCP, `pcb.groups.apply` accepts a plan whose `path` names the same file as the action's `path` (compared
  case-insensitively after normalisation); any other design-file path in the plan is still refused.
- Security gate: governed candidate interactions also accept the calling instance's own `<work root>\\canaries\\` (plain absolute path, no junctions or links on the way). Other instances' folders and every other path are refused as before.
- `design.annotation_swap`: new `typed-pad-net` swap route (pin mode, unrouted pads). It exchanges the two pads' nets
  through the PCB object API and then runs the usual reverse design update and checks. The `computed-coordinate` and
  `full-interactive` routes, which sent mouse and keyboard input to the PCB editor, are removed; plans that name them
  are blocked with `SWAP_EXECUTION_ROUTE_UNSUPPORTED`.
- `design.annotation_swap.apply` follows the candidate-target rule of `design.pcb.apply`: a project below the canaries
  folder or the daily work root (never below a release root) applies without a sealed approval when none is given; every
  file the apply writes must be a candidate target, and the receipt records `approval: "candidate-target"`.
- `design.pin_swap_option.set` with `preference_dialog_probe` no longer opens the Preferences dialog: it reads the
  `PCB:PinSwap` command state for the board (no dialog, no input) and writes the readout to `preference_result_path`;
  `preference_dialog_phase` is ignored. Outside an interactive-routing context Altium reports the command as disabled.
- `etch sheets` refuses a sheet template that holds design objects (parts, sheet symbols, ports, wires, buses,
  labels, power or harness objects) in the plan with `TEMPLATE_NOT_BLANK`, instead of copying them into every new
  page.
- `etch sheets`: a book whose sheet symbols have no sheet entries now compiles as a hierarchy. Altium's Automatic
  net identifier scope compiles such a project flat, so child-sheet parts lost their sheet path and the netlist check
  failed; a new book now gets the Hierarchical scope (recorded and read back after the reopen), and an existing
  project in another scope is refused in the plan with `BOOK_HIERARCHY_COMPILES_FLAT`.
- Sheet book netlist check: unconnected pins (one-pin nets with Altium auto names) need not be listed in
  `expected_netlist` (they are reported in `unlisted_single_pin_nets`); a multi-part pin may be listed without its
  part suffix (`U1.B1`); a pin Altium lists twice under the same net name counts once.
- `etch sheets apply --allow-warning KIND` (`allowed_compile_warnings`): a per-book list of compile warning kinds
  that do not block the apply (errors never); the receipt records it. `PROJECT_COMPILE_DIAGNOSTICS` now names the
  blocking kinds, and compile violation rows carry `error_kind_name`.
- `pcb.routing.topology.apply` refuses a track whose two ends land on the same native coordinate before anything is
  written (`ZERO_LENGTH_TRACK`, with the route ids). Altium does not save such a track, so the apply used to roll back
  after the save with `ROUTING_READBACK_MISMATCH`.
- `pcb.panel.plan` reports `expected_sha256` (the file hash, or `absent` with `creates_document: true` when apply will
  create the panel document); the refusal for a wrong hash on a missing panel says what to pass.
- Object records (`pcb.query` and the other C6 reads, schema 1.2.0): a PCB child (pad, body, text) reports
  `owner.physical_designator`, the owner's annotated designator (for example `R4_CHB` on a multi-channel board);
  `owner.designator` stays the source designator.
- `design.draftsman.drawing.plan` returns `plan_hash` (the value apply takes as `expected_plan_hash`), like the other
  plan/apply pairs; `content_hash` stays.
- `design.pcb.apply` layer stacks: `LAYER_ROLE_MISMATCH` names the expected role (`internal-plane` for
  `eV6_InternalPlane1..16`, else `signal`) and the `plane_net_address` rule; a lossy re-export caused by a plane net
  without an address carries a hint. MANAGED-API has an example for a layer-count change.
- A connectivity operation for differential pairs points to `pcb.diff_pairs.plan/apply`.
- `pcb.planes.apply` sets the net of a split-plane region (`split_region_nets: [{layer, at_nm, net_name}]`). Altium
  derives split planes from split lines on the plane layer and rebuilds them on open, so a directly written split plane
  was lost on save; `split_planes` is now refused before writing (`SPLIT_PLANE_NEEDS_SPLIT_LINES`) with the native
  route: draw the split lines with `pcb.routing.topology.apply`, then set the region net.
- `design.pcb.plan` blocks a change of a dielectric's `loss_tangent_ppb`: Altium keeps the old value after the
  setter, so the apply could only roll back. The writer also checks the value in memory (`LOSS_TANGENT_NOT_WRITABLE`).
- IPC batch footprints: `DepopulateBalls`/`RepopulateBalls` on a BGA/LGA row need `MatrixType` `SD` (Altium's
  generator ignores them for a full matrix and kept the ball), refused at input as `IPC_DEPOPULATE_NEEDS_SD_MATRIX`;
  a full matrix whose `PinCount` is not `Nmax` is `IPC_FULL_MATRIX_PIN_COUNT_MISMATCH`. New depopulate canary.

### Fixed

- A document whose file was deleted on disk (`STALE_OPEN_DOCUMENTS`) no longer blocks the way out: `system.ping`,
  `workspace.inspect`, `workspace.close_document` and `workspace.close_documents` still run (the preflight lists it
  under `notices`), and a path-less `workspace.close_documents` also closes such documents (`stale_count`). Before,
  only an Altium restart cleared it. A stale document with unsaved edits is never closed, also not with
  `force_modified` (its open copy is the only one): it is listed under `skipped_stale_modified` with the reason.
- `pcb.components.validate_placement` (and the `pcb-state` self test) left the board it opened open and marked
  modified after its DRC, and the open document then blocked every later job until Altium restarted. Net and
  differential-pair extents, which Altium computes on demand, no longer count as a design change for the
  modified-flag restore; a board the action opened itself is closed without saving when the restore still
  refuses and the file is unchanged. The reply reports the outcome in `modified_flag`. Missing required fields are
  now refused before the board is opened, and a board the action opened is closed without saving when the action
  fails and the file is unchanged.
- SchLib apply accepted footprint model names only without `/` (`RB8/3.5` is a valid Altium footprint name; the
  name is a record value in the SchLib, not a storage key), refused zero-size ellipses that Altium's own symbols
  contain, wrote unnamed pins as `0`, and treated an empty symbol description read back as unset as a mismatch.
- Library apply: a rounded-rectangle pad declared in Simple mode (pad_mode 0, as Altium's footprint wizard writes it; or no pad_mode with identical top, mid and bottom layers) stays Simple after the corner radius is written; a through-hole pad with different layer sizes keeps its stack, so the readback matches and the apply no longer rolls back. Profile pad rounding of chip, SON/QFN and leaded footprints converges.
- `pcb.connectivity.inspect`, `pcb.drc` and `pcb.components.validate_placement` leave Altium's modified flag as they found it: a flag one of them set on an open, previously unmodified document is cleared only when the file on disk is unchanged and an in-memory fingerprint is unchanged (per object: kind, id, layer, net, bounds; text strings, designator and comment, rule name, scopes and descriptor; schematic text and parameter values). Reported under `resource_actuals.read_only_modified_flags`; nothing is saved. Other reads keep the flag. An edit outside those fields is not detected.
- A read action whose declared input file or folder is missing returns `FILE_NOT_FOUND` (404) naming the path instead of `ALTIUM_OPERATION_FAILED`; any other missing file keeps the action's own error.
- `pcb.groups.apply` re-places the moved parts' designators with the silkscreen auto placer (`designators`: `auto` by default, or `keep`), keeping each designator's text height and stroke (a size outside the placer's range is clamped and listed in `size_changes`), so grouped parts no longer leave overlapping designator text; its DRC summaries count silk-to-silk and silk-to-solder-mask rows (`silk_rows`). `pcb.groups.plan` lists only parts whose pose changes, and an apply with nothing to move returns `no-op` without saving.
- `pcb.routing.process.apply` selects and restores by UniqueId instead of holding primitive references across the
  router command (gloss and retrace replace the selected tracks).
- An `additionalWorkRoots` entry in server.json that is not a plain folder inside the instance's `allowedRoots` no
  longer makes the whole configuration invalid (which refused every request with 503). The entry is ignored and never
  granted, the plugin starts with the remaining roots, `server-config-ignored-work-roots.txt` names each ignored entry,
  `/v1/health` reports their number as `config.ignored_work_roots`, and `etch doctor` warns about them.
- `etch dev install` writes the client's staged `additionalWorkRoots` into an instance's server.json only where that
  instance's `allowedRoots` contain them; other entries are dropped and listed in the install result
  (`set-server-json-keys.ps1` reports them as `dropped_work_roots`). The other staged keys still reach every instance.
- `etch dev install` no longer returns an error after a successful install when the host does not trust its own
  renewed listener certificate: the final health probe trusts exactly the certificate the HTTPS listener has bound for
  the target address and port, and refuses any other.
- `pcb.export` through an OutJob (gerber, nc-drill, odb++ and other OutJob formats) without a `variant_name` failed with
  `INVALID_FIELD_TYPE` because a null variant was forwarded to `outjob.run`; it is now forwarded only when given.
- `cam.verify.inspect`, `cam.verify.capture` and `cam.verify.dialog_probe` refuse an Altium design document
  (PcbDoc, SchDoc, project, library, OutJob, Draftsman and multi-board files) with `CAM_INPUT_KIND_UNSUPPORTED` before
  opening anything. A PcbDoc opened as a CAM file used to hold the host queue for minutes in the CAM dialog wait.
- `library.schema.plan` accepts the bundle `library.refresh` has just written: library bundles and library state are
  checked (and their migrated output stamped) on the provider hash basis they are written with, instead of the
  component/symbol/release IR basis, which refused every fresh bundle as `STALE_CONTENT_HASH`. As with
  `library.refresh`, that basis leaves out `model_path`, `native_path`, `raw_sha256`, `model_checksum`,
  `model_asset_sha256`, `unique_id` and the order of resources, by design. A document that is not
  library IR is still refused with the same code; the error now names `schema.migration.preview` as its route.
- `schematic.topology.inspect` and `project.snapshot` work on projects whose sheets show the current time in a free
  text string (such as Altium's SpiritLevel example): the compile-transient check allows only that clock text to
  change (12- or 24-hour clock), as it already did for parameters. `project.snapshot` now compiles through the same
  guarded route as the topology read, so the sheets it opens are leased and cleaned up instead of failing the
  lifecycle check. It now loads and declares every sheet of the project, so each sheet path must be inside the allowed
  roots; the `violation_count` of a `PROJECT_COMPILE_FAILED` refusal comes from that compile. The snapshot schema is
  now 1.2.0 (it adds `harness_documents`); `project.semantic_diff` reads 1.1.0 and 1.2.0 snapshots.
- `vcs.refs` `tag.create` works on a repository made by `vcs.initialize`: without a `message` it creates a
  lightweight tag, which needs no Git identity; with a `message` it creates an annotated tag as before. The plan
  records `tag_kind`, and the identity refusal names the lightweight route.
- `harness.inspect` (and the harness block of the snapshot and topology reads) lists the project's Harness Design
  documents (wiring diagrams, layout drawings) as `harness_documents`; before, a project holding one read as having
  0 documents.
- `altium.settings.backup_probe` reports a top-level `outcome` (`file-written` / `no-file-written`) and no longer
  leaves an empty folder behind; its description says it is a diagnostic probe, not a backup (Altium 26.12 writes no
  file through this call; use `settings.export`).
- The dialog monitor could stop with a regex timeout on a large dialog before it recorded the dialog. Text rules are
  now compiled once, run in linear time on bounded input, and a deny rule that cannot finish counts as a match.
- `pcb.routing.process.apply`: the DRC delta compared Altium's renumbered violation names; it now compares rule and
  descriptor (unrouted connections counted per net). A failure while the document is being torn down no longer skips
  the rollback.
- `pcb.routing.topology.apply` and `pcb.teardrops.apply` no longer refuse large batches with
  `DUPLICATE_ROUTE_OWNERSHIP` when two ids hash to the same 16-bit ownership item (about 170 routes per prefix):
  ids are allocated in ordinal order and a taken item moves to the next free one, so thousands of routes per prefix
  get distinct ownership indices. Ids without a collision keep the index they always had, so existing tags stay
  readable. A repeated id is still refused.
- `etch cam compare` recognises Altium's negative plane Gerbers (`G04 #@! TF.FilePolarity,Negative`, no `%IPNEG%`) and
  names them among the indeterminate reasons. Negative planes are still not modelled, so a board with internal planes
  reports its plane-layer islands as differences.
- `outjob.run` accepts the zero-byte files Altium's ODB++ generator writes by design (empty entity files inside the
  `odb` tree and its `*_netlist.rep` report) instead of failing the run with `ZERO_BYTE_OUTPUT`.

### Known issues

- The direct-placement route plan (`etch pcb route plan`) may not see copper keepouts, so a planned path can cross
  one. `etch pcb route apply` still reports such crossings in its post-apply DRC delta; check that delta before
  keeping a batch.
- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.

## 1.8.3 - 2026-12-07

### Added

- Added `altium.settings.census`: a read-only, build-stamped census of the Altium preference surface (all Advanced Settings names behind a fail-closed deny filter, typed PCB/schematic preference getter/setter pairs, options-manager key names).
- Added `altium.settings.backup_probe` (diagnostic): probes Altium's own preference save/load; on 26.12 it writes no file yet.
- Added the `settings.*` family: `settings.inspect` (values with risk, tier and effect), `settings.plan` (hash-bound), `settings.apply` (typed backup of every reviewed key, expected-value write, readback, full rollback, receipt; R2 items need an operator approval, restart-effect items need `accept_restart`), `settings.restore` (from a receipt), and `settings.export`/`settings.import` (a portable profile; import only plans). Project and document settings route to their typed writers. `altium.settings.get/apply` stay as aliases.
- The reviewed preference catalogue now covers every non-denied scalar Advanced Setting (295), every typed PCB editor scalar pair including the colours (97) and the schematic preferences (58); interactive-routing state is classified as state, not a preference. Three more Advanced Settings are denied (remote debugging, exception reporting).
- `altium.settings.apply` accepts `allow_other_altium` and reports other running Altium processes; `UI.UseActiveBar` is now a reviewed Advanced Setting (setting it to false hides the schematic Active Bar that blocked highlight captures).
- Dialog identity for WinForms windows (for example Altium's KiCad Import Wizard): a window class drops its per-process
  suffix (`WindowsForms10.Window.8.app.0.<hash>_r<n>_ad<n>` becomes `WindowsForms10.Window.8.app`), the designer control
  names become the stable names, control ids (window handles) are left out, and a declared WinForms window is matched
  only after two captures at least 250 ms apart have the same structure (at most 3 s). A declared control's class may be
  given without the suffix. Every other window is recognised exactly as before. Nothing new is admitted: each window
  still needs its own audited profile.

- `etch dev reload` auto-recycle: on a dev install (`developmentWorkerReload: true`), a reload that finds the worker
  reload budget exhausted asks the instance's watchdog for a planned recycle (only once Altium is idle; not counted as
  an unexpected exit), waits until the new X2 reports the staged worker hash and writes an
  `org.etch.worker-auto-recycle` receipt; the command reports `status: recycled`. `-NoAutoRecycle` opts out. Release
  installs never auto-recycle.

- `scripts/make_altium_compat_list.py --proven harness-multiboard,draftsman`: families the maintainers proved by hand on
  the release build join its maintainer-list entry, which records the routes and the documented limits under
  `hand_proven` (`etch_upgrade_families.MAINTAINER_PROVEN`). Draftsman covers `design.draftsman.drawing.plan`, `.apply`
  and `.export`, with these limits: generated tables only on the first sheet, a new fabrication view draws only the
  board outline, Altium prints the drill table's Plated column with fixed Russian yes/no words, and there is no title
  block or sheet template.
- `etch ask`: declarative, read-only questions over the compiled design: unconnected and single-pin nets, the
  unconnected pins of a part, nets with more than one driver (Output/IO/OpenCollector/Power pins), every pin on a
  net with its part, value and electrical type, power rails, diff pairs, net and component classes, parts by
  kind/parameter/footprint, the effect of a variant (Not Fitted parts, alternates) and nets that cross sheets.
  It supports filters, field selection, `--group-by` (a part inventory) and a row limit with a refine hint.
  It has no code path. MCP tool `etch_ask`, allowed in read-only mode.
- `etch summary`: one-call overview (sheet hierarchy, counts, part-kind histogram with reasons, rails, classes,
  pairs, variants, parameter names, compile state when the export carries it, ERC configuration counts). MCP tool
  `etch_summary`.
- `etch erc-config`: the project's ERC configuration (each violation type's level, the disabled ones, the connection
  matrix and its reporting cells) through the native project options; read-only, no compile. MCP tool
  `etch_erc_config`.
- Design export 1.6.0: pins carry their electrical type (`pin_types`), and the export carries schematic
  differential pairs, per-variant variations, the sheet hierarchy and the compile state when Altium reports them
  (`schematic.connectivity.inspect` pins `electrical` and `differential_pairs`, `variant.inspect` `variations`,
  and `sheet_hierarchy`).
- `project.import`: another tool's design becomes a new Altium project through Altium's ImporterManager controller
  (create importer file, analyze, import with the importer's default options), with no wizard or options dialog.
  Output only into a new or empty candidate folder; the project is saved, reloaded and its documents listed with
  hashes; the import log comes back in the result. EAGLE is live-proven; KiCad (its controller makes no importer
  file outside the wizard), PADS and OrCAD are refused with the reason. The Import Wizard building blocks never
  answer a message box: any "Confirm" or other window that appears while the wizard runs is closed unpressed, the
  wizard is cancelled and the step fails. The importer row is chosen with the tree list's own mouse input and read
  back as the one selected row before Next.
- `pcb.dfm_fix.plan` / `pcb.dfm_fix.apply`: opt-in DFM copper fixes for the safe cases. The plan lists each finding
  from the board's own rules with its object, before/after and why it is safe: a via annular ring below the minimum
  grows the via land, an acute angle between two tracks is mitred with a chamfer track. A fix that could create a new
  clearance, angle, ring, via-size, short or open problem on the planned geometry is refused and reported instead;
  footprint pads are reported only. Apply runs only with `allow_copper_changes: true` and the reviewed file and plan
  hashes, checks the new copper with Altium's clearance rule before saving, and re-plans after save/reopen (fixed
  findings gone, nothing new), else restores the backup.
- `etch render` highlight focus for documents: `--highlight-part` (InComponent), `--net-class` (InNetClass),
  `--component-class` (InComponentClass) and `--query` (any Altium query) become one Altium highlight, terms joined
  with `Or`, shown with Altium's own method `--highlight-mode dim|filter|dim-thicken|graph-thicken` (default dim:
  the focus stands out, the rest dimmed). `--net` alone keeps the net-color highlight and joins the query as
  `InNet(...)` when combined. A SchDoc takes `--query` (schematic query, filter highlight). Names with spaces are
  quoted; a name containing a quote is refused. The MCP `etch_render` tool takes the same fields.
- IBIS model assignment: `schematic.component_links.{inspect,plan,apply}` read and write a placed part's
  signal-integrity model (`si_model`: one current `SI` implementation linking the IBIS `[Component]` and the IBIS
  file relative to the SchDoc; `null` removes it). Plans now leave out operations that already match (listed in
  `unchanged`), so a second plan is empty and an apply with nothing to change does not save. New host-free verb
  `etch ibis-check` checks an IBIS file's components, models and pin table against a symbol's pins.
- `vcs.refs.plan` / `vcs.refs.apply`: Git branches (create, switch, delete), annotated tags (create, delete),
  fetch and fast-forward-only pull for a project's working copy, hash-bound with typed refusals (dirty tree,
  unsaved documents, a change to the open project file, unmerged branch, existing ref, diverged branch). Switch and
  pull close and reopen only the changed open documents. Runs the installed Git non-interactively with credentials
  redacted; push stays on the guarded native route. `vcs.inspect` adds a read-only `git_refs` block (branches,
  tags, remotes, upstream, ahead/behind).
- Git is the second named exception to the plugin's no-process rule, next to dialog recovery: one launcher starts only
  `git.exe` with fixed argument lists from the ref core, no shell, non-interactive, credentials redacted, allow-listed
  subcommands; push, other executables and helper-program options are refused before a process starts.
- `etch diff --review DIR`: one review artifact for two revisions of a board: `review.html` + `review.json` +
  Altium renders (2D with the changed parts and nets highlighted by Altium's own dim highlight, the Bottom Layer,
  3D isometric) of both boards, the semantic diff summary, the copper route delta and the DRC delta from Altium's
  batch DRC. Deterministic file names, no host or local paths, six PNGs at most. `etch diff --against OTHER.PrjPcb`
  compares two projects (for example a copy with a planned change) instead of git revisions.
- `pcb.rules.apply` writes the manufacturing (DFM) rules Minimum Annular Ring (`minimum-annular-ring`), Hole To Hole
  Clearance (`hole-to-hole-clearance`), Net Antennae (`net-antennae`) and Acute Angle (`acute-angle`, the acid-trap
  check) through Altium's typed rule objects: add, edit in place, remove, close/reopen readback and `batch_check`, the
  same as the other kinds. `etch board pull`/`apply` carry them, and a re-plan after apply is empty. They report through
  DRC; copper changes only through the opt-in `pcb.dfm_fix` actions. Board Outline Clearance stays read-only (no public setter).
- `etch reuse capture|plan|apply`: reusable design blocks as etch-owned files. `capture` reads one sheet-book page and the
  source board (read-only) into a sealed block: the page, its sheet symbol and netlist slice, the parts relative to an
  anchor part, and the block's own copper (copper that leaves the block is cut at the last block pad it passes; stubs
  that end in nothing are dropped). `plan` places it once per instance: its own child sheet and sheet symbol (with net
  labels and optional No ERC markers), next free designators (an instance already in the book keeps its own), a net
  map, and a `pcb.room.apply` plan (anchor position, 0/90/180/270 rotation, copper). Each instance uses the component
  class the ECO made for its child sheet, and an ECO room of that class is moved onto the placed parts, so a later ECO
  shows no extra classes and DRC no Room Definition rows; only an instance without a sheet class gets a `BLK_<instance>`
  class.
  Overlaps on the sheet or the board are conflicts. `apply` runs the sheet book (bound to the project's managed state),
  the ECO, the room apply, a repour, `pcb.room.verify` and a silkscreen pass that puts the new designators where the
  source had them; a second plan is empty. A project file changed since the book's last apply stops the apply
  (`REUSE_PROJECT_ACCEPT_REQUIRED`) and names the person-only project-file accept; the apply never runs it. The ECO
  compiles with every sheet loaded, so two new instances in one apply both reach the board. No new host action.
- ECO (`pcb.eco.plan`, `pcb.eco_from_schematic`, `pcb.eco.preview`, `design.sync.check`): the compile loads every
  schematic sheet of the project first and closes again only the sheets it loaded. A project that is not open could
  compile against a stale view of a sheet that was not loaded (seen with two child sheets added from one template in
  one apply), and the ECO then planned to remove that sheet's parts from the board.
- ActiveBOM document data: `bom.activebom.inspect`, `bom.activebom.plan` and `bom.activebom.apply` read and write a
  BomDoc through Altium's typed BOM manager: custom columns, per-line custom column values and line numbers from a
  desired state. The plan is bound to the BomDoc bytes; apply backs up, saves, reopens, reads back and rolls back on
  any difference, and a second plan is empty. Inspect lists every BOM line with its part choices and parameters and
  can write the BomDoc's own CSV export with the custom columns. Supplier data is never requested.
- Via stitching and shielding from a spec: `etch pcb stitch plan|apply|remove`. A deterministic planner puts a GND
  (or any net) via grid or staggered grid over the net's pours, a named polygon, a polygon or the board, and rows of
  shielding vias along a signal net's tracks, keeping every via clear of other-net copper (the board's clearance
  rule), pads, keepouts, component bounds and the board edge, and only where the via lands in its own net's poured
  copper on every layer it connects. The plan is hash-bound; apply writes exactly that set as etch-owned vias
  (backup, rollback, save/reopen readback) and repours; a second plan is empty, a re-plan after a pour change only
  adds or removes the difference, and `remove` deletes the whole group. The plan warns when vias connect to pours
  with thermal reliefs. No new host action.
- `pcb.rules.apply` takes `batch_check` (rule kinds that must be in the board's batch DRC set, add-only, read back
  after reopen). The demo board puts Component Clearance into its batch set, so a 3D collision shows as a DRC
  violation in Altium's view and in `render.document drc`.
- `etch cam compare PCB [--fab DIR] [--ipc356 FILE]`: read-only netlist compare of copper against the board's
  pads (or an IPC-D-356 file). Copper is the fab package (RS-274X Gerber copper + Excellon NC drill, clear polarity
  honoured) or the board's copper database; the result lists opens (pad groups, nearest pads, closest copper
  approach), shorts (nets, pads and where their copper touches), pads without copper and floating copper islands,
  deterministic, with input files named by base name and SHA-256 only. Exit 0 match, 1 differences,
  3 indeterminate. Client side only (one `pcb.copper.inspect` read); no new host action.
- Multi-channel design (preview): `schematic.channels.inspect` compiles a project and reads back its repeated sheet
  symbols, the Multi-Channel naming options and the compiled channels (physical designators per channel);
  `schematic.channels.plan/apply` set `Repeat(name,first,last)` on a sheet symbol and the channel naming options
  (room naming style, designator format, room level separator) with a hash-bound plan, empty second plan and
  rollback. `desired.rooms` turns a repeated sheet's component classes and rooms per channel on or off (Class
  Generation), so the next ECO adds a room per channel. A Repeat change refuses while project documents are open
  (`CHANNELS_PROJECT_DOCUMENTS_OPEN`). Proven on Altium 26.12, with a two-sheet demo book in `examples/demo-channels`.

- Harness wiring diagram content: `harness.wiring.apply` writes harness connectors with pins and pin-to-pin
  wires into a `*.WirDoc` through the typed schematic SDK (hash-bound, backup and rollback, idempotent by
  stable ids, Altium's own wire-to-pin connectivity read back after reopen). `harness.document.inspect` now
  returns the document content (connectors, pins, wires and their connected pins, splices, cables, bundles,
  connection points). `etch_for_altium.harness_wiring.plan_from_harnesses` plans the cable between two boards
  from their harness definitions or harness connectors. `render.document` renders WirDoc and LdrDoc sheets.
- Release bundle: `project.package.apply` zips a saved project (project file, documents and project libraries
  from Altium's project model, plus the outputs of an earlier fabrication run if given) with a deterministic,
  hash-checked `manifest.json`; `project.package.unpack` verifies a bundle and unpacks it into an empty work
  folder, refusing entries that leave it. Altium's Project Packager is a wizard dialog, so etch builds the
  bundle itself.
- Draftsman drawings from a small desired spec: `design.draftsman.drawing.plan` and `design.draftsman.drawing.apply`
  create and bind a PcbDwf and add assembly and fabrication views, a BOM table, notes, a drill table, a drill view and
  a layer-stack legend through typed calls to the public Draftsman document model, without focus and without template
  items. The plan is bound to the spec and the file hash; apply keeps a byte backup, saves, reopens, reads back and
  needs an empty second plan, else it restores the file. New items get the style state Altium's own placement gives
  them (line styles, scale, component display defaults, note width, measured view frames), so a full assembly or
  fabrication drawing applies without Altium dialogs. Generated tables (BOM, drill table, layer-stack legend) are
  accepted on the first sheet only (`DRAFTSMAN_TABLE_FIRST_SHEET_ONLY`). Notes take `width_mm`.
- `design.draftsman.drawing.export` writes all sheets of a saved Draftsman drawing to one PDF through the typed silent
  PDF export, without dialogs and without changing the drawing.
- Enclosure bodies for clearance checks: `pcb.enclosure.plan` and `pcb.enclosure.apply` place an enclosure STEP
  model on a board as an etch-owned free 3D body (identifier `enclosure:<id>`; position in nanometres from the
  board origin, model rotation, z, standoff, layer, opacity). The model loads headless through the body model
  factory and is embedded in the board; the STEP must sit in the board's folder. The plan is bound to the board
  hash and the model checksum, an unchanged board plans empty, an empty list removes the bodies, and apply keeps a
  backup, rolls back on failure and re-plans empty after a forced close and reopen. `pcb.collision.check
  include_free_bodies: true` adds part-versus-body pairs and names the colliding parts in
  `free_body_collisions` (collision check record 1.1.0). `scripts/generate_demo_enclosure.py` writes a demo
  enclosure for the demo board with one deliberate intrusion.

- Differential pairs from nets: `pcb.diff_pairs.plan` / `pcb.diff_pairs.apply` create, rename, re-pole and delete
  native differential pairs from suffix patterns (`_P/_N`, `+/-`, `_DP/_DN` or any pair of suffixes) and explicit net
  pairs, with one optional differential-pair class. The plan also lists look-alike nets that no pair covers, single
  legs, and each pair's dominant Differential Pairs Routing rule with findings (missing, board-wide default only,
  disabled, not driven by a differential impedance profile). Apply is hash-bound, saves, reopens and re-plans to
  empty, and restores the file on any mismatch.
- `fpga.pins.compare` (read-only): checks a vendor FPGA pin-constraint file (XDC, PDC, Gowin CST or Lattice LPF)
  against the FPGA part's pins and nets in the compiled schematic. It lists mismatched pins (a swapped pair points
  at each other), pins only in the file, signal pins the file does not assign, and pins assigned twice. Bus ports
  `name[n]` map to the bus-member net `nameN`; names compare case-insensitively; `net_map` covers renamed ports.
- `pcb.placement.plan`: read-only placement proposal for named components or a room's members, inside the room or
  a rectangle. Courtyards (courtyard layer, else pads and bodies plus the courtyard margin) never overlap, parts stay
  inside the room and the board and off keepouts, origins snap to the grid, connected parts stay close, decoupling
  capacitors go next to their IC's supply pin and locked parts never move. The result lists pose edits for
  `design.pcb.plan`/`design.pcb.apply` (`placement_moves.apply_placement_moves` writes them into a pulled bundle)
  plus a ratsnest score. Planning an applied result again proposes no change. `mode: "native"` scores Altium's own
  Arrange Within Room, run on a scratch copy, for comparison. Connectors (profile prefixes J, P, CN, or the
  `connectors` list) whose body reaches past their pins on one side are placed first, flush on a board edge the room
  reaches (`connector_edge_offset_mm`, default 0) and turned so they open out of the board; when the room reaches no
  board edge the plan reports `connector_not_on_edge` instead of guessing (`connector_placement: "free"` keeps the
  plain room-edge pull).
- Net ties: footprints and symbols carry Altium's component type as `spec.component_kind` in the library IR
  (`net_tie`, `net_tie_bom`, `jumper`, `mechanical`, `graphical`, `standard_no_bom`; `standard` is left out, so
  existing libraries hash and plan as before). `etch pull` reads it, `etch apply` writes it and checks it on
  readback. The design export (1.5.0) carries `component_kind` and `pcb_component_kind` for non-standard parts;
  the net graph, `etch islands` and `etch circuit` treat a part typed Net Tie as a net tie whatever its
  designator. `etch lint` flags footprints whose copper joins pads but are not typed Net Tie, Net Tie
  footprints with no joint, and net-tie symbols without the type.
- `pcb.panel.inspect` / `pcb.panel.plan` / `pcb.panel.apply`: fabrication panels as Altium's own embedded board
  array: N x M boards with V-score lines or routed slots with breakaway tabs, rails, fiducials and tooling holes;
  the panel PcbDoc is created and added to the project, and a second plan finds nothing to change. The plan reports
  parts that cross the board outline into a neighbouring board, a rail or out of the panel (`part_overhang`), and
  suggests a routed layout that clears them.
- `outjob.outputs.plan` / `outjob.outputs.apply`: `outputs[].source` picks the PcbDoc of a PCB output in a project
  with more than one board (for example a board and its panel).
- `pcb.silkscreen.plan/apply` `auto`: collision-free designator placement on the overlay of each component's side.
  Profile constants (`board.designator`): text size and stroke, rotations and a fixed position order outside the
  courtyard, a body-centre fallback for dense parts, and silk-to-silk, silk-to-mask and board-edge gaps raised to the
  board's silk rules. Parts without a clear place are reported, never overlapped. The plan lints the current and the
  planned designators with Altium's rule names (`Silk To Solder Mask Clearance`, `Silk To Silk Clearance`). Apply
  measures the texts at the profile size, re-plans after save/reopen and fails on any move or lint row.
  The result is deterministic: a second plan is all `noop`.
- Length tuning: `pcb.routing.tuning.plan` and `pcb.routing.tuning.apply` bring a routed net to a target length,
  match it to another net, or match a differential pair's legs within a tolerance. The plan fits a mitred
  accordion into a straight track of the net, keeping the clearance rule from other copper, keepouts and the
  board outline. Apply writes it as plain tracks, repours, saves, reopens, reads Altium's routed length back,
  re-plans and compares a DRC before and after. If anything does not match, it restores the file. A second
  call re-tunes or removes the same accordion.

- Constraint Manager: etch now tells classic design rules and the Constraint Manager apart. `pcb.inspect` and
  `pcb.board_setup.inspect` report the board's `rule_system`. The new read-only `pcb.constraints.inspect` reports
  the board's and the project's rule system, the board's constraint data and the project's constraint sets,
  classes and constraints. The classic rule writers (`pcb.rules.apply`, `pcb.routing.constraints.apply`,
  `pcb.rules.import`, `pcb.rules.export`, and `design.pcb.apply` when it writes rules) refuse a Constraint Manager
  board with `PCB_RULE_SYSTEM_CONSTRAINT_MANAGER` and leave it unchanged. The new
  `project.constraint_manager.migrate` runs Altium's own one-way project migration only with
  `confirm_migration: true` and a matching project hash, with a backup and readback. etch never switches a
  project or board on its own, and new projects stay classic.
- Constraint Manager board migration: `project.constraint_manager.migrate` takes `scope: "board"` (`path`,
  `project_path`, `expected_sha256` of the PcbDoc, `confirm_migration: true`) and moves one board of a Constraint
  Manager project to the Constraint Manager through Altium's own Constraint Manager commands (open the board's
  Constraint Manager, save it). Candidate targets only; any dialog fails the action; the project folder is backed
  up, the board is read back from a fresh open (Constraint Manager, constraint data, the same rules as before) and
  the folder is restored on any mismatch. A second call on a migrated board changes nothing. The Constraint
  Manager document closes through its own File » Close command before the board closes.
- Dialog-policy registry: Altium 26.12's own error after a board's Constraint Manager document closes ("The given
  key 'Advanced' was not present in the dictionary.") is an operator-approved, exact-fingerprint entry. Only the
  board migration admits it, only after the Constraint Manager document starts closing, and presses only Close;
  the result reports it in `dialog_absorbed` and success still requires the full fresh-open readback.

### Changed

- Blocking dialogs: the CLI and the MCP daily tools now only report a dialog the host latched (it was not admitted
  in its context) and no longer close it on their own. `etch dialog dismiss` closes it by hand;
  `ETCH_AUTO_DISMISS_DIALOGS=1` restores automatic dismissal.
- Worker reload ceiling: `workerReloadBudget` now defaults to 16 and accepts 1..32 (was 1..8). The old limit of eight
  was never a native limit: a live run held 46 retained worker generations with compile, inspect, render, native
  write and doctor jobs between reloads, without a fault. A reload with any generation retained is also refused
  (`WORKER_RESTART_REQUIRED`, `details.reason: memory-ceiling`) while X2 is over `lifecycleMemoryCeilingBytes`.

- Default designator prefixes follow the part class (drawing profile etch-default 1.2.0): connectors use `X`
  (was `J`/`P`/`CN`), LEDs `LED` (not `D`), crystals and oscillators `Y` (never `QZ`); mounting holes `BH`, single-pin
  test electrodes `TE`, transformers `T` and ferrite beads `FB` are approved defaults. The symbol lint and the component
  IR check warn on another prefix and name the profile key; a project profile may keep its own prefixes. Existing
  designs are not renamed. The demo board and the connector golden fixture use `X1`-`X3` and `LED1`.

- Bootstrap pins are supplies: `BST`/`BTST` of any electrical type, and `BOOT` when Power or Passive (an MCU `BOOT0`
  strap input stays a signal), belong on the left edge (`symbol.pin_semantics.bootstrap_pins`; a house profile may
  give them another role).
- No via-mask seed library is built in or read any more: the worker always makes the seed in memory, and an Altium
  that refuses it answers `PROVIDER_VIA_SEED_SYNTHESIS_FAILED`.
- Builds: the Altium reference set also carries `Extensions\Draftsman\Altium.Designer.PcbDrawing.dll` from Altium
  26.12.2.9, pinned by sha256 (`etch_product.ALTIUM_DRAFTSMAN_SHA256`). `build-plugin.ps1` passes it to the compiler,
  and `-Release` refuses a set without it or with another file.
- `outjob.activebom.create` and `bom.apply` are promoted to `available`. Both were proven end to end on Altium 26.12
  on a fresh copy of the demo project: the BomDoc is created and attached, a second `bom.apply` of an applied state
  is `unchanged` and saves nothing, and a fresh open stays unmodified. `bom.apply`'s `variant_updates` route stays
  seed-only: outside a `canaries` folder it is now refused before any sheet is written
  (`BOM_VARIANT_UPDATES_CANARY_ONLY`); use `design.variant.plan/apply` for managed variants.
- `pcb.import` with `format` `idf` or `ipc-2581` now refuses before the PcbDoc is opened, focused or backed up, and
  `details.native_route` says which native route Altium 26.12 has (IDF: the "IDF Board" import entry, which needs a
  modal file dialog; IPC-2581: no importer installed). A project format (`kicad`, `eagle`, `orcad`, `pads`, ...) is
  answered with its ImporterManager controller in `details.project_importer`. docs/MANAGED-API.md has the import route
  table.

- `pcb.connectivity.plan` and `pcb.connectivity.apply` refuse `assign-primitive-net` for a pad that still has copper
  on its old net touching it (tracks, arcs, vias, fills, regions or pour pieces): moving it would short the two nets,
  and the copper would stay on the old net. The refusal is `CONNECTIVITY_PRIMITIVE_HAS_ROUTED_COPPER` (422), raised
  before anything is written. Its details give the pad, the old and new nets, and the touching copper (count, count
  per kind, layers, unique ids), with a hint to re-net or remove that copper first. Copper re-netted earlier in the
  same job does not count. Pads without copper on their old net can still be re-assigned.
- The bundled maintainer known-good list is serial 6 (the signed list published with 1.8.3).

### Fixed

- `project.constraint_manager.migrate` (board scope) in a release install: the check of Altium's 'Advanced' error
  dialog reads the installed dialog-policy registry next to the host plugin. The worker runs from its shadow copy,
  which holds no registry, so every admitted dialog failed with `CONSTRAINT_DIALOG_POLICY_MISSING` and the migration
  rolled back. A missing registry still fails closed.
- The same migration also admits that error in its crash-report form (only button "Send and Close"): exact recorded
  fingerprint, same scope, closed with `WM_CLOSE` to the window; the Send button is never pressed.
- A post-job check failure no longer hides what a writing action did. When the document lifecycle check (for
  example an Altium error dialog during the job) or the native Messages check failed after the action had returned,
  the job reported only that error, while the files on disk were already changed and the action's receipt, journal
  and verification were lost. The job still fails (never success), and its error now says
  `action_outcome: committed_unverified`, keeps the action's own result (or its job result file), lists the receipt
  and journal paths it names and every declared target file with its change and SHA-256, and reports the rollback
  decision: never automatic; use the action's own rollback with the named journal, or revert through version
  control. `NATIVE_MESSAGES_ERROR` no longer claims `result_preserved: true` for a result it dropped. Read-only
  actions are unchanged.
- `etch sheets apply`: a new hierarchical book now compiles the same way for every later read. The project file the
  scaffold seeds only lists the documents; Altium's shown compile resolved the child sheet from it, but its background
  project load (used by export, check and the other read actions) reported "Missing child-sheet", unmatched sheet
  entries and no cross-sheet nets. The apply now lets Altium save the project after the netlist check.
- `etch sheets` refuses a sheet template whose snap grid does not divide 100 mil (for example a metric ISO template)
  in the plan, with `TEMPLATE_GRID_INCOMPATIBLE`, instead of rolling back after the whole apply with "Off grid"
  errors.
- A rolled-back book apply writes its journal beside the receipt (`*.rolled-back-<UTC>.json`, path in
  `rolled_back_receipt_path`), so a retry in the same folder no longer stops with `BOOK_RECEIPT_EXISTS` and nothing at
  the receipt path claims an apply that was undone.
- `etch sheets apply` names each apply receipt with its UTC time, so applying the same book again (an incremental
  apply) no longer stops with `BOOK_RECEIPT_EXISTS` at the fixed receipt path.
- SchDoc canvas captures (whole sheet, and the baseline, highlight and restored frames of a SchDoc highlight) wait for
  the editor layout to settle after the capture panels hide, then fit the whole sheet to the canvas, so the frame no
  longer catches a half-moved canvas or a sheet cut off at the left and right. The PNG keeps the canvas's aspect ratio
  (no black side bands). A `RENDER_CANVAS_OBSCURED` refusal now names what covered or clipped the canvas (window
  class, owner, screen rect, or the crop against the visible client area), and `etch render` keeps the host's error
  code and details in `manifest.json`.
- The symbol lint reads `part_data.regulator_channel_groups`: on a regulator the profile names (key = the symbol name
  or one of its tokens, for example `RK806` for `U-RK806-1`), a channel's input rail next to its output (`VCC11` /
  `PLDO1`) and channels of one family (`PLDO2` / `PLDO3`) are one source group, not separate rails that need an empty
  row. A signal next to a channel is still found.
- A highlighted SchDoc render (`etch render <SchDoc> --query ...`) looks for Altium's own View -> Toolbars -> Active Bar
  entry (read at runtime through the GUI manager) and, when the entry exists, hides the Schematic editor's Active Bar for
  its captures and always toggles it back, verified by readback; an unproven restore fails
  `ACTIVE_BAR_RESTORE_UNPROVEN`. The capture, and a `RENDER_CANVAS_OBSCURED` refusal, carry an `active_bar` receipt
  (route, menu entries seen, state before, hidden, restored, the `UI.UseActiveBar` advanced setting).
- `design.pcb.apply`: a keepout or polygon whose desired `layer_name` spells the layer differently from Altium
  (`Keep Out Layer`, `Multi Layer`) no longer shows as a change. The board plan, and with it the convergence check
  after apply (second plan empty), compares layer names by the same spelling rule the writers use (spaces and `-`
  ignored, case-insensitive); before, the apply wrote the right layer and then failed `DESIGN_CONVERGENCE_FAILED`.
  Pulled state keeps Altium's spelling.
- `design.pcb.apply`: a desired keepout that omits `layer_id` (optional, deprecated, never used by the writer) or
  carries a stale one no longer shows as a change. The board plan, in both planner copies, ignores a keepout's
  `layer_id` and its derived `layer_kind`; the layer is compared by `layer_name`, so a real layer move is still one
  change. Before, such a keepout failed `DESIGN_CONVERGENCE_FAILED` after apply. Polygons keep comparing `layer_id`.
- `etch render <PcbDoc|PrjPcb> --options '{"views":["isometric"]}'` rendered 2D and dropped the views without a word.
  The views now reach Altium's render (new flag `--views`, same names: 2d, top, bottom, front, back, left, right,
  isometric; it also works for PcbLib renders). Any other `--options` key on a document render is refused with a clear
  error instead of being ignored, as are 3D views combined with `--part`, `--region`, `--violation` or a highlight
  focus, and 3D views on a SchDoc. The MCP `etch_render` tool takes `views` too.
- `etch board pull` writes the mask and silk manufacturing rules (`MinimumSolderMaskSliver`,
  `SilkToSolderMaskClearance`, `SilkToSilkClearance`) under Altium's kind names with readable lengths
  (`min_sliver`, `gap`) like every other rule kind; `etch board apply` reads them back in any spelling.
- `scripts/build_demo_board.py` accepts the completed project file into the sheet book's state after adding the
  PcbDoc and PcbLib, so a later sheet-book plan on the demo no longer reports `PLAN_STALE`.
- `bom.plan` now diffs each update against the saved source component (`changes`, `change_count`), so a second plan
  of an applied state is empty and `bom.apply` of it writes nothing (`status: "unchanged"`). Before, every apply
  re-saved the sheets even when nothing changed. Only sheets with a change are saved.
- Altium 26.12 answers every .NET type test on its objects (`is`, `as`, type patterns) with "yes"; only a later call
  on the wrong kind fails with "Interface not supported". Code that told kinds apart that way now checks Altium's
  object id first (new `AltiumCast` helper): diagnostic resolution of PCB messages, pad/via/polygon lookups in PCB
  construction, split-plane readback, testpoint side of pads, via-template profiles and mirror checks, footprint
  pad state, and the ECO object identity fields (pins, parts, nets). A source test lists every remaining type test
  on an Altium interface with the reason its kind is already fixed (`native/managed-plugin/altium-type-tests.json`).
- `pcb.connectivity.apply` `assign-primitive-net` now keeps the net on a pad that had none. Altium saves a
  primitive's net from the net's member list; setting the net alone left the pad outside every net, so the save
  dropped it and the apply rolled back with `CONNECTIVITY_READBACK_MISMATCH`. The apply now adds the primitive to the
  net, re-analyses the old and new nets before the save (`reanalyzed_nets` in the result) so a fresh open leaves the
  board unmodified, and a readback mismatch reports `expected_net` and `actual_net`.
- A read-only inspection (`etch export`, `etch diff`, `pcb.connectivity.inspect`) right after any
  `pcb.connectivity.apply` or `pcb.component_links.apply` on a board with an unrouted connection failed with
  `READ_ONLY_INSPECTION_MUTATED_FILE`. Altium's connectivity validation turns every unrouted connection into a
  connection-line object, and the save wrote them; on the next open Altium rebuilt them and marked the board
  modified. The apply now re-analyses every net that has a connection line before the save (listed in
  `reanalyzed_nets`), so the next open stays unmodified for every operation kind.
- The same unmodified next open for `pcb.room.apply`, `pcb.cutouts.apply` and `pcb.teardrops.apply` on a board with
  an unrouted connection: they ran the same connectivity validation before their save and left the next read-only
  inspection failing with `READ_ONLY_INSPECTION_MUTATED_FILE`. Every writer that validates connectivity now goes
  through one shared pre-save step that re-analyses the nets with a connection line (listed in `reanalyzed_nets`; new
  in the `pcb.teardrops.apply` result). A source test keeps any other writer from calling the validation directly.
- `pcb.room.apply` and `pcb.cutouts.apply` accepted a layer spelled `Multi Layer` (or `Keep Out Layer`) but compared
  the readback exactly against Altium's `Multi-Layer` and rolled back a correct write with `ROOM_READBACK_MISMATCH`
  (`layer-mismatch`). PCB writers now use one layer-name rule (spaces and `-` ignored, case-insensitive) for the layer
  lookup and for every readback compare (room and cutout geometry, component overlay text, split planes, teardrop
  regions); results keep Altium's spelling.
- `etch outputs --outjob NAME` with a bare file name now always means the project's own OutJob (in the project's
  folder on the host), also for a project given by its host path; before, the name reached the host unchanged and
  resolved against the worker's working directory (`PATH_NOT_ALLOWED`).
- `outjob.outputs.apply` accepts `expected_project_sha256`, `expected_sha256` and `expected_plan_sha256` in both
  printed forms (bare hex or `sha256:` + hex, any case). One shared normalization (`FileSha256.Matches`) now backs
  this check and the library schema and symbol placement hash checks.
- PCB board-state apply: adding, changing or deleting a board keepout now converges. The readback of a keepout the
  apply wrote carried its native identity details (UnionIndex provenance) under `altium.properties`, which the desired
  resource does not have, so the second plan always blocked on the new keepout and the apply rolled back. Keepout
  identity details are provider-owned and no longer count as a change. A keepout that was pulled from the board and
  then changed now reads back under its own address (it used to read back under a new `u-` address). A board keepout
  written by etch now reads back as `managed`, so removing it from the desired state deletes it, also when it is the
  last one; a footprint's own keepouts are never planned for deletion. The keepout writer now touches only the
  keepouts in the plan: board keepouts that the desired state only observes stay as they are (they used to be
  removed without a plan entry).
- PCB board-state apply: a board whose components were moved no longer opens with stale connection lines. Moving a
  component through its X/Y state left its nets' connection lines at the old pad positions, and the save wrote them;
  on every later open the first connectivity refresh rebuilt them and set the document's modified flag, so a
  read-only inspection of the saved board (`etch export`) failed with `READ_ONLY_INSPECTION_MUTATED_FILE`. The apply
  now analyses the nets on the moved components' pads (`IPCB_Board.AnalyzeNet`) before the save and lists them as
  `reanalyzed_nets` in the result and receipt. A board saved by an earlier version is repaired once with
  `pcb.maintenance.run` operation `reanalyze-nets`.
- Room placement and footprint update: `pcb.room.apply` (component placement: move, turn, flip) and
  `pcb.footprints_update.apply` (footprint swap) saved the same stale connection lines, so the next read-only
  inspection of the saved board failed. Both now analyse the nets on the changed components' pads before the save
  and list them as `reanalyzed_nets` in the result. The other PCB write actions do not move components.
- PCB board-state apply: moving a component whose footprint carries its own copper (for example a net-tie joint)
  no longer fails with `UNRELATED_BOARD_CHURN`. Route segments that belong to a footprint are tagged with the
  component's key in the pulled IR (codec 2.5.4), and the retention check counts the moved components' own
  footprint copper as expected (listed as `component_footprint_changes` in the result and receipt); any other
  change outside the plan still fails. The error now names the changed resources and, per resource, the
  changed JSON pointers with before and after values (bounded in size).
- PCB board-state apply: a footprint's own keepouts move with their component too. Pulled keepouts that belong
  to a footprint carry the component's key (`altium.component_key`, codec 2.5.5); the retention check counts a
  moved component's keepouts as expected, also when one comes back under a new address. A change to a board
  keepout during a move still fails with `UNRELATED_BOARD_CHURN`. A keepout apply no longer removes keepouts
  that belong to footprints.
- `etch new` with a host path (`C:\...`) on a Mac or Linux client creates the library on the host only; it no
  longer leaves a local file named after the host path in the working directory.
- PCB connectivity read (`pcb.connectivity.inspect`, the PCB scopes of `etch export`): after an in-memory
  connectivity refresh the board is walked again, so the read no longer fails with "Object accessed after being
  destroyed" (seen on the first export after a DRC or a restored apply).
- `scripts/build_demo_board.py` prints the full structured error of a failed action.

- `etch setup --connect -` for a named instance stores the instance url `https://<host>:<port>/instances/<id>`
  (it stored the host's base url, so the profile reached the default instance and `etch doctor` refused it).
  Connection lines from older hosts (base url plus `instance=<id>`) and lines whose url already carries the
  `/instances/<id>` path both work. When the endpoint identity differs and the profile url has no
  `/instances/<id>` path, `etch doctor` says so and names the url to use.
- `etch setup` retires every per-instance dev worker whose SHA-256 differs from the release worker, not only
  older ones (renamed to `worker\retired-<UTC>-<version>-dev`, never deleted); a byte-identical copy of the release
  worker stays. `etch doctor` now warns (`worker build`) while a dev worker shadows an installed release.
- The self-test `stitching` route and docs/MANAGED-API.md no longer describe the 1.8.1 stitching dialog failure.
- Demo board: the USB-C receptacle land pattern now follows the maker's recommended PCB layout (lands 1.14 mm
  long, outer lands at +/-3.20 and +/-2.40 mm, 0.60 mm locating holes, 0.90 mm shell-slot lands with 1.70/1.40 mm
  slots), and J1 sits with the drawing's PCB edge line on the board edge. The body follows the maker's outline.
- Dialog privacy: an unknown or denied dialog is reported by its structure only. `ACTION_DIALOG_UNKNOWN` details
  are now the form class, a redacted title, the structural identity (button captions and stable names), the button
  set and control counts, never the window's displayed text, edit values or tree/list rows (a Windows file dialog's
  folder list could name local folders). Dialog incident receipts (schema 2.0.0) carry the same identity and only
  a count and hash of the native text; health events, the hard-stop summary, the activity sample's popup title, the CAM dialog probe, the save prompt's
  document-set error and window listings redact titles the same way. The client also reduces a window capture in
  an error from an older host to that summary before it prints or stores it.
- Declared dialog acknowledgement no longer flakes on large dialogs (a 76-row rule selector): the host monitor
  acknowledges a dialog the running action declared on its first matching capture, no longer walks a delegated
  dialog's native text, and the action's driver keeps re-checking an acknowledged dialog that repaints instead of
  failing on one capture.
- Local mode: when the plain loopback listener does not answer (HTTP 503 / refused) because Altium has not
  registered that prefix since `etch setup --allow-remote` rewrote the listener, `etch doctor` (row `listener`)
  and failing commands say so and name the https listener to use until Altium restarts. The client never switches
  transports by itself.

### Known issues

- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- During a Constraint Manager board migration, Altium can show an internal error dialog with a Close button that
  does not close when pressed. The migration then fails with `ACTION_DIALOG_REMAINED_OPEN` and the project is
  restored byte-exact; close the dialog and run the migration again.

## 1.8.2 - 2026-12-07

### Added

- Drawing profiles: every drawing rule (symbols, sheets, footprints, 3D model policy, names, release gates) lives
  in one versioned profile document (`schemas/drawing-profile.schema.json`, docs/DRAWING-PROFILE.md) with
  `extends`, structured exceptions and a profile hash in lint reports. Selection: `etch lint --drawing-profile`,
  else `.etch/profile.json`, else the built-in `etch-default`.
- `etch setup --allow-remote ... --renew-certificate`: replace the host TLS certificate on request (elevated;
  `--dry-run` shows the plan). The new certificate is staged, bound and then promoted (removed again if it does
  not bind); the old one is then removed from `LocalMachine\My` (new `-Action Retire` in
  `new-managed-api-certificate.ps1`, which refuses a bound or current certificate; a failed removal is a warning).
  The summary names the new and the old thumbprint; clients re-pin with `etch setup --connect -`.
- `pcb.rules.apply` rule kinds `minimum-solder-mask-sliver`, `silk-to-solder-mask-clearance` and
  `silk-to-silk-clearance` (native rule objects, close/reopen readback).
- `pcb.maintenance.run` operation `reanalyze-nets`: rebuilds ratsnest connections left at old pad positions after
  component moves.
- `pcb.maintenance.run` operation `reset-error-markers`: removes every violation object saved with the board (Altium's
  Reset Error Markers, typed: `IPCB_Board.RemovePCBObject` plus the native marker reset), saves, reopens and reports
  the removed and remaining counts. A saved violation object is drawn in every later view: a part rendered solid
  green and a distance label outside the board.
- `pcb.silkscreen.apply` `placements`: a designator at an explicit position (bounding-box centre), rotation, text
  height and stroke width. The text goes to manual autoposition first; plan and save/reopen readback per designator.
- `scripts/build_demo_board.py`: builds the demo board end to end with etch from an empty host folder (libraries,
  sheets, PcbDoc, ECO, placement and pours, rules, routes, stitching, designators, net analysis, marker reset, DRC
  with the 3D clearance pass, renders).
- Demo library: hand-drawn 0603 resistor and capacitor land patterns; the footprints carry no `.Designator` string.
- Demo board: scoped 4 mil mask sliver rule for the USB-C receptacle, silk clearance to exposed copper (0.15 mm),
  R6 and C1 moved clear of J3 and R2, GND and +3V3 vias moved off the C3 and R5 lands.
- `outjob.outputs.plan` / `outjob.outputs.apply`: create or extend a project OutJob with named outputs
  (`schematic-pdf`, `step`, `pick-place`, `gerber`, `nc-drill`, optional container names). A missing OutJob is made
  by Altium and attached to the project; new outputs get Altium's stock setup. Save, close/reopen readback and an
  empty re-plan; a second apply writes nothing; rollback on failure. `ipc-2581` is skipped with a warning.
- `pcb.rules.export`: write a board's rules to a `.RUL` file through Altium's own Rules Editor (*Export Rules...*,
  every rule checked, the save dialog, then *Cancel* on the editor; every dialog declared, anything else fails
  closed) and read the file back against the board's rules; the PcbDoc is not changed. Altium's typed rule-file
  writer is not used (on 26.12 its selector lists no rule). The `rules-import` route of `etch upgrade check` now
  runs without a site `.RUL` file.

### Changed

- Drawing profile `etch-default` 1.1.0 (docs/DRAWING-PROFILE.md, "Behaviour changes in etch-default 1.1.0"):
  courtyard 0.25 mm with 0.05 mm lines; no minimum symbol body width; no-connect pins Passive and visible (lint
  `L-NC`), no "unused pins on the right" rule; exact library copies keep an auto-positioned designator; footprints
  carry no `.Designator` string; solder mask and paste from the board rules except a paste reduction on an exposed
  pad; new connector order class `opposite-edge-contacts`; any pin-1 mark (a house profile may require a filled
  dot). `etch lint` on a PcbLib or PcbLib bundle checks these footprint rules.
- `etch upgrade check`: the `outjob-run` and `board-step` routes make their own OutJobs in the canary folder
  (no `ETCH_CANARY_OUTJOB_FAB` / `ETCH_CANARY_OUTJOB_ASSEMBLY` any more); `rules-import` uses `ETCH_CANARY_RULES`
  when set, else the staged board's exported rules.

### Fixed

- `pcb.rules.export`: a busy Rules Editor that did not answer the title query in time was captured untitled and
  failed with `ACTION_DIALOG_UNKNOWN`; the dialog checks now read the window's stored caption. A file dialog whose
  address bar is in edit mode matches its declared profile (the address bar mode is view state). Host plugin and
  worker change.
- Design-plan diffs compare nanometre lengths within half an Altium internal unit, so off-grid millimetre inputs
  converge.
- A read-only connectivity inspection (`etch export`) no longer refreshes connectivity when every net is valid; the
  refresh set the PcbDoc's modified flag and the next write refused with UNSAVED_DOCUMENT_CHANGES.
- Symbol lint: a pin's supply/ground role comes from its electrical type. A Power pin is a ground when a ground
  token (`GND`, `VSS`, `GROUND`, `0V`, `RTN`) appears anywhere in its name or it is a pad/shield/chassis return, a
  signal when it is a regulator output rail (`VOUT`, `OUT`, `LX`, `SW`), else a supply. Interface-prefixed rails
  such as `DDR_CH0_VDDQ`, `PLL_AVSS`, `VSSR` or `VSSA` were misread by the start-anchored name rules, so power-only
  units were judged as signal units (L-PLACE / L-GROUP false positives). Pins of other types keep the name rules.
- `/v1/health` `worker.build.source` and `etch doctor` report the installer's copy of the release worker in the
  default instance's `worker\current` as the release worker, not as a per-instance dev worker: a staged worker
  whose SHA-256 equals the release worker next to the host plugin is the release. Host plugin change.
- `library.apply` no longer needs the via-mask seed library: the via state it seeds (paste off, solder mask manual
  2.5 mil, tented top and bottom) is now made in memory through Altium's API. A plugin built from a source checkout
  no longer fails such steps with `PROVIDER_VIA_SEED_RESOURCE_MISSING`; the saved footprint reads back the same as
  with the seed library. Worker change.
- `outjob.outputs.apply` stores a PCB output's source as Altium's project-relative `[PCB Document]` (as in Altium's
  stock OutJobs), so a made OutJob keeps working after the project folder is moved or copied. The plan reports an
  existing PCB output whose source names the board by file name or by a full path (also a moved project's old
  folder) as `set-source`, and apply re-points it.
- Draftsman board views: the "Updating Board Information" progress window is waited for instead of being closed as
  an unknown blocking dialog (the job failed although the view was saved). Host plugin change.
- `pcb.stitching.apply` acknowledges Altium's one-button "Information" box after the fill and records it in the
  receipt step (`acknowledged_dialogs`); the job no longer fails on it.
- Sign-in windows whose form class has no word breaks (for example `TA365LoginDlg`) are denied and fail with
  `ALTIUM_SIGN_IN_REQUIRED`, like titled sign-in windows.
- Writes on Altium older than 26.12 are refused by the plugin itself (`ALTIUM_UNSUPPORTED`), also when an old 26.10
  qualification record exists; reads still work.
- Stale dev workers: `/v1/health` `worker.build` reports the worker and host plugin versions and whether a
  per-instance dev worker (staged by `etch dev reload`) is older than the installed release; `etch doctor` fails
  on it (`worker build` row), and `etch setup` renames such workers to `worker\retired-<time>-<version>` (never
  deletes them) so the release worker loads at the next Altium start.
- `etch setup --allow-remote` reuses the certificate the listener already serves when the certificate receipt is
  missing or names another certificate, instead of creating a new one (remote clients keep their pinned
  certificate). A new or renewed certificate replaces the `.cer` file and receipt only after the listener reports
  it bound; otherwise it is removed again and setup fails with `CERTIFICATE_NOT_BOUND`. The listener script now
  re-reads the TLS binding and fails when it still holds another certificate.
- Local `etch doctor` names the certificate the listener serves and the one in the `.cer` file when they differ,
  and gives the `etch setup --allow-remote` command that rewrites the file from the bound certificate.

### Board state

- `design.pcb.apply` applies without an approval on a candidate target: a board under `<work root>\canaries\` or
  under the daily work root, outside every release root (the sheet book's anchored rule). The plan grants its own
  tuples there and the receipt records `approval: "candidate-target"`. Release roots keep the approval ledger and the
  sealed approval unchanged.
- The candidate-target rule is one pure function shared by the sheet book, the sheet plan and board apply;
  `etch-path-check` reports it as `candidate_target`.
- A candidate target is refused when the target or any existing folder above it is a junction, symlink or mount
  point, or when its attributes cannot be read, so a link under the work root cannot lead into a release root.

### Routing

- `pcb.routing.topology.apply` treats a track as undirected. Altium stores a track's end points in its own order on
  save, so a route given end-to-start no longer fails the save/reopen readback, and re-applying the same routes is a
  no-op.

### Examples

- Demo footprint library `EtchDemoFootprints` (`scripts/generate_demo_footprints.py`); demo symbols with connector
  pin order classes and the profile's I/O pin-number margin (the SchLib writer accepts the pin designator margin).
- The demo board: `examples/demo-usb-ldo/EtchDemoUsbLdo.board.json` (placement, rules, routes, GND pours, stitching,
  designators) from `scripts/generate_demo_board.py`.

### Known issues

- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").

## 1.8.1

### Schematic drawing

- Symbols are built by one shared builder: pin side, order, spacing and length, body size, colours, strokes and
  designator/comment anchors follow from the pin roles (docs/SYMBOL-STYLE.md); specs it cannot draw are refused.
- `etch lint` checks symbols and drawn sheets (overlaps, grid, label placement, power-port direction) on Altium's
  own read-back.
- Sheets keep Altium's defaults: omitted widths stay Altium's, sheet symbols keep their body and child labels, text
  frames size from the document font, and title block parameters are set per sheet.
- Power-port styles map to Altium's style by name and are read back.
- Hairline strokes in Altium's SVG render at one device pixel, as on Altium's screen and in print.
- The demo project's sheets are redrawn from the library pin geometry (A4, left-to-right flow).

### Added

- Update placed parts from libraries: `schematic.parts_update.plan` / `.apply` compare each placed part with its
  SchLib symbol (pins in the symbol frame, graphics, parameters, footprint/model links) and update exactly the planned
  parts (unique ID, placement, part, designator, instance-only and `keep_parameters` values kept);
  `pcb.footprints_update.plan` / `.apply` compare placed footprints with the PcbLib footprint of the same name and swap
  the primitives of exactly the planned top-side footprints (placement and pad nets kept). Both re-plan to empty after
  save/reopen and check every other object unchanged; rollback on failure.
- `schematic.library.make`: Design » Make Schematic Library (quiet), read back by library reference.
- Back-annotation (`etch eco --to schematic`, update-source plans) runs the selected differences through Altium's public
  `IDifferenceManager.Action_PerformECOs`; the forward ECO keeps its route.
- Multi-board without templates: `multiboard.project.create` (PrjMbd, MbsDoc, MbaDoc made by Altium, child
  projects added, Import from child projects, reload readback), `multiboard.import_children`, template-free
  `multiboard.apply` / `multiboard.assembly.initialize`, nested sub-assemblies (`mba_paths`).
- `multiboard.author` removes a module with attached connections in two saves (connections first).
- `etch upgrade check` self-tests the harness-multiboard family (skipped when multi-board writes are off).
- Sign-in rule: an Altium 365 / account sign-in window is closed without typing and the job fails at once with
  `ALTIUM_SIGN_IN_REQUIRED`; etch never retries around it.
- Assembly part matrices with a projective column are refused (`MBA_MATRIX_INVALID`) instead of silently dropped.
- `etch upgrade check` qualifies a family only when its smoke case **and every native write route case** of the
  family passed (OutJob run with Gerber/drill/pick and place, board STEP, rules import, routing topology). The ECO,
  `schematic.apply`, `library.apply` and harness routes run too; ECO runs without a plan approval only on files
  in the instance's self-test canary folder. Routes with no self test yet (`design.pcb.apply`, stitching,
  Draftsman) leave their family `skipped`, not `passed`. The receipt lists every route (`routes`, `qualification_basis: routes`),
  and maintainer-list entries made from such a receipt carry `"basis": "routes"`.
- `etch doctor`, the etch panel and the new-Altium notice say "API surface compatible for N/M actions" instead
  of "N/M actions compatible": it is a static check, not proof that the actions work. A qualification that rests
  on smoke cases only (older self tests, the 1.8.0 list) is labelled `surface + smoke only`.
- IPC footprints: the default density is now Nominal (`N`, IPC Level B) instead of Least (`L`). Agents can
  still ask for `L` or `M`.
- `etch --instance ID upgrade check` stops before staging with `UPGRADE_CANARY_ROOT_NOT_ALLOWED` when the
  instance's allowedRoots miss `C:\Etch\canaries\instances\ID`, and the listener setup script now adds that
  folder for a named instance.
- Board finishing: `pcb.stitching.inspect/plan/apply` (Altium's native via-stitching groups, one per net, save/reopen
  readback), `pcb.silkscreen.plan/apply` (designator/comment autoposition and Altium's silkscreen clipping),
  `pcb.unions.inspect` (native union table and etch ownership per union) and `pcb.unions.create`.
- `pcb.silkscreen.apply` clips silk regions (logos) too (`clip.silk_regions`, default `clip`) and can let Altium place
  the texts after setting the anchor (`autoposition_route: set`); `pcb.stitching.apply` takes `fill_route`.
- Self-test routes `silkscreen` and `unions` (routing family); `stitching` is listed as pending (Information box).
- `project.documents.add` adds libraries to a project (SchLib, PcbLib, IntLib, DbLib, SvnDbLib) and reads back
  project libraries, library search paths and installed libraries.
- Project scaffolds and `pcb.initialize` work without templates: Altium creates the SchDoc, PcbDoc or OutJob
  itself (its own new-document route), and the sheet format and board outline are applied as before.
- Scaffold lengths in mm (`vertices_mm`, `at_mm`, …) or with a unit (`"30mm"`, `"200mil"`) next to the `*_nm`
  integers; the schema accepts all three and every client path (`etch call`, MCP, CLI) sends the expanded form.
- `harness.apply` creates harness connectors with their entries on the left, right, top or bottom (entry `side`
  0-3, one side per connector) and reads the connector side back (Altium's connector side is the edge the harness
  leaves from, opposite the entries).
- `etch render` renders a framed PcbDoc 2D view (`--region`/`--part`) larger than the host's native viewport as
  native tiles at one zoom (exact camera tokens, at the zoom precision Altium keeps), stitched without resampling;
  at most 0.01 % of overlap pixels may differ between neighbouring tiles (the count and largest difference are
  reported) and each tile's own affine must match its planned place, else the image is refused (before: a smaller
  same-aspect render). A whole-document render without a frame still falls back to the smaller render.
- `render.document` with `sch_region_mils`: when the vector region crop is unavailable, the canvas fallback zooms
  onto the region first, so regions on large sheets pass the position proof.
- `render.library` (PcbLib, `projection: perspective`) takes `camera_distance` (relative to Altium's camera) or
  `camera_fov_deg`; the verified fit keeps the framing, the field of view is read back, Altium's camera is restored.
  CLI: `etch render X.PcbLib --projection perspective --camera-distance 3`.
- `harness.document.create` / `harness.document.inspect`: create an empty Harness Design wiring diagram (`.WirDoc`)
  or layout drawing (`.LdrDoc`) through Altium's own new-document route, attach it to a project, read it back.
  Drawing content has no public API and is not authored.

### Fixed (ownership)

- etch routing, plane and teardrop ownership could claim Altium's own via-stitching vias: the old 15-bit prefix
  namespace overlapped Altium's smart-union numbers (from `0x00100000`), and an apply could delete stitching vias.
  Ownership now lives in a reserved band (`0x20000000-0x3FFFFFFF`), objects in native smart unions are never
  etch-owned, and older etch objects are migrated in place on the next apply.

### Known issues

- Altium 26.12's installed IPC-2581 exporter cannot run (it calls a removed API member). `etch outputs` and every
  OutJob run etch drives skip the IPC-2581 output with a loud `IPC2581_EXPORTER_BROKEN` warning (extension path and
  file date) and write the rest; `--strict-outputs` fails instead. Detected from the exporter's failure, so IPC-2581
  returns by itself once Altium ships a working extension (docs/COMPATIBILITY.md, "Known issues").
- `pcb.stitching.apply`: Altium shows an "Information" box while it fills the stitching vias. etch closes it, and
  the job reports `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` although the vias are placed and saved. Check the result
  with `pcb.stitching.inspect`.
- Draftsman: adding a board view (`design.draftsman.initialize` with a cloned assembly or drill view) opens Altium's
  "Updating Board Information" progress window. etch closes it, and the job reports
  `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED` although the view is saved. Check the document in Altium, or skip board
  views for now.
- A plugin built from a source checkout (not a release zip) has no via-mask seed library: `library.apply` steps that
  need via-mask seeds fail with `PROVIDER_VIA_SEED_RESOURCE_MISSING`. Release zips include it.

### Altium versions

- On an Altium build newer than etch's own table, actions that use Altium entry points by name now resolve
  automatically when the running Altium has exactly the declared name and signature (#26).
- Build-specific data for some advanced actions can now arrive as a signed binding update attached to the newest
  release (`etch update check`; offline `etch update bindings FILE`), so a new Altium build needs no new etch release.
  The plugin verifies the signature itself and applies only data for actions it already knows on exactly that build.
  `etch doctor` shows a `native_bindings` row on such builds.

### Fixed

- `etch setup` reinstalls when the installed release differs from the package in any installed file (plugin host,
  worker, provider data, dialog policy, plugin manifests). Before, it compared only the plugin host DLL and kept an
  older worker.
- The test suite passes on Linux: the Windows PATH check matches its folder case-insensitively on any file
  system, and the lock test no longer relies on inode numbers.
- Placing a symbol (`symbol.placement.apply`, `schematic.apply`) whose library component has an alternate display
  mode no longer fails `SCHEMATIC_COMPONENT_PIN_FRAME_INVALID`: the pin check counts only the pins of the current
  part and display mode.
- Board STEP export and file outputs work on Altium 26.12. Altium 26.12 added a new output-generation call and its
  older call now returns without writing files, so `etch mcad export`, `pcb.mcad.export_step`, `etch outputs` folder
  containers (such as STEP and Pick Place) and the pose-calibration board probe failed (`STEP_GENERATION_REJECTED`,
  `OUTJOB_NATIVE_GENERATOR_REJECTED`, `MA1_STEP_OUTPUTER_REJECTED`). etch now uses whichever call the running
  Altium offers; 26.10 is unchanged.
- `etch release batch apply`, MCP `etch_apply_release` and `ir_cli apply-library-release` now go through the
  reviewed approval flow. Before, they called `library.state.apply` without an approval and the plugin refused every
  multi-library release. Each library row of a release draft now needs `approval_path` and
  `attribution_ledger_path`; the first run plans every library and stops with phase `awaiting_approval`, and the next
  run applies the approved plans and publishes. Recompile release drafts with these two fields.

### Removed

- Altium 26.10 is no longer supported: etch 1.8.1 needs Altium 26.12 or newer. `etch setup` refuses an older
  Altium (`ALTIUM_UNSUPPORTED`), `etch doctor` fails its `altium` row there, and no qualification is recorded for it.
  etch 1.8.0 keeps working on 26.10.
- Pre-rename names are no longer read. Published 1.8.0 builds already read only the current names, so an installed
  1.8.0 needs nothing. Data written by pre-release builds must use the current names: schema ids `org.etch.*`,
  sidecar folders `.etch-backups`, `.etch-staging`, `.etch-change-sets` and `.etch-library-transactions`, the
  `etch-room:` room seed, the `testOnlyHostApprovals` key in `server.json`, the `ETCH_HOST_SSH`,
  `ETCH_HOST_WORK_ROOT` and `ETCH_TEST_HOST_APPROVALS` variables, the `host_ssh` and `host_work_root` config keys,
  `host-ca.pem`, and `host_drift`/`host_sha256` in snapshot manifests. Rename such files, keys and folders.
- The layer profile no longer falls back to fixture files on a developer host; pass `layer_profile` or set
  `ETCH_LAYER_PROFILE`.
- The internal `etch ops` group (Operations view, fleet, history, SI/PI manifest) and the lab commands
  `occ-probe-verify`, `model-transform-roundtrip-verify`, `placement-group`, `swap-optimize-probe`,
  `pin-swap-option-set` and `upgrade-gate-fingerprint` / `-status` / `-run` are no longer part of etch. The MCP tools
  `etch_swap_optimize_probe`, `etch_pin_swap_option_set`, `etch_upgrade_gate_fingerprint` / `_status` / `_run` and
  `etch_si_pi_manifest` are gone too. The plugin actions stay: `etch call system.upgrade_gate.fingerprint` (and
  `etch_call` in MCP) reach them.
- The low-level protocol client `python -m etch_for_altium.cli` and the generated `etch_for_altium.generated_client`
  module are gone. Use `etch call` / `etch job`, or `etch_for_altium.managed_bridge.ManagedBridge` from Python;
  `python -m etch_for_altium.ir_cli apply-library-release` now uses it too.

### Security

- Job requests now sign every field that changes what the plugin allows.

### Faster

- Between the 8-footprint batches of a whole-PcbLib apply, the forced collections after the native library release
  run only under memory pressure (private memory above three quarters of the lifecycle ceiling). The collections
  before the release, the release and the reload stay, so every batch still sees the library as saved.
- `schematic.project.refresh` (`etch pull` of a project) keeps each sheet it opened open until the sheet's capture
  is bound, then closes it, instead of closing it after the observe and opening it again for the capture
  (`retain_documents_through_capture` now defaults to true; at most half the open-document budget, and not under
  memory pressure). Sheets that were already open stay open.
- The PCB reads `pcb.components.inspect`, `pcb.rooms.inspect`, `pcb.planes.inspect`, `pcb.board_setup.inspect` and
  `pcb.mcad.inspect` share one whole-board walk within a job (a bulk of reads, or the second walk inside one read)
  while the board is unchanged on disk and not modified in Altium. Nothing is shared across jobs.
- Releasing a PcbLib after a full observe (`etch pull`, import, plan and apply) runs the second pair of forced
  collections only under memory pressure; the pair before the native release still runs.
- `design.pcb.census` no longer brings the board to the foreground. Altium then painted a large board after the
  census returned, and the next job waited 5 to 8 s for the paint in the queue on a 29 MB board.

## 1.8.0 (first public release)

First public release of etch for Altium Designer as its own repository.

### Altium versions

- **Altium Designer 26.10 and newer**, tested on 26.10.1.5 and 26.12.2.9
  ([docs/COMPATIBILITY.md](docs/COMPATIBILITY.md)). One plugin build serves every supported Altium: releases
  compile against the oldest supported version (26.10.1.5) from a pinned reference set outside the repository
  (`build-plugin.ps1 -AltiumRefs`, default `C:\Etch\altium-refs\26.10.1.5`). `-Release` and
  `etch plugin package --release` refuse any other build (`PACKAGE_ALTIUM_REFS`), and the zip records
  `altium_compiled_against`. `etch setup --plugin-zip` installs that zip on a later Altium with a note instead of
  refusing it with `PACKAGE_ALTIUM_MISMATCH`.
- **An Altium update needs no rebuild.** When Altium loads the plugin, and after each worker reload, the plugin
  checks every action against the running Altium. Only an action whose Altium API really changed is hidden
  (`unavailable-altium-incompatible`, 409 `ALTIUM_SURFACE_INCOMPATIBLE`); reads and all other actions keep
  working. If this etch cannot run on an Altium at all, the plugin says "update etch" and answers 409
  `ALTIUM_HOST_INCOMPATIBLE`. `GET /v1/altium-compat` serves the summary. `UPGRADE_GATE_BUILD_STALE` is gone from
  the daily path.
- **Writes wait for a check on a new Altium build.** Writes are qualified per action family on the exact Altium
  build; until then they answer 409 `ALTIUM_FAMILY_UNQUALIFIED` with a one-line hint instead of a traceback.
  There are three ways to qualify a build:
  - the self test, `etch upgrade check`;
  - the maintainer list of known-good Altium builds, signed with the update key, shipped with etch and fetched
    by `etch update check` (`scripts/sign-altium-compat-list.sh` signs it and checks it with etch's own
    verifier);
  - your own `etch upgrade qualify --manual --family F --reason "..."` (`--revoke` takes it back).

  `etch upgrade status` lists every family, and `etch doctor` has an `altium` row in place of `writes`. Remote
  clients hand their records to the plugin (`POST /v1/altium-compat/records`; maintainer records only with the
  signed list).
- **`etch upgrade check` is a zero-config self test**, family by family: one command, no site files, and it runs
  from an installed etch (the installer or the wheel) as well as from a source checkout. It copies bundled public
  fixtures (the NodeMCU project, a PcbLib, a DXF; about 4.9 MB in the wheel) to a throwaway work dir on the host,
  runs at least one verified write case for every family with writes (readback, persistence or byte
  preservation), and reports each family as `passed`, `failed(reason)`, `skipped(reason)` (for example an action
  the plugin hid) or `not-self-testable` (draftsman, harness-multiboard, project-state, variant-bom, state: these
  need the maintainer list or a manual qualification). Its writes are allowed only inside its own work dir, which
  is deleted afterwards (`POST /v1/upgrade-check/cleanup`). Passed families get a `selftest` record in
  `altium-qualification.json`; the receipt is `org.etch.upgrade-selftest-receipt`. It builds nothing, and its
  first output line names the mode and confirms the plugin Altium has loaded. New: `--family F` and `--json`.
  The four `ETCH_CANARY_*` site inputs are optional now: they add the extended canary (pin frame, pose matrix)
  to a full run. It stops before staging anything when the plugin reports the running Altium build as
  incompatible (`UPGRADE_CHECK_ALTIUM_INCOMPATIBLE`) or when an installed etch lacks a fixture
  (`UPGRADE_CANARY_FIXTURES_MISSING`), and it names missing inputs before it connects to the host. All 17
  self-testable families pass on Altium 26.12.2.9.
- **One notice per new Altium build.** The first time Altium starts on a build that no qualification covers, the
  plugin writes one line to Altium's Messages panel and the etch panel with the probe counts, any hidden actions
  and the three ways to qualify. It is never a dialog, never runs the check itself, and is shown once per build
  (`altium-notice-shown.json`). When this etch cannot run on that Altium at all, a shorter "update etch" line
  replaces it.
- **Altium surface manifest** (for contributors): every plugin and worker build embeds
  `Etch.AltiumSurface.json.gz`, which lists per action the Altium API items it uses (members, enum names,
  interface IDs, reflection names). If code reflects on Altium with a name that is not a constant, the build
  fails until the member names its target with `[AltiumSurface("Type", "Member")]` (docs/MANAGED-API.md,
  "Altium surface manifest").
- What a maintainer checks and changes when a new Altium version comes out:
  [docs/ALTIUM-UPDATES.md](docs/ALTIUM-UPDATES.md).

### Added

- **Faster repeat jobs on the same board.** etch no longer rereads Altium's whole Messages panel before and after
  every job: it reads only what changed, so small jobs stay fast after a large DRC filled the panel. Status and
  reload requests that never touch Altium skip it entirely. The message file of a job is only written when messages
  changed. When several jobs for the same document are queued (for example a DRC and then a render of the same
  board), the board stays open for the next job instead of being closed and reopened; it is closed as soon as no
  queued job needs it, when its file changes on disk, or after an error. The DRC (`pcb.drc`, `etch check --drc`) skips its separate component
  clearance pass when Altium's own DRC already checked those rules completely (same result), and DRC finds its
  objects faster. DRC violations now come in the same order in every run (by rule and objects), so row numbers
  such as `etch render --violation N` stay the same between runs.
- **Faster jobs.** Identical read requests that arrive together (for example from several agents) run once and
  every caller gets the answer. Several small reads run back to back in one go while Altium stays responsive.
  Altium's own thread now only does Altium work: saving results, logs and render images happens in the background
  while Altium works on the next item. The CLI and MCP get told the moment a job moves or finishes instead of
  asking repeatedly, and reuse one connection to the plugin. Bulk changes, change sets and applies run without
  Altium redrawing the screen after every step. After Altium starts, the plugin starts the PCB, schematic and 3D
  engines in the background, so the first job of the day is not slow; the etch panel and `etch doctor` show it
  (`warmUpAtStart` and `quietBatchWrites` in `server.json` turn the last two off).
- **Faster library renders and model previews.** Each footprint needs fewer Altium frames: the frame that confirms the
  fit also counts as the first of the two identical frames a capture needs, and most footprints are framed right on
  the first try (the pixel refit only runs when the footprint would touch the image edge or fills clearly less of it
  than before, as tiny parts can). Frames reuse their memory and are compared with a fast checksum (saved images keep
  their SHA-256), library images are PNG-encoded in the background while Altium renders the next footprint, and the
  selection is only touched where it has to change. Model previews apply each candidate once for all its views, reuse
  the library inspect the CLI just ran, and download their images in parallel. Altium's PCB view no longer repaints
  while a library renders; the etch panel's progress bar and time estimate keep updating. The images look the same,
  though a footprint can sit very slightly differently in its frame; cached library images are rendered once again
  after the update.

- The **etch** panel in Altium (View ▸ Panels ▸ etch; dockable, pinnable, floating like Properties) replaces the
  small floating status window, which stays only as the fallback. It shows the etch and Altium versions, plugin
  state, MCP access mode, the compatibility and write-qualification summary (with the commands for an
  unqualified build), the documents list, and a live **access log** (filter all / changes / errors). A **Pause
  changes by agents** switch refuses every changing job, self-test job and changing route with 409
  `ETCH_PAUSED` while reads keep working; only the panel can turn it off and it survives restarts. The plugin
  writes the access log to `logs\access\` (daily JSONL, 30 files); `GET /v1/access-log` and `etch log` read
  it; `etch doctor` shows a `pause` line ([docs/ETCH-PANEL.md](docs/ETCH-PANEL.md)).
  The panel looks like Altium's own: colours from Altium's light or dark UI theme, Altium's panel font,
  collapsible sections like Properties, status dots, a flat access-log grid with search. It opens once by
  itself once on the first Altium start (floating, without focus); dock it anywhere, Altium keeps the spot after
  File > Exit. Remote clients show with an amber dot; the access log drops columns it cannot show readably in a
  narrow panel, and the row details (with Copy) show only for a selected row. Refreshes touch only what changed
  (no flicker).
- **Progress and an estimate for long jobs.** Library scans, library renders and refreshes, bulk and change-set
  runs, OutJob and release runs, checks and the other long actions report how far they are. The etch panel shows
  a **Running** section (action, client, a flat progress bar, "123 / 456", elapsed time, "about 2 min left";
  queued jobs as "queued (n ahead)"); `GET /v1/jobs/{id}` carries `progress {label, done, total, rate, eta_s,
  elapsed_s, stalled, queue_ahead}`; the CLI draws a one-line bar on a terminal (plain lines when piped, nothing
  with `--json`); MCP `etch_job` returns it too ([docs/ETCH-PANEL.md](docs/ETCH-PANEL.md),
  [docs/MANAGED-API.md](docs/MANAGED-API.md)).
- **Plugin** inside Altium Designer with an authenticated HTTP job service; all Altium API work runs on
  Altium's UI thread.
- **Client:** the `etch` CLI and the `etch-mcp` stdio MCP server (Python 3.11+). The wheel on the GitHub
  release is self-contained: it carries the action catalogue, the host scripts and the selftest library, and
  pulls in Pillow and `resvg-py` at install time; nothing is downloaded at run time.
- **Short, readable library bundles:** `etch pull` leaves out values that equal Altium's defaults, writes
  one `shape` and size for a pad whose layers match, lengths with units (mm in footprints, `"x_size": "0.8mm"`;
  mil in symbols, `"length": "200mil"`), layers with Altium's UI names (`"Top Layer"`, `"Mechanical 15"`; the
  IDs `TopLayer`, `Mechanical15` are accepted), named enums
  (`"electrical": "Passive"`, `"orientation": "180 Degrees"`, as Altium shows them) and `#RRGGBB` colours, and no host paths. A one-idea edit is one line: pad 1 from
  rectangular to rounded is `"shape": "rectangular"` → `"shape": "rounded"`. `etch apply` reads that form, the
  long form earlier builds wrote, and any mix (mm, mil or in; old `*_internal` integers; numbers for enums,
  colours and angles), and sends the host the full form; all forms of one library share one content hash.
  Field reference: [docs/LIBRARY-IR.md](docs/LIBRARY-IR.md).
- **Readable board files:** `etch board pull` writes lengths with units (`"gap": "0.1778mm"`), the dielectric
  `thickness` and `dielectric_constant`, rule kinds with Altium's names (`Clearance`, `MaxMinHoleSize`), class
  kinds `net`/`component`, and leaves out defaults and nulls; `etch board apply` reads that, the earlier form
  (`*_nm`, `height_nm`, `max-min-hole-size`) and any mix. `board.json` takes `pcb.outline` with units next to
  `outline_mm`; the project scaffold takes lengths with units and `dielectric_constant` (expanded to the
  `*_nm` / `_ppm` form before planning, same hash).
- **One set of units and names across formats:** [docs/FORMATS.md](docs/FORMATS.md) lists which formats are
  public and the units and names they share: mm on the PCB side, mil on the schematic side, Altium's layer
  names, pins as `R1-1`, rule kinds without `eRule_`.
- **DRC violations in `etch check`:** `drc[].rows` lists each violation (rule, Altium's message, objects with
  kind, designator, net and bounds).
- **Windows installer** (`etch-for-altium-setup-<version>.exe`) with its own Python, the plugin zip, an
  unattended mode, rollback on a failed upgrade, and a choice of agent access mode
  ([docs/INSTALL.md](docs/INSTALL.md)).
- **Local and remote mode:** etch on the Altium PC (`etch setup --plugin-zip`), or on another machine over
  HTTPS with a pinned certificate, a token, signed requests and a client allowlist
  (`etch setup --allow-remote`, `etch setup --connect -`, `--add-root`, `--revoke-remote`).
- **Library workflow:** `etch new` (an empty SchLib, or a PcbLib from a template), IPC footprint generation
  (`etch ipc`), pull, edit and apply of library bundles, native renders, quality checks, and 3D model
  alignment with receipt-bound apply (`etch model inspect|preview|apply`).
- **Design workflow:** compile, ERC and DRC (`etch check`), ECO both ways (`etch eco`), output jobs
  (`etch outputs`), the daily round trip (`etch sync`), design export and compact views (`etch export`,
  `etch view`, `etch trace`, `etch islands`, `etch spice`), semantic diffs between git revisions
  (`etch diff`), board setup as JSON (`etch board`), the MCAD round trip (`etch mcad`), schematic sheet books
  (`etch sheets`), copper queries (`etch pcb gaps|net|clearance|pair|...`) and offline snapshots
  (`etch snapshot`).
- **In-Altium sync:** each save exports the document in the background (on by default, switchable in the
  panel), plus the etch panel and a **Sync to etch** command ([docs/IN-ALTIUM-SYNC.md](docs/IN-ALTIUM-SYNC.md)).
- **MCP server** with a compact default tool list: direct daily tools (`etch_status`, `etch_pull`,
  `etch_apply`, `etch_check`, `etch_render`, `etch_find`, `etch_show`, `etch_plan`, `etch_review`), one
  searchable catalogue over verbs, actions and tools (`etch_search`, `etch_describe`), and `etch_exec_read` /
  `etch_exec` for everything else ([docs/CLIENTS-AND-MCP.md](docs/CLIENTS-AND-MCP.md)).
- **Three agent access modes:** full (default), restricted and read-only (`etch mcp access`,
  `etch mcp install --restricted|--read-only`); `etch doctor` shows the mode.
- **Four agent skills** shipped in the package (etch core, library, 3D model alignment, review), installed by
  `etch mcp install` or `etch skills install --dir`. A Claude Code plugin manifest is included.
- **Release builds and source builds:** the plugin zip on the release page is built with a private overlay
  and applies ECOs headlessly. A plugin built from this source shows and plans ECOs, and you apply them with
  Altium's Design > Update PCB. The other release-only actions are marked in
  [docs/CAPABILITY-MATRIX.md](docs/CAPABILITY-MATRIX.md); in a source build they return 501
  `OPTIONAL_RE_NOT_IN_BUILD`.
- `etch apply --assets` lets Altium normalize each STEP model once (`library.model.normalize`) and sends Altium's
  copy, so a new vendor model converges on its first apply. `etch export` and `etch diff` now include the parameters
  each PCB component holds itself (export 1.3.0, diff 1.4.0, design-state 2.4.0).
- Automatic updates for etch installed with the Windows installer, in the style of Sparkle: once a day etch
  asks GitHub for a newer published release and, if there is one, shows its notes with *Install Update*,
  *Remind Me Later* and *Skip This Version*. It installs only when the installer's sha256 equals the digest
  GitHub reports and its Ed25519 signature verifies with the key built into etch; it waits for Altium to be
  closed and never closes it. New installer option *Check for etch updates automatically* (on;
  `/AUTOUPDATE=0|1`), new commands `etch update check|install|auto on|off|status|skip`, an `update` row in
  `etch doctor`. The uninstaller removes the update tasks and state. Releases now carry
  `etch-for-altium-setup-X.Y.Z.exe.sig`; the installer workflow needs the `ETCH_UPDATE_SIGNING_KEY` secret
  (docs/RELEASING.md "Update signing key").
- New `test` extra: `pip install -e ".[test]"` installs what the test suite needs (pytest, PyYAML).

### Command line

- **Optional profiling** ([docs/PROFILING.md](docs/PROFILING.md)). It is off by default and costs one flag read
  per hook while off. It records hierarchical spans for each job (queue wait, preflight, action, serialization),
  for the shared choke points (Altium process calls, document open/close, capture, PNG encode, UI pumping,
  artifact transfer, HTTP requests) and for the hot actions. It keeps them in a bounded in-memory ring with
  per-span and per-action aggregates (self time, p50/p95/max, GC and allocation counters). `etch profile
  start|stop|status|report|trace|clear`, `etch <command> --profile [--profile-trace FILE]` (merges the client's
  own spans into the trace), `/v1/profile` routes (authenticated, signed, never paused), the MCP tools
  `etch_profile` (read-only) and `etch_profile_control` (full access), and "Profiling on: N events" in the panel.
  Span details never carry design data.
  Long jobs are broken down too: the library to IR export and IR to library apply (per stage, component and
  native mutation), the IntLib package compile, `outjob.run` and `release.run` (compile, fingerprints, each
  generator, collection), project compile, `design.check`, the schematic to PCB ECO, STEP export, PCB reads
  and writes (board walks, snapshot parts, polygon repour, `design.pcb` apply and pull) and Draftsman.
- Faster IR to library apply of a whole PcbLib: the readback no longer forces two full garbage collections after
  every footprint; it collects, releases the library and checks the memory ceiling every 8 footprints as before.
  `library.import` hashes the observed bundle once instead of twice. Output and hashes are unchanged.
- `etch --help` lists the commands in groups, one line each; `--help-all` adds the release, evidence and lab
  commands. Every option has help text and every command's help ends with examples.
- A mistyped command or subcommand gets "Did you mean ...?".
- On a terminal an error is one line (`error CODE: message`) plus a `hint:` line. Pipes, agents and the MCP
  server get the JSON envelope; `--json` or `ETCH_ERRORS=json` asks for it on a terminal.
- A relative or POSIX input path that does not exist on this machine fails locally with `PATH_NOT_FOUND`
  instead of being sent to the host. Host paths stay absolute.
- Colour on terminals (`--color auto|always|never`, `NO_COLOR`, `FORCE_COLOR`), including Windows Terminal and
  the PowerShell console.
- `etch completion zsh|bash|powershell` prints a completion script generated from the CLI.

### Changed

- **Altium enum values in files carry the member name.** Every Altium enum number etch writes to a file or returns
  (`layer_id`, `object_id`) now has the member name beside it (`layer_kind`, `object_kind`), and readers prefer the
  name, so files written under one Altium build read correctly after Altium renumbers the enum. Numbers alone are
  still read (older files) and are deprecated as input; an unknown name fails with 422 `ALTIUM_KIND_UNKNOWN`. The
  PcbDoc mirror IR keeps its shape. See MANAGED-API.md.
- **Altium enum values by name.** The plugin and the worker look up every Altium enum member by its name in the
  running Altium (`AltiumEnum.Value<T>("member")`, about 1,100 sites) instead of baking its number into the build, so
  an Altium update that renumbers an enum (AD26.10 renumbered 48 `TWorkspaceObjectId` values, 26.12 shifted
  `TObjectAttribute`) changes nothing for etch. A member that the running Altium no longer has fails the job with
  409 `ALTIUM_SURFACE_INCOMPATIBLE` (reason `enum-member-missing`) instead of acting on a wrong number. The build
  rejects a baked Altium enum value (analyzer rules ETCH001/ETCH002).
- **Renders are true to Altium's colours.** PcbLib/PcbDoc captures (2D, 3D, `etch model preview`) no longer force a
  white 3D background, a black 2D workspace, grid colours or realistic 3D colours: every colour is Altium's current
  view configuration, and 3D camera results report the values Altium drew with (`altium_colors`, e.g. `copper_3d`).
  The net-colour composite fills the net in the colour Altium draws it in (default white), not amber. Render cache
  entries from earlier versions are not reused.
- **`etch render --drc` / `--violation N`** (`render.document` `drc`): Altium's own DRC display in the capture (its
  violation markers on the DRC Error/Detail Markers layers, e.g. the Net Antennae marker); `--violation` frames one
  `etch check --drc` row. The transient violations are cleared after the capture.
- **`--projection perspective`** (`render.library`/`render.document` `projection`, MCP `etch_render`): Altium's own
  perspective projection for 3D views; orthographic stays the default.
- **Altium's names in reports.** `etch export` 1.4.0 writes pins as Altium does (`R1-1`, was `R1.1`) and uses
  the names of the editable formats (`copper_thickness_mm`, dielectric `thickness_mm`/`dielectric_constant`,
  drill pairs `start_layer`/`stop_layer`, rule kinds by name, sheet positions `x_mil`/`y_mil`); `etch diff`
  is 1.5.0. Saved, cached and snapshot exports of earlier versions are read in the new form, so a diff across
  versions shows no spurious change. `--net`, `--part`, `--pin`, `--pad` and trace filters accept `R1-1` and
  `R1.1`.
- **No host paths in `etch check`, `etch eco` and `etch sync` output.** Files are named by file name; a
  message's level is `severity`; `etch evidence sync-replay` drops native object pointers and the
  `eDifference_` prefix and adds a readable `differences` list (the hashed part is unchanged); its advisory
  names schematic documents by `file`. DRC rows give `bounds_mm` as the shortest exact decimal (`72.377518`).
- **Plan text shows each changed field.** Under each library plan row, `etch apply` and `etch release plan`
  print the edit in the file's own spelling, for example `pad 1: shape: "rectangular" -> "rounded"` (mm for
  footprints, mil for symbols). Primitives are paired by identity using the desired file, so an edit that
  re-sorts the primitive list is one line; without the desired file at hand, re-sorted rows are counted in one
  line. The plan and its hashes are unchanged.
- `etch diff` reports `"identical": true` when every compared section is empty, with a `note` if the exports
  still differ (a sheet zone, for example, depends on whether the sheet is open in Altium).
- Symbol fonts are written as `font_spec.size` (points); `size_internal` is still read, same hash. A file
  whose upgrade the content hash does not see (a pin map in another order) is no longer reported as
  upgraded or restamped.

Commands were regrouped before the first release. Old names are gone (no aliases); a mistyped or old name gets
the usual "Did you mean ...?". MCP tool names are unchanged; the `etch_exec` verb names follow the CLI, and the
`etch_spatial` query `near` is now `gaps` and `net-summary` is now `net`.

| Old | New |
|---|---|
| `etch geometry`, `copper-at`, `under`, `clearance`, `distance`, `pair`, `reference` | `etch pcb geometry`, `pcb copper-at`, `pcb under`, `pcb clearance`, `pcb distance`, `pcb pair`, `pcb reference` |
| `etch near` | `etch pcb gaps` |
| `etch net-summary` | `etch pcb net` |
| `etch status --input ...` | `etch drift --input ...` |
| `etch check --report/--index/--contract/--verify/--previous/--design ...` | `etch evidence check ...` |
| `etch plan`, `review`, `review-plan`, `approve`, `reject`, `attribution`, `verify` | `etch release plan`, `release review`, `release review-plan`, `release approve`, `release reject`, `release attribution`, `release verify` |
| `etch apply --plan P --approval A --attribution-ledger L` | `etch release apply --plan P --approval A --attribution-ledger L` |
| `etch release compile`, `etch release apply MANIFEST` | `etch release batch compile`, `etch release batch apply MANIFEST` |
| `etch sync-verify`, `etch sync-replay` | `etch evidence sync-verify`, `etch evidence sync-replay` |

Also changed:

- `etch apply` fills missing model hashes (`assets[*].sha256`, `component-body.model_sha256`) from the local
  STEP files before it restamps the bundle, so `--assets` works without hand-typed hashes.
- Every IR file etch writes, including the bundle from `etch pull`, uses one diff-friendly form (sorted keys,
  two-space indent, UTF-8, LF); rewriting an unchanged bundle gives the same bytes.
- Older symbol IR is upgraded on apply (`font_id` 1 to `font_spec`, derived `at_internal` dropped, sorted pin
  maps), with one line per kind of change.
- `etch diff` reports component parameter changes per parameter (added, removed, changed) in text and JSON
  (`design-diff` version 1.3.0).
- `pcb.eco.preview` and `pcb.eco.describe` write their default report to the work root (`_eco-reports\`), so
  they are read actions (allowed in read-only mode without `report_path`).

### Fixed

- The first library render after an Altium start no longer fails with `EDITOR_CANVAS_NOT_FOUND`. The plugin answers
  while Altium still shows its start-up window; jobs now wait in the queue until Altium's main window is up (at most
  3 minutes) instead of running during Altium's start.
- `pcb.maintenance.run` no longer hangs Altium. It remembered the selection as references to every board
  object and restored it after the save, close and reopen, so it wrote to objects of a board Altium had already
  freed. The selection is now kept by UniqueId and restored on the live board before the save, and `repour-all`
  does not touch the selection at all. Each step now shows as a job phase and a profiler span.
- `design.check` no longer fails with "IR v2 forbids floating-point ... numbers" on a board with DRC
  violations. The embedded native results (DRC, ECO, project snapshot, messages) carry their non-integer
  numbers, such as violation `bounds_mm`, as exact strings, so the report hash stays IR v2.
- Self test on Altium 26.12: the DXF, drill-pair, placement, routing-rule and sheet-style cases use the parameters
  the plugin takes; `outjob.activebom.create` leases the BomDoc it opens (it failed with
  `DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED`); the self-test cleanup removes read-only git objects; a bundled
  maintainer list's base64 `.sig` verifies.
- `etch pull` no longer overwrites another library's bundle: `X.PcbLib` and `X.SchLib` in one folder both
  default to `X.observed.json`, so pulling the second one now stops with `BUNDLE_KIND_MISMATCH` and suggests
  a `--bundle` name such as `X.SchLib.observed.json` before anything is staged.
- The stale `content_hash` line after a hand edit now says what happens: the host gets a copy with the
  recomputed hash and your file is unchanged (`restamped conn.desired.json: content_hash a145…
  is stale after an edit; sent a copy with 3410… (your file is unchanged)`).
- Automatic updates: *Install Update* and `etch update install` now really start the installer. The hand-off
  helper was started with `DETACHED_PROCESS`, which makes Windows PowerShell exit at once without running
  anything; etch now also waits for the helper to report that it is running, and stops with
  `UPDATE_INSTALL_NOT_STARTED` (nothing installed) when it does not.
- `etch update auto on` takes the account for the scheduled task from the process token (its SID), not from
  `USERDOMAIN`, so it also works in an OpenSSH session. When the installer cannot create the task, its log and
  finish page say so, and the `etch doctor` `update` row warns "auto on, but the scheduled task is missing"
  instead of reporting "auto on".
- The downloaded update installer is deleted after the installer ran (installed, failed or administrator
  prompt declined), retrying while the file is still in use; the next check removes folders left by earlier
  runs.
- A declined administrator prompt during an update says so ("administrator permission was declined. etch
  will ask again later.") instead of reporting a setup failure with a log that does not exist. The "etch is
  still running" box lists the processes with their ids.
- `etch update check` without a network reports the reason in plain words, without the raw `urlopen` text.
- `etch doctor`: the plugin registration row is named `registration` (it shared the name `plugin` with the
  listener row), and the summary no longer says "all good" while a row warns ("no problems, N warning(s)").
- The committed upgrade-gate baseline describes the 1.8.0 release plugin (host, worker and provider-data
  hashes; capabilities and native modules unchanged).

- A pad shape written as `round`, `rect`, `roundrect` or `octagon` (or a mask mode `no-mask`) is read as its
  canonical name, so it no longer plans a change that never converges (`LIBRARY_STATE_DRIFT_REMAINS`); an
  angle written as a number (`"rotation_deg": 90`) is the same as `"90"`.
- Editing only `shape` of a pad in a long-form bundle applies to all its layers instead of failing readback;
  a `top_shape` edited alone on a simple pad stops with `PAD_SHAPE_CONFLICT` and says which field to edit.
- `etch apply` finds the 3D models `etch pull` downloaded (`<library>.observed.assets/`) without `--assets`,
  also for a desired bundle in another folder; when models are missing, the error names that folder.
- The Windows uninstaller removes `Program Files\etch\logs`, the Claude Desktop and Claude Code entries that run
  its own Python, and the unchanged agent skills (new `etch mcp uninstall` and `etch skills uninstall`).
- `etch setup` (and so the installer's setup log) prints the plugin zip's sha256 and the digest it matched, and
  warns when an older etch comes first on PATH; `etch doctor` shows an `etch on PATH` row for an installed etch.
- `etch open --close` and `etch eco --apply` no longer fail with `UNSAVED_DOCUMENT_CHANGES` or a lifecycle
  reconciliation error when Altium marks a project modified while loading it (for example an older project
  that gains an in-memory BOM document). etch clears only a flag that its own load caused, when the project
  file and its contents are unchanged, and never saves the project. A project you already had open is never
  touched.
- `etch fetch` of a library that is not on this machine yet downloads it; `--overwrite-local` is only needed
  to replace a local file that differs from the last sync.
- `etch render <SchLib> --only NAME` renders every part of a multi-part symbol. `options.symbols[].parts` is
  optional in `render.library` and defaults to the symbol's part count (an explicit count still wins).
- The daily `etch apply` plan counts a row held for electrical-risk approval as `electrical-risk`, not
  `blocked`, so `counts.blocked` equals `blocker_count` and no longer contradicts `auto_approved`.
- `etch snapshot` and `etch_snapshot` fetch the design state as a file (as `etch export` does), so a snapshot
  of a large board no longer fails with `RESULT_TOO_LARGE`.
- `etch call design.annotation_swap.inspect` (and the MCP `etch_call` / `etch_exec_read`) fetch the result as a
  file with a sha256 check, so a large board no longer fails with `RESULT_TOO_LARGE`.
- A result file of several hundred MB (a post-ECO `design.annotation_swap.inspect` on a large board) downloads
  instead of failing with `ARTIFACT_TOO_LARGE`: the plugin allows up to 2 GiB for files under
  `<work root>\_results\` (other artifacts keep the 256 MiB limit), and the client streams every artifact
  download to disk while checking its sha256. Over 16 MiB, `etch call` and the MCP `etch_call` print the file
  reference (`result_file.local_path`) instead of the result; `etch call --inline` prints it anyway.
- A job result over the plugin's 16 MiB in-memory limit no longer fails the job: the plugin writes it to
  `<work root>\_results\job-<id>\result.json` and replies with the file reference, and the client downloads it.
  A converge of a large SchLib (about 25 MB of result) used to commit its write but fail with `RESULT_TOO_LARGE`,
  which left the local copy stale and the next `etch apply` stopped with a slot conflict.
- `etch open`, `etch find` and `etch show` (and the MCP `etch_open`, `etch_find`, `etch_show`) stage a local path
  into its host slot, as `etch eco` does, instead of sending it as is (Altium resolved a relative path against its
  own working folder and refused it with `PATH_NOT_ALLOWED`). `etch cross-probe`, `etch upgrade-gate-run`,
  `etch swap-optimize-probe` and `etch pin-swap-option-set` (and their MCP tools), which stage nothing, refuse a path that is not an absolute host path with `HOST_PATH_REQUIRED`.
- The MCP `etch_digest`, `etch_query` and `etch_design_review_queue` refuse a bad input with the usual error
  (`PATH_NOT_FOUND`, `PATH_NOT_READABLE`, `INVALID_REPORT`) instead of a JSON-RPC error with the raw system message.
- `pcb.import` and `pcb.export` check `command_parameters` (no `FileName`, `OutputFile` or other path parameter, no
  `|` or line breaks) before they open the board, create the output folder or look up the exporter, so the check
  also holds on a host without that exporter.
- `pcb.connectivity.inspect`: when Altium reports 0 and a copper primitive on the net could not be read,
  `routed_length_reason` says that no length is available instead of pointing at `track_length_mm` (null on
  that row).
- `etch diff` compares rotations modulo 360 with a 0.001° tolerance: a part Altium saved as 0° instead of 360°
  is no longer reported as "moved 0.0 mm".
- `etch export` (and with it `diff`, `trace` and `view`) works on large boards: the design state comes back as
  a file under the host work root and is downloaded with a hash check, instead of a job reply that failed over
  16 MiB (`RESULT_TOO_LARGE`).
- `etch selftest` and `etch_selftest` declare the no-op `library.converge` they run on their fixture library,
  so restricted mode asks for the user step.
- A library apply whose readback hits the memory ceiling (`MEMORY_BUDGET_EXCEEDED_*`) fails with that error
  instead of falling back to a full readback, which needs more memory.
- After an asynchronous native operation (the IPC footprint wizard), the worker releases all of the
  invocation's state and no longer clears the state of a newer invocation.
- `outjob.inspect` reports `bom_template_resolved` as the resolved path.
- A failed render no longer has its error replaced while the PCB display is restored; every restore step runs
  even when an earlier one fails.
- Results no longer hide unreadable objects: `pcb.connectivity.inspect` gives `track_length_mm: null` with
  `track_length_reason`, `design.pcb.census` counts `owner_unreadable` primitives separately, and
  `design.cross_probe.inspect` reports `pcb_index_skipped_objects`.
- Capture checks record why a check failed (`salient_components_error`, `inspection_error`).
- Diagnostics and job error logs are written atomically and never through a link.
- Input errors have product codes instead of `VALUEERROR`: `TEMPLATE_REQUIRED` (`etch new x.PcbLib` without
  `--template`), `BUNDLE_REQUIRED` (`etch pull` of a host path without `--bundle`), `HOST_COPY_NOT_FOUND`
  (`etch fetch` with no host copy), `PAGES_REQUIRED` (`etch_sheets` keep/restore without pages),
  `LIBRARY_KIND_INVALID`, and `ARGUMENT_REQUIRED` / `ARGUMENT_INVALID` for missing or conflicting options.
- A bundle's `library_kind` is checked on every apply, not only when the bundle has model assets.
- A library apply that rolls back after readback names the inner code and field (for example
  `LIBRARY_COMPONENT_PROPERTY_MISMATCH`, `field: description`), not only the footprint name. The plan now
  blocks a new or changed description that starts or ends with whitespace, which Altium trims on save.
- `USER_STEP` commands are quoted for the client's shell (double quotes on Windows, for cmd.exe and
  PowerShell); the restricted-mode refusal of an upload with `overwrite` and of `etch clean --force` now
  names a command.
- `etch doctor` shows an ok `server proof` row when https with the pinned certificate already proves the
  listener (local mode), instead of leaving the row out.
- `etch new x.SchLib` works on Altium 26: Altium keeps one default symbol (`Component_1`) in a new SchLib.
  etch accepts exactly that symbol, reports it as `placeholder_component`, and the first `etch apply` that
  creates a symbol removes it. SchLib applies now create and update symbols before deleting any.
- A large older SchLib bundle applies into a new SchLib instead of rolling back. The older-IR upgrade now
  removes a repeated designator or Comment that matches the first copy, sets text area colours to Altium's
  default and gives a parameter without a value the empty value: that is all Altium keeps. A SchLib-local
  `font_id` without `font_spec` stops `etch apply` up front with `SCHLIB_FONT_ID_UNRESOLVED`, and two different
  designator or Comment texts in one symbol stop it with `SYMBOL_DUPLICATE_BUILTIN_TEXT` (the host also
  refuses them before any write).

- `etch setup` (and so the release installer) no longer skips the plugin when Altium loads another build
  than the one its install receipt names, for example after `etch dev install`. Before, it logged
  "already installed … skipping" and Altium stayed on the dev build until `etch setup --force`. If the
  registry cannot be read, setup trusts the receipt as before and logs why. `etch doctor` on the host has a
  new `plugin` row: ok when Altium loads the installed release, a warning naming the active build when not.
- `work.inventory` no longer lists the slots of the work root's own `_results` twice. `etch clean` showed
  them twice and counted their bytes twice, and so did the `work root` size in `etch doctor`. The client
  now also counts each slot once when an older host sends the doubled list.
- MCP: no tool reply is sent inline above 16 MiB. `etch_export` of a large board, `etch_exec_read` of a big
  inspection or a job result the host wrote to a file now come back as `result_file` (local path, bytes,
  sha256), `result_inline: false` and a short summary; the full reply is in
  `<state dir>/results/mcp/`. If that file cannot be written the tool fails with `RESULT_TOO_LARGE`.
- `etch clean` now also removes job result folders (`<work root>\_results\<job or key>\`) older than
  `--older-than` days (default 14); they were never removed before. Only plain folders directly below
  `_results` qualify; links are refused.
- A job result file over 256 MiB now downloads when the client sets its own `host_work_root`
  (for example `C:\Etch\work\proj`): the host allows 2 GiB for `_results` files under any work root
  inside an allowed root, not only under its own. Before, such a call failed with `ARTIFACT_TOO_LARGE`
  after the job had run. `etch clean` also lists the result folders of a work root inside `C:\Etch\work`.
- `etch upgrade check` from a remote client now stops at once with `UPGRADE_HOST_SSH_MISSING` (and a hint
  naming `ETCH_HOST_SSH`) when no developer ssh target is set or `ssh` is not on PATH. Before, it ran for
  about 7 minutes and then failed in the pose matrix with a raw `ValueError`. Errors that carry their own
  hint now print it.
- A library bundle whose `schema` is a name etch does not know is still refused with
  `LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED`, but the message now names the schema and version found and the
  expected `org.etch.` form, and the error carries a hint (before, the message was only the file path).
  The CLI prints a hint from an error's details.
- MCP `etch_digest` and `etch_query`: a schematic report without `index_path` is now refused with
  `ARGUMENT_REQUIRED` naming `index_path` (before, every such call returned `INVALID_REPORT`, even for a
  missing report file). The index cannot be derived from the report, so the tool descriptions now say that
  `index_path` is needed unless `design` is true.
- `pcb.connectivity.inspect`: when a net's `track_length_mm` is null, `routed_length_reason` points at
  `track_length_reason`.

### Security

- **MCP entry:** the entry that `etch mcp install` and the installer write runs `python -I -m
  etch_for_altium.mcp_server` (`-P` from a source checkout), and every `etch` the server starts uses the same
  flag, so a module in the client's project folder (a `json.py`, for example) is never imported.
- **Approvals** are sealed by a host-only plugin key, checked against the pinned assertion on every apply, and
  each works once (plugin-owned ledger). `design.variant.apply`/`delete` and production
  `schematic.sheet_plan.apply` need a sealed, single-use `etch release approve` approval too.
- **Remote clients:** the plugin refuses a `server.json` that allows a non-loopback client without
  `requireSignedRequests`, so the bearer token alone never authorizes a remote client. `etch doctor` fails a
  `signing` row for such a host, and for an https client without a signing secret.
- **MCP:** local paths are confined to the allowed roots and the project folder, a protected-file deny list
  covers etch's own settings, and `etch_exec_read` is truly read-only. Nested `bulk.execute` operations are
  checked like top-level ones.
- **Supply chain:** the wheel embeds the sha256 of the plugin zip of the same version, and `etch setup`
  accepts only that zip (a `.sha256` file next to it only with `--allow-unverified` or `--sha256`). Every
  release asset carries a GitHub artifact attestation (`gh attestation verify`). The installer installs its
  dependencies by exact version and sha256.
- **Evidence replay** runs only config-owned command templates and needs `--execute`, which prints the
  commands first. It runs Python code from the candidate's own repository; use it only on candidates you
  trust.
- **Design files:** native output paths (`plan_path`, `state_path`, `pdf_path`, every prepared output and
  every plugin JSON write) that name an Altium design file are refused (`OUTPUT_IS_DESIGN_FILE`), as are
  design-file names for `bundle_path`, `review_path`, `netlist_path`, the BOM export and bundle writes.
  Candidate checks are anchored at a work root.
- **Windows host:** elevated scripts and the installers protect `%ProgramData%\Etch` and `C:\Etch` before
  writing into them, never write through a junction or symbolic link, unpack and run their scripts only from
  a private, re-hashed copy, and trust the host-only API certificate from the machine store, never from a
  file. `etch setup --from-source` refuses a source tree a non-admin can change.
- The release plugin is built without the test-only approval channel.
- SECURITY.md describes the threat model, what each protection covers, how to verify a release, and the
  cryptography etch uses.

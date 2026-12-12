# Copper workflow: pull, plan, apply, iterate

Copper (tracks, arcs, vias per net) is written from an IR, not by hand-driven routing. The loop is iterative: an
apply that adds DRC violations keeps the write by default and tells the agent exactly which rows are new, so the
agent fixes the IR and re-applies only the difference. A user can look at the board at any point and edit it by hand;
the next pull + plan shows those edits.

To write copper IR as short Python anchored to pads, use the route DSL: [ROUTE-DSL.md](ROUTE-DSL.md).

## The loop

1. Pull the copper of the nets you manage, with members: `etch pull <board> --members --select 'pcb.copper.net["GND"]' ...`
   (scoped pull). A pull without `--members` has per-net summaries only; plan-copper refuses it at input with
   `COPPER_PULL_SUMMARY_ONLY`. A host-path pull needs `--bundle <host bundle path>` (`BUNDLE_REQUIRED` before any
   bridge call). The pull reply can be passed to plan-copper as written (`copper.resources` is read); relative paths
   resolve against the caller's folder (`ETCH_CALLER_CWD` from a wrapper, else the working directory); a missing or malformed input is `COPPER_INPUT_NOT_FOUND` /
   `COPPER_INPUT_INVALID`.
2. Plan: `etch plan-copper --desired D.json --actual A.json --prior-state L.json --output P.json` (MCP
   `etch_plan_copper`). The plan lists per net `add`, `update`, `remove`, `drift` or `blocked`; it is applicable only
   when every drift has a resolution (`adopt` or `revert`). `blocked` (`reason: route_refused`, `codes`, counted under
   `blocked`) marks a net whose route the desired route compile refused (its `refused` rows, e.g.
   `ROUTE_VERIFY_SHORT`): apply writes nothing for that net and its state keeps the last applied copper. The apply
   receipt lists each such net under `blocked_nets` (`address`, `reason`, `codes`; also under `unchanged_nets`, since
   its copper is unchanged) and `etch apply-copper` prints one `blocked <address> (<reason>: <codes>)` line per net on
   stderr. Refusal is
   per path, but one refused path blocks the whole net, so the net's other (kept) paths are not written either; fix
   the refused path and compile again. A `--resolve` for a blocked address is ignored. Pass the compile reply as
   written (with its `refused` key). A desired file with a track lying inside a longer track of the
   same net, layer and width is refused with `COPPER_TRACK_CONTAINED` (Altium keeps only one of the two, so the
   readback could never match); the message names both member ids: delete the inner one and plan again.
3. Apply: `etch apply-copper <board> --plan P.json --plan-hash <hash> --desired D.json --state L.json` (MCP
   `etch_apply_copper`). The host checks the plan hash and a fresh scoped re-pull (`PLAN_STALE` otherwise), the
   native action writes, saves, reopens and reads back, and the host compares the normalized readback with desired.
   After the write and before the save and the after-DRC the native action repours (marks them invalid, then `RepourAllPolygons`) every
   unshelved pour whose bounding box overlaps a removed or created track, arc or via on the pour's layer (a via
   counts on every layer); the reply and the receipt list them in `repoured` (`[{name, net, layer}]`, `[]` when
   none), so the DRC delta judges the repoured board, not stale pour copper.
4. Read `drc` in the reply. `clean: true` (no new rows and `unrouted` 0) ends the loop. `status: new_violations` lists
   the new rows per rule; `status: unrouted` means no new rows but `unrouted_total` `[before, after]` is still above 0
   (the absolute count, also when the delta is 52 -> 52). `unrouted_total` is board-wide, so while you route net by
   net `status: unrouted` is expected until the board is complete. `clean` always equals `status == "clean"`; an older
   worker without `unrouted_total` reports `unrouted: null` and the delta alone decides.
5. Fix the IR members the rows name (or accept the rows, below) and go back to 1. The next plan contains only the
   members you changed; an apply of an empty plan writes nothing.


### State file: `--prior-state` and `--state` (same file)

Plan and apply are separate commands, so etch cannot check this for you: pass the SAME last-applied state file to
`plan-copper --prior-state` and to `apply-copper --state`. Apply writes that file after a verified write; the next
plan reads it as "what etch last applied". A plan against a different (older, empty or another board's) file sees
the wrong baseline.

An empty or missing prior state means "nothing was ever applied", so every member already on the board in a net you
manage is a `drift` op and the plan is not applicable until each one has a resolution. That is expected on the first
plan of a board that already has copper: decide per net with `--resolve` (`adopt` keeps the board copper as your
desired, `revert` writes your desired over it), apply once, and from then on plan with the state that apply wrote.
Drift on a later plan, with the right state file, means a hand edit or another tool changed the copper.

Examples (one each):

```
etch plan-copper --desired D.json --actual A.json --prior-state L.json --output P.json \
  --resolve 'pcb.copper.net["GND"]=adopt'           # keep the board's GND copper, take it over as desired
etch apply-copper <board> --plan P.json --plan-hash <hash> --desired D.json --state L.json
                                                    # --plan-hash: the "plan_hash" field of P.json, unchanged
etch apply-copper <board> --plan P.json --plan-hash <plan_hash> --desired D.json --state L.json
                                                    # --desired: the same D.json the plan was made from
```

`--plan-hash` must equal the plan's own `plan_hash` (and the plan must hash to it), else `PLAN_HASH_MISMATCH`; a
plan with unresolved drift is `PLAN_NOT_APPLICABLE`; a board that changed since the pull is `PLAN_STALE`. Keep the state's backups: `etch clean --backups`
never deletes a backup that a checkpoint index names when you pass the state with `--protect L.json`
(MANAGED-API.md, "Backups: retention and cleanup").

## DRC modes

`--drc-mode` / `drc_mode`:

- `report` (default): a new DRC row never rolls back. The reply groups the new rows per rule: count per rule (always
  complete, from Altium's per-rule counts, not the capped row list), and the first rows with their objects and, where
  the object can be mapped, the IR address of the net and the member id (`<net address>/<kind>:<12 hex>`).
- `gate` (release and test gates): new rows that the IR's `accepted_drc` list does not cover roll the write back
  (`COPPER_DRC_REGRESSION`, details carry `drc` and `rollback`). `--drc-allowed-new N` is a gate-only alias that
  accepts N uncovered rows; with `report` it is refused (`COPPER_DRC_MODE_CONFLICT`).
- `--no-drc` skips the before/after DRC delta.

Integrity failures roll back in both modes, byte-exact from the sidecar backup: readback differs from desired
(`COPPER_APPLY_VERIFY_FAILED`, with the missing/extra/changed members), stale inputs (`PLAN_STALE`, nothing
written), a native error, an unknown dialog or a hard stop.

The native write recomputes `nets_hash` (canonical hash of the nets it received, `copper_apply.nets_hash`) and
refuses a mismatch with `COPPER_PLAN_HASH_MISMATCH` (409) before the board is opened. The rollback block echoes
`expected_sha256` and states `byte_exact` (restored disk sha == expected).

### Partial apply (`--partial` / `partial: true`, H182)

Off by default; without it any failure rolls back the whole write as above. With it, a failure that names one net
drops only that net, and the nets that verify land:

- per-net failures: a native op error naming the net (e.g. `COPPER_REMOVE_UNMATCHED`), a readback mismatch of the net
  (`COPPER_APPLY_VERIFY_FAILED`), and in `gate` mode blocking new DRC rows mapped to the net's written members
  (`COPPER_DRC_REGRESSION`). etch restores the backup and writes the remaining nets again from the same input bytes,
  until a round lands clean (each round is a full native write + verify + DRC delta).
- the reply has `status: "partial"` when a net failed (`applied` when none did) and `failed_nets`: one row per dropped
  net with `net`, `address`, `stage` (`op` / `verify` / `drc`), `code`, `reason` (first reason) and `dropped_ops`
  (`op`, `remove_members`, `add_members` counts); verify rows add `verify_path`.
- board-level failures still roll back everything and raise: a native error naming no planned net, a blocking DRC row
  that maps to no written member, an incomplete (capped) DRC delta (`COPPER_DRC_REGRESSION` with `board_level: true`
  and the `failed_nets` collected so far), stale inputs.
- the last-applied state records only landed nets (H165), so the next `plan-copper` shows exactly the failed nets'
  ops. The receipt's one-command restore undoes the landed nets.

Reply shape (`report`, one new row):

```json
"drc": {"mode": "report", "before": 12, "after": 13, "added_count": 1, "status": "new_violations",
        "by_rule": [{"rule": "Clearance", "count": 1, "accepted": 0,
                     "rows": [{"descriptor": "Clearance Constraint: ... Track (10 mm,5 mm) ...",
                               "members": [{"object": "track", "address": "pcb.copper.net[\"GND\"]",
                                            "member_id": "pcb.copper.net[\"GND\"]/track:0123456789ab"}],
                               "class": "rule", "blocks": true, "accepted": false}]}],
        "unaccepted_count": 1, "blocking_count": 1, "complete": true, "capped": false, "accepted": [], "accepted_unmatched": []}
```

Row members: each new row names the IR members it hits among the members this apply added. The native row carries
its objects (violation primitive 1/2: kind, net, bounds), so a row without coordinates (`Clearance ... Between Track
on TopLayer And Pad on TopLayer`) still maps to the track; without objects the coordinates the descriptor prints are
used (both ends of a `Track (x,y)(x,y)`, or the one end of an un-routed `Track on layer TopLayer (x,y)`). A row that
maps to nothing has `members: []` plus `unmapped`: `no_object_geometry` (neither objects nor coordinates) or
`objects_not_written` (it names objects this apply did not add, for example a pad or older copper).

In `gate` mode the same block also carries `allowed_new`; it refuses when `blocking_count` exceeds it (or the DRC delta
is incomplete), and a refusal is `COPPER_DRC_REGRESSION` with
`details: {"drc": {...}, "rollback": {"status": "rolled_back", ...}}`.

Row classes (H173 as amended by H177): every row carries `class` and `blocks`. The class comes from the rule name,
else from Altium's descriptor text (a renamed rule keeps it):

| class | rows | blocks in `gate` |
|---|---|---|
| `silk` | silk-to-silk, silk-to-solder-mask | no |
| `mask_cross_net` | minimum solder mask sliver between a via, track or arc and a pad of another net (an unnetted pad counts as another net) | yes |
| `mask_other` | any other mask sliver pair (same net, pad-pad, via-via) | no |
| `mask_unclassified` | a mask sliver row without both objects | yes (fail closed) |
| `rule` | every other rule (clearance, width, ...) | yes |

`blocking_count` counts the unaccepted rows that block plus rows past the native cap; `unaccepted_count` counts every
unaccepted row. An `accepted_drc` entry also accepts a blocking row. `report` mode keeps the write in every case and
lists each row with its class.

## Accepted violations

Rows that are known and fine go into the desired bundle (silk and same-net / pad-pad mask rows never block, see the
row classes above; a cross-net mask sliver row does until accepted):

```json
"accepted_drc": [
  {"rule": "SilkToSolderMaskClearance", "object": "*", "reason": "cosmetic, not blocking"},
  {"rule": "Clearance", "address": "pcb.copper.net[\"GND\"]/via:0123456789ab", "reason": "stitch via, reviewed"}
]
```

Each entry needs `rule`, `reason` and either `address` (a net address or a member id) or `object` (`"*"` for every row of the rule;
else the row's full descriptor; else, on a row whose objects are or belong to components, an exact designator of one
of them, so `X1` matches the room row "Room Definition Between Component on TopLayer ..." and `R1` never matches a row
of `R10`; on a row without component objects, a whole token of the descriptor (`R1` in "Pad R1-1", not in
"Pad R10-1"); a partial descriptor such as `Pad R1-1` or a net name no longer matches a component row; native count
and host match share this rule); otherwise `COPPER_ACCEPTED_INVALID`. The waiver set is part of the plan hash: adding,
removing or editing `accepted_drc` means re-plan (apply refuses with `PLAN_STALE`, reason `accepted_drc_changed`). Accepted rows
are counted per rule in both modes. Each entry in `drc.accepted` reports `matched` (new rows it accepts) and
`present` (rows of the after-write DRC it matches, including rows the board already had; `null` for address entries,
which match new rows only). `drc.accepted_unmatched` lists entries with no new and no present row: those are stale
and can be removed. A present pre-existing row never accepts a new row of another object.

## Restore

Every apply that wrote the board lists `receipt.restore` in its reply and receipt (backup, the hash the board must
have, the hash the backup must have, the last-applied state file and its prior copy, and the command). To undo that
apply:

```
etch restore-copper --receipt <receipt_path>
```

(MCP `etch_restore_copper` with `receipt`). The native action copies the backup back only while the board still has
the bytes that apply wrote and the backup hashes to the pre-apply bytes; then the last-applied state returns to its
prior content (or is removed when the apply created it). A board that changed since the apply (hand edit, later
apply, earlier restore) is refused with `COPPER_RESTORE_BOARD_CHANGED` and left as it is: pull + plan to see the
difference, or restore the later receipt first. A receipt without a backup is `COPPER_RESTORE_RECEIPT_INVALID`.

## Checkpoints and rollback (H182)

With `--state`, every clean copper step (an apply or partial apply that lands with a DRC report, no blocking DRC row and
a complete DRC delta; a board write without a DRC report is `no_drc`, never a checkpoint) keeps a checkpoint beside the state file in `<state>.checkpoints/`: the board sha256, a byte copy of the
state file with its sha256, the step, the plan hash and the time. The last 10 are kept (`--checkpoint-keep N`, MCP
`checkpoint_keep`; 0 keeps none). The apply reply carries `checkpoint`: `{status: "written", id, board_sha256,
state_sha256, ...}` or `{status: "skipped", reason}` (`blocking_drc`, `no_state`, `disabled`). Nothing goes into
the board. To go back to the last clean checkpoint, or to a named one:

```
etch rollback-copper --state <state> [--checkpoint <id>] [--force]
etch rollback-copper --state <state> --list
```

(MCP `etch_rollback_copper` with `state`, `checkpoint`, `force`, `list`). The board bytes come from the native
pre-write backups every later apply already left (each recorded with its hash): the newest backup that hashes to the
checkpoint is copied back through the same hash-checked native restore, the board is re-pulled and its hash compared,
then the state copy is put back and its hash compared. The reply has `board` (`restored` or `unchanged` when the board
already is at the checkpoint), `board_sha256`, `state_sha256`, `backup`, `forced` (a forced rollback that
discarded a hand edit also names the overwritten board as `discarded_sha256`). Refusals leave board and state as
they are: `COPPER_CHECKPOINT_BOARD_DIRTY` (the board changed since the last etch copper step; `--force` discards
that change), `COPPER_CHECKPOINT_BYTES_MISSING`, `COPPER_CHECKPOINT_NONE`, `COPPER_CHECKPOINT_NOT_FOUND`.
`restore-copper` keeps the checkpoint index in step.

When `COPPER_CHECKPOINT_BYTES_MISSING` happens: etch keeps no copy of its own; a checkpoint's board bytes exist only
once a later etch copper write has made its native pre-write backup of them (the index remembers the last 200
backups). So a rollback whose target is the newest checkpoint, with the board changed outside etch since then and no
etch apply after it, has no bytes to restore (it needs `--force`, then refuses with this code); so does a target
whose backup aged out of those 200. Board and state stay as they are; recover by hand (Altium history / version
control) or re-plan from the current board. A backup file deleted or rewritten after it was recorded is not caught
here: the native restore checks its hash and fails without writing (`COPPER_ROLLBACK_BACKUP_MISMATCH`).

## Hand edits

When the agent is stuck, the user may open the board and move, add or delete copper by hand. Nothing special is
needed: the next pull + plan shows each hand-edited net as `drift` (`out-of-band`) with exactly the hand-made delta.
Resolve it with `adopt` (the IR takes the hand edit; the apply then changes only the IR and state) or `revert`
(Altium returns to the IR), then apply as usual.

After a place (H255), the board wins on the pad nets of a moved part: plan-copper adopts what the board has.
It never writes the IR's old copper back to the board. When desired is unchanged on such a net since the last
apply, the drift plans as a `drift` with `resolution: adopt` and `board_wins: true` (IR-only: the state takes the
board's copper, no board write; the pads in `adopted_pad_nets`) with no `--resolve`. When desired changed that
net too, both sides changed: the drift stays a conflict that needs `--resolve` and names the moved pads in
`board_wins_candidate`, so hand edits elsewhere on GND or a supply are never reverted silently. Only the pad net
membership of the moved parts follows the board. A part that is in the pull but not in the prior state was placed:
it is listed in `moved_pads.added_parts` and its pads count like a move's; parts gone from the board are listed in
`removed_parts`. A placement field missing on either side is unknown (not a move); rotation compares modulo 360
degrees. When a moved pad changes net, the net it left also drifts and needs `--resolve` (only the new net is
adopted). An apply whose pull carried no placements keeps the prior state's `components`. plan-copper
finds the moved parts itself when the pull and the prior state carry `components` (`{part, at_nm, rotation_udeg, side,
pads: [{pad, net}]}`; `moved_pads.source: derived`); without them `moved_pads.source` is `none` and names the missing
input. The scoped pull reply carries them as `copper_components` (every part with a pad on a pulled net) and
`apply-copper` writes them into the state file as `components`, so the next plan after a place has both sides.
Pad names arrive lower-cased (they travel inside net endpoint addresses), so the pad match ignores case; a pad
name that contains `~` cannot be recovered exactly and needs `--moved-pads`.
`--moved-pads FILE` (rows `{part, pad, net}`) overrides the derivation. A desired `pad_nets` row that names
another net for a moved pad keeps the conflict (`pad_net_disagreement`).

## Copper check

`etch copper check COPPER_JSON... --context CTX_JSON` (MCP twin `etch_copper_check`, same function and reply) checks
copper offline, without Altium, before an apply. Inputs are replies as written: `etch pull --scope pcb.copper
--members` (or a copper IR bundle) and one or more contexts (`pcb.routing.context` for pads, layers, rules and mask;
the via-sites reply for vias). A context saved as an `etch job` envelope (`instance_id`/`status`/`result`) is read from its `result` and the reply says so under `notes`; a failed envelope or a context with none of the known blocks (`layers`, `pads`, `obstacles`, `connections`, `rules`, `mask`, ...) is refused (`COPPER_CHECK_INPUT_INVALID`), never read as an empty context. Rows carry native DRC kind names so they compare 1:1 with a native DRC export:

With `--rules <RUL>` the limits come from the board rules export: `--clearance`, `--hole-gap` and `--mask-sliver`
are refused next to it (`COPPER_CHECK_INPUT_INVALID`, "--rules sets the limits; drop --clearance"); pass one or the
other. A `pcb.routing.context` context needs `area_mm` (the routing area, or a component/net scope that gives it);
without it the read is refused with `SELECTION_REQUIRED`.

Frames: `pcb.routing.context` gives pads and obstacles in the board frame (`frame: "board"`, origin in
`board_origin_nm`, as Altium shows coordinates); `--members` pull copper is absolute. The check moves the copper into
the context's frame, so `at_mm` and row labels read like the context. The reply states `frame` (`board` or
`absolute`) and, for `board`, `board_origin_mm`; a context without `frame` is read as absolute and the reply says so
under `frame_assumed`. A board-frame context without `board_origin_nm` is refused (`COPPER_FRAME_UNKNOWN`); contexts
with different origins are refused (`COPPER_FRAME_MISMATCH`). A rules/mask-only context (via sites) has no frame.

| Class | What | Blocking |
|---|---|---|
| `Clearance` | track/arc/via/pad of different nets closer than the rule (per-net context rule, else 0.254 mm) | yes |
| `ViasUnderSMD` | via inside or touching an SMD pad (gap <= 0; an exact touch carries `touching: true` and `grid_limited: true`: native may or may not flag it, its coordinate rounding decides, so the row is kept and blocks like any other), one row per pad like native DRC (`vias` lists every via under it when more than one); pads named by `--via-in-pad-ok` (EP via arrays) are listed under `non_blocking` | yes, unless allowed |
| `HoleToHoleClearance` | drilled holes (vias, and through-hole pads whose context row has `hole_mm`; slots as segments) closer than `--hole-gap` (default 0.254 mm) | yes |
| `MinimumSolderMaskSliver` | mask web between openings under `--mask-sliver` (via/via, via/pad and pad/pad, as the native rule; a via/via sliver is one row on `Multi-Layer`, not one per side); tented vias (`--tented`, per-via `tent_top`/`tent_bottom`) open nothing | via vs pad of another net; pad/pad and same-net rows are `non_blocking` |
| `UnRoutedNet` | net whose pads are not joined by its copper; `--plane-net` nets count drilled objects as connected (with plane layers in the context stack: only objects whose span covers a plane layer). A context net with pads but no copper gets one row per context `connections` row (the native ratsnest), else one per pad island beyond the first | yes |
| `DanglingVia` | via touching no copper of its net; a `--plane-net` via counts as connected when its span covers a context plane layer; etch-only (`etch_only: true`): no native twin (a via whose own-net tracks pass it without ending inside is a `NetAntennae` row instead); `coverage.dangling_via` says so | no: always advisory (`non_blocking`), whatever the rules |
| `NetAntennae` | with `--rules`: a via under an enabled NetAntennae rule with no own-net track/arc END inside it (radius + `NETANTENNAETOLERANCE`): side contact, tangent, gap or a track passing through (ANTVIA1, VIAROWS1 live); a pad or another via does not end it (CALIB12 PA/PC live); an own-net pour or plane under the via does, a plane only when its layer is inside the via's span (a blind via that stops above the plane is flagged; CALIB13 PL1 live) (no row; `coverage.net_antennae.pour_plane_silent`, pour vs plane listed as `unresolved`); a tolerance > 0 is counted under `tolerance_unproven`. A track/arc END touching no own-net copper (track, arc, via, pad) is a row too, with `end: "free"`, even when its other end sits on a via (MIXGAPS1, CALIB17B live); an own-net pour on its layer ends it only where the pour's known poured shapes cover the end (unknown shapes keep the row); counted in `coverage.net_antennae.tracks_flagged` | yes |
| `BoardOutlineClearance` | with `--rules` and a context `board_outline` block: copper (track/arc chords, vias, pads, poured region edges) closer than the rule's `GAP` to a board outline edge or a board cutout edge; copper outside the board or inside a cutout is a row with `measured_mm` 0; each object is judged by its highest-priority BoardOutlineClearance rule (unary scope); a higher-priority rule whose scope cannot be resolved makes it undecided (OUTLINECTX1) | yes |
| `HoleSize` | with `--rules`: a drilled pad (context `hole_mm`, exact `hole_iu` in 1.1.0 contexts) or a via (pull `hole_diameter_nm`) whose hole is above the rule's max or below its min, compared in whole internal units (equal passes); a slot is judged by its length against max; percent mode (`ABSOLUTEVALUES=FALSE`) = hole / pad size, round pads only; each object is judged by its highest-priority matching HoleSize rule only (HOLESIZEFIX1 live). Rows carry `rule`, `limit` (max/min) and `detail` in native's words (`118.11mil > 100mil`, `84% > 80%`). A non-round pad or a via under a percent rule, a square hole and a slot narrower than min are not judged: counted in `coverage.hole_size.unprovable` plus one note, never `undecided` | yes |
| `StalePour` | a pour (net + layer; the context names no pour, so all pours of one net on one layer are one row) whose poured pieces sit closer than the governing `Clearance` rule to other-net copper on that layer, measured at the pieces' vertices (poured arcs are chords): it was poured under an older rule or before the copper moved. Native DRC lists these as `Clearance` rows with a `Poly on <layer>` primitive that vanish on repour (CALIB16 B 146 -> 0); offline assumes repoured pours, so they are never `Clearance` rows. Skipped when `Clearance` is disabled; `coverage.stale_pour` counts judged pours | no: always advisory (`non_blocking`), hint `repour <pour>` |
| `DiffPairsRouting` | `--pair P,N`: uncoupled length of the through-path pad to pad over `--pair-max-uncoupled` | yes |

Rows are one per (class, rule, object pair). An arc is measured as chords of at most 100 nm sagitta under one label
(`NET:arc#k`); the chord rows of one pair merge into one row that keeps the worst (smallest) `measured_mm` and its
`at_mm` and carries `samples` (how many chord rows merged; absent when only one). Counts and `blocking` count merged rows.

Every violation row (blocking or listed under `non_blocking`) carries `hint`: one short fix naming the edit and its
number, the deficit rounded up to 0.1 um so the printed move is enough (HINTS-1). Clearance `move B by >= d mm from A`,
Width `widen A to >= w mm` (max-width rules: `narrow A to <= w mm`), HoleToHoleClearance `move A or B apart by >= d mm`,
ViasUnderSMD `move via V off pad P by >= d mm` (`N vias (V worst)` for a pad with several), ShortCircuit `separate B from A ... by >= d mm plus the clearance`,
MinimumSolderMaskSliver `move B by >= d mm from A ..., or tent the via`, UnRoutedNet `route NET: join B to A`,
DanglingVia `connect via V ... or delete it`, NetAntennae `end a track of NET inside via V or delete the via`, DiffPairsRouting `couple P/N: cut uncoupled length by >= d mm`. A pair
within its limit has no hint. The hint is advice for the next plan-copper edit; the numbers in the row stay the contract.

Pad-to-pad clearance: pads of two components are judged by default; pads of one component follow the picked
Clearance rule's `IGNOREPADTOPADCLEARANCEINFOOTPRINT` (no `--rules`: skipped); `--pad-pairs` judges every pad pair.
Pad/pad mask slivers are always checked. Context
obstacle rows are bounding boxes: an obstacle pad takes the row's `shape`, else the shape of a same-size pad of the same
footprint, else round for a square no-net drilled pad (an NPTH hole); two obstacle rows with one name (`X1.NP`) become
`X1.NP#1`/`X1.NP#2`. A box is the pad's copper only for a single-layer pad whose shape is known (the row's `shape` or a
same-size sibling); a Multi-Layer box (through-hole pad, NPTH hole) spans all layers and is larger than the copper. Such
box-only pads give no Clearance, ShortCircuit or MinimumSolderMaskSliver rows (a box touching a foreign track is not a
short: native DRC judges the real pad); `coverage.boxed` counts them (`pads`, `sliver_pairs_skipped`) and the reply's `notes` names them (`Clearance/ShortCircuit: N pads known only as obstacle bounding
boxes ... not judged: X3.7, X3.NP#1, ...`). Pull them into the pads block (`component`) to judge them. A truncated
context reply (`paging.truncated`, or a block whose `total` exceeds its rows) can lack pads: `coverage.truncated` names
each cut block as `[rows, total]`, the summary says the result is incomplete, and the report is never clean (`ok`
false, CLI exit 1) even with 0 blocking rows. A context with `obstacles` lists every pad
whose box overlaps the obstacle area in its pads block too (any net), so these pads are judged by their shape: the
pads block carries `corner_radius_mm` (rounded rectangle of the top layer: the rect shrunk by the radius, plus the
radius) and `layers` (null, or `[layer, size_x, size_y, shape, corner_radius_mm, removed]` for each copper layer whose
pad differs from the top columns: that layer is judged with its own shape, a removed layer has no copper). A context may carry `"rule_enabled": {"ViasUnderSMD": false}` (class names): rows of a disabled
class are dropped and the reply lists them under `disabled_classes`; without it every class is checked.

Exact geometry (PADNM1B): `pcb.routing.context` 1.1.0 adds `iu_nm` (2.54, nanometres per native unit) and integer IU
columns next to the mm ones: pads `x_iu`, `y_iu`, `size_x_iu`, `size_y_iu`, `hole_iu`, `hole_width_iu`, `corner_radius_iu`,
`layers_iu` (`[size_x_iu, size_y_iu, corner_radius_iu]` parallel to `layers`), obstacles `l_iu`..`t_iu`, pour contours
`points_iu`. The mm columns keep 4 decimals (100 nm). `etch copper check`, `copper digest` (header `pad_res`) and
`copper preview` read the IU columns first and report `pad_resolution_nm`: 2.54 for a 1.1.0 context, 100 for an older
one (a 1 IU gap can then read as 0 nm).

Board rules (DRC-1, owner H183): `--rules FILE.RUL` (a `pcb.rules.export` file) judges with the board's own rules
instead of defaults. Clearance (`GAP`), HoleToHoleClearance (`GAP`), MinimumSolderMaskSliver (`MINSOLDERMASKWIDTH`),
ViasUnderSMD (`ALLOWED`), ShortCircuit (`ALLOWED`), Width and UnRoutedNet take the enabled rule of highest priority (lowest number) whose scopes match
the object (pair, either order), as Altium does; no matching rule means no row, and each row names its `rule`.
Width judges each track and arc against the value its rule stores for the object's layer (`TOPLAYER_`,
`BOTTOMLAYER_`, `MIDLAYERn_` `MINWIDTH`/`MAXWIDTH`; the layer's class comes from its stack position among the
context's signal layers, never from its name: the first is `TOPLAYER`, the last `BOTTOMLAYER`, the n-th inner one
`MIDLAYERn`, so user-named stacks get the same classes as default-named ones), else `MINLIMIT`/`MAXLIMIT`; rows carry `limit` (min/max) and `layer`; the
preferred width is not judged. Via necks (VIANECK1, VIAROWS1 live): under a Width rule with `CHECKCONNECTEDCOPPER=TRUE` a track that
touches a via only from the side (centreline outside the via) is judged on its contact chord (tangent = 0) against the
rule's min for the track's layer; the row carries `neck: true`, objects `[via, track]`, hint `end T inside via V ... or
move it clear`; a track ending in the via, or chained to an own-net track/arc that ends in it, is no neck, nor one whose END cap only overlaps the via (the nearest track point to the via is its end; MIXGAPS1, CALIB17B live). ShortCircuit: copper of two different nets touching on one layer (track, arc, via, pad,
incl. pad/pad, and a no-net Multi-Layer pad over a netted SMD pad) is a row unless the matching rule has `ALLOWED=TRUE` (a net tie between those nets); without `--rules`
shorts are still rows (a short is always an error). A short is a gap <= 0 in whole internal units (2.54 nm); when the pull grid (`--grid-nm`, default 10) is coarser than that, a row whose gap lies within one grid step carries `grid_limited: true` and `grid_nm` (re-pull with a finer `--grid-nm` to decide it). An object a higher-priority rule outside the subset may match
(e.g. `IsBGA`) is left to native DRC and gives no row. A Width rule scoped `InRegion(x1, y1, x2, y2)` (bare mil) is checked per segment box (track: its ends +- half the width; arc: its points +- half the width): a segment inside the region or crossing its edge gets the region rule alone (the highest-priority matching rule judges it, like native DRC), one outside it gets the next matching rule. `InPolygon` is ruled out per object: pulled tracks/arcs carry their polygon ownership and vias and pads are never polygon primitives, so a rule scoped `InPolygon` (native only) leaves every other object to the next rule; polygon-owned strokes stay native. Disabled rules give no rows. Offline scope subset: `All`, `InNet`, `InNetClass`, `InComponent`, `OnLayer`, `IsVia`,
`IsPad` with `And`/`Or` and parentheses; bare numbers in scope text are mil, as in Altium. A rule outside the subset
(e.g. `IsBGA`, `CompPinCount`, `InRegion` outside Width rules), of a kind not checked offline (e.g. `SMDEntry`, `SMDToCorner`) or a pour kind (polygon pours stay native only; repour on apply) is listed under `coverage.native_only`
with its reason, never skipped silently. `--drc-options PCB_DRC_JSON` (a `pcb.drc` reply, needs `--rules`) adds the
native batch rule kinds: rules whose kind the batch DRC does not run give no rows and are listed as
`coverage.batch_off_rules`; without it `coverage.batch_state` is `unknown` and the summary says so. A reply of a
`pcb.drc` run with `enable_kinds` counts its `main_pass.checked_kinds` (else the batch kinds plus `enabled_kinds`) as
run, so the kinds that run switched on are checked offline too (DRCKINDS2). DiffPairsRouting rules are always
`native_only` ("diff-pair routing not checked offline"; the `--pair` rows are a flag-driven estimate). `--rules` refuses
`--clearance`, `--hole-gap` and `--mask-sliver` (the rules set those limits). Every reply carries `coverage`
(`checked_classes`, `native_only`, `summary`; without `--rules` `source: defaults`), and the CLI prints the summary
line to stderr (`coverage: checked 6 rule classes (7 rules); 14 rules native only; ...`).
Board outline (OUTLINECTX1): `pcb.routing.context` carries a `board_outline` block (on by default): the outline as
`pcb.inspect` line/arc segments (`outer`, nm, board frame) and every board cutout region as contour rings (`cutouts`,
read natively). `coverage.board_outline` names what was judged: `checked`, `outline unavailable` (a context without
the block, e.g. one saved before OUTLINECTX1: the BoardOutlineClearance rules are listed under `native_only` with the reason `no board_outline in the context`), `outline incomplete` (judged edges
only), `no rules file` or `no active BoardOutlineClearance rule`. Silk-to-outline rows stay native only and advisory,
like Silk To Solder Mask.

Net classes (CLSCTX1): an `InNetClass('X')` scope needs the members of class X. They come from a `net_classes`
block in any `--context` reply, the `classes` of a `design.pcb.pull` reply, or `--net-classes FILE` (MCP `net_classes`):
`{"net_classes": {"X": ["NET_A", "NET_B"]}}` or a pull reply; all sources are merged and the file is listed under
`inputs`. Since CLSNATIVE1 `pcb.routing.context` carries them natively (`net_classes`, on by default; Altium's
built-in All Nets class skipped, classes made from schematic directives kept), so `--board` or a saved context needs
no class file. Precedence: the context's classes first; a class named in `--net-classes` (or a pull reply) replaces
that class's members, classes only in the context stay. Undecided rows
(PRIOOPEN1): a Clearance rule whose scope cannot be resolved offline (unknown class, scope outside the subset) and that
outranks the rule that would judge a pair makes that pair undecided when either the lower rule or the unresolved rule's
own gap would flag it (fail closed: a stricter unresolved rule never passes silently). Undecided pairs are listed under
`undecided` (`count`, capped `rows` with `unresolved_reason`; `--out` has every row), are not counted as violations, and
keep `ok` false until the classes are supplied. Known limit: only Clearance emits undecided rows; other binary kinds
(Width, ShortCircuit, HoleToHoleClearance, mask sliver, NetAntennae) stay silent when an unresolved rule may decide
(left to native DRC, no row and no undecided entry). Live replays (CALIB11 A/B, CALIB12 B2 with the class file) match native.
With `--rules` each pad and via opens its mask by the highest-priority `SolderMaskExpansion` rule that matches it
(`EXPANSION`; vias tented by `ISTENTINGTOP`/`ISTENTINGBOTTOM`), per the rule: a pad/via's own manual mask mode is
not read, so such objects are judged by the rule (`coverage.mask_expansion.per_object_mode` `not read`).
`--mask-expansion` / `--via-mask-expansion` win for their kind (counted as `objects_flag`), and objects no rule judges
keep the context value or the assumed default 0.1016 mm. An object that a higher-priority native-only
`SolderMaskExpansion` rule may match takes that fallback value, not the next rule. A via tented by `--tented` or by its
context row (`tent_top`/`tent_bottom`) stays tented whatever the rule says. `coverage.mask_expansion` (`source`
`rule`/`mixed`/`fallback`; counts `objects_rule`, `objects_flag`, `objects_fallback`) and the summary say which, each
kind labelled `flag`, `context` or `assumed default`.
Plane nets: without `--plane-net` the check takes them from the context: a plane layer's `net` (the `layers`
table) and the `pours` table (poured polygon copper per net and layer; the net is the owning polygon's). On a
split plane (context `splits` table: `net`, `layer`, `points` = region outline in board mm) a drilled object joins
the net of the smallest split region holding its centre, not the layer net; a plane layer without split rows keeps
its whole-layer net, and NoConnect or unruled objects join no split. A derived
plane net joins only drilled objects whose span covers one of its plane layers, or that sit on a layer of its pours
where a poured piece covers them: the `pours` row's `shapes` column (the poured REGION pieces, rings in board mm,
`hole` flag) must contain the via/pad centre (outside a hole) or come within its radius. A via that spans the pour
layer but sits outside every piece (or in a void) is not joined and shows up as an island. An SMD pad of the net
joins the same way through a pour on its own layer (CALIB13 P2D, native connected); a pour on another layer
only does not join it. The join is per copper island and per layer (POURJOIN1B): pieces that touch or overlap
are one island (the host lists one pour as several abutting region pieces); objects join through the island they
touch on that layer only, so separate islands of one pour, or the net's pours on two layers, join each other only
through a via or TH pad (or other copper) that reaches both. An own-net track or arc lying in or touching an island
on its layer joins it too (edge within its half width, or an end inside the island and not in a void); this needs
the shapes column (no shapes: tracks are not joined). A track or arc joins only the islands it touches, never a
plane layer, so an isolated island with a track and no via to the rest of the net is reported (POURISLAND1). Without shapes (a context
from before the column, a contour the host could not read, a hatched pour of track pieces) the join is unverified
and `notes` says `pour coverage unknown`; the voids the pour cuts are only known through its pieces.
Counting: offline `UnRoutedNet` has one row per ratsnest line, as native: the minimum spanning tree over the net's
subnets (the main one plus each isolated group), weighed by the shortest distance between end points (pad and via
centres, track ends; at one point a pad names it before a via, a via before a track). Each row names the object on
the main side, then the object of the group it joins (`island` lists up to 8 of that group's objects,
`island_objects` the size, `mst_mm` the line length), so the hint `join B to A` follows the line. Rows = isolated
groups (CALIB9 C2: 3 = 3 native, same subnet pairs). Native may name another object pair of the same two subnets
(C2: via to via where a pad is nearer); calibration compares subnets, not object names.
`--plane-net NET` (repeatable) overrides the derived set. The reply lists `plane_nets` (`{net: source}`, e.g.
`plane layer GND1, pour Bottom Layer` or `--plane-net`). A context from before the `net` column/`pours` table
derives none.

Complete context: `etch copper check ... --board PCBDOC` reads `pcb.routing.context` from the host itself; a
paged reply cut at the default limit is read once more with its reported total (at most 20000 rows) and listed
under `inputs.context` as `host:PCBDOC`. A context saved with `etch call` stays paged (the default 400 rows) and a
cut one is still refused (`coverage.truncated`, `ok` false).

Plane connection: with `--rules` each via and through-hole pad of a `--plane-net` net takes its highest-priority
`PlaneConnect` rule (scope subset; `InRegion` tested at the object's centre): `Direct`/`Relief` join the plane,
`NoConnect` does not (UnRoutedNet then needs copper). Relief values are reported, not judged:
`coverage.plane_connect` (`source` `rule`/`mixed`/`native`/`assumed`, `objects_rule`, `objects_native`, `no_connect`,
`styles`, and per rule `style`, `conductor_width_mm`, `air_gap_mm`, `expansion_mm`, `entries`). Objects no rule judges
stay joined (left to native DRC); without `--rules` every drilled object joins (`assumed`). Whether the via span
reaches the plane layer is not modelled.

Refused joins: with `--rules` the check also reads `PlaneClearance` (default 0.2 mm when the file has none). A
plane-net via or through-hole pad that NO `PlaneConnect` rule covers does not join a plane layer when its copper is
closer than that clearance to another net's drilled object crossing the plane (that object's clearance void cuts
the join, as in Altium). Objects a `PlaneConnect` rule covers keep their join. Each refusal is listed under
`coverage.plane_connect.refused` (`object`, `net`, `layer`, `blocking`, `blocking_net`, `gap_mm`, `clearance_mm`,
`rule`), the clearance source under `coverage.plane_connect.plane_clearance`, and the count in its `summary`.
Without `--rules` nothing is refused (rules unknown).

Every length needs a unit (`0.15mm`); a bare number is refused with `BARE_LENGTH`. Diff pairs measure the through-path
(pads join at track ends inside their copper; ends from `--pair-end NET=PAD_A,PAD_B`, else the farthest pad pair);
`--pair-total` adds the uncoupled share of the total length. The reply holds counts per class and the first `--top`
rows (default 5, max 50, `truncated` marked); `--out FILE` writes every row. Exit codes: 0 clean, 1 blocking rows,
2 refused input (`COPPER_CHECK_INPUT_INVALID`, `BARE_LENGTH`; a missing copper, context or rules file is
`PATH_NOT_FOUND` on the CLI and on MCP).

Parity: on the Bench1 r3b board the pair lengths, coupled/uncoupled lengths and skew match the `signal.py` reference to
0.001 mm, and mask, hole-to-hole, unrouted and clearance counts agree. `signal.py` skips power nets, so a power-net via
in an SMD pad shows up only here. Against a native DRC of BENCH1 (pcb.drc, 444 rows; CHECK-2, offline over the saved
rows): `MinimumSolderMaskSliver` 109/109 and `UnRoutedNet` 28/28 match row for row (no native-only, no etch-only),
Clearance/HoleToHole 0/0; the native run reports no `ViasUnderSMD` rows, so etch's 10 via-in-pad rows (9 EP
array U1.49, 1 C6.2) match only with `rule_enabled` off. Silk and room rows are not copper and not checked. With
the board's rules (DRC-1B, `--rules` from `pcb.rules.export`, 45 rules) the same tables hold with 0 native-only rows;
with `--drc-options` the ViasUnderSMD rule is batch-off (the rule is on, but its kind is not in the native batch list)
and the 10 etch-only rows go away without `rule_enabled`.

## Copper fanout

`etch copper fanout CTX_JSON... --part U1` (MCP twin `etch_copper_fanout`, same function, same reply) plans the
fanout of one part offline: a stub and a via per signal pin, in copper IR (`--out` writes the bundle that
`etch copper check` and `etch apply-copper` read). Patterns (`--pattern`, default `auto`):

- `dogbone`: one via row, a straight stub out of the pad edge (leaded, SOIC, QFP at coarse pitch).
- `alternate`: fine pitch (pin pitch below via diameter + clearance): two staggered via rows at fixed distances,
  spread from the side's middle; each stub leaves the pad straight, turns 45 degrees, then runs out (arcs at turns, H197).
- `via-array`: a via grid inside an exposed pad (`--ep-pitch`, default 1mm; `--ep-tent`, default bottom); its vias
  are in their own pad by design (via_in_pad_ok).

`--side W|E|S|N|EP` (repeatable) and `--net` restrict the pins. Via size comes from the net's RoutingVias rule in the
context (else `--via-diameter` + `--via-hole`), stub width from the Width rule's preferred width (else `--width`,
default 0.2mm). Neck-down (SITE-1A8, H206): a stub that makes a blocking row at its preferred width and whose Width
rule has min < preferred necks to the widest width that clears (25 um steps, never below min) from the pad for as
short as needed (pad edge + 25 um steps), then runs at its preferred width; the Width rule judges min, so DRC accepts
the neck. Each necked site carries `neck` (`count`, `width_mm`, `length_mm` from the pad edge) and the reply lists
them under `necks` (plus `preferred_mm`, `min_mm`). min = preferred (or `--width`) means no neck.
Reserved sites: all sites are judged together by the copper check against the context's pads, `--copper` and each
other. A site whose stub or via makes a Clearance, ViasUnderSMD, HoleToHoleClearance, MinimumSolderMaskSliver or
ShortCircuit row is dropped and listed under `refused` (`FANOUT_SITE_REFUSED`, pin, rule, against, measured_mm,
required_mm). With `--tent auto` a mask sliver tents that via side instead of refusing it. Pad-pad rows of the board
itself are not the fanout's and are not counted. Exit 0 = every site planned and clean, 1 = refused sites, 2 = input.

Board rules (FANOUT-SCOPE1): `--rules FILE.RUL` (a `pcb.rules.export` file; MCP `rules`) sizes each stub with the
board's enabled Width rules in priority order, scoped by net, net class, layer and `InRegion` (bare mil): first at
the pad centre, then per stub segment (box = segment +- half width). Per-layer keys (`TOPLAYER_MINWIDTH`,
`_PREFWIDTH`, `_MAXWIDTH`) count only for a signal layer of the context; plane layers and layers the board does not
have use the board-wide values. A scope that cannot be judged offline refuses the site with
`FANOUT_RULE_SCOPE_UNSUPPORTED`; a stub crossing a region edge into limits with no common width with
`FANOUT_RULE_SCOPE_STRADDLE` (naming the rules); a segment outside its rule's min..max with `FANOUT_RULE_WIDTH`.
Sites carry `width_rule` and `width_mm`. The rules' MinimumSolderMaskSliver sets the sliver (`rules_mm.mask_sliver`),
so `--mask-sliver` with `--rules` is `FANOUT_RULES_CONFLICT`; an unreadable file is `FANOUT_RULES_INVALID` (exit 2).

Context coverage (SITE-1A9): a site is judged only against what the context holds. `pcb.routing.context` declares
the area its pads and obstacles cover (`obstacle_area_mm`); a component-scoped context covers the parts plus a small
margin, so vias placed beyond it would be planned through pads it never saw. A site whose via, stub and clearance
reach outside every declared area refuses the whole plan with `FANOUT_CONTEXT_UNCOVERED` (exit 2), naming the
needed area and the context's area: pull the context with the part's nets (or a region) instead. A context that
declares no area (offline fixtures) is taken as complete.

Several parts (SITE-1A9): `--part U1 --part X1` (MCP `part` as a list) plans the parts in order in one plan; the
sites of earlier parts are copper obstacles for later ones, the bundle holds one resource per net (a net shared by
parts, e.g. USB_D_N, carries every part's stubs and vias once, no duplicates) and the reply adds `parts`,
`shared_nets` and `part` on each site, neck and refused row (`patterns` per part). One part keeps the old reply.

Stored pull replies (SITE-1A9): `--copper` here, `--actual` of `plan-copper` and every copper input read the
`design.pcb.pull` reply as stored: the spill shape of a reply over 32 KiB (`result_file.local_path`), the job
envelope (`result`, `params.select`) and the raw reply with `copper_routes` are normalized inside
(`copper_ir.stored_form` -> `pull_reply`, members kept); no hand normalization step.

## Copper preview

`etch copper preview COPPER_JSON... --context CTX_JSON --out DIR` (MCP twin `etch_copper_preview`, same function
and reply; no Altium) renders the files `etch copper check` reads. `DIR/preview.svg` holds the whole copper; every
primitive carries `data-id` (the check's object labels: `NET:track#K`, `NET:via@X,Y`, pad refs), `data-net` and
`data-layer`. Crops are SVG + PNG with a 1024 px long edge:

- `--region X1,Y1,X2,Y2`: four lengths with units (`0mm,0mm,5mm,5mm`; bare numbers are `BARE_LENGTH`);
- `--focus-net NET` (repeatable): the net's copper and pads plus `--margin` (default `1mm`);
- `--focus-violations` with `--check FILE` (a check reply or its `--out` file): one crop per located row, max 20.

Without a crop flag one `overview` crop is written. Colours are Altium's defaults (black board, Top Layer red,
Bottom Layer blue, Multi-Layer grey, DRC green over the offending primitives); `--layer` limits the layers drawn
(Multi-Layer pads and spanning vias stay). An mm grid (step in `data-step-mm`) and pad names are drawn. Marker N
is row N of the check reply (`rows` of an `--out` file, else `top`). Each crop reports `region_mm` and
`mm_per_px`: `px = (x - region[0]) / mm_per_px`, `py = (region[3] - y) / mm_per_px`. `--no-png` writes SVGs only;
a missing rasterizer leaves `png: null` and a note. Errors: `COPPER_PREVIEW_INPUT_INVALID`,
`COPPER_PREVIEW_INPUT_NOT_FOUND`, `COPPER_PREVIEW_NET_UNKNOWN`, `COPPER_PREVIEW_LAYER_UNKNOWN`,
`COPPER_PREVIEW_REGION_INVALID`.

### Copper diff (`--diff`)

`etch copper preview --diff BEFORE AFTER --context CTX_JSON --out DIR [--html] [--max-move 2mm]` (MCP twin
`etch_copper_preview` with `diff: [BEFORE, AFTER]`, `html`, `max_move`; no Altium) draws two copper states per layer
in the same calibrated mm frame. BEFORE is copper JSON (pulled or desired) or a routing context (= no copper);
AFTER is copper JSON or an `etch plan-copper` plan, applied to BEFORE (unresolved drift ops are drawn as their
revert, with a note). Both sides pass the pull normalizer, so split pieces and reversed endpoints compare equal.
Every object gets one class:

- `unchanged`: identical (drawn dimmed);
- `moved` (amber): same net, kind, layer and width, shifted by at most `--max-move` (default `2mm`); the row
  carries `displacement_mm`, so a pure move is never reported as added + removed (arcs compare centre and ends);
- `changed` (amber): same net and kind within `--max-move`, other width, layer or via span;
- `added` (green) and `removed` (red, BEFORE drawn as a ghost).

`DIR/diff-<Layer>.svg` (+ PNG) per layer and `DIR/diff.json` (`counts`, all `rows`); the reply holds `counts`, a
`summary` line and the first 50 `changes` (`changes_total` gives the full number). `--html` writes
`DIR/diff.html`, one self-contained owner page: the summary line, one inline SVG per layer and a table of changed
objects (class, net, layer, kind, length before/after/delta in mm, displacement). A member-less pull
fails `COPPER_PULL_SUMMARY_ONLY` (pull again with `--members`).

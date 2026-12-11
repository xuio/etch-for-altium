# Route DSL: hand-drawn copper as Python

`etch_for_altium.design` (module `design.route`) lets you write hand-drawn copper as short Python and compiles it
to the copper IR that copper plan/apply and `etch copper check` read ([COPPER-WORKFLOW.md](COPPER-WORKFLOW.md)).
There is no auto-router: the agent (or a person) still decides every leg, bend and via. The DSL only takes care of
the coordinates. Paths are anchored to pads, so when a part moves, every route anchored to it moves too.

```python
from etch_for_altium.design import Placement, Routes, ViaStyle, at, compile_routes, mark, pad
from etch_for_altium.design.route import BOTTOM

r = Routes(width="0.2mm", style="45", vias={"v": ViaStyle("0.6mm", "0.3mm"),
                                            "t": ViaStyle("0.6mm", "0.3mm", tent=True)})
r.path("LED_R", pad("U1.19")).y("9.9mm").go("SW", "1.27279mm").to(pad("R11.1"))
r.path("NRST", pad("U1.7")).x("24.85mm").via("v").y("16.14mm").x("18.2mm").mark("t1")
r.path("NRST", mark("NRST.t1")).go("SW", "1.69706mm")
ir = compile_routes(r, Placement.from_context(ctx), rules=ctx.get("rules"))   # {"resources": [...], ...}
```

## API

| Name | What |
|---|---|
| `Routes(width=, style="45-arc", arc_radius="0.4mm", vias={}, bend=None)` | route source: defaults and paths in drawing order |
| `ViaStyle(diameter, hole, tent=False, span=(TOP, BOTTOM))` | a named via style, used by `.via(name)` |
| `Routes.path(net, start, layer=None, style=None)` | a new path; the layer defaults to the start mark's layer, else Top |
| `pad("U1.12")`, `pad("S1.2#1")` | pad centre; `#i` picks the i-th pad of that name (placement order) |
| `at(x, y)` | absolute board coordinates |
| `mark("NET.name")` | a point named by `.mark(name)` on an earlier path of that net |
| `anchor.off(dx, dy)` | offset any anchor |
| `Placement(pads)`, `Placement.from_context(ctx)` | pad centres in nm by `REF.PAD`; `from_context` reads a `pcb.routing.context` reply (pad rows and pad obstacles); `.moved(ref, dx, dy)` shifts one part |
| `compile_routes(routes, placement, rules=None)` | returns `{"resources": [copper IR net resources], "notes": [...], "nets": n}` |

Path legs:

- `.to(anchor, bend=None)`: to an anchor. The corner style inserts the bend.
- `.go(dir, length)`: a leg in a direction word (`E`, `NE`, `N`, ... `SE`) or integer degrees (counter-clockwise).
- `.x(v)` / `.y(v)`: runs horizontally or vertically to a coordinate (a length, or an anchor's x or y).
- `.at(x, y)`: a straight leg to exact coordinates, with no bend inserted. Use it where the corner is given.
- `.via(style)`: a via at the current point. The path continues on the other layer.
- `.mark(name)`: names the current point for branches. The corner stays sharp there.

Every length carries a unit (`"0.5mm"`, `"20mil"` or a `Length`). Bare numbers and floats are refused
(`BARE_LENGTH` / `FLOAT_QUANTITY`); offsets may be negative (`"-1mm"`). Widths come from the context's width rule
(the net row is preferred) or else the route default. Errors: `ROUTE_ANCHOR_SYNTAX`, `ROUTE_ANCHOR_UNKNOWN`,
`ROUTE_MARK_UNKNOWN`, `ROUTE_DIRECTION`, `ROUTE_STYLE`, `VIA_STYLE_UNKNOWN`.

## Corner styles

`style` is one of `45`, `45-arc`, `90`, `90-arc` or `any`. You can set it per `Routes` or per path. `45` inserts a
straight-first 45-degree bend. `45-arc` also rounds each corner with an arc of `arc_radius` (default 0.4 mm), and
the radius shrinks where legs are short. `any` keeps the legs exactly as written. The corner geometry is the same as
in `etch_routing_paths` (`legs`, `expand_corners`, `segments`).

## Idioms

- **Branches that start at a via.** Start the branch at the via's coordinates on the other layer and place the via
  first: `r.path("USB_D_P", at("12.35mm", "12.75mm"), BOTTOM).via("v")...`. If you only call `.via()` on a
  continuing path, a via that a branch starts from is never emitted, and the check shows it as `UnRoutedNet`.
- **Exact diagonals.** Write diagonal `go()` lengths with 6 decimals (`"0.848528mm"`), or end the leg with
  `.at(x, y)`. With 4 decimals, the following vias land 10-30 nm off the copper they should join.

## Resolver: `.auto()` (walkaround)

`.auto(anchor, through=[...])` solves the legs to `anchor` instead of drawing them. It walks around the obstacles
and hugs them. The legs are 0/45/90-degree segments on a 0.05 mm grid, the corners follow the path style, and
the same input always gives byte-identical output. The obstacles are pads, keepout rows, the existing copper
(`compile_routes(..., copper=[ir, ...])`), earlier paths and every via the source declares. Each is inflated by the
net-class clearance plus half the track width, inside `board_outline_mm` (else `obstacle_area_mm`). Pass the whole
board as `copper`: the existing copper of a net that has an `auto()` leg in this run is replaced (no obstacle),
the copper of every other net (hand copper, fixed routes) stays an obstacle. A net with an `auto()` leg whose
context pads the run's copper does not join into one island is named in the reply's `open` list (its pad islands)
and in a note: a leg that stops short of its pad or via shows up there before any live DRC.
`compile_routes` needs `context=` (a `pcb.routing.context` reply). `through=` waypoints are pinned: the path
passes through them in order. It is still not an auto-router (H71). The resolver stays on the path's layer. It
never adds vias, picks layers or orders nets. A leg it cannot solve raises a typed error that names the blocker:
`ROUTE_UNSOLVABLE`, `ROUTE_SOLVE_BLOCKED` (an anchor or waypoint inside an obstacle), `ROUTE_SOLVE_LIMIT`
(search budget, add a waypoint) or `ROUTE_SOLVE_CONTEXT` (no context). Where arc corners would cut the clearance,
that run falls back to sharp 45-degree corners and a note says so.

Bench1 (56 legs over the hand vias and layers, shortest leg first, 7 waypoints on 3 long edge-hugging legs):
17 of 18 signal nets were solved in 17.5 s, with 370 mm of copper against 438 mm by hand. The resolver added 0
ShortCircuit/Clearance rows that the hand routes do not have. The one net it did not solve is NRST: the hand via
sits inside the C14.2 clearance on Top and the +3V3 clearance on Bottom (the hand rows flag it too), and there
is no legal via spot within 1.5 mm that U1.7 can reach.

## Resolver mode: `shove` (opt-in)

The default mode is `walkaround` and its output is byte-identical to a compile without a mode. `mode="shove"`
on `Routes(...)` (every path), `Routes(modes={key: mode})` with a net name or the header's `NetClass` object as
key (`modes={NetClass("USB", "USB_DP", "USB_DM"): "shove", "USB_DM": "walkaround"}`: every net of the class, a
net key wins over a class key, two classes giving one net different modes raise `ROUTE_MODE`) or
`path(..., mode=...)` (one path, wins) lets a path's `.auto()` legs push earlier resolver-owned routes of other
nets aside instead of walking around them. One level only: a displaced route is re-solved around the head and
must not need to push a third route. What can move: `.auto()` legs of earlier paths and vias declared
`.via(style, push=True)` between two auto legs (a discrete move, the anchor before it becomes a hint). What never
moves: pads, keepouts, existing copper, paths with `fixed=True`, `through=` waypoints and vias without
`push=True` (those are the author's). When the head finds nothing movable in its way, or a displaced route cannot
be re-solved, the path falls back to walkaround, the other routes stay byte-identical and a note gives the reason.
The reply then carries `shove`: one record per shove path with `status` (`shoved` / `walkaround`), `reason` and
`displaced` (net, path, `depth`, length before/after and `delta_nm`, `displacement_nm` = the farthest point of the
new route from the old copper or the longest via move, `springback`, `vias_moved` from/to) and `drc` (`checked`,
`violations`). A bad mode raises `ROUTE_MODE`.

Springback: a displaced route keeps its original leg wherever the field still allows it and re-solves only the
blocked span, padded by 1 mm (`springback: true`); when the whole leg is blocked it re-solves end to end. When the
head later walks around instead, the route stays on its original, byte for byte.

Depth: a displaced route that cannot move on its own (unsolvable, or over `max_displacement`) is re-solved
through the movable routes behind it, which are displaced in the next wave (`depth` 2, 3, ...), up to
`max_depth` waves; `max_routes` counts every displaced route of all waves.

Offline DRC subset: after the last wave, every track and arc piece of the head and of each displaced route is
checked against the field (pads, keepouts, outline, every other route; clearance rules) and against the
all-layer width rule bounds (`min` / `max`). Any violation falls back to walkaround with `reason`
`offline DRC after shove: ...`, and the record keeps `drc`.

Pairs (`Routes(pairs=[...])`): a hit pair member moves together with its partner and both keep their gap.
Each member is auto legs joined by vias (no waypoints, drawn segments or `push=True` vias), both members
have the same leg count and leg k of each runs on the same layer. The pair is shoved leg by leg: a leg pair
the head leaves free keeps its legs, the vias stay where the author put them. A leg pair that cannot move
refuses the whole pair (no partial pair; walkaround with a `pair <name> leg <k>: ...` reason that ends
`blocked by <label>`, the first obstacle on the side the head pushes the pair to). The pair's own vias are
obstacles for its centreline: it never turns back behind them.

Limits (`Routes(shove_limits={...})`, defaults `max_routes=4`, `max_displacement="5mm"`, `max_depth=1`): a head
that would displace more routes than `max_routes`, or move a route or via farther than `max_displacement`, falls
back to walkaround; its record then has `status: walkaround`, `reason` (`over limit <name>: ...`) and
`limit: {name, value, max}`. `max_depth` takes 1..8; a bad limit raises
`ROUTE_SHOVE_LIMIT`.

Shove with `lock=`: the head's legs are locked under `<leg key>^head` (their fingerprint also says which routes
the head sees through), each displaced leg under `<leg key>^by<head net>#<n>` with `shoved_by: "<head net>#<n>"`
in the lock file. A displaced leg's fingerprint holds the head's copper, so a changed head or a change in the
head's area re-solves it; a second unchanged run reuses every leg, and the reply's `lock.shoved` maps each
displaced leg to its head. Legs solved for a shove attempt that fell back stay in the lock too, so the fallback
replays without solving.

## Resolver lock file: `lock=` (solve once, reuse)

`compile_routes(routes, placement, context=ctx, lock="Board.routes.lock.json")` stores every solved `auto()` leg
in a lock file next to the source (owner H199). The file is canonical JSON (sorted keys, indent 1), schema
`etch.routes.lock` version 1, lengths with units (`"12.35mm"`). Each leg has a stable key
(`<net>#<path ordinal in the net>.<leg ordinal>><target anchor>`, e.g. `I2C.SDA#2.0>pad U1.19`), its net, layer,
width, points and an input fingerprint: `sha256` over the leg spec (ends, width, layer, grid, margin, search
limit), the board bounds, and every obstacle that can judge the leg (same layer, other net or keepout) whose box
meets the leg's search window (leg box + margin) inflated by the clearance reach, each with the clearance that
applies to it.

- Fingerprint equal: the stored points are reused. The resolver is deterministic and the fingerprint covers all it
  reads, so reuse is byte-identical to a fresh solve (tested; Bench1: 61/61 legs reused, identical resources).
- Fingerprint changed or leg new: that leg is re-solved; earlier re-solved legs are obstacles of later legs, so a
  change ripples only as far as the copper it moves.
- `frozen=True` (CI, bench): any leg that would be re-solved, or a lock leg the source no longer has, raises
  `ROUTE_LOCK_STALE` naming the legs; the lock file is not written. `relock=True` re-solves every leg. Both
  together, or either without `lock=`: `ROUTE_LOCK_MODE`. A malformed lock or another schema/version: `ROUTE_LOCK_INVALID`.
- The reply carries `lock`: `resolved`, `reused`, `stale` (had an entry with another fingerprint), `dropped` leg
  ids, `counts`, `written` (False when the bytes did not change) and `changes` (old vs new points per re-solved
  leg). `route_lock.lock_change_copper(reply["lock"])` turns `changes` into (before, after) copper for
  `copper_preview.diff` (VIEW-1B), so the preview lists exactly the re-solved legs.

Bench1 (54 legs + 7 waypoints = 61 lock legs, 17 nets, Mac): first solve 15.0 s; second run 0.12 s, 61 reused,
lock bytes unchanged; C9 moved 0.3 mm: 18 legs re-solved, 43 reused, 6.4 s, result byte-identical to a full
relock of the moved board (23.7 s).

## Verify pass: `refused` (ROUTE-VERIFY1)

Whenever `context` is given, `compile_routes` checks every emitted member of path n against pads, keepouts, the
kept input copper and the earlier paths that were not refused, with the copper check's exact clearance (a via counts
on all layers). A clashing path is refused whole: its copper is left out of `resources` and `reply["refused"]`
lists `{code, edge, net, path, member, object, gap_nm, required_nm}`, code `ROUTE_VERIFY_SHORT` (touching) or
`ROUTE_VERIFY_CLEARANCE`, with a note. No `refused` key means nothing was refused. Refusals are reply rows, never
raised; the caller re-plans the listed edges.

Input copper: the copper of every net with an `.auto()` leg is dropped from the field for all paths (this run
solves those nets again), so apply the reply as a replacement of those nets. Other nets' copper stays an obstacle
and is never returned.

`keep_input_copper=True` (ROUTE-KEEP1, default off) keeps the input copper of the solved nets in place instead:
it stays in the field (an obstacle for other nets, joinable by its own net's new legs, judged by the verify pass),
and each solved net's resource lists it first, unchanged and not merged with the new legs, then the new copper;
a note `keep_input_copper: <net> <n> kept, ...` says how much. Applying the reply as a replacement therefore
keeps the old copper, and a caller that only adds edges needs no re-declared fixed paths. A new leg that clashes
with kept copper is refused per edge (`refused`), never emitted as a short. With the option off the reply is
byte-identical to before.

compile_routes never emits a track lying inside a longer track of the same net, layer and width (BATCH-FIX6;
`plan-copper` refuses such a file with `COPPER_TRACK_CONTAINED`): after the keep merge the inner track is
dropped (kept input copper included) and a note `<net>: <n> track(s) inside a longer same-layer, same-width
track dropped` says so. The copper covered is unchanged.

Bench1r signal set (Mac): per-net compile 37 edges, 12 paths refused (8 short, 4 clearance); one compile 38
edges, 10 refused (8 short, 2 clearance). Copper-check ShortCircuit and Clearance rows drop from 34 / 49 and
36 / 46 to 0 / 0.

Sub-feature fillets (COMPILE-FILLET1/2): an arc corner whose radius, reduced because a leg is short, falls below
`min_feature` (default `DEFAULT_MIN_FEATURE_NM`, 0.1 mm; width rules do not change it), or that would leave a leg
piece shorter than that, is emitted as a plain corner instead of a sliver arc that Altium would re-cut. Every such
corner is listed in `reply["plain_corners"]` as `{net, layer, at_nm, radius_nm, reason, min_feature_nm}` (`reason`
`radius` or `leg`; the key is always present, empty when none) and adds a note. Reduced fillets and leg pieces of
at least 0.1 mm stay as before. `compile_routes(..., min_feature="0.2mm")` overrides the threshold.

## Routability report: `route_feasibility` / `etch copper feasibility` (ROUTE-FEAS1)

An offline debug tool, advisory only: it measures and explains, it never draws copper and never blocks.
`route_feasibility(context, copper, *, nets=None, skip_nets=(), edges=None, grid="0.1mm", margin="3mm",
escape="1.5mm", gap_max="1.5mm", budget=60000)` (in `etch_for_altium.design.feasibility`) reads a
`pcb.routing.context` reply and the copper IR on the board, builds the same obstacle field and rules as
`compile_routes` (pads, keepouts, copper, outline, the clearance table, the Width and RoutingVias rules) and reports
the connections the copper leaves open (per net, pad islands joined by an MST, as a ratsnest would; or `edges=`):

- `gaps` (a): per signal layer, a passage between two obstacles (or one and the outline) no wider than `gap_max`
  whose straight gate is crossed by more open ratsnest lines than tracks of the rule width + clearance fit:
  `capacity`, `demand`, `over`, the two bounding objects (`between`) and their nets, the edges. Demand counts the
  straight line, so an edge may still go round: read it as congestion, not as a wall. Code `ROUTE_FEAS_GAP_OVER`.
- `escapes` (b): each SMD pad of an open edge reaches a via site (the net's via, clear on every signal layer and
  outside the pad itself) within `escape`; a through-hole pad or a pad whose island already has a via passes. Else
  `ROUTE_FEAS_ESCAPE_BLOCKED` with the objects that stopped the search.
- `edges` (c): per open edge, a grid search on all signal layers with vias of the net's rule (no via inside an SMD
  pad), one net at a time, within `margin` of the edge box: `possible` true (`layers`, `vias`, `how`), false
  (`ROUTE_FEAS_NO_PATH`) or null (`ROUTE_FEAS_LIMIT`, budget ran out). On false, the search runs again with the
  routed copper (tracks, arcs, vias) of each of the four most-hit other nets removed in turn; the first net whose
  removal opens the edge is `wall_net` and `wall` lists the pieces of it the new path crosses (what to move).
  When no single net opens it, each pair of those nets is tried (a multi-net wall, e.g. two nets sharing one cut):
  `wall_nets` names the net or the pair (`wall_net` only for one net) and `wall` the pieces of both. When nothing
  opens it, `wall` = the objects both searches hit most often; `pocket` = the endpoints' own parts' pads.
- ROUTE-FEAS3: `wall` lists EVERY piece of the wall net(s) the new path comes too close to (not only the first
  object per grid step: removing only the first left the edge closed); `wall_opens` = true when removing exactly
  those pieces lets the search through (checked, not assumed).
- `shared_gap` (d, joint scoring, ROUTE-FEAS3): edges found possible alone are scored together. When the paths of
  two edges of different nets pass one gate (a passage up to `gap_max`, as in (a)) that fits fewer tracks than cross
  it, and one edge no longer routes once the other's path is laid as copper, each of the two rows gets a
  `ROUTE_FEAS_SHARED_GAP` note: the narrowest such gate (`layer`, `between`, `gap_mm`, `capacity`, `gate_mm`) and
  `with` = the other edges. Read "possible" there as "possible, but not together with". `summary.shared_gap` counts
  the rows with a note.
- Stable object keys (ROUTE-FEAS3): copper labels are member-list indices (`NET via K`), so removing one piece on a
  copy renames the later ones. Every row also carries the content key of each named object (`wall_keys`,
  `blocker_keys` on blocked escapes, `between_keys` on gaps and shared gaps): `NET kind LAYER geometry` in mm
  (track `x1,y1>x2,y2` with sorted ends, via `x,y`, arc `cx,cy rR a0>a1` degrees); pads, keepouts and the outline
  keep their label as key. Compare keys, not labels, across copies.
- `via_sites` (e, ROUTE-FEAS4): per SMD pad of an open edge, every legal via site within `escape` of the pad:
  grid points (`grid`, anchored at the pad centre) where the net's via (`via` rule `preferred_d` and
  `preferred_hole`, default 0.6 / 0.3 mm) clears every other-net object on every signal layer by the clearance
  rule, its hole lies outside every pad, and a track of the net's width reaches it from the pad on the pad layer
  (or the annulus touches the pad). Pad sizes are the context's, already in board orientation: a 90-degree pad is
  never swapped. Own-net pads and copper never block; the annulus may touch them (`contact` lists the own-net pads
  the nearest site touches). Points whose hole falls in the pad itself are no candidates. Row: `via_d_mm`,
  `hole_mm`, `reach_mm`, `count`, `nearest_mm` / `nearest_dist_mm` (null when none), `unreachable` (clear but not
  reached), `refused_count`, `refused_by` (content key -> refused candidates, most first) and `refused` = the 8
  nearest refused candidates (`at_mm`, `dist_mm`, `why` clearance / hole_in_pad, `blocker_keys`). Code
  `ROUTE_FEAS_VIA_SITES` or `ROUTE_FEAS_NO_VIA_SITE`; `summary.no_via_site` counts the pads without one.
- Explicit `edges` may end on a via (ROUTE-FEAS2): the via's copper label of the edge's net (`NET via K`, as in
  the copper IR) or a free via site `via@X,Y` (mm, the net's via rule); a via end reaches every signal layer and
  has no escape row.

The reply also carries `summary`, a short `text` table and `report_sha256` (same input, same report). The model
decides what to move or route; the report only names where and why. CLI: `etch copper feasibility CONTEXT_JSON
--copper board.ir.json [--net/--skip-net/--edge NET:PAD:PAD/--grid/--margin/--escape/--gap-max/--budget/--out]`;
exit 0 with any findings, 2 on bad input (`ROUTE_FEAS_INPUT`).

## Placement what-if: `placement_whatif` / `etch copper whatif` (ROUTE-FEAS2)

`placement_whatif(context, copper=(), *, moves=(), nets=None, skip_nets=(), cell="2mm", crossing=None, top=20,
hint=True)` scores model-proposed moves; it never moves a part and never picks a placement (no optimiser).
Each move `{"ref": "U1", "dx_mm": 1.5, "dy_mm": 0, "rotate": 90}` turns the part's pads counter-clockwise about
the centre of their box, then shifts them, and is scored alone against `before`:

- `before` / `after`: open ratsnest edges (as in `route_feasibility`), total length, `crossings` (pairs of lines
  of different nets that cross) and `score` = length + crossings x `crossing` (default 2 mm; lower is better).
  The copper stays where it is: a moved pad leaves its copper behind, so leave `copper` out for a pads-only view.
- `delta` with `ROUTE_WHATIF_GAIN` / `_LOSS` / `_NEUTRAL`; `overlaps` (`ROUTE_WHATIF_OVERLAP`): moved pads on
  another part's pad (shared layer) or off the board.
- `rotation_hint` (`hint_only`: never applied): the best of the four rotations at the proposed spot, with all four
  `scores`.
- `combined` (more than one move): all moves together. `congestion`: the busiest `cell` squares by ratsnest lines
  through them (`count`, `nets`), busiest first, then by y and x; `before` and, with moves, `after`.

`text` is a short table and `report_sha256` covers the JSON. CLI: `etch copper whatif CONTEXT_JSON [--copper
board.ir.json] --move U1:1.5,0,90 [--move ...] [--net/--skip-net/--cell/--crossing/--top/--no-hint/--out]`; exit 0
with a report, 2 on bad input (`ROUTE_WHATIF_INPUT`).

## Bench1 example and copper-check numbers

Bench1 signal copper (18 nets, the same waypoints and vias as the hand-written route file) is 44 lines in the DSL,
against 93 lines by hand (47 %). It was compiled against the Bench1 route1 placement and run through `etch copper
check` with the desired copper, the routing context and the via sites:

| Source | Clearance rows / pairs | ShortCircuit rows / pairs | UnRoutedNet |
|---|---|---|---|
| hand routes | 9 / 9 | 8 / 8 | 36 |
| DSL, style `45` | 9 / 9 | 8 / 8 | 36 |
| DSL, style `45-arc` | 47 / 11 | 35 / 8 | 36 |

With style `45`, the DSL reproduces the hand row set exactly (symmetric difference 0). All remaining rows are in
the hand baseline too: signal copper that crosses power tracks, a 0.5 mm mismatch between the context and the bench
at one capacitor, and USB vias next to VBUS. `UnRoutedNet` 36 is there because the offline context has no power
copper or pours. With `45-arc`, the rows are at the same sites. The extra rows come from the check, which reports
one row per arc sample, while Altium reports one per object pair. Moving one part (`Placement.moved`) shifts every
route anchored to it by the same amount in both styles.

"""Error-code registry: for every error code etch emits (client and host), whether the same call can be retried as
is (``retryable``) and the call that usually follows (``next``, as an MCP call and its CLI twin), or no next call
with the reason. One source: the MCP replies, ``etch call``/verb ``--json`` errors and docs/ERROR-CODES.md read it.

A code is declared explicitly in ``CODES`` or by its family (``FAMILIES``: suffix, prefix or exact rules, first match
wins). tests/test_error_registry.py fails on an emitted code that resolves to neither.
"""
from __future__ import annotations

import re
from contextvars import ContextVar
from typing import Any

#: The action/verb the current CLI command runs (`etch call X`), for replies that do not name it themselves.
CALL_NAME: ContextVar[str] = ContextVar("etch_error_call_name", default="")

#: Next-call kinds -> (MCP call, CLI command). ``{name}`` = the action or verb the error came from, ``{plan}`` = the
#: plan action of an apply, ``{job}`` = the job id.
NEXT: dict[str, tuple[str, str]] = {
    "describe": ("etch_describe name={name}", "etch describe {name}"),
    "replan": ("etch_exec name={plan}", "etch call {plan}"),
    "status": ("etch_status", "etch status"),
    "doctor": ("etch_doctor", "etch doctor"),
    "job": ("etch_job job_id={job}", "etch job {job} --wait"),
    "wait": ("etch_wait_idle", "etch host wait-idle"),
    "search": ("etch_search query={name}", "etch search {name}"),
}

#: Why a family or code has no next call (the reason the registry declares instead).
_FIX_INPUT = "the input names something that does not exist or cannot be used; correct the value"
_USER = "needs the user (approval, an interactive step or a setting); the reply names the step"
_INSPECT = "the operation ran and failed; read message/details (and the job diagnostics) before changing anything"
_EXISTS = "the target already exists or clashes; choose another target or pass the overwrite option"
_STATE = "the design is not in the state this call needs; read message/details"
_INTERNAL = "an internal or integrity fault; report it with the job id"
_COMPONENT_LOCKED = "the part is locked in the design; unlock it first (design.pcb locked:false), then call again"

#: (retryable, next kind or None, reason when next is None)
Entry = tuple[bool, "str | None", str]

#: Explicit codes (checked before the families).
CODES: dict[str, Entry] = {
    # etch_for_altium.design (IR-1): design source errors, raised offline before any Altium call
    "ADD_TWICE": (False, None, "a Part or Module object was added twice; create a new instance per address"),
    "MODULE_BUILT_TWICE": (False, None, _INTERNAL),
    # copper apply (B23): a grid finer than AD26's 2.54 nm coord round trip cannot verify a native write exactly
    "GRID_TOO_FINE": (False, None, "copper grid_nm is below 5 nm; re-plan the copper with grid_nm >= 5"),
    # copper apply iterative (H172): drc_mode report/gate, accepted_drc in the IR, restore from a receipt
    "ROUTE_DIRECTION": (False, None, "go() takes a direction word (see the route DSL DIRECTIONS) or integer degrees; fix the route source"),
    "ROUTE_STYLE": (False, None, "route style must be one of the route DSL STYLES; fix the route source"),
    # route DSL resolver (ROUTE-DSL1B, H198): Path.auto() walkaround legs
    "ROUTE_SOLVE_CONTEXT": (False, None, "auto() legs need compile_routes(..., context=<pcb.routing.context reply>)"),
    "ROUTE_SOLVE_BLOCKED": (False, None, "an auto() anchor or waypoint sits inside an obstacle plus clearance; move it"),
    "ROUTE_UNSOLVABLE": (False, None, "no same-layer path around the named obstacle; the resolver adds no vias or "
                         "layers: add a waypoint or a via, or move parts"),
    "ROUTE_SOLVE_LIMIT": (False, None, "the resolver search budget ran out; add a waypoint or a smaller margin"),
    "ROUTE_LOCK_STALE": (False, None, "frozen route lock: the named legs changed area or spec; compile without frozen to re-solve them"),
    "ROUTE_LOCK_INVALID": (False, None, "the route lock file is unreadable or not etch.routes.lock v1; delete it or relock"),
    "ROUTE_LOCK_MODE": (False, None, "frozen and relock exclude each other and need a lock= path"),
    "ROUTE_MODE": (False, None, "the resolver mode is walkaround (default) or shove; fix the mode= / modes= value"),
    "ROUTE_CHANGE_UNRELATED": (False, None, "a declared or carried route changed on a net no moved pad touches; move it in its own change set"),
    "ROUTE_DECLARED_INVALID": (False, None, "a placement file's declared route needs a unique pcb/route/* address and valid segments"),
    "ROUTE_MEMBER_INVALID": (False, None, "a route member is not writable (kind, per-kind fields, integer *_nm, [x, y] "
                             "points, boolean tenting, the route's own net); fix the member in the route file"),
    "ROUTE_MEMBER_NET_UNKNOWN": (False, None, "the route's net is no pcb/net/* resource of the desired bundle; pull "
                                 "again or fix the route address"),
    "ROUTE_OPERATION_UNSUPPORTED": (False, None, "a route applies only as an update of observed copper; pull first, "
                                    "then change the observed route"),
    "ROUTE_SHOVE_LIMIT": (False, None, "shove_limits takes max_routes (int >= 0), max_displacement (a length) and "
                          "max_depth (int 1..8); fix the value"),
    # route DSL verify pass (ROUTE-VERIFY1): reply["refused"] rows, not raised
    "ROUTE_VERIFY_SHORT": (False, None, "a compiled path touches foreign copper and was left out (reply refused); "
                           "add a waypoint, a via or a fixed leg, or move parts"),
    "ROUTE_VERIFY_CLEARANCE": (False, None, "a compiled path breaks the clearance to foreign copper and was left out "
                               "(reply refused); add a waypoint or move parts"),
    "ROUTE_SHOVE_PAIR": (False, None, "pairs takes DiffPair objects or 2-tuples of two different net names, each net "
                         "in one pair; fix the pairs= value"),
    "POUR_INVALID": (False, None, "Pour(name, net=, layer=, outline=, order=) got a bad argument; fix the pours() source"),
    "POUR_DUPLICATE": (False, None, "two pours share a name (case-insensitive); rename one in pours()"),
    "POUR_ORDER_INVALID": (False, None, "pour orders must be ints 1..N, each once; fix order= in pours()"),
    "POUR_NET_UNKNOWN": (False, None, "the pour net is not a net of the design or the pulled board; fix net= or add the net"),
    "POUR_LAYER_INVALID": (False, None, "the pour layer is not a signal copper layer of the stackup; fix layer="),
    "POUR_OUTLINE_UNKNOWN": (False, None, "board_margin() needs a header outline; declare the board outline first"),
    "POUR_MARGIN_TOO_LARGE": (False, None, "the board_margin inset collapses the outline; use a smaller margin"),
    "POUR_OUTSIDE_OUTLINE": (False, None, "a pour vertex lies outside the board outline; move it inside"),
    "POUR_AMBIGUOUS": (False, None, "several pulled polygons carry the pour name; rename or remove the extra ones in Altium"),
    "POUR_MOVED_CONFLICT": (False, None, "the project state owns both the moved block's from and to addresses; drop the moved block or the stale row"),
    "POUR_MOVED_DECLARED": (False, None, "the moved block's from pour is still declared in pours(); drop that pour or the moved entry"),
    "POUR_MOVED_INVALID": (False, None, "moved() must return Moved(from_, to) with two different pour names, each from once"),
    "POUR_MOVED_UNKNOWN": (False, None, "the moved block's to is not a declared pour, or the project state has no row at its from address"),
    "BOARD_PLACE_OFF_BOARD": (False, None, "a placement move puts the part outside the board outline; fix its at_nm"),
    "BOARD_PLACE_OUT_OF_RANGE": (False, None, "a placement move is beyond Altium's 100 in workspace; fix its at_nm"),
    "PCBDOC_READ_ONLY": (False, None, "the target PcbDoc is read-only; clear the read-only attribute, then apply again"),
    "STATE_RESTORE_NO_JOURNAL": (False, None, "no state restore journal: only a place whose state restore failed after a rollback keeps one; re-read the board (etch board place --dry-run)"),
    "STATE_RESTORE_SNAPSHOT_MISSING": (False, None, "the kept pre-apply state file is gone; pass --snapshot <path> to a copy with the journal's snapshot_sha256"),
    "STATE_RESTORE_SNAPSHOT_MISMATCH": (False, None, "the snapshot bytes do not hash to the journal's snapshot_sha256; pass the right file or re-read the board"),
    "STATE_RESTORE_PCBDOC_CHANGED": (False, None, "the PcbDoc changed since the rollback the journal recorded; the snapshot no longer fits, re-read the board (etch board place --dry-run)"),
    "POUR_PLAN_INVALID": (False, None, "--pours takes the compiled <board>.pours.json (org.etch.pcb-pour-plan); recompile"),
    "COPPER_DRC_MODE_INVALID": (False, None, "drc_mode is report (default, keeps the write) or gate; fix the value"),
    "COPPER_DRC_MODE_CONFLICT": (False, None, "drc_allowed_new is a gate-only alias; pass drc_mode gate or list the "
                                 "rows in the IR's accepted_drc"),
    "COPPER_DRC_ALLOWED_INVALID": (False, None, "drc_allowed_new must be an integer >= 0"),
    "COPPER_APPLY_STEP_FAILED": (False, None, "a native step of design.pcb.copper.apply failed (details.step names it); "
                                 "the board was restored from the backup; report the step and the message"),
    "COPPER_FAULT_AFTER_INVALID": (False, None, "fault_after accepts only \"drc\" (rollback canary) and needs drc true"),
    "COPPER_PLAN_HASH_MISMATCH": (False, None, "409, design.pcb.copper.apply recomputed nets_hash (DesignMerkle "
                                "canonical form of the received nets, host copper_apply.nets_hash) and it "
                                "differs; nothing was opened or written; re-plan and send the nets with "
                                "their own hash"),
    "COPPER_TRACK_CONTAINED": (False, None, "the desired copper has a track lying inside a longer track of the same "
                               "net, layer and width (Altium keeps only one); delete the inner track named in "
                               "the message (when the message says the tracks already exist on the board, drop them "
                               "from the desired file), then plan again"),
    "COPPER_ACCEPTED_INVALID": (False, None, "every accepted_drc entry in the IR needs rule, reason and address or "
                                "object; fix the IR"),
    # COPPER-MAP (B26/B27): accepted object entries counted natively on the after-write DRC; member pulls only
    "COPPER_DRC_ACCEPTED_INVALID": (False, None, "drc_accepted is a list of {rule, object} strings; fix the entries"),
    "COPPER_ADDRESS_DUPLICATE": (False, None, "two copper resources share one address; merge their members into one "
                                 "resource and plan again"),
    "COPPER_PULL_SUMMARY_ONLY": (False, None, "the actual copper is a summaries-only pull; pull again with --members "
                                 "and re-run plan-copper"),
    # TENT-1: copper IR via tenting
    "COPPER_VIA_TENT_INVALID": (False, None, "tent_top/tent_bottom are booleans on via members only; fix the IR"),
    "COPPER_VIA_TENT_NOT_PERSISTED": (False, None, "a requested via tent did not read back after save/reopen; the write was rolled back, see details.vias[].trace"),
    # NETCLASSEN3: a net class's enabled state is session-only in Altium (no field in the saved PcbDoc)
    "NET_CLASS_ENABLED_NOT_PERSISTED": (False, None, "Altium does not save a net class's enabled state; drop "
                                        "enabled:false and leave the class out of the rule's scope instead"),
    # UX-1 (SYM-FIX1C): name the new parameter in the registry hint too, not only in the host message
    "INSPECTION_PARAMETER_RENAMED": (False, None, "schematic.inspect: max_primitives was renamed to page_limit (with "
                                     "page_offset for the next page); resend with page_limit"),
    # UX-1: a pull path without a known suffix (often cut by a shell echo at a backslash-c)
    "PATH_TYPE_UNSUPPORTED": (False, None, "pass a design file path with one of the listed suffixes; a path cut short "
                              "by a shell echo (backslash-c) has no suffix: build it with printf '%s'"),
    # COPPER-MAP2 (B28): plan-copper inputs named, never a traceback
    "COPPER_INPUT_NOT_FOUND": (False, None, "no file at the resolved path (relative paths resolve against the caller's "
                               "folder, ETCH_CALLER_CWD, else the working directory); pass an absolute path"),
    # etch copper digest / freemap (DIGEST-1): offline board context, refused before any output
    # etch copper check (CHECK-1B): offline copper checker inputs
    # (HINTS-1: a missing copper/context/rules file is PATH_NOT_FOUND, as on the CLI; COPPER_CHECK_INPUT_NOT_FOUND is gone)
    "COPPER_CHECK_INPUT_INVALID": (False, None, "pass a pull-copper --members reply (or copper IR) and mm contexts; "
                                   "pair ends as NET=PAD_A,PAD_B"),
    # ORIGIN1: a context's pads must be placed in the same frame as the (absolute) members pull copper
    "COPPER_FRAME_UNKNOWN": (False, None, "a board-frame context needs board_origin_nm [x, y]; read pcb.routing.context "
                             "again (it carries the origin) or pass a context without frame (read as absolute)"),
    "COPPER_FRAME_MISMATCH": (False, None, "the contexts name different board origins; pass contexts of one board "
                              "read in one frame"),
    # route feasibility report (ROUTE-FEAS1): ROUTE_FEAS_INPUT refuses bad input; the others are advisory row codes
    "ROUTE_FEAS_INPUT": (False, None, "pass a pcb.routing.context reply, copper IR docs and edges as NET:END:END (a pad in the context, NET via K from the copper or via@X,Y in mm)"),
    "ROUTE_FEAS_GAP_OVER": (False, None, "advisory: more open edges cross this gap than tracks fit; route some round it, on another layer or move a bounding object"),
    "ROUTE_FEAS_ESCAPE_BLOCKED": (False, None, "advisory: the pad reaches no free via site; free the named blockers or escape on the pad layer by hand"),
    "ROUTE_FEAS_NO_PATH": (False, None, "advisory: no path through free space on the signal layers; move or reroute a named wall object"),
    "ROUTE_FEAS_SHARED_GAP": (False, None, "advisory: this edge and the named others each pass only through this gap, which fits fewer tracks; choose which one takes it or widen the gap"),
    "ROUTE_FEAS_VIA_SITES": (False, None, "advisory: legal via sites exist within reach of the pad; the nearest is named, place the via there"),
    "ROUTE_FEAS_NO_VIA_SITE": (False, None, "advisory: no legal via site within reach of the pad; move or remove the objects named in refused_by"),
    "ROUTE_WHATIF_INPUT": (False, None, "pass a pcb.routing.context reply and moves as REF:DX,DY[,ROT] for parts with pads in the context"),
    "ROUTE_WHATIF_GAIN": (False, None, "advisory: the proposed move lowers the ratsnest score (length + crossings); the model decides whether to place it"),
    "ROUTE_WHATIF_LOSS": (False, None, "advisory: the proposed move raises the ratsnest score; try the rotation hint or another spot"),
    "ROUTE_WHATIF_NEUTRAL": (False, None, "advisory: the proposed move leaves the ratsnest score unchanged"),
    "ROUTE_WHATIF_OVERLAP": (False, None, "advisory: a moved pad lands on another part's pad or off the board; shift the move"),
    "ROUTE_FEAS_LIMIT": (False, None, "advisory: the search budget ran out; raise --budget or check a smaller --margin"),
    # etch copper fanout (SITE-1): refused before any planning
    "FANOUT_PART_UNKNOWN": (False, None, "pass a designator whose pads are in the context (pcb.routing.context)"),
    "FANOUT_CONTEXT_UNCOVERED": (False, None, "pull pcb.routing.context with a scope covering the named area (the part's nets or a region)"),
    "FANOUT_RULES_CONFLICT": (False, None, "pass either a rules file or mask_sliver (the rules file sets the sliver)"),
    "FANOUT_RULES_INVALID": (False, None, "pass a .RUL file written by pcb.rules.export"),
    # bom.validate (BATCH-FIX21 F29): a native .BomDoc or spreadsheet is refused before any parse
    "BOM_FORMAT_UNSUPPORTED": (False, None, "write the table with bom.export (format json with grouped=false, or csv) and pass that file as bom_path"),
    "FANOUT_RULE_SCOPE_UNSUPPORTED": (False, None, "a board Width rule scope outside the offline subset may match the site: simplify the scope or route the pin by hand"),
    "FANOUT_RULE_SCOPE_STRADDLE": (False, None, "the stub crosses Width rule scopes whose limits do not overlap: widen one rule or move its region"),
    "FANOUT_RULE_WIDTH": (False, None, "a stub width outside its board Width rule limits: fix the rule or the width option"),
    "FANOUT_PATTERN_INVALID": (False, None, "pattern: auto, dogbone, alternate or via-array (via-array: exposed pad only)"),
    "FANOUT_TENT_INVALID": (False, None, "tent: none, top, bottom, both or auto; ep_tent: none, top, bottom or both"),
    "FANOUT_SIDE_INVALID": (False, None, "side: W, E, S, N or EP"),
    "FANOUT_VIA_SIZE_MISSING": (False, None, "pass a context with a RoutingVias rule, or via_diameter and via_hole with units"),
    "DIGEST_INPUT_INVALID": (False, None, "pass the pcb.routing.context reply (and the pull-copper reply) as written"),
    "DIGEST_UNKNOWN_NET": (False, None, "a --nets name is not on the board; use a name from the digest"),
    "DIGEST_UNKNOWN_PART": (False, None, "a --parts designator is not on the board; use one from the digest"),
    "DIGEST_UNKNOWN_LAYER": (False, None, "--layer is not in the context's layer stack; use a listed layer"),
    "DIGEST_REGION_TOO_LARGE": (False, None, "the freemap would exceed its row cap; raise --step or shrink --region"),
    "COPPER_INPUT_INVALID": (False, None, "not copper resources; pass {resources}, the pull-copper reply as written "
                             "or a resource list"),
    "COPPER_RESTORE_RECEIPT_INVALID": (False, None, "the receipt is unreadable or names no backup; pass receipt_path "
                                       "of an apply that wrote the board"),
    "COPPER_RESTORE_BOARD_CHANGED": (False, None, "the board changed since that apply (hand edit or later apply); "
                                     "pull + plan-copper to see the diff, or restore the later receipt first"),
    # CHECKPOINT-1 (H182 item 3): rollback-copper
    "COPPER_CHECKPOINT_NONE": (False, None, "no checkpoint yet; checkpoints are kept after clean apply-copper steps "
                               "run with --state"),
    "COPPER_CHECKPOINT_NOT_FOUND": (False, None, "no checkpoint with that id; rollback-copper --list shows the kept ones"),
    "COPPER_CHECKPOINT_BOARD_DIRTY": (False, None, "the board changed since the last etch copper step; pull + "
                                      "plan-copper to see the diff, or pass force to discard the change"),
    "COPPER_CHECKPOINT_BYTES_MISSING": (False, None, "no native backup holds that checkpoint's board bytes (the board "
                                        "was edited outside etch after it); pull + plan-copper instead"),
    "COPPER_CHECKPOINT_STATE_INVALID": (False, None, "the checkpoint index or state copy is unreadable or changed; "
                                        "list the checkpoints and pick another, or re-pull and re-plan"),
    "COPPER_CHECKPOINT_VERIFY_FAILED": (False, None, "the rolled-back board or state does not hash to the checkpoint; "
                                        "pull + plan-copper and report it"),
    # etch design compile (IR-2A)
    "DESIGN_SOURCE_UNREADABLE": (False, None, "the design source could not be read or imported; fix the path or the Python"),
    # etch_for_altium.design.header (IR-3): board header as declared resources
    "HEADER_UNIT_MISSING": (False, None, "the board declares header items without unit; add unit = 'mm' (or 'mil') as the first item"),
    "HEADER_UNIT_LATE": (False, None, "unit must be the first header item of the board class; move it above outline/rules"),
    "HEADER_UNIT_INVALID": (False, None, "the board unit is mm or mil"),
    "HEADER_ITEM_INVALID": (False, None, "a header item has the wrong type or shape; see the message for the expected form"),
    "HEADER_RULE_KIND_UNKNOWN": (False, None, "the rule kind is not an etch rule kind; use one named in the message"),
    "DESIGN_IR_STALE": (False, None, "the IR file differs from the compiled source; rerun etch design compile without --check"),
    # etch design compile emit (DESIGN-EMIT1): <board>.book.json from Board.sheets(), <board>.mcad.json
    "SHEETS_INVALID": (False, None, "Board.sheets() must return a list of Sheet objects; fix the design source"),
    "SHEET_DUPLICATE": (False, None, "a hierarchy sheet is drawn by two Sheet objects; keep one Sheet per module"),
    "SHEET_ID_COLLISION": (False, None, "a generated sheet object id (W, L, P, PT + number) equals a part key "
                           "case-insensitively; rename the part"),
    "SHEET_UNKNOWN": (False, None, "a Sheet or sheet symbol names a module that is not a hierarchy sheet; use the "
                      "names in the message"),
    "SHEET_MISSING": (False, None, "hierarchy sheets have no Sheet in Board.sheets(); add one Sheet per module listed"),
    "MCAD_OUTLINE_KIND": (False, None, "only a polygon board outline is emitted to <board>.mcad.json; declare the "
                          "outline as a polygon"),
    # etch_for_altium.design.schematic (SCH-TOOLS2: Q1 pins, G2 wire, G3 attach), offline helpers
    "SCH_UNIT_UNREPRESENTABLE": (False, None, "the length is not a whole number of schematic tcoord; use mil steps"),
    "SCH_ROTATION": (False, None, "rotation/orientation must be 0, 90, 180 or 270 and mirror a bool"),
    "SCH_PIN_UNKNOWN": (False, None, "the symbol has no such pin (or a pin designator twice); check the SchLib"),
    "SCH_NO_SYMBOL": (False, None, "the part has no bound Symbol; bind one (IR-2B) before asking for geometry"),
    "SCH_PRIMITIVE_UNKNOWN": (False, None, "a symbol primitive has no exact geometry in the helper; report it"),
    "SCH_PLACE_TWICE": (False, None, "the part is already placed on this sheet; place each part once"),
    "SCH_OFF_GRID": (False, None, "a symbol origin, pin end or wire vertex is off the sheet grid; move it"),
    "SCH_NOT_PLACED": (False, None, "the pin's part is not placed on this sheet; place it first"),
    "SCH_WIRE_REFUSED": (False, None, "the wire breaks a drawing rule; fix the path per the findings"),
    "SCH_WIRE_ZERO_SEGMENT": (False, None, "two consecutive wire vertices are equal; drop one"),
    "SCH_WIRE_NOT_ORTHOGONAL": (False, None, "a wire segment is diagonal; add a corner vertex"),
    "SCH_WIRE_THROUGH_POINT": (False, None, "the wire passes through a contact without ending there; reroute"),
    "SCH_WIRE_OVERLAP": (False, None, "the wire overlaps an existing wire segment; reroute or end on it"),
    "SCH_VERTEX_ON_WIRE": (False, None, "a wire corner touches another wire; end the wire there instead"),
    "SCH_X_JOIN": (False, None, "four or more wire arms would meet; draw two offset T joins"),
    "SCH_ATTACH": (False, None, "the attach request is invalid (kind, net, side, stub); fix the arguments"),
    "SCH_PORT_LABEL_SAME_NAME": (False, None, "a port and a net label of one name on one sheet stay separate nets "
                                 "in Altium; wire to the existing port or use the one port"),
    "SCH_SHEET_ENTRY": (False, None, "a sheet entry needs side left or right and io_type input, output, "
                        "bidirectional or unspecified; fix the entry"),
    # pcb.query (PCBQUERY-ERRBOX1): AD26 answered the expression with its modal Error box (closed with OK)
    # pcb.rules.apply / design.pcb.apply / mcad rule scopes (B17FIX, H169/H170): refused before any change
    "WIDTH_LAYERS_INVALID": (False, "describe", "width properties.layers is a non-empty array of {layer, min, preferred, max}; each entry names a layer and at least one length with a unit"),
    "WIDTH_LAYER_NOT_SIGNAL": (False, None, "a Width rule has values only for signal layers; use a name from details.signal_layers"),
    "RULE_SCOPE_INVALID": (False, "describe", "AD26 rejects the normalized rule scope (line/char given); fix the scope"),
    "MATCHED_LENGTH_TOLERANCE_REQUIRED": (False, "describe", "a matched-lengths rule needs exactly one of tolerance "
                                          "(e.g. '5mm') or tolerance_nm"),
    "MATCHED_LENGTH_STYLE_UNKNOWN": (False, "describe", "matched-lengths style is one of 90, 45, mitered-90, round"),
    "DIFF_PAIR_NO_SIGNAL_LAYERS": (False, "describe", "the board has no signal layer, so a Differential Pairs Routing rule "
                                   "has no per-layer values to read; add a signal layer to the stack"),
    "RULE_SCOPE_UNIT_REQUIRED": (False, "describe", "A region coordinate in a rule scope has no unit; give mm, mil, um or in"),
    "RULE_SCOPE_LENGTH_SYNTAX": (False, "describe", "A scope length is finer than 1 nm; give at most nanometre precision"),
    "RULE_SCOPE_UNIT_UNKNOWN": (False, "describe", "A scope length has an unknown unit suffix; use mm, mil, um or in"),
    "RULE_SCOPE_BOARD_UNIT_UNKNOWN": (False, "describe", "The board display unit is neither mm nor mil; the scope cannot be "
                                      "normalized"),
    # BOARD-RULES-KEEP1: a warning in etch board apply (warnings[]), never raised as an error
    "BOARD_RULE_KEPT_NATIVE": (False, None, "warning only: Altium's default-named rules left out of the file are kept "
                               "(name one under remove_rules to remove it), and the last rule of a kind Altium "
                               "re-creates on save/reopen is kept (remove_rules cannot remove it); edit it instead"),
    # AUTH2F M1: a warning in etch board apply (warnings[]), never raised as an error
    "BOARD_RULE_DRIFT": (False, None, "warning only: a rule etch created was renamed, re-kinded or re-scoped on "
                         "the board since, so it is kept as a user rule; name it under remove_rules to remove it"),
    # AUTH2F M2: etch board apply summary state_error after pcb.rules.apply wrote the rules
    "BOARD_RULE_STATE_NOT_RECORDED": (False, None, "the rules are on the board but .etch/state.json was not "
                                      "updated; fix the cause (message) and run etch board apply again"),
    # B22-GUARD: a warning in pcb.rules.apply replies (warnings[]), never raised as an error
    "RULE_SCOPE_NOT_DRC_PROVEN": (False, None, "warning only: the scope is multi-term or uses InRegion; prove it with "
                                  "a DRC count on a copy (SCOPE-DRC)"),
    # WIDTH-CCC-WARN1 (H213): a warning in etch design compile and etch board apply (warnings[]), never an error
    "RULE_WIDTH_CCC_DEFAULT": (False, None, "warning only: a scoped Width rule leaves check_connected_copper at "
                               "the default while a competing Width rule sets it false; set it explicitly"),
    # BATCH-FIX5B: Room(margin=...) in etch design compile; the first is a finding, the second a warning (warnings[])
    "ROOM_MEMBER_GEOMETRY_UNKNOWN": (False, None, "a margin= room needs a Place and a library Footprint with pads for "
                                     "every member; add them or give rect=/polygon="),
    "ROOM_TIGHTER_THAN_MEMBERS": (False, None, "warning only: member pads reach outside a hand rect=/polygon= room; "
                                  "widen it or use margin="),
    # RULE-PRIORITY1: pcb.rules.apply priorities (1 = highest, per kind; AD26 has no priority setter, the writer re-adds)
    "RULE_PRIORITY_INVALID": (False, "describe", "A rule priority is outside 1..rules of its kind, repeated, or names "
                              "an unknown rule; give distinct priorities within the kind"),
    "RULE_PRIORITY_READBACK_MISMATCH": (False, None, "After save/reopen the stored priority order of a rule kind differs "
                                        "from the request; details give expected, actual and stored_order"),
    # B19: a .RUL rule kind missing from the one kind table; details.kinds lists the kinds
    "RULES_FILE_KIND_UNQUALIFIED": (False, None, _INSPECT),
    "RULES_EXPORT_KIND_UNQUALIFIED": (False, None, _INSPECT),
    "PCB_QUERY_ALTIUM_ERROR": (False, "describe", "AD26 rejected the PCB query expression with its Error box; fix the "
                               "expression"),
    # dblib.inspect (gap LB1): local .DbLib files only, read-only
    "DBLIB_VAULT_REFUSED": (False, None, "Workspace/vault database libraries need a sign-in; etch reads local .DbLib "
                            "files only"),
    "DBLIB_SVN_REFUSED": (False, None, "an SVN database library needs a repository checkout and credentials; etch "
                          "reads local .DbLib files only"),
    "DBLIB_FILE_REQUIRED": (False, "describe", ""),
    "DBLIB_NOT_AVAILABLE": (False, None, "Altium returned no database library document for the path; check that "
                            "the .DbLib opens in Altium (and its database provider is installed)"),
    "DBLIB_CONNECTION_FAILED": (False, None, "Altium could not read the database behind the .DbLib; check the "
                                "connection string and that the provider exists on the host"),
    "DBLIB_MUTATED_FILE": (False, None, _INTERNAL),
    # dblib.create (gap LB1): new local .DbLib only, database guarded by if_hash and rolled back on failure
    "DBLIB_CREATE_PARAMS": (False, "describe", ""),
    "DBLIB_CREATE_EXISTS": (False, None, "the .DbLib already exists; dblib.create only writes new files (choose another "
                            "name or inspect the existing one with dblib.inspect)"),
    "DBLIB_CREATE_HASH_MISMATCH": (False, None, "the database changed since if_hash was taken; re-hash db_path and "
                                   "retry with the current SHA-256"),
    "DBLIB_CREATE_FAILED": (False, None, "Altium refused a create/connect/export step; details.steps shows how far it "
                            "got, the database was restored and the new .DbLib removed"),
    "DBLIB_CREATE_SAVE_REJECTED": (False, None, "Altium did not save the new .DbLib; the database was restored and the "
                                   "partial file removed"),
    # U04 device sheets (etch device-sheet list/plan/apply)
    "DEVICE_SHEET_PROJECT_NOT_FOUND": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_HASH_INVALID": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_GEOMETRY_INVALID": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_NOT_FOUND": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_AMBIGUOUS": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_IN_PROJECT": (False, None, _STATE),
    "DEVICE_SHEET_PLAN_SCHEMA": (False, None, _FIX_INPUT),
    # OWN-2 (H165): designators are never keys
    "BOOK_ID_IS_DESIGNATOR": (False, None, _FIX_INPUT),
    "COMPONENT_SELECTOR_INVALID": (False, "describe", ""),
    "SCHEMATIC_DESIGNATOR_AMBIGUOUS": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_PLAN_HASH_MISMATCH": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_RECEIPT_MISMATCH": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_IF_HASH_MISMATCH": (False, "replan", ""),
    "DEVICE_SHEET_PLAN_STALE": (False, "replan", ""),
    "DEVICE_SHEET_CHANGED": (False, "replan", ""),
    # BATCH-FIX4: the PcbDoc on disk changed during a planes apply before its first write: nothing saved; pull again
    "PLANES_INPUT_CHANGED_BEFORE_SAVE": (False, "replan", ""),
    # BATCH-FIX4E (D): workspace.close_project got an outside:<n>-<hash> handle as project (a path key)
    "PROJECT_HANDLE_AS_PATH": (False, None, "pass the outside:<n>-<hash> value as project_handle, not project"),
    "DEVICE_SHEET_HOST_PATH_UNMAPPED": (False, None, _FIX_INPUT),
    "DEVICE_SHEET_HOST_MAP_INVALID": (False, None, _FIX_INPUT),
    "USER_STEP": (False, None, _USER),
    "DESIGN_FILE": (False, None, _USER),
    "READ_ONLY": (False, None, _USER),
    "UNDECLARED": (False, "search", ""),
    "UNKNOWN_ACTION": (False, "search", ""),
    "INVALID_PARAMS": (False, "describe", ""),
    "ARC_ENDPOINT_OFF_CIRCLE": (False, "describe", ""),
    "REUSE_PCB_DESIGNATOR_MAP": (False, None, _FIX_INPUT),
    "USAGE": (False, "describe", ""),
    # pcb route/stitch apply: repouring stale pours added DRC rows; rolled back. Repour first or opt in
    # with --allow-stale-pour-rows (a user decision, not a retry).
    "STALE_POUR_DRC_ROWS": (False, None, _USER),
    # a locked part is design state, not a busy host: retrying or waiting never clears it (the LOCKED family
    # below is for host locks). Unlock it first (design.pcb locked:false, or pass allow_locked where offered).
    "SWAP_COMPONENT_LOCKED": (False, None, _COMPONENT_LOCKED),
    "GROUPS_COMPONENT_LOCKED": (False, None, _COMPONENT_LOCKED),
    "TARGET_COMPONENT_LOCKED": (False, None, _COMPONENT_LOCKED),
    "EXEC_TIMEOUT": (True, "job", ""),
    "JOB_WAIT_TIMEOUT": (True, "job", ""),
    "RESULT_TOO_LARGE": (False, None, "the reply could not be spilled to disk; free space in the etch state folder"),
    "DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION": (False, None, _STATE),
    # pcb.drill_pairs.apply replace would drop pairs vias still use (AD26 re-creates them on save); details.pairs
    "DRILL_PAIR_IN_USE": (False, None, "keep the listed pairs in pairs[] or move their vias to another span first "
                          "(pcb.via_types.apply assign); details.pairs names each pair and its via_count"),
    "DRAFTSMAN_ANCHOR_NOT_FOUND": (False, None, "move start_mm/end_mm onto a board-view point (outline vertex, pad or "
                                   "hole centre) within 0.5 mm; details.nearest_mm is the closest one on the sheet"),
    "DRAFTSMAN_ANGULAR_LINES_PARALLEL": (False, None, "move line1_mm/line2_mm onto two board-view lines that meet "
                                         "at an angle (not parallel, not the same line)"),
    "MBA_EXPORT_FORMAT_DIALOG_BOUND": (False, None, "Altium writes this format only through its save dialog; use format step or parasolid"),
    "ETCH_PAUSED": (True, "wait", ""),
    "REPLAY_CACHE_FULL": (True, None, "too many signed requests inside the host's replay window (default 60 s); "
                          "retry after the window ends, wait-idle does not clear it"),
    "HOST_SLOT_OCCUPIED": (True, "wait", ""),
    "IPC_CSV_UNTERMINATED_QUOTE": (False, "describe", ""),
    "FENCE_SITES_SKIPPED": (False, None, "strict: some fence sites fail the clearance or outline check; read details.changes, "
                            "or call without strict to place only the passing sites"),
    "SCRIPT_RUNTIME_ERROR": (False, None, "the script raised a run-time error after it started (Altium's Error message "
                             "was acknowledged with OK); read details.receipt_path (documents = partial side effects), "
                             "fix the script, then re-plan and re-approve"),
    "CONSTRAINT_DELETE_VALUES_FORBIDDEN": (False, None, "op delete removes the whole rule; send it without "
                                           "params.values (params.kind is optional and only checked)"),
    "CONSTRAINT_DELETE_CM_UNSUPPORTED": (False, None, "the public API cannot remove a rule from a Constraint Manager "
                                         "board's constraint data; remove it in the Constraint Manager UI (classic "
                                         "boards: pcb.rules.apply)"),
    "CONSTRAINT_VALUES_ORDER": (False, None, "minimum <= preferred <= maximum must hold after the write; read "
                                "details.fields and details.nanometers and send values that keep the order"),
    "CONSTRAINTS_REQUIRED": (False, "describe", ""),
    "IF_HASH_REQUIRED": (False, "replan", ""),
    "SCHEMATIC_PLAN_STALE": (False, "replan", ""),
    "SCHEMATIC_CONSTRAINT_KIND_UNSUPPORTED": (False, "describe", ""),
    "SCHEMATIC_CONSTRAINT_NET_REQUIRED": (False, "describe", ""),
    "SCHEMATIC_APPLY_ROLLED_BACK": (False, None, "the apply failed and the project folder was restored byte-exact; "
                                    "read details.code"),
    "SCHEMATIC_APPLY_READBACK_MISMATCH": (False, None, "the written constraints do not re-plan empty; the project "
                                          "folder was restored; report it with the job id"),
    "CONNECTIVITY_OPERATION_MUST_RUN_ALONE": (False, None, "this operation runs alone: send it as the only "
                                              "operation of its own plan/apply (details.kind, details.operation_count)"),
    "PCBDOC_CHANGED_BY_EXPORT": (False, None, _INSPECT),
    "ROUTER_CHANGED_OTHER_COPPER": (False, None, _INSPECT),
    "ROUTER_NO_EFFECT": (False, None, "the router command changed no copper (already glossed/retraced, or nothing "
                         "routable); the board was rolled back unchanged, so do not repeat the same call"),
    "PCB_PAD_SWAP_IDS_INVALID": (False, None, "send pad_swap_ids as [{designator, pad, swap_id_pad?, swap_id_part?}], "
                                 "each pad once and with at least one swap id"),
    "PCB_PAD_SWAP_PAD_NOT_FOUND": (False, None, "the named pad does not exist on exactly one PCB component; nothing was "
                                   "written (details.designator, details.pad); check the footprint pad names"),
    "PCB_PAD_SWAP_PAD_AMBIGUOUS": (False, None, "several pads of the component share that name; nothing was written "
                                   "(details.pad_matches)"),
    "PCB_PAD_SWAP_READBACK_FAILED": (False, None, "a pad did not keep its swap ids after save; inspect the candidate "
                                     "(details.pads) before retrying"),
    "SWAP_OPTIMIZER_NO_SWAP_INFO": (False, None, "no PCB component has pin swapping enabled and pad swap IDs, so the optimizer "
                                    "was not run (no native call); configure swap information first (details lists the counts)"),
    "SWAP_OPTIMIZER_CONFIGURATION_DIALOG": (False, None, "Altium opened its pin-swap configuration dialog; etch cancelled it and "
                                            "rolled the run back; configure swap information first"),
    "SWAP_OPTIMIZER_DISCOVERY_MUTATED_FILE": (False, None, _INTERNAL),
    "FANOUT_APPLY_NO_COPPER": (False, None, "fanout apply is refused for now (live runs created no copper); "
                               "place fanout copper with pcb.routing.topology.apply"),
    "FANOUT_RULE_PERSISTED": (False, None, _INSPECT),
    "PCB_FANOUT_PLAN_MUTATED_FILE": (False, None, _INTERNAL),
    "PCB_JUMPERS_INSPECT_MUTATED_FILE": (False, None, _INTERNAL),
    "PCB_JUMPERS_APPLY_STALE": (False, None, "the PcbDoc changed since if_hash was read; read it again and pass the new hash"),
    "PCB_JUMPERS_COMPONENT_NOT_FOUND": (False, None, "the designator does not name exactly one placed component; nothing was written"),
    "PCB_JUMPERS_SET_KIND_INVALID": (False, None, "set_kind accepts only \"jumper\""),
    "PCB_JUMPERS_ASSIGNMENTS_INVALID": (False, None, "assignments must be a non-empty array of {pad, jumper_id 0..32767}, each pad once"),
    "PCB_APPLY_FAULT_INVALID": (False, None, "fault_after accepts only \"first-setter\" or \"after-repour\" (rollback canary); "
                                "nothing was written"),
    "PCB_APPLY_FAULT_NOT_REACHED": (False, None, "fault_after \"after-repour\" but the apply repoured no pour; the board was "
                                    "restored; use a plan whose moved copper overlaps a pour"),
    "PCB_JUMPERS_FAULT_INVALID": (False, None, "fault_after accepts only \"save\" (rollback canary)"),
    "PCB_JUMPERS_READBACK_MISMATCH": (False, None, "after save and reopen a JumperID or the component kind differs; the file was restored"),
    "PCB_JUMPER_COMPONENT_KIND": (False, None, "the component is not of kind Jumper; nothing was written; pass set_kind "
                                  "\"jumper\" to change its kind in the same call"),
    "PCB_JUMPERS_SET_KIND_PADS_MISMATCH": (False, None, "set_kind needs assignments that name every pad of the component "
                                           "exactly once; nothing was written (details.pad_count)"),
    "PCB_JUMPERS_PAD_NOT_FOUND": (False, None, "a named pad does not exist exactly once on the component; nothing was "
                                  "written (details.component_pads)"),
    "PCB_JUMPERS_APPLY_ROLLED_BACK": (False, None, "the jumper write failed after the backup; the PcbDoc was restored "
                                      "(details.byte_exact, details.rollback.native_code); read details before retrying"),
    "EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE": (False, None, _INTERNAL),
    "EMBEDDED_LAYER_NOT_SIGNAL": (False, None, "the layer is not a signal layer of the stack; use a name from details.signal_layers"),
    "EMBEDDED_LAYER_NOT_INNER": (False, None, "embedding needs an inner signal layer; top and bottom keep BodyUp/BodyDown"),
    "EMBEDDED_TARGET_PLACEMENT_NONE": (False, None, "the layer's component placement is None; set it to BodyUp or BodyDown first "
                                       "(op set_component_placement, earlier in the same call)"),
    "EMBEDDED_LAYER_HAS_COMPONENTS": (False, None, "components sit on the layer; move them off before setting placement None"),
    "EMBEDDED_PLACEMENT_INVALID": (False, None, "placement is None, BodyUp or BodyDown"),
    "EMBEDDED_OPERATIONS_INVALID": (False, None, "operations is 1..64 objects with op set_component_placement, embed_component "
                                    "or add_cavity and their fields"),
    "EMBEDDED_FAULT_AFTER_INVALID": (False, None, "fault_after accepts only \"readback\" (rollback canary)"),
    "EMBEDDED_COMPONENT_NOT_FOUND": (False, None, _FIX_INPUT),
    "EMBEDDED_COMPONENT_AMBIGUOUS": (False, None, "more than one component has this designator; annotate the board first"),
    "CAVITY_HEIGHT_INVALID": (False, None, "height_mm must be > 0 and at most the thickest dielectric next to the layer "
                              "(details.max_height_nm)"),
    "CAVITY_OUTLINE_INVALID": (False, None, "points_mm needs at least 3 [x, y] points with non-zero area and no self-crossing"),
    "CAVITY_CREATE_FAILED": (False, None, _INTERNAL),
    "EMBEDDED_APPLY_READBACK_MISMATCH": (False, None, "the reopened board did not match; the original was restored byte-exactly "
                                         "(details.native_details.pending); report it with the job id"),
    "EMBEDDED_APPLY_ROLLED_BACK": (False, None, "the change failed and the original was restored; read details.native_code"),
    "LAYER_STACK_UNAVAILABLE": (False, None, "the board has no readable layer stack; reopen the PcbDoc and retry"),
    "COMPONENT_ITERATOR_UNAVAILABLE": (False, None, "Altium returned no group iterator for the component "
                                       "(details: designator); reopen the PcbDoc and retry"),
    "CODE_CALL_CAP": (False, None, "the script made more etch calls than max_calls allows; batch the reads "
                      "(fewer, larger calls) or raise max_calls"),
    "CODE_SANDBOX_PROTOCOL": (False, None, _INTERNAL),
    "CODE_SKILL_NAME": (False, None, "a skill name is a Python identifier of at most 64 characters"),
    "CODE_SKILL_BAD": (False, None, "send non-empty code and a one-line doc of at most 200 characters"),
    "CODE_SKILL_TOO_LARGE": (False, None, "a skill holds at most 16 KB of code: split it or save a shorter one"),
    "CODE_SKILL_SYNTAX": (False, None, "the skill code does not compile: fix the syntax error and save again"),
    "CODE_SKILL_LIMIT": (False, None, "the skill store is full: etch_api.skills.delete(name) one first"),
    "CODE_SKILL_UNKNOWN": (False, None, "no skill of that name: etch_api.skills.list() lists the saved ones"),
    "CODE_SKILL_IO": (True, None, "the skill store could not be read or written; check the etch cache directory"),
    "CODE_SKILLS_UNAVAILABLE": (False, None, "this host keeps no saved skills; run through etch_code or etch run"),
    "PAD_OFFSET_ONE_PER_PAD": (False, None, "a pad has one offset from the hole for all layers in every pad mode: "
                               "drop mid_offset_*/bottom_offset_* and stack_layers row offsets, or make them equal to "
                               "offset_x_internal/offset_y_internal"),
    "PAD_STACK_MID_LAYER1_IS_SUMMARY": (False, None, "in a full stack MidLayer1 is the mid summary: set "
                                        "mid_x_size_internal/mid_y_size_internal/mid_shape instead of a different MidLayer1 row"),
    "PCB_LAYER_SET_BUILTIN_READONLY": (False, None, "Altium regenerates its built-in layer sets (names starting "
                                       "with '&') from the layer stack; edit the layer stack or a user layer set"),
    "PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE": (False, None, "Altium reads no per-set active layer back, so it cannot be "
                                              "a desired value; drop active_layer_id from the layer-set spec"),
    "LAYER_IN_USE": (False, None, "native objects still sit on the layer the stack would lose (details.objects / the "
                     "plan blocker's reason name them as kind:unique_id); delete or move them first, then plan again"),
    # STACK-REFUSE1: plan blocker (design.pcb.plan) and 409 at apply (design.pcb.apply / pcb.stackup.apply)
    "LAYER_REMOVE_PLANE_UNSUPPORTED": (False, None, "removing an internal plane layer through the API does not survive "
                                       "save + reopen; remove the layer in Altium's Layer Stack Manager"),
    # STACK-APPLY8: a warning in design.pcb.plan (plan.warnings[]), never raised as an error
    "LAYER_REMOVE_DROPS_PLANE_CONNECTIONS": (False, None, "warning only: removing the internal plane deletes its split "
                                             "planes; the vias/pads named per net lose their plane connection, route "
                                             "those nets another way"),
    "PCB_LAYER_SET_DELETE_UNAVAILABLE": (False, None, "the desired root drops a named layer set and the native API "
                                         "cannot delete one; keep every set in the desired root (an observe set "
                                         "is kept as is), delete it in Altium by hand"),
    "PORT_WIDTH_IGNORED_BY_AUTO_SIZE": (False, None, "auto_size true lets Altium size the port and ignores "
                                        "width_internal; set auto_size false to keep the width, or drop width_internal"),
    "FREE_PRIMITIVE_UNION_FOREIGN": (False, None, "the text/fill/region belongs to a union etch does not own (a user "
                                     "union or another etch feature); leave it observed, or remove it from that union "
                                     "in Altium first (details.address, details.union_index)"),
    "UNION_MEMBER_LOCKED": (False, None, "a locked schematic object cannot join or leave a union; unlock the objects in "
                            "details.unique_ids in Altium, then plan again"),
    "UNION_MEMBER_ALREADY_IN_UNION": (False, None, "the object is in another union (details.union_index); add that index "
                                      "to break in the same request, or leave the object out"),
    "UNION_NOT_FOUND": (False, None, "no object carries that union index; pick one of details.unions (schematic.unions."
                        "inspect lists them)"),
    "SCH_UNION_WRITE_UNAVAILABLE": (False, None, "this Altium build does not expose the typed schematic UnionIndex setter "
                                    "on the document's objects; nothing was changed; edit the union in Altium by hand"),
    "SCH_UNION_READBACK_MISMATCH": (False, None, "the reopened SchDoc does not carry the planned union membership; the "
                                    "apply restores the backup (SCH_UNION_APPLY_ROLLED_BACK carries this code); read the details "
                                    "before retrying"),
    "SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS": (False, None, "a scaffold or sheet-book template must be a full path under an allowed root "
                                                "or a plain name under etch's template root (details.template_root); "
                                                "correct the template and plan again"),
    "SCAFFOLD_TEMPLATE_NOT_FOUND": (False, None, "the resolved scaffold template (details.resolved) does not exist; "
                                    "put the template there or name an existing one and plan again"),
    # library.cmplib.inspect (gap LB2): local .CmpLib files only, read-only
    "LIBRARY_CMPLIB_FILE_REQUIRED": (False, "describe", ""),
    "LIBRARY_CMPLIB_VAULT_REFUSED": (False, None, "Workspace/vault component libraries need a sign-in; etch reads local "
                                     ".CmpLib files only"),
    "LIBRARY_CMPLIB_NOT_AVAILABLE": (False, None, "the component library manager is not loaded in this Altium instance"),
    "LIBRARY_CMPLIB_LOAD_FAILED": (False, None, "Altium could not load the .CmpLib into a component set; check that it "
                                   "opens in the Altium CmpLib editor"),
    "LIBRARY_CMPLIB_HASH_MISMATCH": (False, None, "if_hash differs from the file's lower-case sha256; re-read the file "
                                     "and pass the current hash"),
    "LIBRARY_CMPLIB_MUTATED_FILE": (False, None, _INTERNAL),
    # library.cmplib.create.apply (gap LB2): new local .CmpLib, temp file + readback + atomic move
    "LIBRARY_CMPLIB_SAVE_FAILED": (False, None, "IComponentSet.SaveToFile failed (returned false or raised); nothing was "
                                   "published and the temp file was removed"),
    "LIBRARY_CMPLIB_SAVE_NO_FILE": (False, None, "IComponentSet.SaveToFile reported success but no file exists at the "
                                    "temp path named in the message; nothing was published"),
    "LIBRARY_CMPLIB_READBACK_MISMATCH": (False, None, _INTERNAL),
    "LIBRARY_CMPLIB_SAVE_UNAVAILABLE": (False, None, "no CmpLib save route without the Workspace connection; nothing was "
                                        "written; details.plan is the validated request: create the library in Altium by hand"),
    "LIBRARY_PASTE_PERCENT_PAD_ONLY": (False, None, "Altium keeps a paste-mask percent on pads only; on a fill, region "
                                       "or track use paste_mask_expansion_mode manual or rule (details.unique_id)"),
    "ADOPT_UNION_FOREIGN": (False, None, "the keepout/dimension to adopt belongs to a union etch does not own (a user "
                            "union or another etch feature); leave it observed, or remove it from that union in Altium "
                            "first (details.address, details.union_index)"),
    # harness.wiring.apply / harness.document.create: Altium models a WirDoc only in a .PrjHar or Free Documents
    "HARNESS_WIRING_PROJECT_UNSUPPORTED": (False, None, "Altium connects harness wires only in a wiring diagram "
                                           "of a .PrjHar or a free document; create the WirDoc without "
                                           "project_path (or remove it from details.project_path) and retry"),
    # design.annotation_swap.apply, schematic_update_method "pin": the sheet check compares swaps within one part only
    "SCHEMATIC_PIN_SWAP_CROSS_PART": (False, None, "the pin update method checks pin swaps within one part; plan a "
                                      "swap whose two pins are on the same part, or use the default update method"),
    # native document create: Altium's own open-document list holds a stale entry ("An item with the same key has
    # already been added" from OpenNewDocument, HARNESS-DUPKEY); a retry repeats it, only an instance restart clears it
    "ALTIUM_DOCUMENT_LIST_STALE": (False, None, "Altium's open-document list holds a stale entry; restart the Altium "
                                   "instance (etch --instance-ctl stop, then start) and run the call again"),
    # outjob.run: Altium's Status Report names a generated file it did not write (footprint-comparison html)
    "REPORTED_OUTPUT_MISSING": (False, None, "Altium reported a generated file it did not write (details.missing_files);"
                                " check the OutJob output in Altium; a rerun repeats it"),
    # host start: an interrupted job's restart rollback left files it could not restore safely (JOURNAL-NO-RESTART-ROLLBACK)
    "JOB_RESTART_ROLLBACK_NEEDS_ATTENTION": (False, None, "the host restarted during a writing job and a file it wrote "
                                             "was changed since or lost its backup, so it was left as found; compare "
                                             "details.files (path, backup, hashes) and restore or keep each file by hand"),
    # lifecycle hard cap K (PS-MEM-PEAK10/11): a live private-memory sample over K aborted the apply at a native-pass
    # boundary (507) after a byte-exact rollback; a retry in the same process repeats it (the family regex would say
    # "describe" for *_EXCEEDED_*)
    "MEMORY_BUDGET_EXCEEDED_DURING_APPLY": (False, None, "Altium's private memory passed the lifecycle hard cap during "
                                            "the apply and every candidate file was restored (details.journal_path); "
                                            "restart the Altium instance (etch --instance-ctl stop, then start) and "
                                            "run the call again"),
    # private memory after a job's closes stayed over K: the next lifecycle preflight refuses until a restart (the
    # family regex would class *_RESTART_* as retryable/doctor, but waiting does not clear it)
    "MEMORY_RESTART_REQUIRED": (False, None, "Altium's private memory stayed over the lifecycle hard cap after the "
                                "previous job; restart the Altium instance (etch --instance-ctl stop, then start) and "
                                "run the call again"),
    # lengths with units (H170, etch_lengths.py / LengthCore.cs): every length or coordinate input carries a unit
    "PATCH_COMPONENT_LOCKED": (False, "describe", "the component is locked on the board; unlock it in Altium and pull "
                               "again, etch never moves a locked component"),
    "PATCH_FIELD_NOT_WRITABLE": (False, "describe", "a component patch changes only at, rotation and side; undo the "
                                 "other field edits"),
    "SELECT_DESIGNATOR_AMBIGUOUS": (False, "describe", "more than one component has this designator; select the one "
                                    "you mean by its pcb/component/... address"),
    "BARE_LENGTH": (False, "describe", "a length needs a unit: give a string such as '0.25mm' or '10mil' (units nm, um, "
                    "mm, mil, in) or use the field named for its unit (*_nm, *_mil)"),
    "FLOAT_QUANTITY": (False, "describe", "a float is not an exact length; give a string with a unit such as '0.25mm'"),
    "LENGTH_UNIT_UNKNOWN": (False, "describe", "the unit is not one of nm, um, mm, mil, in"),
    "LENGTH_SYNTAX": (False, "describe", "a length is <number><unit> such as '0.25mm', '-10mil' or '1.5 mm' (no exponent)"),
    "QUANTITY_PRECISION": (False, "describe", "the value is not a whole number of nm (or not exact in the asked unit); "
                           "round it to the precision you mean"),
    "LENGTH_OUT_OF_RANGE": (False, "describe", "the length is beyond 1 km or the Altium coordinate range"),
    "COORD_UNREPRESENTABLE": (False, "describe", "Altium stores lengths in 2.54 nm steps (1 mil = 10000); give a "
                              "multiple of 127 nm (any whole 0.001 mil or 0.000127 mm step)"),
    # `etch pcb place-audit` (PLACE-AUDIT1A): advisory findings (exit 0); thresholds in the profile `placement`
    "DECOUPLING_PIN_DISTANCE": (False, None, "move the cap toward the supply pin it serves, or raise "
                                "placement.decoupling.max_pin_distance in the drawing profile"),
    "DECOUPLING_VALUE_ORDER": (False, None, "place the smallest-value cap on that supply pin nearest to the pin"),
    "DECOUPLING_SIDE": (False, None, "put the cap on the same board side as the IC it serves, or set "
                        "placement.decoupling.same_side false"),
    "DECOUPLING_GND_VIA": (False, None, "add a ground via next to the cap's ground pad, or raise "
                           "placement.decoupling.max_gnd_via_distance in the drawing profile"),
    "PASSIVE_SIZE": (False, None, "use the profile's placement.passive_size.default package, or give the part a "
                     "size_reason"),
    # PLACE-AUDIT1B: channel congestion and fine-pitch escape (advisory; rules from placement.channels/escape)
    "PLACE_CHANNEL_CONGESTION": (False, None, "widen the gap between the two parts or move nets out of it; the "
                                 "capacity uses placement.channels.track_width and .clearance from the profile"),
    "PLACE_ESCAPE_BLOCKED": (False, None, "move the named blocking pads away from the pin's escape side so a via "
                             "(placement.escape.via_diameter plus two clearances) fits"),
    "PLACE_ESCAPE_VIA": (False, None, "these pins escape only through a via next to the IC; keep the room free or "
                         "move the blocker beyond placement.escape.length"),
    # mirror pulls (PULL-SAFE1): a publish replaces output_directory, so an unsafe target is refused before any read
    "BUNDLE_OUTPUT_UNSAFE": (False, None, "output_directory is the source document's folder (or a parent of it), or a "
                             "non-empty folder that is not an earlier bundle of this kind; pass a new or empty folder"),
}

#: Families: (regex on the code, retryable, next kind or None, reason). First match wins; order = most specific first.
FAMILIES: list[tuple[str, bool, str | None, str]] = [
    # client exceptions without a code: the code is the exception class name (etch_cli._error_code)
    (r"^(TIMEOUTERROR|JOBWAITTIMEOUT)$", True, "job", ""),
    (r"^(CONNECTION[A-Z]*ERROR|URLERROR|BROKENPIPEERROR)$", True, "doctor", ""),
    (r"^[A-Z]+(ERROR|EXCEPTION|SKIPPED|CONFLICT|MISSING)$", False, None, _INSPECT),
    # client exceptions whose code is a prefix + the exception class (`etch cam`, `etch route`, ...): bad input
    (r"^(CAM|CIRCUIT|ISLANDS|VIEW|ROUTE|STITCH|SPATIAL|REUSE)_([A-Z]*ERROR)?$", False, "describe", ""),
    # release, packaging and qualification tooling (maintainer commands, not agent calls)
    (r"^(ALTIUM_QUALIFICATION|PACKAGE|UPGRADE_CHECK|UPGRADE_GATE|MA\d+|CARRIER|CERTIFICATE)_", False, None, _INSPECT),
    # stale hashes and plans: re-read / re-plan, then pass the fresh hash (never retry the refused value)
    (r"_(STALE|CHANGED|CHURN|DRIFT|DRIFTED|OUTDATED|EXPIRED)$", False, "replan", ""),
    # transient host conditions: the same call can succeed later
    (r"(_|^)(TIMEOUT|TIMED_OUT|BUSY|LOCKED|IN_PROGRESS|RUNNING|QUEUED|PENDING|RETRY|THROTTLED|PAUSED|CANCELLED|"
     r"CANCELED|INTERRUPTED)(_|$)", True, "wait", ""),
    (r"^(HOST|CLIENT|BRIDGE|SERVER|WORKER|PLUGIN|ALTIUM|INSTANCE)_UNAVAILABLE$", True, "doctor", ""),
    (r"(_|^)(UNREACHABLE|OFFLINE|NOT_RUNNING|NOT_READY|NOT_CONNECTED|CONNECTION|DISCONNECTED|NOT_STARTED|STOPPED|"
     r"CRASHED|RESTART)(_|$)", True, "doctor", ""),
    # a native API object or service this Altium build/document does not offer: doctor shows the host's state
    (r"(_|^)UNAVAILABLE(_|$)", False, "doctor", ""),
    # approvals, policy and permissions: the user decides
    (r"(_|^)(APPROVAL|APPROVED|UNAPPROVED|FORBIDDEN|DENIED|NOT_ALLOWED|BLOCKED|REFUSED|READ_ONLY|PERMISSION|"
     r"UNAUTHORIZED|SIGNATURE|SIGNED|UNSIGNED|POLICY|CONSENT|CONFIRM|USER|LICEN[CS]E|TRUST|TRUSTED|UNTRUSTED|"
     r"PROTECTED|QUALIFIED|UNQUALIFIED|PROMOTED|NOT_PROMOTED|TEST_ONLY|GATED|SEALED|REVOKED)(_|$)", False, None, _USER),
    # bad call input: the action's params say what is accepted
    (r"(_|^)(INVALID|REQUIRED|UNKNOWN|UNSUPPORTED|MALFORMED|TYPE|FIELD|FIELDS|EXTENSION|ARGUMENT|ARGUMENTS|"
     r"PARAM|PARAMS|OPTION|OPTIONS|FORMAT|SCHEMA|VERSION|RANGE|NEGATIVE|ZERO|TOO_LARGE|TOO_SMALL|TOO_LONG|"
     r"TOO_MANY|TOO_FEW|LARGE|SMALL|LONG|SHORT|COUNT|LIMIT|AMBIGUOUS|MISMATCH|ONLY|EXCLUSIVE|COMBINATION|"
     r"CONFLICTING|UNEXPECTED|NOT_APPLICABLE|INAPPLICABLE|SYNTAX|PARSE|DECODE|ENCODING|JSON|BAD|WRONG|ILLEGAL|"
     r"OUT_OF_RANGE|OVERFLOW|UNITS?|NAME|ID|KIND|MODE|SCOPE|SELECTOR|QUERY|EXPRESSION|PATH|PATHS|URL|KEY|"
     r"CURSOR|PAGE|DIGEST|BUDGET|EXCEEDED)(_|$)", False, "describe", ""),
    # things that exist already or clash
    (r"(_|^)(EXISTS|EXIST|ALREADY|DUPLICATE|DUPLICATED|COLLISION|COLLIDES|CONFLICT|CLASH|OCCUPIED|TAKEN|IN_USE|"
     r"OVERLAP|OVERLAPS|REUSED)(_|$)", False, None, _EXISTS),
    # missing inputs, files and objects
    (r"(_|^)(NOT_FOUND|MISSING|EMPTY|ABSENT|NONE|NO|NOTHING|UNRESOLVED|UNREADABLE|NOT_READABLE|UNMATCHED|"
     r"ORPHAN|ORPHANED|DANGLING|DELETED|REMOVED|GONE|LOST|UNKNOWN_\w+|FILE|DOCUMENT|PROJECT|SHEET|LIBRARY|"
     r"COMPONENT|BOARD|NET|LAYER|TEMPLATE|BUNDLE|ASSETS?|SOURCE|TARGET|DESTINATION|OUTPUT|INPUT)(_|$)",
     False, None, _FIX_INPUT),
    # the operation ran and failed
    (r"(_|^)(FAILED|FAILURE|FAIL|FAULT|ERROR|ERRORS|EXCEPTION|REJECTED|ABORTED|INCOMPLETE|PARTIAL|UNVERIFIED|"
     r"VERIFY|VERIFICATION|VIOLATION|VIOLATIONS|CRASH|LEAK|LEAKED|NOT_CLEAN|DIRTY|UNSAVED|NOT_SAVED|BACK|"
     r"ROLLED_BACK|ROLLBACK|RESTORE|RESTORED|DIVERGED|DIVERGENT|DIFFERS|DIFFERENT|UNEQUAL|NOT_EQUAL|LOSS|LOSSY)"
     r"(_|$)", False, None, _INSPECT),
    # design or host state that does not fit the call
    (r"(_|^)(OPEN|CLOSED|NOT_OPEN|ACTIVE|INACTIVE|NOT_ACTIVE|FOCUS|STATE|MODE|DISABLED|ENABLED|NOT_ENABLED|"
     r"HIDDEN|VISIBLE|READ|WRITE|SAVE|COMPILE|COMPILED|NOT_COMPILED|ANNOTATED|UNANNOTATED|DIALOG|MODAL|UI|"
     r"WINDOW|FOREGROUND|SESSION|INSTANCE|HOST|PLUGIN|SERVER|CLIENT|BRIDGE|OVERLAY|RE|NATIVE|MANAGED|WORKER|"
     r"CAPABILITY|FEATURE|NOT_IMPLEMENTED|UNIMPLEMENTED|DEPRECATED|LEGACY|NOT_SUPPORTED|NOT_IN_DOMAIN(_\d+)?)"
     r"(_|$)", False, None, _STATE),
    # integrity and internal faults
    (r"(_|^)(INTERNAL|INTEGRITY|CORRUPT|CORRUPTED|HASH|CHECKSUM|SHA256|BINDING|BINDINGS|ASSERT|ASSERTION|BUG|"
     r"UNREACHABLE_CODE|INVARIANT|PANIC)(_|$)", False, None, _INTERNAL),
    # the call ran, then a guard saw an unexpected change or an unproven result
    (r"(_|^)(MUTATED|MODIFIED|REGRESSION|DELTA|REVERTED|TRUNCATED|UNCHANGED|READBACK|PRESENT|UNPROVEN|"
     r"NONDETERMINISTIC|IMPLAUSIBLE|NULL|VOID|UNBOUNDED|SUSPECT|DIFF|NOT_STABLE|NOT_WRITTEN|NOT_CREATED|"
     r"NOT_DURABLE|NOT_OBSERVED|NOT_REACHED|NOT_ENUMERATED|NOT_SUCCEEDED|REPLAYED)(_|$)", False, None, _INSPECT),
    # transient host conditions without the usual words
    (r"(_|^)(FULL|STABILIZE|STALLED|OBSCURED|EXHAUSTED)(_|$)", True, "wait", ""),
    (r"(_|^)NOT_(FRESH|CURRENT)(_|$)", False, "replan", ""),
    # the request itself cannot work as given
    (r"(_|^)(REQUIRES|NEEDS|NOT_A|SAME|IDENTICAL|EQUAL|NONFINITE|NONPHYSICAL|DEGENERATE|ASYMMETRIC|DISJOINT|"
     r"ROTATION|FORM|NOT_LOCAL|BROAD|NOT_RELATIVE|NOT_IN|EXCLUDED|UNBOUND|CYCLE|RECURSION|MIXED|REPEATED|NESTED|"
     r"UNSAFE|OUTSIDE|INSIDE|NOT_REPRESENTABLE|FIXED|RENAMED|NOT_STEP|NOT_PRJPCB|NOT_INSTALLER|NOT_CUSTOM|"
     r"NOT_ONE_TO_ONE|REDUNDANT|NONCANONICAL|EXTRA|LINK|LAST|CHOICE|DELEGATED|UNACHIEVABLE|PRIORITY|INPUTS|"
     r"USE_EXPLICIT|NOT_AFFINE|NOT_ALLOWLISTED|COVERED|ROUTED|REFERENCED|INCOMPATIBLE|UNPROMOTED|"
     r"MUTATING|BOUND|POINTS|NOT_BREP|DURABLE)(_|$)", False, "describe", ""),
    # any other "not in the needed state" refusal (NOT_LOADED, NOT_CONFIRMED, NOT_OWNED, HAS_CONFLICTS, ...)
    (r"(_|^)(NOT_[A-Z0-9_]+|HAS_[A-Z0-9_]+|DETACHED|SHARED|ISOLATED|PRIVATE|REPARSE_POINT|ROOT)(_|$|[A-Z0-9_]*$)",
     False, None, _STATE),
]
_COMPILED = [(re.compile(pattern), retryable, kind, reason) for pattern, retryable, kind, reason in FAMILIES]


def resolve(code: str) -> Entry | None:
    """(retryable, next kind or None, reason) of a code, or None when the registry does not declare it."""
    entry = CODES.get(code)
    if entry is not None:
        return entry
    for pattern, retryable, kind, reason in _COMPILED:
        if pattern.search(code):
            return retryable, kind, reason
    return None


def _plan_of(name: str) -> str | None:
    if name in ("apply", "etch_apply", "release", "etch_release", "apply_release", "etch_apply_release"):
        return "plan"                   # the verb pair: etch_plan / `etch release plan`
    if name.endswith(".apply"):
        return name[: -len(".apply")] + ".plan"
    return None


def next_call(kind: str | None, *, name: str = "", job: str = "") -> dict[str, str] | None:
    """{mcp, cli} of a next-call kind for this call, or None when the kind needs context the reply lacks."""
    if kind is None:
        return None
    if kind == "replan":
        plan = _plan_of(name)
        if plan is None:
            kind = "status"             # a stale hash outside a plan/apply pair: status says what changed
        elif plan == "plan":
            return {"mcp": "etch_plan", "cli": "etch release plan"}
        else:
            return {"mcp": NEXT["replan"][0].format(plan=plan), "cli": NEXT["replan"][1].format(plan=plan)}
    if kind == "job":
        if not job:
            kind = "wait"
        else:
            return {"mcp": NEXT["job"][0].format(job=job), "cli": NEXT["job"][1].format(job=job)}
    if kind in ("describe", "search") and not name:
        name = "<name>"
    mcp, cli = NEXT[kind]
    return {"mcp": mcp.format(name=name), "cli": cli.format(name=name)}


#: Detail keys a stale refusal carries the file's current value in (host and client spellings), in order.
_FRESH_KEYS = ("actual", "current", "actual_sha256", "current_sha256", "actualSha256", "currentSha256", "currentHash",
               "actualHash", "actual_hash", "current_hash", "actualPlanHash", "actualDesiredHash", "actual_native_sha256",
               "actualNative", "actualLibrary")
_HEX = re.compile(r"^(sha256:)?[0-9a-fA-F]{16,}$")


def fresh_hash(error: dict[str, Any]) -> str | None:
    """The current hash a *_STALE refusal reports in its details (so the caller re-plans against it)."""
    details = error.get("details")
    for source in (details, details.get("details") if isinstance(details, dict) else None, error):
        if not isinstance(source, dict):
            continue
        for key in _FRESH_KEYS:
            value = source.get(key)
            if isinstance(value, str) and _HEX.match(value):
                return value
    return None


def annotate_error(error: dict[str, Any], *, name: str = "", job: str = "") -> dict[str, Any]:
    """The error object with ``retryable`` and ``next`` (and ``fresh_hash`` on a stale refusal) added from the
    registry; keys already set are kept. Unregistered or non-string codes are returned unchanged."""
    code = error.get("code")
    if not isinstance(code, str) or "retryable" in error:
        return error
    entry = resolve(code)
    if entry is None:
        return error
    retryable, kind, _ = entry
    out = {**error, "retryable": retryable}
    step = next_call(kind, name=name, job=job)
    if step is not None and "next" not in error:
        out["next"] = step
    if code.endswith("_STALE") and "fresh_hash" not in error:
        fresh = fresh_hash(error)
        if fresh:
            out["fresh_hash"] = fresh
    return out


#: Hash parameter a *_STALE refusal names (the plan input to refresh).
STALE_KEYS = {"NATIVE_STATE_STALE": "expected_sha256", "PCB_JUMPERS_APPLY_STALE": "if_hash", "LIBRARY_HASH_STALE": "expected_library_hash"}
#: Fixed fix-the-call hints for codes whose message alone does not say how; MCP and CLI replies use the same text.
ERROR_HINTS = {
    "PATH_TYPE_UNSUPPORTED": "pass a design file path with one of the listed suffixes; a path cut short by a shell "
                             "echo at a backslash-c has no suffix: build it with printf '%s' (UX-1)",
    "INSPECTION_PARAMETER_RENAMED": "max_primitives was renamed: resend with page_limit (and page_offset for the next "
                                    "page); describe {name} lists the params",
    "RULES_FILE_EXTENSION_INVALID": "rules_file must end in .RUL",
    "UNKNOWN_FIELD": "a param name is not accepted: describe {name} lists them",
    "INVALID_FIELD_TYPE": "a param has the wrong type: describe {name} lists the types",
    "FIELD_REQUIRED": "params.{message} is required: describe {name} lists the params",
    # not a hash refusal despite the suffix: Altium's own document list is stale until the instance restarts
    "ALTIUM_DOCUMENT_LIST_STALE": "restart the Altium instance (etch --instance-ctl stop, then start), then run {name} "
                                  "again; a retry in the same session fails the same way",
}


def hint(error: dict[str, Any], *, name: str = "") -> str | None:
    """The one-line fix for a coded error (top-level ``hint`` of MCP and CLI replies), or None. A stale-hash hint
    never repeats the refused value."""
    code = str(error.get("code") or "")
    name = name or "<action>"
    if code in ERROR_HINTS:
        return ERROR_HINTS[code].format(name=name, message=error.get("message") or "?")
    if code.endswith("_STALE"):
        key = STALE_KEYS.get(code)
        what = f"{key} (the hash this call was planned against)" if key else "the expected hash"
        return (f"{what} is not the file's current hash: the file changed since it was read, or the value was not read "
                f"from it. Re-read or re-plan the document, check the plan still holds, then pass the hash that read "
                f"returned; never copy the refused value back")
    if code.endswith("_EXTENSION_INVALID"):
        return f"wrong file extension: describe {name}"
    return None


#: Codes whose message (comma-joined) and details.missing_fields name params: the plugin checks wire names.
PARAM_NAME_CODES = ("FIELD_REQUIRED", "UNKNOWN_FIELD", "INVALID_FIELD_TYPE")


def current_param_names(error: dict[str, Any], name: str) -> dict[str, Any]:
    """The error with wire param names (e.g. outjob.run output_directory) replaced by the current names the caller
    passes (out_dir), in the message and details.missing_fields; unchanged when nothing is renamed."""
    if error.get("code") not in PARAM_NAME_CODES or not name:
        return error
    from . import etch_naming
    try:
        aliases = etch_naming.param_aliases(name)
    except Exception:  # noqa: BLE001 - a missing alias table never hides the error itself
        return error
    if not aliases:
        return error
    out = dict(error)
    message = error.get("message")
    if isinstance(message, str) and message:
        out["message"] = ", ".join(aliases.get(part, part) for part in message.split(", "))
    details = error.get("details")
    if isinstance(details, dict) and isinstance(details.get("missing_fields"), list):
        out["details"] = {**details, "missing_fields": [aliases.get(field, field) if isinstance(field, str) else field
                                                        for field in details["missing_fields"]]}
    return error if out == error else out


def annotate(value: Any, *, name: str = "") -> Any:
    """A reply with its top-level ``error`` object annotated (job envelopes name their action and id), plus a
    top-level ``hint`` from :func:`hint` when the reply has none. MCP and CLI replies both come through here."""
    if not isinstance(value, dict) or not isinstance(value.get("error"), dict):
        return value
    name = name or str(value.get("action") or "") or CALL_NAME.get()
    job = str(value.get("id") or value.get("job_id") or "")
    error = annotate_error(current_param_names(value["error"], name), name=name, job=job)
    fix = None if "hint" in value else hint(error, name=name)
    if error is value["error"] and fix is None:
        return value
    return {**value, "error": error, **({"hint": fix} if fix else {})}


#: The call that usually follows a successful pull / plan / review (IR flow: pull -> plan -> review -> apply).
SUCCESS_NEXT: dict[str, dict[str, str]] = {
    "pull": {"mcp": "etch_plan", "cli": "etch release plan"},
    "plan": {"mcp": "etch_review", "cli": "etch release review"},
    "review": {"mcp": "etch_exec name=\"release apply\"", "cli": "etch release apply"},
}
_VERB_STEP = {"pull": "pull", "etch_pull": "pull", "release plan": "plan", "plan": "plan", "etch_plan": "plan",
              "release review": "review", "review": "review", "etch_review": "review"}


def with_next(value: Any, verb: str) -> Any:
    """A successful pull/plan/review reply with ``next`` (the usual follow-up call); anything else unchanged."""
    step = _VERB_STEP.get(verb)
    if step is None or not isinstance(value, dict) or "error" in value or "next" in value:
        return value
    if str(value.get("status") or "").lower() in ("failed", "error", "refused", "rejected"):
        return value
    return {**value, "next": SUCCESS_NEXT[step]}


def reference_markdown() -> str:
    """docs/ERROR-CODES.md (generated: `python -m etch_for_altium.etch_errors > docs/ERROR-CODES.md`)."""
    def cell(kind: str | None, reason: str) -> str:
        if kind is None:
            return f"none: {reason}"
        mcp, cli = NEXT[kind]
        return f"`{mcp}` / `{cli}`"
    lines = [
        "# Error codes: retryable and next call",
        "",
        "<!-- generated from src/etch_for_altium/etch_errors.py; do not edit by hand -->",
        "",
        "Every error reply (MCP tools, `etch call`, verbs with `--json`, the CLI error envelope) carries two fields",
        "from one registry, next to `code` and `message`:",
        "",
        "- `retryable`: `true` when the same call can succeed later unchanged (busy host, timeout, lost connection).",
        "- `next`: the call that usually fixes or follows the error, as `{\"mcp\": ..., \"cli\": ...}`. It is left out",
        "  when the fix is not a call (the reason is listed below).",
        "",
        "A `*_STALE` refusal also returns `fresh_hash` (the file's current hash) when the host reports it: re-plan",
        "against it, check the plan still holds, and never pass the refused value back. Exit codes are unchanged.",
        "A host reply that already sets `retryable` keeps its own fields.",
        "",
        "The CLI error envelope also carries `error.http_status`: the HTTP status of the host reply that failed",
        "(a failed job takes the `http_status` of its job record's `error`). It is `null` when no HTTP reply",
        "carried the error (connection lost, timeout, a client-side check, a job failure outside the API layer).",
        "",
        "Successful `pull`, `release plan` and `release review` replies carry `next` too (pull -> plan -> review ->",
        "apply): " + ", ".join(f"{step}: `{value['mcp']}` / `{value['cli']}`" for step, value in SUCCESS_NEXT.items())
        + ".",
        "",
        "`{name}` is the action or verb that failed, `{plan}` the `.plan` action of an `.apply` (a stale verb apply",
        "names `etch_plan` / `etch release plan`; a stale hash outside a plan/apply pair names `etch_status`),",
        "`{job}` the job id (without one, `etch_wait_idle`).",
        "",
        "## Codes declared one by one",
        "",
        "| Code | Retryable | Next |",
        "|---|---|---|",
    ]
    lines += [f"| `{code}` | {'yes' if retryable else 'no'} | {cell(kind, reason)} |"
              for code, (retryable, kind, reason) in sorted(CODES.items())]
    lines += ["", "## Code families (first match wins)", "", "| Pattern | Retryable | Next |", "|---|---|---|"]
    lines += [f"| `{pattern.replace('|', '&#124;')}` | {'yes' if retryable else 'no'} | {cell(kind, reason)} |"
              for pattern, retryable, kind, reason in FAMILIES]
    lines += ["", "tests/test_error_registry.py fails when an emitted code matches neither table.", ""]
    return "\n".join(lines)


if __name__ == "__main__":      # pragma: no cover
    print(reference_markdown(), end="")

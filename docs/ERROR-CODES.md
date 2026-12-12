# Error codes: retryable and next call

<!-- generated from src/etch_for_altium/etch_errors.py; do not edit by hand -->

Every error reply (MCP tools, `etch call`, verbs with `--json`, the CLI error envelope) carries two fields
from one registry, next to `code` and `message`:

- `retryable`: `true` when the same call can succeed later unchanged (busy host, timeout, lost connection).
- `next`: the call that usually fixes or follows the error, as `{"mcp": ..., "cli": ...}`. It is left out
  when the fix is not a call (the reason is listed below).

A `*_STALE` refusal also returns `fresh_hash` (the file's current hash) when the host reports it: re-plan
against it, check the plan still holds, and never pass the refused value back. Exit codes are unchanged.
A host reply that already sets `retryable` keeps its own fields.

The CLI error envelope also carries `error.http_status`: the HTTP status of the host reply that failed
(a failed job takes the `http_status` of its job record's `error`). It is `null` when no HTTP reply
carried the error (connection lost, timeout, a client-side check, a job failure outside the API layer).

Successful `pull`, `release plan` and `release review` replies carry `next` too (pull -> plan -> review ->
apply): pull: `etch_plan` / `etch release plan`, plan: `etch_review` / `etch release review`, review: `etch_exec name="release apply"` / `etch release apply`.

`{name}` is the action or verb that failed, `{plan}` the `.plan` action of an `.apply` (a stale verb apply
names `etch_plan` / `etch release plan`; a stale hash outside a plan/apply pair names `etch_status`),
`{job}` the job id (without one, `etch_wait_idle`).

## Codes declared one by one

| Code | Retryable | Next |
|---|---|---|
| `ADD_TWICE` | no | none: a Part or Module object was added twice; create a new instance per address |
| `ADOPT_UNION_FOREIGN` | no | none: the keepout/dimension to adopt belongs to a union etch does not own (a user union or another etch feature); leave it observed, or remove it from that union in Altium first (details.address, details.union_index) |
| `ALTIUM_DOCUMENT_LIST_STALE` | no | none: Altium's open-document list holds a stale entry; restart the Altium instance (etch --instance-ctl stop, then start) and run the call again |
| `ARC_ENDPOINT_OFF_CIRCLE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `BARE_LENGTH` | no | `etch_describe name={name}` / `etch describe {name}` |
| `BOARD_PLACE_OFF_BOARD` | no | none: a placement move puts the part outside the board outline; fix its at_nm |
| `BOARD_PLACE_OUT_OF_RANGE` | no | none: a placement move is beyond Altium's 100 in workspace; fix its at_nm |
| `BOARD_RULE_DRIFT` | no | none: warning only: a rule etch created was renamed, re-kinded or re-scoped on the board since, so it is kept as a user rule; name it under remove_rules to remove it |
| `BOARD_RULE_KEPT_NATIVE` | no | none: warning only: Altium's default-named rules left out of the file are kept (name one under remove_rules to remove it), and the last rule of a kind Altium re-creates on save/reopen is kept (remove_rules cannot remove it); edit it instead |
| `BOARD_RULE_STATE_NOT_RECORDED` | no | none: the rules are on the board but .etch/state.json was not updated; fix the cause (message) and run etch board apply again |
| `BOM_FORMAT_UNSUPPORTED` | no | none: write the table with bom.export (format json with grouped=false, or csv) and pass that file as bom_path |
| `BOOK_ID_IS_DESIGNATOR` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `BUNDLE_OUTPUT_UNSAFE` | no | none: output_directory is the source document's folder (or a parent of it), or a non-empty folder that is not an earlier bundle of this kind; pass a new or empty folder |
| `CAVITY_CREATE_FAILED` | no | none: an internal or integrity fault; report it with the job id |
| `CAVITY_HEIGHT_INVALID` | no | none: height_mm must be > 0 and at most the thickest dielectric next to the layer (details.max_height_nm) |
| `CAVITY_OUTLINE_INVALID` | no | none: points_mm needs at least 3 [x, y] points with non-zero area and no self-crossing |
| `CODE_CALL_CAP` | no | none: the script made more etch calls than max_calls allows; batch the reads (fewer, larger calls) or raise max_calls |
| `CODE_SANDBOX_PROTOCOL` | no | none: an internal or integrity fault; report it with the job id |
| `CODE_SKILLS_UNAVAILABLE` | no | none: this host keeps no saved skills; run through etch_code or etch run |
| `CODE_SKILL_BAD` | no | none: send non-empty code and a one-line doc of at most 200 characters |
| `CODE_SKILL_IO` | yes | none: the skill store could not be read or written; check the etch cache directory |
| `CODE_SKILL_LIMIT` | no | none: the skill store is full: etch_api.skills.delete(name) one first |
| `CODE_SKILL_NAME` | no | none: a skill name is a Python identifier of at most 64 characters |
| `CODE_SKILL_SYNTAX` | no | none: the skill code does not compile: fix the syntax error and save again |
| `CODE_SKILL_TOO_LARGE` | no | none: a skill holds at most 16 KB of code: split it or save a shorter one |
| `CODE_SKILL_UNKNOWN` | no | none: no skill of that name: etch_api.skills.list() lists the saved ones |
| `COMPONENT_ITERATOR_UNAVAILABLE` | no | none: Altium returned no group iterator for the component (details: designator); reopen the PcbDoc and retry |
| `COMPONENT_SELECTOR_INVALID` | no | `etch_describe name={name}` / `etch describe {name}` |
| `CONNECTIVITY_OPERATION_MUST_RUN_ALONE` | no | none: this operation runs alone: send it as the only operation of its own plan/apply (details.kind, details.operation_count) |
| `CONSTRAINTS_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `CONSTRAINT_DELETE_CM_UNSUPPORTED` | no | none: the public API cannot remove a rule from a Constraint Manager board's constraint data; remove it in the Constraint Manager UI (classic boards: pcb.rules.apply) |
| `CONSTRAINT_DELETE_VALUES_FORBIDDEN` | no | none: op delete removes the whole rule; send it without params.values (params.kind is optional and only checked) |
| `CONSTRAINT_VALUES_ORDER` | no | none: minimum <= preferred <= maximum must hold after the write; read details.fields and details.nanometers and send values that keep the order |
| `COORD_UNREPRESENTABLE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `COPPER_ACCEPTED_INVALID` | no | none: every accepted_drc entry in the IR needs rule, reason and address or object; fix the IR |
| `COPPER_ADDRESS_DUPLICATE` | no | none: two copper resources share one address; merge their members into one resource and plan again |
| `COPPER_APPLY_STEP_FAILED` | no | none: a native step of design.pcb.copper.apply failed (details.step names it); the board was restored from the backup; report the step and the message |
| `COPPER_CHECKPOINT_BOARD_DIRTY` | no | none: the board changed since the last etch copper step; pull + plan-copper to see the diff, or pass force to discard the change |
| `COPPER_CHECKPOINT_BYTES_MISSING` | no | none: no native backup holds that checkpoint's board bytes (the board was edited outside etch after it); pull + plan-copper instead |
| `COPPER_CHECKPOINT_NONE` | no | none: no checkpoint yet; checkpoints are kept after clean apply-copper steps run with --state |
| `COPPER_CHECKPOINT_NOT_FOUND` | no | none: no checkpoint with that id; rollback-copper --list shows the kept ones |
| `COPPER_CHECKPOINT_STATE_INVALID` | no | none: the checkpoint index or state copy is unreadable or changed; list the checkpoints and pick another, or re-pull and re-plan |
| `COPPER_CHECKPOINT_VERIFY_FAILED` | no | none: the rolled-back board or state does not hash to the checkpoint; pull + plan-copper and report it |
| `COPPER_CHECK_INPUT_INVALID` | no | none: pass a pull-copper --members reply (or copper IR) and mm contexts; pair ends as NET=PAD_A,PAD_B |
| `COPPER_DRC_ACCEPTED_INVALID` | no | none: drc_accepted is a list of {rule, object} strings; fix the entries |
| `COPPER_DRC_ALLOWED_INVALID` | no | none: drc_allowed_new must be an integer >= 0 |
| `COPPER_DRC_MODE_CONFLICT` | no | none: drc_allowed_new is a gate-only alias; pass drc_mode gate or list the rows in the IR's accepted_drc |
| `COPPER_DRC_MODE_INVALID` | no | none: drc_mode is report (default, keeps the write) or gate; fix the value |
| `COPPER_FAULT_AFTER_INVALID` | no | none: fault_after accepts only "drc" (rollback canary) and needs drc true |
| `COPPER_FRAME_MISMATCH` | no | none: the contexts name different board origins; pass contexts of one board read in one frame |
| `COPPER_FRAME_UNKNOWN` | no | none: a board-frame context needs board_origin_nm [x, y]; read pcb.routing.context again (it carries the origin) or pass a context without frame (read as absolute) |
| `COPPER_INPUT_INVALID` | no | none: not copper resources; pass {resources}, the pull-copper reply as written or a resource list |
| `COPPER_INPUT_NOT_FOUND` | no | none: no file at the resolved path (relative paths resolve against the caller's folder, ETCH_CALLER_CWD, else the working directory); pass an absolute path |
| `COPPER_PLAN_HASH_MISMATCH` | no | none: 409, design.pcb.copper.apply recomputed nets_hash (DesignMerkle canonical form of the received nets, host copper_apply.nets_hash) and it differs; nothing was opened or written; re-plan and send the nets with their own hash |
| `COPPER_PULL_SUMMARY_ONLY` | no | none: the actual copper is a summaries-only pull; pull again with --members and re-run plan-copper |
| `COPPER_RESTORE_BOARD_CHANGED` | no | none: the board changed since that apply (hand edit or later apply); pull + plan-copper to see the diff, or restore the later receipt first |
| `COPPER_RESTORE_RECEIPT_INVALID` | no | none: the receipt is unreadable or names no backup; pass receipt_path of an apply that wrote the board |
| `COPPER_TRACK_CONTAINED` | no | none: the desired copper has a track lying inside a longer track of the same net, layer and width (Altium keeps only one); delete the inner track named in the message (when the message says the tracks already exist on the board, drop them from the desired file), then plan again |
| `COPPER_VIA_TENT_INVALID` | no | none: tent_top/tent_bottom are booleans on via members only; fix the IR |
| `COPPER_VIA_TENT_NOT_PERSISTED` | no | none: a requested via tent did not read back after save/reopen; the write was rolled back, see details.vias[].trace |
| `DBLIB_CONNECTION_FAILED` | no | none: Altium could not read the database behind the .DbLib; check the connection string and that the provider exists on the host |
| `DBLIB_CREATE_EXISTS` | no | none: the .DbLib already exists; dblib.create only writes new files (choose another name or inspect the existing one with dblib.inspect) |
| `DBLIB_CREATE_FAILED` | no | none: Altium refused a create/connect/export step; details.steps shows how far it got, the database was restored and the new .DbLib removed |
| `DBLIB_CREATE_HASH_MISMATCH` | no | none: the database changed since if_hash was taken; re-hash db_path and retry with the current SHA-256 |
| `DBLIB_CREATE_PARAMS` | no | `etch_describe name={name}` / `etch describe {name}` |
| `DBLIB_CREATE_SAVE_REJECTED` | no | none: Altium did not save the new .DbLib; the database was restored and the partial file removed |
| `DBLIB_FILE_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `DBLIB_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `DBLIB_NOT_AVAILABLE` | no | none: Altium returned no database library document for the path; check that the .DbLib opens in Altium (and its database provider is installed) |
| `DBLIB_SVN_REFUSED` | no | none: an SVN database library needs a repository checkout and credentials; etch reads local .DbLib files only |
| `DBLIB_VAULT_REFUSED` | no | none: Workspace/vault database libraries need a sign-in; etch reads local .DbLib files only |
| `DECOUPLING_GND_VIA` | no | none: add a ground via next to the cap's ground pad, or raise placement.decoupling.max_gnd_via_distance in the drawing profile |
| `DECOUPLING_PIN_DISTANCE` | no | none: move the cap toward the supply pin it serves, or raise placement.decoupling.max_pin_distance in the drawing profile |
| `DECOUPLING_SIDE` | no | none: put the cap on the same board side as the IC it serves, or set placement.decoupling.same_side false |
| `DECOUPLING_VALUE_ORDER` | no | none: place the smallest-value cap on that supply pin nearest to the pin |
| `DESIGN_FILE` | no | none: needs the user (approval, an interactive step or a setting); the reply names the step |
| `DESIGN_IR_STALE` | no | none: the IR file differs from the compiled source; rerun etch design compile without --check |
| `DESIGN_SOURCE_UNREADABLE` | no | none: the design source could not be read or imported; fix the path or the Python |
| `DEVICE_SHEET_AMBIGUOUS` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_CHANGED` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `DEVICE_SHEET_GEOMETRY_INVALID` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_HASH_INVALID` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_HOST_MAP_INVALID` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_HOST_PATH_UNMAPPED` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_IF_HASH_MISMATCH` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `DEVICE_SHEET_IN_PROJECT` | no | none: the design is not in the state this call needs; read message/details |
| `DEVICE_SHEET_NOT_FOUND` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_PLAN_HASH_MISMATCH` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_PLAN_SCHEMA` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_PLAN_STALE` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `DEVICE_SHEET_PROJECT_NOT_FOUND` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DEVICE_SHEET_RECEIPT_MISMATCH` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `DIFF_PAIR_NO_SIGNAL_LAYERS` | no | `etch_describe name={name}` / `etch describe {name}` |
| `DIGEST_INPUT_INVALID` | no | none: pass the pcb.routing.context reply (and the pull-copper reply) as written |
| `DIGEST_REGION_TOO_LARGE` | no | none: the freemap would exceed its row cap; raise --step or shrink --region |
| `DIGEST_UNKNOWN_LAYER` | no | none: --layer is not in the context's layer stack; use a listed layer |
| `DIGEST_UNKNOWN_NET` | no | none: a --nets name is not on the board; use a name from the digest |
| `DIGEST_UNKNOWN_PART` | no | none: a --parts designator is not on the board; use one from the digest |
| `DRAFTSMAN_ANCHOR_NOT_FOUND` | no | none: move start_mm/end_mm onto a board-view point (outline vertex, pad or hole centre) within 0.5 mm; details.nearest_mm is the closest one on the sheet |
| `DRAFTSMAN_ANGULAR_LINES_PARALLEL` | no | none: move line1_mm/line2_mm onto two board-view lines that meet at an angle (not parallel, not the same line) |
| `DRAFTSMAN_EXPORT_UNANCHORED_DIMENSION` | no | none: the design is not in the state this call needs; read message/details |
| `DRILL_PAIR_IN_USE` | no | none: keep the listed pairs in pairs[] or move their vias to another span first (pcb.via_types.apply assign); details.pairs names each pair and its via_count |
| `EMBEDDED_APPLY_READBACK_MISMATCH` | no | none: the reopened board did not match; the original was restored byte-exactly (details.native_details.pending); report it with the job id |
| `EMBEDDED_APPLY_ROLLED_BACK` | no | none: the change failed and the original was restored; read details.native_code |
| `EMBEDDED_COMPONENTS_INSPECT_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `EMBEDDED_COMPONENT_AMBIGUOUS` | no | none: more than one component has this designator; annotate the board first |
| `EMBEDDED_COMPONENT_NOT_FOUND` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `EMBEDDED_FAULT_AFTER_INVALID` | no | none: fault_after accepts only "readback" (rollback canary) |
| `EMBEDDED_LAYER_HAS_COMPONENTS` | no | none: components sit on the layer; move them off before setting placement None |
| `EMBEDDED_LAYER_NOT_INNER` | no | none: embedding needs an inner signal layer; top and bottom keep BodyUp/BodyDown |
| `EMBEDDED_LAYER_NOT_SIGNAL` | no | none: the layer is not a signal layer of the stack; use a name from details.signal_layers |
| `EMBEDDED_OPERATIONS_INVALID` | no | none: operations is 1..64 objects with op set_component_placement, embed_component or add_cavity and their fields |
| `EMBEDDED_PLACEMENT_INVALID` | no | none: placement is None, BodyUp or BodyDown |
| `EMBEDDED_TARGET_PLACEMENT_NONE` | no | none: the layer's component placement is None; set it to BodyUp or BodyDown first (op set_component_placement, earlier in the same call) |
| `ETCH_PAUSED` | yes | `etch_wait_idle` / `etch host wait-idle` |
| `EXEC_TIMEOUT` | yes | `etch_job job_id={job}` / `etch job {job} --wait` |
| `FANOUT_APPLY_NO_COPPER` | no | none: fanout apply is refused for now (live runs created no copper); place fanout copper with pcb.routing.topology.apply |
| `FANOUT_CONTEXT_UNCOVERED` | no | none: pull pcb.routing.context with a scope covering the named area (the part's nets or a region) |
| `FANOUT_PART_UNKNOWN` | no | none: pass a designator whose pads are in the context (pcb.routing.context) |
| `FANOUT_PATTERN_INVALID` | no | none: pattern: auto, dogbone, alternate or via-array (via-array: exposed pad only) |
| `FANOUT_RULES_CONFLICT` | no | none: pass either a rules file or mask_sliver (the rules file sets the sliver) |
| `FANOUT_RULES_INVALID` | no | none: pass a .RUL file written by pcb.rules.export |
| `FANOUT_RULE_PERSISTED` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `FANOUT_RULE_SCOPE_STRADDLE` | no | none: the stub crosses Width rule scopes whose limits do not overlap: widen one rule or move its region |
| `FANOUT_RULE_SCOPE_UNSUPPORTED` | no | none: a board Width rule scope outside the offline subset may match the site: simplify the scope or route the pin by hand |
| `FANOUT_RULE_WIDTH` | no | none: a stub width outside its board Width rule limits: fix the rule or the width option |
| `FANOUT_SIDE_INVALID` | no | none: side: W, E, S, N or EP |
| `FANOUT_TENT_INVALID` | no | none: tent: none, top, bottom, both or auto; ep_tent: none, top, bottom or both |
| `FANOUT_VIA_SIZE_MISSING` | no | none: pass a context with a RoutingVias rule, or via_diameter and via_hole with units |
| `FENCE_SITES_SKIPPED` | no | none: strict: some fence sites fail the clearance or outline check; read details.changes, or call without strict to place only the passing sites |
| `FLOAT_QUANTITY` | no | `etch_describe name={name}` / `etch describe {name}` |
| `FREE_PRIMITIVE_UNION_FOREIGN` | no | none: the text/fill/region belongs to a union etch does not own (a user union or another etch feature); leave it observed, or remove it from that union in Altium first (details.address, details.union_index) |
| `GRID_TOO_FINE` | no | none: copper grid_nm is below 5 nm; re-plan the copper with grid_nm >= 5 |
| `GROUPS_COMPONENT_LOCKED` | no | none: the part is locked in the design; unlock it first (design.pcb locked:false), then call again |
| `HARNESS_WIRING_PROJECT_UNSUPPORTED` | no | none: Altium connects harness wires only in a wiring diagram of a .PrjHar or a free document; create the WirDoc without project_path (or remove it from details.project_path) and retry |
| `HEADER_ITEM_INVALID` | no | none: a header item has the wrong type or shape; see the message for the expected form |
| `HEADER_RULE_KIND_UNKNOWN` | no | none: the rule kind is not an etch rule kind; use one named in the message |
| `HEADER_UNIT_INVALID` | no | none: the board unit is mm or mil |
| `HEADER_UNIT_LATE` | no | none: unit must be the first header item of the board class; move it above outline/rules |
| `HEADER_UNIT_MISSING` | no | none: the board declares header items without unit; add unit = 'mm' (or 'mil') as the first item |
| `HOST_SLOT_OCCUPIED` | yes | `etch_wait_idle` / `etch host wait-idle` |
| `IF_HASH_REQUIRED` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `INSPECTION_PARAMETER_RENAMED` | no | none: schematic.inspect: max_primitives was renamed to page_limit (with page_offset for the next page); resend with page_limit |
| `INVALID_PARAMS` | no | `etch_describe name={name}` / `etch describe {name}` |
| `IPC_CSV_UNTERMINATED_QUOTE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `JOB_RESTART_ROLLBACK_NEEDS_ATTENTION` | no | none: the host restarted during a writing job and a file it wrote was changed since or lost its backup, so it was left as found; compare details.files (path, backup, hashes) and restore or keep each file by hand |
| `JOB_WAIT_TIMEOUT` | yes | `etch_job job_id={job}` / `etch job {job} --wait` |
| `LAYER_IN_USE` | no | none: native objects still sit on the layer the stack would lose (details.objects / the plan blocker's reason name them as kind:unique_id); delete or move them first, then plan again |
| `LAYER_REMOVE_DROPS_PLANE_CONNECTIONS` | no | none: warning only: removing the internal plane deletes its split planes; the vias/pads named per net lose their plane connection, route those nets another way |
| `LAYER_REMOVE_PLANE_UNSUPPORTED` | no | none: removing an internal plane layer through the API does not survive save + reopen; remove the layer in Altium's Layer Stack Manager |
| `LAYER_STACK_UNAVAILABLE` | no | none: the board has no readable layer stack; reopen the PcbDoc and retry |
| `LENGTH_OUT_OF_RANGE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `LENGTH_SYNTAX` | no | `etch_describe name={name}` / `etch describe {name}` |
| `LENGTH_UNIT_UNKNOWN` | no | `etch_describe name={name}` / `etch describe {name}` |
| `LIBRARY_CMPLIB_FILE_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `LIBRARY_CMPLIB_HASH_MISMATCH` | no | none: if_hash differs from the file's lower-case sha256; re-read the file and pass the current hash |
| `LIBRARY_CMPLIB_LOAD_FAILED` | no | none: Altium could not load the .CmpLib into a component set; check that it opens in the Altium CmpLib editor |
| `LIBRARY_CMPLIB_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `LIBRARY_CMPLIB_NOT_AVAILABLE` | no | none: the component library manager is not loaded in this Altium instance |
| `LIBRARY_CMPLIB_READBACK_MISMATCH` | no | none: an internal or integrity fault; report it with the job id |
| `LIBRARY_CMPLIB_SAVE_FAILED` | no | none: IComponentSet.SaveToFile failed (returned false or raised); nothing was published and the temp file was removed |
| `LIBRARY_CMPLIB_SAVE_NO_FILE` | no | none: IComponentSet.SaveToFile reported success but no file exists at the temp path named in the message; nothing was published |
| `LIBRARY_CMPLIB_SAVE_UNAVAILABLE` | no | none: no CmpLib save route without the Workspace connection; nothing was written; details.plan is the validated request: create the library in Altium by hand |
| `LIBRARY_CMPLIB_VAULT_REFUSED` | no | none: Workspace/vault component libraries need a sign-in; etch reads local .CmpLib files only |
| `LIBRARY_PASTE_PERCENT_PAD_ONLY` | no | none: Altium keeps a paste-mask percent on pads only; on a fill, region or track use paste_mask_expansion_mode manual or rule (details.unique_id) |
| `MATCHED_LENGTH_STYLE_UNKNOWN` | no | `etch_describe name={name}` / `etch describe {name}` |
| `MATCHED_LENGTH_TOLERANCE_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `MBA_EXPORT_FORMAT_DIALOG_BOUND` | no | none: Altium writes this format only through its save dialog; use format step or parasolid |
| `MCAD_OUTLINE_KIND` | no | none: only a polygon board outline is emitted to <board>.mcad.json; declare the outline as a polygon |
| `MEMORY_BUDGET_EXCEEDED_DURING_APPLY` | no | none: Altium's private memory passed the lifecycle hard cap during the apply and every candidate file was restored (details.journal_path); restart the Altium instance (etch --instance-ctl stop, then start) and run the call again |
| `MEMORY_RESTART_REQUIRED` | no | none: Altium's private memory stayed over the lifecycle hard cap after the previous job; restart the Altium instance (etch --instance-ctl stop, then start) and run the call again |
| `MODULE_BUILT_TWICE` | no | none: an internal or integrity fault; report it with the job id |
| `NET_CLASS_ENABLED_NOT_PERSISTED` | no | none: Altium does not save a net class's enabled state; drop enabled:false and leave the class out of the rule's scope instead |
| `PAD_OFFSET_ONE_PER_PAD` | no | none: a pad has one offset from the hole for all layers in every pad mode: drop mid_offset_*/bottom_offset_* and stack_layers row offsets, or make them equal to offset_x_internal/offset_y_internal |
| `PAD_STACK_MID_LAYER1_IS_SUMMARY` | no | none: in a full stack MidLayer1 is the mid summary: set mid_x_size_internal/mid_y_size_internal/mid_shape instead of a different MidLayer1 row |
| `PASSIVE_SIZE` | no | none: use the profile's placement.passive_size.default package, or give the part a size_reason |
| `PATCH_COMPONENT_LOCKED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `PATCH_FIELD_NOT_WRITABLE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `PATH_TYPE_UNSUPPORTED` | no | none: pass a design file path with one of the listed suffixes; a path cut short by a shell echo (backslash-c) has no suffix: build it with printf '%s' |
| `PCBDOC_CHANGED_BY_EXPORT` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `PCBDOC_READ_ONLY` | no | none: the target PcbDoc is read-only; clear the read-only attribute, then apply again |
| `PCB_APPLY_FAULT_INVALID` | no | none: fault_after accepts only "first-setter" or "after-repour" (rollback canary); nothing was written |
| `PCB_APPLY_FAULT_NOT_REACHED` | no | none: fault_after "after-repour" but the apply repoured no pour; the board was restored; use a plan whose moved copper overlaps a pour |
| `PCB_FANOUT_PLAN_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `PCB_JUMPERS_APPLY_ROLLED_BACK` | no | none: the jumper write failed after the backup; the PcbDoc was restored (details.byte_exact, details.rollback.native_code); read details before retrying |
| `PCB_JUMPERS_APPLY_STALE` | no | none: the PcbDoc changed since if_hash was read; read it again and pass the new hash |
| `PCB_JUMPERS_ASSIGNMENTS_INVALID` | no | none: assignments must be a non-empty array of {pad, jumper_id 0..32767}, each pad once |
| `PCB_JUMPERS_COMPONENT_NOT_FOUND` | no | none: the designator does not name exactly one placed component; nothing was written |
| `PCB_JUMPERS_FAULT_INVALID` | no | none: fault_after accepts only "save" (rollback canary) |
| `PCB_JUMPERS_INSPECT_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `PCB_JUMPERS_PAD_NOT_FOUND` | no | none: a named pad does not exist exactly once on the component; nothing was written (details.component_pads) |
| `PCB_JUMPERS_READBACK_MISMATCH` | no | none: after save and reopen a JumperID or the component kind differs; the file was restored |
| `PCB_JUMPERS_SET_KIND_INVALID` | no | none: set_kind accepts only "jumper" |
| `PCB_JUMPERS_SET_KIND_PADS_MISMATCH` | no | none: set_kind needs assignments that name every pad of the component exactly once; nothing was written (details.pad_count) |
| `PCB_JUMPER_COMPONENT_KIND` | no | none: the component is not of kind Jumper; nothing was written; pass set_kind "jumper" to change its kind in the same call |
| `PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE` | no | none: Altium reads no per-set active layer back, so it cannot be a desired value; drop active_layer_id from the layer-set spec |
| `PCB_LAYER_SET_BUILTIN_READONLY` | no | none: Altium regenerates its built-in layer sets (names starting with '&') from the layer stack; edit the layer stack or a user layer set |
| `PCB_LAYER_SET_DELETE_UNAVAILABLE` | no | none: the desired root drops a named layer set and the native API cannot delete one; keep every set in the desired root (an observe set is kept as is), delete it in Altium by hand |
| `PCB_PAD_SWAP_IDS_INVALID` | no | none: send pad_swap_ids as [{designator, pad, swap_id_pad?, swap_id_part?}], each pad once and with at least one swap id |
| `PCB_PAD_SWAP_PAD_AMBIGUOUS` | no | none: several pads of the component share that name; nothing was written (details.pad_matches) |
| `PCB_PAD_SWAP_PAD_NOT_FOUND` | no | none: the named pad does not exist on exactly one PCB component; nothing was written (details.designator, details.pad); check the footprint pad names |
| `PCB_PAD_SWAP_READBACK_FAILED` | no | none: a pad did not keep its swap ids after save; inspect the candidate (details.pads) before retrying |
| `PCB_QUERY_ALTIUM_ERROR` | no | `etch_describe name={name}` / `etch describe {name}` |
| `PLACE_CHANNEL_CONGESTION` | no | none: widen the gap between the two parts or move nets out of it; the capacity uses placement.channels.track_width and .clearance from the profile |
| `PLACE_ESCAPE_BLOCKED` | no | none: move the named blocking pads away from the pin's escape side so a via (placement.escape.via_diameter plus two clearances) fits |
| `PLACE_ESCAPE_VIA` | no | none: these pins escape only through a via next to the IC; keep the room free or move the blocker beyond placement.escape.length |
| `PLANES_INPUT_CHANGED_BEFORE_SAVE` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `PORT_WIDTH_IGNORED_BY_AUTO_SIZE` | no | none: auto_size true lets Altium size the port and ignores width_internal; set auto_size false to keep the width, or drop width_internal |
| `POUR_AMBIGUOUS` | no | none: several pulled polygons carry the pour name; rename or remove the extra ones in Altium |
| `POUR_DUPLICATE` | no | none: two pours share a name (case-insensitive); rename one in pours() |
| `POUR_INVALID` | no | none: Pour(name, net=, layer=, outline=, order=) got a bad argument; fix the pours() source |
| `POUR_LAYER_INVALID` | no | none: the pour layer is not a signal copper layer of the stackup; fix layer= |
| `POUR_MARGIN_TOO_LARGE` | no | none: the board_margin inset collapses the outline; use a smaller margin |
| `POUR_MOVED_CONFLICT` | no | none: the project state owns both the moved block's from and to addresses; drop the moved block or the stale row |
| `POUR_MOVED_DECLARED` | no | none: the moved block's from pour is still declared in pours(); drop that pour or the moved entry |
| `POUR_MOVED_INVALID` | no | none: moved() must return Moved(from_, to) with two different pour names, each from once |
| `POUR_MOVED_UNKNOWN` | no | none: the moved block's to is not a declared pour, or the project state has no row at its from address |
| `POUR_NET_UNKNOWN` | no | none: the pour net is not a net of the design or the pulled board; fix net= or add the net |
| `POUR_ORDER_INVALID` | no | none: pour orders must be ints 1..N, each once; fix order= in pours() |
| `POUR_OUTLINE_UNKNOWN` | no | none: board_margin() needs a header outline; declare the board outline first |
| `POUR_OUTSIDE_OUTLINE` | no | none: a pour vertex lies outside the board outline; move it inside |
| `POUR_PLAN_INVALID` | no | none: --pours takes the compiled <board>.pours.json (org.etch.pcb-pour-plan); recompile |
| `PROJECT_HANDLE_AS_PATH` | no | none: pass the outside:<n>-<hash> value as project_handle, not project |
| `QUANTITY_PRECISION` | no | `etch_describe name={name}` / `etch describe {name}` |
| `READ_ONLY` | no | none: needs the user (approval, an interactive step or a setting); the reply names the step |
| `REPLAY_CACHE_FULL` | yes | none: too many signed requests inside the host's replay window (default 60 s); retry after the window ends, wait-idle does not clear it |
| `REPORTED_OUTPUT_MISSING` | no | none: Altium reported a generated file it did not write (details.missing_files); check the OutJob output in Altium; a rerun repeats it |
| `RESULT_TOO_LARGE` | no | none: the reply could not be spilled to disk; free space in the etch state folder |
| `REUSE_PCB_DESIGNATOR_MAP` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `ROOM_MEMBER_GEOMETRY_UNKNOWN` | no | none: a margin= room needs a Place and a library Footprint with pads for every member; add them or give rect=/polygon= |
| `ROOM_TIGHTER_THAN_MEMBERS` | no | none: warning only: member pads reach outside a hand rect=/polygon= room; widen it or use margin= |
| `ROUTER_CHANGED_OTHER_COPPER` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `ROUTER_NO_EFFECT` | no | none: the router command changed no copper (already glossed/retraced, or nothing routable); the board was rolled back unchanged, so do not repeat the same call |
| `ROUTE_CHANGE_UNRELATED` | no | none: a declared or carried route changed on a net no moved pad touches; move it in its own change set |
| `ROUTE_DECLARED_INVALID` | no | none: a placement file's declared route needs a unique pcb/route/* address and valid segments |
| `ROUTE_DIRECTION` | no | none: go() takes a direction word (see the route DSL DIRECTIONS) or integer degrees; fix the route source |
| `ROUTE_FEAS_ESCAPE_BLOCKED` | no | none: advisory: the pad reaches no free via site; free the named blockers or escape on the pad layer by hand |
| `ROUTE_FEAS_GAP_OVER` | no | none: advisory: more open edges cross this gap than tracks fit; route some round it, on another layer or move a bounding object |
| `ROUTE_FEAS_INPUT` | no | none: pass a pcb.routing.context reply, copper IR docs and edges as NET:END:END (a pad in the context, NET via K from the copper or via@X,Y in mm) |
| `ROUTE_FEAS_LIMIT` | no | none: advisory: the search budget ran out; raise --budget or check a smaller --margin |
| `ROUTE_FEAS_NO_PATH` | no | none: advisory: no path through free space on the signal layers; move or reroute a named wall object |
| `ROUTE_FEAS_NO_VIA_SITE` | no | none: advisory: no legal via site within reach of the pad; move or remove the objects named in refused_by |
| `ROUTE_FEAS_SHARED_GAP` | no | none: advisory: this edge and the named others each pass only through this gap, which fits fewer tracks; choose which one takes it or widen the gap |
| `ROUTE_FEAS_VIA_SITES` | no | none: advisory: legal via sites exist within reach of the pad; the nearest is named, place the via there |
| `ROUTE_LOCK_INVALID` | no | none: the route lock file is unreadable or not etch.routes.lock v1; delete it or relock |
| `ROUTE_LOCK_MODE` | no | none: frozen and relock exclude each other and need a lock= path |
| `ROUTE_LOCK_STALE` | no | none: frozen route lock: the named legs changed area or spec; compile without frozen to re-solve them |
| `ROUTE_MEMBER_INVALID` | no | none: a route member is not writable (kind, per-kind fields, integer *_nm, [x, y] points, boolean tenting, the route's own net); fix the member in the route file |
| `ROUTE_MEMBER_NET_UNKNOWN` | no | none: the route's net is no pcb/net/* resource of the desired bundle; pull again or fix the route address |
| `ROUTE_MODE` | no | none: the resolver mode is walkaround (default) or shove; fix the mode= / modes= value |
| `ROUTE_OPERATION_UNSUPPORTED` | no | none: a route applies only as an update of observed copper; pull first, then change the observed route |
| `ROUTE_SHOVE_LIMIT` | no | none: shove_limits takes max_routes (int >= 0), max_displacement (a length) and max_depth (int 1..8); fix the value |
| `ROUTE_SHOVE_PAIR` | no | none: pairs takes DiffPair objects or 2-tuples of two different net names, each net in one pair; fix the pairs= value |
| `ROUTE_SOLVE_BLOCKED` | no | none: an auto() anchor or waypoint sits inside an obstacle plus clearance; move it |
| `ROUTE_SOLVE_CONTEXT` | no | none: auto() legs need compile_routes(..., context=<pcb.routing.context reply>) |
| `ROUTE_SOLVE_LIMIT` | no | none: the resolver search budget ran out; add a waypoint or a smaller margin |
| `ROUTE_STYLE` | no | none: route style must be one of the route DSL STYLES; fix the route source |
| `ROUTE_UNSOLVABLE` | no | none: no same-layer path around the named obstacle; the resolver adds no vias or layers: add a waypoint or a via, or move parts |
| `ROUTE_VERIFY_CLEARANCE` | no | none: a compiled path breaks the clearance to foreign copper and was left out (reply refused); add a waypoint or move parts |
| `ROUTE_VERIFY_SHORT` | no | none: a compiled path touches foreign copper and was left out (reply refused); add a waypoint, a via or a fixed leg, or move parts |
| `ROUTE_WHATIF_GAIN` | no | none: advisory: the proposed move lowers the ratsnest score (length + crossings); the model decides whether to place it |
| `ROUTE_WHATIF_INPUT` | no | none: pass a pcb.routing.context reply and moves as REF:DX,DY[,ROT] for parts with pads in the context |
| `ROUTE_WHATIF_LOSS` | no | none: advisory: the proposed move raises the ratsnest score; try the rotation hint or another spot |
| `ROUTE_WHATIF_NEUTRAL` | no | none: advisory: the proposed move leaves the ratsnest score unchanged |
| `ROUTE_WHATIF_OVERLAP` | no | none: advisory: a moved pad lands on another part's pad or off the board; shift the move |
| `RULES_EXPORT_KIND_UNQUALIFIED` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `RULES_FILE_KIND_UNQUALIFIED` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `RULE_PRIORITY_INVALID` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_PRIORITY_READBACK_MISMATCH` | no | none: After save/reopen the stored priority order of a rule kind differs from the request; details give expected, actual and stored_order |
| `RULE_SCOPE_BOARD_UNIT_UNKNOWN` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_SCOPE_INVALID` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_SCOPE_LENGTH_SYNTAX` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_SCOPE_NOT_DRC_PROVEN` | no | none: warning only: the scope is multi-term or uses InRegion; prove it with a DRC count on a copy (SCOPE-DRC) |
| `RULE_SCOPE_UNIT_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_SCOPE_UNIT_UNKNOWN` | no | `etch_describe name={name}` / `etch describe {name}` |
| `RULE_WIDTH_CCC_DEFAULT` | no | none: warning only: a scoped Width rule leaves check_connected_copper at the default while a competing Width rule sets it false; set it explicitly |
| `SCAFFOLD_TEMPLATE_NOT_FOUND` | no | none: the resolved scaffold template (details.resolved) does not exist; put the template there or name an existing one and plan again |
| `SCAFFOLD_TEMPLATE_OUTSIDE_ALLOWED_ROOTS` | no | none: a scaffold or sheet-book template must be a full path under an allowed root or a plain name under etch's template root (details.template_root); correct the template and plan again |
| `SCHEMATIC_APPLY_READBACK_MISMATCH` | no | none: the written constraints do not re-plan empty; the project folder was restored; report it with the job id |
| `SCHEMATIC_APPLY_ROLLED_BACK` | no | none: the apply failed and the project folder was restored byte-exact; read details.code |
| `SCHEMATIC_CONSTRAINT_KIND_UNSUPPORTED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `SCHEMATIC_CONSTRAINT_NET_REQUIRED` | no | `etch_describe name={name}` / `etch describe {name}` |
| `SCHEMATIC_DESIGNATOR_AMBIGUOUS` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `SCHEMATIC_PIN_SWAP_CROSS_PART` | no | none: the pin update method checks pin swaps within one part; plan a swap whose two pins are on the same part, or use the default update method |
| `SCHEMATIC_PLAN_STALE` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `SCH_ATTACH` | no | none: the attach request is invalid (kind, net, side, stub); fix the arguments |
| `SCH_NOT_PLACED` | no | none: the pin's part is not placed on this sheet; place it first |
| `SCH_NO_SYMBOL` | no | none: the part has no bound Symbol; bind one (IR-2B) before asking for geometry |
| `SCH_OFF_GRID` | no | none: a symbol origin, pin end or wire vertex is off the sheet grid; move it |
| `SCH_PIN_UNKNOWN` | no | none: the symbol has no such pin (or a pin designator twice); check the SchLib |
| `SCH_PLACE_TWICE` | no | none: the part is already placed on this sheet; place each part once |
| `SCH_PORT_LABEL_SAME_NAME` | no | none: a port and a net label of one name on one sheet stay separate nets in Altium; wire to the existing port or use the one port |
| `SCH_PRIMITIVE_UNKNOWN` | no | none: a symbol primitive has no exact geometry in the helper; report it |
| `SCH_ROTATION` | no | none: rotation/orientation must be 0, 90, 180 or 270 and mirror a bool |
| `SCH_SHEET_ENTRY` | no | none: a sheet entry needs side left or right and io_type input, output, bidirectional or unspecified; fix the entry |
| `SCH_UNION_READBACK_MISMATCH` | no | none: the reopened SchDoc does not carry the planned union membership; the apply restores the backup (SCH_UNION_APPLY_ROLLED_BACK carries this code); read the details before retrying |
| `SCH_UNION_WRITE_UNAVAILABLE` | no | none: this Altium build does not expose the typed schematic UnionIndex setter on the document's objects; nothing was changed; edit the union in Altium by hand |
| `SCH_UNIT_UNREPRESENTABLE` | no | none: the length is not a whole number of schematic tcoord; use mil steps |
| `SCH_VERTEX_ON_WIRE` | no | none: a wire corner touches another wire; end the wire there instead |
| `SCH_WIRE_NOT_ORTHOGONAL` | no | none: a wire segment is diagonal; add a corner vertex |
| `SCH_WIRE_OVERLAP` | no | none: the wire overlaps an existing wire segment; reroute or end on it |
| `SCH_WIRE_REFUSED` | no | none: the wire breaks a drawing rule; fix the path per the findings |
| `SCH_WIRE_THROUGH_POINT` | no | none: the wire passes through a contact without ending there; reroute |
| `SCH_WIRE_ZERO_SEGMENT` | no | none: two consecutive wire vertices are equal; drop one |
| `SCH_X_JOIN` | no | none: four or more wire arms would meet; draw two offset T joins |
| `SCRIPT_RUNTIME_ERROR` | no | none: the script raised a run-time error after it started (Altium's Error message was acknowledged with OK); read details.receipt_path (documents = partial side effects), fix the script, then re-plan and re-approve |
| `SELECT_DESIGNATOR_AMBIGUOUS` | no | `etch_describe name={name}` / `etch describe {name}` |
| `SHEETS_INVALID` | no | none: Board.sheets() must return a list of Sheet objects; fix the design source |
| `SHEET_DUPLICATE` | no | none: a hierarchy sheet is drawn by two Sheet objects; keep one Sheet per module |
| `SHEET_ID_COLLISION` | no | none: a generated sheet object id (W, L, P, PT + number) equals a part key case-insensitively; rename the part |
| `SHEET_MISSING` | no | none: hierarchy sheets have no Sheet in Board.sheets(); add one Sheet per module listed |
| `SHEET_UNKNOWN` | no | none: a Sheet or sheet symbol names a module that is not a hierarchy sheet; use the names in the message |
| `STALE_POUR_DRC_ROWS` | no | none: needs the user (approval, an interactive step or a setting); the reply names the step |
| `STATE_RESTORE_NO_JOURNAL` | no | none: no state restore journal: only a place whose state restore failed after a rollback keeps one; re-read the board (etch board place --dry-run) |
| `STATE_RESTORE_PCBDOC_CHANGED` | no | none: the PcbDoc changed since the rollback the journal recorded; the snapshot no longer fits, re-read the board (etch board place --dry-run) |
| `STATE_RESTORE_SNAPSHOT_MISMATCH` | no | none: the snapshot bytes do not hash to the journal's snapshot_sha256; pass the right file or re-read the board |
| `STATE_RESTORE_SNAPSHOT_MISSING` | no | none: the kept pre-apply state file is gone; pass --snapshot <path> to a copy with the journal's snapshot_sha256 |
| `SWAP_COMPONENT_LOCKED` | no | none: the part is locked in the design; unlock it first (design.pcb locked:false), then call again |
| `SWAP_OPTIMIZER_CONFIGURATION_DIALOG` | no | none: Altium opened its pin-swap configuration dialog; etch cancelled it and rolled the run back; configure swap information first |
| `SWAP_OPTIMIZER_DISCOVERY_MUTATED_FILE` | no | none: an internal or integrity fault; report it with the job id |
| `SWAP_OPTIMIZER_NO_SWAP_INFO` | no | none: no PCB component has pin swapping enabled and pad swap IDs, so the optimizer was not run (no native call); configure swap information first (details lists the counts) |
| `TARGET_COMPONENT_LOCKED` | no | none: the part is locked in the design; unlock it first (design.pcb locked:false), then call again |
| `UNDECLARED` | no | `etch_search query={name}` / `etch search {name}` |
| `UNION_MEMBER_ALREADY_IN_UNION` | no | none: the object is in another union (details.union_index); add that index to break in the same request, or leave the object out |
| `UNION_MEMBER_LOCKED` | no | none: a locked schematic object cannot join or leave a union; unlock the objects in details.unique_ids in Altium, then plan again |
| `UNION_NOT_FOUND` | no | none: no object carries that union index; pick one of details.unions (schematic.unions.inspect lists them) |
| `UNKNOWN_ACTION` | no | `etch_search query={name}` / `etch search {name}` |
| `USAGE` | no | `etch_describe name={name}` / `etch describe {name}` |
| `USER_STEP` | no | none: needs the user (approval, an interactive step or a setting); the reply names the step |
| `WIDTH_LAYERS_INVALID` | no | `etch_describe name={name}` / `etch describe {name}` |
| `WIDTH_LAYER_NOT_SIGNAL` | no | none: a Width rule has values only for signal layers; use a name from details.signal_layers |

## Code families (first match wins)

| Pattern | Retryable | Next |
|---|---|---|
| `^(TIMEOUTERROR&#124;JOBWAITTIMEOUT)$` | yes | `etch_job job_id={job}` / `etch job {job} --wait` |
| `^(CONNECTION[A-Z]*ERROR&#124;URLERROR&#124;BROKENPIPEERROR)$` | yes | `etch_doctor` / `etch doctor` |
| `^[A-Z]+(ERROR&#124;EXCEPTION&#124;SKIPPED&#124;CONFLICT&#124;MISSING)$` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `^(CAM&#124;CIRCUIT&#124;ISLANDS&#124;VIEW&#124;ROUTE&#124;STITCH&#124;SPATIAL&#124;REUSE)_([A-Z]*ERROR)?$` | no | `etch_describe name={name}` / `etch describe {name}` |
| `^(ALTIUM_QUALIFICATION&#124;PACKAGE&#124;UPGRADE_CHECK&#124;UPGRADE_GATE&#124;MA\d+&#124;CARRIER&#124;CERTIFICATE)_` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `_(STALE&#124;CHANGED&#124;CHURN&#124;DRIFT&#124;DRIFTED&#124;OUTDATED&#124;EXPIRED)$` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `(_&#124;^)(TIMEOUT&#124;TIMED_OUT&#124;BUSY&#124;LOCKED&#124;IN_PROGRESS&#124;RUNNING&#124;QUEUED&#124;PENDING&#124;RETRY&#124;THROTTLED&#124;PAUSED&#124;CANCELLED&#124;CANCELED&#124;INTERRUPTED)(_&#124;$)` | yes | `etch_wait_idle` / `etch host wait-idle` |
| `^(HOST&#124;CLIENT&#124;BRIDGE&#124;SERVER&#124;WORKER&#124;PLUGIN&#124;ALTIUM&#124;INSTANCE)_UNAVAILABLE$` | yes | `etch_doctor` / `etch doctor` |
| `(_&#124;^)(UNREACHABLE&#124;OFFLINE&#124;NOT_RUNNING&#124;NOT_READY&#124;NOT_CONNECTED&#124;CONNECTION&#124;DISCONNECTED&#124;NOT_STARTED&#124;STOPPED&#124;CRASHED&#124;RESTART)(_&#124;$)` | yes | `etch_doctor` / `etch doctor` |
| `(_&#124;^)UNAVAILABLE(_&#124;$)` | no | `etch_doctor` / `etch doctor` |
| `(_&#124;^)(APPROVAL&#124;APPROVED&#124;UNAPPROVED&#124;FORBIDDEN&#124;DENIED&#124;NOT_ALLOWED&#124;BLOCKED&#124;REFUSED&#124;READ_ONLY&#124;PERMISSION&#124;UNAUTHORIZED&#124;SIGNATURE&#124;SIGNED&#124;UNSIGNED&#124;POLICY&#124;CONSENT&#124;CONFIRM&#124;USER&#124;LICEN[CS]E&#124;TRUST&#124;TRUSTED&#124;UNTRUSTED&#124;PROTECTED&#124;QUALIFIED&#124;UNQUALIFIED&#124;PROMOTED&#124;NOT_PROMOTED&#124;TEST_ONLY&#124;GATED&#124;SEALED&#124;REVOKED)(_&#124;$)` | no | none: needs the user (approval, an interactive step or a setting); the reply names the step |
| `(_&#124;^)(INVALID&#124;REQUIRED&#124;UNKNOWN&#124;UNSUPPORTED&#124;MALFORMED&#124;TYPE&#124;FIELD&#124;FIELDS&#124;EXTENSION&#124;ARGUMENT&#124;ARGUMENTS&#124;PARAM&#124;PARAMS&#124;OPTION&#124;OPTIONS&#124;FORMAT&#124;SCHEMA&#124;VERSION&#124;RANGE&#124;NEGATIVE&#124;ZERO&#124;TOO_LARGE&#124;TOO_SMALL&#124;TOO_LONG&#124;TOO_MANY&#124;TOO_FEW&#124;LARGE&#124;SMALL&#124;LONG&#124;SHORT&#124;COUNT&#124;LIMIT&#124;AMBIGUOUS&#124;MISMATCH&#124;ONLY&#124;EXCLUSIVE&#124;COMBINATION&#124;CONFLICTING&#124;UNEXPECTED&#124;NOT_APPLICABLE&#124;INAPPLICABLE&#124;SYNTAX&#124;PARSE&#124;DECODE&#124;ENCODING&#124;JSON&#124;BAD&#124;WRONG&#124;ILLEGAL&#124;OUT_OF_RANGE&#124;OVERFLOW&#124;UNITS?&#124;NAME&#124;ID&#124;KIND&#124;MODE&#124;SCOPE&#124;SELECTOR&#124;QUERY&#124;EXPRESSION&#124;PATH&#124;PATHS&#124;URL&#124;KEY&#124;CURSOR&#124;PAGE&#124;DIGEST&#124;BUDGET&#124;EXCEEDED)(_&#124;$)` | no | `etch_describe name={name}` / `etch describe {name}` |
| `(_&#124;^)(EXISTS&#124;EXIST&#124;ALREADY&#124;DUPLICATE&#124;DUPLICATED&#124;COLLISION&#124;COLLIDES&#124;CONFLICT&#124;CLASH&#124;OCCUPIED&#124;TAKEN&#124;IN_USE&#124;OVERLAP&#124;OVERLAPS&#124;REUSED)(_&#124;$)` | no | none: the target already exists or clashes; choose another target or pass the overwrite option |
| `(_&#124;^)(NOT_FOUND&#124;MISSING&#124;EMPTY&#124;ABSENT&#124;NONE&#124;NO&#124;NOTHING&#124;UNRESOLVED&#124;UNREADABLE&#124;NOT_READABLE&#124;UNMATCHED&#124;ORPHAN&#124;ORPHANED&#124;DANGLING&#124;DELETED&#124;REMOVED&#124;GONE&#124;LOST&#124;UNKNOWN_\w+&#124;FILE&#124;DOCUMENT&#124;PROJECT&#124;SHEET&#124;LIBRARY&#124;COMPONENT&#124;BOARD&#124;NET&#124;LAYER&#124;TEMPLATE&#124;BUNDLE&#124;ASSETS?&#124;SOURCE&#124;TARGET&#124;DESTINATION&#124;OUTPUT&#124;INPUT)(_&#124;$)` | no | none: the input names something that does not exist or cannot be used; correct the value |
| `(_&#124;^)(FAILED&#124;FAILURE&#124;FAIL&#124;FAULT&#124;ERROR&#124;ERRORS&#124;EXCEPTION&#124;REJECTED&#124;ABORTED&#124;INCOMPLETE&#124;PARTIAL&#124;UNVERIFIED&#124;VERIFY&#124;VERIFICATION&#124;VIOLATION&#124;VIOLATIONS&#124;CRASH&#124;LEAK&#124;LEAKED&#124;NOT_CLEAN&#124;DIRTY&#124;UNSAVED&#124;NOT_SAVED&#124;BACK&#124;ROLLED_BACK&#124;ROLLBACK&#124;RESTORE&#124;RESTORED&#124;DIVERGED&#124;DIVERGENT&#124;DIFFERS&#124;DIFFERENT&#124;UNEQUAL&#124;NOT_EQUAL&#124;LOSS&#124;LOSSY)(_&#124;$)` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `(_&#124;^)(OPEN&#124;CLOSED&#124;NOT_OPEN&#124;ACTIVE&#124;INACTIVE&#124;NOT_ACTIVE&#124;FOCUS&#124;STATE&#124;MODE&#124;DISABLED&#124;ENABLED&#124;NOT_ENABLED&#124;HIDDEN&#124;VISIBLE&#124;READ&#124;WRITE&#124;SAVE&#124;COMPILE&#124;COMPILED&#124;NOT_COMPILED&#124;ANNOTATED&#124;UNANNOTATED&#124;DIALOG&#124;MODAL&#124;UI&#124;WINDOW&#124;FOREGROUND&#124;SESSION&#124;INSTANCE&#124;HOST&#124;PLUGIN&#124;SERVER&#124;CLIENT&#124;BRIDGE&#124;OVERLAY&#124;RE&#124;NATIVE&#124;MANAGED&#124;WORKER&#124;CAPABILITY&#124;FEATURE&#124;NOT_IMPLEMENTED&#124;UNIMPLEMENTED&#124;DEPRECATED&#124;LEGACY&#124;NOT_SUPPORTED&#124;NOT_IN_DOMAIN(_\d+)?)(_&#124;$)` | no | none: the design is not in the state this call needs; read message/details |
| `(_&#124;^)(INTERNAL&#124;INTEGRITY&#124;CORRUPT&#124;CORRUPTED&#124;HASH&#124;CHECKSUM&#124;SHA256&#124;BINDING&#124;BINDINGS&#124;ASSERT&#124;ASSERTION&#124;BUG&#124;UNREACHABLE_CODE&#124;INVARIANT&#124;PANIC)(_&#124;$)` | no | none: an internal or integrity fault; report it with the job id |
| `(_&#124;^)(MUTATED&#124;MODIFIED&#124;REGRESSION&#124;DELTA&#124;REVERTED&#124;TRUNCATED&#124;UNCHANGED&#124;READBACK&#124;PRESENT&#124;UNPROVEN&#124;NONDETERMINISTIC&#124;IMPLAUSIBLE&#124;NULL&#124;VOID&#124;UNBOUNDED&#124;SUSPECT&#124;DIFF&#124;NOT_STABLE&#124;NOT_WRITTEN&#124;NOT_CREATED&#124;NOT_DURABLE&#124;NOT_OBSERVED&#124;NOT_REACHED&#124;NOT_ENUMERATED&#124;NOT_SUCCEEDED&#124;REPLAYED)(_&#124;$)` | no | none: the operation ran and failed; read message/details (and the job diagnostics) before changing anything |
| `(_&#124;^)(FULL&#124;STABILIZE&#124;STALLED&#124;OBSCURED&#124;EXHAUSTED)(_&#124;$)` | yes | `etch_wait_idle` / `etch host wait-idle` |
| `(_&#124;^)NOT_(FRESH&#124;CURRENT)(_&#124;$)` | no | `etch_exec name={plan}` / `etch call {plan}` |
| `(_&#124;^)(REQUIRES&#124;NEEDS&#124;NOT_A&#124;SAME&#124;IDENTICAL&#124;EQUAL&#124;NONFINITE&#124;NONPHYSICAL&#124;DEGENERATE&#124;ASYMMETRIC&#124;DISJOINT&#124;ROTATION&#124;FORM&#124;NOT_LOCAL&#124;BROAD&#124;NOT_RELATIVE&#124;NOT_IN&#124;EXCLUDED&#124;UNBOUND&#124;CYCLE&#124;RECURSION&#124;MIXED&#124;REPEATED&#124;NESTED&#124;UNSAFE&#124;OUTSIDE&#124;INSIDE&#124;NOT_REPRESENTABLE&#124;FIXED&#124;RENAMED&#124;NOT_STEP&#124;NOT_PRJPCB&#124;NOT_INSTALLER&#124;NOT_CUSTOM&#124;NOT_ONE_TO_ONE&#124;REDUNDANT&#124;NONCANONICAL&#124;EXTRA&#124;LINK&#124;LAST&#124;CHOICE&#124;DELEGATED&#124;UNACHIEVABLE&#124;PRIORITY&#124;INPUTS&#124;USE_EXPLICIT&#124;NOT_AFFINE&#124;NOT_ALLOWLISTED&#124;COVERED&#124;ROUTED&#124;REFERENCED&#124;INCOMPATIBLE&#124;UNPROMOTED&#124;MUTATING&#124;BOUND&#124;POINTS&#124;NOT_BREP&#124;DURABLE)(_&#124;$)` | no | `etch_describe name={name}` / `etch describe {name}` |
| `(_&#124;^)(NOT_[A-Z0-9_]+&#124;HAS_[A-Z0-9_]+&#124;DETACHED&#124;SHARED&#124;ISOLATED&#124;PRIVATE&#124;REPARSE_POINT&#124;ROOT)(_&#124;$&#124;[A-Z0-9_]*$)` | no | none: the design is not in the state this call needs; read message/details |

tests/test_error_registry.py fails when an emitted code matches neither table.

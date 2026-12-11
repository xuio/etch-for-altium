# Drawing profiles

Every drawing rule etch applies lives in one versioned JSON document, the **drawing profile**
(`schemas/drawing-profile.schema.json`). The symbol builder (`symbol_style`), the symbol lint (`symbol_lint`),
the sheet lint (`etch_sheet_lint`), the Symbol IR checks (`library_ir`) and the library and footprint checks
(`library_quality`, `footprint_quality`) read their numbers, colours and placement policies from the active
profile. The built-in profile is `etch-default`
(`src/etch_for_altium/profiles/etch-default.json`); `docs/SYMBOL-STYLE.md` explains its symbol rules in prose.

## Selecting a profile

1. `etch lint ... --drawing-profile NAME_OR_FILE` (a built-in name or a profile file).
2. Otherwise `.etch/profile.json` in the directory of the linted file or any parent directory.
3. Otherwise `etch-default`.

Library scripts that never select one get `ETCH_DRAWING_PROFILE` (name or file) when it is set.
In Python: `drawing_profile.activate("path/or/name")`, or pass `profile=` to `boxed`, `glyph`, `lint_bundle`,
`lint`, `validate` and friends. `--profile` stays the plugin-profiling flag (docs/PROFILING.md).

Lint reports carry `profile: {name, hash, source, extends}`; the hash is the sha256 of the resolved profile, so
a rule change shows up in review. The text output ends with `[drawing profile NAME HASH12]`.

## Format

```json
{"schema": "org.etch.drawing-profile", "version": "1.0.0", "name": "my-house",
 "extends": "etch-default",
 "symbol": {"font": {"large_device_size_pt": 11}},
 "part_data": {"U-EXAMPLE": {"unit_names": {"1": "POWER"}}},
 "exceptions": [{"target": "U-EXAMPLE:15", "rule": "symbol.body.minimum_width_mil", "value": 2600,
                 "reason": "opposing labels touched at 2200 mil in the native render"}]}
```

- Sections: `precedence`, `symbol`, `sheet`, `footprint`, `model3d`, `naming`, `clone_import`, `gates`, plus
  `part_data` for per-part input (unit splits, reviewed minimums, abbreviations: data, not style).
- `extends`: a built-in name or a path relative to the extending file. Objects merge key by key; any other
  value (lists included) replaces the inherited one. Chains are allowed (depth 8, no cycles).
- `exceptions`: `{target, rule, value, reason}`; all four are required, an exception without a reason is a
  load error (no silent exceptions). Exceptions accumulate along the chain. The builder and lint honour
  `symbol.body.minimum_width_mil` (reviewed minimum width of one `<symbol>:<unit>`; there is no global minimum
  width since 1.1.0) and
  `symbol.envelope.fit_height_target_mil` (named atomic-interface height exception of `<symbol>:<unit>`).

## Behaviour changes in etch-default 1.1.0

Compared with 1.0.0:

| rule | 1.0.0 | 1.1.0 |
|---|---|---|
| courtyard | 0.12 mm beyond lands and assembly | 0.25 mm (IPC nominal); courtyard lines 0.05 mm wide on the courtyard layer (`courtyard_line_width`, `courtyard_margin`) |
| symbol body width | at least 400 mil | follows from the pin names only; a reviewed per-unit minimum is still an exception |
| no-connect pins | not checked; unused pins drawn on the right | `NC` pins are Passive and visible (builder refuses another type, lint `L-NC`); no side rule: an unused group sits where its author declares, else left |
| exact library copies | the designator location was compared | an auto-positioned designator keeps that mode like its source; its location is derived and not compared |
| footprint `.Designator` string | exactly one, 40 mil, 6 mil stroke | none: the board places the component designator; a house profile may set `footprint.designator.count` (and optional `height_mil`, `stroke_mil`, `rotation_degrees`) |
| solder mask and paste | not checked | from the board rules; the only per-pad override is a paste reduction on an exposed pad (`per_pad_solder_mask`, `per_pad_paste`) |
| connector order classes | physical, functional | plus `opposite-edge` (class `opposite-edge-contacts`): switched-jack normal contacts, shell/mounting pins, the mirrored USB-C row, RJ45 pins 5-8 sit on the opposite edge; the lint accepts both edges when `symbol.connectors.part_overrides` names the class |
| pin-1 marker | not ruled | any mark (dot, chamfer, line, number); a house profile may require a filled top-overlay dot (`footprint.pin1_marker.filled_overlay_dot_required`) |
| `etch lint` on a PcbLib or PcbLib bundle | no footprint rules | the footprint rules above plus `no_simple_extruded_3d_bodies` |

## Behaviour changes in etch-default 1.4.0

Compared with 1.3.0:

| rule | 1.3.0 | 1.4.0 |
|---|---|---|
| pad shape by family (`footprint.pad_shape`, owner H196) | rounded on leaded SMD (SOT, SOD, DPAK included) | rounded lands ONLY on IC lead families: `rounded_name_prefixes` (SOIC, SOP, SSOP, TSSOP, HTSSOP, MSOP, VSSOP, QSOP, SOJ, QFP/LQFP/TQFP/BQFP/CQFP, PLCC, and the signal pins of QFN/VQFN/WQFN/UQFN/PQFN, DFN, SON/VSON/WSON/USON/PSON, LCC). Every other SMD package is rectangular: `rectangular_name_prefixes` (SOT incl. SOT-89/SOT-223, SC70/SC88/SC89, SOD incl. SOD-123, TO252/TO263, DPAK/D2PAK, SOTFL/SODFL, CFP, and the IPC chip and molded passive families RESC, CAPC, CAPCP, CAPCAE, INDC, DIOC, LEDC, FUSC, RESM, CAPM, CAPMP, INDM, DIOM, LEDM, RESMELF, DIOMELF); the longest prefix over both lists wins. A name that matches no list is decided by `aspect_ratio_fallback` (`min_length_to_width` 2.5, the median length / width of the SMD signal lands: >= 2.5 rounded, else rectangular; `enabled: false` leaves such footprints alone). BGAs and connectors (`ungoverned_name_prefixes`: BGA, USB, CONN, HDR, JST, DF40, TRS, so connector pads stay as the vendor or wizard made them and the aspect fallback never reaches them; or an unknown footprint whose lands are all round) and through-hole pads are not governed. `etch lint` (`pad_shape`) flags a land of the wrong shape both ways; `etch ipc --pad-shape profile` rewrites rounded -> rectangular and rectangular -> rounded. Replaces the H194 `rectangular_small` class and the `leaded_name_prefixes` / `no_lead_name_prefixes` keys; `exempt_footprints` still applies |

## Behaviour changes in etch-default 1.3.0

Compared with 1.2.0:

| rule | 1.2.0 | 1.3.0 |
|---|---|---|
| pad shape (`footprint.pad_shape`) | not ruled | rounded (full-radius, 100 % corner) lands on IC lead families and on the signal pins of no-lead packages, pin 1 included; the exposed / die-attach pad stays rectangular (the `footprint.mask_and_paste` exposed-pad test). 1.4.0 narrows the rounded families and makes every other SMD package rectangular (row above, owner H196). `exempt_footprints` lists exceptions, each with a reason. |
| `etch ipc` | the generator's lands | `--pad-shape profile` (default): Altium's batch generator has no pad-shape input, so etch pulls each generated library, rounds the governed pads and applies the library natively; `--pad-shape wizard` keeps the generator's lands |
| `etch lint` on a PcbLib or bundle | no pad-shape check | `pad_shape`: a land whose shape is not the one its family (or the aspect-ratio fallback) wants (rounded less than 100 % counts as rectangular), or a rounded exposed pad |
| 3D source priority (`model3d.source_priority`) | manufacturer STEP, IPC generator, multi-solid | IPC generator first (its footprint and its 3D model for every package the wizard supports), a manufacturer STEP (licence recorded) only where the wizard has no such package, a detailed multi-solid body only where neither exists, with a per-part reason |

## Behaviour changes in etch-default 1.2.0

Compared with 1.1.0, designator prefixes follow the part class (`symbol.designator_prefixes`):

| part class | 1.1.0 | 1.2.0 |
|---|---|---|
| connector | `J`, `P` or `CN` | `X` (`connector_prefixes`); `J`, `P`, `CN` are still recognized as connectors (`legacy_connector_prefixes`) so an existing library keeps its drawing rules |
| LED | `D` or `LED` | `LED` |
| crystal, oscillator | `Y` | `Y`, never `QZ` (or `X`, now the connector prefix) |
| mounting hole | not ruled | `BH` |
| transformer | `T` | `T` |
| single-pin test electrode | not ruled | `TE` |
| ferrite bead | `FB` | `FB` |

`by_class` holds the prefix per class and `legacy_by_class` the prefixes the lint recognizes as that class. The
symbol lint warns (`L-PREFIX`) when a part of a known class has another prefix; the class comes from the caller
(a resource or operation `class`), from a connector prefix or connector class override, or from a prefix that
names one class only (`QZ`; not `D`, which may be a diode). A component IR document warns (`designator-prefix`)
when its `category` names a class with another prefix. etch never renames an existing part: the warning names the
profile key, and a project profile may keep its own prefixes (for example `"connector_prefixes": ["J"]`).

A house that wants the filled pin-1 dot, for example, extends `etch-default`:

```json
{"schema": "org.etch.drawing-profile", "version": "1.1.0", "name": "my-house", "extends": "etch-default",
 "footprint": {"pin1_marker": {"filled_overlay_dot_required": true}},
 "symbol": {"connectors": {"part_overrides": {"J-AUDIO-JACK": "opposite-edge-contacts"}}}}
```

## Behaviour changes in etch-default 1.0.0

Compared with the constants etch used before:

| rule | before | now |
|---|---|---|
| 300 mil pins | at least 3 dense pins and at least 1/5 of all pins | any numeric pin above 199 or any ball designator (`^[A-Z]+[0-9]+$`) of 3+ characters, `U` parts only; terminal count is not the gate |
| gap between opposing pin names | 150 mil | 300 mil (boxed bodies with pins on both edges grow by up to 200 mil) |
| body height | refused above 5400 unless an atomic exception is named, no upper cap | 9500 mil A3 envelope is a hard cap; 5400 mil fit target still needs a named exception; terminals (body + both pins) capped at 14500 mil |
| large devices | always 10 pt | designator and comment at 12 pt on dense (300 mil) parts |
| single-rail power units | supplies left, grounds right | a supply-only or ground-only power unit spreads its rails over both edges (columns compacted independently) |
| NC / DNU / RFU / TEST | may share one unused group | each class is its own contiguous group; a mixed group is refused, adjacent rows of different classes are a lint error |
| Comment parameter | colour not checked | Comment colour checked against `symbol.colors.parameter` |
| designator and comment position | fixed anchor, never auto-positioned | auto-positioned (`symbol.designator.auto_position: true`); the anchor is only the initial position; lint flags a designator or comment that is not auto-positioned |
| connector pin order | always functional groups | by connector class (`symbol.connectors`): pins 1..n for headers, sockets, terminal blocks, wire-to-board and board-to-board; functional groups for USB, HDMI/DP, RJ45, card slots, audio jacks; unclassified connectors stay functional |
| exact library copies | drawing rules applied | only the clone check (unchanged from source, `L-CLONE`) |
| passive value text | free text | sheet lint checks visibility (R tolerance unless exactly 1 %, C voltage always, tolerance + dielectric for non-standard class) when the host reports placed parameters |
| footprint designator | not checked | exactly one `.Designator`, 40 mil high, 6 mil stroke, 0 degrees; no literal reference/value text |
| 3D bodies | simple extrusions counted only | a component body without an embedded model is a `no_simple_extruded_3d_bodies` finding |
| library checks | fixed folder layout, hard-coded per-part special cases | `gates.library_source_layout` names every registry file; per-part special cases come from an optional review-data file the layout names |
| library sheet fit | read from a fixed policy file | `sheet.page` + `symbol.body` + `symbol.envelope`, or `gates.library_source_layout.sheet_contract_file` |

## Coverage

Every rule of the reference rule set has a home in `etch-default`. "enforced by" names the code that applies
it: **builder** (`symbol_style`, by construction), **symbol lint** (`etch lint` on a SchLib or bundle),
**IR check** (`library_ir` Symbol IR validation), **sheet lint** (`etch lint` on a SchDoc), **footprint check**
(`footprint_quality.validate`), **library check** (`library_quality.validate`), or *not yet enforced* with a
finding below. A key covers all keys below it.

### Authority

| rule | profile key | enforced by |
|---|---|---|
| datasheet pin maps and vendor lands first, then explicit owner layout rules, then observed reference style, then documented readability exceptions | `precedence` | documentation (F1) |
| observed / owner / house rule classes | `rule_classes` | documentation |
| every exception names target, rule and reason | `exceptions` | profile loader |

### Symbols: geometry and appearance

| rule | profile key | enforced by |
|---|---|---|
| every pin hot spot on the 100 mil grid | `symbol.grid_mil` | builder, symbol lint (L-GRID) |
| 200 mil pins for boxed symbols, including connectors and multi-terminal passives | `symbol.pin_length_mil.default`, `symbol.pin_length_mil.boxed_symbol`, `symbol.pin_length_mil.boxed_multi_terminal_passive`, `symbol.boxed_passives` | builder, symbol lint (L-LENGTH, L-TEXT) |
| 100 mil pins only for allowlisted, unboxed glyphs drawn directly in blue; electrical type Passive alone never qualifies; the resistor rectangle is not a body box | `symbol.pin_length_mil.direct_glyph`, `symbol.direct_glyph.exception_requires`, `symbol.direct_glyph.allowlist`, `symbol.direct_glyph.passive_electrical_type_alone_never_qualifies`, `symbol.direct_glyph.resistor_glyph_rectangle_is_not_a_component_body_box` | builder (refuses a glyph not on the allowlist), symbol lint (L-LENGTH); allowlist membership on read-back: F2 |
| 300 mil pins only for dense `U` parts (numeric pin above 199 or 3+ character ball) | `symbol.pin_length_mil.dense_ic`, `symbol.dense_ic` | builder, symbol lint (L-LENGTH) |
| only 100, 200 and 300 mil; no further exceptions | `symbol.pin_length_mil.allowed`, `symbol.pin_length_mil.additional_exceptions_allowed` | builder, symbol lint |
| pins black | `symbol.colors.pin` | builder, symbol lint (L-COLOUR) |
| graphics standard blue; near-blue source colours normalized in new symbols | `symbol.colors.graphic`, `symbol.colors.normalize_graphic_colors` | builder, symbol lint (any other stroke colour is L-COLOUR), IR check |
| boxed body: solid pale yellow, maroon Smallest outline, validated after read-back | `symbol.colors.body_area`, `symbol.colors.boxed_body_border`, `symbol.colors.boxed_body_line_width`, `symbol.colors.boxed_body_solid`, `symbol.colors.boxed_body_line_width_validated_after_readback` | builder, symbol lint (L-COLOUR on read-back), IR check |
| component line-colour field maroon | `symbol.colors.component_line_field` | not yet enforced (F3) |
| audio-jack bodies carry a small blue contact/switch illustration | `symbol.illustrations.audio_jack` | not yet enforced (F4) |
| pin names uppercase; datasheet spelling kept in a hidden per-pin parameter | `symbol.pin_names.display_case`, `symbol.pin_names.original_name_parameter` | builder, symbol lint (L-NAME); hidden parameter: Symbol IR `original_name` only (F5) |
| designator (and comment) visible, horizontal, auto-positioned, navy (the anchor is an initial position) | `symbol.designator`, `symbol.colors.designator` | builder, symbol lint (L-DESIGNATOR, L-PARAMETER) |
| pin numbers on a side with an I/O pin sit 130 mil from the body (clear of Altium's I/O direction marker); the whole side moves as one column | `symbol.pin_numbers.io_side_margin_mil` | builder |
| parameter text navy | `symbol.colors.parameter` | builder, symbol lint (L-PARAMETER) |
| Times New Roman 10 pt; 12 pt on large devices; not bold, not italic | `symbol.font` | builder, symbol lint (family and size when read back; bold/italic: F6) |
| manufacturing/database metadata hidden; designator and comment visible (plus the passive value text below on R and C symbols) | `symbol.parameters` | symbol lint (L-PARAMETER) |
| active-low by overbar, not a `_N`/`#` suffix | `symbol.pin_names.active_low`, `symbol.pin_names.active_low_suffixes_forbidden` | builder, symbol lint (L-NAME) |
| smallest grid rectangle that fits the pin names | `symbol.body.smallest_grid_rectangle`, `symbol.body.empty_row_above_first_and_below_last_pin`, `symbol.body.fit_pin_text_extents`, `symbol.body.char_width_mil`, `symbol.body.name_margin_mil`, `symbol.body.one_edge_label_gap_mil` (no global minimum width) | builder, symbol lint (L-BODY), IR check |
| 300 mil between opposing pin names | `symbol.body.opposing_label_gap_mil` | builder, symbol lint (L-BODY), IR check |
| body width cap 3000 mil; wider fails until a reviewed display alias exists | `symbol.body.maximum_width_mil`, `symbol.body.overflow_policy` | builder, symbol lint, library check |
| reviewed minimum widths per unit | `symbol.body.reviewed_unit_minimums_mil` (+ exceptions) | builder, symbol lint |
| A3 landscape envelope 14500 x 9500 mil, about 1000 mil margin, for every reference and generated unit; split oversize parts by interface, I/O bank or power domain; no text shrinking, empty height or truncated metadata | `symbol.envelope.sheet`, `symbol.envelope.sheet_orientation`, `symbol.envelope.maximum_terminal_width_mil`, `symbol.envelope.maximum_body_height_mil`, `symbol.envelope.approximate_edge_margin_mil`, `symbol.envelope.applies_to`, `symbol.envelope.oversize_policy`, `symbol.envelope.forbidden_workarounds` | builder (refuses, never auto-splits), symbol lint (L-BODY), IR check, library check |
| 5400 mil native-Fit target; only a named atomic-interface exception may exceed it | `symbol.envelope.fit_height_target_mil`, `symbol.envelope.fit_height_exception`, `symbol.envelope.interface_atomic_height_exceptions` | builder, IR check, symbol lint (warning) |
| native Fit capture: 20 px margin triggers one page-down zoom-out, never zoom in after Fit | `symbol.envelope.native_fit_capture` | not yet enforced (F7) |
| dense mux pins show the vendor primary function plus generic GPIO; high-speed aliases show the primary function; complete names stay in metadata | `symbol.pin_names.dense_mux_display`, `symbol.pin_names.high_speed_mux_display`, `symbol.pin_names.complete_aliases_must_remain_in_pin_metadata` | not yet enforced (F8) |
| unambiguous display-only interface abbreviations (data) | `symbol.pin_names.standard_interface_abbreviations` | not yet enforced (F8) |

### Symbols: pin placement and grouping

| rule | profile key | enforced by |
|---|---|---|
| boxed chips and connectors use the left and right edges only | `symbol.pin_placement.boxed_chip_allowed_sides`, `symbol.pin_placement.top_and_bottom_chip_pins_forbidden` | builder, symbol lint (L-SIDE) |
| connector pins on the one edge facing the circuit | `symbol.pin_placement.connector_pins`, `symbol.designator_prefixes.connector_prefixes` | builder, symbol lint (L-PLACE) |
| connector pin order by class: physical (1..n) for generic headers, sockets, terminal blocks, wire-to-board, board-to-board/mezzanine; functional for standard interface connectors; opposite-edge contacts (switched jacks, shell/mounting pins, USB-C A/B rows, RJ45 1-4/5-8) for parts whose second contact set faces away; per-part override | `symbol.connectors` | builder (class from the spec's `connector_class`, else `part_overrides`, else `unclassified_order`; an opposite-edge connector may declare a group on the other edge); symbol lint (physical order recognized from the override or when pins run 1..n contiguously; both edges accepted when the override names the opposite-edge class) |
| supplies upper left, coherent by domain or voltage | `symbol.pin_placement.positive_supplies`, `symbol.pin_placement.supply_order` | builder, symbol lint (L-PLACE); order within the block: F9 |
| grounds and returns lower left, matching grounds adjacent | `symbol.pin_placement.grounds_and_returns`, `symbol.pin_placement.matching_grounds_adjacent` | builder, symbol lint (L-PLACE) |
| an attached thermal pad is `DAP`, last on the left below all grounds; vendor names stay in metadata | `symbol.pin_placement.attached_ground_pad_name`, `symbol.pin_placement.attached_ground_pad_position`, `symbol.pin_placement.attached_ground_pad_vendor_names_kept_in_metadata`, `symbol.pin_placement.last_ground_names` | builder, symbol lint (L-PLACE) |
| parallel terminals of one rail share one name and are contiguous; suffixes dropped only for the same net | `symbol.grouping.parallel_rail_terminals_share_name`, `symbol.grouping.parallel_rail_terminals_are_contiguous`, `symbol.grouping.parallel_suffix_removal_only_for_same_net` | builder keeps a group contiguous; naming: F10 |
| one blank row between distinct rails and between unrelated groups | `symbol.grouping.blank_rows_between_unrelated_groups`, `symbol.grouping.blank_rows_between_distinct_power_rails`, `symbol.grouping.blank_rows_between_distinct_ground_rails` | builder, symbol lint (L-GROUP) |
| inputs left, outputs right, bidirectional pins follow their block; unused pins have no side rule (the author declares it, else left) | `symbol.pin_placement.logical_inputs`, `symbol.pin_placement.logical_outputs`, `symbol.pin_placement.bidirectional` | builder |
| no-connect pins (`NC`, `NC1`, `NC_2`; not `NC_A` relay contacts) are Passive and visible | `symbol.pin_semantics.nc_pins` | builder (refuses another type), symbol lint (L-NC) |
| bootstrap pins are supplies on the left edge: `BST`/`BTST` of any type, `BOOT` when Power or Passive (an MCU `BOOT0` strap input stays a signal) | `symbol.pin_semantics.bootstrap_pins` (`role`, `name_regex`, `power_or_passive_name_regex`) | symbol lint (L-PLACE) |
| a regulator named in `part_data.regulator_channel_groups` keeps its source channel groups: a channel input next to its output, or channels of one family, need no empty row | `part_data.regulator_channel_groups` (`{"RK806": "preserve source BUCK/PLDO/NLDO groups"}`; key = symbol name or one of its `-`/`_` tokens; value = text whose upper-case words are the channel families, a list, or `{"channels": [...]}`) | symbol lint (L-GROUP) |
| interfaces are atomic and stay in one unit; vendor sub-interfaces may be atomic units; atomicity beats the height target | `symbol.pin_placement.interfaces_are_atomic`, `symbol.grouping.keep_interface_in_one_unit`, `symbol.grouping.vendor_subinterfaces_may_be_atomic_units`, `symbol.grouping.interface_atomicity_precedes_height_target` | builder (a group is never split; the height exception exists for this); cross-unit check: F11 |
| macro function beats pin direction: converter host interface left, analog channels right | `symbol.pin_placement.macro_function_overrides_individual_pin_side`, `symbol.pin_placement.adc_dac_host_digital_interface`, `symbol.pin_placement.adc_dac_analog_channels` | builder via declared group side; not checked: F12 |
| clocks, resets, enables, interrupts, straps and references grouped near their block | `symbol.pin_placement.control_pins_grouped_near_their_block` | not yet enforced (F12) |
| reading order per side: supplies, reference/clock/control, interfaces, grounds; departures need a note | `symbol.pin_placement.reading_order_per_side`, `symbol.pin_placement.reading_order_departure_requires` | builder, symbol lint (supplies top, grounds bottom) |
| per-edge hierarchy; left and right columns compacted independently | `symbol.pin_placement.vertical_hierarchy_is_per_edge`, `symbol.grouping.left_and_right_group_columns_are_compacted_independently` | builder, symbol lint |
| regulator channels keep their source grouping across both edges; repeated channels share geometry | `symbol.pin_placement.regulator_channels`, `symbol.grouping.repeat_channel_geometry` | not yet enforced (F12) |
| power-only units: mixed units supplies left, grounds right; single-rail units balance their rails across both edges; other rails either edge as complete groups | `symbol.pin_placement.power_only_unit` | builder, symbol lint (L-PLACE; a pin's role comes from its electrical type: a Power pin is a ground when `GND`/`VSS`/`GROUND`/`0V`/`RTN` appears anywhere in its name or it is a pad/shield/chassis return, a signal when it is an output rail `VOUT`/`OUT`/`LX`/`SW`, else a supply; other types: a ground by name prefix, never a supply) |
| domain-coherent power units: supplies left, returns right; shared returns without a vendor map are distributed and the limitation recorded | `symbol.grouping.power_domain_units` | builder (edges); recording the limitation: F13 |
| multipart split by function, interface, I/O bank or power domain, never by pin count | `symbol.grouping.multipart_split`, `symbol.grouping.multipart_split_by_pin_count_forbidden` | not yet enforced (F12) |
| large devices get dedicated power units; supplies never return to signal units | `symbol.grouping.large_devices_have_dedicated_power_units`, `symbol.grouping.supply_pins_never_return_to_signal_units` | builder refuses signals in a power unit; the converse: F12 |
| NC, DNU, RFU and TEST each a separate contiguous group | `symbol.grouping.unused_pin_classes`, `symbol.grouping.unused_pin_classes_have_separate_contiguous_groups` | builder, symbol lint (L-GROUP) |
| differential pairs on adjacent rows with one blank row around them | `symbol.grouping.differential_pair_members_are_adjacent`, `symbol.grouping.blank_rows_between_differential_pairs_and_other_pins` | builder, symbol lint (L-GROUP) |
| memory interfaces: clock, special/control, address, data from the top with one row between blocks; numeric bus order; CK/CKB, WCK and DQS pairs as sub-groups; sub-channel on the memory-facing edge with ZQ left, aligned with the control block | `symbol.grouping.memory_interface` | builder (sequential parts keep the declared block order); not checked: F14 |
| electrical types stay semantic | `symbol.pin_semantics.electrical_type_stays_semantic` | builder (role to type map, explicit override) |
| every released pin carries hidden metadata: original name, interface, signal role, power domain, pair, polarity, required connection, NC policy, semantic source; derived from the pin table, explicit overrides only; mandatory networks stated as requirements; NC must not connect, DNU/RFU/TEST follow the datasheet; orphan or duplicate override is a release error | `symbol.pin_semantics` | Symbol IR carries original name, interface, signal role, power domain, pair and polarity; the rest: F5 |
| designator prefixes from the part class (connector `X`, LED `LED`, crystal and oscillator `Y`, mounting hole `BH`, transformer `T`, test electrode `TE`, ferrite bead `FB`), uppercase, approved list | `symbol.designator_prefixes` | symbol lint (L-PREFIX warning), component IR (`designator-prefix` warning); uppercase and the approved list: not yet enforced (F15) |

### Direct-glyph passives

| rule | profile key | enforced by |
|---|---|---|
| horizontal, centred, pin 1 left and pin 2 right (A/K or +/- when polarized) | `symbol.direct_glyph.orientation`, `symbol.direct_glyph.centered_on_origin`, `symbol.direct_glyph.pin_1`, `symbol.direct_glyph.pin_2`, `symbol.direct_glyph.polarized_pins` | builder, symbol lint (L-SIDE) |
| pin names and numbers hidden (numbers may show on protection diodes to disambiguate) | `symbol.direct_glyph.pin_name_visible`, `symbol.direct_glyph.pin_number_visible`, `symbol.direct_glyph.pin_number_visible_when_needed_to_disambiguate` | builder, symbol lint (L-TEXT; the protection-diode allowance: F16) |
| Small stroke | `symbol.direct_glyph.stroke` | builder, symbol lint (L-STROKE) |
| class templates (resistor, capacitor, inductor, ferrite bead, diode, protection diode ...) | `symbol.direct_glyph.classes` | builder templates; inductor, ferrite bead and protection diode templates: F16 |
| boxed passives: 200 mil, names and numbers shown, functional grouping; a two-terminal part drawn as a box is boxed | `symbol.boxed_passives` | builder, symbol lint |

### Sheets

| rule | profile key | enforced by |
|---|---|---|
| grid, wire width, horizontal net labels on wires, power ports up / grounds down, text overlap margins, title block | `sheet.grid_mil`, `sheet.wire_minimum_line_width`, `sheet.net_label_orientation`, `sheet.net_labels_on_wire`, `sheet.net_labels_at_wire_end`, `sheet.power_port_direction`, `sheet.power_port_at_wire_end`, `sheet.text_overlap_margin_mil`, `sheet.text_wire_margin_mil`, `sheet.text_in_body_margin_mil`, `sheet.title_block_fields` | sheet lint |
| A3 landscape page 16500 x 11700 mil, 500 mil margin | `sheet.page` | library check (sheet fit) |
| one visible value line (`Comment`); resistor tolerance unless exactly 1 %; capacitor voltage always; tolerance and dielectric for a non-standard capacitor class; manufacturing, supplier, status, provenance and BOM fields hidden | `sheet.passive_value_text` | sheet lint `value-text` when the host reports placed parameters (`passive_visible_parameters`); F17 |

### Footprints and 3D models

| rule | profile key | enforced by |
|---|---|---|
| two-terminal passives centred, pad 1 left, pad 2 right, rectangular top SMD lands with the mask from the board rules; square-corner 0201 to 1206 lands | `footprint.passive_pad_1`, `footprint.passive_pad_2`, `footprint.passive_centered`, `footprint.passive_lands`, `footprint.square_corner_chip_sizes` | not yet enforced (F18) |
| imported footprints keep mask settings, mechanical geometry, embedded model and transform | `footprint.preserve_mask_settings`, `footprint.preserve_mechanical_geometry`, `footprint.preserve_embedded_model_and_transform` | not yet enforced (F19, see clone import) |
| courtyard and assembly layers; unassigned layer kinds preserved | `footprint.layers` | footprint check (via the library layer profile; F20) |
| courtyard encloses lands and assembly by 0.25 mm; courtyard lines 0.05 mm; origin inside the courtyard | `footprint.courtyard_margin_mm`, `footprint.courtyard_line_width_mm`, `footprint.origin_inside_courtyard` | footprint check and `etch lint` (`courtyard_margin`, `courtyard_line_width`); origin: F18 |
| solder mask and paste from the board rules; only an exposed pad (named `EP`/`DAP`/`PAD`/`TAB`/`THERMAL`/`0`, or 4x the median land) takes a paste reduction | `footprint.mask_and_paste` | footprint check and `etch lint` (`per_pad_solder_mask`, `per_pad_paste`; a mask override a library policy declares is exempt) |
| any pin-1 mark; a house profile may require a filled top-overlay dot above two pads | `footprint.pin1_marker` | footprint check and `etch lint` (`pin1_marker`, only when required) |
| no `.Designator` string (the board places the component designator); no literal reference or value text; polarity marks are literal graphics | `footprint.designator`, `footprint.literal_reference_or_value_text_forbidden`, `footprint.polarity_marks_are_literal_graphics` | footprint check and `etch lint` (`footprint_designator`, `footprint_literal_text`; `polarity_orientation_mark` in the footprint check) |
| silkscreen never on lands; clearance; approved no-silk conventions; restrained overlay on small chips; others need body/orientation silk; a missing outline is reported as source debt; no silk between lands for uniformity | `footprint.silkscreen` | footprint check (`silk_off_copper`, `silk_clearance`; the profile clearance applies when the library policy names none); conventions: F18 |
| radial electrolytics circular; a square body is a defect | `footprint.radial_electrolytic` | not yet enforced (F18) |
| geometry follows the actual package; never scale a similar footprint | `footprint.geometry_follows_actual_package`, `footprint.scaling_a_similar_footprint_forbidden` | review rule (F18) |
| model source priority (1.3.0): IPC generator footprint and model, then an exact manufacturer STEP, then a detailed coloured multi-solid fallback; no third-party ECAD library models | `model3d.source_priority`, `model3d.forbidden_sources` | not yet enforced (F21) |
| pad shape (1.3.0, 1.4.0): rounded lands only on IC lead families and QFN/DFN/SON signal pins; every other SMD package rectangular; unknown names by land aspect ratio; exposed pad rectangular (owner H196) | `footprint.pad_shape` | `etch lint` (`pad_shape`) and `etch ipc` (`--pad-shape profile`) |
| simple extrusions are not releasable | `model3d.simple_extrusion_policy` | footprint check (`no_simple_extruded_3d_bodies`) |
| fallback models: only without a better source, detailed coloured multi-solid STEP with provenance and manifest, rebuilt from the pre-replacement staging library; the release builder refuses missing or changed payloads | `model3d.fallback` | not yet enforced (F21) |
| payload, colour, transform and checksum survive import and read/save | `model3d.roundtrip_must_survive` | not yet enforced (F19) |

### Board

| rule | profile key | enforced by |
|---|---|---|
| designators on the overlay of the component's side, 1.0 mm text with a 0.15 mm stroke, readable from the bottom or the right edge (0 then 90 degrees), outside the courtyard on a fixed position order, inside the body only for dense parts; silk-to-silk 0.15 mm, silk-to-mask 0.1 mm (raised to the board's enabled silk rules), 0.2 mm from the board edge; a part without a clear place is reported, never overlapped | `board.designator` | `pcb.silkscreen.plan/apply` `auto` (`drawing_profile.designator_auto()`), lint rows `auto.check_current` / `auto.check_planned` |
| designators of PCB components etch creates or places are hidden (H187/H188): `pcb.eco_from_schematic`, `design.snippet.place.apply` and the `pcb.room.apply`/`pcb.room.verify` component overlay without `visible`; a per-call `show_designators` (overlay: `visible`) beats the profile; `pcb.silkscreen.apply` without `designator_visibility` changes nothing; the reply echoes `designator_profile: {name, hash}` | `board.designator.visible` | the bridge fills `show_designators` (drawing_profile.designator_defaults) |

### Placement

Thresholds for the advisory `etch pcb place-audit SOURCE` (PLACE-AUDIT1A, owner H195). Lengths carry a unit (H169).

| Key | Default | Meaning |
| --- | --- | --- |
| `placement.decoupling.max_pin_distance` | `"1.0mm"` | cap power pad to the IC pin it serves, edge to edge |
| `placement.decoupling.same_side` | `true` | cap on the same board side as its IC |
| `placement.decoupling.max_gnd_via_distance` | `"0.5mm"` | cap ground pad to the nearest ground via, edge to edge |
| `placement.passive_size.default` | `"0402"` | largest R/C/L imperial size without a `size_reason` |
| `placement.channels.track_width` | `"0.2mm"` | assumed track width for channel capacity |
| `placement.channels.clearance` | `"0.2mm"` | assumed clearance for channel capacity and escape corridors |
| `placement.channels.max_width` | `"2.0mm"` | widest free gap between two facing obstacles that counts as a channel |
| `placement.escape.via_diameter` | `"0.6mm"` | via a via escape must fit, plus two clearances |
| `placement.escape.length` | `"1.5mm"` | free straight-out length a top-layer escape needs |
| `placement.escape.fine_pitch_max` | `"0.8mm"` | largest IC pad pitch checked for escape |

A decoupling cap is a two-pad C part with one pad on a ground net and the other on a net an IC (U) pin uses; the
served pin is the nearest such IC pad. Per served pin, the smallest known value should sit nearest. Sizes come from
IPC names (RESC/CAPC/INDC + metric code: CAPC1005 = 0402) or a plain imperial code in the footprint name. A larger
part is not a finding when it carries `size_reason` (component field or parameter, or `--annotations` JSON
`{"parts": {"C5": {"value": "10uF", "size_reason": "bulk 10uF/10V"}}}`). Findings: `DECOUPLING_PIN_DISTANCE`,
`DECOUPLING_SIDE`, `DECOUPLING_GND_VIA`, `DECOUPLING_VALUE_ORDER`, `PASSIVE_SIZE`; exit 0 with findings. A cap counts as decoupling only when its non-GND net is a supply: an IC pin
of electrical type power when the pads carry `electrical_type`, else a name hit in
`placement.decoupling.supply_net_patterns` (case-insensitive globs: VCC*, VDD*, +*V*, *3V3*, ...).

Channels and escape (PLACE-AUDIT1B): per signal layer the obstacles are component pad envelopes, keepouts and the
board outline. Two obstacles facing each other with a free gap of at most `placement.channels.max_width` and no third
obstacle inside form a channel; capacity = floor((gap - clearance) / (track_width + clearance)), demand = non-ground
nets whose pad spanning tree crosses the gap. Demand above capacity is `PLACE_CHANNEL_CONGESTION`. Each pin of an IC
(U*) with pad pitch at most `placement.escape.fine_pitch_max` leaves straight out of its envelope side: a top escape
when the corridor is free for `placement.escape.length`, else a via escape when a via fits (`PLACE_ESCAPE_VIA`, one
per IC), else `PLACE_ESCAPE_BLOCKED` naming the blocking pads. The rules are assumptions from the profile, not the
board's design rules. `--plan-out PATH` writes the channels and escapes as `org.etch.placement-plan`
(`schemas/placement-plan.schema.json`).

### Names

| rule | profile key | enforced by |
|---|---|---|
| symbol names: LibReference is the real name, internal IDs are not names, `<ROLE>-<MPN_OR_FUNCTION>` grammar, shared functional names, forbidden prefixes and suffixes, no opaque hex or `*-Symbol-1` names, legacy references resolved from Comment / Designator / MPN and kept in the manifest | `naming.symbol` | not yet enforced (F22) |
| footprint names: house chip-passive grammar, vendor/descriptive template, no `Copy of`, no spaces | `naming.footprint` | not yet enforced (F22) |
| pin and pad designators and names: numeric or BGA forms, datasheet spelling, no spaces, consistent interface roots and one polarity convention, never fabricate shared terminal numbers, designators round-trip unchanged | `naming.terminal` | not yet enforced (F22); uppercase and active-low via symbol lint |
| multipart units A, B, C | `naming.multipart_unit_suffix` | Altium native |
| embedded model filenames unchanged; never rename a STEP to match an alias | `naming.models` | not yet enforced (F19) |
| generated audit files in lowercase kebab case | `naming.generated_audit_file_case` | convention |

### Exact clone import

| rule | profile key | enforced by |
|---|---|---|
| only `apply` rows clone; review / style-only / not-applicable rows are blocked; exact atomic clone; symbol and footprint paired when both apply; package, numbering/polarity and BOM role must match | `clone_import.applicability_policy`, `clone_import.blocked_row_states`, `clone_import.transfer_mode`, `clone_import.pair_symbol_and_footprint_when_both_are_applicable`, `clone_import.exact_reuse_requires_matching` | not yet enforced (F19) |
| permitted mutations only; preserve everything else exactly; released names normalized with source names kept as provenance; the applicability target name is only an alias; BOM values never alter the graphic; no redraw | `clone_import.permitted_mutations`, `clone_import.preserve_exactly`, `clone_import.normalize_released_symbol_name`, `clone_import.normalize_released_footprint_name`, `clone_import.applicability_target_name_is_logical_alias`, `clone_import.bom_value_does_not_alter_cloned_graphic`, `clone_import.redraw_or_regeneration_allowed` | not yet enforced (F19) |
| verification: primitive diffs, model hash and transform diff, read/save survival | `clone_import.verification` | symbol lint `L-CLONE` (symbol primitives vs a supplied source); the rest: F19 |
| exact library copies are linted only for unchanged-from-source, never against the drawing rules; an auto-positioned designator stays auto-positioned like its source and its derived location is not compared | `clone_import.lint_scope`, `clone_import.exact_clone_symbols`, `clone_import.autopositioned_text_location_is_derived`, `gates.library_source_layout.exact_clone_marker_column` | symbol lint (`lint_bundle(exact_clones=, clone_sources=)`; without a source: `L-CLONE` warning) |

### Gates

| rule | profile key | enforced by |
|---|---|---|
| release gate list (pin map first, style checks, pair check, unit review, label extents, clone diffs, model hashes, renders, perceptual baselines, synthetic project, integrated-library compile, no silent exceptions) | `gates.required` | the checks named above; renders, baselines, synthetic project and compile are etch actions run by the release flow (F23) |
| manufacturing audit hard gates and review warnings | `gates.manufacturing_audit` | footprint check (courtyard and its line width, silk, overlap, designator string, mask and paste, extrusion, model height); the rest: F18 |
| native render views, axis-aligned 2D camera, side views prove placement, perceptual baseline, baseline replacement is a review action | `gates.native_render` | not yet enforced as a gate (F23) |
| where a library keeps its registries and policy files | `gates.library_source_layout` | library check, footprint check |

## Findings (not yet enforced)

- **F1** Precedence is documentation; no engine arbitrates between rule sources.
- **F2** The symbol lint infers a glyph from the absence of a body box; it does not check allowlist membership on read-back.
- **F3** The builder does not set the component record's line-colour field; the read-back lint does not see it.
- **F4** No audio-jack illustration template.
- **F5** Hidden per-pin parameters: the library bundle writer has no per-pin parameter form yet; Symbol IR carries six of the nine fields. Required connection, NC policy and semantic source need a pin-table input.
- **F6** Font bold/italic are not compared on read-back.
- **F7** The native Fit capture rule belongs to the render path, not yet a profile-driven check.
- **F8** Display aliases (mux names, abbreviations) are the spec author's input; no check that the full name is kept.
- **F9** Supply order within the block (domain or voltage) is the spec author's order.
- **F10** Parallel-terminal naming is not checked.
- **F11** No check that an interface does not cross a unit boundary (needs interface metadata on read-back).
- **F12** Functional split, control-pin placement, converter macro sides, channel repetition and power-unit dedication are the spec author's choices; no check.
- **F13** Shared-return distribution is not recorded automatically.
- **F14** Memory-interface block order is not checked.
- **F15** Designator prefixes are not checked against the BOM role.
- **F16** Inductor, ferrite-bead and protection-diode glyph templates are not drawn yet; the lint does not allow shown pin numbers on protection diodes.
- **F17** `schematic.inspect` does not report placed parameter visibility yet; the sheet lint checks it only when present.
- **F18** Passive land shape, origin, silk conventions, radial electrolytic geometry and package fidelity are not checked by etch code.
- **F19** Exact clone import, model payload and transform round-trip checks are not etch checks yet.
- **F20** Courtyard and assembly layers come from the library layer profile; `footprint.layers` documents the default mapping.
- **F21** Model source priority and fallback model rules are not checked.
- **F22** No naming lint yet.
- **F23** Render views and perceptual baselines run as etch actions; no profile-driven release gate combines them yet.

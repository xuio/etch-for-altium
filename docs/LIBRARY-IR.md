# Library IR reference (`org.etch.library-bundle` 1.0.0)

A library bundle is the desired or observed state of a whole SchLib or PcbLib as JSON: one resource per
footprint or symbol, each with its primitives. You get one with `etch pull`, edit it, and hand it to
`etch apply`. Schema: `schemas/library-bundle.schema.json`.

## Short form and full form

`etch pull` writes the **short form**:

- values equal to Altium's default are left out (they read back as the default);
- a pad whose layers are all the same carries one `shape`, `x_size` and `y_size`;
- lengths carry a unit and drop the `_internal` suffix: mm in footprints (`"x_size": "0.8mm"`), mil in
  symbols (`"length": "200mil"`), as Altium uses them; a bare number (`0.8`, `"0.8"`) is refused with
  `BARE_LENGTH` on footprints and symbols alike (H170: no implied unit);
- layers use the names Altium's UI shows: `"Top Layer"`, `"Top Overlay"`, `"Multi-Layer"`, `"Mechanical 15"`;
- enums use the names Altium's UI shows (`"orientation": "180 Degrees"`, `"electrical": "Passive"`),
  colours are `#RRGGBB`;
- host-local hints (`model_path`, `native_path`, raw model hashes) are left out; `etch apply` rebuilds
  them for the models it uploads.

The host plans with the **full form**: every field, lengths as integers in Altium's internal unit
(`*_internal`, 1 mil = 10000, 1 mm = 393700.787...), enums and colours as Altium integers, and three
per-layer copies of each pad's shape and size. etch 1.8.0 wrote this form; it stays valid input.

`etch apply` (and every etch command that reads a bundle) accepts either form and any mix: `*_internal`
(or `*_coord`) integers in Altium coordinates next to unit lengths, numbers or names for enums, Altium colour integers or `#RRGGBB`. Before
anything goes to the host, etch expands the file to the full form. The `content_hash` is always the hash of
the full form, so a pulled short file, the full file the host wrote, and any other spelling of the same
library carry the same hash and give the same plan. Reading a pulled file back and writing it again gives
the same bytes: every length is written as the shortest decimal that converts back to the exact internal
integer.

The file is written with sorted keys, two-space indent and LF line endings, so one change is one line of the
diff. For example, pad 1 of a footprint from rectangular to rounded:

```diff
         "designator": "1",
         "kind": "pad",
         "layer": "Top Layer",
-        "shape": "rectangular",
+        "shape": "rounded",
         "x": "-3.8mm",
```

A whole pad in the short form:

```json
{ "kind": "pad", "designator": "1", "layer": "Top Layer", "plated": false, "shape": "rectangular",
  "x": "-3.8mm", "y": "3.175mm", "x_size": "0.8mm", "y_size": "2.15mm", "unique_id": "pcb-31734e45ba7ce035-000" }
```

## Values

| Kind | Written | Accepted on input |
|---|---|---|
| Length | footprints: `"0.8mm"`, the shortest mm decimal that is exact; symbols: `"200mil"` (exact) | `"0.8mm"`, `"31.5mil"`, `"0.1in"` (also `nm`, `um`; case and spaces around the unit are ignored); whole nm or refused (`QUANTITY_PRECISION`); a bare number is refused (`BARE_LENGTH`, the message names the field path); under `*_internal` or `*_coord` an integer in Altium coordinates (1 mil = 10000), nothing else |
| Point | `["1.27mm", "-2.54mm"]` (footprint), `["0mil", "-100mil"]` (symbol) | lists of lengths; `at`, `corner`, `model_origin`; `vertices` and `main_contour` are lists of points, `holes` a list of those |
| Angle (`rotation_deg`, `hole_rotation_deg`, `start_deg`, `end_deg`, `start_angle_deg`, `end_angle_deg`, `model_planar_rotation`, `model_rotation`) | decimal string, `"90"` | a number, `90` |
| Colour (`color`, `area_color`, `color_3d`) | `"#800000"` | `#RRGGBB` (any case) or Altium's colour integer (blue × 65536 + green × 256 + red) |
| Pad shape (`shape`, `top_shape`, `mid_shape`, `bottom_shape`) | `rectangular`, `rounded`, `roundedrectangular`, `octagonal` | also `rect`, `round`, `roundrect`, `octagon`, Altium's `e…` names, any case, `_` or `-` |
| Mask mode (`paste_mask_expansion_mode`, `solder_mask_expansion_mode`) | `rule`, `manual`, `none` | also `no-mask` |

Enums that are integers in the full form are written with the names Altium's UI shows; the Altium number
is always accepted too, and names are compared without case, spaces or punctuation:

| Field | Names (Altium number) |
|---|---|
| symbol `orientation` (pins, parameters, labels) | `0 Degrees` (0), `90 Degrees` (1), `180 Degrees` (2), `270 Degrees` (3); also `90`, `180`, `270` as numbers |
| pin `electrical` | `Input` (0), `I/O` (1), `Output` (2), `Open Collector` (3), `Passive` (4), `HiZ` (5), `Open Emitter` (6), `Power` (7) |
| pad `pad_mode` | `Simple` (0), `Top-Middle-Bottom` (1), `Full Stack` (2) |
| pad `hole_type` | `Round` (0), `Rect` (1), `Slot` (2) |
| symbol graphics `line_width` | `Smallest` (0), `Small` (1), `Medium` (2), `Large` (3) |
| symbol `line_style` | `Solid` (0), `Dashed` (1), `Dotted` (2), `Dash Dotted` (3) |
| symbol text `justification` | `Bottom Left` (0), `Bottom Center` (1), `Bottom Right` (2), `Center Left` (3), `Center` (4), `Center Right` (5), `Top Left` (6), `Top Center` (7), `Top Right` (8) |

Layers (`layer`) are written with Altium's UI names (`Top Layer`, `Top Overlay`, `Multi-Layer`,
`Mechanical 15`); the layer IDs the host uses (`TopLayer`, `TopOverlay`, `MultiLayer`, `Mechanical15`) are
accepted too, in any case and with or without spaces, `_` or `-`.

Pad shapes and mask modes keep the spelling the host uses for Altium's own values. Units and names shared
with the other etch formats are listed in [FORMATS.md](FORMATS.md).

Other enums (`drill_type`, `projection`, `text_kind`, `parameter_type`, …) stay Altium numbers.

## Document

| Field | Meaning |
|---|---|
| `schema`, `version` | `org.etch.library-bundle`, `1.0.0` |
| `library_kind` | `PcbLib` or `SchLib` |
| `library_name` | the library's file stem |
| `resources` | the footprints or symbols (below) |
| `assets` | 3D models: `{"path": "<file>.step", "sha256": "<model identity>", "kind": "step"}`; left out when empty. `etch apply` fills a missing `sha256` from the local file |
| `moved` | optional declared renames `{"from": address, "to": address}` |
| `content_hash` | `sha256:` hash of the full form; `etch apply` restamps a stale one (not with `--release` or `--no-restamp`) |
| `coordinate_system`, `layer_profile`, `loss_report`, `generator_sources` | written only when they differ from their defaults (the fixed internal-unit contract, no layer roles, a complete pull with no blockers, no generators) |

A resource is `{"address", "kind", "name", "spec"}`. `address` is the stable identity (`pcblib.footprint.<slug>`,
`schlib.symbol.<slug>`); changing `name` with the same address renames. `kind` is `footprint` or `symbol`.
`ownership` is `managed` unless written (`observe`, `imported`). `lifecycle` may set `prevent_destroy` and
`ignore_changes` (JSON pointers).

## Footprints

`spec` holds `description`, `primitives` and, when it is not `standard`, `component_kind` (below). Every primitive has `kind`, `layer` (Altium layer name, for
example `TopLayer`, `Mechanical13`, `MultiLayer`) and `unique_id`. `unique_id` is a stable occurrence ID for
review and matching; it is not part of the hash. Keep it when you copy or edit a primitive.

Fields every footprint primitive shares, with their defaults: `keepout` false, `locked` false, `enabled` true,
`union_index` 0, `tenting_top`/`tenting_bottom` false, `testpoint_top`/`testpoint_bottom` false,
`assembly_testpoint_top`/`assembly_testpoint_bottom` false, `paste_mask_expansion` and
`solder_mask_expansion` 0, `paste_mask_percent` (not set; when set, paste is sized by that percent and Altium derives
`paste_mask_expansion`, which is then not compared; pads only: on a fill, region or other non-pad primitive it is refused
with `LIBRARY_PASTE_PERCENT_PAD_ONLY`, because Altium does not keep it). Non-pad primitives default to `paste_mask_enabled` false and both mask modes
`none`; pads default to `paste_mask_enabled` true and both mask modes `rule`.

| Kind | Fields (default) |
|---|---|
| `pad` | `designator`; `x`, `y`; `shape`, `x_size`, `y_size`; `corner_radius` (0); `rotation_deg` ("0"); `plated` (true); `pad_mode` (`Simple`); `hole_size`, `hole_width` (0), `hole_type` (`Round`), `hole_rotation_deg` ("0"), `drill_type` (0), `hole_positive_tolerance`, `hole_negative_tolerance` (not set); `jumper_id` (0); `solder_mask_expansion_from_hole_edge` (false); `solder_mask_bottom_expansion` (not set; when set, top and bottom solder mask expansions are separate and `solder_mask_expansion` is the top one) |
| `track` | `x1`, `y1`, `x2`, `y2`, `width` |
| `arc` | `center_x`, `center_y`, `radius`, `width`, `start_deg`, `end_deg` |
| `fill` | `location_x`, `location_y`, `width`, `length`, `rotation_deg` ("0") |
| `region` | `main_contour` (points), `holes`, `name` (`""` for an unnamed region), `region_kind` |
| `text` | `text`, `x`, `y`, `size`, `width`, `rotation_deg` ("0"), font and inversion fields (`mirror`, `bold`, `italic`, `inverted`, `multiline`, `word_wrap`, `use_inverted_rectangle` false; `inverted_border`, `ttf_offset`, `multiline_width`, `multiline_height` 0) |
| `via` | `x`, `y`, `size`, `hole_size`, `mode`, `low_layer_id`, `high_layer_id` |
| `component-body` | `model_sha256` (the asset's `sha256`); `model_origin` (["0mm","0mm"]), `model_rotation` (["0","0","0"]), `model_planar_rotation` ("0"), `model_dz` (0), `standoff_height` (0), `overall_height`, `projection` (0), `opacity` ("1"), `embedded` (true), `override_color` (false), `color_3d` |

**Pad stacks.** A pad whose top, middle and bottom layers have the same shape and size is written with one
`shape`, `x_size` and `y_size`. A pad whose layers really differ (`pad_mode` `Top-Middle-Bottom` or
`Full Stack`) is written with `top_shape`, `mid_shape`, `bottom_shape` and `x_size`/`y_size` (the top
layer), `mid_x_size`, `mid_y_size`, `bottom_x_size`, `bottom_y_size`. Older long-form files carry both:

- on a `Simple` pad, `shape`, `x_size` and `y_size` win, so changing only `shape` in an old file works;
- if only `top_shape` was changed on a `Simple` pad, or `shape` and `top_shape` disagree on a stacked pad,
  `etch apply` stops with `PAD_SHAPE_CONFLICT`: edit `shape` for a simple pad, or the per-layer fields for a stack.

**3D models.** A body names its model by `model_sha256`. `etch apply` uploads the asset files and points
each body at its uploaded model; a body without `model_sha256` takes the only asset. The models are looked
up, in order: `--assets DIR`; the bundle's folder; `<bundle stem>.assets/` beside the bundle; for SchLib/PcbLib
kinds `../assets/<kind>/` and `assets/<kind>/`; `<library>.assets/` and `<library>.observed.assets/` beside
the library (where `etch pull` puts them); `<library name>.observed.assets/` beside the bundle. If none holds
every model, the error names the folder `etch pull` would have written.

**Component type.** `component_kind` is Altium's "Component Type" of the footprint (PCB Library panel) or the
symbol (Properties panel): `standard` (the default, left out of every form, so a library without net ties hashes
as before), `mechanical`, `graphical`, `net_tie` (Altium's "Net Tie", not in the BOM), `net_tie_bom` ("Net Tie
(In BOM)"), `standard_no_bom` and `jumper`. Altium's UI names are accepted on input. A net-tie footprint is its
pads plus copper (a track, arc, fill or region) that joins them; with `component_kind` `net_tie` Altium's DRC
accepts that joint and reports no short circuit for it, while a short anywhere else is still reported. The type
set on the symbol travels to the board with the ECO. `fixtures/library-ir/net-tie` holds a typed net tie and the
same copper typed Standard; on a board with both, Altium 26.12 reports short-circuit, clearance and net-antenna
violations only for the Standard copy.
`etch lint` flags copper that joins pads of different designators on a footprint that is not typed as a
net tie (`net_tie_component_kind`: an error when every pad is joined or the name says net tie, a warning for a
partial joint such as a SOT-223 tab), a net-tie footprint with no joint (`net_tie_joint`), and a net-tie symbol
(prefix `NT`/`NET` or "net tie" in its name or description) without the type (`L-NET-TIE`).

```json
{ "address": "pcblib.footprint.nettie-0r6", "kind": "footprint", "name": "NETTIE_0R6",
  "spec": { "description": "Net tie, 0.25 mm track", "component_kind": "net_tie", "primitives": [ ... ] } }
```

## Symbols

`spec` holds `description`, `primitives`, `implementations`, and `part_count` (1), `display_mode_count` (1),
`show_hidden_pins` (false), `component_kind` (`standard`; see Footprints).

An implementation links a footprint: `model_name` and `map_as_string` (pin-to-pad map, for example
`(1:1),(2:2)`). Written only when they differ from the default: `model_type` (`PCBLIB`), `is_current`
(true), `description` (the symbol's), `datafile_links` (the one PcbLib link named by `model_name`), the empty
model GUIDs, and the false `database_model`, `database_datalinks_locked`, `datalinks_locked`,
`integrated_model`, `use_component_library`.

A symbol's `aliases` (other names of the same symbol, Altium's alias list) is a list of names; it is left out when
the symbol has none. Altium finds a symbol by name and by alias alike, so an alias must differ (ignoring case) from
the symbol's own name, its other aliases and every other symbol name and alias in the library
(`SYMBOL_ALIAS_IS_OWN_NAME`, `SYMBOL_ALIAS_DUPLICATE`, `SYMBOL_ALIAS_NAME_TAKEN`); a new symbol name may not be
an existing alias either.

Every symbol primitive has `kind`, `part` (1; 0 = all parts, the default for parameters and the designator),
`display_mode` (0) and `unique_id`.

| Kind | Fields (default) |
|---|---|
| `pin` | `designator`, `name`, `at`, `length`, `orientation` (`0 Degrees`), `electrical` (`Passive`), `show_name` (true), `show_designator` (true), `hidden` (false), `description`, `symbol_line_width` (0), `symbol_inner`, `symbol_inner_edge`, `symbol_outer`, `symbol_outer_edge` (the pin's IEEE symbols inside the body, on the body edge, outside the body and at the outer pin end, by the same glyph names as `ieee-symbol`, e.g. `Dot`, `Clock`, `Active Low Input`; left out when `No Symbol`), `designator_margin` (not set: Altium's default pin-number position; set: the pin number this far from the body), `color` (#000000), `area_color` (#C0C0C0) |
| `parameter` | `name`, `value`, `hidden` (false), `autoposition` (true; then `at` is derived and left out), `at`, `orientation` (`0 Degrees`), `justification` (`Bottom Left`), `mirrored` (false), `show_name` (false), `font_spec` (Times New Roman 10), `color` (#000080), `area_color` (#C0C0C0), `parameter_type` (0), `read_only_state` (0), `allow_database_synchronize`, `allow_library_synchronize` (true), `text_horz_anchor`, `text_vert_anchor` (0) |
| `designator` | as `parameter`, with `name` `Designator` and `read_only_state` 1 |
| `label` | `text`, `at`, `orientation` (`0 Degrees`), `justification` (`Bottom Left`), `mirrored` (false), `font_spec`, `color` (#000080) |
| `rectangle` | `at`, `corner`, `line_width`, `color`, `area_color`, `solid`, `transparent` (false) |
| `line` | `at`, `corner`, `line_width`, `line_style` (`Solid`), `color` |
| `polyline`, `polygon` | `vertices`, `line_width`, `color`; `polygon` also `area_color`, `solid`, `transparent` (false) |
| `arc`, `elliptical-arc`, `ellipse` | `at`, `radius`, `secondary_radius`, `start_angle_deg`, `end_angle_deg`, `line_width`, `color` (symbol arcs use `start_angle_deg`/`end_angle_deg`, not the PcbLib `start_deg`/`end_deg`; the host refuses those and symbol lint flags them as `L-FIELD`) |
| `ieee-symbol` | `at`, `symbol` (the IEEE glyph by its Altium name: `Dot`, `Clock`, `Schmitt`, `Open Collector`, `High Current`, ...; or Altium's number), `orientation` (`0 Degrees`), `mirrored` (false), `line_width`, `size` (required), `color`; glyph numbers 0..36 |

`font_spec` is `{"name", "size" (points), "rotation", "underline", "italic", "bold", "strikeout"}`; the older `size_internal` is still read.

## Compatibility

- Every bundle etch 1.8.0 wrote (the full form) reads, hashes and plans exactly as before.
- A field left out reads as its default. A hand-written bundle that left out a field the host always writes
  now gets that default; its `content_hash` changes once (`etch apply` restamps it; with `--release` restamp
  it first).
- Bundles etch wrote before symbols switched to mil and layers to UI names (`"5.08mm"`, `"TopLayer"`) read
  and hash the same: every unit and both layer spellings are accepted, and `"5.08mm"` is exactly `"200mil"`.
- `etch pull` always writes the short form. There is no option to write the full form; the full form stays
  valid input.

## Generator IR 0.1.0 (symbol, component, release)

The library generators use a separate, higher-level IR that `scripts/` and `python -m etch_for_altium.ir_cli`
read. It is not the format `etch pull` and `etch apply` exchange.

**Symbol contract.** `org.etch.symbol` describes multipart units, integer-mil geometry, stable pin and
graphic IDs, electrical types, vendor/original pin names, interfaces, functional groups, power domains,
rails and differential pairs. Validation encodes the normative rules of the library design-rules file the
fixtures cite as `rules_source`:

- released names have no `-Symbol-N` suffix;
- pin names are uppercase and retain `original_name` metadata;
- direct passive glyphs use 100 mil pins and blue primitives;
- boxed symbols use 200 mil pins; 300 mil is allowed only for a significant population of numeric
  designators over 199 or three-character BGA names;
- chip pins terminate on left/right body edges;
- boxed bodies use thin/smallest maroon `#800000` outlines and pale-yellow `#FFFFB0` fills;
- VCC/VDD are top, GND bottom, DAP final lower-left below GND;
- mixed power-only units use positive supply left and GND right;
- repeated rails share one name, rail groups have an empty 100 mil row, NC is contiguous, and differential
  pairs are adjacent with a 100 mil empty row to other pins;
- an interface belongs to one unit; DDR A/B may be separate atomic interfaces and order clock, special,
  address, then data; ZQ is left;
- each unit fits the 14500 x 9500 mil A3 envelope and heights over 5400 mil need a named atomic-interface
  exception.

**Component contract.** `org.etch.component` joins one symbol to one or more hashed footprint IR
documents. It carries manufacturer/MPN, display parameters, lifecycle, provenance, explicit pin-to-pad maps
and JLC direct/global sourcing records. Every component requires at least one available or qualified JLC
channel. Resistors display tolerance when it differs from 1%. Capacitors always display voltage;
special-quality capacitors also display dielectric and tolerance.

**Declarative release manifest.** `org.etch.library-release` lists content-hashed component manifests and
the exact SchLib, PcbLib, LibPkg and IntLib outputs. `python -m etch_for_altium.ir_cli plan-release` expands
this graph deterministically and emits the acceptance sequence: validate IR and hashes; generate or stage
libraries through the existing proven builder; inspect every native symbol, pin, parameter, association and
mapped pad; render every schematic part and footprint view/layer; compile the LibPkg and verify a fresh
IntLib hash. Direct native writer use remains disallowed.

**Native inspection boundary.** The Altium worker reads multipart count, pin designator/name/part/location/
length, orientation, electrical type, hidden/name/designator visibility, parameters and rectangle geometry.
Native model-link inspection is currently incomplete and the component gate fails closed unless an expected
footprint is visible through a native model link or footprint parameter. Native color/line-width/solid
fields that are unavailable through the promoted managed API are reported as `null` with
`style_inspection_complete=false`. Styling is verified from canonical IR and direct SchLib editor renders,
not guessed. The fixtures are generic acceptance examples and are not production-approved parts.
Regenerate them with `scripts/generate_library_ir_fixtures.py`.

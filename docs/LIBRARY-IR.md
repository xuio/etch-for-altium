# Schematic, component and release IR 0.1.0

This layer extends the footprint IR into complete library components while
keeping Altium as the release authority.

## Symbol contract

`org.etch.symbol` describes multipart units, integer-mil geometry,
stable pin and graphic IDs, electrical types, vendor/original pin names,
interfaces, functional groups, power domains, rails and differential pairs.

Validation encodes the normative rules of the library design-rules file the
fixtures cite as `rules_source`:

- released names have no `-Symbol-N` suffix;
- pin names are uppercase and retain `original_name` metadata;
- direct passive glyphs use 100 mil pins and blue primitives;
- boxed symbols use 200 mil pins; 300 mil is allowed only for a significant
  population of numeric designators over 199 or three-character BGA names;
- chip pins terminate on left/right body edges;
- boxed bodies use thin/smallest maroon `#800000` outlines and pale-yellow
  `#FFFFB0` fills;
- VCC/VDD are top, GND bottom, DAP final lower-left below GND;
- mixed power-only units use positive supply left and GND right;
- repeated rails share one name, rail groups have an empty 100 mil row, NC is
  contiguous, and differential pairs are adjacent with a 100 mil empty row to
  other pins;
- an interface belongs to one unit; DDR A/B may be separate atomic interfaces
  and order clock, special, address, then data; ZQ is left;
- each unit fits the 14500 x 9500 mil A3 envelope and heights over 5400 mil need
  a named atomic-interface exception.

## Component contract

`org.etch.component` joins one symbol to one or more hashed footprint
IR documents. It carries manufacturer/MPN, display parameters, lifecycle,
provenance, explicit pin-to-pad maps and JLC direct/global sourcing records.
Every component requires at least one available or qualified JLC channel.

Resistors display tolerance when it differs from 1%. Capacitors always display
voltage; special-quality capacitors also display dielectric and tolerance.

## Declarative release manifest

`org.etch.library-release` lists content-hashed component manifests and
the exact SchLib, PcbLib, LibPkg and IntLib outputs. `python -m etch_for_altium.ir_cli plan-release`
expands this graph deterministically and emits the acceptance sequence:

1. validate IR and hashes;
2. generate or stage libraries through the existing proven builder;
3. inspect every native symbol, pin, parameter, association and mapped pad;
4. render every schematic part and footprint view/layer;
5. compile the LibPkg and verify a fresh IntLib hash.

Direct native writer use remains disallowed.

## Native inspection boundary

The Altium worker reads multipart count, pin designator/name/part/location/length,
orientation, electrical type, hidden/name/designator visibility, parameters and
rectangle geometry. Native model-link inspection is currently incomplete and
the component gate fails closed unless an expected footprint is visible through
a native model link or footprint parameter.

Native color/line-width/solid fields that are unavailable through the promoted
managed API are reported as `null` with `style_inspection_complete=false`.
Styling is verified from canonical IR and direct SchLib editor renders, not guessed.

The fixtures are generic acceptance examples and are not production-approved
parts. Regenerate them with `scripts/generate_library_ir_fixtures.py`.

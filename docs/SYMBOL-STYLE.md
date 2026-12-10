# Schematic symbol style

etch draws schematic symbols the way a careful human draws them in Altium. The rules below are built into
`etch_for_altium.symbol_style` (every generator constructs symbols through it) and checked by
`etch_for_altium.symbol_lint` (`etch lint LIBRARY.SchLib` checks Altium's own read-back). A spec that cannot
satisfy a rule is refused with a message; etch never writes a quietly ugly symbol.

Every number and colour below comes from the active drawing profile (built-in `etch-default`; see
`docs/DRAWING-PROFILE.md` for the format, project overrides, exceptions and the full rule coverage).

## Two symbol styles

| style | used for | pins | body |
|---|---|---|---|
| boxed | ICs, connectors, multi-terminal parts | 200 mil (300 mil only for dense `U` parts, below) | pale-yellow `#FFFFB0` rectangle, maroon `#800000` outline, width Smallest |
| glyph | R, C, polarized C, D, LED, test point | 100 mil, names and numbers hidden | blue `#0000FF` strokes, width Small, no body box |

300 mil pins: a `U` part with any numeric pin designator above 199 or any ball designator (letters then digits)
of three or more characters (`AA1`, `A10`). Terminal count alone is not the gate.

## Geometry

- Every pin's electrical end (hot spot) is on the 100 mil grid. A pin is stored by its body end with an
  outward orientation (left pins 180 degrees, right pins 0 degrees); the hot spot is the body end plus the
  pin length.
- Boxed symbols put pins on the left and right edges only. No top or bottom pins.
- The body is the smallest 100 mil rectangle that fits: one empty row above the first pin and below the last
  (no pin on a corner), and a width from the pin-name text (65 mil per character, 70 mil margin at each edge,
  300 mil between opposite names; 100 mil after the names on a one-edge connector; no minimum width). Widths
  above 3000 mil are refused. Heights above 5400 mil (the native Fit target) need a named atomic-interface
  exception; 9500 mil (the A3 sheet envelope) is a hard cap, as is 14500 mil across body and pins.
- Glyph pins meet the glyph: the pin's body end lies on a glyph stroke (short blue leads join plates and
  triangles). Two-terminal glyphs are horizontal with pin 1 (or A, or +) on the left.

## Pin placement

- Supplies at the top of the left edge, grounds at the bottom of the left edge. A thermal pad (`DAP`) or a
  connector shield comes last, below the grounds.
- Inputs on the left, outputs on the right. Bidirectional and passive groups follow their functional block
  (left unless the group says otherwise). Unused pins form their own groups (NC, DNU, RFU and TEST are each a
  separate group) on the side the group declares, else left. A no-connect pin (`NC`, `NC1`, `NC_2`) is Passive
  and visible.
- Power-only units: supplies on the left, grounds on the right. A unit with only supplies (or only grounds)
  spreads its rails over both edges.
- Connector pin order follows the connector class (`connector_class`): pins 1..n for headers, sockets,
  terminal blocks, wire-to-board and board-to-board connectors; functional groups (below) for USB, HDMI/DP,
  RJ45, card slots and audio jacks. Unclassified connectors use functional groups. The class
  `opposite-edge-contacts` keeps the functional order but lets a group sit on the opposite edge: the normal
  contacts of a switched jack, shell and mounting pins, the mirrored USB-C row, RJ45 pins 5-8.
- Connectors put every pin on one edge (opposite-edge-contacts connectors excepted), the edge facing the circuit, and the symbol declares it: an input
  connector at the left of a sheet has its pins on the right; an output connector at the right of a sheet has
  its pins on the left. Supply at the top, ground at the bottom, as above.
- Pins are placed in groups (an interface such as I2C, a rail, a control set). One empty 100 mil row
  separates groups and distinct rails. A differential pair sits on two adjacent rows with an empty row
  before and after it. An interface never splits across units.

## Text

- Pin names are uppercase. An active-low pin is marked active-low and drawn with Altium's overbar notation
  (`R\E\S\E\T\`) instead of a `_N` or `#` suffix. The datasheet spelling is kept in hidden metadata.
- Boxed symbols show pin names and numbers; glyphs hide both.
- Designator: dark navy `#000080`, Times New Roman 10 (12 on dense 300 mil parts), horizontal and
  auto-positioned by Altium; etch writes an initial position:
  above the top-left body corner for boxed symbols, centred above the glyph for glyphs. The comment sits at the
  matching anchor below the body.
- Only the designator and the comment are visible. Every other parameter is hidden.
- Pins are black `#000000`.

## Lint

`etch lint` takes a SchLib (it pulls Altium's native state first) or a library bundle JSON and reports each
violation with a rule id (`L-GRID`, `L-LENGTH`, `L-SIDE`, `L-ANCHOR`, `L-COLOUR`, `L-STROKE`, `L-TEXT`,
`L-NAME`, `L-PLACE`, `L-GROUP`, `L-BODY`, `L-DESIGNATOR`, `L-PARAMETER`, `L-NC`, `L-FIELD`). On a PcbLib or PcbLib bundle
it checks the footprint rules of the drawing profile (docs/DRAWING-PROFILE.md). Exit code 0 means clean, 4 means
violations were found. `--drawing-profile NAME_OR_FILE` picks the rules; the report names the profile and its
hash.

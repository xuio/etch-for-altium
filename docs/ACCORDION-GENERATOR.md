# Accordion generator (experimental)

`etch_for_altium.etch_accordion` builds, offline, the tracks Altium stores in a NetLengthTuning union
(`IPCB_Accordion2`, the ACCLIST) for a straight seed segment. It is **experimental**: it is not exposed through the
CLI, MCP or any action, and nothing writes its output to a board.

## Bar for leaving experimental

Field diff 0 against an accordion Altium itself made with the interactive length-tuning tool, on a known seed and
target, plus native editing behaviour of the result (Altium can re-tune and edit the union it reads back). Until
that holds, the module stays a model, not a generator.

## Sample provenance

`fixtures/tuning/accordion-native-samples.json`: 10 NetLengthTuning unions serialized by Altium
(`IPCB_Accordion2.Serialize`, read through the dev tune probe) from two Altium example boards, a SO-DIMM layout
(5 unions) and a Mini-PC DDR4 layout (5 unions). Each sample holds the seed, settings (gap, amplitude, mitre ratio,
style, clip-to-target), target length, accordion length, tuning-area contour and the native ACCLIST. One Mini-PC
union (DDR4_A5) is left out because its serialization was cut short. Units are Altium internal units
(1 = 0.0001 mil = 2.54 nm).

## What is proven (against the 10 samples)

- Geometry from seed, width, gap, mitre ratio and one signed height per turn: pitch = gap + width, legs at
  pitch/2 + k * pitch, 45-degree chamfers limited by the turn height, every vertex rounded half up. Vertex-exact on
  the 8 axis-aligned samples.
- `accordion_length(tracks)`: the union's reported accordion length is the sum of the per-track lengths, each
  rounded half up. Exact on all 10 (the float sum is off by up to 4 units).
- `solve_single_height`: for one-turn unions, the height whose `accordion_length` equals the native one. Exact on
  the 4 axis-aligned one-turn samples.

## What is not proven

- 45-degree seeds (2 samples): a few vertices are 1 unit off. No single rounding rule fits; vertices that do not
  depend on the heights already sit more than 0.5 unit from the float model, so Altium chains or re-anchors its
  rounding in a way these samples do not pin down. The one-turn solver inherits the error there (1 unit).
- The height choice for more than one turn (native heights are non-uniform) and the step from the net's target
  length to the accordion length: the samples lack the net length outside the union.
- ACCLIST order and direction (native order differs between samples).
- Arbitrary seed angles (no sample).

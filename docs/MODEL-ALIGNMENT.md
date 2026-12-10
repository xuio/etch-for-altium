# Aligning 3D models (etch model)

A vendor STEP model rarely sits on its footprint the right way round: rotated, floating above the
board, or offset from the pads. `etch model` fixes the pose with Altium's own renders as the evidence,
and it is built so that an LLM can do the looking while you keep the final say.

Nothing is computed from a geometry kernel of etch's own. Every candidate pose is applied to a scratch
copy inside Altium, rendered, and annotated with a millimetre grid; only a pose that was previewed can be
applied, and the write is bound to that preview's receipt.

## The three verbs

```sh
etch model inspect libs/work/conn.PcbLib USB-C-16P          # pads, courtyard, 3D bodies and their transforms (JSON)
etch model preview libs/work/conn.PcbLib USB-C-16P --coarse # all 24 axis-aligned orientations in one contact sheet
etch model preview libs/work/conn.PcbLib USB-C-16P \
  --set 'fix1={"model_rotation_deg":[90,0,180],"origin_mm":[0,0.25]}' \
  --views top front right --zoom pin1=top:pad=1:1.5mm         # candidate poses, close-ups on pads or coordinates
etch model apply libs/work/conn.PcbLib --receipt <preview receipt> --id fix1   # write one previewed pose
etch model apply libs/work/conn.PcbLib --plan accepted.json                    # write many in one guarded write
```

- **Coarse pass.** `--coarse` seats each of the 24 orientations on the pad field (body centred, lowest
  point on the board) and renders front and top views into one contact sheet. Pick the orientation
  whose leads point down and whose pin-1 feature sits on pad 1.
- **Refine.** `--set ID=JSON` previews named candidates; fields replace the current transform
  (`model_rotation_deg`, `origin_mm`, `model_dz_mm`). Several `--set` in one call render side by side.
  `--zoom NAME=VIEW:TARGET:SPAN[:GRID]` adds close-ups (`pad=<designator>` or coordinates in mm) with a
  fine grid, so lead-to-pad offsets can be read to 0.01 mm. Overlays: blue mm grid, red board surface,
  green pad-field centre, magenta body box, orange ring on pad 1.
- **Apply.** Each preview writes a receipt that names the library hash and the exact candidate.
  `apply` refuses a pose that was not previewed or a library that changed since. `--plan` takes a JSON
  list `[{"receipt": ..., "id": ...}]` and applies every accepted pose in one write.

## With an LLM

The **etch 3D model alignment** skill (installed by `etch mcp install` for Claude Code; other clients:
`etch skills install --dir <path>`) runs a two-role loop per part:
a *placer* finds and self-checks a pose; a fresh *verifier*, which never sees the placer's reasoning,
checks it with its own zooms and either accepts or rejects with measured findings. Neither role
applies anything. You get a gallery of the accepted poses and run `etch model apply --plan` yourself.

Tolerances the loop checks: SMD lead to pad ≤ 0.05 mm, THT pin to hole centre ≤ 0.10 mm, seating
plane within 0.02 mm of the board, pin 1 / polarity matching. A footprint that cannot fit the part
(wrong pitch or pin count) is reported as a footprint defect instead of being forced.

The full agent protocol (check set, output format) is in
[MODEL-ALIGNMENT-LOOP.md](MODEL-ALIGNMENT-LOOP.md).

## Limits

- `etch model` moves existing bodies; it does not attach a new STEP file. Add the model through the
  library bundle and `etch apply --assets` first ([LIBRARY-GUIDE.md](LIBRARY-GUIDE.md), step 7).
- Front and right zooms whose target lies above the board surface can render blank; judge above-board
  detail from the unzoomed side views or from top zooms.

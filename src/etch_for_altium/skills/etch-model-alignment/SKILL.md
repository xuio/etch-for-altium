---
name: etch-model-alignment
description: Place a 3D STEP model correctly on its footprint with etch model inspect/preview/apply, judging Altium's annotated renders with a placer/verifier loop. Use when a 3D body is rotated, floating, offset, or needs checking against pads and holes.
---

# etch 3D model alignment

Altium renders every candidate pose; you judge the pictures and numbers. Nothing is applied until the
user approves; apply is bound to the preview receipt.

## Tools

```sh
etch model inspect L.PcbLib FP                     # pads (center_mm, size_mm, hole_size_mm), courtyard, bodies + transform
etch model preview L.PcbLib FP --coarse            # 24 axis-aligned orientations, seated, one contact sheet
etch model preview L.PcbLib FP --set 'a={"model_rotation_deg":[rx,ry,rz],"origin_mm":[x,y],"model_dz_mm":dz}' \
  --views top bottom front right --zoom pin1=top:pad=1:1.5mm --zoom seat=front:0mm,0mm:3mm
etch model apply L.PcbLib --plan accepted.json     # user runs this: [{"receipt": ..., "id": ...}]
```

Over MCP (no shell): `etch_exec_read` with name `model inspect` / `model preview` and the same options as
params (`etch_describe "model preview"`); preview returns the contact sheet as an image. `model apply` is
refused over MCP and returns the command for the user.

`--set` values replace the current transform. Zoom: `NAME=VIEW:TARGET:SPAN[:GRID]`, target `pad=<n>` or
coordinates on the view's axes (top/bottom x,y; front x,height; right y,height), span in mm. Overlays: blue
mm grid, red board surface (h = 0), green pad-field centre, magenta body box, orange ring = pad 1. The bottom
view is mirrored in x. Open only the annotated images a check needs.

## Placer

1. `inspect`; then `--coarse`; pick the orientation with leads down, mating face toward the board edge the
   pads/courtyard imply, pin-1 feature on pad 1.
2. Refine with `--set` (batch alternatives in one call) and run the check set. At most 8 rounds; then say
   "unsure".

## Verifier (fresh context, never sees the placer's reasoning)

Derive your own expectations from `inspect`, preview the proposed transform with the check set plus your
own zooms, then **accept** or **reject** with measured findings (what, where, by how much, fix). At most 3
placer/verifier cycles.

## Check set and tolerances

Zooms on pad 1 and the last pad, both ends of each pad row, every plated-hole class (top and bottom), and
seating (front/right at h = 0). SMD lead to pad centre <= 0.05 mm; THT pin to hole centre <= 0.10 mm;
seating plane |h| <= 0.02 mm; pin 1/polarity matches. A part that cannot fit (wrong pitch or pin count) is a
**footprint defect**: report it, do not force a pose.

Front/right zooms above the board (h > 0) can render blank; judge those from unzoomed side views.

Output per part: footprint, verdict, transform, checks with measured values, key image paths, receipt and
preview id. Never run `etch model apply` yourself unless the user asks.

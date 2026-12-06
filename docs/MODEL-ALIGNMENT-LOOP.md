# 3D model alignment loop (etch model)

Protocol for LLM agents that place a vendor STEP body on its footprint. Two roles run per part:
a **placer** finds and self-checks a pose; a fresh **verifier** that never sees the placer's
reasoning checks it independently. A rejection goes back to a new placer with the verifier's
findings (at most 3 cycles). Nothing is applied during the loop; the user approves a gallery and
applies all accepted poses in one guarded write (`etch model apply --plan`). User intro: MODEL-ALIGNMENT.md.

## Rules
- Work on the library copy you are given. Never run `etch model apply`; never edit Altium files.
- Save tokens: summarize JSON with python before reading it; open only the images a check needs
  (annotated `-grid` images, never raw captures); batch alternatives into one preview call.
- Redirect output: `etch model ... > out.json 2> out.err`; allow long command timeouts (a coarse pass takes about 35 s).
- Captures are in Altium's own colours (its 3D view configuration: background, board, copper/pad
  finish, solder mask, body colours), so a preview looks like the Altium 3D view. The `-grid`
  overlays are etch's: thin blue mm grid with labels, red board surface, green pad-field centre,
  magenta body box, orange pad 1, legend strip at the bottom. They are drawn on top and never
  recolour Altium objects; read Altium's colours from the raw capture if they matter.

## Tools
`L=<library copy>`, `FP=<footprint>`.
- `etch model inspect $L $FP`: pads (designator, center_mm, size_mm, hole_size_mm > 0 = plated hole),
  courtyard, bodies with the current transform.
- `etch model preview $L $FP --coarse`: 24 axis-aligned orientations, seated (body centred on the pad
  field, lowest point on the board), one `contact.png` (front above top per tile) and per-candidate
  numbers. About 35 s.
- `etch model preview $L $FP --set 'ID={"model_rotation_deg":[rx,ry,rz],"origin_mm":[x,y],"model_dz_mm":dz}' [--set ...] --views top bottom front right 2d --zoom NAME=VIEW:TARGET:SPAN[:GRID] ...`
  - `--set` fields are absolute values replacing the current transform's.
  - `VIEW`: top | bottom | front | right. `TARGET`: `pad=<designator>` or coordinates on the view's
    axes (top/bottom: x,y; front: x,height; right: y,height). `SPAN`: visible width in mm. `GRID`:
    optional step in mm (otherwise it refines automatically, down to 0.01 mm).
  - Output `annotated[<id>]`: `top`, `bottom`, `front`, `right`, `2d` and `<view>:<zoom>` images.
    Overlays: blue mm grid, red = board surface (h = 0), green + = pad-field centre, magenta = body
    box, orange ring = pad 1. Bottom view is mirrored in x (seen from below). Right view: height runs
    horizontally, +y up.
  - Known limitation: front/right zooms render blank when their target lies above the
    board surface (h > 0); zooms at h = 0 and below (seating, pin tips) and all top/bottom zooms work.
    Judge above-board detail from the unzoomed side views or top zooms. Pad overlays are drawn from
    h = 0 downward, so measure seating in right-view zooms at positions without pads.

## Check set (both roles)
Render the final pose once with `--views top bottom front right` and zooms on:
1. pad 1 and the last pad (top; SMD: also bottom for lead tails);
2. both ends of every pad row (top, span 1.5–3 mm);
3. THT: every plated hole class (at least the two farthest-apart holes and one per hole size), top and
   bottom;
4. seating: front and right zooms at h = 0 on the body's lowest support (standoffs, lead feet, shell
   underside).

Measure, in mm, on the fine grids: SMD lead centre vs pad centre (x and y), THT pin centre vs hole
centre, seating plane height, polarity/pin-1 feature vs pad 1, courtyard overhang (intentional only at
a board edge).

**Tolerances:** SMD lead-to-pad ≤ 0.05 mm: across the row against the pad centre; along the pad
against the datasheet's lead-tip or heel datum when the land pattern is asymmetric (e.g. Hirose pads
extending 0.5 mm past the tip), otherwise the pad centre; THT pin-to-hole centre ≤ 0.10 mm; seating
plane |h| ≤ 0.02 mm; pin 1 / polarity matches. Name the datum you measured against in each check. A footprint that cannot fit the part (wrong pitch or pin
count) is a **footprint defect**: report it, do not force a pose.

## Placer
1. `inspect`; datasheet only if needed.
2. Coarse pass → choose orientation (mating face/port toward the board edge implied by pads and
   courtyard, leads/pins down, pin-1 features on pad 1).
3. Refine, then run the check set. Over tolerance → adjust and re-run the check set. Stop at 8 rounds
   ("unsure").
4. If a verifier's findings were given: address each one explicitly.

## Verifier
You get the footprint, the library copy and the proposed transform only. Do not trust the pose.
1. `inspect`; derive your own expectations (which side the port/mating face must face, where pin 1
   is, which holes pins must enter).
2. Preview the proposed transform as `--set 'proposed=...'` with the check set plus any zooms you judge
   necessary (choose targets yourself). One more round of extra zooms is allowed.
3. Verdict: **accept** if every check is within tolerance; otherwise **reject** with specific,
   measured findings (what, where, by how much, suggested correction).

## Output (JSON file named in your prompt)
`{"footprint", "role": "placer"|"verifier", "verdict": "proposed"|"unsure"|"footprint-defect"|"accept"|"reject",
"transform": {"model_rotation_deg", "origin_mm", "model_dz_mm", "standoff_height_mm", "rotation_deg"},
"checks": [{"check", "view", "measured_mm", "tolerance_mm", "pass"}], "findings": ["..."],
"reasoning": "2-4 sentences", "images": ["key annotated paths"], "receipt": "<preview receipt>", "preview_id"}`

Return only a one-line summary (footprint, verdict, worst residual) as your final message.

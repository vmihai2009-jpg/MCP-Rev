# Photoshop lessons (not Revit)

This folder is only about Photoshop. Nothing here applies to the Revit add-ins (BGMCP hub, Survey to Revit);
their lessons are in `docs/FACADE-LESSONS.md`, `docs/SHEET-LESSONS.md` and Survey to Revit's `docs/LESSONS.md`.

How Claude edits Barr Gazetas presentation images (facade options, entrance and reception views) in Photoshop,
and every mistake made so far with the rule that prevents it. Written 2026-12-02 after the Mount Row options
(brick option "call 02.12"), Swallow Place Entrance1/Entrance2 and Reception Min sessions.
Add a row to section 5 in the same commit as any new finding (the "teach the repo" rule).

## 1. Standing rules (Mihai's)

1. **Every change goes in a new option set.** Make a new layer group named after the option and the date
   (e.g. `Brick - call 02.12 (no transoms, thin frames, brick to frame)`), copy the layers you change into it and
   hide the originals. Never paint on the original layers or groups.
2. **One change, one named layer.** Each fix is its own layer named for what it does ("Outer jambs - brick to
   frame", "Bay 1 window - panes equalised"). Replace a layer when you redo it; don't stack attempts.
3. **Never save without a go-ahead.** Leave the PSD unsaved. A .jfif/.png source must be saved as .psd to keep
   layers - say so; never overwrite the original JPEG/PNG.
4. **Don't touch the user's own layers.** If a layer you didn't make (e.g. "Remove tool edits") clashes with your
   work, hide it and say so; never delete it.
5. **Look before you report.** Export the composite and look at zoomed crops of every changed area before saying
   it is done (section 3).

## 2. How to drive Photoshop

- COM from PowerShell: `$ps = New-Object -ComObject Photoshop.Application; $ps.DoJavaScript($js)`. The last
  expression of the script is the return value - return layer names and bounds to confirm what happened.
- Start every script with `app.displayDialogs = DialogModes.NO; app.preferences.rulerUnits = Units.PIXELS;`
- Find layers by name: `d.layerSets.getByName('...').artLayers.getByName('...')`. List the stack (name, blend
  mode, visible, opacity, bounds) before editing; children of a hidden group report `visible=false`.
- Action Manager (`executeAction` with `charIDToTypeID`/`stringIDToTypeID`) for what the DOM lacks:
  - select a layer mask: `slct` on `Chnl` ref `Msk `; fill it with `Fl  ` using `FlCn` `Wht `/`Blck`;
  - `Mk  ` a mask fails ("not available") if the layer already has one - check `hasUserMask` with
    `executeActionGet` first;
  - Hue/Saturation adjustment layer: `Mk  ` `AdjL`, type `HStr`, `Adjs` list with a `Hst2` entry (`H   `,
    `Strt`, `Lght`);
  - content-aware fill: `Fl  ` `Usng` = `contentAware`, `contentAwareColorAdaptationFill` true.

### The pixel pipeline that works

For anything precise (frames, brick, reveals) don't paint in Photoshop; compute the pixels:
1. **Export the composite:** `var x = d.duplicate('x', false); x.flatten(); x.saveAs(File, new PNGSaveOptions(), true);
   x.close(SaveOptions.DONOTSAVECHANGES)`. Use a non-merged duplicate + flatten: `duplicate(name, true)` (merged)
   drops alpha channels.
2. **Measure** with System.Drawing (`GetPixel`) on the PNG: column means over a band of rows find frames, piers,
   seams and panel edges far more reliably than single rows (a single row once put a frame 8 px off).
3. **Build the patch** in C# (`Add-Type -ReferencedAssemblies System.Drawing`) into a transparent 32bpp PNG.
4. **Place it:** `app.open(png)`, `selectAll`, `copy`, `close`, set `d.activeLayer` to the layer it goes above,
   `d.paste()`, then `translate(targetLeft - bounds[0], targetTop - bounds[1])`. Paste trims transparent margins,
   so always translate by the pasted layer's actual bounds, not the PNG's origin.
5. **Export again and look** (section 3).

`Add-Type` traps: warnings are errors (no unused variables), and a type can't be redefined in the same
PowerShell session - give each run's class a new name (`Jb1`, `Jb2`...).

## 3. Checking a result

- Crop the changed area at 2-4x with nearest-neighbour (`InterpolationMode='NearestNeighbor'`) and look at it,
  plus one 1x crop of the whole elevation for how it reads at presentation scale.
- Check the seams: column means across the join; a light or dark single column is a visible line.
- Compare with the same feature on a bay you didn't touch (frames, jamb panels, reveal tone).

## 4. Methods that worked

| Job | Method |
|---|---|
| Remove an old frame / mullion in glass | Mirror-fill the glass from beside it, with a 4 px margin so the old frame's anti-aliased edge isn't copied (no light seam). Content-aware fill also works but damages nearby lettering: restore letter pixels (colour test, dilated) from the original afterwards. |
| Consistent frame profile on all bays | Use the thinnest bay as the template; copy its frame columns (same rows) to every other bay, then mirror-fill the glass where the old frame was wider. |
| Equal panes on a bay that drifted | Rebuild the bay on the template bay's geometry centred on its own mullion: copy template frame columns, keep its own mullion, resample its own glass horizontally into the new pane widths (no repeated reflections). |
| Brick running seamlessly to a frame ("coined up to the frame") | Continue the adjacent brick: mirror about the joint for the first 8 px (pixel-seamless), crossfade to a translated copy further in (no visible symmetry). Never mirror across a column that contains a seam or highlight - the line gets doubled. Source from the brick's interior, not its edge columns. |
| Head shadow continuing over new brick | Fit the existing shadow edge as a line (per floor), extend it; above the line copy the darkest column's vertical profile shifted to the new edge depth; below it the brick. |
| Brick courses angled / curved | Track course displacement column to column with small chained shifts (correlation, +/-1 px per 3 px step, so the 6-11 px course period can't alias), smooth it, then resample rows to remove a curve or apply one straight slope. Keep the head shadow band unshifted. |
| Reveal (jamb) brick tone | Recessed jamb panels are darker than the front brick (Mount Row: about RGB 163/114/91 vs 190/138/114). Match per-channel mean and standard deviation to a jamb panel of another bay; keep the texture. |
| Pushing a door/window back | Scale the assembly about the vanishing point (eye level from the perspective lines), add a reveal (base grey with blotch and grain, inset 3 px to keep the ink outline) and a recess floor. |
| Extending a column | Rebuild the side face from the layer behind (it must stay connected to the wall), per-row mean colour plus the image's own grain tiled from a flat area (sd of the grain should match the original, ~2.7 not 4+). Trim the layer mask to the column outline. |
| Arches | Fit a circle (or polynomial) to edge points measured on the image, then build reveal and frame from the fit. |

## 5. Mistakes and rules

| Seen | Cause | Rule | State |
|---|---|---|---|
| Patch landed several px off | Translated by the PNG origin while paste had trimmed transparent rows | Translate by the pasted layer's bounds (section 2.4) | fixed |
| Alpha channel missing in export | Merged duplicate drops channels | Non-merged duplicate + flatten | fixed |
| `Mk` mask "not available" | Layer already had a mask | Check `hasUserMask`; fill the existing mask | fixed |
| Light lines along new frames | Mirror-fill copied the old frame's edge | 4 px margin | fixed |
| Column side face "very grainy" | Added random noise too strong | Use the image's own grain residual, matched sd | fixed |
| Brick returns read as flat grey stripes, "weird grey bit" | Foreshortened return strip, wrong tone and a visible joint | Mihai wants brick seamless to the frame on the outer bays; delete the strip, continue the pier brick | fixed |
| Window panes unequal after brick ran to the frame | Brick fill took width from the outer pane | Re-fit the window to the template bay's geometry (equal panes) | fixed |
| "Vertical colour thingy" next to a window | Mirroring across a jamb panel + seam doubled the seam and kept a separate panel | Measure the panel and seam with column means; source brick from the pier interior; blend the joint | fixed |
| New jamb brick looked like the front brick | Copied from the pier without changing tone | Jamb/reveal brick takes the darker reveal tone (mean/sd match to another bay's jamb) | fixed |
| Courses "don't look angled", shadow "looks weird" | Slope too subtle (~8 px over 210 px); flat shadow band against sloping courses | Make the angle clearly visible (~16 px) and run the shadow edge parallel to the courses | fixed |
| Bottom rows smeared | Resampling pulled sill pixels into the brick | Clamp source rows to the brick panel (stop 2-3 rows above the sill) | fixed |
| Rebuilt area hidden under a user layer | User had added "Remove tool edits" on top | List layers before placing; hide (never delete) the user's layer and say so | rule |

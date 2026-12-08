---
name: revit-classical-details
description: "Use when the ask is one kind of classical detail on a facade that is already keyed: build or correct cornices, string courses, bands, window surrounds (architraves, sills, hoods, pediments, keystones), consoles or window families, or fix their depth. For a whole facade (keying, plain vs classical, build order, checks) use revit-facade-1to1 instead."
---

# Classical facade details: cornices, bands, surrounds, windows

Narrow skill: only the detail pieces of a facade already keyed and mapped. For the whole facade method use the revit-facade-1to1 skill.
Targets per facade: **95% depth** (`facade_depth_check` depthPct) and **90% face-on** (`facade_correspondence` coverage).

## Standing rules (Mihai)
- Nothing hardcoded to one project: no building, layer, family or facade names; depths and tolerances are arguments.
- Curves stay curves: a moulding drawn as an arc is one arc in the Profile family; never 10 mm steps.
- Easy for a human to correct: Profile families on wall sweeps, one family per detail design placed at every repeat, named parameters, no DirectShapes. Every guessed depth is flagged GUESSED.
- Sizes always from the DWG, never from photos. Depth from sections, return/corner elevations or the plan. Photos only say what a detail is (moulding vs flat, console side, real pilaster).
- Every write tool goes through PhaseKeeper; dry run first.
- Start with `tool_groups {lean: true}`.

## Staying current
- Tools named here are the stable core (hub 1.70.0). At the start run `mcp_status`, `facade_guide` and `tool_groups group: facade`; if a tool is renamed or a better one exists, use it.
- Repo docs are newer than this skill: `facade_guide`, MCP-Rev `docs/FACADE-1TO1-PLAN.md`, `docs/FACADE-LESSONS.md` win where they differ. Latest copy: MCP-Rev `skills/`.
- When the workflow changes (new tool, new lesson, new target), finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## Order of work (one facade at a time)
1. Before: `facade_depth_check facade: F..` and `facade_correspondence facade: F.. image: true`. Keep the numbers.
2. What is there: `facade_detail_map facade: F.. image: true` (bands, architraves, sills, hoods, pediments, keystones, consoles, types T1...). Check it against the picture; ignore false "pilasters".
3. Cornices, string courses, bands: `facade_profile` (default `method: outline` traces the section's own lines and arcs; heights snap to the elevation). Use the section that crosses THIS stretch; never borrow another front's section. Dry run, then `dry_run: false`.
4. Window surrounds: `surround_family` (`apply: false` first): one family per surround design, placed at every window of it. Give depths from a section/plan as `architrave_mm`, `sill_mm`, `hood_mm`, `pediment_mm`, `keystone_mm`; otherwise they are GUESSED - list them for Mihai.
5. Windows: first `set_insert` each window to the elevation's size and bay centre, then `window_family` + `window_look` / `window_look_dxf` (panes from the elevation); reveal depth from the plan (S2R), not by hand. Judge window depth from `element_geometry` solids, never the bounding box.
6. Leftovers only: `facade_relief` / `facade_types` (they skip boxes surround_family already covers). Plain brick walls get nothing.
7. After: `facade_check facade: F..` (or depth + correspondence again), then look (`dwg_image`, `view_image`). Every write with `facade` is auto-undone if depth or coverage gets worse (`keep_if_worse` only with a reason).
8. Corrections: a fixed depth or choice goes in `facade_decision` (keyed by the facade's line) so every later run reuses it; hand-edited pieces survive re-runs.
9. Report per facade: depth % and coverage % before/after, the GUESSED list, the picture; raw JSON to MCP-Rev `runs/YYYY-MM-DD/`.
10. Open one BG profile and one BG Surround family (`family_params` list) to check they are clean and parametric.

## Key past mistakes (MCP-Rev `docs/FACADE-LESSONS.md`)
- Depth guessed as fixed 120/80/50/30 mm steps: flat steps, not mouldings (depth 0-27%).
- One section re-sampled in 10 mm steps and reused along the whole facade: arcs broken, wrong profile on other bays.
- A band from a section through a balcony bay put the balcony round the corner.
- Surround family never built, so surrounds were loose relief bars.
- Type numbers (T17) change between runs: use the piece's Comments `box:` and the facade line.
- Passes reported "done" with 0 match: always check numbers and the picture.

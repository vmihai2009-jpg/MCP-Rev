---
name: revit-facade-1to1
description: "Use for any facade work in Revit through the MCP hub: cornices, string courses, bands, window surrounds and architraves, pediments, consoles, pilasters and columns, relief, rustication, mansards, curved fronts, window families from the elevations, or correcting and re-checking a modelled facade. Use it even when the ask only says the front, the elevation or make it match the drawing. For one kind of detail on an already-keyed facade, revit-classical-details is narrower."
---

# Facade 1:1 from the survey DWGs

The whole-facade method. When the task is only one kind of detail (cornices, surrounds, window families) on a facade already keyed, the `revit-classical-details` skill has the detail steps.

Targets: **90% face-on** (`facade_correspondence` coverage) and **95% depth** (`facade_depth_check` depthPct) per facade.

## Standing rules (Mihai)
- Nothing hardcoded to one project: no building, layer, family or facade names; tolerances are arguments.
- Curves stay curves: a survey arc is one curved wall or one sweep, never short straight pieces.
- Easy for a human to correct: editable families, profiles on wall sweeps, one family per repeated detail, no DirectShapes (`model_sweep`, `model_extrusion`, `facade_details` are check-only). Mark anything guessed as guessed.
- Sizes always from the DWG, never from photos. Depth from sections, return/corner elevations or the plan. Photos and Street View only say WHAT a thing is and its rough profile.
- Every write tool goes through PhaseKeeper and is one undo step. Dry run / preview first.
- Start with `tool_groups {lean: true}` (takes effect next connection); find other tools with `tool_groups group: facade` and run them with `tool_run`.

## Staying current
- Tools named here are the stable core. At the start run `mcp_status` (versions), `facade_guide` and `tool_groups group: facade` for the live list; if a tool is renamed or a better one exists, use it.
- Repo docs are newer than this skill: `facade_guide`, MCP-Rev `docs/START-HERE.md` and `docs/FACADE-LESSONS.md` win where they differ. Latest copy of this skill: MCP-Rev `skills/`.
- When the workflow changes (new tool, new lesson, new target), finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## Order of work
1. `mcp_status`, then **`facade_guide`** (read it before any facade step; section F = corrections routine).
2. Key the drawings once: `facade_list` -> `elevation_index` (check jamb matches >= 6) -> `section_index`.
3. Know what is there: `facade_detail_map facade: F.. image: true`. Optional: `reference_open` the human model and `facade_detail_map reference: <name>` for technique and depths only.
4. Plain or classical? Brick rear walls get no relief.
5. Build, editable, one facade at a time, dry run first, in this order (big pieces first, leftovers last):
   - Openings right first: windows at the elevation's size and bay centre (`set_insert`), then `window_family` + `window_look` / `window_look_dxf`.
   - `facade_profile`: bands, cornices, mansard as true profiles from the section's own lines and arcs (hub 1.70+), heights from the elevation.
   - `surround_family`: one editable family per window-surround design (architrave steps, sill with horns, hood, pediment, keystone).
   - `facade_columns`: only real tall shafts, with capitals/bases.
   - `facade_types`: one family per repeated detail. `facade_relief` only for what is left, every guessed depth flagged.
   - `curved_front` for curved or multi-run fronts.
6. Check after EVERY build step: `facade_check facade: F..` (or `facade_correspondence image: true` + `facade_depth_check` + `opening_clear_check`), then look: `dwg_image` / `view_image`. A build without check numbers is not finished.
7. Corrections that must stick (hub 1.69+): hand-edited pieces survive re-runs; write calls with `facade` auto-undo if coverage or depth gets worse; record a correction with `facade_decision` so later runs reuse it.
8. Report per facade: coverage %, depth %, clear-opening issues, before and after, with the picture. Save raw JSON to MCP-Rev `runs/YYYY-MM-DD/`.

## Key past mistakes (full list: MCP-Rev `docs/FACADE-LESSONS.md`)
- Depth was guessed (fixed 120/80/50/30 mm steps): depth is the bigger error (Swallow Place F24 27%, F45 3%). Measure it.
- Cornice re-traced from ONE section in 10 mm steps and reused everywhere: use each stretch's own section; arcs stay arcs. Don't borrow another front's section (puts its balcony round the corner).
- Every pair of verticals called a pilaster (164 on F24, 3 real): build only real shafts.
- Relief bars all over plain brick walls: gate plain vs classical first.
- Passes that "worked" scored 0: always look at the picture.
- Window depth judged from the bounding box looked 118-399 mm proud: judge depth from `element_geometry` solids, never the box.
- `facade_shift_fix` slid a window onto a pilaster: a whole-bay move always matches on a repeating front.
- On a repeating grid the elevation keying itself can land a bay off (1 James St F1: 1595 + 440 mm), and the height fit can be off by the level-text gap (~100 mm). Check the end windows and building corners, then pin `along_offset_mm` / `height_offset_mm` on the elevation-index entry (honoured by `facade_detail_map` / `facade_types` from hub 1.70.1). Lessons 33-35.
- Facade ids (F24...) and type numbers (T17) change every run: identify a facade by its line, a piece by its Comments `box:`.
- Precision is low because other facades' walls count; read coverage and the picture.
- Hidden-line `check_view` takes minutes: use `dwg_image` / `facade_correspondence image: true`.

## Read more (only the part you need)
- MCP-Rev `docs/FACADE-1TO1-PLAN.md` (P1-P8 plan), `docs/FACADE-DETAIL.md`, `docs/FACADE-CHECKS.md`, `COORDINATION.md` 1.5 e.
- Teach the repo: a new mistake goes into `docs/FACADE-LESSONS.md` in the same commit as its fix.

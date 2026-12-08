---
name: revit-interior-model
description: "Use when finishing or correcting a Revit survey model after the Survey to Revit build: walls off the DWG faces, single-line walls, windows and doors, door swings, floor levels and steps, ceilings, stairs that don't reach the floor above, cores, rooms, floors with no survey, sheets. Use it whenever the ask is to fix a floor or get it to 95%, even without the word interior. Facade detail has its own skill."
---

# Interior: finish the base model to the survey

Target: **95% of wall faces within 10 mm per floor**, none over 25 mm; thickness, openings (30 mm) and levels (10 mm) right; no missing walls.

## Standing rules (Mihai)
- Nothing hardcoded to one project; tolerances are arguments; layer roles from S2R rules and the job's `layers.txt`.
- Curves stay curves (`curve_check`, then `curve_walls` if a curve came out in pieces).
- Easy for a human to correct: native walls/floors/stairs, editable families, no DirectShapes; guesses tagged UNVERIFIED.
- Sizes always from the DWG, never from photos.
- Every write tool goes through PhaseKeeper; dry run first; one undo step (group related changes in `batch`).
- Start with `tool_groups {lean: true}`; find others with `tool_groups` and run them with `tool_run`.
- Big runs: `checkpoint` first (it saves the model, so on a live or workshared model where saving is not allowed, ask the person to sync/save instead); write tools take `undo_if_new_warnings: N`. After a crash, redo from `replay_log`.

## Staying current
- Tools named here are the stable core. At the start run `mcp_status` (versions) and `tool_groups` (e.g. `group: survey`) for the live list; if a tool is renamed or a better one exists, use it.
- Repo docs are newer than this skill: MCP-Rev `docs/START-HERE.md`, `docs/BUILD-LESSONS.md` and `COORDINATION.md` 1.2-1.5 win where they differ. Latest copy of this skill: MCP-Rev `skills/`.
- When the workflow changes (new tool, new lesson, new target), finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## Order of work (floor by floor, lowest first)
1. Score first: `survey_run levels: [floor]` or `survey_fidelity` (see the scoring skill). Work the grouped `causes`, not items.
2. Walls: `single_line_walls level` (every wall line becomes a wall; single line = 200 mm, face on the line, UNVERIFIED); `wall_face_probe` to see which face a line sits on; `dwg_wall_fit` for moves. Many issues of one kind on one floor = a reading problem: fix `layers.txt` and rebuild the floor in S2R.
3. Openings: `survey_autofix walls: false` (windows first), then walls; `place_inserts` / `set_insert`; `split_opening` for merged windows; `opening_clusters` for few types.
4. Doors: `door_swing_fit` (swing from the survey arcs).
5. Heights: `survey_floor_levels`, `survey_floor_steps` (no apply first), `survey_section image: true` -> `survey_section_autofix`, `survey_ceilings apply / create_missing`.
6. Stairs and cores: `survey_stairs`, `create_stairs`, `survey_cores` / `floor_openings`.
7. Rooms: `survey_enclosures`, `place_rooms` at the labels (`dwg_read`).
8. Unsurveyed floors: `copy_to_levels`, `stack_inserts`; head heights from elevations, stated as assumptions. Treat every STACKED element as a placeholder: check it against the elevations before keeping it. Where the plan shows no detail on a front, the elevation is the source.
9. Facade walls: top = next level, offset 0, joined to the slab above (else slab edges show as bands); stop cross walls at the facade's inner face, that end unjoined.
10. Sheets: existing sheets are the 10.200 series, made like the one already laid out (`docs/SHEET-LESSONS.md`).
11. Score again; `save_model` after each floor (where saving is allowed). Report before/after per floor.

## Key past mistakes (MCP-Rev `docs/BUILD-LESSONS.md`, from 1 James St)
- ~60 single-line walls skipped: always add them (200 mm, face on line).
- 23 of 35 doors swung wrong; flips refused because S2R also cut an Opening: `door_swing_fit` removes it first.
- Stair path Z is absolute: use `create_stairs`, not hand scripts.
- Copies joined to originals and spoilt inserts: use `copy_to_levels`.
- Long scripted loops crash Revit (lost 1h20 once): use the tools, chunk work, save first. Unjoin/move walls ONE at a time with an `mcp_status` check between (14 at once crashed Revit).
- After moving walls: `get_warnings contains: "opening doesn"` lists every dead opening; delete them in chunks of 20. Clear stale joins with `join_geometry unjoin: true`.
- Window positions judged from bounding boxes are wrong: use `element_geometry` solids.
- A wall type was used as a glass balustrade and rejected: use `glass_balustrade`.
- Negative floor-step means the spot is ABOVE the slab.
- Plan S/H labels are internal; the elevation decides sill/head where one exists.

## Read more
- MCP-Rev `docs/START-HERE.md`, `COORDINATION.md` 1.3-1.5 (issue-kind table), `docs/BUILD-LESSONS.md`, `docs/SHEET-LESSONS.md`.
- Teach the repo: new mistake + rule into `docs/BUILD-LESSONS.md` in the same commit as the fix.

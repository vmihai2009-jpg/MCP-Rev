---
name: revit-new-survey-model
description: "Use when starting a new Revit model of an existing building from survey drawings (DWG, or vector PDF turned into DWG) with Survey to Revit (S2R) and the MCP hub: reading the drawings, layer rules, building, survey coordinates, keying elevations and sections, first score. Use it for a new survey job, build the model from these drawings, or rebuild a floor, even if S2R isn't named."
---

# New model from a survey with Survey to Revit

Goal: a 1:1 existing model. **95% of walls within 10 mm per floor**, openings/slabs/roofs right, facade 90% face-on and 95% depth.

## Standing rules (Mihai)
- Nothing hardcoded to one project: layer roles from S2R rules + the job's `layers.txt`, tolerances are arguments.
- Curves stay curves (`curve_check` before building).
- Output easy for a human to correct: native elements, editable families, guesses flagged.
- Sizes always from the DWG, never from photos.
- Every write tool goes through PhaseKeeper. Ask before `confirm: true` on a build. Work on a copy.
- Start with `tool_groups {lean: true}`; others via `tool_groups` + `tool_run`.
- S2R stays standalone; the hub checks its build and records choices in `survey-decisions.json`.

## Staying current
- Tools named here are the stable core. At the start run `mcp_status`, `survey_status` (versions) and `tool_groups` for the live list; if a tool is renamed or a better one exists, use it.
- Repo docs are newer than this skill: S2R `COORDINATION.md` and `docs/LESSONS.md`, MCP-Rev `docs/START-HERE.md` win where they differ. Latest copy of this skill: MCP-Rev `skills/`.
- When the workflow changes (new tool, new lesson, new target), finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## Order of work
1. `mcp_status`, `survey_status`: both add-ins loaded. Load the prompt `survey_to_one_to_one` (the single script). Work on a copy of the model.
   - Survey only as PDF: `survey_pdf_to_dwg` (vector PDF to true-size DWG) first; check one known dimension before trusting it. A scanned (raster) PDF can't be read: say so.
2. Read: `survey_analyze` on the DWG folder. Every floor has a height, wall counts plausible, few low-confidence walls. Bad floor: `survey_layers only_unassigned: true` -> propose `layers.txt` -> ask -> `survey_layer_rules confirm: true` -> `survey_analyze fresh: true`.
3. Build: `survey_build` preview, then `confirm: true` after Mihai agrees; then `survey_coordinates` (survey point carries survey coordinates). Long calls return a job id: wait with `job_status`, never start twice.
4. Read the build log: `build-log.json` / `survey_review` / `survey_report`: what S2R guessed, decisions applied/stale/contradicted, `builtChecks`.
5. Key the drawings: `facade_list` -> `elevation_index` (jambs matched >= 6, names right) -> `section_index`. Without this, elevations and sections are ignored.
6. Score 0: `survey_fidelity` every floor (confirm it read through S2R, not `cad_link`). Keep the numbers. Then hand on: `revit-interior-model` (floors), `revit-facade-1to1` (fronts), `revit-survey-scoring` (reading scores).
7. `save_model`; results to MCP-Rev `runs/YYYY-MM-DD/` as JSON.

## Key past mistakes
- Single-line walls were centred 100 mm walls, so both faces missed (biggest wall error, Mount Row 54-64%): face on the line, body on the material side; hub rule is 200 mm UNVERIFIED.
- Plan S/H labels are internal; elevations decide window sill/head.
- Elevation matched to the wrong facade (curved corner -> straight wall): check every `elevation_index` match.
- Facade ids renumber each run: key decisions by facade line.
- Floors with no survey: copy the nearest surveyed floor where it stacks; state assumptions. Stacked elements are placeholders until checked against the elevations (a 2F glass box once came out as a GF door).
- Hub lessons that the S2R build doesn't yet apply (e.g. single-line rule above): check the build log for them rather than assume they are fixed.

## Read more
- S2R repo `COORDINATION.md` (1.1-1.5), `docs/LESSONS.md`; MCP-Rev `docs/START-HERE.md`, `docs/SURVEY-TO-1TO1.md`.
- Teach the repo: S2R mistakes into `docs/LESSONS.md` in the same commit as the fix.

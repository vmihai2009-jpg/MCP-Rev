---
name: revit-survey-scoring
description: Use when scoring a Revit model against its survey DWGs (walls, openings, levels, sections, facades), reading the score, or comparing runs over time.
---

# Score the model against the survey

Targets: **95% of wall faces within 10 mm per floor** (none over 25 mm), thickness 10 mm, openings 30 mm, levels 10 mm, no missing walls; facades **90% face-on, 95% depth**. **The gate decides, not `score`** (score 0-1 is only for tracking).

## Standing rules (Mihai)
- Nothing hardcoded to one project: tolerances are arguments (`settings.json` `fidelityGate`).
- Curves stay curves; output easy for a human to correct.
- Sizes always from the DWG, never from photos.
- Scoring tools change nothing; any fix after it goes through PhaseKeeper.
- Start with `tool_groups {lean: true}`.

## Staying current
- The tools named here are the stable core. At the start run `mcp_status` (versions) and `tool_groups group: survey` / `group: facade` for the live list; if a tool is renamed or a better one exists, use it.
- Repo docs are newer than this skill: MCP-Rev `docs/START-HERE.md` and `COORDINATION.md` 1.4 win where they differ. Latest copy of this skill: MCP-Rev `skills/`.
- When the workflow changes (new tool, new lesson, new target), finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## Order of work
1. Drawings keyed first (`facade_list`, `elevation_index`, `section_index`), else elevations are ignored and sills fall back to plan labels.
2. Plan score: `survey_fidelity` (all floors) or `survey_run levels: [floor]` (score + window autofix + re-score + grouped `causes`). Confirm it read through Survey to Revit, not `cad_link`.
3. 3D score: `survey_section` per section; `survey_enclosures` for rooms/footprint; `survey_stairs`, `survey_ceilings`.
4. Facades: `facade_check facade: F..` (correspondence + depth + clear openings).
5. Whole picture with history: `fidelity_dashboard` (slow); what to fix first: `review_queue`.
6. Report per floor before/after: `withinTolPct`, `missing`, opening overs, `levelCheck.devMm`, top causes. Save raw JSON to MCP-Rev `runs/YYYY-MM-DD/<tool>-<floor|facade>.json`.

## Reading it
- Many issues of one kind/size on one floor = one cause (layer rule, build default, level). Fix the cause, never dozens of hand edits.
- Each issue has `kind`, `devMm`, `against`, `at`, ready `fix`. Issue-kind table: `COORDINATION.md` 1.4.
- `sources` with no elevation = `elevation_index` not run or not matched.

## Key past mistakes
- Undrawn face of a single-line wall counted as ~100 mm wrong (fixed hub 1.42.1: now "not checked").
- Mount Row first live score 54-64% per floor (S2R 0.33.19); single-line walls were the biggest hit.
- Facade precision is low because other facades' walls count: read coverage and the picture.
- Face-on can look fine while depth is 0-27%: always run depth too.
- `survey_score` / `against_reference` compares with a hand model: only for comparison, the DWGs win.

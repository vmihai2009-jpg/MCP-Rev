---
name: revit-model-audit
description: "Use when auditing a Revit survey model (warnings, clashes, editability, curves in pieces, too many types) or the MCP-Rev / Survey to Revit plugins: why scores aren't improving, whether lessons reached the build code, whether the standing rules hold, what to fix next. Use it for review the repos, what's wrong with the plugin or why no progress, even without the word audit."
---

# Audit: the model, or the plugins

An audit is read-only. It ends with a short ranked list (impact, effort, where) and a recommendation, not a list of everything.

## Standing rules (Mihai) the audit checks against
- Nothing hardcoded to one project (no building, layer, family, facade names or fixed numbers in code).
- Curves stay curves (no chord/staircase output).
- Output easy for a human to correct (editable families, profiles on sweeps, no DirectShapes, guesses flagged).
- Sizes always from the DWG, never from photos.
- Every write tool goes through PhaseKeeper.
- Start with `tool_groups {lean: true}`.

## Staying current
- Tools named here are the stable core: run `mcp_status` and `tool_groups` for the live list (look for any new check or audit tool and use it).
- Repo docs are newer than this skill: MCP-Rev `docs/START-HERE.md`, `COORDINATION.md` Part 2 (newest first) win where they differ. Latest copy of this skill: MCP-Rev `skills/`.
- When the method changes, finish by offering an updated SKILL.md through propose_skills with only the changed lines.

## A. Model audit (in Revit, changes nothing)
1. Health: `get_warnings` (or prompt `revit_model_check`), `clash_check`.
2. Editability: `editability_audit` (DirectShapes, in-place, unjoined, one-off types), `curve_check` (curves in pieces), `opening_clusters` dry run (too many types).
3. Survey fit: the scoring skill's numbers; `registration_check`, `layer_roles_check`, `survey_conflicts`.
4. What to do first: `review_queue`.
5. Learning from a finished human model: `model_tools`, then `docs/MODEL-LIBRARY.md`.

## B. Plugin audit (repos, no Revit)
1. Latest live scores in `runs/` and COORDINATION Part 2; compare with the targets (95% walls in 10 mm, facade 90/95).
2. What changed since: hub vs S2R commits. Ask: does it change the FIRST build, or only checks/post-fixes?
3. Lessons vs code: every rule in `docs/BUILD-LESSONS.md`, `docs/FACADE-LESSONS.md`, S2R `docs/LESSONS.md` - is it in the build code, or only written down?
4. Check the standing rules in new code (hardcoded names, chords, DirectShapes, writes outside PhaseKeeper).
5. Do corrections count? A hand edit or a recorded decision must survive a re-run and be read by the builders (`facade_decision`, `survey-decisions.json`); check the code path, not the docs.
6. Crash safety: long write loops, many-wall unjoins, `checkpoint` saving on a model that must not be saved.
7. Write the report (project files `audit/YYYY-MM-DD-*.md`, or a doc if asked); rank by score impact; each item: what, evidence (file:line or run), impact, effort, fix. Recommend the first one or two.
8. Where the session has project memory, save the ranked list and the person's pick there so the next session doesn't redo the audit.

## Key past findings
- Scores didn't move because new hub work was checks, while the S2R build was unchanged (e.g. 200 mm single-line rule written down, code still 100 mm centred).
- No live re-score for weeks: always ask for a benchmark re-score before more building.
- Facade builders deleted hand edits on re-run (fixed 1.69.0 EditGuard); corrections now recorded with `facade_decision`.
- The score itself can be wrong (undrawn face counted as error): audit the scorer too.
- COORDINATION.md is ~250 KB: read only the sections you need.

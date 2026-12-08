# Claude skills for this project

Six Revit workflow skills, so a Claude session loads only the guide its task needs instead of reading COORDINATION.md
(saves tokens). Each one carries Mihai's standing rules, the targets, the order of work and the key past mistakes,
and points to the repo docs for detail. This folder is the master copy.

| Skill | Use it for |
|---|---|
| `revit-new-survey-model` | Starting a model from survey DWGs (or PDFs) with Survey to Revit |
| `revit-interior-model` | Finishing walls, doors, levels, ceilings, stairs, rooms, unsurveyed floors, sheets after the build |
| `revit-facade-1to1` | A whole facade: keying, plain vs classical, build order, checks, corrections |
| `revit-survey-scoring` | Scoring against the DWGs and reading the score |
| `revit-model-audit` | Auditing a model, or the plugins' progress |
| `revit-classical-details` | Only the detail pieces of a keyed facade: cornices, bands, window surrounds, window families |

Files: `<name>/SKILL.md` (the skill), `manifest.json` (name, description and sha256 of each SKILL.md),
`dist/<name>.skill` (ready-to-upload package), `build.py` (rebuilds manifest + dist), `install-skills.ps1`
(installs for Claude Code on this machine).

## For any Claude that opens this repo: install or update the skills (do this once per session)

Claude can't write skills into an account by itself; the person confirms each one. So:

1. Compare. For each entry in `manifest.json`, look in your own list of available skills.
   - Missing: the skill is not installed.
   - Present but its description differs from the manifest, or (if you can read the installed SKILL.md) its
     sha256 differs: the installed copy is out of date.
   - All present and current: say nothing and carry on.
2. Offer what is missing or out of date, without being asked, in one go:
   - **claude.ai chat, Cowork or Claude Code with the `propose_skills` tool:** read the repo's `SKILL.md` and
     propose it (kind `new` for a missing one, kind `improvement` with `target` = name for an out-of-date one;
     name = folder name, description = the manifest description, skillMd = the file text). At most 3 per call:
     if more, call again after the person answers. If the tool answers `rate_limited`, wait and try later; tell
     the person in one line.
   - **Claude Code on the person's machine, no `propose_skills`:** run `skills/install-skills.ps1` (copies to
     `~/.claude/skills/`, only what changed). Say which skills it installed.
   - **Neither:** tell the person in one line which skills are new or changed and that they can upload
     `skills/dist/<name>.skill` in claude.ai Settings > Capabilities > Skills.
3. Never report a skill as saved until the person has saved it.

## Changing a skill

- Edit `<name>/SKILL.md` in the same commit as the workflow change it describes, then run
  `python skills/build.py` and commit `manifest.json` and `dist/` with it. That changed sha256 is what tells
  every other Claude to offer the update.
- Keep the description in double quotes in the frontmatter (it contains colons; unquoted it is invalid YAML
  and the upload is refused).
- The skills name only stable core tools and tell Claude to get the live list (`mcp_status`, `tool_groups`,
  `facade_guide`), and that the repo docs win where they differ, so new tools don't break them.

# Claude skills for this project

Six workflow skills, so a Claude session loads only the guide its task needs instead of reading COORDINATION.md
(saves tokens). Each one carries Mihai's standing rules, the targets, the order of work and the key past mistakes,
and points to the repo docs for detail.

| Skill | Use it for |
|---|---|
| `revit-new-survey-model` | Starting a model from survey DWGs with Survey to Revit |
| `revit-interior-model` | Finishing walls, doors, rooms, ceilings, stairs, floors, sheets after the build |
| `revit-facade-1to1` | Facade detail work and corrections |
| `revit-classical-details` | Only the classical details: cornices, bands, window surrounds, window families |
| `revit-survey-scoring` | Scoring against the DWGs and reading the score |
| `revit-model-audit` | Auditing a model, or the plugins' progress |

## Install on a Claude account (for the Claude on that account)

Claude can't save skills into an account by writing files. Do this:

1. **Claude.ai chat or Cowork:** for each folder here, read its `SKILL.md` and offer it to the person with the
   `propose_skills` tool (kind `new`, name = folder name, description = the frontmatter line, skillMd = the file).
   The person presses Save on each card. Max 3 per call. If the tool isn't there, the person can upload
   each folder as a zip in claude.ai Settings > Capabilities > Skills.
2. **Claude Code on the person's machine:** copy each folder to `~/.claude/skills/<name>/` (personal) or to
   `.claude/skills/<name>/` in a repo. Example (PowerShell, from this repo):
   `Copy-Item -Recurse skills\revit-* $HOME\.claude\skills\`

## Keeping them current

- The skills name only the stable core tools and tell Claude to get the live list (`mcp_status`, `tool_groups`,
  `facade_guide`), and that the repo docs win where they differ. So new tools don't break them.
- When a workflow changes, update the `SKILL.md` here in the same commit as the change, and re-offer it on each
  account (`propose_skills` kind `improvement`, only the changed lines). This folder is the master copy.

"""Rebuild skills/manifest.json and skills/dist/*.skill from the skill folders.

Run after changing any SKILL.md:  python skills/build.py
manifest.json lets any Claude see which skills exist and whether its installed copy is current
(compare the sha256 of the SKILL.md text). dist/<name>.skill is the ready-to-upload package
(a zip of the folder) for claude.ai Settings > Capabilities > Skills.
"""
import hashlib, json, re, zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
DIST = ROOT / "dist"
DIST.mkdir(exist_ok=True)
skills = []
for folder in sorted(p for p in ROOT.iterdir() if (p / "SKILL.md").is_file()):
    text = (folder / "SKILL.md").read_text(encoding="utf-8")
    m = re.match(r"---\n(.*?)\n---", text, re.S)
    front = dict(re.findall(r"^(\w+):\s*(.*)$", m.group(1), re.M)) if m else {}
    desc = front.get("description", "").strip().strip('"')
    pkg = DIST / f"{folder.name}.skill"
    with zipfile.ZipFile(pkg, "w", zipfile.ZIP_DEFLATED) as z:
        for f in sorted(folder.rglob("*")):
            if f.is_file() and "evals" not in f.relative_to(folder).parts:
                # fixed timestamp so the package only changes when the content does
                info = zipfile.ZipInfo(f"{folder.name}/{f.relative_to(folder).as_posix()}", (2026, 1, 1, 0, 0, 0))
                info.compress_type = zipfile.ZIP_DEFLATED
                z.writestr(info, f.read_bytes())
    skills.append({
        "name": folder.name,
        "description": desc,
        "skill_md": f"skills/{folder.name}/SKILL.md",
        "package": f"skills/dist/{folder.name}.skill",
        "sha256": hashlib.sha256(text.encode("utf-8")).hexdigest(),
    })
(ROOT / "manifest.json").write_text(json.dumps({"skills": skills}, indent=2) + "\n", encoding="utf-8")
print("\n".join(f"{s['name']}  {s['sha256'][:12]}" for s in skills))

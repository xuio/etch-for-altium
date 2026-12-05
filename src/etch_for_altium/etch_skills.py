"""``etch skills install``: the agent skills shipped inside the package (``skills/<name>/SKILL.md``).

``etch mcp install`` installs them too (default on, ``--no-skills`` to skip): for Claude Code next to the
``.mcp.json`` it writes (``<project>/.claude/skills``). ``etch skills install --dir PATH`` copies them
anywhere. Installing is idempotent: a matching file is left alone, a differing one is skipped unless ``--force``.
Each install records the sha256 of every SKILL.md it wrote or found current in ``<dir>/.etch-skills.json``;
``etch skills uninstall`` (and the Windows uninstaller) removes only skill folders whose single SKILL.md still has a
recorded or the shipped content, so an edited skill or anything else in the folder is never deleted.
"""
from __future__ import annotations

import hashlib
import json
import shutil
from pathlib import Path
from typing import Any, Callable

SKILLS_ROOT = Path(__file__).resolve().parent / "skills"
#: The shipped skills, in the order the README lists them.
SKILL_NAMES = ("etch-core", "etch-library", "etch-model-alignment", "etch-review")
#: Per-folder record of what install put there (name -> list of SKILL.md sha256).
MANIFEST = ".etch-skills.json"


def _digest(text: str) -> str:
    return hashlib.sha256(text.encode("utf-8")).hexdigest()


def _read_manifest(directory: Path) -> dict[str, list[str]]:
    path = directory / MANIFEST
    try:
        data = json.loads(path.read_text(encoding="utf-8")) if path.is_file() and not path.is_symlink() else {}
    except (OSError, ValueError):
        return {}
    skills = data.get("skills") if isinstance(data, dict) else None
    return {name: [h for h in hashes if isinstance(h, str)] for name, hashes in (skills or {}).items()
            if name in SKILL_NAMES and isinstance(hashes, list)}


def _write_manifest(directory: Path, skills: dict[str, list[str]]) -> None:
    path = directory / MANIFEST
    if path.is_symlink():
        return
    if not skills:
        path.unlink(missing_ok=True)
        return
    path.write_text(json.dumps({"schema": "org.etch.skills-manifest/1", "skills": dict(sorted(skills.items()))},
                               indent=2) + "\n", encoding="utf-8")


def skill_files() -> dict[str, Path]:
    """name -> packaged SKILL.md; raises when the package was installed without its skills."""
    files = {name: SKILLS_ROOT / name / "SKILL.md" for name in SKILL_NAMES}
    missing = [name for name, path in files.items() if not path.is_file()]
    if missing:
        raise FileNotFoundError(f"packaged skills missing: {', '.join(missing)} (expected under {SKILLS_ROOT})")
    return files


def install(directory: Path, *, force: bool = False, log: Callable[[str], None] = print) -> dict[str, Any]:
    """Copy every shipped skill to ``directory/<name>/SKILL.md``; returns what changed.

    A SKILL.md that differs from the shipped one (for example edited by the user) is skipped with a warning
    unless ``force``; forcing keeps the old file as ``SKILL.md.bak``. Symlinked skill folders or files are
    refused, so an install never writes through a link to somewhere else.
    """
    directory = directory.expanduser()
    written, unchanged, skipped, refused = [], [], [], []
    for name, source in skill_files().items():
        folder = directory / name
        target = folder / "SKILL.md"
        if folder.is_symlink() or target.is_symlink():
            refused.append(name)
            log(f"refused {folder}: symlinked skill folder or SKILL.md (remove the link to install)")
            continue
        text = source.read_text(encoding="utf-8")
        if target.is_file():
            current = target.read_text(encoding="utf-8")
            if current == text:
                unchanged.append(name)
                continue
            if not force:
                skipped.append(name)
                log(f"skipped {target}: it differs from the shipped skill (edited?); --force replaces it, keeping SKILL.md.bak")
                continue
            target.with_name("SKILL.md.bak").write_text(current, encoding="utf-8")
        folder.mkdir(parents=True, exist_ok=True)
        target.write_text(text, encoding="utf-8")
        written.append(name)
    if written or unchanged:
        manifest = _read_manifest(directory)
        for name in (*written, *unchanged):
            digest = _digest(skill_files()[name].read_text(encoding="utf-8"))
            manifest[name] = sorted({*manifest.get(name, []), digest})
        _write_manifest(directory, manifest)
    log(f"skills in {directory}: {len(written)} written, {len(unchanged)} already current"
        + (f", {len(skipped)} skipped (differ)" if skipped else "") + (f", {len(refused)} refused (symlink)" if refused else ""))
    return {"directory": str(directory), "written": written, "unchanged": unchanged, "skipped": skipped, "refused": refused}


def uninstall(directory: Path, *, log: Callable[[str], None] = print) -> dict[str, Any]:
    """Remove the shipped skills from ``directory``: a ``<name>`` folder goes only when it is a real folder holding
    nothing but a SKILL.md whose content is the shipped one or one recorded in the manifest. Everything else stays."""
    directory = directory.expanduser()
    manifest = _read_manifest(directory)
    removed, kept = [], []
    for name in SKILL_NAMES:
        folder = directory / name
        target = folder / "SKILL.md"
        if not folder.exists() and not folder.is_symlink():
            continue
        try:
            shipped = _digest((SKILLS_ROOT / name / "SKILL.md").read_text(encoding="utf-8"))
        except OSError:
            shipped = None
        ok = (not folder.is_symlink() and folder.is_dir() and not target.is_symlink() and target.is_file()
              and [entry.name for entry in folder.iterdir()] == ["SKILL.md"]
              and _digest(target.read_text(encoding="utf-8")) in {*manifest.get(name, []), shipped})
        if not ok:
            kept.append(name)
            log(f"kept {folder}: edited, linked or holds other files")
            continue
        shutil.rmtree(folder)
        manifest.pop(name, None)
        removed.append(name)
    _write_manifest(directory, {name: hashes for name, hashes in manifest.items() if name in kept})
    log(f"skills in {directory}: {len(removed)} removed" + (f", {len(kept)} kept" if kept else ""))
    return {"directory": str(directory), "removed": removed, "kept": kept}


def default_directory(client: str, config_path: Path) -> Path | None:
    """Where ``etch mcp install`` puts the skills for a client, or None when it has no skills folder."""
    if client == "claude-code":
        return config_path.parent / ".claude" / "skills"
    return None


def add_arguments(sub: Any) -> None:
    skills_p = sub.add_parser("skills", help="Install the etch agent skills (core, library, 3D model alignment, review)")
    skills_sub = skills_p.add_subparsers(dest="skills_command", required=True)
    install_p = skills_sub.add_parser("install", help="Copy the skills into a folder (one <name>/SKILL.md each)")
    install_p.add_argument("--dir", required=True, help="target folder, e.g. ~/.claude/skills or <project>/.claude/skills")
    install_p.add_argument("--force", action="store_true", help="replace skills that differ from the shipped ones (old file kept as SKILL.md.bak)")
    install_p.add_argument("--json", action="store_true")
    remove_p = skills_sub.add_parser("uninstall", help="Remove the unchanged shipped skills from a folder (edited ones stay)")
    remove_p.add_argument("--dir", required=True, help="the folder `etch skills install --dir` used")
    remove_p.add_argument("--json", action="store_true")


def run(args: Any, *, log: Callable[[str], None] = print) -> dict[str, Any]:
    if getattr(args, "skills_command", "install") == "uninstall":
        return uninstall(Path(args.dir), log=log)
    return install(Path(args.dir), force=bool(getattr(args, "force", False)), log=log)

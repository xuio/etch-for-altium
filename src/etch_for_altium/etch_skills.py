"""``etch skills install``: the agent skills shipped inside the package (``skills/<name>/SKILL.md``).

``etch mcp install`` installs them too (default on, ``--no-skills`` to skip): for Claude Code next to the
``.mcp.json`` it writes (``<project>/.claude/skills``). ``etch skills install --dir PATH`` copies them
anywhere. Installing is idempotent: a matching file is left alone, a differing one is skipped unless ``--force``.
"""
from __future__ import annotations

from pathlib import Path
from typing import Any, Callable

SKILLS_ROOT = Path(__file__).resolve().parent / "skills"
#: The shipped skills, in the order the README lists them.
SKILL_NAMES = ("etch-core", "etch-library", "etch-model-alignment", "etch-review")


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
    log(f"skills in {directory}: {len(written)} written, {len(unchanged)} already current"
        + (f", {len(skipped)} skipped (differ)" if skipped else "") + (f", {len(refused)} refused (symlink)" if refused else ""))
    return {"directory": str(directory), "written": written, "unchanged": unchanged, "skipped": skipped, "refused": refused}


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


def run(args: Any, *, log: Callable[[str], None] = print) -> dict[str, Any]:
    return install(Path(args.dir), force=bool(getattr(args, "force", False)), log=log)

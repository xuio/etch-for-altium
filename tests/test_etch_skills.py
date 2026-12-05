"""The four agent skills shipped in the package and their installers (etch skills install, etch mcp install)."""
from __future__ import annotations

import argparse
import json
import re
import shlex
import tomllib
from pathlib import Path

import pytest

from etch_for_altium import etch_cli, etch_mcp_config, etch_skills

ROOT = Path(__file__).resolve().parents[1]


def _frontmatter(text: str) -> dict[str, str]:
    match = re.match(r"---\n(.*?)\n---\n", text, re.S)
    assert match, "SKILL.md must start with YAML frontmatter"
    return dict(line.split(": ", 1) for line in match.group(1).splitlines())


def test_four_skills_ship_with_frontmatter_matching_their_folder():
    files = etch_skills.skill_files()
    assert tuple(files) == ("etch-core", "etch-library", "etch-model-alignment", "etch-review")
    for name, path in files.items():
        meta = _frontmatter(path.read_text(encoding="utf-8"))
        assert meta["name"] == name
        assert 40 <= len(meta["description"]) <= 1024


def test_skills_are_short_public_and_use_host_vocabulary():
    banned = re.compile(r"(?i)\brigs?\b|\blanes?\b|/Us" r"ers/|C:\\Us" r"ers\\|bal" r"dower|sm" r"ip|scratchpad")
    for name, path in etch_skills.skill_files().items():
        text = path.read_text(encoding="utf-8")
        assert len(text.splitlines()) <= 80, name
        assert not banned.search(text), (name, banned.search(text).group(0))


def test_core_skill_covers_status_and_export_on_save():
    text = etch_skills.skill_files()["etch-core"].read_text(encoding="utf-8")
    assert "etch status" in text and "Sync to etch" in text and "stale" in text


def test_skills_are_package_data():
    data = tomllib.loads((ROOT / "pyproject.toml").read_text(encoding="utf-8"))
    assert "skills/*/SKILL.md" in data["tool"]["setuptools"]["package-data"]["etch_for_altium"]


def test_install_is_idempotent(tmp_path):
    first = etch_skills.install(tmp_path / "skills", log=lambda line: None)
    assert first["written"] == list(etch_skills.SKILL_NAMES)
    assert (tmp_path / "skills" / "etch-review" / "SKILL.md").read_text(encoding="utf-8") == \
        etch_skills.skill_files()["etch-review"].read_text(encoding="utf-8")
    second = etch_skills.install(tmp_path / "skills", log=lambda line: None)
    assert second["written"] == [] and second["unchanged"] == list(etch_skills.SKILL_NAMES)


def test_cli_skills_install_dir(tmp_path, capsys):
    assert etch_cli.main(["skills", "install", "--dir", str(tmp_path / "anywhere"), "--json"]) == 0
    result = json.loads(capsys.readouterr().out)
    assert len(result["written"]) == 4
    assert sorted(path.name for path in (tmp_path / "anywhere").iterdir()) == sorted([*etch_skills.SKILL_NAMES, etch_skills.MANIFEST])


def test_cli_skills_install_requires_dir():
    with pytest.raises(SystemExit):
        etch_cli.main(["skills", "install"])


@pytest.fixture
def no_installed_package(monkeypatch):
    monkeypatch.setattr(etch_mcp_config, "_installed", lambda src: False)


def test_mcp_install_also_installs_skills_by_default(tmp_path, no_installed_package):
    assert etch_cli.main(["mcp", "install", "--client", "claude-code", "--project", str(tmp_path), "--yes"]) == 0
    assert "etch" in json.loads((tmp_path / ".mcp.json").read_text())["mcpServers"]
    for name in etch_skills.SKILL_NAMES:
        assert (tmp_path / ".claude" / "skills" / name / "SKILL.md").is_file()


def test_mcp_install_no_skills_opts_out(tmp_path, no_installed_package):
    assert etch_cli.main(["mcp", "install", "--client", "claude-code", "--project", str(tmp_path), "--yes",
                          "--no-skills"]) == 0
    assert (tmp_path / ".mcp.json").is_file()
    assert not (tmp_path / ".claude").exists()


def test_mcp_install_declined_writes_no_skills(tmp_path, no_installed_package, monkeypatch):
    monkeypatch.setattr(etch_cli, "_ask", lambda prompt: "n")
    assert etch_cli.main(["mcp", "install", "--client", "claude-code", "--project", str(tmp_path)]) == 0
    assert not (tmp_path / ".mcp.json").exists() and not (tmp_path / ".claude").exists()


def test_desktop_client_gets_a_hint_not_a_guessed_folder(tmp_path, no_installed_package, capsys):
    path = tmp_path / "claude_desktop_config.json"
    assert etch_cli.main(["mcp", "install", "--client", "claude-desktop", "--path", str(path), "--yes"]) == 0
    assert "etch skills install --dir" in capsys.readouterr().out
    assert sorted(p.name for p in tmp_path.iterdir()) == ["claude_desktop_config.json"]


def test_edited_skill_is_skipped_unless_forced_and_backed_up(tmp_path):
    etch_skills.install(tmp_path, log=lambda line: None)
    edited = tmp_path / "etch-core" / "SKILL.md"
    edited.write_text("my notes\n", encoding="utf-8")
    logs = []
    result = etch_skills.install(tmp_path, log=logs.append)
    assert result["skipped"] == ["etch-core"] and edited.read_text(encoding="utf-8") == "my notes\n"
    assert any("--force" in line for line in logs)
    forced = etch_skills.install(tmp_path, force=True, log=lambda line: None)
    assert forced["written"] == ["etch-core"]
    assert (tmp_path / "etch-core" / "SKILL.md.bak").read_text(encoding="utf-8") == "my notes\n"
    assert edited.read_text(encoding="utf-8") == etch_skills.skill_files()["etch-core"].read_text(encoding="utf-8")


def test_symlinked_skill_folder_or_file_is_refused(tmp_path):
    elsewhere = tmp_path / "elsewhere"
    elsewhere.mkdir()
    target = tmp_path / "skills"
    target.mkdir()
    (target / "etch-core").symlink_to(elsewhere, target_is_directory=True)
    (target / "etch-review").mkdir()
    (target / "etch-review" / "SKILL.md").symlink_to(elsewhere / "review.md")
    result = etch_skills.install(target, force=True, log=lambda line: None)
    assert sorted(result["refused"]) == ["etch-core", "etch-review"]
    assert list(elsewhere.iterdir()) == []


def test_cli_skills_install_force_flag(tmp_path, capsys):
    assert etch_cli.main(["skills", "install", "--dir", str(tmp_path), "--force", "--json"]) == 0
    assert len(json.loads(capsys.readouterr().out)["written"]) == 4


#: Marker for a line that shows something other than a parseable `etch` command (a firewall rule name, the
#: standalone .NET tool, a diagram): put ``etch-cli:skip (<reason>)`` on the line (``<!-- ... -->`` in prose,
#: ``# ...`` in a code block), or ``<!-- etch-cli:skip-block (<reason>) -->`` on the line before a code fence.
SKIP, SKIP_BLOCK = "etch-cli:skip", "etch-cli:skip-block"
#: Exported docs another session rewrites in parallel; remove the entry once it lands.
PENDING: dict[str, str] = {}


def _documented_commands(text: str) -> list[tuple[str, bool]]:
    """Every `etch ...` command a document shows, normalised for parsing, and whether it is a full code-block line
    (must parse completely) or an inline mention (verb and flags must exist). Marked lines are left out."""
    commands = []
    in_block = skip_block = False
    previous = pending = ""
    for line in text.splitlines():
        if in_block and line.rstrip().endswith(("\\", "`")) and not line.lstrip().startswith("```"):
            pending += line.rstrip()[:-1] + " "                 # shell / PowerShell line continuation
            continue
        line, pending = pending + line.strip() if pending else line, ""
        if line.lstrip().startswith("```"):                   # fences inside list items are indented
            in_block = not in_block
            skip_block = in_block and SKIP_BLOCK in previous
            previous = line
            continue
        previous = line if line.strip() else previous
        if skip_block or SKIP in line:
            continue
        candidates = [line.strip()] if in_block else re.findall(r"`((?:\$ |uv run )?etch [^`]+)`", line)
        for candidate in candidates:
            candidate = candidate.split("  #", 1)[0].split(" # ", 1)[0].strip().rstrip("\\").strip()
            candidate = re.sub(r"^(?:\$ |uv run )", "", candidate)              # shell prompt / uv run prefix
            if not candidate.startswith("etch "):
                continue
            candidate = re.sub(r"\[[^\]]*\]", "", candidate)                   # optional parts
            first: list[str] = []
            for alternative in candidate.split(" | "):                      # each `a | b` alternative
                words = alternative.split(" / ", 1)[0].split()
                if words and words[0] == "etch":
                    first = words = words[1:]
                elif words and words[0].startswith("--"):                 # `... --net N | --pin P`: swap the option
                    options = [i for i, word in enumerate(first) if word.startswith("--")]
                    words = first[:options[0] if options else len(first)] + words
                else:                                                     # `dialog status | dismiss`: swap the subverb
                    words = first[:-1] + words
                tokens = [token.split("|", 1)[0] for token in words if token not in ("...", "...)")]
                if tokens:
                    commands.append((" ".join(tokens), in_block))
    return commands


def _subparsers(parser: argparse.ArgumentParser) -> dict[str, argparse.ArgumentParser]:
    found = [action for action in parser._actions if isinstance(action, argparse._SubParsersAction)]
    return dict(found[0].choices) if found else {}


def _inline_failure(parser: argparse.ArgumentParser, tokens: list[str]) -> str | None:
    """An inline mention: global flags, then the verb (and nested verbs), then flags of the innermost parser."""
    current, rest = parser, list(tokens)
    while rest and rest[0].startswith("--"):                 # `etch --help`, `etch --instance NAME ...`
        flag = rest.pop(0).split("=", 1)[0]
        if flag not in parser._option_string_actions:
            return f"unknown global flag {flag}"
        if parser._option_string_actions[flag].nargs != 0 and rest and not rest[0].startswith("-"):
            rest.pop(0)
    if not rest:
        return None
    if rest[0] not in _subparsers(parser):
        return "unknown verb"
    while rest and rest[0] in _subparsers(current):
        current = _subparsers(current)[rest.pop(0)]
    unknown = [flag for flag in rest if flag.startswith("--") and flag.split("=", 1)[0] not in current._option_string_actions]
    return f"unknown flag {unknown[0]}" if unknown else None


def _documents() -> dict[str, Path]:
    """README, the exported docs/*.md and the shipped skills."""
    from importlib.util import module_from_spec, spec_from_file_location
    gate = ROOT / "scripts" / "export_leak_report.py"
    if gate.is_file():                       # monorepo: only the docs the export ships
        spec = spec_from_file_location("export_leak_report", gate)
        report = module_from_spec(spec)
        spec.loader.exec_module(report)
        manifest = report.load_manifest()
        public = lambda name: report.is_public(name, manifest)  # noqa: E731
    else:                                    # the public repository: every doc in it is shipped
        public = lambda name: True  # noqa: E731
    docs = {"README.md": ROOT / "README.md"}
    docs |= {f"docs/{p.name}": p for p in sorted((ROOT / "docs").glob("*.md"))
             if public(f"docs/{p.name}") and f"docs/{p.name}" not in PENDING}
    docs |= {f"skill {name}": path for name, path in etch_skills.skill_files().items()}
    return docs


def test_every_etch_command_in_the_docs_and_skills_parses(capsys):
    parser = etch_cli.build_parser()
    seen, failures = 0, []
    for name, path in _documents().items():
        for command, full in _documented_commands(path.read_text(encoding="utf-8")):
            seen += 1
            tokens = shlex.split(command)
            if full:
                try:
                    parser.parse_args(tokens)
                except (SystemExit, argparse.ArgumentError) as error:
                    failures.append(f"{name}: `etch {command}`: {error}")
                continue
            if (problem := _inline_failure(parser, tokens)) is not None:
                failures.append(f"{name}: `etch {command}`: {problem}")
    capsys.readouterr()
    assert not failures, "\n".join(failures)
    assert seen >= 250


def test_doc_check_catches_a_wrong_flag_and_honours_markers():
    parser = etch_cli.build_parser()
    commands = _documented_commands("`etch skills install --nope`\n`etch Altium API (host-only)` <!-- etch-cli:skip (rule) -->\n"
                                    "<!-- etch-cli:skip-block (diagram) -->\n```\netch mcad export <PrjPcb> -> x\n```\n")
    assert commands == [("skills install --nope", False)]
    assert _documented_commands("`etch dialog status | dismiss`\n```\netch show B.PcbDoc --net GND | --pin U1.5\n"
                                "etch ops serve `\n  --ops-config c.json\n```\n") == [
        ("dialog status", False), ("dialog dismiss", False), ("show B.PcbDoc --net GND", True),
        ("show B.PcbDoc --pin U1.5", True), ("ops serve --ops-config c.json", True)]
    assert _inline_failure(parser, shlex.split(commands[0][0])) == "unknown flag --nope"
    assert _inline_failure(parser, ["--help"]) is None and _inline_failure(parser, ["skills", "install", "--dir"]) is None

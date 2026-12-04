"""The Claude Code plugin manifest (.claude-plugin/) parses and points at the packaged skills and etch-mcp.

Schema: https://code.claude.com/docs/en/plugins-reference and
https://code.claude.com/docs/en/plugins/marketplace-reference.md (component paths start with "./" and resolve
inside the plugin root; the marketplace root is this directory).
"""
import json
import tomllib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / ".claude-plugin" / "plugin.json"
MARKETPLACE = ROOT / ".claude-plugin" / "marketplace.json"


def _inside(path: str) -> Path:
    assert path.startswith("./"), path
    assert ".." not in Path(path).parts, path
    resolved = (ROOT / path).resolve()
    assert resolved == ROOT or ROOT in resolved.parents, path
    return resolved


def test_plugin_manifest_parses_and_its_skill_paths_exist():
    manifest = json.loads(PLUGIN.read_text(encoding="utf-8"))
    assert manifest["name"] == "etch"
    skills = manifest["skills"]
    skills = [skills] if isinstance(skills, str) else skills
    found = set()
    for entry in skills:
        directory = _inside(entry)
        assert directory.is_dir(), entry
        found |= {p.parent.name for p in directory.glob("*/SKILL.md")}
    assert {"etch-core", "etch-library", "etch-model-alignment", "etch-review"} <= found


def test_plugin_mcp_server_is_the_etch_mcp_console_script():
    manifest = json.loads(PLUGIN.read_text(encoding="utf-8"))
    scripts = tomllib.loads((ROOT / "pyproject.toml").read_text(encoding="utf-8"))["project"]["scripts"]
    server = manifest["mcpServers"]["etch"]
    assert server["command"] in scripts
    assert scripts[server["command"]] == "etch_for_altium.mcp_server:main"


def test_plugin_version_matches_the_package():
    manifest = json.loads(PLUGIN.read_text(encoding="utf-8"))
    project = tomllib.loads((ROOT / "pyproject.toml").read_text(encoding="utf-8"))["project"]
    assert manifest["version"] == project["version"]


def test_marketplace_lists_the_plugin_at_the_repository_root():
    marketplace = json.loads(MARKETPLACE.read_text(encoding="utf-8"))
    assert marketplace["name"] and marketplace["owner"]["name"]
    (entry,) = marketplace["plugins"]
    assert entry["name"] == json.loads(PLUGIN.read_text(encoding="utf-8"))["name"]
    assert _inside(entry["source"]) == ROOT

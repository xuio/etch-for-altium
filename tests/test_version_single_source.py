"""etch has one version: the ``version`` line of pyproject.toml.

The .NET assemblies read it through ``native/managed-plugin/src/Directory.Build.props``; the files below
cannot read it, so this test pins them to it. Bump the version in pyproject.toml and in these copies together.
"""

import json
import re
from pathlib import Path

import etch_for_altium

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"


def _pyproject_version() -> str:
    found = re.findall(r'(?m)^version\s*=\s*"([0-9]+\.[0-9]+\.[0-9]+)"', (ROOT / "pyproject.toml").read_text(encoding="utf-8"))
    assert len(found) == 1, "pyproject.toml must have exactly one top-level version line (Directory.Build.props reads it)"
    return found[0]


def test_the_copies_match_pyproject():
    version = _pyproject_version()
    assert etch_for_altium.__version__ == version, "src/etch_for_altium/__init__.py"
    assert json.loads((ROOT / ".claude-plugin" / "plugin.json").read_text(encoding="utf-8"))["version"] == version
    ins = (ROOT / "native" / "managed-plugin" / "manifest" / "Etch.Plugin.ins").read_text(encoding="utf-8")
    assert f"Version           = 'Version {version}.0'" in ins, "native/managed-plugin/manifest/Etch.Plugin.ins"
    assert f"## {version}" in (ROOT / "CHANGELOG.md").read_text(encoding="utf-8"), "CHANGELOG.md has no entry"


def test_assemblies_take_the_version_from_directory_build_props():
    props = (SRC / "Directory.Build.props").read_text(encoding="utf-8")
    assert r"..\..\..\pyproject.toml" in props and "<Version>$(EtchVersion)</Version>" in props
    for project in ("Etch.Plugin", "Etch.Worker", "Etch.ProviderData"):
        text = (SRC / project / f"{project}.csproj").read_text(encoding="utf-8")
        assert not re.search(r"<(Version|VersionPrefix|AssemblyVersion|FileVersion)>", text), (
            f"{project}.csproj sets its own version; remove it (Directory.Build.props sets one for all)")


def test_no_hard_coded_plugin_version_is_left():
    host = (SRC / "Etch.Plugin" / "ManagedHttpHost.cs").read_text(encoding="utf-8")
    assert "typeof(OpenApiDocument).Assembly.GetName().Version" in host
    install = (ROOT / "windows" / "install-plugin.ps1").read_text(encoding="utf-8")
    assert "Version=[Diagnostics.FileVersionInfo]::GetVersionInfo($dllSource).FileVersion" in install

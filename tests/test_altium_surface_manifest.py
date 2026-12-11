"""The build-time Altium surface manifest (native/managed-plugin/tools/AltiumSurface, src/AltiumSurface.targets).

The tool's fixture table compiles a fake Altium assembly (and a mutated copy) plus a small etch-shaped compilation in
memory and checks what the manifest records per action; the static checks pin the MSBuild wiring that runs it for
Etch.Plugin and Etch.Worker (and therefore for the overlay build) and embeds Etch.AltiumSurface.json.gz."""
import os
from pathlib import Path
import re
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
TOOL = ROOT / "native/managed-plugin/tools/AltiumSurface/AltiumSurface.csproj"


@pytest.fixture(scope="module")
def selftest():
    if not shutil.which("dotnet"):
        pytest.skip("the Altium surface fixture table requires dotnet")
    with tool_lock(TOOL):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(TOOL), "--configuration", "Release", "--verbosity", "quiet", "--", "selftest"],
            capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    lines = result.stdout.splitlines()
    assert any(line.endswith(" 0 failed") for line in lines), result.stdout + result.stderr
    assert result.returncode == 0, result.stdout + result.stderr
    return {line[5:] for line in lines if line.startswith("PASS ")}


@pytest.mark.parametrize("case", [
    "node keys include the declaring type",
    "same-named methods of two types stay separate (a.one)",
    "struct default constructor is a type, not a ctor item",
    "foreach records GetEnumerator/MoveNext/Current",
    "implicit user-defined conversion is a method item",
    "baked enum member is an enum-name item without value",
    'AltiumEnum.Value<T>("B") is an enum-name item',
    "IsAny/TryValue literals and NameOf string cases are enum-name items",
    "NameOf switch / local switch / is / == cases alone give A, B and C",
    "explicit interface cast is a qi item with IID",
    "Altium const is a const item with value",
    "binding operation is a binding item, not a reflection false positive",
    "[AltiumSurface] annotation becomes the reflect item",
    "constant composite includes the sub-action",
    "non-constant ManagedActions.Execute is cut as composite *",
    "implemented interface records its default members",
    "overlay table entry is its own node",
    "host-handled switch arms are actions",
    "Altium base class and overrides are host items",
    "output is deterministic (json and gz)",
    "gzip has mtime 0 and round-trips",
    "mutated Altium hides exactly the affected actions: a.one,c.const,o.one,s.const,s.lookup,s.names,s.qi",
    "mutation reasons",
    "unaffected actions stay compatible",
    "manifest checks clean against its own Altium (generic indexer included)",
    "unannotated non-constant reflection name fails the build",
    "stale annotation fails the build",
    "catalogue action without an arm fails the build",
    "dispatch arm outside the catalogue fails the build",
    "public build marks overlay-only actions",
])
def test_surface_fixture_case_passed(selftest, case):
    assert case in selftest


@pytest.mark.parametrize("project", ["Etch.Plugin/Etch.Plugin.csproj", "Etch.Worker/Etch.Worker.csproj"])
def test_plugin_and_worker_build_the_manifest(project):
    text = (SRC / project).read_text(encoding="utf-8")
    assert '<Import Project="..\\AltiumSurface.targets" />' in text


def test_worker_compiles_the_annotation_attribute():
    text = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert 'Include="..\\Etch.Plugin\\AltiumSurfaceAttribute.cs"' in text


def test_targets_embed_the_manifest_before_compiling_and_check_parity():
    text = (SRC / "AltiumSurface.targets").read_text(encoding="utf-8")
    assert 'BeforeTargets="CoreCompile"' in text
    assert 'LogicalName="Etch.AltiumSurface.json.gz"' in text
    assert 'AfterTargets="CoreCompile"' in text and "CscCommandLineArgs" in text
    # No NuGet package: the host builds offline, the tool uses the SDK's own Roslyn.
    tool = TOOL.read_text(encoding="utf-8")
    assert "PackageReference" not in tool and "Roslyn" in tool


def test_annotations_name_a_type_and_a_member():
    pattern = re.compile(r'AltiumSurface\(([^)]*)\)')
    found = 0
    for path in (SRC / "Etch.Plugin").glob("*.cs"):
        for args in pattern.findall(path.read_text(encoding="utf-8")):
            if args.startswith('"'):
                found += 1
                assert re.fullmatch(r'"[^"]+", "[^"]+"', args), (path.name, args)
    assert found >= 8

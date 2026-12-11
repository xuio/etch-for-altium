"""Altium enum values are looked up by name at run time (AltiumEnum.cs), never baked into the build.

C# folds an enum member reference into an integer constant at every use site, so a build compiled against one
Altium keeps the old numbers when a later Altium renumbers that enum. The AltiumEnumTests tool runs the exact
AltiumEnum.cs and the ETCH001/ETCH002 analyzer source against fake Altium assemblies compiled in memory (one of
them renumbered, one with a member removed)."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"


@pytest.fixture(scope="module")
def enum_results():
    if not shutil.which("dotnet"):
        pytest.skip("the AltiumEnum table requires dotnet")
    project = ROOT / "native/managed-plugin/tools/AltiumEnumTests/AltiumEnumTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.parametrize("case", [
    # lookup by name, cache, missing member
    "value_by_name", "value_by_runtime_string", "is_and_is_any", "name_of_first_declared_alias",
    "name_of_unknown_value_is_null", "try_value_missing", "missing_member_throws_enum_member_missing",
    "missing_member_found_through_wrappers", "cache_reflects_each_type_once",
    # compiled against one Altium, run against a renumbered one
    "compiled_v1_runs_on_v1", "renumbered_value_resolved_by_name", "renumbered_baked_constant_is_stale",
    "renumbered_name_switch_still_matches", "removed_member_throws_enum_member_missing",
    # a file row written under one numbering, read under another (name next to number)
    "kind_row_written_with_member_name", "renumbered_file_reads_by_name", "renumbered_number_only_file_is_stale",
    "kind_name_wins_over_number", "kind_unknown_name_never_falls_back_to_number", "kind_required_without_name_or_number",
    # the build rule
    "rule_flags_direct_member", "rule_flags_using_static_member", "rule_flags_case_label", "rule_flags_pattern_and_int_cast",
    "rule_flags_default_parameter", "rule_flags_const_field", "rule_flags_constant_cast",
    "rule_allows_name_lookup_nameof_and_runtime_cast",
    # hot loops
    "lookup_cost_bounded",
])
def test_altium_enum_case(enum_results, case):
    assert case in enum_results["passed"], enum_results["failed"]


def test_altium_enum_no_failures(enum_results):
    assert enum_results["failed"] == []


@pytest.mark.parametrize("project", ["Etch.Plugin/Etch.Plugin.csproj", "Etch.Worker/Etch.Worker.csproj"])
def test_plugin_builds_run_the_enum_rule(project):
    """Both Altium-facing builds load the analyzer, so a baked Altium enum member is a build error (ETCH001)."""
    text = (SRC / project).read_text(encoding="utf-8")
    reference = re.search(r'<ProjectReference Include="\.\.\\Etch\.Analyzers\\Etch\.Analyzers\.csproj"([^>]*)/>', text)
    assert reference, project
    assert 'OutputItemType="Analyzer"' in reference.group(1) and 'ReferenceOutputAssembly="false"' in reference.group(1)


def test_worker_compiles_the_lookup():
    text = (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    assert '<Compile Include="..\\Etch.Plugin\\AltiumEnum.cs" Link="AltiumEnum.cs" />' in text


def test_analyzer_needs_no_package():
    """The host builds offline: the analyzer compiles against the Roslyn inside the SDK, not a NuGet package."""
    text = (SRC / "Etch.Analyzers/Etch.Analyzers.csproj").read_text(encoding="utf-8")
    assert "PackageReference" not in text
    assert "$(RoslynTargetsPath)" in text and 'TreatAsLocalProperty="EnableWindowsTargeting"' in text


def test_no_enum_rule_suppressed_in_plugin_sources():
    offenders = sorted(str(path.relative_to(SRC)) for path in SRC.rglob("*.cs")
                       if re.search(r"#pragma\s+warning\s+disable\s+[^\n]*ETCH00[12]|SuppressMessage\([^)]*ETCH00[12]", path.read_text(encoding="utf-8", errors="replace")))
    assert offenders == []


@pytest.mark.parametrize("path", ["Etch.Plugin/MainThreadDispatcher.cs", "Etch.Worker/WorkerEntry.cs"])
def test_missing_enum_member_fails_as_surface_incompatible(path):
    """A job that reaches a member the running Altium lacks fails with 409 ALTIUM_SURFACE_INCOMPATIBLE and the
    probe's reason shape, not with a generic ALTIUM_OPERATION_FAILED."""
    text = (SRC / path).read_text(encoding="utf-8")
    assert "AltiumEnum.FindMissing(ex)" in text and "AltiumEnumMemberMissingException.Code" in text

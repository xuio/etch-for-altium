"""DET-BUILD1: the same source built with the same arguments gives the same Etch.Plugin.dll / Etch.Worker.dll bytes,
so a recorded dll hash proves which code an instance runs. scripts/check_deterministic_build.sh proves it with two real
builds; this test keeps the inputs that broke it out of the build files."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native" / "managed-plugin" / "src"


def _build_files() -> dict[str, str]:
    files = [SRC / "Directory.Build.props", *SRC.glob("*.targets"), *SRC.glob("*/*.csproj")]
    return {str(path.relative_to(ROOT)): path.read_text("utf-8") for path in files}


def test_no_wall_clock_reaches_the_assembly() -> None:
    for name, text in _build_files().items():
        assert not re.search(r"DateTime\]::(Utc)?Now|DateTimeOffset\]::(Utc)?Now", text), name
    targets = (SRC / "BuildIdentity.targets").read_text("utf-8")
    assert "<EtchBuildTimeUtc Condition=\"'$(EtchBuildTimeUtc)' == ''\">unknown</EtchBuildTimeUtc>" in targets


def test_compile_is_deterministic_and_path_independent() -> None:
    props = (SRC / "Directory.Build.props").read_text("utf-8")
    assert "<Deterministic>true</Deterministic>" in props
    assert "<EnableSourceLink>false</EnableSourceLink>" in props
    assert "<PathMap Condition=\"'$(PathMap)' == ''\">$(EtchTreeRoot)=/_/etch/</PathMap>" in props
    for name, text in _build_files().items():
        assert "<Deterministic>false" not in text, name


def test_check_script_compares_two_builds() -> None:
    script = (ROOT / "scripts" / "check_deterministic_build.sh").read_text("utf-8")
    assert "Etch.Plugin.dll" in script and "Etch.Worker.dll" in script and "DET_BUILD" in script


def test_sdk_generated_sources_are_written_with_lf() -> None:
    """DET-BUILD5: AssemblyInfo.cs / .AssemblyAttributes.cs carry the host newline; their PDB checksums fed the MVID.
    Every Compile item under obj/ is rewritten with LF before CoreCompile."""
    lf = (SRC / "EtchLfFile.targets").read_text("utf-8")
    assert '<Target Name="EtchGeneratedSourcesLf" BeforeTargets="CoreCompile">' in lf
    assert '<EtchNormalizeLf Files="@(Compile)"' in lf and "IntermediateOutputPath" in lf
    for name in ("NativeBuildStamp.targets", "EtchReOverlay.targets"):
        assert '<Import Project="EtchLfFile.targets"' in (SRC / name).read_text("utf-8")

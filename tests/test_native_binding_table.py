import json
import os
import re
from pathlib import Path
import shutil
import subprocess

import pytest
from dotnet_build_lock import tool_lock


ROOT = Path(__file__).resolve().parents[1]


def test_native_bindings_are_exact_build_keyed_and_helper_fields_are_unique() -> None:
    table = json.loads((ROOT / "config/native-bindings.json").read_text())
    versions = [build["altium_version"] for build in table["builds"].values()]
    assert len(versions) == len(set(versions)), "the running Altium version must select exactly one build"
    for key, build in table["builds"].items():
        assert all(part.isdigit() for part in build["altium_version"].split(".")) and build["altium_version"].count(".") == 3
        assert key.startswith("sha256:") and len(key) == 71
        for operation, binding in build["operations"].items():
            assert binding["module"] in build["modules"], operation
            if not binding["known_good_builds"]:
                assert operation in {"variant.annotation_record.add", "routing.options.read"} and binding["research_only"], operation
                assert binding["live_proof"].startswith("unverified"), operation
            else:
                assert key in binding["known_good_builds"], operation
            assert binding["class"] in table["stability_classes"], operation
            assert binding["calling_convention"], operation
            assert "string_marshalling" in binding, operation
            assert "interface_marshalling" in binding, operation
        helper = build["operations"]["si.ibis.implementation_read"]
        assert helper["class"] == "S3"
        methods = helper["resolution"]["methods"]
        assert {row["result_field"] for row in methods} == {
            "model_name", "description", "data_file_location",
            "use_component_library", "drive_strength",
        }
        assert len({row["disp_id"] for row in methods}) == len(methods)


POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def test_every_binding_is_classified_and_fixed_layouts_are_optional_re() -> None:
    table = json.loads((ROOT / "config/native-bindings.json").read_text())
    for build in table["builds"].values():
        for operation, binding in build["operations"].items():
            assert binding["classification"] in {"CORE", "OPTIONAL-RE"}, operation
            if binding["class"] in {"S4", "S5"}:
                assert binding["classification"] == "OPTIONAL-RE", operation
            for name in binding.get("required_modules", []):
                assert name in build["modules"], operation


def test_core_resolver_has_no_re_constructs_and_reaches_the_overlay_only_through_the_seam() -> None:
    core = (POC / "NativeBindings.cs").read_text()
    for construct in ("Marshal.", "NativeLibrary.", "GetDelegateForFunctionPointer", "BindingFlags.NonPublic"):
        assert construct not in core, construct
    assert "OptionalResolver => ReOverlay.Current?.NativeResolver;" in core
    assert "MergeOverlayOperations(builds[0].Name, moduleHashes, operations);" in core
    assert '"OPTIONAL_RE_NOT_IN_BUILD"' in core
    seam = (POC / "ReOverlay.cs").read_text()
    assert "static partial void Register(ref IReOverlay? overlay);" in seam
    for path in POC.rglob("*.cs"):
        if not {"bin", "obj"} & set(path.parts):
            assert not re.search(r"\bOptionalNativeResolver\b|class EtchReOverlay|new EtchReOverlay", path.read_text()), path


def test_public_table_has_no_optional_re_entries() -> None:
    table = json.loads((ROOT / "config/native-bindings.json").read_text())
    for build in table["builds"].values():
        assert not [name for name, binding in build["operations"].items() if binding["classification"] == "OPTIONAL-RE"]


def test_overlay_is_discovered_above_the_tree_by_both_assemblies() -> None:
    targets = (ROOT / "native/managed-plugin/src/EtchReOverlay.targets").read_text()
    assert "GetPathOfFileAbove" not in targets and "$(_EtchTreeParent)\\etch-overlay.props" in targets
    assert "'$(EtchReOverlayDiscovery)' != 'false'" in targets and "config\\native-bindings.re.json" in targets
    assert 'LogicalName="Etch.ReOverlay.Stamp.txt"' in targets
    poc = (POC / "Etch.Plugin.csproj").read_text()
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text()
    for project in (poc, worker):
        assert '<Import Project="..\\EtchReOverlay.targets" />' in project
        assert "Etch.NativeBindings.json" in project
        assert "EtchOptionalRe" not in project and "OptionalRe\\" not in project


@pytest.mark.skipif(not (shutil.which("dotnet") and (Path.home() / "altium-static/26.10.1.5/System").is_dir() and os.environ.get("ETCH_BUILD_TESTS") == "1"),
                    reason="set ETCH_BUILD_TESTS=1 with dotnet and the AD26 static copies to compile the public build")
def test_public_build_without_the_overlay_compiles() -> None:
    for project in ("Etch.Plugin", "Etch.Worker"):
        with tool_lock(ROOT / f"native/managed-plugin/src/{project}/{project}.csproj"):
            result = subprocess.run(["dotnet", "build", str(ROOT / f"native/managed-plugin/src/{project}/{project}.csproj"), "-c", "Release",
                                     "-p:EtchReOverlayDiscovery=false", f"-p:AltiumSystem={Path.home() / 'altium-static/26.10.1.5/System'}",
                                     "-p:EnableWindowsTargeting=true", "-p:NuGetAudit=false", "--ignore-failed-sources", "-v", "q"],
                                    capture_output=True, text=True, timeout=900)
        assert result.returncode == 0, result.stdout[-3000:]

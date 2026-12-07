"""The worker finds the installed dialog-policy registry next to the host plugin, never next to its own shadow copy."""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
SRC = ROOT / "native/managed-plugin/src"
RELEASE = "C:\\ProgramData\\Altium\\Altium Designer {X}\\Extensions\\Etch.Plugin-releases\\20261207-183834-cec76c07f196"
SHADOW = "C:\\ProgramData\\Etch\\Plugin\\instances\\par8\\worker\\shadow\\00000001-d6983ca16bd1-x"
REGISTRY = RELEASE + "\\dialog-policy-registry.json"


def locate(tmp_path: Path, **values) -> str | None:
    if not CLI.exists():
        pytest.skip("ProviderDataCli not built")
    path = tmp_path / "input.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return json.loads(subprocess.check_output(["dotnet", str(CLI), "dialog-registry-locate", "--input", str(path)], text=True))["path"]


def loaded(host: str | None = RELEASE + "\\Etch.Plugin.dll") -> list[dict]:
    rows = [{"name": "Etch.Worker", "location": SHADOW + "\\Etch.Worker.dll"},
            {"name": "Etch.ProviderData", "location": SHADOW + "\\Etch.ProviderData.dll"}]
    if host is not None:
        rows.append({"name": "Etch.Plugin", "location": host})
    return rows


def test_shadow_folder_worker_finds_the_install_root_registry(tmp_path):
    # The worker's own folder (the shadow copy) has no registry; the installed host plugin folder has it.
    assert locate(tmp_path, loaded=loaded(), existing=[REGISTRY]) == REGISTRY


def test_registry_next_to_the_worker_is_never_used(tmp_path):
    assert locate(tmp_path, loaded=loaded(), existing=[SHADOW + "\\dialog-policy-registry.json"]) is None


def test_missing_registry_or_host_fails_closed(tmp_path):
    assert locate(tmp_path, loaded=loaded(), existing=[]) is None
    assert locate(tmp_path, loaded=loaded(host=None), existing=[REGISTRY]) is None
    assert locate(tmp_path, loaded=loaded(host=""), existing=[REGISTRY]) is None


def test_lane_or_candidate_host_folder_and_ambiguity_are_refused(tmp_path):
    lane = "C:\\Etch\\instances\\par8\\work\\lane\\Etch.Plugin.dll"
    assert locate(tmp_path, loaded=loaded(host=lane), existing=["C:\\Etch\\instances\\par8\\work\\lane\\dialog-policy-registry.json"]) is None
    other = "D:\\lanes\\x\\Etch.Plugin.dll"
    assert locate(tmp_path, loaded=loaded(host=other), existing=["D:\\lanes\\x\\dialog-policy-registry.json"], refused_roots=["D:\\lanes"]) is None
    two = loaded() + [{"name": "Etch.Plugin", "location": "D:\\other\\Etch.Plugin.dll"}]
    assert locate(tmp_path, loaded=two, existing=[REGISTRY, "D:\\other\\dialog-policy-registry.json"]) is None
    relative = loaded(host="Extensions\\..\\Etch.Plugin.dll")
    assert locate(tmp_path, loaded=relative, existing=["Extensions\\..\\dialog-policy-registry.json"]) is None


def test_migration_reads_the_registry_through_the_locator_and_fails_closed():
    source = (SRC / "Etch.Plugin/PcbBoardConstraintMigration.cs").read_text(encoding="utf-8")
    body = source[source.index("private static string? RegistryFingerprint("):source.index("private static IEnumerable<(string? Name, string? Location)> LoadedAssemblies(")]
    assert "DialogRegistryLocator.Resolve(LoadedAssemblies(), File.Exists)" in body
    assert "Assembly.Location" not in body and "if (file is null) return null;" in body
    verify = source[source.index("private static string VerifyAdmitted("):source.index("private static string? RegistryFingerprint(")]
    assert '?? throw new ApiException(422, "CONSTRAINT_DIALOG_POLICY_MISSING", policyId)' in verify
    # Nothing else in the worker reads a config file next to its own DLL (hashes and the shadow worker folder are by design).
    worker_sources = {line.split('"')[1].split("\\")[-1] for line in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8").splitlines()
                      if "Compile Include=" in line}
    for path in (SRC / "Etch.Plugin").glob("*.cs"):
        if path.name not in worker_sources:
            continue
        for line in path.read_text(encoding="utf-8").splitlines():
            if "Assembly.Location" in line and ".json" in line:
                pytest.fail(f"{path.name}: {line.strip()}")

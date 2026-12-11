"""BATCH-FIX24: F32 eco report side file, F33 IntLib output path, F34 scaffold outline hint, F35 parallel installs."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"
WINDOWS = ROOT / "windows"


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _catalog_description(action: str) -> str:
    line = next(row for row in _read(PLUGIN / "CapabilityCatalog.cs").splitlines() if f'new("{action}",' in row)
    return line


def _method(text: str, signature: str) -> str:
    start = text.index(signature)
    end = text.find("\n    }\n", start)
    return text[start:end]


# F32: a read action must not leave a file outside the requested paths without saying so.
def test_eco_preview_and_describe_catalog_states_the_report_side_file():
    for action in ("pcb.eco.preview", "pcb.eco.describe"):
        line = _catalog_description(action)
        assert "Side file" in line and "report_path" in line and "_eco-reports" in line, action
    preview = _read(PLUGIN / "PcbEcoActions.cs")
    core = _method(preview, "private static object PreviewCore(")
    assert "report_path = reportWritten ? reportPath : null" in core   # names only a file it wrote (F36)


def test_eco_side_file_text_is_in_the_upgrade_gate_baseline():
    baseline = _read(ROOT / "config" / "upgrade-gate-baseline.json")
    assert baseline.count("Side file: writes Altium's comparator report to report_path") == 2


# F33: INTLIB_OUTPUT_MISSING names the IntLib Altium actually wrote.
def test_intlib_output_missing_names_the_native_output_path():
    text = _read(PLUGIN / "LibraryPackageActions.cs")
    compile_ = _method(text, "internal static object Compile(")
    assert 'throw new ApiException(422, "INTLIB_OUTPUT_MISSING", output)' not in compile_
    # The throw stays inline in Compile so the derived error list (generated/action-params.json) keeps the code.
    assert 'throw new ApiException(422, "INTLIB_OUTPUT_MISSING", OutputMissingMessage(output, native), new { output_path = output, native_output_path = native });' in compile_
    assert "Altium wrote {native}" in _method(text, "internal static string OutputMissingMessage(")
    assert "GetLastWriteTimeUtc" in text[text.index("NativeIntLibWritten("):]   # only a file written by this compile
    candidates = _method(text, "internal static string[] NativeIntLibCandidates(")
    assert "DM_GetOutputPath()" in candidates and '"Project Outputs for {name}"' in candidates
    assert '".IntLib"' in candidates


# F34: PCB_OUTLINE_REQUIRED hints at the schema tag when mm keys are present.
def test_outline_required_hints_at_the_scaffold_schema_for_mm_keys():
    text = _read(PLUGIN / "ProjectScaffoldActions.cs")
    vertices = _method(text, "private static JsonElement RequireBoardVertices(")
    assert 'new ApiException(400, "PCB_OUTLINE_REQUIRED", OutlineRequiredMessage(document))' in vertices
    message = _method(text, "internal static string OutlineRequiredMessage(")
    assert '"vertices_mm", "vertices"' in message
    assert 'org.etch.project-scaffold' in message and "vertices_nm" in message
    assert "? id" in message   # without mm keys the message stays the bare id
    from etch_for_altium import project_scaffold
    assert project_scaffold.SCHEMA == "org.etch.project-scaffold"


# F35: parallel per-instance installs/reloads.
def test_dev_install_and_reload_write_a_build_log_per_instance():
    for script in ("etch-dev-install-host.ps1", "etch-dev-reload.ps1"):
        line = next(row for row in _read(WINDOWS / script).splitlines() if row.startswith("$env:ETCH_BUILD_LOG = "))
        assert '"last-build-$InstanceId.log"' in line and "'last-build.log'" in line, script
        assert "$InstanceId -ne 'default'" in line, script


def test_per_instance_install_never_walks_another_instances_worker_shadow():
    text = _read(WINDOWS / "install-plugin.ps1")
    walk = _method(text, "function Get-EtchTreeEntries(")
    assert "if($item.PSIsContainer -and (Test-EtchForeignShadow $item.FullName)){continue}" in walk
    assert walk.index("Test-EtchForeignShadow") < walk.index("$entries.Add($item)")
    owners = _method(text, "function Assert-EtchTreeOwners(")
    assert "try{$acl=Get-Acl -LiteralPath $item.FullName -ErrorAction Stop}catch{if(Test-EtchVanished $_){continue};throw}" in owners
    foreign = _method(text, "function Test-EtchForeignShadow(")
    assert "if(-not $InstanceId){return $false}" in foreign   # a shared install (all secondaries closed) walks all
    pattern = re.search(r"\[regex\]::Match\(\$Path,'([^']+)'", foreign).group(1)
    shadow = re.compile(pattern, re.IGNORECASE)

    def is_foreign(path: str, instance: str) -> bool:
        m = shadow.search(path)
        return bool(m) and m.group(1) != instance

    base = "C:\\ProgramData\\Etch\\Plugin\\instances"
    assert is_foreign(base + "\\par4\\worker\\shadow", "par8")
    assert not is_foreign(base + "\\par8\\worker\\shadow", "par8")
    assert not is_foreign(base + "\\par4\\worker\\shadow\\00000001-b6ee535b", "par8")   # pruned at the folder itself
    assert not is_foreign(base + "\\par4\\worker\\current", "par8")
    assert not is_foreign(base + "\\par4\\server.json", "par8")

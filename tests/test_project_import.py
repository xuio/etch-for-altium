"""project.import: a foreign design becomes a new Altium project through the typed ImporterManager controller
(CreateImporterFile, Analyze, Import) with etch's own status handler and log, never through a wizard or options
dialog, and only into a new or empty candidate folder."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "ProjectImportActions.cs").read_text(encoding="utf-8")


def _body() -> str:
    start = SOURCE.index("internal static object Import(IClient client, JsonElement parameters)")
    return SOURCE[start:SOURCE.index("private static void Destroy(", start)]


def test_action_is_dispatched_catalogued_and_declared():
    assert '"project.import" => ProjectImportActions.Import(client, parameters)' in (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert 'new("project.import", "project", "available", true,' in (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    assert "ProjectImportActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
    from etch_for_altium.etch_mcp_capabilities import ACTIONS
    entry = ACTIONS["project.import"]
    assert entry["effect"] == "write-design"
    assert set(entry["params"]) == {"format", "source_paths", "output_directory", "project_name"}
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    assert "project.import" in json.dumps(actions)


def test_never_opens_the_wizard_or_its_options():
    for call in (".EditOptions(", ".DisplayDialog(", ".ImportFile("):
        assert call not in SOURCE
    body = _body()
    assert body.index("CreateImporterFile(source)") < body.index(".Analyze(status)") < body.index(".Import(status, log.AddSection(")


def test_refuses_before_writing():
    body = _body()
    first_write = body.index("Directory.CreateDirectory(outputDirectory)")
    for guard in ('"CANDIDATE_REQUIRED"', '"OUTPUT_DIRECTORY_NOT_EMPTY"', '"IMPORTER_CANNOT_IMPORT_FILE"', '"IMPORTER_FILE_CREATE_FAILED"',
                  "ServerConfig.IsCandidateOrDaily(outputDirectory)"):
        assert body.index(guard) < first_write, guard
    assert body.index('"IMPORTER_FILE_CREATE_FAILED"') < body.index("CreateProjectFile(")


def test_only_live_proven_formats_are_accepted():
    controllers = SOURCE[SOURCE.index("Controllers = new("):SOURCE.index("Unproven = new(")]
    assert '["eagle"] = "EAGLE"' in controllers
    for fmt in ("kicad", "pads", "orcad"):
        assert f'["{fmt}"]' not in controllers
    unproven = SOURCE[SOURCE.index("Unproven = new("):SOURCE.index("private static readonly string[] DesignExtensions")]
    assert '["kicad"]' in unproven and "CreateImporterFile returns no importer file" in unproven


def test_handler_and_log_are_public_com_objects_without_native_addresses():
    for name in ("ImportStatusHandler : RT_Importer.IHandler_Status", "ImportLogReport : RT_Importer.ILogReport",
                 "ImportLogSection : RT_Importer.ILogSection", "ImportLogReportOption : RT_Importer.ILogReportOption"):
        head = SOURCE[:SOURCE.index("public sealed class " + name)]
        assert head.rstrip().endswith("[ClassInterface(ClassInterfaceType.None)]") and "[ComVisible(true)]" in head[-120:]
    assert "public nint I_ObjectAddress() => 0;" in SOURCE
    assert "MaxEntries = 500" in SOURCE                                # the log in the result stays bounded

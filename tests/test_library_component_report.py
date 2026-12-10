"""Source checks: library.component_report (typed SCH.IGenerateReport on a candidate IntLib/LibPkg copy)."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "LibraryProcessActions.cs").read_text(encoding="utf-8")
CATALOG = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
DISPATCH = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")


def _section() -> str:
    return SOURCE[SOURCE.index("internal static object ComponentReport("):SOURCE.index("private static string PrepareReportDialog(")]


def test_action_is_registered_canary_only():
    assert 'new("library.component_report", "library", "canary-required", false,' in CATALOG
    assert '"library.component_report" => LibraryProcessActions.ComponentReport(client, parameters),' in DISPATCH


def test_params_are_closed_and_modes_are_probe_or_run():
    body = _section()
    assert 'JsonFields.Only(parameters, "library.component_report params", "path", "mode", "out_dir", "overwrite", "if_hash", "lib_type")' in body
    assert 'RequireCandidate(parameters, "library.component_report")' in body and "Mode(parameters)" in body


def test_only_intlib_and_libpkg_sources_are_accepted():
    body = _section()
    assert '".IntLib"' in body and '".LibPkg"' in body
    assert '"LIBRARY_KIND_UNSUPPORTED"' in body
    assert body.index('"LIBRARY_KIND_UNSUPPORTED"') < body.index("GenerateComponentReportAdvanced(")


def test_typed_sdk_route_only_no_process_and_no_dialog_policy():
    body = _section()
    assert "SCH.GlobalVars.SchServer" in body and "SCH.IGenerateReport" in body and "SCH.IGetLibraryReportInfo" in body
    assert "Internal_GetLibraryReportInfo(" in body and "GenerateComponentReportAdvanced(" in body
    # No declared dialog: no ActionDialogPolicy (an empty allow-list is invalid); the global monitor fails any modal closed.
    assert "ActionDialogPolicy.Start(" not in body and "DispatchWithPolicy(" not in body
    assert "NativeProcessPolicy.Dispatch(" not in body and "RunCensused(" not in body
    assert '"REPORT_SERVICE_UNAVAILABLE"' in body


def test_source_hash_is_bound_and_must_stay_unchanged():
    body = _section()
    assert '"SOURCE_HASH_MISMATCH"' in body and '"if_hash"' in body
    assert '"REPORT_MUTATED_LIBRARY"' in body and "source_unchanged" in body
    assert body.count("Hash(path)") >= 2


def test_run_lists_written_files_and_refuses_existing_reports_unless_overwrite():
    body = _section()
    assert "Snapshot(" in body and "Written(" in body and '"REPORT_OUTPUT_MISSING"' in body
    assert '"OUTPUT_EXISTS"' in body and '"overwrite", false' in body
    assert '"OUTPUT_CANDIDATE_REQUIRED"' in body and "IsGovernedCandidatePath(" in body


def test_probe_is_read_only():
    body = _section()
    probe = body[body.index('if (mode == "probe")'):body.index("foreach (var file in replaced)")]
    assert "GetComponentCount()" in probe and "File.Delete" not in probe

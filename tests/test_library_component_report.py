"""Source checks: library.component_report (probe-only: typed SCH.IGetLibraryReportInfo on a candidate SchLib/PcbLib/LibPkg copy;
run -> 501 LIB_REPORT_GENERATE_UNAVAILABLE, no object implements SCH.IGenerateReport, live par6 L05 CODE4)."""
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
    assert 'JsonFields.Only(parameters, "library.component_report params", "path", "mode", "if_hash", "lib_type")' in body
    assert 'RequireCandidate(parameters, "library.component_report")' in body and "Mode(parameters)" in body


def test_source_libraries_are_accepted_and_other_kinds_refused():
    body = _section()
    assert '".SchLib"' in body and '".PcbLib"' in body and '".LibPkg"' in body
    assert '"LIBRARY_KIND_UNSUPPORTED"' in body
    assert body.index('"LIBRARY_KIND_UNSUPPORTED"') < body.index("SCH.GlobalVars.SchServer")


def test_intlib_is_refused_before_any_altium_call():
    # Internal_GetLibraryReportInfo on an .IntLib opens "Open Integrated Library" (Extract/Install/Cancel), L05 CODE2.
    body = _section()
    refusal = body.index('"LIB_REPORT_INTLIB_NEEDS_SOURCE"')
    assert '".IntLib"' in body[:refusal]
    assert refusal < body.index("SCH.GlobalVars.SchServer")
    assert refusal < body.index("Internal_GetLibraryReportInfo(")
    assert refusal < body.index("Hash(path)")
    assert ".SchLib" in body[refusal:refusal + 400] and ".PcbLib" in body[refusal:refusal + 400]


def test_typed_sdk_route_only_no_process():
    body = _section()
    assert "SCH.GlobalVars.SchServer" in body and "SCH.IGetLibraryReportInfo" in body
    assert "Internal_GetLibraryReportInfo(" in body
    assert "DispatchWithPolicy(" not in body
    assert "NativeProcessPolicy.Dispatch(" not in body and "RunCensused(" not in body
    assert '"REPORT_SERVICE_UNAVAILABLE"' in body


def test_run_is_refused_with_501_after_if_hash_before_any_altium_call():
    # Main 10:41 ruling on L05 CODE4: no reachable object implements SCH.IGenerateReport (10/10 pairs refused, live par6):
    # ship probe-only; run -> 501 right after the if_hash check, listing the tested pairs; the old run path is removed.
    body = _section()
    refusal = body.index('501, "LIB_REPORT_GENERATE_UNAVAILABLE"')
    assert body.index('"SOURCE_HASH_MISMATCH"') < refusal
    assert 'if (mode == "run")' in body[body.index('"SOURCE_HASH_MISMATCH"'):refusal]
    for call in ("SCH.GlobalVars.SchServer", "Internal_GetLibraryReportInfo(", "IClientHelper.", "RefusingAnyWindow(() =>"):
        assert refusal < body.index(call), call
    assert "tested_pairs = ComponentReportGenerateTested" in body[refusal:refusal + 600]
    tested = body[body.index("internal static readonly string[] ComponentReportGenerateTested ="):]
    tested = tested[:tested.index("};")]
    targets = ("SCH.GlobalVars.SchServer", "IClientHelper.GetServerModuleByName(SCH)", "ILibraryReportInfo",
               "SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath", "IClientHelper.GetDocumentByPath")
    for target in targets:
        for argument in ("ILibraryReportInfo", "IGetLibraryReportInfo service"):
            assert f'"{target} <- {argument}"' in tested, (target, argument)
    assert tested.count(" <- ") == 10
    # Old run path gone: no generator call, no output folder, no file writes.
    for gone in ("GenerateComponentReportAdvanced(", "SCH.IGenerateReport)", '"out_dir"', '"overwrite"', "OUTPUT_EXISTS",
                 "Snapshot(", "Written(", "File.Delete", "REPORT_OUTPUT_MISSING", "REPORT_GENERATION_FAILED", "status = \"written\""):
        assert gone not in body, gone


def test_probe_call_runs_under_an_explicit_refuse_any_window_policy():
    body = _section()
    # Main 09:35: the global monitor is not enough; an explicit policy fails fast with the window title + class.
    assert "RefusingAnyWindow(() => ((SCH.IGetLibraryReportInfo)c.Value).Internal_GetLibraryReportInfo(path, libType))" in body
    assert body.count("dialog_policy = ComponentReportDialogPolicy") == 1
    assert 'internal const string ComponentReportDialogPolicy = "refuse-any-window";' in body
    helper = body[body.index("private static T RefusingAnyWindow<T>("):]
    assert 'ActionDialogPolicy.StartRefuseAll("library.component_report", TimeSpan.FromSeconds(180))' in helper
    assert "catch (Exception) when (policy.Failure is not null) { throw policy.Failure!; }" in helper
    assert helper.index("call()") < helper.index("policy.Complete(")
    # No allow-list at all: nothing may ever be pressed.
    assert "ActionDialogPolicy.Allow(" not in body and "ActionDialogPolicy.Start(" not in body


def test_refuse_all_mode_keeps_empty_allow_lists_invalid_elsewhere():
    policy = (PLUGIN / "ActionDialogPolicy.cs").read_text(encoding="utf-8")
    assert "internal static Driver StartRefuseAll(string action, TimeSpan timeout) =>\n        Begin(new Session(action, [], timeout, refuseAll: true));" in policy
    assert "internal static Driver Start(string action, IEnumerable<Allow> allowList, TimeSpan timeout) =>\n        Begin(new Session(action, allowList.ToArray(), timeout));" in policy
    # refuseAll requires an empty list and an empty list requires refuseAll: ACTION_DIALOG_ALLOW_LIST_INVALID otherwise.
    assert 'if (refuseAll != (allowList.Length == 0) || ' in policy
    unknown = policy[policy.index("var allowed = Match(window, fingerprint, preferred);"):]
    assert '"ACTION_DIALOG_UNKNOWN"' in unknown[:2500] and "fingerprint.Title" in unknown[:2500] and "PostMessage(window, WmClose, 0, 0)" in unknown[:2500]


def test_source_hash_is_bound_and_must_stay_unchanged():
    body = _section()
    assert '"SOURCE_HASH_MISMATCH"' in body and '"if_hash"' in body
    assert '"REPORT_MUTATED_LIBRARY"' in body and "source_unchanged" in body
    assert body.count("Hash(path)") >= 2


def test_probe_is_read_only():
    body = _section()
    probe = body[body.index("var failures = new"):body.index("private static object? ReportInfoSummary(")]
    assert "File.Delete" not in probe and "File.Write" not in probe and "GenerateComponentReportAdvanced(" not in probe
    assert "GetComponentCount()" in body[body.index("private static object? ReportInfoSummary("):]
    # The source hash is checked after discovery, before the reply.
    assert body.index('"REPORT_MUTATED_LIBRARY", "Reading the report info') < body.index('status = "probed"')


def test_route_discovery_is_guarded_per_step_and_reported():
    # Live par6 (job cd6c4d88): a bare Delphi "Interface not supported" escaped as ALTIUM_OPERATION_FAILED.
    body = _section()
    assert "catch (Exception error) { failures.Add(new { step, error = error.GetType().Name, message = error.Message }); return null; }" in body
    for step in ('Step<SCH.ISch_ServerInterface>("SCH.GlobalVars.SchServer"', 'Step<object>("IClientHelper.GetServerModuleByName(SCH)"',
                 'c.Route + " Internal_GetLibraryReportInfo"', 'c.Route + ".SupportsService(GenerateReport)"'):
        assert step in body, step
    assert '"REPORT_SERVICE_UNAVAILABLE", "The SCH server exposes no typed library report service.", new { routes, failures }' in body
    # Typed-call errors of any kind (not our own ApiException, e.g. the dialog policy's) carry their type.
    assert body.count("catch (Exception error) when (error is not ApiException)") == 1
    assert "COMException or InvalidCastException" not in body


def test_interface_support_is_proved_by_a_dispatched_call_not_a_type_test():
    # SCH.IGetLibraryReportInfo & co. carry the IDispatch IID: `is`/`as` always succeed (L05 CODE3/CODE4).
    body = _section()
    for banned in ("is SCH.", "as SCH.", "is not SCH.", "as DXP.", "is DXP."):
        assert banned not in body, banned
    assert body.count("AltiumCast.TryTyped(") >= 2
    assert "implements_get_library_report_info = implementsGetInfo" in body

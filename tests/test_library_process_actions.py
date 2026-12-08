"""Source checks: library.report and library.make_from_board (native library processes on candidate copies)."""
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/LibraryProcessActions.cs").read_text(encoding="utf-8")
CATALOG = (ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs").read_text(encoding="utf-8")


def _section(start: str, end: str) -> str:
    return SOURCE[SOURCE.index(start):SOURCE.index(end)]


def test_report_dialog_aliases_resolve_to_recorded_library_report_profiles():
    profiles = json.loads((ROOT / "config/dialog-structural-identities.json").read_text(encoding="utf-8"))["profiles"]
    by_alias = {alias: profile for profile in profiles for alias in profile["aliases"]}
    for name in ("SchReportAlias", "PcbReportAlias"):
        alias = re.search(name + r' = "(sha256:[0-9a-f]{64})"', SOURCE).group(1)
        profile = by_alias[alias]
        assert profile["class_name"] == "TReportLibraryForm" and profile["normalized_title"] == "Library Report Settings"
        assert any('"OK"' in row for row in profile["skeleton"])


def test_both_actions_are_canary_only_and_refuse_non_candidates():
    assert 'new("library.report", "library", "canary-required"' in CATALOG
    assert 'new("library.make_from_board", "library", "canary-required"' in CATALOG
    assert '"LIBRARY_PROCESS_CANDIDATE_REQUIRED"' in SOURCE and "IsGovernedCandidatePath" in SOURCE


def test_report_answers_only_the_settings_dialog_and_reads_every_setting_back():
    report = _section("internal static object Report(", "private static string PrepareReportDialog(")
    assert "DispatchWithPolicy(client, \"library.report\", process, \"\", [allow, information])" in report
    assert '"REPORT_MUTATED_LIBRARY"' in report and '"REPORT_OUTPUT_MISSING"' in report
    assert '"REPORT_STYLE_UNSUPPORTED"' in report and '?? "document"' in report and "written_files" in report
    prepare = _section("private static string PrepareReportDialog(", "private static ActionDialogPolicy.Event[] DispatchWithPolicy(")
    assert "cbOpenReport" in prepare and "cbAddToProject" in prepare and "fneOutputFileName" in prepare
    assert '"rbDocumentStyle"' in prepare and '"rbBrowserStyle"' in prepare


def test_report_information_box_is_answered_only_after_output_and_source_are_verified():
    report = _section("internal static object Report(", "private static string PrepareReportDialog(")
    assert 'new ActionDialogPolicy.Allow(ReportInformationAlias, "TMessageForm", "Information", "TXPBitBtn", "OK"' in report
    assert "VerifyReportBeforeInformationOk(window, path, before, output!, started)" in report
    verify = _section("private static string VerifyReportBeforeInformationOk(", "private static Dictionary<")
    assert "REPORT_INFORMATION_BEFORE_OUTPUT" in verify and "REPORT_INFORMATION_SOURCE_CHANGED" in verify
    assert "Hash(source) != before" in verify


def test_report_file_set_companions_are_refused_unless_overwrite():
    output = _section("private static string RequireOutput(", "internal static object MakeFromBoard(")
    assert "companions ? ReportFileSet(output)" in output and "foreach (var file in existing)" in output


def test_existing_outputs_are_refused_unless_overwrite_is_set():
    output = _section("private static string RequireOutput(", "internal static object MakeFromBoard(")
    assert '"OUTPUT_EXISTS"' in output and '"overwrite", false' in output and '"OUTPUT_CANDIDATE_REQUIRED"' in output
    make = _section("internal static object MakeFromBoard(", "private static string[] ProjectsNaming(")
    assert '"OUTPUT_EXISTS"' in make and '"OUTPUT_OPEN"' in make


def test_make_from_board_never_touches_a_project_and_verifies_the_reopened_library():
    make = _section("internal static object MakeFromBoard(", "private static string[] ProjectsNaming(")
    assert '"BOARD_IN_PROJECT"' in make and '"MAKE_LIBRARY_CHANGED_PROJECT"' in make
    assert "AddLibraryToProject=False" in make
    assert '"MAKE_LIBRARY_MUTATED_BOARD"' in make and '"MAKE_LIBRARY_INCOMPLETE"' in make
    assert "ReadFootprintNames(server, output)" in make and "CloseDiscarding(client, output)" in make


def _page_pattern(stem: str) -> "re.Pattern[str]":
    # Rebuild the C# page pattern from the source so the names below are checked against the shipped expression.
    body = re.search(r'"\^" \+ System\.Text\.RegularExpressions\.Regex\.Escape\(stem\) \+ "([^"]+)"', SOURCE).group(1)
    return re.compile("^" + re.escape(stem) + body.replace("\\\\", "\\"), re.IGNORECASE)


def test_report_file_set_follows_the_pages_image_references():
    file_set = _section("internal static string[] ReportFileSet(", "private static ActionDialogPolicy.Event[] DispatchWithPolicy(")
    assert "ReferencePattern.Matches(File.ReadAllText(file))" in file_set and "StartsWith(stem" not in file_set
    assert "ReportImageExtensions.Contains(Path.GetExtension(file)) && File.Exists(file)" in file_set
    assert "!OutputFolderCore.IsDesignFile(file)" in file_set


def test_report_file_set_never_takes_a_file_that_only_shares_the_stem():
    # Overwrite deletes the whole set: a source library next to sl.html must never be part of it.
    pattern = _page_pattern("sl")
    assert all(pattern.match(name) for name in ("sl.html", "SL.HTM", "sl.doc", "sl_1.html", "sl_41.html"))
    assert not any(pattern.match(name) for name in ("sl.SchLib", "sl.PcbLib", "sl.PcbDoc", "slider.html", "sl_a.html",
                                                    "sl_1.SchLib", "sl.html.bak", "sl-browser.html"))
    images = SOURCE[SOURCE.index("ReportImageExtensions = new("):]
    images = images[:images.index("};")]
    assert ".SchLib" not in images and ".PcbLib" not in images and '".wmf"' in images and '".jpg"' in images


def test_report_output_path_is_design_guarded_natively():
    output = _section("private static string RequireOutput(", "IsGovernedCandidatePath(output)")
    assert 'OutputFolderCore.RefuseDesignFile(output, "output_path");' in output
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/OutputFolderCore.cs").read_text(encoding="utf-8")
    assert '["library.report"] = ["output_path"]' in core


def test_dispatch_without_declared_dialogs_does_not_build_an_empty_allow_list():
    dispatch = _section("private static ActionDialogPolicy.Event[] DispatchWithPolicy(", "private static object[] Dialogs(")
    assert dispatch.index("if (allows.Length == 0)") < dispatch.index("ActionDialogPolicy.Start(")

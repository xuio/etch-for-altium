"""Behaviour of the OutJob output families (Etch.ProviderData.OutputFamilyCore via ProviderDataCli): which Altium
generator each family entry creates, how typed settings map onto configuration record fields, and how a container's
output folder is resolved."""

from __future__ import annotations

import pytest

from providerdata_cli import run_json


def _check(cases=(), folders=(), left_to_action=(), blocked=(), parameters=()):
    return run_json("output-family-check", {"cases": list(cases), "folders": list(folders), "left_to_action": list(left_to_action),
                                            "blocked": list(blocked), "parameters": list(parameters)})


def _members():
    return {(m["family"], m["type"]): m for m in _check()["members"]}


def _field(record: str, name: str) -> str:
    return dict(item.split("=", 1) for item in record.split("|") if "=" in item).get(name, "")


def test_families_cover_the_netlisters_reports_validation_and_prints():
    members = _members()
    netlists = {t for f, t in members if f == "netlist"}
    assert len(netlists) == 19  # racal wrote no file live (Files Generated: 0), so it is not offered
    assert {"edif", "pads", "orcad-pcb2", "protel", "wirelist"} <= netlists
    assert {t for f, t in members if f == "report"} == {"single-pin-nets", "hierarchy", "test-points"}  # cross-reference wrote no file live
    assert {t for f, t in members if f == "validation"} == {
        "drc", "erc", "differences", "footprint-comparison", "configuration-compliance", "component-states", "bom-checks"}
    assert {"assembly-drawings", "pcb-prints", "drill-drawings", "harness-wiring-diagram"} <= {t for f, t in members if f == "print"}
    # Factory identity: the registration category, generator and default name of Altium's .OUT registrations.
    edif = members[("netlist", "edif")]
    assert (edif["category"], edif["generator"], edif["view"], edif["source"], edif["medium"]) == ("Netlist", "EDIF", "EDIF for PCB", "project", "Folder Structure")
    drc = members[("validation", "drc")]
    assert (drc["category"], drc["generator"], drc["source"]) == ("Validation", "Design Rules Check", "pcb")
    # Prints go to a PDF container; harness prints read the project's wiring diagram document.
    assert {m["medium"] for (f, _), m in members.items() if f == "print"} == {"PDF"}
    assert members[("print", "harness-wiring-diagram")]["source"] == ".WirDoc"
    # Live, each in its own container: both raised an Altium "Error" message box that blocked Altium until restart.
    assert ("print", "harness-layout-drawing") not in members and ("print", "power-plane-set") not in members
    # Names are unique per family so a plan entry names exactly one generator.
    views = [(m["family"], m["view"]) for m in members.values()]
    assert len(views) == len(set(views))


def test_unknown_family_type_and_missing_type_are_named_errors():
    unknown, missing, bad = _check(cases=[
        {"family": "netlists", "type": "edif"}, {"family": "netlist"}, {"family": "netlist", "type": "xml"}])["cases"]
    assert unknown["error"] == "OUTPUT_KIND_UNSUPPORTED" and "netlist" in unknown["supported"]
    assert missing["error"] == "OUTPUT_TYPE_REQUIRED" and "edif" in missing["supported"]
    assert bad["error"] == "OUTPUT_TYPE_UNSUPPORTED" and "pads" in bad["supported"]
    case_insensitive = _check(cases=[{"family": "netlist", "type": "EDIF"}])["cases"][0]
    assert case_insensitive["error"] is None


def test_test_point_settings_map_onto_the_stock_record():
    row = _check(cases=[{"family": "report", "type": "test-points",
                         "settings": {"units": "metric", "formats": ["csv", "text"], "sides": ["top"]}}])["cases"][0]
    assert row["error"] is None
    assert row["fields"] == {
        "AssyGenerateCSVFormat": "True", "AssyGenerateIPCFormat": "False", "AssyGenerateSpreadSheetFormat": "False",
        "AssyGenerateTextFormat": "True", "AssyReportBottomLayerTestpoints": "False", "AssyReportTopLayerTestpoints": "True",
        "AssyUnits": "Metric"}
    record = row["record"]
    assert _field(record, "AssyUnits") == "Metric" and _field(record, "AssyGenerateTextFormat") == "True"
    # Fields the settings do not own keep Altium's stock values; Record= stays the record type.
    assert _field(record, "AssyAdjacencyDistance") == "250000" and record.endswith("Record=TestPointView")
    assert row["drift_before"] > 0 and row["drift_after"] == 0


def test_an_existing_record_is_patched_in_place_and_a_matching_one_has_no_drift():
    user = "AssyUnits=Imperial|AssyGenerateCSVFormat=False|UserField=7|Record=TestPointView"
    row = _check(cases=[{"family": "report", "type": "test-points", "record": user, "settings": {"units": "metric"}}])["cases"][0]
    assert row["record"] == "AssyUnits=Metric|AssyGenerateCSVFormat=False|UserField=7|Record=TestPointView"
    assert row["drift_before"] == 1 and row["drift_after"] == 0
    # Without settings nothing is owned: no drift, the record is unchanged.
    plain = _check(cases=[{"family": "report", "type": "test-points", "record": user}])["cases"][0]
    assert plain["fields"] == {} and plain["drift_before"] == 0 and plain["record"] == user


def test_settings_altium_would_not_take_are_refused_before_any_write():
    rows = _check(cases=[
        {"family": "report", "type": "test-points", "settings": {"units": "furlongs"}},
        {"family": "report", "type": "test-points", "settings": {"formats": []}},
        {"family": "report", "type": "test-points", "settings": {"formats": ["csv", "csv"]}},
        {"family": "report", "type": "test-points", "settings": {"units": ["metric", "imperial"]}},
        {"family": "report", "type": "test-points", "settings": {"colour": "red"}},
        {"family": "netlist", "type": "edif", "settings": {"units": "metric"}},
    ])["cases"]
    assert [r["error"] for r in rows] == ["OUTPUT_SETTING_INVALID"] * 4 + ["OUTPUT_SETTING_UNSUPPORTED"] * 2
    assert "furlongs" in rows[0]["message"] and "metric" in rows[0]["message"]


def test_generator_names_read_back_by_altium_match_their_member():
    rows = _check(cases=[
        {"family": "report", "type": "test-points", "natives": ["Test Points For Assembly", "TestPoints", "Pick Place"]},
        {"family": "validation", "type": "drc", "natives": ["Design Rules Check", "DRC", "ERC"]},
        {"family": "print", "type": "assembly-drawings", "natives": ["Assembly", "PCB Print", "Drill"]},
    ])["cases"]
    assert [r["same_generator"] for r in rows] == [[True, True, False], [True, True, False], [True, True, False]]


def test_container_output_folders_resolve_against_the_project_folder():
    folders = _check(folders=[
        {"project_folder": r"C:\work\demo", "requested": r"Project Outputs\Fabrication"},
        {"project_folder": r"C:\work\demo\\", "requested": "Project Outputs/Fab/"},
        {"project_folder": r"C:\work\demo", "requested": r"out\.\pdf"},
        {"project_folder": r"C:\work\demo", "requested": r"D:\outputs\run1"},
    ])["folders"]
    assert folders == [r"C:\work\demo\Project Outputs\Fabrication", r"C:\work\demo\Project Outputs\Fab",
                       r"C:\work\demo\out\pdf", r"D:\outputs\run1"]


def test_a_container_output_folder_under_the_project_is_stored_relative_to_it():
    # Altium's own OutJobs keep a folder under the project relative to it (OutputBasePath{n}=Unit Output files);
    # a folder elsewhere, and the project folder itself, stay full.
    stored = run_json("output-family-check", {"stored": [
        {"project_folder": r"C:\work\demo", "resolved": r"C:\work\demo\rel-out"},
        {"project_folder": r"C:\work\demo\\", "resolved": r"c:\WORK\demo\Project Outputs\Fab\\"},
        {"project_folder": r"C:\work\demo", "resolved": r"C:\work\demo-2\out"},
        {"project_folder": r"C:\work\demo", "resolved": r"D:\outputs\run1"},
        {"project_folder": r"C:\work\demo", "resolved": r"C:\work\demo"},
    ]})["stored"]
    assert stored == ["rel-out", r"Project Outputs\Fab", r"C:\work\demo-2\out", r"D:\outputs\run1", r"C:\work\demo"]


def test_apply_turns_release_management_off_for_an_explicit_output_folder():
    # O04: with ReleaseManaged{n}=1 Altium saves its default "Project Outputs for ..." folder and drops
    # OutputBasePath; its own OutJobs with a chosen folder have ReleaseManaged{n}=0.
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/OutJobActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static object Apply("):]
    body = body[:body.index("SetState_OutputBasePath(") + 200]
    assert "SetState_ReleaseManaged(outputPath.Length == 0)" in body
    assert body.index("SetState_ReleaseManaged(") < body.index("SetState_OutputBasePath(")
    assert "OutputFolderCore.StoredBase(" in body


def test_relative_output_folder_may_not_leave_the_project_and_odd_roots_are_refused():
    folders = _check(folders=[
        {"project_folder": r"C:\work\demo", "requested": r"..\out\.\pdf"},
        {"project_folder": r"C:\work\demo", "requested": r"Outputs\..\..\x"},
        {"project_folder": r"C:\work\demo", "requested": r"Outputs\..\pdf"},
        {"project_folder": r"C:\work\demo", "requested": r"\outputs"},
        {"project_folder": r"C:\work\demo", "requested": r"C:outputs"},
        {"project_folder": r"C:\work\demo", "requested": "C:"},
        {"project_folder": r"C:\work\demo", "requested": r"\\server\share\out"},
        {"project_folder": r"C:\work\demo", "requested": r"D:\outputs\..\run2"},
    ])["folders"]
    assert folders == [{"error": "OUTPUT_PATH_OUTSIDE_PROJECT"}, {"error": "OUTPUT_PATH_OUTSIDE_PROJECT"}, r"C:\work\demo\pdf",
                       {"error": "OUTPUT_PATH_ROOTED_WITHOUT_DRIVE"}, {"error": "OUTPUT_PATH_DRIVE_RELATIVE"},
                       {"error": "OUTPUT_PATH_DRIVE_RELATIVE"}, r"\\server\share\out", r"D:\run2"]


def _plan_rules(data):
    return run_json("outjob-plan-rules", data)


def test_one_add_container_per_missing_container():
    out = _plan_rules({"existing": ["Folder Structure", "PDF"], "wanted": ["Harness PDF", "Harness PDF", "pdf", "Wire List", "harness pdf"], "validation": []})
    assert out["add_containers"] == ["Harness PDF", "Wire List"]


def test_one_validation_output_per_container():
    out = _plan_rules({"existing": [], "wanted": [], "validation": [
        {"container": "Validation", "output": "Design Rules Check"},
        {"container": "validation", "output": "Footprint Comparison Report"},
        {"container": "DRC", "output": "Design Rules Check"},
        {"container": "DRC", "output": "design rules check"},
    ]})
    assert out["shared_validation_containers"] == {"Validation": ["Design Rules Check", "Footprint Comparison Report"]}


@pytest.mark.parametrize("requested,expected", [
    ("C:\\", "C:\\"),
    ("C:/", "C:\\"),
    (r"C:\x\..", "C:\\"),
    (r"C:\..", {"error": "OUTPUT_PATH_ABOVE_ROOT"}),
    (r"\\?\C:\x", {"error": "OUTPUT_PATH_DEVICE_NAMESPACE"}),
    (r"\\?\C:\..\..\..", {"error": "OUTPUT_PATH_DEVICE_NAMESPACE"}),
    (r"\\.\C:\x", {"error": "OUTPUT_PATH_DEVICE_NAMESPACE"}),
    (r"\\server\share", r"\\server\share"),
    (r"\\server\share\.\x\..\y", r"\\server\share\y"),
    (r"\\server\share\..", {"error": "OUTPUT_PATH_ABOVE_ROOT"}),
    (r"\\server\share\..\..", {"error": "OUTPUT_PATH_ABOVE_ROOT"}),
    (r"\\server", {"error": "OUTPUT_PATH_UNC_INCOMPLETE"}),
    ("\\\\server\\", {"error": "OUTPUT_PATH_UNC_INCOMPLETE"}),
    (r"\\..\share\x", {"error": "OUTPUT_PATH_UNC_INCOMPLETE"}),
    (".. ", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    (r"out\.. ", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    ("out.", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    (r"out\pdf ", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    ("...", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    (r"D:\outputs. \x", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    (r"out\a:b", {"error": "OUTPUT_PATH_INVALID_CHARACTER"}),
    (r"out\a?b", {"error": "OUTPUT_PATH_INVALID_CHARACTER"}),
    ("1:\\x", {"error": "OUTPUT_PATH_INVALID_CHARACTER"}),
    (r"\\??\C:\x", {"error": "OUTPUT_PATH_INVALID_CHARACTER"}),
    (r"\??\C:\x", {"error": "OUTPUT_PATH_ROOTED_WITHOUT_DRIVE"}),
    ("//?/C:/x", {"error": "OUTPUT_PATH_DEVICE_NAMESPACE"}),
    ("NUL", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"out\CON", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"out\com1.txt", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"out\LPT9", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"out\aux .pdf", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"D:\prn\x", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    ("out\\COM\u00b9", {"error": "OUTPUT_PATH_RESERVED_NAME"}),
    (r"out\console", r"C:\work\demo\out\console"),
    (r"out\COM10", r"C:\work\demo\out\COM10"),
    (r"out\nul_x", r"C:\work\demo\out\nul_x"),
])
def test_output_folder_roots_stay_rooted_and_odd_forms_are_refused(requested, expected):
    # A drive root never collapses to drive-relative "C:"; device paths, incomplete UNC roots, ".." above a root and
    # names Windows would trim or reject are refused with their own codes.
    assert _check(folders=[{"project_folder": r"C:\work\demo", "requested": requested}])["folders"] == [expected]


@pytest.mark.parametrize("project_folder,requested,expected", [
    ("", "out", {"error": "OUTPUT_PATH_PROJECT_FOLDER_UNROOTED", "project_folder": ""}),
    (r"work\demo", "out", {"error": "OUTPUT_PATH_PROJECT_FOLDER_UNROOTED", "project_folder": r"work\demo"}),
    (r"C:\work\demo.", "out", {"error": "OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED", "project_folder": r"C:\work\demo.",
                                 "reason": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    (r"\\?\C:\work\demo", "out", {"error": "OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED", "project_folder": r"\\?\C:\work\demo",
                                       "reason": "OUTPUT_PATH_DEVICE_NAMESPACE"}),
    (r"C:\..\demo", "out", {"error": "OUTPUT_PATH_PROJECT_FOLDER_UNSUPPORTED", "project_folder": r"C:\..\demo",
                              "reason": "OUTPUT_PATH_ABOVE_ROOT"}),
    # A full output folder never needs the project folder.
    (r"\\?\C:\work\demo", r"D:\out", r"D:\out"),
    ("", r"\\srv\share\out", r"\\srv\share\out"),
    # The user's folder is checked first, so its own error is reported, not the project folder's.
    (r"C:\work\demo.", "out.", {"error": "OUTPUT_PATH_SEGMENT_TRAILING_DOT_OR_SPACE"}),
    ("C:\\", "out", "C:\\out"),
    (r"\\srv\share\w", r"out\..\pdf", r"\\srv\share\w\pdf"),
])
def test_a_relative_folder_needs_a_plain_full_project_folder(project_folder, requested, expected):
    # The project folder gets its own refusal codes, with details.project_folder, so its fault is never blamed on
    # the requested folder.
    assert _check(folders=[{"project_folder": project_folder, "requested": requested}])["folders"] == [expected]


@pytest.mark.parametrize("action,key,value,left", [
    # outjob.apply's output_path is a project-relative folder: the host's declared-path walk (document lease, start
    # snapshot) leaves every value that is not a full Windows path to the action, which resolves it against the project
    # folder (never C:\WINDOWS\system32, the process working directory) and keeps its own OUTPUT_PATH_* codes.
    ("outjob.apply", "output_path", "outputs5-rel", True),
    ("outjob.apply", "output_path", r"Project Outputs\Fab", True),
    ("outjob.apply", "output_path", "CON", True),                 # -> OUTPUT_PATH_RESERVED_NAME from the action
    ("outjob.apply", "output_path", r"..\outside", True),        # -> OUTPUT_PATH_OUTSIDE_PROJECT
    ("outjob.apply", "output_path", r"\rooted", True),           # -> OUTPUT_PATH_ROOTED_WITHOUT_DRIVE
    ("outjob.apply", "output_path", "C:foo", True),               # -> OUTPUT_PATH_DRIVE_RELATIVE
    # A full path stays on the generic allowed-roots guard, unchanged.
    ("outjob.apply", "output_path", r"C:\Etch\out", False),
    ("outjob.apply", "output_path", "C:/Etch/out", False),
    ("outjob.apply", "output_path", r"\\srv\share\out", False),
    ("outjob.apply", "output_path", r"\\.\CON", False),
    # Only that field of that action: other paths and other actions' output_path (files) keep the guard.
    ("outjob.apply", "path", "Outputs.OutJob", False),
    ("outjob.apply", "project_path", "demo.PrjPcb", False),
    ("bom.export", "output_path", "bom.csv", False),
    ("library.package.compile", "output_path", "out", False),
])
def test_only_a_relative_outjob_output_folder_is_left_to_the_action(action, key, value, left):
    assert _check(**{"left_to_action": [{"action": action, "key": key, "value": value}]})["left_to_action"] == [left]


def test_two_existing_outputs_of_one_name_are_two_outputs():
    out = _plan_rules({"existing": [], "wanted": [], "validation": [
        # One container, one wanted DRC that matched existing outputer 0, plus outputer 0 itself: one output.
        {"container": "Check", "output": "Design Rules Check", "identity": "outputer:0"},
        {"container": "Check", "output": "Design Rules Check", "identity": "outputer:0"},
        # Another container: two existing outputers that share a name are two outputs.
        {"container": "Twin", "output": "Design Rules Check", "identity": "outputer:1"},
        {"container": "Twin", "output": "Design Rules Check", "identity": "outputer:2"},
        # A new wanted output keyed by its own name.
        {"container": "New", "output": "Electrical Rules Check", "identity": "wanted:Electrical Rules Check"},
    ]})
    assert out["shared_validation_containers"] == {"Twin": ["Design Rules Check", "Design Rules Check"]}


def _writes(family, type_):
    return _members()[(family, type_)]["writes"]


def test_outputs_writing_the_same_file_in_one_container_are_refused_by_name():
    # Live (SpiritLevel): single pin nets and hierarchy each write <project>.REP; in one container only the last survived.
    # only the last survived. Protel and Cadnetix both write <project>.NET; PADS writes .NET and .PRT.
    out = _plan_rules({"existing": [], "wanted": [], "validation": [], "files": [
        {"container": "Reports", "output": "Report Single Pin Nets", "writes": ["REP"]},
        {"container": "reports", "output": "Component Cross Reference Report", "writes": ["rep"]},
        {"container": "Reports", "output": "Report Project Hierarchy", "writes": [".REP"]},
        {"container": "Net", "output": "Protel", "writes": ["NET"]},
        {"container": "Net", "output": "PADS", "writes": ["NET", "PRT"]},
        {"container": "Net", "output": "EDIF for PCB", "writes": ["EDF"]},
        {"container": "Alone", "output": "Calay", "writes": ["NET", "PRT"]},
    ]})
    assert out["shared_output_files"] == {
        "Net": {"NET": ["PADS", "Protel"]},
        "Reports": {"REP": ["Component Cross Reference Report", "Report Project Hierarchy", "Report Single Pin Nets"]},
    }
    assert out["shared_validation_containers"] == {}


def test_a_wanted_output_that_is_the_existing_one_writes_its_file_once():
    out = _plan_rules({"existing": [], "wanted": [], "validation": [], "files": [
        # Wanted Protel matched existing outputer 3 (enabled there): one output, no refusal.
        {"container": "Net", "output": "Protel", "identity": "outputer:3", "writes": ["NET"]},
        {"container": "Net", "output": "Protel", "identity": "outputer:3", "writes": ["NET"]},
        # Two existing outputers of one name in one container are two outputs and overwrite each other.
        {"container": "Twin", "output": "Protel", "identity": "outputer:4", "writes": ["NET"]},
        {"container": "Twin", "output": "Protel", "identity": "outputer:5", "writes": ["NET"]},
        # A new wanted output next to an existing enabled one with the same extension.
        {"container": "Mixed", "output": "Cadnetix", "identity": "wanted:Cadnetix", "writes": ["NET"]},
        {"container": "Mixed", "output": "WireList", "identity": "outputer:6", "writes": ["NET"]},
        # Different files in one container are fine.
        {"container": "Ok", "output": "EDIF for PCB", "identity": "wanted:EDIF for PCB", "writes": ["EDF"]},
        {"container": "Ok", "output": "Report Project Hierarchy", "identity": "outputer:7", "writes": ["REP"]},
    ]})
    assert out["shared_output_files"] == {"Mixed": {"NET": ["Cadnetix", "WireList"]}, "Twin": {"NET": ["Protel", "Protel"]}}


def test_every_netlist_and_listing_report_declares_the_files_it_writes():
    for member in _members().values():
        if member["family"] == "netlist" or member["type"] in ("single-pin-nets", "hierarchy"):
            assert member["writes"] and all(ext == ext.upper() and "." not in ext for ext in member["writes"]), member
    assert _writes("report", "hierarchy") == ["REP"]
    assert ("netlist", "racal") not in _members()
    # Component cross reference: accepted by Altium, but Files Generated: 0 live (own container), so not offered.
    assert ("report", "cross-reference") not in _members()


# The reason outjob.run gives for a not-runnable output that raised Altium's blocking "Error" box live.
ERROR_BOX = "raised a blocking Altium Error message box live"


def _outjob(outputs, media=("Print Job", "PDF", "Folder Structure")):
    """A saved OutJob text in Altium's layout: one [OutputGroup1], its media, then each output with a per-medium
    value (the print order; 0 = not in that container)."""
    lines = ["[OutputJobFile]", "Version=1.0", "", "[OutputGroup1]", "Name=Job", "TargetOutputMedium=PDF"]
    lines += [f"OutputMedium{m}={name}" for m, name in enumerate(media, 1)]
    for n, (native_type, name, enabled, per_medium) in enumerate(outputs, 1):
        lines += [f"OutputType{n}={native_type}", f"OutputName{n}={name}", f"OutputEnabled{n}={enabled}"]
        lines += [f"OutputEnabled{n}_OutputMedium{m}={value}" for m, value in enumerate(per_medium, 1)]
    return "\r\n".join(lines) + "\r\n"


def test_run_refuses_a_container_holding_a_print_that_blocks_altium():
    text = _outjob([
        ("Assembly", "Assembly Drawings", 1, (1, 1, 0)),
        ("Plane", "Power-Plane Prints", 1, (10, 0, 0)),
        ("Harness Layout Drawing Print", "Harness Layout Drawing Prints", 1, (0, 3, 0)),
        ("Plane", "Planes off", 1, (0, 0, 0)),
    ])
    found = _check(blocked=[{"text": text, "medium": "pdf"}, {"text": text, "medium": "Print Job"},
                            {"text": text, "medium": "Folder Structure"}, {"text": text, "medium": "Video"}])["blocked"]
    assert found == [
        [{"index": 3, "name": "Harness Layout Drawing Prints", "native_type": "Harness Layout Drawing Print",
          "type": "harness-layout-drawing", "reason": ERROR_BOX}],
        [{"index": 2, "name": "Power-Plane Prints", "native_type": "Plane", "type": "power-plane-set", "reason": ERROR_BOX}],
        [],   # neither is in this container
        [],   # not a declared container: outjob.run refuses it earlier with OUTPUT_MEDIUM_NOT_DECLARED
    ]


def test_a_blocked_print_counts_whatever_its_global_enable_flag_says():
    # Only the per-container value decides membership; a held print is refused even with OutputEnabled{n}=0.
    text = _outjob([("Plane", "Power-Plane Prints", 0, (0, 7, 0))])
    assert _check(blocked=[{"text": text, "medium": "PDF"}])["blocked"] == [
        [{"index": 1, "name": "Power-Plane Prints", "native_type": "Plane", "type": "power-plane-set", "reason": ERROR_BOX}]]


def test_mcad_exchange_outputs_are_folder_files_with_their_readback_names():
    members = _members()
    mcad = {t: m for (f, t), m in members.items() if f == "mcad"}
    assert set(mcad) == {"parasolid", "vrml", "idf", "dxf"}
    assert {m["medium"] for m in mcad.values()} == {"Folder Structure"}
    # 26.12 reads a new Parasolid/VRML output back as ExportSTEP and a DXF output as "AutoCAD PCB".
    rows = _check(cases=[
        {"family": "mcad", "type": "parasolid", "natives": ["ExportPARASOLID", "ExportSTEP", "ExportIDF"]},
        {"family": "mcad", "type": "vrml", "natives": ["ExportVRML", "ExportSTEP"]},
        {"family": "mcad", "type": "dxf", "natives": ["AutoCAD dwg/dxf PCB", "AutoCAD PCB", "ExportSTEP"]},
    ])["cases"]
    assert [r["same_generator"] for r in rows] == [[True, True, False], [True, True], [True, True, False]]


def test_pdf3d_is_not_offered_and_a_run_holding_it_is_refused():
    # Run live in a PDF container, PDF3D raised a blocking Altium "Error" box.
    assert ("print", "pdf3d") not in _members()
    text = _outjob([("PDF3D", "PDF3D", 1, (0, 1, 0)), ("ExportIDF", "Export IDF", 1, (0, 0, 1))])
    assert _check(blocked=[{"text": text, "medium": "PDF"}, {"text": text, "medium": "Folder Structure"}])["blocked"] == [
        [{"index": 1, "name": "PDF3D", "native_type": "PDF3D", "type": "pdf3d", "reason": ERROR_BOX}], []]


def test_a_refused_run_creates_no_output_folder():
    # outjob.run creates output_directory only after every refusal (kind, medium, not-runnable output).
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/OutJobActions.cs").read_text()
    body = source[source.index("internal static object Run(IClient client"):]
    body = body[:body.index("\n    internal static ", 10)] if "\n    internal static " in body[10:] else body
    create = body.index("Directory.CreateDirectory(outputDirectory)")
    for guard in ('"OUTPUT_KIND_INVALID"', '"OUTPUT_MEDIUM_NOT_DECLARED"', '"OUTJOB_OUTPUT_NOT_RUNNABLE"', '"OUTPUT_KIND_MISMATCH"'):
        assert body.index(guard) < create, guard
    assert create < body.index("Directory.EnumerateFiles(outputDirectory")


def test_save_as_export_is_offered_with_its_factory_identity():
    members = _members()
    identity = lambda m: (m["category"], m["generator"], m["view"], m["source"], m["medium"])
    assert {t for f, t in members if f == "export"} == {"save-as-export-pcb", "save-as-export-schematic"}
    assert identity(members[("export", "save-as-export-pcb")]) == (
        "Export", "Save As/Export PCB", "Save As/Export PCB", "pcb", "Folder Structure")
    assert identity(members[("export", "save-as-export-schematic")]) == (
        "Export", "Save As/Export Schematic", "Save As/Export Schematic", "project", "Folder Structure")
    # Neither has a typed setting or a stock record: Altium's own defaults run.
    for key in [("export", "save-as-export-pcb"), ("export", "save-as-export-schematic")]:
        assert members[key]["settings"] == [] and members[key]["record"] is None, key
    # The Save As/Export outputs report how Altium stores their format choice; no other member does.
    assert {key for key, m in members.items() if m["readback_parameters"]} == {
        ("export", "save-as-export-pcb"), ("export", "save-as-export-schematic")}


def test_save_as_export_outputs_read_back_as_universal_exporter():
    # Live (OUTJOB-KINDS-LIVE1): Altium reads a new Save As/Export PCB or Schematic output back as generator
    # "Universal Exporter"; apply must count that as the same output, not fail with OUTJOB_OUTPUT_NOT_READ_BACK.
    rows = _check(cases=[
        {"family": "export", "type": "save-as-export-pcb", "natives": ["Save As/Export PCB", "Universal Exporter", "UniversalExporter", "AnsysEDB"]},
        {"family": "export", "type": "save-as-export-schematic", "natives": ["Save As/Export Schematic", "Universal Exporter", "GOSTBOM"]},
    ])["cases"]
    assert [r["same_generator"] for r in rows] == [[True, True, True, False], [True, True, False]]


def test_gost_bom_and_ansys_edb_are_not_offered_and_a_run_holding_them_is_refused_with_the_reason():
    # Live (OUTJOB-KINDS-LIVE1): a GOST BOM run failed in the native output batch with COMException "Interface not
    # supported"; an Ansys EDB run opened Altium's modal "Select Folder" window and the job failed.
    members = _members()
    assert ("report", "gost-bom") not in members and ("export", "ansys-edb") not in members
    text = _outjob([("GOSTBOM", "GOST BOM", 1, (0, 0, 1)), ("AnsysEDB", "Ansys EDB", 1, (0, 0, 2)),
                    ("Assembly", "Assembly Drawings", 1, (0, 1, 0))])
    found = _check(blocked=[{"text": text, "medium": "Folder Structure"}, {"text": text, "medium": "PDF"}])["blocked"]
    assert [[(o["index"], o["native_type"], o["type"]) for o in c] for c in found] == [
        [(1, "GOSTBOM", "gost-bom"), (2, "AnsysEDB", "ansys-edb")], []]
    gost, edb = found[0]
    assert "Interface not supported" in gost["reason"]
    assert "Select Folder" in edb["reason"]
    # Altium also names the GOST BOM output "GOST BOM"; that spelling is refused as well.
    spaced = _outjob([("GOST BOM", "GOST BOM", 1, (0, 0, 1))])
    assert [o["type"] for o in _check(blocked=[{"text": spaced, "medium": "Folder Structure"}])["blocked"][0]] == ["gost-bom"]


def test_settings_on_outputs_without_typed_settings_are_refused_and_format_is_named():
    rows = _check(cases=[
        {"family": "export", "type": "save-as-export-pcb", "settings": {"format": "p-cad-ascii"}},
        {"family": "export", "type": "save-as-export-schematic", "settings": {"format": "pads-logic"}},
        {"family": "export", "type": "save-as-export-pcb"},
    ])["cases"]
    assert [r["error"] for r in rows] == ["OUTPUT_SETTINGS_NOT_TYPED"] * 2 + [None]
    assert "format" in rows[0]["message"] and "properties form" in rows[0]["message"]
    assert "format" in rows[1]["message"]
    # Members that keep typed settings still name an unknown one as before.
    assert _check(cases=[{"family": "netlist", "type": "edif", "settings": {"x": "y"}}])["cases"][0]["error"] == "OUTPUT_SETTING_UNSUPPORTED"


def test_stored_parameters_read_back_as_bounded_fields():
    long_value = "v" * 300
    record = "Record=UniExporterView|ExportFormat=P-CAD ASCII|Long=" + long_value + "|" + "|".join(f"F{i}=x" for i in range(80))
    rows = _check(parameters=[[["OutputConfigurationParameter1", record], ["Other", "plain text"]], []])["parameters"]
    first, second = rows[0]
    assert first["name"] == "OutputConfigurationParameter1" and first["length"] == len(record)
    assert first["fields"]["Record"] == "UniExporterView" and first["fields"]["ExportFormat"] == "P-CAD ASCII"
    assert len(first["fields"]["Long"]) == 120 and first["truncated"] is True
    assert len(first["fields"]) == 40
    assert second == {"name": "Other", "length": 10, "fields": {}, "text": "plain text", "truncated": False}
    assert rows[1] == []

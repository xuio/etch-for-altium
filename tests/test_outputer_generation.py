"""Native outputer generation across Altium builds (OutputerGenerationCore through ProviderDataCli).

Altium 26.12 added ``IWSM_Outputer.DM_Generate_OutputFilesToW(string, string)``; there the older
``DM_Generate_OutputFilesTo(string, StringBuilder)`` returns false and writes nothing for file outputers
(board STEP, Pick Place). The plugin picks the member the loaded interface has, and the per-run ExportSTEP
override (all pad holes) is the configured record with only the three pad-hole flags switched on.
"""
from __future__ import annotations

from providerdata_cli import run_json

#: The ExportSTEP record of a stock Assembly OutJob (all three pad-hole flags off).
STOCK = ("Record=ExportSTEPView|ExportComponentOptions=0|ExportModelsOption=2|ExportHolesOption=0|CanSelectPrimitives=False|"
         "IncludeMechanicalPadHoles=False|IncludeElectricalPadHoles=False|IncludeFreePadHoles=False|ExportFoldedBoard=True|"
         "ExportFoldedBoardRate=100|ComponentSuffixType=0|ComponentSuffix= |ExportCopperOption=0|ExportCopperLayer=1|"
         "ExportPadAndViaBarrelsOnly=False|IgnoreBoardCopperLayerColors=False|ExportAsSinglePart=False")


def _check(records: list[str]) -> dict:
    return run_json("outputer-generation-check", {"records": records})


def test_generation_member_follows_the_loaded_interface_not_a_build_number():
    routes = _check([])["routes"]
    assert routes == {"legacy_only": "DM_Generate_OutputFilesTo",          # 26.10 IWSM_Outputer
                      "wide": "DM_Generate_OutputFilesToW",                # 26.12 IWSM_Outputer
                      "wide_other_shape": "DM_Generate_OutputFilesTo"}     # same name, other signature: not used


def test_all_pad_holes_override_flips_only_the_three_pad_hole_flags():
    row = _check([STOCK])["records"][0]
    assert row["step_record"] == STOCK
    expected = STOCK.replace("IncludeMechanicalPadHoles=False", "IncludeMechanicalPadHoles=True") \
                    .replace("IncludeElectricalPadHoles=False", "IncludeElectricalPadHoles=True") \
                    .replace("IncludeFreePadHoles=False", "IncludeFreePadHoles=True")
    assert row["override"] == expected
    # Field order, the trailing-space suffix value and every other flag are unchanged.
    assert [field.split("=")[0] for field in row["override"].split("|")] == [field.split("=")[0] for field in STOCK.split("|")]


def test_override_keeps_set_flags_and_unknown_fields_of_newer_builds():
    record = "Record=ExportSTEPView|IncludeMechanicalPadHoles=True|IncludeFreePadHoles=False|NewOption26_12=False|ExportAsSinglePart=False"
    row = _check([record])["records"][0]
    assert row["override"] == ("Record=ExportSTEPView|IncludeMechanicalPadHoles=True|IncludeFreePadHoles=True|"
                               "NewOption26_12=False|ExportAsSinglePart=False")


def test_non_step_records_are_not_step_configuration():
    rows = _check(["Record=PickPlaceView|Units=Metric", "OutputConfigurationParameter1"])["records"]
    assert [row["step_record"] for row in rows] == [None, None]



def test_pose_matrix_candidate_root_stays_inside_the_instance_canary_root():
    from etch_for_altium.etch_upgrade import calibration_root
    assert calibration_root(r"C:\Etch\canaries\upgrade-check-1") == r"C:\Etch\canaries\etch-operations-ma2\upgrade-check-1"
    assert calibration_root(r"C:\Etch\canaries\instances\inst2\upgrade-check-1") == \
        r"C:\Etch\canaries\instances\inst2\etch-operations-ma2\upgrade-check-1"


def test_only_a_binary_incompatible_ipc2581_exporter_is_treated_as_broken():
    rows = [
        {"generator": "IPC2581", "exception": "MissingMethodException"},                  # 26.12: removed API member
        {"generator": "IPC2581", "exception": "MissingMethodException", "wrapped": True},  # through reflection
        {"generator": "ipc-2581", "exception": "TypeLoadException"},
        {"generator": "IPC2581", "exception": "MissingFieldException"},
        {"generator": "IPC2581", "exception": "InvalidOperationException"},               # ordinary failure: no skip
        {"generator": "IPC2581", "exception": "COMException"},
        {"generator": "IPC2581", "exception": None},
        {"generator": "Gerber", "exception": "MissingMethodException"},                   # other generators: never skipped
        {"generator": "ExportSTEP", "exception": "TypeLoadException"},
    ]
    assert run_json("outputer-generation-check", {"records": [], "failures": rows})["broken_exporter"] == \
        [True, True, True, True, False, False, False, False, False]


def test_skipped_output_warnings_are_loud_and_name_the_exporter():
    from etch_for_altium.etch_ops import format_output_warnings, output_warnings
    result = {"warnings": [{"code": "IPC2581_EXPORTER_BROKEN", "output": "IPC-2581 Files", "message": "skipped.",
                            "missing": "Method not found: 'X'", "exporter_module": {"path": r"C:\x\Altium.Ipc2581.dll",
                                                                                     "file_date_utc": "2026-09-24T08:27:08Z"}},
                           "not a row", {"no": "code"}]}
    rows = output_warnings(result)
    assert [row["code"] for row in rows] == ["IPC2581_EXPORTER_BROKEN"]
    text = "\n".join(format_output_warnings(rows))
    assert "WARNING IPC2581_EXPORTER_BROKEN" in text and "SKIPPED" in text and "Altium.Ipc2581.dll" in text
    assert "2026-09-24" in text and "--strict-outputs" in text
    assert output_warnings({}) == [] and format_output_warnings([]) == []


#: The plot set of the stock fabrication Gerber record etch seeds new Gerber outputs with: top, mid 1, mid 2 and bottom
#: copper plus overlay, paste, mask and mechanical layers.
GERBER = ("GerberUnit=Imperial|Plot.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean,16973830~1,16777217~1,"
          "16777218~1,16777219~1,16842751~1,16908289~1|Record=GerberView|SoftwareArcs=False")


def _gerber(copper: list[int]) -> dict:
    return run_json("outputer-generation-check", {"records": [], "gerber": {"record": GERBER, "copper": copper}})["gerber"]


def test_new_gerber_outputs_plot_exactly_the_boards_copper_layers():
    # A six-layer board: top, two mid signal layers, two internal planes, bottom (V7 ids, stack order).
    six = [16777217, 16777218, 16777219, 16842753, 16842754, 16842751]
    row = _gerber(six)
    assert row["plotted"] == [*six, 16973830, 16908289]          # copper first, then the stock non-copper layers
    assert row["record"].startswith("GerberUnit=Imperial|Plot.Set=SerializeLayerHash.Version~2,ClassName~TLayerToBoolean,")
    assert row["record"].endswith("|Record=GerberView|SoftwareArcs=False")
    # A two-layer board drops the stock record's mid layers; non-copper ids passed as copper are ignored.
    assert _gerber([16777217, 16842751, 16973830])["plotted"] == [16777217, 16842751, 16973830, 16908289]


def test_copper_plot_ids_follow_altiums_stock_numbering_unless_the_native_id_is_already_one():
    rows = [{"v6": 1}, {"v6": 2}, {"v6": 3}, {"v6": 32}, {"v6": 39}, {"v6": 40}, {"v6": 2, "native": 16777218}, {"v6": 1, "native": 7}]
    ids = run_json("outputer-generation-check", {"records": [], "v6_layers": rows})["gerber_layer_ids"]
    assert ids == [16777217, 16777218, 16777219, 16842751, 16842753, 16842754, 16777218, 16777217]


def test_odb_empty_files_are_accepted_only_inside_the_odb_tree_and_its_netlist_report():
    paths = ["odb\\steps\\pcb\\layers\\comp_+_top\\features", "board_netlist.rep", "odb", "Board.GTL", "x\\Board.GBL"]
    assert run_json("outputer-generation-check", {"records": [], "odb_paths": paths})["odb_empty_by_design"] == \
        [True, True, False, False, False]

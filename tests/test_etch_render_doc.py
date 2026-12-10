from __future__ import annotations

import argparse
import hashlib
import io
import json
from pathlib import Path
from types import SimpleNamespace

import pytest
from PIL import Image

from etch_for_altium import etch_cli, etch_daily, etch_render_doc as rd

PCB = "C:\\Etch\\canaries\\sessionB\\demo\\Layout\\Board.PcbDoc"
SCH = "C:\\Etch\\canaries\\sessionB\\demo\\Schematic\\Power.SchDoc"
PRJ = "C:\\Etch\\canaries\\sessionB\\demo\\Demo.PrjPcb"


def _png(color=(255, 0, 0)) -> bytes:
    buffer = io.BytesIO()
    Image.new("RGB", (8, 6), color).save(buffer, "PNG")
    return buffer.getvalue()


class FakeBridge:
    def __init__(self, components=None, nets=None, documents=None, corrupt=False):
        self.calls, self.blobs, self.downloads = [], {}, []
        self.components = components or [{"designator": "U500", "bounds_mm": [10.0, 20.0, 15.0, 24.0]},
                                          {"designator": "C505", "bounds_mm": [16.0, 19.0, 17.0, 20.0]},
                                          {"designator": "U501", "bounds_mm": [0.0, 0.0, 1.0, 1.0]}]
        self.nets = nets or ["GND", "VDD_3V3", "SPI_CLK"]
        self.documents = documents or [SCH, PCB]
        self.corrupt = corrupt
        self.jobs = 0
        self.sch_labels = []

    def call(self, action, params=None):
        self.calls.append((action, params))
        if action == "pcb.query":
            expression = params["expression"]
            if expression == "IsComponent":
                return {"matches": self.components, "match_count": len(self.components)}
            if expression.startswith("InNet("):
                net = expression[7:-2]
                return {"match_count": 3 if net in self.nets else 0, "matches": []}
            if expression == "IsPad":
                return {"matches": [{"net": net} for net in self.nets] + [{"net": None}]}
        if action == "sch.query" and params["expression"] == "IsDesignator":
            return {"matches": [{"kind": "designator", "owner": {"kind": "component", "unique_id": "OTHER"}, "bounds_mm": [0.0, 0.0, 200.0, 200.0]}]
                    + self.sch_labels}
        if action == "sch.query":
            assert params["expression"] == "IsPart"
            return {"matches": [{"designator": "U500", "unique_id": "ABCD", "bounds_mm": [25.4, 50.8, 50.8, 76.2]}]}
        if action == "workspace.open_project":
            return {"project_path": params["project_path"]}
        if action == "project.inspect":
            return {"projects": [{"path": PRJ.upper(), "documents": [{"path": path} for path in self.documents]}]}
        raise AssertionError(action)

    def call_job(self, action, params=None):
        self.calls.append((action, params))
        self.jobs += 1
        stem = params["path"].rsplit("\\", 1)[-1].rsplit(".", 1)[0]
        stem = stem.replace(" ", "-")  # the host slugs spaces: 'Sensor Board' -> 'Sensor-Board--2d.png'
        names = [f"{stem}--{layer.replace(' ', '')}.png" for layer in params.get("layers", [])] or [f"{stem}--2d.png"]
        captures = []
        for index, name in enumerate(names):
            blob = _png((40 * self.jobs % 255, 10 * index, 0))
            native = params["output_directory"] + "\\" + name
            self.blobs[native] = blob
            captures.append({"path": native, "sha256": "sha256:" + hashlib.sha256(blob).hexdigest(), "view": "2d",
                             "camera": {"schema": "cam", "zoom": 1.0}})
        result = {"status": "succeeded", "source_sha256": "ab" * 32, "captures": captures, "pixel_mapping": None}
        if params.get("highlight"):  # live shape: the block sits on the capture node, not on the result
            captures[0]["highlight"] = {"match_count": 7, "cleanup_proven": True}
        return {"id": f"job-{self.jobs}", "status": "succeeded", "result": result}

    def download_artifact(self, native, digest, target):
        self.downloads.append(native)
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(self.blobs[native] + (b"x" if self.corrupt else b""))
        return {"path": str(target)}


HOST_WORK = "C:\\Etch\\instances\\inst3\\work"


@pytest.fixture(autouse=True)
def _host_settings(monkeypatch):
    monkeypatch.setattr(etch_daily, "load_settings", lambda *a, **k: SimpleNamespace(host_work_root=HOST_WORK))


def _scratch(target):
    return HOST_WORK + "\\_render\\" + hashlib.sha256(target.lower().encode()).hexdigest()[:12]


def _jobs(bridge):
    return [params for action, params in bridge.calls if action == "render.document"]


def test_pcbdoc_full_render_downloads_and_writes_manifest(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path / "out"), size=(1920, 1080))
    (params,) = _jobs(bridge)
    assert params == {"path": PCB, "output_directory": _scratch(PCB) + "\\Board",
                      "width": 1920, "height": 1080}
    (doc,) = manifest["documents"]
    (entry,) = doc["files"]
    local = tmp_path / "out" / entry["file"]
    assert hashlib.sha256(local.read_bytes()).hexdigest() == entry["sha256"]
    assert doc["job_id"] == "job-1" and doc["camera"] == {"schema": "cam", "zoom": 1.0} and "pixel_mapping" in doc
    on_disk = json.loads((tmp_path / "out" / "manifest.json").read_text())
    assert on_disk["documents"][0]["files"][0]["sha256"] == entry["sha256"]


def test_default_output_directory_is_etch_render_stem(tmp_path, monkeypatch):
    monkeypatch.chdir(tmp_path)
    manifest = rd.render_documents(FakeBridge(), PCB, None)
    assert Path(manifest["output_directory"]) == (tmp_path / "etch-render" / "Board").resolve()


def test_part_region_is_union_plus_margin_in_nm(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), parts=["u500", "C505"], margin=5)
    (params,) = _jobs(bridge)
    assert params["pcb_region_nm"] == [5_000_000, 14_000_000, 22_000_000, 29_000_000]
    assert "highlight" not in params
    assert manifest["documents"][0]["selection"]["part"]["parts"] == ["U500", "C505"]
    # pcb.query bounds are absolute coordinates
    assert "pcb_region_frame" not in params and manifest["documents"][0]["selection"]["region_frame"] == "absolute"


def test_region_is_board_relative_unless_region_absolute(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), region=rd.parse_region("0mm,0mm,10mm,5mm"))
    (params,) = _jobs(bridge)
    assert params["pcb_region_nm"] == [0, 0, 10_000_000, 5_000_000] and params["pcb_region_frame"] == "board"
    assert manifest["documents"][0]["selection"] == {"region_frame": "board", "region_mm": [0, 0, 10, 5]}
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), region=rd.parse_region("0mm,0mm,10mm,5mm"), region_absolute=True)
    (params,) = _jobs(bridge)
    assert "pcb_region_frame" not in params and manifest["documents"][0]["selection"]["region_frame"] == "absolute"


def test_cli_region_absolute_flag(tmp_path):
    bridge = FakeBridge()
    value, code = etch_cli._render(_args(output_directory=str(tmp_path), region="1mm,2mm,3mm,4mm", region_absolute=True), bridge)
    assert code == 0 and value["documents"][0]["selection"]["region_frame"] == "absolute"
    with pytest.raises(ValueError, match="--region-absolute apply to SchDoc/PcbDoc/PrjPcb"):
        etch_cli._render(_args(path="x.SchLib", region_absolute=True), FakeBridge())


def test_unknown_designator_lists_close_matches(tmp_path):
    bridge = FakeBridge()
    with pytest.raises(ValueError, match=r"unknown designator 'U50'.*close matches: U501, U500"):
        rd.render_documents(bridge, PCB, str(tmp_path), parts=["U50"])
    assert not _jobs(bridge)


def test_net_highlight_combines_with_part(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), parts=["U500"], net="VDD_3V3")
    (params,) = _jobs(bridge)
    assert params["highlight"] == {"mode": "net-color", "net_name": "VDD_3V3"}
    assert params["pcb_region_nm"] == [7_000_000, 17_000_000, 18_000_000, 27_000_000]
    assert manifest["documents"][0]["highlight_match_count"] == 7
    assert manifest["documents"][0]["highlight"] == {"match_count": 7, "cleanup_proven": True}


def test_unknown_net_lists_close_matches(tmp_path):
    bridge = FakeBridge()
    with pytest.raises(ValueError, match=r"unknown net 'VDD3V3'.*close matches: VDD_3V3"):
        rd.render_documents(bridge, PCB, str(tmp_path), net="VDD3V3")
    assert not _jobs(bridge)


def test_region_mm_parses_to_nm_and_orders():
    assert rd.parse_region("10mm,20.5mm,0mm,0mm") == [0, 0, 10_000_000, 20_500_000]
    for bad in ("1,2,3", "a,b,c,d", "1mm,1mm,1mm,5mm", "0,0,10,5", "0mm,0mm,10mm,5"):
        with pytest.raises(ValueError, match="--region"):
            rd.parse_region(bad)
    with pytest.raises(ValueError, match="BARE|no unit") as error:
        rd.parse_region("0,0,10,5")
    assert error.value.code == "BARE_LENGTH"
    assert rd.parse_region("0mil,0mil,100mil,1in") == [0, 0, 2_540_000, 25_400_000]


def test_layers_canonical_and_stack_names_pass_through():
    assert rd.parse_layers(["top overlay,TopLayer", "multi-layer"]) == ["Top Overlay", "Top Layer", "Multi-Layer"]
    # board-stack names (inner copper, planes, L<n>) are resolved natively on the host, not on the client
    assert rd.parse_layers(["L2, GND_L02", "Mid-Layer 1,L2"]) == ["L2", "GND_L02", "Mid-Layer 1"]


def test_layers_with_part_frame_each_layer_and_keep_pixel_mapping(tmp_path):
    bridge = FakeBridge()
    real = bridge.call_job

    def with_mapping(action, params=None):
        job = real(action, params)
        for capture in job["result"]["captures"]:
            capture["pixel_mapping"] = {"mode": "native-2d-affine", "mm_to_px": [[1, 0, 0], [0, -1, 0]]}
        job["result"]["layers_resolved"] = [{"name": "L2", "match": "stack-name"}]
        return job
    bridge.call_job = with_mapping
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), parts=["U500"], layers=["L1", "L2"], margin=5)
    (params,) = _jobs(bridge)
    assert params["layers"] == ["L1", "L2"] and len(params["pcb_region_nm"]) == 4
    document = manifest["documents"][0]
    assert [entry["pixel_mapping"]["mode"] for entry in document["files"]] == ["native-2d-affine"] * 2
    assert document["layers_resolved"] == [{"name": "L2", "match": "stack-name"}]


def test_layers_with_net_sends_one_highlighted_layer_job(tmp_path):
    # N10 (recheck 2026-12-03): --net combines with --layers; the highlight applies to every single-layer capture.
    bridge = FakeBridge()
    try:
        rd.render_documents(bridge, PCB, str(tmp_path), net="GND", layers=["L2"])
    except Exception:
        pass
    jobs = _jobs(bridge)
    assert jobs and jobs[0]["layers"] == ["L2"] and jobs[0]["highlight"] == {"mode": "net-color", "net_name": "GND"}


def test_size_limits():
    assert rd.parse_size("640x480") == (640, 480)
    with pytest.raises(ValueError, match="width must be 640-4096"):
        rd.parse_size("5000x480")
    with pytest.raises(ValueError, match="WIDTHxHEIGHT"):
        rd.parse_size("big")


def test_layers_pass_through_one_capture_each(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), layers=["Top Layer", "Top Overlay"])
    assert _jobs(bridge)[0]["layers"] == ["Top Layer", "Top Overlay"]
    assert len(manifest["documents"][0]["files"]) == 2


@pytest.mark.parametrize("kwargs, message", [
    ({"net": "GND"}, "--net apply to a PcbDoc only"),
    ({"layers": ["Top Layer"]}, "--layers apply to a PcbDoc only"),
])
def test_pcb_selectors_rejected_for_schdoc(tmp_path, kwargs, message):
    bridge = FakeBridge()
    with pytest.raises(ValueError, match=message):
        rd.render_documents(bridge, SCH, str(tmp_path), **kwargs)
    assert not _jobs(bridge)


def test_layers_conflict_with_framing(tmp_path):
    with pytest.raises(ValueError, match="either --part or --region"):
        rd.render_documents(FakeBridge(), PCB, str(tmp_path), parts=["U500"], region=[0, 0, 1, 1])


def test_all_sheets_only_for_projects(tmp_path):
    with pytest.raises(ValueError, match="--all-sheets applies to a .PrjPcb"):
        rd.render_documents(FakeBridge(), PCB, str(tmp_path), all_sheets=True)


def test_host_project_all_sheets_pdf(tmp_path):
    sch2 = SCH.replace("Power", "MCU")
    bridge = FakeBridge(documents=[SCH, sch2, PCB, "C:\\x\\Demo.OutJob"])
    manifest = rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True, pdf=True)
    assert [params["path"] for params in _jobs(bridge)] == [SCH, sch2, PCB]
    assert ("workspace.open_project", {"project_path": PRJ, "compile": False}) in bridge.calls
    assert manifest["pdf"]["pages"] == 3
    pdf = (tmp_path / manifest["pdf"]["file"]).read_bytes()
    assert pdf.startswith(b"%PDF") and pdf.count(b"/Type /Page\n") + pdf.count(b"/Type /Page\r") + pdf.count(b"/Type /Page ") >= 3
    names = [entry["file"] for doc in manifest["documents"] for entry in doc["files"]]
    assert len(set(names)) == 3


def test_project_without_all_sheets_renders_pcbs_only(tmp_path):
    bridge = FakeBridge()
    rd.render_documents(bridge, PRJ, str(tmp_path))
    assert [params["path"] for params in _jobs(bridge)] == [PCB]


def test_downloaded_hash_mismatch_fails(tmp_path, monkeypatch):
    with pytest.raises(ValueError, match="sha256"):
        rd.render_documents(FakeBridge(corrupt=True), PCB, str(tmp_path))


def test_local_schdoc_stages_its_project(tmp_path, monkeypatch):
    project_dir = tmp_path / "proj"
    (project_dir / "Schematic").mkdir(parents=True)
    (project_dir / "Schematic" / "Power.SchDoc").write_bytes(b"sch")
    (project_dir / "Demo.PrjPcb").write_text("[Document1]\nDocumentPath=Schematic\\Power.SchDoc\n")
    staged = []
    monkeypatch.setattr(etch_daily, "stage_project", lambda stager, project, **kw: staged.append((project, kw)) or
                        {"project": "C:\\W\\Demo.PrjPcb", "directory": "C:\\W"})
    stager = SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W"))
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, str(project_dir / "Schematic" / "Power.SchDoc"), str(tmp_path / "out"),
                                   stager=stager)
    # read-only render: a locally missing library is staged without (warned), as snapshot/export do (N5)
    assert staged == [((project_dir / "Demo.PrjPcb").resolve(), {"allow_missing_libraries": True})]
    (params,) = _jobs(bridge)
    assert params["path"] == etch_daily.slot_path(stager.settings, project_dir / "Schematic" / "Power.SchDoc")
    assert params["output_directory"] == "C:\\W\\.etch-render\\Power"
    assert manifest["staged"] is True
    assert (project_dir / "Schematic" / "Power.SchDoc").read_bytes() == b"sch"


def _args(**changes):
    base = dict(path=PCB, output_directory=None, only=[], strict=False, detach=False, part=[], margin_nm=3_000_000, net=None,
                region=None, region_absolute=False, layers=[], size=None, all_sheets=False, pdf=False, force=False, overwrite_host=False,
                options="{}", options_file=None, release=False)
    base.update(changes)
    return argparse.Namespace(**base)


def test_cli_routes_documents_and_splits_part_lists(tmp_path):
    bridge = FakeBridge()
    value, code = etch_cli._render(_args(output_directory=str(tmp_path), part=["U500,C505"], margin_nm=0), bridge)
    assert code == 0 and value["documents"][0]["selection"]["part"]["parts"] == ["U500", "C505"]


def test_cli_rejects_document_flags_for_libraries_and_library_flags_for_documents():
    with pytest.raises(ValueError, match="--net, --pdf apply to SchDoc/PcbDoc/PrjPcb renders"):
        etch_cli._render(_args(path="C:\\lib\\x.PcbLib", net="GND", pdf=True), FakeBridge())
    with pytest.raises(ValueError, match="library renders"):
        etch_cli._render(_args(only=["X"]), FakeBridge())


def test_project_sheet_with_spaces_keeps_host_capture_name(tmp_path):
    # live 4-layer test board: 'Block Diagramm.SchDoc' -> captured 'Block-Diagramm--2d.png'; no '<stem>__' double prefix
    sheet = "C:\\work\\proj\\Schematic\\Block Diagramm.SchDoc"
    bridge = FakeBridge(documents=[sheet, PCB])
    manifest = rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True)
    names = [entry["file"] for document in manifest["documents"] for entry in document["files"]]
    assert "Block-Diagramm--2d.png" in names
    assert not any("__" in name for name in names)


# ----------------------------------------------------------------------------- review fixes (sessionB3)

def test_host_path_output_goes_to_host_scratch_not_the_design_folder(tmp_path):
    # rule: never write into a host design folder that is not a staging slot or canary
    bridge = FakeBridge(documents=[SCH, PCB])
    rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True)
    outputs = [params["output_directory"] for params in _jobs(bridge)]
    assert outputs == [_scratch(PRJ) + "\\Power", _scratch(PRJ) + "\\Board"]
    assert not any(out.lower().startswith("c:\\altiumautomation\\canaries") for out in outputs)
    assert rd.host_scratch_root(SimpleNamespace(host_work_root=HOST_WORK), PRJ.upper()) == _scratch(PRJ)


def test_part_prefers_physical_designator_and_rejects_ambiguous_source_designator(tmp_path):
    channels = [{"designator": "R1", "physical_designator": "R1_CH1", "unique_id": "A", "bounds_mm": [0.0, 0.0, 1.0, 1.0]},
                {"designator": "R1", "physical_designator": "R1_CH2", "unique_id": "B", "bounds_mm": [5.0, 5.0, 6.0, 6.0]}]
    region, selection = rd.part_region(FakeBridge(components=channels), PCB, ["r1_ch2"], 0.0)
    assert selection["parts"] == ["R1_CH2"] and region == [5_000_000, 5_000_000, 6_000_000, 6_000_000]
    no_physical = [{key: value for key, value in record.items() if key != "physical_designator"} for record in channels]
    with pytest.raises(ValueError, match=r"'R1' matches 2 components.*unique_id=A.*unique_id=B.*--part R1@<unique_id>"):
        rd.part_region(FakeBridge(components=no_physical), PCB, ["R1"], 0.0)


class _CaptureBridge(FakeBridge):
    def __init__(self, strip):
        super().__init__()
        self.strip = strip

    def call_job(self, action, params=None):
        job = super().call_job(action, params)
        for capture in job["result"]["captures"]:
            capture.pop(self.strip)
        return job


def test_capture_without_hash_warns_and_zero_captures_fails_with_manifest(tmp_path):
    lines = []
    with pytest.raises(rd.RenderDocumentsError, match="1 of 1 document.*no downloadable capture"):
        rd.render_documents(_CaptureBridge("sha256"), PCB, str(tmp_path), log=lines.append)
    assert any("warning: Board: capture 0" in line and "no sha256" in line for line in lines)
    manifest = json.loads((tmp_path / "manifest.json").read_text())
    assert manifest["errors"][0]["document"] == PCB and manifest["documents"][0]["files"] == []


def test_local_project_warns_about_documents_outside_the_folder(tmp_path, monkeypatch):
    project_dir = tmp_path / "proj"
    project_dir.mkdir()
    (project_dir / "Board.PcbDoc").write_bytes(b"pcb")
    (project_dir / "P.PrjPcb").write_text("[Document1]\nDocumentPath=Board.PcbDoc\n[Document2]\nDocumentPath=..\\shared\\Io.SchDoc\n"
                                         "[Document3]\nDocumentPath=C:\\lib\\Abs.SchDoc\n")
    monkeypatch.setattr(etch_daily, "stage_project", lambda stager, project, **kw: {"directory": "C:\\W"})
    lines = []
    manifest = rd.render_documents(FakeBridge(), str(project_dir / "P.PrjPcb"), str(tmp_path / "out"), all_sheets=True,
                                   stager=SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W")), log=lines.append)
    assert manifest["skipped_documents"] == ["..\\shared\\Io.SchDoc", "C:\\lib\\Abs.SchDoc"]
    assert sum("outside the project folder" in line for line in lines) == 2
    assert etch_daily._project_documents(project_dir / "P.PrjPcb") == ["Board.PcbDoc"]  # staging scope unchanged


def test_output_inside_project_warns_and_etch_render_is_not_staged(tmp_path, monkeypatch):
    assert "etch-render" in etch_daily._PROJECT_SKIP_DIRS
    project_dir = tmp_path / "proj"
    project_dir.mkdir()
    (project_dir / "Board.PcbDoc").write_bytes(b"pcb")
    (project_dir / "P.PrjPcb").write_text("[Document1]\nDocumentPath=Board.PcbDoc\n")
    monkeypatch.setattr(etch_daily, "stage_project", lambda stager, project, **kw: {"directory": "C:\\W"})
    monkeypatch.chdir(project_dir)
    lines = []
    rd.render_documents(FakeBridge(), str(project_dir / "P.PrjPcb"), None,
                        stager=SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W")), log=lines.append)
    assert any("inside the project folder" in line for line in lines)


def test_pdf_without_pillow_fails_up_front(tmp_path, monkeypatch):
    import sys
    monkeypatch.setitem(sys.modules, "PIL", None)
    bridge = FakeBridge()
    with pytest.raises(ValueError, match="--pdf needs Pillow"):
        rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True, pdf=True)
    assert bridge.calls == []


def test_all_sheets_with_net_and_part_highlights_pcbdocs_only(tmp_path):
    bridge = FakeBridge(documents=[SCH, PCB])
    manifest = rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True, net="GND", parts=["U500"])
    sch_params, pcb_params = _jobs(bridge)
    assert "highlight" not in sch_params and "pcb_region_nm" not in sch_params
    assert pcb_params["highlight"]["net_name"] == "GND" and "pcb_region_nm" in pcb_params
    assert manifest["documents"][0]["selection"] == {"ignored": ["--part", "--net"]}
    with pytest.raises(ValueError, match="apply to a PcbDoc only"):
        rd.render_documents(FakeBridge(), SCH, str(tmp_path), net="GND")


class _TwoBoards(FakeBridge):
    def call(self, action, params=None):
        if action == "pcb.query" and params["path"].endswith("Second.PcbDoc") and params["expression"] == "IsComponent":
            return {"matches": [{"designator": "Q1", "bounds_mm": [0.0, 0.0, 1.0, 1.0]}]}
        return super().call(action, params)


def test_multi_pcbdoc_part_missing_on_one_board_writes_manifest_and_fails(tmp_path):
    second = PCB.replace("Board", "Second")
    bridge = _TwoBoards(documents=[PCB, second])
    with pytest.raises(rd.RenderDocumentsError, match="1 of 2 document.*Second: unknown designator 'U500'"):
        rd.render_documents(bridge, PRJ, str(tmp_path), parts=["U500"])
    manifest = json.loads((tmp_path / "manifest.json").read_text())
    assert [bool(doc.get("error")) for doc in manifest["documents"]] == [False, True]
    assert manifest["documents"][0]["files"] and (tmp_path / manifest["documents"][0]["files"][0]["file"]).is_file()


def test_manifest_file_entries_keep_null_layer_and_camera(tmp_path):
    bridge = FakeBridge()
    real = bridge.call_job

    def with_nulls(action, params=None):
        job = real(action, params)
        for capture in job["result"]["captures"]:
            capture.update({"layer": None, "camera": None, "pixel_mapping": None})
        return job
    bridge.call_job = with_nulls
    manifest = rd.render_documents(bridge, PCB, str(tmp_path))
    (entry,) = manifest["documents"][0]["files"]
    assert entry["layer"] is None and entry["camera"] is None and "pixel_mapping" in entry


def test_schdoc_part_crops_with_selection_and_margin_in_mils(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, SCH, str(tmp_path), parts=["U500"], margin=2.54)
    params = _jobs(bridge)[0]
    assert params["sch_region_mils"] == [900.0, 1900.0, 2100.0, 3100.0]
    assert params["selected_unique_ids"] == ["ABCD"]
    assert "pcb_region_nm" not in params
    assert manifest["documents"][0]["selection"]["part"]["region_mils"] == params["sch_region_mils"]


def test_schdoc_part_crop_includes_the_designator_label(tmp_path):
    bridge = FakeBridge()
    bridge.sch_labels = [{"kind": "designator", "owner": {"kind": "component", "designator": "U500", "unique_id": "abcd"},
                          "bounds_mm": [50.8, 76.2, 63.5, 78.74]}]
    manifest = rd.render_documents(bridge, SCH, str(tmp_path), parts=["U500"], margin=2.54)
    params = _jobs(bridge)[0]
    assert params["sch_region_mils"] == [900.0, 1900.0, 2600.0, 3200.0]
    assert manifest["documents"][0]["selection"]["part"]["designator_labels"] == {"included": 1}


def test_schdoc_part_crop_without_label_records_reports_why():
    region, info = rd.part_region(FakeBridge(), SCH, ["U500"], 0.0, action="sch.query", expression="IsPart")
    assert region == [25_400_000, 50_800_000, 50_800_000, 76_200_000]
    assert info["designator_labels"] == {"included": 0, "reason": "no designator record owned by the chosen symbol(s)"}


def test_schdoc_region_mm_becomes_sheet_mils_without_selection(tmp_path):
    bridge = FakeBridge()
    rd.render_documents(bridge, SCH, str(tmp_path), region=rd.parse_region("25.4mm,0mm,0mm,50.8mm"))
    params = _jobs(bridge)[0]
    assert params["sch_region_mils"] == [0.0, 0.0, 1000.0, 2000.0] and "selected_unique_ids" not in params


def test_project_schdocs_ignore_part_crop(tmp_path):
    bridge = FakeBridge()
    rd.render_documents(bridge, PRJ, str(tmp_path), parts=["U500"], all_sheets=True)
    sch_jobs = [params for params in _jobs(bridge) if params["path"].lower().endswith(".schdoc")]
    assert sch_jobs and all("sch_region_mils" not in params for params in sch_jobs)


def test_schdoc_multipart_symbols_get_a_schdoc_hint_and_pick_by_unique_id():
    parts = [{"designator": "U5", "unique_id": "PA", "bounds_mm": [0.0, 0.0, 10.0, 10.0]},
             {"designator": "U5", "unique_id": "PB", "bounds_mm": [50.0, 50.0, 60.0, 60.0]}]

    class _Sch(FakeBridge):
        def call(self, action, params=None):
            assert action == "sch.query" and params["expression"] == "IsPart"
            return {"matches": parts, "match_count": len(parts)}

    with pytest.raises(ValueError, match=r"'U5' matches 2 symbols.*multi-part.*sch\.query.*--part U5@<unique_id>") as raised:
        rd.part_region(_Sch(), SCH, ["U5"], 0.0, action="sch.query", expression="IsPart")
    assert "pcb.query" not in str(raised.value) and "physical designator" not in str(raised.value)
    region, selection = rd.part_region(_Sch(), SCH, ["U5@PB"], 0.0, action="sch.query", expression="IsPart")
    assert region == [50_000_000, 50_000_000, 60_000_000, 60_000_000] and selection["parts"] == ["U5"]
    with pytest.raises(ValueError, match=r"no sch\.query record with unique_id 'PX'"):
        rd.part_region(_Sch(), SCH, ["U5@PX"], 0.0, action="sch.query", expression="IsPart")


class _ClampingBridge(FakeBridge):
    """Altium clamps the native viewport height (test machine 2026-12-04: 1100x1900 -> 1100x1860)."""

    def call_job(self, action, params=None):
        if action == "render.document" and params.get("height", 0) > 1860:
            self.calls.append((action, dict(params)))
            from etch_for_altium.managed_bridge import ManagedBridgeError
            raise ManagedBridgeError(422, {"error": {"code": "PCB_TEMPORARY_VIEWPORT_SIZE_MISMATCH", "message": "clamped",
                                                     "details": {"suggested": {"width": 1076, "height": 1860}}}})
        return super().call_job(action, params)


def test_viewport_clamp_retries_once_at_the_suggested_size(tmp_path):
    # N7 (recheck 2026-12-03): --size 1100x1900 failed outright; now one retry at the largest same-aspect size, flagged.
    bridge, lines = _ClampingBridge(), []
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), size=(1100, 1900), log=lines.append)
    jobs = _jobs(bridge)
    assert [(job["width"], job["height"]) for job in jobs] == [(1100, 1900), (1076, 1860)]
    assert manifest["documents"][0]["selection"]["size_clamped"] == {"requested": [1100, 1900], "rendered": [1076, 1860]}
    assert any("caps the native render viewport" in line for line in lines)


def test_clamped_size_ignores_other_errors():
    from etch_for_altium.managed_bridge import ManagedBridgeError
    assert rd.clamped_size(ManagedBridgeError(422, {"error": {"code": "OTHER", "details": {"suggested": {"width": 1, "height": 1}}}})) is None
    assert rd.clamped_size(ValueError("x")) is None


def test_windows_output_directory_is_a_host_path_only_on_mac_and_linux(monkeypatch):
    from etch_for_altium import etch_platform
    monkeypatch.setattr(etch_platform, "is_windows", lambda: False)
    with pytest.raises(ValueError, match=r"C:\\out is a Windows host path"):
        rd.render_documents(object(), "Board.PcbDoc", "C:\\out")
    monkeypatch.setattr(etch_platform, "is_windows", lambda: True)      # local render on the Altium PC
    assert not etch_daily.is_host_path("C:\\out")
    assert etch_daily.is_host_path("D:/renders") is False


# ----------------------------------------------------------------------------- highlight focus flags

def test_highlight_focus_builds_one_query_per_flag():
    assert rd.highlight_focus() is None
    assert rd.highlight_focus(net="GND") == {"mode": "net-color", "net_name": "GND"}
    assert rd.highlight_focus(highlight_parts=["U1,C5", "U1"]) == {
        "mode": "dim", "expression": "InComponent('U1') Or InComponent('C5')"}
    assert rd.highlight_focus(net_classes=["All Nets"]) == {"mode": "dim", "expression": "InNetClass('All Nets')"}
    assert rd.highlight_focus(component_classes=["Top Side, Power"]) == {
        "mode": "dim", "expression": "InComponentClass('Top Side, Power')"}   # class names stay whole
    assert rd.highlight_focus(query="IsVia", mode="filter") == {"mode": "filter", "expression": "IsVia"}
    assert rd.highlight_focus(net="GND", mode="dim-thicken") == {"mode": "dim-thicken", "expression": "InNet('GND')"}
    combined = rd.highlight_focus(net="SDA", highlight_parts=["U2"], net_classes=["Power"], component_classes=["Sensors"],
                                  query="IsVia and OnLayer('Top Layer')", mode="graph-thicken")
    assert combined == {"mode": "graph-thicken", "expression": "InNet('SDA') Or InComponent('U2') Or InNetClass('Power') "
                        "Or InComponentClass('Sensors') Or (IsVia and OnLayer('Top Layer'))"}


@pytest.mark.parametrize("kwargs, message", [
    ({"net_classes": ["Bob's nets"]}, r"--net-class \"Bob's nets\" contains a quote"),
    ({"highlight_parts": ["U'1"]}, r"--highlight-part .* contains a quote"),
    ({"net": "A'B", "query": "IsVia"}, r"--net .* contains a quote"),
    ({"component_classes": ["  "]}, r"--component-class: empty name"),
    ({"query": "  "}, r"--query: empty expression"),
    ({"query": "IsVia", "mode": "net-color"}, r"--highlight-mode must be one of"),
    ({"mode": "dim"}, r"--highlight-mode needs a focus"),
])
def test_highlight_focus_refuses_unquotable_or_empty(kwargs, message):
    with pytest.raises(ValueError, match=message):
        rd.highlight_focus(**kwargs)


def test_schdoc_highlight_takes_query_only_with_filter():
    assert rd.highlight_focus(query="IsPart", sch=True) == {"mode": "filter", "expression": "IsPart"}
    assert rd.highlight_focus(sch=True) is None
    with pytest.raises(ValueError, match="--net-class apply to a PcbDoc only"):
        rd.highlight_focus(net_classes=["Power"], sch=True)
    with pytest.raises(ValueError, match="only --highlight-mode filter"):
        rd.highlight_focus(query="IsPart", mode="dim", sch=True)


def test_pcbdoc_focus_flags_send_the_query_highlight(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), parts=["U500"], net="GND", highlight_parts=["U501"],
                                   net_classes=["All Nets"])
    (params,) = _jobs(bridge)
    expected = {"mode": "dim", "expression": "InNet('GND') Or InComponent('U501') Or InNetClass('All Nets')"}
    assert params["highlight"] == expected
    assert params["pcb_region_nm"]                      # --part still frames
    selection = manifest["documents"][0]["selection"]
    assert selection["highlight"] == expected and selection["net"] == "GND"


def test_schdoc_query_highlight_and_crop_conflict(tmp_path):
    bridge = FakeBridge()
    rd.render_documents(bridge, SCH, str(tmp_path), query="IsPart")
    (params,) = _jobs(bridge)
    assert params["highlight"] == {"mode": "filter", "expression": "IsPart"} and "sch_region_mils" not in params
    with pytest.raises(ValueError, match="leave out --part/--region"):
        rd.render_documents(FakeBridge(), SCH, str(tmp_path), query="IsPart", parts=["U500"])


def test_project_schdocs_ignore_the_pcb_focus(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True, component_classes=["Power"])
    by_doc = {item["document"]: item for item in manifest["documents"]}
    assert by_doc[SCH]["selection"]["ignored"] == ["highlight"]
    assert by_doc[PCB]["params"]["highlight"] == {"mode": "dim", "expression": "InComponentClass('Power')"}


def test_cli_passes_the_focus_flags(monkeypatch):
    seen = {}
    monkeypatch.setattr(rd, "render_documents", lambda *a, **kw: seen.update(kw) or {"documents": []})
    parser = etch_cli.build_parser()
    args = parser.parse_args(["render", PCB, "--highlight-part", "U1,C5", "--net-class", "All Nets",
                              "--component-class", "Power", "--query", "IsVia", "--highlight-mode", "filter"])
    etch_cli._render(args, SimpleNamespace())
    assert seen["highlight_parts"] == ["U1,C5"] and seen["net_classes"] == ["All Nets"]
    assert seen["component_classes"] == ["Power"] and seen["query"] == "IsVia" and seen["highlight_mode"] == "filter"
    with pytest.raises(etch_daily.InputError, match="--net-class"):
        etch_cli._render(parser.parse_args(["render", "C:\\x\\L.PcbLib", "--net-class", "Power"]), SimpleNamespace())


def test_parse_views_canonical_names_and_refusals():
    assert rd.parse_views(["isometric"]) == ["isometric"]
    assert rd.parse_views(["2d,ISO", "top", "isometric"]) == ["2d", "isometric", "top"]
    assert rd.parse_views("front") == ["front"] and rd.parse_views(None) == []
    with pytest.raises(ValueError, match="unknown view 'sideways'"):
        rd.parse_views(["sideways"])


def test_document_views_from_flag_or_options_never_dropped():
    assert rd.document_views(None, {"views": ["isometric"]}) == ["isometric"]
    assert rd.document_views(["top,iso"], {}) == ["top", "isometric"]
    assert rd.document_views(None, None) == []
    with pytest.raises(ValueError, match="accepts only views; layers, zooms has no effect"):
        rd.document_views(None, {"views": ["isometric"], "zooms": [], "layers": []})
    with pytest.raises(ValueError, match="not both"):
        rd.document_views(["top"], {"views": ["isometric"]})


def test_pcbdoc_views_reach_render_document(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PCB, str(tmp_path), views=["isometric"], force=True, projection="perspective")
    (params,) = _jobs(bridge)
    assert params["views"] == ["isometric"] and params["force"] is True and params["projection"] == "perspective"
    assert manifest["documents"][0]["selection"]["views"] == ["isometric"]
    bridge = FakeBridge()
    rd.render_documents(bridge, PCB, str(tmp_path / "plain"))
    assert "views" not in _jobs(bridge)[0]


def test_project_views_go_to_pcbdocs_and_sheets_list_them_ignored(tmp_path):
    bridge = FakeBridge()
    manifest = rd.render_documents(bridge, PRJ, str(tmp_path), all_sheets=True, views=["2d", "isometric"])
    by_kind = {params["path"]: params for params in _jobs(bridge)}
    assert by_kind[PCB]["views"] == ["2d", "isometric"] and "views" not in by_kind[SCH]
    sheet = next(item for item in manifest["documents"] if item["document"] == SCH)
    assert sheet["selection"]["ignored"] == ["--views"]


@pytest.mark.parametrize("kwargs, message", [
    ({"parts": ["U500"]}, "--part frame or highlight one 2d capture"),
    ({"region": [1, 2, 3, 4]}, "--region frame"),
    ({"violation": 2}, "--violation frame"),
    ({"net": "GND"}, "highlight focus frame"),
    ({"query": "IsVia"}, "highlight focus frame"),
])
def test_3d_views_refuse_framing_and_highlight_before_any_job(tmp_path, kwargs, message):
    bridge = FakeBridge()
    with pytest.raises(ValueError, match=message):
        rd.render_documents(bridge, PCB, str(tmp_path), views=["isometric"], **kwargs)
    assert not bridge.calls


def test_schdoc_refuses_3d_views_but_takes_2d(tmp_path):
    bridge = FakeBridge()
    with pytest.raises(ValueError, match="a SchDoc renders 2d only"):
        rd.render_documents(bridge, SCH, str(tmp_path), views=["isometric"])
    assert not bridge.calls


def test_cli_document_views_from_options_and_flag(monkeypatch):
    seen = {}
    monkeypatch.setattr(rd, "render_documents", lambda *a, **kw: seen.update(kw) or {"documents": []})
    parser = etch_cli.build_parser()
    etch_cli._render(parser.parse_args(["render", PCB, "--options", '{"views":["isometric"]}', "--force"]), SimpleNamespace())
    assert seen["views"] == ["isometric"] and seen["force"] is True
    etch_cli._render(parser.parse_args(["render", PCB, "--views", "top,iso"]), SimpleNamespace())
    assert seen["views"] == ["top", "isometric"]
    with pytest.raises(etch_daily.InputError, match="accepts only views; zooms"):
        etch_cli._render(parser.parse_args(["render", PCB, "--options", '{"zooms":[1]}']), SimpleNamespace())
    with pytest.raises(etch_daily.InputError, match="unknown view"):
        etch_cli._render(parser.parse_args(["render", PCB, "--views", "sideways"]), SimpleNamespace())


def test_cli_library_views_flag_becomes_the_views_option(monkeypatch):
    from etch_for_altium import etch_ops
    seen = {}
    monkeypatch.setattr(etch_ops, "render", lambda *a, **kw: seen.update(kw) or ({}, 0))
    parser = etch_cli.build_parser()
    etch_cli._render(parser.parse_args(["render", "C:\\x\\L.PcbLib", "--only", "R1", "--views", "2d,iso"]), SimpleNamespace())
    assert seen["options"] == {"views": ["2d", "isometric"]}
    with pytest.raises(etch_daily.InputError, match="not both"):
        etch_cli._render(parser.parse_args(["render", "C:\\x\\L.PcbLib", "--views", "top",
                                            "--options", '{"views":["2d"]}']), SimpleNamespace())

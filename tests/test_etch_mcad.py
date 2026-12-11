import copy
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_board, etch_mcad

SAMPLE = Path(__file__).parent / "fixtures" / "mcad-native-sample.json"


@pytest.fixture()
def native() -> dict:
    return json.loads(SAMPLE.read_text())


def test_exchange_frame_and_sections(native):
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    assert exchange["schema"] == etch_mcad.SCHEMA and exchange["units"] == "mm"
    outline = exchange["board"]["outline"]
    assert [segment["type"] for segment in outline] == ["line", "arc"] * 4
    arc = outline[1]
    assert arc["radius"] == pytest.approx(2.0, abs=1e-5)
    assert arc["end"] == pytest.approx([15.35, -32.9], abs=1e-5)      # the other arc endpoint, for chaining
    assert {(row["id"], row["owner"]) for row in exchange["holes"] if row["owner"] == "mcad"} == {("MH1", "mcad")}
    assert [row["id"] for row in exchange["cutouts"]] == ["SLOT1"]
    lid = next(row for row in exchange["keepouts"] if row["owner"] == "mcad")
    assert lid["id"] == "LID" and len(lid["polygon"]) == 4
    assert {"arc", "line"} <= {key for row in exchange["keepouts"] for key in row}
    r15 = next(row for row in exchange["components"] if row["designator"] == "R15")
    assert r15["bounds"][3] - r15["bounds"][1] < 1.0                 # footprint extent, not designator text


def test_round_trip_is_a_no_op(native):
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    params = etch_mcad.to_native(exchange, native["origin_nm"])
    current = etch_mcad.to_native(etch_mcad.to_exchange(native, ""), native["origin_nm"], ("cutouts", "holes", "keepouts"))
    for section in ("cutouts", "holes", "keepouts"):
        assert etch_board.same(etch_mcad._by_id(params[section]), etch_mcad._by_id(current[section]))
    assert etch_mcad._same_outline(params["outline"], native["outline"])
    # ECAD-owned rows never come back as writes
    assert all(row["id"] != "" for row in params["cutouts"] + params["holes"] + params["keepouts"])
    assert [row["id"] for row in params["holes"]] == ["MH1"]


def test_import_frame_offsets_by_origin(native):
    exchange = {"schema": etch_mcad.SCHEMA, "units": "mm",
                "holes": [{"id": "M3", "at": [1.5, -2.0], "diameter": 3.2, "plated": True, "pad_diameter": 6.0}]}
    params = etch_mcad.to_native(exchange, [1_000_000, 2_000_000])
    assert params == {"holes": [{"id": "M3", "at_nm": [2_500_000, 0], "hole_nm": 3_200_000, "pad_nm": 6_000_000, "plated": True}]}


def test_absent_sections_are_left_alone():
    params = etch_mcad.to_native({"schema": etch_mcad.SCHEMA, "cutouts": []}, [0, 0])
    assert params == {"cutouts": []}                                   # present but empty: remove mcad cutouts


def test_rejects_other_files():
    with pytest.raises(ValueError):
        etch_mcad.to_native({"schema": "something-else"}, [0, 0])
    bad = {"schema": etch_mcad.SCHEMA, "board": {"outline": [{"type": "spline", "start": [0, 0]}]}}
    with pytest.raises(ValueError, match="line or arc"):
        etch_mcad.to_native(copy.deepcopy(bad), [0, 0])


def test_height_zones_round_trip(native):
    native = copy.deepcopy(native)
    ox, oy = native["origin_nm"]
    native["height_zones"] = [
        {"room": "MCAD_H_LID", "owner": "mcad", "rule": "MCAD_H_LID_Height", "side": "top",
         "points_nm": [[ox, oy], [ox + 10_000_000, oy], [ox + 10_000_000, oy + 5_000_000]],
         "max_height_nm": 1_500_000, "min_height_nm": 0},
        {"room": "USB", "owner": "ecad", "rule": "USB_H", "side": "bottom", "points_nm": [[ox, oy]] * 3,
         "max_height_nm": 3_000_000, "min_height_nm": 0}]
    exchange = etch_mcad.to_exchange(native, "B.PcbDoc")
    assert exchange["height_zones"][0] == {"id": "LID", "owner": "mcad", "side": "top",
                                           "polygon": [[0.0, 0.0], [10.0, 0.0], [10.0, 5.0]], "max_height": 1.5, "min_height": 0.0}
    assert exchange["height_zones"][1]["id"] == "USB"
    params = etch_mcad.to_native(exchange, native["origin_nm"], ("height_zones",))
    assert params == {"height_zones": [{"id": "LID", "points_nm": native["height_zones"][0]["points_nm"], "side": "top",
                                        "max_height_nm": 1_500_000, "min_height_nm": 0}]}


# MCAD-HOSTPATH1: `etch mcad import` takes a host .PrjPcb like `etch board` (BOARD-HOSTPATH1): same resolver.
HOST_PROJECT = "C:\\Etch\\instances\\w\\B1\\B1.PrjPcb"
HOST_PCB = "C:\\Etch\\instances\\w\\B1\\B1.PcbDoc"


class _HostBridge:
    def __init__(self, native: dict, documents=("B1.SchDoc", "B1.PcbDoc")):
        self.native = native
        self.calls: list = []
        self.documents = [f"C:\\Etch\\instances\\w\\B1\\{name}" for name in documents]

    def call(self, action, params):
        self.calls.append((action, params))
        if action == "project.inspect":
            return {"result": {"projects": [{"path": HOST_PROJECT, "documents": [{"path": p} for p in self.documents]}]}}
        if action == "pcb.mcad.inspect":
            return {"result": copy.deepcopy(self.native)}
        if action == "pcb.mcad.apply":
            return {"result": {"counts": {"outline": 1}}}
        return {"result": {}}


def _host_stager(monkeypatch):
    from types import SimpleNamespace
    from etch_for_altium import etch_daily

    def refuse(*args, **kwargs):
        raise AssertionError("a host project is neither staged nor pulled")
    monkeypatch.setattr(etch_daily, "stage_project", refuse)
    monkeypatch.setattr(etch_daily, "pull_project", refuse)
    monkeypatch.setattr(etch_daily, "is_host_path", lambda path: etch_daily.is_native_path(path))
    return SimpleNamespace(settings=SimpleNamespace(host_work_root="C:\\W"), remote_sha256=lambda native: "ab" * 32)


def _shifted_outline(native: dict, tmp_path: Path) -> Path:
    exchange = etch_mcad.to_exchange(native, "B1.PcbDoc")
    for segment in exchange["board"]["outline"]:
        for key in ("start", "end", "center"):
            if isinstance(segment.get(key), list):
                segment[key] = [segment[key][0] + 1.0, segment[key][1]]
    path = tmp_path / "B1.mcad.json"
    path.write_text(json.dumps(exchange))
    return path


def test_host_import_applies_through_the_host_pcbdoc_and_pulls_nothing(native, tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    bridge = _HostBridge(native)
    summary = etch_mcad.import_(bridge, stager, HOST_PROJECT, _shifted_outline(native, tmp_path), sections=("outline",))
    assert summary["pcb"] == HOST_PCB and summary["applied"] is True and "pulled" not in summary
    applied = [params for action, params in bridge.calls if action == "pcb.mcad.apply"]
    assert applied[0]["path"] == HOST_PCB and applied[0]["expected_sha256"] == "ab" * 32 and "outline" in applied[0]


def test_host_import_dry_run_with_pcb_flag_reads_the_host_pcbdoc(native, tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    bridge = _HostBridge(native)
    summary = etch_mcad.import_(bridge, stager, HOST_PROJECT, _shifted_outline(native, tmp_path),
                                pcb="Layout/B1.PcbDoc", sections=("outline",), dry_run=True)
    assert summary["applied"] is False and summary["changes"] == {"outline": len(native["outline"])}
    assert bridge.calls == [("pcb.mcad.inspect", {"path": "C:\\Etch\\instances\\w\\B1\\Layout\\B1.PcbDoc"})]


@pytest.mark.parametrize("documents, count", [(("B1.SchDoc",), 0), (("A.PcbDoc", "B.PcbDoc"), 2)])
def test_host_import_refuses_zero_or_several_pcbdocs(native, tmp_path, monkeypatch, documents, count):
    from etch_for_altium import etch_daily
    stager = _host_stager(monkeypatch)
    bridge = _HostBridge(native, documents)
    with pytest.raises(etch_daily.InputError, match=f"etch mcad on a host project needs --pcb.*lists {count} PcbDocs"):
        etch_mcad.import_(bridge, stager, HOST_PROJECT, _shifted_outline(native, tmp_path), sections=("outline",))
    assert not [action for action, _params in bridge.calls if action.startswith("pcb.mcad")]


def test_host_path_that_is_not_a_prjpcb_is_refused(native, tmp_path, monkeypatch):
    stager = _host_stager(monkeypatch)
    with pytest.raises(ValueError, match="takes the local or host .PrjPcb"):
        etch_mcad.import_(_HostBridge(native), stager, HOST_PCB, _shifted_outline(native, tmp_path))


def test_local_import_still_stages_and_pulls_back(native, tmp_path, monkeypatch):
    from types import SimpleNamespace
    from etch_for_altium import etch_daily
    project = tmp_path / "L.PrjPcb"
    project.write_text("[Document1]\nDocumentPath=L.PcbDoc\n")
    (tmp_path / "L.PcbDoc").write_bytes(b"x")
    seen = []
    monkeypatch.setattr(etch_daily, "stage_project", lambda stager, local, **kw: seen.append(("stage", local))
                        or {"project": "C:\\W\\L\\L.PrjPcb", "directory": "C:\\W\\L"})
    monkeypatch.setattr(etch_daily, "slot_path", lambda settings, local: "C:\\W\\L\\L.PcbDoc")
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, local: seen.append(("pull", local)) or ["L.PcbDoc"])
    stager = SimpleNamespace(settings=None, remote_sha256=lambda native: "cd" * 32)
    bridge = _HostBridge(native)
    summary = etch_mcad.import_(bridge, stager, str(project), _shifted_outline(native, tmp_path), sections=("outline",))
    assert summary["pcb"] == "C:\\W\\L\\L.PcbDoc" and summary["pulled"] == ["L.PcbDoc"]
    assert [kind for kind, _local in seen] == ["stage", "pull"]
    assert not [action for action, _params in bridge.calls if action == "project.inspect"]


def test_mcp_mcad_import_passes_a_host_project_through(tmp_path, monkeypatch):
    from etch_for_altium import mcp_server
    seen = []
    monkeypatch.setattr(etch_mcad, "import_", lambda bridge, stager, project, exchange, **kw:
                        seen.append((project, exchange, kw["pcb"])) or {"applied": False})
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: None)
    exchange = tmp_path / "x.mcad.json"
    reply = mcp_server._daily_mcad(object(), {"mode": "import", "project": HOST_PROJECT, "exchange": str(exchange),
                                              "pcb": "B1.PcbDoc"}, print)
    assert reply["exit_code"] == 0 and seen == [(HOST_PROJECT, exchange, "B1.PcbDoc")]
    tool = next(item for item in mcp_server.TOOLS if item["name"] == "etch_mcad")
    assert "host" in tool["inputSchema"]["properties"]["project"]["description"]

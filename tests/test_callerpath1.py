"""CALLERPATH1: relative INPUT paths of the CLI (plan-copper --desired/--actual first, then every file/dir input
option) resolve against the caller's directory (ETCH_CALLER_CWD) like RECEIPTFIX1's --out; the default output folders
of `etch sync` and `etch mcad export` land in the caller's directory too."""
from __future__ import annotations

import json
from pathlib import Path
from types import SimpleNamespace

import pytest

from etch_for_altium import etch_cli, etch_daily, etch_mcad, etch_ops


@pytest.fixture
def caller(monkeypatch, tmp_path):
    runner, home = tmp_path / "runner", tmp_path / "caller"
    runner.mkdir(); home.mkdir()
    monkeypatch.chdir(runner)
    monkeypatch.setenv("ETCH_CALLER_CWD", str(home))
    return runner, home


def _parse(argv):
    parser = etch_cli._main(argv, parser_only=True)
    args, _ = parser.parse_known_args(argv)
    return etch_cli._caller_inputs(args)


def test_plan_copper_reads_relative_inputs_from_the_caller_cwd(caller, capsys):
    from test_copper_apply import BOARD, resources
    _, home = caller
    for name in ("desired.json", "actual.json"):
        (home / name).write_text(json.dumps(resources(BOARD)), encoding="utf-8")
    code = etch_cli.main(["plan-copper", "--desired", "desired.json", "--actual", "actual.json", "--json"])
    assert "COPPER_INPUT_NOT_FOUND" not in capsys.readouterr().err
    assert code == 0


@pytest.mark.parametrize("argv, expected", [
    (["plan-copper", "--desired", "d.json", "--actual", "a.json", "--prior-state", "p.json", "--moved-pads", "m.json",
      "--output", "o.json"],
     {"desired": "d.json", "actual": "a.json", "prior_state": "p.json", "moved_pads": "m.json", "output": "o.json"}),
    (["apply-copper", "C:/b.PcbDoc", "--plan", "plan.json", "--plan-hash", "h", "--desired", "d.json"],
     {"plan": "plan.json", "desired": "d.json"}),
    (["sync", "p.PrjPcb"], {"project": "p.PrjPcb"}),
    (["mcad", "import", "p.PrjPcb", "ex.json"], {"project": "p.PrjPcb", "exchange": "ex.json"}),
    (["pcb", "route", "apply", "C:/b.PcbDoc", "--plan", "r.json"], {"plan": "r.json"}),
    (["pcb", "stitch", "plan", "C:/b.PcbDoc", "--spec", "s.yaml"], {"spec": "s.yaml"}),
    (["call", "x.y", "--params-file", "p.json"], {"params_file": "p.json"}),
    (["pull", "lib.SchLib", "--bundle", "b.json", "--options-file", "o.json"],
     {"path": "lib.SchLib", "bundle": "b.json", "options_file": "o.json"}),
    (["design", "compile", "board.py", "-o", "ir.json"], {"source": "board.py"}),
])
def test_relative_inputs_use_the_caller_cwd(caller, argv, expected):
    _, home = caller
    args = _parse(argv)
    for dest, name in expected.items():
        assert Path(getattr(args, dest)) == home / name, dest


def test_list_inputs_use_the_caller_cwd(caller):
    _, home = caller
    args = _parse(["ipc", "a.csv", "C:/host/b.csv"])
    assert [str(item) for item in args.inputs] == [str(home / "a.csv"), "C:/host/b.csv"]


def test_absolute_host_and_unset_inputs_are_kept(caller, tmp_path, monkeypatch):
    absolute = tmp_path / "abs.json"
    args = _parse(["plan-copper", "--desired", str(absolute), "--actual", "C:/work/a.json"])
    assert args.desired == str(absolute) and args.actual == "C:/work/a.json" and args.prior_state is None
    assert isinstance(_parse(["sync", "p.PrjPcb", "--out", "o"]).project, str)
    monkeypatch.delenv("ETCH_CALLER_CWD")
    assert _parse(["plan-copper", "--desired", "d.json", "--actual", "a.json"]).desired == "d.json"


def test_ambiguous_source_moves_only_when_the_file_is_in_the_caller_cwd(caller):
    _, home = caller
    assert _parse(["pcb", "geometry", "board.json"]).source == "board.json"
    (home / "board.json").write_text("{}", encoding="utf-8")
    assert Path(_parse(["pcb", "geometry", "board.json"]).source) == home / "board.json"


def test_sync_default_outputs_land_in_the_caller_cwd(caller, monkeypatch):
    runner, home = caller
    project = home / "p.PrjPcb"
    project.write_text("", encoding="utf-8")
    seen = {}
    monkeypatch.setattr(etch_daily, "slot_path", lambda settings, local: "slot")
    monkeypatch.setattr(etch_ops, "_listed_pcbdocs", lambda local: ([], []))
    monkeypatch.setattr(etch_ops, "check", lambda *a, **k: {"passed": True, "errors": 0, "warnings": 0, "drc": []})

    def package(bridge, stager, local, package_name, *, destination, **_):
        seen["destination"] = destination
        return {"files": [], "passed": True, "outputs": []}
    monkeypatch.setattr(etch_ops, "output_package", package)
    stager = SimpleNamespace(settings=None, remote_sha256=lambda path: None)
    etch_ops.sync(None, stager, str(project), outputs_package="default", log=lambda line: None)
    assert Path(seen["destination"]) == home / "etch-outputs" / "p"


def test_mcad_export_default_folder_is_in_the_caller_cwd(caller, monkeypatch):
    runner, home = caller
    monkeypatch.setattr(etch_mcad, "_resolve", lambda stager, project, pcb: (home / "p.PrjPcb", home / "p.PcbDoc",
                                                                            "C:/p.PcbDoc"))

    class Stop(Exception):
        pass

    def call(action, params):
        raise Stop()
    with pytest.raises(Stop):
        etch_mcad.export(SimpleNamespace(call=call), None, "p.PrjPcb")
    assert (home / "etch-outputs" / "p" / "MCAD").is_dir()
    assert not (runner / "etch-outputs").exists()

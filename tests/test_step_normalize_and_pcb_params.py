"""Vendor STEP normalization on apply, PCB-side component parameters in etch export/diff."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_design, library_state
from test_etch_daily_cli import WORK, _fake_normalize, actions, env, host, run  # noqa: F401  (fixtures)
from test_library_ir_workflow import STEP, _model_repo

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"
DESIRED = (WORK + "\\hardware\\altium\\library-ir\\desired\\lib.pcblib.json").lower()


def _altium_copy(raw: bytes) -> bytes:
    """What Altium's STEP writer makes of the vendor file: same geometry, its own header and record layout."""
    return raw.replace(b"vendor model", b"Altium re-export").replace(b"#1 = NEXT", b"#1=NEXT")


# --------------------------------------------------------------------------- 1: vendor STEP normalization
def test_apply_swaps_a_vendor_step_for_altiums_copy_before_the_desired_is_sent(host, env, capsys):
    host.handlers["library.model.normalize"] = lambda params: _fake_normalize(host, params, _altium_copy)
    library, desired = _model_repo(env, {"model_path": "m.step"})
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    vendor = library_state.semantic_step_hash(STEP.encode())
    altium = library_state.semantic_step_hash(_altium_copy(STEP.encode()))
    assert vendor != altium
    staged = json.loads(host.files[DESIRED])
    assert staged["assets"] == [{"kind": "step", "path": altium + ".step", "sha256": altium}]
    body = staged["resources"][0]["spec"]["primitives"][0]
    assert body["model_sha256"] == altium and body["model_path"] == altium + ".step"
    assert staged["content_hash"] == library_state.content_hash(staged)
    # the raw vendor file went up first, Altium's copy sits beside it under its identity
    assert any(key.endswith("\\m.step") for key in host.files) and any(key.endswith(altium + ".step") for key in host.files)
    assert len(host.normalized) == 1
    assert "normalized model m.step -> Altium's copy" in err and "your file is unchanged" in err
    assert json.loads(desired.read_text())["assets"] == [{"path": "m.step"}]      # the user's bundle is not rewritten


def test_altiums_own_copy_is_left_alone(host, env, capsys):
    library, desired = _model_repo(env, {"model_path": "m.step"})
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    staged = json.loads(host.files[DESIRED])
    assert staged["assets"][0]["path"] == "m.step" and "normalized model" not in err
    assert len(host.normalized) == 1 and "library.model.normalize" not in actions(host)


def test_no_restamp_sends_the_bundle_as_written(host, env, capsys):
    host.handlers["library.model.normalize"] = lambda params: _fake_normalize(host, params, _altium_copy)
    semantic = library_state.semantic_step_hash(STEP.encode())
    library, desired = _model_repo(env, {"model_path": "m.step", "model_sha256": semantic})
    bundle = json.loads(desired.read_text())
    bundle["assets"] = [{"path": "m.step", "kind": "step", "sha256": semantic}]
    desired.write_text(json.dumps(bundle))
    run(host, env, "apply", str(library), str(desired), "--no-restamp")
    capsys.readouterr()
    assert host.normalized == []


def test_native_normalize_is_a_registered_read_that_opens_no_document():
    source = (NATIVE / "LibraryModelNormalize.cs").read_text()
    assert '"library.model.normalize" => LibraryModelActions.Normalize(parameters),' in (NATIVE / "ManagedActions.cs").read_text()
    assert 'new("library.model.normalize", "library", "available", false,' in (NATIVE / "CapabilityCatalog.cs").read_text()
    for call in ("ModelFactory_FromFilename(body, current, false)", "SetModel(body, model)", "body.SaveModelToFile(exported)",
                 "StepSemanticIdentity.HashFile(exported)", "MODEL_NORMALIZE_NOT_STABLE"):
        assert call in source
    for forbidden in ("OpenDocument", "DoFileSave", "DM_OpenProject", "GetDocumentByPath"):
        assert forbidden not in source


# --------------------------------------------------------------------------- 2: PCB-side component parameters
def _state(pcb: dict[str, dict] | None) -> dict:
    placement = {"rooms": {"components": [{"designator": d, "x_nm": 0, "y_nm": 0, "rotation_deg": 0}
                                          for d in ("R1", "U1")]}}
    if pcb is not None:
        placement["component_parameters"] = {"components": [{"designator": d, "parameters": p} for d, p in pcb.items()]}
    return {"state": {"project_path": "C:\\x\\p.PrjPcb", "scope_values": {"pcb-geometry-placement:C:\\x\\b.PcbDoc": placement}}}


def test_export_carries_pcb_parameters_and_diff_reports_them_per_parameter():
    before = etch_design.normalize(_state({"R1": {"Value": "10k", "Tol": "1%"}, "U1": {"Empty": ""}}))
    after = etch_design.normalize(_state({"R1": {"Value": "12k", "Power": "0.1W"}, "U1": {}}))
    assert before["version"] == etch_design.VERSION == "1.6.0" and before["board"]["pcb_parameters_reported"] is True
    assert before["components"]["R1"]["pcb_parameters"] == {"Tol": "1%", "Value": "10k"}
    assert before["components"]["U1"]["pcb_parameters"] == {}                   # empty values are dropped
    changes = etch_design.diff(before, after)
    assert changes["version"] == etch_design.DIFF_VERSION == "1.5.0" and changes["pcb_parameters_compared"] is True
    assert changes["components_changed"] == [{"designator": "R1", "changes": {"pcb_parameters": {
        "added": {"Power": "0.1W"}, "removed": {"Tol": "1%"}, "changed": {"Value": {"before": "10k", "after": "12k"}}}}}]
    assert changes["board_changed"] == []
    text = etch_design.format_diff(changes)
    assert 'R1: pcb parameters +Power="0.1W", -Tol, Value "10k" -> "12k"' in "\n".join(text)


def test_diff_against_an_export_without_pcb_parameters_reports_none():
    old = etch_design.normalize(_state(None))
    new = etch_design.normalize(_state({"R1": {"Value": "10k"}}))
    assert "pcb_parameters_reported" not in old["board"]
    changes = etch_design.diff(old, new)
    assert changes["pcb_parameters_compared"] is False and changes["components_changed"] == []
    assert changes["board_changed"] == []


def test_native_placement_scope_reads_pcb_component_parameters():
    state = (NATIVE / "DesignStateActions.cs").read_text()
    rooms = (NATIVE / "RoomActions.cs").read_text()
    assert "component_parameters = RoomActions.ComponentParameters(client, path)" in state
    assert 'internal const string StateVersion = "2.4.0";' in state
    assert "IPCB_ParametersFactoryHelper.CreatePrimitiveParameters(factory, component.Component, \"\")" in rooms
    assert "guard.Seal(" in rooms.split("internal static object ComponentParameters(")[1].split("internal static object Apply(")[0]

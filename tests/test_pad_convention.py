"""etch-default 1.3.0 pad shape (footprint.pad_shape): rounded lands on leaded and QFN/DFN signal pins, the exposed
pad rectangular; the IPC batch post-step and the footprint lint (docs/DRAWING-PROFILE.md)."""
import json

from etch_for_altium import drawing_profile as dp
from etch_for_altium import etch_ops, pad_convention
from etch_for_altium.footprint_quality import lint_footprint_bundle
from etch_for_altium.library_form import expand


def _pad(designator, x, y, w, h, shape="rectangular", **extra):
    return {"kind": "pad", "designator": designator, "layer": "Top Layer", "x": f"{x}mm", "y": f"{y}mm",
            "x_size": f"{w}mm", "y_size": f"{h}mm", "shape": shape, **extra}


def _footprint(name, pads):
    return {"address": f"pcblib.footprint.{name.lower()}", "kind": "footprint", "name": name,
            "spec": {"description": name, "primitives": pads}}


def _bundle(*footprints):
    return {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "PcbLib", "library_name": "T",
            "resources": list(footprints)}


QFN = _footprint("QFN50P300X300X80-17N", [_pad(str(i + 1), -1.45, 0.75 - 0.5 * (i % 4), 0.8, 0.28) for i in range(16)]
                 + [_pad("17", 0, 0, 1.7, 1.7)])
SOIC = _footprint("SOIC127P600X175-8N", [_pad(str(i + 1), -2.7 if i < 4 else 2.7, 1.905 - 1.27 * (i % 4), 1.55, 0.6)
                                         for i in range(8)])
CHIP = _footprint("RESC1608X55N", [_pad("1", -0.8, 0, 0.9, 1.0), _pad("2", 0.8, 0, 0.9, 1.0)])
HDR = _footprint("SIP254P1X2", [_pad("1", 0, 0, 1.7, 1.7, layer="Multi-Layer", hole_size="1mm"),
                                _pad("2", 2.54, 0, 1.7, 1.7, shape="rounded", layer="Multi-Layer", hole_size="1mm")])


def test_profile_carries_the_pad_shape_rule_and_ipc_first_model_priority():
    profile = dp.load("etch-default")
    assert profile.data["version"] == "1.3.0"
    rule = profile.get("footprint.pad_shape")
    assert rule["shape"] == "rounded" and rule["exposed_pad"] == "rectangular" and rule["min_corner_radius_percent"] == 100
    assert profile.get("model3d.source_priority")[0] == "altium_ipc_generator"


def test_family_from_the_ipc_name_prefix():
    assert pad_convention.family("SOIC127P600X175-8N") == "leaded"
    assert pad_convention.family("QFP50P900X900X160-48N") == "leaded"
    assert pad_convention.family("SOT95P280X145-5N") == "leaded"
    assert pad_convention.family("SON220P320X250X100-4N") == "no_lead"
    assert pad_convention.family("QFN50P300X300X80-17N") == "no_lead"
    assert pad_convention.family("RESC1608X55N") is None
    assert pad_convention.family("BGA196C100P14X14_1500X1500X155N") is None


def test_apply_rounds_signal_pins_and_keeps_the_exposed_pad_and_other_families():
    desired, changes = pad_convention.apply_to_bundle(_bundle(QFN, SOIC, CHIP, HDR))
    shapes = {r["name"]: {p["designator"]: p["shape"] for p in r["spec"]["primitives"]} for r in desired["resources"]}
    assert all(shapes["QFN50P300X300X80-17N"][str(i)] == "rounded" for i in range(1, 17))
    assert shapes["QFN50P300X300X80-17N"]["17"] == "rectangular"           # exposed pad (H90)
    assert set(shapes["SOIC127P600X175-8N"].values()) == {"rounded"}
    assert set(shapes["RESC1608X55N"].values()) == {"rectangular"}           # chip passives are not governed
    assert shapes["SIP254P1X2"] == {"1": "rectangular", "2": "rounded"}      # through-hole untouched
    assert len(changes) == 16 + 8
    again, more = pad_convention.apply_to_bundle(desired)
    assert more == [] and again == desired                                    # idempotent


def test_lint_flags_rectangular_signal_pads_and_a_rounded_exposed_pad():
    report = lint_footprint_bundle(_bundle(QFN, SOIC, CHIP))
    flagged = {(f["footprint"], f["rule"]) for f in report["findings"] if f["rule"] == "pad_shape"}
    assert flagged == {("QFN50P300X300X80-17N", "pad_shape"), ("SOIC127P600X175-8N", "pad_shape")}
    fixed, _ = pad_convention.apply_to_bundle(_bundle(QFN, SOIC, CHIP))
    assert not [f for f in lint_footprint_bundle(fixed)["findings"] if f["rule"] == "pad_shape"]
    bad_ep = json.loads(json.dumps(fixed))
    bad_ep["resources"][0]["spec"]["primitives"][-1]["shape"] = "rounded"
    rows = [f for f in lint_footprint_bundle(bad_ep)["findings"] if f["rule"] == "pad_shape"]
    assert len(rows) == 1 and "exposed" in rows[0]["message"]


def test_rounded_rectangle_below_the_profile_radius_is_flagged():
    pads = expand(_bundle(_footprint("SOIC127P600X175-8N", [
        _pad("1", -2.7, 0, 1.55, 0.6, shape="roundedrectangular", corner_radius="0.15mm"),
        _pad("2", 2.7, 0, 1.55, 0.6, shape="roundedrectangular", corner_radius="0.3mm")])))["resources"][0]["spec"]["primitives"]
    rows = pad_convention.pad_shape_findings("SOIC127P600X175-8N", pads)
    assert [r["pad"] for r in rows] == ["1"]


def test_exempt_footprint_and_house_opt_out(tmp_path):
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.3.0", "name": "house", "extends": "etch-default",
                                "footprint": {"pad_shape": {"exempt_footprints": [
                                    {"target": "SOIC127P600X175-8N", "rule": "footprint.pad_shape", "value": "rectangular",
                                     "reason": "customer stencil"}]}}}))
    house = dp.load(path)
    _, changes = pad_convention.apply_to_bundle(_bundle(SOIC, QFN), house)
    assert {c["footprint"] for c in changes} == {"QFN50P300X300X80-17N"}


def test_ipc_applies_the_profile_pad_shape_after_download(tmp_path, monkeypatch):
    calls = []

    class Bridge:
        def call(self, action, params):
            calls.append(action)
            return {"session_id": "s1"}

        def _request(self, method, path):
            return {"status": "succeeded", "generated_libraries": [{"path": "C:\\w\\.etch-ipc\\q\\q.PcbLib", "sha256": "b" * 64}]}

        def download_artifact(self, path, digest, target):
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(b"lib")

    def pull(stager, library, observed):
        observed.write_text(json.dumps(_bundle(SOIC, CHIP)))

    applied = {}

    def apply(bridge, library, desired, **kw):
        applied["bundle"] = json.loads(open(desired).read())
        return {"status": "ok"}, [], 0

    monkeypatch.setattr(etch_ops.etch_daily, "pull_library", pull)
    monkeypatch.setattr(etch_ops, "apply_library", apply)
    result = etch_ops.ipc(Bridge(), object(), ["C:\\w\\q.csv"], destination=tmp_path, per_footprint=False, no_3d=False,
                          log=lambda line: None, poll_s=0)
    row = result["libraries"][0]
    assert row["pads_rounded"] == 8 and row["footprints"] == {"SOIC127P600X175-8N": 8}
    assert {p["shape"] for p in applied["bundle"]["resources"][0]["spec"]["primitives"]} == {"rounded"}
    wizard = etch_ops.ipc(Bridge(), object(), ["C:\\w\\q.csv"], destination=tmp_path / "w", per_footprint=False,
                          no_3d=False, log=lambda line: None, poll_s=0, pad_shape="wizard")
    assert "pads_rounded" not in wizard["libraries"][0]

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
    assert profile.data["version"] == "1.4.0"
    rule = profile.get("footprint.pad_shape")
    assert rule["shape"] == "rounded" and rule["exposed_pad"] == "rectangular" and rule["min_corner_radius_percent"] == 100
    assert profile.get("model3d.source_priority")[0] == "altium_ipc_generator"


def test_family_from_the_ipc_name_prefix():
    assert pad_convention.family("SOIC127P600X175-8N") == "leaded"
    assert pad_convention.family("QFP50P900X900X160-48N") == "leaded"
    assert pad_convention.family("SOT95P280X145-5N") == "rectangular_small"
    assert pad_convention.family("SON220P320X250X100-4N") == "no_lead"
    assert pad_convention.family("QFN50P300X300X80-17N") == "no_lead"
    assert pad_convention.family("RESC1608X55N") is None
    assert pad_convention.family("BGA196C100P14X14_1500X1500X155N") is None


def test_apply_rounds_signal_pins_and_keeps_the_exposed_pad_and_other_families():
    desired, changes = pad_convention.apply_to_bundle(_bundle(QFN, SOIC, CHIP, HDR))
    shapes = {r["name"]: {p["designator"]: p["shape"] for p in r["spec"]["primitives"]} for r in desired["resources"]}
    assert all(shapes["QFN50P300X300X80-17N"][str(i)] == "rounded" for i in range(1, 17))
    assert shapes["QFN50P300X300X80-17N"]["17"] == "rectangular"           # exposed pad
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


# etch-default 1.4.0 (owner H194): small SOT / SC70 / SOD packages keep rectangular lands (footprint.pad_shape.rectangular_small).
def _five(name, shape, pitch=0.95, span=2.5):
    return _footprint(name, [_pad("1", -span / 2, pitch, 1.0, 0.6, shape), _pad("2", -span / 2, 0, 1.0, 0.6, shape),
                             _pad("3", -span / 2, -pitch, 1.0, 0.6, shape), _pad("4", span / 2, -pitch, 1.0, 0.6, shape),
                             _pad("5", span / 2, pitch, 1.0, 0.6, shape)])


SOT23_5 = _five("SOT95P280X145-5N", "rounded")
SC70_5 = _five("SOT65P210X110-5N", "rounded", pitch=0.65, span=2.0)
SOD323 = _footprint("SOD2513X100N", [_pad("1", -1.1, 0, 0.6, 0.5, "rounded"), _pad("2", 1.1, 0, 0.6, 0.5, "rounded")])
SOT223 = _footprint("SOT230P700X180-4N", [_pad(str(i + 1), -2.3 + 2.3 * i, -3.15, 0.95, 2.15) for i in range(3)]
                    + [_pad("4", 0, 3.15, 3.25, 2.15)])


def _shapes(bundle):
    return {r["name"]: {p["designator"]: p["shape"] for p in r["spec"]["primitives"]} for r in bundle["resources"]}


def test_profile_carries_the_small_rectangular_rule_in_mm():
    profile = dp.load("etch-default")
    assert profile.data["version"] == "1.4.0"
    small = profile.get("footprint.pad_shape")["rectangular_small"]
    assert small["shape"] == "rectangular" and small["units"] == "mm"
    assert small["max_pitch_mm"] == 0.95 and small["max_span_mm"] == 2.6
    assert {"SOT23", "SOT-23", "SC70", "SC-70", "SC88", "SC89", "SOD323", "SOD523", "SOD923"} <= set(small["name_prefixes"])


def test_small_family_from_the_ipc_name_pitch_and_span():
    for name in ("SOT95P280X145-5N", "SOT65P210X110-5N", "SOT50P160X80-6N", "SOT40P100X50-6N", "SOD2513X100N",
                 "SOD1608X65N", "SOD1006X50N", "SOT23-5", "SOT-23", "SOT363", "SC70-5", "SC-70-6", "SC88", "SOD323"):
        assert pad_convention.family(name) == "rectangular_small", name
    for name in ("SOT230P700X180-4N", "SOT150P450X160-3N", "SOD3716X135N", "SOTFL95P240X90-3N", "SOT223", "SOT89"):
        assert pad_convention.family(name) == "leaded", name
    assert pad_convention.family("TO252P1000X230-3N") is None or pad_convention.family("TO252P1000X230-3N") == "leaded"


def test_apply_makes_small_sot_sod_lands_rectangular_and_keeps_the_rest():
    desired, changes = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5, SOD323, SOT223, SOIC, QFN))
    shapes = _shapes(desired)
    for name in ("SOT95P280X145-5N", "SOT65P210X110-5N", "SOD2513X100N"):
        assert set(shapes[name].values()) == {"rectangular"}, name
    assert {shapes["SOT230P700X180-4N"][d] for d in "123"} == {"rounded"}
    assert set(shapes["SOIC127P600X175-8N"].values()) == {"rounded"}
    assert all(shapes["QFN50P300X300X80-17N"][str(i)] == "rounded" for i in range(1, 17))
    assert shapes["QFN50P300X300X80-17N"]["17"] == "rectangular"
    squared = [c for c in changes if c["to"] == "rectangular"]
    assert len(squared) == 5 + 5 + 2 and {c["from"] for c in squared} == {"rounded"}
    assert pad_convention.summary(changes)["pads_rectangular"] == 12
    again, more = pad_convention.apply_to_bundle(desired)
    assert more == [] and again == desired


def test_lint_wants_rectangular_small_lands():
    report = lint_footprint_bundle(_bundle(SOT23_5, SC70_5, SOD323))
    flagged = {f["footprint"] for f in report["findings"] if f["rule"] == "pad_shape"}
    assert flagged == {"SOT95P280X145-5N", "SOT65P210X110-5N", "SOD2513X100N"}
    fixed, _ = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5, SOD323, SOT223, SOIC))
    assert not [f for f in lint_footprint_bundle(fixed)["findings"] if f["rule"] == "pad_shape"]
    rect = lint_footprint_bundle(_bundle(_five("SOT95P280X145-5N", "rectangular"), SOT223))
    assert {f["footprint"] for f in rect["findings"] if f["rule"] == "pad_shape"} == {"SOT230P700X180-4N"}


def test_exempt_small_footprint_and_rule_off(tmp_path):
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.4.0", "name": "house", "extends": "etch-default",
                                "footprint": {"pad_shape": {"exempt_footprints": [
                                    {"target": "SOT95P280X145-5N", "rule": "footprint.pad_shape", "value": "rounded",
                                     "reason": "house stencil"}]}}}))
    _, changes = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5), dp.load(path))
    assert {c["footprint"] for c in changes} == {"SOT65P210X110-5N"}
    off = tmp_path / "off.json"
    off.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.4.0", "name": "off", "extends": "etch-default",
                               "footprint": {"pad_shape": {"rectangular_small": {"enabled": False}}}}))
    _, changes = pad_convention.apply_to_bundle(_bundle(_five("SOT95P280X145-5N", "rectangular")), dp.load(off))
    assert {c["to"] for c in changes} == {"rounded"} and len(changes) == 5

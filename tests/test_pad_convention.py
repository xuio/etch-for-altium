"""etch-default 1.4.0 pad shape (footprint.pad_shape, owner H196): rounded lands only on IC lead families and QFN/DFN
signal pins, every other SMD package rectangular, the exposed pad rectangular; the IPC batch post-step and the
footprint lint (docs/DRAWING-PROFILE.md)."""
import json

from etch_for_altium import drawing_profile as dp
from etch_for_altium import etch_ops, pad_convention
from etch_for_altium.footprint_quality import lint_footprint_bundle
from etch_for_altium.library_form import expand


def _pad(designator, x, y, w, h, shape="rectangular", **extra):
    return {"kind": "pad", "designator": designator, "layer": "Top Layer", "x": f"{round(x, 4)}mm", "y": f"{round(y, 4)}mm",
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
    assert pad_convention.family("SOIC127P600X175-8N") == "rounded"
    assert pad_convention.family("QFP50P900X900X160-48N") == "rounded"
    assert pad_convention.family("SOT95P280X145-5N") == "rectangular"
    assert pad_convention.family("SON220P320X250X100-4N") == "rounded"
    assert pad_convention.family("QFN50P300X300X80-17N") == "rounded"
    assert pad_convention.family("RESC1608X55N") == "rectangular"
    assert pad_convention.family("BGA196C100P14X14_1500X1500X155N") is None


def test_apply_rounds_signal_pins_and_keeps_the_exposed_pad_and_other_families():
    desired, changes = pad_convention.apply_to_bundle(_bundle(QFN, SOIC, CHIP, HDR))
    shapes = {r["name"]: {p["designator"]: p["shape"] for p in r["spec"]["primitives"]} for r in desired["resources"]}
    assert all(shapes["QFN50P300X300X80-17N"][str(i)] == "rounded" for i in range(1, 17))
    assert shapes["QFN50P300X300X80-17N"]["17"] == "rectangular"           # exposed pad
    assert set(shapes["SOIC127P600X175-8N"].values()) == {"rounded"}
    assert set(shapes["RESC1608X55N"].values()) == {"rectangular"}           # chip passives: rectangular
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


# etch-default 1.4.0 (owner H196): rounded only for IC lead families, every other SMD package rectangular, unknown
# names by land aspect ratio (footprint.pad_shape.rounded_name_prefixes / rectangular_name_prefixes / aspect_ratio_fallback).
def _five(name, shape, pitch=0.95, span=2.5, w=1.0, h=0.6):
    return _footprint(name, [_pad("1", -span / 2, pitch, w, h, shape), _pad("2", -span / 2, 0, w, h, shape),
                             _pad("3", -span / 2, -pitch, w, h, shape), _pad("4", span / 2, -pitch, w, h, shape),
                             _pad("5", span / 2, pitch, w, h, shape)])


SOT23_5 = _five("SOT95P280X145-5N", "rounded")
SC70_5 = _five("SOT65P210X110-5N", "rounded", pitch=0.65, span=2.0)
SOD123 = _footprint("SOD3716X135N", [_pad("1", -1.6, 0, 0.9, 1.2, "rounded"), _pad("2", 1.6, 0, 0.9, 1.2, "rounded")])
SOT223 = _footprint("SOT230P700X180-4N", [_pad(str(i + 1), -2.3 + 2.3 * i, -3.15, 0.95, 2.15, "rounded") for i in range(3)]
                    + [_pad("4", 0, 3.15, 3.25, 2.15, "rounded")])
DPAK = _footprint("TO252P1000X230-3N", [_pad("1", -2.28, -4.2, 1.1, 2.0, "rounded"), _pad("3", 2.28, -4.2, 1.1, 2.0, "rounded"),
                                        _pad("2", 0, 2.0, 6.0, 6.4, "rounded")])
CAP = _footprint("CAPC1005X55N", [_pad("1", -0.48, 0, 0.56, 0.62, "rounded"), _pad("2", 0.48, 0, 0.56, 0.62, "rounded")])
TSSOP = _footprint("TSSOP65P640X120-14N", [_pad(str(i + 1), -2.9 if i < 7 else 2.9, 1.95 - 0.65 * (i % 7), 1.5, 0.45)
                                           for i in range(14)])
LQFP = _footprint("LQFP50P900X900X160-48N", [_pad(str(i + 1), -4.2, 2.75 - 0.5 * (i % 12), 1.5, 0.3) for i in range(48)])
LONG = _five("ACME-SENSOR-5", "rectangular", w=1.5, h=0.3)        # unknown name, aspect 5.0 -> rounded
SQUAT = _five("ACME-SENSOR-6", "rounded", w=1.0, h=0.8)           # unknown name, aspect 1.25 -> rectangular
BGA = _footprint("BGA4C50P2X2_100X100X50N", [_pad(str(i + 1), 0.25 * (i % 2), 0.25 * (i // 2), 0.25, 0.25, "rounded")
                                              for i in range(4)])


def _shapes(bundle):
    return {r["name"]: {p["designator"]: p["shape"] for p in r["spec"]["primitives"]} for r in bundle["resources"]}


def test_profile_carries_the_family_lists_and_the_aspect_ratio_fallback():
    rule = dp.load("etch-default").get("footprint.pad_shape")
    assert "rectangular_small" not in rule and "leaded_name_prefixes" not in rule
    assert {"SOIC", "TSSOP", "LQFP", "QFN", "DFN", "PLCC", "SOJ"} <= set(rule["rounded_name_prefixes"])
    assert {"SOT", "SC70", "SC88", "SC89", "SOD", "TO252", "TO263", "DPAK", "D2PAK", "SOTFL", "SODFL", "CFP",
            "RESC", "CAPC", "INDC", "DIOC", "LEDC", "CAPCP"} <= set(rule["rectangular_name_prefixes"])
    assert rule["aspect_ratio_fallback"]["min_length_to_width"] == 2.5 and rule["aspect_ratio_fallback"]["enabled"]


def test_family_by_name_then_aspect_ratio():
    for name in ("SOT95P280X145-5N", "SOT65P210X110-5N", "SOT230P700X180-4N", "SOT150P450X160-3N", "TO252P1000X230-3N",
                 "TO263P1524X465-3N", "SOD3716X135N", "SOD2513X100N", "CAPC1005X55N", "RESC1608X55N", "CAPCP3528X210N",
                 "SC70-5", "SOTFL95P240X90-3N", "DPAK", "D2PAK"):
        assert pad_convention.family(name) == "rectangular", name
    for name in ("SOIC127P600X175-8N", "TSSOP65P640X120-14N", "LQFP50P900X900X160-48N", "QFN50P300X300X80-17N",
                 "SON50P300X300X80-9N", "PLCC127P990X990X457-28N"):
        assert pad_convention.family(name) == "rounded", name
    long_pads = expand(_bundle(LONG))["resources"][0]["spec"]["primitives"]
    squat_pads = expand(_bundle(SQUAT))["resources"][0]["spec"]["primitives"]
    assert pad_convention.family("ACME-SENSOR-5", pads=long_pads) == "rounded"
    assert pad_convention.family("ACME-SENSOR-6", pads=squat_pads) == "rectangular"
    assert pad_convention.family("ACME-SENSOR-5") is None                       # no lands, no decision
    bga_pads = expand(_bundle(BGA))["resources"][0]["spec"]["primitives"]
    assert pad_convention.family("BGA4C50P2X2_100X100X50N", pads=bga_pads) is None


def test_apply_both_ways_and_idempotent():
    desired, changes = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5, SOT223, DPAK, SOD123, CAP, SOIC, TSSOP,
                                                              LQFP, QFN, LONG, SQUAT, BGA, HDR))
    shapes = _shapes(desired)
    for name in ("SOT95P280X145-5N", "SOT65P210X110-5N", "SOT230P700X180-4N", "TO252P1000X230-3N", "SOD3716X135N",
                 "CAPC1005X55N", "ACME-SENSOR-6"):
        assert set(shapes[name].values()) == {"rectangular"}, name
    for name in ("SOIC127P600X175-8N", "TSSOP65P640X120-14N", "LQFP50P900X900X160-48N", "ACME-SENSOR-5"):
        assert set(shapes[name].values()) == {"rounded"}, name
    assert all(shapes["QFN50P300X300X80-17N"][str(i)] == "rounded" for i in range(1, 17))
    assert shapes["QFN50P300X300X80-17N"]["17"] == "rectangular"               # exposed pad
    assert set(shapes["BGA4C50P2X2_100X100X50N"].values()) == {"rounded"}       # BGA untouched
    assert shapes["SIP254P1X2"] == {"1": "rectangular", "2": "rounded"}         # through-hole untouched
    squared = [c for c in changes if c["to"] == "rectangular"]
    assert len(squared) == 5 + 5 + 4 + 3 + 2 + 2 + 5 and {c["from"] for c in squared} == {"rounded"}
    total = pad_convention.summary(changes)
    assert total["pads_rectangular"] == 26 and total["pads_rounded"] == 8 + 14 + 48 + 16 + 5
    again, more = pad_convention.apply_to_bundle(desired)
    assert more == [] and again == desired


def test_lint_both_ways():
    report = lint_footprint_bundle(_bundle(SOT23_5, SC70_5, SOT223, DPAK, SOD123, CAP, SQUAT, LONG, TSSOP, BGA))
    flagged = {f["footprint"] for f in report["findings"] if f["rule"] == "pad_shape"}
    assert flagged == {"SOT95P280X145-5N", "SOT65P210X110-5N", "SOT230P700X180-4N", "TO252P1000X230-3N",
                       "SOD3716X135N", "CAPC1005X55N", "ACME-SENSOR-6", "ACME-SENSOR-5", "TSSOP65P640X120-14N"}
    fixed, _ = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5, SOT223, DPAK, SOD123, CAP, SQUAT, LONG, TSSOP, BGA))
    assert not [f for f in lint_footprint_bundle(fixed)["findings"] if f["rule"] == "pad_shape"]


def test_exempt_footprint_and_fallback_off(tmp_path):
    path = tmp_path / "house.json"
    path.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.4.0", "name": "house", "extends": "etch-default",
                                "footprint": {"pad_shape": {"exempt_footprints": [
                                    {"target": "SOT95P280X145-5N", "rule": "footprint.pad_shape", "value": "rounded",
                                     "reason": "house stencil"}]}}}))
    _, changes = pad_convention.apply_to_bundle(_bundle(SOT23_5, SC70_5), dp.load(path))
    assert {c["footprint"] for c in changes} == {"SOT65P210X110-5N"}
    off = tmp_path / "off.json"
    off.write_text(json.dumps({"schema": dp.SCHEMA, "version": "1.4.0", "name": "off", "extends": "etch-default",
                               "footprint": {"pad_shape": {"aspect_ratio_fallback": {"enabled": False}}}}))
    _, changes = pad_convention.apply_to_bundle(_bundle(LONG, SQUAT), dp.load(off))
    assert changes == []


USB_C = _five("USB_C_RECEPT_TOP_16P", "rectangular", w=1.5, h=0.3)  # connector: long lands, aspect 5.0


def test_connectors_are_ungoverned_by_lint_and_apply():
    # main ruling 00:36: connector pads stay as the vendor/wizard made them; the aspect fallback skips them
    rule = dp.load("etch-default").get("footprint.pad_shape")
    assert {"BGA", "USB", "CONN", "HDR", "JST"} <= set(rule["ungoverned_name_prefixes"])
    pads = expand(_bundle(USB_C))["resources"][0]["spec"]["primitives"]
    assert pad_convention.family("USB_C_RECEPT_TOP_16P", pads=pads) is None
    for name in ("CONN_2X5_P1.27", "HDR1X4_P254", "JST_PH_S2B"):
        assert pad_convention.family(name, pads=pads) is None, name
    desired, changes = pad_convention.apply_to_bundle(_bundle(USB_C, LONG))
    assert set(_shapes(desired)["USB_C_RECEPT_TOP_16P"].values()) == {"rectangular"}
    assert {c["footprint"] for c in changes} == {"ACME-SENSOR-5"}               # non-connector fallback still applies
    report = lint_footprint_bundle(_bundle(USB_C))
    assert not [f for f in report["findings"] if f["rule"] == "pad_shape"]

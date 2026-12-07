"""etch diff --review: route/DRC delta, focus expression, path redaction and a deterministic artifact."""
import json
from pathlib import Path

import pytest
from PIL import Image

from etch_for_altium import etch_ops, etch_review_artifact as review
from etch_for_altium.managed_bridge import ManagedBridgeError


def _via(stable, net, x):
    return {"family": "via", "layer": "Multi-Layer", "net_name": net, "stable_id": stable, "unique_id": None,
            "geometry": {"at_nm": [x, 5_000_000], "diameter_nm": 600_000}}


def _track(stable, net):
    return {"family": "track", "layer": "Top Layer", "net_name": net, "stable_id": stable,
            "geometry": {"start_nm": [1_000_000, 2_000_000], "end_nm": [3_000_000, 2_000_000], "width_nm": 250_000}}


def test_route_delta_by_stable_id_in_mm():
    before = [_via("g1:a", "GND", 35_000_001), _track("g1:t", "SDA")]
    after = [_via("g1:a", "GND", 35_000_001), _track("g1:new", "SCL")]
    delta = review.route_delta(before, after)
    assert (delta["added_count"], delta["removed_count"]) == (1, 1)
    assert delta["nets_added_on"] == ["SCL"] and delta["nets_removed_from"] == ["SDA"]
    assert delta["added"][0] == {"family": "track", "layer": "Top Layer", "net": "SCL",
                                 "geometry": {"start_mm": [1.0, 2.0], "end_mm": [3.0, 2.0], "width_mm": 0.25}}
    assert review.route_delta(before, list(reversed(before)))["added_count"] == 0


def test_route_delta_counts_duplicates():
    one = _via("g1:a", "GND", 1)
    assert review.route_delta([one], [one, dict(one)])["added_count"] == 1


def _row(rule, *objects, message="m"):
    return {"rule": rule, "message": message, "objects": [dict(item) for item in objects]}


def test_drc_delta_ignores_message_and_position():
    r1 = {"kind": "Pad", "designator": "R1", "net": "GND", "bounds_mm": [1, 1, 2, 2]}
    c1 = {"kind": "Track", "net": "VBUS", "bounds_mm": [0, 0, 1, 1]}
    moved = dict(r1, bounds_mm=[5, 5, 6, 6])
    before = [_row("Clearance", r1, c1, message="at 1,1")]
    after = [_row("Clearance", moved, c1, message="at 5,5"), _row("Width", c1)]
    delta = review.drc_delta(before, after)
    assert delta["available"] and (delta["added_count"], delta["resolved_count"]) == (1, 0)
    assert delta["added"][0]["rule"] == "Width"
    assert review.drc_delta(after, before)["resolved"][0]["rule"] == "Width"
    gone = review.drc_delta(None, after, errors={"before": "DRC_EXECUTION_FAILED"})
    assert gone == {"available": False, "errors": {"before": "DRC_EXECUTION_FAILED"}}


CHANGES = {"schema": "org.etch.design-diff", "version": "1.5.0", "identical": False,
           "components_added": ["R9"], "components_removed": ["R7"], "components_changed": [],
           "components_moved": [{"designator": "C1", "distance_mm": 2.0, "before": {"x_mm": 1, "y_mm": 2, "rotation_deg": 0, "side": "top"},
                                 "after": {"x_mm": 3, "y_mm": 2, "rotation_deg": 0, "side": "top"}}],
           "nets_added": {}, "nets_removed": {"OLD": ["R7-1"]}, "nets_changed": [{"net": "GND", "pins_added": ["R9-2"], "pins_removed": []}],
           "board_changed": ["rules"], "bom_changed": [], "classes_changed": True,
           "revisions": {"before": "C:\\Etch\\work\\a\\Demo.PrjPcb", "after": "/srv/work/b/Demo.PrjPcb"}}


def test_focus_per_side():
    routes = {"nets_added_on": ["SCL"], "nets_removed_from": []}
    before, after = review.focus(CHANGES, routes, "before"), review.focus(CHANGES, routes, "after")
    assert before["expression"] == "InComponent('R7') Or InComponent('C1') Or InNet('OLD') Or InNet('GND')"
    assert after["expression"] == "InComponent('R9') Or InComponent('C1') Or InNet('GND') Or InNet('SCL')"
    quoted = review.focus({"components_added": ["Q'1"]}, {}, "after")
    assert quoted["expression"] is None and quoted["not_highlighted"] == ["Q'1"]
    assert review.focus({}, {}, "after")["expression"] is None


def test_redact_drops_host_and_local_paths():
    value = review.redact({"host_path": "C:\\Etch\\x\\a.png", "note": "\\\\server\\share\\b.PcbDoc",
                           "rows": ["/srv/work/c.json", "R1"], "path": "relative\\d.txt"})
    assert value == {"host_path": "a.png", "note": "b.PcbDoc", "rows": ["c.json", "R1"], "path": "d.txt"}
    summary = review.semantic_summary(CHANGES)
    assert "revisions" not in summary and summary["counts"]["components_moved"] == 1
    assert summary["components_moved"][0]["after"] == {"x_mm": 3, "y_mm": 2, "rotation_deg": 0, "side": "top"}


class FakeBridge:
    """render.document / pcb.drc / pcb.routing.topology.inspect on two fake boards; renders are solid PNGs."""

    def __init__(self, tmp: Path, empty_before=False):
        self.tmp, self.calls, self.empty_before = tmp, [], empty_before

    def call(self, action, params):
        self.calls.append((action, params))
        side = "after" if "after" in params["path"] else "before"
        if action == "pcb.routing.topology.inspect":
            routes = [_via("g1:a", "GND", 1)] + ([_track("g1:new", "SCL")] if side == "after" else [])
            return {"result": {"routes": routes}}
        if action == "pcb.drc":
            assert params["report_path"].startswith("C:\\Etch\\scratch\\")
            rows = [] if side == "before" else [{"rule": {"name": "Width"}, "short_descriptor": "Width (x)",
                                                 "primitive1": {"family": "eTrackObject", "net": "SCL"}}]
            return {"result": {"violations": rows}}
        raise AssertionError(action)

    def call_job(self, action, params):
        assert action == "render.document"
        self.calls.append((action, params))
        side = "after" if "after" in params["path"] else "before"
        if "highlight" in params and side == "before" and self.empty_before:
            raise ManagedBridgeError(404, {"error": {"code": "HIGHLIGHT_QUERY_EMPTY", "message": "no match"}})
        folder = params["output_directory"]
        if params.get("views") == ["isometric"]:
            captures = [{"path": folder + "\\b--isometric.png", "sha256": "sha256:" + "3" * 64, "view": "isometric"}]
        else:
            first = {"path": folder + "\\b--2d.png", "sha256": "1" * 64, "view": "2d"}
            if "highlight" in params:
                first["highlight"] = {"match_count": 7, "cleanup_proven": True, "baseline_path": folder + "\\base.png"}
            captures = [first, {"path": folder + "\\b--hl--2d--net-composite.png", "sha256": "4" * 64, "view": "2d"},
                        {"path": folder + "\\b--Bottom.png", "sha256": "2" * 64, "layer": "Bottom Layer"}]
        return {"id": "job-" + str(len(self.calls)), "result": {"captures": captures}}

    def download_artifact(self, path, digest, target):
        colour = {"1": (255, 0, 0), "2": (0, 0, 255), "3": (40, 40, 40)}[digest[0]]
        Image.new("RGB", (1600, 1000), colour).save(target)


def _build(tmp: Path, out: Path, monkeypatch, **kwargs) -> tuple[dict, FakeBridge]:
    bridge = FakeBridge(tmp, **kwargs)
    monkeypatch.setattr(review, "_board", lambda _b, _s, project, _log: (
        f"C:\\Etch\\work\\{'after' if 'after' in project else 'before'}\\Demo.PcbDoc", "C:\\Etch\\scratch\\review", []))
    result = review.build(bridge, None, before="C:\\Etch\\work\\before\\Demo.PrjPcb",
                          after="C:\\Etch\\work\\after\\Demo.PrjPcb",
                          labels={"before": "before: Demo.PrjPcb", "after": "after: Demo.PrjPcb"},
                          changes=CHANGES, out=out, size=(1200, 800))
    return result, bridge


def test_build_is_deterministic_bounded_and_path_free(tmp_path, monkeypatch):
    first, bridge = _build(tmp_path, tmp_path / "one", monkeypatch)
    _build(tmp_path, tmp_path / "two", monkeypatch)
    names = sorted(path.name for path in (tmp_path / "one").iterdir())
    assert names == sorted(["review.html", "review.json"] + [f"{side}-{kind}.png" for side in review.SIDES
                                                             for kind, _ in review.KINDS])
    assert len(names) - 2 <= review.MAX_IMAGES and first["images"] == 6
    for name in names:
        assert (tmp_path / "one" / name).read_bytes() == (tmp_path / "two" / name).read_bytes(), name
    text = (tmp_path / "one" / "review.json").read_text() + (tmp_path / "one" / "review.html").read_text()
    assert "C:\\\\" not in text and "C:\\" not in text and "/srv/" not in text and "job-" not in text
    document = json.loads((tmp_path / "one" / "review.json").read_text())
    assert document["schema"] == review.SCHEMA and document["board"] == {"before": "Demo.PcbDoc", "after": "Demo.PcbDoc"}
    assert document["routing"]["added_count"] == 1 and document["drc"]["added_count"] == 1
    assert document["focus"]["after"]["highlighted"] and document["focus"]["after"]["match_count"] == 7
    assert "InNet('SCL')" in document["focus"]["after"]["expression"]
    with Image.open(tmp_path / "one" / "after-2d.png") as image:
        assert max(image.size) == 1200 and image.getpixel((5, 5)) == (255, 0, 0)       # colours kept exactly
    highlighted = [params for action, params in bridge.calls if action == "render.document" and "highlight" in params]
    assert all(params["highlight"]["mode"] == "dim" and params["layers"] == ["Bottom Layer"] for params in highlighted)
    assert '<img src="after-2d.png"' in (tmp_path / "one" / "review.html").read_text()
    assert "http" not in (tmp_path / "one" / "review.html").read_text()


def test_empty_focus_renders_plain(tmp_path, monkeypatch):
    _build(tmp_path, tmp_path / "out", monkeypatch, empty_before=True)
    document = json.loads((tmp_path / "out" / "review.json").read_text())
    assert document["focus"]["before"]["highlighted"] is False and document["focus"]["before"]["query_empty"]
    assert (tmp_path / "out" / "before-2d.png").is_file()


def test_diff_against_two_projects(monkeypatch, tmp_path):
    exported = []
    monkeypatch.setattr(etch_ops, "export", lambda _b, _s, project: exported.append(project) or {"components": {}, "nets": {}})
    seen = {}
    monkeypatch.setattr(review, "build", lambda *_a, **kw: seen.update(kw) or {"directory": "x", "images": 0})
    changes = etch_ops.diff(None, None, "C:\\w\\a\\Demo.PrjPcb", against="C:\\w\\b\\Demo.PrjPcb", review=tmp_path)
    assert exported == ["C:\\w\\a\\Demo.PrjPcb", "C:\\w\\b\\Demo.PrjPcb"]
    assert changes["revisions"] == {"before": "before: Demo.PrjPcb", "after": "after: Demo.PrjPcb"}
    assert seen["before"] == "C:\\w\\a\\Demo.PrjPcb" and changes["review"]["images"] == 0
    with pytest.raises(ValueError):
        etch_ops.diff(None, None, "a.PrjPcb", against="b.PrjPcb", after="HEAD")

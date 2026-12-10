import io
import hashlib
import json
import xml.etree.ElementTree as ET
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest.mock import patch
from PIL import Image, ImageDraw
import pytest

from etch_for_altium import managed_bridge
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError
from etch_for_altium.library_state import BUNDLE_SCHEMA, LOSS_SCHEMA, VERSION, dump


class Response(io.BytesIO):
    headers = {}
    def __enter__(self): return self
    def __exit__(self, *_): return False


def test_managed_call_polls_to_success():
    payloads = [
        {"id": "a", "status": "queued"},
        {"id": "a", "status": "succeeded", "result": {"status": "ok"}},
    ]
    with patch("etch_for_altium.managed_bridge.urlopen",
               side_effect=[Response(json.dumps(item).encode()) for item in payloads]):
        assert ManagedBridge("http://127.0.0.1:8766", "x" * 32).call("system.ping") == {"status": "ok"}


def test_sync_status_is_read_only_save_edge_registry_request():
    payload = {"documents": [{"path": "candidate.PcbDoc", "state": "fresh"}]}
    with patch("etch_for_altium.managed_bridge.urlopen", return_value=Response(json.dumps(payload).encode())) as request:
        assert ManagedBridge("http://127.0.0.1:8766", "x" * 32).sync_status() == payload
    assert request.call_args.args[0].full_url == "http://127.0.0.1:8766/v1/etch/status"
    assert request.call_args.args[0].method == "GET"


def test_failed_job_raises():
    payloads = [
        {"id": "a", "status": "queued"},
        {"id": "a", "status": "failed", "error": {"code": "BAD", "message": "bad"}},
    ]
    with patch("etch_for_altium.managed_bridge.urlopen",
               side_effect=[Response(json.dumps(item).encode()) for item in payloads]):
        try:
            ManagedBridge("http://127.0.0.1:8766", "x" * 32).call("project.compile")
        except ManagedBridgeError as error:
            assert "bad" in str(error)
        else:
            raise AssertionError("failed managed job must raise ManagedBridgeError")


def test_canceled_job_is_terminal_and_raises():
    payloads = [{"id": "a", "status": "queued"}, {"id": "a", "status": "canceled"}]
    with patch("etch_for_altium.managed_bridge.urlopen",
               side_effect=[Response(json.dumps(item).encode()) for item in payloads]):
        try: ManagedBridge("http://127.0.0.1:8766", "x" * 32).call("system.ping")
        except ManagedBridgeError as error: assert "canceled" in str(error)
        else: raise AssertionError("canceled managed job must be terminal")


def test_hash_bound_artifact_download():
    payload = b"native-altium-evidence"
    digest = hashlib.sha256(payload).hexdigest()
    response = Response(payload)
    response.headers = {"Content-Type": "application/octet-stream"}
    with TemporaryDirectory() as temporary, patch(
            "etch_for_altium.managed_bridge.urlopen", return_value=response):
        target = Path(temporary) / "evidence.bin"
        result = ManagedBridge("http://127.0.0.1:8766", "x" * 32).download_artifact(
            r"C:\Etch\evidence.bin", digest, target)
        assert target.read_bytes() == payload
        assert result["sha256"] == digest


def test_library_bundle_staging_resolves_assets_without_semantic_drift():
    with TemporaryDirectory() as temporary:
        root=Path(temporary);assets=root/"assets";assets.mkdir();model=assets/"body.step";model.write_bytes(b"STEP")
        raw=hashlib.sha256(b"STEP").hexdigest();semantic="a"*64
        bundle=root/"library.json"
        original=dump(bundle,{"schema":BUNDLE_SCHEMA,"version":VERSION,"library_kind":"PcbLib",
            "library_name":"canary","coordinate_system":{"linear_unit":"pm"},
            "layer_profile":{"schema":"org.etch.library-layer-profile","version":VERSION,
                "id":"test","roles":{"assembly.top":"Mechanical13"},"ambiguities":[]},
            "resources":[{"address":"pcblib.footprint.x","kind":"footprint","name":"X","ownership":"managed",
                "spec":{"primitives":[{"kind":"component-body","model_sha256":semantic,"model_path":r"C:\\old\\body.step"}]}}],
            "assets":[{"sha256":semantic,"raw_sha256":raw,"path":"body.step"}],
            "loss_report":{"schema":LOSS_SCHEMA,"version":VERSION,"complete":True,"blockers":[]}})
        uploads=[]
        def upload(_self,source,native_path,**options):
            uploads.append((Path(source).read_bytes(),native_path,options));return {"path":native_path}
        with patch.object(ManagedBridge,"upload_artifact",autospec=True,side_effect=upload):
            result=ManagedBridge("http://127.0.0.1:8766","x"*32).stage_library_bundle(
                bundle,r"C:\\Etch\\workspace\\desired.json",r"C:\\Etch\\workspace\\assets",
                asset_directory=assets,overwrite=True)
        assert result["content_hash"]==original["content_hash"] and result["asset_count"]==1
        assert uploads[0][1].endswith(r"assets\body.step")
        staged=json.loads(uploads[1][0]);body=staged["resources"][0]["spec"]["primitives"][0]
        assert body["model_path"].endswith(r"assets\body.step") and body["model_asset_sha256"]==raw


def test_opaque_job_artifact_download():
    payload=b"job-scoped-evidence";digest=hashlib.sha256(payload).hexdigest();response=Response(payload)
    response.headers={"X-Etch-SHA256":digest,"Content-Type":"application/json"}
    with TemporaryDirectory() as temporary,patch("etch_for_altium.managed_bridge.urlopen",return_value=response):
        target=Path(temporary)/"evidence.json";result=ManagedBridge("http://127.0.0.1:8766","x"*32).download_job_artifact("a"*32,"b"*32,target)
        assert target.read_bytes()==payload and result["sha256"]==digest


def test_hmac_request_uses_exact_compact_params_and_idempotency_key():
    response=Response(json.dumps({"id":"a","status":"queued"}).encode());seen={}
    def open_request(request,timeout):
        seen.update(dict(request.header_items()));return response
    with patch("etch_for_altium.managed_bridge.urlopen",side_effect=open_request):
        ManagedBridge("http://127.0.0.1:8766","x"*32,hmac_secret="secret").submit("system.ping",{"x":1},idempotency_key="key")
    assert "X-etch-signature" in seen and seen["Idempotency-key"]=="key"


def test_hmac_replay_reads_durable_request_before_signing():
    source=Response(json.dumps({"id":"a"*32,"action":"system.ping","params":{},"status":"interrupted","durable_journal":True}).encode())
    replay=Response(json.dumps({"id":"b"*32,"status":"queued"}).encode());seen=[]
    def open_request(request,timeout):
        seen.append(dict(request.header_items()));return [source,replay][len(seen)-1]
    with patch("etch_for_altium.managed_bridge.urlopen",side_effect=open_request):
        result=ManagedBridge("http://127.0.0.1:8766","x"*32,hmac_secret="secret").replay_job("a"*32,idempotency_key="replay-key")
    assert result["status"]=="queued" and "X-etch-signature" in seen[1]


def test_live_ui_snapshot_verifies_announced_hash():
    payload = b"png-placeholder"
    digest = hashlib.sha256(payload).hexdigest()
    response = Response(payload)
    response.headers = {"X-Etch-SHA256": digest,
                        "X-Etch-Capture-Target": "dialog"}
    with TemporaryDirectory() as temporary, patch(
            "etch_for_altium.managed_bridge.urlopen", return_value=response):
        target = Path(temporary) / "dialog.png"
        result = ManagedBridge("http://127.0.0.1:8766", "x" * 32).capture_ui(
            target, target="dialog")
        assert target.read_bytes() == payload
        assert result["target"] == "dialog"


def test_render_library_splits_and_strictly_merges_native_capture_batches():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    components = [f"FP-{index:03d}" for index in range(128)]
    calls = []

    def native(_self, action, params):
        assert action == "render.library"
        calls.append(params)
        captures = [
            {"name": name, "part": 0, "view": view, "layer": None}
            for name in params["components"] for view in params["views"]
        ]
        return {"status": "succeeded", "kind": "PcbLib", "source_sha256": "a" * 64,
                "capture_count": len(captures), "elapsed_ms": 10, "captures": captures,
                "layer_render_mode": "native"}

    with patch.object(ManagedBridge, "call", autospec=True, side_effect=native):
        result = bridge.render_library(r"C:\work\x.PcbLib", r"C:\evidence",
                                       components=components,
                                       views=["2d", "top", "front", "back",
                                              "left", "right", "isometric"])
    assert [len(call["components"]) for call in calls] == [73, 55]
    assert result["batch_count"] == 2
    assert result["capture_count"] == 128 * 7
    assert len({(item["name"], item["view"]) for item in result["captures"]}) == 128 * 7


def test_schlib_svg_uses_native_emf_and_preserves_real_text():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    native_sha = hashlib.sha256(b"emf").hexdigest()

    def native(_self, action, params):
        assert action == "render.library"
        assert params["formats"] == ["png", "emf"]
        assert "svg_output_directory" not in params and "svg_text_mode" not in params
        return {"status": "succeeded", "kind": "SchLib", "source_sha256": "a" * 64,
                "capture_count": 1, "captures": [], "formats": params["formats"],
                "vectors": [{"name": "R", "part": 1, "parameter_text": ["5%"], "protected_text": [], "native": {
                    "format": "emf", "path": r"C:\evidence\R--part-1--2d.emf",
                    "sha256": native_sha, "bytes": 3}}]}

    def download(_self, native_path, expected_sha256, destination):
        assert expected_sha256 == native_sha
        destination.write_bytes(b"emf")
        return {"sha256": native_sha}

    def convert(command, **_kwargs):
        Path(command[command.index("-o") + 1]).write_text(
            '<svg xmlns="http://www.w3.org/2000/svg" width="100" height="80">'
            '<g transform="matrix(0.0625 0 0 0.0625 0 0)">'
            '<path d="M 1 2 L 30 40" stroke="#800000" stroke-width="16"/></g>'
            '<text x="5" y="8">R?</text><text x="7" y="12">5%</text></svg>', encoding="utf-8")
        class Completed: returncode = 0; stderr = ""
        return Completed()

    with TemporaryDirectory() as temporary, \
         patch.object(ManagedBridge, "call", autospec=True, side_effect=native), \
         patch.object(ManagedBridge, "download_artifact", autospec=True, side_effect=download), \
         patch("etch_for_altium.managed_bridge.subprocess.run", side_effect=convert):
        result = bridge.render_library(r"C:\work\x.SchLib", r"C:\evidence",
                                       symbols=[{"name": "R", "parts": 1}],
                                       formats=["png", "svg"],
                                       svg_output_directory=temporary,
                                       svg_converter="emf2svg-conv")
        assert result["svg_count"] == 1
        assert result["svg"][0]["text_mode"] == "text"
        assert result["svg"][0]["text_element_count"] == 1
        assert result["svg"][0]["filtered_hidden_text_count"] == 1
        markup = Path(result["svg"][0]["path"]).read_text(encoding="utf-8")
        assert "<text" in markup and "5%" not in markup and "viewBox" in markup
        assert 'stroke-width="1"' in markup
        assert 'vector-effect="non-scaling-stroke"' in markup
        assert result["svg"][0]["cosmetic_stroke_count"] == 1
        assert "effective EMF pen width" in result["svg"][0]["stroke_policy"]


def test_schematic_cosmetic_stroke_normalizer_preserves_line_weight_across_nested_scales():
    root = ET.fromstring(
        '<svg xmlns="http://www.w3.org/2000/svg"><g transform="scale(2)">'
        '<g transform="matrix(0.125 0 0 0.125 0 0)">'
        '<path stroke="#000" stroke-width="16px" d="M0 0L1 1"/></g></g></svg>')
    assert managed_bridge._normalize_schematic_cosmetic_strokes(root) == 1
    path = next(item for item in root.iter() if item.tag.endswith("path"))
    assert path.get("stroke-width") == "4"
    assert path.get("vector-effect") == "non-scaling-stroke"
    snapshot = ET.tostring(root)
    assert managed_bridge._normalize_schematic_cosmetic_strokes(root) == 0
    assert ET.tostring(root) == snapshot


def test_schlib_svg_rejects_degenerate_converter_output():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    result = {"vectors": [{"name": "R", "part": 1, "native": {
        "format": "emf", "path": r"C:\evidence\R.emf", "sha256": "a" * 64}}]}
    def download(_self, _native_path, _sha, destination):
        destination.write_bytes(b"emf"); return {}
    def convert(command, **_kwargs):
        Path(command[command.index("-o") + 1]).write_text(
            '<svg xmlns="http://www.w3.org/2000/svg" width="100" height="80"><path d="M 0 0 L 0 0"/>'
            '<text x="0" y="0">R?</text></svg>', encoding="utf-8")
        class Completed: returncode = 0; stderr = ""
        return Completed()
    with TemporaryDirectory() as temporary, \
         patch.object(ManagedBridge, "download_artifact", autospec=True, side_effect=download), \
         patch("etch_for_altium.managed_bridge.subprocess.run", side_effect=convert):
        try: bridge._convert_schematic_vectors(result, Path(temporary), "emf2svg-conv", "text")
        except ValueError as error: assert "degenerate" in str(error)
        else: raise AssertionError("degenerate SVG geometry must be rejected")


def test_pcblib_svg_is_typed_vector_and_native_png_bound():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    source_sha = "b" * 64
    image = Image.new("RGB", (100, 80), "black")
    ImageDraw.Draw(image).rectangle((20, 15, 79, 64), fill="#ff0000")
    png_stream = io.BytesIO(); image.save(png_stream, format="PNG"); png_bytes = png_stream.getvalue()
    semantic_bytes = json.dumps({"schema": "org.etch.altium-pcblib-render-ir",
        "version": "1.0.0", "source_sha256": source_sha, "footprint": "R-0402-H",
        "layer": "Top Layer",
        "primitive_count": 4, "primitives": [{"common": {"layer_name": "eTopLayer",
            "paint_bounds_internal": {"x1": -30, "y1": -25, "x2": 30, "y2": 25}},
            "specific": {"kind": "pad", "x_internal": 0, "y_internal": 0,
                "top_x_internal": 60, "top_y_internal": 50, "top_shape_name": "eRoundedRectangular",
                "corner_radius_internal": 10, "rotation_deg": 90, "hole_size_internal": 0}},
            {"common": {"layer_name": "eTopLayer", "paint_bounds_internal": {"x1": 70, "y1": -30, "x2": 130, "y2": 30}},
             "specific": {"kind": "pad", "x_internal": 100, "y_internal": 0,
                "top_x_internal": 30, "top_y_internal": 60, "top_shape_name": "eRounded",
                "rotation_deg": 0, "hole_size_internal": 20, "hole_width_internal": 0,
                "hole_rotation_deg": 0, "hole_type": 0}},
            {"common": {"layer_name": "eTopLayer", "paint_bounds_internal": {"x1": 170, "y1": -30, "x2": 230, "y2": 30}},
             "specific": {"kind": "pad", "x_internal": 200, "y_internal": 0,
                "top_x_internal": 60, "top_y_internal": 60, "top_shape_name": "eRectangular",
                "rotation_deg": 0, "hole_size_internal": 40, "hole_width_internal": 20,
                "hole_rotation_deg": 90, "hole_type": 1}},
            {"common": {"layer_name": "eTopLayer", "paint_bounds_internal": {"x1": 270, "y1": -30, "x2": 330, "y2": 30}},
             "specific": {"kind": "pad", "x_internal": 300, "y_internal": 0,
                "top_x_internal": 60, "top_y_internal": 60, "top_shape_name": "eRectangular",
                "rotation_deg": 0, "hole_size_internal": 20, "hole_width_internal": 40,
                "hole_rotation_deg": 0, "hole_type": 2}}]}).encode()
    hashes = {"png": hashlib.sha256(png_bytes).hexdigest(),
              "json": hashlib.sha256(semantic_bytes).hexdigest()}

    def native(_self, action, params):
        assert action == "render.library" and params["formats"] == ["png", "ir"]
        return {"status": "succeeded", "kind": "PcbLib", "source_sha256": source_sha,
            "capture_count": 1, "formats": params["formats"], "captures": [{
                "name": "R-0402-H", "part": 0, "view": "2d", "layer": "Top Layer",
                "path": r"C:\evidence\R-0402-H--2d.png", "sha256": hashes["png"]}],
            "vectors": [{"name": "R-0402-H", "part": 0, "view": "2d", "layer": "Top Layer",
                "semantic": {"format": "json", "path": r"C:\evidence\R-0402-H--2d.native-ir.json",
                             "sha256": hashes["json"], "primitive_count": 4,
                             "width": 100, "height": 80}}]}

    def download(_self, native_path, expected_sha256, destination):
        payload = semantic_bytes if native_path.endswith(".json") else png_bytes
        assert hashlib.sha256(payload).hexdigest() == expected_sha256
        destination.write_bytes(payload); return {"sha256": expected_sha256}

    with TemporaryDirectory() as temporary, \
         patch.object(ManagedBridge, "call", autospec=True, side_effect=native), \
         patch.object(ManagedBridge, "download_artifact", autospec=True, side_effect=download):
        result = bridge.render_library(r"C:\work\x.PcbLib", r"C:\evidence",
            components=["R-0402-H"], views=["2d"], formats=["png", "svg"],
            svg_output_directory=temporary)
        vector = result["svg"][0]
        assert result["svg_count"] == 1 and vector["bitmap_element_count"] == 0
        assert vector["primitive_count"] == 4 and vector["validation"]["passed"] is True
        markup = Path(vector["path"]).read_text(encoding="utf-8")
        assert "data-etch-semantic-sha256" in markup and "etch-native-link" in markup
        assert "data-kind=\"pad\"" in markup and "<image" not in markup
        assert 'data-hole-type="0"' in markup and 'data-hole-type="1"' in markup
        assert 'data-hole-type="2"' in markup and 'rotate(-90' in markup
        assert 'rx="' in markup and 'fill="#009999"' in markup
        root = ET.parse(vector["path"]).getroot()
        groups = {node.get("data-primitive-index"): node for node in root
                  if node.tag.rsplit("}", 1)[-1] == "g"}
        # eRounded is a stadium with straight sides, never an ellipse.
        rounded = list(groups["1"])[0]
        assert rounded.tag.rsplit("}", 1)[-1] == "rect"
        assert rounded.get("data-altium-pad-shape") == "rounded"
        assert rounded.get("rx") == rounded.get("ry")
        # Rectangular/square holes stay sharp; slots are explicit stadiums.
        square_hole = list(groups["2"])[1]
        assert square_hole.tag.rsplit("}", 1)[-1] == "rect"
        assert square_hole.get("data-altium-hole-shape") == "rectangular"
        assert square_hole.get("rx") is None and square_hole.get("ry") is None
        slot_hole = list(groups["3"])[1]
        assert slot_hole.tag.rsplit("}", 1)[-1] == "rect"
        assert slot_hole.get("data-altium-hole-shape") == "slot"
        assert slot_hole.get("rx") == slot_hole.get("ry")
        assert Path(vector["path"]).with_suffix(".svg.json").is_file()


def test_native_project_environment_and_vcs_helpers_build_exact_actions():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    calls = []
    with patch.object(ManagedBridge, "call", autospec=True,
                      side_effect=lambda self, action, params: calls.append((action, params)) or {}):
        bridge.apply_project_parameters(r"C:\p\x.PrjPcb", "abc", {"TITLE": "X"}, remove=["OLD"])
        bridge.apply_pcb_grids(r"C:\p\x.PcbDoc", "def", units="mm", snap_grid_nm=100000)
        bridge.vcs_commit(r"C:\p\x.PrjPcb", ["x.PrjPcb"], "native commit")
        bridge.messages(min_error_level=2, page_limit=20)
    assert calls == [
        ("project.parameters.apply", {"project_path": r"C:\p\x.PrjPcb", "expected_sha256": "abc",
                                      "variables": {"TITLE": "X"}, "remove": ["OLD"]}),
        ("pcb.grids.apply", {"path": r"C:\p\x.PcbDoc", "expected_sha256": "def",
                             "units": "mm", "snap_grid_nm": 100000}),
        ("vcs.commit", {"project_path": r"C:\p\x.PrjPcb", "files": ["x.PrjPcb"],
                        "message": "native commit", "stage": True}),
        ("workspace.messages", {"min_error_level": 2, "page_limit": 20}),
    ]


def test_production_pcb_outjob_and_bom_helpers_build_exact_actions():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32); calls = []
    with patch.object(ManagedBridge, "call", autospec=True,
                      side_effect=lambda self, action, params: calls.append((action, params)) or {}):
        bridge.apply_outjob(r"C:\p\x.PrjPcb", r"C:\p\fab.OutJob", "a" * 64,
                            "Folder Structure", [{"view_name": "Gerber X2", "enabled": True}])
        bridge.apply_pcb_construction(r"C:\p\x.PcbDoc", "b" * 64, repour=True)
        bridge.apply_routing_constraints(r"C:\p\x.PcbDoc", "c" * 64,
                                         [{"name": "DDR", "kind": "matched-lengths"}])
        bridge.validate_bom(r"C:\p\x.PrjPcb", r"C:\p\bom.csv", variant_name="Production")
    assert [action for action, _ in calls] == ["outjob.apply", "pcb.construction.apply",
                                                "pcb.routing.constraints.apply", "bom.validate"]
    assert calls[0][1]["target_medium"] == "Folder Structure"
    assert calls[3][1]["variant_name"] == "Production"


def test_design_state_and_bom_v2_helpers_build_exact_actions():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32); calls = []
    with patch.object(ManagedBridge, "call", autospec=True,
                      side_effect=lambda self, action, params: calls.append((action, params)) or {}):
        bridge.inspect_design_state(r"C:\p\x.PrjPcb", scopes=["project", "bom-variants"])
        bridge.diff_design_state(r"C:\p\before.json", r"C:\p\after.json")
        bridge.inspect_bom(r"C:\p\x.PrjPcb", variant_name="Production")
        bridge.export_bom(r"C:\p\x.PrjPcb", r"C:\p\bom.csv", jlc=True)
        bridge.plan_multiboard_assembly(r"C:\p\x.MbaDoc", "a" * 64,
                                        part_transforms=[], mate_updates=[])
    assert [action for action, _ in calls] == [
        "design.state.inspect", "design.state.diff", "bom.inspect", "bom.export",
        "multiboard.assembly.plan"]
    assert calls[0][1]["scopes"] == ["project", "bom-variants"]
    assert calls[3][1]["jlc"] is True


def test_model_alignment_planning_and_confidence_gated_apply():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    step = ("ISO-10303-21;DATA;"
            "#1=CARTESIAN_POINT('',(-1.,-0.5,0.));#2=VERTEX_POINT('',#1);"
            "#3=CARTESIAN_POINT('',(1.,-0.5,0.));#4=VERTEX_POINT('',#3);"
            "#5=CARTESIAN_POINT('',(1.,0.5,0.4));#6=VERTEX_POINT('',#5);"
            "#7=CARTESIAN_POINT('',(-1.,0.5,0.4));#8=VERTEX_POINT('',#7);"
            "#9=MANIFOLD_SOLID_BREP('',#2);ENDSEC;END-ISO-10303-21;").encode()
    digest = hashlib.sha256(step).hexdigest(); source_hash = "a" * 64; calls = []
    inspection = {"path": r"C:\p\x.PcbLib", "source_sha256": source_hash,
        "components": [{"footprint": "R-0402-H", "pads": [
            {"designator": "1", "center_mm": [-1.1, 0], "size_mm": [0.6, 0.7],
             "rotation_deg": 0, "hole_size_mm": 0, "plated": True},
            {"designator": "2", "center_mm": [1.1, 0], "size_mm": [0.6, 0.7],
             "rotation_deg": 0, "hole_size_mm": 0, "plated": True}],
            "assembly_bounds_mm": [-1, -.5, 1, .5], "courtyard_bounds_mm": [-1.5, -1, 1.5, 1],
            "models": [{"body_unique_id": "body", "exported_path": r"C:\e\body.step",
                "exported_sha256": digest, "transform": {"origin_internal": [0, 0],
                    "origin_mm": [0, 0], "rotation_deg": 0,
                    "model_rotation_deg": [0, 0, 0], "model_dz_internal": 0,
                    "model_dz_mm": 0, "standoff_height_internal": 0,
                    "standoff_height_mm": 0}}]}]}

    def native(_self, action, params):
        calls.append((action, params))
        if action == "library.model_transform.inspect": return inspection
        if action == "library.model_transform.apply": return {"status": "applied"}
        raise AssertionError(action)
    def download(_self, _native, expected, destination):
        assert expected == digest; destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(step); return {"sha256": digest}

    with TemporaryDirectory() as temporary, \
         patch.object(ManagedBridge, "call", autospec=True, side_effect=native), \
         patch.object(ManagedBridge, "download_artifact", autospec=True, side_effect=download):
        result = bridge.plan_library_model_alignment(r"C:\p\x.PcbLib", r"C:\e", temporary)
        assert result["plan_count"] == 1 and Path(result["review"]["path"]).is_file()
        plan = result["plans"][0]
        with pytest.raises(ValueError, match="etch model preview/apply"):
            bridge.apply_library_model_alignment([plan], reviewed_body_ids={"body"})


def test_vcs_ref_helpers_build_exact_actions():
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    calls = []
    with patch.object(ManagedBridge, "call", autospec=True,
                      side_effect=lambda self, action, params: calls.append((action, params)) or {}):
        bridge.vcs_refs_plan(r"C:\p\x.PrjPcb", "tag.create", name="v1", message="first")
        bridge.vcs_refs_apply(r"C:\p\x.PrjPcb", "pull", "a" * 64)
    assert calls == [
        ("vcs.refs.plan", {"project_path": r"C:\p\x.PrjPcb", "operation": "tag.create", "name": "v1",
                           "message": "first"}),
        ("vcs.refs.apply", {"project_path": r"C:\p\x.PrjPcb", "operation": "pull", "expected_plan_hash": "a" * 64}),
    ]

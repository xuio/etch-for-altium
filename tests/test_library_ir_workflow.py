"""Library IR workflow gaps (model hashes, new SchLib, diff-friendly IR, older symbol IR)."""
from __future__ import annotations

import difflib
import json
from copy import deepcopy
from pathlib import Path

from etch_for_altium import etch_daily, library_state
from providerdata_cli import run_json
from test_etch_daily_cli import WORK, _repo, _sha, actions, env, host, run  # noqa: F401  (fixtures)

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native/managed-plugin/src/Etch.Plugin"

STEP = ("ISO-10303-21;\r\nHEADER;\r\nFILE_DESCRIPTION(('vendor model'),'2;1');\r\n"
        "FILE_NAME('part.step','2026-12-05T01:02:03',('a'),('b'),'','','');\r\nENDSEC;\r\nDATA;\r\n"
        "#1 = NEXT_ASSEMBLY_USAGE_OCCURRENCE( '17', 'body', '', #2,\r\n #3, $ );\r\n"
        "#4=MANIFOLD_SOLID_BREP('it''s a b',#5);\r\n"
        "#6=MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION('',(#7),#8);\r\nENDSEC;\r\nEND-ISO-10303-21;\r\n")

OCC = ("ISO-10303-21;\nHEADER;\nFILE_NAME('Open CASCADE Shape Model','2026-12-09T01:01:30',('Author'),(\n"
       "    'Open CASCADE'),'Open CASCADE STEP processor 7.9','Open CASCADE 7.9'\n  ,'Unknown');\nENDSEC;\nDATA;\n"
       "#25 = PRODUCT('Open CASCADE STEP translator 7.9 240',\n  'Open CASCADE STEP translator 7.9 240','',(#26));\n"
       "#60 = NEXT_ASSEMBLY_USAGE_OCCURRENCE('236','','',#23,#41,$);\n#61=MANIFOLD_SOLID_BREP('',#62);\nENDSEC;\n")


# --------------------------------------------------------------------------- 1: model hashes
def test_client_step_identity_matches_the_provider_step_identity(tmp_path):
    files = [ROOT / "fixtures/footprint-ir/assets/fixture-only.step"]
    for index, payload in enumerate((STEP.encode(), STEP.encode().replace(b"vendor", b"vendor \x91 legacy"),
                                     STEP.replace("\r\n", "\n").encode(), b"#1=SHELL_BASED_SURFACE_MODEL('',(#2));",
                                     OCC.encode(), OCC.replace(" 240'", " 92'").encode())):
        files.append(tmp_path / f"m{index}.step")
        files[-1].write_bytes(payload)
    provider = run_json("step-semantic-hash", [str(path) for path in files])
    assert provider == [library_state.semantic_step_hash(path.read_bytes()) for path in files]
    assert len(set(provider)) == 5      # CRLF and LF payloads are one identity, so are both OCC exports
    assert provider[-1] == provider[-2]


def test_step_identity_ignores_the_writer_product_counter_and_keeps_v1_reachable():
    # Two Altium exports of one embedded model differ only in the writer's per-process product counter.
    second = OCC.replace(" 240'", " 92'")
    assert library_state.semantic_step_hash(OCC) == library_state.semantic_step_hash(second)
    assert library_state.semantic_step_hash(OCC, legacy=True) != library_state.semantic_step_hash(second, legacy=True)
    assert library_state.semantic_step_hash(OCC) != library_state.semantic_step_hash(OCC.replace("7.9 240", "7.8 240"))
    source = (NATIVE / "StepSemanticIdentity.cs").read_text()
    assert '"step-semantic", "v2"' in source and "Matches(" in source
    for name in ("LibraryStateActions.cs", "LibraryMutationActions.cs"):
        assert "StepSemanticIdentity.Matches(" in (NATIVE / name).read_text()
    assert "step-semantic-v2" in (NATIVE / "LibraryStateActions.cs").read_text()


def _model_repo(env, body: dict):
    root, library, desired = _repo(env)
    model = desired.parent.parent / "assets" / "pcblib" / "m.step"
    model.write_bytes(STEP.encode())
    bundle = json.loads(desired.read_text())
    bundle["assets"] = [{"path": "m.step"}]
    bundle["resources"] = [{"address": "pcblib.footprint.p", "kind": "footprint", "name": "P", "ownership": "managed",
                            "spec": {"primitives": [{"kind": "component-body", **body}]}}]
    desired.write_text(json.dumps(bundle), encoding="utf-8")
    return library, desired


def test_apply_fills_missing_model_hashes_before_the_restamp(host, env, capsys):
    library, desired = _model_repo(env, {"model_path": "m.step"})
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    staged = json.loads(host.files[(WORK + "\\hardware\\altium\\library-ir\\desired\\lib.pcblib.json").lower()])
    semantic = library_state.semantic_step_hash(STEP.encode())
    assert staged["assets"] == [{"kind": "step", "path": "m.step", "sha256": semantic}]
    assert staged["resources"][0]["spec"]["primitives"][0]["model_sha256"] == semantic
    assert staged["content_hash"] == library_state.content_hash(staged)       # the restamp covers the filled hashes
    assert "filled 2 model hash(es)" in err
    assert "sha256" not in json.loads(desired.read_text())["assets"][0]         # the user's file is not rewritten


def test_fill_links_a_body_to_the_only_asset_and_keeps_present_hashes(tmp_path):
    (tmp_path / "a.step").write_text(STEP)
    bundle = {"assets": [{"path": "a.step", "sha256": "f" * 64, "kind": "step"}],
              "resources": [{"name": "P", "spec": {"primitives": [{"kind": "component-body"}]}}]}
    filled = etch_daily.fill_asset_hashes(bundle, tmp_path)
    assert bundle["assets"][0]["sha256"] == "f" * 64
    assert bundle["resources"][0]["spec"]["primitives"][0]["model_sha256"] == "f" * 64
    assert [row["field"] for row in filled] == ["model_sha256"]


# --------------------------------------------------------------------------- 2: new SchLib
def _initialize(host):
    def handler(params):
        payload = b"native-schlib-empty" if params["path"].lower().endswith(".schlib") else b"native-pcblib-empty"
        host.files[params["path"].lower()] = payload
        return {"status": "initialized", "path": params["path"], "library_kind": Path(params["path"]).suffix[1:],
                "template": params.get("template_path"), "removed_component_count": 1, "sha256": _sha(payload)}
    host.handlers["library.initialize"] = handler


def test_new_schlib_needs_no_template_and_downloads_the_empty_library(host, env, capsys):
    _initialize(host)
    root = env["tmp"] / "repo"
    (root / ".git").mkdir(parents=True)
    target = root / "libs" / "work" / "conn.SchLib"
    assert run(host, env, "new", str(target)) == 0, capsys.readouterr().err
    value = json.loads(capsys.readouterr().out)
    assert actions(host) == ["library.initialize"]
    params = host.calls[0][1]
    assert params["path"] == WORK + "\\libs\\work\\conn.SchLib" and "template_path" not in params
    assert target.read_bytes() == b"native-schlib-empty" and value["library_kind"] == "SchLib"
    assert run(host, env, "new", str(target)) != 0                 # exists: refused without --overwrite
    assert "--overwrite" in capsys.readouterr().err


def test_new_pcblib_requires_a_template(host, env, capsys):
    _initialize(host)
    root = env["tmp"] / "repo"
    (root / ".git").mkdir(parents=True)
    assert run(host, env, "new", str(root / "x.PcbLib")) != 0
    assert "--template" in capsys.readouterr().err and actions(host) == []
    assert run(host, env, "new", str(root / "x.PcbLib"), "--template", "C:\\Etch\\t\\seed.PcbLib") == 0
    assert host.calls[0][1]["template_path"] == "C:\\Etch\\t\\seed.PcbLib"


def test_native_initialize_accepts_schlib_through_the_typed_api():
    source = (NATIVE / "LibraryMutationActions.cs").read_text()
    assert 'IClientHelper.OpenNewDocument(client, "SCHLIB"' in source and "library.RemoveSchComponent(component)" in source
    assert '"TEMPLATE_REQUIRED"' in source


# --------------------------------------------------------------------------- 3: diff-friendly IR
def test_pull_writes_diff_friendly_ir_and_a_rewrite_is_byte_identical(host, env, capsys):
    root, library, _ = _repo(env)
    bundle = {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "PcbLib",
              "resources": [{"address": "a", "name": "Würth", "spec": {"width_internal": 1.0, "pins": ["1", "2"]}}],
              "assets": []}
    host_text = json.dumps(bundle, indent=4, ensure_ascii=True).replace("\n", "\r\n")   # how the host writes it

    def refresh(params):
        host.files[params["bundle_path"].lower()] = host_text.encode()
        return {"status": "exported", "resource_count": 1, "complete": True}
    host.handlers["library.refresh"] = refresh
    local = library.with_name("lib.observed.json")
    assert run(host, env, "pull", str(library)) == 0, capsys.readouterr().err
    first = local.read_bytes()
    assert b"\r\n" not in first and "Würth".encode() in first and b'"width_internal": 1\n' in first
    library_state.write_text(local, json.loads(first))
    assert local.read_bytes() == first
    edited = json.loads(first)
    edited["resources"][0]["spec"]["pins"][1] = "3"
    diff = [line for line in difflib.unified_diff(first.decode().splitlines(), library_state.dump_text(edited).splitlines(),
                                                  lineterm="", n=0) if line[:1] in "+-" and line[:3] not in ("+++", "---")]
    assert diff == ['-          "2"', '+          "3"']


# --------------------------------------------------------------------------- 4: older symbol IR
def _old_symbol():
    return {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "SchLib",
            "assets": [], "resources": [{"name": "J1", "spec": {
                "implementations": [{"map_as_string": "(1:1),(2:2),(SH:SH),(3:3)"}],
                "primitives": [
                    {"kind": "parameter", "name": "Value", "font_id": 1, "autoposition": True, "at_internal": [0, 0]},
                    {"kind": "designator", "font_id": 1, "autoposition": False, "at_internal": [5, 5]},
                    {"kind": "label", "font_id": 2, "font_spec": dict(library_state.DEFAULT_SCH_FONT_SPEC)}]}}]}


def test_older_symbol_ir_is_upgraded_with_a_plain_report():
    document = _old_symbol()
    lines = library_state.migrate_symbol_ir(document)
    spec = document["resources"][0]["spec"]
    value, designator, label = spec["primitives"]
    assert spec["implementations"][0]["map_as_string"] == "(1:1),(2:2),(3:3),(SH:SH)"
    assert value == {"kind": "parameter", "name": "Value", "value": "", "autoposition": True,
                     "font_spec": library_state.DEFAULT_SCH_FONT_SPEC}
    assert designator["at_internal"] == [5, 5] and designator["font_spec"]["name"] == "Times New Roman"
    assert "font_id" not in label
    text = "\n".join(lines)
    assert "2 text font(s): font_id 1 -> font_spec" in text and "1 pin map(s) sorted" in text
    assert "1 at_internal" in text
    assert library_state.migrate_symbol_ir(document) == []   # idempotent
    pcblib = deepcopy(document); pcblib["library_kind"] = "PcbLib"
    assert library_state.migrate_symbol_ir(pcblib) == []


def test_apply_stages_the_upgraded_symbol_ir(host, env, capsys):
    root, _, _ = _repo(env)
    library = root / "hardware" / "altium" / "work" / "sym.SchLib"
    library.write_bytes(b"native-schlib-v1")
    desired = root / "hardware" / "altium" / "library-ir" / "desired" / "sym.schlib.json"
    desired.write_text(json.dumps({**_old_symbol(), "content_hash": "sha256:" + "0" * 64}), encoding="utf-8")
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    staged = json.loads(host.files[(WORK + "\\hardware\\altium\\library-ir\\desired\\sym.schlib.json").lower()])
    assert staged["resources"][0]["spec"]["primitives"][0]["font_spec"] == library_state.DEFAULT_SCH_FONT_SPEC
    assert staged["content_hash"] == library_state.content_hash(staged)
    assert "upgraded older symbol IR" in err


def test_apply_is_silent_about_a_migration_the_hash_does_not_see(host, env, capsys):
    """A pin map in another order hashes the same: no "upgraded"/"restamped" message for an unchanged file."""
    root, _, _ = _repo(env)
    library = root / "hardware" / "altium" / "work" / "sym.SchLib"
    library.write_bytes(b"native-schlib-v1")
    document = {"schema": library_state.BUNDLE_SCHEMA, "version": library_state.VERSION, "library_kind": "SchLib",
                "assets": [], "resources": [{"name": "J1", "spec": {
                    "implementations": [{"map_as_string": "(2:2),(1:1)"}],
                    "primitives": [{"kind": "label", "font_spec": dict(library_state.DEFAULT_SCH_FONT_SPEC)}]}}]}
    document["content_hash"] = library_state.content_hash(document)
    desired = root / "hardware" / "altium" / "library-ir" / "desired" / "sym.schlib.json"
    desired.write_text(json.dumps(document), encoding="utf-8")
    assert run(host, env, "apply", str(library), str(desired)) == 0, capsys.readouterr().err
    err = capsys.readouterr().err
    assert "upgraded older symbol IR" not in err and "restamped" not in err

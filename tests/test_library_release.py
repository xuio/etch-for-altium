import json

import pytest

from etch_for_altium.library_release import compile_manifest,execute,validate_manifest
from etch_for_altium.library_state import BUNDLE_SCHEMA,LOSS_SCHEMA,VERSION,canonical


def bundle(kind):
    primitive={"kind":"pad","designator":"1"} if kind=="PcbLib" else {"kind":"pin","designator":"1"}
    spec={"primitives":[primitive]}
    if kind=="SchLib": spec["implementations"]=[{"model_type":"PCBLIB","model_name":"FP_ONE","map_as_string":"(1:1)"}]
    return canonical({"schema":BUNDLE_SCHEMA,"version":VERSION,"library_kind":kind,"library_name":kind,
        "coordinate_system":{"linear_unit":"pm"},"layer_profile":{"schema":"org.etch.library-layer-profile","version":VERSION,"id":"test","roles":{"assembly.top":"Mechanical13"},"ambiguities":[]},
        "resources":[{"address":kind.lower()+".one","kind":"footprint" if kind=="PcbLib" else "symbol","name":"FP_ONE" if kind=="PcbLib" else "SYM_ONE","ownership":"managed","spec":spec}],
        "assets":[],"generator_sources":[],"loss_report":{"schema":LOSS_SCHEMA,"version":VERSION,"complete":True,"blockers":[]}})


def draft():
    def row(identifier,kind): return {"id":identifier,"kind":kind,"target_path":f"C:/{identifier}.{kind}","staging_path":f"C:/stage/{identifier}.{kind}","desired_bundle_path":f"C:/{identifier}.json","desired_bundle_host_path":identifier,"asset_directory":f"C:/assets/{identifier}","plan_path":f"C:/{identifier}.plan.json","state_path":f"C:/{identifier}.state.json","receipt_path":f"C:/{identifier}.receipt.json"}
    return {"release_id":"test-1","staging_root":"C:/stage","journal_path":"C:/stage/native.json","libraries":[row("pcb","PcbLib"),row("sch","SchLib")],"external_footprints":[]}


def test_compile_release_graph_validates_pin_pad_binding_and_order():
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"))
    assert validate_manifest(manifest)["valid"]
    assert manifest["order"]==["pcb","sch"]
    assert manifest["libraries"][1]["dependencies"]==["pcb"]
    assert manifest["bindings"][0]["footprint"]=="pcblib.one"


def test_compile_release_graph_fails_closed_on_bad_pad_map():
    bad=bundle("SchLib");bad["resources"][0]["spec"]["implementations"][0]["map_as_string"]="(1:2)";bad=canonical(bad)
    with pytest.raises(ValueError,match="invalid pin-pad binding"):
        compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib") if path=="pcb" else bad)


def test_release_executor_resumes_at_publish_without_reapplying(tmp_path):
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"));calls=[];publish_attempts=0
    def call(action,params):
        nonlocal publish_attempts;calls.append(action)
        if action=="library.release.prepare": return {"status":"prepared","entries":[{"id":"pcb"},{"id":"sch"}]}
        if action=="library.state.plan": return {"status":"planned","blocker_count":0}
        if action=="library.state.apply": return {"status":"converged","plan_hash":"sha256:"+"1"*64,"native_sha256":"2"*64,"source_snapshot":{}}
        publish_attempts+=1
        if publish_attempts==1: raise RuntimeError("interrupted publication response")
        return {"status":"published","journal_path":params["journal_path"],"entries":params["entries"]}
    journal=tmp_path/"release.json"
    with pytest.raises(RuntimeError): execute(manifest,call,journal_path=journal)
    result=execute(manifest,call,journal_path=journal)
    assert result["phase"]=="complete"
    assert calls.count("library.state.apply")==2
    assert calls.count("library.release.publish")==2
    assert json.loads(journal.read_text())["manifest_hash"]==manifest["content_hash"]

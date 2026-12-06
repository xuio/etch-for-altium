import json
from pathlib import Path
import re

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
    def row(identifier,kind): return {"id":identifier,"kind":kind,"target_path":f"C:/{identifier}.{kind}","staging_path":f"C:/stage/{identifier}.{kind}","desired_bundle_path":f"C:/{identifier}.json","desired_bundle_host_path":identifier,"asset_directory":f"C:/assets/{identifier}","plan_path":f"C:/{identifier}.plan.json","state_path":f"C:/{identifier}.state.json","receipt_path":f"C:/{identifier}.receipt.json","approval_path":f"C:/{identifier}.approval.json","attribution_ledger_path":f"C:/{identifier}.ledger.json"}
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


def test_release_executor_stops_for_approval_then_resumes_at_publish_without_reapplying(tmp_path):
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"));calls=[];publish_attempts=0
    def call(action,params):
        nonlocal publish_attempts;calls.append((action,params))
        if action=="library.release.prepare": return {"status":"prepared","entries":[{"id":"pcb"},{"id":"sch"}]}
        if action=="library.state.plan": return {"status":"planned","blocker_count":0,"plan_hash":"sha256:"+"1"*64}
        if action=="library.state.apply": return {"status":"converged","plan_hash":"sha256:"+"1"*64,"native_sha256":"2"*64,"source_snapshot":{}}
        publish_attempts+=1
        if publish_attempts==1: raise RuntimeError("interrupted publication response")
        return {"status":"published","journal_path":params["journal_path"],"entries":params["entries"]}
    journal=tmp_path/"release.json"
    first=execute(manifest,call,journal_path=journal)
    assert first["phase"]=="awaiting_approval"
    assert [row["approval_path"] for row in first["approvals_required"]]==["C:/pcb.approval.json","C:/sch.approval.json"]
    assert [action for action,_ in calls]==["library.release.prepare","library.state.plan","library.state.plan"]
    with pytest.raises(RuntimeError): execute(manifest,call,journal_path=journal)
    result=execute(manifest,call,journal_path=journal)
    actions=[action for action,_ in calls]
    assert result["phase"]=="complete"
    assert actions.count("library.state.plan")==2      # approved plans are never re-made
    assert actions.count("library.state.apply")==2
    assert actions.count("library.release.publish")==2
    applied=[params for action,params in calls if action=="library.state.apply"]
    assert applied[0]["approval_path"]=="C:/pcb.approval.json" and applied[0]["attribution_ledger_path"]=="C:/pcb.ledger.json"
    assert json.loads(journal.read_text())["manifest_hash"]==manifest["content_hash"]


def test_compile_requires_approval_inputs_per_library():
    value=draft();del value["libraries"][0]["approval_path"]
    with pytest.raises(ValueError,match="approval_path"):
        compile_manifest(value,bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"))


def test_release_apply_params_match_the_plugin_contract(tmp_path):
    """The release batch sends what library.state.apply requires and nothing it rejects (C# is the authority)."""
    root=Path(__file__).resolve().parents[1]/"native/managed-plugin/src/Etch.Plugin"
    state=(root/"LibraryStateActions.cs").read_text(encoding="utf-8")
    approval=(root/"ApprovalAttributionActions.cs").read_text(encoding="utf-8")
    accepted=set(re.findall(r'"([a-z_]+)"',re.search(r'"library\.state\.apply params"[^;]*;',state).group(0)))
    assert "ApprovalAttributionActions.Require(parameters" in state
    reader=approval[approval.index("static Inputs ReadInputs"):]
    required=set(re.findall(r'Required\(parameters, "([a-z_]+)"\)',reader[:reader.index("return new Inputs")]))
    assert required=={"approval_path","attribution_ledger_path"}
    hints=json.loads((root.parents[3]/"generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    required|={name for name,hint in hints["library.state.apply"]["params"].items() if isinstance(hint,dict) and hint.get("required")}
    required|={"plan_path"}                              # RequiredPath(parameters, "plan_path") on the apply route
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"));sent={}
    def call(action,params):
        sent.setdefault(action,params)
        if action=="library.release.prepare": return {"status":"prepared","entries":[]}
        if action=="library.state.plan": return {"status":"planned","blocker_count":0}
        if action=="library.state.apply": return {"status":"converged","native_sha256":"2"*64}
        return {"status":"published"}
    journal=tmp_path/"journal.json";execute(manifest,call,journal_path=journal);execute(manifest,call,journal_path=journal)
    params={name for name,value in sent["library.state.apply"].items() if value is not None}
    assert required<=params, sorted(required-params)
    assert params<=accepted, sorted(params-accepted)


def test_release_never_sends_null_params(tmp_path):
    """The plugin refuses a null field (INVALID_FIELD_TYPE, live 26.12): a row without prior_state_path must omit it."""
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"));sent=[]
    def call(action,params):
        sent.append((action,params))
        if action=="library.release.prepare": return {"status":"prepared","entries":[]}
        if action=="library.state.plan": return {"status":"planned","blocker_count":0}
        if action=="library.state.apply": return {"status":"converged","native_sha256":"2"*64}
        return {"status":"published"}
    journal=tmp_path/"journal.json";execute(manifest,call,journal_path=journal);execute(manifest,call,journal_path=journal)
    nulls=[(action,name) for action,params in sent for name,value in params.items() if value is None]
    assert not nulls, nulls
    assert {action for action,_ in sent}=={"library.release.prepare","library.state.plan","library.state.apply","library.release.publish"}


def test_release_plan_block_names_the_reason(tmp_path):
    manifest=compile_manifest(draft(),bundle_loader=lambda path:bundle("PcbLib" if path=="pcb" else "SchLib"))
    def call(action,params):
        if action=="library.release.prepare": return {"status":"prepared","entries":[]}
        return {"status":"blocked","blocker_count":1,"blockers":[{"address":"pcblib.one","reason":"electrical-risk approval required: drill"}]}
    with pytest.raises(RuntimeError,match="pcblib.one: electrical-risk approval required: drill"):
        execute(manifest,call,journal_path=tmp_path/"journal.json")

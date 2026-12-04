from copy import deepcopy
from pathlib import Path
import json

from etch_for_altium.library_state import BUNDLE_SCHEMA, LOSS_SCHEMA, VERSION, canonical, content_hash
from etch_for_altium.provider_release_gate import evaluate, evaluate_paths, validate_generator_drift


def bundle(kind):
    resource={"address":f"{kind.lower()}.one","kind":"footprint" if kind=="PcbLib" else "symbol","name":"ONE","ownership":"managed","spec":{"primitives":[]}}
    source={"generator":"native","capability_fingerprint":"worker","baseline_bundle_hash":"sha256:"+"1"*64,
            "cache_key":"sha256:"+"2"*64,"deltas":[{"annotation_type":"house-rule","annotation_id":"rule-1","scope":"$/primitives"}]}
    return canonical({"schema":BUNDLE_SCHEMA,"version":VERSION,"library_kind":kind,"library_name":"test",
        "coordinate_system":{"linear_unit":"pm"},"layer_profile":{"schema":"org.etch.library-layer-profile","version":VERSION,"id":"test","roles":{"assembly.top":"Mechanical13"},"ambiguities":[]},
        "resources":[resource],"assets":[],"generator_sources":[source] if kind=="PcbLib" else [],
        "loss_report":{"schema":LOSS_SCHEMA,"version":VERSION,"complete":True,"blockers":[]}})


def evidence():
    closure={"source_snapshot":{"commit":"a"*40},"scope":{"released_libraries_mutated":False},
        "layer_profile":{"assembly.top":"Mechanical13","ambiguity_fail_closed":True},
        "correction_equivalence":{"missing_corrections":[],"unexpected_unannotated_changes":[],"pcblib_apply_contains_all_correction_resources":True,"schlib_first_plan_exactly_matches_correction_resources":True},
        "pcblib":{"plan_hash":"sha256:"+"1"*64,"status":"converged","empty_second_plan_change_count":0,"empty_second_plan_blocker_count":0,"empty_second_plan_hash":"sha256:"+"2"*64},
        "schlib":{"plan_hash":"sha256:"+"3"*64,"status":"converged","empty_second_plan_change_count":0,"empty_second_plan_blocker_count":0,"empty_second_plan_hash":"sha256:"+"4"*64},
        "checks":{"candidate_only":True,"loss_reports_empty":True,"plans_hash_bound":True,"native_save_close_reopen_export_verified":True}}
    lifecycle={"status":"pass","electrical_approval":{"approval_recurred":False},"deletion_policy":{"protected_reason":"prevent_destroy"},"milestone":3}
    review={"status":"pass","native_canary":{"framing_visually_checked":True,"render_target_count":1,"change_count":1,"native_sha256_before":"x","native_sha256_after":"x"}}
    rollback={"status":"pass","fail_closed_sampling":{"rollback_verified":True}}
    pcb_plan={"status":"succeeded","result":{"status":"planned","plan_hash":"sha256:"+"7"*64,"desired_hash":bundle("PcbLib")["content_hash"],"change_count":0,"blocker_count":0,"source_snapshot":{"commit":"a"*40}}}
    sch_plan={"status":"succeeded","result":{"status":"planned","plan_hash":"sha256:"+"8"*64,"desired_hash":bundle("SchLib")["content_hash"],"change_count":0,"blocker_count":0,"source_snapshot":{"commit":"a"*40}}}
    pcb_plan["result"]["native_sha256"]="9"*64;sch_plan["result"]["native_sha256"]="a"*64
    compile_job={"status":"succeeded","result":{"bytes":10,"sha256":"5"*64,"source_documents":[{"kind":"PcbLib","sha256":"9"*64},{"kind":"SchLib","sha256":"a"*64}]},"messages":{"delta":{"newErrorCount":0,"requiresAttention":False}}}
    return closure,lifecycle,review,rollback,compile_job,pcb_plan,sch_plan


def test_thirteen_point_release_gate_plus_drift_amendment_passes():
    closure,lifecycle,review,rollback,compile_job,pcb_plan,sch_plan=evidence()
    result=evaluate(closure=closure,pcblib=bundle("PcbLib"),schlib=bundle("SchLib"),lifecycle=lifecycle,
        review=review,rollback=rollback,intlib_compile=compile_job,pcblib_plan=pcb_plan,schlib_plan=sch_plan,operator_runbook_sha256="6"*64)
    assert result["status"]=="pass" and len(result["gates"])==13
    assert result["amendments"][0]["id"]=="A4-generator-drift-annotations"


def test_release_gate_rejects_unannotated_generator_drift_and_compile_messages():
    pcb=bundle("PcbLib");pcb["generator_sources"][0]["deltas"][0].pop("annotation_id");pcb=canonical(pcb)
    assert not validate_generator_drift(pcb,required=True)["passed"]
    closure,lifecycle,review,rollback,compile_job,pcb_plan,sch_plan=evidence();compile_job["messages"]["delta"]={"newErrorCount":2,"requiresAttention":True};pcb_plan["result"]["desired_hash"]=pcb["content_hash"]
    result=evaluate(closure=closure,pcblib=pcb,schlib=bundle("SchLib"),lifecycle=lifecycle,
        review=review,rollback=rollback,intlib_compile=compile_job,pcblib_plan=pcb_plan,schlib_plan=sch_plan,operator_runbook_sha256="6"*64)
    failed={item["id"] for item in result["gates"]+result["amendments"] if not item["passed"]}
    assert failed=={"12-fresh-intlib-compile","A4-generator-drift-annotations"}


def _write_gate_inputs(root: Path) -> dict:
    closure,lifecycle,review,rollback,compile_job,pcb_plan,sch_plan=evidence()
    files={
        "closure":closure,"pcblib":bundle("PcbLib"),"schlib":bundle("SchLib"),
        "lifecycle":lifecycle,"review":review,"rollback":rollback,
        "intlib_compile":compile_job,"pcblib_plan":pcb_plan,"schlib_plan":sch_plan,
        "operator_runbook":{"runbook":"p4"},
    }
    root.mkdir(parents=True, exist_ok=True)
    paths={}
    for name,value in files.items():
        path=root/f"{name}.json"
        path.write_text(json.dumps(value),encoding="utf-8")
        paths[name+"_path"]=path
    return paths


def test_unchanged_release_gate_replays_from_file_sha_binding(tmp_path: Path):
    paths=_write_gate_inputs(tmp_path/"inputs")
    cache=tmp_path/"cache"
    live=evaluate_paths(**paths,cache_dir=cache)
    replay=evaluate_paths(**paths,cache_dir=cache)
    forced=evaluate_paths(**paths,cache_dir=cache,force_live=True)
    assert live["status"]==replay["status"]==forced["status"]=="pass"
    assert all(row.get("executed_live") is True and "replayed_from" not in row for row in live["gates"]+live["amendments"])
    assert all(row.get("replayed_from","").startswith("sha256:") and "executed_live" not in row for row in replay["gates"]+replay["amendments"])
    assert all(row.get("executed_live") is True for row in forced["gates"]+forced["amendments"])
    assert [row["id"] for row in live["gates"]]==[row["id"] for row in replay["gates"]]
    assert [row["passed"] for row in live["gates"]]==[row["passed"] for row in replay["gates"]]


def test_changed_input_file_fails_closed_to_live_evaluate(tmp_path: Path):
    paths=_write_gate_inputs(tmp_path/"inputs")
    cache=tmp_path/"cache"
    first=evaluate_paths(**paths,cache_dir=cache)
    rollback=json.loads(paths["rollback_path"].read_text(encoding="utf-8"))
    rollback["status"]="fail"
    paths["rollback_path"].write_text(json.dumps(rollback),encoding="utf-8")
    second=evaluate_paths(**paths,cache_dir=cache)
    assert first["status"]=="pass" and second["status"]=="fail"
    assert all(row.get("executed_live") is True for row in second["gates"]+second["amendments"])
    assert next(row for row in second["gates"] if row["id"]=="13-rollback-canary")["passed"] is False

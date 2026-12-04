from __future__ import annotations

"""Executable Provider v1 production gate over native evidence receipts."""

import hashlib
import json
from pathlib import Path
import re
from typing import Any

from .library_state import canonical, content_hash, validate_bundle


SCHEMA = "org.etch.provider-v1-release-gate"
VERSION = "1.0.0"
ANNOTATION_TYPES = {"vendor-citation", "review-finding", "house-rule"}


def _sha(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _load(path: Path) -> dict:
    return json.loads(path.read_text(encoding="utf-8-sig"))


def validate_generator_drift(bundle: dict, *, required: bool = False) -> dict:
    """Fail closed on generator deltas without machine-readable provenance."""
    sources=bundle.get("generator_sources",[]);issues=[];annotations=0
    if required and not sources:
        issues.append({"code":"generator-provenance-missing","path":"$.generator_sources"})
    if not isinstance(sources,list):
        return {"passed":False,"source_count":0,"annotation_count":0,
                "issues":[{"code":"generator-sources-type","path":"$.generator_sources"}]}
    for source_index,source in enumerate(sources):
        prefix=f"$.generator_sources[{source_index}]"
        if not isinstance(source,dict):issues.append({"code":"generator-source-type","path":prefix});continue
        for field in ("generator","capability_fingerprint","baseline_bundle_hash","cache_key"):
            if not isinstance(source.get(field),str) or not source[field]:issues.append({"code":"generator-source-field","path":f"{prefix}.{field}"})
        deltas=source.get("deltas")
        if not isinstance(deltas,list):issues.append({"code":"generator-deltas-type","path":f"{prefix}.deltas"});continue
        for delta_index,delta in enumerate(deltas):
            path=f"{prefix}.deltas[{delta_index}]"
            if not isinstance(delta,dict):issues.append({"code":"generator-delta-type","path":path});continue
            annotation_type=delta.get("annotation_type");annotation_id=delta.get("annotation_id");scope=delta.get("scope")
            if annotation_type not in ANNOTATION_TYPES:issues.append({"code":"generator-delta-annotation-type","path":path+".annotation_type"})
            if not isinstance(annotation_id,str) or not annotation_id.strip():issues.append({"code":"generator-delta-annotation-id","path":path+".annotation_id"})
            if not ((isinstance(scope,str) and scope.strip()) or (isinstance(scope,list) and scope and all(isinstance(value,str) and value for value in scope))):issues.append({"code":"generator-delta-scope","path":path+".scope"})
            if annotation_type in ANNOTATION_TYPES and isinstance(annotation_id,str) and annotation_id.strip() and ((isinstance(scope,str) and scope.strip()) or isinstance(scope,list) and scope):annotations+=1
        baseline=source.get("baseline_spec_hash");desired=source.get("desired_spec_hash");address=source.get("resource_address")
        if any(value is not None for value in (baseline,desired,address)):
            if not isinstance(address,str) or not address:issues.append({"code":"generator-resource-address","path":prefix+".resource_address"})
            if not isinstance(baseline,str) or not re.fullmatch(r"sha256:[0-9a-f]{64}",baseline):issues.append({"code":"generator-baseline-spec-hash","path":prefix+".baseline_spec_hash"})
            if not isinstance(desired,str) or not re.fullmatch(r"sha256:[0-9a-f]{64}",desired):issues.append({"code":"generator-desired-spec-hash","path":prefix+".desired_spec_hash"})
            resources={item["address"]:item for item in bundle.get("resources",[]) if isinstance(item,dict) and isinstance(item.get("address"),str)}
            if address not in resources:issues.append({"code":"generator-resource-missing","path":prefix+".resource_address"})
            elif desired!=content_hash(resources[address]["spec"]):issues.append({"code":"generator-desired-hash-stale","path":prefix+".desired_spec_hash"})
            if baseline!=desired and not deltas:issues.append({"code":"generator-drift-unannotated","path":prefix+".deltas"})
    return {"passed":not issues,"source_count":len(sources),"annotation_count":annotations,"issues":issues}


def _gate(identifier: str, passed: bool, evidence: Any) -> dict:
    return {"id":identifier,"passed":bool(passed),"evidence":evidence}


def _plan_proof(job: dict, bundle: dict, source_commit: str) -> tuple[bool, dict]:
    result=job.get("result",job);job_status=job.get("status",result.get("status"))
    evidence={"job_status":job_status,"plan_status":result.get("status"),"plan_hash":result.get("plan_hash"),
              "desired_hash":result.get("desired_hash"),"change_count":result.get("change_count"),
              "blocker_count":result.get("blocker_count"),"cache_hit":result.get("cache_hit"),
              "source_snapshot":result.get("source_snapshot")}
    passed=(job_status=="succeeded" and result.get("status") in {"planned","converged"}
            and result.get("change_count")==0 and result.get("blocker_count")==0
            and result.get("desired_hash")==bundle.get("content_hash")
            and result.get("source_snapshot",{}).get("commit")==source_commit
            and bool(re.fullmatch(r"sha256:[0-9a-f]{64}",str(result.get("plan_hash","")))))
    return passed,evidence


def evaluate(*, closure: dict, pcblib: dict, schlib: dict, lifecycle: dict,
             review: dict, rollback: dict, intlib_compile: dict,
             pcblib_plan: dict, schlib_plan: dict, operator_runbook_sha256: str) -> dict:
    pcb_validation=validate_bundle(pcblib,require_complete=True);sch_validation=validate_bundle(schlib,require_complete=True)
    snapshot=closure.get("source_snapshot",{});scope=closure.get("scope",{});checks=closure.get("checks",{})
    correction=closure.get("correction_equivalence",{});pcb=closure.get("pcblib",{});sch=closure.get("schlib",{})
    compile_result=intlib_compile.get("result",intlib_compile);compile_status=intlib_compile.get("status",compile_result.get("status"));compile_messages=intlib_compile.get("messages",{}).get("delta",{})
    source_commit=str(snapshot.get("commit",""));pcb_plan_ok,pcb_plan_evidence=_plan_proof(pcblib_plan,pcblib,source_commit);sch_plan_ok,sch_plan_evidence=_plan_proof(schlib_plan,schlib,source_commit)
    source_hashes={str(item.get("kind","")).lower():item.get("sha256") for item in compile_result.get("source_documents",[]) if isinstance(item,dict)}
    exact_compile_sources=(source_hashes.get("pcblib")==pcblib_plan.get("result",pcblib_plan).get("native_sha256") and source_hashes.get("schlib")==schlib_plan.get("result",schlib_plan).get("native_sha256"))
    gates=[
        _gate("01-source-snapshot-pinned",bool(re.fullmatch(r"[0-9a-f]{40}",str(snapshot.get("commit","")))),snapshot),
        _gate("02-candidate-only-boundary",scope.get("released_libraries_mutated") is False and checks.get("candidate_only") is True,scope),
        _gate("03-desired-bundles-canonical",pcb_validation["valid"] and sch_validation["valid"],{"PcbLib":pcb_validation,"SchLib":sch_validation}),
        _gate("04-empty-loss-exports",checks.get("loss_reports_empty") is True and pcblib.get("loss_report",{}).get("complete") is True and schlib.get("loss_report",{}).get("complete") is True,{"closure":checks.get("loss_reports_empty")}),
        _gate("05-explicit-layer-profile",closure.get("layer_profile",{}).get("assembly.top")=="Mechanical13" and closure.get("layer_profile",{}).get("ambiguity_fail_closed") is True,closure.get("layer_profile")),
        _gate("06-correction-equivalence",not correction.get("missing_corrections") and not correction.get("unexpected_unannotated_changes") and correction.get("pcblib_apply_contains_all_correction_resources") is True and correction.get("schlib_first_plan_exactly_matches_correction_resources") is True,correction),
        _gate("07-hash-bound-blocker-free-plans",checks.get("plans_hash_bound") is True and pcb_plan_ok and sch_plan_ok,{"PcbLib":pcb_plan_evidence,"SchLib":sch_plan_evidence}),
        _gate("08-lifecycle-electrical-policy",lifecycle.get("status")=="pass" and lifecycle.get("electrical_approval",{}).get("approval_recurred") is False and lifecycle.get("deletion_policy",{}).get("protected_reason")=="prevent_destroy",{"receipt":lifecycle.get("milestone")}),
        _gate("09-changed-resource-native-review",review.get("status")=="pass" and review.get("native_canary",{}).get("framing_visually_checked") is True and review.get("native_canary",{}).get("render_target_count")==review.get("native_canary",{}).get("change_count") and review.get("native_canary",{}).get("native_sha256_before")==review.get("native_canary",{}).get("native_sha256_after"),review.get("native_canary")),
        _gate("10-transactional-save-reopen-readback",checks.get("native_save_close_reopen_export_verified") is True and pcb.get("status")=="converged" and sch.get("status")=="converged",checks),
        _gate("11-empty-second-plan",all(value.get("empty_second_plan_change_count")==0 and value.get("empty_second_plan_blocker_count")==0 for value in (pcb,sch)),{"PcbLib":pcb.get("empty_second_plan_hash"),"SchLib":sch.get("empty_second_plan_hash")}),
        _gate("12-fresh-intlib-compile",compile_status in {"succeeded","compiled"} and compile_result.get("bytes",0)>0 and bool(re.fullmatch(r"[0-9a-f]{64}",str(compile_result.get("sha256","")))) and exact_compile_sources and compile_messages.get("newErrorCount",0)==0 and compile_messages.get("requiresAttention",False) is False,{"bytes":compile_result.get("bytes"),"sha256":compile_result.get("sha256"),"source_documents":compile_result.get("source_documents",[]),"exact_plan_sources":exact_compile_sources,"messages":compile_messages}),
        _gate("13-rollback-canary",rollback.get("status")=="pass" and rollback.get("fail_closed_sampling",{}).get("rollback_verified") is True,rollback.get("fail_closed_sampling")),
    ]
    drift=validate_generator_drift(pcblib,required=True)
    amendment=_gate("A4-generator-drift-annotations",drift["passed"],drift)
    passed=all(item["passed"] for item in gates) and amendment["passed"] and bool(re.fullmatch(r"[0-9a-f]{64}",operator_runbook_sha256))
    result={"schema":SCHEMA,"version":VERSION,"status":"pass" if passed else "fail",
            "source_snapshot":snapshot,"gate_count":13,"gates":gates,"amendments":[amendment],
            "operator_runbook_sha256":operator_runbook_sha256,"production_library_mutated":False,
            "authority":"host verification of canonical bundles plus hash-bound native provider receipts; no production mutation"}
    return canonical(result)


INPUT_NAMES = (
    "closure","pcblib","schlib","lifecycle","review","rollback",
    "intlib_compile","pcblib_plan","schlib_plan","operator_runbook",
)
GATE_REPLAY_FINGERPRINT = "provider-release-gate-replay-v1"


def _input_sha256s(*, closure_path: Path, pcblib_path: Path, schlib_path: Path,
                   lifecycle_path: Path, review_path: Path, rollback_path: Path,
                   intlib_compile_path: Path, pcblib_plan_path: Path, schlib_plan_path: Path,
                   operator_runbook_path: Path) -> dict[str, str]:
    paths = {
        "closure": closure_path, "pcblib": pcblib_path, "schlib": schlib_path,
        "lifecycle": lifecycle_path, "review": review_path, "rollback": rollback_path,
        "intlib_compile": intlib_compile_path, "pcblib_plan": pcblib_plan_path,
        "schlib_plan": schlib_plan_path, "operator_runbook": operator_runbook_path,
    }
    return {name: _sha(path) for name, path in paths.items()}


def _binding_key(input_sha256s: dict[str, str]) -> str:
    payload = GATE_REPLAY_FINGERPRINT + "\n" + SCHEMA + "\n" + VERSION + "\n"
    payload += "\n".join(f"{name}={input_sha256s[name]}" for name in INPUT_NAMES)
    return hashlib.sha256(payload.encode("utf-8")).hexdigest()


def _stamp_gates(result: dict, *, replayed_from: str | None) -> dict:
    stamped = json.loads(json.dumps(result))
    for row in stamped.get("gates", []) + stamped.get("amendments", []):
        if replayed_from:
            row["replayed_from"] = replayed_from
            row.pop("executed_live", None)
        else:
            row["executed_live"] = True
            row.pop("replayed_from", None)
    stamped["gate_replay"] = {
        "mode": "replayed" if replayed_from else "executed-live",
        "replayed_from": replayed_from,
        "fingerprint": GATE_REPLAY_FINGERPRINT,
    }
    return stamped


def evaluate_paths(*, closure_path: Path, pcblib_path: Path, schlib_path: Path,
                   lifecycle_path: Path, review_path: Path, rollback_path: Path,
                   intlib_compile_path: Path, pcblib_plan_path: Path, schlib_plan_path: Path,
                   operator_runbook_path: Path, cache_dir: Path | None = None,
                   force_live: bool = False) -> dict:
    input_sha256s = _input_sha256s(
        closure_path=closure_path, pcblib_path=pcblib_path, schlib_path=schlib_path,
        lifecycle_path=lifecycle_path, review_path=review_path, rollback_path=rollback_path,
        intlib_compile_path=intlib_compile_path, pcblib_plan_path=pcblib_plan_path,
        schlib_plan_path=schlib_plan_path, operator_runbook_path=operator_runbook_path)
    key = _binding_key(input_sha256s)
    cache_path = (cache_dir / "v1" / f"{key}.json") if cache_dir is not None else None
    if cache_path is not None and not force_live and cache_path.is_file():
        try:
            envelope = _load(cache_path)
            if (envelope.get("schema") == "org.etch.provider-v1-release-gate-binding"
                    and envelope.get("input_sha256s") == input_sha256s
                    and envelope.get("fingerprint") == GATE_REPLAY_FINGERPRINT
                    and isinstance(envelope.get("result"), dict)):
                return canonical(_stamp_gates(envelope["result"], replayed_from="sha256:"+key))
        except (OSError, json.JSONDecodeError, TypeError, ValueError):
            pass
    result = evaluate(closure=_load(closure_path), pcblib=_load(pcblib_path), schlib=_load(schlib_path),
                      lifecycle=_load(lifecycle_path), review=_load(review_path), rollback=_load(rollback_path),
                      intlib_compile=_load(intlib_compile_path), pcblib_plan=_load(pcblib_plan_path),
                      schlib_plan=_load(schlib_plan_path), operator_runbook_sha256=input_sha256s["operator_runbook"])
    live = _stamp_gates(result, replayed_from=None)
    if cache_path is not None:
        cache_path.parent.mkdir(parents=True, exist_ok=True)
        cache_path.write_text(json.dumps({
            "schema": "org.etch.provider-v1-release-gate-binding",
            "version": VERSION,
            "fingerprint": GATE_REPLAY_FINGERPRINT,
            "input_sha256s": input_sha256s,
            "result": live,
        }, indent=2, sort_keys=True), encoding="utf-8")
    return canonical(live)

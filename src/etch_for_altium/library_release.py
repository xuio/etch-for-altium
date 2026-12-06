from __future__ import annotations

"""Dependency-aware, restartable multi-library provider release orchestration."""

from copy import deepcopy
import json
from pathlib import Path
import re
from typing import Any, Callable

from .library_state import canonical, content_hash, load, validate_bundle


SCHEMA="org.etch.library-release"
JOURNAL_SCHEMA="org.etch.library-release-host-journal"
VERSION="1.0.0"
_MAP=re.compile(r"\(([^():,]+):([^():,]+)\)")


def _write(path: Path, value: dict) -> None:
    path.parent.mkdir(parents=True,exist_ok=True);temporary=path.with_name(path.name+".tmp")
    temporary.write_text(json.dumps(value,ensure_ascii=False,sort_keys=True,indent=2)+"\n",encoding="utf-8");temporary.replace(path)


def _topological(libraries: list[dict]) -> list[str]:
    by_id={item["id"]:item for item in libraries};remaining=set(by_id);ordered=[]
    while remaining:
        ready=sorted(item for item in remaining if set(by_id[item].get("dependencies",[]))<=set(ordered))
        if not ready: raise ValueError("library release dependency graph contains a cycle or unknown dependency")
        ordered.extend(ready);remaining.difference_update(ready)
    return ordered


def compile_manifest(draft: dict, *, bundle_loader: Callable[[str],dict]=load) -> dict:
    """Compile bundle bindings into an immutable, content-addressed release graph."""
    allowed={"release_id","staging_root","journal_path","libraries","external_footprints"}
    unknown=set(draft)-allowed
    if unknown: raise ValueError(f"unknown release draft fields: {len(unknown)} not allowed (field names are not echoed)")
    release_id=draft.get("release_id","")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,63}",release_id): raise ValueError("invalid release_id")
    rows=deepcopy(draft.get("libraries",[]));ids=[row.get("id") for row in rows]
    if not rows or any(not isinstance(value,str) for value in ids) or len(set(ids))!=len(ids): raise ValueError("libraries require unique string ids")
    bundles={};exports={}
    for position,row in enumerate(rows):
        required=("id","kind","target_path","staging_path","desired_bundle_path","asset_directory","plan_path","state_path","receipt_path","approval_path","attribution_ledger_path")
        missing=[field for field in required if not isinstance(row.get(field),str) or not row[field]]
        # positions and the required names only: never echo values read from the draft
        if missing: raise ValueError(f"library release entry {position} missing fields: {missing}")
        host=row.pop("desired_bundle_host_path",row.get("desired_bundle_path"));bundle=bundle_loader(host);validation=validate_bundle(bundle,require_complete=True)
        if not validation["valid"]: raise ValueError(f"{row['id']} desired bundle invalid: {validation['errors']}")
        if bundle["library_kind"]!=row.get("kind"): raise ValueError(f"{row['id']} library kind mismatch")
        bundles[row["id"]]=bundle;row["desired_hash"]=bundle["content_hash"];row["resource_count"]=len(bundle["resources"]);row["dependencies"]=[]
        if row["kind"]=="PcbLib":
            for resource in bundle["resources"]:
                exports.setdefault(resource["name"],[]).append((row["id"],resource))
    external=set(draft.get("external_footprints",[]));bindings=[]
    for row in rows:
        if row["kind"]!="SchLib": continue
        for symbol in bundles[row["id"]]["resources"]:
            pins={str(item.get("designator","")) for item in symbol["spec"].get("primitives",[]) if item.get("kind")=="pin"}
            for implementation in symbol["spec"].get("implementations",[]):
                if str(implementation.get("model_type","")).upper()!="PCBLIB": continue
                model=implementation.get("model_name","");matches=exports.get(model,[])
                if not matches:
                    if model in external: continue
                    raise ValueError(f"unresolved footprint binding: {symbol['address']} -> {model}")
                if len(matches)!=1: raise ValueError(f"ambiguous footprint binding: {symbol['address']} -> {model}")
                dependency,footprint=matches[0];pads={str(item.get("designator","")) for item in footprint["spec"].get("primitives",[]) if item.get("kind")=="pad"}
                mapping=_MAP.findall(implementation.get("map_as_string","") or "")
                missing_pins=sorted({left.strip() for left,_ in mapping}-pins);missing_pads=sorted({right.strip() for _,right in mapping}-pads)
                if missing_pins or missing_pads: raise ValueError(f"invalid pin-pad binding {symbol['address']} -> {footprint['address']}: pins={missing_pins} pads={missing_pads}")
                row["dependencies"].append(dependency);bindings.append({"symbol":symbol["address"],"implementation":model,"footprint":footprint["address"],"library":dependency,"map_hash":content_hash(implementation.get("map_as_string",""))})
        row["dependencies"]=sorted(set(row["dependencies"]))
    order=_topological(rows);result={"schema":SCHEMA,"version":VERSION,"release_id":release_id,"staging_root":draft["staging_root"],"journal_path":draft["journal_path"],"libraries":sorted(rows,key=lambda item:item["id"]),"bindings":sorted(bindings,key=lambda item:(item["symbol"],item["implementation"])),"order":order,"external_footprints":sorted(external)}
    return canonical(result)


def validate_manifest(value: dict) -> dict:
    errors=[]
    if value.get("schema")!=SCHEMA or value.get("version")!=VERSION: errors.append("unsupported schema/version")
    supplied=value.get("content_hash");actual=content_hash(value)
    if supplied!=actual: errors.append(f"stale content_hash: expected {actual}")
    try:
        order=_topological(value.get("libraries",[]))
        if order!=value.get("order"): errors.append("release order is stale")
    except (KeyError,TypeError,ValueError) as error: errors.append(str(error))
    ids={item.get("id") for item in value.get("libraries",[]) if isinstance(item,dict)}
    for position,binding in enumerate(value.get("bindings",[])):
        if binding.get("library") not in ids: errors.append(f"binding {position} references an unknown library")
    return {"valid":not errors,"errors":errors,"library_count":len(value.get("libraries",[])),"binding_count":len(value.get("bindings",[]))}


APPLY_INPUTS=("approval_path","attribution_ledger_path")


def _common(row: dict) -> dict:
    common={"path":row["staging_path"],"desired_bundle_path":row["desired_bundle_path"],"asset_directory":row["asset_directory"]}
    for name in ("layer_profile","require_layer_profile","allow_delete","approvals"):
        if name in row: common[name]=deepcopy(row[name])
    return common


def _prior(row: dict) -> dict:
    # The plugin refuses a null prior_state_path: send it only when the row names one.
    return {"prior_state_path":row["prior_state_path"]} if row.get("prior_state_path") else {}


def execute(manifest: dict, call: Callable[[str,dict],dict], *, journal_path: Path) -> dict:
    """Run or resume one serial native release; only publication mutates targets.

    The first run prepares the staging copies, writes one saved plan per library and stops with
    phase ``awaiting_approval``. Each plan then goes through the normal reviewed approval flow
    (``etch release review`` / ``review-plan`` and ``etch release approve`` into the row's
    ``approval_path``). The next run applies every saved plan with its approval and attribution
    ledger, then publishes all libraries together. Plans are never re-made after approval.
    """
    validation=validate_manifest(manifest)
    if not validation["valid"]: raise ValueError(validation["errors"])
    missing=[row.get("id") for row in manifest["libraries"] if any(not row.get(name) for name in APPLY_INPUTS)]
    if missing: raise ValueError(f"release libraries need approval_path and attribution_ledger_path: {missing}")
    manifest_hash=manifest["content_hash"]
    if journal_path.exists():
        journal=json.loads(journal_path.read_text(encoding="utf-8-sig"))
        if journal.get("manifest_hash")!=manifest_hash: raise ValueError("release journal belongs to a different manifest")
        if journal.get("phase")=="complete": return journal
    else:
        journal={"schema":JOURNAL_SCHEMA,"version":VERSION,"release_id":manifest["release_id"],"manifest_hash":manifest_hash,"phase":"starting","libraries":{}}
        _write(journal_path,journal)
    by_id={row["id"]:row for row in manifest["libraries"]}
    if journal["phase"]=="starting":
        entries=[{"id":row["id"],"source_path":row["target_path"],"staging_path":row["staging_path"],**({"expected_sha256":row["source_sha256"]} if row.get("source_sha256") else {})} for row in manifest["libraries"]]
        prepared=call("library.release.prepare",{"release_id":manifest["release_id"],"entries":entries,"journal_path":manifest["journal_path"]})
        result=prepared.get("result",prepared)
        if result.get("status")!="prepared": raise RuntimeError("native release prepare did not complete")
        journal["phase"]="prepared";journal["prepared_entries"]=result["entries"];_write(journal_path,journal)
    if journal["phase"]=="prepared":
        for identifier in manifest["order"]:
            if journal["libraries"].get(identifier,{}).get("status")=="planned": continue
            row=by_id[identifier]
            planned=call("library.state.plan",{**_common(row),**_prior(row),"plan_path":row["plan_path"]})
            plan=planned.get("result",planned)
            if plan.get("status")!="planned" or plan.get("blocker_count")!=0:
                # name each blocker's resource and reason (for example a missing electrical-risk approval; the row's "approvals" lists them)
                reasons="; ".join(f"{item.get('address')}: {item.get('reason')}" for item in (plan.get("blockers") or [])[:5] if isinstance(item,dict))
                raise RuntimeError(f"release plan blocked for {identifier}"+(f" ({reasons})" if reasons else ""))
            journal["libraries"][identifier]={"status":"planned","plan_hash":plan.get("plan_hash"),"plan_path":row["plan_path"]};_write(journal_path,journal)
        journal["phase"]="awaiting_approval"
        journal["approvals_required"]=[{"id":identifier,"plan_path":by_id[identifier]["plan_path"],"plan_hash":journal["libraries"][identifier].get("plan_hash"),"approval_path":by_id[identifier]["approval_path"]} for identifier in manifest["order"]]
        _write(journal_path,journal);return journal
    for identifier in manifest["order"]:
        if journal["libraries"].get(identifier,{}).get("status")=="converged": continue
        row=by_id[identifier];planned_hash=journal["libraries"].get(identifier,{}).get("plan_hash")
        applied=call("library.state.apply",{**_common(row),**_prior(row),"plan_path":row["plan_path"],"state_path":row["state_path"],"receipt_path":row["receipt_path"],**{name:row[name] for name in APPLY_INPUTS}})
        result=applied.get("result",applied)
        if result.get("status")!="converged" or not re.fullmatch(r"[0-9a-f]{64}",str(result.get("native_sha256",""))): raise RuntimeError(f"candidate convergence failed for {identifier}")
        if planned_hash and result.get("plan_hash") and result["plan_hash"]!=planned_hash: raise RuntimeError(f"applied plan differs from the approved plan for {identifier}")
        journal["libraries"][identifier]={"status":"converged","plan_hash":result.get("plan_hash"),"native_sha256":result["native_sha256"],"source_snapshot":result.get("source_snapshot")};_write(journal_path,journal)
    entries=[{"id":identifier,"staging_path":by_id[identifier]["staging_path"],"target_path":by_id[identifier]["target_path"],"expected_sha256":journal["libraries"][identifier]["native_sha256"]} for identifier in manifest["order"]]
    journal["phase"]="publishing";journal["publish_entries"]=entries;_write(journal_path,journal)
    published=call("library.release.publish",{"release_id":manifest["release_id"],"entries":entries,"journal_path":manifest["journal_path"]});result=published.get("result",published)
    if result.get("status")!="published": raise RuntimeError("native release publication did not complete")
    journal["phase"]="complete";journal["publication"]={"status":"published","journal_path":result.get("journal_path"),"entries":result.get("entries")};journal["production_library_mutated"]=True;_write(journal_path,journal);return journal

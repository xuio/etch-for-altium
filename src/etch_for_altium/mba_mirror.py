from __future__ import annotations

from collections import defaultdict
from copy import deepcopy
import hashlib
from typing import Any
from urllib.parse import quote

from .design_merkle import VERSION, qualified_hash

SNAPSHOT_SCHEMA = "org.etch.mba-native-snapshot"
BINDINGS_SCHEMA = "org.etch.mba-child-bindings"
PROVIDER_FINGERPRINT = qualified_hash({"codec": "org.etch.mba-mirror-codec", "version": VERSION,
    "identity": "mint-on-first-observation; child manifests and contracts hash-bound", "writes": "none"})


def _mint(prefix: str, seed: str) -> str: return prefix + hashlib.sha256(seed.encode()).hexdigest()[:20]
def _escape(value: str) -> str: return quote(value, safe="").replace("%", "~").lower()
def _resource(address: str, kind: str, spec: dict, properties: dict) -> dict:
    return {"schema":"org.etch.multiboard-resource","version":VERSION,"address":address,"resource_type":kind,
        "ownership":"observe","spec":spec,"altium":{"round_trip_required":True,"properties":properties}}


def project(snapshot: dict[str, Any], bindings: dict[str, Any], prior_collections: dict[str,list[dict]]|None=None) -> dict:
    if snapshot.get("schema") != SNAPSHOT_SCHEMA or snapshot.get("version") != VERSION: raise ValueError("unsupported MbaDoc native snapshot")
    if bindings.get("schema") != BINDINGS_SCHEMA or bindings.get("version") != VERSION: raise ValueError("unsupported MbaDoc child bindings")
    prior={r["address"]:r for rows in (prior_collections or {}).values() for r in rows}
    groups=defaultdict(list)
    for r in prior.values():
        if r.get("resource_type")=="board-instance" and (key:=r.get("altium",{}).get("properties",{}).get("correlation_key")): groups[key].append(r["address"])
    prior_parts={k:v[0] for k,v in groups.items() if len(v)==1}
    binding_groups=defaultdict(list)
    for row in bindings.get("bindings",[]): binding_groups[row.get("design_file","").lower()].append(row)
    binding_map={k:v[0] for k,v in binding_groups.items() if k and len(v)==1}; ambiguous={k for k,v in binding_groups.items() if not k or len(v)!=1}
    resources=[]; blockers=[]; reviewed=[]; part_addresses={}; connector_addresses={}
    def block(code,address,message,native): blockers.append({"id":_mint("loss-",f"{code}:{address}"),"code":code,"address":address,"message":message,"capability":"multiboard-correlation","native":deepcopy(native)})
    for part in sorted(snapshot.get("parts",[]),key=lambda r:r["part_id"]):
        pid,name,design=part["part_id"],part.get("name",""),part.get("design_file",""); key=f"{design}\n{name}"
        address=prior_parts.get(key) or _mint("mba/board-instance/b-",key)
        if address in part_addresses.values(): block("BOARD_INSTANCE_IDENTITY_AMBIGUOUS",address,"More than one native part maps to the same stable identity.",part); continue
        part_addresses[pid]=address; binding=binding_map.get(design.lower())
        if design.lower() in ambiguous or binding is None: block("CHILD_BINDING_AMBIGUOUS" if design.lower() in ambiguous else "CHILD_BINDING_MISSING",address,"Every native board instance requires exactly one verified child binding.",part); continue
        resources += [_resource(address,"board-instance",{"name":name,"board_manifest_hash":binding["board_manifest_hash"],"project_contract_hash":binding["project_contract_hash"]},{"part_id":pid,"design_file":design,"correlation_key":key}),
            _resource(address.replace("board-instance","transform"),"transform",{"board_instance_address":address,"matrix_nm_udeg":deepcopy(part.get("matrix_nm_udeg"))},{"encoding":"rotation coefficients q1e9; translation nanometres"})]
        native={r.get("name","").lower():r for r in part.get("components",[])}
        for connector in sorted(binding.get("connectors",[]),key=lambda r:r.get("component_name","").lower()):
            cname=connector.get("component_name",""); component=native.get(cname.lower())
            if component is None: block("CONNECTOR_COMPONENT_MISSING",address+"/connector/unresolved","Bound connector is absent from the native child board instance.",connector); continue
            caddress=address+"/connector/"+_escape(cname); identity=(pid,component["component_id"])
            if identity in connector_addresses: block("CONNECTOR_IDENTITY_AMBIGUOUS",caddress,"Native connector identity is ambiguous.",connector); continue
            connector_addresses[identity]=caddress; resources.append(_resource(caddress,"connector-instance",{"name":cname,"board_instance_address":address,"component_address":connector["component_address"],"connector_contract_address":connector["connector_contract_address"]},{"component_id":component["component_id"]}))
    mate_keys=set()
    for mate in sorted(snapshot.get("mates",[]),key=lambda r:r["mate_id"]):
        def resolve(item): return connector_addresses.get((item.get("part_id"),item.get("component_id")))
        left,right=resolve(mate.get("item_a",{})),resolve(mate.get("item_b",{})); unresolved=f"mba/mated-pair/unresolved-{mate.get('mate_id',-1)}"
        if left is None or right is None: block("MATE_ITEM_UNRESOLVED",unresolved,"Native mate endpoint is not bound to a child connector contract.",mate); continue
        ordered=sorted((left,right)); key="\n".join(ordered); address=_mint("mba/mated-pair/m-",key)
        if key in mate_keys: block("MATE_IDENTITY_AMBIGUOUS",address,"Multiple native mates map to the same connector pair.",mate); continue
        mate_keys.add(key); resources.append(_resource(address,"mated-pair",{"item_a":ordered[0],"item_b":ordered[1],"mate_type":mate.get("mate_type"),"name":mate.get("orientation")},{"mate_id":mate.get("mate_id"),"settings":deepcopy(mate.get("settings"))}))
    resources.append(_resource("mba/validation/native-model","validation-result",{"validation_kind":"native-model-census","rows":[{"part_count":snapshot.get("part_count"),"mate_count":snapshot.get("mate_count")}]},{"unit":snapshot.get("unit")}))
    reviewed.extend(deepcopy(snapshot.get("reviewed_observe_only",[]))); collections=defaultdict(list)
    for r in resources: collections[r["resource_type"]+"s"].append(r)
    collections={k:sorted(v,key=lambda r:r["address"]) for k,v in sorted(collections.items())}; loss={"schema":"org.etch.design-loss-report","version":VERSION,"complete":not blockers,"blockers":blockers,"reviewed_observe_only":reviewed}
    policy_hash=qualified_hash({"policy":"org.etch.mba-observe-v1","bindings_hash":qualified_hash(bindings)})
    bundle={"document_kind":"mbadoc","document_id":snapshot["document_id"],"native":{"path":snapshot["path"],"sha256":snapshot["native_sha256"],"provider_fingerprint":PROVIDER_FINGERPRINT},"policy_hash":policy_hash,"collections":collections,"loss_report":loss,"assets":{"schema":"org.etch.asset-index","version":VERSION,"assets":[]}}
    current={r["address"]:qualified_hash(r) for r in resources}; old={a:qualified_hash(r) for a,r in prior.items()}
    return {"bundle_input":bundle,"dirty_addresses":sorted(a for a,h in current.items() if old.get(a)!=h),"reused_addresses":sorted(a for a,h in current.items() if old.get(a)==h),"removed_addresses":sorted(set(old)-set(current))}

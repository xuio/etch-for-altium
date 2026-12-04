from __future__ import annotations

"""Independent Python cross-check for explicit .NET schema migrations."""

from copy import deepcopy
from typing import Any

from .design_merkle import qualified_hash

VERSION = "2.0.0"
PLAN_SCHEMA = "org.etch.schema-migration-plan"

_CURRENT = {
    "org.etch.component": "0.1.0", "org.etch.symbol": "0.1.0", "org.etch.library-release": "0.1.0",
    "org.etch.library-bundle": "1.0.0", "org.etch.library-state": "1.0.0",
    "org.etch.altium.desired-state": "1.0.0",
}

_REGISTRY = [
    ("component-0.0.1-to-0.1.0", "org.etch.component", "0.0.1", "org.etch.component", "0.1.0",
     {"component_id":"id","component_name":"name","manufacturer_part_number":"mpn","default_designator":"designator_prefix","models":"footprints","supplier_links":"sourcing"}, "root-renames"),
    ("symbol-0.0.1-to-0.1.0", "org.etch.symbol", "0.0.1", "org.etch.symbol", "0.1.0",
     {"component_name":"name","symbol_parts":"parts","terminals":"pins","drawing":"graphics"}, "root-renames"),
    ("library-release-0.0.1-to-0.1.0", "org.etch.library-release", "0.0.1", "org.etch.library-release", "0.1.0", {"items":"components","artifacts":"outputs"}, "root-renames"),
    ("library-bundle-0.9.0-to-1.0.0", "org.etch.library-bundle", "0.9.0", "org.etch.library-bundle", "1.0.0", {"kind":"library_kind","name":"library_name","items":"resources","asset_manifest":"assets","loss":"loss_report"}, "root-renames"),
    ("library-state-0.9.0-to-1.0.0", "org.etch.library-state", "0.9.0", "org.etch.library-state", "1.0.0", {"lineage_uuid":"lineage","state_serial":"serial","observed_hash":"source_observation_hash","items":"resources"}, "root-renames"),
    ("desired-state-0.9.0-to-1.0.0", "org.etch.altium.desired-state", "0.9.0", "org.etch.altium.desired-state", "1.0.0", {"kind":"document_kind"}, "desired-resource-keys"),
]

# Documents written before the etch rename (legacy_names, monorepo only): same lossless step, schema id kept as written.
from .legacy_overlay import load as _load_legacy

_LEGACY_DESIRED = getattr(_load_legacy(), "DESIRED_STATE_SCHEMA", None)
if _LEGACY_DESIRED:
    _CURRENT[_LEGACY_DESIRED] = "1.0.0"
    _REGISTRY.append(("legacy-desired-state-0.9.0-to-1.0.0", _LEGACY_DESIRED, "0.9.0", _LEGACY_DESIRED, "1.0.0", {"kind":"document_kind"}, "desired-resource-keys"))


def _step_node(step: tuple) -> dict[str, Any]:
    migration_id, source_schema, source_version, target_schema, target_version, renames, transform = step
    return {"id": migration_id, "source_schema": source_schema, "source_version": source_version,
            "target_schema": target_schema, "target_version": target_version,
            "transform": transform, "renames": dict(sorted(renames.items()))}


REGISTRY_FINGERPRINT = qualified_hash({"schema":"org.etch.schema-migration-registry","version":VERSION,
                                       "steps":sorted((_step_node(step) for step in _REGISTRY), key=lambda row: row["id"])})


def inspect(document: dict[str, Any]) -> dict[str, Any]:
    schema, version = _required(document, "schema"), _required(document, "version")
    current = _CURRENT.get(schema)
    if current is None: raise ValueError(f"UNSUPPORTED_SCHEMA: {schema}")
    if version != current:
        chain = _resolve(schema, version, current)
        raise ValueError("OUTDATED_SCHEMA_VERSION: " + ",".join(step[0] for step in chain))
    result={"schema":"org.etch.schema-load-result","version":VERSION,"status":"accepted","document_schema":schema,
            "document_version":version,"document_semantic_hash":qualified_hash(document),"registry_fingerprint":REGISTRY_FINGERPRINT,
            "implicit_migration_performed":False}
    result["content_hash"]=qualified_hash(result); return result


def preview(source: dict[str, Any], *, source_native_sha256: str | None = None, target_version: str | None = None) -> dict[str, Any]:
    source_schema, source_version = _required(source,"schema"), _required(source,"version")
    current=_CURRENT.get(source_schema)
    if current is None: raise ValueError(f"UNSUPPORTED_SCHEMA: {source_schema}")
    target=target_version or current
    if target != current: raise ValueError(f"UNSUPPORTED_TARGET_VERSION: {target}")
    chain=_resolve(source_schema,source_version,target); migrated=deepcopy(source);migrated.pop("content_hash",None)
    for step in chain:_apply(migrated,step,False)
    compatibility=_compatibility(source,migrated,chain)
    result={"schema":PLAN_SCHEMA,"version":VERSION,"status":"planned","dry_run":True,"source_schema":source_schema,
            "source_version":source_version,"target_schema":migrated["schema"],"target_version":migrated["version"],
            "source_semantic_hash":qualified_hash(source),"source_native_sha256":source_native_sha256,
            "migrated_semantic_hash":qualified_hash(migrated),"registry_fingerprint":REGISTRY_FINGERPRINT,
            "migration_ids":[step[0] for step in chain],"steps":[_step_node(step) for step in chain],
            "compatibility":compatibility,"migrated_document":migrated,"implicit_migration_performed":False}
    result["content_hash"]=qualified_hash(result);return result


def verify_compatibility(source: dict[str, Any], plan: dict[str, Any]) -> dict[str, Any]:
    if plan.get("schema")!=PLAN_SCHEMA or plan.get("version")!=VERSION or plan.get("registry_fingerprint")!=REGISTRY_FINGERPRINT or plan.get("content_hash")!=qualified_hash(plan):
        raise ValueError("MIGRATION_PLAN_STALE")
    expected=preview(source,source_native_sha256=plan.get("source_native_sha256"),target_version=plan["target_version"])
    if expected["content_hash"]!=plan["content_hash"]:raise ValueError("MIGRATION_PLAN_STALE")
    result={"schema":"org.etch.schema-migration-compatibility","version":VERSION,"status":"compatible","plan_hash":plan["content_hash"],
            "source_semantic_hash":plan["source_semantic_hash"],"migrated_semantic_hash":plan["migrated_semantic_hash"],
            "migration_ids":deepcopy(plan["migration_ids"]),"proof":deepcopy(plan["compatibility"]),"write_performed":False}
    result["content_hash"]=qualified_hash(result);return result


def _resolve(schema: str, version: str, target: str) -> list[tuple]:
    if schema not in _CURRENT:raise ValueError(f"UNSUPPORTED_SCHEMA: {schema}")
    result=[];current_schema,current_version=schema,version
    for _ in range(17):
        if current_version==target:return result
        matches=[step for step in _REGISTRY if step[1]==current_schema and step[2]==current_version]
        if len(matches)!=1:raise ValueError("NO_LOSSLESS_MIGRATION_PATH" if not matches else "AMBIGUOUS_MIGRATION_PATH")
        result.append(matches[0]);current_schema,current_version=matches[0][3],matches[0][4]
    raise ValueError("MIGRATION_REGISTRY_CYCLE")


def _apply(document: dict[str,Any],step:tuple,reverse:bool)->None:
    _,source_schema,source_version,target_schema,target_version,renames,transform=step
    mapping={value:key for key,value in renames.items()} if reverse else renames;_rename(document,mapping)
    if transform=="desired-resource-keys":
        resource_mapping={"address":"id","type":"kind","properties":"attributes"} if reverse else {"id":"address","kind":"type","attributes":"properties"}
        for item in document.get("resources",[]):_rename(item,resource_mapping)
    document["schema"]=source_schema if reverse else target_schema;document["version"]=source_version if reverse else target_version


def _rename(value:dict[str,Any],renames:dict[str,str])->None:
    for old,new in renames.items():
        if old not in value:continue
        if new in value:raise ValueError(f"AMBIGUOUS_LEGACY_FIELD: {old}/{new}")
        value[new]=value.pop(old)


def _compatibility(source:dict[str,Any],migrated:dict[str,Any],chain:list[tuple])->dict[str,Any]:
    reverse=deepcopy(migrated);reverse.pop("content_hash",None)
    for step in reversed(chain):_apply(reverse,step,True)
    original=deepcopy(source);original.pop("content_hash",None)
    before,after=qualified_hash(original),qualified_hash(reverse)
    if before!=after:raise ValueError("LOSSY_MIGRATION_REJECTED")
    return {"complete":True,"source_projection_hash":before,"reverse_projection_hash":after,"dropped_paths":[],
            "unknown_fields_preserved":True,"schema_version_hash_bound":True}


def _required(value:dict[str,Any],key:str)->str:
    result=value.get(key)
    if not isinstance(result,str) or not result:raise ValueError(f"INVALID_SCHEMA_DOCUMENT: {key}")
    return result

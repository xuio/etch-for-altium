from __future__ import annotations

import hashlib
import json
from pathlib import Path
import subprocess

import pytest

from etch_for_altium.design_merkle import qualified_hash
from etch_for_altium.schema_migrations import inspect, preview, verify_compatibility
from monorepo_files import require  # noqa: E402

ROOT=Path(__file__).parents[1]
FIXTURES=ROOT/"fixtures/schema-migrations-mt2"
CLI=ROOT/"native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
PAIRS=[("component","0.0.1","0.1.0"),("symbol","0.0.1","0.1.0"),("library-release","0.0.1","0.1.0"),
       ("library-bundle","0.9.0","1.0.0"),("library-state","0.9.0","1.0.0")]


def load(name:str,version:str)->dict:
    return json.loads(require(FIXTURES/f"{name}-{version}.json").read_text())


@pytest.mark.parametrize(("name","old","current"),PAIRS)
def test_every_historical_fixture_refuses_default_load_and_migrates_losslessly(name:str,old:str,current:str):
    source=load(name,old)
    with pytest.raises(ValueError,match="OUTDATED_SCHEMA_VERSION"):inspect(source)
    plan=preview(source,source_native_sha256="sha256:"+"a"*64)
    assert plan["source_version"]==old and plan["target_version"]==current
    assert plan["compatibility"]["complete"] is True and plan["compatibility"]["dropped_paths"]==[]
    assert plan["migrated_document"]==load(name,current)
    proof=verify_compatibility(source,plan)
    assert proof["status"]=="compatible" and proof["write_performed"] is False
    assert inspect(plan["migrated_document"])["status"]=="accepted"


def test_pre_rename_desired_state_fixtures_are_refused():
    # written under the pre-rename schema id, which no build reads since 1.8.1
    for version in ("0.9.0","1.0.0"):
        with pytest.raises(ValueError,match="UNSUPPORTED_SCHEMA"):inspect(load("desired-state",version))


def test_schema_version_is_part_of_artifact_identity():
    old=load("library-state","0.9.0");current=load("library-state","1.0.0")
    assert qualified_hash(old)!=qualified_hash(current)
    plan=preview(old)
    assert plan["source_semantic_hash"]==qualified_hash(old)
    assert plan["migrated_semantic_hash"]==qualified_hash(current)


def test_plan_tampering_and_unregistered_versions_fail_closed():
    source=load("symbol","0.0.1");plan=preview(source);plan["migrated_document"]["opaque"]["keep"]=99
    with pytest.raises(ValueError,match="MIGRATION_PLAN_STALE"):verify_compatibility(source,plan)
    unsupported=load("symbol","0.0.1");unsupported["version"]="0.0.0"
    with pytest.raises(ValueError,match="NO_LOSSLESS_MIGRATION_PATH"):preview(unsupported)


def test_dotnet_cli_matches_independent_python_and_rolls_back_existing_destination(tmp_path:Path):
    if not CLI.exists():pytest.skip("release ProviderDataCli is not built")
    source=require(FIXTURES/"library-state-0.9.0.json");plan_path=tmp_path/"plan.json";proof_path=tmp_path/"proof.json"
    destination=tmp_path/"destination.json";destination.write_text('{"prior":true}\n')
    prior=destination.read_bytes();prior_hash="sha256:"+hashlib.sha256(prior).hexdigest();receipt=tmp_path/"receipt.json";rollback=tmp_path/"rollback.json"
    subprocess.run(["dotnet",str(CLI),"schema-migration-preview","--input",str(source),"--output",str(plan_path)],check=True,capture_output=True,text=True)
    native=json.loads(plan_path.read_text());python=preview(json.loads(source.read_text()),source_native_sha256=native["source_native_sha256"])
    assert native==python
    subprocess.run(["dotnet",str(CLI),"schema-migration-compatibility","--source",str(source),"--plan",str(plan_path),"--output",str(proof_path)],check=True,capture_output=True,text=True)
    collision_destination=tmp_path/"collision.json";collision_destination.write_text('{"prior":"collision"}\n');collision_before=collision_destination.read_bytes()
    collision_destination_hash="sha256:"+hashlib.sha256(collision_before).hexdigest();collision_receipt=tmp_path/"occupied-receipt.json";collision_receipt.write_text('{"occupied":true}\n')
    collision_receipt_before=collision_receipt.read_bytes();collision_receipt_hash="sha256:"+hashlib.sha256(collision_receipt_before).hexdigest()
    collision_backup=Path(str(collision_destination)+".pre-migration-"+native["content_hash"].removeprefix("sha256:")[:16]+".bak");collision_backup.write_bytes(b"owned-by-operator")
    collision=subprocess.run(["dotnet",str(CLI),"schema-migration-apply","--source",str(source),"--plan",str(plan_path),"--compatibility",str(proof_path),"--output",str(collision_destination),"--receipt",str(collision_receipt),"--expected-output-sha256",collision_destination_hash,"--expected-receipt-sha256",collision_receipt_hash],capture_output=True,text=True)
    assert collision.returncode!=0 and collision_destination.read_bytes()==collision_before
    assert collision_receipt.read_bytes()==collision_receipt_before and collision_backup.read_bytes()==b"owned-by-operator"
    subprocess.run(["dotnet",str(CLI),"schema-migration-apply","--source",str(source),"--plan",str(plan_path),"--compatibility",str(proof_path),
                    "--output",str(destination),"--receipt",str(receipt),"--expected-output-sha256",prior_hash],check=True,capture_output=True,text=True)
    assert json.loads(destination.read_text())["version"]=="1.0.0"
    migrated=destination.read_bytes();rollback.write_text('{"occupied":true}\n');rollback_hash="sha256:"+hashlib.sha256(rollback.read_bytes()).hexdigest()
    blocked=subprocess.run(["dotnet",str(CLI),"schema-migration-rollback","--receipt",str(receipt),"--output",str(rollback)],capture_output=True,text=True)
    assert blocked.returncode!=0 and destination.read_bytes()==migrated
    subprocess.run(["dotnet",str(CLI),"schema-migration-rollback","--receipt",str(receipt),"--output",str(rollback),"--expected-output-sha256",rollback_hash],check=True,capture_output=True,text=True)
    assert destination.read_bytes()==prior
    assert json.loads(rollback.read_text())["status"]=="rolled-back"

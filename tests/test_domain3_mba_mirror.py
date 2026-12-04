import copy
import io
from contextlib import redirect_stdout
from unittest.mock import MagicMock, patch

from etch_for_altium.design_merkle import build_bundle, read_collections
from etch_for_altium.etch_cli import main
from etch_for_altium.mba_mirror import project


def fixture():
    snapshot={"schema":"org.etch.mba-native-snapshot","version":"2.0.0","document_id":"mbadoc:test","path":"C:\\test.MbaDoc","native_sha256":"sha256:"+"1"*64,"unit":"eMetric","part_count":2,"mate_count":1,"reviewed_observe_only":[],"parts":[],"mates":[]}
    bindings={"schema":"org.etch.mba-child-bindings","version":"2.0.0","bindings":[]}
    for index,name in enumerate(("A","B")):
        snapshot["parts"].append({"part_id":index,"name":name,"design_file":f"Board-{name}.PcbDoc","matrix_nm_udeg":[1_000_000_000,0,0,0,0,1_000_000_000,0,0,0,0,1_000_000_000,0,index*1_000_000,0,0,1_000_000_000],"components":[{"component_id":10,"name":"J1"}]})
        bindings["bindings"].append({"design_file":f"Board-{name}.PcbDoc","board_manifest_hash":"sha256:"+str(index+2)*64,"project_contract_hash":"sha256:"+str(index+4)*64,"component_address":"unused","connectors":[{"component_name":"J1","component_address":"pcb/component/j1","connector_contract_address":"connector/j1"}]})
    snapshot["mates"]=[{"mate_id":7,"mate_type":"Coincident","orientation":"Aligned","settings":{"offset_nm":[0,0,0],"rotation_udeg":0},"item_a":{"part_id":0,"component_id":10,"face_id":1,"face_glyph_index":0},"item_b":{"part_id":1,"component_id":10,"face_id":2,"face_glyph_index":0}}]
    return snapshot,bindings


def test_mba_projection_retains_child_hashes_and_mate_topology(tmp_path):
    snapshot,bindings=fixture(); projected=project(snapshot,bindings); bundle=projected["bundle_input"]
    assert bundle["loss_report"]["complete"]
    assert len(bundle["collections"]["board-instances"])==2
    assert len(bundle["collections"]["connector-instances"])==2
    assert len(bundle["collections"]["mated-pairs"])==1
    output=tmp_path/"base"; build_bundle(bundle,output); prior=read_collections(output/"manifest.json",output)
    assert project(copy.deepcopy(snapshot),bindings,prior)["dirty_addresses"]==[]
    changed=copy.deepcopy(snapshot); changed["parts"][1]["matrix_nm_udeg"][12]+=1
    assert project(changed,bindings,prior)["dirty_addresses"]==[next(r["address"] for r in prior["transforms"] if r["spec"]["board_instance_address"].endswith(project(snapshot,bindings)["bundle_input"]["collections"]["board-instances"][1]["address"].split("/")[-1]))]


def test_mba_dangling_and_ambiguous_mates_fail_closed():
    snapshot,bindings=fixture(); bindings["bindings"][1]["connectors"]=[]
    loss=project(snapshot,bindings)["bundle_input"]["loss_report"]
    assert "MATE_ITEM_UNRESOLVED" in {row["code"] for row in loss["blockers"]}
    snapshot,bindings=fixture(); snapshot["mates"].append(copy.deepcopy(snapshot["mates"][0])); snapshot["mates"][1]["mate_id"]=8
    loss=project(snapshot,bindings)["bundle_input"]["loss_report"]
    assert "MATE_IDENTITY_AMBIGUOUS" in {row["code"] for row in loss["blockers"]}


def test_missing_or_duplicate_child_binding_fails_closed():
    snapshot,bindings=fixture(); bindings["bindings"].pop()
    assert "CHILD_BINDING_MISSING" in {row["code"] for row in project(snapshot,bindings)["bundle_input"]["loss_report"]["blockers"]}
    snapshot,bindings=fixture(); bindings["bindings"].append(copy.deepcopy(bindings["bindings"][0]))
    assert "CHILD_BINDING_AMBIGUOUS" in {row["code"] for row in project(snapshot,bindings)["bundle_input"]["loss_report"]["blockers"]}


def test_etch_pull_dispatches_mbadoc_with_bindings():
    bridge=MagicMock();bridge.call.return_value={"status":"pulled"}
    with patch("etch_for_altium.etch_cli._bridge",return_value=bridge),redirect_stdout(io.StringIO()):
        assert main(["pull",r"C:\work\Assembly.MbaDoc","--bundle",r"C:\work\assembly.bundle","--options",'{"bindings_path":"C:\\\\work\\\\bindings.json"}'])==0
    assert bridge.call.call_args.args[0]=="design.mba.pull"
    assert bridge.call.call_args.args[1]["output_directory"]==r"C:\work\assembly.bundle"
    assert bridge.call.call_args.args[1]["bindings_path"]==r"C:\work\bindings.json"

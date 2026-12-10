"""project.options.plan hashes each changed family (before_hash / after_hash). Families are objects or arrays; the
hash envelope must not use a key the canonical writer interprets ("value" is parameter text, string or null only),
else every plan with a changed family failed with "The node must be of type 'JsonValue'"."""
import re
from pathlib import Path

from etch_for_altium import design_merkle
from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
ERC = [{"kind": "eDuplicatePinsInComponent", "kind_value": 0, "level": "eErrorLevel_Error", "level_value": 2},
       {"kind": "eFloatingNetLabel", "kind_value": 1, "level": "eErrorLevel_Warning", "level_value": 1}]
ERC_CHANGED = [dict(ERC[0], level="eErrorLevel_Fatal", level_value=3), ERC[1]]
OPTIONS = {"class_generation": {"generate_component_classes": False, "generate_net_classes": True}, "name": "x"}
OPTIONS_CHANGED = {"class_generation": {"generate_component_classes": True, "generate_net_classes": True}, "name": "x"}


def test_changed_families_hash_in_the_provider_and_match_the_client_port():
    nodes = [ERC, ERC_CHANGED, OPTIONS, OPTIONS_CHANGED]
    hashes = run_json("node-hash", nodes)
    assert all(re.fullmatch(r"sha256:[0-9a-f]{64}", value) for value in hashes)
    assert len(set(hashes)) == len(nodes)            # one changed field -> a different before/after hash
    assert hashes == [design_merkle.qualified_hash({"node": node}) for node in nodes]
    reordered = {"name": "x", "class_generation": {"generate_net_classes": True, "generate_component_classes": False}}
    assert run_json("node-hash", [reordered]) == hashes[2:3]     # key order is not identity


def test_project_options_family_hash_uses_the_neutral_envelope():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/ProjectOptionsActions.cs").read_text()
    assert "HashNode(JsonNode value) => ProviderDocuments.QualifiedNodeHash(value)" in source
    assert '{ "value", value.DeepClone() }' not in source

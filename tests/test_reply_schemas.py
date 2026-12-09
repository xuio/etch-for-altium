"""Reply schemas (code-mode "Returns:") are generated from recorded replies, never hand-written (CM2, H131)."""
import hashlib
import importlib.util
import json
import re
import shutil
from pathlib import Path

from etch_for_altium import etch_code, etch_schemas

ROOT = Path(__file__).resolve().parents[1]
RETURNS = ROOT / "fixtures" / "action-schemas" / "returns"
REPLIES = ROOT / "fixtures" / "action-schemas" / "replies"
BUNDLE = ROOT / "generated" / "reply-schemas.json"
_SPEC = importlib.util.spec_from_file_location("generate_reply_schemas", ROOT / "scripts" / "generate_reply_schemas.py")
gen = importlib.util.module_from_spec(_SPEC)
_SPEC.loader.exec_module(gen)
HEX64 = re.compile(r"^[0-9a-f]{64}$")


def _docs():
    return {p.stem: json.loads(p.read_text(encoding="utf-8")) for p in sorted(RETURNS.glob("*.json"))}


def test_results_are_exactly_the_generated_bundle():
    bundle = json.loads(BUNDLE.read_text(encoding="utf-8"))
    assert bundle["generator"] == gen.GENERATOR
    assert etch_schemas.RESULTS == {name: entry["result"] for name, entry in bundle["results"].items()}
    assert set(etch_schemas.RESULTS) == set(_docs())


def test_every_schema_names_its_sources_and_hashes():
    for name, doc in _docs().items():
        source = doc["source"]
        assert doc["action"] == name and doc["generator"] == gen.GENERATOR
        assert source["files"] >= 1 and source["replies"] >= 1 and HEX64.match(source["sha256"])
        assert source["listed"] and len(source["listed"]) == min(source["files"], gen.LISTED_SOURCES)
        for item in source["listed"]:
            label, _, rel = item["path"].partition(":")
            assert label and rel and HEX64.match(item["sha256"])
            if label == "repo":                     # repo recordings: the named file has the named hash
                assert hashlib.sha256((REPLIES / rel).read_bytes()).hexdigest() == item["sha256"]


def test_committed_files_are_canonical_and_bundle_is_in_sync():
    assert gen.main(["--check"]) == 0


def test_every_repo_recording_feeds_its_schema():
    for path in REPLIES.glob("*.json"):
        if path.stem in etch_schemas.RESULTS or path.stem in _docs():
            listed = {i["path"] for i in _docs()[path.stem]["source"]["listed"]}
            assert f"repo:{path.name}" in listed or _docs()[path.stem]["source"]["files"] > gen.LISTED_SOURCES


def test_returns_block_lists_the_recorded_fields():
    ref = etch_code.reference()
    for name in ("pcb.query", "sch.query", "outjob.inspect"):
        returns = ref[name]["returns"]
        props = etch_schemas.RESULTS[name]["properties"]
        assert returns.startswith("{")
        for key in sorted(etch_schemas.RESULTS[name]["required"]):
            if returns.endswith("...") and key not in returns:
                continue                            # cut at RETURNS_CHARS
            assert f"{key}: " in returns, key
        assert any(f"{key}?: " in returns for key in props if key not in etch_schemas.RESULTS[name]["required"]) \
            or set(props) == set(etch_schemas.RESULTS[name]["required"])
    assert all(e["returns"] == etch_code.NO_RESULT_SCHEMA for a, e in ref.items() if a not in etch_schemas.RESULTS)
    assert etch_code.NO_RESULT_SCHEMA.startswith("dict (no recorded reply yet")


def _receipt(action, result):
    return {"action": action, "status": "succeeded", "id": "x", "result": result}


def _roots(tmp_path):
    a = tmp_path / "a"
    (a / "deep").mkdir(parents=True)
    (a / "r1.json").write_text(json.dumps(_receipt("pcb.query", {
        "kind": "pad", "n": 1, "nets": {"GND": 3, "VCC": 1}, "rows": [{"x": 1.5}], "deep": {"a": {"b": 1}}})))
    (a / "deep" / "r2.json").write_text(json.dumps([_receipt("pcb.query", {
        "kind": "pad", "n": 2, "extra": None, "nets": {}, "rows": [{"x": 2}]}), _receipt("not.an.action", {"z": 1})]))
    (a / "failed.json").write_text(json.dumps({**_receipt("sch.query", {"q": 1}), "status": "failed"}))
    (a / "dup.json").write_text((a / "r1.json").read_text())          # same content: counted once
    return [("s8", a)]


def test_inference_types_optional_enums_maps_and_provenance(tmp_path):
    docs = gen.render(gen.collect(_roots(tmp_path), {"pcb.query", "sch.query"}))
    assert set(docs) == {"pcb.query"}
    doc = docs["pcb.query"]
    result = doc["result"]
    assert result["required"] == ["kind", "n", "nets", "rows"]   # deep/extra seen in one of two: optional
    assert result["properties"]["kind"] == {"type": "string", "enum": ["pad"]}
    assert result["properties"]["n"] == {"type": "integer"}
    assert result["properties"]["rows"]["items"]["properties"]["x"] == {"type": "number"}
    assert result["properties"]["nets"]["additionalProperties"] == {"type": "integer"}   # data keys: a map
    assert result["properties"]["extra"] == {"type": "null"}
    assert doc["source"]["files"] == 2 and doc["source"]["replies"] == 2
    assert [i["path"] for i in doc["source"]["listed"]] == ["s8:deep/r2.json", "s8:dup.json"]  # same bytes: first by walk order
    assert "GND" not in json.dumps(doc)                                  # values are not copied out


def test_rerun_is_byte_identical(tmp_path):
    roots = _roots(tmp_path)
    shutil.copytree(REPLIES, tmp_path / "replies")
    outs = []
    for run in ("one", "two"):
        out, bundle = tmp_path / run, tmp_path / f"{run}.json"
        docs = gen.render(gen.collect([("repo", tmp_path / "replies"), *roots], {"pcb.query", "sch.query"}))
        gen.write(docs, out, bundle)
        outs.append({p.name: p.read_bytes() for p in sorted(out.glob("*.json"))} | {"bundle": bundle.read_bytes()})
    assert outs[0] == outs[1] and len(outs[0]) > 3


def test_no_hand_written_result_schema_in_source():
    source = (ROOT / "src" / "etch_for_altium" / "etch_schemas.py").read_text(encoding="utf-8")
    assert "RESULTS: dict[str, dict[str, Any]] = _generated_results()" in source
    assert '"properties"' not in source.split("def _generated_results", 1)[1].split("def verb_schema", 1)[0]


def test_docs_carry_a_returns_block():
    prelude = (ROOT / "src" / "etch_for_altium" / "code_sandbox" / "prelude.py").read_text(encoding="utf-8")
    assert prelude.count("Returns: ") == 1 and "def _doc_of" in prelude   # __doc__ and help() share _doc_of

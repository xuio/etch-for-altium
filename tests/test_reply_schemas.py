"""Reply schemas (code-mode "Returns:") are generated from recorded replies, never hand-written (CM2, H131)."""
import hashlib
import importlib.util
import json
import re
import shutil
import sys
from pathlib import Path

import pytest

from etch_for_altium import etch_code, etch_schemas

ROOT = Path(__file__).resolve().parents[1]
RETURNS = ROOT / "fixtures" / "action-schemas" / "returns"
REPLIES = ROOT / "fixtures" / "action-schemas" / "replies"
BUNDLE = ROOT / "generated" / "reply-schemas.json"
ACTION_REPLIES = ROOT / "fixtures" / "action-replies"
USERS = "/" + "Us" + "ers/"  # built, so the literal is in no public file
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


def test_inference_types_optional_enums_maps_and_provenance(tmp_path, monkeypatch):
    monkeypatch.setattr(gen, "ROOT", tmp_path)          # tmp_path stands in for a checkout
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


def test_rerun_is_byte_identical(tmp_path, monkeypatch):
    monkeypatch.setattr(gen, "ROOT", tmp_path)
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


def test_generator_refuses_a_source_outside_the_repo(tmp_path):
    outside = tmp_path / "logs"
    outside.mkdir()
    (outside / "job.json").write_text(json.dumps(_receipt("pcb.query", {"matches": []})), encoding="utf-8")
    with pytest.raises(ValueError, match="outside the repo"):
        gen.collect([("logs", outside)], {"pcb.query"})
    with pytest.raises(SystemExit):
        gen.main(["--root", f"logs={outside}"])


def test_every_reply_fixture_is_well_formed_and_feeds_its_schema():
    files = sorted(ACTION_REPLIES.glob("*/*.json"))
    assert files
    for path in files:
        doc = json.loads(path.read_text(encoding="utf-8"))
        if "_recording" in doc:   # a live recording on a fixture project (RECORD lanes; checked by test_action_replies)
            action = doc["_recording"]["action"]
            listed = {row["path"] for row in json.loads((RETURNS / f"{action}.json").read_text())["source"]["listed"]}
            assert action == path.parent.name
            assert len(listed) == 20 or f"fixtures:{action}/{path.name}" in listed
            continue
        header = doc["header"]
        assert header["action"] == path.parent.name and path.stem.startswith(header["source_kind"] + "-")
        assert path.stem.endswith(header["original_sha256"][:16]) and header["replies"] == len(doc["replies"])
        assert {"etch_version", "date", "trimmed"} <= set(header)
        listed = {row["path"] for row in json.loads((RETURNS / f"{header['action']}.json").read_text())["source"]["listed"]}
        assert len(listed) == 20 or f"fixtures:{header['action']}/{path.name}" in listed


def test_no_fixture_contains_a_user_path_host_or_owner_name():
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    terms = [re.escape(t) for t in imp.local_terms()] + [re.escape(USERS), r"/home/", r"[A-Za-z]:\\\\" + "Us" + "ers"]
    private = re.compile("|".join(terms), re.IGNORECASE)
    folders = [ACTION_REPLIES, REPLIES, RETURNS]
    hits = [p.name for f in folders for p in sorted(f.rglob("*.json")) if private.search(p.read_text(encoding="utf-8"))]
    assert not hits
    assert private.search(json.dumps({"p": "C:\\" + "Us" + "ers\\x\\a.PcbDoc"}))      # the check sees an escaped drive path


def test_import_sanitizes_paths_hosts_and_e_mail():
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    clean, _ = imp.Sanitizer(["examplehost"]).value(
        {"path": USERS + "someone/a.PcbDoc", "win": "C:\\" + "Us" + "ers\\x", "host": "box1", "note": "examplehost.local",
         "mail": "a.b@example.com", USERS + "x/key": 1, "kind": "track"})
    assert clean["path"] == clean["win"] == clean["host"] == clean["note"] == clean["mail"] == imp.REDACTED
    assert clean["kind"] == "track" and not any(USERS in key for key in clean)


def _logged_receipt(document: str) -> dict:
    return {"action": "pcb.copper.inspect", "status": "succeeded", "completedUtc": "2026-12-09T10:00:00Z",
            "result": {"document": "C:\\work\\" + document, "tracks": [{"layer": "Top", "width": 0.2}]}}


def test_import_keeps_fixture_projects_only_and_applies_the_leak_guard(tmp_path):
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    allow = imp.fixture_documents()
    assert "nodemcu_esp12" in allow
    logs = tmp_path / "logs"
    logs.mkdir()
    (logs / "fixture.json").write_text(json.dumps({"jobs": [_logged_receipt("NODEMCU_ESP12.PcbDoc")]}))
    (logs / "other.json").write_text(json.dumps({"jobs": [_logged_receipt("Private Board.PcbDoc")]}))
    (logs / "mixed.json").write_text(json.dumps({"jobs": [
        dict(_logged_receipt("NODEMCU_ESP12.PcbDoc"), result={"a": "NODEMCU_ESP12.PcbDoc", "b": "Private Board.SchDoc"})]}))
    nodoc = _logged_receipt("x")
    nodoc["result"] = {"tracks": []}
    (logs / "nodoc.json").write_text(json.dumps({"jobs": [nodoc]}))
    (logs / "guarded.json").write_text(json.dumps({"jobs": [
        dict(_logged_receipt("NODEMCU_ESP12.PcbDoc"), result={"document": "NODEMCU_ESP12.PcbDoc", "note": "zq-secret-zq"})]}))
    docs = imp.build([("logs", logs)], {"pcb.copper.inspect"}, imp.Sanitizer([]), set(), allow,
                     [re.compile("zq-secret-zq"), re.compile("(?!)")])
    sources = {doc["header"]["original_sha256"] for doc in docs.values()}
    expected = hashlib.sha256((logs / "fixture.json").read_bytes()).hexdigest()
    assert sources == {expected}, "only the recording of a repo fixture project survives"


def test_import_keeps_repo_demo_boards_and_drops_other_projects(tmp_path):
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    allow = imp.allowlist()
    assert {"etchdemousbldo", "mixsig4l"} <= allow.anchors and "power" in allow.sheets
    assert "etchaudio4" in allow.stems and set(imp.TEST_BOARDS) == {"etchaudio4"}, "test boards are named one by one"
    logs = tmp_path / "logs"
    logs.mkdir()
    (logs / "demo.json").write_text(json.dumps({"jobs": [
        dict(_logged_receipt("MixSig4L.PcbDoc"), result={"a": "MixSig4L.PcbDoc", "b": "Power.SchDoc"})]}))
    (logs / "other.json").write_text(json.dumps({"jobs": [_logged_receipt("Private Board.PcbDoc")]}))
    (logs / "sheet.json").write_text(json.dumps({"jobs": [_logged_receipt("Power.SchDoc")]}))
    docs = imp.build([("logs", logs)], {"pcb.copper.inspect"}, imp.Sanitizer([]), set(), allow,
                     [re.compile("(?!)"), re.compile("(?!)")])
    sources = {doc["header"]["original_sha256"] for doc in docs.values()}
    expected = hashlib.sha256((logs / "demo.json").read_bytes()).hexdigest()
    assert sources == {expected}, "a demo-board recording is kept; another project or a bare generic sheet is not"


def test_import_refuses_the_cache_and_patterns_inside_the_repo(tmp_path):
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    cache = tmp_path / ".cache" / "etch" / "instances"
    cache.mkdir(parents=True)
    patterns = tmp_path / "p.py"
    patterns.write_text("import re\nLEAK = re.compile('a')\nNEVER = re.compile('b')\n")
    with pytest.raises(SystemExit):
        imp.main(["--logs", str(cache), "--leak-patterns", str(patterns), "--out", str(tmp_path / "out")])
    with pytest.raises(SystemExit):
        imp.load_guard(ROOT / "scripts" / "generate_reply_schemas.py")
    assert len(imp.load_guard(patterns)) == 2


def test_import_never_prunes_committed_fixtures_on_an_empty_log_dir(tmp_path, capsys):
    """IMPORT-PRUNE-EMPTY: an empty --logs directory once deleted every committed logs-*.json fixture."""
    sys.path.insert(0, str(ROOT / "scripts"))
    import import_action_replies as imp
    empty = tmp_path / "nologs"
    empty.mkdir()
    out = tmp_path / "out"
    kept = out / "pcb.copper.inspect" / "logs-0123456789abcdef.json"
    kept.parent.mkdir(parents=True)
    kept.write_text("{}\n")
    patterns = tmp_path / "p.py"
    patterns.write_text("import re\nLEAK = re.compile('(?!)')\nNEVER = re.compile('(?!)')\n")
    base = ["--logs", str(empty), "--leak-patterns", str(patterns), "--out", str(out)]
    assert imp.main(base) == 0
    assert kept.exists(), "without --prune the import only adds/updates fixtures"
    assert imp.main(base + ["--prune"]) != 0
    assert kept.exists(), "--prune with no recordings found refuses instead of deleting every fixture"
    assert "refus" in capsys.readouterr().err.lower()

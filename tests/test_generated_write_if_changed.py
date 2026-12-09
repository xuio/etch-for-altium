"""Generators write a tracked file only when its content changes: a second run leaves mtimes unchanged, so the
mtime-based ProviderDataCli staleness check never rebuilds the dll after an identical regeneration."""
import importlib.util
import os
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SCRIPTS = ROOT / "scripts"
GENERATORS = ("generate_api_surface", "generate_action_schemas", "generate_capability_docs",
              "generate_reply_schemas", "import_action_replies")
OLD = 1_000_000_000  # 2001-09-09: any rewrite moves the mtime past this


def _load(name: str):
    spec = importlib.util.spec_from_file_location(f"_wic_{name}", SCRIPTS / f"{name}.py")
    module = importlib.util.module_from_spec(spec)
    sys.path.insert(0, str(SCRIPTS))
    try:
        spec.loader.exec_module(module)
    finally:
        sys.path.remove(str(SCRIPTS))
    return module


def test_reply_schema_rerun_leaves_mtimes_unchanged(tmp_path):
    gen = _load("generate_reply_schemas")
    docs = {"demo.inspect": {"action": "demo.inspect", "source": {"sha256": "0" * 64}, "result": {"type": "object"}}}
    out, bundle = tmp_path / "returns", tmp_path / "generated" / "reply-schemas.json"
    gen.write(docs, out, bundle)
    files = sorted(out.glob("*.json")) + [bundle]
    for path in files:
        os.utime(path, (OLD, OLD))
    gen.write(docs, out, bundle)
    assert [path.stat().st_mtime for path in files] == [OLD] * len(files)
    docs["demo.inspect"]["result"]["type"] = "array"
    gen.write(docs, out, bundle)
    assert (out / "demo.inspect.json").stat().st_mtime > OLD


def test_write_if_changed_helper(tmp_path):
    io = _load("generated_io")
    path = tmp_path / "a" / "x.txt"
    assert io.write_if_changed(path, "one\n") is True
    os.utime(path, (OLD, OLD))
    assert io.write_if_changed(path, "one\n") is False
    assert path.stat().st_mtime == OLD
    assert io.write_if_changed(path, "two\n") is True
    assert path.read_bytes() == b"two\n"


def test_generators_have_no_unconditional_writes():
    for name in GENERATORS:
        text = (SCRIPTS / f"{name}.py").read_text(encoding="utf-8")
        assert ".write_text(" not in text and ".write_bytes(" not in text, f"{name} writes unconditionally"
        assert "write_if_changed" in text, name

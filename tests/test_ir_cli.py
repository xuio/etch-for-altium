"""`python -m etch_for_altium.ir_cli`: the release commands go through the one Python client (ManagedBridge)."""
import json

from etch_for_altium import ir_cli, managed_bridge
from etch_for_altium.library_state import dump

from test_library_release import bundle, draft


def test_release_compile_and_apply_use_managed_bridge(tmp_path, monkeypatch, capsys):
    rows = draft()
    for row in rows["libraries"]:
        path = tmp_path / f"{row['id']}.json"
        dump(path, bundle("PcbLib" if row["id"] == "pcb" else "SchLib"))
        row["desired_bundle_host_path"] = str(path)
    (tmp_path / "draft.json").write_text(json.dumps(rows), encoding="utf-8")
    manifest = tmp_path / "manifest.json"
    assert ir_cli.main(["compile-library-release", str(tmp_path / "draft.json"), "--output", str(manifest)]) in (None, 0)
    seen = []

    class Bridge:
        def __init__(self, url, token):
            seen.append(("init", url, token))

        def call_job(self, action, params):
            seen.append((action, params))
            return {"status": "prepared", "entries": []} if action == "library.release.prepare" else \
                {"status": "planned", "blocker_count": 0}

    monkeypatch.setattr(managed_bridge, "ManagedBridge", Bridge)
    monkeypatch.setenv("ETCH_TOKEN", "t" * 32)
    capsys.readouterr()
    ir_cli.main(["apply-library-release", str(manifest), "--journal", str(tmp_path / "journal.json")])
    result = json.loads(capsys.readouterr().out)
    assert result["phase"] == "awaiting_approval"
    assert seen[0] == ("init", "http://127.0.0.1:8766", "t" * 32)
    assert [entry[0] for entry in seen[1:]] == ["library.release.prepare", "library.state.plan", "library.state.plan"]

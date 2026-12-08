"""vcs.push to a local bare repository works on Altium 26.12; the catalogue and docs must not say it is rejected."""
from __future__ import annotations

import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_push_description_allows_a_local_bare_upstream():
    actions = json.loads((ROOT / "generated/actions.json").read_text(encoding="utf-8"))
    items = actions["actions"] if isinstance(actions, dict) and "actions" in actions else actions
    push = next(item for item in (items.values() if isinstance(items, dict) else items)
                if (item.get("name") or item.get("action")) == "vcs.push")
    assert "local bare repository" in push["description"]
    for doc in ("docs/CLI-REFERENCE.md", "docs/MANAGED-API.md", "docs/CAPABILITY-MATRIX.md", "generated/actions.json"):
        text = " ".join((ROOT / doc).read_text(encoding="utf-8").split())
        assert "rejects local push targets" not in text and "rejects local bare" not in text, doc
        assert "rejects both bare and non-bare" not in text, doc

"""Recorded live replies (fixtures/action-replies/<action>/<fixture>.json) feed the code-mode return formats.

Every recording parses, carries its header, names a catalogue action that is read-only, and holds no absolute path,
host name or user name."""
from __future__ import annotations

import json
import re
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
REPLIES = ROOT / "fixtures" / "action-replies"
CATALOGUE = {a["action"]: a for a in json.loads((ROOT / "generated" / "actions.json").read_text("utf-8"))["actions"]}
RECORDINGS = sorted(REPLIES.glob("*/*.json"))
HEADER_KEYS = {"action", "args", "fixture", "etch_version", "date"}
# A Windows drive path, a macOS/Linux home or a UNC share; host and user names of the lab.
ABSOLUTE = re.compile(r"(?<![A-Za-z0-9])[A-Za-z]:(\\\\|\\|/)[^\s\"]|/Users/|/home/|\\\\\\\\[A-Za-z0-9]")
NAMES = re.compile(r"cadadmin|moritz|192\.168\.|\bWIN-[A-Z0-9]+", re.IGNORECASE)


def test_recordings_exist() -> None:
    assert len(RECORDINGS) >= 20, f"expected >= 20 recordings under {REPLIES}, found {len(RECORDINGS)}"


@pytest.mark.parametrize("path", RECORDINGS, ids=lambda p: f"{p.parent.name}/{p.name}")
def test_recording(path: Path) -> None:
    text = path.read_text("utf-8")
    assert len(text.encode("utf-8")) <= 160_000, "recording over 160 kB: cap arrays (_recording.truncated)"
    doc = json.loads(text)
    header = doc["_recording"]
    assert HEADER_KEYS <= set(header), sorted(HEADER_KEYS - set(header))
    action = header["action"]
    assert action == path.parent.name
    assert action in CATALOGUE, f"{action} is not in generated/actions.json"
    entry = CATALOGUE[action]
    assert entry.get("effect") == "read" and entry.get("mutating") is False, f"{action} is not read-only"
    reply = doc["reply"]
    assert reply.get("action") == action and reply.get("status") == "succeeded"
    assert isinstance(reply.get("result"), dict)
    assert not ABSOLUTE.search(text), f"absolute path: {ABSOLUTE.search(text).group(0)!r}"
    assert not NAMES.search(text), f"host/user name: {NAMES.search(text).group(0)!r}"

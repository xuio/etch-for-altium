"""DET-BUILD6: global.json pins the .NET SDK both build hosts use, so a recorded dll hash names one build."""
from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PINNED_SDK = "8.0.424"


def test_global_json_pins_the_sdk_both_hosts_build_with() -> None:
    data = json.loads((ROOT / "global.json").read_text("utf-8"))
    assert data == {"sdk": {"version": PINNED_SDK, "rollForward": "latestFeature"}}


def test_pinned_sdk_matches_the_net8_target() -> None:
    props = (ROOT / "native" / "managed-plugin" / "src" / "Directory.Build.props").read_text("utf-8")
    frameworks = set(re.findall(r"net(\d+)\.0", props + "".join(
        p.read_text("utf-8") for p in (ROOT / "native" / "managed-plugin" / "src").glob("*/*.csproj"))))
    assert frameworks == {PINNED_SDK.split(".")[0]}

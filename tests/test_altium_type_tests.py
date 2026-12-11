"""Type tests on Altium objects need a kind check first.

Altium's COM objects answer every .NET type test (``is``, ``as``, type patterns) with "yes"; only a later member
call on the wrong kind fails with "Interface not supported". A type test therefore cannot tell a pad from a track,
so code that must discriminate between kinds reads Altium's object id through ``AltiumCast`` (AltiumCast.cs) first.

The source test lists every remaining type test against an Altium interface per (file, operator, interface).
Each one is allowed in native/managed-plugin/altium-type-tests.json with the reason its kind is already fixed.
A new type test fails until it either goes through ``AltiumCast`` or is allowed with a reason; a removed one
fails until the allow-list count is lowered, so the list stays exact.
"""

from __future__ import annotations

import collections
import json
import os
import re
import shutil
import subprocess
from pathlib import Path

import pytest
from dotnet_build_lock import tool_lock


ROOT = Path(__file__).parents[1]
PLUGIN = ROOT / "native/managed-plugin"
ALLOW_PATH = PLUGIN / "altium-type-tests.json"
CATEGORIES = {"id-checked", "single-kind-source", "known-unguarded"}
TYPE_TEST = re.compile(
    r"\b(is|as)\s+(not\s+)?((?:SCH|PCB|EDP|DXP|RT_\w+)\.I\w+|I(?:Sch|SCH|PCB|Server|Client|Document|Project|Workspace)\w*)\b"
)


def _code(text: str) -> str:
    text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
    text = re.sub(r'"(?:\\.|[^"\\])*"', '""', text)
    return re.sub(r"//[^\n]*", "", text)


def census(text_by_file: dict[str, str]) -> collections.Counter:
    found: collections.Counter = collections.Counter()
    for name, text in text_by_file.items():
        for match in TYPE_TEST.finditer(_code(text)):
            operator = match.group(1) + (" not" if match.group(2) else "")
            found[f"{name}|{operator}|{match.group(3)}"] += 1
    return found


def _sources() -> dict[str, str]:
    files = {}
    for path in sorted((PLUGIN / "src").rglob("*.cs")):
        if {"bin", "obj"} & set(path.parts):
            continue
        files[path.relative_to(PLUGIN / "src").as_posix()] = path.read_text(encoding="utf-8")
    return files


def _allowed() -> dict[str, dict]:
    data = json.loads(ALLOW_PATH.read_text(encoding="utf-8"))
    assert data["schema"] == "org.etch.altium-type-tests" and data["version"] == 1
    return data["allowed"]


def test_allow_list_entries_are_well_formed():
    for key, entry in _allowed().items():
        assert key.count("|") == 2, key
        assert set(entry) == {"count", "category"}, key
        assert entry["category"] in CATEGORIES, key
        assert isinstance(entry["count"], int) and entry["count"] > 0, key


def test_every_type_test_on_an_altium_interface_is_allowed_exactly():
    found = census(_sources())
    allowed = _allowed()
    new = {key: count for key, count in found.items() if count > allowed.get(key, {}).get("count", 0)}
    stale = {key: entry["count"] for key, entry in allowed.items() if found.get(key, 0) < entry["count"]}
    assert not new, (
        "type tests on Altium objects always succeed; check the kind with AltiumCast (object id) first, "
        f"or allow the site with its reason in {ALLOW_PATH.name}: {new}"
    )
    assert not stale, f"lower these counts in {ALLOW_PATH.name}: {stale}"


def test_the_census_sees_type_tests_and_ignores_comments_and_strings():
    sample = {
        "A.cs": 'if (value is PCB.IPCB_Pad pad) {}\nvar lib = doc as SCH.ISch_Lib;\nif (x is not PCB.IPCB_Via) {}\n'
                '// value is PCB.IPCB_Track\nvar text = "is SCH.ISch_Pin";\nvar c = client as IClient;\n'
                'if (AltiumCast.Pcb<PCB.IPCB_Pad>(value, "ePadObject") is { } p) {}\n',
    }
    assert census(sample) == collections.Counter({
        "A.cs|is|PCB.IPCB_Pad": 1, "A.cs|as|SCH.ISch_Lib": 1, "A.cs|is not|PCB.IPCB_Via": 1, "A.cs|as|IClient": 1,
    })


@pytest.fixture(scope="module")
def kind_match_results():
    if not shutil.which("dotnet"):
        pytest.skip("the AltiumKindMatch cases require dotnet")
    project = PLUGIN / "tools/AltiumCastTests/AltiumCastTests.csproj"
    with tool_lock(project):
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--configuration", "Release", "--verbosity", "quiet",
             "-p:RestoreSources=" + str(ROOT / "vendor/nuget")],
            capture_output=True, text=True, timeout=300, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"},
        )
    assert result.returncode == 0, result.stdout + result.stderr
    return json.loads(result.stdout.strip().splitlines()[-1])


@pytest.mark.parametrize("case, expected", [
    ("match_first", True), ("match_second", True), ("other_kind", False), ("null_kind", False),
    ("empty_kind", False), ("no_kinds", False), ("case_sensitive", False), ("prefix_only", False),
    ("com_interface_not_supported", True), ("com_other_message", False), ("invalid_cast", False),
    ("plain_exception", False), ("other_kind_com", True), ("other_kind_cast", True), ("other_kind_com_other", False),
    ("other_kind_plain", False),
    ("union_com_engine_only_unresolved", True), ("union_com_resolves_com_route", True),
    ("union_com_setter_writes", True), ("union_engine_resolves_engine_route", True),
    ("union_plain_object_unresolved", True), ("union_qi_refusal_falls_through", True),
    ("union_other_error_propagates", True),
])
def test_altium_kind_match(kind_match_results, case, expected):
    assert kind_match_results[case] is expected

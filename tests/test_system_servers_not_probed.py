"""system.servers: a requested name with no known module file is reported as not probed, not as unavailable (SI-SIM).
"unavailable" stays for a known module whose file is missing."""

from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
WORKSPACE = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkspaceActions.cs"


def _servers_source() -> str:
    source = WORKSPACE.read_text()
    start = source.index("internal static object InspectServers(")
    return source[start:source.index("private static IWorkspace GetWorkspace()", start)]


def test_unknown_server_name_is_not_probed():
    body = _servers_source()
    assert re.search(r"if \(!modules\.TryGetValue\(name, out var path\)\)\s*\{\s*notProbed\.Add\(name\);\s*continue;", body)
    assert re.search(r"if \(!File\.Exists\(path\)\)\s*\{\s*unavailable\.Add\(name\);\s*continue;", body)
    assert "not_probed = notProbed" in body
    assert "not_probed_reason = notProbed.Count == 0 ? null :" in body

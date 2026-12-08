"""server.json additionalWorkRoots: an entry outside the instance's allowedRoots (or not a plain folder) is ignored and
never granted, named in a diagnostic, and no longer makes the whole configuration invalid (503 for every request)."""

from __future__ import annotations

import json
import subprocess
from pathlib import Path

from test_output_folders import CLI, needs_cli

ROOT = Path(__file__).resolve().parents[1]
ALLOWED = [r"C:\Etch\instances\par8", r"C:\Etch\canaries\instances\par8"]


def _partition(roots: list[str], allowed: list[str] = ALLOWED) -> dict:
    args = ["dotnet", str(CLI), "work-roots-partition"]
    for root in roots:
        args += ["--root", root]
    for root in allowed:
        args += ["--allowed", root]
    return json.loads(subprocess.run(args, capture_output=True, text=True, check=True).stdout)


@needs_cli
def test_root_outside_allowed_roots_is_ignored_with_a_reason():
    result = _partition([r"C:\AltiumAutomation"])
    assert result["kept"] == []
    assert result["ignored"] == [{"root": r"C:\AltiumAutomation", "reason": "outside this instance's allowedRoots"}]


@needs_cli
def test_root_inside_an_allowed_root_is_kept():
    assert _partition([r"C:\Etch\instances\par8\work2"])["kept"] == [r"C:\Etch\instances\par8\work2"]
    assert _partition([r"C:\Etch\instances\par8"])["kept"] == [r"C:\Etch\instances\par8"]
    assert _partition([r"C:\etch\INSTANCES\par8\x\\"])["kept"] == [r"C:\etch\INSTANCES\par8\x\\"]


@needs_cli
def test_mixed_list_keeps_only_the_good_roots_and_never_widens():
    result = _partition([r"C:\AltiumAutomation", r"C:\Etch\instances\par8\work2", r"C:\Etch\instances\par80",
                         r"C:\Etch\instances\par8\..\par7", "relative\\dir", r"C:\Etch\canaries\instances\par8\b"])
    assert result["kept"] == [r"C:\Etch\instances\par8\work2", r"C:\Etch\canaries\instances\par8\b"]
    ignored = {row["root"]: row["reason"] for row in result["ignored"]}
    assert ignored[r"C:\AltiumAutomation"] == "outside this instance's allowedRoots"
    assert ignored[r"C:\Etch\instances\par80"] == "outside this instance's allowedRoots"   # prefix is not containment
    assert ignored[r"C:\Etch\instances\par8\..\par7"].startswith("not a plain absolute folder")
    assert ignored["relative\\dir"].startswith("not a plain absolute folder")
    assert _partition([r"C:\Etch\instances\par8\w"], allowed=[])["kept"] == []


def test_server_config_ignores_instead_of_failing_and_reports_it():
    config = (ROOT / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs").read_text()
    assert "AdditionalWorkRoots must be plain absolute folders" not in config       # no longer a whole-file refusal
    assert "EtchPaths.PartitionWorkRoots(config.AdditionalWorkRoots, config.AllowedRoots)" in config
    assert "config = config with { AdditionalWorkRoots = keptWorkRoots };" in config
    body = config[config.index("internal static ServerConfig FromText("):config.index("private static int _ignoredWorkRootCount;")]
    # only the kept roots reach EtchPaths, after every other check passed
    assert body.index("config with { AdditionalWorkRoots = keptWorkRoots }") < body.index("EtchPaths.SetAdditionalWorkRoots(config.AdditionalWorkRoots);")
    assert body.index("EtchPaths.SetAdditionalWorkRoots(config.AdditionalWorkRoots);") < body.index("NoteIgnoredWorkRoots(ignoredWorkRoots);")
    assert '"server-config-ignored-work-roots"' in config
    assert "ignored_work_roots = state?.ErrorCode is null ? IgnoredWorkRootCount : 0" in config


def test_doctor_warns_about_ignored_work_roots():
    from etch_for_altium.etch_ops import ignored_work_roots_check
    assert ignored_work_roots_check({"status": "ok", "ignored_work_roots": 0}) is None
    assert ignored_work_roots_check({"status": "ok"}) is None
    status, name, detail, hint = ignored_work_roots_check({"status": "ok", "ignored_work_roots": 2})
    assert (status, name) == ("warn", "work roots")
    assert "2 additionalWorkRoots" in detail and "server-config-ignored-work-roots" in hint

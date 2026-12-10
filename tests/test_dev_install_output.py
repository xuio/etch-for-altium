"""INSTALL-CLIENT-MULTIJSON: `etch dev install` / `dev reload` parse the host script's stdout without losing the summary.

The host script prints its summary with Windows PowerShell 5.1 ``ConvertTo-Json`` (pretty, nested ``host_build``).
The old client parsed from the LAST ``{`` of stdout, which is the nested ``host_build.instance_pins`` object as soon
as any instance has a host pin, so it failed with ``Extra data: line 4 column 20 (char 158)`` and dropped the
summary (S8-HOSTB9b Flag 2). These stdouts are rebuilt from that error position (no VM).
"""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_ops, etch_platform

RELEASE = "etch-dev-20261210-001133-1609405a60da"
PINNED = "etch-dev-20261209-221900-cb92fa99a9ac"

# Windows PowerShell 5.1 ConvertTo-Json layout of the etch-dev-install-host.ps1 summary (default install, par2 pinned).
SUMMARY = (
    "{\n"
    '    "status":  "installed",\n'
    f'    "release_id":  "{RELEASE}",\n'
    '    "instance_id":  null,\n'
    '    "host_build":  {\n'
    f'                       "release_id":  "{RELEASE}",\n'
    '                       "version":  "1.8.10.0",\n'
    '                       "source":  "shared",\n'
    '                       "load_context":  "Default",\n'
    f'                       "registered_release_id":  "{RELEASE}",\n'
    '                       "pin":  null,\n'
    '                       "instance_pins":  {\n'
    f'                                             "par2":  "{PINNED}"\n'
    "                                         }\n"
    "                   },\n"
    '    "archive_sha256":  "' + "ab" * 32 + '",\n'
    '    "seconds":  301.4,\n'
    '    "process_id":  25228,\n'
    '    "development_worker_reload":  "",\n'
    '    "site_server_keys":  "",\n'
    '    "legacy_key_renames":  ""\n'
    "}\n"
)


def _deploy(monkeypatch, stdout: str) -> dict:
    monkeypatch.setattr(etch_ops, "_dev_archive", lambda archive: archive.write_bytes(b""))
    monkeypatch.setattr(etch_ops, "_settings_url", lambda: None)

    def fake_run(command):
        if command[0] != "ssh":
            return ""
        if "ETCH_STAGING=" in command[-1]:
            return "ETCH_STAGING=D:\\Home\\op\\.etch-dev-staging\\ab\n"
        return stdout if "-File" in command[-1] else ""

    monkeypatch.setattr(etch_ops, "_run", fake_run)
    return etch_ops.dev_deploy("install", target="admin@10.0.0.5", health={})


def test_flag2_stdout_reproduces_the_old_last_brace_failure():
    with pytest.raises(json.JSONDecodeError, match=r"Extra data: line 4 column 20 \(char 158\)"):
        json.loads(SUMMARY[SUMMARY.rfind("{"):])


def test_single_pretty_summary_with_nested_host_build_is_returned_whole(monkeypatch):
    result = _deploy(monkeypatch, SUMMARY)
    assert result["status"] == "installed" and result["release_id"] == RELEASE
    assert result["host_build"]["instance_pins"] == {"par2": PINNED}
    assert result["process_id"] == 25228 and "wall_seconds" in result
    assert "remote_events" not in result and "remote_diagnostics" not in result


def test_multi_value_stdout_keeps_the_final_summary_and_earlier_values_as_events(monkeypatch):
    stdout = ("Stopping instances...\r\n"
              '{"event": "vanished", "path": "C:\\\\Etch\\\\releases\\\\old"}\r\n'
              "processed file: C:\\Etch\\releases\\new\r\n"
              "Successfully processed 1 files; Failed processing 0 files\r\n"
              "[1, 2]\r\n"
              + SUMMARY.replace("\n", "\r\n")
              + "trailing note {not json}\r\n")
    result = _deploy(monkeypatch, stdout)
    assert result["status"] == "installed" and result["host_build"]["instance_pins"] == {"par2": PINNED}
    assert result["remote_events"] == [{"event": "vanished", "path": "C:\\Etch\\releases\\old"}, [1, 2]]
    assert "Successfully processed 1 files; Failed processing 0 files" in result["remote_diagnostics"]
    assert "trailing note {not json}" in result["remote_diagnostics"]
    assert "Stopping instances..." in result["remote_diagnostics"]


def test_garbage_only_stdout_names_the_missing_summary_and_keeps_the_tail(monkeypatch):
    stdout = "build ok\n{ broken json\nprocessed file: x\n"
    result = _deploy(monkeypatch, stdout)   # the host script exited 0: rc stays 0 (no raise), as before
    assert result["output"] == stdout
    assert result["summary_error"]["code"] == "DEV_DEPLOY_NO_SUMMARY"
    assert "no JSON summary object" in result["summary_error"]["message"]
    assert "status" not in result


def test_json_values_splits_values_and_stray_lines():
    values, stray = etch_platform.json_values('a\n{"x": {"y": 1}} tail\n[3]\n{"z": 2}\n')
    assert values == [{"x": {"y": 1}}, [3], {"z": 2}]
    assert stray == ["a", "tail"]
    assert etch_platform.json_values("") == ([], [])

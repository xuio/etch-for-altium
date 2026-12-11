"""BATCH-FIX20: F25a (TMessageForm message text in the dialog incident record) and F26
(project.compile_incremental previous_snapshot_path is required: no baseline run is described)."""
from __future__ import annotations

import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))

import action_params  # noqa: E402

PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _describe(tmp_path: Path, code: str, method: str = "Plan") -> dict:
    (tmp_path / "Demo.cs").write_text("static class DemoActions\n{\n" + code + "\n}\n", encoding="utf-8")
    return action_params.describe(action_params.Source(tmp_path), "DemoActions", method)["params"]


# --- F26 -------------------------------------------------------------------------------------------

def test_a_getter_whose_read_ends_in_a_coalescing_throw_is_required(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var previousPath = SnapshotPath(parameters, "previous_snapshot_path");
        return previousPath;
    }

    private static string SnapshotPath(JsonElement value, string name)
    {
        var path = Allowed(Text(value, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name));
        return path;
    }
''')
    assert params["previous_snapshot_path"].get("required") is True


def test_compile_incremental_snapshot_is_required_in_generated_params_and_schema() -> None:
    params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
    assert params["project.compile_incremental"]["params"]["previous_snapshot_path"].get("required") is True
    for field in ("before_path", "after_path"):
        assert params["project.semantic_diff"]["params"][field].get("required") is True
    schemas = json.loads((ROOT / "generated/action-schemas.json").read_text(encoding="utf-8"))["params"]
    assert "previous_snapshot_path" in schemas["project.compile_incremental"].get("required", [])


def test_compile_incremental_catalog_names_the_required_snapshot_and_its_producer() -> None:
    catalog = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    line = next(row for row in catalog.splitlines() if '"project.compile_incremental"' in row)
    assert "previous_snapshot_path" in line and "required" in line and "project.snapshot" in line


# --- F25a ------------------------------------------------------------------------------------------

def test_incident_record_carries_message_text_of_a_message_form() -> None:
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    start = monitor.index("private static DialogIncidentSummary WriteIncident(")
    body = monitor[start:monitor.index("private static void LoadCounters()", start)]
    assert re.search(r"message_text\s*=\s*DialogPrivacy\.MessageText\(\s*fingerprint\.ClassName,\s*fingerprint\.Title", body)
    assert 'version = "2.1.0"' in body


def test_incident_message_text_also_reads_windowed_child_texts() -> None:
    # F25A-FIX: UIA names VCL panels by class; the windowed children's own WM_GETTEXT texts are a second source.
    monitor = (PLUGIN / "DialogPolicyMonitor.cs").read_text(encoding="utf-8")
    start = monitor.index("private static DialogIncidentSummary WriteIncident(")
    body = monitor[start:monitor.index("private static void LoadCounters()", start)]
    assert re.search(r"\.Concat\(fingerprint\.Controls\.Select\(", body)


def test_message_text_helper_is_bounded_and_redacted() -> None:
    privacy = (PLUGIN / "DialogStructuralIdentity.cs").read_text(encoding="utf-8")
    assert "internal const int MaxMessageText = 512;" in privacy
    assert re.search(r"internal static string\? MessageText\(string className, string title,", privacy)
    assert "PublicText(joined, MaxMessageText)" in privacy

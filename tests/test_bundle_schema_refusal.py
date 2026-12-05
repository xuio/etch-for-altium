"""A library bundle whose "schema" is a name etch does not know (for example one written by another or older etch
build) is refused with LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED and a message that names the schema found and the expected
org.etch. form, with a hint, instead of only the file path."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_cli_ux
from providerdata_cli import ensure_cli, run_json  # noqa: F401  (ensure_cli builds the CLI when stale)

ROOT = Path(__file__).resolve().parents[1]
LIBRARY = ROOT / "native/managed-plugin/src/Etch.Plugin/LibraryStateActions.cs"
UNKNOWN = "com.example.library-plan"


def _refusal(tmp_path: Path, document: dict) -> dict:
    import subprocess
    plan = tmp_path / "bundle.json"
    plan.write_text(json.dumps(document), encoding="utf-8")
    done = subprocess.run(["dotnet", str(ensure_cli()), "verify-plan-input", "--kind", "library.state", "--plan", str(plan)],
                          capture_output=True, text=True)
    assert done.returncode != 0, done.stdout
    return json.loads(done.stderr.strip().splitlines()[-1])["error"]


def test_unknown_schema_names_the_found_and_expected_schema(tmp_path):
    error = _refusal(tmp_path, {"schema": UNKNOWN, "version": "1.0.0", "operations": []})
    assert error["code"] == "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED"
    assert f'"{UNKNOWN}"' in error["message"] and '"org.etch.library-plan"' in error["message"]
    details = error["details"]
    assert details["schema"] == UNKNOWN and details["expected_schema"] == "org.etch.library-plan"
    assert details["expected_version"] == "1.0.0" and "org.etch.library-plan" in details["hint"]
    assert details["path"].endswith("bundle.json")


def test_missing_or_non_text_schema_is_named_too(tmp_path):
    error = _refusal(tmp_path, {"schema": 42, "version": "1.0.0", "operations": []})
    assert error["code"] == "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED" and "schema 42" in error["message"]
    error = _refusal(tmp_path, {"version": "1.0.0", "operations": []})
    assert "(missing)" in error["message"] and error["details"]["schema"] is None


def test_host_apply_uses_the_same_refusal():
    text = LIBRARY.read_text(encoding="utf-8")
    body = text[text.index("private static JsonObject ReadCanonical("):]
    body = body[:body.index("return value;")]
    assert "IrNamespace.Unsupported(path, value[\"schema\"], value[\"version\"], schema, Version)" in body
    assert 'new ApiException(400, "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED", path)' not in text


def test_cli_prints_a_hint_carried_in_the_error_details():
    payload = {"error": {"code": "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED", "message": "m",
                         "details": {"hint": "set its schema to org.etch.library-bundle"}}}
    lines = etch_cli_ux.error_lines(payload)
    assert any("set its schema to org.etch.library-bundle" in line for line in lines)

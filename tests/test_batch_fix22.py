"""BATCH-FIX22: F30 (relocated SchLib keeps its published identity) and F31 (failed jobs keep stage timings)."""
from __future__ import annotations

import hashlib
import json
import subprocess
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
OLD_KEY = "C:/AltiumAutomation/work/old/EtchAudio.SchLib"
BUNDLE = "sha256:" + "b" * 64


def _cli(tmp_path: Path, command: str, body: dict) -> dict:
    request = tmp_path / f"req-{command}-{len(list(tmp_path.glob('req-*.json')))}.json"
    request.write_text(json.dumps(body))
    out = subprocess.check_output(["dotnet", str(ensure_cli()), command, "--input", str(request)], text=True)
    return json.loads(out)


def _library(tmp_path: Path, data: bytes = b"schlib-bytes") -> tuple[Path, str]:
    library = tmp_path / "new" / "EtchAudio.SchLib"
    library.parent.mkdir(parents=True, exist_ok=True)
    library.write_bytes(data)
    return library, hashlib.sha256(data).hexdigest()


def _resolve(tmp_path: Path, ledger: dict, library: Path, key: str | None = None) -> dict:
    path = tmp_path / "libpub.json"
    path.write_text(json.dumps(ledger))
    body = {"library_hashes": str(path), "library_path": str(library)}
    if key is not None:
        body["library_key"] = key
    return _cli(tmp_path, "library-identity-resolve", body)


def _entry(native: str, bundle: str = BUNDLE) -> dict:
    return {"bundle_content_hash": bundle, "native_sha256": native, "published_utc": "2026-12-11T00:00:00Z"}


# ---------------------------------------------------------------- F30

def test_f30_relocated_library_matches_its_published_identity_by_bytes(tmp_path) -> None:
    library, native = _library(tmp_path)
    result = _resolve(tmp_path, {OLD_KEY: _entry(native)}, library)
    assert result["key"] == OLD_KEY and result["matched_by"] == "native_sha256"
    warning = result["warning"]
    assert warning["code"] == "LIBRARY_RELOCATED" and warning["severity"] == "advisory"
    assert warning["library_key"] == OLD_KEY and "library_key" in warning["hint"]


def test_f30_path_in_ledger_and_explicit_key_keep_their_meaning(tmp_path) -> None:
    library, native = _library(tmp_path)
    by_path = _resolve(tmp_path, {str(library): _entry(native), OLD_KEY: _entry(native)}, library)
    assert by_path == {"key": str(library), "matched_by": "library_path", "warning": None}
    # An explicit library_key wins and never falls back to the bytes, even when it names nothing.
    explicit = _resolve(tmp_path, {OLD_KEY: _entry(native)}, library, key="C:/elsewhere/Missing.SchLib")
    assert explicit == {"key": "C:/elsewhere/Missing.SchLib", "matched_by": "library_key", "warning": None}


def test_f30_other_bytes_or_conflicting_identities_do_not_match(tmp_path) -> None:
    library, native = _library(tmp_path)
    other = _resolve(tmp_path, {OLD_KEY: _entry("c" * 64)}, library)
    assert other == {"key": str(library), "matched_by": "library_path", "warning": None}
    conflict = _resolve(tmp_path, {OLD_KEY: _entry(native), "D:/b/EtchAudio.SchLib": _entry(native, "sha256:" + "d" * 64)}, library)
    assert conflict["matched_by"] == "library_path"


def test_f30_agreeing_identities_pick_the_lowest_key(tmp_path) -> None:
    library, native = _library(tmp_path)
    result = _resolve(tmp_path, {"Z:/z/EtchAudio.SchLib": _entry(native), OLD_KEY: _entry(native)}, library)
    assert result["key"] == OLD_KEY and result["matched_by"] == "native_sha256"


def test_f30_plan_and_book_resolve_the_key_and_warn_outside_the_hash() -> None:
    plan = (SRC / "Etch.Plugin/SheetDrawingPlanActions.cs").read_text(encoding="utf-8")
    book = (SRC / "Etch.Plugin/SheetDrawingBookActions.cs").read_text(encoding="utf-8")
    for text in (plan, book):
        assert "SheetDrawingPlanCore.ResolvePublicationKey(" in text
        assert "RelocatedLibraryWarning(" in text
    assert 'JsonFields.String(parameters, "library_key") ?? libraryPath' not in book
    # The byte-matched native_sha256 is still checked against the bound file (identity = bytes).
    assert "Bound SchLib native bytes do not match the published identity." in plan


# ---------------------------------------------------------------- F31

def test_f31_failed_action_books_native_action_time(tmp_path) -> None:
    result = _cli(tmp_path, "job-stage-timing", {"timings": {"queue_wait": 1.0, "dispatch_preflight": 2.0}, "elapsed_ms": 14941.25})
    assert result["stage"] == "native_action" and result["timings"]["native_action"] == 14941.25


def test_f31_failed_preflight_and_late_failures(tmp_path) -> None:
    early = _cli(tmp_path, "job-stage-timing", {"timings": {"queue_wait": 1.0}, "elapsed_ms": 3.0})
    assert early["stage"] == "dispatch_preflight" and "native_action" not in early["timings"]
    late = _cli(tmp_path, "job-stage-timing", {"timings": {"dispatch_preflight": 2.0, "native_action": 5.0}, "elapsed_ms": 9.0})
    assert late["stage"] is None and late["timings"]["native_action"] == 5.0


def test_f31_dispatcher_records_the_failed_stage_and_restarts_the_timer() -> None:
    text = (SRC / "Etch.Plugin/MainThreadDispatcher.cs").read_text(encoding="utf-8")
    catch = text[text.index('outcome = "failed";'):]
    catch = catch[:catch.index('JobErrorLog.Write(job.Id, "error"')]
    assert "JobStageTiming.RecordFailure(job.TimingsMs, stage.Elapsed.TotalMilliseconds)" in catch
    assert "stage.Restart();" in catch

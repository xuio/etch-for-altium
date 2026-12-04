from __future__ import annotations

import json
import subprocess
from pathlib import Path
from providerdata_cli import LAZY_CLI  # noqa: E402

ROOT = Path(__file__).resolve().parents[1]
CLI = LAZY_CLI  # builds the Release ProviderDataCli on first use; skips without dotnet
FINGERPRINT = "sha256:" + "a" * 64
CASES = (
    "interactive_process_policy", "replicate_link_pad_assertion", "sch_svg_scene",
    "sync_cold_compare", "pin_frame", "compile_stage_reassertion",
    "capture_cold_hash", "rendertodc_bounds_retry", "reserved_keys", "pose_matrix_18", "c6_query_render",
)


def receipt() -> dict[str, object]:
    cases: dict[str, object] = {
        name: {"status": "passed", "evidence_sha256": "sha256:" + f"{index:064x}"}
        for index, name in enumerate(CASES, 1)
    }
    cases["pose_matrix_18"] |= {"case_count": 18, "carriers": ["board-step", "ipc-2581"]}
    return {
        "schema": "org.etch.behavioral-canary-receipt",
        "version": "1.0.0",
        "provider_fingerprint": FINGERPRINT,
        "cases": cases,
    }


def run(*args: str) -> subprocess.CompletedProcess[str]:
    return subprocess.run(["dotnet", str(CLI), *args], text=True, capture_output=True)


def stamped(tmp_path: Path, value: dict[str, object]) -> Path:
    source = tmp_path / "source.json"
    output = tmp_path / "receipt.json"
    source.write_text(json.dumps(value), encoding="utf-8")
    result = run("stamp-document", "--input", str(source), "--output", str(output))
    assert result.returncode == 0, result.stderr
    return output


def test_behavioral_canary_accepts_complete_provider_bound_contract(tmp_path: Path) -> None:
    result = run("verify-behavioral-canary", "--input", str(stamped(tmp_path, receipt())), "--provider-fingerprint", FINGERPRINT)
    assert result.returncode == 0, result.stderr
    assert json.loads(result.stdout)["case_count"] == 11


def test_behavioral_canary_fails_closed_on_missing_case_stale_provider_and_short_pose_matrix(tmp_path: Path) -> None:
    for index, mutate in enumerate((
        lambda value: value["cases"].pop("reserved_keys"),
        lambda value: value.__setitem__("provider_fingerprint", "sha256:" + "b" * 64),
        lambda value: value["cases"]["pose_matrix_18"].__setitem__("case_count", 17),
    )):
        value = receipt()
        mutate(value)
        case_dir = tmp_path / str(index)
        case_dir.mkdir()
        result = run("verify-behavioral-canary", "--input", str(stamped(case_dir, value)), "--provider-fingerprint", FINGERPRINT)
        assert result.returncode != 0

import hashlib
import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import qualified_hash
from etch_for_altium.design_surfaces import digest, query, review_queue, verify_report


def _report(tmp_path: Path) -> dict:
    pcb = tmp_path / "Tiny.PcbDoc"
    project = tmp_path / "Tiny.PrjPcb"
    pcb.write_bytes(b"pcb")
    project.write_bytes(b"project")
    value = {
        "schema": "org.etch.design-check-report",
        "version": "2.0.0",
        "status": "findings",
        "project_path": str(project),
        "project_sha256": "sha256:" + hashlib.sha256(project.read_bytes()).hexdigest(),
        "pcb_path": str(pcb),
        "pcb_sha256": "sha256:" + hashlib.sha256(pcb.read_bytes()).hexdigest(),
        "project_snapshot": {"state": {"compiled": True}},
        "eco_sync": {"difference_count": 1, "preview_hash": "abc"},
        "pcb_drc": {"drc_passed": False, "violation_count": 2},
        "child_pcb_bundles": [],
        "mba_sync": {"status": "in-sync"},
        "mba_validation": None,
        "messages": {"messages": [{"severity": "error", "text": "native error"}]},
        "findings": [{"id": "f1", "code": "PCB_DRC_FINDINGS", "scope": "pcb", "path": str(pcb), "count": 2}],
        "capture_requests": [{"path": str(pcb), "source_sha256": "sha256:" + hashlib.sha256(pcb.read_bytes()).hexdigest(), "views": ["2d"]}],
        "authority": "test",
    }
    value["content_hash"] = qualified_hash(value)
    return value


def test_design_report_digest_and_queries_are_hash_bound(tmp_path):
    report = _report(tmp_path)
    assert verify_report(report, verify_native=True)["status"] == "verified"
    summary = digest(report)
    assert summary["counts"]["drc_violations"] == 2
    assert qualified_hash(summary) == summary["content_hash"]
    assert query("finding", report, name="PCB_DRC_FINDINGS")["count"] == 1
    assert query("message", report, name="native error")["count"] == 1
    assert query("cross-document", report)["count"] == 2


def test_review_queue_rejects_stale_capture_and_writes_html(tmp_path):
    report = _report(tmp_path)
    capture = tmp_path / "capture.png"
    capture.write_bytes(b"png")
    result = {"path": report["pcb_path"], "source_sha256": report["pcb_sha256"],
              "captures": [{"path": str(capture), "view": "2d", "sha256": hashlib.sha256(capture.read_bytes()).hexdigest(), "stable": True}]}
    output = tmp_path / "review.json"
    html = tmp_path / "review.html"
    queue = review_queue(report, [result], output, html)
    assert queue["captures"][0]["sha256"].startswith("sha256:")
    assert output.is_file() and html.is_file()
    stale = dict(result)
    stale["source_sha256"] = "0" * 64
    with pytest.raises(ValueError, match="stale native capture"):
        review_queue(report, [stale], output, html)
    corrupt = json.loads(json.dumps(result))
    corrupt["captures"][0]["sha256"] = "0" * 64
    with pytest.raises(ValueError, match="native capture hash stale"):
        review_queue(report, [corrupt], output, html)


def test_offline_report_accepts_native_bundle_attestation_without_windows_path(tmp_path):
    report = _report(tmp_path)
    report["child_pcb_bundles"] = [{
        "path": r"C:\Etch\missing-on-this-host\observed.bundle",
        "manifest_hash": "sha256:" + "1" * 64,
        "verified": {"status": "verified", "manifest_hash": "sha256:" + "1" * 64},
    }]
    report["content_hash"] = qualified_hash(report)
    result = verify_report(report)
    assert result["bundle_attestation_count"] == 1
    assert result["deep_bundle_verification"] is False
    report["child_pcb_bundles"][0]["verified"]["manifest_hash"] = "sha256:" + "2" * 64
    report["content_hash"] = qualified_hash(report)
    with pytest.raises(ValueError, match="verification attestation"):
        verify_report(report)

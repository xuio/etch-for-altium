"""PS-MEM-PEAK9: baseline-relative lifecycle memory ceiling C = min(K, max(cfg, B + H)).

One rule decides MEMORY_BUDGET_EXCEEDED for the writer (DocumentLifecycle.cs) and the validator
(DocumentLifecycleCore.Verify): a report over C is "failed", a report under C is never rejected for memory.
"""
from __future__ import annotations

import json
from pathlib import Path
import subprocess
import tempfile

from test_document_lifecycle import CLI, ROOT, hash_document, report, run_cli

GIB = 1024 ** 3
MIB = 1024 ** 2
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
CORE = ROOT / "native/managed-plugin/src/Etch.ProviderData/DocumentLifecycleCore.cs"
CONTRACT = (
    "preflight-budget,native-document-ownership,deterministic-close,retained-operator-document,postflight-actuals,"
    "governed-dialogs-observed,blocking-dialogs-fail-closed,baseline-relative-memory-ceiling,portable-primary-hash"
)


def ceiling(root: Path, **values) -> dict:
    path = root / "ceiling.json"
    path.write_text(json.dumps(values), encoding="utf-8")
    return run_cli("lifecycle-memory-ceiling", "--input", str(path))


def v12_report(root: Path, *, baseline, headroom: int, peak: int, cfg: int = 8 * GIB, cap: int = 18 * GIB,
               status: str = "passed", ceiling_bytes: int | None = None, finding: bool | None = None,
               end_private: int = 2 * GIB, memory_restart: bool | None = None, abort: dict | None = None,
               drop_restart_fields: bool = False, memory_armed: bool | None = None) -> dict:
    value = report(root)
    value["version"] = "1.2.0"
    value["provider_fingerprint"] = hash_document(
        {"provider": "org.etch.document-lifecycle-core", "version": "1.2.0", "contract": CONTRACT}, root)
    effective = min(cap, max(cfg, baseline + headroom)) if baseline is not None and headroom > 0 else min(cap, cfg)
    value["budget"].update({
        "memory_ceiling_bytes": effective if ceiling_bytes is None else ceiling_bytes,
        "config_ceiling_bytes": cfg,
        "open_baseline_bytes": baseline,
        "headroom_bytes": headroom,
        "hard_cap_bytes": cap,
    })
    value["actual"]["peak_private_memory_bytes"] = peak
    exceeded = peak > effective if finding is None else finding
    value["findings"] = [{"code": "MEMORY_BUDGET_EXCEEDED", "actual": peak, "maximum": effective}] if exceeded else []
    if abort is not None:
        value["findings"].append({"code": "MEMORY_BUDGET_EXCEEDED_DURING_APPLY", **abort})
    value["restart_policy"]["memory_budget_exceeded"] = exceeded
    if not drop_restart_fields:
        restart = end_private > cfg if memory_restart is None else memory_restart
        value["restart_policy"]["end_private_memory_bytes"] = end_private
        armed = end_private > cap if memory_armed is None else memory_armed
        value["restart_policy"]["memory_restart_required"] = restart
        value["restart_policy"]["memory_restart_armed"] = armed
        value["restart_policy"]["restart_required"] = bool(value["restart_policy"].get("restart_required")) or armed
    value["status"] = status
    canonical = {key: value[key] for key in (
        "schema", "version", "provider_fingerprint", "status", "action", "worker",
        "budget", "actual", "leases", "findings", "restart_policy",
    )}
    value["content_hash"] = hash_document(canonical, root)
    return value


def verify(root: Path, value: dict) -> subprocess.CompletedProcess:
    path = root / "lifecycle.json"
    path.write_text(json.dumps(value), encoding="utf-8")
    return subprocess.run(["dotnet", str(CLI), "verify-document-lifecycle", "--input", str(path)], text=True, capture_output=True)


# (b) the formula, the K cap and the H = 0 default
def test_ceiling_formula_hard_cap_and_zero_headroom_default():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        m5 = ceiling(root, configured=8 * GIB, open_baseline=3008 * MIB, headroom=13504 * MIB, hard_cap=18 * GIB, peak=13811 * MIB)
        assert m5 == {"ceiling_bytes": (3008 + 13504) * MIB, "exceeded": False, "status": "passed", "hard_cap_abort": False}
        # H = 0 (actions without a measured headroom): C = cfg, unchanged behaviour.
        assert ceiling(root, configured=8 * GIB, open_baseline=3008 * MIB, headroom=0, hard_cap=18 * GIB, peak=9 * GIB) == {
            "ceiling_bytes": 8 * GIB, "exceeded": True, "status": "failed", "hard_cap_abort": False}
        # B not sampled: no relief.
        assert ceiling(root, configured=8 * GIB, open_baseline=None, headroom=13504 * MIB, hard_cap=18 * GIB, peak=8 * GIB)["ceiling_bytes"] == 8 * GIB
        # B + H below cfg: cfg wins.
        assert ceiling(root, configured=8 * GIB, open_baseline=1 * GIB, headroom=2 * GIB, hard_cap=18 * GIB, peak=0)["ceiling_bytes"] == 8 * GIB
        # K caps B + H.
        capped = ceiling(root, configured=8 * GIB, open_baseline=6 * GIB, headroom=13504 * MIB, hard_cap=18 * GIB, peak=18 * GIB + 1)
        assert capped == {"ceiling_bytes": 18 * GIB, "exceeded": True, "status": "failed", "hard_cap_abort": True}
        # K below cfg is a configuration error, not a silent lowering.
        bad = root / "bad.json"
        bad.write_text(json.dumps({"configured": 8 * GIB, "open_baseline": 0, "headroom": 0, "hard_cap": 4 * GIB, "peak": 0}), encoding="utf-8")
        assert subprocess.run(["dotnet", str(CLI), "lifecycle-memory-ceiling", "--input", str(bad)], capture_output=True).returncode != 0


# (a) writer and validator agree; (c) receipt fields B/H/C/peak are checked
def test_validator_uses_the_same_ceiling_rule():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        # m5-shaped: peak 13,811 MB under C 16,512 MB -> passed, verifies.
        ok = verify(root, v12_report(root, baseline=3008 * MIB, headroom=13504 * MIB, peak=13811 * MIB))
        assert ok.returncode == 0, ok.stderr
        assert json.loads(ok.stdout)["report_status"] == "passed"
        # Over C: "passed" is rejected, "failed" verifies.
        over = verify(root, v12_report(root, baseline=3008 * MIB, headroom=0, peak=9 * GIB))
        assert over.returncode != 0 and "memory ceiling" in over.stderr
        assert verify(root, v12_report(root, baseline=3008 * MIB, headroom=0, peak=9 * GIB, status="failed")).returncode == 0
        # C that does not follow from B/H/cfg/K is rejected.
        wrong = verify(root, v12_report(root, baseline=3008 * MIB, headroom=13504 * MIB, peak=1, ceiling_bytes=17 * GIB))
        assert wrong.returncode != 0 and "memory_ceiling_bytes" in wrong.stderr
        # A MEMORY_BUDGET_EXCEEDED finding under C (or none over C) contradicts the rule.
        stray = verify(root, v12_report(root, baseline=3008 * MIB, headroom=13504 * MIB, peak=13811 * MIB, finding=True, status="failed"))
        assert stray.returncode != 0 and "MEMORY_BUDGET_EXCEEDED" in stray.stderr
        missing = verify(root, v12_report(root, baseline=3008 * MIB, headroom=0, peak=9 * GIB, finding=False, status="failed"))
        assert missing.returncode != 0 and "MEMORY_BUDGET_EXCEEDED" in missing.stderr
        # 1.2.0 requires the receipt fields.
        value = v12_report(root, baseline=3008 * MIB, headroom=13504 * MIB, peak=13811 * MIB)
        del value["budget"]["headroom_bytes"]
        assert verify(root, value).returncode != 0


def test_writer_fails_over_the_ceiling_and_records_baseline():
    text = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    # The advisory list no longer includes the memory finding: over C means status "failed".
    assert '"NATIVE_PASS_BUDGET_MISMATCH" or "MEMORY_BUDGET_EXCEEDED"' not in text
    assert "DocumentLifecycleCore.EffectiveMemoryCeiling(" in text
    assert "DocumentLifecycleCore.MemoryBudgetExceeded(" in text
    for field in ("config_ceiling_bytes", "open_baseline_bytes", "headroom_bytes", "hard_cap_bytes"):
        assert f'"{field}"' in text
    swap = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    # B is sampled by the host at the first lease (no new host/worker bridge); the apply leases its project before mutating.
    assert "session.SampleOpenBaseline();" in text
    assert swap.index("AutomationModule.LeaseDocumentPaths([projectPath]);") < swap.index('"after-initial-compile"')
    config = (PLUGIN / "ServerConfig.cs").read_text(encoding="utf-8")
    assert "LifecycleMemoryHardCapBytes" in config
    assert 'Version = "1.2.0"' in CORE.read_text(encoding="utf-8")


# (c) live abort over K at a native-pass boundary; (e) restart rules at job end (PS-MEM-PEAK10/11):
# end > cfg is advisory (memory_restart_required), only end > K arms the sticky refusal and restart_required.
def test_cli_hard_cap_abort_and_restart_rule():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        base = dict(configured=8 * GIB, open_baseline=3008 * MIB, headroom=13504 * MIB, hard_cap=18 * GIB)
        assert ceiling(root, **base, peak=18 * GIB)["hard_cap_abort"] is False
        assert ceiling(root, **base, peak=18 * GIB + 1)["hard_cap_abort"] is True
        assert ceiling(root, **base, peak=1, end_private=8 * GIB)["memory_restart_required"] is False
        advisory = ceiling(root, **base, peak=1, end_private=8 * GIB + 1)
        assert advisory["memory_restart_required"] is True
        assert advisory["memory_restart_armed"] is False and advisory["restart_required"] is False
        at_cap = ceiling(root, **base, peak=1, end_private=18 * GIB)
        assert at_cap["memory_restart_armed"] is False and at_cap["restart_required"] is False
        armed = ceiling(root, **base, peak=1, end_private=18 * GIB + 1)
        assert armed["memory_restart_required"] is True
        assert armed["memory_restart_armed"] is True and armed["restart_required"] is True
        assert "restart_required" not in ceiling(root, **base, peak=1)


def test_validator_restart_and_abort_rules():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        args = dict(baseline=3008 * MIB, headroom=13504 * MIB, peak=13811 * MIB)
        # m5 ended at ~8.6 GB private, over cfg 8 GiB: advisory only (not armed, no forced restart), report verifies.
        m5 = v12_report(root, **args, end_private=8595 * MIB)
        assert m5["restart_policy"]["memory_restart_required"] is True
        assert m5["restart_policy"]["memory_restart_armed"] is False and m5["restart_policy"]["restart_required"] is False
        assert verify(root, m5).returncode == 0
        # Over K after the closes: armed, restart_required true; claiming otherwise fails.
        assert verify(root, v12_report(root, **args, end_private=18 * GIB + 1)).returncode == 0
        unarmed = verify(root, v12_report(root, **args, end_private=18 * GIB + 1, memory_armed=False))
        assert unarmed.returncode != 0 and "memory_restart_armed" in unarmed.stderr
        overarmed = verify(root, v12_report(root, **args, end_private=8595 * MIB, memory_armed=True))
        assert overarmed.returncode != 0 and "memory_restart_armed" in overarmed.stderr
        lie = verify(root, v12_report(root, **args, end_private=8595 * MIB, memory_restart=False))
        assert lie.returncode != 0 and "memory_restart_required" in lie.stderr
        assert verify(root, v12_report(root, **args, drop_restart_fields=True)).returncode != 0
        # A hard-cap abort: maximum is K, actual over K, peak at least actual, report failed.
        cap = 18 * GIB
        over = dict(baseline=3008 * MIB, headroom=13504 * MIB, peak=cap + 5, status="failed", end_private=9 * GIB)
        good = verify(root, v12_report(root, **over, abort={"actual": cap + 5, "maximum": cap}))
        assert good.returncode == 0, good.stderr
        for bad in ({"actual": cap + 5, "maximum": 8 * GIB}, {"actual": cap, "maximum": cap}, {"actual": cap + 6, "maximum": cap}):
            result = verify(root, v12_report(root, **over, abort=bad))
            assert result.returncode != 0 and "MEMORY_BUDGET_EXCEEDED_DURING_APPLY" in result.stderr
        passed = verify(root, v12_report(root, **{**over, "status": "passed"}, abort={"actual": cap + 5, "maximum": cap}))
        assert passed.returncode != 0


def test_live_abort_and_restart_are_wired():
    text = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    assert "DocumentLifecycleCore.HardCapExceeded(" in text
    assert "DocumentLifecycleCore.MemoryRestartRequired(" in text
    assert "DocumentLifecycleCore.MemoryRestartArmed(endPrivateMemory, _budget.HardCapBytes)" in text
    assert "if (memoryRestartArmed)" in text  # only > K arms the sticky refusal
    assert "InsufficientMemoryException" in text  # BCL type: crosses the host/worker load-context boundary
    for token in ('"memory_restart_required"', '"memory_restart_armed"', '"end_private_memory_bytes"', '"MEMORY_RESTART_REQUIRED"', "DocumentLifecycleCore.HardCapAbortCode"):
        assert token in text
    core = (ROOT / "native/managed-plugin/src/Etch.ProviderData/DocumentLifecycleCore.cs").read_text(encoding="utf-8")
    assert 'HardCapAbortCode = "MEMORY_BUDGET_EXCEEDED_DURING_APPLY"' in core
    worker = (ROOT / "native/managed-plugin/src/Etch.Worker/WorkerAutomationModule.cs").read_text(encoding="utf-8")
    host = (PLUGIN / "AutomationModule.cs").read_text(encoding="utf-8")
    for module in (worker, host):
        assert "internal static void MemoryBoundary()" in module
        assert "catch (InsufficientMemoryException" in module and "507" in module
    swap = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    assert swap.count("AutomationModule.MemoryBoundary();") >= 4
    # Every boundary sits after the B lease and before the sheet readback that ends the mutating passes.
    first = swap.index("AutomationModule.MemoryBoundary();")
    assert swap.index("AutomationModule.LeaseDocumentPaths([projectPath]);") < first
    assert 'api.Code == "MEMORY_BUDGET_EXCEEDED_DURING_APPLY"' in swap
    errors = (ROOT / "src/etch_for_altium/etch_errors.py").read_text(encoding="utf-8")
    codes = (ROOT / "docs/ERROR-CODES.md").read_text(encoding="utf-8")
    for registry in (errors, codes):
        assert "MEMORY_BUDGET_EXCEEDED_DURING_APPLY" in registry and "MEMORY_RESTART_REQUIRED" in registry

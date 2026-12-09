"""PS-MEM-PEAK3: the pin-swap apply records private/managed MB per native phase in journal.memory_steps WITHOUT
forcing a collection, and a lifecycle report that Verify rejects (e.g. the memory ceiling) stays on the job and is
visible in every view `etch job` can return (live full, live compact once terminal, archived journal)."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def apply_body():
    text = (PLUGIN / "AnnotationSwapActions.cs").read_text(encoding="utf-8")
    start = text.index("var initial = Context(client")
    end = text.index("var sheetReadback = SheetReadback(", start)
    return text, text[start:end]


def test_apply_records_memory_steps_in_order():
    _, body = apply_body()
    steps = re.findall(r'RecordMemoryStep\(memorySteps, "([a-z0-9-]+)"', body)
    assert steps == [
        "after-initial-compile",
        "before-metadata-reopen",
        "after-metadata-compile",
        "before-reopen",
        "after-reopen-compile",
        "after-native-sync",
        "after-final-compile",
        "before-sheet-readback",
    ]
    assert 'journal["memory_steps"] = memorySteps;' in body
    assert "CollectBetweenNativePasses" not in body


def test_memory_step_recorder_never_forces_a_collection():
    text, _ = apply_body()
    start = text.index("private static void RecordMemoryStep(")
    helper = text[start:text.index("\n    }\n", start)]
    assert "GC.Collect(" not in helper and "WaitForPendingFinalizers" not in helper
    assert "GC.GetTotalMemory(false)" in helper
    for field in ("step", "utc", "private_mb", "managed_mb"):
        assert f'"{field}"' in helper
    assert "GC.Collect(" not in text


def test_rejected_lifecycle_report_reaches_job_payload():
    text = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")
    block = text[text.index("try { DocumentLifecycleCore.Stamp(report); }"):]
    block = block[:block.index("throw;") + len("throw;")]
    assert "catch (InvalidDataException)" in block
    assert "_job.LifecycleReport = report;" in block


def _block(text, marker):
    start = text.index(marker)
    return text[start:text.index("};", start)]


def test_lifecycle_report_visible_in_compact_view_once_terminal():
    text = (PLUGIN / "ManagedHttpHost.cs").read_text(encoding="utf-8")
    compact = _block(text, "private static object CompactJob(ManagedJob job)")
    assert "IsTerminal(job.Status) ? job.LifecycleReport : null" in compact
    assert "job.LifecycleReport" in _block(text, "private static object PublicJob(ManagedJob job)")


def test_lifecycle_report_visible_in_archived_job_view():
    text = (PLUGIN / "JobRecovery.cs").read_text(encoding="utf-8")
    view = _block(text, "internal static object PublicJob(string id)")
    assert 'Optional("lifecycle_report")' in view
    assert 'lifecycle_report = job.LifecycleReport' in text


def test_memory_step_records_gc_generations_and_held_structures():
    """PS-MEM-PEAK4: no heap-dump tool may be added, so each step names the holder from in-process numbers: per-generation
    sizes (gen0/gen1/gen2/LOH/POH, fragmentation) of the last GC, gen2 count, the size of etch's own long-lived
    structures, and whether each context etch dropped is still alive."""
    text, body = apply_body()
    start = text.index("private static void RecordMemoryStep(")
    helper = text[start:text.index("\n    }\n", start)]
    assert "GC.GetGCMemoryInfo(" in helper and ".GenerationInfo" in helper
    for field in ("gen2_collections", "heap_size_mb", "fragmented_mb", "size_after_mb", "fragmentation_after_mb", "held"):
        assert f'"{field}"' in helper
    for gen in ("gen0", "gen1", "gen2", "loh", "poh"):
        assert f'"{gen}"' in helper
    held = text[text.index("private static JsonObject HeldMemory("):]
    held = held[:held.index("\n    }\n")]
    for field in ("pre_apply_sheets", "pre_apply_sheet_objects", "etch_compile_dirty_sheets", "_alive"):
        assert field in held
    assert "GC.Collect(" not in held
    for probe in ("initial_context", "initial_flattened_rcw", "reopen_context", "final_context"):
        assert f'"{probe}"' in body
    assert len(re.findall(r'RecordMemoryStep\(memorySteps, "[a-z0-9-]+", Held\(\)\)', body)) == 8

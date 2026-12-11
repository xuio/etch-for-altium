"""BATCH-FIX23 (F22/F28): a PCB-family document shown in a job is closed only after an idle pump.

BATCH-FIX18D: ADVPCB faults when a PcbDoc/MbaDoc/PcbLib that was shown (ShowDocument/Focus builds the view) is
closed in the same main-thread pass before Altium had an idle turn. (a) pcb.maintenance.run shows the document
only for gloss; (b) ForegroundLease.ShowDocument records shown PCB-family documents and pumps until idle, and
ForegroundLease.CloseDocument pumps before closing such a document and retries the close once; (c) the
lifecycle finish (DocumentLifecycle) closes through the same wrapper."""
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
LEASE = (PLUGIN / "ForegroundLease.cs").read_text(encoding="utf-8")
SHOWS = re.compile(r"ForegroundLease\.ShowDocument\(|WorkspaceActions\.ShowDocument\(|OpenShownDocument\(")


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth, index = 0, text.index("{", start)
    for position in range(index, len(text)):
        depth += {"{": 1, "}": -1}.get(text[position], 0)
        if depth == 0:
            return text[start:position + 1]
    raise AssertionError(signature)


def test_show_records_pcb_family_and_pumps_after_the_native_show():
    show = _body(LEASE, "internal static void ShowDocument(")
    assert show.index("IClientHelper.ShowDocument(client, document);") < show.index("_shownPcbFamily.Add(") < show.index("PumpUntilIdle();")
    assert all(extension in LEASE for extension in ('".PcbDoc"', '".MbaDoc"', '".PcbLib"'))


def test_close_of_a_shown_document_pumps_first_and_retries_once():
    close = _body(LEASE, "internal static void CloseDocument(")
    direct = close.index("IClientHelper.CloseDocument(client, document);")
    assert close.index("!_shownPcbFamily.Contains(path)") < direct  # other documents close directly
    shown = close[close.index('Prof.Span("document.close_shown")'):]
    assert shown.index("PumpUntilIdle();") < shown.index("IClientHelper.CloseDocument(client, document);")
    retry = shown[shown.index("catch (Exception first)"):]
    assert retry.index("PumpUntilIdle();") < retry.index("IClientHelper.GetDocumentByPath(client, path)") < retry.index("IClientHelper.CloseDocument(client, still);")
    assert shown.count("IClientHelper.CloseDocument(") == 2  # one close plus exactly one retry


def test_pump_is_bounded_and_the_job_end_forgets_shown_documents():
    pump = _body(LEASE, "internal static void PumpUntilIdle(")
    assert "DateTime.UtcNow < until" in pump and "GetQueueStatus(" in pump and "DoEvents()" in pump
    release = _body(LEASE, "internal static void Release(")
    assert release.index("_shownPcbFamily.Clear();") < release.index("if (mutex is null)")


def test_native_show_happens_only_inside_the_lease():
    for path in PLUGIN.glob("*.cs"):
        if path.name != "ForegroundLease.cs":
            assert "IClientHelper.ShowDocument(" not in path.read_text(encoding="utf-8"), path.name


def test_every_file_that_shows_a_document_closes_through_the_lease():
    showing = [path for path in sorted(PLUGIN.glob("*.cs")) if path.name != "ForegroundLease.cs" and SHOWS.search(path.read_text(encoding="utf-8"))]
    assert len(showing) > 20
    for path in showing + [PLUGIN / "DocumentLifecycle.cs", PLUGIN / "PcbTopologyActions.cs"]:
        assert "IClientHelper.CloseDocument(" not in path.read_text(encoding="utf-8"), path.name


def test_maintenance_shows_the_document_only_for_gloss():
    source = (PLUGIN / "PcbAdvancedActions.cs").read_text(encoding="utf-8")
    opening = source[source.index('JobProgress.Phase("Opening the PcbDoc");'):source.index("var server = PCB.GlobalVars.PCBServer")]
    gate = opening.index('if (operation == "gloss-selected")')
    assert gate < opening.index("ForegroundLease.ShowDocument(client, document);") and gate < opening.index("document.Focus();")
    assert opening.count("ForegroundLease.ShowDocument(") == 1


LIFECYCLE = (PLUGIN / "DocumentLifecycle.cs").read_text(encoding="utf-8")


def test_f37_a_close_that_throws_but_leaves_the_document_closed_is_recorded_not_raised():
    close = _body(LEASE, "internal static void CloseDocument(")
    shown = close[close.index('Prof.Span("document.close_shown")'):]
    first = shown[shown.index("catch (Exception first)"):]
    # first close threw, the document is gone after the pump: an incident, no retry, no throw
    assert first.index("PumpUntilIdle();") < first.index("IClientHelper.GetDocumentByPath(client, path)") < first.index('RecordCloseIncident(path, "first-close-threw", first')
    # the retry threw: re-check; it propagates only while the document is still open
    retry = first[first.index("catch (Exception second)"):]
    assert retry.index("IClientHelper.GetDocumentByPath(client, path) is not null") < retry.index("throw;")
    assert 'RecordCloseIncident(path, "retry-threw-closed", first, second)' in retry
    assert 'RecordCloseIncident(path, "first-close-threw-retried", first' in first


def test_f37_a_direct_close_that_throws_but_closes_is_an_incident():
    close = _body(LEASE, "internal static void CloseDocument(")
    direct = close[:close.index('Prof.Span("document.close_shown")')]
    assert "catch (Exception error)" in direct
    assert direct.index("IClientHelper.GetDocumentByPath(client, path) is not null") < direct.index("throw;")
    assert 'RecordCloseIncident(path, "direct-close-threw", error' in direct


def test_f37_incidents_are_per_job_and_carry_the_hresult():
    record = _body(LEASE, "private static void RecordCloseIncident(")
    assert "HResult" in record and '"x8"' in record
    release = _body(LEASE, "internal static void Release(")
    assert "_closeIncidents.Clear();" in release
    assert "internal static CloseIncident[] DrainCloseIncidents()" in LEASE


def test_f37_lifecycle_books_close_incidents_as_an_advisory_finding_and_a_warning():
    finish = _body(LIFECYCLE, "internal void Finish(")
    drain = finish.index("ForegroundLease.DrainCloseIncidents()")
    assert drain < finish.index("var failed = ")
    assert '"DOCUMENT_CLOSE_THREW"' in finish
    advisory = finish[finish.index("var failed = "):]
    advisory = advisory[:advisory.index(";")]
    assert '"DOCUMENT_CLOSE_THREW"' in advisory  # recorded, never fails the job by itself
    assert "_job.Warnings" in finish[drain:] and "DOCUMENT_CLOSE_THREW" in finish[drain:]
    assert '"close_incident_count"' in finish
    schema = (ROOT / "schemas/document-lifecycle-report.schema.json").read_text(encoding="utf-8")
    assert '"close_incident_count"' in schema  # the report's actual block is closed (additionalProperties false)

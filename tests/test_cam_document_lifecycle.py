"""CAM verification replies survive the document lifecycle check.

cam.verify.inspect, cam.verify.capture and cam.verify.dialog_probe open the CAM input (a Gerber or drill file) in
CAMtastic. Their only document param is ``path`` and Gerber/drill extensions are not lifecycle document kinds, so the
snapshot never declared the file: live on 26.12 (O06-CENSUS-LIVE1, CAM-ABI-LIVE1) the reconciler closed the GTL as
``unexpected-closed`` and replaced every reply with DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED /
UNEXPECTED_DOCUMENT_OPENED. OpenFresh (the only CAM open site) now leases the path before opening it, so the document
is job-owned and is closed as ``job-owned-closed`` without a finding."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/CamVerificationActions.cs"
KEYS = ROOT / "native/managed-plugin/src/Etch.ProviderData/DeclaredPathKeys.cs"


def _body(text: str, start: str) -> str:
    body = text[text.index(start):]
    return body[:body.index("\n    }\n") + 6]


def test_gerber_inputs_are_not_declared_by_params_so_the_action_must_lease_them():
    keys = KEYS.read_text(encoding="utf-8")
    exts = keys[keys.index("LifecycleDocumentExtensions ="):]
    exts = exts[:exts.index("];")]
    for ext in (".gtl", ".gbl", ".gko", ".drl", ".txt"):
        assert f'"{ext}"' not in exts


def test_open_fresh_leases_the_cam_document_before_opening_it():
    body = _body(SOURCE.read_text(encoding="utf-8"), "private static IServerDocument OpenFresh(")
    lease = body.index("AutomationModule.LeaseDocumentPaths([path]);")
    assert lease < body.index('IClientHelper.OpenDocument(client, "CAMtastic", path)')


def test_every_cam_action_opens_only_through_open_fresh():
    text = SOURCE.read_text(encoding="utf-8")
    assert len(re.findall(r"IClientHelper\.Open\w*Document\(", text)) == 1
    core = _body(text, "private static object InspectCore(")
    assert core.index("RequiredPath(parameters)") < core.index("OpenFresh(client, path)")
    for start in ("internal static object Inspect(", "internal static object Capture("):
        assert "InspectCore(client, parameters)" in _body(text, start)
    probe = _body(text, "internal static object ProbeDialog(")
    assert probe.index("RequiredPath(parameters)") < probe.index("OpenFresh(client, path)")

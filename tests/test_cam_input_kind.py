"""CAM verification refuses an Altium design document before opening it.

A PcbDoc passed to cam.verify.dialog_probe was opened as a CAM file and the dialog wait then blocked the host queue for
minutes without a way to cancel. RequiredPath (shared by cam.verify.inspect/capture/dialog_probe) now refuses design
document extensions with CAM_INPUT_KIND_UNSUPPORTED before any document is opened."""
from __future__ import annotations

from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/CamVerificationActions.cs"


def test_required_path_refuses_design_documents_before_open():
    text = SOURCE.read_text(encoding="utf-8")
    body = text[text.index("private static string RequiredPath("):text.index("private static readonly string[] NotCamExtensions")]
    refuse = body.index('"CAM_INPUT_KIND_UNSUPPORTED"')
    assert refuse < body.index('"FILE_NOT_FOUND"')
    lst = text[text.index("NotCamExtensions ="):]
    lst = lst[:lst.index("];")]
    for ext in (".PcbDoc", ".SchDoc", ".PrjPcb", ".PcbLib", ".SchLib", ".OutJob", ".PcbDwf"):
        assert f'"{ext}"' in lst


def test_every_cam_action_resolves_its_path_before_opening():
    text = SOURCE.read_text(encoding="utf-8")
    for start in ("internal static object ProbeDialog(",):
        body = text[text.index(start):]
        assert body.index("RequiredPath(parameters)") < body.index("OpenFresh(client, path)")


def _plugin_not_cam_extensions() -> set[str]:
    import re
    text = SOURCE.read_text(encoding="utf-8")
    lst = text[text.index("NotCamExtensions ="):]
    return set(re.findall(r'"(\.[A-Za-z]+)"', lst[:lst.index("];")]))


def test_client_refuses_design_document_before_queueing(monkeypatch):
    """CAM-PROBE-WRONG-TYPE: the client refuses a design document with the plugin's code and never POSTs a job,
    so nothing is queued on the host."""
    import pytest
    from etch_for_altium import managed_bridge
    from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError

    requests: list = []
    monkeypatch.setattr(ManagedBridge, "_request", lambda self, *a, **k: requests.append(a) or {"id": "j"})
    bridge = ManagedBridge("http://127.0.0.1:8766", "x" * 32)
    for action in ("cam.verify.dialog_probe", "cam.verify.inspect", "cam.verify.capture"):
        with pytest.raises(ManagedBridgeError) as caught:
            bridge.submit(action, {"path": r"C:\w\board.pcbdoc"})
        error = caught.value.payload["error"]
        assert error["code"] == "CAM_INPUT_KIND_UNSUPPORTED" and caught.value.status == 409
        assert "no job submitted" in error["message"]
    assert requests == []
    # A CAM file and other actions still go through.
    bridge.submit("cam.verify.dialog_probe", {"path": r"C:\w\board.GTL"})
    bridge.submit("pcb.export", {"path": r"C:\w\board.PcbDoc"})
    assert len(requests) == 2
    # One list: the client mirrors the plugin's refusal set.
    assert {e.lower() for e in managed_bridge.NOT_CAM_EXTENSIONS} == {e.lower() for e in _plugin_not_cam_extensions()}

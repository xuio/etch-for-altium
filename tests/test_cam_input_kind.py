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

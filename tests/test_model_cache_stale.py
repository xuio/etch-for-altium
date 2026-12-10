"""MODEL-CACHE-STALE: the slot manifest must not hide model assets whose host folder was deleted.

The manifest remembered every staged model, so after the host scratch folder was removed a second run
skipped them all, uploaded nothing, and the host action failed MODEL_NOT_FOUND."""
from __future__ import annotations

import pytest

from etch_for_altium import etch_daily
from test_artifact_batch import FakeHost, NoBatchHost, _stager

DIRECTORY = "C:\\Etch\\work\\scratch\\models"


def _bundle(tmp_path):
    root = tmp_path / "assets"
    (root / "models").mkdir(parents=True)
    (root / "models" / "a.step").write_bytes(b"step-a")
    (root / "models" / "b.step").write_bytes(b"step-b")
    return {"assets": [{"path": "models/a.step"}, {"path": "models/b.step"}]}, root


@pytest.mark.parametrize("host_class", [FakeHost, NoBatchHost])
def test_trusted_models_are_uploaded_again_after_their_host_folder_was_deleted(tmp_path, host_class):
    bundle, root = _bundle(tmp_path)
    host = host_class()
    first = etch_daily.stage_assets(_stager(host, tmp_path), bundle, root, DIRECTORY)
    assert first["assets_uploaded"] == 2 and len(host.files) == 2
    host.files.clear()                       # the scratch folder on the host is deleted
    second = etch_daily.stage_assets(_stager(host, tmp_path), bundle, root, DIRECTORY)
    assert second["assets_uploaded"] == 2
    assert sorted(host.files) == [DIRECTORY + "\\models\\a.step", DIRECTORY + "\\models\\b.step"]


def test_trusted_models_still_on_the_host_cost_one_batch_probe_and_no_upload(tmp_path):
    bundle, root = _bundle(tmp_path)
    host = FakeHost()
    etch_daily.stage_assets(_stager(host, tmp_path), bundle, root, DIRECTORY)
    host.requests.clear()
    again = etch_daily.stage_assets(_stager(host, tmp_path), bundle, root, DIRECTORY)
    assert again["assets_uploaded"] == 0 and host.requests == ["batch/hashes"]

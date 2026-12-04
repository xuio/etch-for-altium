from pathlib import Path

import pytest

from etch_for_altium.git_state_backend import GitStateBackend,StateConflict


def test_git_state_backend_explicit_commit_and_head_cas(tmp_path):
    backend=GitStateBackend(tmp_path);head=backend.initialize();state=tmp_path/"state.json";state.write_text('{"serial":0}\n');unrelated=tmp_path/"unrelated.json";unrelated.write_text("{}\n")
    first=backend.commit([state],expected_head=head,message="state 0")
    assert first["status"]=="committed" and first["after_head"] and first["atomic_compare_and_swap"]
    assert "unrelated.json" not in backend._run("ls-tree","-r","--name-only",first["after_head"]).stdout
    unchanged=backend.commit([state],expected_head=first["after_head"],message="no change")
    assert unchanged["status"]=="unchanged" and unchanged["after_head"]==first["after_head"]
    state.write_text('{"serial":1}\n')
    with pytest.raises(StateConflict):backend.commit([state],expected_head=head,message="stale writer")


def test_git_state_backend_rejects_artifacts_outside_root(tmp_path):
    backend=GitStateBackend(tmp_path/"state");backend.initialize();outside=tmp_path/"outside.json";outside.write_text("{}")
    with pytest.raises(ValueError,match="outside backend"):backend.commit([outside],expected_head=None,message="bad")


def test_git_state_backend_rejects_git_internal_artifact(tmp_path):
    backend=GitStateBackend(tmp_path);backend.initialize();config=tmp_path/".git"/"config"
    with pytest.raises(ValueError,match="Git internals"):backend.commit([config],expected_head=None,message="bad")

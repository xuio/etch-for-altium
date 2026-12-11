"""etch export: partial results when a scope fails, and what the export cache may store."""
from __future__ import annotations

import json
from pathlib import Path

from etch_for_altium import etch_daily, etch_ops

SAMPLE = Path(__file__).parent / "fixtures" / "design-state-sample.json"


class _Bridge:
    def __init__(self, result: dict, build: str | None = "w1"):
        self.result, self.calls, self.build, self.modules = result, 0, build, "sha256:aa"

    def health(self):
        return {"status": "ok", "worker": {"sha256": self.build}}

    def call(self, action, params):
        if action == "system.upgrade_gate.status":         # the Altium build the export cache keys on
            return {"result": {"daily": {"native_modules_sha256": self.modules}}} if self.modules else {"result": {}}
        self.calls += 1
        return {"result": self.result}


def _stager(tmp_path):
    settings = etch_daily.load_settings({"ETCH_CONFIG": str(tmp_path / "none.json"), "ETCH_STATE_DIR": str(tmp_path / "state")})
    return etch_daily.Stager(_Bridge({}), settings, log=lambda line: None)


def _partial() -> dict:
    result = json.loads(SAMPLE.read_text())
    result["partial"] = True
    result["failed_scopes"] = [{"scope": "rules-classes-xsignals", "path": "C:\\w\\b.PcbDoc",
                                "code": "ALTIUM_OPERATION_FAILED", "message": "Interface not supported"}]
    return result


def test_a_partial_export_keeps_the_scopes_that_worked_and_warns_per_failed_scope(tmp_path):
    bridge = _Bridge(_partial())
    document = etch_ops.export(bridge, _stager(tmp_path), "C:\\w\\Board.PrjPcb")
    assert document["partial"] is True and document["components"]
    assert document["failed_scopes"][0]["scope"] == "rules-classes-xsignals"
    assert etch_ops.partial_warnings(document) == [
        "WARNING: export scope rules-classes-xsignals failed on C:\\w\\b.PcbDoc: ALTIUM_OPERATION_FAILED: Interface not supported"]


def test_a_complete_export_is_not_marked_partial(tmp_path):
    document = etch_ops.export(_Bridge(json.loads(SAMPLE.read_text())), _stager(tmp_path), "C:\\w\\Board.PrjPcb")
    assert "partial" not in document and etch_ops.partial_warnings(document) == []


def _local_project(tmp_path, monkeypatch):
    folder = tmp_path / "board"
    folder.mkdir()
    (folder / "Board.PrjPcb").write_text("[Design]\n")
    (folder / "Board.SchDoc").write_bytes(b"s")
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project, **_: ("C:\\w\\Board.PrjPcb", "C:\\w", folder))
    return str(folder / "Board.PrjPcb")


def test_the_cache_serves_a_complete_export_of_the_same_host_build_only(tmp_path, monkeypatch):
    project, stager = _local_project(tmp_path, monkeypatch), _stager(tmp_path)
    bridge = _Bridge(json.loads(SAMPLE.read_text()))
    etch_ops.export(bridge, stager, project)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 1                                  # second export from the cache
    bridge.build = "w2"                                       # host plugin rebuilt: cache miss
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 2
    monkeypatch.setattr(etch_daily, "STAGING_LAYOUT_VERSION", etch_daily.STAGING_LAYOUT_VERSION + 1)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 3
    bridge.build = None                                       # no build id reported: never cached
    etch_ops.export(bridge, stager, project)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 5


def test_partial_and_empty_exports_are_never_cached(tmp_path, monkeypatch):
    project, stager = _local_project(tmp_path, monkeypatch), _stager(tmp_path)
    partial = _Bridge(_partial())
    etch_ops.export(partial, stager, project)
    etch_ops.export(partial, stager, project)
    assert partial.calls == 2
    empty_state = json.loads(SAMPLE.read_text())
    empty = _Bridge(empty_state)
    monkeypatch.setattr(etch_ops.etch_design, "normalize", lambda result: {"components": [], "nets": []})
    etch_ops.export(empty, stager, project)
    etch_ops.export(empty, stager, project)
    assert empty.calls == 2 and not list((stager.settings.state_dir / "exports").glob("*.json"))


def test_the_unreachable_host_hint_names_the_listener_allowlist(monkeypatch):
    monkeypatch.setenv("ETCH_MODE", "remote")   # the hint is the remote-mode one
    hint = etch_daily.connection_hint("https://host:8766/")
    assert "etch setup --allow-remote" in hint and "listener allowlist" in hint and "`etch doctor`" in hint


def test_output_package_refuses_to_add_an_outjob_without_allow_project_changes(tmp_path):
    import pytest
    folder = tmp_path / "board"
    folder.mkdir()
    project = folder / "Board.PrjPcb"
    project.write_text("[Design]\n")
    before = sorted(path.name for path in folder.iterdir())
    with pytest.raises(ValueError, match="--allow-project-changes"):
        etch_ops.output_package(_Bridge({}), _stager(tmp_path), str(project), "fab", destination=tmp_path / "out",
                                log=lambda line: None)
    assert sorted(path.name for path in folder.iterdir()) == before and project.read_text() == "[Design]\n"



class _VersionBridge:
    def __init__(self, actions, sha="w1"):
        self.actions, self.sha, self.capability_calls = actions, sha, 0
        self.process_id, self.generation = 4242, 1

    def health(self):
        return {"status": "ok", "process_id": self.process_id,
                "worker": {"sha256": self.sha, "version": "1.2.3", "generation": self.generation}}

    def capabilities(self):
        self.capability_calls += 1
        return {"actions": [name if isinstance(name, dict) else {"action": name} for name in self.actions]}


def _client_actions():
    return sorted(entry["action"] for entry in json.loads((etch_ops.TOOL_ROOT / "generated/actions.json").read_text())["actions"])


def test_version_check_names_both_versions_and_the_fix(tmp_path):
    actions = _client_actions()
    assert etch_ops.version_check(_VersionBridge(actions))["status"] == "match"
    older_host = etch_ops.version_check(_VersionBridge(actions[1:]))
    assert older_host["status"] == "host-older" and "`etch setup`" in older_host["hint"]
    assert "client catalogue" in older_host["detail"] and "host catalogue" in older_host["detail"] and "1.2.3" in older_host["detail"]
    older_client = etch_ops.version_check(_VersionBridge([*actions, "zz.new.action"]))
    assert older_client["status"] == "client-older" and "matches the host plugin" in older_client["hint"]
    assert etch_ops.version_check(_VersionBridge([*actions[1:], "zz.new"]))["status"] == "diverged"


def test_version_check_reports_state_drift_not_just_names():
    rows = json.loads((etch_ops.TOOL_ROOT / "generated/actions.json").read_text())["actions"]
    host = [{"action": row["action"], "maturity": row["maturity"]} for row in rows]
    assert etch_ops.version_check(_VersionBridge(host))["status"] == "match"
    host[0] = {**host[0], "maturity": "unavailable-altium-incompatible"}
    drift = etch_ops.version_check(_VersionBridge(host))
    assert drift["status"] == "state-drift" and drift["state_drift"] == [
        {"action": rows[0]["action"], "host": "unavailable-altium-incompatible", "client": rows[0]["maturity"]}]
    assert rows[0]["action"] in drift["hint"] and "etch actions --live" in drift["hint"]


def test_version_warning_is_one_line_and_cached_per_host_build(tmp_path):
    bridge = _VersionBridge(_client_actions()[1:])
    line = etch_ops.version_warning(bridge, tmp_path)
    assert line.startswith("etch: WARNING: version mismatch:") and "\n" not in line
    assert bridge.capability_calls == 1
    bridge.actions, bridge.sha = _client_actions(), "w2"
    assert etch_ops.version_warning(bridge, tmp_path) is None and bridge.capability_calls == 2


def test_version_warning_cache_hit_in_the_same_host_process_makes_no_capabilities_call(tmp_path):
    bridge = _VersionBridge(_client_actions()[1:])
    line = etch_ops.version_warning(bridge, tmp_path)
    assert line and bridge.capability_calls == 1
    # Every ordinary CLI command runs this check: a hit (same worker sha, client names, process, generation)
    # must not fetch GET /v1/capabilities again.
    for _ in range(3):
        assert etch_ops.version_warning(bridge, tmp_path) == line
    assert bridge.capability_calls == 1


def test_version_warning_rechecks_host_states_in_a_new_process_or_worker_generation(tmp_path):
    rows = json.loads((etch_ops.TOOL_ROOT / "generated/actions.json").read_text())["actions"]
    bridge = _VersionBridge([{"action": row["action"], "maturity": row["maturity"]} for row in rows])
    assert etch_ops.version_warning(bridge, tmp_path) is None
    assert bridge.capability_calls == 1
    # Same worker sha, same names; a new Altium process (e.g. after an Altium update) serves one action in
    # another state: one capabilities call, and the warning is back.
    bridge.actions = [{**bridge.actions[0], "maturity": "unavailable-altium-incompatible"}, *bridge.actions[1:]]
    bridge.process_id = 4343
    line = etch_ops.version_warning(bridge, tmp_path)
    assert line and line.startswith("etch: WARNING: version mismatch:") and rows[0]["action"] in line
    assert bridge.capability_calls == 2
    assert etch_ops.version_warning(bridge, tmp_path) == line and bridge.capability_calls == 2
    # A new worker generation in the same process (hot reload) re-checks too; the state is back -> no warning.
    bridge.actions = [{"action": row["action"], "maturity": row["maturity"]} for row in rows]
    bridge.generation = 2
    assert etch_ops.version_warning(bridge, tmp_path) is None and bridge.capability_calls == 3
    assert etch_ops.version_warning(bridge, tmp_path) is None and bridge.capability_calls == 3


# ---------------------------------------------------------------- sessionA3 review fixes

def test_binding_an_unbound_medium_is_refused_without_allow_project_changes(tmp_path, monkeypatch):
    import pytest
    from etch_for_altium.managed_bridge import ManagedBridgeError
    folder = tmp_path / "board"
    folder.mkdir()
    project = folder / "Board.PrjPcb"
    project.write_text("[Design]\n")
    (folder / "Board-Fabrication.OutJob").write_text("[OutputJobFile]\n")

    def outputs(*args, **kwargs):
        raise ManagedBridgeError(422, {"error": {"code": "OUTJOB_PROJECT_BINDING_MISMATCH"}})

    monkeypatch.setattr(etch_ops, "outputs", outputs)
    pulled = []
    monkeypatch.setattr(etch_daily, "pull_project", lambda stager, path: pulled.append(path))
    bridge = _Bridge({})
    with pytest.raises(ValueError, match="--allow-project-changes"):
        etch_ops.output_package(bridge, _stager(tmp_path), str(project), "fab", destination=tmp_path / "out",
                                log=lambda line: None)
    assert bridge.calls == 0 and pulled == []                 # no outjob.attach/apply, nothing pulled back
    assert (folder / "Board-Fabrication.OutJob").read_text() == "[OutputJobFile]\n"


def _diff_with(monkeypatch, tmp_path, before: dict, after: dict, **kwargs):
    documents = iter([before, after])
    monkeypatch.setattr(etch_ops, "export", lambda bridge, stager, project: next(documents))
    monkeypatch.setattr(etch_ops.etch_design, "checkout", lambda local, revision, root: local)
    return etch_ops.diff(_Bridge({}), _stager(tmp_path), str(tmp_path / "Board.PrjPcb"), **kwargs)


def test_diff_refuses_a_partial_export_and_names_the_failed_scope(tmp_path, monkeypatch):
    import pytest
    complete = etch_ops.etch_design.normalize(json.loads(SAMPLE.read_text()))
    partial = {**complete, "partial": True, "failed_scopes": _partial()["failed_scopes"]}
    with pytest.raises(etch_ops.PartialExportError, match="working tree export is partial.*rules-classes-xsignals.*--allow-partial"):
        _diff_with(monkeypatch, tmp_path, complete, partial)
    changes = _diff_with(monkeypatch, tmp_path, complete, partial, allow_partial=True)
    assert changes["partial"] is True and changes["failed_scopes"]["after"][0]["scope"] == "rules-classes-xsignals"
    assert etch_ops.diff_partial_warnings(changes) == [
        "after: WARNING: export scope rules-classes-xsignals failed on C:\\w\\b.PcbDoc: ALTIUM_OPERATION_FAILED: Interface not supported"]
    assert "partial" not in _diff_with(monkeypatch, tmp_path, complete, complete)


def test_mcp_export_sections_keep_partial_and_failed_scopes(tmp_path, monkeypatch):
    from etch_for_altium import mcp_server
    document = {"schema": "s", "version": "v", "content_sha256": "c", "components": {"R1": {}}, "nets": {},
                "partial": True, "failed_scopes": [{"scope": "rules-classes-xsignals"}]}
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(etch_ops, "export", lambda bridge, stager, project: document)
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: None)
    value = mcp_server._daily_export(None, {"project": "C:\\w\\Board.PrjPcb", "sections": ["components"]}, lambda line: None)
    assert value["partial"] is True and value["failed_scopes"] and "nets" not in value


def test_mcp_sync_and_outputs_pass_allow_project_changes_default_false(monkeypatch):
    from etch_for_altium import mcp_server
    seen = []
    monkeypatch.setattr(etch_ops, "require_resolvable", lambda project: None)
    monkeypatch.setattr(mcp_server, "_stager", lambda bridge, log: None)
    monkeypatch.setattr(etch_ops, "sync", lambda *a, **k: seen.append(("sync", k["allow_project_changes"])) or {"passed": True})
    monkeypatch.setattr(etch_ops, "output_package",
                        lambda *a, **k: seen.append(("outputs", k["allow_project_changes"])) or {"passed": True})
    for allow in (None, True):
        arguments = {"project": "/x/Board.PrjPcb", "package": "fab", "outputs": "fab"}
        if allow:
            arguments["allow_project_changes"] = True
        mcp_server._daily_sync(None, arguments, lambda line: None)
        mcp_server._daily_outputs(None, arguments, lambda line: None)
    assert seen == [("sync", False), ("outputs", False), ("sync", True), ("outputs", True)]
    schemas = {tool["name"]: tool["inputSchema"]["properties"] for tool in mcp_server.TOOLS if tool["name"] in ("etch_sync", "etch_outputs")}
    assert all(props["allow_project_changes"]["default"] is False for props in schemas.values()) and len(schemas) == 2


def test_the_export_cache_key_covers_library_files_and_skips_missing_libraries(tmp_path, monkeypatch):
    project, stager = _local_project(tmp_path, monkeypatch), _stager(tmp_path)
    folder = Path(project).parent
    Path(project).write_text("[Design]\n[Document1]\nDocumentPath=Lib\\Board.SchLib\n")
    (folder / "Lib").mkdir()
    (folder / "Lib" / "Board.SchLib").write_bytes(b"v1")
    bridge = _Bridge(json.loads(SAMPLE.read_text()))
    etch_ops.export(bridge, stager, project)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 1
    (folder / "Lib" / "Board.SchLib").write_bytes(b"v2")      # library edit: cache miss
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 2
    (folder / "Lib" / "Board.SchLib").unlink()                # missing library: never cached
    etch_ops.export(bridge, stager, project)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 4 and etch_ops._project_content_key(Path(project), "w1") is None


def test_a_nested_backup_project_does_not_split_the_staged_project_slot(tmp_path):
    folder = tmp_path / "Board"
    (folder / "Backup").mkdir(parents=True)
    (folder / "Board.PrjPcb").write_text("[Design]\n")
    (folder / "Backup" / "Board-old.PrjPcb").write_text("[Design]\n")
    (folder / "Backup" / "Sheet.SchDoc").write_bytes(b"s")
    settings = _stager(tmp_path).settings
    assert etch_daily.project_anchor(folder / "Backup") == folder.resolve() or etch_daily.project_anchor(folder / "Backup") == folder
    project_slot = etch_daily.slot_path(settings, folder / "Board.PrjPcb")
    sheet_slot = etch_daily.slot_path(settings, folder / "Backup" / "Sheet.SchDoc")
    assert sheet_slot.rsplit("\\", 2)[0] == project_slot.rsplit("\\", 1)[0] and sheet_slot.endswith("\\Backup\\Sheet.SchDoc")


def test_design_state_fails_instead_of_an_empty_partial_and_diff_refuses_partial_inputs():
    source = (Path(__file__).parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin"
              / "DesignStateActions.cs").read_text()
    assert "if (failedScopes.Count > 0 && values.Count == 0)" in source
    assert 'RequireComplete(beforeRoot, "before_path");' in source and 'RequireComplete(afterRoot, "after_path");' in source
    assert '"DESIGN_STATE_PARTIAL"' in source


def test_b3_cache_key_includes_design_file_hashes(tmp_path, monkeypatch):
    """Recheck B3: an edited SchDoc (same name, same size) misses the export cache; an untouched one hits."""
    project, stager = _local_project(tmp_path, monkeypatch), _stager(tmp_path)
    bridge = _Bridge(json.loads(SAMPLE.read_text()))
    etch_ops.export(bridge, stager, project)
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 1
    key = etch_ops._project_content_key(Path(project), "w1", "sha256:aa")
    (Path(project).parent / "Board.SchDoc").write_bytes(b"t")             # same length, other content
    assert etch_ops._project_content_key(Path(project), "w1", "sha256:aa") != key
    etch_ops.export(bridge, stager, project)
    assert bridge.calls == 2 and len(list((stager.settings.state_dir / "exports").glob("*.json"))) == 2


def test_b3_empty_live_export_is_never_cached_and_exits_1(tmp_path, monkeypatch, capsys):
    from etch_for_altium import etch_cli, etch_client
    project, stager = _local_project(tmp_path, monkeypatch), _stager(tmp_path)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.delenv("ETCH_SNAPSHOT", raising=False)
    empty = _Bridge(json.loads(SAMPLE.read_text()))
    monkeypatch.setattr(etch_ops.etch_design, "normalize", lambda result: {"components": {}, "nets": {}})
    monkeypatch.setattr(etch_client, "_bridge", lambda args=None, *a, **k: empty)
    monkeypatch.setattr(etch_daily, "configured_bridge", lambda *a, **k: empty)
    assert etch_cli.main(["export", project]) == 1
    assert etch_cli.main(["export", project]) == 1
    assert empty.calls == 2 and not list((tmp_path / "state" / "exports").glob("*.json"))
    assert "0 components" in capsys.readouterr().err
    monkeypatch.setattr(etch_ops.etch_design, "normalize", lambda result: {"components": {"R1": {}}, "nets": {}})
    assert etch_cli.main(["export", project]) == 0

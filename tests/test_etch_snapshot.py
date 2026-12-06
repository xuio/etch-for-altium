"""etch snapshot: hash-keyed read-only snapshots, surfaced failed scopes, offline readers."""
from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import threading
from pathlib import Path

import pytest

from etch_for_altium import etch_actions, etch_cli, etch_daily, etch_ops, etch_snapshot, mcp_server
from etch_for_altium.managed_bridge import ManagedBridgeError

SAMPLE = Path(__file__).parent / "fixtures" / "design-state-sample.json"
SRC = Path(__file__).resolve().parents[1] / "src"


class _Bridge:
    def __init__(self, *, fail: dict | None = None, design: dict | None = None, modules: str | None = "sha256:aa"):
        self.calls: list[str] = []
        self.fail = fail or {}
        self.design = design if design is not None else json.loads(SAMPLE.read_text())
        self.modules = modules

    def health(self):
        self.calls.append("health")
        return {"status": "ok", "worker": {"sha256": "w1"}, "altium_version": "26.10.1.5"}

    def call(self, action, params):
        self.calls.append(action)
        if action in self.fail:
            raise ManagedBridgeError(422, {"error": {"code": self.fail[action], "message": "native read failed"}})
        if action == "design.state.inspect":
            return {"result": self.design}
        if action == "system.upgrade_gate.status":
            daily = {"status": "ready", **({"native_modules_sha256": self.modules} if self.modules else {})}
            return {"result": {"daily": daily}}
        return {"result": {"action": action, "path": params.get("path") or params.get("project_path"), "items": [1, 2]}}


@pytest.fixture
def env(tmp_path, monkeypatch):
    folder = tmp_path / "board"
    folder.mkdir()
    (folder / "Board.PrjPcb").write_text("[Document1]\nDocumentPath=Board.SchDoc\n[Document2]\nDocumentPath=Board.PcbDoc\n")
    (folder / "Board.SchDoc").write_bytes(b"sch")
    (folder / "Board.PcbDoc").write_bytes(b"pcb")
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    monkeypatch.setenv("ETCH_STATE_DIR", str(tmp_path / "state"))
    monkeypatch.delenv("ETCH_SNAPSHOT", raising=False)
    stage = {"calls": 0, "host_changed": [], "before": None}

    def fake_stage(stager, project, **options):
        assert options.get("probe_all") and options.get("report_host_changes")
        stage["calls"] += 1
        if stage["before"]:
            stage["before"]()
        _, pushed = etch_snapshot.inventory(project)
        return {"project": "C:\\w\\Board.PrjPcb", "directory": "C:\\w", "pushed": pushed, "host_changed": stage["host_changed"]}
    monkeypatch.setattr(etch_daily, "stage_project", fake_stage)
    settings = etch_daily.load_settings()
    return {"project": str(folder / "Board.PrjPcb"), "folder": folder, "settings": settings, "state": tmp_path / "state",
            "stage": stage}


def _create(env, bridge, **options):
    return etch_snapshot.create(bridge, etch_daily.Stager(bridge, env["settings"], log=lambda line: None), env["project"], **options)


def test_snapshot_runs_the_read_only_scopes_once_and_stores_them_keyed_by_file_hashes(env):
    bridge = _Bridge()
    manifest = _create(env, bridge)
    assert manifest["status"] == "complete" and manifest["reused"] is False and len(manifest["handle"]) == 12
    assert manifest["reusable"] is True and manifest["host_drift"] == []
    assert sorted(bridge.calls) == sorted(["health", "system.upgrade_gate.status", "design.state.inspect",
                                           "schematic.connectivity.inspect", "pcb.copper.inspect", "pcb.connectivity.inspect"])
    assert set(manifest["scopes"]) == {"design-state", "export", "schematic-connectivity", "copper:Board.PcbDoc",
                                       "pcb-connectivity:Board.PcbDoc"}
    assert {row["path"] for row in manifest["files"]} == {"Board.PrjPcb", "Board.SchDoc", "Board.PcbDoc"}
    assert manifest["host"]["worker"]["sha256"] == "w1" and manifest["host"]["altium"]["native_modules_sha256"] == "sha256:aa"
    assert all(record["file"] == f"scopes/{record['sha256']}.json" for record in manifest["scopes"].values())
    snapshot = etch_snapshot.open_snapshot(env["settings"], manifest["handle"][:6])
    assert snapshot.scope("export")["components"] and snapshot.warnings() == []
    assert snapshot.scope("copper:Board.PcbDoc")["path"] == "C:\\w\\Board.PcbDoc"
    assert not list(env["state"].joinpath("snapshots").glob(".tmp-*"))


def test_unchanged_files_reuse_the_handle_and_any_staged_file_change_gives_a_new_handle(env):
    (env["folder"] / "Board.PrjPcbStructure").write_text("a")
    first = _create(env, _Bridge())
    again = _Bridge()
    reused = _create(env, again)
    assert reused["handle"] == first["handle"] and reused["reused"] is True and again.calls == ["health", "system.upgrade_gate.status"]
    assert env["stage"]["calls"] == 1
    # A file without a design suffix is still uploaded by staging, so it is part of the key (and of the export cache key).
    export_key = etch_ops._project_content_key(Path(env["project"]), "w1")
    (env["folder"] / "Board.PrjPcbStructure").write_text("b")
    assert etch_ops._project_content_key(Path(env["project"]), "w1") != export_key
    changed = _create(env, _Bridge())
    assert changed["handle"] != first["handle"]
    assert {row["handle"] for row in etch_snapshot.listing(env["settings"])} == {first["handle"], changed["handle"]}


def test_refresh_reads_again_and_the_new_result_is_the_one_served(env):
    first = _create(env, _Bridge())
    holder = etch_snapshot.open_snapshot(env["settings"], first["handle"])   # a reader holding the old manifest
    second = _Bridge(design={**json.loads(SAMPLE.read_text()), "refreshed": True})
    refreshed = _create(env, second, refresh=True)
    assert refreshed["handle"] == first["handle"] and refreshed["reused"] is False and "design.state.inspect" in second.calls
    served = etch_snapshot.open_snapshot(env["settings"], first["handle"])
    assert served.manifest["run_id"] == refreshed["run_id"] != first["run_id"]
    assert served.scope("design-state")["refreshed"] is True
    assert "refreshed" not in holder.scope("design-state")      # previous generation still consistent for its reader


def test_a_reader_retries_once_with_a_fresh_manifest(env):
    first = _create(env, _Bridge())
    holder = etch_snapshot.open_snapshot(env["settings"], first["handle"])
    _create(env, _Bridge(design={**json.loads(SAMPLE.read_text()), "v": 2}), refresh=True)
    _create(env, _Bridge(design={**json.loads(SAMPLE.read_text()), "v": 3}), refresh=True)   # first generation now dropped
    assert holder.scope("design-state")["v"] == 3


def test_the_key_covers_altium_build_and_planned_scopes(env, monkeypatch):
    base = _create(env, _Bridge())["handle"]
    assert _create(env, _Bridge(modules="sha256:bb"))["handle"] != base
    monkeypatch.setattr(etch_ops, "EXPORT_SCOPES", etch_ops.EXPORT_SCOPES[:-1])
    assert _create(env, _Bridge())["handle"] != base


def test_an_unknown_altium_build_is_never_reused(env):
    first = _create(env, _Bridge(modules=None))
    assert first["reusable"] is False
    again = _Bridge(modules=None)
    assert _create(env, again)["reused"] is False and "design.state.inspect" in again.calls
    assert any("never reused" in line for line in etch_snapshot.open_snapshot(env["settings"], first["handle"]).warnings())


def test_a_local_save_during_staging_aborts_without_storing(env):
    env["stage"]["before"] = lambda: (env["folder"] / "Board.SchDoc").write_bytes(b"saved meanwhile")
    with pytest.raises(etch_snapshot.SnapshotError) as changed:
        _create(env, _Bridge())
    assert changed.value.code == "SNAPSHOT_SOURCE_CHANGED"
    assert etch_snapshot.listing(env["settings"]) == []


def test_host_drift_and_missing_libraries_make_a_partial_snapshot_with_warnings(env):
    env["stage"]["host_changed"] = [{"path": "Board.SchDoc", "host_sha256": "ab" * 32, "local_sha256": "cd" * 32}]
    drift = _create(env, _Bridge())
    assert drift["status"] == "partial" and drift["host_drift"][0]["path"] == "Board.SchDoc"
    lines = etch_snapshot.open_snapshot(env["settings"], drift["handle"]).warnings()
    assert any("host's copy of Board.SchDoc" in line for line in lines)
    again = _Bridge()
    assert _create(env, again)["reused"] is False and "design.state.inspect" in again.calls
    env["stage"]["host_changed"] = []
    project = Path(env["project"])
    project.write_text(project.read_text() + "[Document3]\nDocumentPath=Missing.SchLib\n")
    missing = _create(env, _Bridge())
    assert missing["status"] == "partial" and missing["missing_libraries"]
    assert any("missing project library" in line for line in etch_snapshot.open_snapshot(env["settings"], missing["handle"]).warnings())


def test_a_failed_scope_is_recorded_and_surfaced_never_an_empty_success(env):
    manifest = _create(env, _Bridge(fail={"pcb.copper.inspect": "PCBDOC_OPEN_FAILED"}))
    assert manifest["status"] == "partial"
    record = manifest["scopes"]["copper:Board.PcbDoc"]
    assert record["status"] == "failed" and record["code"] == "PCBDOC_OPEN_FAILED" and "file" not in record
    snapshot = etch_snapshot.open_snapshot(env["settings"], manifest["handle"])
    with pytest.raises(etch_snapshot.SnapshotError) as failed:
        snapshot.scope("copper:Board.PcbDoc")
    assert failed.value.code == "SNAPSHOT_SCOPE_FAILED" and "PCBDOC_OPEN_FAILED" in str(failed.value)
    assert snapshot.warnings() == [f"WARNING: snapshot {manifest['handle']} scope copper:Board.PcbDoc is failed: "
                                   "PCBDOC_OPEN_FAILED: native read failed"]
    retry = _Bridge()
    healed = _create(env, retry)
    assert healed["handle"] == manifest["handle"] and healed["status"] == "complete" and "pcb.copper.inspect" in retry.calls


def test_a_failed_design_state_fails_the_export_scope_too(env, capsys):
    manifest = _create(env, _Bridge(fail={"design.state.inspect": "PROJECT_OPEN_FAILED"}))
    assert manifest["scopes"]["export"]["status"] == "failed" and manifest["scopes"]["export"]["code"] == "PROJECT_OPEN_FAILED"
    assert etch_cli.main(["--snapshot", manifest["handle"], "view", "parts"]) == 2
    assert "SNAPSHOT_SCOPE_FAILED" in capsys.readouterr().err


def test_an_export_without_components_is_empty_and_readers_exit_1(env, capsys):
    manifest = _create(env, _Bridge(design={"schema": "x", "scopes": {}}))
    assert manifest["scopes"]["export"]["status"] == "empty" and manifest["status"] == "partial"
    assert manifest["scopes"]["export"]["code"] == "SNAPSHOT_SCOPE_EMPTY"
    assert etch_cli.main(["export", "--snapshot", manifest["handle"]]) == etch_snapshot.EMPTY_EXIT == 1
    assert "SNAPSHOT_SCOPE_EMPTY" in capsys.readouterr().err


def test_same_named_pcbdocs_in_subfolders_are_separate_scopes(env):
    folder = env["folder"]
    for sub in ("a", "b"):
        (folder / sub).mkdir()
        (folder / sub / "X.PcbDoc").write_bytes(sub.encode())
    Path(env["project"]).write_text("[Document1]\nDocumentPath=a\\X.PcbDoc\n[Document2]\nDocumentPath=b\\X.PcbDoc\n")
    manifest = _create(env, _Bridge())
    assert {"copper:a/X.PcbDoc", "copper:b/X.PcbDoc"} <= set(manifest["scopes"])
    snapshot = etch_snapshot.open_snapshot(env["settings"], manifest["handle"])
    assert snapshot.scope("copper:b/X.PcbDoc")["path"] == "C:\\w\\b\\X.PcbDoc"
    with pytest.raises(etch_snapshot.SnapshotError) as ambiguous:
        snapshot.scope("copper:X.PcbDoc")
    assert ambiguous.value.code == "SNAPSHOT_SCOPE_AMBIGUOUS"
    Path(env["project"]).write_text("[Document1]\nDocumentPath=a\\X.PcbDoc\n[Document2]\nDocumentPath=A\\x.PcbDoc\n")
    (folder / "A").mkdir(exist_ok=True)
    if not (folder / "A" / "x.PcbDoc").exists():
        (folder / "A" / "x.PcbDoc").write_bytes(b"x")
    bridge = _Bridge()
    with pytest.raises(etch_snapshot.SnapshotError) as collision:
        _create(env, bridge)
    assert collision.value.code == "SNAPSHOT_SCOPE_COLLISION" and bridge.calls == []


def test_a_mutating_catalogue_action_is_refused_before_any_host_contact(env, monkeypatch):
    rows = [dict(row, mutating=True) if row["action"] == "pcb.copper.inspect" else row for row in etch_actions.catalogue()]
    monkeypatch.setattr(etch_actions, "catalogue", lambda: rows)
    bridge = _Bridge()
    with pytest.raises(etch_snapshot.SnapshotError) as refused:
        _create(env, bridge)
    assert refused.value.code == "SNAPSHOT_MUTATING_ACTION" and bridge.calls == [] and env["stage"]["calls"] == 0


def test_tampered_or_redirected_scope_files_and_path_handles_are_refused(env, tmp_path):
    manifest = _create(env, _Bridge())
    directory = etch_snapshot.resolve(env["settings"], manifest["handle"])
    (directory / manifest["scopes"]["export"]["file"]).write_text("{}")
    with pytest.raises(etch_snapshot.SnapshotError) as corrupt:
        etch_snapshot.open_snapshot(env["settings"], manifest["handle"]).scope("export")
    assert corrupt.value.code == "SNAPSHOT_CORRUPT"
    data = json.loads((directory / "manifest.json").read_text())
    data["scopes"]["design-state"]["file"] = "../../../etc/hosts"
    (directory / "manifest.json").write_text(json.dumps(data))
    with pytest.raises(etch_snapshot.SnapshotError) as redirected:
        etch_snapshot.open_snapshot(env["settings"], manifest["handle"]).scope("design-state")
    assert redirected.value.code == "SNAPSHOT_CORRUPT"
    with pytest.raises(etch_snapshot.SnapshotError) as path_handle:
        etch_snapshot.resolve(env["settings"], str(directory))
    assert path_handle.value.code == "SNAPSHOT_NOT_FOUND"


def test_prune_keeps_the_newest_per_project_and_sweeps_leftovers(env, monkeypatch):
    handles = []
    for index in range(4):
        (env["folder"] / "Board.SchDoc").write_bytes(f"sch {index}".encode())
        monkeypatch.setattr(etch_snapshot, "_now", lambda index=index: f"2026-12-0{index + 1}T00:00:00Z")
        handles.append(_create(env, _Bridge())["handle"])
    base = etch_snapshot.root(env["settings"])
    leftover = base / ".tmp-abc-1-dead"
    leftover.mkdir()
    os.utime(leftover, (0, 0))
    result = etch_snapshot.prune(env["settings"], env["project"], keep=2)
    assert sorted(result["removed"]) == sorted(handles[:2]) and sorted(result["kept"]) == sorted(handles[2:])
    assert result["swept"] == [".tmp-abc-1-dead"] and not leftover.exists()
    assert {row["handle"] for row in etch_snapshot.listing(env["settings"])} == set(handles[2:])
    assert etch_cli.main(["snapshot", "--prune", "--keep", "1", "--json"]) == 0
    assert {row["handle"] for row in etch_snapshot.listing(env["settings"])} == {handles[3]}


def test_readers_warn_when_the_working_tree_moved_on(env):
    handle = _create(env, _Bridge())["handle"]
    (env["folder"] / "Board.PcbDoc").write_bytes(b"pcb edited")
    lines = etch_snapshot.open_snapshot(env["settings"], handle).warnings()
    assert any("older than the working tree" in line and "Board.PcbDoc" in line for line in lines)


def _no_host(monkeypatch):
    def refuse(args=None, *_args, **_kwargs):
        etch_snapshot.refuse_live(args)       # the real guard runs first; reaching the client is the bug
        raise AssertionError("a snapshot read reached the host client")
    monkeypatch.setattr("etch_for_altium.etch_client._bridge", refuse)
    monkeypatch.setattr(etch_daily, "configured_bridge", refuse)


def test_cli_reads_work_offline_and_live_commands_fail_closed(env, monkeypatch, capsys):
    handle = _create(env, _Bridge())["handle"]
    _no_host(monkeypatch)
    assert etch_cli.main(["--snapshot", handle, "view", "parts"]) == 0
    assert etch_cli.main(["view", "--snapshot", handle, "stackup"]) == 0
    assert etch_cli.main(["export", "--snapshot", handle]) == 0
    assert '"components"' in capsys.readouterr().out
    assert etch_cli.main(["islands", "--snapshot", handle, "--json"]) == 0
    assert '"islands"' in capsys.readouterr().out
    assert etch_cli.main(["snapshot", "--show", handle, "--scope", "pcb-connectivity:Board.PcbDoc", "--json"]) == 0
    assert "C:\\\\w\\\\Board.PcbDoc" in capsys.readouterr().out
    for argv in (["find", "--snapshot", handle, "C:\\w\\Board.PcbDoc", "IsPad"],
                 ["selection", "--snapshot", handle],
                 ["--snapshot", handle, "selection", "--selection-id", "s1"],
                 ["--snapshot", handle, "call", "pcb.query", "--params", "{}"],
                 ["--snapshot", handle, "snapshot", env["project"]],
                 ["--snapshot", handle, "export", env["project"]],
                 ["--snapshot", handle, "islands", env["project"]],
                 ["--snapshot", handle, "dev", "reload"],
                 ["--snapshot", handle, "doctor"]):
        assert etch_cli.main(argv) == 2, argv
        assert "SNAPSHOT_" in capsys.readouterr().err, argv
    monkeypatch.setenv("ETCH_SNAPSHOT", handle)
    assert etch_cli.main(["dialog", "status"]) == 2
    assert "SNAPSHOT_UNSUPPORTED" in capsys.readouterr().err


def test_mcp_view_export_islands_read_a_snapshot_without_a_host_client(env, monkeypatch):
    handle = _create(env, _Bridge())["handle"]

    class NoHost:
        def __getattr__(self, name):
            raise AssertionError(f"host client used: {name}")

    def factory():
        raise AssertionError("daily host client built")
    server = mcp_server.McpServer(NoHost(), factory, profile="all")

    def tool(name, arguments):
        response = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}})
        return json.loads(response["result"]["content"][0]["text"])
    viewed = tool("etch_view", {"kind": "parts", "snapshot": handle})
    assert viewed["exit_code"] == 0 and viewed["text"] and viewed["snapshot"] == handle
    exported = tool("etch_export", {"snapshot": handle, "sections": ["components"]})
    assert exported["components"] and exported["exit_code"] == 0 and exported["snapshot"] == handle
    assert tool("etch_islands", {"snapshot": handle})["exit_code"] == 0
    net = next(iter(etch_snapshot.read_export(etch_daily.load_settings(), handle).document["nets"]))
    traced = tool("etch_trace", {"snapshot": handle, "nets": [net]})                      # N6
    assert traced["exit_code"] == 0 and traced["snapshot"] == handle and traced["nets"]
    spiced = tool("etch_spice", {"snapshot": handle, "nets": [net], "allow_incomplete": True})
    assert spiced["exit_code"] == 0 and spiced["netlist"] and spiced["snapshot"] == handle
    conflict = tool("etch_export", {"snapshot": handle, "project": env["project"]})
    assert conflict["error"]["code"] == "SNAPSHOT_OPERAND_CONFLICT"
    monkeypatch.setenv("ETCH_SNAPSHOT", handle)
    assert tool("etch_view", {"kind": "stackup"})["exit_code"] == 0
    raw = server.handle({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "etch_health", "arguments": {}}})
    assert "SNAPSHOT_UNSUPPORTED" in json.dumps(raw)


def test_five_parallel_readers_share_one_snapshot_without_a_network_call(env, tmp_path):
    handle = _create(env, _Bridge())["handle"]
    # Each reader is its own process with sockets disabled: any host contact would crash it.
    script = ("import socket, sys\n"
              "def refuse(*a, **k): raise SystemExit('NETWORK CALL')\n"
              "socket.socket.connect = refuse; socket.create_connection = refuse\n"
              "from etch_for_altium import etch_cli\n"
              "sys.exit(etch_cli.main(sys.argv[1:]))\n")
    kinds = ["parts", "netlist", "placement", "stackup", "parts"]
    environment = {**os.environ, "PYTHONPATH": str(SRC), "ETCH_SNAPSHOT": handle, "ETCH_NO_VERSION_CHECK": "1",
                   "ETCH_CONFIG": os.environ["ETCH_CONFIG"], "ETCH_STATE_DIR": os.environ["ETCH_STATE_DIR"]}
    processes = [subprocess.Popen([sys.executable, "-c", script, "view", kind], env=environment, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE, text=True) for kind in kinds]
    results = [process.communicate(timeout=120) + (process.returncode,) for process in processes]
    assert all(code == 0 for _out, _err, code in results), results
    assert results[0][0] == results[4][0] and all("NETWORK" not in err for _out, err, _code in results)
    snapshot = etch_snapshot.open_snapshot(env["settings"], handle)
    seen: list[str] = []
    threads = [threading.Thread(target=lambda: seen.append(json.dumps(snapshot.scope("export"), sort_keys=True)))
               for _ in range(5)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    assert len(seen) == 5 and len(set(seen)) == 1


# --------------------------------------------------------------------------- U12b follow-ups

def test_sweep_keeps_a_running_creators_tmp_however_old_and_ages_idle_ones_by_their_newest_file(env):
    base = etch_snapshot.root(env["settings"])
    base.mkdir(parents=True, exist_ok=True)
    running = base / ".tmp-aaaaaaaaaaaa-1-live"
    (running / "scopes").mkdir(parents=True)
    idle_but_recent = base / ".tmp-bbbbbbbbbbbb-2-new"
    (idle_but_recent / "scopes").mkdir(parents=True)
    (idle_but_recent / "scopes" / "x.json").write_text("{}")
    dead = base / ".tmp-cccccccccccc-3-dead"
    (dead / "scopes").mkdir(parents=True)
    (dead / ".owner").write_text("")
    for path in (running, idle_but_recent, dead, dead / ".owner", dead / "scopes"):
        os.utime(path, (0, 0))                  # directory mtimes from 1970: only content can keep them alive
    with etch_snapshot._owned(running):
        os.utime(running / ".owner", (0, 0))    # even an old heartbeat: the held lock wins
        os.utime(running, (0, 0))
        swept = etch_snapshot.sweep_stale(base)
    # running: locked -> kept; idle_but_recent: scope file written now -> kept; dead: unlocked, all 1970 -> swept
    assert swept == [".tmp-cccccccccccc-3-dead"]
    assert running.exists() and idle_but_recent.exists() and not dead.exists()


def test_a_published_snapshot_carries_no_owner_file_and_remove_drops_its_lock_file(env):
    handle = _create(env, _Bridge())["handle"]
    base = etch_snapshot.root(env["settings"])
    assert not (base / handle / ".owner").exists() and (base / f".lock-{handle}").exists()
    assert not [path for path in base.iterdir() if path.name.startswith(".tmp-")]
    etch_snapshot._remove(base / handle)
    assert not (base / f".lock-{handle}").exists() and not (base / handle).exists()


def test_sweep_removes_orphan_lock_files_but_not_held_or_live_ones(env):
    handle = _create(env, _Bridge())["handle"]
    base = etch_snapshot.root(env["settings"])
    (base / ".lock-0123456789ab").write_text("")     # no snapshot directory: orphan
    (base / ".lock-ba9876543210").write_text("")     # orphan, but held by a publisher right now
    with etch_snapshot._lock(base / "ba9876543210"):
        swept = etch_snapshot.sweep_stale(base)
    assert ".lock-0123456789ab" in swept and ".lock-ba9876543210" not in swept
    assert (base / f".lock-{handle}").exists()       # its snapshot exists: kept


def test_lock_reopens_when_its_file_was_unlinked_while_waiting(env):
    base = etch_snapshot.root(env["settings"])
    base.mkdir(parents=True, exist_ok=True)
    target = base / "abcdefabcdef"
    order: list[str] = []
    with etch_snapshot._lock(target) as first:
        # Mark the old file by content, not inode: Linux filesystems hand the freed inode number of the
        # unlinked file straight to the re-created one, so an inode comparison cannot tell them apart.
        first.write_bytes(b"old")

        def waiter():
            with etch_snapshot._lock(target) as second:
                order.append(f"got {second.exists() and second.read_bytes() == b''}")
        thread = threading.Thread(target=waiter)
        thread.start()
        thread.join(0.3)                        # blocked on the old file
        first.unlink()                          # what _remove does while holding it
        order.append("unlinked")
    thread.join(5)
    assert order == ["unlinked", "got True"]


def test_prune_refuses_keep_zero_and_never_removes_the_served_snapshot(env, monkeypatch):
    handles = []
    for index in range(3):
        (env["folder"] / "Board.SchDoc").write_bytes(f"sch {index}".encode())
        monkeypatch.setattr(etch_snapshot, "_now", lambda index=index: f"2026-12-0{index + 1}T00:00:00Z")
        handles.append(_create(env, _Bridge())["handle"])
    for keep in (0, -1):
        with pytest.raises(etch_snapshot.SnapshotError) as refused:
            etch_snapshot.prune(env["settings"], env["project"], keep=keep)
        assert refused.value.code == "SNAPSHOT_PRUNE_INVALID"
    assert etch_cli.main(["snapshot", "--prune", "--keep", "0", "--json"]) == 2
    monkeypatch.setenv("ETCH_SNAPSHOT", handles[0][:6])   # oldest, served by prefix
    result = etch_snapshot.prune(env["settings"], env["project"], keep=1)
    # newest (handles[2]) kept by age, oldest kept because it is served, the middle one removed
    assert result["removed"] == [handles[1]] and sorted(result["kept"]) == sorted([handles[2], handles[0]])


def test_the_project_path_is_part_of_the_handle(env, tmp_path):
    first = _create(env, _Bridge())["handle"]
    copy = tmp_path / "copy"
    shutil.copytree(env["folder"], copy)
    second = etch_snapshot.create(_Bridge(), etch_daily.Stager(_Bridge(), env["settings"], log=lambda line: None),
                                  str(copy / "Board.PrjPcb"))["handle"]
    assert first != second                      # same bytes, different folder: two snapshots


def test_staleness_check_hashes_only_files_whose_size_or_mtime_changed(env, monkeypatch):
    for name in ("Board.PrjPcb", "Board.SchDoc", "Board.PcbDoc"):
        os.utime(env["folder"] / name, (1_000_000, 1_000_000))   # old enough not to be racy
    handle = _create(env, _Bridge())["handle"]
    rows = etch_snapshot.open_snapshot(env["settings"], handle).manifest["files"]
    assert {row["path"]: row["mtime_ns"] for row in rows}["Board.PcbDoc"] == 1_000_000 * 10**9
    hashed: list[str] = []
    real = etch_daily.sha256_file
    monkeypatch.setattr(etch_daily, "sha256_file", lambda path: hashed.append(Path(path).name) or real(path))
    assert etch_snapshot.open_snapshot(env["settings"], handle).stale_files() == [] and hashed == []
    os.utime(env["folder"] / "Board.SchDoc", (2_000_000, 2_000_000))     # touched, same bytes: hashed, not stale
    (env["folder"] / "Board.PcbDoc").write_bytes(b"pcb2")                # same size, new mtime: hashed, stale
    os.utime(env["folder"] / "Board.PcbDoc", (2_000_000, 2_000_000))
    assert etch_snapshot.open_snapshot(env["settings"], handle).stale_files() == ["Board.PcbDoc"]
    assert sorted(hashed) == ["Board.PcbDoc", "Board.SchDoc"]


def test_a_racy_file_gets_no_recorded_stat_and_is_always_rehashed(env):
    handle = _create(env, _Bridge())["handle"]       # fixture files were written just now: racy
    rows = etch_snapshot.open_snapshot(env["settings"], handle).manifest["files"]
    assert all(row["size"] is None and row["mtime_ns"] is None for row in rows)


def test_mcp_daily_tools_fail_closed_while_a_snapshot_is_selected(env, monkeypatch):
    built: list[str] = []

    def factory():
        built.append("daily")
        raise AssertionError("daily host client built")
    server = mcp_server.McpServer(object(), factory, profile="all")
    monkeypatch.setenv("ETCH_SNAPSHOT", "abcd")
    response = server.handle({"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                              "params": {"name": "etch_check", "arguments": {"project": env["project"]}}})
    assert "SNAPSHOT_UNSUPPORTED" in json.dumps(response) and built == []
    guarded = mcp_server._LiveGuard(object())
    with pytest.raises(etch_snapshot.SnapshotError):
        guarded.timeout_s = 5
    with pytest.raises(etch_snapshot.SnapshotError):
        guarded.anything()


def test_export_cache_keys_on_altium_build_and_path_and_skips_files_edited_during_the_export(env, monkeypatch, tmp_path):
    folder = env["folder"]
    monkeypatch.setattr(etch_ops, "_native_project", lambda stager, project, **_: ("C:\\w\\Board.PrjPcb", "C:\\w", folder))
    stager = etch_daily.Stager(_Bridge(), env["settings"], log=lambda line: None)
    cache = env["state"] / "exports"
    bridge = _Bridge()
    etch_ops.export(bridge, stager, env["project"])
    assert len(list(cache.glob("*.json"))) == 1
    bridge.modules = "sha256:bb"                            # Altium updated: new key
    etch_ops.export(bridge, stager, env["project"])
    assert len(list(cache.glob("*.json"))) == 2
    bridge.modules = None                                   # Altium build unknown: never cached
    before = bridge.calls.count("design.state.inspect")
    etch_ops.export(bridge, stager, env["project"]), etch_ops.export(bridge, stager, env["project"])
    assert bridge.calls.count("design.state.inspect") == before + 2 and len(list(cache.glob("*.json"))) == 2
    bridge.modules = "sha256:cc"
    real = bridge.call

    def edit_during(action, params):
        if action == "design.state.inspect":
            (folder / "Board.PcbDoc").write_bytes(b"edited while exporting")
        return real(action, params)
    bridge.call = edit_during
    etch_ops.export(bridge, stager, env["project"])
    assert len(list(cache.glob("*.json"))) == 2              # not cached under the pre-edit key
    shutil.copytree(folder, tmp_path / "elsewhere")
    here = etch_ops._project_content_key(Path(env["project"]), "w1", "m")
    there = etch_ops._project_content_key(tmp_path / "elsewhere" / "Board.PrjPcb", "w1", "m")
    assert here and there and here != there                 # same bytes, other folder: other key


def test_digest_reuse_needs_ctime_and_inode_too(tmp_path, monkeypatch):
    # Review O finding 2: a same-size rewrite with the old mtime restored (cp -p, rsync -t, touch -r) must be re-hashed.
    path = tmp_path / "f.bin"
    path.write_bytes(b"AAAA")
    old = 1_000_000 * 10**9
    os.utime(path, ns=(old, old))
    row = etch_snapshot._digest(path)
    assert row["mtime_ns"] == old and row["size"] == 4 and row["ctime_ns"] is not None and row["ino"] == path.stat().st_ino
    hashed: list[str] = []
    real = etch_daily.sha256_file
    monkeypatch.setattr(etch_daily, "sha256_file", lambda p: hashed.append(Path(p).name) or real(p))
    assert etch_snapshot._digest(path, row) == row and hashed == []        # untouched: reused, not hashed
    path.write_bytes(b"BBBB")
    os.utime(path, ns=(old, old))                                          # same size, mtime restored; ctime moved
    again = etch_snapshot._digest(path, row)
    assert hashed == ["f.bin"] and again["sha256"] == etch_daily.sha256_file(path) != row["sha256"]
    legacy = {"sha256": row["sha256"], "size": 4, "mtime_ns": old}         # older manifest row without ctime/ino: re-hash
    hashed.clear()
    etch_snapshot._digest(path, legacy)
    assert hashed == ["f.bin"]


def test_try_lock_never_creates_a_missing_file(tmp_path):
    # Review O finding 5: the sweep must not re-create a .owner its creator just unlinked.
    owner = tmp_path / ".owner"
    assert etch_snapshot._try_lock(owner) is None and not owner.exists()
    owner.write_bytes(b"")
    handle = etch_snapshot._try_lock(owner)
    assert handle is not None
    handle.close()


def test_n6_trace_and_spice_read_a_snapshot_without_a_host(env, monkeypatch, capsys):
    handle = _create(env, _Bridge())["handle"]
    _no_host(monkeypatch)
    document = etch_snapshot.read_export(etch_daily.load_settings(), handle).document
    net = next(iter(document["nets"]))
    assert etch_cli.main(["trace", "--snapshot", handle, "--net", net, "--json"]) == 0
    assert '"nets"' in capsys.readouterr().out
    assert etch_cli.main(["--snapshot", handle, "trace", "--net", net]) == 0
    capsys.readouterr()
    assert etch_cli.main(["spice", "--snapshot", handle, "--nets", net, "--allow-incomplete", "--json"]) == 0
    assert '"netlist"' in capsys.readouterr().out
    for argv in (["--snapshot", handle, "trace", env["project"], "--net", net],
                 ["--snapshot", handle, "spice", env["project"], "--nets", net]):
        assert etch_cli.main(argv) == 2, argv
        assert "SNAPSHOT_" in capsys.readouterr().err, argv

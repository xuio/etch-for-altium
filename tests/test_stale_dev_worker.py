"""A per-instance dev worker (staged by `etch dev reload`) older than the installed release: `/v1/health`
reports the worker build, `etch doctor` fails on it, `etch setup` renames it out of the way (never deletes)."""
from __future__ import annotations

from datetime import datetime, timezone
from pathlib import Path

from etch_for_altium import etch_ops, etch_setup

ROOT = Path(__file__).resolve().parents[1]


def _fake_worker(folder: Path, version: str | None) -> Path:
    folder.mkdir(parents=True)
    body = b"MZ" + b"\x00" * 200
    if version is not None:
        body += "FileVersion".encode("utf-16-le") + b"\x00\x00" + b"\x00\x00" + version.encode("utf-16-le") + b"\x00\x00"
        body += "ProductVersion".encode("utf-16-le") + b"\x00\x00" + "9.9.9".encode("utf-16-le") + b"\x00\x00"
    (folder / etch_setup.WORKER_DLL).write_bytes(body)
    return folder


def _plugin_root(tmp_path: Path) -> Path:
    root = tmp_path / "Plugin"
    _fake_worker(root / "instances" / "old" / "worker" / "current", "1.8.0.0")
    _fake_worker(root / "instances" / "same" / "worker" / "current", "1.8.2.0")
    _fake_worker(root / "instances" / "newer" / "worker" / "current", "1.9.0.0")
    _fake_worker(root / "instances" / "unreadable" / "worker" / "current", None)
    (root / "instances" / "nodev" / "worker").mkdir(parents=True)
    _fake_worker(root / "worker" / "current", "1.7.3.0")              # the default instance
    return root


def test_pe_file_version_reads_the_version_resource(tmp_path):
    dll = _fake_worker(tmp_path / "w", "1.8.1.0") / etch_setup.WORKER_DLL
    assert etch_setup.pe_file_version(dll) == "1.8.1.0"
    assert etch_setup.pe_file_version(_fake_worker(tmp_path / "x", None) / etch_setup.WORKER_DLL) is None
    assert etch_setup.pe_file_version(tmp_path / "missing.dll") is None


def test_only_dev_workers_older_than_the_release_are_stale(tmp_path):
    root = _plugin_root(tmp_path)
    stale = {(folder.relative_to(root).as_posix(), version) for folder, version in etch_setup.stale_dev_workers("1.8.2", root)}
    assert stale == {("instances/old/worker/current", "1.8.0.0"), ("instances/unreadable/worker/current", None),
                     ("worker/current", "1.7.3.0")}


def test_setup_renames_stale_dev_workers_and_never_deletes(tmp_path):
    root = _plugin_root(tmp_path)
    steps: list[str] = []
    when = datetime(2026, 12, 6, 20, 0, tzinfo=timezone.utc)
    retired = etch_setup.retire_stale_dev_workers("1.8.2", dry_run=False, step=steps.append, root=root, now=when)
    assert len(retired) == 3 and len(steps) == 3
    old = root / "instances" / "old" / "worker"
    assert not (old / "current").exists()
    assert (old / "retired-20261206T200000Z-1.8.0.0" / etch_setup.WORKER_DLL).is_file()     # renamed, content kept
    assert (root / "instances" / "unreadable" / "worker" / "retired-20261206T200000Z-unknown").is_dir()
    assert (root / "worker" / "retired-20261206T200000Z-1.7.3.0").is_dir()
    for kept in ("same", "newer"):
        assert (root / "instances" / kept / "worker" / "current" / etch_setup.WORKER_DLL).is_file()
    assert etch_setup.stale_dev_workers("1.8.2", root) == []


def test_setup_retires_same_version_dev_workers_that_differ_from_the_release_worker(tmp_path):
    root = _plugin_root(tmp_path)
    release_dll = root / "instances" / "nodev" / "worker" / "release" / etch_setup.WORKER_DLL
    _fake_worker(release_dll.parent, "1.8.2.0")
    release_dll.write_bytes(release_dll.read_bytes() + b"release")                # same version, other bytes
    copy = _fake_worker(root / "instances" / "copy" / "worker" / "current", None)  # the installer's copy
    (copy / etch_setup.WORKER_DLL).write_bytes(release_dll.read_bytes())
    sha = etch_setup._sha256(release_dll).upper()                                  # case does not matter
    stale = {folder.relative_to(root).as_posix() for folder, _ in
             etch_setup.stale_dev_workers("1.8.2", root, release_worker_sha256=sha)}
    assert stale == {"instances/old/worker/current", "instances/unreadable/worker/current", "worker/current",
                     "instances/same/worker/current", "instances/newer/worker/current"}
    steps: list[str] = []
    when = datetime(2026, 12, 7, 1, 0, tzinfo=timezone.utc)
    retired = etch_setup.retire_stale_dev_workers("1.8.2", dry_run=False, step=steps.append, root=root, now=when,
                                                  release_worker_sha256=sha)
    assert len(retired) == 5
    assert (root / "instances" / "same" / "worker" / "retired-20261207T010000Z-1.8.2.0-dev" / etch_setup.WORKER_DLL).is_file()
    assert (root / "instances" / "newer" / "worker" / "retired-20261207T010000Z-1.9.0.0-dev").is_dir()
    assert (root / "instances" / "old" / "worker" / "retired-20261207T010000Z-1.8.0.0").is_dir()
    assert (copy / etch_setup.WORKER_DLL).is_file()                                # byte-identical copy stays
    assert any("not the 1.8.2 release worker" in line for line in steps)


def test_setup_passes_the_release_worker_hash():
    source = (ROOT / "src/etch_for_altium/etch_setup.py").read_text(encoding="utf-8")
    body = source[source.index("def _install_and_configure"):source.index("def _user_config_only")]
    assert "release_worker_sha256=payload.get(product.WORKER_DLL)" in body


def test_setup_dry_run_and_no_release_version_change_nothing(tmp_path):
    root = _plugin_root(tmp_path)
    steps: list[str] = []
    assert len(etch_setup.retire_stale_dev_workers("1.8.2", dry_run=True, step=steps.append, root=root)) == 3
    assert len(steps) == 3 and (root / "instances" / "old" / "worker" / "current").is_dir()
    assert etch_setup.retire_stale_dev_workers(None, dry_run=False, step=steps.append, root=root) == []


def test_setup_refuses_to_overwrite_an_existing_retired_folder(tmp_path):
    root = _plugin_root(tmp_path)
    when = datetime(2026, 12, 6, 20, 0, tzinfo=timezone.utc)
    (root / "instances" / "old" / "worker" / "retired-20261206T200000Z-1.8.0.0").mkdir()
    try:
        etch_setup.retire_stale_dev_workers("1.8.2", dry_run=False, step=lambda line: None, root=root, now=when)
    except etch_setup.SetupError as error:
        assert error.code == "DEV_WORKER_RETIRE"
    else:
        raise AssertionError("an existing retired folder must not be overwritten")


def test_setup_retires_after_install_with_the_package_version():
    source = (ROOT / "src/etch_for_altium/etch_setup.py").read_text(encoding="utf-8")
    body = source[source.index("def _install_and_configure"):source.index("def _user_config_only")]
    assert "retire_stale_dev_workers(release_version" in body
    assert body.index("retire_stale_dev_workers") < body.index("start_altium(altium)")
    assert "rmtree" not in source[source.index("def retire_stale_dev_workers"):source.index("def _roots")]


def test_doctor_fails_on_a_dev_worker_older_than_the_installed_release():
    older = {"version": "1.8.0.0", "build": {"worker_version": "1.8.0.0", "host_version": "1.8.2.0", "source": "instance-dev", "older_than_host": True}}
    status, name, detail, hint = etch_ops.worker_build_check(older)
    assert (status, name) == ("fail", "worker build") and "1.8.0.0" in detail and "1.8.2.0" in detail and "etch setup" in hint
    dev = {"build": {"worker_version": "1.8.2.0", "host_version": "1.8.2.0", "source": "instance-dev", "older_than_host": False}}
    status, _, detail, hint = etch_ops.worker_build_check(dev)
    assert status == "warn" and "shadows the installed release 1.8.2.0" in detail and "etch setup" in hint
    no_release = {"build": {"worker_version": "1.8.2.0", "host_version": None, "source": "instance-dev", "older_than_host": False}}
    assert etch_ops.worker_build_check(no_release)[0] == "ok"
    assert etch_ops.worker_build_check({"build": {"worker_version": "1.8.2.0", "host_version": "1.8.2.0", "source": "release",
                                                  "older_than_host": False}})[0] == "ok"


def test_doctor_falls_back_to_the_local_release_for_older_plugins():
    assert etch_ops.worker_build_check({"version": "1.8.0.0"}, local_release="1.8.1")[0] == "fail"
    assert etch_ops.worker_build_check({"version": "1.8.1.0"}, local_release="1.8.1") is None
    assert etch_ops.worker_build_check({"version": "1.8.0.0"}) is None              # remote, older plugin: unknown


def test_health_reports_the_worker_build():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/ReloadableWorkerHost.cs").read_text(encoding="utf-8")
    assert "WorkerBuild? build = null" in source
    assert 'dev ? "instance-dev" : "release"' in source and "worker < host" in source
    assert "WorkerBuild.Describe(_active?.Version, typeof(ReloadableWorkerHost).Assembly.GetName().Version" in source


def test_installer_copy_of_the_release_worker_is_reported_as_release():
    # The installer copies the release worker into the default instance's worker\current (the dev staging path):
    # a staged worker byte-identical (SHA-256) to the release worker next to the host plugin is the release.
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/ReloadableWorkerHost.cs").read_text(encoding="utf-8")
    describe = source[source.index("internal static WorkerBuild Describe"):source.index("internal static class ReloadableWorkerHost")]
    assert "string? workerSha256 = null, string? releaseSha256 = null" in describe
    assert "var dev = staged && !sameAsRelease;" in describe
    assert "string.Equals(workerSha256, releaseSha256, StringComparison.OrdinalIgnoreCase)" in describe
    assert "!string.IsNullOrEmpty(workerSha256)" in describe          # no hash on either side: keep the path rule
    assert "_active?.Sha256, ReleaseWorkerSha256()));" in source
    release = source[source.index("private static string? ReleaseWorkerSha256()"):]
    release = release[:release.index("\n    }\n") + 6]
    assert "ReleaseWorkerPath()" in release and "SHA256.HashData" in release and "LastWriteTimeUtc" in release
    installer = (ROOT / "windows/install-plugin.ps1").read_text(encoding="utf-8")
    assert "'Etch\\Plugin\\worker\\current'" in installer and "Copy-Item -LiteralPath $workerSource -Destination $extensionRoot" in installer

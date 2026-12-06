"""The wheel is self-contained: every file the client reads at run time ships as package data.

Fails when a resource the code reads is missing from etch_resources.SHIPPED, from the pyproject package-data
list, or from the built wheel, or when an installed copy would still read the source checkout.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import tarfile
import tomllib
import zipfile
from pathlib import Path

import pytest

from etch_for_altium import etch_actions, etch_dialogs, etch_ops, etch_remote, etch_resources, etch_setup, etch_upgrade

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "src" / "etch_for_altium"


def _code_resources() -> set[str]:
    """Resource names the package code passes to etch_resources (literals and the named constants)."""
    names = {etch_ops.SELFTEST_LIBRARY, etch_actions._RE_OVERLAY_SOURCE, etch_remote.CERT_SCRIPT,
             etch_remote.LISTENER_SCRIPT, etch_setup.UNINSTALL_SCRIPT, *(f"windows/{n}" for n in etch_dialogs.SCRIPTS),
             *etch_upgrade.FIXTURES}
    for source in SRC.glob("*.py"):
        text = source.read_text(encoding="utf-8")
        names |= set(re.findall(r"etch_resources\.(?:path|read_json|root_of)\(f?[\"']([^\"'{}]+)[\"']\)", text))
        names |= {f"generated/{n}" for n in re.findall(r"_load\([\"']([\w.-]+\.json)[\"']\)", text)
                  if source.name == "etch_actions.py"}
    return names


def test_every_resource_the_code_reads_is_shipped_and_exists():
    assert sorted(_code_resources() - set(etch_resources.SHIPPED)) == []
    assert [rel for rel in etch_resources.SHIPPED if not (ROOT / rel).is_file()] == []


def test_pyproject_package_data_matches_shipped():
    config = tomllib.loads((ROOT / "pyproject.toml").read_text(encoding="utf-8"))
    tool = config["tool"]["setuptools"]
    assert tool["package-dir"]["etch_for_altium._data"] == "."
    assert sorted(tool["package-data"]["etch_for_altium._data"]) == sorted(etch_resources.SHIPPED)
    deps = " ".join(config["project"]["dependencies"])
    assert "Pillow" in deps and "resvg-py" in deps


def test_unknown_resource_is_refused():
    with pytest.raises(KeyError):
        etch_resources.path("windows/build-plugin.ps1")


def test_source_checkout_is_recognised_by_its_pyproject(tmp_path, monkeypatch):
    assert etch_resources.source_checkout() == ROOT
    monkeypatch.setattr(etch_resources, "TOOL_ROOT", tmp_path)              # a wheel: no etch pyproject above it
    assert etch_resources.source_checkout() is None
    with pytest.raises(ValueError, match="needs a source checkout of etch .see BUILDING.md."):
        etch_resources.require_source_checkout("etch dev")
    (tmp_path / "pyproject.toml").write_text('[project]\nname = "someone-else"\n', encoding="utf-8")
    assert etch_resources.source_checkout() is None


def _build_tree(tmp_path: Path) -> Path:
    """The tree a release is built from: the public export (scripts/export_tree.py) in the monorepo, a copy of
    this checkout when it already is the public repository."""
    tree = tmp_path / "tree"
    exporter = ROOT / "scripts" / "export_tree.py"
    if exporter.is_file():
        done = subprocess.run([sys.executable, str(exporter), "--out", str(tree)], capture_output=True, text=True,
                              timeout=300)
        assert done.returncode == 0, done.stderr[-2000:]
    else:
        shutil.copytree(ROOT, tree, ignore=shutil.ignore_patterns(".git", ".venv", "build", "dist", "*.egg-info",
                                                                  "__pycache__"))
    return tree


def _leak_report():
    from importlib.util import module_from_spec, spec_from_file_location
    spec = spec_from_file_location("export_leak_report", ROOT / "scripts" / "export_leak_report.py")
    module = module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def _member_path(member: str, wheel: bool) -> str:
    """A wheel/sdist member as the tree path the leak gate's leak_allow globs name."""
    if not wheel:
        return member.split("/", 1)[1] if "/" in member else member
    if member.startswith(f"etch_for_altium/{etch_resources.DATA_DIR}/"):
        return member.split("/", 2)[2]
    if member.startswith("etch_for_altium/"):
        return "src/" + member
    if ".dist-info/licenses/" in member:
        return member.split("/licenses/", 1)[1]
    return member


@pytest.mark.skipif(shutil.which("uv") is None, reason="uv not installed")
def test_release_wheel_from_the_public_tree_is_complete_and_leak_free(tmp_path):
    tree = _build_tree(tmp_path)
    out = tmp_path / "dist"
    build = subprocess.run(["uv", "build", "--offline", "--quiet", "-o", str(out), str(tree)],
                           capture_output=True, text=True, timeout=300)
    if build.returncode != 0:
        pytest.skip(f"uv build --offline failed (no cached build backend?): {build.stderr[-300:]}")
    wheel = next(out.glob("etch_for_altium-*.whl"))
    sdist = next(out.glob("etch_for_altium-*.tar.gz"))
    names = set(zipfile.ZipFile(wheel).namelist())
    data = sorted(name.split("/", 2)[2] for name in names if name.startswith(f"etch_for_altium/{etch_resources.DATA_DIR}/"))
    assert data == sorted(etch_resources.SHIPPED)                          # exactly the listed files
    assert any(name.startswith("etch_for_altium/skills/") and name.endswith("/SKILL.md") for name in names)
    # Every member of the wheel and the sdist through the leak gate (text and binary, private names, paths).
    # The gate and its manifest are monorepo export tooling; the public repository is already the gated export.
    report = _leak_report() if (ROOT / "scripts" / "export_leak_report.py").is_file() else None
    scan = tmp_path / "scan"
    members: list[str] = []
    with zipfile.ZipFile(wheel) as archive:
        for member in archive.namelist():
            if not member.endswith("/"):
                target = scan / _member_path(member, True)
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.read(member))
                members.append(_member_path(member, True))
    with tarfile.open(sdist) as archive:
        for member in archive.getmembers():
            if member.isfile():
                target = scan / "sdist" / _member_path(member.name, False)
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(archive.extractfile(member).read())
                members.append("sdist/" + _member_path(member.name, False))
    if report is not None:
        manifest = report.load_manifest()
        manifest = {**manifest, "leak_allow": manifest["leak_allow"] + [
            {"glob": "sdist/" + entry["glob"], "reason": entry["reason"]} for entry in manifest["leak_allow"]]}
        hits = [hit for hit in report.leak_hits(members, manifest, root=scan) if hit["category"] != "allowed"]
        assert hits == []
    # Installed copy, no source tree on sys.path: every resource resolves inside the install, none from a checkout.
    target = tmp_path / "site"
    zipfile.ZipFile(wheel).extractall(target)
    probe = ("import json, sys; from etch_for_altium import etch_resources as r; "
             "print(json.dumps({'checkout': str(r.source_checkout()), **{rel: str(r.path(rel)) for rel in r.SHIPPED}}))")
    env = {key: value for key, value in os.environ.items() if key != "PYTHONPATH"} | {"PYTHONPATH": str(target)}
    run = subprocess.run([sys.executable, "-c", probe], capture_output=True, text=True, cwd=tmp_path, env=env, timeout=60)
    assert run.returncode == 0, run.stderr[-2000:]
    resolved = json.loads(run.stdout)
    assert resolved.pop("checkout") == "None"
    assert {rel: Path(p).is_relative_to(target) for rel, p in resolved.items()} == {rel: True for rel in etch_resources.SHIPPED}


def test_source_only_commands_refuse_on_an_installed_package(tmp_path, monkeypatch, capsys):
    from etch_for_altium import etch_cli
    monkeypatch.setattr(etch_resources, "TOOL_ROOT", tmp_path)
    monkeypatch.setenv("ETCH_CONFIG", str(tmp_path / "none.json"))
    assert etch_cli.main(["dev", "reload"]) != 0
    assert "`etch dev` needs a source checkout of etch (see BUILDING.md)" in capsys.readouterr().err
    monkeypatch.setattr(etch_setup.etch_platform, "is_windows", lambda: True)
    altium = etch_setup.AltiumInstall("26.10", "C:/A", "C:/A/System", "C:/A/X2.exe", "C:/ext")
    monkeypatch.setattr(etch_setup, "detect_altium", lambda builds=None: [altium])
    with pytest.raises(etch_setup.SetupError) as refused:
        etch_setup.setup(argparse.Namespace(from_source=True, plugin_zip=None, altium=None, dry_run=True,
                                            skip_plugin=False), log=lambda line: None)
    assert refused.value.code == "SOURCE_CHECKOUT_REQUIRED" and "BUILDING.md" in refused.value.hint

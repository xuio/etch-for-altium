"""project.package.apply / unpack core (ProjectPackageCore via ProviderDataCli): manifest, determinism, read-back and
path safety of the release bundle."""
import hashlib
import json
import zipfile
from pathlib import Path

from tests.providerdata_cli import run_json


def _project(root: Path) -> dict:
    proj = root / "proj"
    (proj / "lib").mkdir(parents=True)
    (proj / "Demo.PrjPcb").write_text("[Design]\n")
    (proj / "Power.SchDoc").write_bytes(b"sheet-a")
    (proj / "Board.PcbDoc").write_bytes(b"board" * 100)
    (proj / "lib" / "Demo.SchLib").write_bytes(b"lib")
    out = root / "fab"
    (out / "gerber").mkdir(parents=True)
    (out / "gerber" / "Board.GTL").write_text("G04*\n")
    (out / "Board.DRL").write_text("M48\n")
    members = [
        {"path": str(proj / "Power.SchDoc"), "role": "document", "kind": "SCHDOC"},
        {"path": str(proj / "Board.PcbDoc"), "role": "document", "kind": "PCBDOC"},
        {"path": str(proj / "lib" / "Demo.SchLib"), "role": "library", "kind": "SCHLIB"},
    ]
    return {"project": str(proj / "Demo.PrjPcb"), "members": members, "outputs": str(out)}


def test_bundle_manifest_readback_and_determinism(tmp_path):
    spec = _project(tmp_path)
    first, second, verify = run_json("project-package", [
        {"op": "build", **spec, "archive": str(tmp_path / "a.zip")},
        {"op": "build", **spec, "archive": str(tmp_path / "b.zip")},
        {"op": "verify", "archive": str(tmp_path / "a.zip")},
    ])
    assert first == second
    assert (tmp_path / "a.zip").read_bytes() == (tmp_path / "b.zip").read_bytes()
    assert first["schema"] == "org.etch.project-package" and first["project"] == "Demo.PrjPcb"
    rows = {row["path"]: row for row in first["files"]}
    assert list(rows) == sorted(rows)
    assert set(rows) == {"project/Demo.PrjPcb", "project/Power.SchDoc", "project/Board.PcbDoc", "project/lib/Demo.SchLib",
                         "outputs/Board.DRL", "outputs/gerber/Board.GTL"}
    assert rows["project/lib/Demo.SchLib"]["role"] == "library" and rows["outputs/Board.DRL"]["role"] == "output"
    assert rows["project/Board.PcbDoc"]["sha256"] == "sha256:" + hashlib.sha256(b"board" * 100).hexdigest()
    assert str(tmp_path) not in json.dumps(first)
    assert verify["verified"] is True and verify["files"] == 6 and verify["package_hash"] == first["package_hash"]
    with zipfile.ZipFile(tmp_path / "a.zip") as archive:
        assert sorted(archive.namelist()) == sorted([*rows, "manifest.json"])


def test_unpack_round_trip_and_refusals(tmp_path):
    spec = _project(tmp_path)
    archive = str(tmp_path / "a.zip")
    (tmp_path / "busy").mkdir()
    (tmp_path / "busy" / "x").write_text("x")
    build, unpack, busy, again = run_json("project-package", [
        {"op": "build", **spec, "archive": archive},
        {"op": "unpack", "archive": archive, "destination": str(tmp_path / "copy")},
        {"op": "unpack", "archive": archive, "destination": str(tmp_path / "busy")},
        {"op": "build", **spec, "archive": archive},
    ])
    assert unpack["project_path"] == str(tmp_path / "copy" / "project" / "Demo.PrjPcb")
    assert (tmp_path / "copy" / "project" / "lib" / "Demo.SchLib").read_bytes() == b"lib"
    assert (tmp_path / "copy" / "outputs" / "gerber" / "Board.GTL").read_text() == "G04*\n"
    assert busy == {"error": "UNPACK_ROOT_NOT_EMPTY"}
    assert again == {"error": "PACKAGE_EXISTS"}


def test_path_safety(tmp_path):
    spec = _project(tmp_path)
    proj = Path(spec["project"]).parent
    results = run_json("project-package", [
        {"op": "build", **spec, "archive": str(proj / "inside.zip")},
        {"op": "build", **spec, "archive": str(Path(spec["outputs"]) / "inside.zip")},
        {"op": "build", **spec, "members": [{"path": str(proj / "Power.SchDoc"), "role": "output", "kind": "X"}],
         "archive": str(tmp_path / "r.zip")},
        {"op": "build", **spec, "members": [{"path": "/nonexistent-etch-root/Lib.SchLib", "role": "library", "kind": "SCHLIB"}],
         "archive": str(tmp_path / "d.zip")},
        {"op": "entry", "name": "../evil"}, {"op": "entry", "name": "C:\\evil"}, {"op": "entry", "name": "/abs"},
        {"op": "entry", "name": "a\\b.SchDoc"},
    ])
    assert results[:7] == [{"error": "PACKAGE_INSIDE_PROJECT"}, {"error": "PACKAGE_INSIDE_OUTPUTS"},
                           {"error": "PACKAGE_ROLE_INVALID"}, {"error": "PACKAGE_ROOT_UNSAFE"},
                           {"error": "PACKAGE_ENTRY_UNSAFE"}, {"error": "PACKAGE_ENTRY_UNSAFE"}, {"error": "PACKAGE_ENTRY_UNSAFE"}]
    assert results[7] == "a/b.SchDoc"
    assert not any(tmp_path.glob("*.zip*"))


def test_members_outside_the_project_folder_keep_their_relative_place(tmp_path):
    work = tmp_path / "work"
    spec = _project(work)
    shared = work / "EtchShared.PcbLib"
    shared.write_bytes(b"pcblib")
    spec["members"].append({"path": str(shared), "role": "library", "kind": "PCBLIB"})
    build, inside, unpack = run_json("project-package", [
        {"op": "build", **spec, "archive": str(tmp_path / "bundle" / "a.zip")},
        {"op": "build", **spec, "archive": str(work / "a.zip")},
        {"op": "unpack", "archive": str(tmp_path / "bundle" / "a.zip"), "destination": str(tmp_path / "copy")},
    ])
    assert build["project"] == "proj/Demo.PrjPcb"
    assert {row["path"] for row in build["files"] if row["role"] == "library"} == {"project/EtchShared.PcbLib", "project/proj/lib/Demo.SchLib"}
    assert inside == {"error": "PACKAGE_INSIDE_PROJECT"}
    assert unpack["project_path"] == str(tmp_path / "copy" / "project" / "proj" / "Demo.PrjPcb")
    assert (tmp_path / "copy" / "project" / "EtchShared.PcbLib").read_bytes() == b"pcblib"


def test_tampered_and_slipping_archives_are_refused(tmp_path):
    spec = _project(tmp_path)
    good = tmp_path / "a.zip"
    run_json("project-package", [{"op": "build", **spec, "archive": str(good)}])
    with zipfile.ZipFile(good) as source:
        entries = {name: source.read(name) for name in source.namelist()}
    tampered = tmp_path / "t.zip"
    with zipfile.ZipFile(tampered, "w") as target:
        for name, data in entries.items():
            target.writestr(name, b"changed" if name == "project/Power.SchDoc" else data)
    manifest = json.loads(entries["manifest.json"])
    manifest["files"].append({"path": "../escape.txt", "role": "output", "kind": "TXT", "bytes": 1,
                              "sha256": "sha256:" + hashlib.sha256(b"x").hexdigest()})
    slip = tmp_path / "s.zip"
    with zipfile.ZipFile(slip, "w") as target:
        for name, data in entries.items():
            target.writestr(name, json.dumps(manifest).encode() if name == "manifest.json" else data)
        target.writestr("../escape.txt", b"x")
    extra = tmp_path / "e.zip"
    with zipfile.ZipFile(extra, "w") as target:
        for name, data in entries.items():
            target.writestr(name, data)
        target.writestr("project/undeclared.SchDoc", b"y")
    results = run_json("project-package", [
        {"op": "verify", "archive": str(tampered)},
        {"op": "unpack", "archive": str(slip), "destination": str(tmp_path / "slip")},
        {"op": "verify", "archive": str(extra)},
    ])
    assert results == [{"error": "PACKAGE_HASH_MISMATCH"}, {"error": "PACKAGE_ENTRY_UNSAFE"},
                       {"error": "PACKAGE_ENTRY_SET_MISMATCH"}]
    assert not (tmp_path / "escape.txt").exists()

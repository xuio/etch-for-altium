"""Two native classes may share a name across member kinds (Altium's Bluetooth Sentinel example has such a pair):
the PcbDoc mirror must still give every class its own address, identically in the Python and C# codecs."""
import json
import os
import subprocess
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import VERSION, read_collections
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, project

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"


def _snapshot(order=(7, 3)):
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "document_id": "a.PcbDoc", "path": "C:/x/a.PcbDoc",
            "native_sha256": "sha256:" + "0" * 64,
            "classes": [{"name": "Shared", "class_kind": "native", "native_member_kind": kind, "members": [],
                         "native_unique_id": f"u{kind}"} for kind in order]}


def _class_addresses(collections):
    return sorted((row["address"], row["altium"]["properties"]["native_member_kind"])
                  for rows in collections.values() for row in rows if row["address"].startswith("pcb/class/"))


def test_same_name_classes_get_distinct_stable_addresses():
    first = _class_addresses(project(_snapshot())["bundle_input"]["collections"])
    assert len({address for address, _ in first}) == 2
    # input order does not matter, and the lower member kind keeps the plain address of earlier releases
    assert first == _class_addresses(project(_snapshot((3, 7)))["bundle_input"]["collections"])
    plain = next(address for address, kind in first if kind == 3)
    assert plain == "pcb/class/" + __import__("hashlib").sha256(b"native:Shared").hexdigest()[:20]


def test_csharp_codec_matches(tmp_path):
    if not CLI.exists():
        pytest.skip("ProviderDataCli Release build missing")
    source = tmp_path / "snapshot.json"
    source.write_text(json.dumps(_snapshot()))
    subprocess.run(["dotnet", str(CLI), "project-pcb-snapshot", "--snapshot", str(source), "--output", str(tmp_path / "b")],
                   check=True, capture_output=True, env={**os.environ, "DOTNET_ROLL_FORWARD": "Major"})
    native = read_collections(tmp_path / "b/manifest.json", tmp_path / "b")
    assert _class_addresses(native) == _class_addresses(project(_snapshot())["bundle_input"]["collections"])

"""Upgrade gate for the PcbDoc mirror codec (C04-TEXT7): a bundle cached by a host with a retired codec (2.7.0 in
1.8.10, before the layer-set projection change) must miss the pull cache and be re-projected in full, with identity
correlated from the prior; it is never reused. Both twins (Python pcb_mirror and the C# ProviderData CLI) run it.
"""
from __future__ import annotations

import json
import subprocess
from pathlib import Path

import pytest

from etch_for_altium import pcb_mirror
from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI

ROOT = Path(__file__).resolve().parents[1]
FIXTURE = json.loads((ROOT / "tests/fixtures/pcb-mirror-codec-fingerprints.json").read_text(encoding="utf-8"))
CURRENT = FIXTURE["current"]["provider_fingerprint"]
RETIRED = [row["provider_fingerprint"] for row in FIXTURE["retired"]]


def _snapshot(text: str) -> dict:
    row = {"unique_id": "TEXT0001", "ownership_index": 0, "family": "text", "layer_name": "Top Overlay", "locked": False,
           "geometry": {"at_nm": [1_000_000, 5_000_000], "text": text, "text_height_nm": 1_524_000,
                        "stroke_width_nm": 254_000, "rotation_udeg": 0}}
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"text": text}), "provider_fingerprint": qualified_hash({"provider": 1}),
            "free_primitives": [row]}


def _pull(tmp: Path, name: str, snapshot: dict, use_cli: bool, prior: Path | None = None) -> Path:
    out = tmp / name
    if not use_cli:
        prior_collections = read_collections(prior / "manifest.json", prior) if prior is not None else None
        build_bundle(project(snapshot, prior_collections)["bundle_input"], out)
        return out
    path = tmp / f"{name}.snapshot.json"
    path.write_text(json.dumps(snapshot))
    args = ["project-pcb-snapshot", "--snapshot", path, "--output", out]
    if prior is not None:
        args += ["--prior-manifest", prior / "manifest.json", "--prior-objects", prior]
    result = subprocess.run(["dotnet", str(LAZY_CLI), *map(str, args)], capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return out


def _retired_bundle(snapshot: dict, out: Path, fingerprint: str) -> Path:
    """The bundle a host with a retired codec cached for the same native file: same collections, its fingerprint."""
    source = project(snapshot)["bundle_input"]
    source["native"] = {**source["native"], "provider_fingerprint": fingerprint}
    build_bundle(source, out)
    return out


def test_fixture_pins_the_shipped_codec_and_every_retired_codec_differs():
    assert CURRENT == pcb_mirror.PROVIDER_FINGERPRINT, \
        "PcbDoc projection contract changed: bump the codec version in both twins and update the fixture"
    assert FIXTURE["current"]["version"] == "2.7.2"
    assert RETIRED and CURRENT not in RETIRED and len(set(RETIRED)) == len(RETIRED)


@pytest.mark.parametrize("use_cli", [False, True], ids=["python", "csharp"])
def test_both_twins_stamp_the_current_fingerprint(tmp_path: Path, use_cli: bool):
    bundle = _pull(tmp_path, "fresh", _snapshot("REV A"), use_cli)
    assert json.loads((bundle / "manifest.json").read_text())["native"]["provider_fingerprint"] == CURRENT


def test_pull_cache_hit_requires_the_current_provider_fingerprint():
    source = (ROOT / "native/managed-plugin/src/Etch.Plugin/PcbMirrorActions.cs").read_text(encoding="utf-8")
    hit = source[source.index("if (!JsonFields.Bool(parameters, \"force_refresh\", false)"):source.index("status = \"cache-hit\"")]
    assert '["provider_fingerprint"]?.GetValue<string>() == PcbMirrorCodec.ProviderFingerprint' in hit
    assert '["sha256"]?.GetValue<string>() == nativeHash' in hit and "== policyHash" in hit


@pytest.mark.parametrize("retired", RETIRED)
@pytest.mark.parametrize("use_cli", [False, True], ids=["python", "csharp"])
def test_a_retired_codec_bundle_is_re_projected_never_reused(tmp_path: Path, use_cli: bool, retired: str):
    snapshot = _snapshot("REV A")
    fresh = _pull(tmp_path, "fresh", snapshot, use_cli)
    stale = _retired_bundle(snapshot, tmp_path / "stale", retired)
    stale_manifest = json.loads((stale / "manifest.json").read_text())
    # Same native file and policy, only the codec differs: exactly the case the cache-hit test must reject.
    assert stale_manifest["native"]["sha256"] == json.loads((fresh / "manifest.json").read_text())["native"]["sha256"]
    assert stale_manifest["native"]["provider_fingerprint"] != pcb_mirror.PROVIDER_FINGERPRINT
    repulled = _pull(tmp_path, "repulled", snapshot, use_cli, prior=stale)
    manifest = json.loads((repulled / "manifest.json").read_text())
    assert manifest["native"]["provider_fingerprint"] == CURRENT
    assert manifest["content_hash"] != stale_manifest["content_hash"]
    # Identity is correlated from the prior (addresses kept), not minted afresh.
    addresses = lambda root: sorted(row["address"] for rows in read_collections(root / "manifest.json", root).values()
                                    for row in rows)
    assert addresses(repulled) == addresses(stale) == addresses(fresh)

"""The via mask/tenting seed is made in memory; the embedded seed library is only a fallback."""

import re
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/LibraryMutationActions.cs"


def _body(text: str, signature: str) -> str:
    start = text.index(signature)
    depth = 0
    for index in range(text.index("{", start), len(text)):
        depth += {"{": 1, "}": -1}.get(text[index], 0)
        if depth == 0:
            return text[start:index + 1]
    raise AssertionError(f"unterminated body: {signature}")


def test_capture_via_seeds_synthesizes_before_the_embedded_library():
    capture = _body(SOURCE.read_text(encoding="utf-8"), "CaptureViaSeeds(PCB.IPCB_ServerInterface server")
    synthesize = capture.index("SynthesizeViaSeed(server, required)")
    embedded = capture.index("GetManifestResourceStream(ProviderViaSeedResource)")
    assert synthesize < embedded


def test_synthesized_seed_writes_the_cache_before_the_modes_and_verifies_the_key():
    body = _body(SOURCE.read_text(encoding="utf-8"), "PCB.IPCB_Via? SynthesizeViaSeed(")
    cache = body.index("IPCB_ViaHelper.SetState_Cache(via, cache)")
    assert cache < body.index("SetState_SolderMaskExpansionMode(")
    assert cache < body.index("SetState_PasteMaskEnabled(")
    assert "eCacheManual" in body
    assert re.search(r"if \(ViaSeedKey\.From\(via\) != required\)\s*return null;", body)
    # A Primitive2 expansion setter alone does not hold on a via (live probe, Altium 26.12): only the cache does.
    assert "SetState_SolderMaskExpansion(" not in body

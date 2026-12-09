"""variant_edit names a library alternate the way Altium stores it (finding VARIANT-ALT-NAME-LOST).

Corpus (h4 alternate-refresh-*, 66/66 Kind=2 PrjPCB variation lines): Altium stores an alternate as
`AlternatePart=<the linked part's Comment>` next to `AltLibLink_LibIdentifierKind=Library Full Path` and the
full library path; the name follows a later Comment change in the library. A link by library file name with
the symbol reference as name (live par4, apply b634f9ad) reads back with an empty AlternatePart. So the edit
takes the alternate's library path and Comment from a native library.inspect (include_primitives) result.
"""

from __future__ import annotations

import json
from pathlib import Path

import pytest

from etch_for_altium.variant_edit import LIBRARY_IDENTIFIER_FULL_PATH, VariantEditError, build_desired, main
from test_variant_alternate_link import _row, _with_donor
from test_variant_comment_echo import CLI, _snapshot
from test_variant_convergence_component import _bundle


def inspect_result(path: str, component: str, comment: str | None) -> dict:
    """A library.inspect job (include_primitives) shaped like e17 9c4fe84c: Comment is an eParameter primitive."""
    primitives = [{"common": {"object_kind": "eDesignator"}, "specific": {"kind": "parameter", "name": "Designator", "value": "R?"}}]
    if comment is not None:
        primitives.append({"common": {"object_kind": "eParameter", "identifier": comment},
                           "specific": {"kind": "parameter", "name": "Comment", "value": comment}})
    return {"action": "library.inspect", "status": "succeeded", "result": {
        "path": path, "kind": "SchLib", "components": [{"name": component, "primitive_details_included": True, "primitives": primitives}]}}


# (library path, symbol reference, Comment): the h4 corpus line and the sl12 canary (library.inspect e17).
CORPUS = [
    ("C:\\AltiumAutomation\\codex-research\\h4\\alternate-attach02\\Basic.IntLib", "RES_0603", "100uF TAJB107M006RNJ"),
    ("C:\\Etch\\instances\\par4\\work\\variants\\sl12\\Libraries\\Basic.IntLib", "RES_0603", "680R"),
]


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("path", "symbol", "comment"), CORPUS)
def test_alternate_is_named_by_the_library_comment_and_linked_by_full_path(tmp_path, path, symbol, comment):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    build_desired(observed, {"variant": "Lite", "alternates": {"R2": symbol}}, tmp_path / "desired",
                  libraries=[inspect_result(path, symbol, comment)])
    row = _row(tmp_path / "desired", "R2")
    link = row["altium"]["properties"]["alternate_link"]
    assert row["spec"]["alternate_part"] == comment
    assert (link["identifier_kind"], link["library_identifier"], link["source_library"], link["symbol_reference"],
            link["design_item_id"]) == (LIBRARY_IDENTIFIER_FULL_PATH, path, "Basic.IntLib", symbol, symbol)


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("libraries", "message"), [
    ([], "needs a library.inspect"),                                                                  # no library read
    ([inspect_result("C:\\x\\Other.SchLib", "RES_0603", "1k")], "needs a library.inspect"),          # another library
    ([inspect_result("C:\\x\\Basic.IntLib", "RES_0402", "1k")], "needs a library.inspect"),          # part not in it
    ([inspect_result("C:\\x\\Basic.IntLib", "RES_0603", None)], "no Comment"),                       # no primitives/Comment
    ([inspect_result("C:\\x\\Basic.IntLib", "RES_0603", "=Value")], "no Comment"),                   # indirect Comment
    ([inspect_result("Basic.IntLib", "RES_0603", "1k")], "full path"),                               # not a full path
])
def test_alternate_without_a_resolvable_library_comment_is_refused(tmp_path, libraries, message):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    with pytest.raises(VariantEditError, match=message):
        build_desired(observed, {"variant": "Lite", "alternates": {"R2": "RES_0603"}}, tmp_path / "desired", libraries=libraries)


@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
def test_cli_reads_library_inspect_output_with_progress_lines(tmp_path, capsys):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    (tmp_path / "edit.json").write_text(json.dumps({"variant": "Lite", "alternates": {"R2": "RES_0603"}}), encoding="utf-8")
    lib = tmp_path / "lib.json"
    lib.write_text("etch: job 9c4f library.inspect queued\n" + json.dumps(inspect_result("C:\\x\\Basic.IntLib", "RES_0603", "680R")), encoding="utf-8")
    rc = main(["--observed", str(observed), "--edit", str(tmp_path / "edit.json"), "--output", str(tmp_path / "desired"), "--library", str(lib)])
    assert rc == 0, capsys.readouterr().err
    assert _row(tmp_path / "desired", "R2")["spec"]["alternate_part"] == "680R"


# Corpus (codex-research, 66/66 Kind=2 lines, e20 p20b): every alternate carries a ParamVariation
# `ParameterName=Comment|VariantValue=<AlternatePart>` for its designator. An alternate written without it
# (parameters {}) reads back with an empty AlternatePart after save/reopen (live par4, applies b634f9ad, c8133b90).
@pytest.mark.skipif(not CLI.exists(), reason="ProviderDataCli not built")
@pytest.mark.parametrize(("path", "symbol", "comment"), CORPUS)
def test_alternate_varies_comment_to_its_name(tmp_path, path, symbol, comment):
    observed = _bundle(tmp_path, "observed", _with_donor(_snapshot("22k")))
    build_desired(observed, {"variant": "Lite", "alternates": {"R2": symbol}}, tmp_path / "desired",
                  libraries=[inspect_result(path, symbol, comment)])
    assert _row(tmp_path / "desired", "R2")["spec"]["parameters"].get("Comment") == comment

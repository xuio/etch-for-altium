"""F05C: masks on non-pad primitives, unnamed regions and one number rule for content hashes.

- Python (library_state.content_hash) and the host (ProviderDocuments.Hash, used by library.state.plan) must hash
  numbers identically: an integral number is canonical as an integer, so a desired file with 60.0 is not
  LIBRARY_BUNDLE_HASH_STALE against the 60 the Python side hashed (live F05B: plan bb7a5fdf on par7).
- Altium regions are normally unnamed: converge must accept name "" (live F05B: converge 72909a57 FIELD_REQUIRED).
  Unnamed primitives are identified by unique_id, so the name is a plain field.
"""

import json
import subprocess

import pytest

from etch_for_altium import library_state
from providerdata_cli import LAZY_CLI

from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/LibraryMutationActions.cs"


def _host_hash(tmp_path, document: dict, mode: str = "stream") -> str:
    path = tmp_path / f"doc-{mode}.json"
    path.write_text(json.dumps(document), encoding="utf-8")
    out = subprocess.run(["dotnet", str(LAZY_CLI), "hash-document", "--input", str(path), "--mode", mode,
                          "--compare-legacy", "true"], check=True, capture_output=True, text=True).stdout
    return json.loads(out)["content_hash"]


@pytest.mark.parametrize("literal", ["60.0", "6e1", "6.0E1", "-0.0", "-40000.00"])
def test_integral_number_literals_hash_like_integers_on_both_sides(tmp_path, literal):
    integer = str(int(float(literal)))
    text = '{"kind":"fill","paste_mask_percent":%s,"nested":[%s,{"v":%s}]}'
    as_float = json.loads(text % (literal, literal, literal))
    as_int = json.loads(text % (integer, integer, integer))
    expected = library_state.content_hash(as_int)
    assert library_state.content_hash(as_float) == expected
    assert _host_hash(tmp_path, as_int) == expected
    assert _host_hash(tmp_path, as_float) == expected


def test_non_integral_numbers_are_not_rewritten_by_the_host(tmp_path):
    a = _host_hash(tmp_path, {"value": 60.5})
    b = _host_hash(tmp_path, {"value": 60})
    assert a != b


def test_unnamed_region_is_accepted_validated_and_compared():
    text = SOURCE.read_text(encoding="utf-8")
    assert 'RequiredString(item, "name");\n                JsonFields.Int(item, "region_kind");' not in text
    assert 'PresentString(item, "name");\n                JsonFields.Int(item, "region_kind");' in text
    assert 'region.SetState_Name(PresentString(item, "name"));' in text
    assert 'string.Equals(PresentString(expected, "name"), specific.GetProperty("name").GetString()' in text
    helper = text[text.index("private static string PresentString("):]
    helper = helper[:helper.index(";\n")]
    assert "IsNullOrWhiteSpace" not in helper and "FIELD_REQUIRED" in helper


STATE = SOURCE.parent / "LibraryStateActions.cs"


def test_paste_percent_on_non_pad_primitives_is_refused_at_plan_time():
    from etch_for_altium import etch_errors
    text = STATE.read_text(encoding="utf-8")
    body = text[text.index("private static void RequireComplete("):]
    body = body[:body.index("\n    }\n")]
    assert 'if (source == "desired")\n            RequirePastePercentOnPadsOnly(value);' in body
    check = text[text.index("private static void RequirePastePercentOnPadsOnly("):]
    check = check[:check.index("\n    }\n")]
    assert 'ContainsKey("paste_mask_percent")' in check and 'kind != "pad"' in check
    assert '"LIBRARY_PASTE_PERCENT_PAD_ONLY"' in check
    assert etch_errors.resolve("LIBRARY_PASTE_PERCENT_PAD_ONLY") is not None


READER = SOURCE.parent / "LibraryActions.cs"


def test_unnamed_region_reads_back_as_empty_name_not_null():
    """F05D: Altium returns a null name for an unnamed region. The reader emitted JSON null, the readback compared
    it ordinally to the planned "" and rolled back (live par7: converge 0cd3f6b7 and 8cf22d6e
    LIBRARY_PRIMITIVE_READBACK_MISMATCH; the same region named "F05Region" with masks converged, 2075b240)."""
    reader = READER.read_text(encoding="utf-8")
    region = reader[reader.index('["kind"] = "region",'):]
    assert region.index('["name"] = region.GetState_Name() ?? "",') < region.index('["region_kind"]')
    text = SOURCE.read_text(encoding="utf-8")
    compare = text[text.index('            case "region":\n                if (!string.Equals(PresentString(expected, "name")'):]
    assert compare.split("\n")[1].count('specific.GetProperty("name").GetString() ?? ""') == 1

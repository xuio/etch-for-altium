"""ECO-REASON2: a refused native ECO names each failed row's own Altium message.

When ChangeManager.ExecuteChanges returns false, the overlay's NATIVE_ECO_EXECUTION_REJECTED details carry
``failed_rows`` from the public helper PcbEcoActions.FailedModificationRows: per refused modification its index,
kind, affected object, verb, status and Altium's message (IModification2.GetErrorMessage, e.g.
"Add component: Footprint Not Found <name>"), capped at 20 rows with the full count and the omitted rest.
"""

from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native" / "managed-plugin" / "src" / "Etch.Plugin"


def _helper() -> str:
    eco = (PLUGIN / "PcbEcoActions.cs").read_text(encoding="utf-8")
    start = eco.index("internal static FailedModificationRowsReport FailedModificationRows(RT_Workspace.IChangeManager manager)")
    return eco[start:eco.index("internal interface IEcoRe")]


def test_failed_rows_helper_reads_altiums_message_per_refused_row() -> None:
    body = _helper()
    # The public SDK interface, through `as` (no `is` type test, no reflection).
    assert "as global::Changes.Interfaces.IModification2" in body
    for call in ("GetErrorMessage()", "GetVerbString()", "GetAffectedObjectDescriptorString()", "GetStatus()", "GetModificationKind()"):
        assert call in body, call
    for field in ('"index"', '"kind"', '"object"', '"verb"', '"status"', '"message"'):
        assert field in body, field
    # A row failed when Altium says so: a failed status or a message of its own.
    assert '.Contains("Failed", StringComparison.Ordinal)' in body and "!string.IsNullOrEmpty(message)" in body
    assert not re.search(r"\bis\s+(global::)?(Changes|RT_Workspace)\.", body)
    assert "BindingFlags" not in body and "GetType()" not in body
    # The overlay owns Safe<T> in the same partial class; the public helper must not redeclare it.
    assert "static T? Safe<T>(" not in body


def test_failed_rows_are_capped_and_counted() -> None:
    eco = (PLUGIN / "PcbEcoActions.cs").read_text(encoding="utf-8")
    assert "internal const int FailedModificationRowCap = 20;" in eco
    assert "internal sealed record FailedModificationRowsReport(JsonArray Rows, int Count, int Omitted, string Summary);" in eco
    body = _helper()
    assert "rows.Count < FailedModificationRowCap" in body
    assert "new FailedModificationRowsReport(rows, count, count - rows.Count," in body


def test_failed_rows_are_documented_and_changelogged() -> None:
    api = (ROOT / "docs" / "MANAGED-API.md").read_text(encoding="utf-8")
    section = api[api.index("Refused native ECO rows"):]
    section = section[: section.index("\n\n")]
    for field in ("failed_rows", "failed_row_count", "failed_rows_omitted", "index", "kind", "object", "verb", "status", "message"):
        assert field in section, field
    assert "Add component: Footprint Not Found" in section
    changelog = (ROOT / "CHANGELOG.md").read_text(encoding="utf-8")
    unreleased = changelog[: changelog.index("\n## 1.")]
    fixed = unreleased[unreleased.index("### Fixed"):]
    assert "failed_rows" in fixed and "FailedModificationRows" in fixed

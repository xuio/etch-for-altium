"""library.schema.plan checks a document's content_hash on the basis its writer used.

Bundles and library state are provider documents (library.refresh stamps them with the provider canonical hash);
component, symbol and release IR keep the library IR canonical form. Before the fix every bundle that
library.refresh had just written was refused STALE_CONTENT_HASH. Documents that are not library IR (the generic
schema-migration fixtures) are still refused, with the generic route named in the error."""
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SOURCE = (ROOT / "native/managed-plugin/src/Etch.Plugin/LibrarySchemaActions.cs").read_text(encoding="utf-8")


def _method(name: str) -> str:
    start = SOURCE.index(f"private static string {name}(") if f"private static string {name}(" in SOURCE else SOURCE.index(f"internal static object {name}(")
    end = SOURCE.index("\n    }\n", start)
    return SOURCE[start:end]


def test_provider_documents_are_hashed_with_the_provider_basis():
    predicate = re.search(r"private static bool ProviderHashed\(JsonObject value\) =>\s*(.+?);", SOURCE, re.S)
    assert predicate and "BundleSchema or StateSchema" in predicate.group(1)
    canonical = _method("CanonicalLibraryDocument")
    branch = canonical.index("if (ProviderHashed(value))")
    assert "ProviderDocuments.QualifiedHash(value)" in canonical[branch:]
    # The provider branch returns before the IR canonicalisation (which reorders nested arrays).
    assert canonical.index("return", branch) < canonical.index("CanonicalNode(value, null, true)")


def test_stale_hash_check_goes_through_the_dispatching_canonicaliser():
    check = SOURCE[SOURCE.index("private static void ValidateSuppliedContentHash"):]
    check = check[:check.index("\n    }\n")]
    assert "CanonicalLibraryDocument(value)" in check and "STALE_CONTENT_HASH" in check


def test_non_library_documents_name_the_generic_migration_route():
    plan = _method("PlanMigration")
    assert re.search(r'catch \(ApiException shape\) when \(shape\.Code is "UNKNOWN_FIELD" or "LIBRARY_REQUIRED_FIELD"', plan)
    assert 'route = "schema.migration.preview"' in plan
    # The error code is unchanged so existing clients keep matching it.
    assert "new ApiException(shape.HttpStatus, shape.Code," in plan

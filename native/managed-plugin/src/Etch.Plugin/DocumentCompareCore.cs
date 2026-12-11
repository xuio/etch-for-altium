using System;
using System.Collections.Generic;
using System.Linq;

namespace Etch.Plugin;

/// <summary>
/// Altium-free precheck for <c>project.documents.compare</c> (F25C). Live (Altium 26, par7): Altium's
/// document comparator opens a modal "Confirm" inside <c>IWSM_ProjectHelper.DoCompare</c> when the two
/// documents do not correspond: two different sheets (TOP vs MCU) and a same-named sheet with other
/// content both raised it, two copies of one sheet did not. etch never answers that modal; it refuses the
/// case before DoCompare when the documents share no object unique id, so the modal never opens.
/// </summary>
internal static class DocumentCompareCore
{
    internal const string NotCorrespondingCode = "COMPARE_DOCUMENTS_NOT_CORRESPONDING";

    /// <summary>Returns the number of shared object unique ids (ordinal, exact); 0 = 409 refusal.</summary>
    internal static int RequireCorresponding(string kind, IEnumerable<string?> firstIds, IEnumerable<string?> secondIds, string firstPath, string secondPath)
    {
        var first = Clean(firstIds);
        var second = Clean(secondIds);
        var shared = first.Count(second.Contains);
        if (shared == 0)
            throw new ApiException(409, NotCorrespondingCode,
                "The two documents share no object unique id, so Altium's comparator would open a modal Confirm (it does not treat them as versions of one document). Compare two versions of the same document (for example a copied project folder).",
                new { document_kind = kind, first_path = firstPath, second_path = secondPath, first_unique_ids = first.Count, second_unique_ids = second.Count, shared_unique_ids = 0 });
        return shared;
    }

    private static HashSet<string> Clean(IEnumerable<string?> ids) =>
        new(ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim()), StringComparer.Ordinal);
}

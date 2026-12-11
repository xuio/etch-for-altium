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

    /// <summary>Outcome of the precheck: id counts (-1 = id list unavailable), shared count (-1 = not
    /// evaluated) and the skip reason (null = the check ran).</summary>
    /// F25E: the two documents' own unique ids (SCH; null for PCB or when unavailable), diagnostic only.
    internal sealed record CompareIdCheck(int FirstIds, int SecondIds, int Shared, string? Skipped, string? FirstDocumentId = null, string? SecondDocumentId = null);

    /// <summary>F25D: runs the precheck when both id lists exist (409 when nothing is shared), else
    /// reports the skip reasons, so a job always says whether the check ran or why it did not.</summary>
    internal static CompareIdCheck Check(string kind, IEnumerable<string?>? firstIds, IEnumerable<string?>? secondIds, string? firstSkip, string? secondSkip, string firstPath, string secondPath, string? firstDocumentId = null, string? secondDocumentId = null)
    {
        if (firstIds is null || secondIds is null)
        {
            var reasons = new List<string>();
            if (firstIds is null)
                reasons.Add(string.IsNullOrWhiteSpace(firstSkip) ? "first_ids_null" : firstSkip!);
            if (secondIds is null)
                reasons.Add(string.IsNullOrWhiteSpace(secondSkip) ? "second_ids_null" : secondSkip!);
            return new CompareIdCheck(firstIds is null ? -1 : Clean(firstIds).Count, secondIds is null ? -1 : Clean(secondIds).Count, -1, string.Join("+", reasons), firstDocumentId, secondDocumentId);
        }
        var first = Clean(firstIds);
        var second = Clean(secondIds);
        var shared = RequireCorresponding(kind, first, second, firstPath, secondPath);
        return new CompareIdCheck(first.Count, second.Count, shared, null, firstDocumentId, secondDocumentId);
    }

    /// <summary>One-line job progress text for a precheck outcome.</summary>
    internal static string ProgressText(CompareIdCheck check) => check.Skipped is null
        ? $"Compare precheck: first {check.FirstIds} ids, second {check.SecondIds} ids, shared {check.Shared}{Documents(check)}"
        : $"Compare precheck skipped ({check.Skipped}): first {Count(check.FirstIds)} ids, second {Count(check.SecondIds)} ids{Documents(check)}";

    private static string Documents(CompareIdCheck check) => check.FirstDocumentId is null && check.SecondDocumentId is null
        ? ""
        : $", documents {check.FirstDocumentId ?? "-"} / {check.SecondDocumentId ?? "-"}";

    private static string Count(int value) => value < 0 ? "-" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Returns the number of shared object unique ids (ordinal, exact); 0 = 409 refusal.</summary>
    internal static int RequireCorresponding(string kind, IEnumerable<string?> firstIds, IEnumerable<string?> secondIds, string firstPath, string secondPath)
    {
        var first = Clean(firstIds);
        var second = Clean(secondIds);
        var shared = first.Count(second.Contains);
        if (shared == 0)
            throw new ApiException(409, NotCorrespondingCode,
                "The two documents share no object unique id, so Altium's comparator would open a modal Confirm (it does not treat them as versions of one document). Compare two versions of the same document (for example a copied project folder).",
                new { document_kind = kind, first_path = firstPath, second_path = secondPath, first_unique_ids = first.Count, second_unique_ids = second.Count, shared_unique_ids = 0, skipped = (string?)null });
        return shared;
    }

    private static HashSet<string> Clean(IEnumerable<string?> ids) =>
        new(ids.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!.Trim()), StringComparer.Ordinal);
}

using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>An OutJob validation output (DRC, ERC, differences, footprint comparison, ...) reports what it finds in
/// Altium's Messages panel, often as errors. After <c>outjob.run</c> returned success, <see cref="Apply"/> decides
/// whether the run's new native errors are proven findings of that run; only then the run stays succeeded and the
/// result carries <c>validation_findings</c>. When in doubt the run fails (NATIVE_MESSAGES_ERROR) and the reason is
/// returned. Proven means all of:
/// <list type="bullet">
/// <item>the action is <c>outjob.run</c>, its result says succeeded, and the Messages delta was read completely
/// (no truncated counts or rows; every new error row captured);</item>
/// <item>the run ran exactly one output, accepted, and it is a validation output (one validation output per container,
/// enforced at plan time, so its report cannot be overwritten by a sibling);</item>
/// <item>no new row is a <c>[Fatal Error]</c> (fatal_error_row; checked before the report, as the more specific cause);</item>
/// <item>the run wrote a fresh, non-empty report file (the <c>files</c> list holds only files this run wrote; Altium's
/// <c>Status Report.Txt</c> does not count), so a generator that failed to produce its report is not a finding;</item>
/// <item>every new row's Messages class is exactly <c>[Error]</c> or <c>[Warning]</c> (trimmed); the severity is never
/// taken from the text. A <c>[Fatal Error]</c> row fails the run (fatal_error_row), as does an empty, unknown or
/// <c>[Violation]</c> class (message_class_not_proven). One exception: BOM Checks writes each BOM violation with the
/// severity set in the project's BOM check options, so its <c>[Fatal Error]</c> rows are findings when the row is a
/// BOM violation row: source <c>BOM</c>, callback process exactly <c>ActiveBOM:CrossProbeWithDesignators</c>, and
/// its document's full path is one of the run project's own <c>.BomDoc</c> documents;</item>
/// <item>every new row's Messages source is the validation member's own generator or view name (never the
/// OutJob display name, which the user controls); for ERC, a <c>Compiler</c> row also counts when its document's full
/// path (the message's FullDocumentPath) is one of the run project's own documents, compared as full normalized
/// paths (never by file name; a bare name or a path outside that list fails the run).</item>
/// </list></summary>
public static class ValidationFindingsCore
{
    /// <summary>A new native error row: Messages panel class, source, text and document.</summary>
    public sealed record NativeError(string MessageClass, string Source, string Text, string Document, string CallbackProcess = "");

    /// <summary>The Messages callback process of a BOM violation row (it cross-probes to the row's designators).</summary>
    public const string BomViolationCallback = "ActiveBOM:CrossProbeWithDesignators";

    /// <summary>The Messages delta as captured: reported new error count, the captured rows, and whether any count or
    /// row list was truncated.</summary>
    public sealed record Capture(int NewErrorCount, bool Truncated, IReadOnlyList<NativeError> NewErrors);

    /// <summary>Adds <c>validation_findings</c> to <paramref name="result"/> and returns null when the new errors are
    /// proven findings; otherwise leaves the result alone and returns the refusal reason (the run must fail).</summary>
    public static string? Apply(string action, JsonObject? result, Capture capture, IReadOnlyCollection<string> projectDocuments)
    {
        var (findings, reason) = Classify(action, result, capture, projectDocuments);
        if (findings is null)
            return reason;
        result!["validation_findings"] = findings;
        return null;
    }

    public static (JsonObject? Findings, string Reason) Classify(string action, JsonNode? result, Capture capture, IReadOnlyCollection<string> projectDocuments)
    {
        if (action != "outjob.run")
            return (null, "not_outjob_run");
        if (result is not JsonObject run || run["status"]?.GetValue<string>() != "succeeded")
            return (null, "run_not_succeeded");
        if (capture.NewErrorCount <= 0 || capture.Truncated || capture.NewErrors.Count != capture.NewErrorCount)
            return (null, "messages_incomplete");
        var rows = (run["native_results"] as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
        if (rows.Length != 1 || rows[0]["accepted"]?.GetValue<bool>() != true)
            return (null, "not_single_validation_output");
        var generator = rows[0]["generator"]?.GetValue<string>();
        var member = OutputFamilyCore.Members.FirstOrDefault(item => item.Family == "validation" && generator is not null && OutputFamilyCore.SameGenerator(item, generator));
        if (member is null)
            return (null, "not_single_validation_output");
        var reports = (run["files"] as JsonArray)?.OfType<JsonObject>().Where(file =>
            !FileName(file["path"]?.GetValue<string>()).Equals("Status Report.Txt", StringComparison.OrdinalIgnoreCase)
            && (file["bytes"]?.GetValue<long>() ?? 0) > 0).ToArray() ?? [];
        var sources = new HashSet<string>(new[] { member.Generator, member.View }.Concat(member.Aliases ?? []), StringComparer.OrdinalIgnoreCase);
        var documents = new HashSet<string>(projectDocuments, StringComparer.OrdinalIgnoreCase);
        // A fatal row is the more specific cause, so it wins over a missing report (a generator that fails
        // often writes no report); no_fresh_report stays for runs with neither a report nor a fatal row.
        if (capture.NewErrors.Any(error => error.MessageClass.Contains("Fatal", StringComparison.OrdinalIgnoreCase)
                && !BomViolationRow(member, sources.Contains(error.Source.Trim()), error.MessageClass.Trim(), error, OutputFolderCore.FullPath(null, error.Document), documents)))
            return (null, "fatal_error_row");
        if (reports.Length == 0)
            return (null, "no_fresh_report");
        var findings = new JsonArray();
        foreach (var error in capture.NewErrors)
        {
            var messageClass = error.MessageClass.Trim();
            var own = sources.Contains(error.Source.Trim());
            var document = OutputFolderCore.FullPath(null, error.Document);
            if (messageClass.Contains("Fatal", StringComparison.OrdinalIgnoreCase))
            {
                if (!BomViolationRow(member, own, messageClass, error, document, documents))
                    return (null, "fatal_error_row");
            }
            else if (messageClass is not ("[Error]" or "[Warning]"))
                return (null, "message_class_not_proven");
            var ercCompiler = member.Type == "erc" && error.Source.Trim().Equals("Compiler", StringComparison.OrdinalIgnoreCase)
                && document is not null && documents.Contains(document);
            if (!own && !ercCompiler)
                return (null, "error_not_from_validation_output");
            findings.Add(new JsonObject
            {
                ["source"] = error.Source,
                ["message_class"] = error.MessageClass,
                ["text"] = error.Text,
                ["document"] = error.Document.Length == 0 ? null : error.Document,
            });
        }
        return (new JsonObject
        {
            ["count"] = capture.NewErrorCount,
            ["output_type"] = member.Type,
            ["authority"] = "native_messages",
            ["reports"] = new JsonArray(reports.Select(file => (JsonNode?)file["path"]?.GetValue<string>()).ToArray()),
            ["meaning"] = "Altium errors written by this run's validation output: design findings, not a run failure.",
            ["findings"] = findings,
        }, "findings");
    }

    /// <summary>A BOM Checks <c>[Fatal Error]</c> row that is a BOM violation (see the class summary).</summary>
    private static bool BomViolationRow(OutputFamilyCore.Member member, bool own, string messageClass, NativeError error, string? document, HashSet<string> documents) =>
        member.Type == "bom-checks" && own && messageClass == "[Fatal Error]" && error.Source.Trim() == "BOM"
        && error.CallbackProcess.Trim() == BomViolationCallback
        && document is not null && documents.Contains(document) && document.EndsWith(".BomDoc", StringComparison.OrdinalIgnoreCase);

    /// <summary>The full normalized paths of a project file's documents (<c>DocumentPath=</c> lines, relative ones
    /// resolved against the project's folder); a path that cannot be normalized is left out, so it never matches.</summary>
    public static string[] ProjectDocuments(string projectText, string projectPath)
    {
        var project = OutputFolderCore.FullPath(null, projectPath);
        var slash = project?.LastIndexOf('\\') ?? -1;
        if (project is null || slash < 0)
            return [];
        var folder = project[..slash];
        if (folder.EndsWith(':'))
            folder += "\\";
        return projectText.Split('\n').Select(line => line.Trim())
            .Where(line => line.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
            .Select(line => line["DocumentPath=".Length..].Trim()).Where(value => value.Length > 0)
            .Select(value => OutputFolderCore.FullPath(folder, value)).OfType<string>().ToArray();
    }

    private static string FileName(string? path) => (path ?? "").Replace('/', '\\').Split('\\')[^1].Trim();
    /// <summary>The file names Altium's <c>Status Report.Txt</c> says the run generated (its
    /// <c>Generated File[...]</c> lines), in report order, without duplicates. A name may itself hold a bracketed
    /// part: an output whose source is the project writes <c>[Project Physical Documents].dwg</c>, reported as
    /// <c>Generated File[[Project Physical Documents].dwg]</c>, so one level of inner brackets is kept whole.</summary>
    public static IReadOnlyList<string> ReportedFiles(string statusReportText) =>
        System.Text.RegularExpressions.Regex.Matches(statusReportText ?? "", @"Generated File\[((?:[^\[\]\r\n]|\[[^\[\]\r\n]*\])+)\]")
            .Select(match => match.Groups[1].Value.Trim()).Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>The reported files (see <see cref="ReportedFiles"/>) that are not under the run's output folder.
    /// <paramref name="existing"/> holds every file under that folder after the run, relative to it. A reported name
    /// with a folder part must match a relative path; a bare name matches any file of that name in the folder tree.
    /// Compared case-insensitively with '/' and '\' treated alike. A run whose report names a file that is not
    /// there must not succeed (reported_output_missing).</summary>
    public static IReadOnlyList<string> MissingReportedFiles(string statusReportText, IEnumerable<string> existing)
    {
        static string Norm(string value) => value.Replace('/', '\\').Trim().TrimStart('\\');
        var paths = existing.Select(Norm).ToArray();
        var names = paths.Select(value => value[(value.LastIndexOf('\\') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relative = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ReportedFiles(statusReportText).Where(reported =>
        {
            var name = Norm(reported);
            return name.Contains('\\') ? !relative.Contains(name) : !names.Contains(name);
        }).ToArray();
    }

}

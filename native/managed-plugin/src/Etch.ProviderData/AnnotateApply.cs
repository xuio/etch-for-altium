using System.Text.Json;
using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>Marks a string parameter that carries the error code of a refusal the method raises with the given HTTP
/// status. The action-parameter generator reads it to list the literal code passed at each call site.</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class ErrorStatusAttribute(int status) : Attribute
{
    public int Status { get; } = status;
}

/// <summary>Shared decisions of schematic.annotate.apply and pcb.reannotate.apply (no Altium types): the candidate-target
/// gate, the unsaved-document refusal, the plan-hash check and the close warnings.</summary>
public static class AnnotateApply
{
    /// <summary>Outside the candidate targets (a canaries folder or the daily work root, never a release root) a sealed
    /// approval is required, and these applies have no sealed-approval route yet: such a target is refused, and so is a
    /// call inside a composite (attributed) run.</summary>
    public static void RequireCandidateTargets(IEnumerable<string> files, Func<string, bool> isCandidate, bool inComposite, [ErrorStatus(403)] string code)
    {
        var outside = files.Where(path => !isCandidate(path)).ToArray();
        if (outside.Length != 0 || inComposite)
            throw new AnnotateRefusal(403, code, "A document lies outside the candidate targets (canaries or the daily work root); this apply needs approval there and is refused.", new { resources = outside });
    }

    /// <summary>The documents already open before the job (they are reopened after a rollback and never closed by the
    /// job). A document open with unsaved changes is refused before anything is opened or written.</summary>
    public static HashSet<string> OpenBefore(IEnumerable<(string Path, bool Open, bool Modified)> documents, string message)
    {
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in documents.Where(document => document.Open))
        {
            if (document.Modified)
                throw new AnnotateRefusal(409, "UNSAVED_DOCUMENT_CHANGES", message, new { path = document.Path });
            open.Add(document.Path);
        }
        return open;
    }

    /// <summary>The apply is bound to the plan it was given: a different plan hash (any document changed since planning)
    /// is refused before any backup or write.</summary>
    public static void RequirePlanHash(string expected, string actual, [ErrorStatus(409)] string code, string message)
    {
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new AnnotateRefusal(409, code, message, new { expected, actual });
    }

    /// <summary>Close failures of job-opened documents: warnings, one per document and code, kept on a success result
    /// and on an error alike.</summary>
    public sealed record ReopenFailure(string Path, string Error);

    /// <summary>After a rollback, reopens the documents the operator had open before the job: the written files that were
    /// open before and restored byte-exactly, in write order. A file whose restore failed is never reopened (it may still
    /// hold the edited copy). Used on the rolled-back path and on ROLLBACK_FAILED alike.</summary>
    public static (List<string> Reopened, List<ReopenFailure> Failed) ReopenRestored(IEnumerable<string> written, IEnumerable<string> restored, ISet<string> openBefore, Action<string> open)
    {
        var done = new HashSet<string>(restored, StringComparer.OrdinalIgnoreCase);
        var reopened = new List<string>();
        var failed = new List<ReopenFailure>();
        foreach (var file in written.Where(file => openBefore.Contains(file) && done.Contains(file)))
            try { open(file); reopened.Add(file); }
            catch (Exception error) { failed.Add(new(file, error.Message)); }
        return (reopened, failed);
    }

    public sealed class Warnings
    {
        private readonly List<JsonObject> items = [];

        public int Count => items.Count;

        public void Add(string code, string path, string error)
        {
            if (!items.Any(item => item["code"]!.GetValue<string>() == code && string.Equals(item["path"]!.GetValue<string>(), path, StringComparison.OrdinalIgnoreCase)))
                items.Add(new JsonObject { ["code"] = code, ["path"] = path, ["error"] = error });
        }

        public bool Has(string code, string path) =>
            items.Any(item => item["code"]!.GetValue<string>() == code && string.Equals(item["path"]!.GetValue<string>(), path, StringComparison.OrdinalIgnoreCase));

        /// <summary>The value (a result or an error's details) with a "warnings" array added; unchanged without warnings.
        /// A value that is not a JSON object is kept under "details".</summary>
        public object? AttachTo(object? value)
        {
            if (items.Count == 0)
                return value;
            var node = value is null ? null : value as JsonNode ?? JsonSerializer.SerializeToNode(value);
            var target = node as JsonObject ?? new JsonObject { ["details"] = node };
            target["warnings"] = new JsonArray([.. items.Select(item => (JsonNode?)item.DeepClone())]);
            return target;
        }
    }
}

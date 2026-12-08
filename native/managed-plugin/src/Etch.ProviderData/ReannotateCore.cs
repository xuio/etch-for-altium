using System.Globalization;
using System.Security.Cryptography;

namespace Etch.ProviderData;

/// <summary>A planned refusal of schematic.annotate / pcb.reannotate (status, code, message, details); the action maps it
/// to its API error unchanged.</summary>
public sealed class AnnotateRefusal(int status, string code, string message, object? details = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public object? Details { get; } = details;
}

/// <summary>pcb.reannotate planner (no Altium types). The PCB is renumbered with SchematicAnnotationCore (reset_all).
/// Schematic parts follow their PCB component through the component link: the last segment of the PCB component's
/// SourceUniqueId is the unique id of a schematic part; every part of that package (same designator, the schematic has
/// no duplicates) gets the new designator. A PCB component without a source link falls back to its designator text
/// only when no other PCB component links that package. Refusals: duplicate PCB designators, duplicate schematic
/// designators, a link that is not 1:1 (several PCB components on one schematic part, e.g. multi-channel), a linked
/// part whose designator differs from the PCB (project not in sync), and a schematic-only designator that would
/// collide with a new name.</summary>
public static class ReannotateCore
{
    public sealed record PcbPart(string StableId, int Side, string Designator, long X, long Y, string SourceUniqueId);
    public sealed record SchPart(string StableId, int Sheet, string Designator, int PartId, int PartCount, string LibReference);
    public sealed record SchChange(string StableId, int Sheet, string Before, string After, string Link);
    public sealed record Result(SchematicAnnotationCore.Result Pcb, IReadOnlyList<SchChange> Schematic, IReadOnlyList<string> Unmatched);

    public static Result Plan(IReadOnlyList<PcbPart> pcb, IReadOnlyList<SchPart>? sch, string order, int startIndex)
    {
        // Duplicates are refused before any map is built: numbered ones (they would be renumbered) and every other one
        // the schematic also carries (e.g. two LOGO), since a link by source id or by name would then be ambiguous.
        var schematicNames = sch?.Select(part => part.Designator).ToHashSet(StringComparer.Ordinal) ?? [];
        var duplicated = pcb.GroupBy(part => part.Designator, StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && (SchematicAnnotationCore.Prefix(group.Key) is not null || schematicNames.Contains(group.Key)))
            .Select(group => group.Key).Order(StringComparer.Ordinal).ToArray();
        if (duplicated.Length != 0)
            throw new AnnotateRefusal(409, "REANNOTATE_AMBIGUOUS_DESIGNATOR", "Duplicate PCB designators cannot be re-annotated; fix the duplicates first.", new { designators = duplicated });
        var parts = pcb.Select(part => new SchematicAnnotationCore.Part(part.StableId, part.Side, part.Designator, false, part.X, part.Y, 1, 1, "")).ToList();
        var result = SchematicAnnotationCore.Plan(parts, "reset_all", order, startIndex);
        if (sch is null)
            return new(result, [], []);
        var schAsParts = sch.Select(part => new SchematicAnnotationCore.Part(part.StableId, part.Sheet, part.Designator, false, 0, 0, part.PartId, part.PartCount, part.LibReference)).ToList();
        var schDuplicates = SchematicAnnotationCore.DuplicateLosers(schAsParts);
        if (schDuplicates.Count != 0)
            throw new AnnotateRefusal(409, "REANNOTATE_SCHEMATIC_DUPLICATE", "The schematic has duplicate designators; annotate the schematic and update the PCB first.",
                new { designators = sch.Where(part => schDuplicates.Contains(part.StableId)).Select(part => part.Designator).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() });
        var byId = sch.GroupBy(part => part.StableId, StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var byUid = new Dictionary<string, List<PcbPart>>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in pcb)
            if (LinkKey(part.SourceUniqueId) is { } key && byId.ContainsKey(key))
                (byUid.TryGetValue(key, out var list) ? list : byUid[key] = []).Add(part);
        var shared = byUid.Where(pair => pair.Value.Count > 1).Select(pair => new { schematic_id = pair.Key, pcb = pair.Value.Select(part => part.Designator).ToArray() }).ToArray();
        if (shared.Length != 0)
            throw new AnnotateRefusal(409, "REANNOTATE_LINK_NOT_ONE_TO_ONE", "Several PCB components link one schematic part (multi-channel or copied parts); re-annotate is refused.", new { links = shared });
        var mismatched = byUid.Select(pair => (Pcb: pair.Value[0], Sch: byId[pair.Key])).Where(link => link.Pcb.Designator != link.Sch.Designator)
            .Select(link => new { pcb = link.Pcb.Designator, schematic = link.Sch.Designator, schematic_id = link.Sch.StableId }).ToArray();
        if (mismatched.Length != 0)
            throw new AnnotateRefusal(409, "REANNOTATE_LINK_MISMATCH", "Linked PCB and schematic designators differ; synchronise the project (ECO) first.", new { links = mismatched });
        // Package designator -> linking PCB component; by source link first, then by designator text when unlinked.
        // Keys are unique: a linked package designator equals its PCB designator (checked above), and PCB designators the
        // schematic carries are unique (checked first).
        var linkedPackages = byUid.ToDictionary(pair => byId[pair.Key].Designator, pair => (Pcb: pair.Value[0], Link: "source-unique-id"), StringComparer.Ordinal);
        // Name fallback only for components without any source link; a link that resolves to no schematic part (the
        // part was deleted or replaced) never falls back to the name, which may now belong to another part.
        var unlinked = pcb.Where(part => LinkKey(part.SourceUniqueId) is null).ToArray();
        foreach (var part in unlinked)
        {
            if (!schematicNames.Contains(part.Designator))
                continue;
            if (linkedPackages.TryGetValue(part.Designator, out var other))
                throw new AnnotateRefusal(409, "REANNOTATE_LINK_NOT_ONE_TO_ONE", "A PCB component without a source link shares its designator with a linked schematic part.", new { designator = part.Designator, linked_pcb = other.Pcb.StableId, unlinked_pcb = part.StableId });
            linkedPackages[part.Designator] = (part, "designator");
        }
        var renames = result.Changes.ToDictionary(change => change.StableId, change => change.After, StringComparer.Ordinal);
        // Positional (no map keyed by part id): the parts of one package, or a sheet copy, may share a unique id.
        var changes = new List<SchChange>();
        var afterParts = new List<SchematicAnnotationCore.Part>(sch.Count);
        for (var index = 0; index < sch.Count; index++)
        {
            var part = sch[index];
            if (linkedPackages.TryGetValue(part.Designator, out var link) && renames.TryGetValue(link.Pcb.StableId, out var after) && after != part.Designator)
            {
                changes.Add(new(part.StableId, part.Sheet, part.Designator, after, link.Link));
                afterParts.Add(schAsParts[index] with { Designator = after });
            }
            else
                afterParts.Add(schAsParts[index]);
        }
        var collisions = SchematicAnnotationCore.DuplicateLosers(afterParts);
        if (collisions.Count != 0)
            throw new AnnotateRefusal(409, "REANNOTATE_SCHEMATIC_COLLISION", "A new PCB designator is already used by an unlinked schematic part.",
                new { designators = afterParts.Where(part => collisions.Contains(part.StableId)).Select(part => part.Designator).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray() });
        var linkedPcb = linkedPackages.Values.Select(link => link.Pcb.StableId).ToHashSet(StringComparer.Ordinal);
        var unmatched = result.Changes.Where(change => !linkedPcb.Contains(change.StableId)).Select(change => change.Before).Order(StringComparer.Ordinal).ToArray();
        return new(result, changes, unmatched);
    }

    /// <summary>What an apply reports: the PCB components renamed without a schematic partner come from the plan the write
    /// followed (the re-plan after the write is empty by construction, so its unmatched list is always empty); the
    /// readback passes only when the re-plan has no PCB and no schematic change.</summary>
    public static (IReadOnlyList<string> SchematicUnmatched, bool SecondPlanEmpty) ApplyReport(Result applied, Result second) =>
        (applied.Unmatched, second.Pcb.Changes.Count == 0 && second.Schematic.Count == 0);

    /// <summary>The schematic part id a PCB component links to: the last segment of its SourceUniqueId ("\A\B" -> "B").</summary>
    public static string? LinkKey(string? sourceUniqueId)
    {
        var key = (sourceUniqueId ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return string.IsNullOrEmpty(key) ? null : key;
    }

    /// <summary>Planned designators that the reopened documents do not carry (stable id, expected, actual).</summary>
    public static IReadOnlyList<(string StableId, string Expected, string? Actual)> ReadbackMismatches(IEnumerable<(string StableId, string After)> planned, IReadOnlyDictionary<string, string> now) =>
        [.. planned.Where(item => !now.TryGetValue(item.StableId, out var actual) || actual != item.After).Select(item => (item.StableId, item.After, now.TryGetValue(item.StableId, out var actual) ? actual : null))];

    /// <summary>Validated annotate scope: 1..500 distinct existing SchDoc paths.</summary>
    public static IReadOnlyList<string> Sheets(IReadOnlyList<string>? paths, string? project)
    {
        if ((paths is not null) == (project is not null))
            throw new AnnotateRefusal(400, "ANNOTATE_SCOPE_REQUIRED", "Give exactly one of paths (SchDocs) or project_path (PrjPcb).");
        List<string> sheets;
        if (project is not null)
        {
            if (!project.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase) || !File.Exists(project))
                throw new AnnotateRefusal(404, "PROJECT_NOT_FOUND", project);
            sheets = ProjectSchDocs(project);
        }
        else
            sheets = [.. paths!.Select(Path.GetFullPath)];
        if (sheets.Count == 0 || sheets.Count > 500)
            throw new AnnotateRefusal(400, "ANNOTATE_SCOPE_SIZE", "The scope must hold 1 to 500 SchDocs.", new { count = sheets.Count });
        if (sheets.Distinct(StringComparer.OrdinalIgnoreCase).Count() != sheets.Count)
            throw new AnnotateRefusal(400, "ANNOTATE_SCOPE_DUPLICATE", "A sheet is listed twice.");
        foreach (var sheet in sheets)
        {
            if (!sheet.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
                throw new AnnotateRefusal(400, "NOT_A_SCHDOC", sheet);
            if (!File.Exists(sheet))
                throw new AnnotateRefusal(404, "SCHDOC_NOT_FOUND", sheet);
        }
        return sheets;
    }

    /// <summary>The validated SchDocs of pcb.reannotate's project_path, in project order. Refuses a missing project, a
    /// project with a board-level annotation document (.Annotation: its PCB designators are physical designators mapped
    /// through that document, so writing them back to the schematic would break the mapping) and a listed SchDoc that is
    /// missing on disk (its linked PCB components would be renamed without back-annotation).</summary>
    public static List<string> ReannotateProjectSheets(string project)
    {
        if (!project.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase) || !File.Exists(project))
            throw new AnnotateRefusal(404, "PROJECT_NOT_FOUND", project);
        var documents = ProjectDocuments(project);
        var annotation = documents.FirstOrDefault(path => path.EndsWith(".Annotation", StringComparison.OrdinalIgnoreCase));
        if (annotation is not null)
            throw new AnnotateRefusal(409, "REANNOTATE_BOARD_LEVEL_ANNOTATION", "The project uses board-level annotation (an .Annotation document); its PCB designators are physical designators, so re-annotate with project_path is refused.", new { annotation });
        var sheets = documents.Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var sheet in sheets)
            if (!File.Exists(sheet))
                throw new AnnotateRefusal(404, "SCHDOC_NOT_FOUND", sheet);
        return sheets;
    }

    /// <summary>The SchDocs of a project file in project order (DocumentN sections).</summary>
    public static List<string> ProjectSchDocs(string project) =>
        [.. ProjectDocuments(project).Where(path => path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))];

    private static List<string> ProjectDocuments(string project)
    {
        var rows = new List<(int Order, string Path)>();
        string? section = null;
        foreach (var raw in File.ReadLines(project))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1];
                continue;
            }
            if (section is null || !section.StartsWith("Document", StringComparison.OrdinalIgnoreCase) || !int.TryParse(section[8..], NumberStyles.None, CultureInfo.InvariantCulture, out var order) || !line.StartsWith("DocumentPath=", StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = line[(line.IndexOf('=') + 1)..].Replace('\\', Path.DirectorySeparatorChar);
            rows.Add((order, Path.IsPathRooted(relative) ? Path.GetFullPath(relative) : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, relative))));
        }
        return [.. rows.OrderBy(row => row.Order).Select(row => row.Path)];
    }

    /// <summary>Copies every backup over its file and checks the original hash; returns the restored files in order.
    /// A file that cannot be restored byte-exactly does not stop the others: every file is tried, then an IOException
    /// lists the restored files (Data["restored"]) and every failure (Data["failed"]: path, error).</summary>
    public static List<string> Restore(IEnumerable<string> files, IReadOnlyDictionary<string, string> backups, IReadOnlyDictionary<string, string> hashes, Action<string>? beforeCopy = null)
    {
        var restored = new List<string>();
        var failed = new List<(string Path, string Error)>();
        foreach (var file in files)
        {
            try
            {
                beforeCopy?.Invoke(file);
                File.Copy(backups[file], file, true);
                if (!Sha256(file).Equals(hashes[file], StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch: " + file);
                restored.Add(file);
            }
            catch (Exception error)
            {
                failed.Add((file, error.Message));
            }
        }
        if (failed.Count == 0)
            return restored;
        var failure = new IOException(string.Join("; ", failed.Select(item => item.Error)));
        failure.Data["restored"] = restored.ToArray();
        failure.Data["failed"] = failed.Select(item => new Dictionary<string, string> { ["path"] = item.Path, ["error"] = item.Error }).ToArray();
        throw failure;
    }

    public static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

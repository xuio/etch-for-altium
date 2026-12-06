using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>
/// Passive schematic → PCB mapping for <c>altium.selection.get</c> (selection research S2/S6,
/// digest B-selection-C6). Reads only what the compiler already holds: it never compiles,
/// opens, loads or shows a document. One instance per snapshot; the flattened part roster and
/// the PCB <c>SourceUniqueId</c> index are built lazily and once, so a wire-only selection never
/// touches either (the research walked every board object for every component).
/// </summary>
internal sealed class SelectionMapping
{
    internal sealed record Logical(string[] nets);
    internal sealed record CompiledPart(string uid_path, string designator);
    internal sealed record Footprint(string document, string? unique_id, string source_unique_id, string? designator, string? source_hierarchical_path);
    /// <summary><c>status</c> is closed: <c>mapped|unmapped|ambiguous|no_pcb|unannotated</c>; <c>reason</c> carries the detail.</summary>
    internal sealed record Physical(string status, string? reason, string? pcb_document, string? footprint_unique_id, CompiledPart[] compiled_parts, Footprint[] footprints, int project_pcb_count, int loaded_pcb_count);
    internal sealed record Result(Logical logical, Physical physical);

    internal static readonly string[] Statuses = ["mapped", "unmapped", "ambiguous", "no_pcb", "unannotated"];

    private readonly IProject? _project;
    private readonly RT_Workspace.IDocument? _compiled;
    private readonly string? _missing;
    private Dictionary<string, List<IPart>>? _parts;
    private string[]? _boardPaths;
    private int _loadedBoards;
    private Dictionary<string, List<Footprint>>? _footprints;

    internal SelectionMapping(string path)
    {
        var workspace = DXP.GlobalVars.DXPWorkSpace;
        var logical = workspace is null ? null : IWorkspaceHelper.DM_GetDocumentFromPath((IWorkspace)(object)workspace, path);
        _project = logical is null ? null : IDocumentHelper.DM_Project(logical);
        _compiled = logical is null ? null : (RT_Workspace.IDocument)(object)logical;
        // Native load exposes compiled data with NeedsCompile=false (S2), so not_compiled is
        // effectively unreachable; it stays a fail-closed reason, never a compile trigger.
        _missing = logical is null ? "no_project_document" : _project is null ? "no_project" : _project.DM_NeedsCompile() ? "not_compiled" : null;
    }

    /// <summary>Compiled net names of one schematic object (ordinal, distinct). Shared by the
    /// snapshot and by locator re-validation, so both derive the record's <c>net</c> (and its
    /// fingerprint) the same way.</summary>
    internal string[] Nets(SCH.ISch_BasicContainer value)
    {
        if (_missing is not null || _compiled is null)
            return [];
        var strings = _compiled.DM_GetNetNamesForObject(value.GetState_Handle());
        return strings is null ? [] : Enumerable.Range(0, strings.GetCount()).Select(strings.GetItem).OfType<string>().Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>A record carries <c>net</c> only when the object maps to exactly one net.</summary>
    internal static string? SingleNet(string[] nets) => nets.Length == 1 ? nets[0] : null;

    internal Result For(SCH.ISch_GraphicalObject value, string? designator)
    {
        var logical = new Logical(Nets(value));
        // A pin, wire or label maps to a logical net only, never to a physical pad or channel (S2).
        if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
            return new(logical, Verdict("unmapped", "logical_only"));
        if (_missing is not null)
            return new(logical, Verdict("unmapped", _missing));
        if (string.IsNullOrWhiteSpace(designator) || designator.Contains('?'))
            return new(logical, Verdict("unannotated", "designator_unannotated"));
        var boards = BoardPaths();
        if (boards.Length == 0)
            return new(logical, Verdict("no_pcb", "no_pcb"));
        // Owner decision 5 (2026-10-04): physical mapping is v1 only for single-PCB designs.
        if (boards.Length > 1)
            return new(logical, Verdict("unmapped", "multiple_pcb_unverified"));
        if (_loadedBoards != boards.Length)
            return new(logical, Verdict("unmapped", "pcb_not_loaded"));
        // Compiled source handle → physical designators → flattened parts → full source UID
        // path (DM_UniqueId, e.g. \GOMNBIAW) → PCB SourceUniqueId. Never a designator-only match;
        // logical DM_UniqueIdPath returns $$$ and is not used.
        // Known S6 cause, unfixed in v1: on repeated-channel and multi-PCB fixtures the compiler
        // returned the handle's designator "U1" while the flattened parts carry the full part
        // designator (e.g. "U1A") plus the channel suffix, so the join finds no part and the
        // object fails closed as compiled_source_part_missing (S6 repeated04 e2992112, multiple05 47e56f96).
        var names = _compiled!.DM_GetPartDesignatorsForObject(value.GetState_Handle());
        var designators = names is null ? [] : Enumerable.Range(0, names.GetCount()).Select(names.GetItem).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var parts = PartIndex();
        var compiled = designators.SelectMany(name => parts.TryGetValue(name, out var found) ? found : [])
            .Select(part => new CompiledPart(part.DM_UniqueId() ?? "", part.DM_FullPhysicalDesignator() ?? ""))
            .Where(part => !string.IsNullOrWhiteSpace(part.uid_path) && part.uid_path != "$$$")
            .DistinctBy(part => (part.uid_path, part.designator)).OrderBy(part => part.uid_path, StringComparer.Ordinal).ThenBy(part => part.designator, StringComparer.Ordinal).ToArray();
        if (compiled.Length == 0)
            return new(logical, Verdict("unmapped", "compiled_source_part_missing", compiled));
        // Parts of one multipart component share their UID path; repeated channels do not.
        var paths = compiled.Select(part => part.uid_path).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length > 1)
            return new(logical, Verdict("unmapped", "multiple_compiled_source_instances", compiled));
        var footprints = FootprintIndex().TryGetValue(paths[0], out var peers) ? peers.ToArray() : [];
        if (footprints.Length > 1)
            return new(logical, Verdict("ambiguous", "ambiguous_pcb_footprint", compiled, footprints));
        if (footprints.Length == 0)
            return new(logical, Verdict("unmapped", "pcb_footprint_missing", compiled));
        return new(logical, Verdict("mapped", null, compiled, footprints) with { pcb_document = footprints[0].document, footprint_unique_id = footprints[0].unique_id });
    }

    private Physical Verdict(string status, string? reason, CompiledPart[]? compiled = null, Footprint[]? footprints = null) =>
        new(status, reason, null, null, compiled ?? [], footprints ?? [], _boardPaths?.Length ?? 0, _loadedBoards);

    /// <summary>Project PCB documents; a board counts as loaded only when the PCB server already holds it.</summary>
    private string[] BoardPaths()
    {
        if (_boardPaths is not null)
            return _boardPaths;
        _boardPaths = Enumerable.Range(0, _project!.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(_project, index)?.DM_FullPath()).OfType<string>()
            .Where(path => path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var server = PCB.GlobalVars.PCBServer;
        _loadedBoards = server is null ? 0 : _boardPaths.Count(path => PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) is not null);
        return _boardPaths;
    }

    /// <summary>Flattened parts by full physical designator. Only the designator is read for the
    /// whole roster; <c>DM_UniqueId</c> is called on matched parts only (a broader flattened
    /// roster walk crashed Altium once, S6 multiple02 c8870117).</summary>
    private Dictionary<string, List<IPart>> PartIndex()
    {
        if (_parts is not null)
            return _parts;
        _parts = new(StringComparer.Ordinal);
        var flattened = IProjectHelper.DM_DocumentFlattened(_project!);
        if (flattened is null)
            return _parts;
        for (var index = 0; index < flattened.DM_PartCount(); index++)
        {
            var part = (IPart)flattened.Internal_DM_Parts(index);
            var designator = part.DM_FullPhysicalDesignator();
            if (string.IsNullOrEmpty(designator))
                continue;
            if (!_parts.TryGetValue(designator, out var list))
                _parts[designator] = list = [];
            list.Add(part);
        }
        return _parts;
    }

    /// <summary>PCB components of every loaded project board, indexed once by SourceUniqueId
    /// (top-level iteration, components only; boards that are not loaded are counted, never opened).</summary>
    private Dictionary<string, List<Footprint>> FootprintIndex()
    {
        if (_footprints is not null)
            return _footprints;
        _footprints = new(StringComparer.Ordinal);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        foreach (var path in BoardPaths())
        {
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
            if (board is null)
                continue;
            var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
            try
            {
                iterator.SetState_FilterAll();
                for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                {
                    if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                        continue;
                    var component = (PCB.IPCB_Component)primitive;
                    var source = component.GetState_SourceUniqueId();
                    if (string.IsNullOrWhiteSpace(source) || source == "$$$")
                        continue;
                    if (!_footprints.TryGetValue(source, out var list))
                        _footprints[source] = list = [];
                    list.Add(new(path, string.IsNullOrWhiteSpace(component.GetState_UniqueId()) ? null : component.GetState_UniqueId(), source, component.GetState_SourceDesignator(), component.GetState_SourceHierarchicalPath()));
                }
            }
            finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        }
        return _footprints;
    }

    /// <summary>Owning project of a document and its active variant, read passively.</summary>
    internal static (string? project, string? variant) ProjectContext(string path)
    {
        var workspace = DXP.GlobalVars.DXPWorkSpace;
        var logical = workspace is null ? null : IWorkspaceHelper.DM_GetDocumentFromPath((IWorkspace)(object)workspace, path);
        var project = logical is null ? null : IDocumentHelper.DM_Project(logical);
        var variant = project is null ? null : IProjectHelper.DM_CurrentProjectVariant(project);
        return (project?.DM_ProjectFullPath(), variant?.DM_Description());
    }
}

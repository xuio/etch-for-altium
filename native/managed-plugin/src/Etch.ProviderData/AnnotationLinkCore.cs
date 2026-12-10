namespace Etch.ProviderData;

/// <summary>
/// Expected PCB-schematic link per side after an annotation/swap apply (host-independent core of the
/// plugin's <c>AnnotationSwapActions.VerifyLinks</c>). The schematic side is the full physical part
/// designator (multipart "U1A"), the PCB side the component designator ("U1"). An annotate replaces the
/// designator the plan's <c>from</c> names (execution refuses unless it equals the native
/// <c>DM_LogicalDesignator</c> / original physical designator) with <c>to</c>; whatever native text followed
/// it on a side (the part suffix "A", a channel suffix) stays. Single-part components have no suffix, so
/// both sides become <c>to</c> exactly as before.
/// </summary>
public static class AnnotationLinkCore
{
    public sealed record Link(string Designator, string PcbDesignator);

    public sealed record Mismatch(string Uid, string ExpectedSchematic, string ExpectedPcb, string Schematic, string Pcb);

    /// <summary>Expected value of one side after annotating <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static string Annotated(string before, string from, string to) =>
        from.Length > 0 && before.StartsWith(from, StringComparison.OrdinalIgnoreCase) ? to + before[from.Length..] : to;

    /// <summary>First link whose sides differ from their expected values, or null when every link matches.</summary>
    public static Mismatch? FirstMismatch(IReadOnlyDictionary<string, Link> before, IReadOnlyDictionary<string, Link> after,
        IReadOnlyDictionary<string, (string From, string To)> annotations)
    {
        foreach (var (uid, link) in after)
        {
            var prior = before[uid];
            var annotated = annotations.TryGetValue(uid, out var annotation);
            var expectedSchematic = annotated ? Annotated(prior.Designator, annotation.From, annotation.To) : prior.Designator;
            var expectedPcb = annotated ? Annotated(prior.PcbDesignator, annotation.From, annotation.To) : prior.PcbDesignator;
            if (!link.Designator.Equals(expectedSchematic, StringComparison.OrdinalIgnoreCase) || !link.PcbDesignator.Equals(expectedPcb, StringComparison.OrdinalIgnoreCase))
                return new Mismatch(uid, expectedSchematic, expectedPcb, link.Designator, link.PcbDesignator);
        }
        return null;
    }

    /// <summary>PCB component source UID without surrounding blanks and the leading path separator.</summary>
    public static string Stable(string? value) => (value ?? "").Trim().TrimStart('\\');

    /// <summary>Last segment of a hierarchical PCB UID ("SHEET\SUB\COMP" -> "COMP").</summary>
    public static string Leaf(string? value)
    {
        var uid = Stable(value);
        var split = uid.LastIndexOf('\\');
        return split < 0 ? uid : uid[(split + 1)..];
    }

    /// <summary>
    /// Schematic UID each PCB component source UID links to. A hierarchical board stores the sheet-symbol path
    /// ("SHEET\SUB\COMP") while the schematic part carries only its own UID ("COMP"). A PCB UID the schematic
    /// carries exactly maps to itself; otherwise to its leaf when the schematic carries the leaf, no PCB UID equals
    /// the leaf and no other PCB UID shares it (a repeated channel is ambiguous and stays unmapped, so the link
    /// checks report it); otherwise to itself.
    /// </summary>
    public static Dictionary<string, string> SchematicKeys(IEnumerable<string> pcbUids, IEnumerable<string> schematicUids)
    {
        var schematic = schematicUids.Select(Stable).Where(uid => uid.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pcb = pcbUids.Select(Stable).Where(uid => uid.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var exact = pcb.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var leafCount = pcb.GroupBy(uid => Leaf(uid), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return pcb.ToDictionary(uid => uid, uid =>
        {
            if (schematic.Contains(uid))
                return uid;
            var leaf = Leaf(uid);
            return !leaf.Equals(uid, StringComparison.OrdinalIgnoreCase) && schematic.Contains(leaf) && !exact.Contains(leaf) && leafCount[leaf] == 1 ? leaf : uid;
        }, StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>
    /// Which compiled-net pins belong to the schematic target part. The flattened (compiled) document carries the
    /// sheet-symbol path ("SHEET\COMP") while the plan target is the schematic part UID ("COMP"): a pin matches when
    /// its UID maps to the target under <see cref="SchematicKeys"/> over the net's pin UIDs, so an exact UID wins and a
    /// leaf shared by several pins on the net (a repeated channel) matches none.
    /// </summary>
    public static bool[] TargetPins(IReadOnlyList<string> pinUids, string targetUid, IEnumerable<string> schematicUids)
    {
        var target = Stable(targetUid);
        var keys = SchematicKeys(pinUids, schematicUids.Append(target));
        return pinUids.Select(uid => target.Length > 0 && keys.TryGetValue(Stable(uid), out var key) && key.Equals(target, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    /// <summary>One schematic part as the link checks see it (<c>Designator</c> = full physical designator, "U1A").</summary>
    public readonly record struct SchematicPart(string Uid, string Designator, int PartId, int MaxPartCount);

    /// <summary>Component designator of one gate: the full physical designator carries the gate suffix on
    /// multipart parts (U11A, U11B, U1AA = part 27), so the suffix that matches the part id is stripped;
    /// a designator without that suffix (all gates named U2) is returned unchanged.</summary>
    public static string ComponentDesignator(string full, int partId, int maxPartCount)
    {
        if (maxPartCount < 2 || partId < 1 || full.Length == 0)
            return full;
        var suffix = "";
        for (var n = partId; n > 0; n = (n - 1) / 26)
            suffix = (char)('A' + (n - 1) % 26) + suffix;
        return full.Length > suffix.Length && full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? full[..^suffix.Length] : full;
    }

    /// <summary>
    /// Whether schematic part <paramref name="uid"/>, which the board does not carry itself, is linked through its
    /// multipart component: the board carries exactly one sibling gate (same component designator) and that PCB
    /// component's designator is the component designator ("U1", never the gate's full "U1A": PINSWAP17's 37 blockers). <paramref name="pcb"/> maps schematic-key-space UIDs
    /// (<see cref="SchematicKeys"/>) to PCB designators.
    /// </summary>
    public static bool LinkedThroughSibling(string uid, IReadOnlyCollection<SchematicPart> parts, IReadOnlyDictionary<string, string> pcb)
    {
        var owner = parts.FirstOrDefault(part => part.Uid.Equals(uid, StringComparison.OrdinalIgnoreCase));
        if (owner.Uid is null || owner.MaxPartCount < 2)
            return false;
        var component = ComponentDesignator(owner.Designator, owner.PartId, owner.MaxPartCount);
        var linked = parts.Where(part => part.MaxPartCount > 1 && ComponentDesignator(part.Designator, part.PartId, part.MaxPartCount).Equals(component, StringComparison.OrdinalIgnoreCase) && pcb.ContainsKey(part.Uid))
            .Select(part => part.Uid).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return linked.Length == 1 && pcb[linked[0]].Equals(component, StringComparison.OrdinalIgnoreCase);
    }
}

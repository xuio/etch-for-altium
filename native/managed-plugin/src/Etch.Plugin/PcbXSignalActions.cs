using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;
using RTP = RT_PCB;

namespace Etch.Plugin;

/// <summary>
/// xSignals (Altium's native board pin pairs): pcb.xsignals.plan (read-only; without a request it is the census) and
/// pcb.xsignals.apply (hash-bound). Desired xSignals come from explicit pins ("U1-5") and/or the between-components
/// expansion (every net that joins exactly one pad of the source to exactly one pad of a destination); xSignal classes
/// get exact member sets. Apply writes through IPCB_Board.GetState_PinPairsManager (create from pads, rename, delete)
/// and xSignal-kind IPCB_ObjectClass objects, saves, reopens and re-plans to empty, and restores the file otherwise.
/// Both rule systems are detected and reported; nothing is converted.
/// </summary>
internal static class PcbXSignalActions
{
    static readonly string[] PlanFields = ["path", "xsignals", "between_components", "classes", "limit"];
    static PCB.TClassMemberKind XSignalClassKind => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Signal");

    internal sealed record Pin(string Descriptor, string Component, string Pad, string UniqueId, string? Net, PCB.IPCB_Pad Native);
    internal sealed record Existing(string Name, string[] Pins, string[] PinUniqueIds, PCB.IPCB_PinPair Native);
    internal sealed record Change(string Op, string Name, string? ExistingName, string[] Pins, string? Source);
    internal sealed record ClassChange(string Op, string Name, string[] Members, string[] Before);
    internal sealed record Plan(Change[] Changes, ClassChange[] Classes, object[] Blockers, object[] Skipped)
    {
        internal int ChangeCount => Changes.Count(c => c.Op != "noop") + Classes.Count(c => c.Op != "noop");
    }

    internal static object PlanAction(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.xsignals.plan params", PlanFields);
        var context = PcbTopologyActions.Open(client, parameters);
        var plan = Compute(context.Board, parameters);
        return new
        {
            schema = "org.etch.pcb-xsignals-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            rule_system = PcbRuleSystem.Of(context.Board),
            status = plan.Blockers.Length > 0 ? "blocked" : plan.ChangeCount == 0 ? "noop" : "planned",
            change_count = plan.ChangeCount,
            plan = ToJson(plan),
            current = Report(context.Board, Limit(parameters)),
            authority = "native IPCB_Board.GetState_PinPairsManager pin pairs (xSignals) and xSignal-kind IPCB_ObjectClass readback compared with the desired xSignals and classes"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.xsignals.apply params", [.. PlanFields, "expected_sha256"]);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var plan = Compute(context.Board, parameters);
        if (plan.Blockers.Length > 0)
            throw new ApiException(409, "XSIGNALS_PLAN_BLOCKED", "The plan has blockers; nothing was changed.", new { plan = ToJson(plan) });
        var ruleSystem = PcbRuleSystem.Of(context.Board);
        if (plan.ChangeCount == 0)
            return new { status = "noop", path = context.Path, rule_system = ruleSystem, output_sha256 = PcbTopologyActions.Hash(context.Path), plan = ToJson(plan) };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try { Write(context, plan); }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var after = Compute(reopened, parameters);
            if (after.ChangeCount != 0 || after.Blockers.Length != 0)
                throw new ApiException(422, "XSIGNALS_READBACK_MISMATCH", "The xSignals did not match the desired state after save/reopen.", new { residual = ToJson(after), current = Report(reopened, Limit(parameters)) });
            return new
            {
                status = "applied",
                path = context.Path,
                rule_system = ruleSystem,
                backup,
                input_sha256 = expected,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                plan = ToJson(plan),
                replan_change_count = after.ChangeCount,
                current = Report(reopened, Limit(parameters)),
                authority = "AD26 IPCB_Board.GetState_PinPairsManager: IPCB_PinPairsManager.CreateFromPins(pads) / Delete, IPCB_PinPair.SetState_Name; PCBClassFactoryByClassMember(eClassMemberKind_Signal) RemoveAllMembers/AddMemberByName; safe-save/close/reopen, re-plan to empty"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_XSIGNALS_ROLLED_BACK"); throw; }
    }

    static int Limit(JsonElement parameters)
    {
        var limit = JsonFields.Int(parameters, "limit", 200);
        return limit is < 1 or > 10000 ? throw new ApiException(400, "LIMIT_INVALID", "limit must be 1..10000.") : limit;
    }

    static PCB.IPCB_PinPairsManager Manager(PCB.IPCB_Board board) => PCB.IPCB_BoardHelper.GetState_PinPairsManager(board)
        ?? throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_UNAVAILABLE", "Altium did not expose the board's native pin-pairs (xSignals) manager.");

    static string Designator(PCB.IPCB_Component component) => PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "";

    /// <summary>Every component-owned pad keyed by "Designator-Pad" (case-insensitive).</summary>
    static Dictionary<string, Pin> Pins(PCB.IPCB_Board board)
    {
        var result = new Dictionary<string, Pin>(StringComparer.OrdinalIgnoreCase);
        foreach (var primitive in PcbTopologyActions.Objects(board).Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")))
        {
            if (PCB.IPCB_PrimitiveHelper.GetState_Component(primitive) is not PCB.IPCB_Component component)
                continue;
            var pad = (PCB.IPCB_Pad)primitive;
            var designator = Designator(component);
            var name = pad.GetState_Name() ?? "";
            if (designator.Length == 0 || name.Length == 0)
                continue;
            result.TryAdd(designator + "-" + name, new Pin(designator + "-" + name, designator, name, primitive.GetState_UniqueId() ?? "", RoomActions.NetName(primitive), pad));
        }
        return result;
    }

    static Existing[] Pairs(PCB.IPCB_Board board, Dictionary<string, Pin> pins)
    {
        var byId = pins.Values.Where(p => p.UniqueId.Length > 0).GroupBy(p => p.UniqueId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var manager = Manager(board);
        var result = new List<Existing>();
        for (var i = 0; i < manager.GetState_PinPairsCount(); i++)
        {
            if (PCB.IPCB_PinPairsManagerHelper.GetState_PinPairs(manager, i) is not PCB.IPCB_PinPair pair)
                continue;
            var ids = Enumerable.Range(0, pair.GetState_PrimitivesCount()).Select(index => PCB.IPCB_PinPairHelper.GetPrimitives(pair, index))
                .Where(v => v is not null && v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePadObject")).Select(v => v!.GetState_UniqueId() ?? "").ToArray();
            var descriptors = ids.Select(id => byId.TryGetValue(id, out var pin) ? pin.Descriptor : "?" + id).ToArray();
            result.Add(new Existing(pair.GetState_Name() ?? "", descriptors, ids, pair));
        }
        return [.. result];
    }

    static PCB.IPCB_ObjectClass[] Classes(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board)
        .Where(v => v.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
        .Where(v => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(v) == XSignalClassKind).ToArray();

    static string[] Members(PCB.IPCB_ObjectClass value)
        => Enumerable.Range(0, ((PCB.IPCB_ObjectClass2)value).GetState_MembersCount()).Select(value.GetState_MemberName).ToArray();

    static bool SameSet(IEnumerable<string> left, IEnumerable<string> right)
        => left.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(right.ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>"U1-5" -> pad by exact "Designator-Pad" key (no split, so '-' inside designators or pad names stays unambiguous).</summary>
    static Pin? Resolve(string text, Dictionary<string, Pin> pins) => pins.TryGetValue(text.Trim(), out var pin) ? pin : null;

    static Plan Compute(PCB.IPCB_Board board, JsonElement parameters)
    {
        var pins = Pins(board);
        var existing = Pairs(board, pins);
        var blockers = new List<object>();
        var skipped = new List<object>();
        var desired = new List<(string Name, string[] Pins, bool Present, string Source)>();
        if (parameters.TryGetProperty("xsignals", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var item in list.EnumerateArray())
            {
                JsonFields.Only(item, "xsignals[]", "name", "pins", "present");
                var name = PcbTopologyActions.Required(item, "name");
                var present = JsonFields.Bool(item, "present", true);
                var given = item.TryGetProperty("pins", out var p) && p.ValueKind == JsonValueKind.Array ? p.EnumerateArray().Select(v => v.GetString() ?? "").ToArray() : [];
                if (present && given.Length < 2)
                    blockers.Add(new { code = "XSIGNAL_PINS_REQUIRED", name, detail = "A present xSignal needs at least two pins (\"Designator-Pad\")." });
                var resolved = new List<string>();
                foreach (var text in given)
                    if (Resolve(text, pins) is Pin pin) resolved.Add(pin.Descriptor);
                    else blockers.Add(new { code = "XSIGNAL_PIN_UNRESOLVED", name, pin = text });
                desired.Add((name, [.. resolved], present, "pins"));
            }
        if (parameters.TryGetProperty("between_components", out var between) && between.ValueKind == JsonValueKind.Array)
            foreach (var item in between.EnumerateArray())
            {
                JsonFields.Only(item, "between_components[]", "source", "destinations", "nets", "name_template");
                var source = PcbTopologyActions.Required(item, "source");
                var destinations = item.TryGetProperty("destinations", out var d) && d.ValueKind == JsonValueKind.Array ? d.EnumerateArray().Select(v => v.GetString() ?? "").ToArray() : [];
                var nets = item.TryGetProperty("nets", out var n) && n.ValueKind == JsonValueKind.Array ? n.EnumerateArray().Select(v => v.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
                var template = JsonFields.String(item, "name_template") ?? "{source}_{destination}_{net}";
                if (destinations.Length == 0)
                    blockers.Add(new { code = "XSIGNAL_DESTINATIONS_REQUIRED", source });
                foreach (var component in destinations.Prepend(source))
                    if (!pins.Values.Any(p => string.Equals(p.Component, component, StringComparison.OrdinalIgnoreCase)))
                        blockers.Add(new { code = "XSIGNAL_COMPONENT_UNRESOLVED", component });
                var sourcePins = pins.Values.Where(p => string.Equals(p.Component, source, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.Net)).ToArray();
                foreach (var destination in destinations)
                {
                    var destinationPins = pins.Values.Where(p => string.Equals(p.Component, destination, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(p.Net)).ToArray();
                    foreach (var net in sourcePins.Select(p => p.Net!).Intersect(destinationPins.Select(p => p.Net!), StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                    {
                        if (nets is not null && !nets.Contains(net))
                            continue;
                        var from = sourcePins.Where(p => string.Equals(p.Net, net, StringComparison.OrdinalIgnoreCase)).ToArray();
                        var to = destinationPins.Where(p => string.Equals(p.Net, net, StringComparison.OrdinalIgnoreCase)).ToArray();
                        if (from.Length != 1 || to.Length != 1)
                        {
                            skipped.Add(new { source, destination, net, reason = "multi_pin_net", source_pins = from.Length, destination_pins = to.Length });
                            continue;
                        }
                        var name = template.Replace("{source}", source).Replace("{destination}", destination).Replace("{net}", net);
                        desired.Add((name, [from[0].Descriptor, to[0].Descriptor], true, "between_components"));
                    }
                }
            }
        foreach (var group in desired.GroupBy(v => v.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            blockers.Add(new { code = "DUPLICATE_XSIGNAL_NAME", name = group.Key });
        var changes = new List<Change>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var want in desired)
        {
            var byName = existing.FirstOrDefault(e => string.Equals(e.Name, want.Name, StringComparison.OrdinalIgnoreCase));
            if (!want.Present)
            {
                changes.Add(new Change(byName is null ? "noop" : "delete", want.Name, byName?.Name, byName?.Pins ?? [], want.Source));
                continue;
            }
            if (byName is not null && SameSet(byName.Pins, want.Pins))
                changes.Add(new Change(byName.Name == want.Name ? "noop" : "rename", want.Name, byName.Name, want.Pins, want.Source));
            else if (byName is not null)
                changes.Add(new Change("replace", want.Name, byName.Name, want.Pins, want.Source));
            else if (existing.FirstOrDefault(e => SameSet(e.Pins, want.Pins) && !claimed.Contains(e.Name)
                && !desired.Any(d => string.Equals(d.Name, e.Name, StringComparison.OrdinalIgnoreCase))) is Existing same)
            {
                claimed.Add(same.Name);
                changes.Add(new Change("rename", want.Name, same.Name, want.Pins, want.Source));
            }
            else
            {
                var taken = want.Pins.Where(pin => existing.Any(e => e.Pins.Contains(pin, StringComparer.OrdinalIgnoreCase)
                    && !desired.Any(d => !d.Present && string.Equals(d.Name, e.Name, StringComparison.OrdinalIgnoreCase)))).ToArray();
                if (taken.Length > 0)
                    blockers.Add(new { code = "XSIGNAL_PIN_IN_OTHER_XSIGNAL", name = want.Name, pins = taken, detail = "Altium keeps a pin in one pin pair; remove or rename the other xSignal first." });
                changes.Add(new Change("create", want.Name, null, want.Pins, want.Source));
            }
        }
        var finalNames = existing.Select(e => e.Name).Where(n => !changes.Any(c => c.Op is "delete" or "rename" or "replace" && string.Equals(c.ExistingName, n, StringComparison.OrdinalIgnoreCase)))
            .Concat(changes.Where(c => c.Op != "delete" && c.Op != "noop" || c.Op == "noop" && desired.Any(d => d.Present && d.Name == c.Name)).Select(c => c.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var classChanges = new List<ClassChange>();
        var nativeClasses = Classes(board);
        if (parameters.TryGetProperty("classes", out var classes) && classes.ValueKind == JsonValueKind.Array)
            foreach (var item in classes.EnumerateArray())
            {
                JsonFields.Only(item, "classes[]", "name", "members", "present");
                var name = PcbTopologyActions.Required(item, "name");
                var present = JsonFields.Bool(item, "present", true);
                var members = item.TryGetProperty("members", out var m) && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().Select(v => v.GetString() ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : [];
                var current = nativeClasses.FirstOrDefault(c => string.Equals(c.GetState_Name(), name, StringComparison.OrdinalIgnoreCase));
                var before = current is null ? [] : Members(current);
                foreach (var member in members.Where(v => !finalNames.Contains(v)))
                    blockers.Add(new { code = "XSIGNAL_CLASS_MEMBER_UNKNOWN", @class = name, member });
                if (classChanges.Any(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
                    blockers.Add(new { code = "DUPLICATE_XSIGNAL_CLASS_NAME", name });
                var op = !present ? current is null ? "noop" : "delete" : current is null ? "create" : SameSet(before, members) ? "noop" : "update";
                classChanges.Add(new ClassChange(op, name, members, before));
            }
        return new Plan([.. changes], [.. classChanges], [.. blockers], [.. skipped]);
    }

    static void Write(PcbTopologyActions.Context context, Plan plan)
    {
        var board = context.Board;
        var manager = Manager(board);
        RTP.IPCB_PinPairsManager typed;
        try { typed = (RTP.IPCB_PinPairsManager)(object)manager; }
        catch (Exception error) { throw new ApiException(501, "NATIVE_PIN_PAIRS_MANAGER_CAST_UNAVAILABLE", error.Message); }
        var pins = Pins(board);
        var existing = Pairs(board, pins).ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var change in plan.Changes.Where(c => c.Op is "delete" or "replace"))
            PCB.IPCB_PinPairsManagerHelper.Delete(manager, existing[change.ExistingName!].Native);
        foreach (var change in plan.Changes.Where(c => c.Op == "rename"))
            existing[change.ExistingName!].Native.SetState_Name(change.Name);
        foreach (var change in plan.Changes.Where(c => c.Op is "create" or "replace"))
        {
            var list = Altium.Dxp.Interfaces.DxpImports.GetDotNetHelperFactory().CreateInterfaceListAdapter();
            foreach (var pin in change.Pins)
                list.Add(pins[pin].Native);
            var pair = manager.Internal_CreateFromPins(list.AsInterfaceList()) as PCB.IPCB_PinPair
                ?? throw new ApiException(422, "XSIGNAL_CREATE_FAILED", "Altium returned no pin pair for the declared pads.", new { change.Name, pins = change.Pins });
            pair.SetState_Name(change.Name);
            pair.Rebuild();
        }
        typed.InvalidateAll();
        var classes = Classes(board).ToDictionary(c => c.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var change in plan.Classes.Where(c => c.Op != "noop"))
        {
            if (change.Op == "delete")
            {
                board.RemovePCBObject(classes[change.Name]);
                continue;
            }
            if (!classes.TryGetValue(change.Name, out var value))
            {
                value = PCB.IPCB_ServerInterfaceHelper.PCBClassFactoryByClassMember(context.Server, XSignalClassKind)
                    ?? throw new ApiException(422, "CLASS_CREATE_FAILED", change.Name);
                value.SetState_Name(change.Name);
                board.AddPCBObject(value);
            }
            value.RemoveAllMembers();
            foreach (var member in change.Members)
                value.AddMemberByName(member);
        }
    }

    static bool? Broken(RTP.IPCB_PinPair pair) { try { return pair.GetState_IsBroken(); } catch (Exception) { return null; } }

    static object ToJson(Plan plan) => new
    {
        change_count = plan.ChangeCount,
        xsignals = plan.Changes.Select(c => new { op = c.Op, name = c.Name, existing_name = c.ExistingName, pins = c.Pins, source = c.Source }).ToArray(),
        classes = plan.Classes.Select(c => new { op = c.Op, name = c.Name, members = c.Members, before = c.Before }).ToArray(),
        blockers = plan.Blockers,
        skipped = plan.Skipped
    };

    /// <summary>Compact census: every native xSignal (name, pins, lengths, broken flag) and every xSignal class.</summary>
    internal static object Report(PCB.IPCB_Board board, int limit)
    {
        var pins = Pins(board);
        var pairs = Pairs(board, pins);
        var classes = Classes(board).Select(c => new { name = c.GetState_Name(), members = Members(c) }).ToArray();
        return new
        {
            xsignal_count = pairs.Length,
            xsignals = pairs.Take(limit).Select(p =>
            {
                var typed = (RTP.IPCB_PinPair)(object)p.Native;
                return new
                {
                    name = p.Name,
                    pins = p.Pins,
                    nets = p.Pins.Select(d => pins.TryGetValue(d, out var pin) ? pin.Net : null).Distinct().ToArray(),
                    classes = classes.Where(c => c.members.Contains(p.Name, StringComparer.OrdinalIgnoreCase)).Select(c => c.name).ToArray(),
                    broken = Broken(typed),
                    routed_length_mm = NativeUnits.CoordToMillimeters(p.Native.GetState_RoutedLength()),
                    length_mm = NativeUnits.CoordToMillimeters(p.Native.GetState_Length())
                };
            }).ToArray(),
            truncated = pairs.Length > limit,
            xsignal_classes = classes
        };
    }
}

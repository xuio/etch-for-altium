using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Automation;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// <c>pcb.routing.fanout.plan</c> / <c>pcb.routing.fanout.apply</c>: Altium's own fanout of 1..16 caller-named components
/// (optionally kept to 1..32 nets). Options come from two public places: a temporary Fanout Control rule (style,
/// direction, BGA direction, via placement; scoped to the components, highest priority, removed again before save)
/// and the five check boxes of the Fanout Options modal, which the command always opens. That modal is handled by
/// a declared dialog policy for this action only (audited structural profile, the five boxes set and verified, then
/// OK); any other dialog fails closed. The run itself is <c>pcb.routing.process.apply</c>'s fanout path: hash-bound,
/// backup, copper diff, adoption as etch-owned, save/reopen readback, DRC delta, rollback.
/// </summary>
internal static class PcbFanoutActions
{
    /// <summary>Audited profile of Altium's Fanout Options modal (config/dialog-structural-identities.json).</summary>
    internal const string FanoutOptionsAlias = "sha256:9e20283267620f9027fcc2ab1ab0e792f87476b9c9f3f1252bbffa7b073fb634";
    internal const string RulePrefix = "etch_fanout_";

    /// <summary>Request field -> automation id of the check box in Fanout Options.</summary>
    internal static readonly Dictionary<string, string> Boxes = new(StringComparer.Ordinal)
    {
        ["pads_without_nets"] = "cbxFanoutPadsWithoutNets",
        ["outer_two_rows"] = "cbxFanoutOuter2Rows",
        ["escape_routes"] = "cbxEscapeRoute",
        ["diff_pairs_first"] = "cbxDiffPairFirst",
        ["no_blind_vias"] = "cbxUseBlindVias",
    };

    internal static readonly Dictionary<string, string> Styles = new(StringComparer.OrdinalIgnoreCase)
    { ["auto"] = "eFanoutStyle_Auto", ["inline-rows"] = "eFanoutStyle_Rows", ["staggered"] = "eFanoutStyle_Staggered", ["bga"] = "eFanoutStyle_BGA", ["under-pads"] = "eFanoutStyle_UnderPads" };
    internal static readonly Dictionary<string, string> Directions = new(StringComparer.OrdinalIgnoreCase)
    { ["none"] = "eFanoutDirection_None", ["in-only"] = "eFanoutDirection_InOnly", ["out-only"] = "eFanoutDirection_OutOnly", ["in-then-out"] = "eFanoutDirection_InThenOut", ["out-then-in"] = "eFanoutDirection_OutThenIn", ["alternating"] = "eFanoutDirection_Alternating" };
    internal static readonly Dictionary<string, string> BgaDirections = new(StringComparer.OrdinalIgnoreCase)
    { ["towards-center"] = "eBGAFanoutDirection_In", ["away-from-center"] = "eBGAFanoutDirection_Out", ["north-east"] = "eBGAFanoutDirection_NE", ["north-west"] = "eBGAFanoutDirection_NW", ["south-east"] = "eBGAFanoutDirection_SE", ["south-west"] = "eBGAFanoutDirection_SW" };
    internal static readonly Dictionary<string, string> ViaPlacements = new(StringComparer.OrdinalIgnoreCase)
    { ["close-to-pad"] = "eBGAFanoutVia_Closest", ["centered"] = "eBGAFanoutVia_Centered" };


    internal sealed record Spec(string[] Components, string[] Nets, Dictionary<string, string> Rule, Dictionary<string, bool> Boxes)
    {
        internal object Receipt => new { components = Components, nets = Nets, rule = Rule, boxes = Boxes };
    }

    internal static Spec Parse(JsonElement parameters)
    {
        var components = parameters.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Array ? JsonFields.Strings(parameters, "components").ToArray() : [];
        if (components.Length is < 1 or > 16 || components.Any(string.IsNullOrWhiteSpace) || components.Distinct(StringComparer.OrdinalIgnoreCase).Count() != components.Length)
            throw new ApiException(400, "FANOUT_COMPONENTS_REQUIRED", "components: 1..16 distinct designators (never the whole board).");
        var nets = parameters.TryGetProperty("nets", out var n) && n.ValueKind == JsonValueKind.Array ? JsonFields.Strings(parameters, "nets").ToArray() : [];
        if (nets.Length > 32)
            throw new ApiException(400, "FANOUT_NETS_TOO_MANY", "nets: at most 32 names.");
        // literal field names (one read each) so the generated parameter list sees every option
        var rule = new Dictionary<string, string>(StringComparer.Ordinal);
        Option(parameters, "style", Styles, rule);
        Option(parameters, "direction", Directions, rule);
        Option(parameters, "bga_direction", BgaDirections, rule);
        Option(parameters, "via_placement", ViaPlacements, rule);
        var boxes = new Dictionary<string, bool>(StringComparer.Ordinal);
        Box(parameters, "pads_without_nets", boxes);
        Box(parameters, "outer_two_rows", boxes);
        Box(parameters, "escape_routes", boxes);
        Box(parameters, "diff_pairs_first", boxes);
        Box(parameters, "no_blind_vias", boxes);
        return new(components, nets, rule, boxes);
    }

    private static void Option(JsonElement parameters, string field, Dictionary<string, string> table, Dictionary<string, string> rule)
    {
        if (JsonFields.String(parameters, field) is { } value)
            rule[field] = table.ContainsKey(value) ? value.ToLowerInvariant() : throw new ApiException(400, "FANOUT_OPTION_INVALID", field, new { value, allowed = table.Keys });
    }

    /// <summary>A check box of Fanout Options: absent = keep Altium's current state (the receipt reports it).</summary>
    private static void Box(JsonElement parameters, string field, Dictionary<string, bool> boxes)
    {
        if (parameters.TryGetProperty(field, out var item))
            boxes[field] = item.ValueKind is JsonValueKind.True or JsonValueKind.False ? item.GetBoolean() : throw new ApiException(400, "FANOUT_OPTION_INVALID", field, new { expected = "boolean" });
    }

    /// <summary>Off until a live apply creates copper: the full path (rule override, dialog, filter, readback, DRC delta) stays in
    /// <see cref="PcbInteractiveRouteActions.Run"/>; the apply refuses up front with FANOUT_APPLY_NO_COPPER.</summary>
    internal static readonly bool ApplyEnabled = false;

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.fanout.apply params", "path", "expected_sha256", "managed_prefix", "id", "components", "nets",
            "allow_drc_delta", "allow_other_copper_changes", "style", "direction", "bga_direction", "via_placement", "pads_without_nets", "outer_two_rows", "escape_routes", "diff_pairs_first", "no_blind_vias");
        var spec = Parse(parameters);
        if (!ApplyEnabled)
            throw new ApiException(422, "FANOUT_APPLY_NO_COPPER", "Refused before any change: in live Altium 26.10 runs PCB:Fanout on a native selection, with the declared Fanout Options dialog matched and confirmed, created no copper (also for a pad without copper). Place fanout copper with pcb.routing.topology.apply.",
                new { plan = "pcb.routing.fanout.plan", alternative = "pcb.routing.topology.apply" });
        return PcbInteractiveRouteActions.Run(client, parameters, spec, "pcb.routing.fanout.apply");
    }

    /// <summary>Read-only: the components' pads (per net: how many already have copper on them), the Fanout Control
    /// rules that apply today, the options the apply would set, and <c>noop</c> when every selected pad already has copper.</summary>
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.routing.fanout.plan params", "path", "components", "nets", "style", "direction", "bga_direction", "via_placement", "pads_without_nets", "outer_two_rows", "escape_routes", "diff_pairs_first", "no_blind_vias");
        var spec = Parse(parameters);
        var context = PcbTopologyActions.Open(client, parameters);
        var input = ProviderData.FileSha256.Hex(context.Path);
        var document = IClientHelper.GetDocumentByPath(client, context.Path);
        var wasModified = document?.GetModified() ?? false;
        var board = context.Board;
        var objects = PcbTopologyActions.Objects(board);
        var wanted = spec.Nets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copper = objects.Where(v => RoomActions.Family(v) is "track" or "arc" or "via").Select(v => (Net: RoomActions.NetName(v), Box: Box(v))).ToList();
        // same-net pours (polygon, its solid regions, fills) on the pad layer connect a pad too: such pads count as poured, not pending
        var multiLayer = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer");
        var pours = objects.Where(v => RoomActions.Family(v) is "polygon" or "region" or "fill").Select(v => (Net: RoomActions.NetName(v), Layer: (int)v.Internal_GetState_Layer(), Box: Box(v))).Where(p => p.Net is not null).ToList();
        var poured = 0;
        var rows = new List<object>();
        var pending = 0;
        foreach (var designator in spec.Components)
        {
            // component pads through the component's group iterator (the board object list does not carry them, 26.10 live)
            var pads = Pads(Component(objects, designator), designator);
            var nets = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
            foreach (var pad in pads)
            {
                var net = RoomActions.NetName(pad);
                if (net is null || (wanted.Count > 0 && !wanted.Contains(net)))
                    continue;
                var box = Box(pad);
                var connected = copper.Any(c => c.Net == net && Overlaps(c.Box, box));
                var padLayer = (int)pad.Internal_GetState_Layer();
                var inPour = !connected && pours.Any(p => p.Net == net && (padLayer == multiLayer || p.Layer == padLayer) && Overlaps(p.Box, box));
                var counts = nets.TryGetValue(net, out var existing) ? existing : nets[net] = new int[3];
                counts[0]++;
                if (connected) counts[1]++; else if (inPour) { counts[2]++; poured++; } else pending++;
            }
            rows.Add(new { component = designator, pads = pads.Count, nets = nets.Select(p => new { net = p.Key, pads = p.Value[0], with_copper = p.Value[1], poured = p.Value[2] }).ToArray() });
        }
        var rules = PcbRuleActions.Rules(board).Where(r => PCB.IPCB_RuleHelper.GetState_RuleKind(r) == AltiumEnum.Value<PCB.TRuleKind>("eRule_FanoutControl"))
            .Select(r => new { name = r.GetState_Name(), priority = r.Priority(), scope = r.GetState_Scope1Expression(), enabled = r.GetState_DRCEnabled() }).OrderBy(r => r.priority).ToArray();
        if (document is not null && !wasModified) document.SetModified(false);
        if (ProviderData.FileSha256.Hex(context.Path) != input)
            throw new ApiException(500, "PCB_FANOUT_PLAN_MUTATED_FILE", context.Path);
        return new
        {
            status = pending == 0 ? "noop" : "ready",
            schema = "org.etch.pcb-routing-fanout-plan",
            version = "1.0.0",
            path = context.Path,
            input_sha256 = input,
            pads_without_copper = pending,
            pads_poured = poured,
            components = rows,
            fanout_rules = rules,
            options = spec.Receipt,
            dialog = new { title = "Fanout Options", profile = FanoutOptionsAlias, boxes = Boxes },
            authority = "public PCB object API read; nothing changed"
        };
    }

    internal static PCB.IPCB_Component Component(IEnumerable<PCB.IPCB_Primitive> objects, string designator)
    {
        var matches = objects.Where(v => AltiumEnum.NameOf((PCB.TObjectId)v.Internal_GetState_ObjectID()) == "eComponentObject").Cast<PCB.IPCB_Component>()
            .Where(c => string.Equals(PCB.IPCB_ComponentHelper.GetState_Name(c)?.GetState_Text(), designator, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ApiException(404, "ROUTER_COMPONENT_NOT_FOUND", designator, new { matches = matches.Length });
    }

    /// <summary>The component's pads; a component without pads fails (never a silent noop).</summary>
    internal static List<PCB.IPCB_Pad> Pads(PCB.IPCB_Component component, string designator) =>
        GeometryDistanceActions.ComponentPads(component) is { Count: > 0 } pads ? pads : throw new ApiException(422, "FANOUT_COMPONENT_HAS_NO_PADS", designator);

    private static (int X1, int Y1, int X2, int Y2) Box(PCB.IPCB_Primitive value)
    {
        var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        return (r.X1, r.Y1, r.X2, r.Y2);
    }

    private static bool Overlaps((int X1, int Y1, int X2, int Y2) a, (int X1, int Y1, int X2, int Y2) b) => a.X1 <= b.X2 && b.X1 <= a.X2 && a.Y1 <= b.Y2 && b.Y1 <= a.Y2;

    /// <summary>Sets the requested rule options for this run. The run fans out only the selected components, so every
    /// Fanout Control rule gets the requested values (originals recorded and restored before save); a board without
    /// one gets a temporary rule scoped to the components (removed before save). Returns the restore record.</summary>
    internal static (string? Name, Dictionary<string, int[]> Originals) AddRule(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, Spec spec, string id)
    {
        var originals = new Dictionary<string, int[]>(StringComparer.Ordinal);
        if (spec.Rule.Count == 0)
            return (null, originals);
        var kind = AltiumEnum.Value<PCB.TRuleKind>("eRule_FanoutControl");
        var existing = FanoutRules(board);
        string? name = null;
        if (existing.Length == 0)
        {
            name = RulePrefix + new string(id.Where(char.IsLetterOrDigit).Take(20).ToArray());
            var created = (PCB.IPCB_FanoutControlRule)(PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, kind) ?? throw new ApiException(422, "RULE_CREATE_FAILED", "FanoutControl"));
            created.SetState_Name(name);
            created.SetState_Scope1Expression(string.Join(" Or ", spec.Components.Select(d => $"InComponent('{d.Replace("'", "")}')")));
            created.SetState_Comment("etch temporary fanout options; removed after the run");
            Set(created, spec);
            board.AddPCBObject(created);
            return (name, originals);
        }
        foreach (var rule in existing)
        {
            originals[rule.GetState_Name()] = Values(rule);
            rule.BeginModify();
            try { Set(rule, spec); }
            finally { rule.EndModify(); }
        }
        return (name, originals);
    }

    private static void Set(PCB.IPCB_FanoutControlRule rule, Spec spec)
    {
        if (spec.Rule.TryGetValue("style", out var style))
            rule.SetState_FanoutStyle(style switch
            {
                "auto" => (int)AltiumEnum.Value<PCB.TFanoutStyle>("eFanoutStyle_Auto"),
                "inline-rows" => (int)AltiumEnum.Value<PCB.TFanoutStyle>("eFanoutStyle_Rows"),
                "staggered" => (int)AltiumEnum.Value<PCB.TFanoutStyle>("eFanoutStyle_Staggered"),
                "bga" => (int)AltiumEnum.Value<PCB.TFanoutStyle>("eFanoutStyle_BGA"),
                _ => (int)AltiumEnum.Value<PCB.TFanoutStyle>("eFanoutStyle_UnderPads"),
            });
        if (spec.Rule.TryGetValue("direction", out var direction))
            rule.SetState_FanoutDirection(direction switch
            {
                "none" => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_None"),
                "in-only" => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_InOnly"),
                "out-only" => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_OutOnly"),
                "in-then-out" => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_InThenOut"),
                "out-then-in" => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_OutThenIn"),
                _ => (int)AltiumEnum.Value<PCB.TFanoutDirection>("eFanoutDirection_Alternating"),
            });
        if (spec.Rule.TryGetValue("bga_direction", out var bga))
            rule.SetState_BGAFanoutDirection(bga switch
            {
                "towards-center" => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_In"),
                "away-from-center" => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_Out"),
                "north-east" => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_NE"),
                "north-west" => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_NW"),
                "south-east" => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_SE"),
                _ => (int)AltiumEnum.Value<PCB.TBGAFanoutDirection>("eBGAFanoutDirection_SW"),
            });
        if (spec.Rule.TryGetValue("via_placement", out var via))
            rule.SetState_BGAFanoutViaMode(via == "centered" ? (int)AltiumEnum.Value<PCB.TBGAFanoutViaMode>("eBGAFanoutVia_Centered") : (int)AltiumEnum.Value<PCB.TBGAFanoutViaMode>("eBGAFanoutVia_Closest"));
    }

    /// <summary>The four options of a Fanout Control rule (public SDK getters), in setter order.</summary>
    /// <summary>The board's Fanout Control rules (rule kind checked through <see cref="AltiumCast.Rule{T}"/>).</summary>
    internal static PCB.IPCB_FanoutControlRule[] FanoutRules(PCB.IPCB_Board board)
    {
        var kind = AltiumEnum.Value<PCB.TRuleKind>("eRule_FanoutControl");
        return PcbRuleActions.Rules(board).Select(r => AltiumCast.Rule<PCB.IPCB_FanoutControlRule>(r, kind)).Where(r => r is not null).Select(r => r!).ToArray();
    }

    internal static int[] Values(PCB.IPCB_FanoutControlRule rule) =>
    [
        (int)PCB.IPCB_FanoutControlRuleHelper.GetState_FanoutStyle(rule), (int)PCB.IPCB_FanoutControlRuleHelper.GetState_FanoutDirection(rule),
        (int)PCB.IPCB_FanoutControlRuleHelper.GetState_BGAFanoutDirection(rule), (int)PCB.IPCB_FanoutControlRuleHelper.GetState_BGAFanoutViaMode(rule)
    ];

    /// <summary>After save/reopen: the names of overridden rules that did not come back with their original options
    /// (or did not come back at all). Empty = no modified rule persisted.</summary>
    internal static string[] Changed(PCB.IPCB_Board board, Dictionary<string, int[]> originals)
    {
        var found = FanoutRules(board)
            .GroupBy(r => r.GetState_Name(), StringComparer.Ordinal).ToDictionary(g => g.Key, g => Values(g.First()), StringComparer.Ordinal);
        return originals.Where(pair => !found.TryGetValue(pair.Key, out var now) || !now.SequenceEqual(pair.Value)).Select(pair => pair.Key).Order().ToArray();
    }

    /// <summary>Restores the recorded rule options or removes the temporary rule (fresh iteration: no reference kept).</summary>
    internal static object RemoveRule(PCB.IPCB_Board board, string? name, Dictionary<string, int[]> originals)
    {
        var rules = PcbRuleActions.Rules(board);
        var removed = 0;
        if (name is not null)
            foreach (var rule in rules.Where(r => string.Equals(r.GetState_Name(), name, StringComparison.Ordinal)))
            {
                board.RemovePCBObject(rule);
                removed++;
            }
        var restored = 0;
        foreach (var rule in rules)
            if (originals.TryGetValue(rule.GetState_Name(), out var value) && AltiumCast.Rule<PCB.IPCB_FanoutControlRule>(rule, AltiumEnum.Value<PCB.TRuleKind>("eRule_FanoutControl")) is { } fanout)
            {
                fanout.BeginModify();
                try
                {
                    fanout.SetState_FanoutStyle(value[0]);
                    fanout.SetState_FanoutDirection(value[1]);
                    fanout.SetState_BGAFanoutDirection(value[2]);
                    fanout.SetState_BGAFanoutViaMode(value[3]);
                }
                finally { fanout.EndModify(); }
                restored++;
            }
        if ((name is not null && removed != 1) || restored != originals.Count)
            throw new ApiException(422, "FANOUT_RULE_CLEANUP_FAILED", name ?? "", new { removed, restored, expected = originals.Count });
        return new { temporary_rule = name, restored_rules = restored };
    }

    /// <summary>The one declared dialog: Fanout Options, its five check boxes set as requested (unnamed boxes keep
    /// Altium's current state, which the receipt reports), then OK. Any mismatch closes the modal (cancel) and fails.</summary>
    internal static ActionDialogPolicy.Allow Dialog(Spec spec, Action<string> receipt) =>
        new(FanoutOptionsAlias, "TFanoutPropertiesDlg", "Fanout Options", "TXPBitBtn", "OK",
            Activation: ActionDialogPolicy.ControlActivation.ExactControlMouse,
            Prepare: new("fanout-options", window => { var text = SetBoxes(window, spec.Boxes); receipt(text); return text; }));

    private static string SetBoxes(nint window, Dictionary<string, bool> wanted)
    {
        var root = AutomationElement.FromHandle(window);
        var states = new List<string>();
        foreach (var (field, automationId) in Boxes)
        {
            var element = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, automationId))
                ?? throw new InvalidOperationException("FANOUT_OPTION_CONTROL_NOT_FOUND: " + automationId);
            if (!element.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
                throw new InvalidOperationException("FANOUT_OPTION_NOT_TOGGLE: " + automationId);
            var toggle = (TogglePattern)pattern;
            var before = toggle.Current.ToggleState == ToggleState.On;
            if (wanted.TryGetValue(field, out var value) && value != before)
            {
                if (!element.Current.IsEnabled)
                    throw new InvalidOperationException("FANOUT_OPTION_DISABLED: " + automationId);
                toggle.Toggle();
                var deadline = DateTime.UtcNow.AddMilliseconds(1500);
                while ((toggle.Current.ToggleState == ToggleState.On) != value && DateTime.UtcNow < deadline)
                    Thread.Sleep(25);
                if ((toggle.Current.ToggleState == ToggleState.On) != value)
                    throw new InvalidOperationException("FANOUT_OPTION_STATE_FAILED: " + automationId);
            }
            states.Add(field + "=" + ((toggle.Current.ToggleState == ToggleState.On) ? "on" : "off") + (before != (toggle.Current.ToggleState == ToggleState.On) ? "(set)" : ""));
        }
        return string.Join(",", states);
    }
}

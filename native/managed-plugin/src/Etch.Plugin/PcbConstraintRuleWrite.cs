using System.IO;
using System.Text.Json;
using DXP;
using EDP;
namespace Etch.Plugin;

/// <summary>
/// Constraint Manager writes: millimetre values of one named clearance, width, routing via style or differential pairs
/// routing constraint of a Constraint Manager board.
/// Route (all public): the rule kind is checked with IPCB_RuleHelper.GetState_RuleKind (Altium objects answer every .NET
/// type test with yes), the board's rule object takes the new values through its public SetState_* members inside
/// PreProcess/BeginModify (layer-scoped values on every signal layer), the board is saved, closed and reopened; then
/// Altium's registered commands ConstraintsManager:OpenPcbConstraintsManager (which syncs from the board) and
/// ConstraintsManager:Save write them into the board's constraint data. A second fresh reopen reads back the rule
/// object, IPCB_BoardEx constraint data and the rule system. Classic boards are refused and never converted.
/// </summary>
internal static class PcbConstraintRuleWrite
{
    internal const string PlanAction = "pcb.constraints.clearance.plan";
    internal const string ApplyAction = "pcb.constraints.clearance.apply";
    internal const string RulePlanAction = "pcb.constraints.rule.plan";
    internal const string RuleApplyAction = "pcb.constraints.rule.apply";

    /// <summary>One writable value of a rule kind: its millimetre key, whether it is set per signal layer, and its
    /// public getter and setter (Altium coordinates). Signed fields (mask expansions) also take zero and negative values.</summary>
    private sealed record Field(string Key, bool PerLayer, Func<PCB.IPCB_Rule, PCB.IV7_Layer?, int> Get, Action<PCB.IPCB_Rule, PCB.IV7_Layer?, int> Set, bool Signed = false);
    /// <summary>One writable rule kind. Refuse names a rule state the route does not write (null = writable).</summary>
    private sealed record Kind(string Name, Func<PCB.TRuleKind> Native, string Route, Field[] Fields, Func<PCB.IPCB_Rule, string?>? Refuse = null);

    private static PCB.IPCB_ClearanceConstraint C(PCB.IPCB_Rule rule) => (PCB.IPCB_ClearanceConstraint)rule;
    private static PCB.IPCB_MaxMinWidthConstraint W(PCB.IPCB_Rule rule) => (PCB.IPCB_MaxMinWidthConstraint)rule;
    private static PCB.IPCB_RoutingViaStyleRule V(PCB.IPCB_Rule rule) => (PCB.IPCB_RoutingViaStyleRule)rule;
    private static PCB.IPCB_DifferentialPairsRoutingRule D(PCB.IPCB_Rule rule) => (PCB.IPCB_DifferentialPairsRoutingRule)rule;
    private static PCB.IPCB_MaxMinHoleSizeConstraint H(PCB.IPCB_Rule rule) => (PCB.IPCB_MaxMinHoleSizeConstraint)rule;
    private static PCB.IPCB_PowerPlaneConnectStyleRule PC(PCB.IPCB_Rule rule) => (PCB.IPCB_PowerPlaneConnectStyleRule)rule;
    private static PCB.IPCB_PowerPlaneClearanceRule PL(PCB.IPCB_Rule rule) => (PCB.IPCB_PowerPlaneClearanceRule)rule;
    private static PCB.IPCB_PolygonConnectStyleRule PG(PCB.IPCB_Rule rule) => (PCB.IPCB_PolygonConnectStyleRule)rule;
    private static PCB.IPCB_SolderMaskExpansionRule SM(PCB.IPCB_Rule rule) => (PCB.IPCB_SolderMaskExpansionRule)rule;
    private static PCB.IPCB_PasteMaskExpansionRule PM(PCB.IPCB_Rule rule) => (PCB.IPCB_PasteMaskExpansionRule)rule;
    private static PCB.IPCB_MaxMinLengthConstraint L(PCB.IPCB_Rule rule) => (PCB.IPCB_MaxMinLengthConstraint)rule;
    private static PCB.IPCB_MatchedNetLengthsConstraint ML(PCB.IPCB_Rule rule) => (PCB.IPCB_MatchedNetLengthsConstraint)rule;
    private static PCB.IPCB_HoleToHoleClearanceRule HH(PCB.IPCB_Rule rule) => (PCB.IPCB_HoleToHoleClearanceRule)rule;
    private static PCB.IPCB_MinimumAnnularRing AR(PCB.IPCB_Rule rule) => (PCB.IPCB_MinimumAnnularRing)rule;
    private static PCB.IPCB_MinimumSolderMaskSliverRule SV(PCB.IPCB_Rule rule) => (PCB.IPCB_MinimumSolderMaskSliverRule)rule;
    private static PCB.IPCB_SilkToSolderMaskClearanceRule SS(PCB.IPCB_Rule rule) => (PCB.IPCB_SilkToSolderMaskClearanceRule)rule;
    private static PCB.IPCB_SilkToSilkClearanceRule SK(PCB.IPCB_Rule rule) => (PCB.IPCB_SilkToSilkClearanceRule)rule;

    private static readonly Kind[] Kinds =
    [
        new("clearance", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance"), "IPCB_ClearanceConstraint.SetState_Gap",
            [new("gap_mm", false, (r, _) => C(r).GetState_Gap(), (r, _, v) => C(r).SetState_Gap(v))]),
        new("width", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth"), "IPCB_MaxMinWidthConstraint.SetState_MinWidth/FavoredWidth/MaxWidth on every signal layer",
            [new("min_mm", true, (r, l) => W(r).GetState_MinWidth(l!), (r, l, v) => W(r).SetState_MinWidth(l!, v)),
             new("preferred_mm", true, (r, l) => W(r).GetState_FavoredWidth(l!), (r, l, v) => W(r).SetState_FavoredWidth(l!, v)),
             new("max_mm", true, (r, l) => W(r).GetState_MaxWidth(l!), (r, l, v) => W(r).SetState_MaxWidth(l!, v))]),
        new("routing-via-style", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_RoutingViaStyle"), "IPCB_RoutingViaStyleRule.SetState_MinWidth/PreferedWidth/MaxWidth + MinHoleWidth/PreferedHoleWidth/MaxHoleWidth",
            [new("min_diameter_mm", false, (r, _) => V(r).GetState_MinWidth(), (r, _, v) => V(r).SetState_MinWidth(v)),
             new("preferred_diameter_mm", false, (r, _) => V(r).GetState_PreferedWidth(), (r, _, v) => V(r).SetState_PreferedWidth(v)),
             new("max_diameter_mm", false, (r, _) => V(r).GetState_MaxWidth(), (r, _, v) => V(r).SetState_MaxWidth(v)),
             new("min_hole_mm", false, (r, _) => V(r).GetState_MinHoleWidth(), (r, _, v) => V(r).SetState_MinHoleWidth(v)),
             new("preferred_hole_mm", false, (r, _) => V(r).GetState_PreferedHoleWidth(), (r, _, v) => V(r).SetState_PreferedHoleWidth(v)),
             new("max_hole_mm", false, (r, _) => V(r).GetState_MaxHoleWidth(), (r, _, v) => V(r).SetState_MaxHoleWidth(v))]),
        new("differential-pairs-routing", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_DifferentialPairsRouting"),
            "IPCB_DifferentialPairsRoutingRule.SetState_MinWidth/PreferedWidth/MaxWidth + MinGap/PreferedGap/MaxGap on every signal layer, SetState_MaxUncoupledLength",
            [new("min_width_mm", true, (r, l) => D(r).GetState_MinWidth(l!), (r, l, v) => D(r).SetState_MinWidth(l!, v)),
             new("preferred_width_mm", true, (r, l) => D(r).GetState_PreferedWidth(l!), (r, l, v) => D(r).SetState_PreferedWidth(l!, v)),
             new("max_width_mm", true, (r, l) => D(r).GetState_MaxWidth(l!), (r, l, v) => D(r).SetState_MaxWidth(l!, v)),
             new("min_gap_mm", true, (r, l) => D(r).GetState_MinGap(l!), (r, l, v) => D(r).SetState_MinGap(l!, v)),
             new("preferred_gap_mm", true, (r, l) => D(r).GetState_PreferedGap(l!), (r, l, v) => D(r).SetState_PreferedGap(l!, v)),
             new("max_gap_mm", true, (r, l) => D(r).GetState_MaxGap(l!), (r, l, v) => D(r).SetState_MaxGap(l!, v)),
             new("max_uncoupled_mm", false, (r, _) => D(r).GetState_MaxUncoupledLength(), (r, _, v) => D(r).SetState_MaxUncoupledLength(v))]),
        new("hole-size", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHoleSize"), "IPCB_MaxMinHoleSizeConstraint.SetState_MinLimit/MaxLimit (absolute values only)",
            [new("min_mm", false, (r, _) => H(r).GetState_MinLimit(), (r, _, v) => H(r).SetState_MinLimit(v)),
             new("max_mm", false, (r, _) => H(r).GetState_MaxLimit(), (r, _, v) => H(r).SetState_MaxLimit(v))],
            r => H(r).GetState_AbsoluteValues() ? null : "The hole-size rule is in percent mode; only absolute limits are written."),
        new("plane-connect", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_PowerPlaneConnectStyle"), "IPCB_PowerPlaneConnectStyleRule.SetState_ReliefExpansion/ReliefConductorWidth/ReliefAirGap",
            [new("expansion_mm", false, (r, _) => PC(r).GetState_ReliefExpansion(), (r, _, v) => PC(r).SetState_ReliefExpansion(v)),
             new("relief_width_mm", false, (r, _) => PC(r).GetState_ReliefConductorWidth(), (r, _, v) => PC(r).SetState_ReliefConductorWidth(v)),
             new("air_gap_mm", false, (r, _) => PC(r).GetState_ReliefAirGap(), (r, _, v) => PC(r).SetState_ReliefAirGap(v))]),
        new("plane-clearance", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_PowerPlaneClearance"), "IPCB_PowerPlaneClearanceRule.SetState_Clearance",
            [new("clearance_mm", false, (r, _) => PL(r).GetState_Clearance(), (r, _, v) => PL(r).SetState_Clearance(v))]),
        new("polygon-connect", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_PolygonConnectStyle"), "IPCB_PolygonConnectStyleRule.SetState_ReliefConductorWidth/ReliefAirGap",
            [new("relief_width_mm", false, (r, _) => PG(r).GetState_ReliefConductorWidth(), (r, _, v) => PG(r).SetState_ReliefConductorWidth(v)),
             new("air_gap_mm", false, (r, _) => PG(r).GetState_ReliefAirGap(), (r, _, v) => PG(r).SetState_ReliefAirGap(v))]),
        new("solder-mask-expansion", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_SolderMaskExpansion"), "IPCB_SolderMaskExpansionRule.SetState_Expansion",
            [new("expansion_mm", false, (r, _) => SM(r).GetState_Expansion(), (r, _, v) => SM(r).SetState_Expansion(v), Signed: true)]),
        new("paste-mask-expansion", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_PasteMaskExpansion"), "IPCB_PasteMaskExpansionRule.SetState_Expansion",
            [new("expansion_mm", false, (r, _) => PM(r).GetState_Expansion(), (r, _, v) => PM(r).SetState_Expansion(v), Signed: true)]),
        new("max-min-length", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinLength"), "IPCB_MaxMinLengthConstraint.SetState_MinLimit/MaxLimit",
            [new("min_mm", false, (r, _) => L(r).GetState_MinLimit(), (r, _, v) => L(r).SetState_MinLimit(v)),
             new("max_mm", false, (r, _) => L(r).GetState_MaxLimit(), (r, _, v) => L(r).SetState_MaxLimit(v))]),
        new("matched-lengths", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MatchedLengths"), "IPCB_MatchedNetLengthsConstraint.SetState_Tolerance",
            [new("tolerance_mm", false, (r, _) => ML(r).GetState_Tolerance(), (r, _, v) => ML(r).SetState_Tolerance(v))]),
        new("hole-to-hole-clearance", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_HoleToHoleClearance"), "IPCB_HoleToHoleClearanceRule.SetState_Gap",
            [new("gap_mm", false, (r, _) => HH(r).GetState_Gap(), (r, _, v) => HH(r).SetState_Gap(v))]),
        new("minimum-annular-ring", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumAnnularRing"), "IPCB_MinimumAnnularRing.SetState_Minimum",
            [new("minimum_mm", false, (r, _) => AR(r).GetState_Minimum(), (r, _, v) => AR(r).SetState_Minimum(v))]),
        new("minimum-solder-mask-sliver", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumSolderMaskSliver"), "IPCB_MinimumSolderMaskSliverRule.SetState_MinSolderMaskSliver",
            [new("sliver_mm", false, (r, _) => SV(r).GetState_MinSolderMaskSliver(), (r, _, v) => SV(r).SetState_MinSolderMaskSliver(v))]),
        new("silk-to-solder-mask-clearance", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSolderMaskClearance"), "IPCB_SilkToSolderMaskClearanceRule.SetState_SilkToMaskGap",
            [new("gap_mm", false, (r, _) => SS(r).GetState_SilkToMaskGap(), (r, _, v) => SS(r).SetState_SilkToMaskGap(v))]),
        new("silk-to-silk-clearance", () => AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSilkClearance"), "IPCB_SilkToSilkClearanceRule.SetState_SilkToSilkClearance",
            [new("gap_mm", false, (r, _) => SK(r).GetState_SilkToSilkClearance(), (r, _, v) => SK(r).SetState_SilkToSilkClearance(v))])
    ];

    internal static object KindFields() => Kinds.ToDictionary(kind => kind.Name, kind => kind.Fields.Select(field => field.Key).ToArray(), StringComparer.Ordinal);

    /// <summary>Generic = pcb.constraints.rule.* (params.values, any supported kind); otherwise the clearance pair
    /// (params.minimum_mm on a clearance rule, its original output shape).</summary>
    private sealed record Request(string Path, string ProjectPath, string RuleName, string? ExpectKind, IReadOnlyDictionary<string, long> Values, bool Generic, bool Create = false, bool Delete = false)
    {
        internal string ApplyName => Generic ? RuleApplyAction : ApplyAction;
    }

    private static Request ReadClearance(JsonElement parameters, string action, params string[] extra)
    {
        JsonFields.Only(parameters, action + " params", ["path", "project_path", "rule_name", "minimum_mm", .. extra]);
        var (path, projectPath, name) = ReadTarget(parameters, action);
        if (!parameters.TryGetProperty("minimum_mm", out var value))
            throw new ApiException(400, "MINIMUM_MM_INVALID", "params.minimum_mm must be a number above 0 and at most 100 (millimetres).");
        return new(path, projectPath, name, "clearance", new Dictionary<string, long>(StringComparer.Ordinal) { ["gap_mm"] = Millimetres(value, "params.minimum_mm", "MINIMUM_MM_INVALID") }, false);
    }

    private static Request ReadRule(JsonElement parameters, string action, params string[] extra)
    {
        JsonFields.Only(parameters, action + " params", ["path", "project_path", "rule_name", "kind", "values", "op", .. extra]);
        var op = JsonFields.String(parameters, "op") ?? "edit";
        if (op is not ("edit" or "create" or "delete"))
            throw new ApiException(400, "CONSTRAINT_OP_INVALID", "params.op must be edit (default: set values of an existing rule), delete (remove an existing rule) or create (add a missing rule).", new { op });
        var (path, projectPath, name) = ReadTarget(parameters, action);
        if (op == "delete")
        {
            // op delete removes the whole rule: no values; params.kind (optional) must match the rule's kind.
            if (parameters.TryGetProperty("values", out var none) && none.ValueKind != JsonValueKind.Null)
                throw new ApiException(400, "CONSTRAINT_DELETE_VALUES_FORBIDDEN", "op delete removes the whole rule and takes no params.values.");
            var deleteKind = JsonFields.String(parameters, "kind");
            if (deleteKind is not null && Kinds.All(value => value.Name != deleteKind))
                throw new ApiException(400, "CONSTRAINT_KIND_INVALID", "params.kind must be one of the supported rule kinds.", new { kinds = Kinds.Select(value => value.Name).ToArray() });
            return new(path, projectPath, name, deleteKind, new Dictionary<string, long>(StringComparer.Ordinal), true, Delete: op == "delete");
        }
        if (!parameters.TryGetProperty("values", out var given) || given.ValueKind != JsonValueKind.Object || !given.EnumerateObject().Any())
            throw new ApiException(400, "CONSTRAINT_VALUES_REQUIRED", action + " requires params.values: millimetre values keyed by the rule kind's fields; unnamed fields stay as they are.", new { fields = KindFields() });
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var property in given.EnumerateObject())
            values[property.Name] = Millimetres(property.Value, "params.values." + property.Name, "CONSTRAINT_VALUE_INVALID", signed: true);
        var kind = JsonFields.String(parameters, "kind");
        if (kind is not null && Kinds.All(value => value.Name != kind))
            throw new ApiException(400, "CONSTRAINT_KIND_INVALID", "params.kind must be one of the supported rule kinds.", new { kinds = Kinds.Select(value => value.Name).ToArray() });
        if (op == "create" && kind is null)
            throw new ApiException(400, "CONSTRAINT_KIND_REQUIRED", "op create requires params.kind (the kind of the rule to add).", new { kinds = Kinds.Select(value => value.Name).ToArray() });
        return new(path, projectPath, name, kind, values, true, op == "create");
    }

    private static (string Path, string ProjectPath, string RuleName) ReadTarget(JsonElement parameters, string action)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(JsonFields.String(parameters, "path") ?? throw new ApiException(400, "PATH_REQUIRED", action + " requires params.path (a PcbDoc)."));
        var projectPath = config.RequireAllowedPath(JsonFields.String(parameters, "project_path") ?? throw new ApiException(400, "PROJECT_PATH_REQUIRED", action + " requires params.project_path."));
        var name = JsonFields.String(parameters, "rule_name");
        if (string.IsNullOrWhiteSpace(name))
            throw new ApiException(400, "RULE_NAME_REQUIRED", action + " requires params.rule_name (the constraint's name).");
        return (path, projectPath, name!);
    }

    private static long Millimetres(JsonElement value, string label, string code, bool signed = false)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var mm) || (signed ? mm < -100 : !(mm > 0)) || mm > 100)
            throw new ApiException(400, code, label + (signed ? " must be a number from -100 to 100 (millimetres)." : " must be a number above 0 and at most 100 (millimetres)."));
        return (long)Math.Round(mm * 1_000_000);
    }

    /// <summary>Validates project, board and rule; returns the open board, its rule and the rule's kind. For op create a
    /// missing rule gives Rule = null (the kind comes from params.kind); an existing one is resolved like an edit.</summary>
    private static (IProject Project, PCB.IPCB_Board Board, PCB.IPCB_Rule? Rule, Kind? Kind) Resolve(IClient client, Request request)
    {
        if (!File.Exists(request.Path))
            throw new ApiException(404, "FILE_NOT_FOUND", request.Path);
        var project = WorkspaceActions.ResolveProject(JsonSerializer.SerializeToElement(new { project_path = request.ProjectPath }, JsonOptions.Default));
        if (!PcbBoardConstraintMigration.PcbPaths(project).Contains(Path.GetFullPath(request.Path), StringComparer.OrdinalIgnoreCase))
            throw new ApiException(409, "BOARD_NOT_IN_PROJECT", request.Path, new { project_path = request.ProjectPath });
        if (PcbRuleSystem.ProjectRuleSystem(project) != PcbRuleSystem.ConstraintManager)
            throw new ApiException(409, "PROJECT_NOT_CONSTRAINT_MANAGER",
                "The project uses classic rules; edit them with pcb.rules.apply. etch never converts a project on its own (project.constraint_manager.migrate needs an explicit confirm).", new { project_path = request.ProjectPath });
        var board = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
        if (!PcbRuleSystem.UsesConstraintManager(board))
            throw new ApiException(409, "BOARD_NOT_CONSTRAINT_MANAGER",
                "The project uses the Constraint Manager but this board still has classic rules (board migration pending: project.constraint_manager.migrate scope=board).", new { path = request.Path });
        // op delete is refused on Constraint Manager boards (live 2026-12-09, par3): removing the rule object + save leaves the
        // rule in the board's constraint data (IPCB_BoardEx has only GetState_ConstraintManagerData), so it comes back
        // on the next open; the public Remove* members of RT_SchConstraintsManager / INetProperties act on schematic
        // constraints, not on board rules. No half-delete: refuse before anything is opened for writing.
        if (request.Delete)
            throw new ApiException(422, "CONSTRAINT_DELETE_CM_UNSUPPORTED",
                "op delete is not supported on Constraint Manager boards: Altium's public API cannot remove a rule from the board's constraint data (the rule comes back on the next open). Remove it in the Constraint Manager UI; on classic boards pcb.rules.apply removes rules.",
                new { path = request.Path, rule_name = request.RuleName });
        if (request.Create && !PcbRuleActions.Rules(board).Any(value => string.Equals(value.GetState_Name(), request.RuleName, StringComparison.OrdinalIgnoreCase)))
        {
            var newKind = Kinds.First(value => value.Name == request.ExpectKind);
            CheckValues(newKind, request);
            return (project, board, null, newKind);
        }
        // op delete on a missing rule: nothing to remove (plan and apply answer unchanged).
        if (request.Delete && !Present(board, request))
            return (project, board, null, null);
        var (rule, kind) = FindRule(board, request);
        return (project, board, rule, kind);
    }

    /// <summary>A free (not yet added) rule object of the kind from Altium's public rule factory, named and scoped to All
    /// like a rule added in the Constraint Manager; the board takes it only inside the apply's PreProcess.</summary>
    private static PCB.IPCB_Rule NewRule(Kind kind, string name)
    {
        var rule = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", ""), kind.Native())
            ?? throw new ApiException(422, "RULE_CREATE_FAILED", kind.Name);
        rule.SetState_Name(name);
        rule.SetState_Scope1Expression("All");
        rule.SetState_Scope2Expression("All");
        rule.SetState_DRCEnabled(true);
        return rule;
    }

    private static (PCB.IPCB_Rule Rule, Kind Kind) FindRule(PCB.IPCB_Board board, Request request)
    {
        var rule = PcbRuleActions.Rules(board).FirstOrDefault(value => string.Equals(value.GetState_Name(), request.RuleName, StringComparison.Ordinal))
            ?? throw new ApiException(404, "CONSTRAINT_RULE_NOT_FOUND", request.RuleName);
        // Altium objects answer every .NET type test with yes: check the rule kind, then cast.
        var native = PCB.IPCB_RuleHelper.GetState_RuleKind(rule);
        var kind = Kinds.FirstOrDefault(value => native == value.Native());
        if (request.ExpectKind is not null && kind?.Name != request.ExpectKind)
            throw new ApiException(409, "CONSTRAINT_RULE_KIND_MISMATCH", request.Generic ? $"The named rule is not a {request.ExpectKind} rule." : "The named rule is not a clearance rule.",
                new { rule_name = request.RuleName, kind = kind?.Name });
        if (kind is null)
            throw new ApiException(409, "CONSTRAINT_RULE_KIND_UNSUPPORTED", "The named rule's kind has no Constraint Manager write; supported kinds are listed.",
                new { rule_name = request.RuleName, supported = Kinds.Select(value => value.Name).ToArray() });
        CheckValues(kind, request);
        if (!request.Delete && kind.Refuse?.Invoke(rule) is { } refusal)
            throw new ApiException(409, "CONSTRAINT_RULE_MODE_UNSUPPORTED", refusal, new { rule_name = request.RuleName, kind = kind.Name });
        return (rule, kind);
    }

    /// <summary>True when the board has a rule of the requested name (names compare case-insensitively).</summary>
    private static bool Present(PCB.IPCB_Board board, Request request) =>
        PcbRuleActions.Rules(board).Any(value => string.Equals(value.GetState_Name(), request.RuleName, StringComparison.OrdinalIgnoreCase));

    private static string Operation(Request request) => request.Delete ? "delete" : request.Create ? "create" : "edit";

    private static void CheckValues(Kind kind, Request request)
    {
        var unknown = request.Values.Keys.Where(key => kind.Fields.All(field => field.Key != key)).ToArray();
        if (unknown.Length != 0)
            throw new ApiException(400, "CONSTRAINT_VALUE_UNKNOWN", $"A {kind.Name} rule takes only its listed fields.", new { unknown, fields = kind.Fields.Select(field => field.Key).ToArray() });
        var unsigned = kind.Fields.Where(field => !field.Signed && request.Values.TryGetValue(field.Key, out var value) && value <= 0).Select(field => field.Key).ToArray();
        if (unsigned.Length != 0)
            throw new ApiException(400, "CONSTRAINT_VALUE_INVALID", "These fields must be above 0 (only mask expansions take zero or negative values).", new { fields = unsigned });
    }

    /// <summary>op create on a rule that already exists: unchanged when every requested value holds, else refused (an
    /// existing rule is edited with op edit, never replaced).</summary>
    private static void RefuseExisting(Request request, bool creating, Dictionary<string, long[]> state)
    {
        if (request.Create && !creating && !Holds(state, request.Values))
            throw new ApiException(409, "CONSTRAINT_RULE_EXISTS", "A rule of this name already exists with other values; use op edit to change it.",
                new { rule_name = request.RuleName, current = Show(state), planned = ShowWanted(request.Values) });
    }

    /// <summary>Every field's current value in nanometres: one per signal layer for layer-scoped fields.</summary>
    private static Dictionary<string, long[]> ReadValues(PCB.IPCB_Board board, PCB.IPCB_Rule rule, Kind kind)
    {
        var layers = kind.Fields.Any(field => field.PerLayer) ? PcbRuleActions.SignalLayers(board) : [];
        return kind.Fields.ToDictionary(field => field.Key, field => field.PerLayer
            ? layers.Select(layer => NativeUnits.CoordToNanometers(field.Get(rule, layer))).ToArray()
            : [NativeUnits.CoordToNanometers(field.Get(rule, null))], StringComparer.Ordinal);
    }

    /// <summary>Equal when both land on the same Altium coordinate (1 coord = 2.54 nm), one coordinate of slack for the
    /// millimetre-to-coordinate conversion.</summary>
    private static bool Same(long nanometers, long targetNm) =>
        Math.Abs(NativeUnits.NanometersToCoord(nanometers) - (long)NativeUnits.NanometersToCoord(targetNm)) <= 1;

    /// <summary>True when every requested value already holds (on every signal layer for layer-scoped fields).</summary>
    private static bool Holds(Dictionary<string, long[]> state, IReadOnlyDictionary<string, long> wanted) =>
        wanted.All(pair => state[pair.Key].Length != 0 && state[pair.Key].All(value => Same(value, pair.Value)));

    /// <summary>min &lt;= preferred &lt;= max must hold after the write for every triple the request touches (per layer).</summary>
    private static void CheckOrder(Kind kind, Dictionary<string, long[]> state, IReadOnlyDictionary<string, long> wanted)
    {
        foreach (var min in kind.Fields.Where(field => field.Key.StartsWith("min_", StringComparison.Ordinal)))
        {
            // min <= preferred <= max, or min <= max for kinds without a preferred value.
            var keys = new[] { min.Key, "preferred_" + min.Key[4..], "max_" + min.Key[4..] }.Where(state.ContainsKey).ToArray();
            if (keys.Length < 2 || !keys.Any(wanted.ContainsKey))
                continue;
            for (var index = 0; index < state[min.Key].Length; index++)
            {
                var values = keys.Select(key => wanted.TryGetValue(key, out var value) ? value : state[key][index]).ToArray();
                if (values.Zip(values.Skip(1)).Any(pair => pair.First > pair.Second))
                    throw new ApiException(400, "CONSTRAINT_VALUES_ORDER", string.Join(" <= ", keys) + " must hold after the write.", new { fields = keys, nanometers = values });
            }
        }
    }

    private static string NmKey(string key) => key[..^3] + "_nm";

    /// <summary>Compact values: one number per field, or the per-signal-layer list when the layers differ.</summary>
    private static Dictionary<string, object> Show(Dictionary<string, long[]> state) =>
        state.ToDictionary(pair => NmKey(pair.Key), pair => pair.Value.Distinct().Count() == 1 ? (object)pair.Value[0] : pair.Value, StringComparer.Ordinal);

    private static Dictionary<string, long> ShowWanted(IReadOnlyDictionary<string, long> wanted) =>
        wanted.ToDictionary(pair => NmKey(pair.Key), pair => pair.Value, StringComparer.Ordinal);

    private static bool IsMatrix(PCB.IPCB_Rule rule, Kind kind) =>
        kind.Name == "clearance" && ((RT_PCB.IPCB_ClearanceConstraint)(object)rule).GetState_IsMatrix();

    internal static object Plan(IClient client, JsonElement parameters) => PlanCore(client, ReadClearance(parameters, PlanAction));

    internal static object RulePlan(IClient client, JsonElement parameters) => PlanCore(client, ReadRule(parameters, RulePlanAction));

    private static object PlanCore(IClient client, Request request)
    {
        var wasOpen = IClientHelper.GetDocumentByPath(client, request.Path) is not null;
        var sha = PcbRuleSystem.Sha256(request.Path);
        var (_, board, found, resolved) = Resolve(client, request);
        if (request.Delete)
        {
            var present = found is null ? null : Show(ReadValues(board, found, resolved!));
            var dirty = IClientHelper.GetDocumentByPath(client, request.Path)?.GetModified() == true;
            if (PcbRuleSystem.Sha256(request.Path) != sha)
                throw new ApiException(500, "PCB_CONSTRAINTS_PLAN_MUTATED_FILE", request.Path);
            return new
            {
                status = found is null ? "unchanged" : "planned", operation = Operation(request), rule_exists = found is not null,
                path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, kind = resolved?.Name, rule_system = PcbRuleSystem.Of(board),
                current = present, expected_sha256 = "sha256:" + sha, board_was_open = wasOpen, unsaved_changes = dirty,
                apply = RuleApplyAction + " with the same params and expected_sha256",
                authority = "IPCB_BoardEx.GetState_UseConstraintManager, board rule iterator, IPCB_RuleHelper.GetState_RuleKind; read-only"
            };
        }
        var kind = resolved!;
        var creating = found is null;
        var rule = found ?? NewRule(kind, request.RuleName);
        var current = ReadValues(board, rule, kind);
        RefuseExisting(request, creating, current);
        CheckOrder(kind, current, request.Values);
        var modified = IClientHelper.GetDocumentByPath(client, request.Path)?.GetModified() == true;
        if (PcbRuleSystem.Sha256(request.Path) != sha)
            throw new ApiException(500, "PCB_CONSTRAINTS_PLAN_MUTATED_FILE", request.Path);
        var status = !creating && Holds(current, request.Values) ? "unchanged" : "planned";
        var isMatrix = !creating && IsMatrix(rule, kind);
        if (!request.Generic)
            return new
            {
                status, path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, rule_system = PcbRuleSystem.Of(board),
                current_minimum_nm = current["gap_mm"][0], planned_minimum_nm = request.Values["gap_mm"], is_matrix = isMatrix,
                expected_sha256 = "sha256:" + sha, board_was_open = wasOpen, unsaved_changes = modified,
                apply = ApplyAction + " with the same params and expected_sha256",
                authority = "IPCB_BoardEx.GetState_UseConstraintManager, IPCB_ClearanceConstraint.GetState_Gap; read-only"
            };
        return new
        {
            status, operation = Operation(request), rule_exists = !creating,
            path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, kind = kind.Name, rule_system = PcbRuleSystem.Of(board),
            current = creating ? null : Show(current), factory_defaults = creating ? Show(current) : null, planned = ShowWanted(request.Values), fields = kind.Fields.Select(field => field.Key).ToArray(),
            layer_scope = kind.Fields.Any(field => field.PerLayer) ? "every signal layer" : null, is_matrix = isMatrix,
            expected_sha256 = "sha256:" + sha, board_was_open = wasOpen, unsaved_changes = modified,
            apply = RuleApplyAction + " with the same params and expected_sha256",
            authority = "IPCB_BoardEx.GetState_UseConstraintManager, IPCB_RuleHelper.GetState_RuleKind, " + kind.Route.Replace("SetState_", "GetState_") + "; read-only"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters) =>
        ApplyCore(client, ReadClearance(parameters, ApplyAction, "expected_sha256"), JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256"));

    internal static object RuleApply(IClient client, JsonElement parameters) =>
        ApplyCore(client, ReadRule(parameters, RuleApplyAction, "expected_sha256"), JsonFields.String(parameters, "expected_sha256") ?? throw new ApiException(400, "FIELD_REQUIRED", "expected_sha256"));

    private static object ApplyCore(IClient client, Request request, string expected)
    {
        if (!ServerConfig.IsCandidateOrDaily(request.Path))
            throw new ApiException(403, "CANDIDATE_TARGET_REQUIRED",
                "Constraint Manager writes run only on a candidate target (below the work root's canaries folder or the daily work root, never a release root).", new { path = request.Path });
        if (!File.Exists(request.Path))
            throw new ApiException(404, "FILE_NOT_FOUND", request.Path);
        var actual = PcbRuleSystem.Sha256(request.Path);
        if (!string.Equals(actual, expected.Replace("sha256:", ""), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", request.Path, new { expected, actual = "sha256:" + actual });
        AutomationModule.LeaseDocumentPaths([request.ProjectPath, request.Path]);
        if (IClientHelper.GetDocumentByPath(client, request.Path) is { } dirty && dirty.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.Path);
        var (project, board, found, resolved) = Resolve(client, request);
        if (IProjectHelper.DM_ServerDocument(project) is { } projectDocument && projectDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", request.ProjectPath);
        if (request.Delete && found is null)
            return new { status = "unchanged", changed = false, operation = Operation(request), rule_exists = false, path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, files_changed = Array.Empty<string>() };
        var kind = resolved!;
        var creating = found is null;
        var rule = found ?? NewRule(kind, request.RuleName);
        var before = ReadValues(board, rule, kind);
        RefuseExisting(request, creating, before);
        var beforeData = ((RT_PCB.IPCB_BoardEx)(object)board).GetState_ConstraintManagerData() ?? "";
        if (!creating && !request.Delete && IsMatrix(rule, kind))
            throw new ApiException(409, "CONSTRAINT_CLEARANCE_MATRIX_UNSUPPORTED", "The clearance constraint uses the per-object-type matrix; the apply writes the single minimum only.");
        CheckOrder(kind, before, request.Values);
        if (!creating && !request.Delete && Holds(before, request.Values))
            return request.Generic
                ? new { status = "unchanged", changed = false, operation = Operation(request), path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, kind = kind.Name, values = Show(before), files_changed = Array.Empty<string>(), sha256 = actual }
                : new { status = "unchanged", changed = false, path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, minimum_nm = before["gap_mm"][0], files_changed = Array.Empty<string>(), sha256 = actual };

        var folder = Path.GetDirectoryName(request.ProjectPath)!;
        var filesBefore = PcbBoardConstraintMigration.Files(folder);
        var backup = Path.Combine(folder, EtchSidecars.Backups, "constraint-" + kind.Name + "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff"));
        Directory.CreateDirectory(backup);
        foreach (var file in filesBefore.Keys)
            File.Copy(Path.Combine(folder, file), Path.Combine(backup, file), false);
        var phase = "start";
        object? model = null;
        var after = before;
        string afterData = beforeData;
        PcbBoardConstraintMigration.DisarmAdvancedKeyError();
        PcbBoardConstraintMigration.DrainAbsorbed();
        object[] dialogs = [];
        try
        {
            // One dialog session covers every native step: only Altium's 'Advanced' key error box is declared
            // (registry policy shared with the board migration) and only after the Constraint Manager
            // document closes; any other window fails the action and the folder is restored.
            using var policy = ActionDialogPolicy.Start(request.ApplyName, PcbBoardConstraintMigration.AdvancedKeyErrorOnly, TimeSpan.FromSeconds(300));
            _policy = policy;
            // Route (live-proven 2026-12-09 on a CM board): the public rule object takes the new values; the board save
            // keeps them, and the Constraint Manager's open + Save below syncs them into the board's constraint data.
            phase = creating ? "create-object" : "edit-object";
            if (request.Delete) phase = "delete-object";
            var layers = kind.Fields.Any(field => field.PerLayer) ? PcbRuleActions.SignalLayers(board) : [];
            var pcbServer = PCB.GlobalVars.PCBServer!;
            pcbServer.PreProcess();
            try
            {
                // op delete: the rule leaves the board inside PreProcess (as pcb.rules.apply removes classic rules).
                if (request.Delete)
                    board.RemovePCBObject(rule);
                else
                {
                if (!creating) rule.BeginModify();
                try
                {
                    foreach (var field in kind.Fields.Where(field => request.Values.ContainsKey(field.Key)))
                    {
                        var coord = NativeUnits.NanometersToCoord(request.Values[field.Key]);
                        if (!field.PerLayer) field.Set(rule, null, coord);
                        else foreach (var layer in layers) field.Set(rule, layer, coord);
                    }
                }
                finally { if (!creating) rule.EndModify(); }
                // op create: the configured factory object joins the board only now, inside PreProcess (same pattern as
                // pcb.rules.apply on classic boards); the save + Constraint Manager sync below then carry it like an edit.
                if (creating)
                    board.AddPCBObject(rule);
                }
            }
            finally { pcbServer.PostProcess(); }
            IClientHelper.GetDocumentByPath(client, request.Path)?.SetModified(true);
            model = new { route = kind.Route, live = request.Delete ? (object)new { present = Present(board, request) } : Show(ReadValues(board, rule, kind)) };
            phase = "save-board";
            if (IClientHelper.GetDocumentByPath(client, request.Path) is { } doc && doc.GetModified())
                doc.DoSafeFileSave("");
            Pump(500);
            if (IClientHelper.GetDocumentByPath(client, request.Path)?.GetModified() == true)
                throw new ApiException(422, "PCBDOC_SAVE_FAILED", request.Path);
            phase = "save-project";
            SaveProject(project, request.ProjectPath);
            // Same close order as the board migration: the Constraint Manager document through its own File » Close,
            // then the board.
            phase = "close-constraint-manager-view";
            PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);
            if (PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count != 0
                && string.Equals(PcbBoardConstraintMigration.CurrentKind(client), PcbBoardConstraintMigration.ViewKind, StringComparison.OrdinalIgnoreCase))
            {
                var closeParameters = "ObjectKind=Document";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.CloseProcess, ref closeParameters, IClientHelper.GetCurrentView(client));
                Pump(1500);
            }
            phase = "close-board";
            PcbBoardConstraintMigration.CloseBoardWithConstraintViews(client, request.Path);
            Pump(500);
            phase = "reopen-board";
            var reopened = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
            var stillThere = request.Delete && Present(reopened, request);
            after = request.Delete ? new Dictionary<string, long[]>(StringComparer.Ordinal) : ReadValues(reopened, FindRule(reopened, request).Rule, kind);
            afterData = ((RT_PCB.IPCB_BoardEx)(object)reopened).GetState_ConstraintManagerData() ?? "";
            phase = "readback";
            var problems = new List<string>();
            if (!PcbRuleSystem.UsesConstraintManager(reopened)) problems.Add("the board no longer uses the Constraint Manager");
            if (request.Delete ? stillThere : !Holds(after, request.Values))
                problems.Add(request.Delete ? "the rule is still on the board after a fresh open" : "the rule values after a fresh open differ from the requested values");
            if (problems.Count != 0)
                throw new ApiException(422, "CONSTRAINT_WRITE_READBACK_MISMATCH", string.Join("; ", problems), new { before = Show(before), after = Show(after), model });
            {
                // The object write leaves the Constraint Manager's data untouched; its open (sync from the board) + Save writes it.
                phase = "sync-cm-open";
                var cmOpen = "";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.OpenProcess, ref cmOpen, IClientHelper.GetCurrentView(client));
                Pump(1500);
                var cmViews = PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count;
                phase = "sync-cm-save";
                var cmSave = "";
                NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.SaveProcess, ref cmSave, IClientHelper.GetCurrentView(client));
                Pump(1500);
                var liveAfterCm = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, request.Path);
                object? cmLive = liveAfterCm is null ? null : request.Delete ? new { present = Present(liveAfterCm, request) } : Show(ReadValues(liveAfterCm, FindRule(liveAfterCm, request).Rule, kind));
                if (IClientHelper.GetDocumentByPath(client, request.Path) is { } cmDoc && cmDoc.GetModified())
                    cmDoc.DoSafeFileSave("");
                SaveProject(project, request.ProjectPath);
                phase = "sync-cm-close";
                PcbBoardConstraintMigration.ArmAdvancedKeyError(phase);
                if (PcbBoardConstraintMigration.ConstraintViews(client, request.Path).Count != 0
                    && string.Equals(PcbBoardConstraintMigration.CurrentKind(client), PcbBoardConstraintMigration.ViewKind, StringComparison.OrdinalIgnoreCase))
                {
                    var cmClose = "ObjectKind=Document";
                    NativeProcessPolicy.Dispatch(client, PcbBoardConstraintMigration.CloseProcess, ref cmClose, IClientHelper.GetCurrentView(client));
                    Pump(1500);
                }
                PcbBoardConstraintMigration.CloseBoardWithConstraintViews(client, request.Path);
                Pump(500);
                phase = "sync-cm-reopen";
                var again = PcbBoardConstraintMigration.OpenBoard(client, request.Path);
                var cameBack = request.Delete && Present(again, request);
                var againValues = request.Delete ? new Dictionary<string, long[]>(StringComparer.Ordinal) : ReadValues(again, FindRule(again, request).Rule, kind);
                var againData = ((RT_PCB.IPCB_BoardEx)(object)again).GetState_ConstraintManagerData() ?? "";
                model = new { route = kind.Route, first_reopen = Show(after), cm_views = cmViews, cm_live = cmLive, cm_reopen = Show(againValues), cm_data_changed = againData != beforeData, still_cm = PcbRuleSystem.UsesConstraintManager(again) };
                var sync = new List<string>();
                if (cmViews == 0) sync.Add("the Constraint Manager did not open");
                if (!PcbRuleSystem.UsesConstraintManager(again)) sync.Add("the board no longer uses the Constraint Manager");
                if (request.Delete ? cameBack : !Holds(againValues, request.Values))
                    sync.Add(request.Delete ? "the rule came back after the Constraint Manager sync" : "the rule values after the Constraint Manager sync differ from the requested values");
                if (againData.Length == 0 || againData == beforeData) sync.Add("the board's constraint data did not change");
                if (sync.Count != 0)
                    throw new ApiException(422, "CONSTRAINT_MANAGER_SYNC_REVERTED", string.Join("; ", sync), model);
                after = againValues; afterData = againData;
            }
            phase = "save-project-after-reopen";
            SaveProject(project, request.ProjectPath);
            if (PcbBoardConstraintMigration.ProjectModified(project))
                throw new ApiException(422, "PROJECT_CHANGED_AFTER_SAVE", request.ProjectPath);
        }
        catch (Exception error)
        {
            _policy = null;
            PcbBoardConstraintMigration.DisarmAdvancedKeyError();
            PcbBoardConstraintMigration.Restore(client, folder, backup, filesBefore, request.Path, project);
            var api = error as ApiException;
            throw new ApiException(422, "CONSTRAINT_WRITE_ROLLED_BACK", "The Constraint Manager write failed; the project folder was restored from the backup.",
                new { error = error.Message, code = api?.Code, details = api?.Details, phase, model, backup, dialogs = PcbBoardConstraintMigration.DrainAbsorbed() });
        }
        finally
        {
            _policy = null;
            PcbBoardConstraintMigration.DisarmAdvancedKeyError();
        }
        dialogs = PcbBoardConstraintMigration.DrainAbsorbed();
        var filesAfter = PcbBoardConstraintMigration.Files(folder);
        var changedFiles = filesAfter.Where(pair => !filesBefore.TryGetValue(pair.Key, out var hash) || hash != pair.Value).Select(pair => pair.Key).OrderBy(value => value, StringComparer.OrdinalIgnoreCase).ToArray();
        var authority = kind.Route + " + native save, ConstraintsManager:OpenPcbConstraintsManager + ConstraintsManager:Save (sync), fresh-open rule object + constraint data readback";
        if (!request.Generic)
            return new
            {
                status = "applied", dialogs, changed = true, path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName,
                before_minimum_nm = before["gap_mm"][0], after_minimum_nm = after["gap_mm"][0], model, constraint_data_length = afterData.Length,
                files_changed = changedFiles, backup, sha256 = PcbRuleSystem.Sha256(request.Path), authority
            };
        return new
        {
            status = "applied", dialogs, changed = true, operation = Operation(request), created = creating, deleted = request.Delete,
            path = request.Path, project_path = request.ProjectPath, rule_name = request.RuleName, kind = kind.Name,
            before = creating ? null : Show(before), factory_defaults = creating ? Show(before) : null, after = request.Delete ? null : Show(after), model, constraint_data_length = afterData.Length,
            files_changed = changedFiles, backup, sha256 = PcbRuleSystem.Sha256(request.Path), authority
        };
    }

    [ThreadStatic] private static ActionDialogPolicy.Driver? _policy;

    /// <summary>Lets Altium process its message queue under the apply's dialog session: a dialog the session fails
    /// (anything but the declared box) surfaces here and the apply rolls back.</summary>
    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until && _policy?.Failure is null) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
        if (_policy?.Failure is { } failure)
            throw failure;
    }

    private static void SaveProject(IProject project, string projectPath)
    {
        if (IProjectHelper.DM_ServerDocument(project) is not { } document || !document.GetModified())
            return;
        document.DoSafeFileSave("");
        Pump(500);
        if (document.GetModified())
            throw new ApiException(422, "PROJECT_SAVE_FAILED", projectPath);
    }
}

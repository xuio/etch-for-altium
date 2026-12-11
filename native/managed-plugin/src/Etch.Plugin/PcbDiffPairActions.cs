using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// Differential pairs from nets: pcb.diff_pairs.plan (read-only) and pcb.diff_pairs.apply (hash-bound). Desired pairs
/// come from suffix patterns and/or explicit net pairs (DiffPairCore); one optional differential-pair class collects
/// them. Apply writes native IPCB_DifferentialPair objects and the class, saves, reopens and re-plans to empty, and
/// restores the file otherwise. Both report the dominant Differential Pairs Routing rule of every pair.
/// </summary>
internal static class PcbDiffPairActions
{
    static readonly string[] PlanFields = ["path", "patterns", "pairs", "class_name"];

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.diff_pairs.plan params", PlanFields);
        var context = PcbTopologyActions.Open(client, parameters);
        var (request, plan) = Compute(context.Board, parameters);
        return new
        {
            schema = "org.etch.pcb-diff-pairs-plan",
            version = "1.0.0",
            path = context.Path,
            sha256 = PcbTopologyActions.Hash(context.Path),
            status = plan.Blockers.Length > 0 ? "blocked" : plan.ChangeCount == 0 ? "noop" : "planned",
            patterns = request.Patterns,
            plan = DiffPairCore.ToJson(plan),
            pairs = PairReport(context.Board),
            authority = "native IPCB_Net / IPCB_DifferentialPair / differential-pair IPCB_ObjectClass readback compared with the desired pairs (DiffPairCore); rule = IPCB_Board FindDominantRuleForObject(eRule_DifferentialPairsRouting)"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.diff_pairs.apply params", [.. PlanFields, "expected_sha256"]);
        var context = PcbTopologyActions.Open(client, parameters, true);
        var expected = PcbTopologyActions.Required(parameters, "expected_sha256");
        PcbTopologyActions.GuardHash(context.Path, expected);
        var (_, plan) = Compute(context.Board, parameters);
        if (plan.Blockers.Length > 0)
            throw new ApiException(409, "DIFF_PAIRS_PLAN_BLOCKED", "The plan has blockers; nothing was changed.", new { plan = DiffPairCore.ToJson(plan) });
        if (plan.ChangeCount == 0)
            return new { status = "noop", path = context.Path, output_sha256 = PcbTopologyActions.Hash(context.Path), plan = DiffPairCore.ToJson(plan), pairs = PairReport(context.Board) };
        var backup = PcbTopologyActions.Backup(context.Path);
        try
        {
            context.Server.PreProcess();
            try { Write(context, plan); }
            finally { context.Server.PostProcess(); }
            PcbTopologyActions.SaveReopen(client, context);
            var reopened = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
            var (_, after) = Compute(reopened, parameters);
            if (after.ChangeCount != 0 || after.Blockers.Length != 0)
                throw new ApiException(422, "DIFF_PAIRS_READBACK_MISMATCH", "The pairs did not match the desired state after save/reopen.", new { residual = DiffPairCore.ToJson(after) });
            return new
            {
                status = "applied",
                path = context.Path,
                backup,
                input_sha256 = expected,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                plan = DiffPairCore.ToJson(plan),
                replan_change_count = after.ChangeCount,
                pairs = PairReport(reopened),
                authority = "AD26 IPCB_ServerInterface.PCBObjectFactory(eDifferentialPairObject) + IPCB_DifferentialPairHelper.SetState_PositiveNet/NegativeNet, PCBClassFactoryByClassMember(eClassMemberKind_DifferentialPair); safe-save/close/reopen, re-plan to empty"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "PCB_DIFF_PAIRS_ROLLED_BACK"); throw; }
    }

    static PCB.IPCB_DifferentialPair[] Pairs(PCB.IPCB_Board board) => PcbTopologyActions.Objects(board)
        .Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject")).Cast<PCB.IPCB_DifferentialPair>().ToArray();

    static PCB.IPCB_ObjectClass? PairClass(PCB.IPCB_Board board, string name) => PcbTopologyActions.Objects(board)
        .Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
        .FirstOrDefault(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair")
            && string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase));

    static string[] Members(PCB.IPCB_ObjectClass value)
        => Enumerable.Range(0, ((PCB.IPCB_ObjectClass2)value).GetState_MembersCount()).Select(value.GetState_MemberName).ToArray();

    static (DiffPairCore.Request, DiffPairCore.Plan) Compute(PCB.IPCB_Board board, JsonElement parameters)
    {
        var patterns = parameters.TryGetProperty("patterns", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        foreach (var pattern in patterns)
            try { DiffPairCore.ParsePattern(pattern); }
            catch (ArgumentException error) { throw new ApiException(400, "DIFF_PAIR_PATTERN_INVALID", error.Message); }
        var explicitPairs = parameters.TryGetProperty("pairs", out var pairs) && pairs.ValueKind == JsonValueKind.Array
            ? pairs.EnumerateArray().Select(item =>
            {
                JsonFields.Only(item, "pairs[]", "name", "positive_net", "negative_net", "present");
                return new DiffPairCore.Desired(JsonFields.String(item, "name"), JsonFields.String(item, "positive_net"), JsonFields.String(item, "negative_net"), JsonFields.Bool(item, "present", true));
            }).ToArray() : [];
        if (patterns.Length == 0 && explicitPairs.Length == 0)
            throw new ApiException(400, "DIFF_PAIRS_REQUEST_EMPTY", "Give patterns and/or pairs.");
        var className = JsonFields.String(parameters, "class_name");
        var existingClass = string.IsNullOrWhiteSpace(className) ? null : PairClass(board, className);
        var request = new DiffPairCore.Request(
            PcbTopologyActions.Nets(board).Values.Select(net => net.GetState_Name()).ToArray(),
            Pairs(board).Select(pair => new DiffPairCore.Existing(pair.GetState_Name() ?? "",
                PCB.IPCB_DifferentialPairHelper.GetState_PositiveNet(pair)?.GetState_Name(), PCB.IPCB_DifferentialPairHelper.GetState_NegativeNet(pair)?.GetState_Name())).ToArray(),
            explicitPairs, patterns, className, existingClass is null ? null : Members(existingClass));
        return (request, DiffPairCore.Compute(request));
    }

    static void Write(PcbTopologyActions.Context context, DiffPairCore.Plan plan)
    {
        var board = context.Board;
        var nets = PcbTopologyActions.Nets(board);
        var pairs = Pairs(board).ToDictionary(pair => pair.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var change in plan.Changes.Where(change => change.Op == "delete"))
            board.RemovePCBObject(pairs[change.ExistingName!]);
        foreach (var change in plan.Changes.Where(change => change.Op is "create" or "update"))
        {
            PCB.IPCB_DifferentialPair pair;
            if (change.Op == "create")
            {
                pair = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(context.Server, AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject"),
                    AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_DifferentialPair
                    ?? throw new ApiException(422, "DIFFERENTIAL_PAIR_CREATE_FAILED", change.Name);
                pair.SetState_Name(change.Name);
                board.AddPCBObject(pair);
            }
            else
            {
                pair = pairs[change.ExistingName!];
                pair.SetState_Name(change.Name);
            }
            PCB.IPCB_DifferentialPairHelper.SetState_PositiveNet(pair, nets[change.Positive!]);
            PCB.IPCB_DifferentialPairHelper.SetState_NegativeNet(pair, nets[change.Negative!]);
        }
        if (plan.Class is { Op: not "noop" } cls)
        {
            var value = PairClass(board, cls.Name);
            if (value is null)
            {
                value = PCB.IPCB_ServerInterfaceHelper.PCBClassFactoryByClassMember(context.Server, AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair"))
                    ?? throw new ApiException(422, "CLASS_CREATE_FAILED", cls.Name);
                value.SetState_Name(cls.Name);
                board.AddPCBObject(value);
            }
            value.RemoveAllMembers();
            foreach (var member in cls.Members)
                value.AddMemberByName(member);
        }
    }

    /// <summary>Every native pair with its nets, classes and dominant Differential Pairs Routing rule, plus rule findings.</summary>
    internal static object PairReport(PCB.IPCB_Board board)
    {
        var diffProfiles = new List<string>();
        try
        {
            if (PCB.IPCB_BoardHelper.GetState_MasterStack(board) is PCB.IPCB_MasterLayerStack2 stack)
                for (var index = 0; index < stack.GetImpedanceProfileCount(); index++)
                    if (PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(stack, index) is { } profile && profile.GetState_IsDiffPair())
                        diffProfiles.Add(profile.GetState_Name());
        }
        catch (Exception) { }
        var classes = PcbTopologyActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject")).Cast<PCB.IPCB_ObjectClass>()
            .Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair"))
            .Select(value => (Name: value.GetState_Name() ?? "", Members: Members(value))).Where(value => !value.Name.StartsWith("All ", StringComparison.OrdinalIgnoreCase)).ToArray();
        var layers = PcbRuleActions.SignalLayerRows(board);
        var kind = AltiumEnum.Value<PCB.TRuleKind>("eRule_DifferentialPairsRouting");
        var rows = Pairs(board).OrderBy(pair => pair.GetState_Name(), StringComparer.OrdinalIgnoreCase).Select(pair =>
        {
            var name = pair.GetState_Name() ?? "";
            var rule = PCB.IPCB_BoardHelper.FindDominantRuleForObject(board, pair, kind);
            var findings = new List<string>();
            object? ruleRow = null;
            if (rule is null)
                findings.Add("PAIR_RULE_MISSING");
            else
            {
                var differential = (PCB.IPCB_DifferentialPairsRoutingRule)rule;
                var scope = rule.GetState_Scope1Expression() ?? "";
                if (string.Equals(scope.Trim(), "All", StringComparison.OrdinalIgnoreCase))
                    findings.Add("PAIR_RULE_DEFAULT_SCOPE_ONLY");
                if (!rule.GetState_DRCEnabled())
                    findings.Add("PAIR_RULE_DISABLED");
                if (diffProfiles.Count > 0 && !differential.GetState_ImpedanceDriven())
                    findings.Add("PAIR_RULE_NOT_FROM_IMPEDANCE_PROFILE");
                ruleRow = new { name = rule.GetState_Name(), scope1 = scope, enabled = rule.GetState_DRCEnabled(), properties = PcbRuleActions.DifferentialProperties(differential, layers) };
            }
            return new
            {
                name,
                positive_net = PCB.IPCB_DifferentialPairHelper.GetState_PositiveNet(pair)?.GetState_Name(),
                negative_net = PCB.IPCB_DifferentialPairHelper.GetState_NegativeNet(pair)?.GetState_Name(),
                classes = classes.Where(value => value.Members.Contains(name, StringComparer.OrdinalIgnoreCase)).Select(value => value.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray(),
                rule = ruleRow,
                findings = findings.ToArray()
            };
        }).ToArray();
        return new
        {
            differential_impedance_profiles = diffProfiles.ToArray(),
            classes = classes.Select(value => new { name = value.Name, members = value.Members.Order(StringComparer.OrdinalIgnoreCase).ToArray() }).OrderBy(value => value.name, StringComparer.OrdinalIgnoreCase).ToArray(),
            pairs = rows,
            rule_finding_count = rows.Sum(row => row.findings.Length)
        };
    }
}

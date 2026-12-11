using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// PCB collision authority.
/// <list type="bullet">
/// <item><c>pcb.drc</c> collision pass: a dedicated native batch DRC restricted to rule kind 24
/// (Component Clearance) with in-memory, unsaved DRC options (proven live),
/// so a board whose batch rule set omits kind 24, or whose 500-violation limit is spent by other
/// rules, can no longer report "passed" silently. By default only DRC <em>options</em> change;
/// <c>collision_rule_policy=enforce-body</c> also enables every kind-24 rule in memory as a body
/// check (proven on a test machine). Every option and rule state is
/// restored and re-read before the main pass runs.</item>
/// <item><c>pcb.collision.check</c>: per component pair verdicts through the shared dominant-rule
/// gate <see cref="GeometryDistanceActions.GatedActualCheck"/> (ActualCheck only when the
/// dominant kind-24 rule is enabled and in binary scope). Read-only.</item>
/// </list>
/// Public typed ABI only (PCBInterfaces.IPCB_Board2, RT_PCB options/constraints/violations); no
/// RE binding, no saves, no dialogs (the global monitor fails any modal closed).
/// </summary>
internal static class PcbCollisionActions
{
    internal const string Schema = "org.etch.pcb-collision-check";
    internal const string Version = "1.1.0";
    internal const int DefaultCollisionMaxViolations = 10000;
    internal const int DefaultMaxPairs = 20000;
    internal const string ComponentBodyMode = "component-body";

    /// <summary>RT_PCB.TComponentCollisionCheckMode.eComponentBodyCheck; modes 0-2 are ignored by
    /// the native setter and read back 3 (E09, mode readbacks).</summary>
    private const int ComponentBodyModeValue = 3;

    /// <summary>One coordinate step of slack per bound plus rounding; 1000 units = 2.54 µm.</summary>
    private const int AabbSlack = 1_000;

    /// <summary>Native coordinate in nm (2.54), from the same EDP scale as NativeUnits; 3D contact
    /// points come back as doubles in native coordinates (evidence 36 contact_points_internal).</summary>
    private static readonly double NanometersPerCoordinate = NativeUnits.CoordToMillimeters(1_000_000L);

    internal sealed record DrcOptionsCensus(int[] batch_rule_kinds, int[] online_rule_kinds, int max_violations, bool make_report, bool create_violation_objects,
        bool include_pcb_health, bool check_external_netlist, bool internal_plane_warnings);

    internal sealed record ComponentClearanceRule(string name, string? unique_id, bool enabled, string scope1, string scope2, long gap_nm, long horizontal_gap_nm,
        long vertical_gap_nm, int mode, string collision_mode, bool check_component_boundary, bool do_not_check_without_3d_body, bool show_distances);

    // ---------------------------------------------------------------- DRC options census

    internal static RT_PCB.IPCB_DesignRuleCheckerOptions Options(PCB.IPCB_Board board) =>
        ((PCBInterfaces.IPCB_Board2)(object)board).GetState_DesignRuleCheckerOptions()
        ?? throw new ApiException(422, "DRC_OPTIONS_UNAVAILABLE", "IPCB_Board2.GetState_DesignRuleCheckerOptions returned no options object.");

    internal static DrcOptionsCensus Census(RT_PCB.IPCB_DesignRuleCheckerOptions options) => new(
        options.GetState_RuleSetToCheck().GetValues().Select(kind => (int)kind).Order().ToArray(),
        options.GetState_OnLineRuleSetToCheck().GetValues().Select(kind => (int)kind).Order().ToArray(),
        options.GetState_MaxViolationCount(),
        options.GetState_DoMakeDRCFile(),
        options.GetState_DoMakeDRCErrorList(),
        options.GetState_IncludePCBHealth(),
        options.GetState_CheckExternalNetList(),
        ((PCB.IPCB_DesignRuleCheckerOptions)(object)options).GetState_InternalPlaneWarnings());

    /// <summary>Restores every option the collision pass touches from the census.
    /// The online rule set and plane warnings are never written; they are only compared.</summary>
    private static void Restore(RT_PCB.IPCB_DesignRuleCheckerOptions options, DrcOptionsCensus census)
    {
        // Construct the set from enums and pass by ref (static/03b); never synthesize bytes.
        var kinds = new RT_PCB.TRuleSet(census.batch_rule_kinds.Select(kind => (RT_PCB.TRuleKind)kind).ToArray());
        options.SetState_RuleSetToCheck(ref kinds);
        options.SetState_MaxViolationCount(census.max_violations);
        options.SetState_DoMakeDRCFile(census.make_report);
        options.SetState_DoMakeDRCErrorList(census.create_violation_objects);
        options.SetState_CheckExternalNetList(census.check_external_netlist);
        options.SetState_IncludePCBHealth(census.include_pcb_health);
    }

    private static bool Same(DrcOptionsCensus a, DrcOptionsCensus b) => CanonicalJson.Hash(a) == CanonicalJson.Hash(b);

    // ---------------------------------------------------------------- component clearance rules

    internal static PCB.IPCB_Rule[] ComponentClearanceRules(PCB.IPCB_Board board) => PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eRuleObject")).Cast<PCB.IPCB_Rule>()
        .Where(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance"))
        .OrderBy(rule => rule.GetState_UniqueId() ?? "", StringComparer.Ordinal).ThenBy(rule => rule.GetState_Name(), StringComparer.Ordinal).ToArray();

    internal static string CollisionModeName(int mode) => mode == ComponentBodyModeValue ? ComponentBodyMode : "native-mode-" + mode;

    internal static ComponentClearanceRule Describe(PCB.IPCB_Rule rule)
    {
        var typed = (RT_PCB.IPCB_ComponentClearanceConstraint)(object)rule;
        var mode = (int)typed.GetState_CollisionCheckMode();
        return new(rule.GetState_Name(), Empty(rule.GetState_UniqueId()), rule.GetState_DRCEnabled(), rule.GetState_Scope1Expression() ?? "", rule.GetState_Scope2Expression() ?? "",
            NativeUnits.CoordToNanometers(typed.GetState_Gap()), NativeUnits.CoordToNanometers(typed.GetState_HorizontalGap()), NativeUnits.CoordToNanometers(typed.GetState_VerticalGap()),
            mode, CollisionModeName(mode), typed.GetState_CheckComponentBoundary(), typed.GetState_DoNotCheckWithout3DBody(), typed.GetState_ShowDistances());
    }

    /// <summary>Flags that change what "collision" means: boundary mode is envelope semantics (5
    /// markers incl. clear contacts), a mode other than body check is unexpected, and
    /// DoNotCheckWithout3DBody skips body-less components.</summary>
    private static object[] RuleWarnings(IEnumerable<ComponentClearanceRule> rules) => rules.Where(rule => rule.enabled).SelectMany(rule => new[]
    {
        rule.check_component_boundary ? (object)new { code = "COLLISION_RULE_BOUNDARY_MODE", rule = rule.name, rule_unique_id = rule.unique_id, detail = "CheckComponentBoundary=true checks component envelopes, not 3D bodies." } : null,
        rule.mode != ComponentBodyModeValue ? new { code = "COLLISION_RULE_MODE_UNEXPECTED", rule = rule.name, rule_unique_id = rule.unique_id, detail = "Collision check mode is not component-body (3).", mode = (int?)rule.mode } : null,
        rule.do_not_check_without_3d_body ? new { code = "COLLISION_RULE_SKIPS_BODYLESS_COMPONENTS", rule = rule.name, rule_unique_id = rule.unique_id, detail = "DoNotCheckWithout3DBody=true: components without a 3D body are not checked." } : null
    }).OfType<object>().ToArray();

    // ---------------------------------------------------------------- pcb.drc collision pass (§3a)

    /// <summary>Rule handling of the collision pass. <c>as-authored</c> (default): rules are never
    /// touched; disabled kind-24 rules give <c>kind_checked=false</c>. <c>enforce-body</c>: every
    /// kind-24 rule is enabled in memory with body mode and both envelope/missing-body flags false,
    /// then restored by UID (live proof on a test machine).</summary>
    internal static readonly string[] RulePolicies = ["as-authored", "enforce-body"];

    private sealed record RuleState(string unique_id, bool enabled, int mode, bool check_component_boundary, bool do_not_check_without_3d_body);

    private static RuleState[] RuleStates(PCB.IPCB_Rule[] rules) => rules.Select(rule =>
    {
        var typed = (RT_PCB.IPCB_ComponentClearanceConstraint)(object)rule;
        return new RuleState(rule.GetState_UniqueId() ?? "", rule.GetState_DRCEnabled(), (int)typed.GetState_CollisionCheckMode(), typed.GetState_CheckComponentBoundary(), typed.GetState_DoNotCheckWithout3DBody());
    }).OrderBy(state => state.unique_id, StringComparer.Ordinal).ToArray();

    /// <summary>Runs the kind-24 pass on an already open, polygon-preflighted board whose prior
    /// transient violations were cleared. Order: configure in memory (options; rules only under
    /// <c>enforce-body</c>) → adoption readback → native batch DRC into a fresh text report →
    /// consume typed violations → restore rules by UID and options → re-read both (equality or
    /// DRC_OPTIONS_RESTORE_FAILED) → clear this pass's markers. Nothing is saved.</summary>
    internal static (object Result, bool? Passed) CollisionPass(IClient client, PCB.IPCB_ServerInterface server, PCB.IPCB_Board board, string path, string documentSha256, string report, int maxViolations, string rulePolicy, DrcOptionsCensus census)
    {
        var nativeRules = ComponentClearanceRules(board);
        var rules = nativeRules.Select(Describe).ToArray();
        var warnings = RuleWarnings(rules);
        var enforce = rulePolicy == "enforce-body";
        if (rules.Length == 0 || !enforce && !rules.Any(rule => rule.enabled))
            return (new
            {
                kind_checked = false,
                reason = rules.Length == 0 ? "MISSING_NATIVE_COMPONENT_CLEARANCE_RULE" : "NATIVE_COMPONENT_CLEARANCE_RULES_DISABLED",
                passed = (bool?)null,
                rule_policy = rulePolicy,
                rules,
                warnings,
                violation_count = 0,
                violations = Array.Empty<object>(),
                truncated = false,
                max_violations = maxViolations,
                authority = "No enabled Component Clearance (kind 24) rule: native batch DRC cannot produce a collision verdict; pcb.drc never creates a rule (enable disabled ones in memory only with collision_rule_policy=enforce-body)."
            }, null);
        var ruleStates = RuleStates(nativeRules);
        if (enforce && ruleStates.Select(state => state.unique_id).Distinct(StringComparer.Ordinal).Count() != ruleStates.Length || enforce && ruleStates.Any(state => state.unique_id.Length == 0))
            throw new ApiException(422, "DRC_COLLISION_RULE_UID_AMBIGUOUS", "enforce-body restores kind-24 rules by UID; a rule has an empty or duplicate UID.", new { rules });
        if (File.Exists(report))
            File.Delete(report);
        var options = Options(board);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var configureSpan = Prof.Span("drc.collision.configure");
        var configureOpen = true;
        try
        {
            server.PreProcess();
            try
            {
                if (enforce)
                    foreach (var rule in nativeRules)
                    {
                        var typed = (RT_PCB.IPCB_ComponentClearanceConstraint)(object)rule;
                        rule.SetState_DRCEnabled(true);
                        typed.SetState_CollisionCheckMode(AltiumEnum.Value<RT_PCB.TComponentCollisionCheckMode>("eComponentBodyCheck"));
                        typed.SetState_CheckComponentBoundary(false);
                        typed.SetState_DoNotCheckWithout3DBody(false);
                    }
                var kinds = new RT_PCB.TRuleSet([AltiumEnum.Value<RT_PCB.TRuleKind>("eRule_ComponentClearance")]);
                options.SetState_RuleSetToCheck(ref kinds);
                options.SetState_MaxViolationCount(maxViolations);
                options.SetState_DoMakeDRCFile(true);
                options.SetState_DoMakeDRCErrorList(true);
                options.SetState_CheckExternalNetList(false);
                options.SetState_IncludePCBHealth(false);
            }
            finally { server.PostProcess(); }
            // A pass that silently checks nothing is the failure this feature closes: the native
            // readback must show exactly kind 24 and the requested limit before DRC runs.
            var adopted = Census(options);
            var adoptedRules = RuleStates(nativeRules);
            if (!adopted.batch_rule_kinds.SequenceEqual([(int)AltiumEnum.Value<RT_PCB.TRuleKind>("eRule_ComponentClearance")]) || adopted.max_violations != maxViolations
                || !adopted.make_report || !adopted.create_violation_objects || adopted.check_external_netlist || adopted.include_pcb_health
                || enforce && adoptedRules.Any(state => !state.enabled || state.mode != ComponentBodyModeValue || state.check_component_boundary || state.do_not_check_without_3d_body)
                || !enforce && CanonicalJson.Hash(adoptedRules) != CanonicalJson.Hash(ruleStates))
                throw new ApiException(422, "DRC_COLLISION_CONFIGURATION_NOT_ADOPTED", "Native DRC options/rules did not read back the kind-24 collision configuration.",
                    new { adopted, adopted_rules = adoptedRules, requested_max_violations = maxViolations, rule_policy = rulePolicy });
            configureSpan.Dispose();
            configureOpen = false;
            bool nativePassed;
            using (Prof.Span("drc.collision.run"))
                nativePassed = PCB.IPCB_BoardHelper.RunBatchDesignRuleCheck(board, report, AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_Text"), false, false);
            using var readbackSpan = Prof.Span("drc.collision.readback");
            if (!File.Exists(report))
                throw new ApiException(422, "DRC_COLLISION_EXECUTION_FAILED", "Native kind-24 batch DRC did not produce its report.", new { path, report, native_pass_result = nativePassed });
            var summary = PcbActions.ParseTextDrcSummary(report);
            // Consume violation identities before any clear (07 gotcha); records branch on the
            // object id before any primitive cast (E08) inside ObjectRecords.Pcb.
            var violations = DrcCollisionCore.Ordered(PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eViolationObject")), PcbActions.ViolationOrderKey)
                .Select(value => CollisionViolation(board, value, path, documentSha256)).ToArray();
            if (summary.Violations != violations.Length)
                throw new ApiException(422, "DRC_COLLISION_REPORT_MISMATCH", "The fresh kind-24 report count differs from the typed violation objects.",
                    new { report_violation_count = summary.Violations, typed_violation_count = violations.Length, report });
            using var stream = File.OpenRead(report);
            var reportSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return (new
            {
                kind_checked = true,
                reason = (string?)null,
                passed = (bool?)(violations.Length == 0),
                native_pass_result = nativePassed,
                rule_policy = rulePolicy,
                rules,
                warnings,
                violation_count = violations.Length,
                violations,
                // Warnings are reported separately, never dropped or merged into violations.
                report_warning_count = summary.Warnings,
                report_violation_count = summary.Violations,
                report_rule_violation_count = summary.RuleViolations,
                truncated = violations.Length >= maxViolations,
                max_violations = maxViolations,
                source = "dedicated-pass",
                checked_rule_kinds = adopted.batch_rule_kinds,
                report_path = report,
                report_sha256 = reportSha,
                elapsed_ms = timer.Elapsed.TotalMilliseconds,
                options_mode = "in-memory, unsaved; restored and re-read before the main pass",
                authority = enforce
                    ? "Dedicated native batch DRC restricted to TRuleSet([eRule_ComponentClearance]) via typed IPCB_Board2 DRC options; every kind-24 rule enabled in memory as component-body (no envelope, no body-less skip) and restored by UID; typed IPCB_Violation readback"
                    : "Dedicated native batch DRC restricted to TRuleSet([eRule_ComponentClearance]) via typed IPCB_Board2 DRC options; rules as authored (unchanged); typed IPCB_Violation readback"
            }, violations.Length == 0);
        }
        finally
        {
            if (configureOpen)
                configureSpan.Dispose();
            using var restoreSpan = Prof.Span("drc.collision.restore");
            try
            {
                server.PreProcess();
                try
                {
                    if (enforce)
                        foreach (var rule in nativeRules)
                        {
                            var saved = ruleStates.Single(state => state.unique_id == (rule.GetState_UniqueId() ?? ""));
                            var typed = (RT_PCB.IPCB_ComponentClearanceConstraint)(object)rule;
                            rule.SetState_DRCEnabled(saved.enabled);
                            typed.SetState_CollisionCheckMode((RT_PCB.TComponentCollisionCheckMode)saved.mode);
                            typed.SetState_CheckComponentBoundary(saved.check_component_boundary);
                            typed.SetState_DoNotCheckWithout3DBody(saved.do_not_check_without_3d_body);
                        }
                    Restore(options, census);
                }
                finally { server.PostProcess(); }
                var restored = Census(options);
                var restoredRules = RuleStates(nativeRules);
                if (!Same(restored, census) || CanonicalJson.Hash(restoredRules) != CanonicalJson.Hash(ruleStates))
                    throw new ApiException(500, "DRC_OPTIONS_RESTORE_FAILED", "Native DRC options or kind-24 rule states differ from the census after the collision pass.",
                        new { census, restored, rules_before = ruleStates, rules_after = restoredRules });
            }
            finally { PcbActions.ResetViolations(client, path); }
        }
    }

    /// <summary>Whether the board has an enabled authored kind-24 rule (the main pass can then stand in, see
    /// DrcCollisionCore.MainPassMayCover).</summary>
    internal static bool AnyEnabledRule(PCB.IPCB_Board board) => ComponentClearanceRules(board).Any(rule => rule.GetState_DRCEnabled());

    /// <summary>The collision block from the main batch pass, which checked the same authored kind-24 rules (the
    /// caller proved MainPassMayCover before the pass). Null on any doubt: truncated, at the collision limit, or the
    /// main report's kind-24 rows do not count exactly the typed kind-24 violations; the caller then runs the
    /// separate pass as before. Same records, counts and passed flag as the separate pass.</summary>
    internal static (object Result, bool? Passed)? FromMainPass(PCB.IPCB_Board board, string path, string documentSha256, string report, bool htmlReport,
        IReadOnlyList<PCB.IPCB_Primitive> mainViolations, DrcOptionsCensus census, int maxViolations)
    {
        using var span = Prof.Span("drc.collision.from_main_pass");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var kind24 = mainViolations.Where(value => PCB.IPCB_ViolationHelper.GetState_Rule((PCB.IPCB_Violation)value) is PCB.IPCB_Rule rule
            && (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == DrcCollisionCore.ComponentClearanceKind).ToArray();
        int? reportCount;
        try { reportCount = DrcCollisionCore.Kind24ReportCount(File.ReadAllText(report), htmlReport); }
        catch (IOException) { return null; }
        if (!DrcCollisionCore.MainPassCovered(mainViolations.Count, census.max_violations, kind24.Length, maxViolations, reportCount))
            return null;
        var rules = ComponentClearanceRules(board).Select(Describe).ToArray();
        // The same stable order as the separate pass (PcbActions.ViolationOrderKey), whatever order the caller passed.
        var violations = DrcCollisionCore.Ordered(kind24, PcbActions.ViolationOrderKey).Select(value => CollisionViolation(board, value, path, documentSha256)).ToArray();
        using var stream = File.OpenRead(report);
        var reportSha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return (new
        {
            kind_checked = true,
            reason = (string?)null,
            passed = (bool?)(violations.Length == 0),
            native_pass_result = violations.Length == 0,
            rule_policy = "as-authored",
            rules,
            warnings = RuleWarnings(rules),
            violation_count = violations.Length,
            violations,
            report_warning_count = (int?)null,
            report_violation_count = reportCount,
            report_rule_violation_count = reportCount,
            truncated = false,
            max_violations = maxViolations,
            source = "main-pass",
            checked_rule_kinds = new[] { DrcCollisionCore.ComponentClearanceKind },
            report_path = report,
            report_sha256 = reportSha,
            elapsed_ms = timer.Elapsed.TotalMilliseconds,
            options_mode = "main batch pass on the board's own options; it checked the authored kind-24 rules, so no separate pass ran",
            authority = "Native batch DRC on the board's own rule set, which includes Component Clearance (kind 24) with the rules as authored; the kind-24 violations are the typed IPCB_Violation objects whose rule is kind 24, counted against the main report's Component Clearance rows; not truncated"
        }, violations.Length == 0);
    }

    private static object CollisionViolation(PCB.IPCB_Board board, PCB.IPCB_Primitive value, string path, string sha)
    {
        var violation = (PCB.IPCB_Violation)value;
        var first = PCB.IPCB_ViolationHelper.GetState_Primitive1(violation);
        var second = PCB.IPCB_ViolationHelper.GetState_Primitive2(violation);
        var rule = PCB.IPCB_ViolationHelper.GetState_Rule(violation) as PCB.IPCB_Rule;
        return new
        {
            unique_id = Empty(value.GetState_UniqueId()),
            name = violation.GetState_Name(),
            description = violation.GetState_Description(),
            descriptor = violation.GetState_ShortDescriptorString(),
            first = first is null ? null : ObjectRecords.Pcb(board, first, path, sha),
            second = second is null ? null : ObjectRecords.Pcb(board, second, path, sha),
            rule = rule is null ? null : new { name = rule.GetState_Name(), unique_id = Empty(rule.GetState_UniqueId()), rule_kind = (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule) }
        };
    }

    // ---------------------------------------------------------------- pcb.collision.check (§3b)

    private sealed record Part(PCB.IPCB_Component Component, string? Designator, long[] Box);

    internal static object Check(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.collision.check params", "path", "pairs", "scope", "max_pairs", "artifact_path", "include_free_bodies");
        var path = ServerConfig.Load().RequireAllowedPath(JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", "pcb.collision.check requires params.path."));
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "COLLISION_DOCUMENT_KIND_UNSUPPORTED", "pcb.collision.check requires a .PcbDoc path.", new { path });
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var scope = JsonFields.String(parameters, "scope") ?? "aabb";
        if (scope != "aabb")
            throw new ApiException(400, "COLLISION_SCOPE_UNSUPPORTED", "scope must be \"aabb\".", new { scope });
        var declared = DeclaredPairs(parameters);
        var includeFree = JsonFields.Bool(parameters, "include_free_bodies", false);
        if (includeFree && declared is not null)
            throw new ApiException(400, "COLLISION_FREE_BODIES_NEED_AABB", "include_free_bodies works in aabb mode only (no declared pairs).");
        var maxPairs = JsonFields.Int(parameters, "max_pairs", DefaultMaxPairs);
        if (maxPairs < 1)
            throw new ApiException(400, "COLLISION_MAX_PAIRS_INVALID", "max_pairs must be at least 1.", new { max_pairs = maxPairs });

        AutomationModule.LeaseDocumentPaths([path]);
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        // Read-only guard (ReadOnlyDocumentGuard): a detected change (bytes or modified flag) fails the call; the flag is never reset.
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.collision.check", static (message, details) => new ApiException(500, "COLLISION_MUTATED_FILE", message, details));
        var sha = guard.HashBefore; // one full-file hash per call: the guard's pre-read hash is the source hash
        {
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable."), path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            var rules = ComponentClearanceRules(board).Select(Describe).ToArray();
            if (rules.Length == 0)
                throw new ApiException(422, "COLLISION_DOMINANT_RULE_MISSING", "The board has no Component Clearance (kind 24) rule; no native collision verdict exists.", new { path });
            var objects = ObjectRecords.PcbObjects(board);
            var parts = Parts(objects);
            // Conservative pruning only; ActualCheck is the verdict. Expand by the largest enabled
            // horizontal threshold so no rule-relevant pair can be pruned.
            var expansion = rules.Where(rule => rule.enabled).Select(rule => Math.Max(rule.gap_nm, rule.horizontal_gap_nm)).DefaultIfEmpty(0).Max();
            var expansionInternal = (long)NativeUnits.NanometersToCoord(Math.Max(0, expansion)) + AabbSlack;
            List<(Part A, Part B)> candidates;
            long totalPairs;
            if (declared is not null)
            {
                candidates = declared.Select(pair => (Resolve(parts, pair[0]), Resolve(parts, pair[1]))).ToList();
                foreach (var (a, b) in candidates)
                    if (ReferenceEquals(a.Component, b.Component))
                        throw new ApiException(400, "COLLISION_SAME_COMPONENT", "A declared pair names the same component twice.", new { designator = a.Designator });
                totalPairs = candidates.Count;
            }
            else
            {
                candidates = [];
                for (var i = 0; i < parts.Count; i++)
                    for (var j = i + 1; j < parts.Count; j++)
                        if (Gap(parts[i].Box, parts[j].Box) <= expansionInternal)
                            candidates.Add((parts[i], parts[j]));
                totalPairs = (long)parts.Count * (parts.Count - 1) / 2;
            }
            // Free 3D bodies (no owning component, e.g. an enclosure model): component x body pairs.
            List<PCB.IPCB_Primitive> freeBodies = includeFree ? objects.Where(EnclosureActions.IsFreeBody).ToList() : [];
            var freeCandidates = new List<(Part Part, PCB.IPCB_Primitive Body)>();
            foreach (var body in freeBodies)
                foreach (var part in parts)
                    if (Gap(part.Box, Bounds(body)) <= expansionInternal)
                        freeCandidates.Add((part, (PCB.IPCB_Primitive)body));
            if (candidates.Count + freeCandidates.Count > maxPairs)
                throw new ApiException(422, "COLLISION_SCOPE_TOO_LARGE", "Candidate pair count exceeds max_pairs; no partial verdict is returned.", new { candidate_count = candidates.Count + freeCandidates.Count, max_pairs = maxPairs });

            var timer = System.Diagnostics.Stopwatch.StartNew();
            var rows = new List<object>();
            int colliding = 0, notApplicable = 0, missingRule = 0;
            foreach (var (a, b) in candidates)
            {
                var gate = GeometryDistanceActions.GatedActualCheck(board, a.Component, b.Component, AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance"), "COLLISION_CHECK_MUTATED");
                if (gate.Rule is null && declared is not null)
                    throw new ApiException(422, "COLLISION_DOMINANT_RULE_MISSING", "No dominant Component Clearance rule for a declared pair.", new { first = a.Designator, second = b.Designator });
                if (gate.Rule is null)
                    missingRule++;
                else if (!gate.Applicable)
                    notApplicable++;
                if (gate.Violation is not null)
                    colliding++;
                rows.Add(new
                {
                    first = ObjectRecords.Pcb(board, a.Component, path, sha),
                    second = ObjectRecords.Pcb(board, b.Component, path, sha),
                    rule = gate.Rule is null ? null : Describe(gate.Rule),
                    enabled = gate.Rule is null ? (bool?)null : gate.Enabled,
                    binary_scope = gate.Rule is null ? (bool?)null : gate.InScope,
                    applicable = gate.Applicable,
                    reason = gate.Reason,
                    verdict = !gate.Applicable ? "not_applicable" : gate.Violation is null ? "no_violation" : "violation",
                    violation = gate.Violation is null ? null : Violation(gate.Violation),
                    aabb_gap_lower_bound_mm = NativeUnits.CoordToMillimeters((long)Math.Floor(Gap(a.Box, b.Box)))
                });
            }
            var freeRows = new List<object>();
            var freeHits = new List<object>();
            foreach (var (part, body) in freeCandidates)
            {
                var gate = GeometryDistanceActions.GatedActualCheck(board, part.Component, body, AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance"), "COLLISION_CHECK_MUTATED");
                if (gate.Rule is null)
                    missingRule++;
                else if (!gate.Applicable)
                    notApplicable++;
                if (gate.Violation is not null)
                {
                    colliding++;
                    freeHits.Add(new { designator = part.Designator, body_identifier = body.GetState_Identifier(), body_unique_id = Empty(body.GetState_UniqueId()) });
                }
                freeRows.Add(new
                {
                    first = ObjectRecords.Pcb(board, part.Component, path, sha),
                    second = ObjectRecords.Pcb(board, body, path, sha),
                    body_identifier = body.GetState_Identifier(),
                    rule = gate.Rule is null ? null : Describe(gate.Rule),
                    enabled = gate.Rule is null ? (bool?)null : gate.Enabled,
                    binary_scope = gate.Rule is null ? (bool?)null : gate.InScope,
                    applicable = gate.Applicable,
                    reason = gate.Reason,
                    verdict = !gate.Applicable ? "not_applicable" : gate.Violation is null ? "no_violation" : "violation",
                    violation = gate.Violation is null ? null : Violation(gate.Violation),
                    aabb_gap_lower_bound_mm = NativeUnits.CoordToMillimeters((long)Math.Floor(Gap(part.Box, Bounds(body))))
                });
            }
            var result = new
            {
                schema = Schema,
                version = Version,
                record_schema = new { schema = ObjectRecords.Schema, version = ObjectRecords.Version },
                path,
                source_sha256 = sha,
                mode = declared is null ? "aabb" : "declared",
                verdict = colliding > 0 ? "collision" : missingRule > 0 ? "incomplete" : "clear",
                component_count = parts.Count,
                candidate_count = candidates.Count,
                aabb_pruned_count = declared is null ? totalPairs - candidates.Count : (long?)null,
                colliding_pair_count = colliding,
                not_applicable_pair_count = notApplicable,
                missing_rule_pair_count = missingRule,
                pairs = rows,
                free_body_count = includeFree ? freeBodies.Count : (int?)null,
                free_body_candidate_count = includeFree ? freeCandidates.Count : (int?)null,
                free_body_pairs = includeFree ? freeRows : null,
                free_body_collisions = includeFree ? freeHits : null,
                rules,
                warnings = RuleWarnings(rules),
                planner = new
                {
                    aabb_source = "union of IPCB_PrimitiveHelper.BoundingRectangle over the component and its component bodies (XY only)",
                    expansion_nm = expansion,
                    slack_internal = AabbSlack,
                    role = "conservative pruning only; never a verdict"
                },
                check_ms = timer.Elapsed.TotalMilliseconds,
                authority = "Internal_FindDominantRuleForObjectPair(eRule_ComponentClearance) + CheckBinaryScope; native ActualCheck only when the rule is enabled and in scope (shared GeometryDistanceActions.GatedActualCheck); the batch DRC collision pass of pcb.drc stays the board-level authority",
                units = NativeUnits.Contract(),
                read_only = true
            };
            return InspectionArtifacts.Complete(parameters, guard.Seal(result));
        }
    }

    private static string[][]? DeclaredPairs(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("pairs", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0)
            throw new ApiException(400, "COLLISION_PAIRS_INVALID", "pairs must be a non-empty array of [designator, designator].");
        return value.EnumerateArray().Select(pair => pair.ValueKind == JsonValueKind.Array && pair.GetArrayLength() == 2
                && pair.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            ? pair.EnumerateArray().Select(item => item.GetString()!).ToArray()
            : throw new ApiException(400, "COLLISION_PAIRS_INVALID", "Each pair must be two non-empty designator strings.", new { pair = pair.GetRawText() })).ToArray();
    }

    private static List<Part> Parts(List<PCB.IPCB_Primitive> objects)
    {
        var bodies = new Dictionary<string, List<long[]>>(StringComparer.Ordinal);
        foreach (var body in objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject")))
        {
            if (Owner(body)?.GetState_UniqueId() is not { Length: > 0 } owner)
                continue;
            if (!bodies.TryGetValue(owner, out var boxes))
                bodies[owner] = boxes = [];
            boxes.Add(Bounds(body));
        }
        return objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject")).Cast<PCB.IPCB_Component>().Select(component =>
        {
            var box = Bounds(component);
            if (Empty(component.GetState_UniqueId()) is { } uid && bodies.TryGetValue(uid, out var boxes))
                foreach (var body in boxes)
                    box = [Math.Min(box[0], body[0]), Math.Min(box[1], body[1]), Math.Max(box[2], body[2]), Math.Max(box[3], body[3])];
            return new Part(component, Designator(component), box);
        }).ToList();
    }

    private static Part Resolve(List<Part> parts, string designator)
    {
        var matches = parts.Where(part => string.Equals(part.Designator, designator, StringComparison.Ordinal)).ToArray();
        return matches.Length switch
        {
            0 => throw new ApiException(404, "COLLISION_COMPONENT_NOT_FOUND", "No component has this designator.", new { designator }),
            1 => matches[0],
            _ => throw new ApiException(409, "COLLISION_COMPONENT_AMBIGUOUS", "More than one component has this designator.", new { designator, count = matches.Length })
        };
    }

    private static object Violation(RT_PCB.IPCB_Violation found)
    {
        double[][]? internalPoints = null;
        string[] unavailable = [];
        try
        {
            // Proven on the ActualCheck return path only (proven live); RuleValue read 0
            // there, so the threshold is reported from the persisted rule instead.
            var typed = (RT_PCB.IPCB_ComponentClearanceViolation)found;
            var p = typed.GetState_Point1();
            var q = typed.GetState_Point2();
            internalPoints = [[p.x, p.y, p.z], [q.x, q.y, q.z]];
        }
        catch (Exception error) when (error is InvalidCastException or COMException) { unavailable = ["points"]; }
        return new
        {
            description = found.GetState_Description(),
            descriptor = found.GetState_DescriptorString(),
            primitive1_unique_id = Empty(found.GetState_Primitive1()?.GetState_UniqueId()),
            primitive2_unique_id = Empty(found.GetState_Primitive2()?.GetState_UniqueId()),
            rule_unique_id = Empty(found.GetState_Rule()?.GetState_UniqueId()),
            points_internal = internalPoints,
            points_nm = internalPoints?.Select(point => point.Select(value => Math.Round(value * NanometersPerCoordinate, 3)).ToArray()).ToArray(),
            penetration_mm = (double?)null,
            unavailable_fields = unavailable
        };
    }

    private static long[] Bounds(PCB.IPCB_Primitive value)
    {
        var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        return [Math.Min(rectangle.X1, rectangle.X2), Math.Min(rectangle.Y1, rectangle.Y2), Math.Max(rectangle.X1, rectangle.X2), Math.Max(rectangle.Y1, rectangle.Y2)];
    }

    private static double Gap(long[] a, long[] b)
    {
        var dx = Math.Max(0, Math.Max(a[0] - b[2], b[0] - a[2]));
        var dy = Math.Max(0, Math.Max(a[1] - b[3], b[1] - a[3]));
        return Math.Sqrt((double)dx * dx + (double)dy * dy);
    }

    private static PCB.IPCB_Component? Owner(PCB.IPCB_Primitive value)
    {
        try { return PCB.IPCB_PrimitiveHelper.GetState_Component(value); }
        catch (Exception error) when (error is COMException or InvalidCastException) { return null; }
    }

    private static string? Designator(PCB.IPCB_Component component) => Empty(PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text()) ?? Empty(component.GetState_SourceDesignator());

    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

}

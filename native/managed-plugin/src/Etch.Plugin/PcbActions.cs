using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO;
using System.Runtime.InteropServices;
using System.Reflection;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class PcbActions
{
    internal static int ClearTransientViolations(string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var violations = PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eViolationObject"));
        if (violations.Length == 0)
            return 0;
        server.PreProcess();
        try
        {
            foreach (var violation in violations)
                board.RemovePCBObject(violation);
        }
        finally { server.PostProcess(); }
        return violations.Length;
    }

    /// <summary>SAVEREOPEN1B: drops the violation objects of a DRC pass through the native marker reset only
    /// (<c>PCB:ResetAllErrorMarkers</c>, which removes them itself). Explicit <c>RemovePCBObject</c> on the violations of
    /// a large pass followed by the native reset faulted in ADVPCB.DLL (access violation, E_UNEXPECTED in the next
    /// CloseDocument) on Bench1R (203 rows); the reset alone passed. The document's modified flag is restored: the
    /// markers are transient, the reset changes no design object. Returns the violation count before the reset.</summary>
    internal static int ResetViolations(IClient client, string path)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path);
        var count = board is null ? 0 : PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eViolationObject")).Length;
        if (count == 0)
            return 0;
        var document = IClientHelper.GetDocumentByPath(client, path);
        var modified = document?.GetModified();
        ResetErrorMarkers(client, path);
        if (document is not null && modified is { } wasModified && document.GetModified() != wasModified)
            document.SetModified(wasModified);
        return count;
    }

    internal static void ResetErrorMarkers(IClient client, string path)
    {
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        ForegroundLease.ShowDocument(client, document);
        var parameters = string.Empty;
        NativeProcessPolicy.Dispatch(client, "PCB:ResetAllErrorMarkers", ref parameters, IClientHelper.GetCurrentView(client));
        System.Windows.Forms.Application.DoEvents();
    }

    /// <summary>Violation limit of the main pass for a DRC delta (B15): the board's own limit (default 500) truncates the
    /// list, and at the limit rows outside the window show up as "new". A guarded write runs its before/after passes at
    /// this limit; the board option is set for the pass only and restored (read back) afterwards.</summary>
    internal const int DeltaMaxViolations = 100_000;

    // mainMaxViolations: when set above the board's limit, the main pass runs with this violation limit (typed
    // IPCB_DesignRuleCheckerOptions.SetState_MaxViolationCount, read back) and the board limit is restored afterwards.
    // One method with an optional limit (no overload), so the generated param/error derivation sees the full body.
    internal static object RunDrc(IClient client, JsonElement parameters, int? mainMaxViolations = null)
    {
        using var profSpan = Prof.Span("pcb.drc");
        JobProgress.Phase("Running design rule check");
        JsonFields.Only(parameters, "pcb.drc params", "path", "report_path", "collision_check", "collision_max_violations", "collision_rule_policy", "enable_kinds");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "pcb.drc requires string params.path.");
        // C3 §3a: a dedicated kind-24 (Component Clearance) pass by default, so the board's batch
        // rule set or 500-violation limit cannot hide collisions (PcbCollisionActions.CollisionPass).
        var collisionCheck = JsonFields.Bool(parameters, "collision_check", true);
        var collisionMaxViolations = JsonFields.Int(parameters, "collision_max_violations", PcbCollisionActions.DefaultCollisionMaxViolations);
        if (collisionMaxViolations < 1)
            throw new ApiException(400, "DRC_COLLISION_MAX_VIOLATIONS_INVALID", "collision_max_violations must be at least 1.", new { collision_max_violations = collisionMaxViolations });
        var collisionRulePolicy = JsonFields.String(parameters, "collision_rule_policy") ?? "as-authored";
        if (!PcbCollisionActions.RulePolicies.Contains(collisionRulePolicy))
            throw new ApiException(400, "DRC_COLLISION_RULE_POLICY_UNSUPPORTED", "collision_rule_policy must be as-authored or enforce-body.", new { collision_rule_policy = collisionRulePolicy });
        // enable_kinds: rule kinds (names as in pcb.rules.apply) added to the batch rule set for the main pass only
        // (typed IPCB_DesignRuleCheckerOptions.SetState_RuleSetToCheck, read back), then the board's own set is restored
        // and read back. Nothing is saved; a persistent change is pcb.rules.apply batch_check.
        var enableKindNames = ParseEnableKinds(parameters);
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var reportText = JsonFields.String(parameters, "report_path");
        var report = reportText is not null ? config.RequireAllowedPath(reportText) : config.RequireAllowedPath(Path.Combine(Path.GetDirectoryName(path)!, Path.GetFileNameWithoutExtension(path) + "-drc.html"));
        OutputFolders.RequireDrcReportExtension(report);   // Altium rewrites any other extension (.htm/.json -> .html)
        // Always text: the collision pass requires report count == typed violation count.
        var collisionReport = config.RequireAllowedPath(Path.Combine(Path.GetDirectoryName(report)!, Path.GetFileNameWithoutExtension(report) + "-collision.txt"));
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        IServerDocument document;
        using (Prof.SpanPath("drc.open", path))
            document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var initiallyModified = document.GetModified();
        string nativeHashBefore;
        using (Prof.Span("drc.hash"))
            nativeHashBefore = HashFile(path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        string[] shelved, unpoured;
        using (Prof.Span("drc.polygon_preflight"))
        {
            var polygons = PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("ePolyObject")).Cast<PCB.IPCB_Polygon>().ToArray();
            shelved = polygons.Where(PcbPolygonNative.IsShelved).Select(PolygonIdentity).Order(StringComparer.Ordinal).ToArray();
            unpoured = polygons.Where(value => !PcbPolygonNative.IsShelved(value) && !value.GetState_Poured()).Select(PolygonIdentity).Order(StringComparer.Ordinal).ToArray();
        }
        if (shelved.Length != 0 || unpoured.Length != 0)
            throw new ApiException(409, "DRC_POLYGON_STATE_REQUIRES_OPERATOR_DECISION",
                "Native batch DRC would open a modal because the board contains shelved or modified-but-unpoured polygons.",
                new
                {
                    shelved_polygons = shelved,
                    unpoured_polygons = unpoured,
                    authority = "typed IPCB_Polygon2.GetState_Shelved plus IPCB_Polygon.GetState_Poured preflight before RunBatchDesignRuleCheck"
                });
        // RunBatchDesignRuleCheck appends to the board's transient violation
        // collection. Remove prior derived markers first or a clean rerun can
        // continue reporting objects that no longer have an opposing primitive.
        // Remove-only here and in the collision pass (REMOVE-RESET2D): the native
        // reset between the collision pass and the main pass faulted ADVPCB.DLL.
        int clearedPriorViolationCount;
        using (Prof.Span("drc.clear_violations"))
            clearedPriorViolationCount = ClearTransientViolations(path);
        // Census first (typed IPCB_Board2 options); the collision pass restores exactly this state
        // and clears its own markers, so the main pass below runs on the board's own options and
        // its transient violations are the ones left for design.show.
        var census = PcbCollisionActions.Census(PcbCollisionActions.Options(board));
        var enableAdded = enableKindNames.Select(name => (int)PcbRuleActions.Kinds[name]).Distinct().Except(census.batch_rule_kinds).Order().ToArray();
        var mainKinds = census.batch_rule_kinds.Concat(enableAdded).Order().ToArray();
        var liftedMax = mainMaxViolations is { } wantedMax && wantedMax > census.max_violations ? wantedMax : (int?)null;
        var effectiveMax = liftedMax ?? census.max_violations;
        var format = Path.GetExtension(report).Equals(".txt", StringComparison.OrdinalIgnoreCase) ? AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_Text") : AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_HTML");
        // The main pass already checks the authored kind-24 rules when they are in its rule set: then the collision
        // block comes from it (DrcCollisionCore) and no separate pass runs. On any doubt afterwards the separate pass
        // runs as before (prior markers cleared, collision pass, main pass again).
        var mainPassMayCover = DrcCollisionCore.MainPassMayCover(collisionCheck, collisionRulePolicy, census.batch_rule_kinds, census.create_violation_objects,
            collisionCheck && collisionRulePolicy == "as-authored" && PcbCollisionActions.AnyEnabledRule(board));
        object? collision = null;
        bool? collisionPassed = null;
        if (collisionCheck && !mainPassMayCover)
            RunCollisionPass();
        var (passed, violationObjects) = RunMainPass();
        if (mainPassMayCover)
        {
            if (PcbCollisionActions.FromMainPass(board, path, nativeHashBefore, report, format != AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_Text"), violationObjects, census, collisionMaxViolations) is { } fromMain)
            {
                (collision, collisionPassed) = fromMain;
                // No separate pass ran: a collision report left by an earlier run must not pass for this one.
                if (File.Exists(collisionReport))
                    File.Delete(collisionReport);
            }
            else
            {
                Prof.Count("drc.collision_fallback");
                using (Prof.Span("drc.clear_violations"))
                    ClearTransientViolations(path);
                RunCollisionPass();
                (passed, violationObjects) = RunMainPass();
            }
        }
        object[] violations;
        using (Prof.Span("drc.readback"))
            violations = violationObjects.Select(ViolationDetails).ToArray();
        var summary = format == AltiumEnum.Value<PCB.TDRCReportFileFormat>("eDRC_Text") ? ParseTextDrcSummary(report) : null;
        var info = new FileInfo(report);
        string hash, nativeHashAfter;
        using (Prof.Span("drc.hash"))
        {
            using (var stream = File.OpenRead(report))
                hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (!initiallyModified)
                document.SetModified(false);
            nativeHashAfter = HashFile(path);
        }
        var batchKindsAfter = PcbCollisionActions.Census(PcbCollisionActions.Options(board)).batch_rule_kinds;
        if (nativeHashAfter != nativeHashBefore)
            throw new ApiException(500, "DRC_MUTATED_NATIVE_FILE", "Native DRC changed the PcbDoc bytes.", new
            {
                native_sha256_before = nativeHashBefore,
                native_sha256_after = nativeHashAfter
            });
        return new
        {
            status = "succeeded",
            path,
            // Main pass and collision pass must both pass; a collision pass that could not check
            // (no enabled kind-24 rule) is reported in collision.kind_checked, not hidden here.
            drc_passed = passed && collisionPassed != false,
            native_pass_result = passed,
            main_pass = new
            {
                checked_kinds = mainKinds,
                board_batch_rule_kinds = census.batch_rule_kinds,
                enabled_kinds = enableAdded,
                enabled_kind_names = enableKindNames,
                batch_rule_kinds_after = batchKindsAfter,
                component_clearance_in_batch = census.batch_rule_kinds.Contains((int)AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance")),
                max_violations = effectiveMax,
                board_max_violations = census.max_violations,
                // At the native limit: further violations may exist (a lower bound, not a total).
                truncated = violations.Length >= effectiveMax,
                native_pass_result = passed
            },
            options_census = census,
            collision,
            warning_count = summary?.Warnings,
            violation_count = summary?.Violations,
            rule_violation_count = summary?.RuleViolations,
            cleared_prior_violation_count = clearedPriorViolationCount,
            native_violation_count = violations.Length,
            violations,
            report_path = report,
            report_bytes = info.Length,
            report_sha256 = hash,
            report_format = format.ToString(),
            native_sha256_before = nativeHashBefore,
            native_sha256_after = nativeHashAfter,
            authority = "transient native violation collection clear plus IPCB_Board.RunBatchDesignRuleCheck and typed IPCB_Violation readback; native Boolean is board pass/fail while report existence proves execution"
        };

        void RunCollisionPass()
        {
            using var span = Prof.Span("drc.collision");
            try { (collision, collisionPassed) = PcbCollisionActions.CollisionPass(server, board, path, nativeHashBefore, collisionReport, collisionMaxViolations, collisionRulePolicy, census); }
            catch
            {
                if (!initiallyModified)
                    document.SetModified(false);
                throw;
            }
        }

        (bool Passed, PCB.IPCB_Primitive[] Violations) RunMainPass()
        {
            bool mainPassed;
            var options = liftedMax is null && enableAdded.Length == 0 ? null : PcbCollisionActions.Options(board);
            try
            {
                if (liftedMax is not null)
                    SetMaxViolations(options!, liftedMax.Value, "DRC_MAX_VIOLATIONS_NOT_ADOPTED");
                if (enableAdded.Length > 0)
                    SetBatchRuleKinds(options!, mainKinds, "DRC_ENABLE_KINDS_NOT_ADOPTED");
                using (Prof.Span("drc.main"))
                    mainPassed = PCB.IPCB_BoardHelper.RunBatchDesignRuleCheck(board, report, format, false, false);
            }
            catch
            {
                if (liftedMax is not null)
                    try { SetMaxViolations(options!, census.max_violations, null); } catch (ApiException) { }
                if (enableAdded.Length > 0)
                    try { SetBatchRuleKinds(options!, census.batch_rule_kinds, null); } catch (ApiException) { }
                if (!initiallyModified)
                    document.SetModified(false);
                throw;
            }
            // The board keeps its own limit: restored and read back before anything else reads the board.
            if (liftedMax is not null)
                SetMaxViolations(options!, census.max_violations, "DRC_MAX_VIOLATIONS_NOT_RESTORED");
            if (enableAdded.Length > 0)
                SetBatchRuleKinds(options!, census.batch_rule_kinds, "DRC_ENABLE_KINDS_NOT_RESTORED");
            if (!File.Exists(report))
                throw new ApiException(422, "DRC_EXECUTION_FAILED", "Native batch DRC did not produce its report.", new
                {
                    path,
                    report,
                    native_pass_result = mainPassed
                });
            using (Prof.Span("drc.readback"))
                return (mainPassed, DrcCollisionCore.Ordered(PcbRuleActions.ObjectsOfKind(board, AltiumEnum.Value<PCB.TObjectId>("eViolationObject")), ViolationOrderKey));
        }
    }

    /// <summary>Sets the board's DRC violation limit (typed option inside PreProcess/PostProcess) and reads it back;
    /// a readback other than <paramref name="count"/> throws <paramref name="code"/> (null: best effort, no throw).</summary>
    private static void SetMaxViolations(RT_PCB.IPCB_DesignRuleCheckerOptions options, int count, string? code)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        server.PreProcess();
        try { options.SetState_MaxViolationCount(count); }
        finally { server.PostProcess(); }
        var adopted = options.GetState_MaxViolationCount();
        if (adopted != count && code is not null)
            throw new ApiException(422, code, "The DRC violation limit did not read back as set.", new { requested = count, adopted });
    }

    /// <summary>pcb.drc enable_kinds: an array of rule kind names from PcbRuleActions.Kinds (case-insensitive, returned
    /// in their canonical spelling). Component Clearance is refused: the collision pass already checks it.</summary>
    private static string[] ParseEnableKinds(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("enable_kinds", out var values) || values.ValueKind == JsonValueKind.Null)
            return [];
        if (values.ValueKind != JsonValueKind.Array || values.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
            throw new ApiException(400, "DRC_ENABLE_KINDS_INVALID", "enable_kinds must be an array of rule kind names.");
        var names = new List<string>();
        foreach (var value in values.EnumerateArray())
        {
            var name = value.GetString() ?? "";
            var canonical = PcbRuleActions.Kinds.Keys.FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
                throw new ApiException(400, "RULE_KIND_UNSUPPORTED", "enable_kinds names an unknown rule kind.", new
                {
                    kind = name,
                    valid_values = PcbRuleActions.Kinds.Keys.Order(StringComparer.Ordinal).ToArray()
                });
            if (canonical == "component-clearance")
                throw new ApiException(400, "DRC_ENABLE_KIND_COLLISION_PASS", "component-clearance is checked by the collision pass (collision_check); it cannot be enabled through enable_kinds.", new { kind = name });
            if (!names.Contains(canonical))
                names.Add(canonical);
        }
        return names.ToArray();
    }

    /// <summary>Sets the board's batch DRC rule set (typed option inside PreProcess/PostProcess, the set built from enums
    /// and passed by ref as in PcbCollisionActions.Restore) and reads it back; a readback other than
    /// <paramref name="kinds"/> throws <paramref name="code"/> (null: best effort, no throw).</summary>
    private static void SetBatchRuleKinds(RT_PCB.IPCB_DesignRuleCheckerOptions options, int[] kinds, string? code)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var wanted = kinds.Distinct().Order().ToArray();
        server.PreProcess();
        try
        {
            var set = new RT_PCB.TRuleSet(wanted.Select(kind => (RT_PCB.TRuleKind)kind).ToArray());
            options.SetState_RuleSetToCheck(ref set);
        }
        finally { server.PostProcess(); }
        var adopted = PcbCollisionActions.Census(options).batch_rule_kinds;
        if (!adopted.SequenceEqual(wanted) && code is not null)
            throw new ApiException(422, code, "The batch DRC rule set did not read back as set.", new { requested = wanted, adopted });
    }

    private static object ViolationDetails(PCB.IPCB_Primitive violation)
    {
        var typed = (PCB.IPCB_Violation)violation;
        var values = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        var methods = violation.GetType().GetInterfaces().Append(violation.GetType()).SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public)).Where(method => method.Name.StartsWith("GetState_", StringComparison.Ordinal) && method.GetParameters().Length == 0).GroupBy(method => method.Name, StringComparer.Ordinal).Select(group => group.First()).OrderBy(method => method.Name, StringComparer.Ordinal);
        foreach (var method in methods)
            try
            {
                var value = method.Invoke(violation, null);
                var projected = ViolationValue(value);
                if (projected.Include)
                    values[method.Name[9..]] = projected.Value;
            }
            catch (Exception error) { values[method.Name[9..]] = new { unavailable = true, error = (error as TargetInvocationException)?.InnerException?.Message ?? error.Message }; }
        var first = PCB.IPCB_ViolationHelper.GetState_Primitive1(typed);
        var second = PCB.IPCB_ViolationHelper.GetState_Primitive2(typed);
        var rule = PCB.IPCB_ViolationHelper.GetState_Rule(typed);
        return new
        {
            object_id = violation.Internal_GetState_ObjectID(),
            object_kind = AltiumKinds.PcbObject(violation.Internal_GetState_ObjectID()),
            unique_id = violation.GetState_UniqueId(),
            name = typed.GetState_Name(),
            description = typed.GetState_Description(),
            short_descriptor = typed.GetState_ShortDescriptorString(),
            primitive1 = first is null ? null : PrimitiveIdentity(first),
            primitive2 = second is null ? null : PrimitiveIdentity(second),
            rule = rule is null ? null : PrimitiveIdentity(rule),
            native_type = violation.GetType().FullName,
            getters = values
        };
    }

    /// <summary>The stable order key of a violation object (DrcCollisionCore.ViolationKey): never its per-run name or
    /// unique id, so rows sort the same in every run and in both collision paths.</summary>
    internal static string?[] ViolationOrderKey(PCB.IPCB_Primitive value)
    {
        var violation = (PCB.IPCB_Violation)value;
        var rule = PCB.IPCB_ViolationHelper.GetState_Rule(violation) as PCB.IPCB_Rule;
        var first = PCB.IPCB_ViolationHelper.GetState_Primitive1(violation);
        var second = PCB.IPCB_ViolationHelper.GetState_Primitive2(violation);
        return DrcCollisionCore.ViolationKey(rule?.GetState_Name(), rule?.GetState_UniqueId(), first?.GetState_UniqueId(), second?.GetState_UniqueId(),
            violation.GetState_ShortDescriptorString(), violation.GetState_Description());
    }

    private static (bool Include, object? Value) ViolationValue(object? value)
    {
        if (value is null)
            return (true, null);
        var type = value.GetType();
        if (value is string || type.IsPrimitive || value is decimal)
            return (true, value);
        if (type.IsEnum)
            return (true, value.ToString());
        if (value is PCB.IPCB_Primitive primitive)
            return (true, PrimitiveIdentity(primitive));
        return (false, null);
    }

    private static object PrimitiveIdentity(PCB.IPCB_Primitive primitive)
    {
        var owner = PCB.IPCB_PrimitiveHelper.GetState_Component(primitive);
        var objectId = primitive.Internal_GetState_ObjectID();
        var component = objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject") ? (PCB.IPCB_Component)primitive : null;
        var rule = objectId == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject") ? (PCB.IPCB_Rule)primitive : null;
        // Stored bounds let design.show frame a violation whose objects later changed (stale row);
        // rules have no geometry. Same convention as the shared object records (mm, AD26 units).
        double[]? bounds = null;
        if (rule is null)
        {
            var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
            bounds = new[] { rectangle.X1, rectangle.Y1, rectangle.X2, rectangle.Y2 }.Select(NativeUnits.CoordToMillimeters).ToArray();
        }
        return new
        {
            bounds_mm = bounds,
            object_id = objectId,
            object_kind = AltiumKinds.PcbObject(objectId),
            family = ((PCB.TObjectId)objectId).ToString(),
            unique_id = primitive.GetState_UniqueId(),
            name = rule?.GetState_Name() ?? TryString(primitive, "GetState_Name"),
            rule_kind = rule is null ? null : AltiumEnum.NameOf(PCB.IPCB_RuleHelper.GetState_RuleKind(rule)),
            designator = component is null
                ? TryString(primitive, "GetState_Designator")
                : PCB.IPCB_ComponentHelper.GetState_Name(component)?.GetState_Text() ?? component.GetState_SourceDesignator() ?? "",
            net = RoomActions.NetName(primitive),
            owner_component = owner is null ? null : new
            {
                designator = PCB.IPCB_ComponentHelper.GetState_Name(owner)?.GetState_Text() ?? owner.GetState_SourceDesignator() ?? "",
                unique_id = owner.GetState_UniqueId(),
                pattern = owner.GetState_Pattern()
            }
        };
    }
    private static string? TryString(object value, string name)
    {
        try
        {
            var method = value.GetType().GetInterfaces().Append(value.GetType()).SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Public)).FirstOrDefault(method => method.Name == name && method.GetParameters().Length == 0);
            return method?.Invoke(value, null)?.ToString();
        }
        catch { return null; }
    }

    private static string PolygonIdentity(PCB.IPCB_Polygon value) => !string.IsNullOrWhiteSpace(value.GetState_Name()) ? value.GetState_Name() : value.GetState_UniqueId() ?? "<unnamed-polygon>";

    internal static DrcSummary ParseTextDrcSummary(string path)
    {
        int? warnings = null, violations = null, ruleViolations = null;
        foreach (var line in File.ReadLines(path))
        {
            var fields = line.Split('|');
            if (fields.Length != 3 || !fields[1].Equals("Total", StringComparison.OrdinalIgnoreCase) || !int.TryParse(fields[2], out var count))
                continue;
            if (fields[0].Equals("Warnings", StringComparison.OrdinalIgnoreCase))
                warnings = count;
            else if (fields[0].Equals("Violations", StringComparison.OrdinalIgnoreCase))
                violations = count;
            else if (fields[0].Equals("Rule Violations", StringComparison.OrdinalIgnoreCase))
                ruleViolations = count;
        }
        return new DrcSummary(warnings, violations, ruleViolations);
    }

    internal sealed record DrcSummary(int? Warnings, int? Violations, int? RuleViolations);

    internal static object Initialize(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.initialize params", "output_path", "template_path", "vertices_nm", "overwrite", "allow_content_outside_board");
        // The board outline is part of every initialization: refuse a missing one before any file is created
        // (a bare GetProperty used to fail late with KeyNotFoundException, after the new document existed).
        JsonFields.Require(parameters, "output_path", "vertices_nm");
        if (!parameters.TryGetProperty("vertices_nm", out var vertices) || vertices.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "VERTICES_REQUIRED", "vertices_nm must be a closed polygon.");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "output_path"));
        // No template_path: Altium creates the PcbDoc itself (OpenNewDocument + save-as); the clear and board-shape
        // steps below are the same for both.
        var templateText = JsonFields.String(parameters, "template_path");
        var template = string.IsNullOrWhiteSpace(templateText) ? null : config.RequireAllowedPath(templateText);
        if (!path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase) || (template is not null && !template.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase)))
            throw new ApiException(400, "INVALID_PCBDOC_EXTENSION", "pcb.initialize requires PcbDoc paths.");
        if (template is not null && !File.Exists(template))
            throw new ApiException(404, "TEMPLATE_NOT_FOUND", template);
        var overwrite = JsonFields.Bool(parameters, "overwrite", false);
        var existed = File.Exists(path);
        if (existed && !overwrite)
            throw new ApiException(409, "OUTPUT_EXISTS", path);
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open board
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to initialize over an open modified PcbDoc.", new
            {
                path
            });
        if (open is not null)
            ClosePcbPath(client, path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string? backup = null;
        if (existed)
        {
            var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
            Directory.CreateDirectory(backupRoot);
            backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
            { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp.PcbDoc";
        try
        {
            if (template is null)
            {
                if (File.Exists(path))
                    File.Delete(path);   // overwrite: the backup above holds the original
                ProjectScaffoldActions.CreateNativeDocument(client, "PCB", "PCB", path);
            }
            else
            {
                File.Copy(template, temporary, false);
                File.Move(temporary, path, overwrite);
            }
            var document = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
            // Board-outline segment children remain physical board objects even
            // when ordinary board primitives are removed. Clear the native
            // outline group first so a template cannot leak its old dimensions
            // into the new document's content bounds.
            var inheritedOutline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", path);
            var outlineUniqueId = ((PCB.IPCB_Primitive)inheritedOutline).GetState_UniqueId();
            server.PreProcess();
            try
            {
                inheritedOutline.SetState_PointCount(0);
            }
            finally { server.PostProcess(); }
            // Pass 1 removes free content and the polygons (with their pour regions); pass 2 removes what a parent's
            // removal left behind (polygon-owned regions are skipped in pass 1 so no child is removed twice).
            var inherited = new List<PCB.IPCB_Primitive>();
            for (var pass = 1; pass <= 2; pass++)
            {
                var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
                var batch = new List<PCB.IPCB_Primitive>();
                try
                {
                    iterator.SetState_FilterAll();
                    for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                        if (IsInheritedDesignContent(primitive, outlineUniqueId) && (pass == 2 || !primitive.GetState_InPolygon()))
                            batch.Add(primitive);
                }
                finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
                server.PreProcess();
                try
                {
                    foreach (var primitive in batch)
                        board.RemovePCBObject(primitive);
                }
                finally { server.PostProcess(); }
                inherited.AddRange(batch);
            }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            ClosePcbPath(client, path);
            var clearedDocument = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", path);
            var clearedBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_READBACK_FAILED", path);
            var cleared = BuildSnapshot(path, clearedBoard);
            var hash = cleared.native_state_hash;
            var shape = ApplyBoardShape(client, JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                path,
                expected_native_hash = hash,
                vertices_nm = vertices,
                allow_content_outside_board = JsonFields.Bool(parameters, "allow_content_outside_board", false)
            })).RootElement);
            var finalBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_READBACK_FAILED", path);
            var final = BuildSnapshot(path, finalBoard);
            if (template is not null && !JsonFields.Bool(parameters, "allow_content_outside_board", false))
            {
                // Plausibility: after a template clear no primitive of any kind may remain outside the new outline.
                var outside = ContentOutsideOutline(finalBoard, OutlineExtents(final.board_outline));
                if (outside.Count != 0)
                    throw new ApiException(422, "PCB_INITIALIZE_CONTENT_OUTSIDE_OUTLINE", $"{outside.Values.Sum()} template primitive(s) remain outside the new outline after the clear: " +
                        string.Join(", ", outside.Select(kv => $"{kv.Key} {kv.Value}")), new { outside_count = outside.Values.Sum(), by_type = outside, readback = final });
            }
            var allowedWarnings = JsonFields.Bool(parameters, "allow_content_outside_board", false)
                ? final.physical_plausibility.warnings.Where(value => !value.Equals("BOARD_CONTENT_OUTSIDE_OUTLINE", StringComparison.Ordinal)).ToArray()
                : final.physical_plausibility.warnings;
            if (allowedWarnings.Length != 0)
                throw new ApiException(422, "PCB_INITIALIZE_IMPLAUSIBLE", "Initialized PcbDoc failed physical plausibility checks.", final);
            return new
            {
                status = "initialized",
                path,
                template,
                backup,
                removed_inherited_object_count = inherited.Count,
                shape,
                readback = final,
                sha256 = HashFile(path),
                source = template is null ? "altium-new-document" : "template",
                authority = (template is null ? "Altium OpenNewDocument(PCB) + save-as" : "atomic native PcbDoc template copy") + " plus typed board-content clear and hash-bound board-shape close/reopen verification"
            };
        }
        catch (Exception initializeError)
        {
            var rollbackVerified = false;   // CLOSEAUDIT7: ROLLBACKVERIFY pattern
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
                ClosePcbPath(client, path);
                if (backup is null)
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                else
                {
                    File.Copy(backup, path, true);
                    if (!HashFile(path).Equals(HashFile(backup), StringComparison.OrdinalIgnoreCase))
                        throw new IOException("restored hash mismatch");
                }
                var reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified = priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "PcbDoc initialization failed and rollback could not be verified.", new { backup, initialize_error = initializeError.Message, rollback_error = rollbackError.Message }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT7 */
            throw new ApiException(422, "PCB_INITIALIZE_ROLLED_BACK", "PcbDoc initialization failed; original state restored.", new
            {
                backup_cleanup = backupCleanup,
                backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                backup,
                error = initializeError.Message,
                initialize_code = (initializeError as ApiException)?.Code,
                initialize_details = (initializeError as ApiException)?.Details
            });
        }
    }

    private static bool IsInheritedDesignContent(PCB.IPCB_Primitive primitive, string? outlineUniqueId = null)
    {
        var id = primitive.Internal_GetState_ObjectID();
        // AD26 exposes an internal board-shape region through the board
        // iterator with no UniqueID and default editor extents (1..7 inch).
        // Persisted copper/keepout regions have native UniqueIDs and remain
        // physical content for bounds and initialization. A polygon's pour
        // regions (DRC "PolyRegion") carry no UniqueID either, but sit on a
        // copper layer or belong to a polygon: they are content (DRC-3M: 8
        // template PolyRegions at ~(330,300) mm survived the initialize clear).
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && string.IsNullOrEmpty(primitive.GetState_UniqueId()))
            return IsCopperOrPolygonRegion(primitive);
        if (id == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject") && !string.IsNullOrEmpty(outlineUniqueId) && primitive.GetState_UniqueId().Equals(outlineUniqueId, StringComparison.Ordinal))
            return false;
        return id != (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject") &&
            id != (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eFromToObject") &&
            id != (int)AltiumEnum.Value<PCB.TObjectId>("eBoardObject") && id != (int)AltiumEnum.Value<PCB.TObjectId>("eBoardOutlineObject");
    }

    private static bool IsCopperOrPolygonRegion(PCB.IPCB_Primitive primitive)
    {
        if (primitive.GetState_InPolygon() || (AltiumCast.Pcb<PCB.IPCB_Region>(primitive, "eRegionObject") is { } region && region.Internal_GetState_Polygon() is not null))
            return true;
        var layer = (int)primitive.Internal_GetState_Layer();
        return (layer >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") && layer <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer")) ||
            (layer >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && layer <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"));
    }

    /// <summary>Content primitives (IsInheritedDesignContent) not fully inside the outline extents, counted per object type.</summary>
    private static SortedDictionary<string, int> ContentOutsideOutline(PCB.IPCB_Board board, OutlineExtentsReadback extents)
    {
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var outlineUniqueId = outline is null ? null : ((PCB.IPCB_Primitive)outline).GetState_UniqueId();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_CONTENT_ITERATOR_UNAVAILABLE", "Could not create the board-content iterator.");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (!IsInheritedDesignContent(primitive, outlineUniqueId))
                    continue;
                var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                if (r.X1 > r.X2 || r.Y1 > r.Y2)
                    continue;
                if (!extents.HasValue || r.X1 < extents.MinX || r.Y1 < extents.MinY || r.X2 > extents.MaxX || r.Y2 > extents.MaxY)
                {
                    var type = ((PCB.TObjectId)primitive.Internal_GetState_ObjectID()).ToString();
                    counts[type] = counts.GetValueOrDefault(type) + 1;
                }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return counts;
    }

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.inspect params", "path", "artifact_path");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "pcb.inspect requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", $"PcbDoc not found: {path}");

        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", $"Altium could not open {path}.");
        var guard = ReadOnlyDocumentGuard.Begin(document, path, "pcb.inspect", static (message, details) => new ApiException(500, "READ_ONLY_INSPECTION_MUTATED_FILE", message, details));

        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", "The requested PcbDoc is not available by path.");

        {
            return InspectionArtifacts.Complete(parameters, guard.Seal(BuildSnapshot(path, board)));
        }
    }

    // Retained as a private research adapter. The public capability remains
    // canary-required until all impedance fields survive native close/reopen.
    internal static object ApplyImpedance(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.impedance.apply params", "fault_after", "path", "expected_native_hash", "profiles");
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT4C: test-only rollback canary, fails right after the save
        if (faultAfter is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) accepts only \"save\".", new { field = "fault_after", value = faultAfter });
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("path", out var pathValue) || pathValue.ValueKind != JsonValueKind.String)
            throw new ApiException(400, "PATH_REQUIRED", "pcb.impedance.apply requires params.path.");
        var path = ServerConfig.Load().RequireAllowedPath(pathValue.GetString() ?? "");
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", $"PcbDoc not found: {path}");
        if (!parameters.TryGetProperty("expected_native_hash", out var expectedValue) || expectedValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(expectedValue.GetString()))
            throw new ApiException(400, "EXPECTED_HASH_REQUIRED", "A hash from pcb.inspect is required before mutation.");
        if (!parameters.TryGetProperty("profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Array || profiles.GetArrayLength() == 0)
            throw new ApiException(400, "PROFILES_REQUIRED", "At least one controlled-impedance profile is required.");
        var requestedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles.EnumerateArray())
        {
            if (profile.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", "Each profile must be an object.");
            var name = RequiredString(profile, "name");
            if (!requestedNames.Add(name))
                throw new ApiException(400, "DUPLICATE_IMPEDANCE_PROFILE", name);
        }

        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open board
        var openDocument = IClientHelper.GetDocumentByPath(client, path);
        if (openDocument is not null && openDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.", new
            {
                path
            });
        var document = openDocument ?? IClientHelper.OpenDocument(client, "PCB", path)
            ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", $"Altium could not open {path}.");
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)
            ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", "The requested PcbDoc is not available by path.");
        var before = BuildSnapshot(path, board);
        if (!string.Equals(before.native_state_hash, expectedValue.GetString(), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, "NATIVE_STATE_STALE", "The PcbDoc changed after planning.", new
            {
                expected = expectedValue.GetString(),
                actual = before.native_state_hash
            });

        foreach (var profile in profiles.EnumerateArray())
            _ = ApplyStackProfile(board, profile, validateOnly: true);   // CLOSEAUDIT5: input errors are a 400 before any backup or write

        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        var applied = new List<object>();
        var preprocessed = false;
        try
        {
            server.PreProcess();
            preprocessed = true;
            foreach (var profile in profiles.EnumerateArray())
                applied.Add(ApplyStackProfile(board, profile)!);
            // CLOSEAUDIT6 (CLOSEAUDIT5 Flag 1): cleared BEFORE the call, so a throwing PostProcess is never run a second time by the catch.
            preprocessed = false;
            try { server.PostProcess(); }
            catch (Exception postError) { throw ConnectivityActions.PostProcessFailed(postError); }   // CLOSEAUDIT5: type + HRESULT
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            if (faultAfter == "save") throw new ApiException(500, "PCB_IMPEDANCE_FORCED_FAULT", "Test-only fault after the save (fault_after=save); the job rolls back.");
            // Discard the live object graph and require persistence to survive
            // an actual Altium close/reopen before accepting the mutation.
            ClosePcbPath(client, path);
            var reopened = IClientHelper.OpenDocument(client, "PCB", path)
                ?? throw new ApiException(500, "PCBDOC_REOPEN_FAILED", "The saved PcbDoc could not be reopened for verification.", new
                {
                    backup
                });
            var reopenedBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path)
                ?? throw new ApiException(500, "PCBDOC_READBACK_FAILED", "Reopened PcbDoc did not become available by path.", new
                {
                    backup
                });
            var after = BuildSnapshot(path, reopenedBoard);
            ValidateImpedanceReadback(profiles, applied, after.impedance_profiles);
            return new
            {
                path,
                backup,
                before_hash = before.native_state_hash,
                after_hash = after.native_state_hash,
                applied,
                readback = after.impedance_profiles,
                authority = "AD26 IPCB_MasterLayerStack2/IPCB_ImpedanceProfile/IPCB_TraceImpedance/DoSafeFileSave"
            };
        }
        catch (Exception applyError)
        {
            Exception? cleanupError = null;
            if (preprocessed)
                try
                {
                    server.PostProcess();
                }
                catch (Exception error) { cleanupError = error; }
            var reloaded = true;   // CLOSEAUDIT5: rollback_verified in the reply (ROLLBACKVERIFY pattern)
            var rollbackVerified = true;
            try
            {
                ClosePcbPath(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(HashFile(backup), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError)
            {
                throw new ApiException(500, "ROLLBACK_FAILED", "Impedance apply failed and rollback could not be verified.", new
                {
                    backup,
                    apply_error = applyError.Message,
                    rollback_error = rollbackError.Message
                });
            }
            if (cleanupError is not null)
                throw new ApiException(500, "TRANSACTION_CLEANUP_FAILED", "The PcbDoc file was restored, but Altium did not close the native impedance transaction. Restart Altium before another mutation.", new
                {
                    backup,
                    apply_error = applyError.Message,
                    cleanup_error = cleanupError.Message,
                    cleanup_exception_type = cleanupError.GetType().FullName,   // CLOSEAUDIT5
                    cleanup_hresult = $"0x{cleanupError.HResult:X8}"
                });
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // CLOSEAUDIT6D
            throw new ApiException(422, "IMPEDANCE_APPLY_ROLLED_BACK", "Impedance apply failed; original file restored.", new
            {
                backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                reloaded,
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    internal static object ApplyBoardShape(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.board_shape.apply params", "path", "expected_native_hash", "vertices_nm", "segments_nm", "allow_large_board", "allow_content_outside_board");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "pcb.board_shape.apply requires an object.");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        var expected = RequiredString(parameters, "expected_native_hash");
        var hasVertices = parameters.TryGetProperty("vertices_nm", out var verticesValue);
        var hasSegments = parameters.TryGetProperty("segments_nm", out var segmentsValue);
        if (hasVertices && hasSegments)
            throw new ApiException(400, "BOARD_SHAPE_INPUT_AMBIGUOUS", "Send either vertices_nm (straight edges) or segments_nm (lines and arcs), not both.");
        PCB.PolySegment[] requested;
        (int x, int y)[] vertices;
        if (hasSegments)
        {
            // Ordered outline segments (line or arc). Each segment starts at
            // its vertex and ends at the next segment's vertex, as AD26 stores
            // IPCB_BoardOutline poly segments; arcs keep center/radius/angles.
            requested = BoardShapeSegments(segmentsValue);
            vertices = [.. requested.Select(value => (x: value.Vx, y: value.Vy)), (requested[0].Vx, requested[0].Vy)];
        }
        else
        {
            if (!hasVertices || verticesValue.ValueKind != JsonValueKind.Array)
                throw new ApiException(400, "VERTICES_REQUIRED", "vertices_nm must be a closed polygon (or send segments_nm).");
            vertices = verticesValue.EnumerateArray().Select(value =>
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 2)
                    throw new ApiException(400, "INVALID_POINT", "Each board vertex must contain x/y nanometres.");
                return (x: NativeUnits.NanometersToCoord(value[0], "vertices_nm.x"), y: NativeUnits.NanometersToCoord(value[1], "vertices_nm.y"));
            }).ToArray();
            if (vertices.Length < 4 || vertices[0] != vertices[^1])
                throw new ApiException(400, "BOARD_SHAPE_NOT_CLOSED", "Board shape needs at least three vertices plus repeated first vertex.");
            requested = [.. vertices.Take(vertices.Length - 1).Select(value => new PCB.PolySegment { Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"), Vx = value.x, Vy = value.y })];
        }
        var arcCount = requested.Count(IsArcSegment);
        var allowLargeBoard = JsonFields.Bool(parameters, "allow_large_board", false);
        var allowContentOutsideBoard = JsonFields.Bool(parameters, "allow_content_outside_board", false);
        // Shape refusals guard writes only. For segments_nm they run after the
        // no-op check, so a round trip of a real outline (spike, 1-unit gap)
        // stays unchanged without a write; any write still gets every check.
        void RefuseInvalidShape()
        {
            if (vertices.Zip(vertices.Skip(1)).Any(pair => pair.First == pair.Second))
                throw new ApiException(400, "ZERO_LENGTH_EDGE", "Board shape contains a zero-length edge.");
            // Arcs are checked on their chord polygon: a fillet replaces a corner
            // inside the chords, so a simple chord polygon stays simple.
            if (vertices.Length >= 4 && HasSelfIntersection(vertices))
                throw new ApiException(400, "BOARD_SHAPE_SELF_INTERSECTS", "Board shape must be a simple polygon.");
            if (arcCount == 0 && SignedDoubleArea(vertices) == 0)
                throw new ApiException(400, "BOARD_SHAPE_ZERO_AREA", "Board shape must enclose a non-zero area.");
            var requestedWidth = (long)vertices.Max(value => value.x) - vertices.Min(value => value.x);
            var requestedHeight = (long)vertices.Max(value => value.y) - vertices.Min(value => value.y);
            var requestedWidthMm = NativeUnits.CoordToMillimeters(requestedWidth);
            var requestedHeightMm = NativeUnits.CoordToMillimeters(requestedHeight);
            if (requestedWidthMm < 0.1 || requestedHeightMm < 0.1)
                throw new ApiException(400, "BOARD_SHAPE_IMPLAUSIBLY_SMALL", "Board dimensions must each be at least 0.1 mm.", new
                {
                    width_mm = requestedWidthMm,
                    height_mm = requestedHeightMm
                });
            if (!allowLargeBoard && (requestedWidthMm > 1000 || requestedHeightMm > 1000))
                throw new ApiException(400, "BOARD_SHAPE_IMPLAUSIBLY_LARGE", "A board dimension exceeds 1000 mm. Correct the units or explicitly set allow_large_board=true.", new
                {
                    width_mm = requestedWidthMm,
                    height_mm = requestedHeightMm
                });
        }
        if (!hasSegments)
            RefuseInvalidShape();
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open board
        var openDocument = IClientHelper.GetDocumentByPath(client, path);
        if (openDocument is not null && openDocument.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to mutate an open modified PcbDoc.", new
            {
                path
            });
        var document = openDocument ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var before = BuildSnapshot(path, board);
        if (!FileSha256.Matches(expected, before.native_state_hash))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc changed after inspection.", new
            {
                expected,
                actual = before.native_state_hash
            });
        if (hasSegments && PCB.IPCB_BoardHelper.GetState_BoardOutline(board) is { } currentOutline && OutlineSegmentsMatch(ReadOutlineSegments(currentOutline), requested, allowRotation: true))
        {
            // Same outline (any start segment): write nothing, so a pull/apply
            // round trip is a true no-op and keeps every fillet as it is.
            return new
            {
                status = "unchanged",
                path,
                before_hash = before.native_state_hash,
                after_hash = before.native_state_hash,
                edge_count = requested.Length,
                arc_count = arcCount,
                readback = before.board_outline,
                segments_nm = SegmentsNm(ReadOutlineSegments(currentOutline)),
                warnings = OutlineWarnings(ReadOutlineSegments(currentOutline)),
                authority = "AD26 typed IPCB_BoardOutline segment read-back; no write needed"
            };
        }
        if (hasSegments)
            RefuseInvalidShape();
        var backupRoot = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(backupRoot);
        var backup = Path.Combine(backupRoot, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        try
        {
            var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board) ?? throw new ApiException(422, "BOARD_OUTLINE_UNAVAILABLE", path);
            var orphanedPolygonRegions = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && string.IsNullOrWhiteSpace(value.GetState_UniqueId()))
                .Cast<PCB.IPCB_Region>().Where(value => value.Internal_GetState_Kind() == 1 && value.Internal_GetState_Polygon() is null && string.IsNullOrWhiteSpace(value.GetState_Name())).ToArray();
            var rigidFlexAdvanced = (board as PCB.IPCB_BoardEx2)?.GetState_RigidFlexAdvanced() ?? false;
            var redundantStackRegions = !rigidFlexAdvanced && outline.GetState_BendingLinesCount() == 0
                ? PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRegionObject") && string.IsNullOrWhiteSpace(value.GetState_UniqueId()))
                    .Cast<PCB.IPCB_Region>().Where(value => value.Internal_GetState_Kind() == 3).ToArray()
                : [];
            server.PreProcess();
            try
            {
                foreach (var region in orphanedPolygonRegions)
                    board.RemovePCBObject(region);
                foreach (var region in redundantStackRegions)
                    board.RemovePCBObject(region);
                outline.SetState_PointCount(requested.Length);
                for (var index = 0; index < requested.Length; index++)
                    PCB.IPCB_PolygonHelper.SetState_Segments(outline, index, requested[index]);
                // Segment setters alone leave AD's derived MultiLayer board
                // region at the template geometry. Native DRC then checks
                // pads against that stale PolyRegion. Rebuild both outline
                // caches inside the same PCBServer transaction.
                board.UpdateBoardOutline();
                outline.RebuildRegion(false, false, false);
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            ClosePcbPath(client, path);
            var reopened = IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(500, "PCBDOC_REOPEN_FAILED", path);
            var reopenedBoard = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(500, "PCBDOC_READBACK_FAILED", path);
            var after = BuildSnapshot(path, reopenedBoard);
            var expectedEdges = requested.Length;
            var readSegments = PCB.IPCB_BoardHelper.GetState_BoardOutline(reopenedBoard) is { } reopenedOutline ? ReadOutlineSegments(reopenedOutline) : [];
            if (after.board_outline.track_count != expectedEdges - arcCount || after.board_outline.arc_count != arcCount
                || (arcCount == 0 && !OutlineMatches(after.board_outline, vertices)) || !OutlineSegmentsMatch(readSegments, requested, allowRotation: false))
                throw new ApiException(422, "BOARD_SHAPE_READBACK_MISMATCH", "Native board outline does not exactly match the requested outline.", new
                {
                    expected_vertices_internal = vertices.Select(value => new[] { value.x, value.y }).ToArray(),
                    expected_segments_nm = SegmentsNm(requested),
                    actual_segments_nm = SegmentsNm(readSegments),
                    actual = after.board_outline
                });
            if (!allowContentOutsideBoard && after.physical_plausibility.warnings.Contains("BOARD_CONTENT_OUTSIDE_OUTLINE", StringComparer.Ordinal))
                throw new ApiException(422, "BOARD_CONTENT_OUTSIDE_OUTLINE", "Existing PCB content falls outside the requested outline; correct the source board or explicitly set allow_content_outside_board=true.", new
                {
                    after.board_content_bounds,
                    after.board_dimensions
                });
            return new
            {
                status = "applied",
                path,
                backup,
                before_hash = before.native_state_hash,
                after_hash = after.native_state_hash,
                edge_count = expectedEdges,
                arc_count = arcCount,
                segments_nm = SegmentsNm(readSegments),
                removed_orphaned_polygon_region_count = orphanedPolygonRegions.Length,
                removed_redundant_stack_region_count = redundantStackRegions.Length,
                readback = after.board_outline,
                authority = "AD26 typed IPCB_BoardOutline group mutation plus IPCB_Board.UpdateBoardOutline/IPCB_BoardOutline.RebuildRegion, safe-save/cache-eviction/close-reopen/read-back"
            };
        }
        catch (Exception applyError)
        {
            var rollbackVerified = false;   // CLOSEAUDIT7: ROLLBACKVERIFY pattern
            try
            {
                ClosePcbPath(client, path);
                File.Copy(backup, path, true);
                if (!HashFile(path).Equals(HashFile(backup), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("restored hash mismatch");
                var reloaded = priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified = priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollbackError) { throw new ApiException(500, "ROLLBACK_FAILED", "Board-shape apply failed and rollback could not be verified.", new { backup, apply_error = applyError.Message, rollback_error = rollbackError.Message }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT7 */
            throw new ApiException(422, "BOARD_SHAPE_APPLY_ROLLED_BACK", "Board-shape apply failed; original file restored.", new
            {
                backup_cleanup = backupCleanup,
                backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup),
                rollback_verified = rollbackVerified,
                backup,
                error = applyError.Message,
                apply_code = (applyError as ApiException)?.Code,
                apply_details = (applyError as ApiException)?.Details
            });
        }
    }

    private static Snapshot BuildSnapshot(string path, PCB.IPCB_Board board)
    {
        using var profWalk = Prof.Span("pcb.snapshot");
        var profPart = Prof.Span("pcb.snapshot.layers");
        var layers = InspectLayers(board);
        profPart.Dispose();
        profPart = Prof.Span("pcb.snapshot.rules");
        var rules = InspectRules(board);
        profPart.Dispose();
        profPart = Prof.Span("pcb.snapshot.stack_profiles");
        var stackProfiles = InspectStackImpedanceProfiles(board);
        profPart.Dispose();
        profPart = Prof.Span("pcb.snapshot.bounds");
        var bounds = InspectBoardContentBounds(board);
        profPart.Dispose();
        profPart = Prof.Span("pcb.snapshot.outline");
        var outline = InspectBoardOutline(board);
        profPart.Dispose();
        var outlineExtents = OutlineExtents(outline);
        var outlineDimensions = new OutlineDimensionsReadback(outlineExtents.Width, outlineExtents.Height, NativeUnits.CoordToMillimeters(outlineExtents.Width), NativeUnits.CoordToMillimeters(outlineExtents.Height));
        var plausibilityWarnings = new List<string>();
        if (outline.track_count + outline.arc_count == 0)
            plausibilityWarnings.Add("BOARD_OUTLINE_MISSING");
        else if (outlineDimensions.width_mm < 0.1 || outlineDimensions.height_mm < 0.1)
            plausibilityWarnings.Add("BOARD_OUTLINE_BELOW_0_1_MM");
        if (outlineDimensions.width_mm > 1000 || outlineDimensions.height_mm > 1000)
            plausibilityWarnings.Add("BOARD_OUTLINE_EXCEEDS_1000_MM");
        var contentWidth = bounds.X2 - bounds.X1;
        var contentHeight = bounds.Y2 - bounds.Y1;
        if (NativeUnits.CoordToMillimeters(contentWidth) > 1000 || NativeUnits.CoordToMillimeters(contentHeight) > 1000)
            plausibilityWarnings.Add("BOARD_CONTENT_EXCEEDS_1000_MM");
        if (bounds.ObjectCount > 0 && outlineExtents.HasValue && (bounds.X1 < outlineExtents.MinX || bounds.Y1 < outlineExtents.MinY || bounds.X2 > outlineExtents.MaxX || bounds.Y2 > outlineExtents.MaxY))
            plausibilityWarnings.Add("BOARD_CONTENT_OUTSIDE_OUTLINE");
        var payload = new
        {
            path,
            board_file_name = board.GetState_FileName(),
            layers,
            rules,
            board_outline = outline,
            board_dimensions = outlineDimensions,
            board_content_bounds = new
            {
                object_count = bounds.ObjectCount,
                object_type_counts = bounds.ObjectTypeCounts,
                object_samples = bounds.ObjectSamples,
                x1_internal = bounds.X1,
                y1_internal = bounds.Y1,
                x2_internal = bounds.X2,
                y2_internal = bounds.Y2,
                x1_mm = NativeUnits.CoordToMillimeters(bounds.X1),
                y1_mm = NativeUnits.CoordToMillimeters(bounds.Y1),
                x2_mm = NativeUnits.CoordToMillimeters(bounds.X2),
                y2_mm = NativeUnits.CoordToMillimeters(bounds.Y2),
                width_internal = contentWidth,
                height_internal = contentHeight,
                width_mm = NativeUnits.CoordToMillimeters(contentWidth),
                height_mm = NativeUnits.CoordToMillimeters(contentHeight)
            },
            impedance_profiles = stackProfiles,
            impedance_rule_constraints = rules.Where(item => item.impedance is not null).ToArray(),
            physical_plausibility = new PhysicalPlausibilityReadback(plausibilityWarnings.Count == 0, [.. plausibilityWarnings]),
            authority = "AD26 IPCB_Board/IPCB_LayerStack_V7/IPCB_Rule typed readback"
        };
        var canonical = JsonSerializer.Serialize(payload);
        // Altium's own outline segment order (line/arc per segment), outside
        // native_state_hash like rule_system: the hash stays stable across this field.
        var nativeSegments = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        return new Snapshot(payload.path, payload.board_file_name, payload.layers, payload.rules, payload.board_outline, payload.board_dimensions, payload.board_content_bounds,
            payload.impedance_profiles, payload.impedance_rule_constraints, payload.physical_plausibility,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant(), payload.authority)
        {
            rule_system = PcbRuleSystem.Of(board),
            board_outline_segments_nm = nativeSegments is null ? null : SegmentsNm(ReadOutlineSegments(nativeSegments)),
            board_outline_warnings = nativeSegments is null ? null : OutlineWarnings(ReadOutlineSegments(nativeSegments))
        };
    }

    private static BoardOutlineReadback InspectBoardOutline(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        if (outline is null)
            return new([], [], 0, 0, "");
        var tracks = new List<object>();
        var arcs = new List<object>();
        var count = outline.GetState_PointCount();
        for (var index = 0; index < count; index++)
        {
            var segment = PCB.IPCB_PolygonHelper.GetState_Segments(outline, index);
            var next = PCB.IPCB_PolygonHelper.GetState_Segments(outline, (index + 1) % count);
            if (segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"))
                tracks.Add(new
                {
                    x1_internal = segment.Vx,
                    y1_internal = segment.Vy,
                    x2_internal = next.Vx,
                    y2_internal = next.Vy,
                    x1_mm = NativeUnits.CoordToMillimeters(segment.Vx),
                    y1_mm = NativeUnits.CoordToMillimeters(segment.Vy),
                    x2_mm = NativeUnits.CoordToMillimeters(next.Vx),
                    y2_mm = NativeUnits.CoordToMillimeters(next.Vy)
                });
            else
                arcs.Add(new
                {
                    vertex_x_internal = segment.Vx,
                    vertex_y_internal = segment.Vy,
                    center_x_internal = segment.Cx,
                    center_y_internal = segment.Cy,
                    radius_internal = segment.Radius,
                    vertex_x_mm = NativeUnits.CoordToMillimeters(segment.Vx),
                    vertex_y_mm = NativeUnits.CoordToMillimeters(segment.Vy),
                    center_x_mm = NativeUnits.CoordToMillimeters(segment.Cx),
                    center_y_mm = NativeUnits.CoordToMillimeters(segment.Cy),
                    radius_mm = NativeUnits.CoordToMillimeters(segment.Radius),
                    start_angle_deg = segment.Angle1,
                    end_angle_deg = segment.Angle2
                });
        }
        var canonical = JsonSerializer.Serialize(new
        {
            tracks,
            arcs
        });
        return new([.. tracks], [.. arcs], tracks.Count, arcs.Count, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant());
    }

    private static ContentBoundsReadback InspectBoardContentBounds(PCB.IPCB_Board board)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_CONTENT_ITERATOR_UNAVAILABLE", "Could not create the board-content iterator.");
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var outlineUniqueId = outline is null ? null : ((PCB.IPCB_Primitive)outline).GetState_UniqueId();
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        var count = 0;
        var typeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var samples = new List<object>();
        // While profiling: objects visited and the time spent in BoundingRectangle (counters on pcb.snapshot.bounds).
        var profiling = Prof.On;
        long rectTicks = 0, visited = 0;
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                visited++;
                if (!IsInheritedDesignContent(primitive, outlineUniqueId))
                    continue;
                var rectStart = profiling ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangle(primitive);
                if (profiling)
                    rectTicks += System.Diagnostics.Stopwatch.GetTimestamp() - rectStart;
                if (rectangle.X1 > rectangle.X2 || rectangle.Y1 > rectangle.Y2)
                    continue;
                var objectId = primitive.Internal_GetState_ObjectID();
                var objectType = ((PCB.TObjectId)objectId).ToString();
                typeCounts[objectType] = typeCounts.GetValueOrDefault(objectType) + 1;
                if (samples.Count < 16)
                    samples.Add(new
                    {
                        object_id = objectId,
                        object_type = objectType,
                        unique_id = primitive.GetState_UniqueId(),
                        x1_internal = rectangle.X1,
                        y1_internal = rectangle.Y1,
                        x2_internal = rectangle.X2,
                        y2_internal = rectangle.Y2
                    });
                minX = Math.Min(minX, rectangle.X1);
                minY = Math.Min(minY, rectangle.Y1);
                maxX = Math.Max(maxX, rectangle.X2);
                maxY = Math.Max(maxY, rectangle.Y2);
                count++;
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (profiling)
        {
            Prof.Count("bounds.visited", visited);
            Prof.Count("bounds.counted", count);
            Prof.Count("bounds.rect_us", rectTicks * 1_000_000 / System.Diagnostics.Stopwatch.Frequency);
        }
        return count == 0 ? new(0, typeCounts, new object[0], 0, 0, 0, 0) : new(count, typeCounts, [.. samples], minX, minY, maxX, maxY);
    }

    internal static void ClosePath(IClient client, string path) => ClosePcbPath(client, path);

    /// <summary>The native state hash pcb.board_shape.apply guards with (expected_native_hash).</summary>
    internal static string NativeStateHash(string path, PCB.IPCB_Board board) => BuildSnapshot(path, board).native_state_hash;

    private static void ClosePcbPath(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var open = IClientHelper.GetDocumentByPath(client, path);
            if (open is null)
                return;
            ForegroundLease.CloseDocument(client, open);
            System.Threading.Thread.Sleep(50);
        }
        if (IClientHelper.GetDocumentByPath(client, path) is not null)
            throw new ApiException(422, "PCBDOC_CLOSE_FAILED", path);
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);

    // Arc angles round-trip through integer micro-degrees; AD26 stores doubles.
    private const double BoardArcAngleToleranceDeg = 2e-6;

    private static bool IsArcSegment(PCB.PolySegment segment) => segment.Kind == AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentArc");

    /// <summary>Parses pcb.board_shape.apply segments_nm: ordered line/arc rows in the AD26 poly-segment form.</summary>
    private static PCB.PolySegment[] BoardShapeSegments(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "SEGMENTS_REQUIRED", "segments_nm must be an array of outline segments.");
        var rows = value.EnumerateArray().ToArray();
        var segments = new PCB.PolySegment[rows.Length];
        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            if (row.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_SEGMENT", $"segments_nm[{index}] must be an object.");
            JsonFields.Only(row, $"segments_nm[{index}]", "kind", "vertex_nm", "center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg");
            var kind = JsonFields.String(row, "kind") ?? "line";
            if (kind is not ("line" or "arc"))
                throw new ApiException(400, "OUTLINE_SEGMENT_KIND_INVALID", $"segments_nm[{index}].kind must be line or arc.", new { kind });
            (int x, int y) Point(string name)
            {
                if (!row.TryGetProperty(name, out var point) || point.ValueKind != JsonValueKind.Array || point.GetArrayLength() != 2)
                    throw new ApiException(400, "INVALID_POINT", $"segments_nm[{index}].{name} must contain x/y nanometres.");
                return (NativeUnits.NanometersToCoord(point[0], $"segments_nm[{index}].{name}.x"), NativeUnits.NanometersToCoord(point[1], $"segments_nm[{index}].{name}.y"));
            }
            var vertex = Point("vertex_nm");
            var segment = new PCB.PolySegment
            {
                Kind = kind == "arc" ? AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentArc") : AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                Vx = vertex.x,
                Vy = vertex.y
            };
            if (kind == "arc")
            {
                var center = Point("center_nm");
                if (!row.TryGetProperty("radius_nm", out var radiusValue))
                    throw new ApiException(400, "ARC_RADIUS_REQUIRED", $"segments_nm[{index}].radius_nm is required for an arc.");
                var radius = NativeUnits.NanometersToCoord(radiusValue, $"segments_nm[{index}].radius_nm");
                if (radius <= 0)
                    throw new ApiException(400, "ARC_RADIUS_INVALID", $"segments_nm[{index}].radius_nm must be positive.");
                double Angle(string name) => row.TryGetProperty(name, out var angle) && angle.ValueKind == JsonValueKind.Number && angle.TryGetInt64(out var udeg) && Math.Abs(udeg) <= 720_000_000
                    ? udeg / 1_000_000d
                    : throw new ApiException(400, "ARC_ANGLE_INVALID", $"segments_nm[{index}].{name} must be integer micro-degrees within +/-720 degrees.");
                segment.Cx = center.x;
                segment.Cy = center.y;
                segment.Radius = radius;
                segment.Angle1 = Angle("start_angle_udeg");
                segment.Angle2 = Angle("end_angle_udeg");
            }
            else if (row.TryGetProperty("center_nm", out _) || row.TryGetProperty("radius_nm", out _) || row.TryGetProperty("start_angle_udeg", out _) || row.TryGetProperty("end_angle_udeg", out _))
                throw new ApiException(400, "LINE_SEGMENT_ARC_FIELDS", $"segments_nm[{index}] is a line but carries arc fields.");
            segments[index] = segment;
        }
        var arcs = segments.Count(IsArcSegment);
        if (segments.Length < 3 && !(segments.Length == 2 && arcs > 0))
            throw new ApiException(400, "BOARD_SHAPE_NOT_CLOSED", "Board shape needs at least three segments (two when arcs close it).");
        // Both ends of an arc lie on its circle: its own vertex and the next
        // segment's vertex. Allow 1 um for the integer grid of the readback.
        var tolerance = NativeUnits.NanometersToCoord(1000);
        for (var index = 0; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (!IsArcSegment(segment))
                continue;
            var next = segments[(index + 1) % segments.Length];
            double Off(int x, int y) => Math.Abs(Math.Sqrt(Math.Pow((double)x - segment.Cx, 2) + Math.Pow((double)y - segment.Cy, 2)) - segment.Radius);
            if (Off(segment.Vx, segment.Vy) > tolerance || Off(next.Vx, next.Vy) > tolerance)
                throw new ApiException(400, "ARC_ENDPOINT_OFF_CIRCLE", $"segments_nm[{index}]: the arc vertex and the next segment's vertex must lie on the arc circle.", new
                {
                    index,
                    vertex_off_nm = NativeUnits.CoordToNanometers((int)Math.Round(Off(segment.Vx, segment.Vy))),
                    next_vertex_off_nm = NativeUnits.CoordToNanometers((int)Math.Round(Off(next.Vx, next.Vy)))
                });
        }
        return segments;
    }

    internal static PCB.PolySegment[] ReadOutlineSegments(PCB.IPCB_BoardOutline outline)
    {
        var count = outline.GetState_PointCount();
        var segments = new PCB.PolySegment[count];
        for (var index = 0; index < count; index++)
            segments[index] = PCB.IPCB_PolygonHelper.GetState_Segments(outline, index);
        return segments;
    }

    private static bool AnglesClose(double left, double right)
    {
        var delta = (left - right) % 360d;
        if (delta < 0)
            delta += 360d;
        return Math.Min(delta, 360d - delta) <= BoardArcAngleToleranceDeg;
    }

    private static bool SegmentEquals(PCB.PolySegment actual, PCB.PolySegment wanted)
    {
        if (IsArcSegment(actual) != IsArcSegment(wanted) || actual.Vx != wanted.Vx || actual.Vy != wanted.Vy)
            return false;
        return !IsArcSegment(wanted) || (actual.Cx == wanted.Cx && actual.Cy == wanted.Cy && actual.Radius == wanted.Radius
            && AnglesClose(actual.Angle1, wanted.Angle1) && AnglesClose(actual.Angle2, wanted.Angle2));
    }

    /// <summary>Exact segment comparison (coordinates exact, arc angles within 2 micro-degrees); rotation allows another start segment.</summary>
    private static bool OutlineSegmentsMatch(PCB.PolySegment[] actual, PCB.PolySegment[] wanted, bool allowRotation)
    {
        if (actual.Length != wanted.Length || wanted.Length == 0)
            return false;
        for (var shift = 0; shift < (allowRotation ? actual.Length : 1); shift++)
        {
            var all = true;
            for (var index = 0; index < wanted.Length && all; index++)
                all = SegmentEquals(actual[(index + shift) % actual.Length], wanted[index]);
            if (all)
                return true;
        }
        return false;
    }

    /// <summary>Outline segments in the segments_nm input form, so a read-back can be sent back unchanged.</summary>
    private static object[] SegmentsNm(PCB.PolySegment[] segments) => SegmentsNm(segments, 0, 0);

    /// <summary>The same segments_nm rows shifted by an origin (nm): pcb.routing.context board_outline uses the board frame.</summary>
    internal static object[] SegmentsNm(PCB.PolySegment[] segments, long originX, long originY) => [.. segments.Select(segment => IsArcSegment(segment)
        ? (object)new
        {
            kind = "arc",
            vertex_nm = new[] { NativeUnits.CoordToNanometers(segment.Vx) - originX, NativeUnits.CoordToNanometers(segment.Vy) - originY },
            center_nm = new[] { NativeUnits.CoordToNanometers(segment.Cx) - originX, NativeUnits.CoordToNanometers(segment.Cy) - originY },
            radius_nm = NativeUnits.CoordToNanometers(segment.Radius),
            start_angle_udeg = (long)Math.Round(segment.Angle1 * 1_000_000d, MidpointRounding.AwayFromZero),
            end_angle_udeg = (long)Math.Round(segment.Angle2 * 1_000_000d, MidpointRounding.AwayFromZero)
        }
        : new
        {
            kind = "line",
            vertex_nm = new[] { NativeUnits.CoordToNanometers(segment.Vx) - originX, NativeUnits.CoordToNanometers(segment.Vy) - originY }
        })];

    /// <summary>Warning rows for a current outline that is not simple: a vertex visited twice (zero-area spike) or crossing chords. Reported, never repaired.</summary>
    private static object[] OutlineWarnings(PCB.PolySegment[] segments)
    {
        var warnings = new List<object>();
        foreach (var group in segments.Select((segment, index) => (point: (x: segment.Vx, y: segment.Vy), index)).GroupBy(value => value.point).Where(group => group.Count() > 1))
            warnings.Add(new
            {
                code = "BOARD_OUTLINE_SELF_TOUCHING",
                vertex_nm = new[] { NativeUnits.CoordToNanometers(group.Key.x), NativeUnits.CoordToNanometers(group.Key.y) },
                segment_indexes = group.Select(value => value.index).ToArray(),
                message = "The outline visits this vertex more than once (zero-area spike); a write of this outline is refused as not simple."
            });
        (int x, int y)[] closed = [.. segments.Select(value => (x: value.Vx, y: value.Vy)), .. segments.Take(1).Select(value => (x: value.Vx, y: value.Vy))];
        if (warnings.Count == 0 && closed.Length >= 4 && HasSelfIntersection(closed))
            warnings.Add(new
            {
                code = "BOARD_OUTLINE_SELF_INTERSECTS",
                message = "Outline chords cross; a write of this outline is refused as not simple."
            });
        return [.. warnings];
    }

    private static bool HasSelfIntersection((int x, int y)[] closed)
    {
        var edgeCount = closed.Length - 1;
        for (var first = 0; first < edgeCount; first++)
            for (var second = first + 1; second < edgeCount; second++)
            {
                if (second == first + 1 || (first == 0 && second == edgeCount - 1))
                    continue;
                if (SegmentsIntersect(closed[first], closed[first + 1], closed[second], closed[second + 1]))
                    return true;
            }
        return false;
    }

    private static Int128 SignedDoubleArea((int x, int y)[] closed)
    {
        Int128 area = 0;
        for (var index = 0; index < closed.Length - 1; index++)
            area += (Int128)closed[index].x * closed[index + 1].y - (Int128)closed[index + 1].x * closed[index].y;
        return area;
    }

    private static bool OutlineMatches(BoardOutlineReadback outline, (int x, int y)[] closed)
    {
        if (outline.tracks.Length != closed.Length - 1)
            return false;
        var actual = outline.tracks.Select(value => JsonSerializer.SerializeToElement(value)).ToArray();
        for (var index = 0; index < actual.Length; index++)
        {
            if (actual[index].GetProperty("x1_internal").GetInt32() != closed[index].x || actual[index].GetProperty("y1_internal").GetInt32() != closed[index].y ||
               actual[index].GetProperty("x2_internal").GetInt32() != closed[index + 1].x || actual[index].GetProperty("y2_internal").GetInt32() != closed[index + 1].y)
                return false;
        }
        return true;
    }

    private static OutlineExtentsReadback OutlineExtents(BoardOutlineReadback outline)
    {
        var points = outline.tracks.SelectMany(value =>
        {
            var item = JsonSerializer.SerializeToElement(value);
            return new[] { (x: (long)item.GetProperty("x1_internal").GetInt32(), y: (long)item.GetProperty("y1_internal").GetInt32()), (x: (long)item.GetProperty("x2_internal").GetInt32(), y: (long)item.GetProperty("y2_internal").GetInt32()) };
        }).ToList();
        // A conservative full-circle envelope is safer than silently ignoring
        // curved outline segments. It may overestimate a partial arc, but can
        // never hide an implausibly large board.
        foreach (var value in outline.arcs)
        {
            var item = JsonSerializer.SerializeToElement(value);
            var x = (long)item.GetProperty("center_x_internal").GetInt32();
            var y = (long)item.GetProperty("center_y_internal").GetInt32();
            var radius = (long)item.GetProperty("radius_internal").GetInt32();
            points.Add((x - radius, y));
            points.Add((x + radius, y));
            points.Add((x, y - radius));
            points.Add((x, y + radius));
        }
        if (points.Count == 0)
            return new(false, 0, 0, 0, 0, 0, 0);
        var minX = points.Min(value => value.x);
        var maxX = points.Max(value => value.x);
        var minY = points.Min(value => value.y);
        var maxY = points.Max(value => value.y);
        return new(true, minX, minY, maxX, maxY, (long)maxX - minX, (long)maxY - minY);
    }

    private static bool SegmentsIntersect((int x, int y) a, (int x, int y) b, (int x, int y) c, (int x, int y) d)
    {
        static Int128 Cross((int x, int y) p, (int x, int y) q, (int x, int y) r) => ((Int128)q.x - p.x) * ((Int128)r.y - p.y) - ((Int128)q.y - p.y) * ((Int128)r.x - p.x);
        static bool On((int x, int y) p, (int x, int y) q, (int x, int y) r) => Math.Min(p.x, r.x) <= q.x && q.x <= Math.Max(p.x, r.x) && Math.Min(p.y, r.y) <= q.y && q.y <= Math.Max(p.y, r.y);
        var abC = Cross(a, b, c);
        var abD = Cross(a, b, d);
        var cdA = Cross(c, d, a);
        var cdB = Cross(c, d, b);
        if (((abC > 0 && abD < 0) || (abC < 0 && abD > 0)) && ((cdA > 0 && cdB < 0) || (cdA < 0 && cdB > 0)))
            return true;
        return abC == 0 && On(a, c, b) || abD == 0 && On(a, d, b) || cdA == 0 && On(c, a, d) || cdB == 0 && On(c, b, d);
    }

    internal static object[] InspectStackImpedanceProfiles(PCB.IPCB_Board board)
    {
        var master = PCB.IPCB_BoardHelper.GetState_MasterStack(board);
        if (master is not PCB.IPCB_MasterLayerStack2 stack)
            throw new ApiException(422, "MASTER_STACK_UNAVAILABLE", "AD26 master layer stack 2 is unavailable for inspection.");
        var profiles = new List<object>();
        for (var index = 0; index < stack.GetImpedanceProfileCount(); index++)
        {
            var profile = PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(stack, index);
            if (profile is null)
                continue;
            var traces = new List<object>();
            for (var traceIndex = 0; traceIndex < profile.GetTraceImpedanceCount(); traceIndex++)
            {
                var trace = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceByIndex(profile, traceIndex);
                if (trace is null)
                    continue;
                traces.Add(new
                {
                    index = traceIndex,
                    layer_id = PCB.IPCB_TraceImpedanceHelper.GetState_Layer(trace).GetID(),
                    ref_top_layer_id = PCB.IPCB_TraceImpedanceHelper.GetState_RefTopLayer(trace).GetID(),
                    ref_bottom_layer_id = PCB.IPCB_TraceImpedanceHelper.GetState_RefBottomLayer(trace).GetID(),
                    enabled = trace.GetState_IsEnabled(),
                    trace_width_internal = trace.GetState_TraceWidth(),
                    trace_width_mm = NativeUnits.CoordToMillimeters(trace.GetState_TraceWidth()),
                    trace_min_width_internal = trace.GetState_TraceMinWidth(),
                    trace_max_width_internal = trace.GetState_TraceMaxWidth(),
                    diff_pair_gap_internal = trace.GetState_DiffPairGap(),
                    diff_pair_gap_mm = NativeUnits.CoordToMillimeters(trace.GetState_DiffPairGap()),
                    diff_pair_min_gap_internal = trace.GetState_DiffPairMinGap(),
                    diff_pair_max_gap_internal = trace.GetState_DiffPairMaxGap(),
                    calculated_ohms = trace.GetState_CalculatedImpedance(),
                    impedance_error = trace.GetState_ImpedanceError(),
                    etch_factor = trace.GetState_EtchFactor(),
                    use_solder_mask = trace.GetState_UseSolderMask()
                });
            }
            profiles.Add(new
            {
                index,
                id = profile.GetState_ID(),
                name = profile.GetState_Name(),
                display_name = profile.GetState_DisplayName(),
                target_ohms = profile.GetState_Impedance(),
                tolerance_percent = profile.GetState_ImpedanceTolerance(),
                kind = profile.GetState_IsDiffPair() ? "differential" : "single-ended",
                coplanar = profile.GetState_IsCoplanar(),
                traces
            });
        }
        return [.. profiles];
    }

    /// <summary>validateOnly (CLOSEAUDIT5, CLOSELIVE10 3d1f48d5/f46cf316): every input check of the profile, including the
    /// layer names against the board's electrical layers, runs read-only and returns null; ApplyImpedance calls it for every
    /// profile before the backup and PreProcess, so bad input is a 400 and never a rollback.</summary>
    private static object? ApplyStackProfile(PCB.IPCB_Board board, JsonElement profile, bool validateOnly = false)
    {
        JsonFields.Only(profile, "impedance profile", "name", "kind", "target_ohms", "tolerance_percent", "trace_width_nm", "trace_gap_nm", "signal_layers", "reference_layers", "coplanar");
        static string RequiredString(JsonElement value, string name)
        {
            if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(field.GetString()))
                throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", $"Profile field {name} is required.");
            return field.GetString()!;
        }
        static double RequiredPositive(JsonElement value, string name)
        {
            if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number || !field.TryGetDouble(out var number) || !double.IsFinite(number) || number <= 0)
                throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", $"Profile field {name} must be positive.");
            return number;
        }
        var name = RequiredString(profile, "name");
        var kind = RequiredString(profile, "kind").ToLowerInvariant();
        if (kind is not ("single-ended" or "differential"))
            throw new ApiException(400, "INVALID_IMPEDANCE_KIND", $"Unsupported impedance kind: {kind}");
        var target = RequiredPositive(profile, "target_ohms");
        var tolerance = RequiredPositive(profile, "tolerance_percent");
        if (tolerance > 50)
            throw new ApiException(400, "INVALID_IMPEDANCE_TOLERANCE", "tolerance_percent must not exceed 50.");
        var width = NativeUnits.NanometersToCoord(RequiredPositiveInteger(profile, "trace_width_nm"));
        var gap = kind == "differential" ? NativeUnits.NanometersToCoord(RequiredPositiveInteger(profile, "trace_gap_nm")) : 0;
        var signalNames = RequiredStringArray(profile, "signal_layers");
        var referenceNames = RequiredStringArray(profile, "reference_layers");
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board)
            ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "AD26 V7 layer stack is unavailable.");
        var electricalLayers = new List<(string name, PCB.IV7_Layer id, int order)>();
        var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack);
        var order = 0;
        while (layer is not null)
        {
            if (layer is PCB.IPCB_ElectricalLayer)
                electricalLayers.Add((((PCB.IPCB_LayerObject)layer).GetState_LayerName(), PCB.IPCB_LayerObjectHelper.V7_LayerID((PCB.IPCB_LayerObject)layer), order));
            layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer);
            order++;
        }
        var missingSignals = signalNames.Where(name => electricalLayers.All(layer => !layer.name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        var missingReferences = referenceNames.Where(name => electricalLayers.All(layer => !layer.name.Equals(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (missingSignals.Length > 0)
            throw new ApiException(400, "IMPEDANCE_SIGNAL_LAYER_NOT_FOUND", "One or more requested signal layers do not exist.", new
            {
                missing = missingSignals
            });
        if (missingReferences.Length > 0)
            throw new ApiException(400, "IMPEDANCE_REFERENCE_LAYER_NOT_FOUND", "One or more requested reference layers do not exist.", new
            {
                missing = missingReferences
            });
        var signalsWithoutReference = signalNames.Where(signal => !referenceNames.Any(reference => !reference.Equals(signal, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (signalsWithoutReference.Length > 0)
            throw new ApiException(400, "IMPEDANCE_REFERENCE_LAYER_NOT_FOUND", "Each signal layer needs a reference layer other than itself.", new
            {
                signal_layers = signalsWithoutReference
            });
        var coplanar = JsonFields.Bool(profile, "coplanar", false);
        if (validateOnly)
            return null;
        var master = PCB.IPCB_BoardHelper.GetState_MasterStack(board) as PCB.IPCB_MasterLayerStack2
            ?? throw new ApiException(422, "MASTER_STACK_UNAVAILABLE", "AD26 master layer stack 2 is unavailable.");
        PCB.IPCB_ImpedanceProfile? native = null;
        for (var index = 0; index < master.GetImpedanceProfileCount(); index++)
        {
            var candidate = PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(master, index);
            if (candidate is not null && string.Equals(candidate.GetState_Name(), name, StringComparison.OrdinalIgnoreCase))
            {
                native = candidate;
                break;
            }
        }
        var created = false;
        if (native is null)
        {
            native = PCB.IPCB_MasterLayerStack2Helper.CreateImpedanceProfile(master)
                ?? throw new ApiException(422, "IMPEDANCE_PROFILE_CREATE_FAILED", $"Altium could not create profile {name}.");
            created = true;
        }
        native.SetState_Name(name);
        native.SetState_DisplayName(name);
        native.SetState_Impedance(target);
        native.SetState_ImpedanceTolerance(tolerance);
        native.SetState_IsDiffPair(kind == "differential");
        native.SetState_IsCoplanar(coplanar);
        var substack = PCB.IPCB_MasterLayerStackHelper.GetState_Substacks((PCB.IPCB_MasterLayerStack)master, 0)
            ?? throw new ApiException(422, "SUBSTACK_UNAVAILABLE", "AD26 main substack is unavailable.");
        // Updating a desired profile must not leave formerly selected signal
        // layers active.  Preserve their native entries, but disable them
        // before enabling the exact requested set below.
        for (var index = 0; index < native.GetTraceImpedanceCount(); index++)
        {
            var stale = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceByIndex(native, index);
            if (stale is not null)
                stale.SetState_IsEnabled(false);
        }
        var appliedTraces = new List<object>();
        foreach (var signal in electricalLayers.Where(item => signalNames.Contains(item.name, StringComparer.OrdinalIgnoreCase)))
        {
            var references = electricalLayers.Where(item => referenceNames.Contains(item.name, StringComparer.OrdinalIgnoreCase) && item.name != signal.name).ToArray();
            if (references.Length == 0)
                throw new ApiException(400, "IMPEDANCE_REFERENCE_LAYER_NOT_FOUND", $"No requested reference layer exists for {signal.name}.");
            var upper = references.Where(item => item.order < signal.order).OrderByDescending(item => item.order).FirstOrDefault();
            var lower = references.Where(item => item.order > signal.order).OrderBy(item => item.order).FirstOrDefault();
            var trace = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceForLayer(native, substack, (PCB.V7_LayerBase)signal.id)
                ?? PCB.IPCB_ImpedanceProfileHelper.CreateTraceImpedance(native, substack, (PCB.V7_LayerBase)signal.id);
            if (trace is not null)
            {
                if (upper.id is not null)
                    PCB.IPCB_TraceImpedanceHelper.SetState_RefTopLayer(trace, (PCB.V7_LayerBase)upper.id);
                if (lower.id is not null)
                    PCB.IPCB_TraceImpedanceHelper.SetState_RefBottomLayer(trace, (PCB.V7_LayerBase)lower.id);
                if (upper.id is null)
                    PCB.IPCB_TraceImpedanceHelper.SetState_RefTopLayer(trace, (PCB.V7_LayerBase)lower.id!);
                if (lower.id is null)
                    PCB.IPCB_TraceImpedanceHelper.SetState_RefBottomLayer(trace, (PCB.V7_LayerBase)upper.id!);
                trace.SetState_IsEnabled(true);
                trace.SetState_IsTraceWidthLocked(true);
                trace.SetState_TraceWidth(width);
                trace.SetState_TraceMinWidth(width);
                trace.SetState_TraceMaxWidth(width);
                if (kind == "differential")
                {
                    trace.SetState_IsTraceGapLocked(true);
                    trace.SetState_DiffPairGap(gap);
                    trace.SetState_DiffPairMinGap(gap);
                    trace.SetState_DiffPairMaxGap(gap);
                }
                trace.SetState_CalculatedImpedance(target);
                trace.SetState_ImpedanceError(0);
                appliedTraces.Add(new
                {
                    layer_id = signal.id.GetID(),
                    ref_top_layer_id = (upper.id ?? lower.id!).GetID(),
                    ref_bottom_layer_id = (lower.id ?? upper.id!).GetID()
                });
            }
        }
        if (appliedTraces.Count == 0)
            throw new ApiException(422, "IMPEDANCE_TRACE_CREATE_FAILED", "No electrical layer accepted a trace impedance entry.");
        return new
        {
            name,
            kind,
            created,
            target_ohms = target,
            tolerance_percent = tolerance,
            coplanar,
            trace_width_internal = width,
            trace_width_mm = NativeUnits.CoordToMillimeters(width),
            trace_gap_internal = gap,
            trace_gap_mm = NativeUnits.CoordToMillimeters(gap),
            trace_count = appliedTraces.Count,
            traces = appliedTraces
        };
    }

    private static void ValidateImpedanceReadback(JsonElement requested, List<object> applied, object[] readback)
    {
        var actual = readback.Select(item => JsonSerializer.SerializeToElement(item)).ToArray();
        var expectedApplied = applied.Select(item => JsonSerializer.SerializeToElement(item)).ToArray();
        var requestItems = requested.EnumerateArray().ToArray();
        if (requestItems.Length != expectedApplied.Length)
            throw new ApiException(422, "IMPEDANCE_READBACK_MISMATCH", "Applied-profile accounting is inconsistent.");
        for (var index = 0; index < requestItems.Length; index++)
        {
            var expected = expectedApplied[index];
            var name = expected.GetProperty("name").GetString()!;
            var matches = actual.Where(item => string.Equals(item.GetProperty("name").GetString(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new ApiException(422, "IMPEDANCE_READBACK_MISMATCH", $"Expected exactly one persisted profile named {name}.", new
                {
                    name,
                    actual_count = matches.Length
                });
            var profile = matches[0];
            bool Near(string field) => Math.Abs(profile.GetProperty(field).GetDouble() - expected.GetProperty(field).GetDouble()) < 0.000001;
            if (!string.Equals(profile.GetProperty("kind").GetString(), expected.GetProperty("kind").GetString(), StringComparison.Ordinal) || !Near("target_ohms") || !Near("tolerance_percent") || profile.GetProperty("coplanar").GetBoolean() != expected.GetProperty("coplanar").GetBoolean())
                throw new ApiException(422, "IMPEDANCE_READBACK_MISMATCH", $"Profile properties did not persist for {name}.", new
                {
                    expected,
                    actual = profile
                });
            var enabled = profile.GetProperty("traces").EnumerateArray().Where(trace => trace.GetProperty("enabled").GetBoolean()).ToArray();
            var expectedCount = expected.GetProperty("trace_count").GetInt32();
            var width = expected.GetProperty("trace_width_internal").GetInt32();
            var gap = expected.GetProperty("trace_gap_internal").GetInt32();
            var expectedTraces = expected.GetProperty("traces").EnumerateArray().Select(trace => $"{trace.GetProperty("layer_id").GetInt32()}:{trace.GetProperty("ref_top_layer_id").GetInt32()}:{trace.GetProperty("ref_bottom_layer_id").GetInt32()}").OrderBy(value => value, StringComparer.Ordinal).ToArray();
            var actualTraces = enabled.Select(trace => $"{trace.GetProperty("layer_id").GetInt32()}:{trace.GetProperty("ref_top_layer_id").GetInt32()}:{trace.GetProperty("ref_bottom_layer_id").GetInt32()}").OrderBy(value => value, StringComparer.Ordinal).ToArray();
            if (enabled.Length != expectedCount || enabled.Any(trace => trace.GetProperty("trace_width_internal").GetInt32() != width || trace.GetProperty("trace_min_width_internal").GetInt32() != width || trace.GetProperty("trace_max_width_internal").GetInt32() != width) ||
               !expectedTraces.SequenceEqual(actualTraces, StringComparer.Ordinal) || expected.GetProperty("kind").GetString() == "differential" && enabled.Any(trace => trace.GetProperty("diff_pair_gap_internal").GetInt32() != gap || trace.GetProperty("diff_pair_min_gap_internal").GetInt32() != gap || trace.GetProperty("diff_pair_max_gap_internal").GetInt32() != gap))
                throw new ApiException(422, "IMPEDANCE_READBACK_MISMATCH", $"Enabled trace geometry did not persist for {name}.", new
                {
                    expected,
                    actual = profile
                });
        }
    }

    private static string[] RequiredStringArray(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", $"Profile field {name} must be a non-empty string array.");
        var result = new List<string>();
        var index = 0;
        foreach (var item in field.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", $"Profile field {name}[{index}] must be a string.");
            var text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text))
                result.Add(text);
            index++;
        }
        if (result.Count == 0)
            throw new ApiException(400, "INVALID_IMPEDANCE_PROFILE", $"Profile field {name} must be a non-empty string array.");
        if (result.Count != result.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new ApiException(400, "DUPLICATE_IMPEDANCE_LAYER", $"Profile field {name} contains duplicate layer names.");
        return [.. result];
    }

    private static long RequiredPositiveInteger(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var item) || item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out var result) || result <= 0)
            throw new ApiException(400, "INVALID_POSITIVE_INTEGER", $"{name} must be a positive integer nanometre value.");
        return result;
    }

    private static object[] InspectLayers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board);
        if (stack is null)
            throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "AD26 V7 layer stack is unavailable for inspection.");
        var layers = new List<object>();
        var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack);
        for (var index = 0; layer is not null; index++, layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var legacy = layer as PCB.IPCB_LayerObject;
            var electrical = layer as PCB.IPCB_ElectricalLayer;
            var dielectric = PCB.IPCB_LayerObject_V7Helper.Dielectric(layer);
            layers.Add(new
            {
                index,
                layer_id = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer),
                name = legacy?.GetState_LayerName(),
                copper_thickness_internal = electrical?.GetState_CopperThickness(),
                copper_thickness_mm = electrical is null ? null : (double?)NativeUnits.CoordToMillimeters(electrical.GetState_CopperThickness()),
                dielectric = dielectric is null ? null : new
                {
                    material = dielectric.GetState_DielectricMaterial(),
                    height_internal = dielectric.GetState_DielectricHeight(),
                    height_mm = NativeUnits.CoordToMillimeters(dielectric.GetState_DielectricHeight()),
                    dielectric_constant = dielectric.GetState_DielectricConstant(),
                    loss_tangent = dielectric.GetState_DielectricLossTangent(),
                    type = (int)PCB.IPCB_DielectricLayerHelper.GetState_DielectricType(dielectric)
                }
            });
        }
        return [.. layers];
    }

    private static RuleReadback[] InspectRules(PCB.IPCB_Board board)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board);
        if (iterator is null)
            throw new ApiException(422, "PCB_RULE_ITERATOR_UNAVAILABLE", "Could not create the board rule iterator.");
        var rules = new List<RuleReadback>();
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator);
                 primitive is not null;
                 primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                // A COM RCW can appear castable to unrelated PCB interfaces.
                // ObjectID is the authoritative discriminator.
                if (PCB.IPCB_PrimitiveHelper.GetState_ObjectID(primitive).ToString() != "eRuleObject")
                    continue;
                var rule = (PCB.IPCB_Rule)primitive;
                var impedance = TryInspectImpedance(rule);
                var differentialPair = TryInspectDifferentialPair(rule, board);
                rules.Add(new RuleReadback(
                    rule.GetState_Name(),
                    (int)PCB.IPCB_RuleHelper.GetState_RuleKind(rule),
                    rule.GetState_Scope1Expression(),
                    rule.GetState_Scope2Expression(),
                    rule.GetState_DRCEnabled(),
                    rule.Priority(),
                    impedance,
                    differentialPair));
            }
        }
        finally
        {
            var owned = iterator;
            PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned);
        }
        return [.. rules.OrderBy(item => item.name, StringComparer.OrdinalIgnoreCase)];
    }

    // Altium's COM callable wrapper can report a successful managed interface
    // pattern match for rule families that do not expose that interface in the
    // underlying native object. Guard each family read and treat E_NOINTERFACE
    // as "not this rule kind" rather than aborting the complete inspection.
    /// <summary>ROUTE-DSL1C-A: a DifferentialPairsRouting rule's width/gap (min/preferred/max) per signal layer and its max
    /// uncoupled length (PcbRuleActions.DifferentialProperties); null for every other rule kind.</summary>
    private static object? TryInspectDifferentialPair(PCB.IPCB_Rule rule, PCB.IPCB_Board board)
    {
        if (PCB.IPCB_RuleHelper.GetState_RuleKind(rule) != AltiumEnum.Value<PCB.TRuleKind>("eRule_DifferentialPairsRouting"))
            return null;
        try { return PcbRuleActions.DifferentialProperties((PCB.IPCB_DifferentialPairsRoutingRule)rule, PcbRuleActions.SignalLayerRows(board)); }
        catch (COMException) { return null; }
        catch (InvalidCastException) { return null; }
    }

    private static object? TryInspectImpedance(PCB.IPCB_Rule rule)
    {
        try
        {
            var width = (PCB.IPCB_MaxMinWidthConstraint)rule;
            return new
            {
                kind = "single-ended",
                impedance_driven = width.GetState_ImpedanceDriven(),
                min_ohms = width.GetState_MinImpedance(),
                favored_ohms = width.GetState_FavoredImpedance(),
                max_ohms = width.GetState_MaxImpedance()
            };
        }
        catch (COMException) { }
        catch (InvalidCastException) { }
        try
        {
            var differential = (PCB.IPCB_DifferentialPairsRoutingRule)rule;
            return new
            {
                kind = "differential",
                impedance_driven = differential.GetState_ImpedanceDriven(),
                min_ohms = differential.GetState_MinImpedance(),
                favored_ohms = differential.GetState_FavoredImpedance(),
                max_ohms = differential.GetState_MaxImpedance()
            };
        }
        catch (COMException) { return null; }
        catch (InvalidCastException) { return null; }
    }

    private sealed record RuleReadback(string name, int rule_kind, string scope1, string scope2, bool enabled, int priority, object? impedance, object? differential_pair = null);
    private sealed record BoardOutlineReadback(object[] tracks, object[] arcs, int track_count, int arc_count, string outline_hash);
    private sealed record OutlineExtentsReadback(bool HasValue, long MinX, long MinY, long MaxX, long MaxY, long Width, long Height);
    private sealed record OutlineDimensionsReadback(long width_internal, long height_internal, double width_mm, double height_mm);
    private sealed record ContentBoundsReadback(int ObjectCount, Dictionary<string, int> ObjectTypeCounts, object[] ObjectSamples, long X1, long Y1, long X2, long Y2);
    private sealed record PhysicalPlausibilityReadback(bool plausible, string[] warnings);
    private sealed record Snapshot(string path, string board_file_name, object[] layers, RuleReadback[] rules, BoardOutlineReadback board_outline, OutlineDimensionsReadback board_dimensions, object board_content_bounds, object[] impedance_profiles, RuleReadback[] impedance_rule_constraints, PhysicalPlausibilityReadback physical_plausibility, string native_state_hash, string authority)
    {
        /// <summary>classic | constraint_manager (IPCB_BoardEx.GetState_UseConstraintManager); outside native_state_hash.</summary>
        public string? rule_system { get; init; }
        /// <summary>Board outline in AD26's native segment order, in the pcb.board_shape.apply segments_nm form; outside native_state_hash.</summary>
        public object[]? board_outline_segments_nm { get; init; }
        /// <summary>Outline warnings (self-touching vertex, chord self-intersection); outside native_state_hash.</summary>
        public object[]? board_outline_warnings { get; init; }
    }
}

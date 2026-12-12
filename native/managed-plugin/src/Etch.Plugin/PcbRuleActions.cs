using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;

namespace Etch.Plugin;

internal static class PcbRuleActions
{
    internal static readonly Dictionary<string, PCB.TRuleKind> Kinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_Clearance"),
        ["parallel-segment"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_ParallelSegment"),
        ["width"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinWidth"),
        ["differential-pairs-routing"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_DifferentialPairsRouting"),
        ["max-min-length"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinLength"),
        ["matched-lengths"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MatchedLengths"),
        ["daisy-chain-stub-length"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_DaisyChainStubLength"),
        ["polygon-connect"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_PolygonConnectStyle"),
        ["short-circuit"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_ShortCircuit"),
        ["vias-under-smd"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_ViasUnderSMD"),
        ["un-routed-net"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_BrokenNets"),
        ["component-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_ComponentClearance"),
        ["max-min-impedance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinImpedance"),
        ["max-min-hole-size"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHoleSize"),
        ["testpoint-style"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_TestPointStyle"),
        ["assembly-testpoint-style"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_AssyTestPointStyle"),
        ["testpoint-usage"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_TestPointUsage"),
        ["assembly-testpoint-usage"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_AssyTestPointUsage"),
        ["smd-to-corner"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_SMDToCorner"),
        ["smd-to-plane"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_SMDToPlane"),
        ["max-min-height"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MaxMinHeight"),
        ["minimum-solder-mask-sliver"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumSolderMaskSliver"),
        ["silk-to-solder-mask-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSolderMaskClearance"),
        ["silk-to-silk-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_SilkToSilkClearance"),
        // Manufacturing (DFM) rules with public typed setters (IPCB_MinimumAnnularRing, IPCB_HoleToHoleClearanceRule,
        // IPCB_CheckNetAntennaeRule, IPCB_AcuteAngle).
        ["minimum-annular-ring"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_MinimumAnnularRing"),
        ["hole-to-hole-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_HoleToHoleClearance"),
        ["net-antennae"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_NetAntennae"),
        ["acute-angle"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_AcuteAngle"),
        // B14: Board Outline Clearance. PCB.IPCB_BoardOutlineClearanceConstraint has a getter only; the typed
        // RT_PCB constraint of the same shipped interop (Altium.Edp.Interfaces, as component-clearance and
        // back-drilling) carries SetState_Gap.
        ["board-outline-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_BoardOutlineClearance"),
        // Via and plane rules (IPCB_RoutingViaStyleRule, IPCB_PowerPlaneConnectStyleRule, IPCB_PowerPlaneClearanceRule).
        ["routing-via-style"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_RoutingViaStyle"),
        ["plane-connect"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_PowerPlaneConnectStyle"),
        ["plane-clearance"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_PowerPlaneClearance"),
        // Back drilling (IPCB_BackDrillingRule): pairs with a backdrill via type (pcb.via_types / pcb.drill_pairs).
        ["back-drilling"] = AltiumEnum.Value<PCB.TRuleKind>("eRule_BackDrilling"),
    };

    internal static string? KindName(PCB.TRuleKind kind) => Kinds.FirstOrDefault(pair => pair.Value == kind).Key;

    /// <summary>
    /// Rules in exactly the shape pcb.rules.apply takes, plus the rules of kinds it cannot write
    /// (reported by name so a board-setup file never silently drops them).
    /// </summary>
    internal static (object[] Managed, object[] Unmanaged) Specs(PCB.IPCB_Board board)
    {
        var managed = new List<object>();
        var unmanaged = new List<object>();
        foreach (var rule in Rules(board).OrderBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase))
        {
            var nativeKind = PCB.IPCB_RuleHelper.GetState_RuleKind(rule);
            var kind = KindName(nativeKind);
            if (kind is null)
            {
                unmanaged.Add(new { name = rule.GetState_Name(), native_kind = (int)nativeKind, scope1 = Etch.ProviderData.PcbRuleScopeCore.PullText(rule.GetState_Scope1Expression()), scope2 = Etch.ProviderData.PcbRuleScopeCore.PullText(rule.GetState_Scope2Expression()) });
                continue;
            }
            var all = JsonSerializer.SerializeToElement(Properties(rule, board), JsonOptions.Default);
            var properties = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var field in PropertyFields(kind))
                if (all.TryGetProperty(field, out var value))
                    properties[field] = value.Clone();
            // BATCH-FIX4: a Width rule's layers that differ from the first signal layer (the top-level values), in
            // the apply input form, so export -> apply round-trips per-layer widths.
            if (kind == "width" && WidthLayerSpecs(rule, board) is { Length: > 0 } widthLayers)
                properties["layers"] = JsonSerializer.SerializeToElement(widthLayers, JsonOptions.Default);
            managed.Add(new
            {
                name = rule.GetState_Name(),
                kind,
                // B24: region coordinates carry an explicit mil suffix, so the pulled text applies back unchanged.
                scope1 = Etch.ProviderData.PcbRuleScopeCore.PullText(rule.GetState_Scope1Expression()),
                scope2 = Etch.ProviderData.PcbRuleScopeCore.PullText(rule.GetState_Scope2Expression()),
                enabled = rule.GetState_DRCEnabled(),
                comment = rule.GetState_Comment() ?? "",
                // RULE-PRIORITY1: priority is part of the rule (a scoped rule must outrank the board-wide one).
                priority = rule.Priority(),
                properties
            });
        }
        return ([.. managed], [.. unmanaged]);
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.rules.apply params", "path", "expected_sha256", "rules", "allow_replace", "remove", "batch_check");
        var path = RequirePath(parameters);
        var expected = RequiredString(parameters, "expected_sha256");
        var input = Hash(path);
        if (!Etch.ProviderData.FileSha256.Matches(expected, input))
            throw new ApiException(409, "NATIVE_STATE_STALE", path, new
            {
                expected,
                actual = input
            });
        var remove = parameters.TryGetProperty("remove", out var removeValues) && removeValues.ValueKind == JsonValueKind.Array
            ? removeValues.EnumerateArray().Select(value => value.GetString() ?? "").ToArray()
            : [];
        var specs = parameters.TryGetProperty("rules", out var values) && values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().ToArray() : [];
        // batch_check: rule kinds that must be in the board's batch DRC set (Design Rule Checker "Batch" column). Add-only:
        // kinds already checked stay, nothing is removed. Persisted in the PcbDoc and read back after save/reopen.
        var batchCheck = parameters.TryGetProperty("batch_check", out var batchValues) && batchValues.ValueKind == JsonValueKind.Array
            ? batchValues.EnumerateArray().Select(value => value.GetString() ?? "").ToArray()
            : [];
        // RULESKIND1: every kind (rules[].kind, batch_check[]) is mapped once to its canonical spelling, so the
        // case-sensitive property tables below never see "Clearance"; an unknown kind lists the valid kinds.
        var kindNormalized = new List<object>();
        specs = specs.Select((spec, index) => NormalizeKind(spec, $"rules[{index}].kind", kindNormalized)).ToArray();
        batchCheck = batchCheck.Select((kindName, index) => CanonicalKindRecorded(kindName, $"batch_check[{index}]", kindNormalized)).ToArray();
        if (specs.Length == 0 && remove.Length == 0 && batchCheck.Length == 0)
            throw new ApiException(400, "RULES_REQUIRED", "rules, remove or batch_check must be non-empty.");
        var names = specs.Select(value => RequiredString(value, "name")).ToArray();
        if (names.Concat(remove).Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length + remove.Length)
            throw new ApiException(400, "DUPLICATE_RULE_NAME", "Rule names must be unique, and a removed rule cannot also be written.");
        foreach (var spec in specs)
            _ = WantedPriority(spec);
        foreach (var spec in specs.Where(value => JsonFields.String(value, "kind") == "component-clearance"))
            RequireCollisionMode(spec.TryGetProperty("properties", out var properties) ? properties : default, RequiredString(spec, "name"));
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PriorDocumentState.Capture(client, path);   // CLOSEAUDIT1: a rollback reopens/re-shows an operator-open board
        var document = IClientHelper.GetDocumentByPath(client, path);
        if (document is not null && document.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        document ??= IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        // QFAULT2B: focus + fresh board + expression-manager probe before the scope check and any write.
        using var focus = PcbBoardLookup.ScopeFocus.Begin(client, path, "pcb.rules.apply");
        var board = focus.Board;
        PcbRuleSystem.RequireClassic(board, "pcb.rules.apply", path);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var existing = Rules(board).ToDictionary(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase);
        var replace = JsonFields.Bool(parameters, "allow_replace", false);
        foreach (var name in remove)
            if (!existing.ContainsKey(name))
                throw new ApiException(404, "RULE_NOT_FOUND", name);
        // B17: every scope is normalized (unit-suffixed literals -> bare numbers in the board unit) and validated
        // natively before the backup; AD26 would store an invalid scope and raise a modal box on close/reopen.
        var prepared = specs.Select(spec => PrepareScopes(board, spec)).ToArray();
        // RULES-LAYERWIDTH: per-layer Width entries are parsed and their layers resolved before the backup.
        var layerWidths = specs.Select(spec => PrepareLayerWidths(board, spec)).ToArray();
        var expectedLayers = new Dictionary<string, Dictionary<int, (long Min, long Preferred, long Max)>>(StringComparer.OrdinalIgnoreCase);
        // ROUTE-DSL1C-B3 (ruling 02:38): a re-apply whose every rule already exists with the same kind and already
        // matches the spec by the readback criterion (Matches) writes nothing: no update, no save, status noop.
        // Removals, batch_check and per-layer widths always take the write path.
        if (replace && specs.Length > 0 && remove.Length == 0 && batchCheck.Length == 0 && layerWidths.All(value => value.Length == 0)
            && Enumerable.Range(0, specs.Length).All(index =>
                existing.TryGetValue(names[index], out var current)
                && Kinds.TryGetValue(RequiredString(specs[index], "kind"), out var wanted)
                && PCB.IPCB_RuleHelper.GetState_RuleKind(current) == wanted
                && Matches(prepared[index].Spec, current, board)))
            return new
            {
                status = "noop",
                path,
                recovered = focus?.Recovered ?? false,
                recovery = focus?.Recovery?.Kind,
                input_sha256 = input,
                output_sha256 = input,
                applied = names.Select(name => new { name, kind = RequiredString(specs[Array.IndexOf(names, name)], "kind"), mode = "noop" }).ToArray(),
                removed = remove,
                batch_added = Array.Empty<string>(),
                readback = names.Select(name => Detail(existing[name], board)).ToArray(),
                kind_normalized = kindNormalized,
                authority = "Rules already match the spec (readback criterion); nothing written or saved"
            };
        var backup = Backup(path);
        var applied = new List<object>();
        int[] batchAdded = [];
        try
        {
            server.PreProcess();
            try
            {
                foreach (var name in remove)
                    board.RemovePCBObject(existing[name]);
                for (var index = 0; index < specs.Length; index++)
                {
                    var spec = prepared[index].Spec;
                    var name = RequiredString(spec, "name");
                    var kindName = RequiredString(spec, "kind");
                    if (!Kinds.TryGetValue(kindName, out var kind))
                        throw new ApiException(400, "RULE_KIND_UNSUPPORTED", kindName);
                    if (existing.TryGetValue(name, out var prior))
                    {
                        if (!replace)
                            throw new ApiException(409, "RULE_EXISTS", name);
                        if (PCB.IPCB_RuleHelper.GetState_RuleKind(prior) == kind)
                        {
                            // Edit in place: a re-created rule would jump to the top priority of its
                            // kind (AD26 has no rule priority setter) and silently reorder overrides.
                            prior.BeginModify();
                            try { Configure(prior, spec, kindName, board); }
                            finally { prior.EndModify(); }
                            if (layerWidths[index].Length > 0)
                                expectedLayers[name] = ExpectedLayerWidths(prior, board);
                            applied.Add(new
                            {
                                name,
                                kind = kindName,
                                mode = "updated-in-place",
                                scope = prepared[index].Echo
                            });
                            continue;
                        }
                        board.RemovePCBObject(prior);
                    }
                    var rule = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, kind) ?? throw new ApiException(422, "RULE_CREATE_FAILED", kindName);
                    Configure(rule, prepared[index].Spec, kindName, board);
                    if (layerWidths[index].Length > 0)
                        expectedLayers[name] = ExpectedLayerWidths(rule, board);
                    board.AddPCBObject(rule);
                    applied.Add(new
                    {
                        name,
                        kind = kindName,
                        scope = prepared[index].Echo
                    });
                }
                Reorder(board, specs);
                if (batchCheck.Length > 0)
                {
                    var options = PcbCollisionActions.Options(board);
                    var current = PcbCollisionActions.Census(options).batch_rule_kinds;
                    batchAdded = batchCheck.Select(name => (int)Kinds[name]).Distinct().Except(current).Order().ToArray();
                    if (batchAdded.Length > 0)
                    {
                        var kinds = new RT_PCB.TRuleSet(current.Concat(batchAdded).Distinct().Order().Select(kind => (RT_PCB.TRuleKind)kind).ToArray());
                        options.SetState_RuleSetToCheck(ref kinds);
                    }
                }
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, path);
            IClientHelper.OpenDocument(client, "PCB", path);
            var reopened = Rules(Board(path));
            var survivors = reopened.Where(value => remove.Contains(value.GetState_Name(), StringComparer.OrdinalIgnoreCase)).Select(value => value.GetState_Name()).ToArray();
            if (survivors.Length > 0)
                throw new ApiException(422, "RULE_READBACK_MISMATCH", "Removed rules are still present after save/reopen.", new
                {
                    survivors
                });
            var readbackRules = reopened.Where(value => names.Contains(value.GetState_Name(), StringComparer.OrdinalIgnoreCase)).ToArray();
            if (readbackRules.Length != names.Length)
                throw new ApiException(422, "RULE_READBACK_MISMATCH", "Not every rule survived save/reopen.", new
                {
                    expected = names.Length,
                    actual = readbackRules.Length
                });
            var readbackBoard = Board(path);
            var batchReadback = PcbCollisionActions.Census(PcbCollisionActions.Options(readbackBoard)).batch_rule_kinds;
            var batchMissing = batchCheck.Where(name => !batchReadback.Contains((int)Kinds[name])).ToArray();
            if (batchMissing.Length > 0)
                throw new ApiException(422, "RULE_READBACK_MISMATCH", "Batch DRC rule kinds did not survive save/reopen.", new
                {
                    batch_missing = batchMissing,
                    batch_rule_kinds = batchReadback
                });
            for (var index = 0; index < specs.Length; index++)
            {
                var actual = readbackRules.Single(value => value.GetState_Name().Equals(RequiredString(specs[index], "name"), StringComparison.OrdinalIgnoreCase));
                if (WantedPriority(specs[index]) is int wantedPriority && actual.Priority() != wantedPriority)
                    throw new ApiException(422, "RULE_PRIORITY_READBACK_MISMATCH", actual.GetState_Name(), new
                    {
                        expected = wantedPriority,
                        actual = (int)actual.Priority(),
                        stored_order = reopened.Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == PCB.IPCB_RuleHelper.GetState_RuleKind(actual))
                            .OrderBy(value => value.Priority()).Select(value => value.GetState_Name()).ToArray()
                    });
                if (!Matches(prepared[index].Spec, actual, readbackBoard))
                    throw new ApiException(422, "RULE_READBACK_MISMATCH", actual.GetState_Name(), new
                    {
                        actual = Detail(actual, readbackBoard)
                    });
            }
            // Every signal layer of a rule with named layers, read from the reopened board: the named layers carry the
            // requested values, the others the values they had (or the rule's scalars) before the save.
            var layerReadback = new List<object>();
            foreach (var (name, expectedWidths) in expectedLayers)
            {
                var actual = (PCB.IPCB_MaxMinWidthConstraint)readbackRules.Single(value => value.GetState_Name().Equals(name, StringComparison.OrdinalIgnoreCase));
                var actualWidths = ExpectedLayerWidths(actual, readbackBoard);
                if (!LayerWidthsMatch(expectedWidths, actualWidths, out var mismatched))
                    throw new ApiException(422, "RULE_READBACK_MISMATCH", $"{name}: per-layer width values did not survive save/reopen.", new { rule = name, layers = mismatched });
                layerReadback.Add(new
                {
                    name,
                    layers = SignalLayerRows(readbackBoard).Select(row => new { layer = row.Name, layer_id = row.LayerId, min_nm = actualWidths[row.LayerId].Min, preferred_nm = actualWidths[row.LayerId].Preferred, max_nm = actualWidths[row.LayerId].Max }).ToArray()
                });
            }
            var readback = readbackRules.Select(value => Detail(value, readbackBoard)).ToArray();
            return new
            {
                status = "applied",
                path,
                recovered = focus?.Recovered ?? false,
                recovery = focus?.Recovery?.Kind,
                backup,
                input_sha256 = input,
                output_sha256 = Hash(path),
                applied,
                removed = remove,
                batch_added = batchAdded.Select(kind => KindName((PCB.TRuleKind)kind) ?? kind.ToString()).ToArray(),
                batch_rule_kinds = batchReadback,
                readback,
                layer_widths = layerReadback,
                kind_normalized = kindNormalized,
                authority = "AD26 typed PCBRuleFactory, subtype setters, safe-save and close/reopen readback"
            };
        }
        catch (Exception error) { var reloaded = true; var rollbackVerified = true; /* CLOSEAUDIT6: ROLLBACKVERIFY pattern */ try { Close(client, path); File.Copy(backup, path, true); if (Hash(path) != input) throw new IOException("restored hash mismatch"); reloaded &= priorDoc.ReloadRestored(client); priorDoc.Settle(client); rollbackVerified &= priorDoc.RollbackVerified(client, reloaded); } catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Rule apply and rollback failed.", new { error = error.Message, rollback = rollback.Message }); } var api = error as ApiException; var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup); /* CLOSEAUDIT6D */ throw new ApiException(422, "PCB_RULES_APPLY_ROLLED_BACK", "Rule apply failed; original restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, error = error.Message, code = api?.Code, details = api?.Details }); }
    }

    /// <summary>A rule spec whose scope1/scope2 hold the stored (normalized, natively valid) text, and the reply echo
    /// {board_unit, scope1: {input, stored}, scope2: {input, stored}}.</summary>
    internal sealed record PreparedScopes(JsonElement Spec, object Echo);

    /// <summary>The board's display unit as the scope normalizer names it ("mm" or "mil").</summary>
    internal static string BoardUnit(PCB.IPCB_Board board) =>
        board.Internal_GetState_DisplayUnit() == (int)AltiumEnum.Value<PCB.TUnit>("eMetric") ? "mm" : "mil";

    /// <summary>B17FIX (H169/H170): normalize both scopes of <paramref name="spec"/> with PcbRuleScopeCore (unit-suffixed
    /// literals -> bare numbers in the board's display unit; a bare region length is refused), then check the stored
    /// text with the lexical precheck and AD26's non-modal IsExpressionValid (as pcb.query). Mutates nothing; every
    /// refusal is a 400 naming the rule, the field and the position. Shared by every PcbRuleActions.Configure site.</summary>
    internal static PreparedScopes PrepareScopes(PCB.IPCB_Board board, JsonElement spec)
    {
        var name = JsonFields.String(spec, "name") ?? "";
        var unit = BoardUnit(board);
        var raw = (RT_PCB.IPCB_Board)(object)board;
        // QFAULT2B: callers pass the board of PcbBoardLookup.ScopeFocus (target view current, fresh lookup, probed);
        // a native fault still names its step (rule_scope_manager / rule_scope_validate) instead of a bare COM error.
        var manager = Native("rule_scope_manager", () => ((RT_PCB.IPCB_BoardEx)(object)board).GetExpressionManager())
            ?? throw new ApiException(422, "PCB_EXPRESSION_MANAGER_UNAVAILABLE", name);
        T Native<T>(string step, Func<T> call)
        {
            try { return call(); }
            catch (Exception error) when (error is not ApiException) { throw PcbBoardLookup.NativeFailed("pcb.rule_scope", step, board.GetState_FileName() ?? "", error, new { rule = name }); }
        }
        var node = System.Text.Json.Nodes.JsonNode.Parse(spec.GetRawText())!.AsObject();
        var echo = new Dictionary<string, object> { ["board_unit"] = unit };
        var warnings = new List<object>();
        foreach (var field in new[] { "scope1", "scope2" })
        {
            var input = JsonFields.String(spec, field) ?? "All";
            var normalized = Etch.ProviderData.PcbRuleScopeCore.Normalize(input, unit);
            if (normalized.Failure is { } refused)
                throw new ApiException(400, refused.Code, refused.Message, new { rule = name, field, scope = input, position = refused.Position, token = refused.Token, board_unit = unit });
            var stored = normalized.Stored!;
            if (Etch.ProviderData.PcbQueryPrecheckCore.Check(stored) is { } lexical)
                throw new ApiException(400, "RULE_SCOPE_INVALID", lexical.Message, new { rule = name, field, scope = input, stored, line = 0, @char = lexical.Position, message = lexical.Message, reason = lexical.Reason });
            int line = 0, character = 0;
            string message = "";
            if (!Native("rule_scope_validate", () => manager.IsExpressionValid(stored, raw, out line, out character, out message)))
                throw new ApiException(400, "RULE_SCOPE_INVALID", $"AD26 rejects {field} of rule '{name}': {message}", new { rule = name, field, scope = input, stored, line, @char = character, message });
            node[field] = stored;
            echo[field] = new { input, stored, display = normalized.Display, rounding_nm = normalized.RoundingNm };
            // B22-GUARD: applied as asked, but flagged until a DRC count on a copy proves the scope (SCOPE-DRC).
            if (normalized.Warning is { } warning)
                warnings.Add(new { code = warning.Code, field, message = warning.Message });
        }
        if (warnings.Count > 0)
            echo["warnings"] = warnings;
        return new PreparedScopes(JsonSerializer.SerializeToElement(node, JsonOptions.Default), echo);
    }

    /// <summary>RULESKIND1: the canonical kind for any case spelling; unknown -> RULE_KIND_UNSUPPORTED listing the valid
    /// kinds; a case-only clash -> RULE_KIND_AMBIGUOUS naming both.</summary>
    internal static string CanonicalKind(string kindName, string field = "kind") =>
        JsonFields.Canonical(kindName, Kinds.Keys, field, "RULE_KIND_UNSUPPORTED", "RULE_KIND_AMBIGUOUS");
    private static string CanonicalKindRecorded(string kindName, string field, List<object> normalized)
    {
        var canonical = CanonicalKind(kindName, field);
        if (canonical != kindName)
            normalized.Add(new { field, requested = kindName, kind = canonical });
        return canonical;
    }
    /// <summary>The spec with its kind in canonical spelling (unchanged when already canonical or not a string).</summary>
    private static JsonElement NormalizeKind(JsonElement spec, string field, List<object> normalized)
    {
        if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("kind", out var value) || value.ValueKind != JsonValueKind.String)
            return spec;
        var requested = value.GetString() ?? "";
        var canonical = CanonicalKindRecorded(requested, field, normalized);
        if (canonical == requested)
            return spec;
        var node = System.Text.Json.Nodes.JsonNode.Parse(spec.GetRawText())!.AsObject();
        node["kind"] = canonical;
        return JsonSerializer.SerializeToElement(node);
    }
    internal static void Configure(PCB.IPCB_Rule rule, JsonElement spec, string kind, PCB.IPCB_Board board)
    {
        JsonFields.Only(spec, "rule", "name", "kind", "scope1", "scope2", "enabled", "comment", "priority", "properties");
        rule.SetState_Name(RequiredString(spec, "name"));
        rule.SetState_Scope1Expression(JsonFields.String(spec, "scope1") ?? "All");
        rule.SetState_Scope2Expression(JsonFields.String(spec, "scope2") ?? "All");
        rule.SetState_DRCEnabled(JsonFields.Bool(spec, "enabled", true));
        rule.SetState_Comment(JsonFields.String(spec, "comment") ?? "");
        var p = spec.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object ? props : JsonDocument.Parse("{}").RootElement;
        JsonFields.Only(p, $"{kind} rule properties", PropertyFields(kind));
        switch (kind)
        {
            case "width":
                var width = (PCB.IPCB_MaxMinWidthConstraint)rule;
                // Without properties.layers the three scalars are required and set every signal layer (as before).
                // With it, a given scalar still sets every layer first, an absent one leaves each layer's value; then
                // the named layers get their own values (RuleLayerWidthPlan, native per-layer setters).
                var named = PrepareLayerWidths(board, spec);
                foreach (var layer in SignalLayers(board))
                {
                    if (named.Length == 0 || p.TryGetProperty("min_nm", out _)) width.SetState_MinWidth(layer, Coord(p, "min_nm"));
                    if (named.Length == 0 || p.TryGetProperty("preferred_nm", out _)) width.SetState_FavoredWidth(layer, Coord(p, "preferred_nm"));
                    if (named.Length == 0 || p.TryGetProperty("max_nm", out _)) width.SetState_MaxWidth(layer, Coord(p, "max_nm"));
                }
                foreach (var (entry, target) in named)
                {
                    var layer = SignalLayerRows(board).Single(row => row.LayerId == target.LayerId).Layer;
                    var (min, preferred, max) = RuleLayerWidthPlan.Merge(entry, Nm(width.GetState_MinWidth(layer)), Nm(width.GetState_FavoredWidth(layer)), Nm(width.GetState_MaxWidth(layer)));
                    RuleLayerWidthPlan.CheckOrder(target.Name, min, preferred, max);
                    width.SetState_MinWidth(layer, NativeUnits.NanometersToCoord(min));
                    width.SetState_FavoredWidth(layer, NativeUnits.NanometersToCoord(preferred));
                    width.SetState_MaxWidth(layer, NativeUnits.NanometersToCoord(max));
                }
                width.SetState_ImpedanceDriven(Bool(p, "impedance_driven", false));
                if (p.TryGetProperty("preferred_ohm", out _))
                {
                    width.SetState_MinImpedance(Double(p, "min_ohm"));
                    width.SetState_FavoredImpedance(Double(p, "preferred_ohm"));
                    width.SetState_MaxImpedance(Double(p, "max_ohm"));
                }
                width.SetState_CheckConnectedCopper(Bool(p, "check_connected_copper", true));
                break;
            case "differential-pairs-routing":
                var differential = (PCB.IPCB_DifferentialPairsRoutingRule)rule;
                foreach (var layer in SignalLayers(board))
                {
                    differential.SetState_MinWidth(layer, Coord(p, "min_width_nm"));
                    differential.SetState_PreferedWidth(layer, Coord(p, "preferred_width_nm"));
                    differential.SetState_MaxWidth(layer, Coord(p, "max_width_nm"));
                    differential.SetState_MinGap(layer, Coord(p, "min_gap_nm"));
                    differential.SetState_PreferedGap(layer, Coord(p, "preferred_gap_nm"));
                    differential.SetState_MaxGap(layer, Coord(p, "max_gap_nm"));
                }
                differential.SetState_MaxUncoupledLength(Coord(p, "max_uncoupled_nm"));
                differential.SetState_ImpedanceDriven(Bool(p, "impedance_driven", false));
                break;
            case "clearance":
                ((PCB.IPCB_ClearanceConstraint)rule).SetState_Gap(Coord(p, "gap_nm"));
                break;
            case "parallel-segment":
                var parallel = (PCB.IPCB_ParallelSegmentConstraint)rule;
                parallel.SetState_Gap(Coord(p, "gap_nm"));
                parallel.SetState_Limit(Coord(p, "limit_nm"));
                break;
            case "max-min-length":
                var length = (PCB.IPCB_MaxMinLengthConstraint)rule;
                length.SetState_MinLimit(Coord(p, "min_nm"));
                length.SetState_MaxLimit(Coord(p, "max_nm"));
                break;
            // AD26.8.1 silently reset amplitude/gap/style on save; style is accepted by NAME and the
            // save/reopen readback (Matches) rolls back with RULE_READBACK_MISMATCH if it does not survive.
            case "matched-lengths":
                var matched = (PCB.IPCB_MatchedNetLengthsConstraint)rule;
                matched.SetState_Tolerance(NativeUnits.NanometersToCoord(MatchedLengthToleranceNm(p, JsonFields.LengthString(p, "tolerance"))));
                if (JsonFields.String(p, "style") is { } style)
                    PCB.IPCB_MatchedNetLengthsConstraintHelper.SetState_Style(matched, MatchedLengthStyle(style));
                break;
            case "daisy-chain-stub-length":
                ((PCB.IPCB_DaisyChainStubLengthConstraint)rule).SetState_Limit(Coord(p, "limit_nm"));
                break;
            case "short-circuit":
                ((PCB.IPCB_ShortCircuitConstraint)rule).SetState_Allowed(Bool(p, "allowed"));
                break;
            case "vias-under-smd":
                ((PCB.IPCB_ViasUnderSMDConstraint)rule).SetState_Allowed(Bool(p, "allowed"));
                break;
            case "polygon-connect":
                var polygon = (PCB.IPCB_PolygonConnectStyleRule)rule;
                polygon.SetState_ConnectStyle(Int(p, "connect_style", 0));
                polygon.SetState_ReliefConductorWidth(Coord(p, "relief_width_nm"));
                polygon.SetState_ReliefEntries(Int(p, "relief_entries", 4));
                polygon.SetState_PolygonReliefAngle(Int(p, "relief_angle", 0));
                polygon.SetState_ReliefAirGap(Coord(p, "air_gap_nm"));
                break;
            case "component-clearance":
                // C3 §3f: only the component-body mode is authorable (modes 0-2 are ignored by the
                // native setter and read back 3); the RT constraint carries the flags the legacy
                // wrapper lacks. Omitted flags default to false = exact 3D-body collision.
                RequireCollisionMode(p, RequiredString(spec, "name"));
                var component = (PCB.IPCB_ComponentClearanceConstraint)rule;
                var collision = (RT_PCB.IPCB_ComponentClearanceConstraint)(object)rule;
                component.SetState_Gap(Coord(p, "gap_nm"));
                component.SetState_VerticalGap(Coord(p, "vertical_gap_nm"));
                if (p.TryGetProperty("horizontal_gap_nm", out _))
                    collision.SetState_HorizontalGap(Coord(p, "horizontal_gap_nm"));
                collision.SetState_CollisionCheckMode(AltiumEnum.Value<RT_PCB.TComponentCollisionCheckMode>("eComponentBodyCheck"));
                collision.SetState_CheckComponentBoundary(Bool(p, "check_component_boundary", false));
                collision.SetState_DoNotCheckWithout3DBody(Bool(p, "do_not_check_without_3d_body", false));
                component.SetState_ShowDistances(Bool(p, "show_distances", false));
                break;
            case "max-min-impedance":
                var impedance = (PCB.IPCB_RuleMaxMinImpedance)rule;
                impedance.SetState_Minimum(Double(p, "minimum_ohm"));
                impedance.SetState_Maximum(Double(p, "maximum_ohm"));
                break;
            case "back-drilling":
                var backdrill = (RT_PCB.IPCB_BackDrillingRule)(object)rule;
                backdrill.SetState_UseTopLayer(Bool(p, "from_top", true));
                backdrill.SetState_UseBottomLayer(Bool(p, "from_bottom", false));
                backdrill.SetState_MaxStubLength(Coord(p, "max_stub_nm"));
                backdrill.SetState_BackDrillOverSize(Coord(p, "oversize_nm"));
                backdrill.SetState_BackDrillOverSizePositiveTolerance(p.TryGetProperty("oversize_plus_nm", out _) ? Coord(p, "oversize_plus_nm") : 0);
                backdrill.SetState_BackDrillOverSizeNegativeTolerance(p.TryGetProperty("oversize_minus_nm", out _) ? Coord(p, "oversize_minus_nm") : 0);
                break;
            case "max-min-hole-size":
                var hole = (PCB.IPCB_MaxMinHoleSizeConstraint)rule;
                hole.SetState_AbsoluteValues(true);
                hole.SetState_MinLimit(Coord(p, "min_nm"));
                hole.SetState_MaxLimit(Coord(p, "max_nm"));
                break;
            case "smd-to-corner":
                ((PCB.IPCB_SMDToCornerConstraint)rule).SetState_Distance(Coord(p, "distance_nm"));
                break;
            case "smd-to-plane":
                ((PCB.IPCB_SMDToPlaneConstraint)rule).SetState_Distance(Coord(p, "distance_nm"));
                break;
            case "max-min-height":
                var height = (PCB.IPCB_MaxMinHeightConstraint)rule;
                height.SetState_MinHeight(Coord(p, "min_nm"));
                height.SetState_MaxHeight(Coord(p, "max_nm"));
                height.SetState_PreferedHeight(Coord(p, "preferred_nm"));
                break;
            case "minimum-solder-mask-sliver":
                ((PCB.IPCB_MinimumSolderMaskSliverRule)rule).SetState_MinSolderMaskSliver(Coord(p, "min_sliver_nm"));
                break;
            case "silk-to-solder-mask-clearance":
                var silkMask = (PCB.IPCB_SilkToSolderMaskClearanceRule)rule;
                silkMask.SetState_SilkToMaskGap(Coord(p, "gap_nm"));
                if (p.TryGetProperty("clearance_to_exposed_copper", out _))
                    silkMask.SetState_IsClearanceToExposedCopper(JsonFields.Bool(p, "clearance_to_exposed_copper", false));
                break;
            case "silk-to-silk-clearance":
                ((PCB.IPCB_SilkToSilkClearanceRule)rule).SetState_SilkToSilkClearance(Coord(p, "gap_nm"));
                break;
            case "board-outline-clearance":
                ((RT_PCB.IPCB_BoardOutlineClearanceConstraint)(object)rule).SetState_Gap(Coord(p, "gap_nm"));
                break;
            case "minimum-annular-ring":
                ((PCB.IPCB_MinimumAnnularRing)rule).SetState_Minimum(Coord(p, "min_nm"));
                break;
            case "hole-to-hole-clearance":
                var holes = (PCB.IPCB_HoleToHoleClearanceRule)rule;
                holes.SetState_Gap(Coord(p, "gap_nm"));
                holes.SetState_AllowStackedMicroVias(Bool(p, "allow_stacked_micro_vias", false));
                break;
            case "net-antennae":
                ((PCB.IPCB_CheckNetAntennaeRule)rule).SetState_NetAntennaeTolerance(Coord(p, "tolerance_nm"));
                break;
            case "acute-angle":
                var acute = (PCB.IPCB_AcuteAngle)rule;
                acute.SetState_Minimum(AcuteDegrees(p));
                acute.SetState_CheckTracksOnly(Bool(p, "check_tracks_only", false));
                break;
            case "routing-via-style":
                var viaStyle = (PCB.IPCB_RoutingViaStyleRule)rule;
                viaStyle.SetState_MinWidth(Coord(p, "min_diameter_nm"));
                viaStyle.SetState_MaxWidth(Coord(p, "max_diameter_nm"));
                viaStyle.SetState_PreferedWidth(Coord(p, "preferred_diameter_nm"));
                viaStyle.SetState_MinHoleWidth(Coord(p, "min_hole_nm"));
                viaStyle.SetState_MaxHoleWidth(Coord(p, "max_hole_nm"));
                viaStyle.SetState_PreferedHoleWidth(Coord(p, "preferred_hole_nm"));
                PCB.IPCB_RoutingViaStyleRuleHelper.SetState_ViaStyle(viaStyle, (PCB.TRouteVia)ViaStyleValue(p));
                break;
            case "plane-connect":
                var planeConnect = (PCB.IPCB_PowerPlaneConnectStyleRule)rule;
                PCB.IPCB_PowerPlaneConnectStyleRuleHelper.SetState_PlaneConnectStyle(planeConnect, (PCB.TPlaneConnectStyle)PlaneConnectValue(p));
                planeConnect.SetState_ReliefExpansion(CoordOr(p, "expansion_nm", 508000));
                planeConnect.SetState_ReliefConductorWidth(CoordOr(p, "relief_width_nm", 254000));
                planeConnect.SetState_ReliefEntries(Int(p, "relief_entries", 4));
                planeConnect.SetState_ReliefAirGap(CoordOr(p, "air_gap_nm", 254000));
                break;
            case "plane-clearance":
                ((PCB.IPCB_PowerPlaneClearanceRule)rule).SetState_Clearance(Coord(p, "gap_nm"));
                break;
            case "testpoint-style":
            case "assembly-testpoint-style":
                var test = (PCB.IPCB_TestPointStyleRule)rule;
                test.SetState_TestpointUnderComponent(Bool(p, "under_components", false));
                test.SetState_MinSize(Coord(p, "min_size_nm"));
                test.SetState_MaxSize(Coord(p, "max_size_nm"));
                test.SetState_PreferedSize(Coord(p, "preferred_size_nm"));
                test.SetState_MinHoleSize(Coord(p, "min_hole_nm"));
                test.SetState_MaxHoleSize(Coord(p, "max_hole_nm"));
                test.SetState_PreferedHoleSize(Coord(p, "preferred_hole_nm"));
                test.SetState_UseGrid(Bool(p, "use_grid", false));
                test.SetState_TestpointGrid(Coord(p, "grid_nm"));
                test.SetState_GridTolerance(Coord(p, "grid_tolerance_nm"));
                test.SetState_MinSpacing(Coord(p, "min_spacing_nm"));
                test.SetState_CompBodyClearance(Coord(p, "component_clearance_nm"));
                if (kind == "testpoint-style")
                    test.SetState_BoardEdgeClearance(Coord(p, "board_edge_clearance_nm"));
                break;
            case "testpoint-usage":
            case "assembly-testpoint-usage":
                var usage = (PCB.IPCB_TestPointUsage)rule;
                usage.SetState_Valid(Int(p, "valid", 1));
                usage.SetState_AllowMultipleOnNet(Bool(p, "allow_multiple_on_net", false));
                break;
        }
    }
    private static RuleDetail Detail(PCB.IPCB_Rule value, PCB.IPCB_Board board) => new(value.GetState_Name(), (int)PCB.IPCB_RuleHelper.GetState_RuleKind(value), value.GetState_Scope1Expression(), value.GetState_Scope2Expression(), value.GetState_DRCEnabled(), value.GetState_Comment(), value.Priority(), Properties(value, board), value.GetState_DataSummaryString());
    internal static object Properties(PCB.IPCB_Rule value, PCB.IPCB_Board board) => AltiumEnum.NameOf(PCB.IPCB_RuleHelper.GetState_RuleKind(value)) switch
    {
        "eRule_MaxMinWidth" => (object)WidthProperties((PCB.IPCB_MaxMinWidthConstraint)value, SignalLayers(board)[0]),
        "eRule_DifferentialPairsRouting" => (object)DifferentialProperties((PCB.IPCB_DifferentialPairsRoutingRule)value, SignalLayerRows(board)),
        "eRule_Clearance" => (object)new { gap_nm = Nm(((PCB.IPCB_ClearanceConstraint)value).GetState_Gap()) },
        "eRule_ParallelSegment" => (object)new { gap_nm = Nm(((PCB.IPCB_ParallelSegmentConstraint)value).GetState_Gap()), limit_nm = Nm(((PCB.IPCB_ParallelSegmentConstraint)value).GetState_Limit()) },
        "eRule_MaxMinLength" => (object)new { min_nm = Nm(((PCB.IPCB_MaxMinLengthConstraint)value).GetState_MinLimit()), max_nm = Nm(((PCB.IPCB_MaxMinLengthConstraint)value).GetState_MaxLimit()) },
        "eRule_MatchedLengths" => (object)new { tolerance_nm = Nm(((PCB.IPCB_MatchedNetLengthsConstraint)value).GetState_Tolerance()), amplitude_nm = Nm(((PCB.IPCB_MatchedNetLengthsConstraint)value).GetState_Amplitude()), gap_nm = Nm(((PCB.IPCB_MatchedNetLengthsConstraint)value).GetState_Gap()), style = MatchedLengthStyleName(PCB.IPCB_MatchedNetLengthsConstraintHelper.GetState_Style((PCB.IPCB_MatchedNetLengthsConstraint)value)) },
        "eRule_DaisyChainStubLength" => (object)new { limit_nm = Nm(((PCB.IPCB_DaisyChainStubLengthConstraint)value).GetState_Limit()) },
        "eRule_ShortCircuit" => (object)new { allowed = ((PCB.IPCB_ShortCircuitConstraint)value).GetState_Allowed() },
        "eRule_ViasUnderSMD" => (object)new { allowed = ((PCB.IPCB_ViasUnderSMDConstraint)value).GetState_Allowed() },
        "eRule_RoutingViaStyle" => (object)new { min_diameter_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_MinWidth()), max_diameter_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_MaxWidth()), preferred_diameter_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_PreferedWidth()), min_hole_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_MinHoleWidth()), max_hole_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_MaxHoleWidth()), preferred_hole_nm = Nm(((PCB.IPCB_RoutingViaStyleRule)value).GetState_PreferedHoleWidth()), via_style = ViaStyleNames[(int)PCB.IPCB_RoutingViaStyleRuleHelper.GetState_ViaStyle((PCB.IPCB_RoutingViaStyleRule)value)] },
        "eRule_PowerPlaneConnectStyle" => (object)new { connect_style = PlaneConnectNames[(int)PCB.IPCB_PowerPlaneConnectStyleRuleHelper.GetState_PlaneConnectStyle((PCB.IPCB_PowerPlaneConnectStyleRule)value)], expansion_nm = Nm(((PCB.IPCB_PowerPlaneConnectStyleRule)value).GetState_ReliefExpansion()), relief_width_nm = Nm(((PCB.IPCB_PowerPlaneConnectStyleRule)value).GetState_ReliefConductorWidth_1()), relief_entries = ((PCB.IPCB_PowerPlaneConnectStyleRule)value).GetState_ReliefEntries_1(), air_gap_nm = Nm(((PCB.IPCB_PowerPlaneConnectStyleRule)value).GetState_ReliefAirGap_1()) },
        "eRule_PowerPlaneClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_PowerPlaneClearanceRule)value).GetState_Clearance()) },
        "eRule_PolygonConnectStyle" => (object)new { connect_style = (int)PCB.IPCB_PolygonConnectStyleRuleHelper.GetState_ConnectStyle((PCB.IPCB_PolygonConnectStyleRule)value), relief_width_nm = Nm(((PCB.IPCB_PolygonConnectStyleRule)value).GetState_ReliefConductorWidth()), relief_entries = ((PCB.IPCB_PolygonConnectStyleRule)value).GetState_ReliefEntries(), relief_angle = (int)PCB.IPCB_PolygonConnectStyleRuleHelper.GetState_PolygonReliefAngle((PCB.IPCB_PolygonConnectStyleRule)value), air_gap_nm = Nm(((PCB.IPCB_PolygonConnectStyleRule)value).GetState_ReliefAirGap()) },
        "eRule_ComponentClearance" => ComponentClearanceProperties(value),
        "eRule_MaxMinImpedance" => (object)new { minimum_ohm = ((PCB.IPCB_RuleMaxMinImpedance)value).GetState_Minimum(), maximum_ohm = ((PCB.IPCB_RuleMaxMinImpedance)value).GetState_Maximum() },
        "eRule_MaxMinHoleSize" => (object)new { min_nm = Nm(((PCB.IPCB_MaxMinHoleSizeConstraint)value).GetState_MinLimit()), max_nm = Nm(((PCB.IPCB_MaxMinHoleSizeConstraint)value).GetState_MaxLimit()) },
        "eRule_BackDrilling" => BackDrillProperties((RT_PCB.IPCB_BackDrillingRule)(object)value),
        "eRule_SMDToCorner" => (object)new { distance_nm = Nm(((PCB.IPCB_SMDToCornerConstraint)value).GetState_Distance()) },
        "eRule_SMDToPlane" => (object)new { distance_nm = Nm(((PCB.IPCB_SMDToPlaneConstraint)value).GetState_Distance()) },
        "eRule_SMDPADEntry" => (object)new { side = ((PCB.IPCB_SMDPADEntryConstraint)value).GetState_Can_Side(), corner = ((PCB.IPCB_SMDPADEntryConstraint)value).GetState_Can_Corner(),
            any_angle = ((PCB.IPCB_SMDPADEntryConstraint)value).GetState_Can_AnyAngle(), ignore_first_corner = ((PCB.IPCB_SMDPADEntryConstraint)value).GetState_Can_IgnoreFirstCorner() },
        "eRule_MinimumSolderMaskSliver" => (object)new { min_sliver_nm = Nm(((PCB.IPCB_MinimumSolderMaskSliverRule)value).GetState_MinSolderMaskSliver()) },
        "eRule_SilkToSolderMaskClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_SilkToSolderMaskClearanceRule)value).GetState_SilkToMaskGap()), clearance_to_exposed_copper = ((PCB.IPCB_SilkToSolderMaskClearanceRule)value).GetState_IsClearanceToExposedCopper() },
        "eRule_SilkToSilkClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_SilkToSilkClearanceRule)value).GetState_SilkToSilkClearance()) },
        "eRule_BoardOutlineClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_BoardOutlineClearanceConstraint)value).GetState_Gap()) },
        "eRule_MinimumAnnularRing" => (object)new { min_nm = Nm(((PCB.IPCB_MinimumAnnularRing)value).GetState_Minimum()) },
        "eRule_HoleToHoleClearance" => (object)new { gap_nm = Nm(((PCB.IPCB_HoleToHoleClearanceRule)value).GetState_Gap()), allow_stacked_micro_vias = ((PCB.IPCB_HoleToHoleClearanceRule)value).GetState_AllowStackedMicroVias() },
        "eRule_NetAntennae" => (object)new { tolerance_nm = Nm(((PCB.IPCB_CheckNetAntennaeRule)value).GetState_NetAntennaeTolerance()) },
        "eRule_AcuteAngle" => (object)new { min_angle_degrees = ((PCB.IPCB_AcuteAngle)value).GetState_Minimum(), check_tracks_only = ((PCB.IPCB_AcuteAngle)value).GetState_CheckTracksOnly() },
        "eRule_MaxMinHeight" => (object)new { min_nm = Nm(((PCB.IPCB_MaxMinHeightConstraint)value).GetState_MinHeight()), max_nm = Nm(((PCB.IPCB_MaxMinHeightConstraint)value).GetState_MaxHeight()), preferred_nm = Nm(((PCB.IPCB_MaxMinHeightConstraint)value).GetState_PreferedHeight()) },
        "eRule_TestPointStyle" or "eRule_AssyTestPointStyle" => TestPointProperties((PCB.IPCB_TestPointStyleRule)value),
        "eRule_TestPointUsage" or "eRule_AssyTestPointUsage" => TestPointUsageProperties((PCB.IPCB_TestPointUsage)value),
        _ => (object)new { }
    };
    private static object WidthProperties(PCB.IPCB_MaxMinWidthConstraint value, PCB.IV7_Layer layer) => new { min_nm = Nm(value.GetState_MinWidth(layer)), preferred_nm = Nm(value.GetState_FavoredWidth(layer)), max_nm = Nm(value.GetState_MaxWidth(layer)), impedance_driven = value.GetState_ImpedanceDriven(), min_ohm = value.GetState_MinImpedance(), preferred_ohm = value.GetState_FavoredImpedance(), max_ohm = value.GetState_MaxImpedance(), check_connected_copper = value.GetState_CheckConnectedCopper() };
    /// <summary>ROUTE-DSL1C-A: the DifferentialPairsRouting values per signal layer (native GetState_*(layer) getters), top to
    /// bottom in <c>layers</c>; the top-level width/gap fields are the first signal layer's (named in <c>layer</c>/<c>layer_id</c>).</summary>
    internal static object DifferentialProperties(PCB.IPCB_DifferentialPairsRoutingRule value, SignalLayerRow[] layers)
    {
        var rows = layers.Select(row => new
        {
            layer = row.Name, layer_id = row.LayerId,
            min_width_nm = Nm(value.GetState_MinWidth(row.Layer)), preferred_width_nm = Nm(value.GetState_PreferedWidth(row.Layer)), max_width_nm = Nm(value.GetState_MaxWidth(row.Layer)),
            min_gap_nm = Nm(value.GetState_MinGap(row.Layer)), preferred_gap_nm = Nm(value.GetState_PreferedGap(row.Layer)), max_gap_nm = Nm(value.GetState_MaxGap(row.Layer))
        }).ToArray();
        if (layers.Length == 0)
            throw new ApiException(422, "DIFF_PAIR_NO_SIGNAL_LAYERS", "Differential pair rule readback needs at least one signal layer; the board has none.");
        var first = rows[0];
        return new { layer = first.layer, layer_id = first.layer_id, min_width_nm = first.min_width_nm, preferred_width_nm = first.preferred_width_nm, max_width_nm = first.max_width_nm,
            min_gap_nm = first.min_gap_nm, preferred_gap_nm = first.preferred_gap_nm, max_gap_nm = first.max_gap_nm, max_uncoupled_nm = Nm(value.GetState_MaxUncoupledLength()),
            impedance_driven = value.GetState_ImpedanceDriven(), min_ohm = value.GetState_MinImpedance(), preferred_ohm = value.GetState_FavoredImpedance(), max_ohm = value.GetState_MaxImpedance(),
            layers = rows };
    }
    private static object BackDrillProperties(RT_PCB.IPCB_BackDrillingRule value) => new { from_top = value.GetState_UseTopLayer(), from_bottom = value.GetState_UseBottomLayer(), max_stub_nm = Nm(value.GetState_MaxStubLength()), oversize_nm = Nm(value.GetState_BackDrillOverSize()), oversize_plus_nm = Nm(value.GetState_BackDrillOverSizePositiveTolerance()), oversize_minus_nm = Nm(value.GetState_BackDrillOverSizeNegativeTolerance()) };
    private static object TestPointProperties(PCB.IPCB_TestPointStyleRule value) => new { under_components = value.GetState_TestpointUnderComponent(), min_size_nm = Nm(value.GetState_MinSize()), max_size_nm = Nm(value.GetState_MaxSize()), preferred_size_nm = Nm(value.GetState_PreferedSize()), min_hole_nm = Nm(value.GetState_MinHoleSize()), max_hole_nm = Nm(value.GetState_MaxHoleSize()), preferred_hole_nm = Nm(value.GetState_PreferedHoleSize()), use_grid = value.GetState_UseGrid(), grid_nm = Nm(value.GetState_TestpointGrid()), grid_tolerance_nm = Nm(value.GetState_GridTolerance()), min_spacing_nm = Nm(value.GetState_MinSpacing()), component_clearance_nm = Nm(value.GetState_CompBodyClearance()), board_edge_clearance_nm = Nm(value.GetState_BoardEdgeClearance()) };
    private static object ComponentClearanceProperties(PCB.IPCB_Rule value)
    {
        var rule = PcbCollisionActions.Describe(value);
        return new { gap_nm = rule.gap_nm, vertical_gap_nm = rule.vertical_gap_nm, horizontal_gap_nm = rule.horizontal_gap_nm, collision_mode = rule.collision_mode,
            check_component_boundary = rule.check_component_boundary, do_not_check_without_3d_body = rule.do_not_check_without_3d_body, show_distances = rule.show_distances };
    }
    /// <summary>C3 §3f: <c>collision_mode</c> is the name "component-body" or absent; integers
    /// (including 3) and other names fail before any native work.</summary>
    internal static void RequireCollisionMode(JsonElement properties, string rule)
    {
        if (properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("collision_mode", out var mode)
            && (mode.ValueKind != JsonValueKind.String || mode.GetString() != PcbCollisionActions.ComponentBodyMode))
            throw new ApiException(400, "RULE_COLLISION_MODE_UNSUPPORTED", "Component Clearance collision_mode must be \"component-body\"; AD26 ignores modes 0-2.",
                new { rule, collision_mode = mode.GetRawText(), supported = new[] { PcbCollisionActions.ComponentBodyMode } });
    }
    private static object TestPointUsageProperties(PCB.IPCB_TestPointUsage value) => new { valid = value.Internal_GetState_Valid(), allow_multiple_on_net = value.GetState_AllowMultipleOnNet() };
    private static bool Matches(JsonElement spec, PCB.IPCB_Rule actual, PCB.IPCB_Board board)
    {
        var kindName = RequiredString(spec, "kind");
        if (!Kinds.TryGetValue(kindName, out var kind) || PCB.IPCB_RuleHelper.GetState_RuleKind(actual) != kind)
            return false;
        if (actual.GetState_Name() != RequiredString(spec, "name") || actual.GetState_Scope1Expression() != (JsonFields.String(spec, "scope1") ?? "All") || actual.GetState_Scope2Expression() != (JsonFields.String(spec, "scope2") ?? "All") || actual.GetState_DRCEnabled() != JsonFields.Bool(spec, "enabled", true) || (actual.GetState_Comment() ?? "") != (JsonFields.String(spec, "comment") ?? ""))
            return false;
        if (WantedPriority(spec) is int priority && actual.Priority() != priority)
            return false;
        var expected = spec.TryGetProperty("properties", out var properties) ? properties : JsonDocument.Parse("{}").RootElement;
        var actualProperties = JsonSerializer.SerializeToElement(Properties(actual, board), JsonOptions.Default);
        foreach (var property in expected.EnumerateObject())
        {
            if (kindName == "width" && property.Name == "layers")
                continue;               // per-layer values: LayerWidthsMatch over every signal layer in Apply
            if (kindName == "matched-lengths" && property.Name == "tolerance")
            {
                // input form with units (H170): compared in nm against the readback tolerance_nm
                if (!actualProperties.TryGetProperty("tolerance_nm", out var toleranceNm) || !toleranceNm.TryGetInt64(out var gotNm)
                    || JsonFields.LengthString(expected, "tolerance") is not { } wantedLength || Math.Abs(wantedLength.Nm - gotNm) > 10)
                    return false;
                continue;
            }
            if (!actualProperties.TryGetProperty(property.Name, out var observed))
                return false;
            if (property.Value.ValueKind == JsonValueKind.Number)
            {
                if (property.Name.EndsWith("_nm", StringComparison.Ordinal))
                {
                    if (!property.Value.TryGetInt64(out var wanted) || !observed.TryGetInt64(out var got) || Math.Abs(wanted - got) > 10)
                        return false;
                }
                else if (!property.Value.TryGetDouble(out var wanted) || !observed.TryGetDouble(out var got) || Math.Abs(wanted - got) > 0.000001)
                    return false;
            }
            else if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (observed.ValueKind != property.Value.ValueKind)
                    return false;
            }
            else if (property.Value.GetRawText() != observed.GetRawText())
                return false;
        }
        return true;
    }
    internal static string[] PropertyFields(string kind) => kind switch
    {
        "width" => ["min_nm", "preferred_nm", "max_nm", "impedance_driven", "min_ohm", "preferred_ohm", "max_ohm", "check_connected_copper", "layers"],
        // AD26 resets the three legacy impedance scalars to 50 ohm on save.
        // Controlled impedance is authored by pcb.impedance.apply profiles.
        "differential-pairs-routing" => ["min_width_nm", "preferred_width_nm", "max_width_nm", "min_gap_nm", "preferred_gap_nm", "max_gap_nm", "max_uncoupled_nm", "impedance_driven"],
        "clearance" => ["gap_nm"],
        "parallel-segment" => ["gap_nm", "limit_nm"],
        "max-min-length" => ["min_nm", "max_nm"],
        "matched-lengths" => ["tolerance", "tolerance_nm", "style"],
        "daisy-chain-stub-length" => ["limit_nm"],
        "short-circuit" or "vias-under-smd" => ["allowed"],
        "polygon-connect" => ["connect_style", "relief_width_nm", "relief_entries", "relief_angle", "air_gap_nm"],
        "component-clearance" => ["gap_nm", "vertical_gap_nm", "horizontal_gap_nm", "collision_mode", "check_component_boundary", "do_not_check_without_3d_body", "show_distances"],
        "max-min-impedance" => ["minimum_ohm", "maximum_ohm"],
        "max-min-hole-size" => ["min_nm", "max_nm"],
        "back-drilling" => ["from_top", "from_bottom", "max_stub_nm", "oversize_nm", "oversize_plus_nm", "oversize_minus_nm"],
        "smd-to-corner" or "smd-to-plane" => ["distance_nm"],
        "max-min-height" => ["min_nm", "max_nm", "preferred_nm"],
        "minimum-solder-mask-sliver" => ["min_sliver_nm"],
        "silk-to-solder-mask-clearance" => ["gap_nm", "clearance_to_exposed_copper"],
        "silk-to-silk-clearance" => ["gap_nm"],
        "board-outline-clearance" => ["gap_nm"],
        "minimum-annular-ring" => ["min_nm"],
        "hole-to-hole-clearance" => ["gap_nm", "allow_stacked_micro_vias"],
        "net-antennae" => ["tolerance_nm"],
        "acute-angle" => ["min_angle_degrees", "check_tracks_only"],
        "routing-via-style" => ["min_diameter_nm", "max_diameter_nm", "preferred_diameter_nm", "min_hole_nm", "max_hole_nm", "preferred_hole_nm", "via_style"],
        "plane-connect" => ["connect_style", "expansion_nm", "relief_width_nm", "relief_entries", "air_gap_nm"],
        "plane-clearance" => ["gap_nm"],
        "testpoint-style" => ["under_components", "min_size_nm", "max_size_nm", "preferred_size_nm", "min_hole_nm", "max_hole_nm", "preferred_hole_nm", "use_grid", "grid_nm", "grid_tolerance_nm", "min_spacing_nm", "component_clearance_nm", "board_edge_clearance_nm"],
        "assembly-testpoint-style" => ["under_components", "min_size_nm", "max_size_nm", "preferred_size_nm", "min_hole_nm", "max_hole_nm", "preferred_hole_nm", "use_grid", "grid_nm", "grid_tolerance_nm", "min_spacing_nm", "component_clearance_nm"],
        "testpoint-usage" or "assembly-testpoint-usage" => ["valid", "allow_multiple_on_net"],
        _ => []
    };
    private static long Nm(int value) => NativeUnits.CoordToNanometers(value);
    /// <summary>Matched-lengths tolerance: exactly one of `tolerance` (unit string, H170) or `tolerance_nm`.</summary>
    private static long MatchedLengthToleranceNm(JsonElement p, LengthValue? withUnits)
    {
        var hasNm = p.TryGetProperty("tolerance_nm", out _);
        if (withUnits is null == !hasNm)
            throw new ApiException(400, "MATCHED_LENGTH_TOLERANCE_REQUIRED", "matched-lengths: give exactly one of tolerance (e.g. '5mm') or tolerance_nm.");
        return withUnits?.Nm ?? Long(p, "tolerance_nm");
    }
    /// <summary>Lengthener style names (etch) to native TLengthenerStyle members (resolved by name at run time).</summary>
    static (string Name, PCB.TLengthenerStyle Native)[] MatchedLengthStyles() =>
    [
        ("90", AltiumEnum.Value<PCB.TLengthenerStyle>("eLengthenerStyle_90")),
        ("45", AltiumEnum.Value<PCB.TLengthenerStyle>("eLengthenerStyle_45")),
        ("mitered-90", AltiumEnum.Value<PCB.TLengthenerStyle>("eLengthenerStyle_Mitered90")),
        ("round", AltiumEnum.Value<PCB.TLengthenerStyle>("eLengthenerStyle_Round")),
    ];
    internal static PCB.TLengthenerStyle MatchedLengthStyle(string name) =>
        MatchedLengthStyles().Where(s => s.Name == name).Select(s => (PCB.TLengthenerStyle?)s.Native).FirstOrDefault()
            ?? throw new ApiException(400, "MATCHED_LENGTH_STYLE_UNKNOWN", $"matched-lengths style '{name}' is unknown; use 90, 45, mitered-90 or round.");
    internal static string MatchedLengthStyleName(PCB.TLengthenerStyle style) =>
        MatchedLengthStyles().FirstOrDefault(s => s.Native.Equals(style)).Name ?? style.ToString();
    /// <summary>TRouteVia names in enum order (eViaThruHole 0 .. eViaNone 3).</summary>
    internal static readonly string[] ViaStyleNames = ["through-hole", "blind-buried-pair", "blind-buried-any", "none"];
    /// <summary>TPlaneConnectStyle names in enum order (eReliefConnectToPlane 0, eDirectConnectToPlane 1, eNoConnect 2).</summary>
    internal static readonly string[] PlaneConnectNames = ["relief", "direct", "none"];
    private static int ViaStyleValue(JsonElement p) => NamedValue(p, "via_style", ViaStyleNames, "through-hole");
    private static int PlaneConnectValue(JsonElement p) => NamedValue(p, "connect_style", PlaneConnectNames, "relief");
    private static int NamedValue(JsonElement p, string field, string[] names, string fallback)
    {
        var name = JsonFields.String(p, field) ?? fallback;
        var index = System.Array.IndexOf(names, name);
        return index >= 0 ? index : throw new ApiException(400, "RULE_VALUE_OUT_OF_RANGE", $"{field} must be one of: {string.Join(", ", names)}.", new { field, value = name });
    }
    /// <summary>Acute Angle minimum in degrees: Altium flags track corners sharper than this (acid traps); 0 &lt; a &lt; 180.</summary>
    private static double AcuteDegrees(JsonElement p)
    {
        var degrees = Double(p, "min_angle_degrees");
        return degrees > 0 && degrees < 180 ? degrees : throw new ApiException(400, "RULE_VALUE_OUT_OF_RANGE", "acute-angle min_angle_degrees must be between 0 and 180.", new { min_angle_degrees = degrees });
    }
    /// <summary>A signal layer of the stack: native V7 layer, native layer id, board name (stack order).</summary>
    internal sealed record SignalLayerRow(PCB.IV7_Layer Layer, int LayerId, string Name);
    /// <summary>The signal (copper) layers of the stack, top to bottom. The kind comes from the native layer id
    /// (RenderLayerResolver.StackKind: top, bottom, MidLayer1-30); a .NET type test such as IPCB_ElectricalLayer
    /// succeeds on every Altium layer object and would let planes and other layers through.</summary>
    internal static SignalLayerRow[] SignalLayerRows(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var top = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer");
        var bottom = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer");
        var mid1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1");
        var mid30 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30");
        var plane1 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1");
        var plane16 = (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
        var result = new List<SignalLayerRow>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var id = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            if (RenderLayerResolver.StackKind(id, top, bottom, mid1, mid30, plane1, plane16) == "signal" && layer is PCB.IPCB_LayerObject value)
                result.Add(new(PCB.IPCB_LayerObjectHelper.V7_LayerID(value), id, value.GetState_LayerName() ?? ""));
        }
        if (result.Count == 0)
            throw new ApiException(422, "SIGNAL_LAYERS_UNAVAILABLE", "");
        return [.. result];
    }

    /// <summary>The per-layer Width entries of a width spec, each resolved to a signal layer of the board: the board's
    /// layer name first, then TOPLAYER/BOTTOMLAYER/MIDLAYERn by native layer id (RenderLayerResolver.StackLayer).
    /// Empty for other kinds and for width specs without properties.layers.</summary>
    internal static RuleLayerWidthPlan.Resolved[] PrepareLayerWidths(PCB.IPCB_Board board, JsonElement spec)
    {
        if (JsonFields.String(spec, "kind") != "width" || !spec.TryGetProperty("properties", out var properties))
            return [];
        var entries = RuleLayerWidthPlan.Parse(properties);
        if (entries.Length == 0)
            return [];
        var (rows, top, bottom) = RoomActions.StackLayerRows(board);
        var signal = SignalLayerRows(board);
        var signalIds = signal.Select(row => row.LayerId).ToHashSet();
        return RuleLayerWidthPlan.Resolve(entries,
            requested => RenderLayerResolver.StackLayer(requested, rows, top, bottom) is { } row
                ? new RuleLayerWidthPlan.Target(row.LayerId, row.Name, signalIds.Contains(row.LayerId) ? "signal" : row.Kind == "signal" ? "other" : row.Kind)
                : null,
            requested => RenderLayerResolver.StackLayerNotFound(requested, rows),
            signal.Select(row => row.Name).ToArray());
    }

    /// <summary>BATCH-FIX4: the per-layer entries of a Width rule for the export, {layer, min, preferred, max} as
    /// "&lt;n&gt;nm" text (RuleLayerWidthPlan.EntryFields), one per signal layer whose values differ from the first signal
    /// layer's (those are the top-level min_nm/preferred_nm/max_nm). Empty when every layer is uniform.</summary>
    internal static object[] WidthLayerSpecs(PCB.IPCB_Rule rule, PCB.IPCB_Board board)
    {
        var width = (PCB.IPCB_MaxMinWidthConstraint)rule;
        var rows = SignalLayerRows(board);
        (long Min, long Preferred, long Max) Of(SignalLayerRow row) =>
            (Nm(width.GetState_MinWidth(row.Layer)), Nm(width.GetState_FavoredWidth(row.Layer)), Nm(width.GetState_MaxWidth(row.Layer)));
        var first = Of(rows[0]);
        return [.. rows.Skip(1).Select(row => (Row: row, Value: Of(row))).Where(pair => !RuleLayerWidthPlan.Same(first, pair.Value))
            .Select(pair => (object)new { layer = pair.Row.Name, min = $"{pair.Value.Min}nm", preferred = $"{pair.Value.Preferred}nm", max = $"{pair.Value.Max}nm" })];
    }

    /// <summary>Min/preferred/max (nm) of a Width rule on every signal layer, keyed by native layer id.</summary>
    internal static Dictionary<int, (long Min, long Preferred, long Max)> ExpectedLayerWidths(PCB.IPCB_Rule rule, PCB.IPCB_Board board)
    {
        var width = (PCB.IPCB_MaxMinWidthConstraint)rule;
        return SignalLayerRows(board).ToDictionary(row => row.LayerId, row => (Nm(width.GetState_MinWidth(row.Layer)), Nm(width.GetState_FavoredWidth(row.Layer)), Nm(width.GetState_MaxWidth(row.Layer))));
    }

    internal static bool LayerWidthsMatch(Dictionary<int, (long Min, long Preferred, long Max)> expected, Dictionary<int, (long Min, long Preferred, long Max)> actual, out object[] mismatched)
    {
        mismatched = expected.Where(pair => !actual.TryGetValue(pair.Key, out var got) || !RuleLayerWidthPlan.Same(pair.Value, got))
            .Select(pair => (object)new { layer_id = pair.Key, expected = new { min_nm = pair.Value.Min, preferred_nm = pair.Value.Preferred, max_nm = pair.Value.Max }, actual = actual.TryGetValue(pair.Key, out var got) ? new { min_nm = got.Min, preferred_nm = got.Preferred, max_nm = got.Max } : null })
            .ToArray();
        return mismatched.Length == 0 && actual.Count == expected.Count;
    }

    /// <summary>The native V7 signal layers of the stack, top to bottom (kind by layer id, see SignalLayerRows).</summary>
    internal static PCB.IV7_Layer[] SignalLayers(PCB.IPCB_Board board) => [.. SignalLayerRows(board).Select(row => row.Layer)];
    internal static PCB.IPCB_Rule[] Rules(PCB.IPCB_Board board) => Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eRuleObject")).Cast<PCB.IPCB_Rule>().ToArray();
    /// <summary>Filtered board iterators (one object kind) on by default; ETCH_FILTERED_ITERATORS=0 walks the whole
    /// board and filters afterwards (the comparison run for equal results).</summary>
    internal static readonly bool FilteredIterators = Environment.GetEnvironmentVariable("ETCH_FILTERED_ITERATORS") != "0";

    /// <summary>The board objects of one kind, in board iterator order: a board iterator
    /// filtered to that object set instead of a whole-board walk. The result is still checked by object id.</summary>
    internal static PCB.IPCB_Primitive[] ObjectsOfKind(PCB.IPCB_Board board, PCB.TObjectId id)
    {
        if (!FilteredIterators)
            return Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)id).ToArray();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board)!;
        var result = new List<PCB.IPCB_Primitive>();
        try
        {
            iterator.SetState_FilterAll();
            PCB.IPCB_AbstractIteratorHelper.AddFilter_ObjectSet(iterator, new PCB.TObjectSet(new[] { id }));
            for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                if (value.Internal_GetState_ObjectID() == (int)id)
                    result.Add(value);
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return [.. result];
    }

    internal static PCB.IPCB_Primitive[] Objects(PCB.IPCB_Board board)
        => BoardWalkCache.Walk(board);
    private static int Coord(JsonElement p, string name) => NativeUnits.NanometersToCoord(Long(p, name));
    /// <summary>Optional length: Altium's own default when the field is absent (plane-connect relief fields of a direct connect).</summary>
    private static int CoordOr(JsonElement p, string name, long fallbackNm) => NativeUnits.NanometersToCoord(p.TryGetProperty(name, out _) ? Long(p, name) : fallbackNm);
    private static long Long(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : throw new ApiException(400, "INTEGER_REQUIRED", name);
    private static int Int(JsonElement p, string name, int fallback) => p.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : fallback;
    private static double Double(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetDouble(out var n) ? n : throw new ApiException(400, "NUMBER_REQUIRED", name);
    private static bool Bool(JsonElement p, string name, bool fallback = false)
    {
        if (!p.TryGetProperty(name, out var value))
            return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ApiException(400, "BOOLEAN_REQUIRED", name)
        };
    }
    private static PCB.IPCB_Board Board(string path) => PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path); private static string RequirePath(JsonElement p)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(p, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        return path;
    }
    private static string RequiredString(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    internal static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    internal static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            ForegroundLease.CloseDocument(client, doc);   // RULESIMP3: this file re-shows operator documents (PriorDocumentState), so its closes go through the lease
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }

    /// <summary>The open state a document had before a job closed it for a save/reopen cycle. An action leaves every
    /// document it did not open as it found it: an operator-open document is open again at the end (shown again if it
    /// was shown); only a document the job opened is closed. Capture before anything in the job opens the path.
    /// RULESFOCUS1: the operator's focus is part of that state. FocusedPath is the document focused at job start (any
    /// document, not only Path); when the job changed it, Settle focuses it again through the lease.
    /// CLOSEAUDIT2: Kind is the Altium document kind Settle reopens it as (SCH, SCHLIB, PCB, PCBLIB, OUTPUTJOB, ...):
    /// an explicit kind wins, else the extension's kind; an unknown extension keeps the former "PCB".</summary>
    internal sealed record PriorDocumentState(string Path, bool WasOpen, bool WasShown, string? FocusedPath, string Kind)
    {
        internal static PriorDocumentState Capture(IClient client, string path, string? kind = null)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            return new(path, document is not null, document?.GetIsShown() ?? false, WorkspaceActions.FocusedDocumentPath(),
                kind ?? WorkspaceActions.KnownDocumentKind(path) ?? "PCB");
        }

        /// <summary>End of the job (success or after a restore): close what the job opened, reopen what the operator had
        /// open, then give the operator's focus back.</summary>
        internal void Settle(IClient client)
        {
            if (!WasOpen)
                Close(client, Path);
            else if (WasShown)
                _ = WorkspaceActions.OpenShownDocument(client, Kind, Path, hideOthers: false);
            else if (IClientHelper.GetDocumentByPath(client, Path) is null && IClientHelper.OpenDocument(client, Kind, Path) is null)
                throw new IOException("operator document did not reopen: " + Path);
            RestoreFocus(client);
        }

        /// <summary>DIRTYFIX1 (CLOSELIVE5, par8 gen 5: union d3cd0512/d5105089, snippet 0157059e): the server keeps a
        /// project SchDoc loaded after its client close, so copying the backup over the file restores the bytes but leaves
        /// the rolled-back content in memory, flagged modified (open and closed alike, and a later force close did not
        /// clear it). A rollback calls this after the restored hash matched and before Settle: an SCH document is reloaded
        /// from the restored file (WorkspaceActions.ReloadFromDisk). True = memory equals disk and not modified. Other
        /// kinds return true unchanged (not measured; CLOSELIVE6 census).
        /// DIRTYFIX2 (DIRTYFIXLIVE1, closed case of union/schematic.apply/snippet/block): a document the job opened is then
        /// closed here through the force_modified discard path (reload from the file, clear the flag, close) for the client
        /// copy and every modified copy the server modules still hold (WorkspaceActions.DiscardHeldDocument); Settle then
        /// finds it closed. False = that could not be proven.</summary>
        internal bool ReloadRestored(IClient client)
        {
            if (!Kind.Equals("SCH", StringComparison.OrdinalIgnoreCase))
                return true;
            if (!WorkspaceActions.ReloadFromDisk(client, Kind, Path))
                return false;
            if (WasOpen)
            {
                HeldRelease = new { action = Etch.ProviderData.LifecycleRecovery.HeldReleaseDecision(true, false, false, []) };
                return true;
            }
            // DIRTYFIX3: + reopen probe; DIRTYFIX4B: + project cycle (held_release)
            var discarded = WorkspaceActions.DiscardHeldDocument(client, Path, Trace, out var reopen, out var release);
            ReopenModified = reopen;
            HeldRelease = release;
            return discarded;
        }

        /// <summary>DIRTYFIX1/DIRTYFIX2: rollback_verified, read after Settle through the lifecycle probe's own walk
        /// (ServerModuleDocumentWalk.At: project-held copies included, not only the client lookup): the
        /// reload succeeded, no held copy at the path is modified, and the client open state is the operator's (open and
        /// clean when it was open, not open when the job opened it) -> LifecycleRecovery.RollbackVerified. Any read
        /// failure = false (never true on a reload return code alone).</summary>
        internal bool RollbackVerified(IClient client, bool reloaded)
        {
            try
            {
                var held = ServerModuleDocumentWalk.At(client, Path).Select(document => document.GetModified()).ToArray();
                var clientModified = IClientHelper.GetDocumentByPath(client, Path)?.GetModified();
                // DIRTYFIX3: a closed SchDoc also needs its reopen probe clean (null = never reopened = not proven).
                var reopen = Kind.Equals("SCH", StringComparison.OrdinalIgnoreCase) ? ReopenModified : false;
                return Etch.ProviderData.LifecycleRecovery.RollbackVerified(reloaded, WasOpen, clientModified, held, reopen);
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>DIRTYFIX3: the closed-case reopen probe result (null = not run) and the discard steps, for rollback_diag.</summary>
        internal bool? ReopenModified { get; private set; }
        internal List<string> Trace { get; } = new();

        /// <summary>DIRTYFIX4B: rollback_diag.held_release (action, and for a cycle the project and members; for a skip the
        /// modified documents and hint). "not-run" = the closed-case discard stopped before the release.</summary>
        internal object? HeldRelease { get; private set; }

        /// <summary>DIRTYFIX3 rollback_diag, read right before the reply: every copy the server modules hold at the path
        /// (module, key, modified, open = the client lists it), the client copy, the reopen probe and the discard trace,
        /// so a live run tells a copy the walk misses from a late re-dirty. Never throws.</summary>
        internal object RollbackDiag(IClient client)
        {
            try
            {
                var full = System.IO.Path.GetFullPath(Path);
                var visible = IClientHelper.GetDocumentByPath(client, Path);
                var copies = ServerModuleDocumentWalk.All(client)
                    .Where(row => row.Document.GetFileName() is { } name && ServerModuleDocumentWalk.IsFileBackedPath(name)
                        && string.Equals(System.IO.Path.GetFullPath(name), full, StringComparison.OrdinalIgnoreCase))
                    .Select(row => new { module = row.Server, key = System.IO.Path.GetFullPath(row.Document.GetFileName()!), modified = row.Document.GetModified(), open = visible is not null && ReferenceEquals(row.Document, visible) })
                    .ToArray();
                return new { kind = Kind, was_open = WasOpen, client = visible is null ? "absent" : visible.GetModified() ? "modified" : "clean", copies, reopen_modified = ReopenModified, held_release = HeldRelease ?? new { action = "not-run" }, trace = Trace.ToArray() };
            }
            catch (Exception error)
            {
                return new { error = error.Message, reopen_modified = ReopenModified, held_release = HeldRelease, trace = Trace.ToArray() };
            }
        }

        /// <summary>RULESFOCUS1 (RULESIMP2LIVE R5: board open in the background, a SchDoc focused -> focus None after the
        /// import). No focus at job start: no call. Focus unchanged (R4: the focused board is shown again): no call.
        /// Otherwise the operator's document, if still open, is shown through the lease (never a bare client call).</summary>
        private void RestoreFocus(IClient client)
        {
            if (string.IsNullOrWhiteSpace(FocusedPath))
                return;
            if (string.Equals(WorkspaceActions.FocusedDocumentPath(), FocusedPath, StringComparison.OrdinalIgnoreCase))
                return;
            if (IClientHelper.GetDocumentByPath(client, FocusedPath) is { } focused)
                ForegroundLease.ShowDocument(client, focused);
        }
    }

    private sealed record RuleDetail(string name, int kind, string scope1, string scope2, bool enabled, string comment, int priority, object properties, string summary);

    /// <summary>The requested priority of a rule spec (null = keep the stored order); 1 is the highest.</summary>
    private static int? WantedPriority(JsonElement spec)
    {
        if (!spec.TryGetProperty("priority", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var priority) && priority >= 1
            ? priority
            : throw new ApiException(400, "RULE_PRIORITY_INVALID", $"{RequiredString(spec, "name")}: priority must be an integer >= 1.");
    }

    /// <summary>RULE-PRIORITY1: AD26's managed IPCB_Rule has Priority() and no setter, and a rule added to the board
    /// lands at the top of its kind (Altium renumbers the others). For every kind with a requested priority the rules
    /// of that kind are removed and re-added (the same objects) in reverse planned order (PcbRulePriorityCore.Order);
    /// the stored order is compared per rule after save/reopen (RULE_PRIORITY_READBACK_MISMATCH).</summary>
    private static void Reorder(PCB.IPCB_Board board, JsonElement[] specs)
    {
        var groups = specs.Select(spec => (Name: RequiredString(spec, "name"), Kind: Kinds[RequiredString(spec, "kind")], Priority: WantedPriority(spec)))
            .Where(row => row.Priority is not null).GroupBy(row => row.Kind);
        foreach (var group in groups)
        {
            var ofKind = Rules(board).Where(rule => PCB.IPCB_RuleHelper.GetState_RuleKind(rule) == group.Key).OrderBy(rule => rule.Priority()).ToArray();
            var plan = Etch.ProviderData.PcbRulePriorityCore.Order(ofKind.Select(rule => rule.GetState_Name()).ToArray(),
                group.ToDictionary(row => row.Name, row => row.Priority!.Value, StringComparer.OrdinalIgnoreCase));
            if (plan.Failure is { } failure)
                throw new ApiException(400, failure.Code, failure.Message);
            var byName = ofKind.ToDictionary(rule => rule.GetState_Name(), StringComparer.OrdinalIgnoreCase);
            var order = plan.Order!.Select(name => byName[name]).ToArray();
            if (order.SequenceEqual(ofKind))
                continue;
            foreach (var rule in ofKind)
                board.RemovePCBObject(rule);
            foreach (var rule in order.Reverse())
                board.AddPCBObject(rule);
        }
    }
}

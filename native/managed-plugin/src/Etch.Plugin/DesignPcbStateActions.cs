using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// IR-v2 PcbDoc desired-state plan/apply.  Only explicitly promoted board-setup
/// resource families enter the serial Altium transaction; all other board
/// resources are guarded by exact no-unrelated-churn hashes.
/// </summary>
internal static class DesignPcbStateActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "design.pcb.plan params", "path", "desired_bundle_path", "observed_bundle_path",
            "plan_path", "approval_request_path", "approval_ledger_path", "migration_registry_fingerprint", "artifact_path",
            "state_path", "import_state");
        var input = Inputs(parameters);
        var candidateTarget = input.ApprovalLedgerPath is null && ServerConfig.IsCandidateOrDaily(input.Path);
        var (plan, request) = Build(input, candidateTarget: candidateTarget);
        DesignMerkle.WriteBomFree(input.PlanPath, plan, true);
        DesignMerkle.WriteBomFree(input.ApprovalRequestPath, request, true);
        return new
        {
            status = plan["blockers"]?.AsArray().Count == 0 ? "planned" : "blocked",
            path = input.Path,
            plan_path = input.PlanPath,
            approval_request_path = input.ApprovalRequestPath,
            plan_hash = plan["content_hash"]?.GetValue<string>(),
            request_hash = request["content_hash"]?.GetValue<string>(),
            summary = plan["summary"]?.DeepClone(),
            approval = candidateTarget ? "candidate-target" : "approval-ledger",
            state_path = input.StatePath,
            state = plan["state"]?.DeepClone(),
            altium_object_model_touched = false,
            authority = "shared .NET IR-v2 canonical planner with exact request-bound approval tuples"
        };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        using var profApply = Prof.Span("design_pcb.apply");
        JsonFields.Only(parameters, "design.pcb.apply params", "path", "desired_bundle_path", "observed_bundle_path",
            "plan_path", "approval_request_path", "approval_ledger_path", "migration_registry_fingerprint",
            "expected_plan_hash", "journal_path", "receipt_path", "approval_path", "attribution_ledger_path", "fault_after", "artifact_path",
            "state_path", "import_state");
        // REPOURFAULT1: the test-only fault points are a closed list. An unknown name used to be ignored silently, so the
        // apply went through and a "rollback" test proved nothing; it is refused here, before any journal or board write.
        // Inline (not a helper) so the action's generated error list carries the code.
        var requestedFault = JsonFields.String(parameters, "fault_after");
        if (requestedFault is not null && !FaultPoints.Contains(requestedFault, StringComparer.Ordinal))
            throw new ApiException(400, "PCB_APPLY_FAULT_INVALID", "fault_after accepts only " + string.Join(" or ", FaultPoints) + " (rollback canary).",
                new { fault_after = requestedFault, accepted = FaultPoints });
        // Self-test canary rule: an `etch upgrade check` job without an approval, on a board etch staged into its own canary
        // work dir (the host's grant names it; SelfTestCanaryCore), applies without the approval chain. Nowhere else.
        var selfTestCanary = !parameters.TryGetProperty("approval_path", out _)
            && parameters.TryGetProperty("path", out var canaryPath) && canaryPath.ValueKind == JsonValueKind.String
            && SelfTestCanaryCore.CurrentCovers(canaryPath.GetString()!);
        // Candidate-target rule (the sheet book's anchored test, ServerConfig.IsCandidateOrDaily): a board below
        // <work root>\canaries\ or below the daily work root, never below a release root, applies without the sealed
        // approval and attribution ledger when no approval is supplied; the receipt says approval=candidate-target.
        // A release-root target keeps the sealed approval unchanged.
        var input = Inputs(parameters);
        var candidateTarget = !selfTestCanary && !ApprovalAttributionActions.InComposite && !parameters.TryGetProperty("approval_path", out _) && ServerConfig.IsCandidateOrDaily(input.Path);
        if (!selfTestCanary && !candidateTarget && input.ApprovalLedgerPath is null)
            throw new ApiException(400, "APPROVAL_LEDGER_REQUIRED", "design.pcb.apply requires approval_ledger_path outside a candidate target.");
        var config = ServerConfig.Load();
        var journalPath = config.RequireAllowedPath(Required(parameters, "journal_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var expectedPlanHash = Required(parameters, "expected_plan_hash");
        RequireHash(expectedPlanHash, "expected_plan_hash");
        ApprovalAttributionActions.Preflight(parameters);
        var savedPlan = ApprovalInputGuard.Plan(() => SavedPlanInputs.DesignPcb(input.PlanPath));
        OutputFolders.Prepare(parameters, config, "journal_path", "receipt_path", "attribution_ledger_path", "artifact_path");
        using var stateLock = ProviderStateLock.Acquire(input.Path, "design.pcb.apply");

        var (freshPlan, request) = Build(input, candidateTarget: candidateTarget && input.ApprovalLedgerPath is null);
        if (!FileSha256.Matches(expectedPlanHash, freshPlan["content_hash"]?.GetValue<string>())
            || !FileSha256.Matches(expectedPlanHash, savedPlan["content_hash"]?.GetValue<string>())
            || !JsonNode.DeepEquals(savedPlan, freshPlan))
            throw new ApiException(409, "DESIGN_PLAN_STALE", "Saved, recomputed and expected plan identities must match exactly.",
                new
                {
                    expected = expectedPlanHash,
                    saved = savedPlan["content_hash"]?.GetValue<string>(),
                    fresh = freshPlan["content_hash"]?.GetValue<string>()
                });
        if ((freshPlan["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(409, "DESIGN_PLAN_BLOCKED", "The exact approved plan still contains blockers.", freshPlan["blockers"]?.DeepClone());
        // OWN-1: a board whose state-backed kinds still carry "etch:" markers and that has no state row for them is
        // planned with the markers imported in memory; apply writes nothing until the import is explicit (import_state).
        RefuseUnimportedState(freshPlan, input.StatePath);
        var attribution = selfTestCanary || candidateTarget ? null : ApprovalAttributionActions.Require(parameters, freshPlan);
        var operations = freshPlan["operations"]?.AsArray().OfType<JsonObject>().ToArray() ?? [];
        var stateImports = freshPlan["state"]?["imported_in_memory"]?.AsArray().Count ?? 0;
        if (operations.Length == 0 && stateImports == 0)
            return new
            {
                status = "no-op",
                path = input.Path,
                plan_hash = expectedPlanHash,
                converged = true,
                altium_object_model_touched = false
            };
        var unsupported = operations.Where(operation => operation["address"]?.GetValue<string>() is not string address
            || !(address == "pcb/layer-stack/physical" || address.StartsWith("pcb/rule/", StringComparison.Ordinal)
                || address.StartsWith("pcb/class/", StringComparison.Ordinal) || address.StartsWith("pcb/via-profile/", StringComparison.Ordinal)
                || address.StartsWith("pcb/impedance-profile/", StringComparison.Ordinal) || address.StartsWith("pcb/xsignal/", StringComparison.Ordinal)
                || address.StartsWith("pcb/differential-pair/", StringComparison.Ordinal)
                || address.StartsWith("pcb/room/", StringComparison.Ordinal) || address.StartsWith("pcb/component/", StringComparison.Ordinal)
                || address.StartsWith("pcb/polygon/", StringComparison.Ordinal)
                || address == "pcb/polygon-manager/main"
                || address.StartsWith("pcb/keepout/", StringComparison.Ordinal)
                || address.StartsWith("pcb/dimension/", StringComparison.Ordinal)
                || PcbFreePrimitiveState.IsAddress(address)
                || address == "pcb/document/main" || address.StartsWith("pcb/grid/", StringComparison.Ordinal)
                || address.StartsWith("pcb/guide/", StringComparison.Ordinal) || address.StartsWith("pcb/layer-set/", StringComparison.Ordinal)
                || address.StartsWith("pcb/route/", StringComparison.Ordinal))).ToArray();
        if (unsupported.Length != 0)
            throw new ApiException(409, "UNPROMOTED_DESIGN_OPERATION", "PcbDoc state apply accepts only promoted board-state resource families.", unsupported);

        var currentHash = QualifiedFileHash(input.Path);
        if (currentHash != freshPlan["native_sha256"]?.GetValue<string>())
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc changed after observation.", new
            {
                expected = freshPlan["native_sha256"]?.GetValue<string>(),
                actual = currentHash
            });
        // OWN-1: an adopt of a state-backed kind (or an explicit marker import) only writes ownership: the state file
        // gets the rows and the native document is never opened.
        if (ProjectStateCore.StateOnly(freshPlan))
        {
            var observedNow = Index(DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot));
            var adopted = ProjectStateCore.AfterApply(input.State, freshPlan, observedNow, Index(DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot)), observedNow, out var adoptedRekeyed);
            var adoptedHash = ProjectStateCore.Write(input.StatePath, adopted);
            var stateReceipt = new JsonObject
            {
                ["schema"] = "org.etch.design-apply-receipt",
                ["version"] = DesignMerkle.Version,
                ["status"] = "state-only",
                ["path"] = input.Path,
                ["plan_hash"] = expectedPlanHash,
                ["approval_request_hash"] = request["content_hash"]?.DeepClone(),
                ["native_sha256_before"] = currentHash,
                ["native_sha256_after"] = currentHash,
                ["state"] = StateInfo(input.StatePath, adopted, adoptedHash, adoptedRekeyed),
                ["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            if (attribution is not null)
                ApprovalAttributionActions.Attach(stateReceipt, attribution);
            else
                stateReceipt["approval"] = candidateTarget ? "candidate-target" : "self-test canary exemption";
            StampWrite(receiptPath, stateReceipt);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath, stateReceipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "state-only",
                path = input.Path,
                plan_hash = expectedPlanHash,
                converged = true,
                native_sha256 = currentHash,
                state = StateInfo(input.StatePath, adopted, adoptedHash),
                receipt_path = receiptPath,
                altium_object_model_touched = false
            };
        }
        RequireWritablePcbDoc(client, input.Path);
        var open = IClientHelper.GetDocumentByPath(client, input.Path);

        var desiredCollections = DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot);
        var desiredIndex = Index(desiredCollections);
        var observedCollections = DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot);
        var observedIndex = Index(observedCollections);
        var operationAddresses = operations.Select(operation => operation["address"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var affectedAddresses = operationAddresses.ToHashSet(StringComparer.Ordinal);
        if (operationAddresses.Contains("pcb/layer-stack/physical"))
        {
            // Altium regenerates its built-in signal/plane/all-layer sets when
            // the physical topology changes.  They remain observed-only, but
            // their deterministic refresh is causally related to this stack
            // operation and therefore belongs in the transaction retention set.
            foreach (var layerSet in desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "layer-set"))
                affectedAddresses.Add(layerSet["address"]!.GetValue<string>());
        }
        var documentResource = desiredIndex.GetValueOrDefault("pcb/document/main");
        var documentAffected = operationAddresses.Contains("pcb/document/main");
        if (documentAffected && documentResource is null)
            throw new ApiException(422, "PCB_DOCUMENT_DELETE_UNSUPPORTED", "pcb/document/main");
        var gridsAffected = operationAddresses.Any(address => address.StartsWith("pcb/grid/", StringComparison.Ordinal));
        var guidesAffected = operationAddresses.Any(address => address.StartsWith("pcb/guide/", StringComparison.Ordinal));
        var layerSetsAffected = operationAddresses.Any(address => address.StartsWith("pcb/layer-set/", StringComparison.Ordinal));
        var gridResources = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "grid" && resource["ownership"]?.GetValue<string>() == "managed").ToArray();
        var guideResources = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "guide" && resource["ownership"]?.GetValue<string>() == "managed").ToArray();
        var layerSetResources = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "layer-set" && resource["ownership"]?.GetValue<string>() == "managed").ToArray();
        // Every layer set the desired root still names, observed or managed: only a set missing from it is a delete.
        var desiredLayerSetNames = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "layer-set")
            .Select(resource => resource["spec"]?["name"]?.GetValue<string>() ?? "").Where(name => name.Length > 0).ToArray();
        var stackResource = desiredIndex.GetValueOrDefault("pcb/layer-stack/physical");
        var desiredLayers = stackResource?["spec"]?["layers"]?.AsArray().OfType<JsonObject>().ToArray();
        if (operationAddresses.Contains("pcb/layer-stack/physical") && desiredLayers is null)
            throw new ApiException(422, "LAYER_STACK_SPEC_INVALID", "Desired stack has no layers.");
        var netNames = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "net")
            .ToDictionary(resource => resource["address"]!.GetValue<string>(), resource => resource["spec"]?["net_name"]?.GetValue<string>() ?? "", StringComparer.Ordinal);
        if (desiredLayers is not null)
            ValidateDesiredLayers(desiredLayers, netNames);
        var classDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(address => address.StartsWith("pcb/class/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var classResources = operationAddresses.Where(address => address.StartsWith("pcb/class/", StringComparison.Ordinal) && desiredIndex.ContainsKey(address)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var ruleResources = operationAddresses.Where(address => address.StartsWith("pcb/rule/", StringComparison.Ordinal)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var viaResources = operationAddresses.Where(address => address.StartsWith("pcb/via-profile/", StringComparison.Ordinal)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var impedanceResources = operationAddresses.Where(address => address.StartsWith("pcb/impedance-profile/", StringComparison.Ordinal)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var differentialPairResources = operationAddresses.Where(address => address.StartsWith("pcb/differential-pair/", StringComparison.Ordinal)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var xsignalResources = operationAddresses.Where(address => address.StartsWith("pcb/xsignal/", StringComparison.Ordinal)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var roomDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(address => address.StartsWith("pcb/room/", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();
        var roomResources = operationAddresses.Where(address => address.StartsWith("pcb/room/", StringComparison.Ordinal) && desiredIndex.ContainsKey(address)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var componentResources = operationAddresses.Where(address => address.StartsWith("pcb/component/", StringComparison.Ordinal) && desiredIndex.ContainsKey(address)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var polygonDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(address => address.StartsWith("pcb/polygon/", StringComparison.Ordinal) && address != "pcb/polygon-manager/main").Order(StringComparer.Ordinal).ToArray();
        var polygonResources = operationAddresses.Where(address => address.StartsWith("pcb/polygon/", StringComparison.Ordinal) && address != "pcb/polygon-manager/main" && desiredIndex.ContainsKey(address)).Select(address => desiredIndex[address]).OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var polygonManagerAffected = operationAddresses.Contains("pcb/polygon-manager/main");
        var polygonManagerResource = desiredIndex.GetValueOrDefault("pcb/polygon-manager/main");
        if (polygonManagerAffected && polygonManagerResource is null)
            throw new ApiException(422, "POLYGON_MANAGER_DELETE_UNSUPPORTED", "pcb/polygon-manager/main");
        var keepoutsAffected = operationAddresses.Any(address => address.StartsWith("pcb/keepout/", StringComparison.Ordinal));
        var keepoutDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(address => address.StartsWith("pcb/keepout/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var keepoutResources = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "keepout" && resource["ownership"]?.GetValue<string>() == "managed")
            .OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        var dimensionsAffected = operationAddresses.Any(address => address.StartsWith("pcb/dimension/", StringComparison.Ordinal));
        var dimensionDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(address => address.StartsWith("pcb/dimension/", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var dimensionResources = desiredIndex.Values.Where(resource => resource["resource_type"]?.GetValue<string>() == "dimension" && resource["ownership"]?.GetValue<string>() == "managed")
            .OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        // Free text/fill/region (C04): only the planned managed ones are written (in place when they exist).
        var freePrimitivesAffected = operationAddresses.Any(PcbFreePrimitiveState.IsAddress);
        var freePrimitiveDeleteAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "delete")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(PcbFreePrimitiveState.IsAddress).ToHashSet(StringComparer.Ordinal);
        var freePrimitiveAdoptAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "adopt")
            .Select(operation => operation["address"]!.GetValue<string>()).Where(PcbFreePrimitiveState.IsAddress).ToHashSet(StringComparer.Ordinal);
        // Keepout and dimension adopts (C04-ADOPT) store ownership on the existing object: no remove + recreate.
        var keepoutDimensionAdoptAddresses = operations.Where(operation => operation["action"]?.GetValue<string>() == "adopt")
            .Select(operation => operation["address"]!.GetValue<string>())
            .Where(address => address.StartsWith("pcb/keepout/", StringComparison.Ordinal) || address.StartsWith("pcb/dimension/", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        var freePrimitiveResources = operationAddresses.Where(address => PcbFreePrimitiveState.IsAddress(address) && desiredIndex.ContainsKey(address))
            .Select(address => desiredIndex[address]).Where(resource => resource["ownership"]?.GetValue<string>() == "managed")
            .OrderBy(resource => resource["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        ValidateDifferentialPairs(differentialPairResources, desiredIndex);
        ValidateXSignals(xsignalResources, desiredIndex);
        ValidateClasses(classResources, desiredIndex);
        ValidateRooms(roomResources, desiredIndex);
        // H256 route writer: managed route operations carry their member delta (RouteWriterCore); they run after the
        // component moves in the same transaction, so a move and its dependent copper roll back together.
        var routeOperations = operations.Where(operation => operation["address"]?.GetValue<string>()?.StartsWith("pcb/route/", StringComparison.Ordinal) == true)
            .OrderBy(operation => operation["address"]!.GetValue<string>(), StringComparer.Ordinal).ToArray();
        foreach (var operation in routeOperations)
            if (operation["action"]?.GetValue<string>() != "update" || operation["route_delta"] is not JsonObject)
                throw new ApiException(409, "ROUTE_OPERATION_UNSUPPORTED", "A route applies only as an update with its member delta.", new
                {
                    address = operation["address"]?.GetValue<string>(), action = operation["action"]?.GetValue<string>()
                });
        // ROUTEW1G: refuse a member the writer cannot write before any mutation (the plan blocks the same members).
        foreach (var operation in routeOperations)
        {
            var routeAddress = operation["address"]!.GetValue<string>();
            var routeDelta = operation["route_delta"]!.AsObject();
            foreach (var member in (routeDelta["remove_members"] as JsonArray ?? []).Concat(routeDelta["add_members"] as JsonArray ?? []))
                if (RouteWriterCore.MemberProblem(member, RouteWriterCore.NetOf(routeAddress)) is string problem)
                    throw new ApiException(422, "ROUTE_MEMBER_INVALID", problem, new { address = routeAddress });
        }
        ValidateComponents(componentResources, observedIndex);
        ValidatePolygons(polygonResources, desiredIndex);
        if (polygonManagerAffected)
            ValidatePolygonManager(polygonManagerResource!, desiredIndex);
        if (keepoutsAffected)
            PcbKeepoutState.Validate(keepoutResources);
        if (dimensionsAffected)
            PcbDimensionState.Validate(dimensionResources);
        if (freePrimitivesAffected)
            PcbFreePrimitiveState.Validate(freePrimitiveResources);
        ValidateRules(ruleResources);

        var backup = journalPath + ".native.bak";
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);
        { File.Copy(input.Path, backup, true); Etch.ProviderData.RestartRollbackCore.Track(input.Path, backup); }
        var journal = new JsonObject
        {
            ["schema"] = "org.etch.design-transaction-journal",
            ["version"] = DesignMerkle.Version,
            ["status"] = "prepared",
            ["path"] = input.Path,
            ["plan_hash"] = expectedPlanHash,
            ["native_sha256_before"] = currentHash,
            ["backup_path"] = backup,
            ["started_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ["affected_addresses"] = new JsonArray(affectedAddresses.Order(StringComparer.Ordinal).Select(value => (JsonNode?)value).ToArray())
        };
        StampWrite(journalPath, journal);
        var stateBefore = File.Exists(input.StatePath) ? File.ReadAllBytes(input.StatePath) : null;
        var faultAfter = JsonFields.String(parameters, "fault_after");
        var setters = 0;
        var polygonRepourCount = 0;
        string[] reanalyzedNets = [];
        var reanalyzeGeometry = new List<JsonObject>();
        var movedComponentKeys = new HashSet<string>(StringComparer.Ordinal);
        // CHURN-1: the moved components' pads at their old and new positions (pad-net churn classification).
        var movedPads = new List<DesignChurnCore.PadArea>();
        // REPOURMOVE1: boxes of the copper the component and route writes moved, removed or created (the copper path's
        // overlap selection), and the pours repoured for them.
        var changedCopper = new List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)>();
        JsonArray repoured = [];
        // POURCONV5: the step running when the apply fails goes into the journal and the error.
        var trace = new Etch.ProviderData.ApplyStepTrace();
        currentTrace = trace;
        try
        {
            var document = open ?? IClientHelper.OpenDocument(client, "PCB", input.Path)
                ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", input.Path);
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            // QFAULT2B: with rule resources, focus + fresh board + expression-manager probe before the scope check
            // and the first native mutation (a stale handle refuses here, never mid-write).
            using var focus = ruleResources.Length > 0 ? PcbBoardLookup.ScopeFocus.Begin(client, input.Path, "design.pcb.apply") : null;
            var board = focus?.Board ?? PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, input.Path)
                ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", input.Path);
            if (ruleResources.Length > 0)
                PcbRuleSystem.RequireClassic(board, "design.pcb.apply", input.Path);
            // B17: scopes normalized to the board unit and validated natively before the first native mutation.
            var ruleScopes = ruleResources.Select(resource => resource["spec"]!.AsObject()).ToDictionary(
                spec => Required(spec, "name"),
                spec => PcbRuleActions.PrepareScopes(board, JsonSerializer.SerializeToElement(new JsonObject
                {
                    ["name"] = Required(spec, "name"),
                    ["scope1"] = Required(spec, "scope1"),
                    ["scope2"] = Required(spec, "scope2")
                }, JsonOptions.Default)).Spec,
                StringComparer.OrdinalIgnoreCase);
            journal["status"] = "mutating";
            StampWrite(journalPath, journal);
            TraceStep("transaction", null, "PCBServer.PreProcess");
            server.PreProcess();
            try
            {
                TraceStep("PcbDocumentResources.Apply", null, "PcbDocumentResources.Apply");
                PcbDocumentResources.Apply(board, server, documentResource ?? new JsonObject(), gridResources, guideResources, layerSetResources,
                    desiredLayerSetNames, documentAffected, gridsAffected, guidesAffected, layerSetsAffected, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyDifferentialPairs", null, "ApplyDifferentialPairs");
                ApplyDifferentialPairs(board, server, differentialPairResources, desiredIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyXSignals", null, "ApplyXSignals");
                ApplyXSignals(board, server, xsignalResources, desiredIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyComponents", null, "ApplyComponents");
                movedComponentKeys = ApplyComponents(board, componentResources, observedIndex, movedPads, changedCopper, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyRoutes", null, "ApplyRoutes");
                ApplyRoutes(board, server, routeOperations, desiredIndex, changedCopper, () => Fault(ref setters, faultAfter));
                TraceStep("DeleteRooms", null, "DeleteRooms");
                DeleteRooms(board, roomDeleteAddresses, observedIndex, () => Fault(ref setters, faultAfter));
                TraceStep("DeleteClasses", null, "DeleteClasses");
                DeleteClasses(board, classDeleteAddresses, observedIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyClasses", null, "ApplyClasses");
                ApplyClasses(board, server, classResources, desiredIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyRooms", null, "ApplyRooms");
                ApplyRooms(board, server, roomResources, desiredIndex, observedIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyRules", null, "ApplyRules");
                ApplyRules(board, server, ruleResources, ruleScopes, () => Fault(ref setters, faultAfter));
                if (operationAddresses.Contains("pcb/layer-stack/physical"))
                {
                    TraceStep("ApplyStackTopology", null, "ApplyStackTopology");
                    ApplyStackTopology(board, desiredLayers!, () => Fault(ref setters, faultAfter));
                    ConfigureStack(board, desiredLayers!, netNames, () => Fault(ref setters, faultAfter));
                }
                // Stack-dependent templates and profiles must be written only
                // after the final native layer topology exists.  In particular,
                // controlled-impedance profiles may reference a plane created by
                // this same transaction.
                ApplyViaProfiles(board, server, viaResources, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyImpedanceProfiles", null, "ApplyImpedanceProfiles");
                ApplyImpedanceProfiles(board, impedanceResources, () => Fault(ref setters, faultAfter));
                TraceStep("DeletePolygons", null, "DeletePolygons");
                DeletePolygons(board, polygonDeleteAddresses, observedIndex, () => Fault(ref setters, faultAfter));
                TraceStep("ApplyPolygons", null, "ApplyPolygons");
                ApplyPolygons(board, server, polygonResources, desiredIndex, observedIndex, () => Fault(ref setters, faultAfter));
                (Dictionary<string, PCB.IPCB_Polygon> Polygons, HashSet<string> Shelved)? polygonManagerState = null;
                if (polygonManagerAffected)
                    polygonManagerState = ApplyPolygonManager(board, polygonManagerResource!, desiredIndex, () => Fault(ref setters, faultAfter));
                if (polygonResources.Length != 0 || polygonDeleteAddresses.Length != 0 || polygonManagerAffected)
                {
                    TraceStep("repour", null, "IPCB_BoardEx2.RepourAllPolygons");
                using (Prof.Span("pcb.repour_all"))
                        ((RT_PCB.IPCB_BoardEx2)(object)board).RepourAllPolygons();
                    polygonRepourCount++;
                    Fault(ref setters, faultAfter);
                    if (polygonManagerState is not null)
                        FinalizePolygonShelving(polygonManagerState.Value.Polygons, polygonManagerState.Value.Shelved, () => Fault(ref setters, faultAfter));
                }
                if (keepoutsAffected)
                    PcbKeepoutState.Apply(board, server, keepoutResources, keepoutDeleteAddresses, observedIndex.Values, () => Fault(ref setters, faultAfter),
                        keepoutDimensionAdoptAddresses);
                if (dimensionsAffected)
                    PcbDimensionState.Apply(board, server, dimensionResources, dimensionDeleteAddresses, observedIndex.Values, () => Fault(ref setters, faultAfter),
                        keepoutDimensionAdoptAddresses);
                if (freePrimitivesAffected)
                    PcbFreePrimitiveState.Apply(board, server, freePrimitiveResources, freePrimitiveDeleteAddresses, observedIndex.Values, () => Fault(ref setters, faultAfter),
                        freePrimitiveAdoptAddresses);
                TraceStep("transaction", null, "PCBServer.PostProcess");
            }
            finally { server.PostProcess(); }
            // REPOURMOVE1: a plan without polygon ops never reached the repour above, so a copper-carrying component or
            // route change left the overlapping pours stale (REPOURPROBE1: DRC 0 -> 3). Repour the pours that overlap the
            // changed copper with the copper path's own selection; a failure here rolls back like any other step.
            if (polygonResources.Length == 0 && polygonDeleteAddresses.Length == 0 && !polygonManagerAffected && changedCopper.Count != 0)
            {
                TraceStep("repour_overlap", null, "PcbCopperApplyActions.RepourOverlapping");
                var pours = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"))
                    .Cast<PCB.IPCB_Polygon>().ToList();
                repoured = PcbCopperApplyActions.RepourOverlapping(board, pours, changedCopper);
                if (repoured.Count != 0)
                    polygonRepourCount++;
                journal["repoured"] = repoured.DeepClone();
                Fault(ref setters, faultAfter);
                // REPOURFAULT1: fault after a real repour (>= 1 pour), before the save, so the rollback must undo it.
                if (faultAfter == "after-repour" && repoured.Count != 0)
                    throw new ApiException(500, "INJECTED_FAULT", $"Deliberate board-state rollback fault after repour_overlap repoured {repoured.Count} pour(s).");
            }
            // REPOURFAULT1: an after-repour test whose apply repoured nothing never reached its point; fail (and roll back)
            // instead of saving, so the test cannot pass without a repour to undo.
            AfterRepourNotReached(faultAfter);
            // A component moved through its X/Y state keeps (and the save writes) its nets' connection lines at the old
            // pad positions. The next open then finds them stale, and the first connectivity refresh rebuilds them and
            // sets the document's modified flag, so every read-only inspection of the saved board failed its guard.
            // Analysing the moved components' nets before the save writes the current connection lines.
            TraceStep("reanalyze", null, "ReanalyzeNetsOf");
            if (movedComponentKeys.Count != 0)
                using (Prof.Span("design_pcb.reanalyze_nets"))
                    reanalyzedNets = ReanalyzeNetsOf(board, movedComponentKeys, reanalyzeGeometry);
            // POURCONV6: one trace step per native call of the save, so a failing save names its call.
            var profSave = Prof.Span("design_pcb.save_reopen");
            TraceStep("save", null, "IServerDocument.SetModified");
            document.SetModified(true);
            // One step: the save scans need PcbPreSave.Clear directly above the save line; error_site tells the two apart.
            TraceStep("save", null, "PcbPreSave.Clear + IServerDocument.DoSafeFileSave");
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            TraceStep("save", null, "IClient.CloseDocument");
            Close(client, input.Path);
            TraceStep("save", null, "IClient.OpenDocument");
            _ = IClientHelper.OpenDocument(client, "PCB", input.Path) ?? throw new ApiException(422, "PCBDOC_REOPEN_FAILED", input.Path);
            profSave.Dispose();
            journal["status"] = "saved";
            journal["native_sha256_after"] = QualifiedFileHash(input.Path);
            StampWrite(journalPath, journal);
            // Fault hook for the room-arrange proof (pcb.room.plan op=arrange): an apply that moves rooms and components
            // fails after the save, so the byte-exact rollback of a saved arrange is provable live.
            ArrangeSaveFault(roomResources.Length != 0 && movedComponentKeys.Count != 0);

            TraceStep("readback", null, "PcbMirrorActions.Pull");
            using var profReadback = Prof.Span("design_pcb.readback_pull");
            _ = PcbMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
            {
                path = input.Path,
                output_directory = input.ObservedRoot,
                policy_hash = freshPlan["policy_hash"]?.GetValue<string>(),
                force_refresh = true,
                identity_seed_bundle_path = input.DesiredRoot
            }, JsonOptions.Default));
            RequireObservedLossComplete(input.ObservedRoot);
            // The first approval tuple is bound to the pre-mutation observed
            // root. After save/re-export the native hash and observed root
            // necessarily change, so convergence builds an unapproved second
            // plan and proves that it needs no operations or approvals.
            // OWN-1: state-backed ownership comes from the state file; the new rows take the read-back native ids.
            var afterIndex = Index(DesignMerkle.ReadCollections(Path.Combine(input.ObservedRoot, "manifest.json"), input.ObservedRoot));
            var stateAfter = ProjectStateCore.AfterApply(input.State, freshPlan, afterIndex, Index(DesignMerkle.ReadCollections(Path.Combine(input.DesiredRoot, "manifest.json"), input.DesiredRoot)), observedIndex, out var rekeyedRows);
            var (secondPlan, _) = Build(input with { State = stateAfter, ImportState = false }, useApprovalLedger: false);
            // A created or updated (CONVOWN1) resource of a family that cannot store ownership (ADOPT_NOT_STORABLE) re-exports as observe;
            // that ownership-only adopt converges, any other operation or blocker fails (F06-PVLIB-FIX1 ruling).
            if (!Etch.ProviderData.DesignPlanCore.ConvergedAfterCreate(freshPlan, secondPlan))
                throw new ApiException(422, "DESIGN_CONVERGENCE_FAILED", "Save/reopen/re-export did not produce an empty second plan.",
                    new
                    {
                        second_plan_hash = secondPlan["content_hash"]?.GetValue<string>(),
                        summary = secondPlan["summary"]?.DeepClone(),
                        blockers = secondPlan["blockers"]?.DeepClone()
                    });
            // A moved component carries its own footprint copper with it: route segments tagged with the component's
            // key are expected to change; anything else outside the operation set is churn and fails the apply.
            var componentKeys = DesignChurnCore.OperationComponentKeys(observedIndex, operationAddresses);
            // CHURN-1: board tracks Altium drags/re-IDs on a moved part's own pad nets are expected only where they touch its pads.
            // CHURN-3: away from its pads only as drag drift (0.05 mm ends/arc centres, same length), listed as dependent_changes.
            // CHURN-4: n:m re-cuts there pass on union geometry; each refused change names its failed check.
            var failedChecks = new Dictionary<string, string>(StringComparer.Ordinal);
            var (classified, unrelated, padNetChanges) = DesignChurnCore.Classify(observedIndex, afterIndex, affectedAddresses, componentKeys, movedPads, RetentionHash, failedChecks);
            var padNetAddresses = padNetChanges.Select(change => change.Address).ToHashSet(StringComparer.Ordinal);
            var footprintChanges = classified.Where(address => !padNetAddresses.Contains(address)).ToArray();
            if (unrelated.Length != 0)
                throw new ApiException(422, "UNRELATED_BOARD_CHURN", $"PcbDoc board-setup apply changed {unrelated.Length} unrelated IR resource(s): "
                    + string.Join(", ", unrelated.Take(3)) + (unrelated.Length > 3 ? $" and {unrelated.Length - 3} more" : "") + " (detail: pointers_total / pointers_more per change).",
                    DesignChurnCore.Describe(unrelated, observedIndex, afterIndex, RetentionHash, failedChecks));

            var stateHash = ProjectStateCore.Hash(stateAfter);
            if (stateBefore is not null || stateHash != ProjectStateCore.Hash(input.State))
                stateHash = ProjectStateCore.Write(input.StatePath, stateAfter);
            var receipt = new JsonObject
            {
                ["schema"] = "org.etch.design-apply-receipt",
                ["version"] = DesignMerkle.Version,
                ["status"] = "converged",
                ["state"] = StateInfo(input.StatePath, stateAfter, stateHash, rekeyedRows),
                ["path"] = input.Path,
                ["plan_hash"] = expectedPlanHash,
                ["approval_request_hash"] = request["content_hash"]?.DeepClone(),
                ["native_sha256_before"] = currentHash,
                ["native_sha256_after"] = QualifiedFileHash(input.Path),
                ["second_plan_hash"] = secondPlan["content_hash"]?.DeepClone(),
                ["second_plan_empty"] = true,
                ["unrelated_resource_changes"] = new JsonArray(),
                ["component_footprint_changes"] = new JsonArray(footprintChanges.Select(value => (JsonNode?)value).ToArray()),
                ["pad_net_changes"] = new JsonArray(padNetChanges.Select(change => (JsonNode?)change.ToJson()).ToArray()),
                // CHURN-3: every expected pad-net route change, with its kind and largest drift (never silent).
                ["dependent_changes"] = new JsonArray(padNetChanges.Select(change => (JsonNode?)change.DependentJson()).ToArray()),
                ["rollback_exercised"] = false,
                ["native_polygon_repour_count"] = polygonRepourCount,
                ["repoured"] = repoured.DeepClone(),
                ["reanalyzed_nets"] = new JsonArray(reanalyzedNets.Select(value => (JsonNode?)value).ToArray()),
                ["reanalyze_geometry"] = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                ["warnings"] = new JsonArray(PcbConnectionLines.Warnings(reanalyzeGeometry).Select(value => (JsonNode?)value).ToArray()),
                ["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            if (attribution is not null)
                ApprovalAttributionActions.Attach(receipt, attribution);
            else
                receipt["approval"] = candidateTarget ? "candidate-target" : "self-test canary exemption";
            StampWrite(receiptPath, receipt);
            journal["status"] = "complete";
            journal["receipt_path"] = receiptPath;
            journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            StampWrite(journalPath, journal);
            if (attribution is not null)
                ApprovalAttributionActions.Commit(attribution, receiptPath, receipt["content_hash"]!.GetValue<string>());
            return new
            {
                status = "converged",
                path = input.Path,
                recovered = focus?.Recovered ?? false,
                recovery = focus?.Recovery?.Kind,
                plan_hash = expectedPlanHash,
                native_sha256 = QualifiedFileHash(input.Path),
                second_plan_hash = secondPlan["content_hash"]?.GetValue<string>(),
                second_plan_empty = true,
                state = StateInfo(input.StatePath, stateAfter, stateHash),
                unrelated_resource_changes = 0,
                component_footprint_changes = footprintChanges,
                pad_net_changes = padNetChanges.Length,
                dependent_changes = new JsonArray(padNetChanges.Select(change => (JsonNode?)change.DependentJson()).ToArray()),
                receipt_path = receiptPath,
                native_polygon_repour_count = polygonRepourCount,
                repoured = repoured.DeepClone(),
                reanalyzed_nets = reanalyzedNets,
                reanalyze_geometry = PcbConnectionLines.GeometryJson(reanalyzeGeometry),
                warnings = PcbConnectionLines.Warnings(reanalyzeGeometry),
                journal_path = journalPath,
                backup_path = backup,
                authority = "single serial PCBServer transaction, safe-save close/reopen, forced native re-export, empty second plan and exact unrelated-resource retention"
            };
        }
        catch (Exception error)
        {
            Exception? rollbackError = null;
            try
            {
                RestoreState(input.StatePath, stateBefore);
                Close(client, input.Path);
                File.Copy(backup, input.Path, true);
                if (QualifiedFileHash(input.Path) != currentHash)
                    throw new IOException("Restored PcbDoc hash mismatch.");
                _ = IClientHelper.OpenDocument(client, "PCB", input.Path) ?? throw new IOException("Restored PcbDoc could not reopen.");
                _ = PcbMirrorActions.Pull(client, JsonSerializer.SerializeToElement(new
                {
                    path = input.Path,
                    output_directory = input.ObservedRoot,
                    policy_hash = freshPlan["policy_hash"]?.GetValue<string>(),
                    force_refresh = true
                }, JsonOptions.Default));
                journal["status"] = "rolled-back";
                journal["rollback_verified"] = true;
                journal["error"] = trace.Describe(error.Message);
                journal["failed_step"] = trace.Failure(setters);
                journal["error_site"] = Etch.ProviderData.ApplyStepTrace.Site(error);
                journal["completed_unix_ms"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                StampWrite(journalPath, journal);
            }
            catch (Exception rollback) { rollbackError = rollback; }
            if (rollbackError is not null)
                throw new ApiException(500, "DESIGN_ROLLBACK_FAILED", "PcbDoc apply and byte-exact rollback both failed.", new
                {
                    apply_error = trace.Describe(error.Message),
                    failed_step = trace.Failure(setters),
                    error_site = Etch.ProviderData.ApplyStepTrace.Site(error),
                    rollback_error = rollbackError.Message,
                    journal_path = journalPath
                });
            throw new ApiException(422, "DESIGN_PCB_APPLY_ROLLED_BACK", "PcbDoc apply failed; byte-exact native state and observed mirror were restored.",
                new
                {
                    error = trace.Describe(error.Message),
                    failed_step = trace.Failure(setters),
                    error_site = Etch.ProviderData.ApplyStepTrace.Site(error),
                    code = (error as ApiException)?.Code,
                    details = (error as ApiException)?.Details,
                    journal_path = journalPath,
                    rollback_verified = true
                });
        }
    }

    /// <summary>The plan, bound to the approval ledger when one is supplied. For a candidate target without a ledger
    /// every tuple the plan requires counts as granted (no approval is needed there); release roots never get this.</summary>
    private static (JsonObject Plan, JsonObject Request) Build(InputsValue input, bool useApprovalLedger = true, bool candidateTarget = false)
    {
        var desiredManifest = Path.Combine(input.DesiredRoot, "manifest.json");
        var observedManifest = Path.Combine(input.ObservedRoot, "manifest.json");
        var unapproved = DesignPlanCore.BuildPcbPlan(desiredManifest, input.DesiredRoot, observedManifest, input.ObservedRoot, input.MigrationFingerprint,
            state: input.State, importState: input.ImportState);
        var request = DesignPlanCore.ApprovalRequest(unapproved);
        if (useApprovalLedger && candidateTarget && input.ApprovalLedgerPath is null && ServerConfig.IsCandidateOrDaily(input.Path))
        {
            var granted = request["approvals"]?.DeepClone().AsArray() ?? [];
            return (ApprovalInputGuard.Core(() => DesignPlanCore.BuildPcbPlan(desiredManifest, input.DesiredRoot, observedManifest, input.ObservedRoot, input.MigrationFingerprint, granted,
                input.State, input.ImportState)), request);
        }
        if (!useApprovalLedger || input.ApprovalLedgerPath is null)
            return (unapproved, request);
        var approvals = ApprovalInputGuard.Run(() => DesignPlanCore.RequireApprovalLedgerFile(input.ApprovalLedgerPath, request));
        return (ApprovalInputGuard.Core(() => DesignPlanCore.BuildPcbPlan(desiredManifest, input.DesiredRoot, observedManifest, input.ObservedRoot, input.MigrationFingerprint, approvals,
            input.State, input.ImportState)), request);
    }

    // Private apply step (not listed per action): a marked board without its state rows is refused before any native step.
    private static void RefuseUnimportedState(JsonObject plan, string statePath)
    {
        if (plan["state"]?["import_required"]?.GetValue<bool>() == true)
            throw new ApiException(409, "STATE_IMPORT_REQUIRED", "The board carries etch: markers the project state file does not hold yet; plan and apply again with import_state=true.",
                new
                {
                    state_path = statePath,
                    imported_in_memory = plan["state"]?["imported_in_memory"]?.DeepClone()
                });
    }

    private static InputsValue Inputs(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(Required(parameters, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        var desired = config.RequireAllowedPath(Required(parameters, "desired_bundle_path"));
        var observed = config.RequireAllowedPath(Required(parameters, "observed_bundle_path"));
        if (!File.Exists(Path.Combine(desired, "manifest.json")) || !File.Exists(Path.Combine(observed, "manifest.json")))
            throw new ApiException(404, "DESIGN_BUNDLE_NOT_FOUND", "Desired and observed bundle directories must contain manifest.json.");
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var requestPath = config.RequireAllowedPath(Required(parameters, "approval_request_path"));
        var ledger = JsonFields.String(parameters, "approval_ledger_path");
        if (string.IsNullOrWhiteSpace(ledger))
            ledger = null;
        else
        {
            ledger = config.RequireAllowedPath(ledger);
            if (!File.Exists(ledger))
                throw new ApiException(404, "APPROVAL_LEDGER_NOT_FOUND", ledger);
        }
        var migration = Required(parameters, "migration_registry_fingerprint");
        RequireHash(migration, "migration_registry_fingerprint");
        var statePath = JsonFields.String(parameters, "state_path");
        statePath = string.IsNullOrWhiteSpace(statePath) ? ProjectStateCore.DefaultPath(path) : config.RequireAllowedPath(statePath);
        return new(path, desired, observed, planPath, requestPath, ledger, migration, statePath, LoadState(statePath),
            JsonFields.Bool(parameters, "import_state", false));
    }

    // Private step (not listed per action): an unreadable project state file is refused before any plan is built.
    private static JsonObject LoadState(string statePath)
    {
        try { return ProjectStateCore.Load(statePath); }
        catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
        { throw new ApiException(422, "PROJECT_STATE_INVALID", error.Message, new { state_path = statePath }); }
    }

    private static void ValidateClasses(JsonObject[] resources, Dictionary<string, JsonObject> desired)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "CLASS_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_CLASS_NAME", name);
            if (spec["generated"]?.GetValue<bool>() == true)
                throw new ApiException(409, "GENERATED_CLASS_OBSERVE_ONLY", name);
            var kind = CanonicalKind(Required(spec, "class_kind"));
            if (kind is not ("net" or "component" or "differential-pair" or "from-to"))
                throw new ApiException(409, "CLASS_KIND_UNPROMOTED", kind);
            var members = spec["member_addresses"]?.AsArray().Select(item => item?.GetValue<string>() ?? "").ToArray()
                ?? throw new ApiException(422, "CLASS_MEMBERS_INVALID", name);
            if (members.Length != members.Distinct(StringComparer.Ordinal).Count())
                throw new ApiException(422, "DUPLICATE_CLASS_MEMBER", name);
            foreach (var address in members)
            {
                if (!desired.TryGetValue(address, out var member) || CanonicalKind(member["resource_type"]?.GetValue<string>()) != kind)
                    throw new ApiException(422, "CLASS_MEMBER_ADDRESS_INVALID", address, new
                    {
                        class_name = name,
                        expected_resource_type = kind
                    });
                _ = NativeMemberName(member, kind);
            }
        }
    }

    private static void ValidateRules(JsonObject[] resources)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "RULE_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_RULE_NAME", name);
            var enumName = Required(spec, "rule_kind");
            _ = RuleKind(enumName);
            if (spec["priority"]?.GetValue<int>() is not int priority || priority < 1)
                throw new ApiException(422, "RULE_PRIORITY_INVALID", name);
            _ = spec["enabled"]?.GetValue<bool>() ?? throw new ApiException(422, "RULE_ENABLED_INVALID", name);
            _ = Required(spec, "scope1");
            _ = Required(spec, "scope2");
            var constraints = spec["constraints"] as JsonObject ?? throw new ApiException(422, "RULE_CONSTRAINTS_INVALID", name);
            var kindName = RuleKindName(enumName);
            var allowed = PcbRuleActions.PropertyFields(kindName).ToHashSet(StringComparer.Ordinal);
            var extra = constraints.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).ToArray();
            if (extra.Length != 0)
                throw new ApiException(422, "RULE_CONSTRAINT_UNSUPPORTED", name, new
                {
                    fields = extra
                });
        }
    }

    private static void ApplyClasses(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        Dictionary<string, JsonObject> desired, Action setter)
    {
        var nativeClasses = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
            .Cast<PCB.IPCB_ObjectClass>().ToArray();
        var existing = nativeClasses.ToDictionary(ClassKey, StringComparer.OrdinalIgnoreCase);
        var byUniqueId = nativeClasses.Where(value => !string.IsNullOrEmpty(value.GetState_UniqueId()))
            .GroupBy(value => value.GetState_UniqueId()!, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var kindName = Required(spec, "class_kind");
            var kind = kindName switch
            {
                "net" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Net"),
                "component" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component"),
                "differential-pair" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair"),
                "from-to" or "xsignal" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_FromTo"),
                _ => throw new ApiException(409, "CLASS_KIND_UNPROMOTED", kindName)
            };
            var desiredUniqueId = resource["altium"]?["properties"]?["native_unique_id"]?.GetValue<string>() ?? "";
            PCB.IPCB_ObjectClass? value = desiredUniqueId.Length > 0 ? byUniqueId.GetValueOrDefault(desiredUniqueId) : null;
            value ??= existing.GetValueOrDefault(((int)kind).ToString() + ":" + name);
            if (value is null)
            {
                value = PCB.IPCB_ServerInterfaceHelper.PCBClassFactoryByClassMember(server, kind)
                    ?? throw new ApiException(422, "CLASS_CREATE_FAILED", name);
                value.SetState_Name(name);
                value.SetState_UniqueID("etch:" + Required(resource, "address"));
                board.AddPCBObject(value);
                setter();
            }
            else
            {
                if (PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) != kind)
                    throw new ApiException(409, "CLASS_KIND_MOVE_FORBIDDEN", name);
                if (!string.Equals(value.GetState_Name(), name, StringComparison.Ordinal))
                {
                    var targetKey = ((int)kind).ToString() + ":" + name;
                    if (existing.TryGetValue(targetKey, out var collision)
                        && !string.Equals(collision.GetState_UniqueId(), value.GetState_UniqueId(), StringComparison.Ordinal))
                        throw new ApiException(409, "CLASS_NAME_COLLISION", name);
                    value.SetState_Name(name);
                    setter();
                }
            }
            value.RemoveAllMembers();
            foreach (var address in spec["member_addresses"]!.AsArray().Select(item => item!.GetValue<string>()))
                value.AddMemberByName(NativeMemberName(desired[address], kindName));
            setter();
        }
    }

    private static string ClassKey(PCB.IPCB_ObjectClass value) =>
        ((int)PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value)).ToString() + ":" + (value.GetState_Name() ?? "");

    private static void ApplyRules(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources, IReadOnlyDictionary<string, JsonElement> scopes, Action setter)
    {
        var existing = PcbRuleActions.Rules(board).ToDictionary(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var enumName = Required(spec, "rule_kind");
            var kind = RuleKind(enumName);
            var kindName = RuleKindName(enumName);
            existing.TryGetValue(name, out var value);
            if (value is not null && PCB.IPCB_RuleHelper.GetState_RuleKind(value) != kind)
            {
                board.RemovePCBObject(value);
                value = null;
                setter();
            }
            if (value is null)
            {
                value = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, kind) ?? throw new ApiException(422, "RULE_CREATE_FAILED", name);
                board.AddPCBObject(value);
                setter();
            }
            var nativeSpec = new JsonObject
            {
                ["name"] = name,
                ["kind"] = kindName,
                ["scope1"] = scopes[name].GetProperty("scope1").GetString(),
                ["scope2"] = scopes[name].GetProperty("scope2").GetString(),
                ["enabled"] = spec["enabled"]!.DeepClone(),
                ["comment"] = value.GetState_Comment() ?? "",
                ["properties"] = spec["constraints"]!.DeepClone()
            };
            PcbRuleActions.Configure(value, JsonSerializer.SerializeToElement(nativeSpec, JsonOptions.Default), kindName, board);
            setter();
            var expectedPriority = spec["priority"]!.GetValue<int>();
            if (value.Priority() != expectedPriority)
                throw new ApiException(409, "RULE_PRIORITY_UNACHIEVABLE", name,
                    new
                    {
                        expected = expectedPriority,
                        actual = value.Priority(),
                        authority = "AD computed rule ordering; managed ABI exposes no priority setter"
                    });
        }
    }

    private static void ApplyViaProfiles(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources, Action setter)
    {
        if (resources.Length == 0)
            return;
        var library = PCB.IPCB_BoardHelper.GetState_PadViaLibrary(board) ?? throw new ApiException(422, "PAD_VIA_LIBRARY_UNAVAILABLE", "");
        var manager = PCB.IPCB_ServerInterfaceHelper.GetState_PadViaLibraryManager(server) ?? throw new ApiException(422, "PAD_VIA_LIBRARY_MANAGER_UNAVAILABLE", "");
        var existing = Enumerable.Range(0, library.GetState_Count()).Select(index => PCB.IPCB_PadViaLibraryHelper.GetState_Template(library, index))
            .Where(value => AltiumCast.ViaTemplate(value) is not null).ToDictionary(value => value.GetState_TemplateName() ?? "", StringComparer.OrdinalIgnoreCase);
        var layerStack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var layers = NativeLayers(layerStack).ToDictionary(LayerId);
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            if (!existing.TryGetValue(name, out var template))
            {
                template = PCB.IPCB_PadViaLibraryManagerHelper.CreateTemplate(manager, AltiumEnum.Value<PCB.TObjectId>("eViaObject"))
                    ?? throw new ApiException(422, "VIA_PROFILE_CREATE_FAILED", name);
                PCB.IPCB_PadViaLibraryHelper.AddTemplate_1(library, template);
                setter();
            }
            if (AltiumCast.ViaTemplate(template) is not { } via)
                throw new ApiException(422, "VIA_PROFILE_TYPE_MISMATCH", name);
            template.SetState_TemplateName(name);
            template.SetState_TemplateDescription(spec["description"]?.GetValue<string>() ?? "");
            template.SetState_TemplateID(spec["template_id"]?.GetValue<string>() ?? ("etch:" + resource["address"]!.GetValue<string>()));
            template.SetState_Internal(true);
            via.SetState_HoleSize(NativeUnits.NanometersToCoord(Positive(spec, "hole_nm")));
            PCB.IPCB_ViaTemplateHelper.SetState_Mode(via, (PCB.TPadMode)RequiredInt(spec, "mode"));
            via.SetState_IsTenting_Top(spec["tenting_top"]?.GetValue<bool>() ?? false);
            via.SetState_IsTenting_Bottom(spec["tenting_bottom"]?.GetValue<bool>() ?? false);
            via.SetState_ManualSolderMask(spec["manual_solder_mask"]?.GetValue<bool>() ?? false);
            via.SetState_UseSeparateExpansions(spec["separate_mask_expansions"]?.GetValue<bool>() ?? false);
            via.SetState_SolderMaskExpansion(NativeUnits.NanometersToCoord(NonNegative(spec, "solder_mask_top_nm")));
            via.SetState_SolderMaskBottomExpansion(NativeUnits.NanometersToCoord(NonNegative(spec, "solder_mask_bottom_nm")));
            via.SetState_SolderMaskHoleEdge(spec["solder_mask_from_hole_edge"]?.GetValue<bool>() ?? false);
            via.ClearStackData();
            foreach (var row in spec["stack"]?.AsArray().OfType<JsonObject>() ?? throw new ApiException(422, "VIA_PROFILE_STACK_REQUIRED", name))
            {
                var id = RequiredInt(row, "layer_id");
                if (!layers.TryGetValue(id, out var layer))
                    throw new ApiException(422, "VIA_PROFILE_LAYER_NOT_FOUND", id.ToString());
                var data = PCB.IPCB_ViaTemplateHelper.CreateDefaultStackData(via) ?? throw new ApiException(422, "VIA_PROFILE_STACK_CREATE_FAILED", name);
                var legacyLayer = layer as PCB.IPCB_LayerObject ?? throw new ApiException(422, "VIA_PROFILE_LAYER_UNAVAILABLE", id.ToString());
                PCB.IPCB_ViaTemplateStackDataHelper.SetState_Layer(data, (PCB.V7_LayerBase)PCB.IPCB_LayerObjectHelper.V7_LayerID(legacyLayer));
                data.SetState_Diameter(NativeUnits.NanometersToCoord(Positive(row, "diameter_nm")));
                PCB.IPCB_ViaTemplateHelper.AddStackData(via, data);
            }
            if (spec["via_structure_serialized"]?.GetValue<string>() is string serialized && serialized.Length > 0)
                PCB.IPCB_ViaTemplateHelper.GetState_ViaStructure(via)?.Deserialize(serialized);
            setter();
        }
    }

    private static void ApplyImpedanceProfiles(PCB.IPCB_Board board, JsonObject[] resources, Action setter)
    {
        if (resources.Length == 0)
            return;
        var master = PCB.IPCB_BoardHelper.GetState_MasterStack(board) as PCB.IPCB_MasterLayerStack2 ?? throw new ApiException(422, "MASTER_STACK_UNAVAILABLE", "");
        var substack = PCB.IPCB_MasterLayerStackHelper.GetState_Substacks((PCB.IPCB_MasterLayerStack)master, 0) ?? throw new ApiException(422, "SUBSTACK_UNAVAILABLE", "");
        var layerStack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var layers = NativeLayers(layerStack).ToDictionary(LayerId);
        PCB.V7_LayerBase Layer(int id)
        {
            if (!layers.TryGetValue(id, out var value) || value is not PCB.IPCB_LayerObject legacy)
                throw new ApiException(422, "IMPEDANCE_LAYER_NOT_FOUND", id.ToString());
            return (PCB.V7_LayerBase)PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy);
        }
        var existing = Enumerable.Range(0, master.GetImpedanceProfileCount()).Select(index => PCB.IPCB_MasterLayerStack2Helper.GetImpedanceProfileByIndex(master, index))
            .Where(value => value is not null).ToDictionary(value => value!.GetState_Name() ?? "", value => value!, StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            if (!existing.TryGetValue(name, out var profile))
                profile = PCB.IPCB_MasterLayerStack2Helper.CreateImpedanceProfile(master) ?? throw new ApiException(422, "IMPEDANCE_PROFILE_CREATE_FAILED", name);
            profile.SetState_Name(name);
            profile.SetState_DisplayName(spec["display_name"]?.GetValue<string>() ?? name);
            profile.SetState_IsDiffPair(Required(spec, "kind") == "differential");
            profile.SetState_Impedance(Positive(spec, "target_milliohms") / 1000d);
            profile.SetState_ImpedanceTolerance(Positive(spec, "tolerance_ppm") / 10_000d);
            profile.SetState_IsCoplanar(spec["coplanar"]?.GetValue<bool>() ?? false);
            for (var index = 0; index < profile.GetTraceImpedanceCount(); index++)
                PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceByIndex(profile, index)?.SetState_IsEnabled(false);
            foreach (var row in spec["traces"]?.AsArray().OfType<JsonObject>() ?? throw new ApiException(422, "IMPEDANCE_TRACES_REQUIRED", name))
            {
                var signal = Layer(RequiredInt(row, "signal_layer_id"));
                var trace = PCB.IPCB_ImpedanceProfileHelper.GetTraceImpedanceForLayer(profile, substack, signal)
                    ?? PCB.IPCB_ImpedanceProfileHelper.CreateTraceImpedance(profile, substack, signal)
                    ?? throw new ApiException(422, "IMPEDANCE_TRACE_CREATE_FAILED", name);
                PCB.IPCB_TraceImpedanceHelper.SetState_RefTopLayer(trace, Layer(RequiredInt(row, "reference_top_layer_id")));
                PCB.IPCB_TraceImpedanceHelper.SetState_RefBottomLayer(trace, Layer(RequiredInt(row, "reference_bottom_layer_id")));
                trace.SetState_IsEnabled(true);
                trace.SetState_IsTraceWidthLocked(true);
                trace.SetState_TraceWidth(NativeUnits.NanometersToCoord(Positive(row, "trace_width_nm")));
                trace.SetState_TraceMinWidth(NativeUnits.NanometersToCoord(Positive(row, "trace_min_width_nm")));
                trace.SetState_TraceMaxWidth(NativeUnits.NanometersToCoord(Positive(row, "trace_max_width_nm")));
                trace.SetState_IsTraceGapLocked(profile.GetState_IsDiffPair());
                trace.SetState_DiffPairGap(NativeUnits.NanometersToCoord(NonNegative(row, "diff_pair_gap_nm")));
                trace.SetState_DiffPairMinGap(NativeUnits.NanometersToCoord(NonNegative(row, "diff_pair_min_gap_nm")));
                trace.SetState_DiffPairMaxGap(NativeUnits.NanometersToCoord(NonNegative(row, "diff_pair_max_gap_nm")));
                trace.SetState_EtchFactor((row["etch_factor_ppm"]?.GetValue<long>() ?? 0) / 1_000_000d);
                trace.SetState_UseSolderMask(row["use_solder_mask"]?.GetValue<bool>() ?? false);
            }
            setter();
        }
    }

    // "xsignal" is the pre-rename name of the From-To resource and class kind; accepted as an alias for one release.
    internal static string CanonicalKind(string? kind) => kind == "xsignal" ? "from-to" : kind ?? "";

    private static string NativeMemberName(JsonObject resource, string kind) => kind switch
    {
        "net" => Required(resource["spec"]!.AsObject(), "net_name"),
        "component" => Required(resource["spec"]!.AsObject(), "designator"),
        "differential-pair" => Required(resource["spec"]!.AsObject(), "name"),
        "from-to" or "xsignal" => Required(resource["altium"]!["properties"]!.AsObject(), "native_from_pad") + " -> "
            + Required(resource["altium"]!["properties"]!.AsObject(), "native_to_pad"),
        _ => throw new ApiException(409, "CLASS_KIND_UNPROMOTED", kind)
    };

    private static void ValidateDifferentialPairs(JsonObject[] resources, Dictionary<string, JsonObject> desired)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "DIFFERENTIAL_PAIR_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_DIFFERENTIAL_PAIR_NAME", name);
            foreach (var field in new[] { "positive_net_address", "negative_net_address" })
            {
                var address = Required(spec, field);
                if (!desired.TryGetValue(address, out var net) || net["resource_type"]?.GetValue<string>() != "net")
                    throw new ApiException(422, "DIFFERENTIAL_PAIR_NET_ADDRESS_INVALID", address, new
                    {
                        pair = name,
                        field
                    });
            }
            if (Required(spec, "positive_net_address") == Required(spec, "negative_net_address"))
                throw new ApiException(422, "DIFFERENTIAL_PAIR_NETS_IDENTICAL", name);
        }
    }

    private static void ApplyDifferentialPairs(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        Dictionary<string, JsonObject> desired, Action setter)
    {
        var objects = PcbRuleActions.Objects(board);
        var existing = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject"))
            .Cast<PCB.IPCB_DifferentialPair>().ToDictionary(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>()
            .ToDictionary(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            if (!existing.TryGetValue(name, out var pair))
            {
                pair = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eDifferentialPairObject"),
                    AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_DifferentialPair
                    ?? throw new ApiException(422, "DIFFERENTIAL_PAIR_CREATE_FAILED", name);
                pair.SetState_Name(name);
                pair.SetState_UniqueID("etch:" + Required(resource, "address"));
                board.AddPCBObject(pair);
                setter();
            }
            var positiveName = NativeMemberName(desired[Required(spec, "positive_net_address")], "net");
            var negativeName = NativeMemberName(desired[Required(spec, "negative_net_address")], "net");
            if (!nets.TryGetValue(positiveName, out var positive) || !nets.TryGetValue(negativeName, out var negative))
                throw new ApiException(422, "DIFFERENTIAL_PAIR_NATIVE_NET_NOT_FOUND", name, new
                {
                    positive = positiveName,
                    negative = negativeName
                });
            PCB.IPCB_DifferentialPairHelper.SetState_PositiveNet(pair, positive);
            PCB.IPCB_DifferentialPairHelper.SetState_NegativeNet(pair, negative);
            setter();
        }
    }

    private static void ValidateXSignals(JsonObject[] resources, Dictionary<string, JsonObject> desired)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "XSIGNAL_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_XSIGNAL_NAME", name);
            var netAddress = Required(spec, "net_address");
            if (!desired.TryGetValue(netAddress, out var net) || net["resource_type"]?.GetValue<string>() != "net")
                throw new ApiException(422, "XSIGNAL_NET_ADDRESS_INVALID", netAddress);
            foreach (var field in new[] { "from_endpoint_address", "to_endpoint_address" })
                _ = NativeEndpointName(Required(spec, field), desired);
        }
    }

    private static void ApplyXSignals(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        Dictionary<string, JsonObject> desired, Action setter)
    {
        var existing = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eFromToObject"))
            .Cast<PCB.IPCB_FromTo>().ToArray();
        foreach (var resource in resources)
        {
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var nativeFrom = NativeEndpointName(Required(spec, "from_endpoint_address"), desired);
            var nativeTo = NativeEndpointName(Required(spec, "to_endpoint_address"), desired);
            var value = existing.FirstOrDefault(item => string.Equals(item.GetState_FromPad(), nativeFrom, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.GetState_ToPad(), nativeTo, StringComparison.OrdinalIgnoreCase));
            if (value is null)
            {
                value = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("eFromToObject"),
                    AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_FromTo
                    ?? throw new ApiException(422, "XSIGNAL_CREATE_FAILED", name);
                value.SetState_NetName(NativeMemberName(desired[Required(spec, "net_address")], "net"));
                value.SetState_FromPad(nativeFrom);
                value.SetState_ToPad(nativeTo);
                board.AddPCBObject(value);
                setter();
            }
            else
            {
                value.SetState_NetName(NativeMemberName(desired[Required(spec, "net_address")], "net"));
                value.SetState_FromPad(nativeFrom);
                value.SetState_ToPad(nativeTo);
            }
            setter();
        }
    }

    private static void RequireObservedLossComplete(string root)
    {
        var manifest = Path.Combine(root, "manifest.json");
        var loss = DesignMerkle.ReadRootDocument(manifest, root, "loss");
        if (loss["complete"]?.GetValue<bool>() != true || (loss["blockers"]?.AsArray().Count ?? 0) != 0)
            throw new ApiException(422, "POST_APPLY_OBSERVATION_LOSSY", "Native re-export after apply has a nonempty loss report.",
                new
                {
                    blockers = loss["blockers"]?.DeepClone(),
                    reviewed_observe_only = loss["reviewed_observe_only"]?.DeepClone(),
                    hint = loss["blockers"]?.ToJsonString().Contains("PLANE_NET_UNRESOLVED", StringComparison.Ordinal) == true
                        ? "An internal plane carries a net that has no net resource address. Give every added internal-plane layer its plane_net_address (the address of a net resource in the same bundle) when you add it."
                        : null
                });
    }

    private static void ValidateRooms(JsonObject[] resources, Dictionary<string, JsonObject> desired)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "ROOM_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_ROOM_NAME", name);
            var classAddress = Required(spec, "component_class_address");
            if (!desired.TryGetValue(classAddress, out var componentClass) || componentClass["resource_type"]?.GetValue<string>() != "class"
                || componentClass["spec"]?["class_kind"]?.GetValue<string>() != "component")
                throw new ApiException(422, "ROOM_COMPONENT_CLASS_INVALID", classAddress);
            var points = spec["boundary_nm"]?.AsArray() ?? throw new ApiException(422, "ROOM_BOUNDARY_REQUIRED", name);
            if (points.Count < 3)
                throw new ApiException(422, "ROOM_BOUNDARY_TOO_SMALL", name);
            foreach (var point in points)
                if (point is not JsonArray pair || pair.Count != 2 || pair[0] is null || pair[1] is null
                    || !pair[0]!.AsValue().TryGetValue<long>(out _) || !pair[1]!.AsValue().TryGetValue<long>(out _))
                    throw new ApiException(422, "ROOM_BOUNDARY_POINT_INVALID", name);
            var layer = RequiredInt(spec, "constraint_layer_id");
            if (!Enum.IsDefined(typeof(PCB.TV6_Layer), layer))
                throw new ApiException(422, "ROOM_LAYER_INVALID", layer.ToString());
            var layerName = Required(spec, "constraint_layer_name");
            if (!string.Equals(((PCB.TV6_Layer)layer).ToString(), layerName, StringComparison.Ordinal))
                throw new ApiException(422, "ROOM_LAYER_NAME_MISMATCH", name, new
                {
                    constraint_layer_id = layer,
                    constraint_layer_name = layerName,
                    native_name = ((PCB.TV6_Layer)layer).ToString()
                });
            var shapeKind = Required(spec, "shape_kind");
            if (shapeKind is not ("rectangle" or "polygon"))
                throw new ApiException(422, "ROOM_SHAPE_KIND_INVALID", name);
            if (shapeKind == "rectangle")
            {
                var bounds = spec["rectangle_nm"]?.AsArray() ?? throw new ApiException(422, "ROOM_RECTANGLE_BOUNDS_REQUIRED", name);
                if (bounds.Count != 4 || bounds.Any(value => value is null || !value.AsValue().TryGetValue<long>(out _)))
                    throw new ApiException(422, "ROOM_RECTANGLE_BOUNDS_INVALID", name);
                var xs = points.Select(point => point!.AsArray()[0]!.GetValue<long>()).Distinct().Order().ToArray();
                var ys = points.Select(point => point!.AsArray()[1]!.GetValue<long>()).Distinct().Order().ToArray();
                var axisAligned = points.Count == 4 && xs.Length == 2 && ys.Length == 2
                    && Enumerable.Range(0, points.Count).All(index =>
                    {
                        var first = points[index]!.AsArray();
                        var second = points[(index + 1) % points.Count]!.AsArray();
                        return first[0]!.GetValue<long>() == second[0]!.GetValue<long>() || first[1]!.GetValue<long>() == second[1]!.GetValue<long>();
                    });
                if (!axisAligned || !bounds.Select(value => value!.GetValue<long>()).SequenceEqual(new[] { xs[0], ys[0], xs[1], ys[1] }))
                    throw new ApiException(422, "ROOM_RECTANGLE_GEOMETRY_MISMATCH", name);
            }
            else if (spec["rectangle_nm"] is not null)
                throw new ApiException(422, "ROOM_POLYGON_RECTANGLE_BOUNDS_FORBIDDEN", name);
            var style = RequiredInt(spec, "confinement_style");
            if (!Enum.IsDefined(typeof(PCB.TConfinementStyle), style))
                throw new ApiException(422, "ROOM_STYLE_INVALID", style.ToString());
            _ = spec["lock_components"]?.GetValue<bool>() ?? throw new ApiException(422, "ROOM_LOCK_COMPONENTS_INVALID", name);
            if (spec["locked"]?.GetValue<bool>() != spec["lock_components"]?.GetValue<bool>())
                throw new ApiException(422, "ROOM_LOCK_STATE_MISMATCH", name);
            _ = spec["enabled"]?.GetValue<bool>() ?? throw new ApiException(422, "ROOM_ENABLED_INVALID", name);
            if (spec["priority"]?.GetValue<int>() is not int priority || priority < 1)
                throw new ApiException(422, "ROOM_PRIORITY_INVALID", name);
            var membership = spec["membership_rule"] as JsonObject ?? throw new ApiException(422, "ROOM_MEMBERSHIP_RULE_REQUIRED", name);
            var className = Required(componentClass["spec"]!.AsObject(), "name");
            if (Required(membership, "scope1") != "InComponentClass('" + className + "')" || Required(membership, "scope2") != "All"
                || Required(membership, "component_class_address") != classAddress)
                throw new ApiException(422, "ROOM_MEMBERSHIP_RULE_MISMATCH", name);
            var declaredRules = spec["rule_addresses"]?.AsArray().Select(value => value?.GetValue<string>() ?? "").Order(StringComparer.Ordinal).ToArray()
                ?? throw new ApiException(422, "ROOM_BOUND_RULES_REQUIRED", name);
            var actualRules = desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "rule"
                    && (ReferencesRoom(value["spec"]?["scope1"]?.GetValue<string>(), name) || ReferencesRoom(value["spec"]?["scope2"]?.GetValue<string>(), name)))
                .Select(value => Required(value, "address")).Order(StringComparer.Ordinal).ToArray();
            if (!declaredRules.SequenceEqual(actualRules, StringComparer.Ordinal))
                throw new ApiException(422, "ROOM_BOUND_RULES_MISMATCH", name, new
                {
                    declared = declaredRules,
                    actual = actualRules
                });
        }
    }

    private static bool ReferencesRoom(string? scope, string name) =>
        !string.IsNullOrWhiteSpace(scope) && scope.IndexOf("InRoom('" + name + "')", StringComparison.OrdinalIgnoreCase) >= 0;

    private static void ValidateComponents(JsonObject[] resources, Dictionary<string, JsonObject> observed)
    {
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            if (!observed.TryGetValue(address, out var prior) || prior["resource_type"]?.GetValue<string>() != "component")
                throw new ApiException(409, "COMPONENT_CREATE_UNSUPPORTED", address);
            var spec = resource["spec"]!.AsObject();
            var before = prior["spec"]!.AsObject();
            var placementFields = new HashSet<string>(["at_nm", "rotation_udeg", "side", "locked"], StringComparer.Ordinal);
            foreach (var field in spec.Select(value => value.Key).Concat(before.Select(value => value.Key)).Distinct(StringComparer.Ordinal))
                if (!placementFields.Contains(field) && !JsonNode.DeepEquals(spec[field], before[field]))
                    throw new ApiException(409, "COMPONENT_NONPLACEMENT_CHANGE_FORBIDDEN", address, new
                    {
                        field
                    });
            if (!JsonNode.DeepEquals(resource["altium"], prior["altium"]))
                throw new ApiException(409, "COMPONENT_ALTIUM_ENVELOPE_CHANGE_FORBIDDEN", address);
            var at = spec["at_nm"]?.AsArray() ?? throw new ApiException(422, "COMPONENT_POSITION_REQUIRED", address);
            if (at.Count != 2 || at.Any(value => value is null || !value.AsValue().TryGetValue<long>(out _)))
                throw new ApiException(422, "COMPONENT_POSITION_INVALID", address);
            var rotation = spec["rotation_udeg"]?.GetValue<long>() ?? throw new ApiException(422, "COMPONENT_ROTATION_REQUIRED", address);
            if (rotation < 0 || rotation >= 360_000_000L)
                throw new ApiException(422, "COMPONENT_ROTATION_INVALID", address);
            if (spec["side"]?.GetValue<string>() is not ("top" or "bottom"))
                throw new ApiException(422, "COMPONENT_SIDE_INVALID", address);
            _ = spec["locked"]?.GetValue<bool>() ?? throw new ApiException(422, "COMPONENT_LOCK_INVALID", address);
        }
    }

    /// <summary>Moves the components and returns their correlation keys (the moved set whose nets need analysing).</summary>
    private static HashSet<string> ApplyComponents(PCB.IPCB_Board board, JsonObject[] resources, Dictionary<string, JsonObject> observed,
        List<DesignChurnCore.PadArea> movedPads, List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)> changed, Action setter)
    {
        var moved = new HashSet<string>(StringComparer.Ordinal);
        if (resources.Length == 0)
            return moved;
        var native = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
            .Cast<PCB.IPCB_Component>().ToArray();
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            var prior = observed[address];
            var sourceLink = prior["spec"]?["source_link"] as JsonObject ?? throw new ApiException(409, "COMPONENT_SOURCE_LINK_MISSING", address);
            var key = Required(sourceLink, "correlation_key");
            var matches = native.Where(value => PcbMirrorActions.ComponentKey(value) == key).ToArray();
            if (matches.Length != 1)
                throw new ApiException(409, "COMPONENT_IDENTITY_AMBIGUOUS", address, new
                {
                    correlation_key = key,
                    native_count = matches.Length
                });
            var component = matches[0];
            var primitive = (PCB.IPCB_Primitive)component;
            var group = (PCB.IPCB_Group)component;
            var spec = resource["spec"]!.AsObject();
            // locked = position lock (IPCB_Primitive Moveable); primitive_lock = the group's primitive lock. An IR that
            // omits primitive_lock (written before the field existed) keeps the board's value.
            var locked = spec["locked"]!.GetValue<bool>();
            var primitiveLock = spec["primitive_lock"] is JsonValue primitiveValue ? primitiveValue.GetValue<bool>() : group.GetState_PrimitiveLock();
            if (Etch.ProviderData.DesignChurnCore.PlacementUnchanged(spec, prior["spec"] as JsonObject))
            {
                // Lock/unlock only: write the flag and nothing else. Re-placing the part (rotation/layer/flip/anchor
                // setters inside Begin/EndModify) re-routes its connected tracks and its nets get re-analysed, which
                // re-segments board routing that no operation asked for (UNRELATED_BOARD_CHURN on pcb/route/*).
                if (primitive.GetState_Moveable() == locked)
                    primitive.SetState_Moveable(!locked);
                if (group.GetState_PrimitiveLock() != primitiveLock)
                    group.SetState_PrimitiveLock(primitiveLock);
                setter();
                continue;
            }
            // Clear both locks for the move; both are written back from the spec below.
            if (!primitive.GetState_Moveable())
                primitive.SetState_Moveable(true);
            if (group.GetState_PrimitiveLock())
                group.SetState_PrimitiveLock(false);
            var at = spec["at_nm"]!.AsArray();
            var bottom = spec["side"]!.GetValue<string>() == "bottom";
            CaptureMovedPads(board, component, key, movedPads);
            CaptureMovedCopper(component, changed);
            primitive.BeginModify();
            try
            {
                component.SetState_Rotation(spec["rotation_udeg"]!.GetValue<long>() / 1_000_000d);
                PCB.IPCB_PrimitiveHelper.SetState_Layer(primitive, bottom ? AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer") : AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"));
                component.SetState_FlippedOnLayer(bottom);
                // Side/rotation setters may rebuild the component transform and
                // quantize its anchor. Write the declared native anchor last.
                group.SetState_XLocation(NativeUnits.NanometersToCoord(at[0]!.GetValue<long>()));
                group.SetState_YLocation(NativeUnits.NanometersToCoord(at[1]!.GetValue<long>()));
            }
            finally { primitive.EndModify(); }
            CaptureMovedPads(board, component, key, movedPads);
            CaptureMovedCopper(component, changed);
            group.SetState_PrimitiveLock(primitiveLock);
            primitive.SetState_Moveable(!locked);
            moved.Add(key);
            setter();
        }
        return moved;
    }

    /// <summary>The moved components' nets analysed before the save (PcbConnectionLines); returns the net names, sorted.</summary>
    /// <summary>CHURN-1: the netted pads of a component being moved (bounding size over its layer stack, board
    /// rotation), so the churn guard can accept the board tracks Altium drags with them.</summary>
    /// <summary>REPOURMOVE1: every pad of the component (netted or not) as a changed-copper box, old and new position.</summary>
    private static void CaptureMovedCopper(PCB.IPCB_Component component, List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)> changed)
    {
        foreach (var pad in GeometryDistanceActions.ComponentPads(component))
            changed.Add(PcbCopperApplyActions.ChangedBox((PCB.IPCB_Primitive)pad));
    }

    private static void CaptureMovedPads(PCB.IPCB_Board board, PCB.IPCB_Component component, string key, List<DesignChurnCore.PadArea> sink)
    {
        foreach (var pad in GeometryDistanceActions.ComponentPads(component))
        {
            var primitive = (PCB.IPCB_Primitive)pad;
            if (AltiumCast.Pcb<PCB.IPCB_Net>((PCB.IPCB_Primitive?)primitive.Internal_GetState_Net(), "eNetObject")?.GetState_Name() is not { Length: > 0 } net)
                continue;
            var sizeX = Math.Max(Math.Max(pad.GetState_TopXSize(), pad.GetState_MidXSize()), pad.GetState_BotXSize());
            var sizeY = Math.Max(Math.Max(pad.GetState_TopYSize(), pad.GetState_MidYSize()), pad.GetState_BotYSize());
            sink.Add(new DesignChurnCore.PadArea(key, net, RoomActions.ContextLayerName(board, primitive) ?? "Multi-Layer",
                NativeUnits.CoordToNanometers(pad.GetState_XLocation()), NativeUnits.CoordToNanometers(pad.GetState_YLocation()),
                NativeUnits.CoordToNanometers(sizeX), NativeUnits.CoordToNanometers(sizeY), pad.GetState_Rotation()));
        }
    }

    internal static string[] ReanalyzeNetsOf(PCB.IPCB_Board board, HashSet<string> componentKeys, List<JsonObject> geometry)
        => PcbConnectionLines.ReanalyzeNetsOf(board, owner => componentKeys.Contains(PcbMirrorActions.ComponentKey(owner)), geometry);

    private static void DeleteRooms(PCB.IPCB_Board board, string[] addresses, Dictionary<string, JsonObject> observed, Action setter)
    {
        if (addresses.Length == 0)
            return;
        var native = NativeRooms(board);
        foreach (var address in addresses)
        {
            if (!observed.TryGetValue(address, out var resource))
                throw new ApiException(422, "ROOM_DELETE_SOURCE_MISSING", address);
            var name = Required(resource["spec"]!.AsObject(), "name");
            var matches = native.Where(value => string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new ApiException(409, "ROOM_DELETE_IDENTITY_AMBIGUOUS", name, new
                {
                    native_count = matches.Length,
                    address
                });
            board.RemovePCBObject(matches[0]);
            setter();
        }
    }

    private static void DeleteClasses(PCB.IPCB_Board board, string[] addresses, Dictionary<string, JsonObject> observed, Action setter)
    {
        if (addresses.Length == 0)
            return;
        var native = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eClassObject"))
            .Cast<PCB.IPCB_ObjectClass>().ToArray();
        foreach (var address in addresses)
        {
            if (!observed.TryGetValue(address, out var resource))
                throw new ApiException(422, "CLASS_DELETE_SOURCE_MISSING", address);
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var kindName = Required(spec, "class_kind");
            var kind = kindName switch
            {
                "net" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Net"),
                "component" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_Component"),
                "differential-pair" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_DifferentialPair"),
                "from-to" or "xsignal" => AltiumEnum.Value<PCB.TClassMemberKind>("eClassMemberKind_FromTo"),
                _ => throw new ApiException(409, "CLASS_KIND_UNPROMOTED", kindName)
            };
            var matches = native.Where(value => PCB.IPCB_ObjectClassHelper.GetState_MemberKind(value) == kind
                && string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                throw new ApiException(409, "CLASS_DELETE_IDENTITY_AMBIGUOUS", name, new
                {
                    native_count = matches.Length,
                    address
                });
            var referenced = PcbRuleActions.Rules(board).Where(rule =>
                (rule.GetState_Scope1Expression() ?? "").IndexOf("InComponentClass('" + name + "')", StringComparison.OrdinalIgnoreCase) >= 0
                || (rule.GetState_Scope2Expression() ?? "").IndexOf("InComponentClass('" + name + "')", StringComparison.OrdinalIgnoreCase) >= 0)
                .Select(rule => rule.GetState_Name() ?? "").ToArray();
            if (referenced.Length != 0)
                throw new ApiException(409, "CLASS_DELETE_STILL_REFERENCED", name, new
                {
                    rules = referenced,
                    address
                });
            board.RemovePCBObject(matches[0]);
            setter();
        }
    }

    private static PCB.IPCB_ConfinementConstraint[] NativeRooms(PCB.IPCB_Board board) => PcbRuleActions.Rules(board)
        .Where(value => PCB.IPCB_RuleHelper.GetState_RuleKind(value) == AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
        .Cast<PCB.IPCB_ConfinementConstraint>().ToArray();

    private static void ApplyRooms(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        Dictionary<string, JsonObject> desired, Dictionary<string, JsonObject> observed, Action setter)
    {
        var native = NativeRooms(board);
        var written = new List<(string Name, int Priority, PCB.IPCB_ConfinementConstraint Room)>();
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            var priorName = observed.TryGetValue(address, out var prior) ? prior["spec"]?["name"]?.GetValue<string>() : null;
            var lookupName = priorName ?? name;
            var matches = native.Where(value => string.Equals(value.GetState_Name(), lookupName, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
                throw new ApiException(409, "ROOM_IDENTITY_AMBIGUOUS", lookupName, new
                {
                    native_count = matches.Length,
                    address
                });
            PCB.IPCB_Rule? rule = matches.SingleOrDefault();
            if (rule is null)
            {
                rule = PCB.IPCB_ServerInterfaceHelper.PCBRuleFactory(server, AltiumEnum.Value<PCB.TRuleKind>("eRule_ConfinementConstraint"))
                    ?? throw new ApiException(422, "ROOM_CREATE_FAILED", name);
                board.AddPCBObject(rule);
                setter();
            }
            var room = rule as PCB.IPCB_ConfinementConstraint ?? throw new ApiException(422, "ROOM_TYPE_MISMATCH", name);
            if (!string.Equals(lookupName, name, StringComparison.OrdinalIgnoreCase)
                && native.Any(value => !ReferenceEquals(value, room) && string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)))
                throw new ApiException(409, "ROOM_NAME_COLLISION", name);
            var classResource = desired[Required(spec, "component_class_address")];
            var className = Required(classResource["spec"]!.AsObject(), "name");
            room.SetState_Name(name);
            room.SetState_Scope1Expression("InComponentClass('" + className + "')");
            room.SetState_Scope2Expression("All");
            room.SetState_DRCEnabled(spec["enabled"]!.GetValue<bool>());
            room.SetState_Comment("");
            room.SetState_XLocation(0);
            room.SetState_YLocation(0);
            PCB.IPCB_ConfinementConstraintHelper.SetState_Kind(room, (PCB.TConfinementStyle)RequiredInt(spec, "confinement_style"));
            PCB.IPCB_ConfinementConstraintHelper.SetState_ConstraintLayer(room, (PCB.TV6_Layer)RequiredInt(spec, "constraint_layer_id"));
            room.SetState_LockComponents(spec["lock_components"]!.GetValue<bool>());
            var points = spec["boundary_nm"]!.AsArray();
            room.SetState_PointCount(points.Count);
            for (var index = 0; index < points.Count; index++)
            {
                var point = points[index]!.AsArray();
                PCB.IPCB_ConfinementConstraintHelper.SetState_Segments(room, index, new PCB.PolySegment
                {
                    Kind = AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine"),
                    Vx = NativeUnits.NanometersToCoord(point[0]!.GetValue<long>()),
                    Vy = NativeUnits.NanometersToCoord(point[1]!.GetValue<long>())
                });
            }
            setter();
            written.Add((name, spec["priority"]!.GetValue<int>(), room));
        }
        // Altium renumbers every confinement rule when one is added, so priorities are checked once all room writes are done.
        foreach (var (name, expectedPriority, room) in written)
            if (room.Priority() != expectedPriority)
                throw new ApiException(409, "ROOM_PRIORITY_UNACHIEVABLE", name,
                    new
                    {
                        expected = expectedPriority,
                        actual = room.Priority(),
                        authority = "native confinement-rule ordering"
                    });
    }

    private static void ValidatePolygons(JsonObject[] resources, Dictionary<string, JsonObject> desired)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "POLYGON_SPEC_INVALID", Required(resource, "address"));
            var name = Required(spec, "name");
            if (!names.Add(name))
                throw new ApiException(422, "DUPLICATE_POLYGON_NAME", name);
            var layer = RequiredInt(spec, "layer_id");
            if (!Enum.IsDefined(typeof(PCB.TV6_Layer), layer))
                throw new ApiException(422, "POLYGON_LAYER_INVALID", layer.ToString());
            _ = Required(spec, "layer_name");
            var netAddress = Required(spec, "net_address");
            if (!desired.TryGetValue(netAddress, out var net) || net["resource_type"]?.GetValue<string>() != "net")
                throw new ApiException(422, "POLYGON_NET_ADDRESS_INVALID", netAddress);
            _ = spec["enabled"]?.GetValue<bool>() ?? throw new ApiException(422, "POLYGON_ENABLED_INVALID", name);
            _ = spec["locked"]?.GetValue<bool>() ?? throw new ApiException(422, "POLYGON_LOCKED_INVALID", name);
            var boundary = spec["boundary"]?.AsArray() ?? throw new ApiException(422, "POLYGON_BOUNDARY_REQUIRED", name);
            if (boundary.Count < 3)
                throw new ApiException(422, "POLYGON_BOUNDARY_TOO_SMALL", name);
            foreach (var segment in boundary.OfType<JsonObject>())
            {
                var kind = Required(segment, "kind");
                if (kind is not ("line" or "arc"))
                    throw new ApiException(422, "POLYGON_SEGMENT_KIND_INVALID", kind);
                RequirePoint(segment, "vertex_nm");
                if (kind == "arc")
                {
                    RequirePoint(segment, "center_nm");
                    _ = Positive(segment, "radius_nm");
                    _ = segment["start_angle_udeg"]?.GetValue<long>() ?? throw new ApiException(422, "POLYGON_ARC_ANGLE_INVALID", name);
                    _ = segment["end_angle_udeg"]?.GetValue<long>() ?? throw new ApiException(422, "POLYGON_ARC_ANGLE_INVALID", name);
                }
            }
            if (boundary.OfType<JsonObject>().Count() != boundary.Count)
                throw new ApiException(422, "POLYGON_SEGMENT_INVALID", name);
            var settings = spec["pour_settings"] as JsonObject ?? throw new ApiException(422, "POLYGON_SETTINGS_REQUIRED", name);
            foreach (var field in new[] { "polygon_type", "pour_over", "hatch_style" })
                _ = RequiredInt(settings, field);
            foreach (var field in new[] { "track_width_nm", "grid_nm", "min_track_nm" })
                _ = Positive(settings, field);
            foreach (var field in new[] { "border_width_nm", "arc_approximation_nm", "neck_width_threshold_nm", "island_area_threshold_nm2" })
                _ = NonNegative(settings, field);
            foreach (var field in new[] { "remove_dead", "use_octagons", "avoid_obstacles", "expand_outline", "remove_islands_by_area",
                         "remove_narrow_necks", "clip_acute_corners", "mitre_corners", "draw_removed_necks", "draw_removed_islands",
                         "draw_dead_copper", "ignore_violations", "auto_generate_name", "arc_pour_mode" })
                _ = settings[field]?.GetValue<bool>() ?? throw new ApiException(422, "POLYGON_SETTING_INVALID", field, new
                {
                    polygon = name
                });
        }
    }

    private static void ValidatePolygonManager(JsonObject resource, Dictionary<string, JsonObject> desired)
    {
        if (Required(resource, "address") != "pcb/polygon-manager/main" || resource["resource_type"]?.GetValue<string>() != "polygon-manager")
            throw new ApiException(422, "POLYGON_MANAGER_RESOURCE_INVALID", Required(resource, "address"));
        var spec = resource["spec"] as JsonObject ?? throw new ApiException(422, "POLYGON_MANAGER_SPEC_INVALID", "pcb/polygon-manager/main");
        var order = StringArray(spec, "order");
        var shelved = StringArray(spec, "shelved_polygon_addresses");
        if (order.Distinct(StringComparer.Ordinal).Count() != order.Length)
            throw new ApiException(422, "POLYGON_MANAGER_ORDER_INVALID", "Order must contain unique polygon addresses.");
        var desiredPolygons = desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "polygon")
            .Select(value => Required(value, "address")).ToHashSet(StringComparer.Ordinal);
        if (!desiredPolygons.SetEquals(order))
            throw new ApiException(422, "POLYGON_MANAGER_MEMBERSHIP_MISMATCH", "Order must contain every desired polygon exactly once.",
                new
                {
                    desired = desiredPolygons.Order(StringComparer.Ordinal).ToArray(),
                    order
                });
        if (shelved.Distinct(StringComparer.Ordinal).Count() != shelved.Length || shelved.Any(address => !desiredPolygons.Contains(address)))
            throw new ApiException(422, "POLYGON_MANAGER_SHELVED_INVALID", "Shelved addresses must be a unique subset of order.");
        var names = desired.Values.Where(value => value["resource_type"]?.GetValue<string>() == "polygon")
            .Select(value => Required(value["spec"]!.AsObject(), "name")).ToArray();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new ApiException(422, "POLYGON_MANAGER_NAME_AMBIGUOUS", "All managed polygon-manager members require unique native names.");
    }

    private static void ApplyPolygons(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] resources,
        Dictionary<string, JsonObject> desired, Dictionary<string, JsonObject> observed, Action setter)
    {
        if (resources.Length == 0)
            return;
        var objects = PcbRuleActions.Objects(board);
        var polygonsByName = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"))
            .Cast<PCB.IPCB_Polygon>().GroupBy(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var polygonsByUid = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"))
            .Cast<PCB.IPCB_Polygon>().Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId()))
            .GroupBy(value => value.GetState_UniqueId(), StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var nets = objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>()
            .GroupBy(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resources)
        {
            var address = Required(resource, "address");
            var spec = resource["spec"]!.AsObject();
            var name = Required(spec, "name");
            // POUR-MOVED4: an update finds its polygon by the observed (pre-apply) name, so a rename stays one polygon.
            var (uniqueId, nativeName) = Etch.ProviderData.PolygonApplyTarget.Resolve(resource, observed.GetValueOrDefault(address));
            polygonsByUid.TryGetValue(uniqueId, out var polygon);
            if (polygon is null && polygonsByName.TryGetValue(nativeName, out var named))
            {
                if (named.Length != 1)
                    throw new ApiException(409, "POLYGON_IDENTITY_AMBIGUOUS", nativeName, new
                    {
                        native_count = named.Length
                    });
                polygon = named[0];
            }
            var created = polygon is null;
            if (created)
            {
                TraceStep("polygon", address, "PCBObjectFactory(ePolyObject)");
                polygon = PCB.IPCB_ServerInterfaceHelper.PCBObjectFactory(server, AltiumEnum.Value<PCB.TObjectId>("ePolyObject"),
                    AltiumEnum.Value<PCB.TDimensionKind>("eNoDimension"), AltiumEnum.Value<PCB.TObjectCreationMode>("eCreate_Default")) as PCB.IPCB_Polygon
                    ?? throw new ApiException(422, "POLYGON_CREATE_FAILED", name);
                // H220 (POUR-WRITE1D): no "etch:" unique id; the project state file owns the pour after apply.
            }
            var value = polygon!;
            TraceStep("polygon", address, "BeginModify");
            value.BeginModify();
            try
            {
                TraceStep("polygon", address, "SetState_Name/Enabled/PrimitiveLock/Layer/Net");
                value.SetState_Name(name);
                value.SetState_Enabled(spec["enabled"]!.GetValue<bool>());
                value.SetState_PrimitiveLock(spec["locked"]!.GetValue<bool>());
                PCB.IPCB_PrimitiveHelper.SetState_Layer(value, (PCB.TV6_Layer)RequiredInt(spec, "layer_id"));
                var netName = NativeMemberName(desired[Required(spec, "net_address")], "net");
                if (!nets.TryGetValue(netName, out var net))
                    throw new ApiException(422, "POLYGON_NATIVE_NET_NOT_FOUND", netName);
                PCB.IPCB_PrimitiveHelper.SetState_Net(value, net);
                var boundary = spec["boundary"]!.AsArray();
                TraceStep("polygon", address, $"SetState_PointCount({boundary.Count})");
                value.SetState_PointCount(boundary.Count);
                for (var index = 0; index < boundary.Count; index++)
                {
                    var row = boundary[index]!.AsObject();
                    var vertex = row["vertex_nm"]!.AsArray();
                    var kind = Required(row, "kind");
                    var segment = new PCB.PolySegment
                    {
                        Kind = kind == "line" ? AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentLine") : AltiumEnum.Value<PCB.TPolySegmentType>("ePolySegmentArc"),
                        Vx = NativeUnits.NanometersToCoord(vertex[0]!.GetValue<long>()),
                        Vy = NativeUnits.NanometersToCoord(vertex[1]!.GetValue<long>())
                    };
                    if (kind == "arc")
                    {
                        var center = row["center_nm"]!.AsArray();
                        segment.Cx = NativeUnits.NanometersToCoord(center[0]!.GetValue<long>());
                        segment.Cy = NativeUnits.NanometersToCoord(center[1]!.GetValue<long>());
                        segment.Radius = NativeUnits.NanometersToCoord(Positive(row, "radius_nm"));
                        segment.Angle1 = row["start_angle_udeg"]!.GetValue<long>() / 1_000_000d;
                        segment.Angle2 = row["end_angle_udeg"]!.GetValue<long>() / 1_000_000d;
                    }
                    TraceStep("polygon", address, $"SetState_Segments[{index}]");
                    PCB.IPCB_PolygonHelper.SetState_Segments(value, index, segment);
                }
                TraceStep("polygon", address, "pour_settings setters");
                var settings = spec["pour_settings"]!.AsObject();
                PCB.IPCB_PolygonHelper.SetState_PolygonType(value, (PCB.TPolygonType)RequiredInt(settings, "polygon_type"));
                PCB.IPCB_PolygonHelper.SetState_PourOver(value, (PCB.TPolygonPourOver)RequiredInt(settings, "pour_over"));
                PCB.IPCB_PolygonHelper.SetState_PolyHatchStyle(value, (PCB.TPolyHatchStyle)RequiredInt(settings, "hatch_style"));
                value.SetState_TrackSize(NativeUnits.NanometersToCoord(Positive(settings, "track_width_nm")));
                value.SetState_Grid(NativeUnits.NanometersToCoord(Positive(settings, "grid_nm")));
                value.SetState_MinTrack(NativeUnits.NanometersToCoord(Positive(settings, "min_track_nm")));
                value.SetState_BorderWidth(NativeUnits.NanometersToCoord(NonNegative(settings, "border_width_nm")));
                value.SetState_ArcApproximation(NativeUnits.NanometersToCoord(NonNegative(settings, "arc_approximation_nm")));
                value.SetState_NeckWidthThreshold(NativeUnits.NanometersToCoord(NonNegative(settings, "neck_width_threshold_nm")));
                value.SetState_IslandAreaThreshold(NonNegative(settings, "island_area_threshold_nm2") / 6.4516d);
                value.SetState_RemoveDead(settings["remove_dead"]!.GetValue<bool>());
                value.SetState_UseOctagons(settings["use_octagons"]!.GetValue<bool>());
                value.SetState_AvoidObsticles(settings["avoid_obstacles"]!.GetValue<bool>());
                value.SetState_ExpandOutline(settings["expand_outline"]!.GetValue<bool>());
                value.SetState_RemoveIslandsByArea(settings["remove_islands_by_area"]!.GetValue<bool>());
                value.SetState_RemoveNarrowNecks(settings["remove_narrow_necks"]!.GetValue<bool>());
                value.SetState_ClipAcuteCorners(settings["clip_acute_corners"]!.GetValue<bool>());
                value.SetState_MitreCorners(settings["mitre_corners"]!.GetValue<bool>());
                value.SetState_DrawRemovedNecks(settings["draw_removed_necks"]!.GetValue<bool>());
                value.SetState_DrawRemovedIslands(settings["draw_removed_islands"]!.GetValue<bool>());
                value.SetState_DrawDeadCopper(settings["draw_dead_copper"]!.GetValue<bool>());
                value.SetState_IgnoreViolations(settings["ignore_violations"]!.GetValue<bool>());
                value.SetState_AutoGenerateName(settings["auto_generate_name"]!.GetValue<bool>());
                value.SetState_ArcPourMode(settings["arc_pour_mode"]!.GetValue<bool>());
                TraceStep("polygon", address, "SetState_CopperPourInvalid");
                value.SetState_CopperPourInvalid();
                TraceStep("polygon", address, "EndModify");
            }
            finally { value.EndModify(); }
            TraceStep("polygon", address, created ? "AddPCBObject" : "setter");
            if (created)
                board.AddPCBObject(value);
            setter();
        }
    }

    private static void DeletePolygons(PCB.IPCB_Board board, string[] addresses, Dictionary<string, JsonObject> observed, Action setter)
    {
        if (addresses.Length == 0)
            return;
        var native = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject")).Cast<PCB.IPCB_Polygon>().ToArray();
        foreach (var address in addresses)
        {
            if (!observed.TryGetValue(address, out var resource) || resource["resource_type"]?.GetValue<string>() != "polygon")
                throw new ApiException(422, "POLYGON_DELETE_OBSERVED_STATE_MISSING", address);
            var name = Required(resource["spec"]!.AsObject(), "name");
            var matches = native.Where(value => string.Equals(value.GetState_UniqueId(), "etch:" + address, StringComparison.Ordinal)
                || string.Equals(value.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).Distinct().ToArray();
            if (matches.Length != 1)
                throw new ApiException(409, "POLYGON_DELETE_IDENTITY_AMBIGUOUS", address, new
                {
                    name,
                    native_count = matches.Length
                });
            board.RemovePCBObject(matches[0]);
            setter();
        }
    }

    private static (Dictionary<string, PCB.IPCB_Polygon> Polygons, HashSet<string> Shelved) ApplyPolygonManager(
        PCB.IPCB_Board board, JsonObject resource, Dictionary<string, JsonObject> desired, Action setter)
    {
        var spec = resource["spec"]!.AsObject();
        var order = StringArray(spec, "order");
        var shelved = StringArray(spec, "shelved_polygon_addresses").ToHashSet(StringComparer.Ordinal);
        var objects = PcbRuleActions.Objects(board).Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject"))
            .Cast<PCB.IPCB_Polygon>().ToArray();
        var byUid = objects.Where(value => !string.IsNullOrWhiteSpace(value.GetState_UniqueId()))
            .GroupBy(value => value.GetState_UniqueId(), StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var byName = objects.GroupBy(value => value.GetState_Name() ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
        var resolved = new Dictionary<string, PCB.IPCB_Polygon>(StringComparer.Ordinal);
        for (var index = 0; index < order.Length; index++)
        {
            var address = order[index];
            var polygonResource = desired[address];
            var name = Required(polygonResource["spec"]!.AsObject(), "name");
            byUid.TryGetValue("etch:" + address, out var polygon);
            if (polygon is null && byName.TryGetValue(name, out var named) && named.Length == 1)
                polygon = named[0];
            if (polygon is null)
                throw new ApiException(422, "POLYGON_MANAGER_MEMBER_NOT_FOUND", address, new
                {
                    name
                });
            TraceStep("polygon-manager", address, "SetState_PourIndex");
            polygon.BeginModify();
            try
            {
                polygon.SetState_PourIndex(index + 1);
                if (!shelved.Contains(address))
                    polygon.SetState_CopperPourInvalid();
            }
            finally { polygon.EndModify(); }
            TraceStep("polygon-manager", address, "PcbPolygonNative.SetShelved");
            PcbPolygonNative.SetShelved(polygon, shelved.Contains(address));
            resolved[address] = polygon;
            setter();
        }
        return (resolved, shelved);
    }

    private static void FinalizePolygonShelving(Dictionary<string, PCB.IPCB_Polygon> polygons, HashSet<string> shelved, Action setter)
    {
        foreach (var (address, polygon) in polygons.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            TraceStep("polygon-shelving", address, "IsShelved/GetState_Poured readback");
            if (PcbPolygonNative.IsShelved(polygon) != shelved.Contains(address))
                throw new ApiException(422, "POLYGON_NATIVE_SHELVING_READBACK_MISMATCH", address);
            setter();
            if (!shelved.Contains(address) && !polygon.GetState_Poured())
                throw new ApiException(422, "POLYGON_NATIVE_REPOUR_INCOMPLETE", address);
        }
    }

    private static string[] StringArray(JsonObject value, string name)
    {
        var array = value[name]?.AsArray() ?? throw new ApiException(422, "ARRAY_REQUIRED", name);
        if (array.Any(item => item is null || !item.AsValue().TryGetValue<string>(out _)))
            throw new ApiException(422, "STRING_ARRAY_REQUIRED", name);
        return array.Select(item => item!.GetValue<string>()).ToArray();
    }

    private static void RequirePoint(JsonObject value, string name)
    {
        if (value[name] is not JsonArray pair || pair.Count != 2 || pair[0] is null || pair[1] is null
            || !pair[0]!.AsValue().TryGetValue<long>(out _) || !pair[1]!.AsValue().TryGetValue<long>(out _))
            throw new ApiException(422, "POINT_REQUIRED", name);
    }

    private static string NativeEndpointName(string address, Dictionary<string, JsonObject> desired)
    {
        const string marker = "/pad/";
        var index = address.LastIndexOf(marker, StringComparison.Ordinal);
        if (index <= 0)
            throw new ApiException(422, "XSIGNAL_ENDPOINT_ADDRESS_INVALID", address);
        var componentAddress = address[..index];
        var pad = address[(index + marker.Length)..].Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
        if (!desired.TryGetValue(componentAddress, out var component) || component["resource_type"]?.GetValue<string>() != "component")
            throw new ApiException(422, "XSIGNAL_ENDPOINT_COMPONENT_INVALID", address);
        return NativeMemberName(component, "component") + "-" + pad;
    }

    private static PCB.TRuleKind RuleKind(string enumName)
    {
        if (!Enum.TryParse<PCB.TRuleKind>(enumName, false, out var kind) || !PcbRuleActions.Kinds.Values.Contains(kind))
            throw new ApiException(409, "RULE_KIND_UNPROMOTED", enumName);
        return kind;
    }

    private static string RuleKindName(string enumName)
    {
        var kind = RuleKind(enumName);
        return PcbRuleActions.Kinds.Single(pair => pair.Value == kind).Key;
    }

    // One implementation for both writers (ruling main 05:29): rules in StackupTopologyPlan, native calls in PcbStackTopology.
    private static void ApplyStackTopology(PCB.IPCB_Board board, JsonObject[] desired, Action setter)
        => PcbStackTopology.Apply(board, desired.Select(LayerId).ToArray(), setter);

    private static void ConfigureStack(PCB.IPCB_Board board, JsonObject[] desired, Dictionary<string, string> netNames, Action setter)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var native = NativeLayers(stack);
        if (native.Length != desired.Length)
            throw new ApiException(422, "LAYER_STACK_COUNT_MISMATCH", "Native topology did not reach desired count.");
        for (var index = 0; index < desired.Length; index++)
        {
            var spec = desired[index];
            var layer = native[index];
            if (LayerId(layer) != LayerId(spec))
                throw new ApiException(422, "LAYER_STACK_ORDER_MISMATCH", "Native topology did not reach desired order.");
            var legacy = layer as PCB.IPCB_LayerObject ?? throw new ApiException(422, "LAYER_OBJECT_UNAVAILABLE", LayerId(layer).ToString());
            legacy.SetState_LayerName(Required(spec, "name"));
            setter();
            if (layer is PCB.IPCB_ElectricalLayer electrical && spec["copper_thickness_nm"]?.GetValue<long>() is long copper)
            {
                electrical.SetState_CopperThickness(NativeUnits.NanometersToCoord(copper));
                setter();
            }
            if (spec["dielectric"] is JsonObject dielectricSpec)
            {
                var dielectric = PCB.IPCB_LayerObject_V7Helper.Dielectric(layer) ?? throw new ApiException(422, "DIELECTRIC_NOT_AVAILABLE", Required(spec, "name"));
                dielectric.SetState_DielectricMaterial(Required(dielectricSpec, "material"));
                dielectric.SetState_DielectricHeight(NativeUnits.NanometersToCoord(Positive(dielectricSpec, "height_nm")));
                dielectric.SetState_DielectricConstant(Positive(dielectricSpec, "dielectric_constant_ppm") / 1_000_000d);
                var lossTangent = NonNegative(dielectricSpec, "loss_tangent_ppb") / 1_000_000_000d;
                dielectric.SetState_DielectricLossTangent(lossTangent);
                if (Math.Abs(dielectric.GetState_DielectricLossTangent() - lossTangent) > 1e-12)
                    throw new ApiException(422, "LOSS_TANGENT_NOT_WRITABLE", $"Altium kept loss tangent {dielectric.GetState_DielectricLossTangent()} on '{Required(spec, "name")}' after etch wrote {lossTangent}.",
                        new { layer = Required(spec, "name"), written = lossTangent, read_back = dielectric.GetState_DielectricLossTangent(), stage = "in-memory" });
                PCB.IPCB_DielectricLayerHelper.SetState_DielectricType(dielectric, (PCB.TDielectricType)RequiredInt(dielectricSpec, "type"));
                dielectric.SetState_IsStiffener(dielectricSpec["is_stiffener"]?.GetValue<bool>() ?? false);
                setter();
            }
            if (IsPlane(LayerId(layer)))
            {
                var address = spec["plane_net_address"]?.GetValue<string>();
                var netName = address is null ? "" : netNames[address];
                var layerId = PCB.IPCB_LayerObjectHelper.V7_LayerID(legacy);
                var oldNet = board.GetState_InternalPlaneNetName(layerId);
                board.SetState_InternalPlaneNetName(layerId, netName);
                board.InvalidatePlane((int)layerId.GetID());
                // The derived split-plane region(s) keep their own net: give them the plane net too (PLANE-NET1).
                PcbTopologyActions.SyncPlaneRegionNets(board, legacy.GetState_LayerName(), oldNet, netName);
                setter();
            }
        }
    }

    private static void ValidateDesiredLayers(JsonObject[] layers, Dictionary<string, string> netNames)
    {
        StackupTopologyPlan.RequireOrder(layers.Select(LayerId).ToArray(), PcbStackTopology.Top, PcbStackTopology.Bottom);
        for (var index = 0; index < layers.Length; index++)
        {
            var layer = layers[index];
            foreach (var required in new[] { "index", "layer_id", "name", "role", "copper_thickness_nm", "dielectric", "plane_net_address" })
                if (!layer.ContainsKey(required))
                    throw new ApiException(422, "LAYER_FIELD_MISSING", required, new
                    {
                        index
                    });
            if (layer["index"]?.GetValue<int>() != index)
                throw new ApiException(422, "LAYER_INDEX_INVALID", index.ToString());
            var id = LayerId(layer);
            if (!Enum.IsDefined(typeof(PCB.TV6_Layer), id))
                throw new ApiException(422, "LAYER_ID_INVALID", id.ToString());
            var role = Required(layer, "role");
            if ((role == "internal-plane") != IsPlane(id))
            {
                var expectedRole = IsPlane(id) ? "internal-plane" : "signal";
                throw new ApiException(422, "LAYER_ROLE_MISMATCH",
                    $"Layer '{Required(layer, "name")}' (layer_id {id}, {AltiumEnum.NameOf((PCB.TV6_Layer)id)}) needs role '{expectedRole}', not '{role}'. " +
                    "Internal planes (eV6_InternalPlane1..16) take role 'internal-plane' and a plane_net_address (the address of a net resource, or null for no net); every other copper layer takes 'signal'.",
                    new { name = Required(layer, "name"), layer_id = id, role, expected_role = expectedRole });
            }
            if (layer["copper_thickness_nm"]?.GetValue<long>() is long copper && copper <= 0)
                throw new ApiException(422, "COPPER_THICKNESS_INVALID", copper.ToString());
            if (layer["dielectric"] is JsonObject dielectric)
            {
                _ = Required(dielectric, "material");
                _ = Positive(dielectric, "height_nm");
                _ = Positive(dielectric, "dielectric_constant_ppm");
                var loss = NonNegative(dielectric, "loss_tangent_ppb");
                if (loss > 1_000_000_000L)
                    throw new ApiException(422, "LOSS_TANGENT_INVALID", loss.ToString());
                _ = RequiredInt(dielectric, "type");
            }
            var planeAddress = layer["plane_net_address"]?.GetValue<string>();
            if (planeAddress is not null && (!IsPlane(id) || !netNames.ContainsKey(planeAddress)))
                throw new ApiException(422, "PLANE_NET_ADDRESS_INVALID", planeAddress);
        }
    }

    private static PCB.IPCB_LayerObject_V7[] NativeLayers(PCB.IPCB_LayerStack_V7 stack)
    {
        var values = new List<PCB.IPCB_LayerObject_V7>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
            values.Add(layer);
        return [.. values];
    }

    private static int LayerId(PCB.IPCB_LayerObject_V7 layer) => (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
    private static int LayerId(JsonObject layer) => RequiredInt(layer, "layer_id");
    private static bool IsPlane(int id) => id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16");
    // Test hook (env only, like Fault): a private apply step, so INJECTED_FAULT is not listed among the action's errors.
    private static void ArrangeSaveFault(bool movedRoomsAndComponents)
    {
        if (movedRoomsAndComponents && Environment.GetEnvironmentVariable("ETCH_FAULT_ARRANGE_AFTER_SAVE") == "1")
            throw new ApiException(500, "INJECTED_FAULT", "ETCH_FAULT_ARRANGE_AFTER_SAVE: deliberate fault after the arrange save.");
    }
    /// <summary>H256: write each managed route's member delta after the component moves. A remove member removes every
    /// board-copper piece of its net it covers (PcbCopperApplyActions.Covers, 10 nm); a remove member that covers none
    /// means the board is not what the plan saw: ROUTE_MEMBER_NOT_FOUND, and the journal rollback restores move and
    /// copper together. Added members are created with the copper writer's props.</summary>
    private static void ApplyRoutes(PCB.IPCB_Board board, PCB.IPCB_ServerInterface server, JsonObject[] operations,
        Dictionary<string, JsonObject> desired, List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)> changed, Action fault)
    {
        if (operations.Length == 0)
            return;
        const long grid = 10;
        var objects = PcbTopologyActions.Objects(board);
        var nets = PcbCopperApplyActions.NetsOf(objects);
        string NetOf(string netAddress, string address)
        {
            if (!desired.TryGetValue(netAddress, out var net))
                throw new ApiException(422, "ROUTE_MEMBER_NET_UNKNOWN", "A route member names no net resource of the desired bundle.", new { address, net_address = netAddress });
            return NativeMemberName(net, "net");
        }
        JsonElement[] Kept(string address, JsonElement delta) => KeptMembers(desired[address], delta);
        var removed = new HashSet<PCB.IPCB_Primitive>();
        foreach (var operation in operations)
        {
            var address = operation["address"]!.GetValue<string>();
            var delta = JsonSerializer.SerializeToElement(operation["route_delta"], JsonOptions.Default);
            // Every member is on the route's own net (validated before any mutation).
            var net = NetOf(RouteWriterCore.NetOf(address), address);
            var removeMembers = delta.GetProperty("remove_members").EnumerateArray().ToArray();
            if (removeMembers.Length > 0)
            {
                // ROUTEW1G: one Board() read per route; one native per member, exact match first, never a kept member's copper.
                var rows = PcbCopperApplyActions.Board(board, objects, net).Where(row => !removed.Contains(row.Primitive)).ToArray();
                var matches = RouteRemovalMatch.Match(removeMembers, Kept(address, delta), rows.Select(row => row.Record).ToArray(),
                    (member, native) => PcbCopperApplyActions.Covers(member, native, grid), grid);
                for (var index = 0; index < removeMembers.Length; index++)
                    if (matches[index].Count == 0)
                        throw new ApiException(409, "ROUTE_MEMBER_NOT_FOUND", "A removed route member matches no native primitive: the board is not what the plan saw.", new
                        {
                            address, net, member = JsonNode.Parse(removeMembers[index].GetRawText())
                        });
                foreach (var primitive in matches.SelectMany(match => match).Select(index => rows[index].Primitive))
                {
                    removed.Add(primitive);
                    changed.Add(PcbCopperApplyActions.ChangedBox(primitive));
                    board.RemovePCBObject(primitive);
                    fault();
                }
            }
            foreach (var member in delta.GetProperty("add_members").EnumerateArray())
            {
                var family = member.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString()! : "";
                if (family is not ("track" or "arc" or "via"))
                    throw new ApiException(400, "ROUTE_SEGMENT_KIND_INVALID", family, new { address });
                var created = RoomActions.CreateGeometry(server, board, family, Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                    PcbCopperApplyActions.Props(member, net), nets);
                board.AddPCBObject(created);
                changed.Add(PcbCopperApplyActions.ChangedBox(created));
                if (family == "via")
                    RoomActions.ReassertViaTenting((PCB.IPCB_Via)created, member.TryGetProperty("tent_top", out var top) && top.ValueKind == JsonValueKind.True,
                        member.TryGetProperty("tent_bottom", out var bottom) && bottom.ValueKind == JsonValueKind.True);
                fault();
            }
        }
    }

    /// <summary>The desired route's members that stay (its segments minus the added members), as canonical members.</summary>
    private static JsonElement[] KeptMembers(JsonObject route, JsonElement delta)
    {
        var added = delta.GetProperty("add_members").EnumerateArray().Select(member => RouteWriterCore.SegmentKey(JsonNode.Parse(member.GetRawText())!.AsObject()))
            .GroupBy(key => key, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var kept = new List<JsonElement>();
        foreach (var segment in (route["segments"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var key = RouteWriterCore.SegmentKey(segment);
            if (added.TryGetValue(key, out var count) && count > 0)
                added[key] = count - 1;
            else
                kept.Add(JsonDocument.Parse(key).RootElement.Clone());
        }
        return kept.ToArray();
    }

    [ThreadStatic] private static Etch.ProviderData.ApplyStepTrace? currentTrace;
    /// <summary>POURCONV5: name the native step about to run (journal failed_step on an apply error).</summary>
    private static void TraceStep(string phase, string? address, string nativeCall) => currentTrace?.Step(phase, address, nativeCall);
    /// <summary>REPOURFAULT1: the design.pcb.apply fault points (test-only fault_after); any other name is refused.</summary>
    internal static readonly string[] FaultPoints = ["first-setter", "after-repour"];
    // Test hook (a private apply step, like ArrangeSaveFault): its test-only code is not listed among the action's errors.
    private static void AfterRepourNotReached(string? faultAfter)
    {
        if (faultAfter == "after-repour")
            throw new ApiException(500, "PCB_APPLY_FAULT_NOT_REACHED", "fault_after after-repour: repour_overlap repoured no pour, so the fault point was not reached.");
    }
    private static void Fault(ref int setters, string? faultAfter)
    {
        setters++;
        if (faultAfter == "first-setter" && setters == 1)
            throw new ApiException(500, "INJECTED_FAULT", "Deliberate board-state rollback fault after first native setter.");
    }
    private static Dictionary<string, JsonObject> Index(JsonObject collections) => collections.SelectMany(pair => pair.Value?.AsArray().OfType<JsonObject>() ?? []).ToDictionary(resource => resource["address"]!.GetValue<string>(), resource => resource, StringComparer.Ordinal);
    private static string RetentionHash(JsonObject resource)
    {
        var copy = resource.DeepClone().AsObject();
        foreach (var path in copy["ignore_changes"]?.AsArray().Select(value => value!.GetValue<string>()) ?? [])
            RemovePointer(copy, path);
        return DesignMerkle.QualifiedHash(copy);
    }
    private static void RemovePointer(JsonObject root, string pointer)
    {
        if (pointer.Length < 2 || pointer[0] != '/')
            throw new ApiException(422, "DESIGN_IGNORE_PATH_INVALID", "ignore_changes entries must be absolute JSON pointers.", new
            {
                pointer
            });
        var segments = pointer[1..].Split('/').Select(value => value.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
        JsonNode? parent = root;
        for (var index = 0; index < segments.Length - 1; index++)
        {
            parent = parent switch
            {
                JsonObject obj => obj[segments[index]],
                JsonArray array when int.TryParse(segments[index], out var offset) && offset >= 0 && offset < array.Count => array[offset],
                _ => null
            };
            if (parent is null)
                return;
        }
        if (parent is JsonObject objectParent)
            objectParent.Remove(segments[^1]);
        else if (parent is JsonArray arrayParent && int.TryParse(segments[^1], out var offset) && offset >= 0 && offset < arrayParent.Count)
            arrayParent.RemoveAt(offset);
    }
    private static void StampWrite(string path, JsonObject value)
    {
        value.Remove("content_hash");
        value["content_hash"] = DesignMerkle.QualifiedHash(value);
        DesignMerkle.WriteBomFree(path, value, true);
    }
    private static string QualifiedFileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    /// <summary>Shared write precondition for every action that writes a PcbDoc: refuses an open modified document and
    /// a read-only file before any Altium write call (a missing file is left to the caller, e.g. init creates it). Its
    /// codes are listed once in action-params.json "common_errors" (scripts/action_params.py COMMON_HELPERS), not per
    /// action; tests/test_pcbdoc_write_guard.py lists the callers.</summary>
    internal static void RequireWritablePcbDoc(IClient client, string path)
    {
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing to write an open modified PcbDoc; save or close it first.", new
            {
                path
            });
        // BOARDFIX1 (AUTH1LIVE): a read-only PcbDoc is refused before any Altium write call; writing it raised an
        // Altium Information modal that blocked the host.
        if (File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
            throw new ApiException(409, "PCBDOC_READ_ONLY", "The PcbDoc is read-only; clear the read-only attribute and run the action again.", new
            {
                path
            });
    }

    private static void Close(IClient client, string path)
    {
        for (var index = 0; index < 3; index++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    private static string Required(JsonElement value, string name) => JsonFields.String(value, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string Required(JsonObject value, string name) => value[name]?.GetValue<string>() is string text && text.Length > 0 ? text : throw new ApiException(422, "FIELD_REQUIRED", name);
    private static int RequiredInt(JsonObject value, string name) => value[name]?.GetValue<int>() is int number ? number : throw new ApiException(422, "INTEGER_REQUIRED", name);
    private static long Positive(JsonObject value, string name) => value[name]?.GetValue<long>() is long number && number > 0 ? number : throw new ApiException(422, "POSITIVE_INTEGER_REQUIRED", name);
    private static long NonNegative(JsonObject value, string name) => value[name]?.GetValue<long>() is long number && number >= 0 ? number : throw new ApiException(422, "NONNEGATIVE_INTEGER_REQUIRED", name);
    private static void RequireHash(string value, string name)
    {
        if (value.Length != 71 || !value.StartsWith("sha256:", StringComparison.Ordinal) || !value[7..].All(char.IsAsciiHexDigit))
            throw new ApiException(400, "INVALID_HASH", name);
    }
    private sealed record InputsValue(string Path, string DesiredRoot, string ObservedRoot, string PlanPath, string ApprovalRequestPath, string? ApprovalLedgerPath, string MigrationFingerprint,
        string StatePath, JsonObject State, bool ImportState);

    private static JsonObject StateInfo(string path, JsonObject state, string hash, int? rekeyedRows = null)
    {
        var info = new JsonObject { ["path"] = path, ["serial"] = ProjectStateCore.Serial(state), ["hash"] = hash };
        if (rekeyedRows is { } count)
            info["rekeyed_rows"] = count;  // state rows re-keyed from a legacy raw-outline fingerprint (POURCONV3)
        return info;
    }

    /// <summary>Rollback: the state file gets its exact previous bytes back (or is removed when there was none).</summary>
    private static void RestoreState(string path, byte[]? before)
    {
        if (before is null)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        else if (!File.Exists(path) || !File.ReadAllBytes(path).AsSpan().SequenceEqual(before))
            File.WriteAllBytes(path, before);
    }
}

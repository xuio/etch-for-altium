using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;
using EDP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// P13 system.script.apply (architecture invariant 10 as amended): a DelphiScript/VBScript/JScript file runs only when
/// its SHA-256 is on the host allowlist (instance root, script-allowlist.json; never the repo), under a sealed,
/// single-use approval of the exact plan (effect destructive, user step in restricted mode). Receipt: script hash,
/// entry, open-document pull before/after diff. Native route: process call ScriptingSystem:RunScript with parameters.
/// The pull covers only the projects the plan targets (the script project and the optional target project); every
/// covered document must lie under an allowed root. Other open workspace projects are never hashed, named or recorded
/// (count only), so a shared instance with a non-etch project open exposes nothing of it in a plan or receipt.
/// </summary>
internal static class SystemScriptActions
{
    internal const string AllowlistFile = "script-allowlist.json";
    /// <summary>Work-root folder of the per-job temporary script wrappers (job-&lt;id&gt;\EtchRun-&lt;12 hex&gt;.PrjScr).</summary>
    internal const string WrapperFolder = "_script-runs";
    internal const string PlanKind = "etch.system.script.plan/v1";
    /// <summary>The policy and provider a sealed script decision binds (plan.approve -> apply); a plan written under
    /// another policy or provider is stale at apply.</summary>
    internal static readonly string PolicyHash = ProviderDocuments.QualifiedHash(new JsonObject { ["schema"] = "org.etch.system-script-policy", ["version"] = "1.0.0", ["minimum_approval_tier"] = "top", ["allowlist"] = "host script-allowlist.json by script sha256, re-read at apply", ["approval"] = "sealed single-use operator approval of the exact plan", ["scope"] = "targeted projects under allowed roots; other open projects counted only", ["ui_automation"] = false });
    internal static readonly string ProviderFingerprint = ProviderDocuments.QualifiedHash(new JsonObject { ["provider"] = "org.etch.system-script", ["version"] = "1.1.0", ["native_route"] = "process ScriptingSystem:RunScript (ProjectName, ProcName); standalone script in a temporary single-member .PrjScr", ["ui_automation"] = false, ["dialog_policy"] = "script Error TMessageForm only, OK by BM_CLICK" });
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pas"] = "DelphiScript", [".vbs"] = "VBScript", [".js"] = "JScript"
    };

    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.script.plan params", "script_path", "entry", "script_project_path", "target_project_path", "plan_path");
        var config = ServerConfig.Load();
        var script = config.RequireAllowedPath(Required(parameters, "script_path"));
        var entry = RequireEntry(Required(parameters, "entry"));
        var project = parameters.TryGetProperty("script_project_path", out var p) && p.ValueKind == JsonValueKind.String ? config.RequireAllowedPath(p.GetString()!) : null;
        var target = parameters.TryGetProperty("target_project_path", out var t) && t.ValueKind == JsonValueKind.String ? config.RequireAllowedPath(t.GetString()!) : null;
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        if (!File.Exists(script)) throw new ApiException(404, "SCRIPT_FILE_NOT_FOUND", script);
        if (!Languages.TryGetValue(Path.GetExtension(script), out var language))
            throw new ApiException(400, "SCRIPT_LANGUAGE_UNSUPPORTED", Path.GetExtension(script), new { supported = Languages.Keys.ToArray() });
        var hash = Sha256(script);
        RequireAllowlisted(hash);
        var (before, others) = Pull(client, config, project, target);
        var plan = new JsonObject
        {
            ["kind"] = PlanKind, ["action"] = "system.script.apply", ["script_path"] = script, ["script_sha256"] = hash,
            ["entry"] = entry, ["language"] = language, ["script_project_path"] = project,
            ["script_project_sha256"] = project is null ? null : Sha256(project), ["target_project_path"] = target,
            ["documents_before"] = before, ["other_open_projects"] = others,
            // Shared plan shape (plan.review / plan.approve): one script.run operation, tier top, bound hashes.
            ["operations"] = new JsonArray(new JsonObject
            {
                ["op"] = "script.run", ["risk"] = "script-execution", ["required_tier"] = "top", ["script_sha256"] = hash,
                ["entry"] = entry, ["language"] = language, ["script_project_sha256"] = project is null ? null : Sha256(project),
                ["target_project_path"] = target
            }),
            ["blockers"] = new JsonArray(), ["required_tier"] = "top", ["policy_hash"] = PolicyHash,
            ["provider_fingerprint"] = ProviderFingerprint,
            ["summary"] = new JsonObject { ["operation_count"] = 1, ["blocker_count"] = 0, ["required_tier"] = "top" }
        };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        File.WriteAllText(planPath, plan.ToJsonString(JsonOptions.Indented));
        return new { plan_path = planPath, plan_hash = plan["content_hash"]!.GetValue<string>(), script_sha256 = hash, entry, language, approval = "required (destructive)", required_tier = "top" };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "system.script.apply params", "plan_path", "expected_plan_hash", "approval_path", "attribution_ledger_path", "receipt_path");
        ApprovalAttributionActions.Preflight(parameters);   // approval-input errors before any plan, hash or native step
        var config = ServerConfig.Load();
        var planPath = config.RequireAllowedPath(Required(parameters, "plan_path"));
        var receiptPath = config.RequireAllowedPath(Required(parameters, "receipt_path"));
        var expected = Required(parameters, "expected_plan_hash");
        var plan = JsonNode.Parse(File.ReadAllText(planPath))?.AsObject() ?? throw new ApiException(400, "SCRIPT_PLAN_INVALID", planPath);
        var saved = plan["content_hash"]?.GetValue<string>();
        plan.Remove("content_hash");
        if (!FileSha256.Matches(expected, saved) || !FileSha256.Matches(expected, ProviderDocuments.QualifiedHash(plan)) || plan["kind"]?.GetValue<string>() != PlanKind
            || plan["policy_hash"]?.GetValue<string>() != PolicyHash || plan["provider_fingerprint"]?.GetValue<string>() != ProviderFingerprint)
            throw new ApiException(409, "SCRIPT_PLAN_STALE", "The saved plan is not the expected plan.", new { expected, saved });
        plan["content_hash"] = saved;
        var script = config.RequireAllowedPath(plan["script_path"]!.GetValue<string>());
        var planned = plan["script_sha256"]!.GetValue<string>();
        var actual = File.Exists(script) ? Sha256(script) : "missing";
        if (actual != planned)
            throw new ApiException(409, "SCRIPT_HASH_MISMATCH", "The script changed after planning; re-plan and re-approve.", new { planned, actual });
        RequireAllowlisted(actual);   // re-read: a hash removed from the host allowlist after approval no longer runs
        var plannedProject = plan["script_project_path"]?.GetValue<string>();
        if (plannedProject is not null && Sha256(config.RequireAllowedPath(plannedProject)) != plan["script_project_sha256"]?.GetValue<string>())
            throw new ApiException(409, "SCRIPT_PROJECT_HASH_MISMATCH", plannedProject);
        var target = plan["target_project_path"]?.GetValue<string>() is { } plannedTarget ? config.RequireAllowedPath(plannedTarget) : null;
        var attribution = ApprovalAttributionActions.Require(parameters, plan);   // always: no canary shortcut for scripts
        var entry = RequireEntry(plan["entry"]!.GetValue<string>());
        // A standalone script runs as Document1 of a temporary single-member .PrjScr (RunScript without a ProjectName raised
        // the 'Error' modal and hung the job live). The wrapper lives in this run's own scratch folder under the instance work
        // root and names the script by absolute path: nothing is written into the script's folder (ruling main 10:23). The
        // reloadable Worker has no job id, so the folder is per run (run-<32 hex>). Closed and removed after, also on failure.
        string? wrapperPath = null;
        if (plannedProject is null)
        {
            var scratch = Path.Combine(ServerConfig.DailyWorkRoot, WrapperFolder, "run-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(scratch);
            wrapperPath = Path.Combine(scratch, "EtchRun-" + Guid.NewGuid().ToString("N")[..12] + ".PrjScr");
            File.WriteAllText(wrapperPath, ScriptReceiptCore.WrapperProject(Path.GetFullPath(script)));
        }
        // The project RunScript opens: the planned script project, else this run's wrapper.
        var project = plannedProject ?? wrapperPath!;
        try
        {
            // RunScript opens the script project and its members: leased here, the lifecycle closes them as job-owned; a member
            // outside every allowed root is refused before the run, and any other document the script opens stays unexpected.
            // The wrapper is leased like a planned project and released (closed unmodified) + deleted with its run folder below.
            AutomationModule.LeaseDocumentPaths(ScriptDocuments(script, project));
            var (before, othersBefore) = Pull(client, config, plannedProject, target);
            var processParameters = "ProjectName=" + project + "|" + "ProcName=" + script + ">" + entry;
            string? error = null;
            ActionDialogPolicy.Event? runtimeError = null;
            // A run-time error in the script raises the same one-button 'Error' TMessageForm (~3.6 s after the start, live):
            // only that audited profile is allowed, its OK is pressed by BM_CLICK (WM_CLOSE left the job running); any other
            // window fails the action as before.
            using (var policy = ActionDialogPolicy.Start("system.script.apply", ScriptErrorOnly, TimeSpan.FromSeconds(600)))
            {
                try { NativeProcessPolicy.Dispatch(client, "ScriptingSystem:RunScript", ref processParameters, null); }
                catch (Exception e) when (e is not ApiException) { error = e.Message; }
                runtimeError = policy.Complete(TimeSpan.FromMilliseconds(500)).FirstOrDefault(value => value.Status == "handled");
            }
            if (runtimeError is not null) error ??= "The script raised a run-time error; Altium's Error message was acknowledged (OK).";
            var (after, othersAfter) = Pull(client, config, plannedProject, target);
            var receipt = new JsonObject
            {
                ["kind"] = "etch.system.script.apply.receipt/v1", ["plan_hash"] = expected, ["script_path"] = script,
                ["script_sha256"] = actual, ["entry"] = entry, ["language"] = plan["language"]?.DeepClone(),
                ["native_route"] = "process ScriptingSystem:RunScript (ProjectName, ProcName); no UI input but the declared Error OK",
                ["script_wrapper"] = wrapperPath is null ? null : new JsonObject { ["path"] = wrapperPath, ["lifetime"] = "created for this run; closed (never saved) and deleted after it" },
                ["process_error"] = error,
                ["runtime_error_dialog"] = runtimeError is null ? null : new JsonObject
                {
                    ["identity_alias"] = runtimeError.DeclaredIdentityAlias, ["dialog_class"] = runtimeError.DialogClass,
                    ["dialog_title"] = runtimeError.DialogTitle, ["control"] = runtimeError.ControlText, ["route"] = "BM_CLICK",
                    ["observed_utc"] = runtimeError.ObservedUtc.ToString("O")
                },
                ["documents"] = Diff(before, after),
                ["other_open_projects"] = new JsonObject { ["before"] = othersBefore, ["after"] = othersAfter }
            };
            ApprovalAttributionActions.Attach(receipt, attribution);
            receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
            File.WriteAllText(receiptPath, receipt.ToJsonString(JsonOptions.Indented));
            ApprovalAttributionActions.Commit(attribution, "system.script.apply:" + receiptPath, receipt["content_hash"]!.GetValue<string>());
            if (runtimeError is not null)
                throw new ApiException(422, "SCRIPT_RUNTIME_ERROR", error!, new { receipt_path = receiptPath, documents = receipt["documents"]?.DeepClone() });
            if (error is not null) throw new ApiException(422, "SCRIPT_PROCESS_FAILED", error, new { receipt_path = receiptPath });
            return new { receipt_path = receiptPath, script_sha256 = actual, entry, documents = receipt["documents"] };
        }
        finally
        {
            if (wrapperPath is not null) RemoveWrapper(client, wrapperPath);
        }
    }

    private const string ScriptErrorAlias = "sha256:f54db8d227ee6ba57473318125200bcc7029bfd5f59762def3d1d6013c90d31c";
    /// <summary>The one dialog system.script.apply may answer (grant H88, main): Altium's one-button 'Error' message, OK.</summary>
    internal static readonly ActionDialogPolicy.Allow[] ScriptErrorOnly =
        [new(ScriptErrorAlias, "TMessageForm", "Error", "TXPBitBtn", "OK")];

    /// <summary>Close the temporary wrapper project if Altium holds it unmodified (never saves), then delete the file.</summary>
    private static bool RemoveWrapper(IClient client, string path)
    {
        try
        {
            if (IClientHelper.GetDocumentByPath(client, path) is { } open && !open.GetModified())
                IClientHelper.CloseDocument(client, open);
        }
        catch (Exception) { }   // the lifecycle still closes a leased document after the job
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        // The job scratch folder holds only the wrapper (and whatever Altium dropped beside it): removed when empty.
        try { if (Path.GetDirectoryName(path) is { } folder && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
        return !File.Exists(path);
    }

    /// <summary>The documents RunScript opens: the script, and with a script project the project file and its members.</summary>
    internal static string[] ScriptDocuments(string script, string? project) =>
        project is null ? [script] : [script, project, .. ValidationFindingsCore.ProjectDocuments(File.ReadAllText(project), project)];

    internal static IReadOnlySet<string> LoadAllowlist()
    {
        var path = Path.Combine(ServerConfig.Root, AllowlistFile);
        if (!File.Exists(path))
            throw new ApiException(403, "SCRIPT_ALLOWLIST_ABSENT", "No host script allowlist; system.script.apply refuses every script.", new { expected_file = AllowlistFile });
        string[] hashes;
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new ApiException(403, "SCRIPT_ALLOWLIST_INVALID", AllowlistFile);
            hashes = (root["sha256"] as JsonArray ?? throw new ApiException(403, "SCRIPT_ALLOWLIST_INVALID", AllowlistFile))
                .Select(n => n?.GetValue<string>()?.ToLowerInvariant() ?? "").ToArray();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            throw new ApiException(403, "SCRIPT_ALLOWLIST_INVALID", "The host script allowlist is not {\"sha256\": [\"<64 hex>\", ...]}.");
        }
        if (hashes.Any(h => h.Length != 64 || !h.All(Uri.IsHexDigit)))
            throw new ApiException(403, "SCRIPT_ALLOWLIST_INVALID", "Entries must be 64-hex SHA-256 values.");
        return hashes.ToHashSet(StringComparer.Ordinal);
    }

    private static void RequireAllowlisted(string hash)
    {
        if (!LoadAllowlist().Contains(hash))
            throw new ApiException(403, "SCRIPT_NOT_ALLOWLISTED", "The script hash is not on the host allowlist.", new { script_sha256 = hash });
    }

    private static string RequireEntry(string entry) =>
        entry.Length is > 0 and <= 128 && (char.IsLetter(entry[0]) || entry[0] == '_') && entry.All(c => char.IsLetterOrDigit(c) || c == '_')
            ? entry : throw new ApiException(400, "SCRIPT_ENTRY_INVALID", "entry must be a plain procedure identifier.");

    /// <summary>
    /// Pull of the targeted projects only. A workspace project whose path is not one of <paramref name="targets"/> is
    /// skipped unread (only counted): its documents are never enumerated, hashed or named. A covered document outside
    /// every allowed root refuses (403 SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS, details name the targeted project and the
    /// document index only), before any native step.
    /// </summary>
    private static (JsonArray Rows, int OtherOpenProjects) Pull(IClient client, ServerConfig config, params string?[] targets)
    {
        var rows = new JsonArray();
        var others = 0;
        var covered = targets.OfType<string>().ToArray();
        var workspace = (IWorkspace)(object)(DXP.GlobalVars.DXPWorkSpace ?? throw new ApiException(503, "WORKSPACE_UNAVAILABLE", ""));
        for (var i = 0; i < workspace.DM_ProjectCount(); i++)
        {
            var project = workspace.DM_Projects(i);
            var target = covered.FirstOrDefault(c => SamePath(project.DM_ProjectFullPath(), c));
            if (target is null) { others++; continue; }   // not targeted: never enumerated, hashed or named
            for (var j = 0; j < project.DM_LogicalDocumentCount(); j++)
            {
                var path = project.DM_LogicalDocuments(j).DM_FullPath();
                try { path = config.RequireAllowedPath(path); }
                catch (ApiException)
                {
                    throw new ApiException(403, "SCRIPT_SCOPE_OUTSIDE_ALLOWED_ROOTS", "A document of a targeted project lies outside every allowed root; the script is not planned or run.",
                        new { project = target, document_index = j });
                }
                rows.Add(DocumentRow(client, path));
            }
        }
        return (rows, others);
    }

    /// <summary>One Pull row: file hash, modified flag and, when open in memory, primitive count + fingerprint.</summary>
    private static JsonObject DocumentRow(IClient client, string path)
    {
        var open = IClientHelper.GetDocumentByPath(client, path);
        return ScriptReceiptCore.Row(path, File.Exists(path) ? Sha256(path) : null, open?.GetModified() == true, open is null ? null : PrimitiveKeys(path));
    }

    private static bool SamePath(string? candidate, string target)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !Path.IsPathFullyQualified(candidate)) return false;
        try { return string.Equals(Path.GetFullPath(candidate), target, StringComparison.OrdinalIgnoreCase); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    internal static JsonObject Diff(JsonArray before, JsonArray after) => ScriptReceiptCore.Diff(before, after);

    // Kinds keyed by raw stored text: the ISch_Label family (labels, net labels, power ports, parameters,
    // designators, off-sheet connectors) and the ISch_TextFrame family (text frames, notes). Object id check,
    // not a type test: Altium COM objects answer every type test with yes.
    private static readonly string[] RawTextKinds = SchTextIdentity.KeyKinds;

    /// <summary>
    /// Raw geometry of a non-text SCH object for its receipt key (SCRIPT-FP-GEOM): vertex list of wires, buses,
    /// polylines, polygons, harness wires, signal harnesses, blankets and beziers (control points); corner of lines, bus
    /// entries, rectangles, compile masks and images; corner + corner radii of round rectangles; radii and angles of arcs
    /// and pies (centre = location); radii of ellipses (SCH has no separate circle kind: a circle is an eEllipse).
    /// Null for other kinds (location + identifier only) or when the read fails (SCRIPT-GEOM2).
    /// </summary>
    private static string? SchGeometry(SCH.ISch_BasicContainer value)
    {
        try
        {
            return AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) switch
            {
                "eWire" or "eBus" or "ePolyline" or "ePolygon" or "eHarnessWire" or "eBlanket" or "eBezier" => ScriptReceiptCore.SchGeometry(
                    Enumerable.Range(1, ((SCH.ISch_Polygon)value).GetState_VerticesCount())
                        .Select(i => SCH.ISch_PolygonHelper.GetState_Vertex((SCH.ISch_Polygon)value, i)).Select(p => (p.X, p.Y)).ToArray()),
                "eSignalHarness" when value is SCHInterfaces.ISchSignalHarness signal => ScriptReceiptCore.SchGeometry(
                    Enumerable.Range(1, signal.GetState_VerticesCount()).Select(i => signal.GetState_Vertex(i)).Select(p => (p.X, p.Y)).ToArray()),
                "eLine" or "eBusEntry" => Corner(SCH.ISch_LineHelper.GetState_Corner((SCH.ISch_Line)value)),
                "eRectangle" or "eCompileMask" or "eImage" => Corner(SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value)),
                "eRoundRectangle" => Corner(SCH.ISch_RectangleHelper.GetState_Corner((SCH.ISch_Rectangle)value),
                    ((SCH.ISch_RoundRectangle)value).GetState_CornerXRadius(), ((SCH.ISch_RoundRectangle)value).GetState_CornerYRadius()),
                "eArc" or "ePie" => ScriptReceiptCore.SchGeometry([], ((SCH.ISch_Arc)value).GetState_Radius(), ((SCH.ISch_Arc)value).GetState_StartAngle(), ((SCH.ISch_Arc)value).GetState_EndAngle()),
                "eEllipticalArc" => ScriptReceiptCore.SchGeometry([], ((SCH.ISch_Arc)value).GetState_Radius(), ((SCH.ISch_EllipticalArc)value).GetState_SecondaryRadius(), ((SCH.ISch_Arc)value).GetState_StartAngle(), ((SCH.ISch_Arc)value).GetState_EndAngle()),
                "eEllipse" => ScriptReceiptCore.SchGeometry([], ((SCH.ISch_Ellipse)value).GetState_Radius(), ((SCH.ISch_Ellipse)value).GetState_SecondaryRadius()),
                _ => null
            };
        }
        catch (Exception e) when (e is InvalidCastException or System.Runtime.InteropServices.COMException) { return null; }

        static string Corner(DXP.Point corner, params double[] radii) => ScriptReceiptCore.SchGeometry([(corner.X, corner.Y)], radii);
    }

    /// <summary>
    /// Per-primitive keys of a SchDoc/PcbDoc that is already open in memory (fresh iterator walk, no walk cache; nothing
    /// is opened, saved or flagged). They feed the row's primitive count + fingerprint, so an edit made without
    /// PreProcess/PostProcess (bytes and modified flag unchanged) still shows as changed. Null for other kinds.
    /// </summary>
    private static List<string>? PrimitiveKeys(string path)
    {
        var keys = new List<string>();
        if (path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
        {
            var schematic = SCH.GlobalVars.SchServer is { } sch ? SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(sch, path) : null;
            var iterator = schematic is null ? null : SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
            if (iterator is null) return null;
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var at = value is SCHInterfaces.IGraphicalObject graphical ? graphical.GetState_Location() : default;
                    // Raw stored text ("=CurrentTime"), never the evaluated identifier/description (volatile on an unchanged sheet).
                    var raw = AltiumCast.IsSch(value, RawTextKinds) ? ((SCH.ISch_GraphicalObject)value).GetState_Text() : null;
                    keys.Add(ScriptReceiptCore.SchKey(FormattableString.Invariant($"{value.Internal_GetState_ObjectId()}"), value.GetState_UniqueId(), at.X, at.Y, raw is null ? value.GetState_IdentifierString() : null, raw, raw is null ? SchGeometry(value) : null));
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic!, ref owned); }
            return keys;
        }
        if (path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
        {
            var board = PCB.GlobalVars.PCBServer is { } pcb ? PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(pcb, path) : null;
            var iterator = board is null ? null : PCB.IPCB_BoardHelper.BoardIterator_Create(board);
            if (iterator is null) return null;
            try
            {
                iterator.SetState_FilterAll();
                for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                {
                    var r = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
                    keys.Add(FormattableString.Invariant($"{value.Internal_GetState_ObjectID()}|{value.GetState_UniqueId()}|{value.Internal_GetState_Layer()}|{r.X1},{r.Y1},{r.X2},{r.Y2}"));
                }
            }
            finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board!, ref owned); }
            return keys;
        }
        return null;
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string Required(JsonElement parameters, string name) =>
        parameters.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}

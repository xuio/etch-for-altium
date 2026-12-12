using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using DXP;

namespace Etch.Plugin;

/// <summary>design.pcb.copper.apply: the native half of a copper IR plan write (host side: copper_apply.py).
/// Write mode deletes the board copper covered by each net's remove_members, creates add_members through the typed
/// object factory, saves, reopens and returns the touched nets' copper rows; any failure restores the backup
/// byte-exactly. Rollback mode restores that backup when the host's normalized readback differs from desired.
/// Candidate (canary/daily work root) targets only.</summary>
internal static class PcbCopperApplyActions
{
    /// <summary>Report mode returns at most this many new DRC rows; counts per rule stay complete.</summary>
    internal const int ReportRowLimit = 2000;

    internal static object Apply(IClient client, JsonElement parameters)
    {
        // One param list for both modes: write (plan_hash, nets, ...) and rollback (rollback_backup, restore_sha256).
        JsonFields.Only(parameters, "design.pcb.copper.apply params", "path", "expected_sha256", "plan_hash", "nets_hash", "grid_nm", "nets", "drc", "drc_allowed_new", "drc_mode", "drc_accepted", "rollback_backup", "restore_sha256", "preflight", "fault_after");
        if (JsonFields.Bool(parameters, "preflight", false))
        {
            // Allowed-path + candidate rule only: no document lookup or open, no hash, no write. The host runs this
            // before its scoped re-pull so a refused board is never opened and gets no pull bundle beside it.
            foreach (var property in parameters.EnumerateObject())
                if (property.Name is not ("path" or "preflight"))
                    throw new ApiException(400, "COPPER_PREFLIGHT_PARAM_INVALID", property.Name + " is not a preflight parameter");
            var checkedPath = ServerConfig.Load().RequireAllowedPath(PcbTopologyActions.Required(parameters, "path"));
            RequireCandidate(checkedPath);
            return new { status = "preflight_ok", path = checkedPath, candidate_target = true };
        }
        if (JsonFields.String(parameters, "rollback_backup") is not null)
            return RestoreBackup(client, parameters);
        // Guard before any document work: a non-allowed or non-candidate board is refused without being opened.
        RequireCandidate(ServerConfig.Load().RequireAllowedPath(PcbTopologyActions.Required(parameters, "path")));
        if (JsonFields.String(parameters, "restore_sha256") is not null)
            throw new ApiException(400, "COPPER_ROLLBACK_BACKUP_REQUIRED", "restore_sha256 needs rollback_backup");
        var planHash = PcbTopologyActions.Required(parameters, "plan_hash");
        var grid = JsonFields.Long(parameters, "grid_nm", 10);
        if (grid < 1)
            throw new ApiException(400, "GRID_INVALID", grid.ToString());
        var checkDrc = JsonFields.Bool(parameters, "drc", true);
        var allowedNew = checked((int)JsonFields.Long(parameters, "drc_allowed_new", 0));
        if (allowedNew < 0)
            throw new ApiException(400, "COPPER_DRC_ALLOWED_INVALID", allowedNew.ToString());
        // H172: "gate" (default for direct callers) refuses and restores on new rows beyond drc_allowed_new; "report"
        // keeps the verified write and returns the full new-row list (up to ReportRowLimit) for the host to judge.
        var drcMode = JsonFields.String(parameters, "drc_mode") ?? "gate";
        if (drcMode is not ("gate" or "report"))
            throw new ApiException(400, "COPPER_DRC_MODE_INVALID", drcMode);
        if (drcMode == "report" && parameters.TryGetProperty("drc_allowed_new", out _))
            throw new ApiException(400, "COPPER_DRC_MODE_CONFLICT", "drc_allowed_new applies to drc_mode gate only");
        // REMOVE-RESET2 rollback canary: "drc" throws after the after-pass guard DRC (written, saved, reopened, DRC
        // markers reset), so the byte-exact rollback runs on a board that just had a full DRC pass. Needs drc true.
        var fault = JsonFields.String(parameters, "fault_after");
        if (fault is not null && (fault != "drc" || !checkDrc))
            throw new ApiException(400, "COPPER_FAULT_AFTER_INVALID", "fault_after accepts only \"drc\" (rollback canary) and needs drc true.", new { fault_after = fault, drc = checkDrc });
        var accepted = AcceptedEntries(parameters);
        var specs = PcbTopologyActions.Array(parameters, "nets");
        if (specs.Length == 0)
            throw new ApiException(400, "COPPER_NETS_REQUIRED", "nets");
        // COPPER-PLANHASH1 (H215): recompute the wire-nets hash (host copper_apply.nets_hash, DesignMerkle canonical form)
        // from the nets received and refuse a mismatch before the board is opened, so no write can follow.
        var netsHash = PcbTopologyActions.Required(parameters, "nets_hash");
        var (actualNetsHash, netsHashCode) = Etch.ProviderData.CopperNetsHash.Check(parameters.GetProperty("nets"), netsHash);
        if (netsHashCode is not null)
            throw new ApiException(409, "COPPER_PLAN_HASH_MISMATCH", "nets_hash does not match the nets received; nothing was written.", new { nets_hash = netsHash, actual_nets_hash = actualNetsHash, plan_hash = planHash });
        var expectedSha256 = PcbTopologyActions.Required(parameters, "expected_sha256");
        var context = PcbTopologyActions.Open(client, parameters, true);
        PcbTopologyActions.GuardHash(context.Path, expectedSha256);
        var objects = PcbTopologyActions.Objects(context.Board);
        var nets = NetsOf(objects);
        List<(string Net, PCB.IPCB_Primitive[] Remove, JsonElement[] Add, int Before)> Resolve(PCB.IPCB_Primitive[] objects, Dictionary<string, PCB.IPCB_Net> nets)
        {
            var plans = new List<(string Net, PCB.IPCB_Primitive[] Remove, JsonElement[] Add, int Before)>();
            foreach (var spec in specs)
            {
                JsonFields.Only(spec, "net", "net", "remove_members", "add_members");
                var name = PcbTopologyActions.Required(spec, "net");
                if (!nets.TryGetValue(name, out var net))
                    throw new ApiException(404, "COPPER_NET_NOT_FOUND", name);
                if (plans.Any(row => string.Equals(row.Net, net.GetState_Name(), StringComparison.OrdinalIgnoreCase)))
                    throw new ApiException(400, "COPPER_NET_DUPLICATE", name);
                var board = Board(context.Board, objects, net.GetState_Name());
                var remove = new HashSet<PCB.IPCB_Primitive>();
                foreach (var member in PcbTopologyActions.Array(spec, "remove_members"))
                {
                    var covered = board.Where(row => Covers(member, row.Record, grid)).Select(row => row.Primitive).ToArray();
                    // A remove member that covers no native piece means the board is not what the plan saw: refuse.
                    if (covered.Length == 0)
                        throw new ApiException(409, "COPPER_REMOVE_UNMATCHED", "A remove member matches no native primitive on " + name, new { net = name, member });
                    remove.UnionWith(covered);
                }
                var add = PcbTopologyActions.Array(spec, "add_members");
                foreach (var member in add)
                {
                    if (Kind(member) is not ("track" or "arc" or "via"))
                        throw new ApiException(400, "COPPER_MEMBER_KIND_INVALID", Kind(member) ?? "");
                    foreach (var side in new[] { "tent_top", "tent_bottom" })
                        if (member.TryGetProperty(side, out var tent) && (Kind(member) != "via" || tent.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                            throw new ApiException(400, "COPPER_VIA_TENT_INVALID", $"{side} must be a boolean on a via member", new { net = name, member });
                }
                plans.Add((net.GetState_Name(), remove.ToArray(), add, board.Count));
            }
            return plans;
        }
        var plans = Resolve(objects, nets);
        var drcBefore = checkDrc ? PcbTopologyActions.DrcRows(client, context.Path, "copper-before") : null;
        if (drcBefore is not null)
        {
            // BATCH-FIX6G: the DRC destroys objects of a walk taken before it (its violation objects among them):
            // jobs 680526c1 + d959838c failed "Object accessed after being destroyed", the same apply without the DRC
            // passed (d953f9ec). Walk the board again and resolve the plan, the nets and the pours from that walk.
            objects = Step("rewalk", () => PcbTopologyActions.Objects(context.Board));
            nets = NetsOf(objects);
            plans = Resolve(objects, nets);
        }
        var backup = PcbTopologyActions.Backup(context.Path);
        var input = PcbTopologyActions.Hash(context.Path);
        var changes = new List<object>();
        var tentTraces = new List<(string Net, PCB.IPCB_Via Via, int X, int Y, bool? Top, bool? Bottom, JsonArray Stages)>();
        // BATCH-FIX6: the pours on the board before the write (read from the post-DRC walk; the write adds or removes
        // only tracks/arcs/vias) and the boxes of every removed and created primitive.
        var pours = Step("pour_scan", () => objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("ePolyObject")).Cast<PCB.IPCB_Polygon>().ToList());
        var changed = new List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)>();
        JsonArray repoured = [];
        try
        {
            Step("write", () =>
            {
            context.Server.PreProcess();
            try
            {
                foreach (var plan in plans)
                {
                    foreach (var primitive in plan.Remove)
                    {
                        changed.Add(ChangedBox(primitive));
                        context.Board.RemovePCBObject(primitive);
                    }
                    foreach (var member in plan.Add)
                    {
                        var family = Kind(member)!;
                        var created = RoomActions.CreateGeometry(context.Server, context.Board, family, Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), Props(member, plan.Net), nets);
                        bool? top = member.TryGetProperty("tent_top", out var t) ? t.GetBoolean() : null, bottom = member.TryGetProperty("tent_bottom", out var b) ? b.GetBoolean() : null;
                        var tented = family == "via" && created is PCB.IPCB_Via v && (top is not null || bottom is not null) ? v : null; // kind fixed by the member kind: CreateGeometry("via") makes a via
                        var stages = new JsonArray();
                        if (tented is not null)
                            stages.Add(RoomActions.ViaTentState(tented, "configured"));
                        context.Board.AddPCBObject(created);
                        changed.Add(ChangedBox(created));
                        if (tented is not null)
                        {
                            stages.Add(RoomActions.ViaTentState(tented, "added"));
                            RoomActions.ReassertViaTenting(tented, top, bottom);
                            stages.Add(RoomActions.ViaTentState(tented, "reasserted"));
                            tentTraces.Add((plan.Net, tented, tented.GetState_XLocation(), tented.GetState_YLocation(), top, bottom, stages));
                        }
                    }
                    changes.Add(new { net = plan.Net, removed_native = plan.Remove.Length, created = plan.Add.Length });
                }
            }
            finally { context.Server.PostProcess(); }
            });
            // BATCH-FIX6: repour every pour whose outline box overlaps the changed copper (same layer; a via touches every
            // layer) before the save, so the saved board and the DRC below see poured copper that matches the new tracks.
            repoured = Step("repour", () => RepourOverlapping(context.Board, pours, changed));
            foreach (var trace in tentTraces)
                trace.Stages.Add(RoomActions.ViaTentState(trace.Via, "post_process"));
            Step("save_reopen", () => PcbTopologyActions.SaveReopen(client, context));
            var (persisted, after) = Step("readback", () =>
            {
                var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(context.Server, context.Path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", context.Path);
                return (board, PcbTopologyActions.Objects(board));
            });
            var rows = new JsonArray();
            var differences = new List<object>();
            foreach (var plan in plans)
            {
                var copper = Board(persisted, after, plan.Net);
                var expected = plan.Before - plan.Remove.Length + plan.Add.Length;
                if (copper.Count != expected)
                    differences.Add(new { net = plan.Net, expected_native = expected, actual_native = copper.Count });
                rows.Add(new JsonObject { ["net"] = plan.Net, ["segments"] = new JsonArray(after.Where(value => IsRoute(value) && string.Equals(RoomActions.NetName(value), plan.Net, StringComparison.OrdinalIgnoreCase)).Select(value => (JsonNode?)PcbMirrorActions.RouteSegment(persisted, value, plan.Net)).ToArray()) });
            }
            if (differences.Count > 0)
                throw new ApiException(422, "COPPER_READBACK_MISMATCH", "The written copper did not survive save/close/reopen.", new { differences });
            // TENT-FIX1B: every requested via tent must read back on the reopened board (fail closed, with the stage trace).
            var lostTents = new List<object>();
            foreach (var trace in tentTraces)
            {
                var placed = after.Where(value => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) == "eViaObject").Cast<PCB.IPCB_Via>().FirstOrDefault(value => value.GetState_XLocation() == trace.X && value.GetState_YLocation() == trace.Y
                    && string.Equals(RoomActions.NetName(value), trace.Net, StringComparison.OrdinalIgnoreCase));
                if (placed is not null)
                    trace.Stages.Add(RoomActions.ViaTentState(placed, "persisted"));
                if (placed is null || (trace.Top is { } top && placed.GetState_IsTenting_Top() != top) || (trace.Bottom is { } bottom && placed.GetState_IsTenting_Bottom() != bottom))
                    lostTents.Add(new { net = trace.Net, at_nm = new[] { NativeUnits.CoordToNanometers(trace.X), NativeUnits.CoordToNanometers(trace.Y) }, tent_top = trace.Top, tent_bottom = trace.Bottom, found = placed is not null, trace = trace.Stages });
            }
            if (lostTents.Count > 0)
                throw new ApiException(422, "COPPER_VIA_TENT_NOT_PERSISTED", "A requested via tent did not survive save/close/reopen.", new { vias = lostTents });
            JsonObject? drc = null;
            if (drcBefore is not null)
            {
                // B15: both passes run above the board's 500 limit; a run that still hits its limit is a capped delta,
                // compared on every non-unrouted row plus the plan's nets and never accepted as clean.
                var drcAfter = PcbTopologyActions.DrcRows(client, context.Path, "copper-after");
                var delta = RouteApplyGuard.Compare(drcBefore, drcAfter, plans.Select(row => (string?)row.Net));
                var max = Math.Max(drcBefore.MaxViolations, drcAfter.MaxViolations);
                drc = RouteApplyGuard.Receipt(delta, allowedNew, max, drcMode == "report" ? ReportRowLimit : 50);
                drc["mode"] = drcMode;
                if (accepted.Count > 0)
                    drc["accepted_present"] = JsonSerializer.SerializeToNode(RouteApplyGuard.CountAccepted(drcAfter.Rows, accepted));
                if (drcMode == "gate" && RouteApplyGuard.Refuses(delta, allowedNew))
                    throw new ApiException(422, "COPPER_DRC_REGRESSION", delta.Capped ? RouteApplyGuard.RefusalMessage(delta, allowedNew, "written copper", max)
                        : $"The written copper adds {delta.Added.Count} DRC violation(s) (allowed {allowedNew}); the original was restored.", new { drc });
            }
            if (fault == "drc")
                throw new ApiException(500, "INJECTED_FAULT", "Deliberate design.pcb.copper.apply rollback fault after the after-pass guard DRC.");
            return new
            {
                status = "written",
                path = context.Path,
                plan_hash = planHash,
                nets_hash = actualNetsHash,
                backup,
                input_sha256 = input,
                output_sha256 = PcbTopologyActions.Hash(context.Path),
                changes,
                repoured,
                nets = rows,
                drc,
                authority = "AD26 typed track/arc/via factories on the plan's nets; safe-save close/reopen readback; byte-exact rollback"
            };
        }
        catch (Exception error) { PcbTopologyActions.Rollback(client, context.Path, backup, error, "COPPER_APPLY_ROLLED_BACK", expectedSha256); throw; }
    }

    /// <summary>Restore the write's backup when the host-side normalized readback differs from desired: the file must
    /// still be the written one, the backup must be this file's sidecar backup and hash to the pre-write bytes.</summary>
    private static object RestoreBackup(IClient client, JsonElement parameters)
    {
        foreach (var field in new[] { "plan_hash", "nets", "grid_nm", "drc", "drc_allowed_new", "drc_mode", "drc_accepted" })
            if (parameters.TryGetProperty(field, out _))
                throw new ApiException(400, "COPPER_ROLLBACK_PARAM_INVALID", field + " is a write parameter");
        var path = ServerConfig.Load().RequireAllowedPath(PcbTopologyActions.Required(parameters, "path"));
        RequireCandidate(path);
        var backup = Path.GetFullPath(PcbTopologyActions.Required(parameters, "rollback_backup"));
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups));
        if (!string.Equals(Path.GetDirectoryName(backup), root, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(backup).StartsWith(Path.GetFileName(path) + ".", StringComparison.OrdinalIgnoreCase)
            || !backup.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) || !File.Exists(backup))
            throw new ApiException(400, "COPPER_ROLLBACK_BACKUP_INVALID", backup);
        var restore = PcbTopologyActions.Required(parameters, "restore_sha256");
        if (!ConnectivityActions.FixedHash(restore, PcbTopologyActions.Hash(backup)))
            throw new ApiException(409, "COPPER_ROLLBACK_BACKUP_MISMATCH", backup);
        PcbTopologyActions.GuardHash(path, PcbTopologyActions.Required(parameters, "expected_sha256"));
        if (IClientHelper.GetDocumentByPath(client, path) is { } document)
            IClientHelper.CloseDocument(client, document);
        File.Copy(backup, path, true);
        var restored = PcbTopologyActions.Hash(path);
        if (!ConnectivityActions.FixedHash(restore, restored))
            throw new ApiException(500, "COPPER_ROLLBACK_FAILED", path, new { backup, restored });
        return new { status = "rolled_back", path, backup, restored_sha256 = restored };
    }

    /// <summary>The changed primitive's layer and box; a via or a multi-layer (through-hole) pad counts on every layer.
    /// REPOURMOVE1: also used by design.pcb.apply for moved component pads and route members.</summary>
    internal static (int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2) ChangedBox(PCB.IPCB_Primitive value)
    {
        var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(value);
        var layer = (int)value.Internal_GetState_Layer();
        var allLayers = value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eViaObject")
            || layer == (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer");
        return (layer, allLayers, Math.Min(box.X1, box.X2), Math.Min(box.Y1, box.Y2), Math.Max(box.X1, box.X2), Math.Max(box.Y1, box.Y2));
    }

    /// <summary>BATCH-FIX6: Rebuild (native IPCB_Polygon.Rebuild = repour) each unshelved pour whose bounding box overlaps a
    /// changed primitive's box on its layer (vias count on every layer); returns one row per repoured pour.</summary>
    internal static JsonArray RepourOverlapping(PCB.IPCB_Board board, List<PCB.IPCB_Polygon> pours, List<(int Layer, bool AllLayers, int X1, int Y1, int X2, int Y2)> changed)
    {
        var rows = new JsonArray();
        if (changed.Count == 0)
            return rows;
        foreach (var pour in pours)
        {
            var layer = (int)pour.Internal_GetState_Layer();
            var box = PCB.IPCB_PrimitiveHelper.BoundingRectangle(pour);
            int x1 = Math.Min(box.X1, box.X2), y1 = Math.Min(box.Y1, box.Y2), x2 = Math.Max(box.X1, box.X2), y2 = Math.Max(box.Y1, box.Y2);
            if (!changed.Any(c => (c.AllLayers || c.Layer == layer) && c.X1 <= x2 && x1 <= c.X2 && c.Y1 <= y2 && y1 <= c.Y2))
                continue;
            bool shelved;
            try { shelved = PcbPolygonNative.IsShelved(pour); }
            catch (Exception error) when (error is COMException or InvalidCastException or ApiException) { shelved = false; }
            if (shelved)
                continue;
            rows.Add(new JsonObject { ["name"] = pour.GetState_Name(), ["net"] = RoomActions.NetName(pour), ["layer"] = RoomActions.LayerName(board, pour) });
            // BATCH-FIX6G: mark the pour invalid (the proven DesignPcbStateActions path), never IPCB_Polygon.Rebuild.
            pour.BeginModify();
            try { pour.SetState_CopperPourInvalid(); }
            finally { pour.EndModify(); }
        }
        if (rows.Count > 0)
            using (Prof.Span("pcb.repour_all"))
                ((RT_PCB.IPCB_BoardEx2)(object)board).RepourAllPolygons();
        return rows;
    }

    internal static Dictionary<string, PCB.IPCB_Net> NetsOf(PCB.IPCB_Primitive[] objects)
        => objects.Where(value => value.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eNetObject")).Cast<PCB.IPCB_Net>().ToDictionary(value => value.GetState_Name(), StringComparer.OrdinalIgnoreCase);

    /// <summary>BATCH-FIX6G: run one native step of the write; a non-API failure comes back as COPPER_APPLY_STEP_FAILED
    /// naming the step (the worker frame of a native exception is lost on the host side).</summary>
    private static T Step<T>(string step, Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (error is not ApiException)
        {
            throw new ApiException(500, "COPPER_APPLY_STEP_FAILED", "design.pcb.copper.apply failed in step " + step + ": " + error.Message, new { step, exception = error.GetType().Name, message = error.Message });
        }
    }

    private static void Step(string step, Action action) => Step(step, () => { action(); return 0; });

    private static void RequireCandidate(string path)
    {
        if (!ServerConfig.IsCandidateOrDaily(path))
            throw new ApiException(403, "COPPER_APPLY_CANDIDATE_ONLY", "design.pcb.copper.apply writes only candidate (canary or daily work root) boards.", new { path });
    }

    internal static bool IsRoute(PCB.IPCB_Primitive value) => AltiumEnum.NameOf((PCB.TObjectId)value.Internal_GetState_ObjectID()) is "eTrackObject" or "eArcObject" or "eViaObject";

    /// <summary>The net's board copper (tracks, arcs, plain vias; no footprint-owned primitive) with its pull record.</summary>
    internal static List<(PCB.IPCB_Primitive Primitive, JsonObject Record)> Board(PCB.IPCB_Board board, PCB.IPCB_Primitive[] objects, string net) =>
        objects.Where(value => IsRoute(value) && string.Equals(RoomActions.NetName(value), net, StringComparison.OrdinalIgnoreCase))
            .Select(value => (value, PcbMirrorActions.RouteSegment(board, value, net)))
            .Where(row => row.Item2["altium"] is null && (row.Item2["kind"]?.GetValue<string>() is "track" or "arc" or "via"))
            .ToList();

    /// <summary>drc_accepted (COPPER-MAP B26): the IR's accepted_drc object entries; the receipt counts each one's rows
    /// in the after-write DRC (accepted_present), so the host reports an entry for a pre-existing row as present.</summary>
    private static List<(string Rule, string Object)> AcceptedEntries(JsonElement parameters)
    {
        var entries = new List<(string Rule, string Object)>();
        if (!parameters.TryGetProperty("drc_accepted", out var list))
            return entries;
        if (list.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "COPPER_DRC_ACCEPTED_INVALID", "drc_accepted must be an array");
        var index = 0;
        foreach (var entry in list.EnumerateArray())
        {
            string? Field(string name) => entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var rule = Field("rule"); var obj = Field("object");
            if (string.IsNullOrWhiteSpace(rule) || string.IsNullOrWhiteSpace(obj))
                throw new ApiException(400, "COPPER_DRC_ACCEPTED_INVALID", $"drc_accepted[{index}] needs rule and object strings");
            entries.Add((rule, obj)); index++;
        }
        return entries;
    }

    private static string? Kind(JsonElement member) => member.ValueKind == JsonValueKind.Object && member.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;

    internal static JsonElement Props(JsonElement member, string net)
    {
        var node = JsonNode.Parse(member.GetRawText())!.AsObject();
        node.Remove("kind");
        if (Kind(member) == "arc" && node["width_nm"] is { } width)
        {
            node.Remove("width_nm");
            node["line_width_nm"] = width.DeepClone();
        }
        if (Kind(member) == "via")
        {
            // TENT-1: an absent side is false (the IR default), written explicitly so the readback matches the member.
            node["tent_top"] = Tent(member, "tent_top");
            node["tent_bottom"] = Tent(member, "tent_bottom");
        }
        node["net_name"] = net;
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>A via member's tenting on one side (TENT-1): absent = false, Altium's default untented via.</summary>
    private static bool Tent(JsonElement member, string side) => member.TryGetProperty(side, out var value) && value.ValueKind == JsonValueKind.True;

    private const long FullTurn = 360_000_000;

    /// <summary>Whether a canonical member (grid-rounded, merged) covers one native piece: same kind, layer and width,
    /// and the piece lies on the member within the grid (a merged member covers every native piece it was built from).</summary>
    internal static bool Covers(JsonElement member, JsonObject native, long grid)
    {
        var kind = Kind(member);
        if (kind != native["kind"]?.GetValue<string>())
            return false;
        long L(JsonElement owner, string name) => owner.GetProperty(name).GetInt64();
        long N(string name) => native[name]!.GetValue<long>();
        (long X, long Y) P(JsonElement owner, string name) => (owner.GetProperty(name)[0].GetInt64(), owner.GetProperty(name)[1].GetInt64());
        (long X, long Y) Q(string name) => (native[name]![0]!.GetValue<long>(), native[name]![1]!.GetValue<long>());
        string? S(JsonElement owner, string name) => owner.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var tolerance = grid;
        // Sizes are grid-rounded in the canonical member (B23): a native 399999 nm width is the member's 400000.
        bool Size(string name) => Math.Abs(L(member, name) - N(name)) <= tolerance / 2;
        if (kind == "via")
        {
            var (ax, ay) = P(member, "at_nm"); var (bx, by) = Q("at_nm");
            return Math.Abs(ax - bx) <= tolerance && Math.Abs(ay - by) <= tolerance && Size("diameter_nm")
                && Size("hole_diameter_nm") && S(member, "start_layer") == native["start_layer"]?.GetValue<string>()
                && S(member, "stop_layer") == native["stop_layer"]?.GetValue<string>()
                && Tent(member, "tent_top") == (native["tent_top"]?.GetValue<bool>() ?? false)
                && Tent(member, "tent_bottom") == (native["tent_bottom"]?.GetValue<bool>() ?? false);
        }
        if (S(member, "layer") != native["layer"]?.GetValue<string>() || !Size("width_nm"))
            return false;
        if (kind == "track")
            return OnSegment(P(member, "start_nm"), P(member, "end_nm"), Q("start_nm"), tolerance)
                && OnSegment(P(member, "start_nm"), P(member, "end_nm"), Q("end_nm"), tolerance);
        var (cx, cy) = P(member, "center_nm"); var (nx, ny) = Q("center_nm");
        if (Math.Abs(cx - nx) > tolerance || Math.Abs(cy - ny) > tolerance || Math.Abs(L(member, "radius_nm") - N("radius_nm")) > tolerance)
            return false;
        long Mod(long value) => ((value % FullTurn) + FullTurn) % FullTurn;
        long Sweep(long start, long end) => Mod(end - start) == 0 ? FullTurn : Mod(end - start);
        var start = L(member, "start_angle_udeg"); var sweep = Sweep(start, L(member, "end_angle_udeg"));
        var nativeStart = N("start_angle_udeg"); var nativeSweep = Sweep(nativeStart, N("end_angle_udeg"));
        const long angleTolerance = 1_000;
        var offset = Mod(nativeStart - start);
        if (offset > FullTurn - angleTolerance)
            offset = 0;
        return offset + nativeSweep <= sweep + angleTolerance;
    }

    private static bool OnSegment((long X, long Y) a, (long X, long Y) b, (long X, long Y) p, long tolerance)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y, length2 = dx * dx + dy * dy;
        var t = length2 == 0 ? 0 : Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length2, 0, 1);
        double ex = a.X + t * dx - p.X, ey = a.Y + t * dy - p.Y;
        return Math.Sqrt(ex * ex + ey * ey) <= tolerance * Math.Sqrt(2) + 1;
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

// Production stackup mutation edits the native topology. Same layer count: names/ids
// must match the board (materials, thicknesses, names only). Different count: mid
// signal and internal-plane layers are added/removed through the shared native
// path (PcbStackTopology, rules in StackupTopologyPlan, as design.pcb.apply);
// a layer native primitives use is never removed (LAYER_IN_USE).
internal static class PcbStackupActions
{
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb.stackup.apply params", "path", "expected_sha256", "layers");
        var path = RequirePath(parameters);
        var expected = RequiredString(parameters, "expected_sha256");
        var beforeHash = Hash(path);
        if (!FileSha256.Matches(expected, beforeHash))
            throw new ApiException(409, "NATIVE_STATE_STALE", "PcbDoc file changed after planning.", new
            {
                expected,
                actual = beforeHash
            });
        if (!parameters.TryGetProperty("layers", out var requested) || requested.ValueKind != JsonValueKind.Array || requested.GetArrayLength() == 0)
            throw new ApiException(400, "LAYERS_REQUIRED", "layers must be a non-empty array matching the existing native topology.");
        var specs = requested.EnumerateArray().ToArray();
        DesignPcbStateActions.RequireWritablePcbDoc(client, path);
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT1: a rollback reopens/re-shows an operator-open board
        var open = IClientHelper.GetDocumentByPath(client, path);
        if (open is not null && open.GetModified())
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var document = open ?? IClientHelper.OpenDocument(client, "PCB", path) ?? throw new ApiException(422, "PCBDOC_OPEN_FAILED", path);
        var board = Board(path);
        var native = Layers(board);
        int[]? desired = null;
        StackupTopologyPlan.Result? change = null;
        if (native.Length != specs.Length)
        {
            for (var index = 0; index < specs.Length; index++)
                JsonFields.Only(specs[index], $"stackup layer {index}", "name", "layer_kind", "layer_id", "copper_thickness_nm", "dielectric");
            desired = StackupTopologyPlan.Resolve(specs.Select(spec => new StackupTopologyPlan.DesiredLayer(SpecLayerId(spec), RequiredString(spec, "name"))).ToArray(),
                native.Select(layer => new StackupTopologyPlan.NativeLayer(layer.LayerId, layer.Name)).ToArray(), IsCopper, id => AltiumKinds.Layer(id));
            change = PcbStackTopology.Plan(board, desired);
        }
        else
            ValidateTopology(specs, native, byName: true);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "");
        var backup = Backup(path);
        try
        {
            server.PreProcess();
            try
            {
                if (desired is not null)
                {
                    PcbStackTopology.Apply(board, desired, () => { });
                    native = Layers(board);
                    ValidateTopology(specs, native, byName: false);
                }
                for (var index = 0; index < specs.Length; index++)
                    Configure(native[index], specs[index]);
            }
            finally { server.PostProcess(); }
            document.SetModified(true);
            PcbPreSave.Clear(document);
            { document.DoSafeFileSave(""); Etch.ProviderData.RestartRollbackCore.SealSaved(); }
            Close(client, path);
            IClientHelper.OpenDocument(client, "PCB", path);
            var readback = Describe(Layers(Board(path)));
            ValidateReadback(specs, readback);
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = beforeHash,
                output_sha256 = Hash(path),
                topology = change is null ? "preserved-exactly" : "changed",
                layers_added = change?.Insert.Select(id => AltiumKinds.Layer(id)).ToArray() ?? [],
                layers_removed = change?.Remove.Select(id => AltiumKinds.Layer(id)).ToArray() ?? [],
                layers = readback,
                authority = "AD26 typed IPCB_LayerStack_V7 (RemoveFromStack/InsertLayer/InsertInStackBelow)/IPCB_ElectricalLayer/IPCB_DielectricLayer setters with save-close-reopen readback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT4C: rollback_verified in the reply
            var rollbackVerified = true;
            try
            {
                Close(client, path);
                File.Copy(backup, path, true);
                if (Hash(path) != beforeHash)
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // CLOSEAUDIT4 (ROLLBACKVERIFY)
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Stackup apply and rollback failed.", new { error = error.Message, rollback = rollback.Message }); }
            throw new ApiException(422, "PCB_STACKUP_APPLY_ROLLED_BACK", "Stackup apply failed; original restored.", new
            {
                rollback_verified = rollbackVerified,
                reloaded,
                error = error.Message,
                code = (error as ApiException)?.Code,
                details = (error as ApiException)?.Details
            });
        }
    }

    private static bool IsCopper(int id) => AltiumKinds.Layer(id) is string kind
        && (kind is "eV6_TopLayer" or "eV6_BottomLayer" || kind.StartsWith("eV6_MidLayer", StringComparison.Ordinal) || kind.StartsWith("eV6_InternalPlane", StringComparison.Ordinal));

    /// <summary>byName: same-count apply, the rows must name the board's layers. After a native count change
    /// (byName false) the new layers still carry Altium's default names, so only the ids are compared.</summary>
    private static void ValidateTopology(JsonElement[] specs, NativeLayer[] native, bool byName)
    {
        for (var index = 0; index < specs.Length; index++)
        {
            JsonFields.Only(specs[index], $"stackup layer {index}", "name", "layer_kind", "layer_id", "copper_thickness_nm", "dielectric");
            var name = RequiredString(specs[index], "name");
            var id = SpecLayerId(specs[index]);
            if (byName && !name.Equals(native[index].Name, StringComparison.OrdinalIgnoreCase) || id is not null && id != native[index].LayerId)
                throw new ApiException(409, "STACKUP_TOPOLOGY_MISMATCH", $"Layer {index} does not match the native name/id.", new
                {
                    requested = new
                    {
                        name,
                        id
                    },
                    actual = new
                    {
                        native[index].Name,
                        native[index].LayerId
                    }
                });
            if (specs[index].TryGetProperty("copper_thickness_nm", out _) && native[index].Electrical is null)
                throw new ApiException(400, "COPPER_ON_NON_ELECTRICAL_LAYER", name);
            if (specs[index].TryGetProperty("dielectric", out var dielectric) && dielectric.ValueKind != JsonValueKind.Null && native[index].Dielectric is null)
                throw new ApiException(400, "DIELECTRIC_NOT_AVAILABLE", name);
        }
    }

    private static void Configure(NativeLayer layer, JsonElement spec)
    {
        ((PCB.IPCB_LayerObject)layer.Value).SetState_LayerName(RequiredString(spec, "name"));
        if (spec.TryGetProperty("copper_thickness_nm", out var copper))
            layer.Electrical!.SetState_CopperThickness(NativeUnits.NanometersToCoord(PositiveLong(copper, "copper_thickness_nm")));
        if (spec.TryGetProperty("dielectric", out var value) && value.ValueKind != JsonValueKind.Null)
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_DIELECTRIC", "dielectric must be an object or null.");
            JsonFields.Only(value, "dielectric", "material", "height_nm", "dielectric_constant", "loss_tangent", "type", "is_stiffener");
            var dielectric = layer.Dielectric!;
            dielectric.SetState_DielectricMaterial(RequiredString(value, "material"));
            dielectric.SetState_DielectricHeight(NativeUnits.NanometersToCoord(PositiveLong(value.GetProperty("height_nm"), "height_nm")));
            dielectric.SetState_DielectricConstant(PositiveDouble(value, "dielectric_constant"));
            var loss = NonNegativeDouble(value, "loss_tangent");
            if (loss > 1)
                throw new ApiException(400, "INVALID_LOSS_TANGENT", "loss_tangent must be in [0,1].");
            dielectric.SetState_DielectricLossTangent(loss);
            PCB.IPCB_DielectricLayerHelper.SetState_DielectricType(dielectric, (PCB.TDielectricType)RequiredInt(value, "type"));
            dielectric.SetState_IsStiffener(JsonFields.Bool(value, "is_stiffener", false));
        }
    }

    /// <summary>The layers in exactly the shape pcb.stackup.apply takes.</summary>
    internal static object[] Specs(PCB.IPCB_Board board) => Layers(board).Select(layer => (object)new
    {
        name = layer.Name,
        layer_kind = AltiumKinds.Layer(layer.LayerId),
        layer_id = layer.LayerId,
        copper_thickness_nm = layer.Electrical is null ? (long?)null : NativeUnits.CoordToNanometers(layer.Electrical.GetState_CopperThickness()),
        dielectric = layer.Dielectric is null ? null : new
        {
            material = layer.Dielectric.GetState_DielectricMaterial(),
            height_nm = NativeUnits.CoordToNanometers(layer.Dielectric.GetState_DielectricHeight()),
            dielectric_constant = layer.Dielectric.GetState_DielectricConstant(),
            loss_tangent = layer.Dielectric.GetState_DielectricLossTangent(),
            type = (int)PCB.IPCB_DielectricLayerHelper.GetState_DielectricType(layer.Dielectric),
            is_stiffener = layer.Dielectric.GetState_IsStiffener()
        }
    }).ToArray();

    internal static Dictionary<long, string> LayerNames(PCB.IPCB_Board board)
    {
        var names = new Dictionary<long, string>();
        foreach (var layer in Layers(board))
            names[unchecked((uint)layer.LayerId)] = layer.Name;
        return names;
    }

    private static object[] Describe(NativeLayer[] values)
    {
        var result = new List<object>();
        for (var index = 0; index < values.Length; index++)
        {
            var layer = values[index];
            object? dielectric = layer.Dielectric is null ? null : new
            {
                material = layer.Dielectric.GetState_DielectricMaterial(),
                height_nm = NativeUnits.CoordToNanometers(layer.Dielectric.GetState_DielectricHeight()),
                dielectric_constant = layer.Dielectric.GetState_DielectricConstant(),
                loss_tangent = layer.Dielectric.GetState_DielectricLossTangent(),
                type = (int)PCB.IPCB_DielectricLayerHelper.GetState_DielectricType(layer.Dielectric),
                is_stiffener = layer.Dielectric.GetState_IsStiffener()
            };
            result.Add(new
            {
                index,
                layer_id = layer.LayerId,
                layer_kind = AltiumKinds.Layer(layer.LayerId),
                name = layer.Name,
                copper_thickness_nm = layer.Electrical is null ? (long?)null : NativeUnits.CoordToNanometers(layer.Electrical.GetState_CopperThickness()),
                dielectric
            });
        }
        return [.. result];
    }

    private static void ValidateReadback(JsonElement[] specs, object[] values)
    {
        var actual = values.Select(value => JsonSerializer.SerializeToElement(value, JsonOptions.Default)).ToArray();
        for (var index = 0; index < specs.Length; index++)
        {
            var spec = specs[index];
            var item = actual[index];
            if (SpecLayerId(spec) is int specId && item.GetProperty("layer_id").GetInt32() != specId || !item.GetProperty("name").GetString()!.Equals(RequiredString(spec, "name"), StringComparison.OrdinalIgnoreCase))
                throw Mismatch(index, spec, item);
            if (spec.TryGetProperty("copper_thickness_nm", out var copper) && !LengthMatches(PositiveLong(copper, "copper_thickness_nm"), item.GetProperty("copper_thickness_nm").GetInt64()))
                throw Mismatch(index, spec, item);
            if (spec.TryGetProperty("dielectric", out var dielectric) && dielectric.ValueKind != JsonValueKind.Null)
            {
                var d = item.GetProperty("dielectric");
                if (d.GetProperty("material").GetString() != RequiredString(dielectric, "material") || !LengthMatches(PositiveLong(dielectric.GetProperty("height_nm"), "height_nm"), d.GetProperty("height_nm").GetInt64()) || Math.Abs(d.GetProperty("dielectric_constant").GetDouble() - PositiveDouble(dielectric, "dielectric_constant")) > 1e-9 || Math.Abs(d.GetProperty("loss_tangent").GetDouble() - NonNegativeDouble(dielectric, "loss_tangent")) > 1e-9 || d.GetProperty("type").GetInt32() != RequiredInt(dielectric, "type") || d.GetProperty("is_stiffener").GetBoolean() != JsonFields.Bool(dielectric, "is_stiffener", false))
                    throw Mismatch(index, spec, item);
            }
        }
    }

    /// <summary>The layer a stackup spec row names: <c>layer_kind</c> (Altium member name) wins; <c>layer_id</c> is the
    /// deprecated fallback for files without a name; null when the row names the layer by <c>name</c> only.</summary>
    private static int? SpecLayerId(JsonElement spec)
        => AltiumKinds.Has(spec, "layer_kind", "layer_id") ? (int)AltiumKinds.Read<PCB.TV6_Layer>(spec, "layer_kind", "layer_id") : null;

    /// <summary>Request vs native readback on AD26's coordinate grid, converted exactly as the writer converts it.</summary>
    private static bool LengthMatches(long requestedNm, long readbackNm)
        => StackupTopologyPlan.LengthMatches(requestedNm, readbackNm, nm => NativeUnits.CoordToNanometers(NativeUnits.NanometersToCoord(nm)));

    private static ApiException Mismatch(int index, JsonElement expected, JsonElement actual) => new(422, "STACKUP_READBACK_MISMATCH", $"Layer {index} did not survive save/reopen exactly.", new { expected, actual });
    private static NativeLayer[] Layers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "LAYER_STACK_UNAVAILABLE", "");
        var values = new List<NativeLayer>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var legacy = (PCB.IPCB_LayerObject)layer;
            values.Add(new(layer, (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer), legacy.GetState_LayerName(), layer as PCB.IPCB_ElectricalLayer, PCB.IPCB_LayerObject_V7Helper.Dielectric(layer)));
        }
        return [.. values];
    }
    private static PCB.IPCB_Board Board(string path) => PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
    private static string RequirePath(JsonElement p)
    {
        var path = ServerConfig.Load().RequireAllowedPath(RequiredString(p, "path"));
        if (!File.Exists(path) || !path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "PCBDOC_NOT_FOUND", path);
        return path;
    }
    private static string RequiredString(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static int RequiredInt(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : throw new ApiException(400, "INTEGER_REQUIRED", name);
    private static long PositiveLong(JsonElement v, string name) => v.TryGetInt64(out var n) && n > 0 ? n : throw new ApiException(400, "POSITIVE_INTEGER_REQUIRED", name);
    private static double PositiveDouble(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetDouble(out var n) && double.IsFinite(n) && n > 0 ? n : throw new ApiException(400, "POSITIVE_NUMBER_REQUIRED", name);
    private static double NonNegativeDouble(JsonElement p, string name) => p.TryGetProperty(name, out var v) && v.TryGetDouble(out var n) && double.IsFinite(n) && n >= 0 ? n : throw new ApiException(400, "NONNEGATIVE_NUMBER_REQUIRED", name);
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static void Close(IClient client, string path)
    {
        for (var i = 0; i < 3; i++)
        {
            var doc = IClientHelper.GetDocumentByPath(client, path);
            if (doc is null)
                return;
            IClientHelper.CloseDocument(client, doc);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
    }
    private sealed record NativeLayer(PCB.IPCB_LayerObject_V7 Value, int LayerId, string Name, PCB.IPCB_ElectricalLayer? Electrical, PCB.IPCB_DielectricLayer? Dielectric);
}

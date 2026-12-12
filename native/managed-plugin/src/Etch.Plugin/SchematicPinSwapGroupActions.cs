using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Swap groups on placed schematic pins (the data behind Altium's Configure Pin Swapping): pin swap group,
/// part swap group, part-pin mapping and differential-pair swap group, read and written through the typed
/// <c>ISch_Pin</c> SwapId members. Writes are hash-bound, safe-saved, read back after close and reopen and rolled back
/// byte-exact on any failure. The PCB copies the groups to its pads when the swap is applied.</summary>
internal static class SchematicPinSwapGroupActions
{
    private static readonly string[] Fields = ["swap_id_pin", "swap_id_part", "swap_id_part_pin", "swap_id_pair"];

    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.pin_swap_groups.inspect params", "path", "stable_ids");
        var path = RequireSchDoc(parameters);
        var before = Hash(path);
        var wasOpen = IClientHelper.GetDocumentByPath(client, path) is not null;
        _ = Open(client, path);
        var filter = parameters.TryGetProperty("stable_ids", out _) ? JsonFields.Strings(parameters, "stable_ids").ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var rows = Read(path, filter);
        if (!wasOpen)
            Close(client, path);
        if (!Hash(path).Equals(before, StringComparison.Ordinal))
            throw new ApiException(500, "PIN_SWAP_GROUPS_INSPECT_MUTATED_FILE", path);
        return new { status = "inspected", path, sha256 = before, components = rows, authority = "typed ISch_Pin SwapId readback on placed components" };
    }

    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "schematic.pin_swap_groups.apply params", "fault_after", "path", "expected_sha256", "operations");
        var faultAfter = JsonFields.String(parameters, "fault_after");   // CLOSEAUDIT4C: test-only rollback canary, fails right after the save
        if (faultAfter is not (null or "save"))
            throw new ApiException(400, "INVALID_FIELD_VALUE", "fault_after (test-only) accepts only \"save\".", new { field = "fault_after", value = faultAfter });
        var path = RequireSchDoc(parameters);
        var expected = Required(parameters, "expected_sha256").Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).ToLowerInvariant();
        if (!FileSha256.Matches(expected, Hash(path)))
            throw new ApiException(409, "SHA256_MISMATCH", path, new { expected, actual = Hash(path) });
        var operations = parameters.TryGetProperty("operations", out var ops) && ops.ValueKind == JsonValueKind.Array && ops.GetArrayLength() > 0
            ? ops.EnumerateArray().ToArray() : throw new ApiException(400, "OPERATIONS_REQUIRED", "operations must be a non-empty array.");
        var wanted = new Dictionary<(string Uid, string Pin), Dictionary<string, string>>();
        foreach (var operation in operations)
        {
            JsonFields.Only(operation, "pin swap group operation", "stable_id", "pins");
            var uid = Required(operation, "stable_id");
            if (!operation.TryGetProperty("pins", out var pins) || pins.ValueKind != JsonValueKind.Array || pins.GetArrayLength() == 0)
                throw new ApiException(400, "PINS_REQUIRED", uid);
            foreach (var pin in pins.EnumerateArray())
            {
                JsonFields.Only(pin, "pin swap group entry", ["designator", .. Fields]);
                var key = (uid.ToUpperInvariant(), Required(pin, "designator"));
                var values = Fields.Where(field => pin.TryGetProperty(field, out _)).ToDictionary(field => field, field => JsonFields.String(pin, field) ?? "");
                if (values.Count == 0)
                    throw new ApiException(400, "PIN_SWAP_GROUP_FIELDS_REQUIRED", $"{uid}/{key.Item2}");
                if (!wanted.TryAdd(key, values))
                    throw new ApiException(400, "PIN_SWAP_GROUP_PIN_REPEATED", $"{uid}/{key.Item2}");
            }
        }
        var priorDoc = PcbRuleActions.PriorDocumentState.Capture(client, path);   // CLOSEAUDIT2: a rollback reopens/re-shows an operator-open document
        var preexisting = IClientHelper.GetDocumentByPath(client, path);
        if (preexisting is not null && preexisting.GetModified() && !OpenedModifiedDocuments.OpenedByThisJob(path))
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", path);
        var document = Open(client, path);
        var targets = PinsByKey(path, wanted.Keys.Select(key => key.Uid).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var missing = wanted.Keys.Where(key => !targets.ContainsKey(key)).Select(key => $"{key.Uid}/{key.Pin}").ToArray();
        if (missing.Length > 0)
            throw new ApiException(404, "PIN_SWAP_GROUP_PIN_NOT_FOUND", "Every pin must exist exactly once on the placed component (stable_id = component unique id, designator = pin number).", new { missing });
        var changes = new JsonArray();
        foreach (var (key, values) in wanted)
            foreach (var (field, value) in values)
            {
                var current = Get(targets[key], field);
                if (!current.Equals(value, StringComparison.Ordinal))
                    changes.Add(new JsonObject { { "stable_id", key.Uid }, { "pin", key.Pin }, { "field", field }, { "from", current }, { "to", value } });
            }
        if (changes.Count == 0)
            return new { status = "noop", path, sha256 = expected, changes, authority = "typed ISch_Pin SwapId readback: already as requested, document not saved" };
        var backup = Backup(path);
        var phase = "set";
        try
        {
            foreach (var change in changes.OfType<JsonObject>())
                Set(targets[(change["stable_id"]!.GetValue<string>(), change["pin"]!.GetValue<string>())], change["field"]!.GetValue<string>(), change["to"]!.GetValue<string>());
            phase = "save";
            document.SetModified(true);
            PcbPreSave.Clear(document);
            if (!Etch.ProviderData.RestartRollbackCore.Sealed(document.DoSafeFileSave("")))
                throw new ApiException(422, "SCHDOC_SAVE_REJECTED", path);
            if (faultAfter == "save") throw new ApiException(500, "PIN_SWAP_GROUPS_FORCED_FAULT", "Test-only fault after the save (fault_after=save); the job rolls back.");
            phase = "close";
            Close(client, path);
            phase = "reopen";
            _ = Open(client, path);
            phase = "readback";
            var readback = PinsByKey(path, wanted.Keys.Select(key => key.Uid).ToHashSet(StringComparer.OrdinalIgnoreCase));
            var mismatches = wanted.SelectMany(entry => entry.Value.Where(field => !readback.TryGetValue(entry.Key, out var pin) || !Get(pin, field.Key).Equals(field.Value, StringComparison.Ordinal))
                .Select(field => $"{entry.Key.Uid}/{entry.Key.Pin}/{field.Key}")).ToArray();
            if (mismatches.Length > 0)
                throw new ApiException(422, "PIN_SWAP_GROUP_READBACK_MISMATCH", "Reopened SchDoc differs from the request.", new { mismatches });
            return new
            {
                status = "applied",
                path,
                backup,
                input_sha256 = expected,
                output_sha256 = Hash(path),
                output_content_sha256 = SchDocContentHash.TrySha256(path),
                changes,
                authority = "typed ISch_Pin SwapId mutation, safe-save, close/reopen readback and byte-exact rollback"
            };
        }
        catch (Exception error)
        {
            var reloaded = true;   // CLOSEAUDIT5: rollback_verified in the reply (ROLLBACKVERIFY pattern)
            var rollbackVerified = true;
            try
            {
                // Clear the flag first: closing a modified document raises Altium's save prompt.
                IClientHelper.GetDocumentByPath(client, path)?.SetModified(false);
                Close(client, path);
                File.Copy(backup, path, true);
                if (!FileSha256.Matches(expected, Hash(path)))
                    throw new IOException("restored hash mismatch");
                reloaded &= priorDoc.ReloadRestored(client);   // DIRTYFIX1: SCH memory = restored file
                priorDoc.Settle(client);
                rollbackVerified &= priorDoc.RollbackVerified(client, reloaded);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", "Pin swap group apply failed and rollback could not be verified.", new { phase, apply_error = error.Message, rollback_error = rollback.Message, backup }); }
            var backupCleanup = Etch.ProviderData.RollbackBackupCleanup.AfterRollback(rollbackVerified, backup);   // CLOSEAUDIT6D
            throw new ApiException(422, "PIN_SWAP_GROUP_APPLY_ROLLED_BACK", "Pin swap group apply failed; the original SchDoc was restored.", new { backup_cleanup = backupCleanup, backup_path = Etch.ProviderData.RollbackBackupCleanup.KeptPath(backupCleanup), rollback_verified = rollbackVerified, reloaded, phase, error = error.Message, code = (error as ApiException)?.Code, details = (error as ApiException)?.Details, backup, rollback_diag = priorDoc.RollbackDiag(client) });
        }
    }

    private static string Get(SCH.ISch_Pin pin, string field) => (field switch
    {
        "swap_id_pin" => pin.GetState_SwapIdPin(),
        "swap_id_part" => pin.GetState_SwapIdPart(),
        "swap_id_part_pin" => pin.GetState_SwapIdPartPin(),
        _ => pin.GetState_SwapIdPair()
    }) ?? "";

    private static void Set(SCH.ISch_Pin pin, string field, string value)
    {
        switch (field)
        {
            case "swap_id_pin": pin.SetState_SwapIdPin(value); break;
            case "swap_id_part": pin.SetState_SwapIdPart(value); break;
            case "swap_id_part_pin": pin.SetState_SwapIdPartPin(value); break;
            default: pin.SetState_SwapIdPair(value); break;
        }
    }

    /// <summary>Pins of the placed parts (current part only, multi-part safe) keyed by component unique id and pin number.</summary>
    private static Dictionary<(string Uid, string Pin), SCH.ISch_Pin> PinsByKey(string path, HashSet<string> uids)
    {
        var result = new Dictionary<(string Uid, string Pin), SCH.ISch_Pin>();
        var duplicates = new List<string>();
        foreach (var component in Components(path).Where(value => uids.Contains(value.GetState_UniqueId() ?? "")))
            foreach (var pin in Pins(component))
                if (!result.TryAdd((component.GetState_UniqueId()!.ToUpperInvariant(), pin.GetState_Designator() ?? ""), pin))
                    duplicates.Add($"{component.GetState_UniqueId()}/{pin.GetState_Designator()}");
        if (duplicates.Count > 0)
            throw new ApiException(422, "PIN_SWAP_GROUP_PIN_AMBIGUOUS", "A pin number occurs more than once on one placed part.", new { duplicates });
        return result;
    }

    private static JsonArray Read(string path, HashSet<string>? filter)
    {
        var rows = new JsonArray();
        foreach (var component in Components(path).Where(value => filter is null || filter.Contains(value.GetState_UniqueId() ?? "")))
        {
            var pins = new JsonArray();
            foreach (var pin in Pins(component))
            {
                var row = new JsonObject { { "designator", pin.GetState_Designator() ?? "" }, { "name", pin.GetState_Name() ?? "" } };
                foreach (var field in Fields)
                    row[field] = Get(pin, field);
                pins.Add(row);
            }
            rows.Add(new JsonObject
            {
                { "stable_id", component.GetState_UniqueId() ?? "" },
                { "designator", SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "" },
                { "part_id", component.GetState_CurrentPartID() },
                { "pins", pins }
            });
        }
        return rows;
    }

    private static SCH.ISch_Pin[] Pins(SCH.ISch_Component component)
    {
        var part = component.GetState_CurrentPartID();
        var values = new List<SCH.ISch_Pin>();
        var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component) ?? throw new ApiException(422, "SCH_COMPONENT_ITERATOR_UNAVAILABLE", component.GetState_UniqueId() ?? "");
        try
        {
            for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
            {
                if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    continue;
                var pin = (SCH.ISch_Pin)child;
                // Pins of other parts (OwnerPartId) and of other display modes stay out; part 0 pins are common to every part.
                if (pin.GetState_OwnerPartId() is var owner && owner > 0 && owner != part)
                    continue;
                if (pin.GetState_OwnerPartDisplayMode() != component.GetState_DisplayMode())
                    continue;
                values.Add(pin);
            }
        }
        finally { var owned = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        return [.. values];
    }

    private static SCH.ISch_Component[] Components(string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "");
        var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
        var values = new List<SCH.ISch_Component>();
        try
        {
            for (var item = SCH.ISch_IteratorHelper.FirstSchObject(iterator); item is not null; item = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                if (item.Internal_GetState_ObjectId() == (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    values.Add((SCH.ISch_Component)item);
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return [.. values];
    }

    private static IServerDocument Open(IClient client, string path) => OpenedModifiedDocuments.Open(client, "SCH", path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", path);
    private static void Close(IClient client, string path)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var document = IClientHelper.GetDocumentByPath(client, path);
            if (document is null)
                return;
            IClientHelper.CloseDocument(client, document);
            Thread.Sleep(50);
        }
        throw new ApiException(422, "SCHDOC_CLOSE_FAILED", path);
    }
    private static string RequireSchDoc(JsonElement value)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(value, "path"));
        if (!File.Exists(path) || !path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(404, "SCHDOC_NOT_FOUND", path);
        return path;
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "INVALID_PARAMS", $"{name} is required.");
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, $"{Path.GetFileName(path)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak");
        { File.Copy(path, backup, false); Etch.ProviderData.RestartRollbackCore.Track(path, backup); }
        return backup;
    }
    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
}

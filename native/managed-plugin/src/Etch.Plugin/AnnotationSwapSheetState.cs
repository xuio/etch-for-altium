using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Altium.WorkspaceManager.Core;
using Altium.WorkspaceManager.DataModel;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

/// <summary>Who made a document modified, and what etch's own compile changed in the schematic sheets.
/// The clean-document check guards the user's unsaved work: its snapshot is taken before etch resolves or compiles
/// anything. A sheet that etch's compile left modified is recorded with its object-state hash, so a later job sees it
/// as etch's (same hash) or as the user's (hash moved on). Object level: every schematic object's ObjectRecords
/// fingerprint (kind, text, location, bounds, owner, pin/parameter detail), keyed by unique id.</summary>
internal static partial class AnnotationSwapActions
{
    /// <summary>StableFingerprint: for parameters and text strings only, the fingerprint without the bounding rectangle
    /// (which follows the evaluated text, e.g. a ticking clock special string); null for every other kind.</summary>
    /// <summary>OwnerUid and StableNoOwner (parameters only: the stable fingerprint without owner) feed the
    /// SWAP-TEMPLATE-REIDENTIFIED rule.</summary>
    internal sealed record SheetObject(string Kind, string? UniqueId, string Fingerprint, string? Text, PinSwapSheetCheck.PinFacts? Pin = null, string? StableFingerprint = null, string? OwnerUid = null, string? StableNoOwner = null);
    internal sealed record SheetState(string Path, bool Loaded, bool Modified, string Hash, IReadOnlyDictionary<string, SheetObject> Objects);

    /// <summary>Sheets left modified by etch's own compile: path -> (object-state hash after that compile, real object changes it made).</summary>
    private static readonly ConcurrentDictionary<string, (string Hash, JsonArray Changes)> EtchCompileDirty = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Schematic object kinds a pin swap may change on the sheets (net-label update method); annotation also
    /// changes designators and component/parameter text.</summary>
    private static readonly string[] SwapSheetKinds = ["net-label", "wire", "junction"];
    private static readonly string[] ReidentifiableSheetKinds = ["template"];
    private static readonly string[] AnnotationSheetKinds = ["net-label", "wire", "junction", "designator", "parameter", "component"];

    private static HashSet<string> OpenModifiedPaths(IClient client)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (var documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
            {
                var document = module.GetDocuments(documentIndex);
                var path = document?.GetFileName();
                if (document is null || string.IsNullOrWhiteSpace(path) || !document.GetModified())
                    continue;
                try { result.Add(Path.GetFullPath(path)); }
                catch (Exception) { result.Add(path); }
            }
        }
        return result;
    }

    private static SheetState ReadSheet(IClient client, string path)
    {
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
        var sheet = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path);
        if (sheet is null)
            return new SheetState(path, false, false, "", new Dictionary<string, SheetObject>());
        var owners = new Dictionary<object, SCH.ISch_BasicContainer>(ReferenceEqualityComparer.Instance);
        var objects = new Dictionary<string, SheetObject>(StringComparer.Ordinal);
        // Implementation/model-map records are not graphical objects (same exclusion as the selection readback).
        foreach (var value in ObjectRecords.SchObjects(sheet, owners).Where(ObjectRecords.IsSchSelectable).Cast<SCH.ISch_GraphicalObject>())
        {
            ObjectRecords.Record record;
            try { record = ObjectRecords.Sch(value, owners.GetValueOrDefault(value), path, ""); }
            catch (Exception error)
            {
                // Kept in the comparison: an unreadable object that appears or disappears still counts as a change.
                var kind = AltiumEnum.NameOf((SCH.TObjectId)value.Internal_GetState_ObjectId()) ?? "unknown";
                var bad = "unreadable:" + kind;
                for (var n = 2; objects.ContainsKey(bad); n++)
                    bad = "unreadable:" + kind + "#" + n;
                objects[bad] = new SheetObject(kind, null, "unreadable:" + error.Message, null);
                continue;
            }
            var key = record.unique_id ?? "fp:" + record.locator.fingerprint_sha256;
            for (var n = 2; objects.ContainsKey(key); n++)
                key = (record.unique_id ?? "fp:" + record.locator.fingerprint_sha256) + "#" + n;
            objects[key] = new SheetObject(record.kind, record.unique_id, record.locator.fingerprint_sha256, value.GetState_Text(), PinFactsOf(value), StableFingerprintOf(record, value), record.owner?.unique_id, StableNoOwnerOf(record, value));
        }
        var hash = CanonicalJson.Hash(objects.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new[] { pair.Key, pair.Value.Fingerprint }).ToArray());
        return new SheetState(path, true, IClientHelper.GetDocumentByPath(client, path)?.GetModified() == true, hash, objects);
    }

    /// <summary>ObjectRecords fingerprint fields of a parameter or text string except the bounds (SWAP-COMPILE-FALSE-CHANGE);
    /// null for every other kind.</summary>
    private static string? StableFingerprintOf(ObjectRecords.Record record, SCH.ISch_GraphicalObject value)
    {
        if (!CompileTransientRules.ClockTextKinds.Contains(record.kind))
            return null;
        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location(value);
        var name = record.kind == "parameter" ? ((SCH.ISch_Parameter)value).GetState_Name() : null;
        return CanonicalJson.Hash(new { record.kind, record.unique_id, owner = record.owner?.unique_id, at = new[] { at.X, at.Y }, text = value.GetState_Text(), owner_part_id = value.GetState_OwnerPartId(), owner_display_mode = value.GetState_OwnerPartDisplayMode(), name });
    }

    /// <summary>Parameters only: StableFingerprintOf without the owner (SWAP-TEMPLATE-REIDENTIFIED); null otherwise.</summary>
    private static string? StableNoOwnerOf(ObjectRecords.Record record, SCH.ISch_GraphicalObject value)
    {
        if (record.kind != "parameter")
            return null;
        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location(value);
        return CanonicalJson.Hash(new { record.kind, record.unique_id, at = new[] { at.X, at.Y }, text = value.GetState_Text(), owner_part_id = value.GetState_OwnerPartId(), owner_display_mode = value.GetState_OwnerPartDisplayMode(), name = ((SCH.ISch_Parameter)value).GetState_Name() });
    }

    /// <summary>Pin identity (number, name, electrical type) and position (location, orientation, length, owner,
    /// part) for the "pin" update method's sheet check; null for every other kind.</summary>
    private static PinSwapSheetCheck.PinFacts? PinFactsOf(SCH.ISch_GraphicalObject value)
    {
        if (value.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
            return null;
        var pin = (SCH.ISch_Pin)value;
        var location = SCH.ISch_GraphicalObjectHelper.GetState_Location(value);
        var geometry = CanonicalJson.Hash(new { at = new[] { location.X, location.Y }, orientation = pin.Internal_GetState_Orientation().ToString(), length = pin.GetState_PinLength(), display_mode = value.GetState_OwnerPartDisplayMode() });
        var owner = SCH.ISch_PinHelper.OwnerSchComponent(pin);
        return new PinSwapSheetCheck.PinFacts(owner is null ? null : owner.GetState_UniqueId(), pin.GetState_OwnerPartId(), pin.GetState_Designator() ?? "", pin.GetState_Name() ?? "", pin.Internal_GetState_Electrical().ToString(), geometry);
    }

    private static object? PinDetail(PinSwapSheetCheck.PinFacts? pin) => pin is null ? null : new { owner_unique_id = pin.OwnerUid, part_id = pin.PartId, number = pin.Number, name = pin.Name, electrical = pin.Electrical, geometry_sha256 = pin.Geometry };

    private static Dictionary<string, SheetState> ReadSheets(IClient client, IEnumerable<string> paths, bool openMissing)
    {
        var result = new Dictionary<string, SheetState>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // A sheet that is not loaded yet holds no unsaved edits; load it from disk so the pre-compile readback exists.
            if (openMissing && File.Exists(path) && IClientHelper.GetDocumentByPath(client, path) is null)
                _ = IClientHelper.OpenDocument(client, "SCH", path);
            result[path] = ReadSheet(client, path);
        }
        return result;
    }

    /// <summary>Object-level difference of one sheet (added / removed / changed, by unique id or fingerprint).
    /// clockIds: unique ids the guarded compile permitted as clock-text changes on this sheet; a changed row that is
    /// only that clock's bounds goes to clockTicks instead of the changes (SWAP-COMPILE-FALSE-CHANGE).</summary>
    private static JsonArray SheetDiff(SheetState before, SheetState after, IReadOnlySet<string>? clockIds = null, JsonArray? clockTicks = null, JsonArray? benign = null)
    {
        var changes = new JsonArray();
        // A sheet template Altium re-instantiates on save/reopen comes back under a new unique id with the same
        // fingerprint (kind, text = template path, location, bounds, owner): one "reidentified" row, not a loss.
        // Only the template kind (no cross-document link); every other kind keeps its unique-id identity.
        var paired = new HashSet<string>(StringComparer.Ordinal);
        var reidentified = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, old) in before.Objects.Where(pair => ReidentifiableSheetKinds.Contains(pair.Value.Kind) && !after.Objects.ContainsKey(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var match = after.Objects.Where(pair => !before.Objects.ContainsKey(pair.Key) && !paired.Contains(pair.Key) && pair.Value.Kind == old.Kind && pair.Value.Fingerprint == old.Fingerprint && pair.Value.Text == old.Text).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key).FirstOrDefault();
            if (match is null)
                continue;
            paired.Add(key);
            paired.Add(match);
            if (old.UniqueId is not null && after.Objects[match].UniqueId is { } renewed)
                reidentified[old.UniqueId] = renewed;
            benign?.Add(new JsonObject { { "document", Path.GetFileName(before.Path) }, { "kind", old.Kind }, { "unique_id", after.Objects[match].UniqueId }, { "unique_id_before", old.UniqueId }, { "note", "template re-instantiated by Altium on save/reopen; same path and fingerprint" } });
            changes.Add(new JsonObject { { "document", Path.GetFileName(before.Path) }, { "change", "reidentified" }, { "kind", old.Kind }, { "unique_id", after.Objects[match].UniqueId }, { "unique_id_before", old.UniqueId }, { "text_before", old.Text }, { "text_after", after.Objects[match].Text } });
        }
        foreach (var key in before.Objects.Keys.Union(after.Objects.Keys).Order(StringComparer.Ordinal))
        {
            if (paired.Contains(key))
                continue;
            var had = before.Objects.TryGetValue(key, out var old);
            var has = after.Objects.TryGetValue(key, out var now);
            if (had && has && old!.Fingerprint == now!.Fingerprint)
                continue;
            if (had && has && benign is not null && CompileTransientRules.TemplateParameterBenign(old!.Kind, now!.Kind, old.UniqueId, now.UniqueId, old.Text, now.Text, old.OwnerUid, now.OwnerUid, old.StableNoOwner, now.StableNoOwner, reidentified))
            {
                benign.Add(new JsonObject { { "document", Path.GetFileName(before.Path) }, { "kind", old.Kind }, { "unique_id", old.UniqueId }, { "owner_before", old.OwnerUid }, { "owner_after", now.OwnerUid }, { "text", old.Text }, { "note", "byte-identical parameter on a sheet whose template Altium re-instantiated" } });
                continue;
            }
            if (had && has && clockTicks is not null && CompileTransientRules.ClockBoundsOnly(old!.Kind, old.UniqueId, old.StableFingerprint, now!.StableFingerprint, clockIds) && old.Kind == now.Kind && old.UniqueId == now.UniqueId)
            {
                clockTicks.Add(new JsonObject { { "document", Path.GetFileName(before.Path) }, { "kind", old.Kind }, { "unique_id", old.UniqueId }, { "note", "bounds only; clock text change permitted by the guarded compile" } });
                continue;
            }
            var item = (now ?? old)!;
            var row = new JsonObject { { "document", Path.GetFileName(before.Path) }, { "change", !had ? "added" : !has ? "removed" : "changed" }, { "kind", item.Kind }, { "unique_id", item.UniqueId }, { "text_before", old?.Text }, { "text_after", now?.Text } };
            if (item.Pin is not null)
            {
                row["pin_before"] = JsonSerializer.SerializeToNode(PinDetail(old?.Pin), JsonOptions.Default);
                row["pin_after"] = JsonSerializer.SerializeToNode(PinDetail(now?.Pin), JsonOptions.Default);
            }
            changes.Add(row);
        }
        return changes;
    }

    /// <summary>Compile effect of one Context: per sheet the modified flag before/after etch's compile and the
    /// object-level changes the compile made (also those an earlier etch compile made and left unsaved).</summary>
    private static (string[] UserModified, JsonObject Effect) CompileEffect(HashSet<string> modifiedBefore, string[] projectDocuments, Dictionary<string, SheetState> pre, Dictionary<string, SheetState> post, JsonNode? transientCleanup = null)
    {
        var clockIds = CompileTransientRules.PermittedClockIds(transientCleanup);
        var user = new List<string>();
        foreach (var path in projectDocuments.Where(modifiedBefore.Contains))
        {
            var etch = pre.TryGetValue(path, out var sheet) && EtchCompileDirty.TryGetValue(path, out var entry) && entry.Hash == sheet.Hash;
            if (!etch)
                user.Add(path);
        }
        var sheets = new JsonArray();
        var real = 0;
        foreach (var (path, before) in pre.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            var after = post[path];
            // Not loaded before the compile: no unsaved state existed; the guarded compile's census compared it.
            var clockTicks = new JsonArray();
            var changes = before.Loaded ? SheetDiff(before, after, clockIds.GetValueOrDefault(path), clockTicks) : new JsonArray();
            if (modifiedBefore.Contains(path) && !user.Contains(path, StringComparer.OrdinalIgnoreCase) && EtchCompileDirty.TryGetValue(path, out var earlier))
                foreach (var change in earlier.Changes)
                    changes.Add(change!.DeepClone());
            real += changes.Count;
            if (after.Modified && !user.Contains(path, StringComparer.OrdinalIgnoreCase))
                EtchCompileDirty[path] = (after.Hash, (JsonArray)changes.DeepClone());
            else if (!after.Modified)
                EtchCompileDirty.TryRemove(path, out _);
            sheets.Add(new JsonObject { { "document", Path.GetFileName(path) }, { "loaded_before_compile", before.Loaded }, { "modified_before_etch", modifiedBefore.Contains(path) }, { "modified_by", user.Contains(path, StringComparer.OrdinalIgnoreCase) ? "user" : modifiedBefore.Contains(path) ? "earlier-etch-compile" : after.Modified ? "this-compile" : "none" }, { "modified_after_compile", after.Modified }, { "object_count", after.Objects.Count }, { "compared_by", before.Loaded ? "object-records" : "guarded-compile-census" }, { "object_state_unchanged", before.Hash == after.Hash }, { "changes", changes }, { "clock_bounds_only", clockTicks } });
        }
        return (user.ToArray(), new JsonObject { { "comparison", "ObjectRecords fingerprint per schematic object, before vs after etch's compile" }, { "real_object_change_count", real }, { "sheets", sheets } });
    }

    /// <summary>etch's compile ran but the run failed before its effect was recorded (post-compile readback or
    /// effect threw). Register every sheet this run found clean and the compile left modified as etch's own, so the
    /// failed run never looks like a user edit later. Sheets modified before etch opened the project stay out (they
    /// keep refusing as user work). A sheet that cannot be read stays unregistered: it refuses later (safe side).</summary>
    private static void RecordInterruptedCompile(IClient client, HashSet<string> modifiedBefore, Dictionary<string, SheetState> pre)
    {
        foreach (var (path, before) in pre)
        {
            if (modifiedBefore.Contains(path))
                continue;
            try
            {
                var after = ReadSheet(client, path);
                if (!after.Modified)
                    continue;
                // A sheet loaded by this run has no pre-compile readback: record an unknown change so a later apply
                // refuses (ANNOTATION_SWAP_COMPILE_CHANGED_OBJECTS) instead of saving it, while it never counts as user work.
                EtchCompileDirty[path] = (after.Hash, before.Loaded ? SheetDiff(before, after) : new JsonArray(new JsonObject { { "document", Path.GetFileName(path) }, { "change", "unknown" }, { "kind", "sheet" }, { "note", "loaded by a run that failed after etch's compile; no pre-compile readback" } }));
            }
            catch (Exception)
            {
                // Unreadable after the failure: leave it unregistered, a later run refuses it as unsaved work.
            }
        }
    }

    private static void RequireUserClean(NativeContext context)
    {
        if (context.UserModified.Length > 0)
            throw new ApiException(409, "UNSAVED_DOCUMENT_CHANGES", "Refusing annotation/swap with documents that were modified before etch touched them (unsaved user edits).", context.UserModified);
    }

    /// <summary>Etch's compile must not change real schematic objects; such changes are never saved silently.</summary>
    private static void RequireCompileUnchanged(NativeContext context, string phase)
    {
        if (context.CompileEffect?["real_object_change_count"]?.GetValue<int>() is > 0)
            throw new ApiException(409, "ANNOTATION_SWAP_COMPILE_CHANGED_OBJECTS", "Etch's own project compile changed schematic objects; refusing to save them.", new JsonObject { { "phase", phase }, { "compile_effect", context.CompileEffect!.DeepClone() } });
    }

    /// <summary>Post-apply proof: the reopened sheets differ from the pre-apply (pre-compile) readback only in object
    /// kinds the declared transaction may change.</summary>
    private static JsonObject SheetReadback(Dictionary<string, SheetState> before, Dictionary<string, SheetState> after, bool swapOnly, IReadOnlyList<PinSwapSheetCheck.DeclaredPair>? pinSwapPairs = null)
    {
        var allowed = swapOnly ? SwapSheetKinds : AnnotationSheetKinds;
        var changes = new JsonArray();
        var benign = new JsonArray();
        foreach (var (path, old) in before.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (!after.TryGetValue(path, out var now))
            {
                changes.Add(new JsonObject { { "document", Path.GetFileName(path) }, { "change", "sheet-missing" }, { "kind", "sheet" } });
                continue;
            }
            foreach (var change in SheetDiff(old, now, benign: benign))
                changes.Add(change!.DeepClone());
        }
        // "pin" update method: pin rows pass only when they are exactly a declared swap of this plan (per sheet).
        var swapPins = new HashSet<string>(StringComparer.Ordinal);
        var pinCheck = new JsonArray();
        if (pinSwapPairs is { Count: > 0 })
            foreach (var (path, old) in before.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!after.TryGetValue(path, out var now))
                    continue;
                static Dictionary<string, PinSwapSheetCheck.PinFacts> Pins(SheetState sheet) => sheet.Objects.Where(pair => pair.Value.Pin is not null && pair.Value.UniqueId is not null).ToDictionary(pair => pair.Value.UniqueId!, pair => pair.Value.Pin!, StringComparer.Ordinal);
                var oldPins = Pins(old);
                if (!pinSwapPairs.Any(pair => oldPins.Values.Any(pin => string.Equals(pin.OwnerUid, pair.ComponentUid, StringComparison.OrdinalIgnoreCase))))
                    continue;
                var outcome = PinSwapSheetCheck.Evaluate(oldPins, Pins(now), pinSwapPairs);
                foreach (var id in outcome.Allowed)
                    swapPins.Add(Path.GetFileName(path) + "|" + id);
                foreach (var note in outcome.Notes)
                    pinCheck.Add((JsonNode?)(Path.GetFileName(path) + ": " + note));
            }
        bool DeclaredSwapPin(JsonObject change) => change["kind"]?.GetValue<string>() == "pin" && change["change"]?.GetValue<string>() == "changed" && swapPins.Contains(change["document"]?.GetValue<string>() + "|" + change["unique_id"]?.GetValue<string>());
        var unintended = new JsonArray(changes.OfType<JsonObject>().Where(change => change["change"]?.GetValue<string>() != "reidentified" && !allowed.Contains(change["kind"]?.GetValue<string>() ?? "") && !DeclaredSwapPin(change)).Select(change => (JsonNode?)change.DeepClone()).ToArray());
        var result = new JsonObject { { "comparison", "reopened sheets vs pre-apply pre-compile readback (ObjectRecords fingerprints)" }, { "allowed_kinds", new JsonArray(allowed.Select(kind => (JsonNode?)kind).ToArray()) }, { "compared_object_count", before.Values.Sum(sheet => sheet.Objects.Count) }, { "pin_swap_check", pinSwapPairs is { Count: > 0 } ? pinCheck : null }, { "changes", changes }, { "benign_reidentified", benign }, { "unintended", unintended } };
        if (unintended.Count > 0)
            throw new ApiException(422, "ANNOTATION_SWAP_UNINTENDED_SHEET_CHANGE", "Reopened schematic differs from the pre-apply readback beyond the declared transaction.", result);
        return result;
    }
}

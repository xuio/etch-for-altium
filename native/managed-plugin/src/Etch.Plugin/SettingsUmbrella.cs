using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// The <c>settings.*</c> umbrella over the reviewed Altium preference catalogue: inspect, a hash-bound plan,
/// apply (typed backup of every reviewed key, expected-value write, readback, full rollback on any mismatch,
/// receipt), restore from a receipt, and a portable profile (export; import yields a plan, never a write).
/// Tiers: R0/R1 = low (plan then apply), R2 = approval (sealed operator approval), project/document meaning =
/// TOP through the owning typed writers (delegated, never duplicated here), D = never read or written.
/// <c>altium.settings.get/apply</c> stay as aliases of the same reads and writes.
/// </summary>
internal static class SettingsUmbrella
{
    private const string PlanSchema = "org.etch.settings-plan";
    private const string ReceiptSchema = "org.etch.settings-receipt";
    private const string RestoreSchema = "org.etch.settings-restore-receipt";
    private const string ProfileSchema = "org.etch.settings-profile";
    private const string BackupSchema = "org.etch.settings-backup";
    private const string Version = "1.0.0";
    private static readonly string[] Sections = [SettingsActions.Advanced, SettingsActions.PcbEditor, SettingsActions.SchEditor];
    private static readonly Regex Id = new("^[0-9a-f]{12}-[0-9]{8}-[0-9]{6}$", RegexOptions.CultureInvariant);

    /// <summary>Project, document and workspace settings: owned by their typed writers (TOP tier for project meaning).</summary>
    private static readonly (string Domain, string Surface, string Read, string Write, string Tier)[] Delegates =
    [
        ("project", "options", "project.options.pull", "project.options.plan -> project.options.apply", "top"),
        ("project", "parameters", "project.parameters.inspect", "project.parameters.apply", "top"),
        ("project", "variants", "design.variant.pull", "design.variant.plan -> design.variant.apply", "top"),
        ("document", "schdoc.sheet", "schematic.document.set-sheet (dry run)", "schematic.document.set-sheet", "low"),
        ("document", "pcbdoc.grids", "pcb.grids.inspect", "pcb.grids.apply", "low"),
        ("document", "pcbdoc.board", "design.pcb.pull", "design.pcb.plan -> design.pcb.apply", "top"),
        ("document", "outjob", "design.outjob.pull", "design.outjob.plan -> design.outjob.apply", "approval"),
        ("document", "draftsman", "design.draftsman.pull", "design.draftsman.plan -> design.draftsman.apply", "low"),
        ("workspace", "dsnwrk", "design.workspace.pull", "design.workspace.plan -> design.workspace.apply", "low"),
    ];

    internal static string TierOf(string risk) => risk switch { "R0" or "R1" => "low", "R2" => "approval", _ => "deny" };

    internal static string EffectOf(string section, string key) =>
        section == SettingsActions.Advanced && SettingsActions.RestartKeys.Contains(key) ? "restart" : "live";

    /// <summary><c>settings.inspect</c>: reviewed values with risk, tier and effect, fingerprints and the delegation map.</summary>
    internal static object Inspect(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.inspect params", "sections", "keys");
        var sections = Strings(parameters, "sections");
        var keys = Strings(parameters, "keys");
        foreach (var section in sections.Where(value => !Sections.Contains(value)))
            throw new ApiException(400, "SETTINGS_SECTION_UNKNOWN", section, new { allowed = Sections });
        foreach (var key in keys.Where(Denied))
            throw DeniedError(key);
        var rows = SettingsActions.Rows(client, null).Where(row => (sections.Count == 0 || sections.Contains(row.Section)) && (keys.Count == 0 || keys.Contains(row.Key))).ToArray();
        return new
        {
            schema = "org.etch.settings-inspect",
            version = Version,
            altium_version = SettingsActions.AltiumVersionStamp(),
            instance = InstanceConfiguration.Id,
            fingerprint = SettingsActions.FingerprintOf(client, rows.Select(row => (row.Section, row.Key)).ToArray()),
            engine = SettingsActions.EngineSummary(client),
            counts = new
            {
                reviewed = rows.Length,
                low = rows.Count(row => Tier(row) == "low"),
                approval = rows.Count(row => Tier(row) == "approval"),
                restart = rows.Count(row => EffectOf(row.Section, row.Key) == "restart"),
            },
            settings = rows.Select(row => new
            {
                section = row.Section, key = row.Key, type = row.Type, value = row.Value, default_value = row.Default, writable = row.Writable,
                risk = SettingsActions.RiskOf(row.Section, row.Key), tier = Tier(row), effect = EffectOf(row.Section, row.Key)
            }).ToArray(),
            delegated = Delegates.Select(item => new { domain = item.Domain, surface = item.Surface, read = item.Read, write = item.Write, tier = item.Tier }).ToArray(),
            other_altium_processes = SettingsActions.OtherAltiumProcesses(),
            note = "Unreviewed names (altium.settings.census) are read-only; denied names are never read or written; string values are never read."
        };
    }

    /// <summary><c>settings.plan</c>: a hash-bound plan of {section, key, to} changes against the current values.</summary>
    internal static object Plan(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.plan params", "changes");
        if (!parameters.TryGetProperty("changes", out var element) || element.ValueKind != JsonValueKind.Array || element.GetArrayLength() is < 1 or > 128)
            throw new ApiException(400, "SETTINGS_CHANGES_REQUIRED", "Provide 1-128 changes as {section, key, to}.");
        var changes = element.EnumerateArray().Select(value =>
        {
            JsonFields.Only(value, "settings.plan change", "section", "key", "to");
            if (!value.TryGetProperty("to", out var to))
                throw new ApiException(400, "FIELD_REQUIRED", "to");
            return (Section: JsonFields.String(value, "section") ?? "", Key: JsonFields.String(value, "key") ?? "", To: to.Clone());
        }).ToArray();
        return BuildPlan(client, changes, "request", []);
    }

    /// <summary><c>settings.apply</c>: backup, typed write, readback, full rollback on any mismatch, receipt.</summary>
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.apply params", "plan", "approval_path", "attribution_ledger_path", "allow_other_altium", "accept_restart");
        // Bad approval inputs refuse before any read, backup or write (no-op without approval_path).
        ApprovalAttributionActions.Preflight(parameters);
        var plan = ReadDocument(parameters, "plan", PlanSchema);
        if (!Equals(plan["altium_version"]?.GetValue<string>(), SettingsActions.AltiumVersionStamp()))
            throw new ApiException(409, "SETTINGS_PLAN_ALTIUM_CHANGED", "The plan was made for another Altium build; plan again.");
        var items = Items(plan["items"]);
        foreach (var item in items)
        {
            if (Denied(item.Key))
                throw DeniedError(item.Key);
            if (SettingsActions.RiskOf(item.Section, item.Key) is not { } risk || risk != item.Risk)
                throw new ApiException(409, "SETTINGS_PLAN_CATALOGUE_CHANGED", $"{item.Section}/{item.Key} is no longer reviewed as {item.Risk}; plan again.");
        }
        var restart = items.Any(item => EffectOf(item.Section, item.Key) == "restart");
        if (restart && !JsonFields.Bool(parameters, "accept_restart", false))
            throw new ApiException(409, "SETTINGS_RESTART_REQUIRED", "The plan contains settings Altium applies after a restart; pass accept_restart to write them now and restart the instance later.",
                new { keys = items.Where(item => EffectOf(item.Section, item.Key) == "restart").Select(item => $"{item.Section}/{item.Key}").ToArray() });
        var needsApproval = items.Any(item => TierOf(item.Risk) == "approval");
        ApprovalAttributionActions.Attribution? attribution = null;
        if (needsApproval)
        {
            if (!parameters.TryGetProperty("approval_path", out _))
                throw new ApiException(403, "SETTINGS_APPROVAL_REQUIRED", "The plan changes engine or output behaviour (R2); apply it with an operator approval of this plan hash.",
                    new { plan_hash = plan["content_hash"]?.GetValue<string>(), keys = items.Where(item => TierOf(item.Risk) == "approval").Select(item => $"{item.Section}/{item.Key}").ToArray() });
            attribution = ApprovalAttributionActions.Require(parameters, plan);
        }
        else if (parameters.TryGetProperty("approval_path", out _))
            throw new ApiException(400, "SETTINGS_APPROVAL_NOT_NEEDED", "Low-tier plans apply without an approval; nothing was consumed.");
        SettingsActions.RequireOtherAltium(JsonFields.Bool(parameters, "allow_other_altium", false));
        var planHash = plan["content_hash"]!.GetValue<string>();
        var receipt = new JsonObject
        {
            ["schema"] = ReceiptSchema, ["version"] = Version, ["altium_version"] = SettingsActions.AltiumVersionStamp(),
            ["instance"] = InstanceConfiguration.Id, ["plan_hash"] = planHash, ["tier"] = plan["tier"]?.DeepClone(),
            ["applied_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        if (items.Count == 0)
        {
            receipt["status"] = "unchanged";
            receipt["changes"] = new JsonArray();
            receipt["content_hash"] = ProviderDocuments.QualifiedHash(receipt);
            return receipt;
        }
        var backup = Backup(client, planHash);
        var applied = SettingsActions.ApplyCore(client, items.Select(item => (item.Section, item.Key, Element(item.From), Element(item.To))).ToArray());
        receipt["status"] = "applied";
        receipt["backup"] = new JsonObject { ["id"] = backup.Id, ["content_hash"] = backup.Hash, ["keys"] = backup.Count };
        receipt["changes"] = Changes(applied);
        receipt["restart"] = new JsonObject
        {
            ["pending"] = restart,
            ["keys"] = new JsonArray(items.Where(item => EffectOf(item.Section, item.Key) == "restart").Select(item => (JsonNode)JsonValue.Create($"{item.Section}/{item.Key}")!).ToArray()),
            ["note"] = restart ? "Written and read back; Altium applies these after this instance restarts. etch never restarts an instance it does not own." : null
        };
        receipt["other_altium_processes"] = SettingsActions.OtherAltiumProcesses();
        receipt["shared_preferences_warning"] = SettingsActions.OtherAltiumProcesses() > 0 ? SettingsActions.WriteBackWarning : null;
        receipt["engine_fingerprint_changed"] = items.Any(item => SettingsActions.EngineKeys.Contains((item.Section, item.Key)));
        if (attribution is not null)
            ApprovalAttributionActions.Attach(receipt, attribution);
        var (id, path) = Store("receipts", receipt);
        if (attribution is not null)
            ApprovalAttributionActions.Commit(attribution, path, receipt["content_hash"]!.GetValue<string>());
        receipt["receipt_id"] = id;
        return receipt;
    }

    /// <summary><c>settings.restore</c>: write the prior values of a receipt back (expected = the applied values), with readback.</summary>
    internal static object Restore(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.restore params", "receipt_id", "allow_other_altium", "accept_restart");
        var receipt = Load("receipts", JsonFields.String(parameters, "receipt_id"), ReceiptSchema);
        var backupInfo = receipt["backup"] as JsonObject ?? throw new ApiException(409, "SETTINGS_RECEIPT_UNCHANGED", "The receipt applied no change.");
        var backup = Load("backups", backupInfo["id"]?.GetValue<string>(), BackupSchema);
        if (backup["content_hash"]?.GetValue<string>() != backupInfo["content_hash"]?.GetValue<string>())
            throw new ApiException(409, "SETTINGS_BACKUP_MISMATCH", "The backup does not match the receipt.");
        var saved = (backup["settings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToDictionary(row => (row["section"]!.GetValue<string>(), row["key"]!.GetValue<string>()), row => row["current"]);
        var changes = (receipt["changes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(row =>
        {
            var section = row["section"]!.GetValue<string>();
            var key = row["key"]!.GetValue<string>();
            if (Denied(key))
                throw DeniedError(key);
            if (!saved.TryGetValue((section, key), out var prior) || !JsonNode.DeepEquals(prior, row["from"]))
                throw new ApiException(409, "SETTINGS_BACKUP_MISMATCH", $"{section}/{key} is not in the backup with the receipt's prior value.");
            return (Section: section, Key: key, From: Element(row["to"]), To: Element(prior));
        }).ToArray();
        var restart = changes.Any(item => EffectOf(item.Section, item.Key) == "restart");
        if (restart && !JsonFields.Bool(parameters, "accept_restart", false))
            throw new ApiException(409, "SETTINGS_RESTART_REQUIRED", "The restore contains settings Altium applies after a restart; pass accept_restart.");
        SettingsActions.RequireOtherAltium(JsonFields.Bool(parameters, "allow_other_altium", false));
        var applied = SettingsActions.ApplyCore(client, changes);
        var result = new JsonObject
        {
            ["schema"] = RestoreSchema, ["version"] = Version, ["altium_version"] = SettingsActions.AltiumVersionStamp(),
            ["instance"] = InstanceConfiguration.Id, ["receipt_hash"] = receipt["content_hash"]?.DeepClone(), ["backup_id"] = backupInfo["id"]?.DeepClone(),
            ["status"] = "restored", ["changes"] = Changes(applied), ["restart_pending"] = restart,
            ["applied_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };
        var (id, _) = Store("receipts", result);
        result["receipt_id"] = id;
        return result;
    }

    /// <summary><c>settings.export</c>: a portable profile of every reviewed, writable scalar (rows carry "current", since the
    /// canonical document hash reserves "value" for strings).</summary>
    internal static object Export(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.export params", "sections");
        var sections = Strings(parameters, "sections");
        foreach (var section in sections.Where(value => !Sections.Contains(value)))
            throw new ApiException(400, "SETTINGS_SECTION_UNKNOWN", section, new { allowed = Sections });
        var profile = new JsonObject
        {
            ["schema"] = ProfileSchema, ["version"] = Version, ["altium_version"] = SettingsActions.AltiumVersionStamp(),
            ["settings"] = Rows(client, row => row.Writable && (sections.Count == 0 || sections.Contains(row.Section)))
        };
        var (id, _) = Store("profiles", profile);
        return new { profile_id = id, count = (profile["settings"] as JsonArray)!.Count, profile };
    }

    /// <summary><c>settings.import</c>: a profile becomes a plan (never a write); unknown or unreviewed keys are listed and skipped.</summary>
    internal static object Import(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "settings.import params", "profile", "profile_id");
        var profile = parameters.TryGetProperty("profile_id", out _)
            ? Load("profiles", JsonFields.String(parameters, "profile_id"), ProfileSchema)
            : ReadDocument(parameters, "profile", ProfileSchema);
        var changes = new List<(string Section, string Key, JsonElement To)>();
        var skipped = new List<string>();
        foreach (var row in (profile["settings"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            var section = row["section"]?.GetValue<string>() ?? "";
            var key = row["key"]?.GetValue<string>() ?? "";
            if (Denied(key))
                throw DeniedError(key);
            if (!Sections.Contains(section) || SettingsActions.RiskOf(section, key) is null)
            {
                skipped.Add($"{section}/{key}");
                continue;
            }
            changes.Add((section, key, Element(row["current"])));
        }
        return BuildPlan(client, changes, "profile:" + profile["content_hash"]!.GetValue<string>(), skipped);
    }

    private static JsonObject BuildPlan(IClient client, IReadOnlyList<(string Section, string Key, JsonElement To)> changes, string source, IReadOnlyList<string> skipped)
    {
        foreach (var change in changes)
        {
            if (Delegates.Any(item => item.Domain == change.Section))
                throw new ApiException(409, "SETTINGS_DELEGATED", $"{change.Section} settings belong to their typed writers.",
                    new { routes = Delegates.Where(item => item.Domain == change.Section).Select(item => new { surface = item.Surface, read = item.Read, write = item.Write, tier = item.Tier }).ToArray() });
            if (Denied(change.Key))
                throw DeniedError(change.Key);
            if (!Sections.Contains(change.Section))
                throw new ApiException(400, "SETTINGS_SECTION_UNKNOWN", change.Section, new { allowed = Sections });
            if (SettingsActions.RiskOf(change.Section, change.Key) is null)
                throw new ApiException(409, "SETTINGS_KEY_UNREVIEWED", $"{change.Section}/{change.Key} is not in the reviewed catalogue; it stays read-only.");
        }
        if (changes.Select(change => (change.Section, change.Key)).Distinct().Count() != changes.Count)
            throw new ApiException(400, "SETTINGS_CHANGE_DUPLICATE", "Each setting may appear once.");
        var wanted = changes.Select(change => (change.Section, change.Key)).ToArray();
        var rows = SettingsActions.Rows(client, wanted).ToDictionary(row => (row.Section, row.Key));
        var items = new JsonArray();
        var unchanged = 0;
        foreach (var change in changes)
        {
            if (!rows.TryGetValue((change.Section, change.Key), out var row))
                throw new ApiException(404, "SETTINGS_KEY_NOT_AVAILABLE", $"{change.Section}/{change.Key} is not present on this Altium build.");
            if (!row.Writable)
                throw new ApiException(409, "SETTINGS_KEY_NOT_WRITABLE", $"{change.Section}/{change.Key} has no public setter.");
            var to = SettingsActions.TypedValue(change.To, row.Type, change.Key);
            if (Equals(to, row.Value))
            {
                unchanged++;
                continue;
            }
            var risk = SettingsActions.RiskOf(change.Section, change.Key)!;
            items.Add(new JsonObject
            {
                ["section"] = change.Section, ["key"] = change.Key, ["type"] = row.Type, ["from"] = Node(row.Value), ["to"] = Node(to),
                ["risk"] = risk, ["tier"] = TierOf(risk), ["effect"] = EffectOf(change.Section, change.Key)
            });
        }
        var tiers = items.OfType<JsonObject>().Select(item => item["tier"]!.GetValue<string>()).ToArray();
        var plan = new JsonObject
        {
            ["schema"] = PlanSchema, ["version"] = Version, ["altium_version"] = SettingsActions.AltiumVersionStamp(), ["source"] = source,
            ["tier"] = tiers.Contains("approval") ? "approval" : "low",
            ["requires_approval"] = tiers.Contains("approval"),
            ["restart_effect"] = items.OfType<JsonObject>().Any(item => item["effect"]!.GetValue<string>() == "restart"),
            ["base_fingerprint"] = wanted.Length == 0 ? null : SettingsActions.FingerprintOf(client, wanted),
            ["unchanged"] = unchanged,
            ["skipped"] = new JsonArray(skipped.Select(value => (JsonNode)JsonValue.Create(value)!).ToArray()),
            ["items"] = items
        };
        plan["content_hash"] = ProviderDocuments.QualifiedHash(plan);
        return plan;
    }

    private sealed record Item(string Section, string Key, string Risk, JsonNode? From, JsonNode? To);

    private static List<Item> Items(JsonNode? node) => (node as JsonArray ?? throw new ApiException(400, "SETTINGS_PLAN_INVALID", "items")).Select(value =>
    {
        var item = value as JsonObject ?? throw new ApiException(400, "SETTINGS_PLAN_INVALID", "item");
        return new Item(item["section"]?.GetValue<string>() ?? "", item["key"]?.GetValue<string>() ?? "", item["risk"]?.GetValue<string>() ?? "", item["from"], item["to"]);
    }).ToList();

    private static JsonArray Changes(SettingsActions.Applied applied) => new(applied.Changes.Select(change => (JsonNode)new JsonObject
    {
        ["section"] = change.Section, ["key"] = change.Key, ["type"] = change.Type, ["from"] = Node(change.From), ["to"] = Node(change.To),
        ["readback"] = Node(change.Readback), ["adopted"] = Equals(change.Readback, change.To), ["effect"] = EffectOf(change.Section, change.Key),
        ["persistence"] = change.Section == SettingsActions.Advanced ? "stored" : "in_memory_until_normal_exit"
    }).ToArray());

    private static JsonArray Rows(IClient client, Func<(string Section, string Key, string Type, object? Value, object? Default, bool Writable), bool> filter) =>
        new(SettingsActions.Rows(client, null).Where(filter).Select(row => (JsonNode)new JsonObject
        {
            ["section"] = row.Section, ["key"] = row.Key, ["type"] = row.Type, ["current"] = Node(row.Value)
        }).ToArray());

    /// <summary>etch's own typed export of every reviewed key, written before any change (Altium's SaveSettingsToFiles writes nothing here).</summary>
    private static (string Id, string Hash, int Count) Backup(IClient client, string planHash)
    {
        var backup = new JsonObject
        {
            ["schema"] = BackupSchema, ["version"] = Version, ["altium_version"] = SettingsActions.AltiumVersionStamp(), ["instance"] = InstanceConfiguration.Id,
            ["plan_hash"] = planHash, ["settings"] = Rows(client, _ => true)
        };
        var (id, _) = Store("backups", backup);
        return (id, backup["content_hash"]!.GetValue<string>(), (backup["settings"] as JsonArray)!.Count);
    }

    private static (string Id, string Path) Store(string kind, JsonObject document)
    {
        document["content_hash"] = ProviderDocuments.QualifiedHash(document);
        var id = document["content_hash"]!.GetValue<string>()[7..19] + "-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var folder = Path.Combine(InstanceConfiguration.WorkRoot, "settings", kind);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, id + ".json");
        ProviderDocuments.Write(path, document);
        return (id, path);
    }

    private static JsonObject Load(string kind, string? id, string schema)
    {
        if (id is null || !Id.IsMatch(id))
            throw new ApiException(400, "SETTINGS_ID_INVALID", $"{kind} id must look like 0123456789ab-20261207-120000.");
        var path = Path.Combine(InstanceConfiguration.WorkRoot, "settings", kind, id + ".json");
        if (!File.Exists(path))
            throw new ApiException(404, "SETTINGS_DOCUMENT_NOT_FOUND", $"{kind}/{id}");
        return Verified(ProviderDocuments.Read(path), schema);
    }

    private static JsonObject ReadDocument(JsonElement parameters, string field, string schema)
    {
        if (!parameters.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "FIELD_REQUIRED", field);
        return Verified(JsonNode.Parse(value.GetRawText())!.AsObject(), schema);
    }

    private static JsonObject Verified(JsonObject document, string schema)
    {
        if (document["schema"]?.GetValue<string>() != schema || document["version"]?.GetValue<string>() != Version)
            throw new ApiException(400, "SETTINGS_DOCUMENT_SCHEMA", $"expected {schema} {Version}");
        var hash = document["content_hash"]?.GetValue<string>();
        if (hash is null || hash != ProviderDocuments.QualifiedHash(document))
            throw new ApiException(409, "SETTINGS_DOCUMENT_HASH", "The document was changed after it was made (content_hash mismatch).");
        return document;
    }

    private static string Tier((string Section, string Key, string Type, object? Value, object? Default, bool Writable) row) =>
        TierOf(SettingsActions.RiskOf(row.Section, row.Key) ?? "D");

    private static bool Denied(string key) => SettingsCensus.Denied(key);

    private static ApiException DeniedError(string key) =>
        new(403, "SETTINGS_KEY_DENIED", "This name is on the deny list (account, licence, sign-in, connectivity, credentials, publishing); it is never read or written.", new { key });

    private static List<string> Strings(JsonElement parameters, string name)
    {
        if (!parameters.TryGetProperty(name, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
            throw new ApiException(400, "FIELD_INVALID", name + " must be an array of strings.");
        return value.EnumerateArray().Select(item => item.GetString()!).ToList();
    }

    private static JsonNode? Node(object? value) => value is null ? null : JsonSerializer.SerializeToNode(value);

    private static JsonElement Element(JsonNode? node) => JsonSerializer.SerializeToElement(node);
}

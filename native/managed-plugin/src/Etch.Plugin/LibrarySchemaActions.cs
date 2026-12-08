using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Offline, hash-bound component-template resolution and library-IR migration.</summary>
internal static class LibrarySchemaActions
{
    private const string TemplateSchema = "org.etch.component-template";
    private const string InstanceSchema = "org.etch.component-instance";
    private const string ComponentSchema = "org.etch.component";
    private const string SymbolSchema = "org.etch.symbol";
    private const string ReleaseSchema = "org.etch.library-release";
    private const string BundleSchema = "org.etch.library-bundle";
    private const string StateSchema = "org.etch.library-state";
    private const string MigrationPlanSchema = "org.etch.library-schema-migration-plan";
    private const string MigrationReceiptSchema = "org.etch.library-schema-migration-receipt";
    private const string TemplateVersion = "1.0.0";
    private const string LibraryVersion = "0.1.0";
    private const string ProviderVersion = "1.0.0";
    private const string MigrationProviderVersion = "1.0.0";
    private static readonly JsonSerializerOptions CanonicalJsonOptions = new(JsonOptions.Default) { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly string[] ComponentRequired = ["id", "name", "description", "category", "manufacturer", "mpn", "designator_prefix", "symbol", "footprints", "pin_map", "parameters", "sourcing", "lifecycle", "production_approved", "provenance"];

    internal static object ValidateTemplate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.template.validate params", "path");
        var path = ExistingPath(parameters, "path");
        var chain = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resolved = ResolveTemplate(path, chain, seen);
        return new
        {
            status = "valid",
            path,
            sha256 = HashFile(path),
            template_id = StringValue(resolved, "id"),
            template_version = StringValue(resolved, "template_version"),
            inheritance_depth = chain.Count,
            inheritance_chain = chain,
            resolved_template = ToElement(resolved),
            authority = "hash-pinned local component-template inheritance and fail-closed typed policy validation"
        };
    }

    internal static object PlanTemplate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.template.plan params", "instance_path", "observed_path");
        var instancePath = ExistingPath(parameters, "instance_path");
        var observedPath = OptionalExistingPath(parameters, "observed_path");
        return BuildTemplatePlan(instancePath, observedPath);
    }

    internal static object ApplyTemplate(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.template.apply params", "instance_path", "output_path", "expected_output_sha256", "expected_plan_hash");
        var config = ServerConfig.Load();
        var instancePath = ExistingPath(parameters, "instance_path");
        var output = config.RequireAllowedPath(Required(parameters, "output_path"));
        OutputFolderCore.RefuseDesignFile(output, "output_path");   // never a design file (native backstop)
        if (Path.GetFullPath(instancePath).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SOURCE_DESTINATION_COLLISION", "A template instance cannot be overwritten by its resolved component.");
        var expected = JsonFields.String(parameters, "expected_output_sha256");
        var exists = File.Exists(output);
        if (exists && string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "Updating a resolved component requires expected_output_sha256.");
        if (!exists && !string.IsNullOrWhiteSpace(expected))
            throw new ApiException(409, "NATIVE_STATE_STALE", "The expected output does not exist.", new
            {
                output,
                expected
            });
        var actual = exists ? HashFile(output) : null;
        if (exists && !SameHash(actual!, expected!))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Resolved component changed after inspection.", new
            {
                output,
                expected,
                actual
            });
        var plan = BuildTemplatePlan(instancePath, exists ? output : null);
        using var planJson = JsonDocument.Parse(JsonSerializer.Serialize(plan, JsonOptions.Default));
        var expectedPlan = Required(parameters, "expected_plan_hash");
        var actualPlan = planJson.RootElement.GetProperty("plan_hash").GetString()!;
        if (!SameHash(actualPlan, expectedPlan))
            throw new ApiException(409, "PLAN_STALE", "Template plan inputs changed before apply.", new
            {
                expected = expectedPlan,
                actual = actualPlan
            });
        var resolved = planJson.RootElement.GetProperty("resolved_component").Clone();
        return PublishJson(output, resolved, exists ? "updated" : "created", actual, planJson.RootElement.GetProperty("plan_hash").GetString()!);
    }

    internal static object PlanMigration(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.schema.plan params", "source_path", "target_version", "plan_path", "expected_plan_output_sha256");
        var source = ExistingPath(parameters, "source_path");
        var document = ReadObject(source);
        var schema = StringValue(document, "schema");
        var sourceSchema = schema;
        var target = JsonFields.String(parameters, "target_version", CurrentVersion(schema))!;
        if (target != CurrentVersion(schema))
            throw new ApiException(400, "UNSUPPORTED_TARGET_VERSION", target, new
            {
                schema,
                supported = CurrentVersion(schema)
            });
        JsonObject migrated;
        MigrationStep[] chain;
        string sourceVersion;
        object lossProof;
        try
        {
            migrated = Migrate(document, target, out chain, out sourceVersion, out lossProof);
        }
        catch (ApiException shape) when (shape.Code is "UNKNOWN_FIELD" or "LIBRARY_REQUIRED_FIELD" or "INVALID_FIELD_TYPE")
        {
            // This action migrates complete library IR documents only; generic versioned documents (and the
            // schema-migration fixtures, which keep unknown fields on purpose) belong to schema.migration.preview.
            throw new ApiException(shape.HttpStatus, shape.Code, shape.Message + " library.schema.plan migrates complete library IR documents (component, symbol, release, bundle, state); use schema.migration.preview for generic versioned documents.", new
            {
                cause = shape.Details,
                schema = sourceSchema,
                route = "schema.migration.preview"
            });
        }
        var sourceHash = HashFile(source);
        var output = CanonicalLibraryDocument(migrated);
        var outputHash = HashBytes(Encoding.UTF8.GetBytes(output));
        var identity = new
        {
            schema = MigrationPlanSchema,
            version = "1.0.0",
            source_path = source,
            source_sha256 = sourceHash,
            source_schema = sourceSchema,
            source_version = sourceVersion,
            target_version = target,
            migration_provider_version = MigrationProviderVersion,
            registry_fingerprint = MigrationRegistryFingerprint(),
            chain,
            loss_proof = lossProof,
            output_sha256 = outputHash
        };
        var planHash = HashJson(ToElement(identity));
        var plan = new JsonObject{{"schema",MigrationPlanSchema},{"version","1.0.0"},{"status","planned"},
            {"dry_run",true},{"source_path",source},{"source_sha256",sourceHash},{"source_schema",sourceSchema},{"source_version",sourceVersion},
            {"target_version",target},{"migration_provider_version",MigrationProviderVersion},{"registry_fingerprint",MigrationRegistryFingerprint()},
            {"changed",chain.Length>0},{"steps",new JsonArray(chain.Select(step=>(JsonNode?)JsonValue.Create(step.Id)).ToArray())},
            {"chain",JsonSerializer.SerializeToNode(chain,JsonOptions.Default)},{"loss_proof",JsonSerializer.SerializeToNode(lossProof,JsonOptions.Default)},
            {"output_sha256",outputHash},{"plan_hash",planHash},{"migrated_document",JsonNode.Parse(output)},
            {"authority","ordered provider-owned upgrader registry, dry-run target validation and lossless projection proof"}};
        var planPath = JsonFields.String(parameters, "plan_path");
        if (!string.IsNullOrWhiteSpace(planPath))
        {
            planPath = ServerConfig.Load().RequireAllowedPath(planPath);
            if (SamePath(planPath, source))
                throw new ApiException(400, "SOURCE_DESTINATION_COLLISION", "A saved migration plan cannot overwrite its source.");
            GuardReplacement(planPath, JsonFields.String(parameters, "expected_plan_output_sha256"), "migration plan");
            WriteCanonical(planPath, plan);
            plan["plan_path"] = planPath;
        }
        return plan;
    }

    internal static object ApplyMigration(JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.schema.apply params", "source_path", "destination_path", "expected_source_sha256", "expected_destination_sha256", "expected_plan_hash", "target_version", "receipt_path", "expected_receipt_sha256");
        var source = ExistingPath(parameters, "source_path");
        var destination = ServerConfig.Load().RequireAllowedPath(Required(parameters, "destination_path"));
        OutputFolderCore.RefuseDesignFile(destination, "destination_path");   // never a design file (native backstop)
        if (Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SOURCE_DESTINATION_COLLISION", "Library migrations never overwrite their source.");
        var expectedSource = Required(parameters, "expected_source_sha256");
        var actualSource = HashFile(source);
        if (!SameHash(actualSource, expectedSource))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Migration source changed after planning.", new
            {
                source,
                expected = expectedSource,
                actual = actualSource
            });
        var exists = File.Exists(destination);
        var expectedDestination = JsonFields.String(parameters, "expected_destination_sha256");
        if (exists && string.IsNullOrWhiteSpace(expectedDestination))
            throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "Replacing a migration destination requires expected_destination_sha256.");
        var actualDestination = exists ? HashFile(destination) : null;
        if (exists && !SameHash(actualDestination!, expectedDestination!))
            throw new ApiException(409, "NATIVE_STATE_STALE", "Migration destination changed after inspection.", new
            {
                destination,
                expected = expectedDestination,
                actual = actualDestination
            });
        var sourceDocument = ReadObject(source);
        var target = JsonFields.String(parameters, "target_version", CurrentVersion(StringValue(sourceDocument, "schema")))!;
        using var planDoc = JsonDocument.Parse(JsonSerializer.Serialize(PlanMigration(JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            source_path = source,
            target_version = target
        })).RootElement), JsonOptions.Default));
        var plan = planDoc.RootElement;
        var expectedPlan = Required(parameters, "expected_plan_hash");
        var actualPlan = plan.GetProperty("plan_hash").GetString()!;
        if (!SameHash(actualPlan, expectedPlan))
            throw new ApiException(409, "PLAN_STALE", "Migration source changed after plan approval.", new
            {
                expected = expectedPlan,
                actual = actualPlan
            });
        var migrated = plan.GetProperty("migrated_document").Clone();
        var receiptPath = JsonFields.String(parameters, "receipt_path") ?? destination + ".migration-receipt.json";
        OutputFolderCore.RefuseDesignFile(receiptPath, "receipt_path");   // never a design file (native backstop)
        receiptPath = ServerConfig.Load().RequireAllowedPath(receiptPath);
        if (SamePath(receiptPath, source) || SamePath(receiptPath, destination))
            throw new ApiException(400, "SOURCE_DESTINATION_COLLISION", "The migration receipt must be separate from source and destination.");
        GuardReplacement(receiptPath, JsonFields.String(parameters, "expected_receipt_sha256"), "migration receipt");
        OutputFolders.PrepareFolder(ServerConfig.Load(), receiptPath);
        var destinationBefore = exists ? File.ReadAllBytes(destination) : null;
        var receiptExisted = File.Exists(receiptPath);
        var receiptBefore = receiptExisted ? File.ReadAllBytes(receiptPath) : null;
        try
        {
            var destinationResult = PublishJson(destination, migrated, exists ? "updated" : "created", actualDestination, actualPlan);
            var destinationHash = HashFile(destination);
            var receipt = new JsonObject{{"schema",MigrationReceiptSchema},{"version","1.0.0"},{"status","applied"},
                {"source_path",source},{"destination_path",destination},{"source_sha256",actualSource},{"destination_sha256",destinationHash},
                {"source_schema",plan.GetProperty("source_schema").GetString()},{"source_version",plan.GetProperty("source_version").GetString()},
                {"target_version",target},{"migration_provider_version",MigrationProviderVersion},{"registry_fingerprint",plan.GetProperty("registry_fingerprint").GetString()},
                {"plan_hash",actualPlan},{"chain",JsonNode.Parse(plan.GetProperty("chain").GetRawText())},{"loss_proof",JsonNode.Parse(plan.GetProperty("loss_proof").GetRawText())},
                {"destination",JsonSerializer.SerializeToNode(destinationResult,JsonOptions.Default)},{"applied_utc",DateTimeOffset.UtcNow},
                {"authority","hash-bound atomic migration, target-schema reopen, lossless projection proof and durable receipt"}};
            receipt["content_hash"] = "sha256:" + HashJsonNode(receipt);
            WriteCanonical(receiptPath, receipt);
            return new
            {
                status = "applied",
                source_path = source,
                destination_path = destination,
                source_sha256 = actualSource,
                destination = destinationResult,
                source_schema = plan.GetProperty("source_schema").GetString(),
                source_version = plan.GetProperty("source_version").GetString(),
                target_version = target,
                steps = plan.GetProperty("steps").Clone(),
                chain = plan.GetProperty("chain").Clone(),
                loss_proof = plan.GetProperty("loss_proof").Clone(),
                plan_hash = actualPlan,
                receipt_path = receiptPath,
                receipt_hash = receipt["content_hash"]!.GetValue<string>(),
                authority = "hash-bound atomic library-IR migration with verified readback and durable lossless receipt"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (destinationBefore is null)
                {
                    if (File.Exists(destination))
                        File.Delete(destination);
                }
                else
                    File.WriteAllBytes(destination, destinationBefore);
                if (!receiptExisted)
                {
                    if (File.Exists(receiptPath))
                        File.Delete(receiptPath);
                }
                else
                    File.WriteAllBytes(receiptPath, receiptBefore!);
            }
            catch (Exception rollback) { throw new ApiException(500, "MIGRATION_ROLLBACK_FAILED", error.Message, new { rollback_error = rollback.Message, destination, receipt_path = receiptPath }); }
            if (error is ApiException api && api.Code == "LIBRARY_JSON_APPLY_ROLLED_BACK")
                throw;
            throw new ApiException(422, "LIBRARY_MIGRATION_APPLY_ROLLED_BACK", error.Message, new
            {
                error_code = (error as ApiException)?.Code,
                destination,
                receipt_path = receiptPath
            });
        }
    }

    private static object BuildTemplatePlan(string instancePath, string? observedPath)
    {
        var instance = ReadObject(instancePath);
        ValidateHeader(instance, InstanceSchema, TemplateVersion, "component instance");
        Only(instance, "component instance", "schema", "version", "template", "values", "content_hash");
        var reference = ObjectValue(instance, "template");
        Only(reference, "component instance template reference", "path", "sha256");
        var relative = StringValue(reference, "path");
        if (Path.IsPathRooted(relative))
            throw new ApiException(400, "RELATIVE_PATH_REQUIRED", "Template references must be relative to the instance.");
        var templatePath = ServerConfig.Load().RequireAllowedPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(instancePath)!, relative)));
        if (!File.Exists(templatePath))
            throw new ApiException(404, "FILE_NOT_FOUND", templatePath);
        var expectedTemplate = StringValue(reference, "sha256");
        var actualTemplate = HashFile(templatePath);
        if (!SameHash(actualTemplate, expectedTemplate))
            throw new ApiException(409, "TEMPLATE_HASH_MISMATCH", templatePath, new
            {
                expected = expectedTemplate,
                actual = actualTemplate
            });
        var chain = new List<object>();
        var template = ResolveTemplate(templatePath, chain, new(StringComparer.OrdinalIgnoreCase));
        var values = ObjectValue(instance, "values");
        var resolved = ResolveComponent(template, values);
        var canonical = CanonicalLibraryDocument(resolved);
        var resolvedNode = JsonNode.Parse(canonical)!.AsObject();
        JsonNode? observed = null;
        if (observedPath is not null)
        {
            observed = JsonNode.Parse(File.ReadAllText(observedPath, Encoding.UTF8));
            if (observed is not JsonObject observedObject)
                throw new ApiException(400, "INVALID_JSON", observedPath);
            ValidateCurrentLibraryDocument(observedObject);
            ValidateSuppliedContentHash(observedObject);
        }
        var changed = observed is null || CanonicalLibraryDocument(observed.AsObject()) != canonical;
        var action = observed is null ? "create" : changed ? "update" : "no-op";
        var identity = new
        {
            schema = "org.etch.component-template-plan",
            version = "1.0.0",
            instance_path = instancePath,
            instance_sha256 = HashFile(instancePath),
            template_path = templatePath,
            template_sha256 = actualTemplate,
            inheritance = chain,
            observed_path = observedPath,
            observed_sha256 = observedPath is null ? null : HashFile(observedPath),
            action,
            resolved_content_hash = StringValue(resolvedNode, "content_hash")
        };
        return new
        {
            status = "planned",
            identity.instance_path,
            identity.instance_sha256,
            identity.template_path,
            identity.template_sha256,
            inheritance_chain = chain,
            identity.observed_path,
            identity.observed_sha256,
            action,
            changed,
            resolved_content_hash = identity.resolved_content_hash,
            plan_hash = HashJson(ToElement(identity)),
            resolved_component = resolvedNode,
            authority = "hash-pinned template inheritance, deterministic deep merge, typed parameter policy and canonical component IR"
        };
    }

    private static JsonObject ResolveTemplate(string path, List<object> chain, HashSet<string> seen)
    {
        path = Path.GetFullPath(path);
        if (!seen.Add(path))
            throw new ApiException(400, "TEMPLATE_INHERITANCE_CYCLE", path);
        if (seen.Count > 16)
            throw new ApiException(400, "TEMPLATE_INHERITANCE_DEPTH", "Component templates may inherit at most 16 levels.");
        var current = ReadObject(path);
        ValidateTemplateDocument(current);
        JsonObject resolved = new();
        if (current.TryGetPropertyValue("extends", out var extendsNode) && extendsNode is not null)
        {
            var reference = extendsNode.AsObject();
            Only(reference, "template extends", "path", "sha256");
            var relative = StringValue(reference, "path");
            if (Path.IsPathRooted(relative))
                throw new ApiException(400, "RELATIVE_PATH_REQUIRED", "Template inheritance paths must be relative.");
            var parent = ServerConfig.Load().RequireAllowedPath(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, relative)));
            if (!File.Exists(parent))
                throw new ApiException(404, "FILE_NOT_FOUND", parent);
            var expected = StringValue(reference, "sha256");
            var actual = HashFile(parent);
            if (!SameHash(actual, expected))
                throw new ApiException(409, "TEMPLATE_HASH_MISMATCH", parent, new
                {
                    expected,
                    actual
                });
            resolved = ResolveTemplate(parent, chain, seen);
        }
        resolved = MergeTemplate(resolved, current);
        chain.Add(new
        {
            path,
            sha256 = HashFile(path),
            id = StringValue(current, "id"),
            template_version = StringValue(current, "template_version")
        });
        ValidateResolvedTemplate(resolved);
        return resolved;
    }

    private static JsonObject MergeTemplate(JsonObject parent, JsonObject child)
    {
        var result = parent.DeepClone().AsObject();
        foreach (var pair in child)
        {
            if (pair.Key is "extends" or "content_hash")
                continue;
            if (pair.Key is "required_fields" or "required_parameters" or "locked_fields")
            {
                var values = new SortedSet<string>(StringComparer.Ordinal);
                if (result[pair.Key] is JsonArray old)
                    foreach (var item in old)
                        values.Add(item!.GetValue<string>());
                if (pair.Value is JsonArray add)
                    foreach (var item in add)
                        values.Add(item!.GetValue<string>());
                result[pair.Key] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
            }
            else if (pair.Key is "defaults" or "parameter_rules")
                result[pair.Key] = DeepMerge(result[pair.Key] as JsonObject, pair.Value?.AsObject());
            else
                result[pair.Key] = pair.Value?.DeepClone();
        }
        result["schema"] = TemplateSchema;
        result["version"] = TemplateVersion;
        return result;
    }

    private static JsonObject ResolveComponent(JsonObject template, JsonObject values)
    {
        var defaults = template["defaults"]?.AsObject() ?? new JsonObject();
        foreach (var field in Strings(template, "locked_fields"))
            if (GetPath(values, field) is JsonNode requested && GetPath(defaults, field) is JsonNode locked && !JsonNode.DeepEquals(requested, locked))
                throw new ApiException(409, "LOCKED_TEMPLATE_FIELD", field, new
                {
                    requested = requested.ToJsonString(),
                    locked = locked.ToJsonString()
                });
        var result = DeepMerge(defaults, values);
        result["schema"] = ComponentSchema;
        result["version"] = LibraryVersion;
        result.Remove("content_hash");
        foreach (var field in ComponentRequired.Concat(Strings(template, "required_fields")).Distinct(StringComparer.Ordinal))
            if (GetPath(result, field) is null)
                throw new ApiException(400, "TEMPLATE_REQUIRED_FIELD", field);
        var parameters = result["parameters"] as JsonObject ?? throw new ApiException(400, "INVALID_COMPONENT_PARAMETERS", "parameters must be an object.");
        foreach (var name in Strings(template, "required_parameters"))
            if (!parameters.ContainsKey(name))
                throw new ApiException(400, "TEMPLATE_REQUIRED_PARAMETER", name);
        if (template["parameter_rules"] is JsonObject rules)
            foreach (var pair in rules)
            {
                if (pair.Value is not JsonObject rule)
                    throw new ApiException(400, "INVALID_PARAMETER_RULE", pair.Key);
                if (!parameters.TryGetPropertyValue(pair.Key, out var value) || value is null)
                {
                    if (BoolValue(rule, "required", false))
                        throw new ApiException(400, "TEMPLATE_REQUIRED_PARAMETER", pair.Key);
                    continue;
                }
                ValidateParameter(pair.Key, value, rule);
            }
        if (template["name_pattern"] is JsonValue patternValue)
        {
            var pattern = patternValue.GetValue<string>();
            if (!Matches(StringValue(result, "name"), pattern, "name_pattern"))
                throw new ApiException(400, "COMPONENT_NAME_POLICY", pattern);
        }
        ValidateCurrentLibraryDocument(result);
        return result;
    }

    private static void ValidateParameter(string name, JsonNode value, JsonObject rule)
    {
        Only(rule, $"parameter rule {name}", "type", "required", "enum", "pattern", "minimum", "maximum");
        var type = StringValue(rule, "type");
        var valid = type switch
        {
            "string" => value is JsonValue stringValue && stringValue.TryGetValue<string>(out _),
            "integer" => value is JsonValue integerValue && integerValue.TryGetValue<long>(out _),
            "boolean" => value is JsonValue booleanValue && booleanValue.TryGetValue<bool>(out _),
            _ => throw new ApiException(400, "INVALID_PARAMETER_TYPE", type)
        };
        if (!valid)
            throw new ApiException(400, "PARAMETER_TYPE_MISMATCH", name, new
            {
                expected = type
            });
        if (rule["enum"] is JsonArray values && !values.Any(item => JsonNode.DeepEquals(item, value)))
            throw new ApiException(400, "PARAMETER_ENUM_MISMATCH", name);
        if (type == "string" && rule["pattern"] is JsonValue pattern && !Matches(value.GetValue<string>(), pattern.GetValue<string>(), name))
            throw new ApiException(400, "PARAMETER_PATTERN_MISMATCH", name);
        if (type == "integer")
        {
            var number = value.GetValue<long>();
            if (rule["minimum"] is JsonValue minimum && number < minimum.GetValue<long>())
                throw new ApiException(400, "PARAMETER_RANGE_MISMATCH", name);
            if (rule["maximum"] is JsonValue maximum && number > maximum.GetValue<long>())
                throw new ApiException(400, "PARAMETER_RANGE_MISMATCH", name);
        }
    }

    private sealed record MigrationStep(
        [property: System.Text.Json.Serialization.JsonPropertyName("id")] string Id,
        [property: System.Text.Json.Serialization.JsonPropertyName("schema")] string Schema,
        [property: System.Text.Json.Serialization.JsonPropertyName("from_version")] string FromVersion,
        [property: System.Text.Json.Serialization.JsonPropertyName("to_version")] string ToVersion,
        [property: System.Text.Json.Serialization.JsonPropertyName("renames")] IReadOnlyDictionary<string, string> Renames);
    private static readonly MigrationStep NamespaceStep = new(Etch.ProviderData.IrNamespace.StepId, "*",
        Etch.ProviderData.IrNamespace.FromVersion, Etch.ProviderData.IrNamespace.ToVersion,
        new Dictionary<string, string>(StringComparer.Ordinal));
    private static readonly MigrationStep[] MigrationRegistry =
    [
        NamespaceStep,
        new("component-0.0.1-to-0.1.0",ComponentSchema,"0.0.1",LibraryVersion,new Dictionary<string,string>(StringComparer.Ordinal)
        {{"component_id","id"},{"component_name","name"},{"manufacturer_part_number","mpn"},{"default_designator","designator_prefix"},{"models","footprints"},{"supplier_links","sourcing"}}),
        new("symbol-0.0.1-to-0.1.0",SymbolSchema,"0.0.1",LibraryVersion,new Dictionary<string,string>(StringComparer.Ordinal)
        {{"component_name","name"},{"symbol_parts","parts"},{"terminals","pins"},{"drawing","graphics"}}),
        new("release-0.0.1-to-0.1.0",ReleaseSchema,"0.0.1",LibraryVersion,new Dictionary<string,string>(StringComparer.Ordinal)
        {{"items","components"},{"artifacts","outputs"}}),
        new("library-bundle-0.9.0-to-1.0.0",BundleSchema,"0.9.0",ProviderVersion,new Dictionary<string,string>(StringComparer.Ordinal)
        {{"kind","library_kind"},{"name","library_name"},{"items","resources"},{"asset_manifest","assets"},{"loss","loss_report"}}),
        new("library-state-0.9.0-to-1.0.0",StateSchema,"0.9.0",ProviderVersion,new Dictionary<string,string>(StringComparer.Ordinal)
        {{"lineage_uuid","lineage"},{"state_serial","serial"},{"observed_hash","source_observation_hash"},{"items","resources"}})
    ];

    private static JsonObject Migrate(JsonObject source, string target, out MigrationStep[] chain, out string sourceVersion, out object lossProof)
    {
        var schema = StringValue(source, "schema");
        sourceVersion = StringValue(source, "version");
        CurrentVersion(schema);
        var result = source.DeepClone().AsObject();
        result.Remove("content_hash");
        var selected = new List<MigrationStep>();
        var version = sourceVersion;
        var namespaceRewrites = Etch.ProviderData.IrNamespace.Rewrite(result);
        if (namespaceRewrites > 0)
        {
            selected.Add(NamespaceStep);
            schema = StringValue(result, "schema");
        }
        var guard = 0;
        while (version != target)
        {
            if (++guard > 32)
                throw new ApiException(500, "MIGRATION_REGISTRY_CYCLE", schema);
            var candidates = MigrationRegistry.Where(step => step.Schema == schema && step.FromVersion == version).ToArray();
            if (candidates.Length == 0)
                throw new ApiException(400, "NO_LOSSLESS_MIGRATION_PATH", $"No registered lossless migration path for {schema} {version} -> {target}.");
            if (candidates.Length != 1)
                throw new ApiException(500, "AMBIGUOUS_MIGRATION_PATH", $"Multiple migrations leave {schema} {version}.");
            var step = candidates[0];
            ApplyRenames(result, step.Renames);
            result["version"] = step.ToVersion;
            selected.Add(step);
            version = step.ToVersion;
        }
        ValidateCurrentLibraryDocument(result);
        if (sourceVersion == target && namespaceRewrites == 0)
            ValidateSuppliedContentHash(source);
        var projected = source.DeepClone().AsObject();
        projected.Remove("content_hash");
        projected.Remove("version");
        Etch.ProviderData.IrNamespace.Rewrite(projected);
        foreach (var step in selected)
            if (step.Id != NamespaceStep.Id)
                ApplyRenames(projected, step.Renames);
        var targetPayload = result.DeepClone().AsObject();
        targetPayload.Remove("content_hash");
        targetPayload.Remove("version");
        var projectedCanonical = CanonicalNode(projected, null, false).ToJsonString(CanonicalJsonOptions);
        var targetCanonical = CanonicalNode(targetPayload, null, false).ToJsonString(CanonicalJsonOptions);
        var sourceLeaves = LeafCount(projected);
        var targetLeaves = LeafCount(targetPayload);
        var complete = projectedCanonical == targetCanonical && sourceLeaves == targetLeaves;
        lossProof = new
        {
            complete,
            source_leaf_count = sourceLeaves,
            target_leaf_count = targetLeaves,
            projected_source_hash = "sha256:" + HashBytes(Encoding.UTF8.GetBytes(projectedCanonical)),
            target_payload_hash = "sha256:" + HashBytes(Encoding.UTF8.GetBytes(targetCanonical)),
            dropped_paths = Array.Empty<string>(),
            unknown_fields_rejected = true,
            namespace_rewrites = namespaceRewrites
        };
        if (!complete)
            throw new ApiException(422, "LOSSY_MIGRATION_REJECTED", $"Migration {schema} {sourceVersion} -> {target} did not preserve the complete payload.", lossProof);
        chain = [.. selected];
        return result;
    }

    private static void ApplyRenames(JsonObject value, IReadOnlyDictionary<string, string> renames)
    {
        foreach (var pair in renames)
        {
            if (!value.TryGetPropertyValue(pair.Key, out var item))
                continue;
            if (value.ContainsKey(pair.Value))
                throw new ApiException(400, "AMBIGUOUS_LEGACY_FIELD", $"Both {pair.Key} and {pair.Value} are present.");
            value.Remove(pair.Key);
            value[pair.Value] = item?.DeepClone();
        }
    }

    private static int LeafCount(JsonNode? node) => node switch
    {
        null => 1,
        JsonObject obj => obj.Sum(pair => LeafCount(pair.Value)),
        JsonArray array => array.Sum(LeafCount),
        _ => 1
    };

    private static string CurrentVersion(string schema) => schema switch
    {
        ComponentSchema or SymbolSchema or ReleaseSchema => LibraryVersion,
        BundleSchema or StateSchema => ProviderVersion,
        _ => throw new ApiException(400, "UNSUPPORTED_LIBRARY_SCHEMA", schema)
    };

    private static string MigrationRegistryFingerprint()
    {
        var manifest = MigrationRegistry.Select(step => new
        {
            step.Id,
            step.Schema,
            step.FromVersion,
            step.ToVersion,
            renames = step.Renames.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new { from = pair.Key, to = pair.Value }).ToArray()
        }).ToArray();
        return "sha256:" + HashJson(ToElement(manifest));
    }

    private static void ValidateTemplateDocument(JsonObject value)
    {
        ValidateHeader(value, TemplateSchema, TemplateVersion, "component template");
        Only(value, "component template", "schema", "version", "id", "template_version", "extends", "defaults", "required_fields", "required_parameters", "locked_fields", "parameter_rules", "name_pattern", "content_hash");
        StringValue(value, "id");
        StringValue(value, "template_version");
        if (value["defaults"] is not JsonObject)
            throw new ApiException(400, "INVALID_TEMPLATE_DEFAULTS", "defaults must be an object.");
        foreach (var name in new[] { "required_fields", "required_parameters", "locked_fields" })
            Strings(value, name);
        if (value["parameter_rules"] is not null && value["parameter_rules"] is not JsonObject)
            throw new ApiException(400, "INVALID_PARAMETER_RULES", "parameter_rules must be an object.");
    }
    private static void ValidateResolvedTemplate(JsonObject value)
    {
        if (value["defaults"] is not JsonObject)
            throw new ApiException(400, "INVALID_TEMPLATE_DEFAULTS", "Resolved defaults must be an object.");
        var locked = Strings(value, "locked_fields");
        foreach (var field in locked)
            if (GetPath(value["defaults"]!.AsObject(), field) is null)
                throw new ApiException(400, "LOCKED_FIELD_WITHOUT_DEFAULT", field);
    }
    private static void ValidateCurrentLibraryDocument(JsonObject value)
    {
        var schema = StringValue(value, "schema");
        var version = StringValue(value, "version");
        if (version != CurrentVersion(schema))
            throw new ApiException(400, "INVALID_LIBRARY_VERSION", version);
        if (schema == ComponentSchema)
        {
            Only(value, "component IR", "schema", "version", "id", "name", "description", "category", "manufacturer", "mpn", "designator_prefix", "symbol", "footprints", "pin_map", "parameters", "sourcing", "lifecycle", "production_approved", "provenance", "content_hash");
            foreach (var field in ComponentRequired)
                if (!value.ContainsKey(field) || value[field] is null)
                    throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", field);
            foreach (var field in new[] { "id", "name", "manufacturer", "mpn", "designator_prefix" })
                StringValue(value, field);
            if (value["footprints"] is not JsonArray footprints || footprints.Count == 0)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "footprints");
            if (value["pin_map"] is not JsonArray pins || pins.Count == 0)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "pin_map");
            if (value["sourcing"] is not JsonArray sourcing || sourcing.Count == 0)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "sourcing");
        }
        else if (schema == SymbolSchema)
        {
            Only(value, "symbol IR", "schema", "version", "id", "name", "description", "designator_prefix", "symbol_kind", "units", "parts", "pins", "graphics", "parameters", "citations", "provenance", "rules", "invariants", "content_hash");
            StringValue(value, "name");
            foreach (var field in new[] { "parts", "pins", "graphics" })
                if (value[field] is not JsonArray)
                    throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", field);
        }
        else if (schema == ReleaseSchema)
        {
            Only(value, "library release IR", "schema", "version", "id", "name", "components", "outputs", "gates", "rules_source", "production_approved", "content_hash");
            if (value["components"] is not JsonArray components || components.Count == 0)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "components");
            if (value["outputs"] is not JsonObject)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "outputs");
        }
        else if (schema == BundleSchema)
        {
            Only(value, "library bundle", "schema", "version", "library_kind", "library_name", "coordinate_system", "layer_profile", "resources", "assets", "generator_sources", "loss_report", "moved", "source_snapshot", "content_hash");
            if (value["library_kind"] is not JsonValue || value["library_name"] is not JsonValue)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "library_kind/library_name");
            foreach (var field in new[] { "coordinate_system", "layer_profile", "loss_report" })
                if (value[field] is not JsonObject)
                    throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", field);
            foreach (var field in new[] { "resources", "assets" })
                if (value[field] is not JsonArray)
                    throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", field);
        }
        else if (schema == StateSchema)
        {
            Only(value, "library state", "schema", "version", "lineage", "serial", "previous_state_hash", "library_kind", "source_snapshot", "source_observation_hash", "layer_profile", "resources", "content_hash");
            StringValue(value, "lineage");
            StringValue(value, "library_kind");
            StringValue(value, "source_observation_hash");
            if (value["serial"] is not JsonValue serial || !serial.TryGetValue<long>(out var serialValue) || serialValue < 0)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "serial");
            if (value["resources"] is not JsonArray)
                throw new ApiException(400, "LIBRARY_REQUIRED_FIELD", "resources");
        }
        else
            throw new ApiException(400, "UNSUPPORTED_LIBRARY_SCHEMA", schema);
    }
    private static void ValidateSuppliedContentHash(JsonObject value)
    {
        if (value["content_hash"] is not JsonValue suppliedValue)
            return;
        var supplied = suppliedValue.GetValue<string>();
        var canonical = JsonNode.Parse(CanonicalLibraryDocument(value))!.AsObject();
        var expected = StringValue(canonical, "content_hash");
        if (!string.Equals(supplied, expected, StringComparison.Ordinal))
            throw new ApiException(409, "STALE_CONTENT_HASH", "Library IR content_hash does not match its canonical content.", new
            {
                supplied,
                expected
            });
    }

    private static object PublishJson(string output, JsonElement value, string action, string? inputHash, string planHash)
    {
        var bytes = Encoding.UTF8.GetBytes(CanonicalLibraryDocument(JsonNode.Parse(value.GetRawText())!.AsObject()));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string? backup = null;
        if (File.Exists(output))
        {
            backup = Backup(output);
        }
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, output, true);
            var outputHash = HashFile(output);
            var readback = ReadObject(output);
            ValidateCurrentLibraryDocument(readback);
            var readbackCanonical = CanonicalLibraryDocument(readback);
            if (!bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(readbackCanonical)))
                throw new ApiException(422, "LIBRARY_JSON_READBACK_MISMATCH", output);
            return new
            {
                status = "applied",
                action,
                path = output,
                backup,
                input_sha256 = inputHash,
                output_sha256 = outputHash,
                plan_hash = planHash,
                content_hash = StringValue(readback, "content_hash"),
                authority = "atomic canonical JSON publication plus reopen, target-schema validation and byte-exact readback"
            };
        }
        catch (Exception error)
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
                if (backup is not null)
                    File.Copy(backup, output, true);
                else if (File.Exists(output))
                    File.Delete(output);
            }
            catch (Exception rollback) { throw new ApiException(500, "ROLLBACK_FAILED", error.Message, new { rollback_error = rollback.Message, backup }); }
            throw new ApiException(422, "LIBRARY_JSON_APPLY_ROLLED_BACK", error.Message, new
            {
                backup,
                error_code = (error as ApiException)?.Code
            });
        }
    }

    // Library bundles and library state are provider documents: library.refresh and the state actions stamp them
    // with the provider canonical hash (volatile keys dropped, resources ordered by address). Component, symbol and
    // release IR use the library IR canonical form below. Checking a bundle against the IR basis refused every
    // freshly refreshed bundle as STALE_CONTENT_HASH.
    private static bool ProviderHashed(JsonObject value) =>
        value["schema"] is JsonValue schema && schema.TryGetValue<string>(out var name) && name is BundleSchema or StateSchema;

    private static string CanonicalLibraryDocument(JsonObject source)
    {
        var value = source.DeepClone().AsObject();
        value.Remove("content_hash");
        if (ProviderHashed(value))
        {
            value["content_hash"] = ProviderDocuments.QualifiedHash(value);
            return value.ToJsonString(JsonOptions.Indented) + "\n";
        }
        var normalized = CanonicalNode(value, null, true).AsObject();
        var hash = "sha256:" + HashBytes(Encoding.UTF8.GetBytes(normalized.ToJsonString(CanonicalJsonOptions) + "\n"));
        normalized["content_hash"] = hash;
        var final = CanonicalNode(normalized, null, false);
        return final.ToJsonString(JsonOptions.Indented) + "\n";
    }
    private static JsonNode CanonicalNode(JsonNode node, string? parent, bool root)
    {
        if (node is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var pair in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (root && pair.Key == "content_hash")
                    continue;
                result[pair.Key] = pair.Value is null ? null : CanonicalNode(pair.Value, pair.Key, false);
            }
            return result;
        }
        if (node is JsonArray array)
        {
            var items = array.Select(item => item is null ? null : CanonicalNode(item, parent, false)).ToList();
            if (parent is "parts" or "pins" or "graphics" or "footprints" or "components" or "sourcing" && items.All(item => item is JsonObject))
                items = items.OrderBy(item => item!["id"]?.GetValue<string>() ?? item["name"]?.GetValue<string>() ?? "", StringComparer.Ordinal).ToList();
            return new JsonArray(items.Select(item => item?.DeepClone()).ToArray());
        }
        if (node is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.Number)
        {
            if (scalar.TryGetValue<long>(out var nativeInteger))
                return JsonValue.Create(nativeInteger)!;
            if (!scalar.TryGetValue<JsonElement>(out var element))
                throw new ApiException(400, "INVALID_LIBRARY_NUMBER", "Library IR number cannot be represented losslessly.");
            if (element.TryGetInt64(out var integer))
                return JsonValue.Create(integer)!;
            if (element.TryGetDouble(out var number) && double.IsFinite(number) && number == Math.Truncate(number) && number >= long.MinValue && number <= long.MaxValue)
                return JsonValue.Create((long)number)!;
            throw new ApiException(400, "NON_INTEGRAL_LIBRARY_NUMBER", "Library IR permits only integral JSON numbers.");
        }
        return node.DeepClone();
    }
    private static JsonObject DeepMerge(JsonObject? left, JsonObject? right)
    {
        var result = left?.DeepClone().AsObject() ?? new JsonObject();
        if (right is null)
            return result;
        foreach (var pair in right)
            result[pair.Key] = pair.Value is JsonObject objectValue && result[pair.Key] is JsonObject existing ? DeepMerge(existing, objectValue) : pair.Value?.DeepClone();
        return result;
    }
    private static JsonNode? GetPath(JsonObject value, string dotted)
    {
        JsonNode? cursor = value;
        foreach (var part in dotted.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (cursor is not JsonObject obj || !obj.TryGetPropertyValue(part, out cursor))
                return null;
        }
        return cursor;
    }
    private static void ValidateHeader(JsonObject value, string schema, string version, string context)
    {
        if (!Etch.ProviderData.IrNamespace.Matches(StringValue(value, "schema"), schema))
            throw new ApiException(400, "INVALID_SCHEMA", context);
        if (StringValue(value, "version") != version)
            throw new ApiException(400, "INVALID_VERSION", context);
    }
    private static JsonObject ReadObject(string path)
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8))?.AsObject() ?? throw new JsonException("null");
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { throw new ApiException(400, "INVALID_JSON", path, new { error = error.Message }); }
    }
    private static void WriteCanonical(string path, JsonObject value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, Encoding.UTF8.GetBytes(value.ToJsonString(JsonOptions.Indented) + "\n"));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private static string ExistingPath(JsonElement parameters, string name)
    {
        var path = ServerConfig.Load().RequireAllowedPath(Required(parameters, name));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return path;
    }
    private static string? OptionalExistingPath(JsonElement parameters, string name)
    {
        var value = JsonFields.String(parameters, name);
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var path = ServerConfig.Load().RequireAllowedPath(value);
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return path;
    }
    private static void Only(JsonObject value, string context, params string[] names)
    {
        var allowed = new HashSet<string>(names, StringComparer.Ordinal);
        var unknown = value.Select(pair => pair.Key).Where(key => !allowed.Contains(key)).ToArray();
        if (unknown.Length > 0)
            throw JsonFields.UnknownFields(context, unknown, names);
    }
    private static JsonObject ObjectValue(JsonObject value, string name) => value[name] as JsonObject ?? throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be an object.");
    private static string[] Strings(JsonObject value, string name)
    {
        if (value[name] is null)
            return [];
        if (value[name] is not JsonArray items || items.Any(item => item is not JsonValue textValue || !textValue.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text)))
            throw new ApiException(400, "INVALID_FIELD_TYPE", $"{name} must be a string array.");
        return items.Select(item => item!.GetValue<string>()).Distinct(StringComparer.Ordinal).ToArray();
    }
    private static string StringValue(JsonObject value, string name) => value[name] is JsonValue item && item.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static bool BoolValue(JsonObject value, string name, bool fallback) => value[name] is null ? fallback : value[name] is JsonValue item && item.TryGetValue<bool>(out var result) ? result : throw new ApiException(400, "INVALID_FIELD_TYPE", name);
    private static bool Matches(string value, string pattern, string context)
    {
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(value, pattern, System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch (Exception error) when (error is ArgumentException or System.Text.RegularExpressions.RegexMatchTimeoutException) { throw new ApiException(400, "INVALID_PATTERN", context, new { pattern, error = error.Message }); }
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static bool SameHash(string actual, string expected) => Etch.ProviderData.FileSha256.Matches(expected, actual);
    private static bool SamePath(string left, string right) => Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
    private static void GuardReplacement(string path, string? expected, string context)
    {
        if (!File.Exists(path))
        {
            if (!string.IsNullOrWhiteSpace(expected))
                throw new ApiException(409, "NATIVE_STATE_STALE", $"Expected {context} does not exist.", new
                {
                    path,
                    expected
                });
            return;
        }
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", $"Replacing a {context} requires its expected SHA-256.", new
            {
                path
            });
        var actual = HashFile(path);
        if (!SameHash(actual, expected))
            throw new ApiException(409, "NATIVE_STATE_STALE", $"{context} changed after inspection.", new
            {
                path,
                expected,
                actual
            });
    }
    private static string Backup(string path)
    {
        var root = Path.Combine(Path.GetDirectoryName(path)!, EtchSidecars.Backups);
        Directory.CreateDirectory(root);
        var backup = Path.Combine(root, Path.GetFileName(path) + "." + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak");
        File.Copy(path, backup, false);
        return backup;
    }
    private static string HashFile(string path) => Etch.ProviderData.FileSha256.Hex(path);
    private static string HashBytes(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static string HashJson(JsonElement value) => HashBytes(Encoding.UTF8.GetBytes(value.GetRawText()));
    private static string HashJsonNode(JsonObject value) => HashBytes(Encoding.UTF8.GetBytes(CanonicalNode(value, null, true).ToJsonString(CanonicalJsonOptions)));
    private static JsonElement ToElement(object value) => JsonSerializer.SerializeToElement(value, JsonOptions.Default);
}

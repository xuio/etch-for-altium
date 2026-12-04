using System.Security.Cryptography;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Etch.ProviderData;
#if WORKER_EMBED_SCHEMA_MIGRATION
using SchemaMigrationCore = Etch.WorkerData.SchemaMigrationCore;
using SchemaMigrationException = Etch.WorkerData.SchemaMigrationException;
#endif

namespace Etch.Plugin;

internal static class SchemaMigrationActions
{
    internal static object Inspect(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schema.inspect params", "path");
        return Guard(() => SchemaMigrationCore.Inspect(Read(Existing(parameters, "path"))));
    }

    internal static object Preview(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schema.migration.preview params", "source_path", "target_version", "plan_path", "expected_plan_output_sha256");
        return Guard<object>(() =>
        {
            var source = Existing(parameters, "source_path");
            var result = SchemaMigrationCore.Preview(Read(source), HashFile(source), JsonFields.String(parameters, "target_version"));
            var path = JsonFields.String(parameters, "plan_path");
            if (!string.IsNullOrWhiteSpace(path))
            {
                path = Allowed(path);
                RequireDifferent(source, path, "Migration plan cannot overwrite its source.");
                GuardReplacement(path, JsonFields.String(parameters, "expected_plan_output_sha256"));
                ProviderDocuments.Write(path, result);
                result["plan_path"] = path;
            }
            return result;
        });
    }

    internal static object Compatibility(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schema.migration.compatibility params", "source_path", "plan_path", "output_path", "expected_output_sha256");
        return Guard<object>(() =>
        {
            var source = Existing(parameters, "source_path");
            var planPath = Existing(parameters, "plan_path");
            var plan = ApprovalInputGuard.Plan(() => SavedPlanInputs.Plan(planPath));
            var result = SchemaMigrationCore.VerifyCompatibility(Read(source), plan);
            var path = JsonFields.String(parameters, "output_path");
            if (!string.IsNullOrWhiteSpace(path))
            {
                path = Allowed(path);
                RequireDifferent(source, path, "Compatibility proof cannot overwrite source.");
                RequireDifferent(planPath, path, "Compatibility proof cannot overwrite plan.");
                GuardReplacement(path, JsonFields.String(parameters, "expected_output_sha256"));
                ProviderDocuments.Write(path, result);
                result["output_path"] = path;
            }
            return result;
        });
    }

    internal static object Apply(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schema.migration.apply params", "source_path", "plan_path", "compatibility_path", "destination_path", "receipt_path", "expected_source_sha256", "expected_destination_sha256", "expected_plan_hash", "expected_compatibility_hash", "expected_receipt_sha256", "fault_after_write");
        return Guard<object>(() =>
        {
            var source = Existing(parameters, "source_path");
            var planPath = Existing(parameters, "plan_path");
            var compatibilityPath = Existing(parameters, "compatibility_path");
            var plan = ApprovalInputGuard.Plan(() => SavedPlanInputs.Plan(planPath));
            var compatibility = Read(compatibilityPath);
            var destination = Allowed(Required(parameters, "destination_path"));
            var receiptPath = Allowed(Required(parameters, "receipt_path"));
            RequireDifferent(source, destination, "Migrations never overwrite their source.");
            RequireDifferent(source, receiptPath, "Receipt cannot overwrite source.");
            RequireDifferent(destination, receiptPath, "Receipt cannot overwrite destination.");
            RequireDifferent(planPath, destination, "Migration destination cannot overwrite its plan.");
            RequireDifferent(compatibilityPath, destination, "Migration destination cannot overwrite its compatibility proof.");
            RequireDifferent(planPath, receiptPath, "Receipt cannot overwrite migration plan.");
            RequireDifferent(compatibilityPath, receiptPath, "Receipt cannot overwrite compatibility proof.");
            SchemaMigrationCore.RequirePlan(plan);
            var sourceNative = HashFile(source);
            RequireHash(sourceNative, Required(parameters, "expected_source_sha256"), "NATIVE_STATE_STALE", "Migration source changed after preview.");
            RequireHash(sourceNative, Required(plan, "source_native_sha256"), "MIGRATION_PLAN_STALE", "Migration plan was previewed from different source bytes.");
            RequireHash(Required(plan, "content_hash"), Required(parameters, "expected_plan_hash"), "MIGRATION_PLAN_STALE", "Approved migration plan differs.");
            var verified = SchemaMigrationCore.VerifyCompatibility(Read(source), plan);
            RequireHash(Required(compatibility, "content_hash"), Required(parameters, "expected_compatibility_hash"), "COMPATIBILITY_PROOF_STALE", "Approved compatibility proof differs.");
            RequireHash(Required(verified, "content_hash"), Required(compatibility, "content_hash"), "COMPATIBILITY_PROOF_STALE", "Compatibility proof no longer matches source and plan.");
            OutputFolders.PrepareFolder(ServerConfig.Load(), receiptPath);
            var existed = File.Exists(destination);
            var before = existed ? File.ReadAllBytes(destination) : null;
            var beforeHash = existed ? HashFile(destination) : null;
            if (existed)
                RequireHash(beforeHash!, Required(parameters, "expected_destination_sha256"), "NATIVE_STATE_STALE", "Migration destination changed after preview.");
            else if (!string.IsNullOrWhiteSpace(JsonFields.String(parameters, "expected_destination_sha256")))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Expected migration destination does not exist.");
            GuardReplacement(receiptPath, JsonFields.String(parameters, "expected_receipt_sha256"));
            var receiptBefore = File.Exists(receiptPath) ? File.ReadAllBytes(receiptPath) : null;
            var backupPath = existed ? destination + ".pre-migration-" + Bare(Required(plan, "content_hash"))[..16] + ".bak" : null;
            if (backupPath is not null)
            {
                RequireDifferent(backupPath, receiptPath, "Receipt cannot overwrite migration backup.");
                RequireDifferent(backupPath, planPath, "Migration backup cannot overwrite plan.");
                RequireDifferent(backupPath, compatibilityPath, "Migration backup cannot overwrite compatibility proof.");
            }
            var backupCreated = false;
            try
            {
                if (existed)
                {
                    if (File.Exists(backupPath))
                        throw new ApiException(409, "MIGRATION_BACKUP_COLLISION", backupPath!);
                    File.WriteAllBytes(backupPath!, before!);
                    backupCreated = true;
                }
                ProviderDocuments.Write(destination, plan["migrated_document"]!.DeepClone());
                if (JsonFields.Bool(parameters, "fault_after_write", false))
                    throw new ApiException(422, "MIGRATION_FAULT_INJECTED", "Test-only failure after destination write.");
                var readback = Read(destination);
                _ = SchemaMigrationCore.Inspect(readback);
                RequireHash(DesignMerkle.QualifiedHash(readback), Required(plan, "migrated_semantic_hash"), "MIGRATION_READBACK_MISMATCH", "Migrated semantic readback differs from plan.");
                var destinationHash = HashFile(destination);
                var receipt = SchemaMigrationCore.Receipt(plan, source, destination, sourceNative, destinationHash, existed, backupPath, backupPath is null ? null : HashFile(backupPath));
                ProviderDocuments.Write(receiptPath, receipt);
                return new
                {
                    status = "applied",
                    source_path = source,
                    destination_path = destination,
                    source_sha256 = sourceNative,
                    destination_sha256 = destinationHash,
                    plan_hash = Required(plan, "content_hash"),
                    compatibility_hash = Required(compatibility, "content_hash"),
                    receipt_path = receiptPath,
                    receipt_hash = Required(receipt, "content_hash"),
                    rollback_available = true
                };
            }
            catch (Exception error)
            {
                try
                {
                    if (before is null)
                    {
                        if (File.Exists(destination))
                            File.Delete(destination);
                    }
                    else
                        File.WriteAllBytes(destination, before);
                    RestoreOptional(receiptPath, receiptBefore);
                    if (backupCreated && backupPath is not null && File.Exists(backupPath))
                        File.Delete(backupPath);
                }
                catch (Exception rollback) { throw new ApiException(500, "MIGRATION_ROLLBACK_FAILED", error.Message, new { rollback_error = rollback.Message, destination }); }
                if (error is ApiException)
                    throw;
                throw new ApiException(422, "SCHEMA_MIGRATION_APPLY_ROLLED_BACK", error.Message, new
                {
                    destination
                });
            }
        });
    }

    internal static object Rollback(JsonElement parameters)
    {
        JsonFields.Only(parameters, "schema.migration.rollback params", "receipt_path", "expected_receipt_hash", "expected_destination_sha256", "rollback_receipt_path", "expected_rollback_receipt_sha256");
        return Guard<object>(() =>
        {
            var receiptPath = Existing(parameters, "receipt_path");
            var receipt = Read(receiptPath);
            var expectedReceipt = Required(parameters, "expected_receipt_hash");
            RequireHash(Required(receipt, "content_hash"), expectedReceipt, "MIGRATION_RECEIPT_STALE", "Migration receipt differs from approval.");
            if (Required(receipt, "schema") != SchemaMigrationCore.ReceiptSchema || Required(receipt, "version") != SchemaMigrationCore.Version || Required(receipt, "content_hash") != DesignMerkle.QualifiedHash(receipt))
                throw new ApiException(400, "INVALID_MIGRATION_RECEIPT", "Migration receipt hash/schema is invalid.");
            var destination = Allowed(Required(receipt, "destination_path"));
            if (!File.Exists(destination))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Migrated destination is absent.");
            var current = HashFile(destination);
            RequireHash(current, Required(parameters, "expected_destination_sha256"), "NATIVE_STATE_STALE", "Migrated destination changed after apply.");
            RequireHash(current, Required(receipt, "destination_native_sha256"), "NATIVE_STATE_STALE", "Migrated destination no longer matches receipt.");
            var output = Allowed(Required(parameters, "rollback_receipt_path"));
            Etch.ProviderData.OutputFolderCore.RefuseDesignFile(output, "rollback_receipt_path");
            RequireDifferent(destination, output, "Rollback receipt cannot overwrite migration destination.");
            RequireDifferent(receiptPath, output, "Rollback receipt cannot overwrite apply receipt.");
            GuardReplacement(output, JsonFields.String(parameters, "expected_rollback_receipt_sha256"));
            OutputFolders.PrepareFolder(ServerConfig.Load(), output);
            var migratedBytes = File.ReadAllBytes(destination);
            var outputExisted = File.Exists(output);
            var outputBefore = outputExisted ? File.ReadAllBytes(output) : null;
            var existed = receipt["destination_existed"]!.GetValue<bool>();
            string? backup = null;
            byte[]? backupBytes = null;
            if (existed)
            {
                backup = ExistingString(receipt, "backup_path");
                RequireDifferent(backup, output, "Rollback receipt cannot overwrite migration backup.");
                RequireHash(HashFile(backup), Required(receipt, "backup_sha256"), "MIGRATION_BACKUP_STALE", "Migration backup changed.");
                backupBytes = File.ReadAllBytes(backup);
            }
            try
            {
                string? restored = null;
                if (existed)
                {
                    File.Move(backup!, destination, true);
                    restored = HashFile(destination);
                }
                else
                    File.Delete(destination);
                var result = SchemaMigrationCore.RollbackReceipt(receipt, current, restored);
                ProviderDocuments.Write(output, result);
                return new
                {
                    status = "rolled-back",
                    destination_path = destination,
                    removed_sha256 = current,
                    restored_sha256 = restored,
                    receipt_path = output,
                    receipt_hash = Required(result, "content_hash")
                };
            }
            catch (Exception error)
            {
                try
                {
                    File.WriteAllBytes(destination, migratedBytes);
                    if (backup is not null && backupBytes is not null)
                        File.WriteAllBytes(backup, backupBytes);
                    if (outputBefore is null)
                    {
                        if (File.Exists(output))
                            File.Delete(output);
                    }
                    else
                        File.WriteAllBytes(output, outputBefore);
                }
                catch (Exception recovery) { throw new ApiException(500, "MIGRATION_ROLLBACK_TRANSACTION_RECOVERY_FAILED", error.Message, new { recovery_error = recovery.Message, destination }); }
                if (error is ApiException)
                    throw;
                throw new ApiException(422, "MIGRATION_ROLLBACK_TRANSACTION_REVERTED", error.Message, new
                {
                    destination
                });
            }
        });
    }

    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (SchemaMigrationException error) { throw new ApiException(error.Code is "OUTDATED_SCHEMA_VERSION" or "MIGRATION_PLAN_STALE" or "MIGRATION_REGISTRY_STALE" ? 409 : 400, error.Code, error.Message); }
    }
    private static JsonObject Read(string path) => ProviderDocuments.Read(path);
    private static string Existing(JsonElement value, string key) => ExistingPath(Required(value, key));
    private static string ExistingPath(string path)
    {
        path = Allowed(path);
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        return path;
    }
    private static string Allowed(string path) => ServerConfig.Load().RequireAllowedPath(path);
    private static string Required(JsonElement value, string key) => JsonFields.String(value, key) ?? throw new ApiException(400, "MISSING_PARAMETER", key);
    private static string Required(JsonObject value, string key) => value[key]?.GetValue<string>() is { Length: > 0 } result ? result : throw new ApiException(400, "INVALID_SCHEMA_DOCUMENT", "Missing string: " + key);
    private static string ExistingString(JsonObject value, string key) => ExistingPath(Required(value, key));
    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static string Bare(string value) => value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : value;
    private static void RequireHash(string actual, string expected, string code, string message)
    {
        if (!string.Equals(Bare(actual), Bare(expected), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(409, code, message, new
            {
                expected,
                actual
            });
    }
    private static void RequireDifferent(string left, string right, string message)
    {
        if (Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "SOURCE_DESTINATION_COLLISION", message);
    }
    private static void GuardReplacement(string path, string? expected)
    {
        if (!File.Exists(path))
        {
            if (!string.IsNullOrWhiteSpace(expected))
                throw new ApiException(409, "NATIVE_STATE_STALE", "Expected output does not exist.");
            return;
        }
        if (string.IsNullOrWhiteSpace(expected))
            throw new ApiException(400, "EXPECTED_SHA256_REQUIRED", "Replacing an output requires its expected SHA-256.");
        RequireHash(HashFile(path), expected, "NATIVE_STATE_STALE", "Output changed after inspection.");
    }
    private static void RestoreOptional(string path, byte[]? before)
    {
        if (before is null)
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        else
            File.WriteAllBytes(path, before);
    }
}

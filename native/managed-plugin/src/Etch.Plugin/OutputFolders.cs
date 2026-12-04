using System.Text.Json;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>
/// Output paths of apply-type actions (journal, receipt, report, artifact, sync, DRC, ledger) are made
/// ready before any lock, backup or native work: each named field passes <see cref="ServerConfig.RequireAllowedPath"/>,
/// a DRC report must carry an extension native batch DRC keeps, and a missing parent folder is created
/// after the same allowed-root check (<see cref="OutputFolderCore"/>). Writers otherwise create (or need)
/// their folder only at write time, after the mutation, so a bad output path surfaced as a late failure
/// plus rollback. The 2026-10-06 op01 apply failed that way: its drc_report_path ended in .json, native
/// batch DRC wrote .html instead, and the report was "not produced" after the swap had executed.
/// Call it after the action's refusal checks (test gate, approval preflight, plan read), so a refused
/// request still has no side effects.
/// </summary>
internal static class OutputFolders
{
    /// <summary>Prepares every present, non-empty string field in <paramref name="fields"/>; absent fields are left to the action.</summary>
    internal static string[] Prepare(JsonElement parameters, ServerConfig config, params string[] fields)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return [];
        var values = fields.Select(field => (field, parameters.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null)).ToArray();
        return ApprovalInputGuard.Run(() => OutputFolderCore.Prepare(values, config.RequireAllowedPath));
    }

    /// <summary>Creates the parent folder of an allowed output path if missing; returns it when created.</summary>
    internal static string? PrepareFolder(ServerConfig config, string path) => OutputFolderCore.PrepareFolder(path, config.RequireAllowedPath);

    /// <summary>Before any action runs (bulk steps included): the native output keys (plan, state, summary, snapshot, PDF,
    /// publication registry) never name an Altium design file.</summary>
    internal static void RefuseDesignOutputs(string action, JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
            return;
        foreach (var field in OutputFolderCore.GuardedOutputKeys(action))
            if (parameters.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                ApprovalInputGuard.Run(() => OutputFolderCore.RefuseDesignFile(value.GetString(), field));
    }

    internal static void RequireDrcReportExtension(string path, string field = "report_path") =>
        ApprovalInputGuard.Run(() => OutputFolderCore.RequireDrcReportExtension(path, field));
}

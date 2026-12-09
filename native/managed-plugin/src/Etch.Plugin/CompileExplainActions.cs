using System.Text.Json;
using DXP;

namespace Etch.Plugin;

internal static class CompileExplainActions
{
    internal static object Explain(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "project.compile.explain params", "project_path", "previous_snapshot_path", "verify_full", "artifact_path");
        var result = ProjectSnapshotActions.CompileIncremental(client, JsonSerializer.SerializeToElement(new
        {
            project_path = Required(parameters, "project_path"),
            previous_snapshot_path = Required(parameters, "previous_snapshot_path"),
            verify_full = JsonFields.Bool(parameters, "verify_full", true)
        }, JsonOptions.Default));
        var value = JsonSerializer.SerializeToElement(result, JsonOptions.Default);
        var mode = value.GetProperty("mode").GetString()!;
        var changed = value.GetProperty("changed_documents").Clone();
        var removed = value.GetProperty("removed_documents").Clone();
        var reason = mode switch
        {
            "skipped" => "No source hash changed and Altium did not report DM_NeedsCompile.",
            "native-document-incremental" => "Only existing logical source documents changed; each was compiled through DM_CompileProjectOrDocument.",
            "full-native-sources-not-loaded" => "The project's schematic sources were not loaded in this Altium session (fresh or hidden project), so no compiled state could be reused; a guarded full compile loaded and compiled them.",
            "full-native-structural-change" => "A logical document was removed, so document-local compilation cannot prove project structure.",
            _ => "Altium reported project state requiring a native full compile without a changed source hash."
        };
        return InspectionArtifacts.Complete(parameters, new
        {
            schema = "org.etch.compile-explanation",
            version = "1.0.0",
            mode,
            reason,
            changed_documents = changed,
            removed_documents = removed,
            dependencies = new
            {
                source = "project logical document graph",
                target = "flattened compiled document plus PCB implementations"
            },
            full_compile_required = mode.StartsWith("full-native", StringComparison.Ordinal),
            full_equivalent = value.TryGetProperty("full_equivalent", out var equivalent) ? equivalent.Clone() : JsonDocument.Parse("null").RootElement.Clone(),
            result = value.Clone(),
            authority = "AD26 source hashes, project graph, DM_NeedsCompile and native incremental/full equivalence proof"
        });
    }
    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
}

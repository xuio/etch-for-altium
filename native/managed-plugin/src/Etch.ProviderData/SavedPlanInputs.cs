using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>
/// The saved-plan channel of the shared approval-input layer: every apply action reads its caller-supplied
/// <c>plan_path</c> here, before any provider lock, project open, backup, write or UI. A missing,
/// unreadable, corrupt or non-object plan refuses as 409 <c>PLAN_INPUT_INVALID</c> with details
/// <c>{path}</c> (<see cref="ApprovalInputs.Read"/> with <see cref="ApprovalInputs.PlanCode"/>); a failed
/// plan-core contract or a wrong-typed field that used to throw untyped refuses with the same code and the
/// core's message. Codes that were already typed (schema, hash, shape, staleness) are unchanged; a
/// wrong-typed field they read now reads as absent and refuses through that code. The Altium-free CLI
/// runs exactly these readers (<c>etch verify-plan-input</c>).
/// </summary>
public static class SavedPlanInputs
{
    public const string AnnotationSwapSchema = "org.etch.annotation-swap-plan";
    public const string AnnotationSwapVersion = "1.6.0";
    public const string PcbEcoSchema = "org.etch.pcb-eco-plan";
    public const string PcbEcoVersion = "2.0.0";
    public const string ProjectOptionsSchema = "org.etch.project-options-plan";
    public const string ProjectOptionsVersion = "1.0.0";
    public const string LibrarySchema = "org.etch.library-plan";
    public const string LibraryVersion = "1.0.0";

    /// <summary>Plan kinds (the CLI's <c>--kind</c>) mapped to the reader the action runs.</summary>
    public static readonly string[] Kinds =
    [
        "design.pcb", "design.outjob", "design.draftsman", "design.workspace", "project.options",
        "design.annotation_swap", "pcb.eco", "project.convergence", "library.state", "generic"
    ];

    public static JsonObject Read(string kind, string path, string? expected = null) => kind switch
    {
        "design.pcb" => DesignPcb(path),
        "design.outjob" => OutJob(path),
        "design.draftsman" => Draftsman(path),
        "design.workspace" => Workspace(path),
        "project.options" => ProjectOptions(path),
        "design.annotation_swap" => AnnotationSwap(path, expected ?? ""),
        "pcb.eco" => PcbEco(path, expected ?? ""),
        "project.convergence" => ProjectConvergence(path),
        "library.state" => Library(path),
        "generic" => Plan(path),
        _ => throw new ArgumentException("Unknown plan kind: " + kind)
    };

    /// <summary>File-level read only (state.moves, schema.migration): the core runs its own typed checks.</summary>
    public static JsonObject Plan(string path) => ApprovalInputs.Read(path, ApprovalInputs.PlanCode);

    public static JsonObject DesignPcb(string path) => Checked(path, DesignPlanCore.RequirePlan);
    public static JsonObject OutJob(string path) => Checked(path, OutJobPlanCore.RequirePlan);
    public static JsonObject Draftsman(string path) => Checked(path, DraftsmanPlanCore.RequirePlan);
    public static JsonObject Workspace(string path) => Checked(path, WorkspacePlanCore.RequirePlan);
    public static JsonObject ProjectConvergence(string path) => Checked(path, plan => ProjectConvergenceCore.Verify(plan));

    /// <summary>project.options.apply: keeps PROJECT_OPTIONS_PLAN_SCHEMA_INVALID / _HASH_STALE.</summary>
    public static JsonObject ProjectOptions(string path)
    {
        var plan = Plan(path);
        if (ApprovalInputs.Text(plan["schema"]) != ProjectOptionsSchema || ApprovalInputs.Text(plan["version"]) != ProjectOptionsVersion)
            throw new ApprovalInputException(422, "PROJECT_OPTIONS_PLAN_SCHEMA_INVALID", path);
        if (ApprovalInputs.Text(plan["content_hash"]) != ProviderDocuments.QualifiedHash(plan))
            throw new ApprovalInputException(409, "PROJECT_OPTIONS_PLAN_HASH_STALE", path);
        return plan;
    }

    /// <summary>design.annotation_swap.apply/trial: keeps ANNOTATION_SWAP_PLAN_SCHEMA_INVALID / _HASH_STALE.</summary>
    public static JsonObject AnnotationSwap(string path, string expected)
    {
        var plan = Plan(path);
        if (ApprovalInputs.Text(plan["schema"]) != AnnotationSwapSchema || ApprovalInputs.Text(plan["version"]) != AnnotationSwapVersion)
            throw new ApprovalInputException(422, "ANNOTATION_SWAP_PLAN_SCHEMA_INVALID", "");
        var actual = ProviderDocuments.QualifiedHash(plan);
        if (ApprovalInputs.Text(plan["content_hash"]) != actual || expected != actual)
            throw new ApprovalInputException(409, "ANNOTATION_SWAP_PLAN_HASH_STALE", "") { Details = new JsonObject { ["expected"] = expected, ["actual"] = actual } };
        Shape(() =>
        {
            Objects(plan, "operations");
            Objects(plan, "expected_netlist_delta");
            Array(plan, "blockers");
            OptionalText(plan, "schematic_update_method");
            if (plan["pcb_swap_metadata_changes"] is not (null or JsonArray))
                throw new InvalidDataException("pcb_swap_metadata_changes must be an array.");
        });
        return plan;
    }

    /// <summary>pcb.eco_from_schematic: keeps ECO_PLAN_SCHEMA_INVALID / _HASH_STALE / _SHAPE_INVALID.</summary>
    public static JsonObject PcbEco(string path, string expected)
    {
        var plan = Plan(path);
        if (ApprovalInputs.Text(plan["schema"]) != PcbEcoSchema || ApprovalInputs.Text(plan["version"]) != PcbEcoVersion)
            throw new ApprovalInputException(422, "ECO_PLAN_SCHEMA_INVALID", "Unsupported ECO plan schema/version.");
        var actual = ProviderDocuments.QualifiedHash(plan);
        if (ApprovalInputs.Text(plan["content_hash"]) != actual || expected != actual)
            throw new ApprovalInputException(409, "ECO_PLAN_HASH_STALE", $"expected={expected}; actual={actual}");
        if (plan["operations"] is not JsonArray || plan["blockers"] is not JsonArray)
            throw new ApprovalInputException(422, "ECO_PLAN_SHAPE_INVALID", "operations and blockers are required.");
        Shape(() =>
        {
            foreach (var operation in Objects(plan, "operations"))
                OptionalText(operation, "decision");
            foreach (var resource in new[] { "project_resource", "pcb_resource" })
                RequiredText(plan[resource] as JsonObject ?? throw new InvalidDataException(resource + " must be an object."), "sha256");
            var selection = plan["selection"] as JsonObject ?? throw new InvalidDataException("selection must be an object.");
            RequiredText(selection, "default_action");
            foreach (var list in new[] { "selected_difference_ids", "allow_kinds", "deny_kinds" })
                foreach (var item in Array(selection, list))
                    _ = ApprovalInputs.Text(item) ?? throw new InvalidDataException("selection." + list + " values must be strings.");
            if (selection["max_actions"] is not JsonValue max || !max.TryGetValue<int>(out _))
                throw new InvalidDataException("selection.max_actions must be an integer.");
            if (selection["require_all_actionable"] is not JsonValue all || !all.TryGetValue<bool>(out _))
                throw new InvalidDataException("selection.require_all_actionable must be a boolean.");
        });
        return plan;
    }

    /// <summary>library.state.apply/review: keeps LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED / _HASH_STALE.</summary>
    public static JsonObject Library(string path)
    {
        var plan = Plan(path);
        if (!IrNamespace.Matches(ApprovalInputs.Text(plan["schema"]), LibrarySchema) || ApprovalInputs.Text(plan["version"]) != LibraryVersion)
        {
            var (message, details) = IrNamespace.Unsupported(path, plan["schema"], plan["version"], LibrarySchema, LibraryVersion);
            throw new ApprovalInputException(400, "LIBRARY_BUNDLE_SCHEMA_UNSUPPORTED", message, path) { Details = details };
        }
        var supplied = ApprovalInputs.Text(plan["content_hash"]);
        var actual = ProviderDocuments.QualifiedHash(plan);
        if (supplied != actual)
            throw new ApprovalInputException(409, "LIBRARY_BUNDLE_HASH_STALE", path) { Details = new JsonObject { ["supplied"] = supplied, ["actual"] = actual } };
        return plan;
    }

    private static JsonObject Checked(string path, Action<JsonObject> require)
    {
        var plan = Plan(path);
        Shape(() => require(plan));
        return plan;
    }

    private static void Shape(Action check) => ApprovalInputs.Core(() => { check(); return true; }, ApprovalInputs.PlanCode);

    private static JsonArray Array(JsonObject value, string name) =>
        value[name] as JsonArray ?? throw new InvalidDataException(name + " must be an array.");

    private static JsonObject[] Objects(JsonObject value, string name) =>
        Array(value, name).Select(row => row as JsonObject ?? throw new InvalidDataException(name + " entries must be objects.")).ToArray();

    private static void RequiredText(JsonObject value, string name) =>
        _ = ApprovalInputs.Text(value[name]) ?? throw new InvalidDataException(name + " must be a string.");

    private static void OptionalText(JsonObject value, string name)
    {
        if (value[name] is not null && ApprovalInputs.Text(value[name]) is null)
            throw new InvalidDataException(name + " must be a string.");
    }
}

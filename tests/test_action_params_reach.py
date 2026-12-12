"""Generic required-field rules of scripts/action_params.py (PARAMS-OUT-OF-STEP leftovers), on small C# sources."""
from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))

import action_params  # noqa: E402


def _describe(tmp_path: Path, code: str, method: str = "Plan") -> dict:
    (tmp_path / "Demo.cs").write_text("static class DemoActions\n{\n" + code + "\n}\n", encoding="utf-8")
    return action_params.describe(action_params.Source(tmp_path), "DemoActions", method)["params"]


def test_a_throwing_read_two_unconditional_helpers_down_is_required(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var request = Request(parameters);
        return request;
    }

    static string Request(JsonElement parameters)
    {
        var name = Required(parameters, "name");
        var folder = Folder(parameters);
        return name + folder;
    }

    static string Folder(JsonElement parameters)
    {
        var folder = Required(parameters, "snippet_dir");
        return folder;
    }
''')
    assert params["snippet_dir"].get("required") is True


def test_a_deep_helper_behind_a_condition_stays_optional(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var request = Request(parameters);
        return request;
    }

    static string Request(JsonElement parameters)
    {
        var name = Required(parameters, "name");
        if (name == "x")
        {
            Folder(parameters);
        }
        return name;
    }

    static string Folder(JsonElement parameters)
    {
        var folder = Required(parameters, "snippet_dir");
        return folder;
    }
''')
    assert "required" not in params.get("snippet_dir", {})


def test_a_read_in_an_initializer_argument_is_required(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var result = Other.Run(JsonSerializer.SerializeToElement(new
        {
            previous_snapshot_path = Required(parameters, "previous_snapshot_path"),
            verify_full = JsonFields.Bool(parameters, "verify_full", true)
        }));
        return result;
    }
''')
    assert params["previous_snapshot_path"].get("required") is True
    assert "required" not in params["verify_full"]


def test_a_read_after_a_ternary_in_the_statement_stays_optional(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var result = flag
            ? Required(parameters, "maybe")
            : "";
        return result;
    }
''')
    assert "required" not in params["maybe"]


def test_a_getter_that_hands_its_name_to_a_throwing_read_is_required(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var desiredPath = Path(parameters, "desired_path");
        return desiredPath;
    }

    private static string Path(JsonElement parameters, string name) => Allowed(Required(parameters, name));
''')
    assert params["desired_path"].get("required") is True


def test_a_getter_with_a_fallback_overload_stays_optional(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var desiredPath = Path(parameters, "desired_path");
        return desiredPath;
    }

    private static string Path(JsonElement parameters, string name) => Allowed(Required(parameters, name));
}

static class OtherActions
{
    private static string? Path(JsonElement value, string key) => value.TryGetProperty(key, out var v) ? v.GetString() : null;
''')
    assert "required" not in params["desired_path"]


def test_either_of_two_fields_makes_each_required_unless_the_other(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var patterns = parameters.TryGetProperty("patterns", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        var explicitPairs = parameters.TryGetProperty("pairs", out var pairs) && pairs.ValueKind == JsonValueKind.Array
            ? pairs.EnumerateArray().Select(item => item.GetString() ?? "").ToArray() : [];
        if (patterns.Length == 0 && explicitPairs.Length == 0)
            throw new ApiException(400, "REQUEST_EMPTY", "Give patterns and/or pairs.");
        var name = JsonFields.String(parameters, "class_name");
        return patterns;
    }
''')
    assert params["patterns"].get("required_unless") == "pairs"
    assert params["pairs"].get("required_unless") == "patterns"
    assert "required_unless" not in params["class_name"]


def test_either_of_with_a_non_emptiness_conjunct_stays_optional(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var a = JsonFields.String(parameters, "a");
        var b = JsonFields.String(parameters, "b");
        if (string.IsNullOrWhiteSpace(a) && b != "x")
            throw new ApiException(400, "REQUEST_EMPTY", "Give a.");
        return a;
    }
''')
    assert "required_unless" not in params["a"] and "required_unless" not in params["b"]


def test_either_of_three_string_fields(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var a = JsonFields.String(parameters, "a");
        var b = JsonFields.String(parameters, "b");
        var c = JsonFields.String(parameters, "c");
        if (string.IsNullOrWhiteSpace(a) && b is null && string.IsNullOrEmpty(c))
            throw new ApiException(400, "REQUEST_EMPTY", "Give a, b or c.");
        return a;
    }
''')
    assert params["a"].get("required_unless") == "b || c"
    assert params["c"].get("required_unless") == "a || b"


def test_an_old_param_name_is_marked_deprecated_in_the_schema() -> None:
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
    from etch_for_altium import etch_schemas
    schema = etch_schemas.param_schema("project.snapshot", {"params": {"project_path": {"type": "string"},
                                                                       "compile": {"type": "boolean"}}})
    assert schema["properties"]["project_path"].get("deprecated") is True
    assert "project" in schema["properties"]["project_path"].get("description", "")
    assert "deprecated" not in schema["properties"]["compile"]


def test_an_old_param_name_also_lists_the_canonical_name_which_takes_over_required() -> None:
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
    from etch_for_altium import etch_schemas
    schema = etch_schemas.param_schema("project.snapshot", {"params": {
        "project_path": {"type": "string", "required": True},
        "compile": {"type": "boolean"}}})
    assert schema["properties"]["project"] == {"type": "string"}
    assert schema["properties"]["project_path"].get("deprecated") is True
    assert schema["required"] == ["project"]
    assert {"not": {"required": ["project", "project_path"]}} in schema["allOf"]


def test_conditions_on_an_old_param_name_move_to_the_canonical_name() -> None:
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "src"))
    from etch_for_altium import etch_schemas
    schema = etch_schemas.param_schema("project.snapshot", {"params": {
        "project_path": {"type": "string", "required_unless": "compile"},
        "compile": {"type": "string", "required_unless": "project_path"}}})
    assert "required" not in schema
    text = str(schema["allOf"][:2])
    assert "'project'" in text and "'project_path'" not in text
    assert schema["properties"]["compile"]["description"] == "required unless project"


def _describe_file(tmp_path: Path, code: str, cls: str, method: str) -> dict:
    (tmp_path / "Demo.cs").write_text(code, encoding="utf-8")
    return action_params.describe(action_params.Source(tmp_path), cls, method)["params"]


def test_a_core_reading_the_handed_over_json_object_makes_the_mapped_param_required(tmp_path: Path) -> None:
    params = _describe_file(tmp_path, '''
static class DemoActions
{
    internal static object Plan(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "operation", "name", "note");
        return Run(core => core.PlanThings(Request(parameters), 3));
    }

    private static JsonObject Request(JsonElement parameters)
    {
        return new JsonObject
        {
            ["operation"] = JsonFields.String(parameters, "operation"),
            ["name"] = JsonFields.String(parameters, "name"),
            ["note"] = JsonFields.String(parameters, "note"),
        };
    }
}

sealed class DemoCore
{
    internal JsonObject PlanThings(JsonObject request, int depth)
    {
        var operation = Str(request, "operation") ?? throw new DemoRefusal(400, "OPERATION_REQUIRED", "operation");
        var name = Str(request, "name");
        if (operation == "x")
        {
            var note = Str(request, "note") ?? throw new DemoRefusal(400, "NOTE_REQUIRED", "note");
        }
        return request;
    }

    private static string? Str(JsonObject request, string key) => request[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
''', "DemoActions", "Plan")
    assert params["operation"].get("required") is True
    assert params["operation"].get("type") == "string"
    assert not params["name"].get("required")
    assert not params["note"].get("required")


_HOP_ACTIONS = '''
static class DemoActions
{
    internal static object Apply(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "operation", "name", "plan_hash");
        var expected = JsonFields.String(parameters, "plan_hash");
        return Run(core => core.ApplyThings(Request(parameters), expected));
    }

    private static JsonObject Request(JsonElement parameters)
    {
        return new JsonObject
        {
            ["operation"] = JsonFields.String(parameters, "operation"),
            ["name"] = JsonFields.String(parameters, "name"),
        };
    }
}
'''

_STR = '''
    private static string? Str(JsonObject request, string key) => request[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
'''


def test_a_core_handing_the_request_on_to_another_core_makes_its_reads_required(tmp_path: Path) -> None:
    params = _describe_file(tmp_path, _HOP_ACTIONS + '''
sealed class DemoCore
{
    internal JsonObject ApplyThings(JsonObject request, string expected)
    {
        var planned = PlanThings(request, 2);
        if (expected == null)
            throw new DemoRefusal(409, "STALE", "stale");
        return planned;
    }

    internal JsonObject PlanThings(JsonObject request, int depth)
    {
        var operation = Str(request, "operation") ?? throw new DemoRefusal(400, "OPERATION_REQUIRED", "operation");
        return request;
    }
''' + _STR + "}\n", "DemoActions", "Apply")
    assert params["operation"].get("required") is True
    assert not params["name"].get("required")


def test_a_conditional_hand_on_to_another_core_stays_optional(tmp_path: Path) -> None:
    params = _describe_file(tmp_path, _HOP_ACTIONS + '''
sealed class DemoCore
{
    internal JsonObject ApplyThings(JsonObject request, string expected)
    {
        if (expected != null)
        {
            return PlanThings(request, 2);
        }
        return request;
    }

    internal JsonObject PlanThings(JsonObject request, int depth)
    {
        var operation = Str(request, "operation") ?? throw new DemoRefusal(400, "OPERATION_REQUIRED", "operation");
        return request;
    }
''' + _STR + "}\n", "DemoActions", "Apply")
    assert not params["operation"].get("required")


def test_cores_handing_the_request_to_each_other_terminate(tmp_path: Path) -> None:
    params = _describe_file(tmp_path, _HOP_ACTIONS + '''
sealed class DemoCore
{
    internal JsonObject ApplyThings(JsonObject request, string expected)
    {
        return CheckThings(request);
    }

    internal JsonObject CheckThings(JsonObject request)
    {
        var name = Str(request, "name") ?? throw new DemoRefusal(400, "NAME_REQUIRED", "name");
        return ApplyThings(request, name);
    }
''' + _STR + "}\n", "DemoActions", "Apply")
    assert params["name"].get("required") is True
    assert not params["operation"].get("required")


def test_an_object_param_handed_to_a_validator_lists_its_nested_fields(tmp_path: Path) -> None:
    params = _describe_file(tmp_path, '''
static class DemoActions
{
    internal static object Verify(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "plan");
        if (!parameters.TryGetProperty("plan", out var plan) || plan.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "PLAN_REQUIRED", "plan");
        ValidatePlan(plan);
        return plan;
    }

    private static void ValidatePlan(JsonElement plan)
    {
        if (!plan.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "operations");
        if (string.IsNullOrWhiteSpace(JsonFields.String(plan, "plan_hash")))
            throw new ApiException(400, "HASH_REQUIRED", "plan_hash");
        var note = JsonFields.String(plan, "note");
        foreach (var operation in operations.EnumerateArray())
        {
            var action = JsonFields.String(operation, "action") ?? "create";
            RequiredString(operation, "instance_id");
            if (action == "verify")
                RequiredString(operation, "members");
        }
    }

    private static string RequiredString(JsonElement element, string name) => JsonFields.String(element, name) ?? throw new ApiException(400, "FIELD_REQUIRED", name);
}
''', "DemoActions", "Verify")
    plan = params["plan"]
    assert plan.get("required") is True
    nested = plan["properties"]
    assert nested["plan_hash"] == {"type": "string", "required": True}
    assert nested["note"] == {"type": "string"}
    assert nested["operations"].get("required") is True and nested["operations"].get("type") == "array"
    items = nested["operations"]["items"]["properties"]
    assert items["instance_id"].get("required") is True
    assert not items["action"].get("required") and not items["members"].get("required")


def test_nested_fields_reach_the_json_schema() -> None:
    from etch_for_altium import etch_schemas
    schema = etch_schemas.param_schema("demo.verify", {"params": {"plan": {
        "type": "object", "required": True,
        "properties": {"plan_hash": {"type": "string", "required": True},
                       "operations": {"type": "array", "items": {"type": "object", "properties": {
                           "instance_id": {"type": "string", "required": True}}}}}}}})
    plan = schema["properties"]["plan"]
    assert plan["required"] == ["plan_hash"]
    assert plan["properties"]["operations"]["items"]["required"] == ["instance_id"]
    assert "additionalProperties" not in plan


def test_a_local_whose_emptiness_is_one_disjunct_of_a_400_throw_is_required(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var components = parameters.TryGetProperty("components", out var c) && c.ValueKind == JsonValueKind.Array ? JsonFields.Strings(parameters, "components").ToArray() : [];
        if (components.Length is < 1 or > 16 || components.Any(string.IsNullOrWhiteSpace) || components.Distinct(StringComparer.OrdinalIgnoreCase).Count() != components.Length)
            throw new ApiException(400, "FANOUT_COMPONENTS_REQUIRED", "components: 1..16.");
        var nets = JsonFields.Strings(parameters, "nets").ToArray();
        if (nets.Length > 4 || nets.Length == 0 && components.Length > 2)
            throw new ApiException(400, "NETS_INVALID", "nets");
        return components;
    }
''')
    assert params["components"].get("required") is True
    assert not params["nets"].get("required")     # its emptiness only throws together with another conjunct


def test_a_getter_with_a_presence_and_kind_throw_is_required_and_typed(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var first = TargetField(parameters, "first");
        return first;
    }

    private static JsonElement TargetField(JsonElement parameters, string field)
    {
        if (!parameters.TryGetProperty(field, out var target) || target.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "DISTANCE_TARGET_REQUIRED", $"params.{field} must be an object.");
        return target;
    }
''')
    assert params["first"] == {"type": "object", "required": True}


def test_a_getter_with_leading_arguments_and_a_suffix_check_gives_type_and_suffix(tmp_path: Path) -> None:
    params = _describe(tmp_path, '''
    internal static object Plan(JsonElement parameters)
    {
        var config = ServerConfig.Load();
        var report = JsonPath(config, parameters, "design_report_path");
        return report;
    }

    private static string JsonPath(ServerConfig config, JsonElement value, string name)
    {
        var path = config.RequireAllowedPath(Required(value, name));
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "REVIEW_JSON_EXTENSION_REQUIRED", name);
        return path;
    }

    private static string Required(JsonElement value, string name) => value.TryGetProperty(name, out var field) ? field.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
''')
    assert params["design_report_path"] == {"type": "string", "suffix": ".json", "required": True}


def test_a_bool_handler_parameter_bound_by_a_dispatch_literal_resolves_a_local_condition() -> None:
    signature = "IClient client, JsonElement parameters, bool apply"
    plan = {"expected_sha256": {"type": "string", "required_if": "apply (local)"},
            "other": {"required_if": 'apply (local) && mode is "x" || keep (local)'}}
    action_params.bind_literals(plan, signature, ["client", "parameters", "false"])
    assert "required_if" not in plan["expected_sha256"] and not plan["expected_sha256"].get("required")
    assert plan["other"]["required_if"] == "keep (local)"
    apply = {"expected_sha256": {"type": "string", "required_if": "apply (local)"},
             "other": {"required_if": 'apply (local) && mode is "x"'}}
    action_params.bind_literals(apply, signature, ["client", "parameters", "true"])
    assert apply["expected_sha256"] == {"type": "string", "required": True}
    assert apply["other"]["required_if"] == 'mode is "x"'


def test_a_dispatcher_read_survives_its_helpers_accepted_list(tmp_path: Path) -> None:
    """CLOSEAUDIT6C: library.apply reads fault_after itself (SchLib branch) before the PcbLib helper's Only list; a
    helper-call string argument (FaultAfter(parameters, "write")) is no field read."""
    params = _describe(tmp_path, '''
    internal static object Apply(JsonElement parameters)
    {
        var faultAfter = JsonFields.String(parameters, "fault_after");
        var fault = Faults.FaultAfter(parameters, "write");
        return Parse(parameters);
    }

    static string Parse(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "path");
        return JsonFields.String(parameters, "path");
    }
''', method="Apply")
    assert sorted(params) == ["fault_after", "path"]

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

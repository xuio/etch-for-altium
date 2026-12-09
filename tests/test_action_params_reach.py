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

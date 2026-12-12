import importlib.util
import json
from pathlib import Path

import pytest

from etch_for_altium import etch_actions
from etch_for_altium.etch_cli import main as etch_main

ROOT = Path(__file__).parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _module(name: str):
    spec = importlib.util.spec_from_file_location(name, ROOT / f"scripts/{name}.py")
    assert spec and spec.loader
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_action_params_manifest_is_current_and_covers_the_catalogue():
    generator = _module("generate_api_surface")
    rows = generator.actions(POC / "CapabilityCatalog.cs")
    assert (ROOT / "generated/action-params.json").read_text() == generator.params_manifest(POC, rows)
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    assert set(hints) == {row["action"] for row in rows}
    # Only the worker actions dispatched in MainThreadDispatcher (outside ManagedActions.cs) lack params;
    # any other action without params is a reader miss and must fail here.
    assert {name for name, hint in hints.items() if "params" not in hint} == {"system.worker.status", "system.worker.reload"}
    assert "path" in hints["schematic.document.set-sheet"]["params"]
    # Codes thrown from shared ProviderData code are listed through SHARED_CODE_ERRORS (no stale action names).
    shared = _module("action_params").SHARED_CODE_ERRORS
    assert set(shared) <= set(hints)
    assert hints["plan.approve"]["errors"]["PRINCIPAL_TIER_NOT_ALLOWLISTED"] == 403
    assert hints["library.state.apply"]["errors"]["APPROVAL_DECISION_MAC_INVALID"] == 403
    assert hints["library.state.apply"]["errors"]["APPROVAL_REPLAYED"] == 409


def test_an_unparsable_catalogue_row_fails_the_generator_and_is_named(tmp_path):
    generator = _module("generate_api_surface")
    catalogue = (POC / "CapabilityCatalog.cs").read_text(encoding="utf-8")
    good = '        new("system.ping", "system", "available", false, "In-process Altium identity and dispatcher liveness."),'
    assert good in catalogue
    bad = '        new("system.ping", "system", "available", false, "Altium \\"identity\\" and liveness."),'
    broken = tmp_path / "CapabilityCatalog.cs"
    broken.write_text(catalogue.replace(good, bad), encoding="utf-8")
    line = catalogue[:catalogue.index(good)].count("\n") + 1
    with pytest.raises(generator.CatalogueRowError) as caught:
        generator.actions(broken)
    assert f"CapabilityCatalog.cs:{line}: " in str(caught.value) and "system.ping" in str(caught.value)
    assert str(caught.value).startswith("1 catalogue row(s)")
    # The real catalogue parses completely: one row per new(" line.
    assert len(generator.actions(POC / "CapabilityCatalog.cs")) == len(generator.ROW_START.findall(catalogue))


def test_action_params_never_invent_a_default_from_another_field_name():
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    bogus = [(name, field, spec["default"]) for name, hint in hints.items() for field, spec in hint.get("params", {}).items()
             if isinstance(spec.get("default"), str) and spec["default"] in hint["params"]]
    assert bogus == []


def test_bom_export_and_plan_approve_required_follow_the_early_returns():
    hints = json.loads((ROOT / "generated/action-params.json").read_text())["actions"]
    bom = hints["bom.export"]["params"]
    assert not bom["output_path"].get("required") and "pdf" in bom["output_path"]["required_unless"]
    approve = hints["plan.approve"]["params"]
    # The early return into TestHostApproval.Approve is, in the public tree, a stub that always throws
    # (TestHostApprovalPublic.cs), so it never spares a field: both are plainly required.
    assert approve["assertion_path"]["required"]
    assert approve["plan_path"]["required_unless"] == "plan_id"  # plan handles resolve plan_path from plan_id
    assert "required_unless" not in approve["assertion_path"]


def test_extractor_handles_require_lists_early_returns_and_hyphenated_actions(tmp_path):
    params = _module("action_params")
    (tmp_path / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "demo.set-thing" => DemoActions.Set(parameters),\n    };\n}\n')
    (tmp_path / "Sub").mkdir()
    (tmp_path / "Sub" / "DemoActions.cs").write_text('''internal static class DemoActions
{
    internal static object Set(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "a", "b", "c", "mode", "test");
        if (JsonFields.Bool(parameters, "test", false))
            return Test(parameters);
        var mode = JsonFields.String(parameters, "mode", "fast");
        if (mode is "native")
            return new { mode };
        JsonFields.Require(parameters, "a", "b", "c");
        return new { };
    }

    private static object Test(JsonElement parameters)
    {
        JsonFields.Require(parameters, "a");
        return new { };
    }
}
''')
    hint = json.loads(params.params_manifest(tmp_path, [{"action": "demo.set-thing"}]))["actions"]["demo.set-thing"]
    fields = hint["params"]
    assert all("default" not in fields[name] for name in "abc")  # "b"/"c" are fields, not fallbacks of "a"
    assert fields["mode"]["default"] == "fast"
    assert fields["a"]["required_unless"] == 'mode is "native"'  # the test branch requires "a" too
    assert fields["b"]["required_unless"] == 'JsonFields.Bool(parameters, "test", false) || mode is "native"'
    assert not any(spec.get("required") for spec in fields.values())


def test_required_reads_inside_a_value_check_block_are_conditional_requirements(tmp_path):
    params = _module("action_params")
    (tmp_path / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "demo.export" => DemoActions.Export(parameters),\n    };\n}\n')
    (tmp_path / "DemoActions.cs").write_text('''internal static class DemoActions
{
    private static readonly string[] Batch = ["a", "b"];

    internal static object Export(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo", "format", "dir", "medium", "kind", "plain");
        var format = JsonFields.String(parameters, "format")?.ToLowerInvariant() ?? throw new ApiException(400, "FIELD_REQUIRED", "format");
        if (Batch.Contains(format, StringComparer.OrdinalIgnoreCase))
        {
            var request = new { dir = Required(parameters, "dir"), medium = Required(parameters, "medium") };
            return request;
        }
        if (format == "c" && parameters.TryGetProperty("dir", out _))
        {
            var dir = Required(parameters, "dir");
            var kind = Required(parameters, "kind");
            return dir;
        }
        var raw = JsonFields.String(parameters, "plain");
        if (raw == "x")
        {
            Required(parameters, "medium");
        }
        return format;
    }
}
''')
    fields = json.loads(params.params_manifest(tmp_path, [{"action": "demo.export"}]))["actions"]["demo.export"]["params"]
    assert fields["medium"]["required_if"] == 'format is "a" or "b"'   # raw == "x" runs only after block 2, which returns without medium
    assert fields["dir"]["required_if"] == 'format is "a" or "b"'      # block 2 tests dir's own presence: says nothing
    assert "required_if" not in fields["kind"]                           # block 1 returns without kind: block 2 may be skipped
    assert not any(spec.get("required") for name, spec in fields.items() if name != "format")


def test_pcb_export_outjob_params_are_required_for_outjob_formats():
    fields = json.loads((ROOT / "generated" / "action-params.json").read_text())["actions"]["pcb.export"]["params"]
    for name in ("project_path", "outjob_path", "output_directory", "output_medium"):
        assert fields[name]["required_if"].startswith('format is "gerber" or "gerber-x2"'), name
    assert "required_if" not in fields["variant_name"] and "required_if" not in fields["output_kind"]


def test_extractor_reads_fields_types_defaults_required_enums_and_errors(tmp_path):
    params = _module("action_params")
    (tmp_path / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "demo.read" => DemoActions.Read(client, parameters),\n'
        '        "demo.none" => NoParams(parameters, "demo.none", () => new { }),\n    };\n}\n')
    (tmp_path / "DemoActions.cs").write_text('''internal static class DemoActions
{
    private const int DefaultLimit = 50;

    internal static object Read(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo.read params", "path", "mode", "limit", "flag", "extra");
        var path = Request(parameters);
        var mode = JsonFields.String(parameters, "mode");
        if (mode is not ("fast" or "full"))
            throw new ApiException(400, "MODE_INVALID", "mode");
        var limit = JsonFields.Int(parameters, "limit", DefaultLimit);
        var flag = JsonFields.Bool(parameters, "flag", false);
        if (flag)
        {
            var extra = JsonFields.String(parameters, "extra") ?? throw new ApiException(400, "EXTRA_REQUIRED", "extra");
        }
        return new { path };
    }

    private static string Request(JsonElement parameters)
    {
        var path = JsonFields.String(parameters, "path")
            ?? throw new ApiException(400, "PATH_REQUIRED", "path");
        return path;
    }
}
''')
    rows = [{"action": "demo.read"}, {"action": "demo.none"}, {"action": "demo.missing"}]
    hints = json.loads(params.params_manifest(tmp_path, rows))["actions"]
    read = hints["demo.read"]
    assert sorted(read["params"]) == ["extra", "flag", "limit", "mode", "path"]
    assert read["params"]["path"] == {"required": True, "type": "string"}
    assert read["params"]["mode"] == {"enum": ["fast", "full"], "type": "string"}
    assert read["params"]["limit"] == {"default": 50, "type": "integer"}
    assert read["params"]["flag"] == {"default": False, "type": "boolean"}
    assert read["params"]["extra"] == {"type": "string", "required_if": "flag is true"}  # required on the flag branch
    assert {"MODE_INVALID", "PATH_REQUIRED", "EXTRA_REQUIRED", "UNKNOWN_FIELD"} <= set(read["errors"])
    assert hints["demo.none"]["params"] == {}
    assert hints["demo.missing"] == {"derived": "no-dispatch"}


def test_listing_is_grouped_filtered_and_lean():
    full = etch_actions.listing()
    assert full["count"] == len(etch_actions.catalogue())
    text = "\n".join(etch_actions.listing_lines(full))
    assert len(text.encode()) < 40_000
    query = etch_actions.listing("query", read_only=True)
    names = [row[0] for rows in query["families"].values() for row in rows]
    assert "pcb.query" in names and all(row[1].startswith("r") for rows in query["families"].values() for row in rows)
    assert etch_actions.listing(family="render")["families"].keys() == {"render"}


def test_listing_lines_drop_restated_words_and_cap_summaries():
    """LISTING-BUDGET: the text listing drops words the row already shows and caps summaries in the format code
    (catalogue text and --json rows are unchanged); every row keeps its full name and r/w flag."""
    cap = etch_actions.LISTING_SUMMARY_CHARS
    assert etch_actions.listing_summary("pcb.enclosure.apply", "w", "Apply a pcb.enclosure.plan") == "pcb.enclosure.plan"
    assert etch_actions.listing_summary("x.inspect", "r", "Read-only pad report") == "pad report"
    assert etch_actions.listing_summary("x.apply", "w", "Read-only pad report") == "Read-only pad report"
    assert etch_actions.listing_summary("x.run", "w", "Run") == "Run"   # never empties a summary
    long = etch_actions.listing_summary("x.y", "r", "word " * 40)
    assert long.endswith("...") and len(long) <= cap
    full = etch_actions.listing()
    lines = etch_actions.listing_lines(full)
    rows = {line.split(" ", 1)[0]: line for line in lines[1:] if not line.endswith(":")}
    assert len(rows) == full["count"]
    for family_rows in full["families"].values():
        for name, flags, _ in family_rows:
            head = f"{name} [{flags}] "
            assert rows[name].startswith(head) and len(rows[name]) - len(head) <= cap
    assert len("\n".join(lines).encode()) / full["count"] <= 77   # ~76 bytes/action: ~520 actions fit under 40_000

def test_describe_pcb_query_and_unknown_action():
    value = etch_actions.describe("pcb.query")
    assert value["params"]["path"]["required"] and value["params"]["expression"]["required"]
    assert value["params"]["limit"]["default"] == 200
    assert "PCB_QUERY_INVALID" in value["errors"]
    assert value["example"].startswith("etch call pcb.query --params '{")
    with pytest.raises(ValueError, match="did you mean: pcb.query"):
        etch_actions.describe("pcb.qury")


def test_cli_actions_and_describe(capsys):
    assert etch_main(["actions", "--family", "pcb", "query"]) == 0
    out = capsys.readouterr().out
    assert "pcb.query [r]" in out and "etch describe" in out
    assert etch_main(["describe", "pcb.query", "--json"]) == 0
    assert json.loads(capsys.readouterr().out)["name"] == "pcb.query"   # the etch_describe reply shape
    assert etch_main(["describe", "no.such.action"]) == 2
    assert "UNKNOWN_ACTION" in capsys.readouterr().err


def test_describe_states_the_catalogue_side_effect_guarantees():
    from etch_for_altium import etch_actions
    read = etch_actions.describe("pcb.components.inspect")
    assert read["guarantees"]["modifies_documents"].startswith("no") and read["guarantees"]["changes_focus"].startswith("no")
    show = etch_actions.describe("design.show")["guarantees"]["changes_focus"]
    assert "focus" in show and not show.startswith("no")
    assert etch_actions.describe("outjob.run")["guarantees"]["modifies_documents"].startswith("yes")
    assert etch_actions.describe("pcb.query")["guarantees"]["changes_focus"] == "not declared by the catalogue"
    assert any(line.startswith("modifies documents: ") for line in etch_actions.describe_lines(etch_actions.describe("pcb.query")))


def test_f8_types_from_getter_return_types_and_element_use_and_hunt_helper_errors(tmp_path):
    """Recheck F8 + DESCRIBE-HUNT-ERRORS: types come from the getter's declared C# return type (not a name table)
    and from how a TryGetProperty value is read; error codes include helpers the handler calls with a re-built
    element (two levels), but a bool predicate never types a field and the dispatcher is never followed."""
    params = _module("action_params")
    (tmp_path / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "demo.hunt" => DemoActions.Hunt(parameters),\n        "demo.other" => DemoActions.Other(parameters),\n    };\n'
        '    internal static object Run(string action) { throw new ApiException(500, "EVERYTHING", action); }\n}\n')
    (tmp_path / "DemoActions.cs").write_text('''internal static class DemoActions
{
    internal static object Hunt(JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "project_path", "count", "names", "tolerance", "camera", "flag", "probe");
        var path = Required(parameters, "project_path");
        var count = Fetch(parameters, "count");
        var names = Listed(parameters, "names");
        var flag = Present(parameters, "probe");
        if (parameters.TryGetProperty("tolerance", out var tolerance) && tolerance.GetDouble() > 1) { }
        if (parameters.TryGetProperty("camera", out var camera) && camera.TryGetProperty("x", out _)) { }
        if (parameters.TryGetProperty("flag", out var raw) && raw.ValueKind == JsonValueKind.True) { }
        foreach (var sheet in Paths(JsonSerializer.SerializeToElement(new { project_path = path }))) { }
        ManagedActions.Run("x");
        Check(path);
        return new { };
    }

    internal static object Other(JsonElement parameters)
    {
        JsonFields.Only(parameters, "other params", "probe");
        if (parameters.TryGetProperty("probe", out var probe) && probe.GetString() == "x") { }
        return new { };
    }

    private static void Check(string path) { throw new ApiException(400, "PRIVATE_STEP_ONLY", path); }

    private static string Required(JsonElement element, string name) => element.GetProperty(name).GetString()!;
    private static long Fetch(JsonElement element, string name) => element.GetProperty(name).GetInt64();
    private static IReadOnlyList<string> Listed(JsonElement element, string name) => new List<string>();
    private static bool Present(JsonElement element, string name) => element.TryGetProperty(name, out _);

    private static IEnumerable<string> Paths(JsonElement parameters)
    {
        var project = WorkspaceActions.ResolveProject(parameters);
        Validate(project);
        throw new ApiException(404, "SHEET_NOT_FOUND", "x");
    }

    private static void Validate(object project)
    {
        throw new ApiException(400, "VALIDATOR_ONLY", "x");
    }
}

internal static class WorkspaceActions
{
    internal static object ResolveProject(JsonElement parameters)
    {
        throw new ApiException(422, "PROJECT_LOAD_FAILED", "x");
    }
}
''')
    hint = json.loads(params.params_manifest(tmp_path, [{"action": "demo.hunt"}, {"action": "demo.other"}]))["actions"]["demo.hunt"]
    types = {name: spec.get("type") for name, spec in hint["params"].items()}
    assert types == {"project_path": "string", "count": "integer", "names": "string[]", "tolerance": "number",
                     "camera": "object", "flag": "boolean", "probe": "string"}   # probe: Present() is a predicate;
    #                                                                              the type comes from demo.other
    # rebuilt-request helper (Paths) + allow-listed ResolveProject reach the caller; private steps/validators,
    # helpers two levels down and the dispatcher are not listed per action
    assert {"SHEET_NOT_FOUND", "PROJECT_LOAD_FAILED"} <= set(hint["errors"])
    assert not {"EVERYTHING", "PRIVATE_STEP_ONLY", "VALIDATOR_ONLY"} & set(hint["errors"])


def test_f8_live_catalogue_types_most_params_and_svg_hunt_lists_its_helper_errors():
    hints = etch_actions.params()
    fields = [spec for hint in hints.values() for spec in (hint.get("params") or {}).values()]
    assert sum(1 for spec in fields if spec.get("type")) / len(fields) > 0.85
    value = etch_actions.describe("schematic.pin.terminal.svg.hunt")
    errors = set(value["errors"]) | {code for codes in (value.get("common_errors") or {}).values() for code in codes}
    assert {"SHEET_NOT_FOUND", "SCHDOC_NOT_FOUND", "PROJECT_NOT_FOUND", "PROJECT_LOAD_FAILED"} <= errors
    # private apply steps are not listed per action; bound 42 (was 40): ROUTE_OPERATION_UNSUPPORTED and
    # ROUTE_MEMBER_INVALID (the plan blocker's own code, ROUTEW1H), no existing code fits; bound 43 (REPOURFAULT1):
    # PCB_APPLY_FAULT_INVALID, the refusal of an unknown fault_after before any write (was silently ignored)
    assert len(hints["design.pcb.apply"]["errors"]) < 43
    # BOARDFIX3: the shared PcbDoc write precondition's codes form one common group, not per-action errors
    apply = etch_actions.describe("design.pcb.apply")
    group = apply["common_errors"]["DesignPcbStateActions.RequireWritablePcbDoc"]
    assert {"PCBDOC_READ_ONLY", "UNSAVED_DOCUMENT_CHANGES"} <= set(group)
    assert not {"PCBDOC_READ_ONLY", "UNSAVED_DOCUMENT_CHANGES"} & set(hints["design.pcb.apply"]["errors"])


def test_annotate_codes_follow_shared_classes_and_unreachable_codes_fail_generation(tmp_path):
    params = _module("action_params")
    plugin, provider = tmp_path / "Etch.Plugin", tmp_path / "Etch.ProviderData"
    plugin.mkdir()
    provider.mkdir()
    (plugin / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "demo.apply" => DemoActions.Apply(client, parameters),\n    };\n}\n')
    (plugin / "DemoActions.cs").write_text('''internal static class DemoActions
{
    internal static object Apply(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "demo params", "path");
        AnnotateTransaction.RequireCandidateTargets(Files(), "DEMO_APPROVAL_REQUIRED");
        return AnnotateTransaction.Core(() => ReannotateCore.Plan(Files()));
    }
}
''')
    (plugin / "AnnotateTransaction.cs").write_text('''internal static class AnnotateTransaction
{
    internal static void RequireCandidateTargets(IEnumerable<string> files, [ErrorStatus(403)] string code) =>
        Core(() => AnnotateApply.Refuse(files, code));

    internal static void Core(Action decision)
    {
        try { decision(); }
        catch (AnnotateRefusal refusal) { throw new ApiException(refusal.Status, refusal.Code, refusal.Message); }
    }
}
''')
    (provider / "AnnotateApply.cs").write_text('''public static class AnnotateApply
{
    public static void Refuse(IEnumerable<string> files, [ErrorStatus(403)] string code)
    {
        if (files.Any())
            throw new AnnotateRefusal(403, code, "outside");
    }
}
''')
    core = '''public static class ReannotateCore
{
    public static object Plan(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
            throw new AnnotateRefusal(409, "DEMO_REACHED", "empty");
        return files;
    }
%s}
'''
    unreached = '''
    public static void Unused()
    {
        throw new AnnotateRefusal(409, "DEMO_UNREACHED", "nobody calls this");
    }
'''
    (provider / "ReannotateCore.cs").write_text(core % unreached)
    with pytest.raises(params.GenerationError, match="DEMO_UNREACHED thrown in ReannotateCore.Unused reaches no action"):
        params.params_manifest(plugin, [{"action": "demo.apply"}])

    (provider / "ReannotateCore.cs").write_text(core % "")
    errors = json.loads(params.params_manifest(plugin, [{"action": "demo.apply"}]))["actions"]["demo.apply"]["errors"]
    assert errors["DEMO_REACHED"] == 409 and errors["DEMO_APPROVAL_REQUIRED"] == 403  # ErrorStatus literal at the call site

    source = (plugin / "DemoActions.cs").read_text()
    (plugin / "DemoActions.cs").write_text(source.replace('"DEMO_APPROVAL_REQUIRED"', "someCode"))
    with pytest.raises(params.GenerationError, match="ErrorStatus argument 'someCode' is not a literal code"):
        params.params_manifest(plugin, [{"action": "demo.apply"}])


def test_followed_annotate_calls_are_traced_to_any_depth_per_action(tmp_path):
    params = _module("action_params")
    plugin, provider = tmp_path / "Etch.Plugin", tmp_path / "Etch.ProviderData"
    plugin.mkdir()
    provider.mkdir()
    (plugin / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "a.apply" => DemoActions.A(client, parameters),\n        "b.apply" => DemoActions.B(client, parameters),\n    };\n}\n')
    (plugin / "DemoActions.cs").write_text('''internal static class DemoActions
{
    internal static object A(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "a params", "path");
        return AnnotateTransaction.Outer();
    }

    internal static object B(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "b params", "path");
        return ReannotateCore.Deep();
    }
}
''')
    (plugin / "AnnotateTransaction.cs").write_text('''internal static class AnnotateTransaction
{
    internal static object Outer() => AnnotateApply.Middle();

    internal static object Loop() => Outer();
}
''')
    (provider / "AnnotateApply.cs").write_text('''public static class AnnotateApply
{
    public static object Middle() => ReannotateCore.Deep();
}
''')
    (provider / "ReannotateCore.cs").write_text('''public static class ReannotateCore
{
    public static object Deep()
    {
        AnnotateTransaction.Loop();   // a cycle back to the top must end
        throw new AnnotateRefusal(409, "DEEP_CODE", "three calls down");
    }
}
''')
    actions = json.loads(params.params_manifest(plugin, [{"action": "a.apply"}, {"action": "b.apply"}]))["actions"]
    assert actions["a.apply"]["errors"]["DEEP_CODE"] == 409   # action -> Outer -> Middle -> Deep
    assert actions["b.apply"]["errors"]["DEEP_CODE"] == 409


def test_warning_only_and_unopened_document_codes_stay_off_the_action_lists(tmp_path):
    params = _module("action_params")
    plugin = tmp_path / "Etch.Plugin"
    plugin.mkdir()
    (plugin / "ManagedActions.cs").write_text(
        'internal static class ManagedActions\n{\n    private static object Dispatch(string action, JsonElement parameters) => action switch\n    {\n'
        '        "schematic.annotate.apply" => DemoActions.Sch(client, parameters),\n        "pcb.reannotate.apply" => DemoActions.Pcb(client, parameters),\n    };\n}\n')
    (plugin / "DemoActions.cs").write_text('''internal static class DemoActions
{
    internal static object Sch(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "sch params", "path");
        return AnnotateTransaction.Run(client);
    }

    internal static object Pcb(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "pcb params", "path");
        return AnnotateTransaction.Run(client);
    }
}
''')
    (plugin / "AnnotateTransaction.cs").write_text('''internal static class AnnotateTransaction
{
    internal static object Run(IClient client)
    {
        Close(client, "x");
        return Open(client, "x");
    }

    internal static object Open(IClient client, string path) =>
        throw new ApiException(422, path.EndsWith(".PcbDoc") ? "PCBDOC_OPEN_FAILED" : "SCHDOC_OPEN_FAILED", path);

    internal static void Close(IClient client, string path) => throw new ApiException(422, "DOCUMENT_CLOSE_FAILED", path);
}
''')
    actions = json.loads(params.params_manifest(plugin, [{"action": "schematic.annotate.apply"}, {"action": "pcb.reannotate.apply"}]))["actions"]
    sch, pcb = set(actions["schematic.annotate.apply"]["errors"]), set(actions["pcb.reannotate.apply"]["errors"])
    assert "DOCUMENT_CLOSE_FAILED" not in sch | pcb             # reached (no generation error), but a warning only
    assert "SCHDOC_OPEN_FAILED" in sch and "PCBDOC_OPEN_FAILED" not in sch
    assert {"SCHDOC_OPEN_FAILED", "PCBDOC_OPEN_FAILED"} <= pcb


def _fake_live_capabilities():
    """The generated catalogue as a host would serve it, with one state drift, one incompatible action and a test row."""
    rows = [{"action": row["action"], "family": row["family"], "maturity": row["maturity"], "mutating": row["mutating"]}
            for row in etch_actions.catalogue()]
    available = [row for row in rows if row["maturity"] == "available"]
    drift, hidden = available[0], available[1]
    drift["maturity"] = "available-experimental"
    hidden["maturity"] = "unavailable-altium-incompatible"
    hidden["reasons"] = [{"k": "type", "type": "IPCB_Board", "name": "Missing", "why": "not in this Altium"}]
    rows.append({"action": "test.host.modal", "family": "test", "maturity": "available-test-only", "mutating": True})
    return {"actions": rows}, drift["action"], hidden["action"]


def test_live_report_fails_on_state_drift_and_incompatible_naming_both():
    caps, drift, hidden = _fake_live_capabilities()
    report = etch_actions.live_report(caps)
    assert report["ok"] is False
    assert [row["action"] for row in report["state_drift"]] == sorted([drift, hidden])
    assert report["incompatible"] == [{"action": hidden, "reasons": ["IPCB_Board.Missing: not in this Altium"]}]
    assert report["test_only"] == ["test.host.modal"]
    assert report["counts"]["available-test-only"] == 1 and report["counts"]["unavailable-altium-incompatible"] == 1
    text = "\n".join(etch_actions.live_lines(report))
    assert drift in text and hidden in text and "not in this Altium" in text and "FAIL" in text
    assert "test.host.modal" in text


def test_live_report_passes_when_states_match_and_test_rows_never_fail():
    rows = [dict(row) for row in etch_actions.catalogue()]
    rows.append({"action": "test.host.modal", "family": "test", "maturity": "available-test-only", "mutating": True})
    report = etch_actions.live_report({"actions": rows})
    assert report["ok"] is True and report["state_drift"] == [] and report["incompatible"] == []
    assert sum(report["counts"].values()) == len(rows)
    assert all(row["maturity"] != "available" for row in report["non_available"])


def test_actions_live_cli_exit_code_and_json(monkeypatch, capsys):
    caps, drift, hidden = _fake_live_capabilities()

    class _Bridge:
        def capabilities(self):
            return caps

    from etch_for_altium import etch_cli
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: _Bridge())
    assert etch_main(["actions", "--live", "--json"]) == 1
    value = json.loads(capsys.readouterr().out)
    assert {row["action"] for row in value["state_drift"]} == {drift, hidden}

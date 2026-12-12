"""QFAULT2/QFAULT2B: pcb.query and the rule-scope write paths focus the target, resolve the board fresh and name
native fault steps (QFAULT1: "Catastrophic failure" on a board loaded before a hidden free-document open)."""
from __future__ import annotations

from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POC = ROOT / "native/managed-plugin/src/Etch.Plugin"


def _read(name: str) -> str:
    return (POC / name).read_text(encoding="utf-8")


def _pcb_query() -> str:
    source = _read("QueryActions.cs")
    return source[source.index("internal static object Pcb(IClient client"):source.index("internal static object Sch(IClient client")]


def test_pcb_query_follows_the_sch_query_order() -> None:
    pcb = _pcb_query()
    show = pcb.index('WorkspaceActions.OpenShownDocument(client, "PCB", path, hideOthers: false)')
    focus = pcb.index("WorkspaceActions.RequireCurrentView(client, path)")
    lookup = pcb.index('PcbBoardLookup.Resolve(path, "pcb.query")')
    manager = pcb.index("GetExpressionManager()")
    assert pcb.index("GetModified()") < show < pcb.index("guard.InitiallyModified") < focus < lookup < manager
    assert pcb.index("manager.IsExpressionValid(") > manager
    assert "IClientHelper.OpenDocument(" not in pcb


def test_pcb_query_names_every_step_and_restores_the_view() -> None:
    pcb = _pcb_query()
    steps = ["open", "focus", "board_lookup", "expression_manager", "enumerate", "validate", "evaluate", "iterate", "records", "restore_view", "seal"]
    positions = [pcb.index(f'step = "{step}"') if step != "open" else pcb.index('var step = "open"') for step in steps]
    assert positions == sorted(positions)
    assert 'throw PcbBoardLookup.NativeFailed("pcb.query", step, path, error, Context())' in pcb
    assert "finally { RestoreView(); }" in pcb
    assert "view_restored = viewRestored" in pcb


def test_native_failure_keeps_its_code_and_names_step_and_hresult() -> None:
    lookup = _read("PcbBoardLookup.cs")
    failed = lookup[lookup.index("internal static ApiException NativeFailed("):]
    assert '"ALTIUM_OPERATION_FAILED"' in failed
    for field in ("step,", "exception_type =", "hresult = Hresult(error.HResult)", "inner_hresult ="):
        assert field in failed
    resolve = lookup[lookup.index("internal static PCB.IPCB_Board Resolve("):lookup.index("internal static bool SamePath(")]
    assert 'NativeFailed(action, "board_lookup", path, error)' in resolve
    assert '"PCB_BOARD_PATH_MISMATCH"' in resolve and "GetState_FileName()" in resolve


def test_scope_focus_probes_before_returning_a_board() -> None:
    lookup = _read("PcbBoardLookup.cs")
    begin = lookup[lookup.index("internal static ScopeFocus Begin("):lookup.index("public void Dispose()")]
    order = [
        'WorkspaceActions.OpenShownDocument(client, "PCB", path, hideOthers: false)',
        "WorkspaceActions.RequireCurrentView(client, path)",
        "Resolve(path, action)",
        "GetExpressionManager()",
        'manager.IsExpressionValid("All"',
        "return new ScopeFocus(",
    ]
    positions = [begin.index(text) for text in order]
    assert positions == sorted(positions)
    for step in ("focus", "board_lookup", "expression_manager", "expression_probe"):
        assert f'step = "{step}"' in begin
    assert "throw NativeFailed(action, step, path, error" in begin
    # A refusal hands the focus back; a success hands it back on Dispose.
    assert "if (restore)" in begin and "Restore(client, viewBefore, path)" in begin
    assert "RestoreCurrentView(client, viewBefore)" in lookup


def test_prepare_scopes_names_native_steps() -> None:
    rules = _read("PcbRuleActions.cs")
    prepare = rules[rules.index("internal static PreparedScopes PrepareScopes("):rules.index("internal static void Configure(")]
    assert 'Native("rule_scope_manager"' in prepare
    assert 'Native("rule_scope_validate", () => manager.IsExpressionValid(stored, raw' in prepare
    assert 'PcbBoardLookup.NativeFailed("pcb.rule_scope", step' in prepare


def test_every_prepare_scopes_caller_focuses_before_any_write() -> None:
    rules = _read("PcbRuleActions.cs")
    apply = rules[rules.index("internal static object Apply(IClient client"):]
    focus = apply.index('PcbBoardLookup.ScopeFocus.Begin(client, path, "pcb.rules.apply")')
    assert focus < apply.index("var board = focus.Board;") < apply.index("PrepareScopes(board, spec)") < apply.index("Backup(")

    state = _read("DesignPcbStateActions.cs")
    focus = state.index('PcbBoardLookup.ScopeFocus.Begin(client, input.Path, "design.pcb.apply")')
    assert focus < state.index("var board = focus?.Board ??") < state.index("PcbRuleActions.PrepareScopes(board,") < state.index('journal["status"] = "mutating"')

    mcad = _read("McadActions.cs")
    focus = mcad.index('PcbBoardLookup.ScopeFocus.Begin(client, path, "pcb.mcad.apply")')
    write = mcad.index("server.PreProcess();", focus)
    assert focus < mcad.index("var board = focus?.Board ?? Board(path);") < mcad.index("var backup = Backup(path);", focus) < write
    assert write < mcad.index("PcbRuleActions.PrepareScopes(board,")

    callers = sum(_read(path.name).count("PrepareScopes(board") for path in POC.glob("*.cs"))
    assert callers == 3

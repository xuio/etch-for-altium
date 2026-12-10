"""Every error code etch emits (Python client + C# host) is declared in the error registry, and error replies carry
``retryable`` + ``next`` from it (MCP and `etch call`/verb --json use the same annotation)."""
from __future__ import annotations

import re
from pathlib import Path

from etch_for_altium import etch_errors

ROOT = Path(__file__).resolve().parents[1]
_CS = re.compile(r'(?:ApiException|ApprovalInputException|VcsGitRefusal|ProjectPackageException|AnnotateRefusal|'
                 r'DraftsmanDrawingRefusal)\([0-9A-Za-z_.]*, *"([A-Z][A-Z0-9_]+)"')
_PY = (re.compile(r'(?:InputError|_error|PolicyRefusal|Error|Refusal)\(\s*"([A-Z][A-Z0-9_]{3,})"'),
       re.compile(r'(?:"code"|\bcode) *[:=] *"([A-Z][A-Z0-9_]{3,})"'))


def emitted_codes() -> set[str]:
    codes: set[str] = set()
    for path in (ROOT / "native" / "managed-plugin" / "src").rglob("*.cs"):
        codes.update(_CS.findall(path.read_text(encoding="utf-8", errors="replace")))
    for path in (ROOT / "src" / "etch_for_altium").rglob("*.py"):
        text = path.read_text(encoding="utf-8", errors="replace")
        for pattern in _PY:
            codes.update(pattern.findall(text))
    return codes


def test_every_emitted_code_is_registered():
    codes = emitted_codes()
    assert len(codes) > 1000, "the source scan found too few codes: the extraction patterns are out of date"
    missing = sorted(code for code in codes if etch_errors.resolve(code) is None)
    assert not missing, f"error codes missing from etch_errors (add to CODES or a family): {missing}"


def test_entries_with_no_next_give_a_reason():
    for code, (retryable, kind, reason) in etch_errors.CODES.items():
        assert kind in etch_errors.NEXT or (kind is None and reason), code
    for pattern, retryable, kind, reason in etch_errors.FAMILIES:
        assert kind in etch_errors.NEXT or (kind is None and reason), pattern


def test_stale_refusal_returns_fresh_hash_and_replan():
    fresh = "b" * 64
    value = etch_errors.annotate({"id": "f" * 32, "action": "room.apply", "error": {
        "code": "NATIVE_STATE_STALE", "message": "PcbDoc changed after planning.",
        "details": {"expected": "a" * 64, "actual": fresh}}})
    error = value["error"]
    assert error["retryable"] is False and error["fresh_hash"] == fresh
    assert error["next"] == {"mcp": "etch_exec name=room.plan", "cli": "etch call room.plan"}
    library = etch_errors.annotate({"error": {"code": "LIBRARY_HASH_STALE", "currentHash": fresh}}, name="etch_apply")
    assert library["error"]["next"] == {"mcp": "etch_plan", "cli": "etch release plan"}


def test_annotation_shapes():
    bad = etch_errors.annotate({"error": {"code": "ARGUMENT_INVALID", "message": "x"}}, name="board.inspect")
    assert bad["error"]["next"] == {"mcp": "etch_describe name=board.inspect", "cli": "etch describe board.inspect"}
    timeout = etch_errors.annotate({"id": "c" * 32, "error": {"code": "EXEC_TIMEOUT", "message": "x"}})
    assert timeout["error"]["retryable"] is True and timeout["error"]["next"]["cli"] == f"etch job {'c' * 32} --wait"
    user = etch_errors.annotate({"error": {"code": "USER_STEP", "message": "x"}})
    assert user["error"]["retryable"] is False and "next" not in user["error"]
    kept = {"error": {"code": "ARGUMENT_INVALID", "retryable": True}}
    assert etch_errors.annotate(kept) is kept                       # a host that already declares it wins
    unknown = {"error": {"code": "SOMETHING_NEW_QQQ"}}
    assert etch_errors.annotate(unknown) is unknown                 # unregistered: unchanged, never invented
    assert etch_errors.annotate({"ok": True}) == {"ok": True}


def test_mcp_reply_and_cli_error_carry_the_same_annotation(monkeypatch):
    import io
    import json

    from etch_for_altium import etch_cli_ux, mcp_server
    payload = {"error": {"code": "ARGUMENT_INVALID", "message": "bad"}, "exit_code": 2}
    token = etch_errors.CALL_NAME.set("board.inspect")
    try:
        text, failed = mcp_server.capped_reply(payload)
        stream = io.StringIO()
        monkeypatch.setenv("ETCH_ERRORS", "json")
        etch_cli_ux.emit_error(payload, indent=None, stream=stream)
    finally:
        etch_errors.CALL_NAME.reset(token)
    mcp, cli = json.loads(text), json.loads(stream.getvalue())
    assert mcp == cli and mcp["exit_code"] == 2 and not failed
    assert mcp["error"]["retryable"] is False
    assert mcp["error"]["next"] == {"mcp": "etch_describe name=board.inspect", "cli": "etch describe board.inspect"}
    assert etch_errors.CALL_NAME.get() == ""
    human = etch_cli_ux.error_lines(cli, stream=io.StringIO())
    assert human[-1].endswith("etch describe board.inspect") and not any("retryable" in line for line in human)


def test_cli_coded_error_carries_the_hint(monkeypatch, capsys):
    """A FIELD_REQUIRED from `etch call` prints the same fix-the-call hint the MCP reply carries (--json and text)."""
    import io
    import json

    from etch_for_altium import etch_cli, etch_cli_ux
    job = {"id": "j1", "action": "pcb.layers.set", "status": "failed",
           "error": {"code": "FIELD_REQUIRED", "message": "layer"}}
    etch_cli._print_capped(dict(job), True)
    printed = json.loads(capsys.readouterr().out)
    assert printed["hint"] == "params.layer is required: describe pcb.layers.set lists the params"
    assert printed["error"]["next"]["cli"] == "etch describe pcb.layers.set"
    stream = io.StringIO()
    monkeypatch.setenv("ETCH_ERRORS", "json")
    etch_cli_ux.emit_error(dict(job), indent=None, stream=stream)
    assert json.loads(stream.getvalue())["hint"] == printed["hint"]
    human = etch_cli_ux.error_lines(json.loads(stream.getvalue()), stream=io.StringIO())
    assert "hint: params.layer is required: describe pcb.layers.set lists the params" in human


def test_mcp_and_cli_hints_come_from_one_function(monkeypatch, capsys):
    """Parity (H115): etch_exec, the MCP capped reply, `etch call` and the CLI error envelope give the same hint."""
    import io
    import json

    from etch_for_altium import etch_cli, etch_cli_ux, mcp_server
    assert not hasattr(mcp_server, "_ERROR_HINTS") and not hasattr(mcp_server, "_error_hint")   # no second table
    cases = [{"code": "FIELD_REQUIRED", "message": "net"}, {"code": "UNKNOWN_FIELD", "message": "nets"},
             {"code": "NATIVE_STATE_STALE", "message": "p", "details": {"actual": "abc123def4567890"}},
             {"code": "RULES_FILE_EXTENSION_INVALID", "message": "r.json"}]
    monkeypatch.setenv("ETCH_ERRORS", "json")
    for error in cases:
        job = {"id": "j", "action": "pcb.nets.read", "status": "failed", "error": dict(error)}
        expected = etch_errors.hint(error, name="pcb.nets.read")
        assert expected and "abc123def4567890" not in expected
        shaped = mcp_server._shape_job(dict(job), {"verbose": False, "fields": [], "name": "pcb.nets.read"})
        capped = json.loads(mcp_server.capped_reply(dict(job))[0])
        etch_cli._print_capped(dict(job), True)
        called = json.loads(capsys.readouterr().out)
        stream = io.StringIO()
        etch_cli_ux.emit_error(dict(job), indent=None, stream=stream)
        envelope = json.loads(stream.getvalue())
        assert shaped["hint"] == capped["hint"] == called["hint"] == envelope["hint"] == expected, error["code"]
        assert capped == called == envelope, error["code"]
    unhinted = {"error": {"code": "ARGUMENT_INVALID", "message": "bad"}}
    assert "hint" not in etch_errors.annotate(unhinted) and etch_errors.annotate({**unhinted, "hint": "own"})["hint"] == "own"


def test_success_next_hints_follow_pull_plan_review():
    assert etch_errors.with_next({"status": "ok"}, "pull")["next"] == {"mcp": "etch_plan", "cli": "etch release plan"}
    assert etch_errors.with_next({"plan_hash": "x"}, "release plan")["next"]["mcp"] == "etch_review"
    assert etch_errors.with_next({}, "etch_review")["next"]["cli"] == "etch release apply"
    failed = {"error": {"code": "X"}}
    assert etch_errors.with_next(failed, "pull") is failed
    assert "next" not in etch_errors.with_next({"ok": True}, "check")


def test_error_reference_doc_is_generated():
    doc = (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
    assert doc == etch_errors.reference_markdown(), \
        "docs/ERROR-CODES.md is stale: python -m etch_for_altium.etch_errors > docs/ERROR-CODES.md"


def test_every_next_cli_command_parses_with_the_cli():
    """Each `next.cli` hint must be a command the CLI accepts (e.g. `etch host wait-idle`, not `wait_idle`)."""
    import shlex

    from etch_for_altium import etch_cli

    values = {"name": "pcb.query", "plan": "design.pcb.plan", "job": "0123456789ab"}
    bad = {}
    for kind, (_mcp, cli) in etch_errors.NEXT.items():
        argv = shlex.split(cli.format(**values))
        assert argv[0] == "etch", (kind, cli)
        try:
            etch_cli.build_parser().parse_args(argv[1:])
        except SystemExit as exc:
            bad[kind] = (cli, exc.code)
    assert not bad, bad


def test_every_cli_hint_parses_against_the_cli():
    """Each NEXT CLI hint (placeholders filled) is a command the CLI parser accepts."""
    from etch_for_altium import etch_cli
    parser = etch_cli.build_parser()
    for kind, (_mcp, cli) in etch_errors.NEXT.items():
        words = cli.format(name="design.pcb.pull", plan="design.pcb.plan", job="0" * 32).split()
        assert words[0] == "etch", kind
        try:
            parser.parse_args(words[1:])
        except SystemExit as exc:
            raise AssertionError(f"NEXT[{kind!r}] hint {cli!r} is not a CLI command") from exc


def test_replay_cache_full_does_not_point_at_wait_idle():
    retryable, kind, reason = etch_errors.CODES["REPLAY_CACHE_FULL"]
    assert retryable and kind is None and "replay window" in reason


def test_download_all_stops_after_the_first_failure():
    import threading
    from pathlib import Path
    from etch_for_altium import etch_daily
    calls, lock = [], threading.Lock()

    class Bridge:
        def download_artifact(self, native, digest, target):
            with lock:
                calls.append(native)
            raise RuntimeError("REPLAY_CACHE_FULL")

    items = [(f"C:\\x\\{i}", "0" * 64, Path(f"/nonexistent/{i}")) for i in range(400)]
    try:
        etch_daily.download_all(Bridge(), items)
    except RuntimeError:
        pass
    else:
        raise AssertionError("download_all swallowed the failure")
    assert len(calls) <= etch_daily.DOWNLOAD_WORKERS, len(calls)  # only requests already in flight


def test_field_errors_name_the_current_param_not_the_wire_name() -> None:
    """The plugin checks wire param names; a FIELD_REQUIRED for outjob.run names out_dir (the current param), never the
    wire name output_directory, in the message, details and hint (OUTJOB-FIX1)."""
    value = etch_errors.annotate({"action": "outjob.run", "id": "j1", "error": {
        "code": "FIELD_REQUIRED", "message": "output_directory", "details": {"missing_fields": ["output_directory"]}}})
    assert value["error"]["message"] == "out_dir"
    assert value["error"]["details"]["missing_fields"] == ["out_dir"]
    assert "params.out_dir is required" in value["hint"]
    several = etch_errors.annotate({"action": "outjob.run", "error": {"code": "FIELD_REQUIRED",
                                                                      "message": "project_path, output_directory"}})
    assert several["error"]["message"] == "project, out_dir"
    other = {"action": "outjob.run", "error": {"code": "FIELD_REQUIRED", "message": "path"}}
    assert etch_errors.annotate(other)["error"]["message"] == "path"

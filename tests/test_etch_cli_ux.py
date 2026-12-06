"""CLI user experience: grouped help, did-you-mean, help text, examples, error lines, colour, completion.

Snapshots live in tests/fixtures/cli_help/; refresh them with ETCH_UPDATE_SNAPSHOTS=1 after an intended change.
"""

from __future__ import annotations

import argparse
import io
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess

import pytest

from etch_for_altium import etch_cli, etch_cli_ux as ux, etch_daily

SNAPSHOTS = Path(__file__).parent / "fixtures" / "cli_help"
HIDDEN_SAMPLE = ("occ-probe-verify", "swap-optimize-probe", "upgrade-gate-run", "evidence", "convergence",
                 "release", "describe-warning", "placement-group")


@pytest.fixture(autouse=True)
def plain_terminal(monkeypatch):
    monkeypatch.setenv("COLUMNS", "100")
    for name in ("FORCE_COLOR", "CLICOLOR_FORCE", "ETCH_COLOR", "ETCH_ERRORS", "ETCH_URL"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("NO_COLOR", "1")
    ux.Colour.configure(None)
    ux.ErrorFormat.force_json = False
    yield
    ux.Colour.configure(None)
    ux.ErrorFormat.force_json = False


def _run(argv, capsys):
    with pytest.raises(SystemExit) as stopped:
        etch_cli.main(argv)
    out, err = capsys.readouterr()
    return stopped.value.code, out, err


def _snapshot(name: str, text: str) -> None:
    path = SNAPSHOTS / name
    if os.environ.get("ETCH_UPDATE_SNAPSHOTS") == "1":
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")
    assert path.is_file(), f"missing snapshot {path}; run with ETCH_UPDATE_SNAPSHOTS=1"
    assert text == path.read_text(encoding="utf-8"), f"{name} changed; run with ETCH_UPDATE_SNAPSHOTS=1 if intended"


@pytest.mark.parametrize("argv, name", [
    (["--help"], "help.txt"),
    (["--help-all"], "help-all.txt"),
    (["check", "--help"], "check.txt"),            # Everyday
    (["board", "--help"], "board.txt"),            # Project and board files
    (["model", "--help"], "model.txt"),            # Libraries
    (["export", "--help"], "export.txt"),          # Ask the design
    (["pcb", "--help"], "pcb.txt"),                # Ask the design: the copper-query group
    (["pcb", "gaps", "--help"], "pcb-gaps.txt"),
    (["doctor", "--help"], "doctor.txt"),          # Setup and health
    (["call", "--help"], "call.txt"),              # Advanced
])
def test_help_snapshots(argv, name, capsys):
    code, out, _err = _run(argv, capsys)
    assert code == 0
    _snapshot(name, out)


def test_top_level_help_is_grouped_without_a_choice_dump(capsys):
    _code, out, _err = _run(["--help"], capsys)
    assert "{status," not in out and "positional arguments" not in out
    for title, rows in ux.GROUPS:
        assert title + ":" in out
        for name, _text in rows:
            assert re.search(rf"^  {re.escape(name)} ", out, re.M), name
    assert not any(re.search(rf"^  {re.escape(name)} ", out, re.M) for name in HIDDEN_SAMPLE)
    _code, out_all, _err = _run(["--help-all"], capsys)
    assert "Release and evidence:" in out_all and "Lab and internal:" in out_all
    assert all(re.search(rf"^  {re.escape(name)} ", out_all, re.M) for name in HIDDEN_SAMPLE)


def test_every_command_is_grouped_or_hidden_on_purpose():
    sub = next(a for a in etch_cli.build_parser()._actions if isinstance(a, argparse._SubParsersAction))
    assert set(ux.VISIBLE_COMMANDS) <= set(sub.choices)
    assert set(ux.RELEASE_COMMANDS) <= set(sub.choices)
    assert len(ux.VISIBLE_COMMANDS) == len(set(ux.VISIBLE_COMMANDS))


def test_typo_suggests_a_visible_command(capsys):
    code, out, err = _run(["rendr"], capsys)
    assert code == 2 and out == ""
    _snapshot("typo.txt", err)
    assert err.splitlines()[0] == "etch: error: unknown command 'rendr'. Did you mean 'render'?"
    _code, _out, err = _run(["occ-probe-verif"], capsys)        # hidden commands are never suggested
    assert "occ-probe-verify" not in err and "unknown command" in err


def test_typo_in_nested_commands_and_actions(capsys):
    _code, _out, err = _run(["settings", "gt"], capsys)
    assert err.startswith("etch settings: error: unknown subcommand 'gt'. Did you mean 'get'?")
    _code, _out, err = _run(["dialog", "stauts"], capsys)
    assert err.startswith("etch dialog: error: unknown action 'stauts'. Did you mean 'status'?")
    _code, _out, err = _run(["dialog", "zzz"], capsys)
    assert "Choose from: status, dismiss, clear." in err


def _visible_parsers():
    parser = etch_cli.build_parser()
    sub = next(a for a in parser._actions if isinstance(a, argparse._SubParsersAction))
    for name in ux.VISIBLE_COMMANDS:
        yield from ux._walk(sub.choices[name], name)


def test_every_visible_argument_has_help_and_no_internal_names():
    internal = re.compile(r"\b(pcb|sch|design|render|library)\.[a-z_]+\b|Zoom_|\bpx mapping\b|Domain \d")
    missing, leaks = [], []
    for path, child in _visible_parsers():
        if path.split()[0] in ("describe", "call", "actions"):
            continue                # these take action names on purpose
        for action in child._actions:
            if action.help is argparse.SUPPRESS or isinstance(action, argparse._SubParsersAction):
                continue
            if not action.help:
                missing.append(f"{path} {action.dest}")
            elif internal.search(str(action.help)):
                leaks.append(f"{path} {action.dest}: {action.help}")
        if child.description and internal.search(child.description):
            leaks.append(f"{path}: {child.description}")
    assert not missing and not leaks, (missing, leaks)


def test_each_command_has_examples_that_parse_in_every_shell():
    parser = etch_cli.build_parser()
    assert {name for name in ux.EXAMPLES if " " not in name} == set(ux.VISIBLE_COMMANDS)
    assert {name.split()[0] for name in ux.EXAMPLES} == set(ux.VISIBLE_COMMANDS)     # subcommand examples too
    for name, lines in ux.EXAMPLES.items():
        assert 1 <= len(lines) <= 2, name
        for line in lines:
            assert line.startswith("etch ") and line.split()[1:1 + len(name.split())] == name.split(), line
            if name == "completion":
                continue            # shows the shell's own redirection/pipeline
            # Portable: no bash-only syntax, no single-quoted JSON (PowerShell mangles it).
            assert "$(" not in line and not line.endswith("\\") and "'{" not in line and "|" not in line, line
            parser.parse_args(shlex.split(line)[1:])


def test_command_help_ends_with_examples(capsys):
    _code, out, _err = _run(["render", "--help"], capsys)
    assert out.rstrip().endswith(ux.EXAMPLES["render"][-1])
    assert "usage: etch render" in out and "LIBRARY" not in out.split("\n")[0]


# --------------------------------------------------------------------------- errors

def test_error_rendering_human_and_json(monkeypatch, capsys):
    payload = {"error": {"code": "PATH_NOT_ALLOWED", "message": "path outside the allowed roots",
                         "job_id": "job-7", "details": {"root": "C:\\Etch"}}}
    lines = ux.error_lines(payload, "allow the folder: `etch setup --add-root <dir>`")
    _snapshot("error-human.txt", "\n".join(lines) + "\n")
    assert lines[0] == "error PATH_NOT_ALLOWED: path outside the allowed roots" and lines[-1].startswith("hint: ")
    stream = io.StringIO()          # not a terminal: the JSON envelope, byte for byte as before (+ "etch: hint")
    ux.emit_error(payload, hint="do this", stream=stream)
    text = stream.getvalue()
    assert text.startswith('{\n  "error": {') and text.endswith("etch: do this\n")
    monkeypatch.setenv("ETCH_ERRORS", "human")      # never overrides a pipe (agents, MCP read the envelope)
    stream = io.StringIO()
    ux.emit_error(payload, hint="do this", stream=stream)
    assert stream.getvalue().startswith('{\n  "error": {')
    stream = _Tty()
    ux.emit_error(payload, hint="do this", stream=stream)
    assert stream.getvalue().splitlines()[0].startswith("error PATH_NOT_ALLOWED")
    monkeypatch.delenv("ETCH_ERRORS")
    ux.ErrorFormat.configure(argparse.Namespace(json_errors=True))
    assert ux.ErrorFormat.json_mode(_Tty())


class _Tty(io.StringIO):
    encoding = "utf-8"

    def isatty(self):
        return True


def test_terminal_errors_are_one_line_plus_hint(monkeypatch, capsys):
    tty = _Tty()
    monkeypatch.setattr("sys.stderr", tty)
    assert etch_cli.main(["check", "nothere.PrjPcb"]) == 2
    assert tty.getvalue().splitlines()[0].startswith("error PATH_NOT_FOUND: file not found: nothere.PrjPcb")
    tty = _Tty()
    monkeypatch.setattr("sys.stderr", tty)
    assert etch_cli.main(["--json", "check", "nothere.PrjPcb"]) == 2
    assert tty.getvalue().startswith("{")


# --------------------------------------------------------------------------- local / host paths

def test_missing_relative_project_fails_locally_without_contacting_the_host(monkeypatch, capsys, tmp_path):
    monkeypatch.chdir(tmp_path)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: pytest.fail("contacted the host"))
    assert etch_cli.main(["check", "nothere.PrjPcb"]) == 2
    err = capsys.readouterr().err
    assert "PATH_NOT_FOUND" in err and "file not found: nothere.PrjPcb" in err
    for argv in (["render", "missing.SchDoc"], ["eco", "sub/missing.PrjPcb"], ["pcb", "gaps", "/nope/b.PcbDoc", "--net", "X",
                                                                               "--within", "1"]):
        assert etch_cli.main(argv) == 2, argv
        assert "PATH_NOT_FOUND" in capsys.readouterr().err


def test_input_path_rule_local_or_absolute_host_path(tmp_path, monkeypatch):
    spaced = tmp_path / "My Boards" / "main board.PrjPcb"
    spaced.parent.mkdir()
    spaced.write_text("x")
    etch_daily.require_input_path(str(spaced))                        # local file with spaces
    monkeypatch.chdir(spaced.parent)
    etch_daily.require_input_path("main board.PrjPcb")                # relative and existing
    etch_daily.require_input_path("C:\\My Projects\\Main Board\\Main.PrjPcb")   # host path (drive)
    etch_daily.require_input_path("\\\\server\\share\\Main.PrjPcb")  # host path (UNC)
    etch_daily.require_input_path("C:/Etch/main/Main.PrjPcb")
    for value in ("nothere.PrjPcb", "boards\\main\\Main.PrjPcb", "/nope/x/none.PrjPcb"):
        with pytest.raises(etch_daily.InputPathError):
            etch_daily.require_input_path(value)


def test_snapshot_mode_and_release_flows_skip_the_rule(monkeypatch):
    args = argparse.Namespace(command="evidence check", report="r.json", path="nothere.PrjPcb", snapshot_handle=None)
    etch_cli._require_input_paths(args)
    args = argparse.Namespace(command="export", project="nothere.PrjPcb", snapshot_handle="snap-1")
    etch_cli._require_input_paths(args)


# --------------------------------------------------------------------------- colour

def test_colour_switches(monkeypatch):
    tty = _Tty()
    monkeypatch.delenv("NO_COLOR")
    monkeypatch.setenv("FORCE_COLOR", "1")
    ux.Colour.configure(None)
    assert ux.paint("x", "red", io.StringIO()) == "\x1b[31mx\x1b[0m"           # forced even into a pipe
    monkeypatch.setenv("NO_COLOR", "1")
    ux.Colour.configure(None)
    assert ux.paint("x", "red", tty) == "x"
    ux.Colour.configure("always")
    assert ux.paint("x", "red", io.StringIO()) != "x"                          # --color always wins over NO_COLOR
    monkeypatch.delenv("NO_COLOR")
    monkeypatch.delenv("FORCE_COLOR")
    ux.Colour.configure("never")
    assert ux.paint("x", "red", tty) == "x"
    ux.Colour.configure(None)
    assert ux.paint("x", "red", tty) != "x" and ux.paint("x", "red", io.StringIO()) == "x"   # auto: TTY only
    monkeypatch.setenv("TERM", "dumb")
    ux.Colour.configure(None)
    assert ux.paint("x", "red", tty) == "x"


def test_json_is_never_coloured(monkeypatch):
    monkeypatch.delenv("NO_COLOR")
    monkeypatch.setenv("FORCE_COLOR", "1")
    ux.Colour.configure(None)
    stream = io.StringIO()
    ux.emit_error({"error": {"code": "X", "message": "m"}}, stream=stream)
    assert "\x1b" not in stream.getvalue()


def test_windows_legacy_console_gets_no_escape_codes(monkeypatch):
    monkeypatch.delenv("NO_COLOR")
    monkeypatch.setattr(ux.sys, "platform", "win32")
    monkeypatch.setattr(ux, "_enable_windows_vt", lambda stream: False)
    assert ux._decide("auto", _Tty()) is False
    assert ux._decide("always", _Tty()) is False           # a console without VT: never raw escapes
    monkeypatch.setattr(ux, "_enable_windows_vt", lambda stream: True)
    assert ux._decide("auto", _Tty()) is True


def test_symbols_fall_back_to_ascii_on_narrow_code_pages():
    for encoding in ("cp1252", "cp437", "ascii"):
        stream = io.TextIOWrapper(io.BytesIO(), encoding=encoding)
        assert ux.symbols(stream)["ok"] == "ok" and ux.symbols(stream)["fail"] == "x"
    assert ux.symbols(io.TextIOWrapper(io.BytesIO(), encoding="utf-8"))["ok"] == "✓"


def test_doctor_and_check_summaries_colour_only_when_enabled(monkeypatch):
    checks = [{"status": "ok", "check": "config", "detail": "url x", "hint": ""},
              {"status": "fail", "check": "network", "detail": "refused", "hint": "start Altium"}]
    lines = ["compile: ok  2 error(s), 0 warning(s)", "  error    a.SchDoc  boom", "check FAILED"]
    assert ux.colour_summary(lines, _Tty()) == lines
    monkeypatch.delenv("NO_COLOR")
    ux.Colour.configure("always")
    stream = io.TextIOWrapper(io.BytesIO(), encoding="cp1252")
    rows = ux.doctor_lines(checks, stream)
    assert rows[0].startswith("\x1b[32mok\x1b[0m") and "\x1b[31mx\x1b[0m" in rows[1] and "1 problem(s)" in rows[-1]
    coloured = ux.colour_summary(lines, stream)
    assert "\x1b[31m2 error(s)" in coloured[0] and "\x1b[31mFAILED" in coloured[2] and coloured[1] == lines[1]


# --------------------------------------------------------------------------- completion

@pytest.mark.parametrize("shell", ux.SHELLS)
def test_completion_scripts_cover_visible_commands_only(shell, capsys):
    assert etch_cli.main(["completion", shell]) == 0
    script = capsys.readouterr().out
    for name in ux.VISIBLE_COMMANDS:
        assert re.search(rf"(?<![\w-]){re.escape(name)}(?![\w-])", script), (shell, name)
    entry = {"zsh": "'{}:", "bash": "|{}')", "powershell": "@('{}',"}[shell]
    for name in ux.VISIBLE_COMMANDS:
        assert entry.format(name) in script, (shell, name)
    for name in HIDDEN_SAMPLE:
        assert entry.format(name) not in script, (shell, name)
    assert "PrjPcb" in script and "PcbLib" in script and "--drc" in script and "dismiss" in script
    binary = {"zsh": "zsh", "bash": "bash", "powershell": "pwsh"}[shell]
    if shutil.which(binary) and shell != "powershell":
        path = Path(os.environ.get("TMPDIR", "/tmp")) / f"etch-completion-test.{shell}"
        path.write_text(script, encoding="utf-8")
        assert subprocess.run([binary, "-n", str(path)], capture_output=True).returncode == 0


def test_completion_follows_the_parser():
    parser = etch_cli.build_parser()
    tree = ux.completion_tree(parser)
    assert [name for name, _text in tree[""]["subs"]] == list(ux.VISIBLE_COMMANDS)
    assert {name for name, _ in tree["settings"]["subs"]} == {"get", "set"}
    check = {flag: option for option in tree["check"]["options"] for flag in option["flags"]}
    assert check["--drc"]["kind"] == "flag" and tree["check"]["positionals"][0]["data"] == (".PrjPcb",)
    view = {flag: option for option in tree["view"]["options"] for flag in option["flags"]}
    assert view["--format"]["kind"] == "choices"


def test_powershell_script_keeps_single_pairs_as_arrays():
    script = ux.powershell_script({"": {"summary": "", "options": [], "positionals": [], "subs": [("only", "one")]}})
    assert "Subs = @(,@('only', 'one'))" in script and "Register-ArgumentCompleter -Native -CommandName etch" in script


def test_completion_shell_detection(capsys, monkeypatch):
    assert ux.detect_shell({"SHELL": "/bin/zsh"}, "darwin") == "zsh"
    assert ux.detect_shell({"SHELL": "/usr/bin/bash"}, "linux") == "bash"
    assert ux.detect_shell({"PSModulePath": "C:\\x"}, "win32") == "powershell"
    assert ux.detect_shell({"SHELL": "/usr/local/bin/pwsh", "PSModulePath": "/x"}, "darwin") == "powershell"
    assert ux.detect_shell({}, "win32") is None and ux.detect_shell({"SHELL": "/bin/fish"}, "linux") is None
    monkeypatch.setattr(ux, "detect_shell", lambda *a, **k: None)
    code, _out, err = _run(["completion"], capsys)
    assert code == 2 and "zsh|bash|powershell" in err


@pytest.mark.parametrize("old, new", [("geometry", "pcb geometry"), ("approve", "release approve"),
                                      ("near", "pcb gaps"), ("under", "pcb under"), ("clearance", "pcb clearance"),
                                      ("geometri", "pcb geometry")])
def test_bare_old_names_suggest_the_grouped_command(capsys, old, new):
    """A bare old verb points at its new group path (`near` through the explicit renamed map)."""
    code, out, err = _run([old], capsys)
    assert code == 2 and out == ""
    assert err.splitlines()[0] == f"etch: error: unknown command '{old}'. Did you mean 'etch {new}'?"
    if old == "geometry":
        _snapshot("moved-command.txt", err)
    _code, _out, err = _run(["rendr"], capsys)                  # a typo of a visible command keeps its suggestion
    assert err.splitlines()[0].endswith("Did you mean 'render'?")


def test_doctor_summary_never_says_all_good_while_a_row_warns():
    from etch_for_altium import etch_cli_ux, etch_ops
    ok = {"status": "ok", "check": "config", "detail": "x", "hint": ""}
    warn = {"status": "warn", "check": "registration", "detail": "dev build", "hint": ""}
    fail = {"status": "fail", "check": "network", "detail": "refused", "hint": ""}
    assert etch_cli_ux.doctor_summary([ok]) == "all good"
    assert etch_cli_ux.doctor_summary([ok, warn]) == "no problems, 1 warning(s)"
    assert etch_cli_ux.doctor_summary([fail, warn]) == "1 problem(s), 1 warning(s)"
    assert etch_ops.format_doctor([ok, warn])[-1] == "doctor: no problems, 1 warning(s)"

"""Saved code-mode skills (etch_api.skills) and the session fingerprint mode that skips the project read."""
from __future__ import annotations

import json
import os
import shutil
import sys
from pathlib import Path
from unittest.mock import Mock

import pytest

sys.path.insert(0, str(Path(__file__).parent))
from test_etch_code import EFFECTS, FAKE, SURFACE, FakeHost  # noqa: E402

from etch_for_altium import etch_code, etch_mcp_capabilities, mcp_server  # noqa: E402

READ = "x = etch_api.board.read_thing(n=1)\nresult = x['echo']\n"


def store(tmp_path):
    return etch_code.CodeSkills(tmp_path / "skills")


def run(script, skills, host=None, command=FAKE, **kw):
    host = host or FakeHost()
    env = etch_code.run_script(script, call_host=host, surface_map=SURFACE, effects=EFFECTS, command=command,
                               skills=skills, **kw)
    return env, host


# -- host-side store -------------------------------------------------------------------------------------------

def test_store_save_load_list_delete_one_file_per_skill(tmp_path):
    s = store(tmp_path)
    out = s.save("pin_count", READ, "count the pins of one board")
    assert out == {"name": "pin_count", "doc": "count the pins of one board", "bytes": len(READ.encode()),
                   "replaced": False}
    files = sorted(p.name for p in (tmp_path / "skills").iterdir())
    assert files == ["pin_count.py"]
    assert (tmp_path / "skills" / "pin_count.py").read_text().splitlines()[0] == "# skill: count the pins of one board"
    assert s.load("pin_count") == {"name": "pin_count", "doc": "count the pins of one board", "code": READ}
    assert s.list() == [{"name": "pin_count", "doc": "count the pins of one board", "bytes": len(READ.encode())}]
    assert s.save("pin_count", "result = 2\n", "v2")["replaced"] is True
    assert s.index() == {"pin_count": "v2"}
    assert s.delete("pin_count") == {"name": "pin_count", "deleted": True}
    assert s.delete("pin_count") == {"name": "pin_count", "deleted": False}
    assert s.list() == []


@pytest.mark.parametrize("name,code,doc,err", [
    ("../x", "result = 1", "d", "CODE_SKILL_NAME"),
    ("1abc", "result = 1", "d", "CODE_SKILL_NAME"),
    ("a" * 65, "result = 1", "d", "CODE_SKILL_NAME"),
    ("ok", "", "d", "CODE_SKILL_BAD"),
    ("ok", "x" * (etch_code.SKILL_CODE_CAP_BYTES + 1), "d", "CODE_SKILL_TOO_LARGE"),
    ("ok", "result = 1", "two\nlines", "CODE_SKILL_BAD"),
    ("ok", "result = 1", "d" * (etch_code.SKILL_DOC_CHARS + 1), "CODE_SKILL_BAD"),
    ("ok", "def (:", "d", "CODE_SKILL_SYNTAX"),
])
def test_store_refuses_bad_input_and_writes_nothing(tmp_path, name, code, doc, err):
    s = store(tmp_path)
    with pytest.raises(etch_code.CodeSkillError) as exc:
        s.save(name, code, doc)
    assert exc.value.code == err
    assert s.list() == []


def test_store_cap_on_the_number_of_skills(tmp_path, monkeypatch):
    monkeypatch.setattr(etch_code, "SKILL_MAX", 2)
    s = store(tmp_path)
    s.save("a", "result = 1", "a")
    s.save("b", "result = 1", "b")
    s.save("a", "result = 2", "a2")          # replacing is not a new skill
    with pytest.raises(etch_code.CodeSkillError) as exc:
        s.save("c", "result = 1", "c")
    assert exc.value.code == "CODE_SKILL_LIMIT"


def test_load_of_a_missing_skill_names_the_closest(tmp_path):
    s = store(tmp_path)
    s.save("pin_count", "result = 1", "d")
    with pytest.raises(etch_code.CodeSkillError) as exc:
        s.load("pin_cont")
    assert exc.value.code == "CODE_SKILL_UNKNOWN" and "pin_count" in str(exc.value)


# -- through the runner (fake runner: host-side rules + the real prelude) ------------------------------------------

def test_save_in_a_script_stores_and_never_runs_the_skill(tmp_path):
    s = store(tmp_path)
    env, host = run(f"result = etch_api.skills.save('rd', {READ!r}, 'read one thing')", s)
    assert env["ok"], env.get("error")
    assert env["result"]["name"] == "rd" and host.calls == [] and env["calls"] == 0
    assert s.index() == {"rd": "read one thing"}


def test_run_load_list_delete_from_a_script(tmp_path):
    s = store(tmp_path)
    s.save("rd", READ, "read one thing")
    env, host = run("a = etch_api.skills.run('rd')\nb = etch_api.skills.load('rd')['doc']\n"
                    "c = [r['name'] for r in etch_api.skills.list()]\nd = etch_api.skills.delete('rd')['deleted']\n"
                    "result = [a, b, c, d]", s)
    assert env["ok"], env.get("error")
    assert env["result"] == [{"n": 1}, "read one thing", ["rd"], True]
    assert host.calls == [("board.read_thing", {"n": 1})] and env["calls"] == 1
    assert s.list() == []


def test_skill_save_and_delete_are_traced_as_host_events_without_the_code(tmp_path):
    import hashlib
    s = store(tmp_path)
    env, host = run(f"etch_api.skills.save('rd', {READ!r}, 'read one thing')\n"
                    "a = etch_api.skills.run('rd')\netch_api.skills.list()\netch_api.skills.load('rd')\n"
                    "etch_api.skills.delete('rd')\netch_api.skills.delete('rd')\n"
                    "try:\n    etch_api.skills.save('bad', 'def (', '')\nexcept Exception:\n    pass\nresult = a", s)
    assert env["ok"], env.get("error")
    assert env["calls"] == 1 and host.calls == [("board.read_thing", {"n": 1})]
    digest = hashlib.sha256(READ.encode()).hexdigest()
    hosts = [e for e in env["trace"] if "host" in e]
    assert hosts == [
        {"host": "skills.save", "skill": "rd", "bytes": len(READ.encode()), "sha256": digest, "replaced": False,
         "after": 0},
        {"host": "skills.delete", "skill": "rd", "deleted": True, "bytes": len(READ.encode()), "sha256": digest,
         "after": 1},
        {"host": "skills.delete", "skill": "rd", "deleted": False, "after": 1},
    ]
    assert [e.get("host", e.get("name")) for e in env["trace"]] == [
        "skills.save", "board.read_thing", "skills.delete", "skills.delete"]
    assert "read_thing(n=1)" not in json.dumps(env["trace"])


def test_a_skill_runs_under_the_same_caps_and_write_rule(tmp_path):
    s = store(tmp_path)
    s.save("two", "etch_api.board.read_thing()\netch_api.board.read_thing()\n", "two reads")
    s.save("wr", "etch_api.edit.move_part(x=1)\n", "a write")
    env, _ = run("etch_api.skills.run('two')", s, max_calls=1)
    assert not env["ok"] and env["error"]["code"] == "CODE_CALL_CAP"
    env, host = run("etch_api.skills.run('wr')", s)
    assert not env["ok"] and env["error"]["code"] == "CODE_WRITE_REFUSED" and host.calls == []


def test_skill_errors_reach_the_script_as_etch_call_errors(tmp_path):
    env, _ = run("try:\n    etch_api.skills.load('nope')\nexcept etch_api.EtchCallError as e:\n    result = e.code\n",
                 store(tmp_path))
    assert env["ok"] and env["result"] == "CODE_SKILL_UNKNOWN"
    env, _ = run("etch_api.skills.load('x')", None)
    assert not env["ok"] and env["error"]["code"] == "CODE_SKILLS_UNAVAILABLE"


def test_search_and_help_list_saved_skills_in_family_skills(tmp_path):
    s = store(tmp_path)
    s.save("pin_count", READ, "count the pins of one board")
    env, _ = run("result = [etch_api.search('pins'), etch_api.search('', family='skills', detail='name'),"
                 " etch_api.help('skills.pin_count')]", s)
    assert env["ok"], env.get("error")
    found, names, text = env["result"]
    assert found == [{"name": "skills.pin_count", "kind": "skill", "summary": "count the pins of one board"}]
    assert names == [{"name": "skills.pin_count", "kind": "skill"}]
    assert "count the pins of one board" in text and "etch_api.skills.run('pin_count')" in text


def test_a_skill_saved_in_the_run_is_searchable_in_the_same_run(tmp_path):
    env, _ = run("etch_api.skills.save('rd', 'result = 1', 'read one thing')\n"
                 "result = [r['name'] for r in etch_api.search('thing', family='skills')]", store(tmp_path))
    assert env["ok"] and env["result"] == ["skills.rd"]


# -- fingerprint mode ----------------------------------------------------------------------------------------------

def test_fingerprint_off_never_reads_the_workspace():
    sessions = etch_code.CodeSessions()
    probe = Mock(side_effect=AssertionError("workspace read"))
    env, _ = run("result = 1", None, sessions=sessions, session="s", fingerprint=probe, fingerprint_mode="off")
    assert env["ok"] and probe.call_count == 0
    assert sessions.info("s")["runs"] == 1
    env, _ = run("result = 1", None, sessions=sessions, session="s", fingerprint=probe, fingerprint_mode="bad")
    assert not env["ok"] and env["error"]["code"] == "CODE_BAD_PARAMS"


def test_fingerprint_default_is_unchanged():
    sessions = etch_code.CodeSessions()
    probe = Mock(return_value="f1")
    env, _ = run("result = 1", None, sessions=sessions, session="s", fingerprint=probe)
    assert env["ok"] and probe.call_count == 1


def test_mcp_schema_and_guard_declare_fingerprint():
    tool = next(t for t in mcp_server.PROFILES["hybrid+code"] if t["name"] == "etch_code")
    assert tool["inputSchema"]["properties"]["fingerprint"]["enum"] == ["workspace", "off"]
    assert "etch_api.skills" in tool["description"]
    assert "fingerprint" in json.dumps(etch_mcp_capabilities.TOOLS["etch_code"])


def test_cli_fingerprint_off_skips_workspace_inspect(tmp_path, monkeypatch, capsys):
    from etch_for_altium import etch_cli, etch_daily
    monkeypatch.setattr(etch_code, "session_dir", lambda: tmp_path / "sessions")
    monkeypatch.setattr(etch_code, "skills_dir", lambda: tmp_path / "skills")
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})
    seen = {}
    monkeypatch.setattr(etch_code, "run_script", lambda script, **kw: seen.update(kw) or {"ok": True, "result": 1})
    script = tmp_path / "s.py"
    script.write_text("result = 1")
    bridge = Mock()
    args = etch_cli.build_parser().parse_args(["run", str(script), "--session", "t", "--fingerprint", "off", "--json"])
    assert etch_cli._run_script(bridge, args) == 0
    assert seen["fingerprint_mode"] == "off" and isinstance(seen["skills"], etch_code.CodeSkills)
    capsys.readouterr()


# -- real Pyodide ----------------------------------------------------------------------------------------------------

RUNTIME = bool(os.environ.get("ETCH_PYODIDE_DIR") and (os.environ.get("ETCH_DENO") or shutil.which("deno")))


@pytest.mark.skipif(not RUNTIME, reason="needs Deno + ETCH_PYODIDE_DIR (optional runtime)")
def test_real_sandbox_save_search_run_delete(tmp_path):
    s = store(tmp_path)
    env, host = run(f"result = etch_api.skills.save('rd', {READ!r}, 'read one thing')", s, command=None)
    assert env["ok"], env.get("error")
    assert host.calls == []
    env, host = run("result = [etch_api.search('thing', family='skills', detail='name'), etch_api.skills.run('rd'),"
                    " etch_api.skills.delete('rd')['deleted']]", s, command=None)
    assert env["ok"], env.get("error")
    assert env["result"] == [[{"name": "skills.rd", "kind": "skill"}], {"n": 1}, True]
    assert host.calls == [("board.read_thing", {"n": 1})]

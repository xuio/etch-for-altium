"""Early CLI and doctor defects from the 2026-12-04 quality review (README commands a new user runs first)."""

import inspect
from urllib.parse import urlsplit

from etch_for_altium import etch_actions, etch_cli, etch_client, etch_daily, etch_ops
from etch_for_altium.managed_bridge import JobWaitTimeout


def test_url_given_matches_both_spellings_and_reads_sys_argv_when_argv_is_none(monkeypatch):
    assert etch_client.url_given(["--url", "https://h:8766", "status"])
    assert etch_client.url_given(["--url=https://h:8766", "status"])
    assert not etch_client.url_given(["status", "--urlish"])
    monkeypatch.setattr("sys.argv", ["etch", "--url=https://h:8766", "health"])
    assert etch_client.url_given(None)
    monkeypatch.setattr("sys.argv", ["etch", "health"])
    assert not etch_client.url_given(None)


def test_etch_check_errors_go_through_the_main_handler(monkeypatch, capsys):
    monkeypatch.delenv("ETCH_URL", raising=False)
    monkeypatch.setattr(etch_cli, "_bridge", lambda args: object())
    monkeypatch.setattr(etch_daily, "load_settings", lambda: None)
    monkeypatch.setattr(etch_daily, "Stager", lambda bridge, settings: None)

    def timed_out(*args, **kwargs):
        raise JobWaitTimeout("job-1", 30, {"status": "running"})

    monkeypatch.setattr(etch_ops, "check", timed_out)
    # A host path: a missing relative path now fails locally (PATH_NOT_FOUND) before any host call.
    assert etch_cli.main(["check", "C:\\Etch\\demo\\demo.PrjPcb"]) == 124
    err = capsys.readouterr().err
    assert "JOB_WAIT_TIMEOUT" in err and "etch job job-1 --wait" in err


def test_describe_text_shows_the_overlay_state_and_the_overlay_source_is_read_once(monkeypatch):
    etch_actions.overlay_requirements.cache_clear()
    reads = []
    real = etch_actions.etch_resources.path

    def counting(name):
        reads.append(name)
        return real(name)

    monkeypatch.setattr(etch_actions.etch_resources, "path", counting)
    etch_actions.listing()
    etch_actions.listing()
    assert reads.count(etch_actions._RE_OVERLAY_SOURCE) == 1
    lines = etch_actions.describe_lines(etch_actions.describe("multiboard.reconcile"))
    assert any(line.startswith("re overlay: unavailable without the private overlay") for line in lines)
    assert not any(line.startswith("re overlay:") for line in etch_actions.describe_lines(etch_actions.describe("pcb.query")))


def test_doctor_uses_the_scheme_default_port():
    assert etch_ops.default_port(urlsplit("http://127.0.0.1")) == 80
    assert etch_ops.default_port(urlsplit("https://host")) == 443
    assert etch_ops.default_port(urlsplit("http://127.0.0.1:8766")) == 8766


def test_doctor_hint_names_a_path_in_this_repository():
    text = inspect.getsource(etch_ops.doctor)
    assert "tools/altium-automation/README.md" not in text and "docs/CLIENTS-AND-MCP.md" in text

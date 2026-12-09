"""Self-test route cases for the 1.8.9 write actions (xSignals, fanout, snippets): the route table lists each
action, and every job a case submits validates against the generated param schema and catalogue param keys."""
from __future__ import annotations

import tempfile
from pathlib import Path

import jsonschema
import pytest

from etch_for_altium import etch_resources
from etch_for_altium import etch_upgrade_families as fam

COVERED = {"pcb.xsignals.apply": "xsignals", "pcb.routing.fanout.apply": "fanout",
           "design.snippet.create.apply": "snippet", "design.snippet.place.apply": "snippet"}
OLD, NEW = "a" * 64, "b" * 64
SNIPPET = r"C:\canary\upgrade-check-x\route-snippet\snippets\ETCH_SELFTEST_SNIPPET.SchDoc"

RESULTS = {
    "xsignals_plan": {"status": "planned", "plan": {"xsignals": [{"op": "create", "name": "ETCH_SELFTEST_XSIG_3V3"}]}},
    "xsignals_apply": {"status": "applied", "replan_change_count": 0},
    "xsignals_replan": {"status": "noop"},
    "xsignals_delete": {"status": "applied", "replan_change_count": 0},
    "xsignals_delete_replan": {"status": "noop"},
    "fanout_plan": {"status": "ready"},
    "snippet_create_plan": {"status": "planned"},
    "snippet_create": {"status": "created", "snippet": SNIPPET, "source_sha256_after": OLD.upper()},
    "snippet_place_plan": {"status": "planned"},
    "snippet_place": {"status": "applied", "snippet_unchanged": True},
    "snippet_place_replan": {"status": "noop"},
}


class FakeRun:
    root = r"C:\canary\upgrade-check-x"

    def __init__(self, results=None, unchanged=("route-fanout",)):
        self.results, self.unchanged = {**RESULTS, **(results or {})}, unchanged
        self.hashes: dict[str, str] = {}
        self.jobs: list[tuple[str, str, dict, str | None, bool]] = []
        self.local = Path(tempfile.mkdtemp(prefix="fake-run-"))
        self.staged: list[tuple[str, int]] = []  # (host path, number of jobs submitted before the upload)

    def stage(self, source, relative):
        native = rf"{self.root}\{relative}"
        assert Path(source).is_file()
        self.staged.append((native, len(self.jobs)))
        return native

    def folder(self, name):
        return rf"{self.root}\{name}"

    def project(self, name):
        staged = {key: rf"{self.root}\{name}\NODEMCU_ESP12.{suffix}"
                  for key, suffix in (("project", "PrjPCB"), ("pcb", "PcbDoc"), ("sch", "SchDoc"))}
        self.hashes.update({path: OLD for path in staged.values()})
        return staged

    def remote_sha256(self, native):
        return OLD if any(f"\\{name}\\" in native for name in self.unchanged) else NEW

    def job(self, name, action, params, *, expect_error=None, write=False):
        self.jobs.append((name, action, params, expect_error, write))
        if expect_error:
            return {"status": "failed", "error": {"code": expect_error}}, "sha256:" + name
        return {"status": "succeeded", "result": self.results.get(name, {})}, "sha256:" + name


def _route(name):
    return next(route for route in fam.ROUTES if route.route == name)


def test_route_table_lists_each_189_write_action():
    rows = {row["action"]: row for row in fam.catalogue()}
    for action, route_id in COVERED.items():
        route = _route(route_id)
        assert action in route.actions and route.run is not None and not route.pending and not route.blocked
        assert route.family == rows[action]["family"] and rows[action]["mutating"]
        assert set(route.actions) <= set(rows), route


@pytest.mark.parametrize("route_id", sorted(set(COVERED.values())))
def test_every_job_of_the_case_validates_against_the_catalogue(route_id):
    schemas = etch_resources.read_json("generated/action-schemas.json")["params"]
    rows = {row["action"]: row for row in fam.catalogue()}
    run = FakeRun()
    cases = _route(route_id).run(run)
    assert cases and all(case["status"] == "passed" and case["evidence_sha256"] for case in cases.values())
    for name, action, params, _, write in run.jobs:
        assert action in _route(route_id).actions, (name, action)
        assert set(params) <= set(rows[action]["params"]), (name, sorted(set(params) - set(rows[action]["params"])))
        if action in schemas:
            jsonschema.validate(params, schemas[action])
        assert write == bool(rows[action]["mutating"]), name           # every write carries the self-test flag
        assert all(str(value).startswith(run.root) for key, value in params.items()
                   if key in ("path", "snippet", "snippet_dir")), name  # only targets inside the run's work dir


def test_xsignal_case_plans_applies_replans_and_deletes():
    run = FakeRun()
    _route("xsignals").run(run)
    names = [job[0] for job in run.jobs]
    assert names == ["xsignals_plan", "xsignals_apply", "xsignals_replan", "xsignals_delete", "xsignals_delete_replan"]
    delete = run.jobs[3][2]
    assert delete["expected_sha256"] == NEW and delete["xsignals"] == [{"name": "ETCH_SELFTEST_XSIG_3V3", "present": False}]


def test_xsignal_case_fails_without_a_create():
    with pytest.raises(RuntimeError, match="single-pin net shared by C1 and U1"):
        _route("xsignals").run(FakeRun({"xsignals_plan": {"status": "noop", "plan": {"xsignals": []}}}))


def test_fanout_case_expects_the_refusal_and_an_unchanged_board():
    run = FakeRun()
    _route("fanout").run(run)
    assert [(job[1], job[3]) for job in run.jobs] == [("pcb.routing.fanout.plan", None),
                                                      ("pcb.routing.fanout.apply", "FANOUT_APPLY_NO_COPPER")]
    with pytest.raises(RuntimeError, match="refused apply changed the board"):
        _route("fanout").run(FakeRun(unchanged=()))


def test_snippet_case_refuses_a_second_create_and_needs_a_noop_replan():
    run = FakeRun()
    _route("snippet").run(run)
    assert ("snippet_create_again", "design.snippet.create.apply") in [(job[0], job[1]) for job in run.jobs]
    assert next(job for job in run.jobs if job[0] == "snippet_create_again")[3] == "SNIPPET_EXISTS"
    assert next(job for job in run.jobs if job[0] == "snippet_place")[2]["snippet"] == SNIPPET
    with pytest.raises(RuntimeError, match="re-plan not noop"):
        _route("snippet").run(FakeRun({"snippet_place_replan": {"status": "planned"}}))
    with pytest.raises(RuntimeError, match="source changed"):
        _route("snippet").run(FakeRun({"snippet_create": {**RESULTS["snippet_create"], "source_sha256_after": NEW}}))


def test_snippet_case_creates_the_snippet_folder_before_the_first_snippet_job():
    """The plugin requires an existing snippet folder (SNIPPET_FOLDER_NOT_FOUND otherwise); the case must create it
    with the run's own upload path before design.snippet.create.plan, and the placeholder is no snippet (.txt)."""
    run = FakeRun()
    _route("snippet").run(run)
    folder = run.folder("route-snippet") + "\\snippets\\"
    before = [path for path, jobs in run.staged if path.startswith(folder) and jobs == 0]
    assert before, f"nothing staged into {folder} before the first job: {run.staged}"
    assert all(not path.lower().endswith((".schdoc", ".pcbdoc")) for path in before)
    assert next(job for job in run.jobs if job[0] == "snippet_create_plan")[2]["snippet_dir"] == folder.rstrip("\\")

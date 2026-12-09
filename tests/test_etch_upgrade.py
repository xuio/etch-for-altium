"""`etch upgrade check`: zero-config per-family self test on throwaway copies, per-family results, receipt,
selftest qualification records, the self-test flag on writes, and the optional extended canary."""
from __future__ import annotations

import json

import pytest

from etch_for_altium import etch_cli, etch_site, etch_upgrade, etch_upgrade_families as fam
from etch_for_altium.managed_bridge import ManagedBridge, ManagedBridgeError

BUILD = {"altium_version": "26.12.2.9", "modules_sha256": {"X2.EXE": "a" * 64, "PCB.DLL": "b" * 64}}


class FakeBridge:
    """Records every call; ``capabilities`` and ``/v1/altium-compat`` answer from the constructor."""

    def __init__(self, *, hidden=(), build=BUILD):
        self.calls: list[str] = []
        self.hidden, self.build = set(hidden), build

    def call(self, action, params):
        self.calls.append(action)
        if action == "altium.settings.get":
            assert params == {"engine_only": True}
            return {"engine_fingerprint": "sha256:" + "e" * 64,
                    "settings": [{"section": "advanced", "key": "PCB.Rules.RuleSets", "value": True}]}
        return {"status": "accepted"}

    def capabilities(self):
        return {"actions": [{"action": name, "maturity": "unavailable-altium-incompatible",
                             "altium_compat": {"state": "incompatible", "reasons": [{"why": "member-missing"}]}}
                            for name in self.hidden]}

    def altium_compat(self):
        if self.build is None:
            raise ManagedBridgeError(404, {"error": {"code": "NOT_FOUND"}})
        return dict(self.build, schema="org.etch.altium-probe")

    def upload_artifact(self, source, native, overwrite=False):
        return {}


def _stub_cases(monkeypatch, fail=None):
    """Every family case passes (or ``fail`` raises) without a host."""
    cases = []
    for case in fam.CASES:
        def run(_run, family=case.family):
            if family == fail:
                raise RuntimeError("boom")
            return {f"{family}_case": {"status": "passed", "evidence_sha256": "sha256:" + "0" * 64}}
        cases.append(fam.FamilyCase(case.family, case.label, case.actions, run))
    monkeypatch.setattr(fam, "CASES", tuple(cases))
    _stub_routes(monkeypatch)


def _stub_routes(monkeypatch, fail=None, pending=()):
    """Every route case passes (``fail`` raises, ``pending`` routes have no runner) without a host."""
    def runner(route):
        def run(_run):
            if route == fail:
                raise RuntimeError("route boom")
            return {f"{route}_route": {"status": "passed"}}
        return run
    monkeypatch.setattr(fam, "ROUTES", tuple(
        fam.RouteCase(r.route, r.family, r.label, r.actions, None if r.route in pending else runner(r.route), "not yet")
        for r in fam.ROUTES))


@pytest.fixture(autouse=True)
def record_file(tmp_path, monkeypatch):
    """Qualification records go to a temp file (the shared helper honours ETCH_QUALIFICATION_FILE)."""
    path = tmp_path / "records" / "altium-qualification.json"
    monkeypatch.setenv("ETCH_QUALIFICATION_FILE", str(path))
    return path


@pytest.fixture
def no_site_inputs(monkeypatch):
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    for variable in etch_upgrade.CANARY_INPUTS.values():
        monkeypatch.delenv(variable, raising=False)


def test_every_family_with_writes_has_a_case_or_a_not_self_testable_reason():
    catalogue = fam.families()
    with_writes = {family for family, entry in catalogue.items() if entry["writes"]}
    covered = {case.family for case in fam.CASES} | set(fam.NOT_SELF_TESTABLE)
    assert with_writes <= covered, sorted(with_writes - covered)
    assert not {case.family for case in fam.CASES} & set(fam.NOT_SELF_TESTABLE)
    assert {case.family for case in fam.CASES} <= set(catalogue)       # no invented taxonomy
    # far more than the 7 families the canary covered before
    assert len(with_writes & {case.family for case in fam.CASES}) >= 16


def test_every_case_action_is_a_catalogue_action_and_each_write_case_writes():
    catalogue = fam.families()
    actions = {action for entry in catalogue.values() for action in entry["actions"]}
    for case in fam.CASES:
        assert set(case.actions) <= actions, (case.family, sorted(set(case.actions) - actions))
        if catalogue[case.family]["writes"]:
            assert set(case.actions) & set(catalogue[case.family]["writes"]), case.family


def test_zero_config_run_reports_every_family_and_writes_a_selftest_record(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)
    bridge = FakeBridge()
    summary = etch_upgrade.check(bridge, tmp_path, lambda line: None)
    assert summary["status"] == "passed" and set(summary["families"]) == set(fam.families())
    statuses = {family: result["status"] for family, result in summary["families"].items()}
    assert statuses["draftsman"] == "skipped" and statuses["connectivity"] == "skipped"
    assert "no RE overlay" in summary["families"]["draftsman"]["reason"]
    assert statuses["pcb"] == statuses["vcs"] == "passed"
    assert summary["extended"]["status"] == "skipped" and "accepted" not in summary
    assert "system.upgrade_gate.accept_canary" not in bridge.calls
    document = json.loads(record_file.read_text())
    assert document["schema"] == "org.etch.altium-qualification" and document["version"] == 1
    [record] = document["records"]
    assert record["kind"] == "selftest" and record["families"] == summary["passed"]
    assert record["altium_version"] == "26.12.2.9" and record["modules_sha256"] == BUILD["modules_sha256"]
    assert "draftsman" not in record["families"] and "connectivity" not in record["families"]
    receipt = json.loads((tmp_path / "upgrade" / summary["run"] / "selftest-receipt.json").read_text())
    assert receipt["schema"] == "org.etch.upgrade-selftest-receipt" and receipt["families"] == summary["families"]
    assert record["evidence"]["sha256"] == summary["receipt"]["sha256"]


def test_a_failed_family_is_not_qualified_and_later_families_still_run(tmp_path, monkeypatch, no_site_inputs):
    _stub_cases(monkeypatch, fail="routing")
    summary = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None)
    assert summary["status"] == "failed" and summary["failed"] == ["routing"]
    assert summary["families"]["routing"]["reason"] == "RuntimeError: boom"
    assert summary["families"]["vcs"]["status"] == "passed"
    assert "routing" not in summary["record"]["families"]


def test_a_skipped_case_is_skipped_not_failed_and_not_qualified(tmp_path, monkeypatch, no_site_inputs):
    _stub_cases(monkeypatch)
    def skipped(_run):
        raise fam.CaseSkipped("multi-board writes are off on this host")
    monkeypatch.setattr(fam, "CASES", tuple(fam.FamilyCase(case.family, case.label, case.actions,
                                                            skipped if case.family == "harness-multiboard" else case.run)
                                            for case in fam.CASES))
    summary = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None)
    result = summary["families"]["harness-multiboard"]
    assert result["status"] == "skipped" and "writes are off" in result["reason"]
    assert "harness-multiboard" not in summary["record"]["families"] and summary["status"] == "passed"


def test_multiboard_case_skips_when_the_host_refuses_multiboard_writes():
    class Refusing:
        root = r"C:\Etch\run"
        def folder(self, name): return rf"{self.root}\{name}"
        def stage(self, source, relative): return rf"{self.root}\{relative}"
        def job(self, name, action, params, **_):
            raise RuntimeError(f"{action}: failed MULTIBOARD_WRITES_DISABLED Multi-board write actions are off")
    with pytest.raises(fam.CaseSkipped):
        fam._multiboard(Refusing())
    assert "harness-multiboard" not in fam.NOT_SELF_TESTABLE


def test_records_are_appended_never_dropped(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)
    etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None, families=["pcb"])
    etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None, families=["vcs"])
    records = json.loads(record_file.read_text())["records"]
    assert [record["families"] for record in records] == [["pcb"], ["vcs"]]


def test_an_incompatible_action_skips_its_family_before_anything_runs(tmp_path, monkeypatch, no_site_inputs):
    ran = []
    monkeypatch.setattr(fam, "CASES", tuple(fam.FamilyCase(case.family, case.label, case.actions,
                                                           lambda run, f=case.family: ran.append(f) or {f: {}})
                                            for case in fam.CASES))
    _stub_routes(monkeypatch)
    summary = etch_upgrade.check(FakeBridge(hidden={"pcb.grids.apply", "outjob.run"}), tmp_path, lambda line: None)
    # a hidden route action skips only that route, and so leaves its family unqualified
    assert summary["routes"]["outjob-run"] == {**summary["routes"]["outjob-run"], "status": "skipped",
                                               "reason": "api-incompatible: outjob.run"}
    assert summary["families"]["output"]["status"] == "skipped" and "output" not in summary["record"]["families"]
    assert summary["families"]["pcb"]["status"] == "skipped"
    assert summary["families"]["pcb"]["reason"] == "api-incompatible: pcb.grids.apply"
    assert "pcb" not in ran and "vcs" in ran and "pcb" not in summary["record"]["families"]


def test_no_record_without_the_altium_build(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)
    summary = etch_upgrade.check(FakeBridge(build=None), tmp_path, lambda line: None)
    assert summary["record"]["written"] is False and "too old for the compatibility check" in summary["record"]["reason"]
    assert not record_file.exists()


def test_family_filter_runs_only_that_family_and_rejects_unknown_names(tmp_path, monkeypatch, no_site_inputs):
    _stub_cases(monkeypatch)
    summary = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None, families=["routing"])
    assert list(summary["families"]) == ["routing"] and summary["extended"]["reason"] == "--family run"
    with pytest.raises(etch_upgrade.UnknownFamily) as caught:
        etch_upgrade.validate_families(["routing", "nope"])
    assert etch_cli._error_code(caught.value) == "UPGRADE_CHECK_UNKNOWN_FAMILY" and "nope" in str(caught.value)


def test_extended_canary_records_the_host_receipt_only_when_every_canary_case_passed(tmp_path, monkeypatch):
    env = {}
    for key, variable in etch_upgrade.CANARY_INPUTS.items():
        path = tmp_path / f"{key}.bin"
        path.write_bytes(b"x")
        env[variable] = str(path)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    legacy = list(etch_upgrade.CANARY_RECEIPT_CASES)
    monkeypatch.setattr(fam, "CASES", (fam.FamilyCase("system", "all", (), lambda run: {
        name: {"status": "passed"} for name in legacy if name not in ("pin_frame", "pose_matrix_18")}),))
    monkeypatch.setattr(etch_upgrade, "_pin_frame_case", lambda run: {"pin_frame": {"status": "passed"}})
    bridge = FakeBridge()
    summary = etch_upgrade.check(bridge, tmp_path / "state", lambda line: None, env=env,
                                 pose=lambda run: {"pose_matrix_18": {"status": "passed"}})
    assert summary["extended"]["status"] == "passed" and "system.upgrade_gate.accept_canary" in bridge.calls
    receipt = json.loads((tmp_path / "state" / "upgrade" / summary["run"] / "receipt-cases.json").read_text())
    assert receipt["schema"] == "org.etch.behavioral-canary-receipt" and sorted(receipt["cases"]) == sorted(legacy)


def test_writes_carry_the_self_test_flag_and_reads_do_not(tmp_path):
    submitted = []

    class Bridge(FakeBridge):
        def submit(self, action, params, **extra):
            submitted.append((action, extra))
            return {"id": action}

        def wait_job(self, job_id):
            return {"id": job_id, "status": "succeeded", "result": {}}

    run = etch_upgrade.Run(Bridge(), tmp_path, lambda line: None)
    run.job("read", "pcb.grids.inspect", {"path": "x"})
    run.job("write", "pcb.grids.apply", {"path": "x"}, write=True)
    assert submitted[0] == ("pcb.grids.inspect", {})
    assert submitted[1] == ("pcb.grids.apply", {"self_test": {"work_dir": run.root, "run": run.stamp}})
    assert run.root.startswith(etch_upgrade.CANARY_ROOT + "\\upgrade-check-")


def test_the_self_test_flag_is_part_of_the_job_request_body(monkeypatch):
    """The body (not a header) carries it, so the route signature over the body hash covers it."""
    bridge = ManagedBridge("http://127.0.0.1:1", "token")
    sent = []
    monkeypatch.setattr(ManagedBridge, "_request",
                        lambda self, method, path, payload=None, **kw: sent.append(payload) or {"id": "j"})
    bridge.submit("pcb.grids.apply", {"path": "p"}, self_test={"work_dir": "C:\\Etch\\canaries\\x", "run": "r"})
    bridge.submit("pcb.grids.inspect", {"path": "p"})
    assert sent[0] == {"action": "pcb.grids.apply", "params": {"path": "p"},
                       "self_test": {"work_dir": "C:\\Etch\\canaries\\x", "run": "r"}}
    assert sent[1] == {"action": "pcb.grids.inspect", "params": {"path": "p"}}


def test_contains_finds_values_anywhere():
    assert fam.contains({"a": [{"b": "x ETCH 1"}]}, "ETCH") and fam.contains({"grid": 127000}, 127000)
    assert not fam.contains({"grid": 127000.5}, 127000) and not fam.contains([True], 1)


def test_format_summary_lists_each_family():
    summary = {"families": {"pcb": {"status": "passed", "cases": ["grids_apply"]},
                            "draftsman": {"status": "not-self-testable", "reason": "overlay-only"}},
               "record": {"written": True, "families": ["pcb"]}, "receipt": {"receipt": "r.json"}}
    text = etch_upgrade.format_summary(summary)
    assert "passed" in text and "not-self-testable" in text and "every write route passed): pcb" in text


def test_a_plugin_without_the_flag_gets_the_write_without_it_once(tmp_path):
    submitted = []

    class Bridge(FakeBridge):
        def submit(self, action, params, **extra):
            submitted.append(extra)
            if extra:
                raise ManagedBridgeError(400, {"error": {"code": "UNKNOWN_FIELD", "message": "job request: unknown field self_test"}})
            return {"id": action}

        def wait_job(self, job_id):
            return {"id": job_id, "status": "succeeded", "result": {}}

    run = etch_upgrade.Run(Bridge(), tmp_path, lambda line: None)
    run.job("one", "pcb.grids.apply", {}, write=True)
    run.job("two", "pcb.grids.apply", {}, write=True)
    assert [bool(extra) for extra in submitted] == [True, False, False]


def test_other_submit_errors_are_not_retried_without_the_flag(tmp_path):
    class Bridge(FakeBridge):
        def submit(self, action, params, **extra):
            raise ManagedBridgeError(409, {"error": {"code": "ALTIUM_FAMILY_UNQUALIFIED", "message": "self_test"}})

    run = etch_upgrade.Run(Bridge(), tmp_path, lambda line: None)
    with pytest.raises(ManagedBridgeError):
        run.job("one", "pcb.grids.apply", {}, write=True)


def test_the_run_closes_only_its_own_altium_documents(tmp_path):
    bridge = FakeBridge()
    run = etch_upgrade.Run(bridge, tmp_path, lambda line: None)
    run.hashes = {rf"{run.root}\pcb\NODEMCU_ESP12.PcbDoc": "1", rf"{run.root}\import-export\a.dxf": "2",
                  r"C:\Users\me\Board.PcbDoc": "3"}
    closed = []
    bridge.call = lambda action, params: closed.append((action, params))
    etch_upgrade._close_work_dir(run)
    assert closed == [("workspace.close_documents", {"paths": [rf"{run.root}\pcb\NODEMCU_ESP12.PcbDoc"]})]


def test_an_incompatible_altium_build_stops_before_anything_is_staged(tmp_path, monkeypatch, no_site_inputs):
    _stub_cases(monkeypatch)

    class Bridge(FakeBridge):
        def altium_compat(self):
            return dict(BUILD, schema="org.etch.altium-probe",
                        host={"state": "incompatible", "reasons": [{"why": "type-missing", "name": "IPCB_ServerInterface"}]})

        def upload_artifact(self, source, native, overwrite=False):
            raise AssertionError("staged before the compatibility check")
    with pytest.raises(etch_upgrade.UpgradeAltiumIncompatible) as caught:
        etch_upgrade.check(Bridge(), tmp_path, lambda line: None)
    assert etch_cli._error_code(caught.value) == "UPGRADE_CHECK_ALTIUM_INCOMPATIBLE"
    assert "26.12.2.9" in str(caught.value) and "type-missing" in str(caught.value) and "nothing was staged" in str(caught.value)
    assert not (tmp_path / "upgrade").exists() or not any((tmp_path / "upgrade").iterdir())


def test_actions_the_probe_marks_incompatible_skip_their_family(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)

    class Bridge(FakeBridge):
        def altium_compat(self):
            return dict(BUILD, schema="org.etch.altium-probe", host={"state": "compatible", "reasons": []},
                        actions={"pcb.routing.constraints.apply": {"state": "incompatible", "reasons": [{"why": "member-missing"}]},
                                 "pcb.grids.apply": {"state": "compatible", "reasons": []}})
    summary = etch_upgrade.check(Bridge(), tmp_path, lambda line: None)
    assert summary["families"]["routing"] == {"status": "skipped", "reason": "api-incompatible: pcb.routing.constraints.apply",
                                              "incompatible": {"pcb.routing.constraints.apply": [{"why": "member-missing"}]}}
    assert summary["families"]["pcb"]["status"] == "passed" and "routing" not in summary["record"]["families"]


class ScriptedRun:
    """A Run that answers each job from ``answers`` (action -> job dict) and records the parameters it sent."""

    def __init__(self, answers, monkeypatch=None):
        self.answers, self.sent, self.hashes, self.stamp = answers, [], {}, "20261205-000000"
        self.disk = {}

    def project(self, family):
        paths = {key: rf"C:\Etch\canaries\upgrade-check-x\{family}\board.{key}" for key in ("pcb", "sch", "project")}
        for path in paths.values():
            self.hashes.setdefault(path, "h0")
            self.disk.setdefault(path, "h0")
        return paths

    def folder(self, family):
        return rf"C:\Etch\canaries\upgrade-check-x\{family}"

    def stage(self, source, relative):
        path = rf"C:\Etch\canaries\upgrade-check-x\{relative}"
        self.hashes.setdefault(path, "h0")
        self.disk.setdefault(path, "h0")
        return path

    def remote_sha256(self, path):
        return self.disk.get(path, "h1")

    def job(self, name, action, params, *, expect_error=None, write=False):
        self.sent.append((action, params))
        job = self.answers[action](params) if callable(self.answers[action]) else self.answers[action]
        if write and job.get("status") == "succeeded" and "expected_sha256" in params:
            self.disk[params.get("path", "")] = f"h-written-{len(self.sent)}"
        code = (job.get("error") or {}).get("code")
        if expect_error is not None and (job.get("status") == "succeeded" or code != expect_error):
            raise RuntimeError(f"{action}: expected {expect_error}, got {code}")
        if expect_error is None and job.get("status") != "succeeded":
            raise RuntimeError(f"{action}: {code}")
        return job, "sha256:" + "0" * 64


def _ok(result):
    return {"status": "succeeded", "result": result}


def test_live_case_parameters_match_the_plugin():
    """Case parameters proven against Altium 26.12.2.9: drill-pair inspect rows are camelCase, a duplicate rule rolls
    back with the RULE_EXISTS cause nested, set-sheet reads the style back itself, DXF units are Altium's names, and
    placement validation needs at least one designator."""
    rows = [{"startLayer": "Top Layer", "stopLayer": "Bottom Layer", "kind": "regular", "index": 0, "inverted": False,
             "substackIds": ["{S1}"]}]
    run = ScriptedRun({"pcb.drill_pairs.inspect": _ok({"pairs": rows}), "pcb.drill_pairs.apply": _ok({})})
    assert fam._pcb_construction(run)["drill_pairs_round_trip"]["pair_count"] == 1
    assert run.sent[1][1]["pairs"] == [{"start_layer": "Top Layer", "stop_layer": "Bottom Layer", "kind": "regular",
                                        "inverted": False, "substack_ids": ["{S1}"]}]

    rolled = {"status": "failed", "error": {"code": "PCB_RULES_APPLY_ROLLED_BACK", "details": {"code": "RULE_EXISTS"}}}
    first = iter([_ok({}), rolled])
    run = ScriptedRun({"pcb.routing.constraints.apply": lambda params: next(first)})
    assert "routing_constraint_apply" in fam._routing(run)
    other = iter([_ok({}), {"status": "failed", "error": {"code": "PCB_RULES_APPLY_ROLLED_BACK", "details": {"code": "X"}}}])
    with pytest.raises(RuntimeError, match="another reason"):
        fam._routing(ScriptedRun({"pcb.routing.constraints.apply": lambda params: next(other)}))

    sheet_ok = _ok({"sheet": {"sheet_style": "eSheetA3"}})
    made = {"schematic.document.set-sheet": sheet_ok, "schematic.library.make": _ok({"status": "created"}),
            "schematic.parts_update.plan": _ok({"plan": {"operations": [{"changes": {"parameters": {}}}]}})}
    run = ScriptedRun(made)
    assert {"sheet_style_apply", "parts_update_plan"} <= set(fam._schematic(run))
    assert run.sent[1][1]["output_path"].endswith(".SchLib") and run.sent[2][1]["library_path"] == run.sent[1][1]["output_path"]
    drift = dict(made, **{"schematic.parts_update.plan": _ok({"plan": {"operations": [{"changes": {"symbol": {}}}]}})})
    with pytest.raises(RuntimeError, match="planned updates"):
        fam._schematic(ScriptedRun(drift))
    with pytest.raises(RuntimeError, match="'eSheetA4'"):
        fam._schematic(ScriptedRun({"schematic.document.set-sheet": _ok({"sheet": {"sheet_style": "eSheetA4"}})}))

    run = ScriptedRun({"pcb.import": _ok({})})
    fam._import_export(run)
    assert run.sent[0][1]["units"] == "Millimeter" and set(run.sent[0][1]["layer_map"]) == {"OUTLINE", "MARKING"}
    run = ScriptedRun({"pcb.components.validate_placement": _ok({})})
    fam._pcb_state(run)
    assert run.sent[0][1]["designators"] == ["U1"]


def test_activebom_create_leases_the_bomdoc_it_opens():
    """outjob.activebom.create opens its new BomDoc; without a lease, lifecycle reconciliation counted it as an
    unexpected document and failed the job (DOCUMENT_LIFECYCLE_RECONCILIATION_FAILED, UNEXPECTED_DOCUMENT_OPENED)."""
    from pathlib import Path
    source = (Path(__file__).parents[1] / "native/managed-plugin/src/Etch.Plugin/OutJobActions.cs").read_text()
    body = source[source.index("internal static object CreateActiveBom("):]
    body = body[:body.index("\n    internal static object ", 10)]
    assert body.index("AutomationModule.LeaseDocumentPaths([target]);") < body.index("IClientHelper.OpenNewDocument(")


def test_every_native_write_route_has_its_own_route_case():
    """A1: one smoke case no longer qualifies a whole family; each distinct native write route has a route case."""
    catalogue = fam.families()
    actions = {action for entry in catalogue.values() for action in entry["actions"]}
    routes = {route.route: route for route in fam.ROUTES}
    assert len(routes) == len(fam.ROUTES)                                 # unique receipt keys
    assert {"outjob-run", "board-step", "eco", "schematic-apply", "library-apply", "design-pcb-apply",
            "routing-topology", "rules-import", "draftsman", "harness"} <= set(routes)
    for route in fam.ROUTES:
        assert route.family in catalogue and set(route.actions) <= actions, route
        assert (route.run is None) == bool(route.pending), route         # no runner -> a stated reason
    assert routes["outjob-run"].family == "output" and routes["board-step"].family == "import-export"
    assert "pcb.eco_from_schematic" in routes["eco"].actions and "pcb.mcad.export_step" in routes["board-step"].actions


def test_a_family_passes_only_when_every_route_passed(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)
    _stub_routes(monkeypatch, fail="board-step", pending=("eco",))
    summary = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None)
    families = summary["families"]
    assert families["import-export"]["status"] == "failed" and "route board-step: RuntimeError: route boom" in families["import-export"]["reason"]
    assert families["pcb"]["status"] == "skipped" and "route eco: no self test for this route yet" in families["pcb"]["reason"]
    assert families["pcb"]["routes"] == ["eco", "rules-import"]
    assert families["output"]["status"] == "passed" and families["vcs"]["status"] == "passed"
    assert {"pcb", "import-export"}.isdisjoint(summary["record"]["families"]) and "output" in summary["record"]["families"]
    assert summary["routes"]["rules-import"]["status"] == "passed" and summary["routes"]["eco"]["status"] == "skipped"
    receipt = json.loads((tmp_path / "upgrade" / summary["run"] / "selftest-receipt.json").read_text())
    assert receipt["qualification_basis"] == "routes" and receipt["routes"] == summary["routes"]
    [record] = json.loads(record_file.read_text())["records"]
    assert record["evidence"]["basis"] == "routes"


def test_a_failed_smoke_case_runs_no_route(tmp_path, monkeypatch, no_site_inputs):
    _stub_cases(monkeypatch, fail="routing")
    summary = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None)
    assert summary["families"]["routing"]["status"] == "failed" and "routing-topology" not in summary["routes"]


def test_route_cases_skip_without_their_site_inputs(monkeypatch):
    for variable in etch_upgrade.ROUTE_INPUTS.values():
        monkeypatch.delenv(variable, raising=False)
    monkeypatch.setattr(etch_site, "config_data", lambda env=None: {})
    monkeypatch.setattr(etch_site, "site_defaults", lambda env=None: {})
    with pytest.raises(fam.CaseSkipped, match="ETCH_CANARY_RULES"):
        fam._route_input("rules")


def test_route_case_parameters():
    """Route runners send the parameters the plugin takes (offline; the release run proves them on Altium)."""
    # live 26.12 shapes: apply reports {"changes": [{"id", "op", "ownership_index"}]}; inspect lists routes by index
    tracks = iter([_ok({"routes": [{"stable_id": "g1:293c", "ownership_index": 1066269091}]}), _ok({"routes": []})])
    run = ScriptedRun({"pcb.routing.topology.apply": _ok({"changes": [{"id": fam.ROUTE_TRACK, "op": "create", "ownership_index": 1066269091}]}),
                       "pcb.routing.topology.inspect": lambda params: next(tracks)})
    assert "routing_topology_round_trip" in fam._route_topology(run)
    create, delete = [params for action, params in run.sent if action == "pcb.routing.topology.apply"]
    assert create["routes"][0]["family"] == "track" and create["managed_prefix"] == delete["managed_prefix"] == "ETCHST"
    assert delete["routes"] == [] and create["reconnect"] == []


class _RootBridge(FakeBridge):
    def __init__(self, status, code, instance="inst2"):
        super().__init__()
        self.instance_id, self.status, self.code, self.probed = instance, status, code, []

    def _request_bytes(self, path):
        self.probed.append(path)
        raise ManagedBridgeError(self.status, {"error": {"code": self.code}})


def test_a_named_instance_without_its_canary_root_stops_before_staging(tmp_path, monkeypatch, no_site_inputs):
    """Item: a named instance stages under C:\\Etch\\canaries\\instances\\<id>; when its allowedRoots miss that folder
    the run stops with one clear error instead of one PATH_NOT_ALLOWED failure per family."""
    _stub_cases(monkeypatch)
    bridge = _RootBridge(403, "PATH_NOT_ALLOWED")
    with pytest.raises(etch_upgrade.UpgradeCanaryRootNotAllowed) as caught:
        etch_upgrade.check(bridge, tmp_path, lambda line: None)
    assert r"etch --instance inst2 setup --add-root C:\Etch\canaries\instances\inst2" in str(caught.value)
    assert len(bridge.probed) == 1 and "instances%5Cinst2%5Cupgrade-check-" in bridge.probed[0]
    assert etch_upgrade.canary_root("default") == r"C:\Etch\canaries"
    # allowed (404 for the absent probe file): the run goes on
    summary = etch_upgrade.check(_RootBridge(404, "ARTIFACT_NOT_FOUND"), tmp_path, lambda line: None)
    assert summary["status"] == "passed"


def test_the_listener_script_allows_a_named_instance_canary_root():
    from pathlib import Path
    script = (Path(__file__).parents[1] / "windows/configure-managed-http-listener.ps1").read_text()
    assert '$canaryRoot="C:\\Etch\\canaries\\instances\\$instanceId"' in script
    assert "$AllowedRoots=@($AllowedRoots)+$canaryRoot" in script


def test_round_two_route_runners_send_the_plugin_shapes():
    """eco (plan_now, exemption), schematic/harness (create, readback, delete), library (one-track footprint)."""
    run = ScriptedRun({"pcb.eco.plan": _ok({"status": "planned", "selected_operation_count": 0})})
    def eco_apply(params):
        run.disk[params["pcb_path"]] = "h-eco"          # the ECO rewrites the board
        return _ok({"status": "converged"})
    run.answers["pcb.eco_from_schematic"] = eco_apply
    assert "eco_apply" in fam._route_eco(run)
    eco = run.sent[0][1]
    assert eco["plan_now"] is True and "approval_path" not in eco and eco["pcb_path"].endswith(".pcb")
    labels = iter([_ok({"primitives": [{"text": fam.ROUTE_LABEL}]}), _ok({"primitives": []})])
    run = ScriptedRun({"schematic.apply": _ok({}), "schematic.inspect": lambda params: next(labels)})
    assert "schematic_apply_round_trip" in fam._route_schematic_apply(run)
    create, delete = [params for action, params in run.sent if action == "schematic.apply"]
    assert create["operations"][0]["kind"] == "net-label" and delete["allow_delete"] is True
    assert delete["operations"] == [{"action": "delete", "stable_id": fam.ROUTE_LABEL, "kind": "net-label"}]
    stuck = iter([_ok({"x": fam.ROUTE_LABEL}), _ok({"x": fam.ROUTE_LABEL})])
    with pytest.raises(RuntimeError, match="still read back"):
        fam._route_schematic_apply(ScriptedRun({"schematic.apply": _ok({}), "schematic.inspect": lambda params: next(stuck)}))
    footprints = iter([_ok({"components": [fam.ROUTE_FOOTPRINT]}), _ok({"components": []})])
    run = ScriptedRun({"library.apply": _ok({}), "library.inspect": lambda params: next(footprints)})
    assert "library_apply_round_trip" in fam._route_library_apply(run)
    assert run.sent[-2][1]["operations"] == [{"action": "delete", "name": fam.ROUTE_FOOTPRINT}]


class OverlayBridge(FakeBridge):
    """The worker reports the private RE overlay present."""

    def call(self, action, params):
        if action == "system.native_bindings.status":
            self.calls.append(action)
            return {"result": {"re_overlay": {"present": True, "version": "1.0.0"}}}
        return super().call(action, params)


def test_draftsman_is_self_tested_only_when_the_overlay_is_present(tmp_path, monkeypatch, no_site_inputs, record_file):
    _stub_cases(monkeypatch)
    absent = etch_upgrade.check(FakeBridge(), tmp_path, lambda line: None, families=["draftsman"])
    assert absent["families"]["draftsman"]["status"] == "skipped" and "draftsman" not in absent["routes"]
    present = etch_upgrade.check(OverlayBridge(), tmp_path, lambda line: None, families=["draftsman"])
    assert present["families"]["draftsman"]["status"] == "passed"
    assert present["routes"]["draftsman"]["status"] == "passed"


def _drawing_answers(exported=None):
    plans = iter([_ok({"operations": [{"op": "create_document"}], "plan_hash": "p1"}), _ok({"operations": []})])
    return {"design.draftsman.drawing.plan": lambda params: next(plans),
            "design.draftsman.drawing.apply": _ok({"status": "converged", "second_plan_empty": True}),
            "workspace.open_project": _ok({}), "workspace.close_project": _ok({}),
            "design.draftsman.drawing.export": exported or _ok({"status": "exported", "pdf_bytes": 2048})}


def test_the_draftsman_route_applies_a_board_view_and_exports_a_pdf():
    run = ScriptedRun(_drawing_answers())
    found = fam._route_draftsman(run)
    assert set(found) == {"draftsman_drawing_apply", "draftsman_drawing_export"}
    actions = [action for action, _ in run.sent]
    assert actions == ["design.draftsman.drawing.plan", "design.draftsman.drawing.apply", "design.draftsman.drawing.plan",
                       "workspace.open_project", "design.draftsman.drawing.export", "workspace.close_project"]
    apply = run.sent[1][1]
    assert apply["expected_plan_hash"] == "p1" and apply["path"].endswith(r"route-draftsman\NODEMCU_ESP12.PcbDwf")
    assert apply["desired"]["pages"][0]["items"][0]["kind"] == "assembly-view"
    assert "approval_path" not in apply            # candidate target: no approval


def test_the_draftsman_route_closes_the_project_when_the_export_fails():
    run = ScriptedRun(_drawing_answers({"status": "failed", "error": {"code": "DRAFTSMAN_PDF_NOT_WRITTEN"}}))
    with pytest.raises(RuntimeError):
        fam._route_draftsman(run)
    assert run.sent[-1][0] == "workspace.close_project"


def test_the_snippet_route_creates_its_snippet_folder_before_create_plan():
    """Live SELFTEST-LIVE 2026-12-09: the plugin answers SNIPPET_FOLDER_NOT_FOUND for a folder that does not exist."""
    class FolderRun(ScriptedRun):
        def make_folder(self, relative):
            self.sent.append(("make_folder", relative))
            return rf"C:\Etch\canaries\upgrade-check-x\{relative}"
    places = iter([_ok({"status": "planned"}), _ok({"status": "noop"})])
    run = FolderRun({"design.snippet.create.plan": _ok({}),
                     "design.snippet.create.apply": lambda params: (
                         _ok({"status": "created", "snippet": "s.SchDoc", "source_sha256_after": "h0"})
                         if not any(a == "design.snippet.create.apply" for a, _ in run.sent[:-1])
                         else {"status": "failed", "error": {"code": "SNIPPET_EXISTS"}}),
                     "design.snippet.place.plan": lambda params: next(places),
                     "design.snippet.place.apply": _ok({"status": "applied", "snippet_unchanged": True})})
    fam._route_snippet(run)
    assert run.sent[0] == ("make_folder", r"route-snippet\snippets")
    assert run.sent[1][1]["snippet_dir"] == r"C:\Etch\canaries\upgrade-check-x\route-snippet\snippets"


def test_make_folder_stages_a_marker_inside_the_folder(tmp_path):
    staged = []

    class Bridge(FakeBridge):
        def upload_artifact(self, source, native, overwrite=False):
            staged.append(native)
            return {}
    run = etch_upgrade.Run(Bridge(), tmp_path, lambda line: None)
    folder = run.make_folder(r"route-snippet\snippets")
    assert folder == rf"{run.root}\route-snippet\snippets"
    assert staged == [rf"{folder}\{etch_upgrade.FOLDER_MARKER}"]


def _outjob_answers():
    """outjob.outputs.apply answers: the first call creates the OutJob, a repeat (with expected_sha256) is a no-op."""
    def apply(params):
        status = "unchanged" if "expected_sha256" in params else "applied"
        return _ok({"status": status, "applied": {"outjob_sha256": "oj1"}})
    return apply


def test_outjob_routes_make_their_own_outjob(monkeypatch):
    """outjob-run and board-step need no site OutJob: the self test creates one with outjob.outputs.apply, proves the
    second apply is a no-op, then runs it."""
    files = [{"path": rf"C:\x\{name}", "sha256": "s"} for name in ("board.GTL", "board.DRL", "Pick Place for board.csv")]
    run = ScriptedRun({"outjob.outputs.apply": _outjob_answers(), "outjob.run": _ok({"files": files})})
    monkeypatch.setattr(run, "remote_sha256", lambda path: "oj1")
    cases = fam._route_outjob_run(run)
    assert sorted(cases) == ["outjob_run_assembly", "outjob_run_fabrication"]
    applies = [params for action, params in run.sent if action == "outjob.outputs.apply"]
    assert [params.get("expected_sha256") for params in applies] == [None, "oj1"]
    assert {(row["kind"], row["container"]) for row in applies[0]["outputs"]} == {
        ("gerber", "Fabrication"), ("nc-drill", "Fabrication"), ("pick-place", "AssemblyData")}
    assert all(params["path"].startswith(r"C:\Etch\canaries\upgrade-check-x" + "\\") for params in applies)
    assert [params["output_medium"] for action, params in run.sent if action == "outjob.run"] == ["Fabrication", "AssemblyData"]


def test_outjob_route_fails_when_the_second_apply_writes(monkeypatch):
    run = ScriptedRun({"outjob.outputs.apply": _ok({"status": "applied", "applied": {"outjob_sha256": "oj1"}})})
    monkeypatch.setattr(run, "remote_sha256", lambda path: "oj1")
    with pytest.raises(RuntimeError, match="second apply was not a no-op"):
        fam._route_outjob_run(run)


def test_rules_import_route_exports_the_board_rules_without_a_site_file(monkeypatch):
    monkeypatch.setattr(fam, "_route_input", lambda key: (_ for _ in ()).throw(fam.CaseSkipped("route input missing")))
    run = ScriptedRun({"pcb.rules.export": _ok({"rules_file_sha256": "r1", "rule_names": ["Clearance", "Width"]}),
                       "pcb.rules.import": _ok({"rules_after": {"names": ["Width", "Clearance"]}})})
    assert list(fam._route_rules_import(run)) == ["rules_import"]
    (export_action, export), (import_action, imported) = run.sent
    assert (export_action, import_action) == ("pcb.rules.export", "pcb.rules.import")
    assert export["rules_file"].endswith(r"route-rules-import\exported.RUL") and imported["rules_file"] == export["rules_file"]
    assert imported["expected_rules_file_sha256"] == "r1" and imported["mode"] == "add-replace"


def test_rules_import_route_skips_when_no_rules_file_can_be_made(monkeypatch):
    monkeypatch.setattr(fam, "_route_input", lambda key: (_ for _ in ()).throw(fam.CaseSkipped("route input missing")))
    run = ScriptedRun({"pcb.rules.export": {"status": "failed", "error": {"code": "RULES_EXPORT_REJECTED"}}})
    def job(name, action, params, **_):
        raise RuntimeError(f"{action}: failed RULES_EXPORT_REJECTED")
    monkeypatch.setattr(run, "job", job)
    with pytest.raises(fam.CaseSkipped, match="export failed"):
        fam._route_rules_import(run)


def test_rules_import_route_fails_when_reimport_changes_the_rule_names(monkeypatch):
    monkeypatch.setattr(fam, "_route_input", lambda key: (_ for _ in ()).throw(fam.CaseSkipped("route input missing")))
    run = ScriptedRun({"pcb.rules.export": _ok({"rules_file_sha256": "r1", "rule_names": ["Clearance"]}),
                       "pcb.rules.import": _ok({"rules_after": {"names": ["Clearance", "Extra"]}})})
    with pytest.raises(RuntimeError, match="rule names changed"):
        fam._route_rules_import(run)


class _SystemRun:
    """Scripted host for the multiboard-system route case: records every job, answers plan/apply from a script."""
    root = r"C:\Etch\run"

    def __init__(self, plans, apply=None, refuse=False):
        self.plans, self.apply, self.refuse, self.sent = list(plans), apply, refuse, []

    def folder(self, name): return rf"{self.root}\{name}"
    def stage(self, source, relative): return rf"{self.root}\{relative}"

    def job(self, name, action, params, **_):
        self.sent.append((action, params))
        if self.refuse and action == "multiboard.project.create":
            raise RuntimeError(f"{action}: failed MULTIBOARD_WRITES_DISABLED Multi-board write actions are off")
        if action == "multiboard.system.plan":
            return {"result": self.plans.pop(0)}, "sha256:" + "0" * 64
        if action == "multiboard.system.apply":
            return {"result": self.apply}, "sha256:" + "1" * 64
        return {"result": {"members": []}}, "sha256:" + "2" * 64


def test_multiboard_system_route_binds_modules_and_replans_empty():
    first = {"change_count": 2, "conflicts": [], "sha256": "abc", "plan_hash": "p1"}
    run = _SystemRun([first, {"change_count": 0, "conflicts": []}], {"status": "applied", "created_modules": ["M2", "M1"]})
    assert fam._route_multiboard_system(run)["multiboard_system"]["modules"] == 2
    actions = [action for action, _ in run.sent]
    assert actions == ["multiboard.project.create", "multiboard.system.plan", "multiboard.system.apply", "multiboard.system.plan"]
    apply = run.sent[2][1]
    assert apply["expected_sha256"] == "abc" and apply["expected_plan_hash"] == "p1"
    assert [m["child_project"] for m in apply["modules"]] == [rf"{run.root}\route-multiboard-system\BOARD_A\BOARD_A.PrjPcb",
                                                             rf"{run.root}\route-multiboard-system\BOARD_B\BOARD_B.PrjPcb"]


def test_multiboard_system_route_fails_when_the_applied_system_does_not_replan_empty():
    run = _SystemRun([{"change_count": 2, "conflicts": [], "sha256": "abc", "plan_hash": "p1"}, {"change_count": 1}],
                     {"status": "applied", "created_modules": ["M1", "M2"]})
    with pytest.raises(RuntimeError, match="re-plan empty"):
        fam._route_multiboard_system(run)


def test_multiboard_system_route_refuses_a_plan_with_conflicts_before_apply():
    run = _SystemRun([{"change_count": 2, "conflicts": [{"code": "MULTIBOARD_SYSTEM_MODULE_CONFLICT"}], "sha256": "a", "plan_hash": "p"}])
    with pytest.raises(RuntimeError, match="no conflict"):
        fam._route_multiboard_system(run)
    assert "multiboard.system.apply" not in [action for action, _ in run.sent]


def test_multiboard_system_route_skips_when_multiboard_writes_are_off():
    run = _SystemRun([], refuse=True)
    with pytest.raises(fam.CaseSkipped, match="writes are off"):
        fam._route_multiboard_system(run)
    assert [action for action, _ in run.sent] == ["multiboard.project.create"]

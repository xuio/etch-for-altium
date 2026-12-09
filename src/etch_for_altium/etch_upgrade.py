"""`etch upgrade check`: the self test that qualifies a new Altium build, family by family.

Zero-config: it copies the bundled public fixtures to a throwaway work dir on the host
(``C:\\Etch\\canaries\\upgrade-check-<stamp>``, one sub-folder per family) and never touches user
documents. Every catalogue family with writes has a case (etch_upgrade_families.CASES) that runs real etch
actions through the plugin and verifies the result, or a ``not-self-testable`` reason. Per family the result
is ``passed | failed(reason) | skipped(reason) | not-self-testable``; the receipt
(``org.etch.upgrade-selftest-receipt``) and every job record are saved under ``<state>/upgrade/<stamp>/``, and
the passed families get a ``selftest`` qualification record (``etch_compat.qualification_path()``).
Writes carry the self-test flag (job-request field ``self_test``), which the plugin honours only inside the
work dir. With the four site inputs configured, a full run also runs the extended canary (pin frame, pose
matrix) and hands the behavioral-canary receipt to ``system.upgrade_gate.accept_canary`` as before.
``evidence_sha256`` of a case is the SHA-256 of its saved job record.

The fixtures (FIXTURES) ship in the wheel as package data and resolve through ``etch_resources``, so an
installed etch runs the same check as a source checkout. Neither form builds or deploys anything: the check
always confirms the etch plugin already loaded on the host.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import time
from datetime import datetime
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from . import etch_resources, etch_site
from .managed_bridge import ManagedBridge, ManagedBridgeError

#: Canary fixtures, tool-root-relative names of etch_resources.SHIPPED files (package data when installed).
NODEMCU = "fixtures/open-source/nodemcu-devkit"
NODEMCU_FILES = ("NODEMCU_ESP12.PrjPCB", "NODEMCU_ESP12.PcbDoc", "NODEMCU_ESP12.SchDoc")
RENDER_PCBLIB = "native/managed-plugin/fixtures/provider-pad-mask-seeds.PcbLib"
POSE_MATRIX = "fixtures/model-transform-calibration-matrix.json"
DXF = "fixtures/dxf/native-import-mm.dxf"
FIXTURES = (*(f"{NODEMCU}/{name}" for name in NODEMCU_FILES), RENDER_PCBLIB, DXF, POSE_MATRIX)
PIN_FRAME_PART = "U-SN74AXC4T774"
CANARY_ROOT = r"C:\Etch\canaries"

Log = Callable[[str], None]


def fixture(relative: str) -> Path:
    """A canary fixture: from the installed package, else from the source checkout (FileNotFoundError if neither)."""
    return etch_resources.path(relative)


def _nodemcu(name: str) -> Path:
    return fixture(f"{NODEMCU}/{name}")


def describe_mode() -> dict[str, str]:
    """Where the fixtures come from and which plugin the check confirms (printed at the start of a run)."""
    from . import __version__
    checkout = etch_resources.source_checkout()
    if checkout is None:
        return {"mode": "installed", "fixtures": f"installed etch {__version__} package",
                "plugin": ("the etch plugin Altium has loaded, the installed release unless a dev build replaced it "
                           "(`etch doctor` shows which; nothing is built or deployed)")}
    plugin = ("the etch plugin loaded on the host (nothing is built or deployed; "
              "`etch dev install` first to confirm a fresh build)")
    return {"mode": "source", "fixtures": f"source checkout {checkout}", "plugin": plugin}


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def canary_root(instance: str | None) -> str:
    """Where `etch upgrade check` stages its throwaway work dirs on the host for this plugin instance (the plugin
    accepts self-test writes only below it: AltiumCompatCore.SelfTestWorkDir)."""
    return CANARY_ROOT if instance in (None, "default") else rf"{CANARY_ROOT}\instances\{instance}"


class UpgradeCanaryRootNotAllowed(ValueError):
    """The instance's allowedRoots do not cover its canary root, so every staged copy would be refused with
    PATH_NOT_ALLOWED (one failure per family). Stop before staging and say how to allow it."""
    code = "UPGRADE_CANARY_ROOT_NOT_ALLOWED"
    hint = "allow the canary root on the host: `etch [--instance ID] setup --add-root <canary root>`"


def canary_root_preflight(run: "Run") -> None:
    """Read-only probe of the run's work dir (artifact GET: 404 = allowed, 403 PATH_NOT_ALLOWED = outside every
    allowed root); raises UpgradeCanaryRootNotAllowed before anything is staged."""
    if getattr(run.bridge, "_request_bytes", None) is None:
        return
    try:
        run.remote_sha256(rf"{run.root}\.etch-root-probe")
    except ManagedBridgeError as exc:
        error = (exc.payload.get("error") if isinstance(exc.payload, dict) else None) or {}
        if exc.status == 403 and error.get("code") == "PATH_NOT_ALLOWED":
            root = canary_root(run.instance)
            option = "" if run.instance == "default" else f" --instance {run.instance}"
            raise UpgradeCanaryRootNotAllowed(
                f"`etch upgrade check`: the plugin's allowedRoots do not include {root}, where the self test stages its "
                f"throwaway copies; nothing was staged. Allow it on the host: `etch{option} setup --add-root {root}`") from None
    except RuntimeError:
        return                                      # an unexpected hash match is no refusal


#: Marker file :meth:`Run.make_folder` stages to create a host folder.
FOLDER_MARKER = "etch-upgrade-folder.txt"


class Run:
    """One canary run: staged candidates on the host, job records on the client."""

    def __init__(self, bridge: ManagedBridge, state_dir: Path, log: Log):
        self.bridge, self.log = bridge, log
        self.stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        self.instance = getattr(bridge, "instance_id", None) or "default"
        self.root = rf"{canary_root(self.instance)}\upgrade-check-{self.stamp}"
        self.local = state_dir / "upgrade" / self.stamp
        self.local.mkdir(parents=True, exist_ok=True)
        self.hashes: dict[str, str] = {}
        self.self_test_supported = True

    def stage(self, source: Path, relative: str) -> str:
        native = rf"{self.root}\{relative}"
        self.bridge.upload_artifact(source, native, overwrite=True)
        self.hashes[native] = _sha256(source)
        return native

    def folder(self, name: str) -> str:
        """The host folder of one family case (inside the throwaway work dir)."""
        return rf"{self.root}\{name}"

    def make_folder(self, relative: str) -> str:
        """Create the host folder ``<root>\\<relative>`` (with its parents) and return its path. The artifact channel
        only writes files, so a small marker text file goes in; actions that list a folder by document kind ignore it."""
        marker = self.local / FOLDER_MARKER
        marker.write_text("etch upgrade check work folder\n", encoding="utf-8")
        self.stage(marker, rf"{relative}\{FOLDER_MARKER}")
        return rf"{self.root}\{relative}"

    def project(self, name: str) -> dict[str, str]:
        """Fresh throwaway copies of the bundled NodeMCU project under ``<root>\\<name>``."""
        staged = {key: self.stage(_nodemcu(f"NODEMCU_ESP12.{suffix}"), rf"{name}\NODEMCU_ESP12.{suffix}")
                  for key, suffix in (("project", "PrjPCB"), ("pcb", "PcbDoc"), ("sch", "SchDoc"))}
        return staged

    def remote_sha256(self, native: str) -> str | None:
        """SHA-256 of a host file (None when absent), without downloading it."""
        from .etch_daily import _PROBE_SHA
        from urllib.parse import urlencode
        try:
            self.bridge._request_bytes("/v1/artifacts/content?" + urlencode({"path": native, "sha256": _PROBE_SHA}))
        except ManagedBridgeError as exc:
            error = (exc.payload.get("error") if isinstance(exc.payload, dict) else None) or {}
            if exc.status == 404:
                return None
            details = error.get("details") if isinstance(error.get("details"), dict) else {}
            if exc.status == 409 and details.get("actual"):
                return str(details["actual"]).lower()
            raise
        raise RuntimeError(f"host hash probe for {native} unexpectedly matched")

    def job(self, name: str, action: str, params: dict, *, expect_error: str | None = None,
            write: bool = False) -> tuple[dict, str]:
        """Run one job; save its record; return (job, evidence_sha256). ``write`` sends the self-test flag
        (SELF_TEST_FIELD naming this run's work dir): the plugin lets the write through while the family is
        still unqualified, and only when every target path is inside that work dir."""
        submitted = None
        if write and self.self_test_supported:
            try:
                submitted = self.bridge.submit(action, params, self_test={"work_dir": self.root, "run": self.stamp})
            except ManagedBridgeError as error:
                # A plugin without the per-family gate rejects the unknown field; it does not block writes
                # either, so the flag is dropped (dropping it can only narrow what the plugin allows).
                payload = error.payload.get("error") if isinstance(error.payload, dict) else None
                if error.status != 400 or not isinstance(payload, dict) or payload.get("code") != "UNKNOWN_FIELD" \
                        or SELF_TEST_FIELD not in str(payload.get("message") or payload.get("details") or ""):
                    raise
                self.self_test_supported = False
                self.log("note: this etch plugin predates the self-test flag; writes run without it")
        if submitted is None:
            submitted = self.bridge.submit(action, params)
        job = self.bridge.wait_job(submitted["id"])
        record = self.local / f"{name}.job.json"
        record.write_text(json.dumps(job, indent=2, sort_keys=True, default=str), encoding="utf-8")
        code = (job.get("error") or {}).get("code")
        if expect_error is not None:
            if job.get("status") == "succeeded" or code != expect_error:
                raise RuntimeError(f"{action}: expected {expect_error}, got {job.get('status')} {code}")
        elif job.get("status") != "succeeded":
            raise RuntimeError(f"{action}: {job.get('status')} {code} {(job.get('error') or {}).get('message', '')}".strip())
        return job, "sha256:" + _sha256(record)

    def artifact(self, job: dict, name: str) -> dict:
        """Download a job's JSON inspection artifact (result.artifact) and parse it."""
        reference = (job.get("result") or {}).get("artifact") or {}
        destination = self.local / f"{name}.artifact.json"
        self.bridge.download_artifact(reference["path"], reference["sha256"], destination)
        return json.loads(destination.read_text(encoding="utf-8"))


def _policy_cases(run: Run) -> dict[str, dict]:
    _, evidence = run.job("interactive_process_policy", "system.process_policy.inspect",
                          {"probe_process": "PCB:ManualRoute"}, expect_error="INTERACTIVE_PROCESS_EXCLUDED")
    cases = {"interactive_process_policy": {"status": "passed", "expected_error": "INTERACTIVE_PROCESS_EXCLUDED", "evidence_sha256": evidence}}
    _, evidence = run.job("reserved_keys", "system.process_policy.inspect",
                          {"probe_storage_key": "FB?"}, expect_error="NATIVE_STORAGE_KEY_INVALID")
    cases["reserved_keys"] = {"status": "passed", "expected_error": "NATIVE_STORAGE_KEY_INVALID", "evidence_sha256": evidence}
    return cases


def _pin_frame_case(run: Run) -> dict[str, dict]:
    """Extended canary (site SchLib): a pin frame of PIN_FRAME_PART on a copy of the NodeMCU sheet."""
    library = run.stage(canary_input("schlib"), r"pin-frame\etch-canary.SchLib")
    sheet = run.stage(_nodemcu("NODEMCU_ESP12.SchDoc"), r"pin-frame\NODEMCU_ESP12.SchDoc")
    job, evidence = run.job("pin_frame", "system.process_policy.inspect", {"probe_pin_frame": {
        "path": sheet, "expected_sha256": run.hashes[sheet], "library_path": library,
        "library_sha256": run.hashes[library], "lib_reference": PIN_FRAME_PART, "at_internal": [100000000, 100000000]}})
    probe = job["result"]["pin_frame_probe"]
    if probe.get("status") != "passed":
        raise RuntimeError(f"pin frame probe: {probe.get('status')}")
    return {"pin_frame": {"status": "passed", "pin_count": probe.get("pin_count"),
                          "candidate_sha256_after": probe.get("native_sha256"), "evidence_sha256": evidence}}


def _compile_stage_case(run: Run, project: dict[str, str]) -> dict[str, dict]:
    cases: dict[str, dict] = {}
    job, evidence = run.job("compile_stage_reassertion", "system.process_policy.inspect",
                            {"probe_compile_stage": {"project_path": project["project"]}})
    probe = job["result"]["compile_stage_probe"]
    if probe.get("status") != "passed" or not probe.get("source_unchanged"):
        raise RuntimeError(f"compile-stage probe: {probe.get('status')}")
    cases["compile_stage_reassertion"] = {"status": "passed", "compile_count": probe.get("compile_count"),
                                          "phase_reassertions": probe.get("phase_reassertions"),
                                          "source_unchanged": True, "evidence_sha256": evidence}
    return cases


def _svg_scene_case(run: Run) -> dict[str, dict]:
    cases: dict[str, dict] = {}
    scene = run.stage(_nodemcu("NODEMCU_ESP12.SchDoc"), r"svg-scene\NODEMCU_ESP12.SchDoc")  # not the pin-frame copy
    job, evidence = run.job("sch_svg_scene", "render.schdoc.vector.probe",
                            {"path": scene, "output_directory": rf"{run.root}\svg-scene\out"})
    golden = job["result"].get("golden_svg") or {}
    if golden.get("status") == "passed":
        cases["sch_svg_scene"] = {"status": "passed", "evidence_sha256": evidence}
    else:  # no blessed golden for this provider: the governed OutJob SVG/PDF route stays authoritative
        cases["sch_svg_scene"] = {"status": "advisory", "fallback": "outjob-svg",
                                  "reason": str(golden.get("reason") or "no provider-bound golden SVG scene"),
                                  "evidence_sha256": evidence}
    return cases


def _sync_case(run: Run, project: dict[str, str]) -> dict[str, dict]:
    base = {"project_path": project["project"], "pcb_path": project["pcb"],
            "expected_project_sha256": run.hashes[project["project"]], "expected_pcb_sha256": run.hashes[project["pcb"]],
            "cache_directory": rf"{run.root}\sync-cache"}
    warm_job, _ = run.job("sync_warm", "design.sync.check", base | {
        "report_path": rf"{run.root}\sync\warm-report.txt", "artifact_path": rf"{run.root}\sync\warm.json"})
    cold_job, evidence = run.job("sync_cold_compare", "design.sync.check", base | {
        "report_path": rf"{run.root}\sync\cold-report.txt", "artifact_path": rf"{run.root}\sync\cold.json", "force_cold_compare": True})
    warm, cold = run.artifact(warm_job, "sync_warm"), run.artifact(cold_job, "sync_cold")
    verification = (cold.get("advisory") or {}).get("cold_cache_verification") or {}
    if verification.get("status") != "passed" or cold.get("content_hash") != warm.get("content_hash"):
        raise RuntimeError(f"sync cold compare: {verification.get('status')}, hashes {warm.get('content_hash')} / {cold.get('content_hash')}")
    return {"sync_cold_compare": {
        "status": "passed", "evidence_sha256": evidence,
        "warm_content_hash": warm.get("content_hash"), "cold_content_hash": cold.get("content_hash"),
        "warm_artifact_sha256": "sha256:" + warm_job["result"]["artifact"]["sha256"],
        "cold_artifact_sha256": "sha256:" + cold_job["result"]["artifact"]["sha256"]}}


def _render_cases(run: Run) -> dict[str, dict]:
    library = run.stage(fixture(RENDER_PCBLIB), r"render\render.PcbLib")
    params = {"path": library, "output_directory": rf"{run.root}\render", "width": 800, "height": 600,
              "views": ["2d"], "formats": ["png"]}
    first, _ = run.job("capture_warm", "render.library", params)
    cold, evidence = run.job("capture_cold_hash", "render.library", params | {"force": True})
    warm_captures, cold_captures = first["result"].get("captures") or [], cold["result"].get("captures") or []
    if not cold_captures or [c.get("sha256") for c in warm_captures] != [c.get("sha256") for c in cold_captures]:
        raise RuntimeError("cold re-render differs from the first capture")
    capture = cold_captures[0]
    bounds = capture.get("editor_bounds") or {}
    if not (bounds.get("typed_destination_bounds") and bounds.get("typed_source_bounds")):
        raise RuntimeError(f"RenderToDC bounds not typed: {bounds}")
    return {"capture_cold_hash": {"status": "passed", "png_sha256": capture.get("sha256"), "evidence_sha256": evidence},
            "rendertodc_bounds_retry": {"status": "passed", "typed_bounds": True,
                                        "max_attempts": bounds.get("max_attempts"), "evidence_sha256": evidence}}


#: C6 known answers on the NodeMCU fixture (PcbDoc 5060fb6f…, SchDoc cd415e8a…), host 2026-10-04.
C6_PCB_COUNTS = {"IsTrack": 8416, "InNet('GPIO16')": 46}
C6_SCH_COUNTS = {"IsSchComponent": 38, "IsWire": 102, "IsNetLabel": 51}
#: Closest GPIO16/GPIO5 top-layer track pair (by bounding-box gap; this legacy file regenerates track GUIDs on every load).
C6_DISTANCE_INTERNAL = 836890


def _bbox_gap(a: list[float], b: list[float]) -> float:
    dx = max(0.0, a[0] - b[2], b[0] - a[2])
    dy = max(0.0, a[1] - b[3], b[1] - a[3])
    return (dx * dx + dy * dy) ** 0.5


def _c6_cases(run: Run) -> dict[str, dict]:
    """Native query languages, primitive distance and highlight cleanup keep their known answers."""
    pcb = run.stage(_nodemcu("NODEMCU_ESP12.PcbDoc"), r"c6\NODEMCU_ESP12.PcbDoc")
    sch = run.stage(_nodemcu("NODEMCU_ESP12.SchDoc"), r"c6\NODEMCU_ESP12.SchDoc")
    counts: dict[str, int] = {}
    for action, path, expected in (("pcb.query", pcb, C6_PCB_COUNTS), ("sch.query", sch, C6_SCH_COUNTS)):
        for expression, answer in expected.items():
            job, _ = run.job(f"c6_{action}_{len(counts)}", action, {"path": path, "expression": expression, "limit": 1})
            counts[expression] = job["result"]["match_count"]
            if counts[expression] != answer:
                raise RuntimeError(f"{action} {expression}: {counts[expression]} matches, expected {answer}")
    answer = C6_DISTANCE_INTERNAL
    # This legacy file stores no track GUIDs (new ones on every load): keep one load open across query and distance.
    run.job("c6_open", "workspace.show_document", {"path": pcb, "kind": "PCB"})
    try:
        job, _ = run.job("c6_tracks", "pcb.query", {"path": pcb, "expression": "IsTrack and OnTopLayer and (InNet('GPIO16') or InNet('GPIO5'))", "limit": 100})
        tracks = job["result"]["matches"]
        pairs = [(a, b) for a in tracks if a["net"] == "GPIO16" for b in tracks if b["net"] == "GPIO5"]
        first, second = min(pairs, key=lambda pair: _bbox_gap(pair[0]["bounds_mm"], pair[1]["bounds_mm"]))
        job, _ = run.job("c6_distance", "pcb.geometry.distance", {"path": pcb, "first": {"locator": first["locator"]}, "second": {"locator": second["locator"]}})
        distance = job["result"]["distance_internal"]
    finally:
        run.job("c6_close", "workspace.close_document", {"path": pcb})
    if distance != answer:
        raise RuntimeError(f"pcb.geometry.distance: {distance}, expected {answer}")
    job, evidence = run.job("c6_highlight", "render.document", {"path": pcb, "output_directory": rf"{run.root}\c6\render", "views": ["2d"],
                                                               "width": 800, "height": 600, "highlight": {"expression": "InNet('GPIO16')", "mode": "filter"}})
    highlight = job["result"]["captures"][0]["highlight"]
    if highlight["match_count"] != 46 or not highlight["cleanup_proven"] or not highlight["pixel_diff"]["changed_pixels"]:
        raise RuntimeError(f"highlight render: {highlight['match_count']} matches, cleanup {highlight['cleanup_proven']}")
    return {"c6_query_render": {"status": "passed", "counts": counts, "distance_internal": answer,
                                "highlight_cleanup_proven": True, "evidence_sha256": evidence}}


#: Site-provided canary inputs (docs/STANDALONE.md): the SchLib must hold PIN_FRAME_PART, the PcbLib
#: POSE_COMPONENT with the STEP body; the OutJob is a stock AD26 file carrying the IPC2581 outputer.
CANARY_INPUTS = {"schlib": "ETCH_CANARY_SCHLIB", "pcblib": "ETCH_CANARY_PCBLIB",
                 "outjob": "ETCH_CANARY_OUTJOB", "step": "ETCH_CANARY_STEP"}
#: Optional site inputs of the route cases (etch_upgrade_families.ROUTES). The OutJob-run and board-STEP routes make
#: their OutJobs themselves (outjob.outputs.apply); the rules-import route takes a site .RUL file when one is set and
#: otherwise exports the staged board's rules (pcb.rules.export). No input -> that route (and its family) is skipped.
ROUTE_INPUTS = {"rules": "ETCH_CANARY_RULES"}


def canary_input(key: str, env: dict[str, str] | None = None) -> Path:
    """ETCH_CANARY_<KEY> > config upgrade_canary.<key> > site file upgrade_canary.<key>; must exist."""
    env = os.environ if env is None else env
    variable = {**CANARY_INPUTS, **ROUTE_INPUTS}[key]
    configured = (etch_site.config_data(env).get("upgrade_canary") or {}).get(key)
    if env.get(variable) or configured:
        path = Path(env.get(variable) or configured).expanduser()
    else:
        path = etch_site.site_path((etch_site.site_defaults(env).get("upgrade_canary") or {}).get(key), env)
    if path is None:
        raise FileNotFoundError(f"upgrade canary input '{key}' is not configured: set {variable} or "
                                f"upgrade_canary.{key} in the etch config (docs/STANDALONE.md)")
    if not path.is_file():
        raise FileNotFoundError(f"upgrade canary input '{key}' not found: {path}")
    return path
POSE_COMPONENT = "USB_C_12401610E4_2A"


def calibration_root(run_root: str) -> str:
    """The pose matrix's candidate folder for a run work dir: ``etch-operations-ma2`` directly under the canary root
    of the instance (``<work root>\\canaries`` or ``<work root>\\canaries\\instances\\<id>``), which the plugin's
    calibration guard requires and which stays inside a non-default instance's allowed canary root."""
    match = re.match(r"^(.*?\\canaries(?:\\instances\\[^\\]+)?)\\(.+)$", run_root, re.IGNORECASE)
    if match is None:
        raise ValueError(f"not a canary work dir: {run_root}")
    return rf"{match.group(1)}\etch-operations-ma2\{match.group(2)}"


def pose_matrix(run: Run, only: set[str] | None = None) -> dict[str, dict]:
    """18 native board-STEP/IPC-2581 exports of one USB-C body under known transforms.

    Board, project and OutJob are unchanged repo files under an ``etch-operations-ma2`` candidate
    folder (the probe's path guard); the OutJob joins the project through ``outjob.attach``. The
    probe places the part itself on the cleared board and restores board and OutJob byte-exactly.
    Altium names the STEP after the board, so the case output is ``NODEMCU_ESP12.step``.
    """
    root = calibration_root(run.root)
    def stage(source: Path, relative: str) -> str:
        return _stage_at(run, source, rf"{root}\{relative}")
    library = stage(canary_input("pcblib"), r"lib\etch-canary.PcbLib")
    project = stage(_nodemcu("NODEMCU_ESP12.PrjPCB"), r"proj\NODEMCU_ESP12.PrjPCB")
    board = stage(_nodemcu("NODEMCU_ESP12.PcbDoc"), r"proj\NODEMCU_ESP12.PcbDoc")
    stage(_nodemcu("NODEMCU_ESP12.SchDoc"), r"proj\NODEMCU_ESP12.SchDoc")
    outjob = stage(canary_input("outjob"), r"proj\candidate.OutJob")
    run.job("pose_outjob_attach", "outjob.attach", {"project_path": project, "path": outjob, "expected_project_sha256": run.hashes[project]})
    inspected, _ = run.job("pose_inspect", "library.model_transform.inspect", {"path": library, "components": [POSE_COMPONENT]})
    body = inspected["result"]["components"][0]["models"][0]
    run.bridge.call("workspace.close_documents", {"paths": [outjob, board, project]})
    cases = json.loads(fixture(POSE_MATRIX).read_text(encoding="utf-8"))["cases"]
    evidence_root = run.local / "pose"
    worker_before = run.bridge.call("system.worker.status", {})
    jobs = []
    for case in cases:
        if only and case["id"] not in only:
            continue
        folder = rf"{root}\cases\{case['id']}"
        params = {"project_path": project, "path": library, "expected_sha256": run.hashes[library], "component": POSE_COMPONENT,
                  "body_unique_id": body["body_unique_id"], "expected_current_transform": body["transform"],
                  "desired_transform": case["transform"], "component_placement": case["component_placement"],
                  "board_path": board, "board_expected_sha256": run.hashes[board], "clear_existing_board": True,
                  "outjob_path": outjob, "outjob_expected_sha256": run.hashes[outjob],
                  "output_path": rf"{folder}\NODEMCU_ESP12.step", "artifact_path": rf"{folder}\probe.json"}
        if case.get("capture_ipc2581"):
            params["ipc2581_output_directory"] = rf"{folder}\ipc2581"
        job, evidence = run.job(f"pose_{case['id']}", "library.model_transform.board_export_probe", params)
        probe = run.artifact(job, f"pose_{case['id']}")
        local = evidence_root / case["id"]
        local.mkdir(parents=True, exist_ok=True)
        (local / "probe.json").write_text(json.dumps(probe, indent=2), encoding="utf-8")
        run.bridge.download_artifact(probe["output_path"], probe["output_sha256"], local / "candidate.step")
        for carrier in (probe.get("ipc2581_export") or {}).get("files") or []:
            run.bridge.download_artifact(carrier["path"], carrier["sha256"], local / "ipc2581" / Path(carrier["path"].replace("\\", "/")).name)
        jobs.append({"case_id": case["id"], "job_id": job["id"], "file_sha256": evidence.removeprefix("sha256:")})
        run.log(f"      pose {case['id']:<24} exported")
    worker_after = run.bridge.call("system.worker.status", {})
    if (worker_before.get("sha256"), worker_before.get("generation")) != (worker_after.get("sha256"), worker_after.get("generation")):
        raise RuntimeError("the etch worker changed during the pose matrix; run it again")
    return {"jobs": jobs, "evidence_root": str(evidence_root), "worker": worker_after}


# ExportSTEP/IPC2581 generator modules whose bytes bind the pose calibration (model_transform_calibration).
_RUNTIME_SCRIPT = r"""
$sys = 'C:\Program Files\Altium\AD26\System'
$files = @('C:\Program Files\Altium\AD26\X2.EXE', "$sys\OUT_ExportSTEP.dll", "$sys\OUT_ExtensionOutputJobAdapter.dll",
  "$sys\OCCWrapperDlls\TKSTEP.dll", "$sys\OCCWrapperDlls\TKSTEP209.dll", "$sys\OCCWrapperDlls\TKSTEPAttr.dll",
  "$sys\OCCWrapperDlls\TKSTEPBase.dll", "$sys\OCCWrapperDlls\TKXDESTEP.dll")
$files += (Get-ChildItem 'C:\ProgramData\Altium' -Recurse -Filter Altium.Ipc2581.dll -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match '\\Extensions\\IPC2581\\' } | Select-Object -First 1).FullName
$files | ForEach-Object { if ($_ -and (Test-Path $_)) { '{0}|{1}' -f $_, (Get-FileHash -Algorithm SHA256 $_).Hash.ToLower() } }
"""


def runtime_binding(worker: dict, jobs: list[dict], destination: Path) -> Path:
    """Hash X2.EXE and the native STEP/IPC generator modules (read-only, over SSH) into the binding file."""
    import base64
    from . import etch_dialogs
    encoded = base64.b64encode(_RUNTIME_SCRIPT.encode("utf-16-le")).decode()
    try:
        output = etch_dialogs._ssh(f"powershell -NoProfile -EncodedCommand {encoded}")
    except ValueError as error:          # no developer ssh target (preflight checks this before anything is staged)
        raise UpgradeHostSshMissing(_SSH_MISSING) from error
    rows = [line.split("|", 1) for line in output.splitlines() if "|" in line]
    hashes = {path.strip(): digest.strip() for path, digest in rows}
    executable = next((digest for path, digest in hashes.items() if path.upper().endswith("X2.EXE")), "")
    export_step = next((digest for path, digest in hashes.items() if path.endswith("OUT_ExportSTEP.dll")), "")
    modules = sorted(({"name": Path(path.replace("\\", "/")).name, "path": path, "sha256": digest}
                      for path, digest in hashes.items() if not path.upper().endswith("X2.EXE")), key=lambda row: row["name"])
    if not executable or not export_step or not any(row["name"] == "Altium.Ipc2581.dll" for row in modules):
        raise RuntimeError(f"could not hash the native generator modules on the host: {sorted(hashes)}")
    binding = {"schema": "org.etch.model-transform-calibration-runtime", "version": "1.0.0",
               "active_executable_sha256": executable, "worker_sha256": str(worker.get("sha256") or ""),
               "worker_generation": worker.get("generation"), "export_step_module_sha256": export_step,
               "native_generator_modules": modules,
               "native_generator_module_set_sha256": hashlib.sha256(json.dumps(modules, separators=(",", ":")).encode()).hexdigest(),
               "healing_profile": {"id": "installed-native-default", "explicit_api_settings": [], "time_based_expiry": False},
               "evidence": {"pose_jobs": jobs}}
    destination.write_text(json.dumps(binding, indent=2, sort_keys=True), encoding="utf-8")
    return destination


def _pose_case(run: Run) -> dict[str, dict]:
    from .model_transform_calibration import verify_pose_calibration, write_pose_calibration
    result = pose_matrix(run)
    evidence_root = Path(result["evidence_root"])
    binding = runtime_binding(result["worker"], result["jobs"], run.local / "pose-runtime-binding.json")
    report = verify_pose_calibration(evidence_root, fixture(POSE_MATRIX), canary_input("step"), binding)     # raises ValueError on any failure
    report_path = run.local / "pose-calibration.json"
    write_pose_calibration(report_path, report)
    identity = json.loads((evidence_root / "identity_all" / "probe.json").read_text(encoding="utf-8"))
    replication = identity.get("replication_assertion") or {}
    if replication.get("status") != "passed" or not identity.get("scratch_board_restored") or not identity.get("scratch_outjob_preserved"):
        raise RuntimeError(f"identity_all replication assertion: {replication.get('status')}")
    identity_job = next(row for row in result["jobs"] if row["case_id"] == "identity_all")
    return {
        "pose_matrix_18": {"status": "passed", "case_count": 18, "carriers": ["board-step", "ipc-2581"],
                           "independent_evidence_hash": report["evidence_hash"], "worker_sha256": "sha256:" + str(result["worker"].get("sha256")),
                           "evidence_sha256": "sha256:" + _sha256(report_path)},
        "replicate_link_pad_assertion": {"status": "passed", "probe": "fresh identity_all board-carrier replication",
                                         "pad_count": replication.get("pad_count"), "pad_set_sha256": replication.get("pad_set_sha256"),
                                         "scratch_board_restored": True, "scratch_outjob_preserved": True,
                                         "evidence_sha256": "sha256:" + identity_job["file_sha256"]}}


def _stage_at(run: Run, source: Path, native: str) -> str:
    run.bridge.upload_artifact(source, native, overwrite=True)
    run.hashes[native] = _sha256(source)
    return native


class UpgradeCanaryFixturesMissing(ValueError):
    """A canary fixture is in neither the installed package nor a source checkout: a damaged or partial install."""
    code = "UPGRADE_CANARY_FIXTURES_MISSING"
    hint = "reinstall etch (the installer, or `pip install --force-reinstall etch-for-altium`)"


class UpgradeHostSshMissing(ValueError):
    """A remote `etch upgrade check` without a developer ssh target: the pose matrix hashes X2.EXE and the native
    STEP/IPC modules on the host over ssh, so the run would fail there after several minutes."""
    code = "UPGRADE_HOST_SSH_MISSING"
    hint = ("set ETCH_HOST_SSH=user@host (or \"host_ssh\" in the etch config) to a key-based ssh login on the "
            "Altium machine, or run `etch upgrade check` there in local mode")


_SSH_MISSING = ("`etch upgrade check` from a remote client needs a developer ssh target: the pose matrix hashes "
                "X2.EXE and the native STEP/IPC modules on the host over ssh. Set ETCH_HOST_SSH=user@host or "
                "\"host_ssh\" in the etch config (docs/INSTALL.md, \"After an Altium update\")")


def _ssh_problem(env: dict[str, str] | None, local: bool) -> str | None:
    """Why the pose matrix could not reach the host over ssh (None in local mode or when it can)."""
    if local:
        return None
    from . import etch_platform
    try:
        etch_site.host_ssh_target(env)
    except ValueError:
        return _SSH_MISSING
    if etch_platform.find_tool("ssh") is None:
        return ("`ssh` is not on PATH; `etch upgrade check` from a remote client needs it for the pose matrix "
                "(install the OpenSSH client, or run the check on the Altium machine in local mode)")
    return None


def extended_inputs_missing(env: dict[str, str] | None = None) -> list[str]:
    """Why the extended canary (pin frame + pose matrix, site files) cannot run here; empty when it can."""
    missing = []
    for key in CANARY_INPUTS:
        try:
            canary_input(key, env)
        except FileNotFoundError as error:
            missing.append(str(error))
    return missing


def preflight(env: dict[str, str] | None = None, *, local: bool | None = None) -> None:
    """Refuse before staging anything when the self test cannot run here: every bundled fixture (the NodeMCU
    project, the render library, the DXF, the pose matrix) must resolve from the installed package or a
    checkout. No site file is needed. When the four site inputs of the extended canary are all configured, a
    remote client also needs a developer ssh target (and `ssh`) for its pose matrix."""
    absent = []
    for relative in FIXTURES:
        try:
            fixture(relative)
        except FileNotFoundError:
            absent.append(relative)
    if absent:
        raise UpgradeCanaryFixturesMissing(
            "`etch upgrade check`: canary fixtures missing from this etch (" + ", ".join(absent) + "); nothing "
            "was staged. Until the check runs, etch keeps working and native jobs carry the unconfirmed-Altium warning")
    if extended_inputs_missing(env):
        return
    if local is None:
        from . import etch_daily
        local = etch_daily.is_local_mode()
    ssh = _ssh_problem(env, local)
    if ssh:
        raise UpgradeHostSshMissing(ssh + " (nothing was staged)")


class UnknownFamily(ValueError):
    code = "UPGRADE_CHECK_UNKNOWN_FAMILY"
    hint = "`etch upgrade check --family F` takes a catalogue family (`etch upgrade check --json` lists them)"


#: Cases of the behavioral-canary receipt the host accepts (system.upgrade_gate.accept_canary).
CANARY_RECEIPT_CASES = ("interactive_process_policy", "reserved_keys", "pin_frame", "compile_stage_reassertion",
                        "sch_svg_scene", "sync_cold_compare", "capture_cold_hash", "rendertodc_bounds_retry",
                        "c6_query_render", "pose_matrix_18", "replicate_link_pad_assertion")
#: Name of the job-request field that marks a self-test write (see Run.job).
SELF_TEST_FIELD = "self_test"


class UpgradeAltiumIncompatible(ValueError):
    """The plugin reports the running Altium build as incompatible with this etch build (host API check)."""
    code = "UPGRADE_CHECK_ALTIUM_INCOMPATIBLE"
    hint = ("this etch build cannot drive this Altium build: install the etch release that supports it "
            "(`etch update check`); nothing was staged")


def live_preflight(bridge: ManagedBridge) -> tuple[dict | None, str | None]:
    """Ask the plugin's compatibility probe before anything is staged. Returns (probe, None), or (None, why)
    when the plugin predates the probe (the self test still runs; no record can be keyed). Raises
    UpgradeAltiumIncompatible when the plugin reports the build/API as incompatible: stop, do not fail mid-run."""
    from . import etch_compat
    try:
        probe = etch_compat.probe(bridge)
    except etch_compat.CompatError as error:
        return None, f"{error} ({error.hint})" if error.hint else str(error)
    host = probe.get("host") if isinstance(probe.get("host"), dict) else {}
    if host.get("state") == "incompatible":
        reasons = "; ".join(str(reason.get("why") or reason) if isinstance(reason, dict) else str(reason)
                            for reason in host.get("reasons") or []) or "no reason given"
        raise UpgradeAltiumIncompatible(f"`etch upgrade check`: the etch plugin reports Altium "
                                        f"{probe.get('altium_version') or '?'} as incompatible ({reasons}); nothing was staged")
    return probe, None


def probe_incompatible(probe: dict | None) -> dict[str, list]:
    """Actions the probe marks ``incompatible`` (contract B ``actions.<action>.state``), with their reasons."""
    rows = (probe or {}).get("actions")
    if not isinstance(rows, dict):
        return {}
    return {str(action): list(row.get("reasons") or []) for action, row in rows.items()
            if isinstance(row, dict) and row.get("state") == "incompatible"}


def native_bindings_refresh(bridge: ManagedBridge, log: Log) -> dict:
    """Before the self tests: hand the cached signed binding update to the plugin and let it resolve the build-specific
    data of a new Altium build itself (reads module files only; no document is touched). Never fails the check."""
    from . import etch_compat
    pushed = etch_compat.sync_bindings(bridge)
    try:
        status = bridge.call("system.native_bindings.status", {"operations": [], "discover": True})
    except ManagedBridgeError as exc:
        log(f"native bindings: status unavailable ({exc.status})")
        return {"update": pushed}
    result = status.get("result", status)
    if result.get("table_source") == "automatic":
        log(f"native bindings: Altium {result.get('altium_version')} is newer than this etch's table; "
            f"{len(result.get('off') or {})} build-specific operations off, {len(result.get('pending_validation') or [])} awaiting live validation")
    overlay = result.get("re_overlay")
    return {"update": pushed, "table_source": result.get("table_source"),
            "re_overlay_present": bool(isinstance(overlay, dict) and overlay.get("present"))}


def append_selftest_record(build: dict, families: list[str], evidence: dict, path: Path | None = None) -> dict:
    """Append one ``selftest`` qualification record through the shared record helper (atomic, append-only).
    ``basis: routes``: the families passed their smoke case and every route case (not a smoke case alone)."""
    from . import etch_compat
    return etch_compat.append_record("selftest", families, etch_compat.user_name(), "etch upgrade check passed",
                                     {**evidence, "basis": QUALIFICATION_BASIS}, build=build, path=path)


#: What a passed family proves (receipt ``qualification_basis``, record ``evidence.basis``, list entry ``basis``):
#: its smoke case and every native write route case of the family passed.
QUALIFICATION_BASIS = "routes"


def _run_routes(run: Run, routes: tuple, hidden: dict, cases: dict, log: Log) -> dict[str, dict]:
    """Run the route cases of one family; ``{route: passed | failed(reason) | skipped(reason)}``."""
    from .etch_upgrade_families import CaseSkipped
    results: dict[str, dict] = {}
    for route in routes:
        blocked = sorted(action for action in route.actions if action in hidden)
        started = time.monotonic()
        if route.run is None:
            result = {"status": "skipped", "reason": "no self test for this route yet: " + route.pending}
        elif route.blocked:
            result = {"status": "skipped", "reason": "expected-blocked: " + route.blocked}
        elif blocked:
            result = {"status": "skipped", "reason": "api-incompatible: " + ", ".join(blocked)}
        else:
            try:
                found = route.run(run)
                cases.update(found)
                result = {"status": "passed", "cases": sorted(found)}
            except CaseSkipped as skip:
                result = {"status": "skipped", "reason": str(skip)}
            except (ManagedBridgeError, RuntimeError, KeyError, ValueError, OSError, TypeError, IndexError) as error:
                result = {"status": "failed", "reason": f"{getattr(error, 'code', None) or type(error).__name__}: {error}"[:500]}
        result.update(family=route.family, label=route.label, seconds=round(time.monotonic() - started, 1))
        results[route.route] = result
        log(f"  {result['status'].upper():<6} route {route.route:<16} {result.get('reason') or route.label}")
    return results


def family_verdict(smoke: dict, routes: dict[str, dict]) -> dict:
    """A family passes only when its smoke case and every one of its route cases passed: one failed route fails it,
    one skipped (or not yet self-tested) route leaves it skipped, i.e. unqualified."""
    verdict = dict(smoke, routes=sorted(routes))
    if smoke["status"] != "passed":
        return verdict
    for state in ("failed", "skipped"):
        hit = sorted(route for route, result in routes.items() if result["status"] == state)
        if hit:
            verdict["status"] = state
            verdict["reason"] = "; ".join(f"route {route}: {routes[route]['reason']}" for route in hit)[:500]
            return verdict
    return verdict


def _family_plan(selected: list[str] | None, catalogue: dict[str, dict[str, list[str]]]) -> list[str]:
    known = sorted(catalogue)
    if not selected:
        return known
    unknown = sorted(set(selected) - set(known))
    if unknown:
        raise UnknownFamily(f"unknown family {', '.join(unknown)}; families: {', '.join(known)}")
    return sorted(set(selected))


def validate_families(selected: list[str] | None) -> list[str]:
    """The families a run covers; UnknownFamily (before anything is staged) for a name not in the catalogue."""
    from . import etch_upgrade_families
    return _family_plan(selected, etch_upgrade_families.families())


def check(bridge: ManagedBridge, state_dir: Path, log: Log, *, pose: Callable[[Run], dict[str, dict]] | None = None,
          families: list[str] | None = None, env: dict[str, str] | None = None,
          qualification_file: Path | None = None) -> dict:
    """Run the per-family self test (all families, or ``families``); write the receipt and, for the passed
    families, a ``selftest`` qualification record. A full run with the site inputs configured also runs the
    extended canary and, when every canary case passed, records the behavioral-canary receipt on the host."""
    from . import etch_upgrade_families as cases_module
    from . import __version__
    catalogue = cases_module.families()
    plan = _family_plan(families, catalogue)
    probe, no_probe = live_preflight(bridge)          # stops here, before staging, on an incompatible build
    mode = describe_mode()
    log(f"etch upgrade check: {mode['mode']} mode; fixtures from the {mode['fixtures']}; confirms {mode['plugin']}")
    try:
        hidden = cases_module.incompatible_actions(bridge.capabilities())
    except (ManagedBridgeError, AttributeError, OSError):
        hidden = {}
    hidden.update(probe_incompatible(probe))
    native = native_bindings_refresh(bridge, log)
    run = Run(bridge, state_dir, log)
    canary_root_preflight(run)                        # stops here when the instance cannot stage its copies
    by_family = {case.family: case for case in cases_module.CASES}
    results: dict[str, dict] = {}
    cases: dict[str, dict] = {}
    route_results: dict[str, dict] = {}
    from .etch_progress import FamilyEta
    eta = FamilyEta(len(plan))
    for family in plan:
        eta.step_done()   # counts this family as done for the PASS/FAIL line's [n/N, about ... left]
        writes = catalogue[family]["writes"]
        case = by_family.get(family)
        if family in cases_module.OVERLAY_ONLY and not native.get("re_overlay_present"):
            results[family] = {"status": "skipped", "reason": cases_module.OVERLAY_ONLY[family]
                               + "; this worker has no RE overlay (etch doctor: re_overlay)"}
            log(f"SKIP   {family:<18} {results[family]['reason']}")
            continue
        if case is None:
            if family in cases_module.NOT_SELF_TESTABLE:
                results[family] = {"status": "not-self-testable", "reason": cases_module.NOT_SELF_TESTABLE[family]}
            else:
                results[family] = {"status": "skipped", "reason": "no mutating actions (reads are never blocked)"}
            log(f"{results[family]['status'].upper():<6} {family:<18} {results[family]['reason']}")
            continue
        blocked = sorted(action for action in case.actions if action in hidden)
        if blocked:
            results[family] = {"status": "skipped", "reason": "api-incompatible: " + ", ".join(blocked),
                               "incompatible": {action: hidden[action] for action in blocked}}
            log(f"SKIP   {family:<18} api-incompatible: {', '.join(blocked)} (hidden by the plugin; nothing was run)")
            continue
        started = time.monotonic()
        try:
            found = case.run(run)
            cases.update(found)
            results[family] = {"status": "passed", "cases": sorted(found), "writes": len(writes),
                               "seconds": round(time.monotonic() - started, 1)}
            log(f"PASS   {family:<18} {time.monotonic() - started:6.1f}s  {case.label}  {eta.text()}")
        except getattr(cases_module, "CaseSkipped", ()) as skip:
            results[family] = {"status": "skipped", "reason": str(skip), "seconds": round(time.monotonic() - started, 1)}
            log(f"SKIP   {family:<18} {skip}  {eta.text()}")
        except (ManagedBridgeError, RuntimeError, KeyError, ValueError, OSError, TypeError, IndexError) as error:
            reason = f"{getattr(error, 'code', None) or type(error).__name__}: {error}"
            results[family] = {"status": "failed", "reason": reason[:500], "seconds": round(time.monotonic() - started, 1)}
            log(f"FAIL   {family:<18} {time.monotonic() - started:6.1f}s  {reason[:300]}  {eta.text()}")
        routes = cases_module.routes_for(family)
        if routes and results[family]["status"] == "passed":
            found_routes = _run_routes(run, routes, hidden, cases, log)
            route_results.update(found_routes)
            results[family] = family_verdict(results[family], found_routes)
            if results[family]["status"] != "passed":
                log(f"{results[family]['status'].upper():<6} {family:<18} not qualified: {results[family]['reason'][:300]}")
    extended: dict[str, Any]
    missing = extended_inputs_missing(env)
    if families:
        extended = {"status": "skipped", "reason": "--family run"}
    elif missing:
        extended = {"status": "skipped", "reason": "site inputs not configured (optional): " + "; ".join(missing)}
    else:
        extended = {"status": "passed", "failures": {}}
        for label, step in (("pin frame", lambda: _pin_frame_case(run)),
                            ("pose matrix (18 cases, STEP + IPC-2581)", lambda: (pose or _pose_case)(run))):
            started = time.monotonic()
            try:
                cases.update(step())
                log(f"PASS   extended: {label:<30} {time.monotonic() - started:6.1f}s")
            except (ManagedBridgeError, RuntimeError, KeyError, ValueError, OSError) as error:
                extended["status"] = "failed"
                extended["failures"][label] = f"{getattr(error, 'code', None) or type(error).__name__}: {error}"
                log(f"FAIL   extended: {label:<30} {time.monotonic() - started:6.1f}s  {extended['failures'][label][:300]}")
    # The geometry/rule/multi-board engine settings change native results, so the receipt records
    # which ones were active (recorded, not gated: a canary on other settings is still a valid canary).
    try:
        engine = bridge.call("altium.settings.get", {"engine_only": True})
        settings = {"engine_fingerprint": engine["engine_fingerprint"],
                    "values": {f"{row['section']}/{row['key']}": row["value"] for row in engine["settings"]}}
    except (ManagedBridgeError, KeyError, TypeError) as error:
        settings = {"engine_fingerprint": None, "error": f"{type(error).__name__}: {error}"}
    build = {"altium_version": probe.get("altium_version"), "modules_sha256": probe.get("modules_sha256")} if probe else None
    passed = sorted(family for family, result in results.items() if result["status"] == "passed")
    failed = sorted(family for family, result in results.items() if result["status"] == "failed")
    receipt = {"schema": "org.etch.upgrade-selftest-receipt", "version": 1, "etch_version": __version__,
               "altium": build, "run": run.stamp, "work_dir": run.root, "self_test_field": SELF_TEST_FIELD,
               "qualification_basis": QUALIFICATION_BASIS, "routes": route_results,
               "families": results, "cases": cases, "extended": extended, "settings": settings}
    receipt_path = run.local / "selftest-receipt.json"
    receipt_path.write_text(json.dumps(receipt, indent=2, sort_keys=True), encoding="utf-8")
    evidence = {"receipt": str(receipt_path), "sha256": _sha256(receipt_path)}
    summary: dict[str, Any] = {"run": run.stamp, "evidence": str(run.local), "receipt": evidence, "families": results,
                               "routes": route_results, "native_bindings": native,
                               "passed": passed, "failed": failed, "cases": sorted(cases), "extended": extended,
                               "settings": settings, "mode": mode, "status": "failed" if failed else "passed"}
    if not passed:
        summary["record"] = {"written": False, "reason": "no family passed"}
    elif build is None:
        summary["record"] = {"written": False, "reason": "no qualification record: " + str(no_probe)}
    else:
        from . import etch_compat
        target = qualification_file or etch_compat.qualification_path()
        record = append_selftest_record(build, passed, evidence, target)
        summary["record"] = {"written": True, "path": str(target), "families": record["families"]}
        if qualification_file is None and etch_compat.plugin_holds_records():
            summary["record"]["plugin"] = etch_compat.push_record(bridge, record)
    canary = {name: cases[name] for name in CANARY_RECEIPT_CASES if name in cases}
    if extended["status"] == "passed" and len(canary) == len(CANARY_RECEIPT_CASES):
        legacy = {"schema": "org.etch.behavioral-canary-receipt", "version": "1.0.0", "cases": canary, "settings": settings,
                  "authority": "fresh read-only native jobs on candidate copies of repo fixtures (etch upgrade check)",
                  "derivation": {"kind": "etch-upgrade-check", "run": run.stamp, "canary_root": run.root}}
        (run.local / "receipt-cases.json").write_text(json.dumps(legacy, indent=2, sort_keys=True), encoding="utf-8")
        summary["accepted"] = bridge.call("system.upgrade_gate.accept_canary", {"receipt": legacy})
    _close_work_dir(run)
    _remove_work_dir(run)
    return summary


def _close_work_dir(run: Run) -> None:
    """Close every throwaway document the run opened (the files stay under the canary root on the host)."""
    documents = (".prjpcb", ".pcbdoc", ".schdoc", ".pcblib", ".schlib", ".outjob", ".bomdoc")
    paths = sorted(path for path in run.hashes if path.startswith(run.root) and path.lower().endswith(documents))
    if not paths:
        return
    try:
        run.bridge.call("workspace.close_documents", {"paths": paths})
    except (ManagedBridgeError, AttributeError, OSError) as error:
        run.log(f"note: could not close the self-test documents ({error}); close them in Altium")


def _remove_work_dir(run: Run) -> None:
    """Delete the run's throwaway work dir on the host (plugins without the route keep it; nothing else is touched)."""
    cleanup = getattr(run.bridge, "cleanup_self_test", None)
    if cleanup is None:
        return
    try:
        cleanup(run.root)
    except (ManagedBridgeError, OSError) as error:
        run.log(f"note: the self-test work dir {run.root} stays on the host ({error})")


def format_summary(summary: dict) -> str:
    """Plain per-family lines for a terminal (``--json`` prints the whole summary)."""
    lines = []
    for family, result in summary["families"].items():
        detail = result.get("reason") or ", ".join(result.get("cases") or [])
        lines.append(f"{result['status']:<18} {family:<18} {detail}")
    for route, result in (summary.get("routes") or {}).items():
        lines.append(f"  route {result['status']:<10} {route:<18} {result.get('reason') or result.get('label') or ''}")
    record = summary.get("record") or {}
    lines.append("qualified for writes (smoke case and every write route passed): " + (", ".join(record["families"]) if record.get("written")
                                             else f"none ({record.get('reason', 'no record')})"))
    lines.append(f"receipt: {summary['receipt']['receipt']}")
    return "\n".join(lines)

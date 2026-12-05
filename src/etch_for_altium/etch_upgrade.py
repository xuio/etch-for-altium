"""`etch upgrade check`: the behavioral canary that confirms a new Altium version.

Runs the ten cases of ``BehavioralCanaryCore`` as fresh read-only native jobs on candidate copies
under ``C:\\Etch\\canaries\\upgrade-check-<stamp>`` (repo fixtures, copied unchanged),
saves every job record under ``<state>/upgrade/<stamp>/``, and hands the receipt to
``system.upgrade_gate.accept_canary``. The host keys the receipt on the installed Altium modules, so
it stays valid across etch hot reloads; until it exists every job carries a warning.
``evidence_sha256`` of a case is the SHA-256 of its saved job record.
"""
from __future__ import annotations

import hashlib
import json
import os
import time
from datetime import datetime
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from . import etch_site
from .managed_bridge import ManagedBridge, ManagedBridgeError

TOOL_ROOT = Path(__file__).resolve().parents[2]
NODEMCU = TOOL_ROOT / "fixtures/open-source/nodemcu-devkit"
RENDER_PCBLIB = TOOL_ROOT / "native/managed-plugin/fixtures/provider-pad-mask-seeds.PcbLib"
PIN_FRAME_PART = "U-SN74AXC4T774"
CANARY_ROOT = r"C:\Etch\canaries"

Log = Callable[[str], None]


def _sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


class Run:
    """One canary run: staged candidates on the host, job records on the client."""

    def __init__(self, bridge: ManagedBridge, state_dir: Path, log: Log):
        self.bridge, self.log = bridge, log
        self.stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
        instance = getattr(bridge, "instance_id", None)
        root = CANARY_ROOT if instance in (None, "default") else rf"{CANARY_ROOT}\instances\{instance}"
        self.root = rf"{root}\upgrade-check-{self.stamp}"
        self.local = state_dir / "upgrade" / self.stamp
        self.local.mkdir(parents=True, exist_ok=True)
        self.hashes: dict[str, str] = {}

    def stage(self, source: Path, relative: str) -> str:
        native = rf"{self.root}\{relative}"
        self.bridge.upload_artifact(source, native, overwrite=True)
        self.hashes[native] = _sha256(source)
        return native

    def job(self, name: str, action: str, params: dict, *, expect_error: str | None = None) -> tuple[dict, str]:
        """Run one job; save its record; return (job, evidence_sha256)."""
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


def _schematic_cases(run: Run, project: dict[str, str]) -> dict[str, dict]:
    library = run.stage(canary_input("schlib"), r"pin-frame\etch-canary.SchLib")
    sheet = run.stage(NODEMCU / "NODEMCU_ESP12.SchDoc", r"pin-frame\NODEMCU_ESP12.SchDoc")
    job, evidence = run.job("pin_frame", "system.process_policy.inspect", {"probe_pin_frame": {
        "path": sheet, "expected_sha256": run.hashes[sheet], "library_path": library,
        "library_sha256": run.hashes[library], "lib_reference": PIN_FRAME_PART, "at_internal": [100000000, 100000000]}})
    probe = job["result"]["pin_frame_probe"]
    if probe.get("status") != "passed":
        raise RuntimeError(f"pin frame probe: {probe.get('status')}")
    cases = {"pin_frame": {"status": "passed", "pin_count": probe.get("pin_count"),
                           "candidate_sha256_after": probe.get("native_sha256"), "evidence_sha256": evidence}}

    job, evidence = run.job("compile_stage_reassertion", "system.process_policy.inspect",
                            {"probe_compile_stage": {"project_path": project["project"]}})
    probe = job["result"]["compile_stage_probe"]
    if probe.get("status") != "passed" or not probe.get("source_unchanged"):
        raise RuntimeError(f"compile-stage probe: {probe.get('status')}")
    cases["compile_stage_reassertion"] = {"status": "passed", "compile_count": probe.get("compile_count"),
                                          "phase_reassertions": probe.get("phase_reassertions"),
                                          "source_unchanged": True, "evidence_sha256": evidence}

    scene = run.stage(NODEMCU / "NODEMCU_ESP12.SchDoc", r"svg-scene\NODEMCU_ESP12.SchDoc")  # not the pin-frame copy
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
    library = run.stage(RENDER_PCBLIB, r"render\render.PcbLib")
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
    pcb = run.stage(NODEMCU / "NODEMCU_ESP12.PcbDoc", r"c6\NODEMCU_ESP12.PcbDoc")
    sch = run.stage(NODEMCU / "NODEMCU_ESP12.SchDoc", r"c6\NODEMCU_ESP12.SchDoc")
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


POSE_MATRIX = TOOL_ROOT / "fixtures/model-transform-calibration-matrix.json"
#: Site-provided canary inputs (docs/STANDALONE.md): the SchLib must hold PIN_FRAME_PART, the PcbLib
#: POSE_COMPONENT with the STEP body; the OutJob is a stock AD26 file carrying the IPC2581 outputer.
CANARY_INPUTS = {"schlib": "ETCH_CANARY_SCHLIB", "pcblib": "ETCH_CANARY_PCBLIB",
                 "outjob": "ETCH_CANARY_OUTJOB", "step": "ETCH_CANARY_STEP"}


def canary_input(key: str, env: dict[str, str] | None = None) -> Path:
    """ETCH_CANARY_<KEY> > config upgrade_canary.<key> > site file upgrade_canary.<key>; must exist."""
    env = os.environ if env is None else env
    variable = CANARY_INPUTS[key]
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


def pose_matrix(run: Run, only: set[str] | None = None) -> dict[str, dict]:
    """18 native board-STEP/IPC-2581 exports of one USB-C body under known transforms.

    Board, project and OutJob are unchanged repo files under an ``etch-operations-ma2`` candidate
    folder (the probe's path guard); the OutJob joins the project through ``outjob.attach``. The
    probe places the part itself on the cleared board and restores board and OutJob byte-exactly.
    Altium names the STEP after the board, so the case output is ``NODEMCU_ESP12.step``.
    """
    root = run.root.replace("\\canaries\\", "\\canaries\\etch-operations-ma2\\")
    def stage(source: Path, relative: str) -> str:
        return _stage_at(run, source, rf"{root}\{relative}")
    library = stage(canary_input("pcblib"), r"lib\etch-canary.PcbLib")
    project = stage(NODEMCU / "NODEMCU_ESP12.PrjPCB", r"proj\NODEMCU_ESP12.PrjPCB")
    board = stage(NODEMCU / "NODEMCU_ESP12.PcbDoc", r"proj\NODEMCU_ESP12.PcbDoc")
    stage(NODEMCU / "NODEMCU_ESP12.SchDoc", r"proj\NODEMCU_ESP12.SchDoc")
    outjob = stage(canary_input("outjob"), r"proj\candidate.OutJob")
    run.job("pose_outjob_attach", "outjob.attach", {"project_path": project, "path": outjob, "expected_project_sha256": run.hashes[project]})
    inspected, _ = run.job("pose_inspect", "library.model_transform.inspect", {"path": library, "components": [POSE_COMPONENT]})
    body = inspected["result"]["components"][0]["models"][0]
    run.bridge.call("workspace.close_documents", {"paths": [outjob, board, project]})
    cases = json.loads(POSE_MATRIX.read_text(encoding="utf-8"))["cases"]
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
    report = verify_pose_calibration(evidence_root, POSE_MATRIX, canary_input("step"), binding)     # raises ValueError on any failure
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


class UpgradeCheckNeedsSource(ValueError):
    """`etch upgrade check` from an installed etch: the canary runs on source fixtures the package does not carry."""
    code = "UPGRADE_CHECK_NEEDS_SOURCE"


class UpgradeCanaryInputsMissing(ValueError):
    """`etch upgrade check` from a checkout without the site canary inputs (it would fail two of six groups)."""
    code = "UPGRADE_CANARY_INPUTS_MISSING"
    hint = ("set ETCH_CANARY_SCHLIB, ETCH_CANARY_PCBLIB, ETCH_CANARY_OUTJOB and ETCH_CANARY_STEP "
            "(docs/STANDALONE.md); a remote run also needs ETCH_HOST_SSH=user@host")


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


def preflight(env: dict[str, str] | None = None, *, local: bool | None = None) -> None:
    """Refuse before staging anything when the check cannot pass here: an installed etch has no fixtures
    (the NODEMCU board, the render library, the pose matrix), a checkout needs the four site inputs, and a remote
    client needs a developer ssh target (and `ssh`) for the pose matrix. Every problem is named at once."""
    from . import etch_resources, __version__
    if etch_resources.source_checkout() is None:
        raise UpgradeCheckNeedsSource(
            "`etch upgrade check` needs a source checkout of etch: the canary runs on test boards and libraries "
            "that the installed package does not carry. Until it runs, etch keeps working and native jobs carry "
            "the unconfirmed-Altium warning. To confirm this Altium: on any machine that reaches this host, check "
            f"out the etch repository at tag v{__version__}, set the four canary inputs (ETCH_CANARY_SCHLIB, "
            "ETCH_CANARY_PCBLIB, ETCH_CANARY_OUTJOB, ETCH_CANARY_STEP; docs/STANDALONE.md) and run "
            "`etch upgrade check` there (docs/INSTALL.md, \"After an Altium update\")")
    missing = []
    for key in CANARY_INPUTS:
        try:
            canary_input(key, env)
        except FileNotFoundError as error:
            missing.append(str(error))
    if local is None:
        from . import etch_daily
        local = etch_daily.is_local_mode()
    ssh = _ssh_problem(env, local)
    if missing:
        raise UpgradeCanaryInputsMissing("; ".join(missing + ([ssh] if ssh else [])) + " (nothing was staged)")
    if ssh:
        raise UpgradeHostSshMissing(ssh + " (nothing was staged)")


def check(bridge: ManagedBridge, state_dir: Path, log: Log, *, pose: Callable[[Run], dict[str, dict]] | None = None) -> dict:
    """Run every case; on success record the receipt on the host. Returns a summary."""
    run = Run(bridge, state_dir, log)
    project = {"project": run.stage(NODEMCU / "NODEMCU_ESP12.PrjPCB", r"nodemcu\NODEMCU_ESP12.PrjPCB"),
               "pcb": run.stage(NODEMCU / "NODEMCU_ESP12.PcbDoc", r"nodemcu\NODEMCU_ESP12.PcbDoc")}
    run.stage(NODEMCU / "NODEMCU_ESP12.SchDoc", r"nodemcu\NODEMCU_ESP12.SchDoc")
    cases: dict[str, dict] = {}
    failures: dict[str, str] = {}
    steps: list[tuple[str, Callable[[], dict[str, dict]]]] = [
        ("process policy + reserved keys", lambda: _policy_cases(run)),
        ("pin frame + compile stage + svg scene", lambda: _schematic_cases(run, project)),
        ("sync cold compare", lambda: _sync_case(run, project)),
        ("render cold hash + RenderToDC bounds", lambda: _render_cases(run)),
        ("C6 query/distance/highlight answers", lambda: _c6_cases(run)),
        ("pose matrix (18 cases, STEP + IPC-2581)", lambda: (pose or _pose_case)(run)),
    ]
    for label, step in steps:
        started = time.monotonic()
        try:
            found = step()
            cases.update(found)
            log(f"PASS  {label:<42} {time.monotonic() - started:6.1f}s  {', '.join(found)}")
        except (ManagedBridgeError, RuntimeError, KeyError, ValueError, OSError) as error:
            failures[label] = f"{getattr(error, 'code', None) or type(error).__name__}: {error}"
            log(f"FAIL  {label:<42} {time.monotonic() - started:6.1f}s  {failures[label][:300]}")
    # The geometry/rule/multi-board engine settings change native results, so the receipt records
    # which ones were active (recorded, not gated: a canary on other settings is still a valid canary).
    try:
        engine = bridge.call("altium.settings.get", {"engine_only": True})
        settings = {"engine_fingerprint": engine["engine_fingerprint"],
                    "values": {f"{row['section']}/{row['key']}": row["value"] for row in engine["settings"]}}
    except (ManagedBridgeError, KeyError, TypeError) as error:
        settings = {"engine_fingerprint": None, "error": f"{type(error).__name__}: {error}"}
    receipt = {"schema": "org.etch.behavioral-canary-receipt", "version": "1.0.0", "cases": cases, "settings": settings,
               "authority": "fresh read-only native jobs on candidate copies of repo fixtures (etch upgrade check)",
               "derivation": {"kind": "etch-upgrade-check", "run": run.stamp, "canary_root": run.root}}
    (run.local / "receipt-cases.json").write_text(json.dumps(receipt, indent=2, sort_keys=True), encoding="utf-8")
    summary: dict[str, Any] = {"run": run.stamp, "evidence": str(run.local), "cases": sorted(cases), "failures": failures,
                               "settings": settings}
    if failures:
        summary["status"] = "failed"
        return summary
    accepted = bridge.call("system.upgrade_gate.accept_canary", {"receipt": receipt})
    summary["status"] = "accepted"
    summary["accepted"] = accepted
    return summary

"""``etch board place``: a compiled Board's declared placement and rooms written to a PcbDoc.

Inputs are the files a compiled design emits beside the board (``<board>.placement.json``, status ``declared``;
``<board>.rooms.json``, the pcb.room.plan form with creates only). The verb pulls the board (design.pcb.pull),
binds the files against it offline (:func:`placement_moves.bind_declared`, :func:`room_edits.bind_rooms`: parts
already in place, equal rooms and classes drop out), writes the edits into the pulled collections and plans them
with design.pcb.plan. Without ``--dry-run`` it applies the plan by its ``plan_id`` (design.pcb.apply: approval
policy, backup, rollback, receipt, convergence readback). A second run after apply binds to nothing and makes no
plan call.
"""
from __future__ import annotations

import copy
import hashlib
import json
import ntpath
import time
from pathlib import Path
from typing import Any, Callable, Protocol

from . import route_writer
from .placement_moves import apply_placement_moves, bind_declared, check_on_board
from .pour_edits import bind_pours
from .room_edits import apply_room_plan, bind_rooms


class Host(Protocol):
    def pull(self, native_pcb: str) -> dict[str, list[dict[str, Any]]]: ...
    def plan(self, native_pcb: str, collections: dict[str, list[dict[str, Any]]]) -> dict[str, Any]: ...
    def owned(self, native_pcb: str) -> dict[str, dict[str, Any]]: ...
    def move_state(self, native_pcb: str, moves: list[dict[str, str]]) -> str: ...
    def state_snapshot(self, native_pcb: str) -> bytes | None: ...
    def restore_state(self, native_pcb: str, snapshot: bytes | None) -> str | None: ...
    def apply(self, native_pcb: str, collections: dict[str, list[dict[str, Any]]], planned: dict[str, Any]) -> dict[str, Any]: ...


def _load(path: Path | None) -> dict[str, Any] | None:
    return None if path is None else json.loads(Path(path).read_text(encoding="utf-8"))


def moved_pad_nets(collections: dict[str, list[dict[str, Any]]], designators: list[str]) -> list[str]:
    """pcb/net/* addresses with an endpoint on a pad of one of the moved components (``designators``)."""
    wanted = set(designators)
    pads = tuple(row["address"] + "/pad/" for row in collections.get("components", [])
                 if row["spec"].get("designator") in wanted)
    return sorted(row["address"] for row in collections.get("nets", [])
                  if pads and any(str(e).startswith(pads) for e in row["spec"].get("endpoint_addresses") or []))


def place(host: Host, native_pcb: str, *, placement: Path | None = None, rooms: Path | None = None,
          pours: Path | None = None, dry_run: bool = False, log: Callable[[str], None] = lambda _line: None) -> dict[str, Any]:
    """Pull, bind, plan and (unless ``dry_run``) apply. Returns the summary :func:`format_place` prints."""
    if placement is None and rooms is None and pours is None:
        raise ValueError("etch board place needs --placement, --rooms and/or --pours (the files a compiled Board emits)")
    declared_moves, declared_rooms, declared_pours = _load(placement), _load(rooms), _load(pours)
    collections = host.pull(native_pcb)
    summary: dict[str, Any] = {"pcb": native_pcb, "dry_run": dry_run, "moves": [],
                               "rooms": {"create": [], "update": []}, "classes": {"create": [], "update": []},
                               "pours": {"create": [], "update": [], "adopt": [], "remove": [], "move": []}, "pour_order_changed": False,
                               "plan": None, "applied": False, "warnings": []}
    desired = copy.deepcopy(collections)
    state_moves: list[dict[str, str]] = []
    if declared_moves is not None:
        bound = bind_declared(collections, declared_moves)
        summary["warnings"] += check_on_board(collections, bound["moves"])
        for warning in summary["warnings"]:
            log("warning: " + warning)
        if bound["moves"]:
            summary["moves"] = apply_placement_moves(desired, bound)
            if declared_moves.get("routes"):
                # H256/ROUTEW1D: the copper declared with the moves rides in the same change set (one plan, one apply).
                carried = route_writer.declared_copper(collections.get("routes", []), declared_moves["routes"],
                                                       moved_pad_nets(collections, summary["moves"]))
                desired = route_writer.carry(desired, carried)
                summary["routes"] = [row["address"] for row in carried]
    if declared_rooms is not None:
        bound = bind_rooms(collections, declared_rooms)
        if bound["status"] == "planned":
            apply_room_plan(desired, bound)
            for key, edits in (("rooms", bound["rooms"]), ("classes", bound["component_classes"])):
                for edit in edits:
                    summary[key][edit["action"]].append(edit["name"])
    if declared_pours is not None:
        before = {row["address"]: row["spec"].get("name") for row in desired.get("polygons", [])}
        desired, bound = bind_pours(desired, declared_pours, owned=host.owned(native_pcb))
        names = {**before, **{row["address"]: row["spec"].get("name") for row in desired.get("polygons", [])}}
        summary["pours"] = {key: [names[a] for a in bound[field]] for key, field in
                            (("create", "created"), ("update", "updated"), ("adopt", "adopted"), ("remove", "removed"))}
        summary["pour_order_changed"] = bound["manager_changed"]
        labels = {(m["from"], m["to"]): f"{m.get('from_name', m['from'])} -> {m.get('to_name', m['to'])}"
                  for m in declared_pours.get("moved") or []}
        summary["pours"]["move"] = [labels.get((m["from"], m["to"]), f"{m['from']} -> {m['to']}") for m in bound["moved"]]
        state_moves = bound["moved"]
    if not (summary["moves"] or summary["pour_order_changed"]
            or any(summary[key][action] for key in ("rooms", "classes", "pours") for action in ("create", "update"))
            or summary["pours"]["adopt"] or summary["pours"]["remove"]):
        if summary["pours"]["move"]:
            log(("would move: " if dry_run else "moved: ") + ", ".join(summary["pours"]["move"]) + " (state only)")
            if not dry_run:
                summary["state_moved"] = host.move_state(native_pcb, state_moves)
            summary["applied"] = not dry_run
            return summary
        log("placement, rooms and pours already match")
        return summary
    summary["plan"] = host.plan(native_pcb, desired)
    log(f"planned: {summary['plan'].get('plan_id', summary['plan'].get('plan_hash'))}")
    if summary["pours"]["move"]:
        log("moved (state only, written by apply): " + ", ".join(summary["pours"]["move"]))
    if dry_run:
        return summary
    # BOARDFIX1 (AUTH1LIVE): a read-only PcbDoc is refused before any write (Altium raised a modal and hung the host).
    # Hosts that cannot tell (remote mode) leave it to design.pcb.apply's own PCBDOC_READ_ONLY guard.
    read_only = getattr(host, "read_only", None)
    if read_only is not None and read_only(native_pcb):
        raise ValueError(f"PCBDOC_READ_ONLY: {native_pcb} is read-only; clear the read-only attribute and apply again")
    # AUTH1 (crash recovery, BENCH1R retro item 7): the project state file's exact bytes before any write; a write
    # that fails or rolls back puts them back, so .etch/state.json never drifts from the rolled-back PcbDoc.
    snapshot = host.state_snapshot(native_pcb)
    applying = False
    try:
        if state_moves:
            # POUR-MOVED2 (Terraform parity): the plan above shows the move and writes nothing; apply writes the
            # state move (expected-hash guarded) in the same run as its board ops and re-plans against the moved
            # state (the plan binds the state serial).
            summary["state_moved"] = host.move_state(native_pcb, state_moves)
            summary["plan"] = host.plan(native_pcb, desired)
        applying = True
        summary["receipt"] = host.apply(native_pcb, desired, summary["plan"])
    except BaseException as error:
        _after_failed_write(host, native_pcb, snapshot, error, applying, log)
        raise
    summary["applied"] = True
    return summary


class ApplyNotStarted(ValueError):
    """A Host refused the apply before it sent anything to the Worker (nothing on the board can have changed)."""


#: ManagedBridgeError codes that say nothing about the Worker's write (the reply was lost, not a Worker answer).
#: JOB_RESTART_ROLLBACK_NEEDS_ATTENTION: the plugin restarted mid-job and left the written files as found;
#: WORKER_PROTOCOL_ERROR: the Worker's reply could not be decoded (AUTH1FIX3 S1b).
_UNKNOWN_OUTCOME_CODES = frozenset({"CONNECTION_ERROR", "HTTP_ERROR", "JOB_NOT_SUCCEEDED",
                                    "JOB_RESTART_ROLLBACK_NEEDS_ATTENTION", "WORKER_PROTOCOL_ERROR"})

STALE_STATE_NOTE = ("project state kept: the write may have committed on the host (no Worker reply says it rolled "
                    "back); re-read the board (`etch board place --dry-run`) before the next apply")

RESTORE_FAILED_NOTE = ("state.json may still hold bytes the rolled-back or never-started write left; re-read the board "
                       "(`etch board place --dry-run`) before the next apply")


#: STATERESTORE1: kept beside the project state file (remote mode: beside its client working copy) when a failed
#: write's state restore fails: the pre-apply state bytes and the journal that binds them to the rolled-back PcbDoc.
SNAPSHOT_FILE = "state.pre-apply.json"
JOURNAL_FILE = "state.restore-journal.json"
JOURNAL_SCHEMA = "org.etch.state-restore-journal"


def _sha256(data: bytes) -> str:
    return "sha256:" + hashlib.sha256(data).hexdigest()


def _digest(value: str | None) -> str | None:
    """A host or local sha256 in one form: lower case with the ``sha256:`` prefix."""
    if not value:
        return None
    value = value.lower()
    return value if value.startswith("sha256:") else "sha256:" + value


def _atomic_write(path: Path, data: bytes) -> None:
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_bytes(data)
    temporary.replace(path)


def _error_code(error: BaseException) -> str:
    payload = getattr(error, "payload", None)
    detail = payload.get("error", payload) if isinstance(payload, dict) else None
    code = detail.get("code") if isinstance(detail, dict) else None
    return str(code) if code else type(error).__name__


def keep_snapshot(host: Any, native_pcb: str, snapshot: bytes, error: BaseException) -> dict[str, Any]:
    """Writes the pre-apply state bytes and the restore journal (both atomic) beside the state file; returns the
    journal. The journal's PcbDoc hash is the rolled-back board the snapshot belongs to."""
    folder = Path(host.recovery_dir(native_pcb))
    folder.mkdir(parents=True, exist_ok=True)
    snapshot_path = folder / SNAPSHOT_FILE
    _atomic_write(snapshot_path, snapshot)
    journal = {"schema": JOURNAL_SCHEMA, "version": "1.0.0", "pcb": native_pcb, "state": host.state_location(native_pcb),
               "snapshot": str(snapshot_path), "snapshot_sha256": _sha256(snapshot),
               "state_sha256": _digest(host.state_sha256(native_pcb)), "pcbdoc_sha256": _digest(host.pcb_sha256(native_pcb)),
               "error_code": _error_code(error), "written_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
    _atomic_write(folder / JOURNAL_FILE, (json.dumps(journal, indent=2, sort_keys=True) + "\n").encode("utf-8"))
    return journal


def restore_snapshot(host: Any, native_pcb: str, *, snapshot: Path | None = None) -> dict[str, Any]:
    """`etch state restore`: writes the kept pre-apply state back, only when the snapshot bytes hash to the journal's
    snapshot_sha256 and the PcbDoc still hashes to the journal's rolled-back pcbdoc_sha256; else refuses with
    STATE_RESTORE_NO_JOURNAL / _SNAPSHOT_MISSING / _SNAPSHOT_MISMATCH / _PCBDOC_CHANGED and writes nothing."""
    folder = Path(host.recovery_dir(native_pcb))
    journal_path = folder / JOURNAL_FILE
    if not journal_path.is_file():
        raise ValueError(f"STATE_RESTORE_NO_JOURNAL: no restore journal at {journal_path}; one is kept only when a "
                         "place's state restore failed after the PcbDoc rolled back")
    journal = json.loads(journal_path.read_bytes())
    if journal.get("schema") != JOURNAL_SCHEMA or not journal.get("snapshot_sha256") or not journal.get("pcbdoc_sha256"):
        raise ValueError(f"STATE_RESTORE_NO_JOURNAL: {journal_path} is not an {JOURNAL_SCHEMA} journal with both hashes")
    source = Path(snapshot) if snapshot is not None else Path(journal["snapshot"])
    if not source.is_file():
        raise ValueError(f"STATE_RESTORE_SNAPSHOT_MISSING: no snapshot file at {source}; pass --snapshot <path> "
                         f"to a copy with {journal['snapshot_sha256']}")
    data = source.read_bytes()
    if _sha256(data) != journal["snapshot_sha256"]:
        raise ValueError(f"STATE_RESTORE_SNAPSHOT_MISMATCH: {source} hashes to {_sha256(data)}, the journal "
                         f"recorded {journal['snapshot_sha256']}; nothing written")
    current = _digest(host.pcb_sha256(native_pcb))
    if current != journal["pcbdoc_sha256"]:
        raise ValueError(f"STATE_RESTORE_PCBDOC_CHANGED: the PcbDoc hashes to {current}, the journal's rolled-back "
                         f"board was {journal['pcbdoc_sha256']}; the snapshot no longer matches it, nothing written. "
                         "Re-read the board (`etch board place --dry-run`) instead")
    warning = host.restore_state(native_pcb, data)
    journal_path.unlink()
    if source == folder / SNAPSHOT_FILE:
        source.unlink()
    return {"pcb": native_pcb, "restored": True, "state": journal.get("state"), "snapshot": str(source),
            "state_sha256": _sha256(data), "pcbdoc_sha256": current, "warnings": [warning] if warning else []}


def format_restore(summary: dict[str, Any]) -> list[str]:
    lines = [f"restored {summary['state']} from {summary['snapshot']} ({summary['state_sha256']})",
             f"PcbDoc unchanged since the rollback ({summary['pcbdoc_sha256']})"]
    return lines + [f"warning: {w}" for w in summary["warnings"]]


def _read_journal(journal_path: Path) -> dict[str, Any] | None:
    try:
        journal = json.loads(journal_path.read_bytes())
    except (OSError, ValueError):
        return None
    ok = isinstance(journal, dict) and journal.get("schema") == JOURNAL_SCHEMA
    return journal if ok and journal.get("snapshot_sha256") and journal.get("pcbdoc_sha256") else None


def restore_status(host: Any, native_pcb: str, *, snapshot: Path | None = None) -> dict[str, Any]:
    """STATERESTORE2 `etch state restore --status`: reads only. Journal present?, snapshot path + recorded and actual
    sha256, the journal's rolled-back PcbDoc hash against the current one, and what a restore would do (``restore``,
    ``refuse`` with the code :func:`restore_snapshot` would raise, or ``nothing`` without a journal)."""
    folder = Path(host.recovery_dir(native_pcb))
    journal_path = folder / JOURNAL_FILE
    journal = _read_journal(journal_path) if journal_path.is_file() else None
    source = Path(snapshot) if snapshot is not None else Path((journal or {}).get("snapshot") or folder / SNAPSHOT_FILE)
    actual = _sha256(source.read_bytes()) if source.is_file() else None
    current = _digest(host.pcb_sha256(native_pcb))
    journal = journal or {}
    matches = bool(journal) and current == journal.get("pcbdoc_sha256")
    if not journal:
        refusal = "STATE_RESTORE_NO_JOURNAL"
    elif actual is None:
        refusal = "STATE_RESTORE_SNAPSHOT_MISSING"
    elif actual != journal["snapshot_sha256"]:
        refusal = "STATE_RESTORE_SNAPSHOT_MISMATCH"
    else:
        refusal = None if matches else "STATE_RESTORE_PCBDOC_CHANGED"
    return {"pcb": native_pcb, "journal_present": journal_path.is_file(), "journal": str(journal_path),
            "journal_valid": bool(journal), "snapshot": str(source), "snapshot_present": actual is not None,
            "snapshot_sha256": actual, "journal_snapshot_sha256": journal.get("snapshot_sha256"),
            "pcbdoc_sha256": current, "journal_pcbdoc_sha256": journal.get("pcbdoc_sha256"), "pcbdoc_matches": matches,
            "state": journal.get("state") or host.state_location(native_pcb), "error_code": journal.get("error_code"),
            "written_at": journal.get("written_at"),
            "would": "nothing" if not journal_path.is_file() else ("refuse" if refusal else "restore"),
            "refusal": refusal}


def discard_snapshot(host: Any, native_pcb: str, *, yes: bool = False) -> dict[str, Any]:
    """STATERESTORE2 `etch state restore --discard`: lists the kept journal + default snapshot (path, sha256) and
    removes them only with ``yes``; the state file is never touched. Refuses with STATE_RESTORE_NO_JOURNAL when
    neither file is there."""
    folder = Path(host.recovery_dir(native_pcb))
    rows = [{"path": str(path), "sha256": _sha256(path.read_bytes())}
            for path in (folder / JOURNAL_FILE, folder / SNAPSHOT_FILE) if path.is_file()]
    if not rows:
        raise ValueError(f"STATE_RESTORE_NO_JOURNAL: nothing to discard in {folder}; no restore journal or "
                         "pre-apply snapshot is kept for this PcbDoc")
    if not yes:
        return {"pcb": native_pcb, "discarded": False, "would_remove": rows}
    for row in rows:
        Path(row["path"]).unlink()
    return {"pcb": native_pcb, "discarded": True, "removed": rows}


def format_status(status: dict[str, Any]) -> list[str]:
    if not status["journal_present"]:
        tail = f"; stray snapshot {status['snapshot']} ({status['snapshot_sha256']})" if status["snapshot_present"] else ""
        return [f"no restore journal for {status['pcb']} ({status['journal']}){tail}: nothing to restore"]
    lines = [f"journal {status['journal']} ({status['error_code']}, {status['written_at']})",
             f"snapshot {status['snapshot']}: " + (f"{status['snapshot_sha256']}, journal "
                                                    f"{status['journal_snapshot_sha256']}" if status["snapshot_present"]
                                                    else "missing"),
             f"PcbDoc {status['pcbdoc_sha256']}, journal {status['journal_pcbdoc_sha256']}"
             + (" (unchanged)" if status["pcbdoc_matches"] else " (changed)")]
    decision = (f"restore would write {status['state']}" if status["would"] == "restore"
                else f"restore would refuse: {status['refusal']}")
    return lines + [decision]


def format_discard(summary: dict[str, Any]) -> list[str]:
    rows = summary["removed"] if summary["discarded"] else summary["would_remove"]
    verb = "removed" if summary["discarded"] else "would remove"
    lines = [f"{verb} {row['path']} ({row['sha256']})" for row in rows]
    return lines if summary["discarded"] else lines + ["pass --yes to remove them (the state file is not touched)"]


def run_restore(bridge: Any, stager: Any, project: str, *, pcb: str | None = None, snapshot: Path | None = None,
                mode: str = "restore", yes: bool = False) -> dict[str, Any]:
    """CLI + MCP (etch_state) entry: the project resolver of ``etch board place``, then :func:`restore_snapshot`,
    :func:`restore_status` (mode ``status``) or :func:`discard_snapshot` (mode ``discard``)."""
    from . import etch_board
    _local_pcb, native_project, native_pcb = etch_board._resolve(bridge, stager, project, pcb)
    host = BridgeHost(bridge, stager.settings, native_project)
    if mode == "status":
        return restore_status(host, native_pcb, snapshot=snapshot)
    if mode == "discard":
        return discard_snapshot(host, native_pcb, yes=yes)
    return restore_snapshot(host, native_pcb, snapshot=snapshot)


def write_not_committed(error: BaseException) -> bool:
    """AUTH1FIX S1: True only when the failure proves the apply did not commit: a refusal before the apply call, or a
    Worker error reply (a refused or rolled-back job). Transport errors, client timeouts and Ctrl-C prove nothing."""
    if isinstance(error, ApplyNotStarted):
        return True
    from .managed_bridge import ManagedBridgeError
    if not isinstance(error, ManagedBridgeError):
        return False
    payload = error.payload if isinstance(error.payload, dict) else {}
    detail = payload.get("error", payload)
    code = detail.get("code") if isinstance(detail, dict) else None
    return bool(code) and code not in _UNKNOWN_OUTCOME_CODES and error.status not in (0, 502, 503, 504)


def _after_failed_write(host: Host, native_pcb: str, snapshot: bytes | None, error: BaseException, applying: bool,
                        log: Callable[[str], None]) -> None:
    """AUTH1FIX S1/S2/N2: put the state snapshot back when the write is known not to have committed, else keep the
    state and say it may be stale; a failing restore is attached to ``error`` (the original error is what raises)."""
    if applying and not write_not_committed(error):
        error.add_note(STALE_STATE_NOTE)
        log(STALE_STATE_NOTE)
        return
    try:
        warning = host.restore_state(native_pcb, snapshot)
    except Exception as restore_error:   # noqa: BLE001 - reported on the original error, which raises
        note = f"project state restore failed ({type(restore_error).__name__}: {restore_error}); {RESTORE_FAILED_NOTE}"
        if snapshot is not None and hasattr(host, "recovery_dir"):
            # STATERESTORE1: keep the pre-apply bytes + a journal so `etch state restore` can put them back later.
            try:
                journal = keep_snapshot(host, native_pcb, snapshot, error)
                note += (f"; pre-apply state kept at {journal['snapshot']} ({journal['snapshot_sha256']}); "
                         "`etch state restore <project>` writes it back while the PcbDoc is unchanged")
            except Exception as keep_error:   # noqa: BLE001 - the original error still raises
                note += f"; the pre-apply state could not be kept ({type(keep_error).__name__}: {keep_error})"
        error.add_note(note)
        log(note)
        return
    if warning:
        error.add_note(warning)
        log(warning)


def _n(count: int, word: str) -> str:
    return f"{count} {word}{'' if count == 1 else 's'}"


def format_place(summary: dict[str, Any]) -> list[str]:
    warnings = ["warning: " + warning for warning in summary.get("warnings") or []]
    parts = [_n(len(summary["moves"]), "move")] if summary["moves"] else []
    if (summary.get("pours") or {}).get("move"):
        parts.append(f"{_n(len(summary['pours']['move']), 'pour')} moved (state only)")
    for key, word in (("rooms", "room"), ("classes", "class"), ("pours", "pour")):
        for action, verb in (("create", "created"), ("update", "updated"), ("adopt", "adopted"), ("remove", "removed")):
            names = summary[key].get(action)
            if names:
                parts.append(f"{_n(len(names), word).replace('classs', 'classes')} {verb}")
    if summary.get("pour_order_changed"):
        parts.append("pour order updated")
    if not parts:
        return warnings + ["placement, rooms and pours already match"]
    lines = warnings + [("would change: " if summary["dry_run"] else "changed: ") + ", ".join(parts)]
    if summary["moves"]:
        lines.append("moved: " + ", ".join(summary["moves"]))
    if summary.get("routes"):
        lines.append("copper carried: " + ", ".join(summary["routes"]))
    plan = summary.get("plan") or {}
    if plan.get("plan_id"):
        lines.append(f"plan: {plan['plan_id']}" + ("" if summary["applied"] else " (apply with `etch board place` "
                                                     "without --dry-run)"))
    return lines


# REPOURFAULT1: design.pcb.apply's test-only fault points (DesignPcbStateActions.FaultPoints); the Worker refuses any other
# name with PCB_APPLY_FAULT_INVALID before a write. first-setter = after the 1st native setter; after-repour = after
# repour_overlap repoured >= 1 pour, before the save (PCB_APPLY_FAULT_NOT_REACHED when it repoured none).
FAULT_POINTS = ("first-setter", "after-repour")


class BridgeHost:
    """The real host: a full design.pcb.pull into a fresh host folder (mirrored into the client state folder in
    remote mode), the desired root built beside it with the pulled manifest's binding (uploaded in remote mode),
    design.pcb.plan, then design.pcb.apply by plan_id."""

    def __init__(self, bridge: Any, settings: Any, native_project: str | None = None, fault_after: str | None = None):
        self.bridge, self.settings, self.native_project = bridge, settings, native_project
        self.fault_after = fault_after  # test-only: the Worker's design.pcb.apply fault point (POURCONV1, FAULT_POINTS)
        self.root: Path | None = None
        self.host_root: str | None = None

    def _remote(self) -> bool:
        from . import etch_daily
        return not etch_daily._is_local(self.settings)

    def pull(self, native_pcb: str) -> dict[str, list[dict[str, Any]]]:
        from . import design_sparse, etch_daily
        stamp = time.strftime("%Y%m%dT%H%M%S", time.gmtime())
        stem = ntpath.splitext(ntpath.basename(native_pcb))[0]
        self.host_root = ntpath.join(ntpath.dirname(native_pcb), "_etch-place", f"{stem}.{stamp}.pull")
        self.bridge.call("design.pcb.pull", {"path": native_pcb, "output_directory": self.host_root})
        if self._remote():
            key = hashlib.sha1(self.host_root.encode("utf-8")).hexdigest()[:16]
            self.root = Path(self.settings.state_dir) / "pcb-roots" / key
            design_sparse.mirror(etch_daily.Stager(self.bridge, self.settings), self.host_root, self.root)
        else:
            self.root = Path(self.host_root)
        return design_sparse._collections(self.root)

    def read_only(self, native_pcb: str) -> bool:
        """Local mode: the PcbDoc exists and this process cannot write it. Remote mode: False (the host's
        design.pcb.apply refuses a read-only PcbDoc with PCBDOC_READ_ONLY before any Altium write)."""
        if self._remote():
            return False
        import os
        return os.path.isfile(native_pcb) and not os.access(native_pcb, os.W_OK)

    def owned(self, native_pcb: str) -> dict[str, dict[str, Any]]:
        """The pours the project state file owns (POUR-WRITE1D, H220): `<project dir>/.etch/state.json` beside the
        .PrjPcb (the Worker's default state path); read in place locally, downloaded by hash in remote mode. No file
        (or no project in remote mode) owns nothing."""
        from . import etch_daily, project_state
        if not self._remote():
            return project_state.rows(project_state.load(project_state.default_state_path(native_pcb)), "polygon")
        if not self.native_project:
            return {}
        native = ntpath.join(ntpath.dirname(self.native_project), project_state.STATE_DIRECTORY, project_state.STATE_FILE)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if digest is None:
            return {}
        key = hashlib.sha1(native.encode("utf-8")).hexdigest()[:16]
        target = Path(self.settings.state_dir) / "project-state" / key / project_state.STATE_FILE
        self.bridge.download_artifact(native, digest, target)
        return project_state.rows(project_state.load(target), "polygon")

    def move_state(self, native_pcb: str, moves: list[dict[str, str]]) -> str:
        """Re-address state rows (POUR-MOVED1) in the project state file the Worker reads; returns its new hash.
        Remote mode downloads it by hash and uploads the moved copy with that hash as the expected current one."""
        from . import etch_daily, project_state
        if not self._remote():
            path = project_state.default_state_path(native_pcb)
            return project_state.write(path, project_state.moved(project_state.load(path), moves))
        native = ntpath.join(ntpath.dirname(self.native_project), project_state.STATE_DIRECTORY, project_state.STATE_FILE)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if digest is None:
            raise ValueError(f"POUR_MOVED_UNKNOWN: no project state at {native}")
        key = hashlib.sha1(native.encode("utf-8")).hexdigest()[:16]
        target = Path(self.settings.state_dir) / "project-state" / key / project_state.STATE_FILE
        self.bridge.download_artifact(native, digest, target)
        written = project_state.write(target, project_state.moved(project_state.load(target), moves))
        self.bridge.upload_artifact(target, native, overwrite=True, expected_current_sha256=digest)
        return written

    def board_rules(self, native_pcb: str) -> dict[str, dict[str, Any]]:
        """Rule name -> project state row of the board rules etch created on this PcbDoc (AUTH2); same file and
        download path as owned(). No file (or no project in remote mode) records none."""
        from . import etch_daily, project_state
        pcb = ntpath.basename(native_pcb)
        if not self._remote():
            return project_state.board_rules(project_state.load(project_state.default_state_path(native_pcb)), pcb)
        if not self.native_project:
            return {}
        native, target = self._native_state(native_pcb)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if digest is None:
            return {}
        self.bridge.download_artifact(native, digest, target)
        return project_state.board_rules(project_state.load(target), pcb)

    def write_board_rules(self, native_pcb: str, created: list[dict[str, Any]], removed: list[str]) -> str | None:
        """Records the rules etch created and drops the rows of the rules it removed (AUTH2); returns the new state
        hash, None when nothing changed or (remote mode) there is no project to hold the state file. Remote mode
        uploads with the downloaded hash as the expected current one (a missing file is created)."""
        from . import etch_daily, project_state
        pcb = ntpath.basename(native_pcb)
        if not self._remote():
            path = project_state.default_state_path(native_pcb)
            before = project_state.load(path)
            after = project_state.with_board_rules(before, pcb, created, removed)
            return None if after == before else project_state.write(path, after)
        if not self.native_project:
            return None
        native, target = self._native_state(native_pcb)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if digest is not None:
            self.bridge.download_artifact(native, digest, target)
        before = project_state.load(target if digest is not None else None)
        after = project_state.with_board_rules(before, pcb, created, removed)
        if after == before:
            return None
        written = project_state.write(target, after)
        self.bridge.upload_artifact(target, native, overwrite=digest is not None, expected_current_sha256=digest)
        return written

    def _native_state(self, native_pcb: str) -> tuple[str, Path]:
        """Remote mode: the host state path and its local working copy in the client state folder."""
        from . import project_state
        native = ntpath.join(ntpath.dirname(self.native_project), project_state.STATE_DIRECTORY, project_state.STATE_FILE)
        key = hashlib.sha1(native.encode("utf-8")).hexdigest()[:16]
        return native, Path(self.settings.state_dir) / "project-state" / key / project_state.STATE_FILE

    def state_snapshot(self, native_pcb: str) -> bytes | None:
        """The project state file's exact bytes before a write (AUTH1); None when there is no file."""
        from . import etch_daily, project_state
        if not self._remote():
            path = project_state.default_state_path(native_pcb)
            return path.read_bytes() if path.is_file() else None
        if not self.native_project:
            return None
        native, target = self._native_state(native_pcb)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if digest is None:
            return None
        self.bridge.download_artifact(native, digest, target)
        return target.read_bytes()

    def _state_paths(self, native_pcb: str) -> tuple[str | None, Path]:
        """(host state path or None in local mode, local state file or remote working copy)."""
        from . import project_state
        if not self._remote() or not self.native_project:
            return None, project_state.default_state_path(native_pcb)
        return self._native_state(native_pcb)

    def recovery_dir(self, native_pcb: str) -> Path:
        """STATERESTORE1: the folder of the state file (remote: of its client working copy)."""
        return self._state_paths(native_pcb)[1].parent

    def state_location(self, native_pcb: str) -> str:
        native, local = self._state_paths(native_pcb)
        return native or str(local)

    def _sha256_of(self, native: str | None, local: Path) -> str | None:
        from . import etch_daily
        if native is not None and self._remote():
            return etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        return "sha256:" + hashlib.sha256(local.read_bytes()).hexdigest() if local.is_file() else None

    def state_sha256(self, native_pcb: str) -> str | None:
        return self._sha256_of(*self._state_paths(native_pcb))

    def pcb_sha256(self, native_pcb: str) -> str | None:
        remote = self._remote() and bool(self.native_project)
        return self._sha256_of(native_pcb if remote else None, Path(native_pcb))

    def restore_state(self, native_pcb: str, snapshot: bytes | None) -> str | None:
        """Puts the snapshot bytes back (AUTH1): byte-identical, nothing written when the file already holds them;
        a state file the failed write created where none was is removed (locally) or left with a warning (host)."""
        from . import etch_daily, project_state
        if not self._remote():
            path = project_state.default_state_path(native_pcb)
            if snapshot is None:
                path.unlink(missing_ok=True)
            elif not path.is_file() or path.read_bytes() != snapshot:
                temporary = path.with_name(path.name + ".restore")
                temporary.write_bytes(snapshot)
                temporary.replace(path)
            return
        if not self.native_project:
            return
        native, target = self._native_state(native_pcb)
        digest = etch_daily.Stager(self.bridge, self.settings).remote_sha256(native)
        if snapshot is None or digest is None:
            if digest is not None:
                # N2: returned so place() puts it on the raised error and the log, not only the logging module.
                return (f"project state {native} was created by the failed write and is left (no host delete route); "
                        "check it before the next apply")
            return None
        if digest.lower() == "sha256:" + hashlib.sha256(snapshot).hexdigest() or digest.lower() == hashlib.sha256(snapshot).hexdigest():
            return None
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(snapshot)
        self.bridge.upload_artifact(target, native, overwrite=True, expected_current_sha256=digest)
        return None

    def plan(self, native_pcb: str, collections: dict[str, list[dict[str, Any]]]) -> dict[str, Any]:
        from . import design_sparse, etch_daily
        from .design_merkle import build_bundle, read_root_document
        from .etch_board import _result
        assert self.root is not None and self.host_root is not None, "pull first"
        manifest_path = self.root / "manifest.json"
        manifest = json.loads(manifest_path.read_bytes())
        source = {key: manifest[key] for key in ("document_kind", "document_id", "native", "policy_hash")}
        source["collections"] = collections
        source["loss_report"] = read_root_document(manifest_path, self.root, "loss")
        source["assets"] = read_root_document(manifest_path, self.root, "assets")
        local = self.root.with_name(self.root.name + ".desired")
        if local.exists():
            import shutil
            shutil.rmtree(local)
        built = build_bundle(source, local)["manifest"]
        desired = self.host_root.removesuffix(".pull") + ".desired"
        if self._remote():
            design_sparse.upload_root(etch_daily.Stager(self.bridge, self.settings), local, desired)
        else:
            desired = str(local)
        from .schema_migrations import REGISTRY_FINGERPRINT
        # design.pcb.plan requires the observed root (the pull's host folder; the local pull root in local mode)
        # and this client's migration registry, as design_sparse.plan_options adds them for `etch plan`.
        observed = self.host_root if self._remote() else str(self.root)
        reply = _result(self.bridge.call("design.pcb.plan", {
            "path": native_pcb, "desired_bundle_path": desired, "observed_bundle_path": observed,
            "migration_registry_fingerprint": REGISTRY_FINGERPRINT}))
        summary = reply.get("plan_summary") or {}
        return {"plan_id": reply.get("plan_id"), "plan_hash": summary.get("plan_hash") or reply.get("plan_hash"),
                "operations": summary.get("operations"), "blockers": summary.get("blockers"),
                "desired_bundle_path": desired, "content_hash": built.get("content_hash")}

    def apply(self, native_pcb: str, collections: dict[str, list[dict[str, Any]]], planned: dict[str, Any]) -> dict[str, Any]:
        from .etch_board import _result
        if not planned.get("plan_id"):
            raise ApplyNotStarted("design.pcb.plan returned no plan_id; apply it with `etch apply` from the plan reply")
        params: dict[str, Any] = {"plan_id": planned["plan_id"]}
        if self.fault_after:
            params["fault_after"] = self.fault_after  # test-only; absent = not sent
        reply = _result(self.bridge.call("design.pcb.apply", params))
        return {key: reply.get(key) for key in ("receipt_path", "status", "plan_binding") if key in reply}


def run(bridge: Any, stager: Any, project: str, *, pcb: str | None = None, placement: Path | None = None,
        rooms: Path | None = None, pours: Path | None = None, dry_run: bool = False, log: Callable[[str], None] = lambda _line: None,
        fault_after: str | None = None) -> dict[str, Any]:
    """CLI/MCP entry: the same project resolver as ``etch board apply`` (local .PrjPcb staged and pulled back after
    apply; a host .PrjPcb used in place)."""
    from . import etch_board, etch_daily
    local_pcb, native_project, native_pcb = etch_board._resolve(bridge, stager, project, pcb)
    summary = place(BridgeHost(bridge, stager.settings, native_project, fault_after=fault_after), native_pcb, placement=placement, rooms=rooms,
                    pours=pours, dry_run=dry_run, log=log)
    if summary["applied"] and local_pcb is not None:
        summary["pulled"] = etch_daily.pull_project(stager, Path(project))
    return summary

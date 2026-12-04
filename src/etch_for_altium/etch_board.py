"""``etch board pull`` / ``etch board apply``: a PcbDoc's board setup as an editable JSON file.

The file (``<PcbDoc stem>.board-setup.json`` beside the PcbDoc) holds the stackup, design rules,
net/component classes, impedance profiles and drill pairs in the input shapes of the typed host
writers. ``apply`` reads the board again, compares section by section and calls only the writers
whose section changed:

* stackup -> ``pcb.stackup.apply`` (materials/thicknesses; the layer topology must match)
* rules -> ``pcb.rules.apply`` (changed/new rules replaced, rules missing from the file removed)
* classes -> ``pcb.connectivity.plan``/``apply`` (upserts; classes are never deleted)
* impedance profiles -> ``pcb.impedance.apply`` (upserts; profiles are never deleted)
* drill pairs -> ``pcb.drill_pairs.apply`` (replace)

Rules of kinds the writer does not support are listed under ``unmanaged_rules`` for reference
and never touched.
"""
from __future__ import annotations

import json
from pathlib import Path
from typing import Callable

from . import etch_daily
from .managed_bridge import ManagedBridge

SCHEMA = "org.etch.board-setup"
SECTIONS = ("stackup", "rules", "classes", "impedance_profiles", "drill_pairs")


def _result(value: dict) -> dict:
    return value.get("result", value)


def default_file(pcb: Path) -> Path:
    return pcb.with_name(pcb.stem + ".board-setup.json")


def to_file(inspected: dict, pcb_name: str) -> dict:
    """The file document from a ``pcb.board_setup.inspect`` result."""
    return {"schema": SCHEMA, "version": inspected.get("version", "1.0.0"), "pcb": pcb_name,
            **{section: inspected.get(section) or [] for section in SECTIONS},
            "unmanaged_rules": inspected.get("unmanaged_rules") or []}


def _by(rows: list[dict], key: str = "name") -> dict[str, dict]:
    return {str(row[key]): row for row in rows}


def same(a, b, key: str = "") -> bool:
    """Equal up to what a native save/reopen changes: ``*_nm`` values within 10 nm (the writers' own
    readback tolerance), int/float spelling, and member order of classes."""
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(same(a[k], b[k], k) for k in a)
    if isinstance(a, list) and isinstance(b, list):
        if key == "members":
            a, b = sorted(a), sorted(b)
        return len(a) == len(b) and all(same(x, y, key) for x, y in zip(a, b))
    if isinstance(a, (int, float)) and isinstance(b, (int, float)) and not isinstance(a, bool) and not isinstance(b, bool):
        return abs(a - b) <= (10 if key.endswith("_nm") else 1e-9)
    return a == b


def _profile(row: dict) -> dict:
    return {key: value for key, value in row.items() if key != "uniform" and value is not None}


def plan(current: dict, desired: dict) -> dict:
    """Per-section writer calls that turn ``current`` into ``desired`` (both file-shaped)."""
    changes: dict = {"warnings": []}
    if desired.get("stackup") and not same(desired["stackup"], current.get("stackup")):
        if [layer.get("name") for layer in desired["stackup"]] != [layer.get("name") for layer in current["stackup"]]:
            raise ValueError("stackup layer names/count differ from the board: the typed writer only edits materials and "
                             "thicknesses; change the topology from a reviewed PcbDoc template (pcb.initialize)")
        changes["stackup"] = desired["stackup"]
    old_rules, new_rules = _by(current.get("rules") or []), _by(desired.get("rules") or [])
    write = [rule for name, rule in new_rules.items() if not same(old_rules.get(name), rule)]
    remove = sorted(set(old_rules) - set(new_rules))
    if write or remove:
        changes["rules"] = {"write": write, "remove": remove}
    old_classes = _by(current.get("classes") or [])
    upserts = [row for row in desired.get("classes") or [] if not same(old_classes.get(row["name"]), row)]
    if upserts:
        changes["classes"] = upserts
    dropped = sorted(set(old_classes) - set(_by(desired.get("classes") or [])))
    if dropped:
        changes["warnings"].append(f"classes are not deleted by etch board apply: {', '.join(dropped)}")
    old_profiles = {name: _profile(row) for name, row in _by(current.get("impedance_profiles") or []).items()}
    profiles = [_profile(row) for row in desired.get("impedance_profiles") or [] if not same(old_profiles.get(row["name"]), _profile(row))]
    if profiles:
        changes["impedance_profiles"] = profiles
    dropped = sorted(set(old_profiles) - set(_by(desired.get("impedance_profiles") or [])))
    if dropped:
        changes["warnings"].append(f"impedance profiles are not deleted by etch board apply: {', '.join(dropped)}")
    if "drill_pairs" in desired and not same(desired["drill_pairs"], current.get("drill_pairs")):
        changes["drill_pairs"] = desired["drill_pairs"]
    return changes


def find_pcbdoc(local: Path, pcb: str | None, verb: str = "etch board") -> Path:
    """The local PcbDoc of a .PrjPcb: from the documents it declares (subfolders included).

    ``pcb`` picks one by file name or project-relative path (case-insensitive); errors list the PcbDocs found.
    """
    declared = [rel for rel in etch_daily._project_documents(local) if rel.lower().endswith(".pcbdoc")]
    if pcb:
        wanted = pcb.replace("\\", "/").strip("/").lower()
        found = [rel for rel in declared if rel.lower() == wanted or Path(rel).name.lower() == wanted]
    else:
        found = declared
    listing = ", ".join(declared) or "none"
    if len(found) != 1:
        what = f"no PcbDoc matches --pcb {pcb}" if pcb and not found else \
            f"{len(found)} PcbDoc files {'match --pcb ' + pcb if pcb else 'are declared'}"
        raise ValueError(f"{local.name}: {what} (declared PcbDocs: {listing}); pick one with --pcb NAME.PcbDoc "
                         f"or a project-relative path ({verb})")
    path = (local.parent / found[0]).resolve()
    if not path.is_file():
        raise ValueError(f"{local.name} declares {found[0]}, but {path} does not exist")
    return path


def _resolve(stager: etch_daily.Stager, project: str, pcb: str | None, *,
             allow_missing_libraries: bool = False) -> tuple[Path, str, str]:
    """(local PcbDoc, host project, host PcbDoc) for a local .PrjPcb, staging it.

    ``allow_missing_libraries`` (read-only pull) stages without a locally missing library and warns;
    ``apply`` mutates the board and stays strict.
    """
    local = Path(project).expanduser().resolve()
    if local.suffix.lower() != ".prjpcb":
        raise ValueError("etch board takes the local .PrjPcb (use --pcb when it has several PcbDocs)")
    local_pcb = find_pcbdoc(local, pcb)
    staged = etch_daily.stage_project(stager, local, allow_missing_libraries=allow_missing_libraries)
    return local_pcb, staged["project"], etch_daily.slot_path(stager.settings, local_pcb)


def pull(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
         out: Path | None = None) -> dict:
    local_pcb, _native_project, native_pcb = _resolve(stager, project, pcb, allow_missing_libraries=True)
    document = to_file(_result(bridge.call("pcb.board_setup.inspect", {"path": native_pcb})), local_pcb.name)
    target = out or default_file(local_pcb)
    target.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    return {"file": str(target), **{section: len(document[section]) for section in SECTIONS},
            "unmanaged_rules": len(document["unmanaged_rules"])}


def apply(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
          setup: Path | None = None, dry_run: bool = False, log: Callable[[str], None] = lambda _line: None) -> dict:
    local_pcb, _native_project, native_pcb = _resolve(stager, project, pcb)
    setup = setup or default_file(local_pcb)
    desired = json.loads(setup.read_text(encoding="utf-8"))
    if desired.get("schema") != SCHEMA:
        raise ValueError(f"{setup} is not an {SCHEMA} file (etch board pull writes one)")
    current = to_file(_result(bridge.call("pcb.board_setup.inspect", {"path": native_pcb})), local_pcb.name)
    changes = plan(current, desired)
    summary: dict = {"file": str(setup), "pcb": native_pcb, "dry_run": dry_run, "warnings": changes.pop("warnings"),
                     "changes": {section: _count(section, value) for section, value in changes.items()}, "applied": []}
    if dry_run or not changes:
        return summary

    def sha() -> str:
        digest = stager.remote_sha256(native_pcb)
        if digest is None:
            raise ValueError(f"{native_pcb} is not on the host")
        return digest

    if "stackup" in changes:
        bridge.call("pcb.stackup.apply", {"path": native_pcb, "expected_sha256": sha(), "layers": changes["stackup"]})
        summary["applied"].append("stackup")
        log("stackup applied")
    if "rules" in changes:
        params = {"path": native_pcb, "expected_sha256": sha(), "allow_replace": True, "rules": changes["rules"]["write"]}
        if changes["rules"]["remove"]:
            params["remove"] = changes["rules"]["remove"]
        bridge.call("pcb.rules.apply", params)
        summary["applied"].append("rules")
        log(f"rules: {len(changes['rules']['write'])} written, {len(changes['rules']['remove'])} removed")
    if "classes" in changes:
        expected = sha()
        planned = _result(bridge.call("pcb.connectivity.plan", {"path": native_pcb, "expected_sha256": expected,
                                                                "operations": changes["classes"]}))
        bridge.call("pcb.connectivity.apply", {"path": native_pcb, "expected_sha256": expected,
                                               "expected_plan_hash": planned["plan_hash"], "operations": changes["classes"]})
        summary["applied"].append("classes")
        log(f"classes: {len(changes['classes'])} upserted")
    if "impedance_profiles" in changes:
        native_hash = _result(bridge.call("pcb.inspect", {"path": native_pcb}))["native_state_hash"]
        bridge.call("pcb.impedance.apply", {"path": native_pcb, "expected_native_hash": native_hash,
                                            "profiles": changes["impedance_profiles"]})
        summary["applied"].append("impedance_profiles")
        log(f"impedance profiles: {len(changes['impedance_profiles'])} written")
    if "drill_pairs" in changes:
        bridge.call("pcb.drill_pairs.apply", {"path": native_pcb, "expected_sha256": sha(), "mode": "replace",
                                              "allow_replace": True, "pairs": changes["drill_pairs"]})
        summary["applied"].append("drill_pairs")
        log("drill pairs replaced")
    summary["pulled"] = etch_daily.pull_project(stager, Path(project))
    return summary


def _count(section: str, value) -> int | dict:
    if section == "rules":
        return {"write": len(value["write"]), "remove": len(value["remove"])}
    return len(value) if isinstance(value, list) else 1


def format_apply(summary: dict) -> list[str]:
    if not summary["changes"]:
        return ["board setup already matches " + summary["file"]] + [f"warning: {line}" for line in summary["warnings"]]
    verb = "would change" if summary["dry_run"] else "changed"
    lines = [f"{verb}: " + ", ".join(f"{section} {value}" for section, value in summary["changes"].items())]
    lines += [f"warning: {line}" for line in summary["warnings"]]
    return lines

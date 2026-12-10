"""Per-family Altium qualification records and the maintainer known-good list.

Writes in an etch action family are allowed on the running Altium build only when a qualification record covers
that family. A record comes from one of three places:

- ``selftest``: ``etch upgrade check`` passed on this exact Altium build;
- ``maintainer``: the signed known-good list (``etch-altium-compat.json`` + ``.sig``, Ed25519 with the update key)
  names this etch version and this Altium build; it ships inside etch and the daily ``etch update check`` fetches
  the newest copy from the release;
- ``manual``: the user qualified the family themselves (``etch upgrade qualify --manual --reason ...``).

The records live in ``altium-qualification.json`` beside the plugin's canary receipt
(``%ProgramData%\\Etch\\Plugin\\upgrade-gate\\`` on the Altium machine, ``...\\instances\\<id>\\upgrade-gate\\`` for
a named instance), so the plugin reads the same file. A client that is not on the Altium machine (remote mode)
keeps its copy under ``<state_dir>/upgrade/``. ``ETCH_QUALIFICATION_FILE`` overrides the path.

A record applies only when its ``altium_version`` and every entry of its ``modules_sha256`` equal the running
Altium. Writes are atomic (temp file + rename), JSON with sorted keys. Records are appended and never dropped
silently; only ``revoke_manual`` removes records, and only the user's own manual ones for the running build.
"""
from __future__ import annotations

import base64
import getpass
import hashlib
import json
import os
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Iterable, Mapping

from . import __version__, ed25519_verify
from . import etch_product as product

SCHEMA = "org.etch.altium-qualification"
FILE_NAME = "altium-qualification.json"
LIST_SCHEMA = "org.etch.altium-compat"
LIST_ASSET = "etch-altium-compat.json"
LIST_SIGNATURE = LIST_ASSET + ".sig"
#: The bundled copy: package data next to the update key (absent in a build that ships none).
BUNDLED_LIST = "config/" + LIST_ASSET
KINDS = ("maintainer", "selftest", "manual")
#: Which record wins when several cover a family (shown by status and doctor).
_RANK = {kind: rank for rank, kind in enumerate(KINDS)}
PATH_ENV = "ETCH_QUALIFICATION_FILE"
MAX_LIST_BYTES = 4 << 20


class CompatError(ValueError):
    """A refusal with a stable code and a one-line hint (printed by the CLI like any other etch error)."""

    def __init__(self, code: str, message: str, hint: str | None = None):
        super().__init__(message)
        self.code, self.hint = code, hint


# --------------------------------------------------------------------------- where the records live

def qualification_path(settings: Any = None, env: Mapping[str, str] | None = None) -> Path:
    """``altium-qualification.json``: beside the plugin's canary receipt in local mode, else in the client state."""
    env = os.environ if env is None else env
    if env.get(PATH_ENV):
        return Path(env[PATH_ENV]).expanduser()
    if settings is None:
        from . import etch_daily
        settings = etch_daily._settings_or_none()
    if getattr(settings, "mode", "remote") == "local":
        from . import etch_platform
        server = getattr(settings, "server_config", None)
        root = (Path(server).parent if server else
                etch_platform.server_config_path(getattr(settings, "instance_id", "default") or "default", env).parent)
        return root / "upgrade-gate" / FILE_NAME
    state = getattr(settings, "state_dir", None)
    if state is None:
        from . import etch_platform
        state = etch_platform.cache_dir(env)
    return Path(state) / "upgrade" / FILE_NAME


def _resolve(path: Path | None) -> Path:
    return Path(path) if path is not None else qualification_path()


def _now() -> str:
    return datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def user_name() -> str:
    try:
        return getpass.getuser()
    except (OSError, KeyError, ImportError):
        return os.environ.get("USERNAME") or os.environ.get("USER") or "unknown"


def atomic_write_json(path: Path, data: Any) -> None:
    """Write ``data`` as sorted JSON through a temp file in the same folder and an atomic rename."""
    path.parent.mkdir(parents=True, exist_ok=True)
    handle, temp = tempfile.mkstemp(prefix=path.name + ".", suffix=".tmp", dir=path.parent)
    try:
        with os.fdopen(handle, "w", encoding="utf-8") as out:
            json.dump(data, out, indent=2, sort_keys=True)
            out.write("\n")
        os.replace(temp, path)
    except BaseException:
        Path(temp).unlink(missing_ok=True)
        raise


# --------------------------------------------------------------------------- qualification records

def load_records(path: Path | None = None) -> list[dict]:
    """Every record in the file ([] when it does not exist). A broken file is an error, never an empty list."""
    path = _resolve(path)
    try:
        text = path.read_text(encoding="utf-8")
    except FileNotFoundError:
        return []
    try:
        data = json.loads(text)
    except ValueError as exc:
        raise CompatError("ALTIUM_QUALIFICATION_UNREADABLE", f"{path} is not valid JSON: {exc}",
                          f"fix or move the file aside; etch never rewrites a file it cannot read") from None
    if not isinstance(data, dict) or data.get("schema") != SCHEMA or not isinstance(data.get("records"), list):
        raise CompatError("ALTIUM_QUALIFICATION_UNREADABLE", f"{path} is not an {SCHEMA} document",
                          "fix or move the file aside; etch never rewrites a file it cannot read")
    return [record for record in data["records"] if isinstance(record, dict)]


def _save(records: list[dict], path: Path) -> None:
    atomic_write_json(path, {"schema": SCHEMA, "version": 1, "records": records})


def _build(build: Mapping[str, Any]) -> tuple[str, dict[str, str]]:
    version = str(build.get("altium_version") or "")
    modules = build.get("modules_sha256")
    if not version or not isinstance(modules, dict) or not modules:
        raise CompatError("ALTIUM_BUILD_UNKNOWN", "the running Altium build (version + module hashes) is unknown",
                          "the plugin reports it at /v1/altium-compat; update the etch plugin (`etch setup`)")
    return version, {str(k): str(v).lower() for k, v in modules.items()}


def normal_families(families: Iterable[str]) -> list[str]:
    """Sorted unique family names; ``["*"]`` when the wildcard is among them."""
    names = sorted({str(family).strip() for family in families if str(family).strip()})
    if not names:
        raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", "name at least one family (or --all)")
    return ["*"] if "*" in names else names


def append_record(kind: str, families: Iterable[str], by: str, reason: str | None, evidence: Any, *,
                  build: Mapping[str, Any], etch_version: str | None = None, path: Path | None = None,
                  at: str | None = None) -> dict:
    """Append one record for ``build`` (``{altium_version, modules_sha256}``) and return it."""
    if kind not in KINDS:
        raise CompatError("ALTIUM_QUALIFICATION_KIND", f"unknown qualification kind {kind!r} (one of {', '.join(KINDS)})")
    families = normal_families(families)
    if kind == "manual" and not (reason or "").strip():
        raise CompatError("ALTIUM_QUALIFICATION_REASON", "a manual qualification needs --reason \"...\"")
    version, modules = _build(build)
    if not product.altium_supported(version):
        raise CompatError("ALTIUM_UNSUPPORTED", f"Altium {version} is not supported by this etch (needs "
                          f"{product.ALTIUM_MINIMUM_SUPPORTED} or newer); nothing was recorded")
    path = _resolve(path)
    records = load_records(path)
    record = {"kind": kind, "altium_version": version, "modules_sha256": modules,
              "etch_version": etch_version or __version__, "families": families, "at": at or _now(),
              "by": by, "reason": reason or "", "evidence": evidence}
    records.append(record)
    _save(records, path)
    return record


def applies(record: Mapping[str, Any], altium_version: str, modules_sha256: Mapping[str, str]) -> bool:
    """True when ``record`` names this Altium version and every module hash it lists matches the running one."""
    modules = record.get("modules_sha256")
    if record.get("altium_version") != altium_version or not isinstance(modules, dict) or not modules:
        return False
    running = {str(k): str(v).lower() for k, v in modules_sha256.items()}
    return all(running.get(str(name)) == str(sha).lower() for name, sha in modules.items())


def records_for(altium_version: str, modules_sha256: Mapping[str, str], *, records: list[dict] | None = None,
                path: Path | None = None) -> list[dict]:
    """The records that apply to the running Altium build."""
    records = load_records(path) if records is None else records
    return [record for record in records if applies(record, altium_version, modules_sha256)]


def family_qualification(records: Iterable[Mapping[str, Any]], families: Iterable[str]) -> dict[str, dict | None]:
    """``{family: best record or None}`` (maintainer before selftest before manual), the plugin's rule: a record
    qualifies the Altium build it names, whichever etch version wrote it."""
    ordered = sorted(records, key=lambda record: _RANK.get(str(record.get("kind")), 99))
    result: dict[str, dict | None] = {}
    for family in families:
        result[family] = next((dict(record) for record in ordered
                               if "*" in (record.get("families") or []) or family in (record.get("families") or [])),
                              None)
    return result


def revoke_split(records: Iterable[Mapping[str, Any]], families: Iterable[str] | None) -> tuple[list[dict], list[dict]]:
    """Split manual records into (removed, kept) for a revoke scoped to ``families`` (None = every family). A record
    goes only when ALL its families are named; a wildcard record or one that also covers other families stays."""
    scope = None if families is None else {f for f in families}
    removed: list[dict] = []
    kept: list[dict] = []
    for record in records:
        covered = set(record.get("families") or [])
        (removed if scope is None or (covered and "*" not in covered and covered <= scope) else kept).append(dict(record))
    return removed, kept


def record_id(record: Mapping[str, Any]) -> str:
    """A stable id for one record: its own ``id`` when it has one, else ``<at>-<8 hex>`` (the hash covers kind, by,
    families and reason, so two records written in the same second still differ when their content does)."""
    own = record.get("id")
    if isinstance(own, str) and own.strip():
        return own.strip()
    content = {key: record.get(key) for key in ("kind", "by", "families", "reason")}
    digest = hashlib.sha256(json.dumps(content, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()
    return f"{record.get('at') or 'unknown'}-{digest[:8]}"


def select_records(candidates: Iterable[Mapping[str, Any]], selectors: Iterable[str] | None, *,
                   outside: Iterable[Mapping[str, Any]] = ()) -> list[dict]:
    """The ``candidates`` named by ``selectors`` (a record id or a recorded-at timestamp naming exactly one record);
    every candidate when ``selectors`` is empty. An id that names no candidate (or more than one) is refused with the
    list of ids, so a revoke never removes more than was named."""
    candidates = [dict(r) for r in candidates]
    wanted = [str(s).strip() for s in (selectors or []) if str(s).strip()]
    if not wanted:
        return candidates
    available = ", ".join(record_id(r) for r in candidates) or "none"
    outside_ids = {record_id(r) for r in outside} | {str(r.get("at")) for r in outside}
    chosen: list[dict] = []
    for selector in wanted:
        hits = [r for r in candidates if record_id(r) == selector] or [r for r in candidates if r.get("at") == selector]
        if len(hits) != 1:
            if not hits and selector in outside_ids:
                why = f"record {selector} is not removed by this revoke (it covers families outside the scope)"
            elif hits:
                why = f"{selector} names {len(hits)} records; use the record id"
            else:
                why = f"unknown record {selector}"
            raise CompatError("ALTIUM_QUALIFICATION_RECORD", why, f"records this revoke can remove: {available}")
        if all(record_id(c) != record_id(hits[0]) for c in chosen):
            chosen.append(hits[0])
    return chosen


def revoke_manual(build: Mapping[str, Any], *, by: str | None = None, path: Path | None = None,
                  families: Iterable[str] | None = None, records: Iterable[str] | None = None) -> list[dict]:
    """Remove the manual records of ``by`` (this OS user) for the running build, only those whose families are all in
    ``families`` when given (None = every family) and, when ``records`` (ids or recorded-at values) is given, only
    those; returns the removed records."""
    version, modules = _build(build)
    by = by or user_name()
    path = _resolve(path)
    records_all = load_records(path)
    mine = [r for r in records_all if r.get("kind") == "manual" and r.get("by") == by and applies(r, version, modules)]
    scope = None if families is None else list(families)
    in_scope = [r for r in mine if revoke_split([r], scope)[0]]
    named = {record_id(r) for r in select_records(in_scope, records)}
    gone = {id(r) for r in in_scope if record_id(r) in named}
    removed = [r for r in mine if id(r) in gone]
    if removed:
        _save([r for r in records_all if id(r) not in gone], path)
    return removed


def _brief(record: Mapping[str, Any]) -> dict:
    return {"id": record_id(record), **{key: record.get(key) for key in ("families", "at", "reason", "etch_version")}}


# --------------------------------------------------------------------------- the running Altium (plugin probe summary)

def probe(bridge: Any) -> dict:
    """The plugin's compatibility summary (``GET /v1/altium-compat``); CompatError when the plugin predates it."""
    from .managed_bridge import ManagedBridgeError
    try:
        data = bridge.altium_compat()
    except ManagedBridgeError as exc:
        error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
        code = (error or {}).get("code") if isinstance(error, dict) else None
        if exc.status in (404, 405) or code in ("NOT_FOUND", "UNKNOWN_ROUTE", "ROUTE_NOT_FOUND", "UNKNOWN_ACTION"):
            raise CompatError("ALTIUM_COMPAT_UNAVAILABLE", "the etch plugin is too old for the compatibility check",
                              "install the matching etch plugin on the Altium machine (`etch setup`)") from None
        raise
    data = data.get("result", data) if isinstance(data, dict) else {}
    if not isinstance(data, dict) or data.get("schema") != "org.etch.altium-probe":
        raise CompatError("ALTIUM_COMPAT_UNAVAILABLE", "the etch plugin answered /v1/altium-compat without a probe result",
                          "install the matching etch plugin on the Altium machine (`etch setup`)")
    return data


def hint(altium_version: str, family: str | None = None) -> str:
    """The one-line hint for an unqualified family (doctor, CLI, MCP and job warnings)."""
    return (f"Altium {altium_version} is new for etch: run `etch upgrade check` (self test) or "
            f"`etch upgrade qualify --manual --family {family or '<family>'} --reason \"...\"`, "
            "or wait for the maintainer list (`etch update check`)")


def _plugin_answers(summary: Mapping[str, Any]) -> bool:
    """True when the plugin's summary carries a qualification per family (every plugin since contract B)."""
    families = summary.get("families") or {}
    return bool(families) and all(isinstance(value, Mapping) and value.get("qualification") for value in families.values())


def family_states(summary: Mapping[str, Any], records: list[dict] | None, *, records_are_plugins: bool = True
                  ) -> dict[str, dict]:
    """``{family: {"qualification", "at", "by"}}`` as the plugin enforces it. The plugin's own answer wins; client
    records are laid over it only when they are the plugin's file (local mode, explicit path) or the plugin gives no
    answer. In remote mode the client file is per user and shared by every instance and etch version, so it must not
    speak for one instance."""
    version = str(summary.get("altium_version") or "?")
    families = summary.get("families") or {}
    states = {name: {"qualification": str((value or {}).get("qualification") or "unqualified"),
                     "at": (value or {}).get("record_at"), "by": None} for name, value in families.items()}
    if records is None or not summary.get("modules_sha256") or (not records_are_plugins and _plugin_answers(summary)):
        return states
    local = family_qualification(records_for(version, summary["modules_sha256"], records=records), families)
    for name in families:
        best = local[name]
        if best:
            states[name] = {"qualification": str(best.get("kind")), "at": best.get("at"), "by": best.get("by")}
    return states


def summary_line(summary: Mapping[str, Any], records: list[dict] | None = None, *,
                 records_are_plugins: bool = True) -> tuple[str, str, str]:
    """``(status, detail, hint)`` for doctor and status: API compatibility + write qualification of the build."""
    version = str(summary.get("altium_version") or "?")
    counts = summary.get("counts") or {}
    actions = summary.get("actions") or {}
    total = len(actions) if actions else sum(int(counts.get(k) or 0) for k in ("compatible", "incompatible", "unverified"))
    usable = total - int(counts.get("incompatible") or 0)
    states = {name: value["qualification"]
              for name, value in family_states(summary, records, records_are_plugins=records_are_plugins).items()}
    qualified = [name for name, state in states.items() if state != "unqualified"]
    kinds = sorted({states[name] for name in qualified}, key=lambda kind: _RANK.get(kind, 99))
    smoke = smoke_only_kinds(records_for(version, summary.get("modules_sha256") or {}, records=records)
                             if records is not None and summary.get("modules_sha256") else [])
    # "API surface compatible" is a static check (names, types, members): it says nothing about behaviour. The
    # behavioural result is the write qualification after it.
    detail = f"Altium {version}: API surface compatible for {usable}/{total} actions"
    if states:
        detail += f"; writes qualified for {len(qualified)}/{len(states)} families"
        if kinds:
            detail += f" ({', '.join(_kind_label(kind, kind in smoke) for kind in kinds)})"
    host = summary.get("host") or {}
    if host.get("state") == "incompatible":
        return "fail", detail + "; the etch host itself is incompatible with this Altium", "install an etch release that supports this Altium"
    if len(qualified) < len(states):
        missing = sorted(set(states) - set(qualified))
        return "warn", detail, hint(version, missing[0] if len(missing) == 1 else None)
    return "ok", detail, ""


def _kind_label(kind: str, smoke_only: bool) -> str:
    label = "maintainer list" if kind == "maintainer" else kind
    return label + ": surface + smoke only" if smoke_only else label


def smoke_only_kinds(records: Iterable[Mapping[str, Any]]) -> set[str]:
    """Record kinds (maintainer, selftest) with a record that predates route cases: its families passed one smoke
    case each, not every native write route (``evidence.basis != "routes"``), and no record of that kind for the build
    has the route basis yet. Manual records carry no basis."""
    def basis(record: Mapping[str, Any]) -> Any:
        return record["evidence"].get("basis") if isinstance(record.get("evidence"), dict) else None
    records = [record for record in records if record.get("kind") in ("maintainer", "selftest")]
    return {str(r.get("kind")) for r in records} - {str(r.get("kind")) for r in records if basis(r) == "routes"}


def doctor_check(bridge: Any, *, path: Path | None = None) -> tuple[str, str, str, str]:
    """The doctor ``altium`` row: API compatibility and write qualification of the running Altium."""
    from .managed_bridge import ManagedBridgeError
    try:
        summary = probe(bridge)
    except CompatError as exc:
        return "warn", "altium", "plugin too old for the compatibility check", exc.hint or ""
    except ManagedBridgeError as exc:
        return "warn", "altium", f"compatibility summary unavailable ({exc.status})", "re-run `etch setup` on the host"
    remote = plugin_holds_records(path)
    try:
        lists: list[dict] = []
        sync_maintainer(summary, path=path, bridge=bridge, report=lists)
        if remote and any(line.get("pushed") for line in lists):
            summary = probe(bridge)                 # the plugin's answer after it took the list
    except (CompatError, OSError, ManagedBridgeError):
        pass                                        # doctor reports; it never fails on the cached list
    sync_bindings(bridge)
    try:
        records = load_records(path)
    except CompatError as exc:
        return "fail", "altium", str(exc), exc.hint or ""
    status, detail, line = summary_line(summary, records, records_are_plugins=not remote)
    running = str(summary.get("altium_version") or "") if isinstance(summary, Mapping) else ""
    if running and not product.altium_supported(running):
        return ("fail", "altium", f"Altium {running} is not supported by this etch (needs "
                f"{product.ALTIUM_MINIMUM_SUPPORTED} or newer); writes are not qualified",
                "update Altium Designer; etch 1.8.0 still runs on 26.10")
    return status, "altium", detail, line


# --------------------------------------------------------------------------- maintainer known-good list

def _signature_bytes(raw: bytes) -> bytes:
    """A list signature as released and bundled (one line, base64 of the 64 raw bytes) or as cached (the raw bytes)."""
    if len(raw) == 64:
        return raw
    try:
        return base64.b64decode(raw.strip(), validate=True)
    except ValueError:
        return raw


def verify_list(data: bytes, signature: bytes, key: bytes) -> dict:
    """Parse ``etch-altium-compat.json`` after its Ed25519 signature verified with ``key``."""
    if not ed25519_verify.verify(key, data, signature):
        raise CompatError("ALTIUM_COMPAT_SIGNATURE_INVALID", "the maintainer list's Ed25519 signature does not "
                          "verify with the update key shipped in this etch; it was ignored")
    return parse_list(data)


def parse_list(data: bytes) -> dict:
    """Parse ``etch-altium-compat.json`` without a signature check (``verify_list`` checks it first)."""
    try:
        doc = json.loads(data)
    except ValueError as exc:
        raise CompatError("ALTIUM_COMPAT_LIST_INVALID", f"the maintainer list is not JSON: {exc}") from None
    if (not isinstance(doc, dict) or doc.get("schema") != LIST_SCHEMA or doc.get("version") != 1
            or not isinstance(doc.get("serial"), int) or not isinstance(doc.get("entries"), list)):
        raise CompatError("ALTIUM_COMPAT_LIST_INVALID", f"the maintainer list is not an {LIST_SCHEMA} version 1 document")
    return doc


def list_dir(env: Mapping[str, str] | None = None) -> Path:
    """Where the newest verified maintainer list is cached (the updater's per-user folder)."""
    from . import etch_update
    return etch_update.update_dir(env) / "altium-compat"


def _stored_serial(folder: Path) -> int:
    try:
        return int(json.loads((folder / "serial.json").read_text(encoding="utf-8"))["serial"])
    except (OSError, ValueError, KeyError, TypeError):
        return -1


def accept_list(data: bytes, signature: bytes, key: bytes, *, env: Mapping[str, str] | None = None) -> dict:
    """Verify a fetched list and cache it when its serial is not lower than the stored one."""
    doc = verify_list(data, signature, key)
    folder = list_dir(env)
    stored = _stored_serial(folder)
    if doc["serial"] < stored:
        raise CompatError("ALTIUM_COMPAT_SERIAL_ROLLBACK", f"the maintainer list has serial {doc['serial']}, lower than "
                          f"the stored {stored}; it was ignored")
    folder.mkdir(parents=True, exist_ok=True)
    for name, body in ((LIST_ASSET, data), (LIST_SIGNATURE, signature)):
        temp = folder / (name + ".tmp")
        temp.write_bytes(body)
        os.replace(temp, folder / name)
    atomic_write_json(folder / "serial.json", {"serial": doc["serial"], "sha256": hashlib.sha256(data).hexdigest()})
    return {"serial": doc["serial"], "entries": len(doc["entries"]), "sha256": hashlib.sha256(data).hexdigest()}


def _candidate_lists(env: Mapping[str, str] | None) -> list[tuple[bytes, bytes]]:
    """The cached (fetched) list and the bundled one, when present."""
    from . import etch_resources
    found: list[tuple[bytes, bytes]] = []
    folder = list_dir(env)
    places = [folder / LIST_ASSET]
    try:
        bundled = etch_resources.optional_path(BUNDLED_LIST)
    except (AttributeError, OSError):
        bundled = None
    if bundled is not None:
        places.append(Path(bundled))
    for place in places:
        try:
            data = place.read_bytes()
            signature = _signature_bytes(Path(str(place) + ".sig").read_bytes())
        except OSError:
            continue
        if len(data) <= MAX_LIST_BYTES:
            found.append((data, signature))
    return found


def maintainer_records(doc: Mapping[str, Any], summary: Mapping[str, Any], sha256: str, *,
                       etch_version: str | None = None) -> list[dict]:
    """``maintainer`` records for the list entries that name this etch version and the running Altium build."""
    version, modules = _build(summary)
    etch_version = etch_version or __version__
    surface = summary.get("surface_sha256")
    records = []
    for entry in doc.get("entries") or []:
        if not isinstance(entry, dict) or entry.get("etch_version") != etch_version:
            continue
        if not applies({"altium_version": entry.get("altium_version"),
                        "modules_sha256": entry.get("altium_modules_sha256")}, version, modules):
            continue
        listed = {str(k): str(v).lower() for k, v in (entry.get("altium_modules_sha256") or {}).items()}
        if listed != modules:                       # a list entry covers exactly one build, not a superset
            continue
        if surface and entry.get("etch_surface_sha256") and entry["etch_surface_sha256"] != surface:
            continue
        families = entry.get("families") if isinstance(entry.get("families"), list) else []
        if families:
            records.append({"families": families, "evidence": {"list_sha256": sha256, "serial": doc["serial"],
                                                               "selftest_receipt_sha256": entry.get("selftest_receipt_sha256"),
                                                               # absent in lists made before route cases
                                                               "basis": entry.get("basis") or "smoke"},
                            "by": f"maintainer list serial {doc['serial']}"})
    return records


def sync_maintainer(summary: Mapping[str, Any], *, key: bytes | None = None, env: Mapping[str, str] | None = None,
                    path: Path | None = None, bridge: Any = None, report: list[dict] | None = None) -> list[dict]:
    """Write ``maintainer`` records for the running build from the cached and the bundled list (once each).

    Entries are matched against the etch version of the plugin (``summary["etch_version"]``): the plugin checks the list
    against its own version, which can differ from this client's. ``report`` (when given) receives one line per list:
    ``{"serial", "verified", "families", "pushed", "error"}``; ``[{"verified": False, "error": "no update key"}]``
    when this build trusts no list."""
    report = [] if report is None else report
    if key is None:
        from . import etch_update
        try:
            key = etch_update.load_public_key()
        except etch_update.UpdateError:
            report.append({"serial": None, "verified": False, "families": [], "pushed": False, "error": "no update key"})
            return []                               # a build without the update key trusts no list
    from .managed_bridge import ManagedBridgeError
    etch_version = str(summary.get("etch_version") or __version__)
    path = _resolve(path)
    existing = load_records(path)
    written: list[dict] = []
    for data, signature in _candidate_lists(env):
        try:
            doc = verify_list(data, signature, key)
        except CompatError as exc:
            report.append({"serial": None, "verified": False, "families": [], "pushed": False, "error": exc.code})
            continue
        sha = hashlib.sha256(data).hexdigest()
        items = maintainer_records(doc, summary, sha, etch_version=etch_version)
        line = {"serial": doc["serial"], "verified": True, "pushed": False, "error": None,
                "families": sorted({family for item in items for family in item["families"]})}
        report.append(line)
        if items and bridge is not None and plugin_holds_records(path, env):
            try:
                line["pushed"] = push_record(bridge, {"kind": "maintainer", "by": items[0]["by"]},
                                             signed_list=(data, signature)) is not None
            except ManagedBridgeError as exc:       # e.g. a serial rollback on the host: report it, keep going
                error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
                line["error"] = (error or {}).get("code") if isinstance(error, dict) else f"HTTP {exc.status}"
        for item in items:
            duplicate = any(r.get("kind") == "maintainer" and r.get("evidence") == item["evidence"]
                            and r.get("families") == normal_families(item["families"])
                            and r.get("etch_version") == etch_version and applies(
                                r, summary["altium_version"], summary["modules_sha256"]) for r in existing + written)
            if duplicate:
                continue
            written.append(append_record("maintainer", item["families"], item["by"], "", item["evidence"],
                                         build=summary, etch_version=etch_version, path=path))
    return written


def sync_bindings(bridge: Any, env: Mapping[str, str] | None = None) -> dict:
    """Hand the cached signed binding update to the plugin (never raises: the plugin verifies and reports)."""
    from . import etch_native_bindings
    from .managed_bridge import ManagedBridgeError
    try:
        return etch_native_bindings.push(bridge, env)
    except (ManagedBridgeError, OSError, AttributeError) as exc:
        return {"status": "failed", "message": str(exc)}


# --------------------------------------------------------------------------- CLI + refusals

def refusal_hint(error: Mapping[str, Any]) -> str:
    """The one-line hint for a 409 ``ALTIUM_SURFACE_INCOMPATIBLE`` / ``ALTIUM_FAMILY_UNQUALIFIED`` refusal."""
    for source in (error, error.get("details") if isinstance(error.get("details"), dict) else {}):
        if isinstance(source.get("hint"), str) and source["hint"]:
            return source["hint"]
    details = error.get("details") if isinstance(error.get("details"), dict) else {}
    pick = lambda key: error.get(key) or details.get(key)  # noqa: E731
    if error.get("code") == "ALTIUM_SURFACE_INCOMPATIBLE":
        version = pick("altium_version")
        return (f"this action needs Altium API members that {'Altium ' + str(version) if version else 'the installed Altium'} "
                "no longer has; install an etch release that supports this Altium (`etch update check`); "
                "`etch doctor` lists what is hidden")
    return hint(str(pick("altium_version") or "<version>"), pick("family"))


def unqualified_warning(summary: Mapping[str, Any], records: list[dict] | None = None, *,
                        records_are_plugins: bool = True) -> str | None:
    """The one line a job warning carries while the running Altium build has unqualified write families."""
    status, _, line = summary_line(summary, records, records_are_plugins=records_are_plugins)
    return line if status == "warn" and line else None


def why_unqualified(family: str, lists: list[dict], *, etch_version: str, altium_version: str, remote: bool
                    ) -> list[dict]:
    """Why ``family`` has no qualification: the maintainer-list side (not loaded / no entry for this etch version on
    this build / entry without the family / the plugin refused it) and the self-test/manual side."""
    verified = [line for line in lists if line.get("verified")]
    if not verified:
        no_key = any(line.get("error") == "no update key" for line in lists)
        reasons = [{"code": "list_not_loaded", "text": "no maintainer list is loaded: " + (
            "this etch build has no update key" if no_key else
            "no cached or bundled list verifies (`etch update check` fetches it)")}]
    else:
        serial = max(int(line.get("serial") or 0) for line in verified)
        naming = [line for line in verified if "*" in line["families"] or family in line["families"]]
        if not any(line["families"] for line in verified):
            reasons = [{"code": "no_list_entry", "text": f"the maintainer list (serial {serial}) has no entry for etch "
                                                         f"{etch_version} on exactly this Altium {altium_version} build"}]
        elif not naming:
            reasons = [{"code": "list_entry_without_family", "text": f"the maintainer list entry for etch {etch_version} "
                                                                     f"on this build does not name {family}"}]
        else:
            line = naming[0]
            reasons = [{"code": "list_not_applied", "text": f"the maintainer list (serial {line['serial']}) names {family} "
                        "but the plugin did not record it" + (f" ({line['error']})" if line.get("error") else "")}]
    reasons.append({"code": "no_selftest_or_manual_record",
                    "text": "no self-test or manual record for this build" + (" on this etch instance" if remote else "")})
    return reasons


def status(bridge: Any, *, path: Path | None = None) -> dict:
    """Per-family qualification of the running Altium build, as the plugin enforces it (applies the cached/bundled
    maintainer list first), with the reasons for every unqualified family."""
    summary = probe(bridge)
    remote = plugin_holds_records(path)
    lists: list[dict] = []
    sync_maintainer(summary, path=path, bridge=bridge, report=lists)
    if remote and any(line.get("pushed") for line in lists):
        summary = probe(bridge)
    sync_bindings(bridge)
    records = load_records(path)
    states = family_states(summary, records, records_are_plugins=not remote)
    state, detail, line = summary_line(summary, records, records_are_plugins=not remote)
    version, etch_version = str(summary["altium_version"]), str(summary.get("etch_version") or __version__)
    families: dict[str, dict] = {}
    for name in sorted(states):
        best = states[name]
        if best["qualification"] == "unqualified":
            families[name] = {"qualification": "unqualified",
                              "why": why_unqualified(name, lists, etch_version=etch_version, altium_version=version,
                                                     remote=remote)}
        else:
            families[name] = {"qualification": best["qualification"], "at": best.get("at"), "by": best.get("by")}
    verified = [item for item in lists if item.get("verified")]
    return {"altium_version": version, "etch_version": etch_version, "status": state, "summary": detail,
            "hint": line or None,
            "qualification_source": "plugin (this etch instance)" if remote else "records file (shared with the plugin)",
            "records_file": str(summary.get("records_path") or _resolve(path)) if remote else str(_resolve(path)),
            "maintainer_list": {"loaded": bool(verified),
                                "serial": max((int(item["serial"]) for item in verified), default=None),
                                "entry_for_this_build": any(item["families"] for item in verified)},
            "families": families}


def plugin_holds_records(path: Path | None = None, env: Mapping[str, str] | None = None) -> bool:
    """True in remote mode with the default record file: the plugin cannot read the client's copy, so every record
    is also handed to the plugin (``POST /v1/altium-compat/records``)."""
    env = os.environ if env is None else env
    if path is not None or env.get(PATH_ENV):
        return False
    from . import etch_daily
    return getattr(etch_daily._settings_or_none(), "mode", "remote") != "local"


def push_record(bridge: Any, record: Mapping[str, Any], *, op: str = "append",
                signed_list: tuple[bytes, bytes] | None = None, select: list[dict] | None = None) -> dict | None:
    """Hand one record (or a revoke of the user's manual records) to the plugin, which fills in the running build and
    writes it beside its canary receipt. Maintainer records travel with the signed list; the plugin verifies it.
    None when the bridge has no such route (stub) or the plugin predates it."""
    send = getattr(bridge, "altium_compat_record", None)
    if send is None:
        return None
    body: dict[str, Any] = {"op": op, "record": {key: record[key] for key in ("kind", "families", "by", "reason", "evidence")
                                                   if record.get(key) is not None}}
    if select is not None:
        body["select"] = select
    if signed_list is not None:
        body["list"] = {"data_base64": base64.b64encode(signed_list[0]).decode("ascii"),
                        "signature_base64": base64.b64encode(signed_list[1]).decode("ascii")}
    from .managed_bridge import ManagedBridgeError
    try:
        return send(body)
    except ManagedBridgeError as exc:
        if exc.status in (404, 405):
            return None
        raise


def qualify(bridge: Any, *, families: list[str], all_families: bool, reason: str | None, revoke: bool,
            yes: bool = False, path: Path | None = None, records: list[str] | None = None) -> dict:
    """``etch upgrade qualify --manual``: record (or with ``revoke`` remove) the user's manual qualification. A revoke
    names its scope (``families``, ``all_families`` or ``records``: record ids or recorded-at values from the dry run)
    and without ``yes`` only reports what it would remove."""
    records = [str(r).strip() for r in (records or []) if str(r).strip()]
    if records and not revoke:
        raise CompatError("ALTIUM_QUALIFICATION_RECORD", "--record selects records to remove: use it with --revoke")
    summary = probe(bridge)
    build = {"altium_version": summary.get("altium_version"), "modules_sha256": summary.get("modules_sha256")}
    if revoke:
        if all_families and families:
            raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", "use --family or --all, not both")
        if not (all_families or families or records):
            raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", "name what to revoke: --family <family> (repeatable), "
                              "--all or --record <id> (repeatable)",
                              "records live on this machine and are shared by every client of this OS user")
        scope = None if (all_families or not families) else sorted(set(families))
        version, modules = _build(build)
        mine = [r for r in records_for(version, modules, path=path) if r.get("kind") == "manual" and r.get("by") == user_name()]
        doomed, kept = revoke_split(mine, scope)
        if records:
            named = {record_id(r) for r in select_records(doomed, records, outside=kept)}
            kept = kept + [r for r in doomed if record_id(r) not in named]
            doomed = [r for r in doomed if record_id(r) in named]
        result: dict[str, Any] = {"altium_version": version, "families": scope or ["*"],
                                  **({"records": [record_id(r) for r in doomed]} if records else {}),
                                  "remove": [_brief(r) for r in doomed], "keep": [_brief(r) for r in kept]}
        if not yes or not doomed:
            return {"dry_run": not yes, "revoked": 0, **result,
                    **({"next": "add --yes to remove the records under remove (or --record <id> to remove only "
                                "some)"} if doomed and not yes else {})}
        removed = revoke_manual(build, path=path, families=scope, records=records or None)
        if plugin_holds_records(path):
            if records:
                push_record(bridge, {"by": user_name()}, op="revoke-manual-records",
                            select=[{"at": r.get("at"), "families": r.get("families"), "reason": r.get("reason")}
                                    for r in removed])
            elif scope is None:
                push_record(bridge, {"by": user_name()}, op="revoke-manual")
            else:
                push_record(bridge, {"by": user_name(), "families": scope}, op="revoke-manual-families")
        return {"revoked": len(removed), **result}
    known = sorted(summary.get("families") or {})
    if all_families:
        if families:
            raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", "use --family or --all, not both")
        families = ["*"]
    unknown = sorted(set(families) - set(known) - {"*"}) if known else []
    if unknown:
        raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", f"unknown family {', '.join(unknown)}",
                          f"families of this Altium build: {', '.join(known)}")
    record = append_record("manual", families, user_name(), reason, None, build=build, path=path)
    reply = push_record(bridge, record) if plugin_holds_records(path) else None
    return {"recorded": record, "records_file": str(_resolve(path)), **({"plugin": reply} if reply else {})}


def run_cli(args: Any, bridge: Any, *, emit: Any) -> int:
    """``etch upgrade status`` and ``etch upgrade qualify --manual [--family F ...|--all] (--reason ... | --revoke [--record ID ...] [--yes])``."""
    if args.upgrade_action == "status":
        emit(status(bridge))
        return 0
    if not args.manual:
        raise CompatError("ALTIUM_QUALIFICATION_KIND", "etch upgrade qualify records your own override: add --manual",
                          "the self test is `etch upgrade check`; the maintainer list arrives with `etch update check`")
    selected = list(getattr(args, "record", None) or [])
    if not (args.family or args.all or (args.revoke and selected)):
        raise CompatError("ALTIUM_QUALIFICATION_FAMILIES", "name the families: --family <family> (repeatable) or --all",
                          "`etch upgrade status` lists them")
    emit(qualify(bridge, families=list(args.family), all_families=args.all, reason=args.reason, revoke=args.revoke,
                 yes=bool(getattr(args, "yes", False)), records=selected))
    return 0

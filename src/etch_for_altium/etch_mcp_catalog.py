"""One catalog for the MCP hybrid surface: native actions, client verbs and the raw host tools, plus the one MCP
guard (:func:`authorize`).

``etch_search`` lists it, ``etch_describe`` explains one entry and ``etch_exec_read``/``etch_exec`` run one.
Nothing is written twice: native actions come from the generated action catalogue (``etch_actions``), client
verb parameters from the ``etch`` argument parser, raw host tools from their MCP input schema. Which names are
reachable, their effect and the role of every param come from the capability declarations in
``etch_mcp_capabilities`` (VERBS here is derived from them).

Every refusal has one wire shape on every route: ``{"error": {"code": <CODE>, "message": <text>}}`` with the code
only in ``code`` (never repeated in the message). Codes: UNDECLARED, INVALID, TEST_ONLY, NOT_PROMOTED, READ_ONLY,
NOT_READ_ONLY, USER_STEP (exit 3, with ``command``), DESIGN_FILE, PATH_OUTSIDE_ROOTS.
"""

from __future__ import annotations

import argparse
import dataclasses
import functools
import json
import os
import re
import uuid
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from . import etch_actions, etch_naming, etch_paging, etch_platform
from . import etch_mcp_capabilities as caps

#: Client verbs reachable through etch_exec (name -> read-only), from the capability declarations
#: (etch_mcp_capabilities.VERBS: effect and param roles). Read-only = effect "read": writes no file the caller names
#: except through a declared output-path param and changes no design file, host document or project. Staging a copy
#: to the host slot and etch's own cache under its state folder still count as read-only. Left out on purpose: install
#: and admin commands (setup, uninstall, plugin, mcp, skills, dev), the release-evidence lab (evidence, ops),
#: internal upgrade-gate probes, lab verifiers and probes, the NON-SHIPPING svg skeleton, the duplicate `adopt`
#: (= import) and `call` (native actions are catalog entries of their own).
VERBS: dict[str, bool] = {name: decl["effect"] == "read" for name, decl in caps.VERBS.items()}

# --------------------------------------------------------------------------- policy (one place, every route)
# Every MCP route (etch_exec/etch_exec_read, every direct tool, etch_submit/etch_call/etch_replay, the daily client)
# asks authorize(); nothing else decides. authorize() knows nothing but the capability declarations in
# etch_mcp_capabilities (effect, param roles, restricted step): a name or param without one is refused.

#: MCP agent access (decided 2026-12-04). "full" (default): an agent may run every catalogued action,
#: approvals, risk rows, releases and clean included; approvals then guard against stale or swapped plans and
#: mistakes, not against a prompt-injected agent. "restricted": the declared user steps are refused and daily
#: converge stops at electrical-risk rows. "read-only": only read and write-artifact names run (artifacts only in
#: etch's own artifact folder); everything else is refused with READ_ONLY and write tools are hidden. The user sets
#: it in the etch config (`etch mcp access full|restricted|read-only`; the config folder is on the MCP deny list) or
#: with ETCH_MCP_ACCESS in the MCP client entry (`etch mcp install --restricted|--read-only`). The env can only
#: tighten the config, never loosen it. Folder limits, the deny list, the design-file guard, nested-action checks,
#: test.host refusal and unpromoted-action refusal hold in every mode.
ACCESS_ENV = "ETCH_MCP_ACCESS"
ACCESS_CONFIG_KEY = "mcp_access"
ACCESS_MODES = ("full", "restricted", "read-only")
_STRICTNESS = {mode: rank for rank, mode in enumerate(ACCESS_MODES)}


def read_config_access(env: dict[str, str] | None = None) -> str:
    """The mode in the etch config file: "full" when absent; "restricted" when the file or value is unreadable."""
    from .etch_platform import config_file
    path = config_file(dict(os.environ if env is None else env))
    try:
        if not path.is_file():
            return "full"
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return "restricted"                     # fail closed: a config we cannot read never grants full access
    value = data.get(ACCESS_CONFIG_KEY, "full") if isinstance(data, dict) else "restricted"
    return value if value in ACCESS_MODES else "restricted"


_config_access = read_config_access             # tests replace this hook; the server always reads the real file


def access_mode(env: dict[str, str] | None = None) -> str:
    """The stricter of the config mode and ETCH_MCP_ACCESS (an unknown env value means at least restricted)."""
    env = dict(os.environ if env is None else env)
    override = (env.get(ACCESS_ENV) or "").strip().lower().replace("_", "-")
    from_env = "full" if override in ("", "full") else "read-only" if override in ("read-only", "readonly") \
        else "restricted"
    config = _config_access(env)
    config = config if config in ACCESS_MODES else "restricted"
    return max(from_env, config, key=_STRICTNESS.__getitem__)


def restricted() -> bool:
    return access_mode() != "full"


_MODEL_APPLY = ("model apply writes the chosen transform into the library and is approved by the user: show "
                "the user the preview (receipt + id) and let them run `etch model apply` themselves")
_DECISION = ("{what} is a decision only the user makes, never an agent over MCP: show the user the plan and review "
             "and ask them to run `{command}` themselves")
#: The command the user runs for each user step (tests check every one parses with the `etch` parser).
#: Step keys are stable identifiers (also in generated/actions.json); the commands follow the CLI.
HUMAN_STEP_COMMAND = {
    "approve": "etch release approve <plan.json> --review=<review.json> --approval=<approval.json> "
               "--tier=<low|elevated|top> --assertion=<assertion.json>",
    "reject": "etch release reject <plan.json> --review=<review.json> --rejection=<rejection.json> "
              "--principal=<principal> --channel=<channel> --reason=<reason>",
    "convergence apply": "etch convergence apply <request.json> --plan=<plan.json> --expected-plan-hash=<hash> "
                         "--approval=<approval.json> --attribution-ledger=<ledger.json> --receipt=<receipt.json>",
    "release apply": "etch release batch apply <manifest.json> --journal=<journal.json>",
    "model apply": "etch model apply <library> --receipt=<preview-receipt.json> --id=<id>",
    "apply": "etch apply <library.PcbLib> <desired.json>",
    "clean": "etch clean --yes",
    "device-sheet apply": "etch device-sheet apply <device-sheet.plan.json> --receipt=<plan_sha256>",
    "reuse apply": "etch reuse apply <reuse.plan.json> --pcb=<target.PcbDoc> --project=<target.PrjPcb> --book=<book.json>",
    "reuse pcb-apply": "etch reuse pcb-apply <reuse.pcb-plan.json> --pcb=<target.PcbDoc> --receipt=<plan_sha256>",
}
_STEP_TEXT = {"approve": "Approving a plan", "reject": "Rejecting a plan",
              "convergence apply": "Applying an approved project convergence plan",
              "release apply": "Publishing a multi-library release",
              "apply": "Converging a library with its electrical-risk rows approved",
              "clean": "Removing host work slots (folders that hold design files)",
              "reuse apply": "Applying a block reuse plan (sheets, ECO, placement and copper on the target board)",
              "reuse pcb-apply": "Applying a PCB reuse plan (placement and copper onto parts already on the board)",
              "device-sheet apply": "Placing a planned device-sheet symbol on a schematic"}
#: User steps a declaration can name in ``restricted``: step -> the refusal text.
STEPS: dict[str, str] = {
    **{step: _MODEL_APPLY if step == "model apply" else _DECISION.format(what=_STEP_TEXT[step], command=command)
       for step, command in HUMAN_STEP_COMMAND.items()},
    "upload-overwrite": ("an upload with overwrite replaces a file on the host past plan, review and approval; that "
                         "is the user's step: change design files with `etch apply` / `etch sync` (planned, backed "
                         "up), or ask the user to replace the file themselves"),
    "clean-force": ("etch clean --force removes work slots whose host-side edits were never pulled (design data "
                    "lost); that is the user's step: show the user the list and ask them to run "
                    "`etch clean --yes --force`"),
    "host-overwrite": ("overwrite_host replaces the host slot copy and drops host-side edits that were never pulled; "
                       "that is the user's step: run without overwrite_host (etch pulls or refuses a dirty slot), or "
                       "ask the user to run the command with --overwrite-host themselves"),
    "accept-canary": ("accepting an upgrade canary approves a new Altium build for etch's mutating actions; that is "
                      "a decision only the user makes: show the user the canary result and let them accept it"),
    "qualify-manual": ("a manual qualification approves etch's writes on a new Altium build on someone's word; that "
                       "is a decision only the user makes: show the user `etch upgrade status` and ask them to run "
                       "`etch upgrade qualify --manual --family <family> --reason \"...\"` themselves"),
    "script apply": ("running a script inside Altium is the user's step in restricted MCP access: show the user the "
                     "system.script.plan result (script hash, entry, open documents) and ask them to run "
                     "`etch call system.script.apply` with their sealed approval themselves"),
    "profile control": ("starting, stopping or clearing the plugin profiler is the user's step in restricted MCP access: "
                        "read it with etch_profile, or ask the user to run `etch profile start|stop|clear`"),
    "owner-approved": ("this action changes the Altium host itself (a deliberate fault, the upgrade-gate run, a raw "
                       "preference write); it runs only for the owner, on a host that lists it in server.json "
                       "ownerApprovedActions, never over MCP in restricted or read-only access"),
    "sheet-book-accept": ("accepting a sheet book approves its drawing plan; that is a decision only the user makes: "
                          "show the user the plan and let them accept it"),
}

#: Daily library convergence (``risk_rows``) in restricted mode: these option keys would approve risk rows on the
#: agent's word (inline approvals, an unsealed approvals file, auto-approve).
RISK_APPROVAL_OPTIONS = frozenset({"approvals", "approvals_path", "approve_electrical_risks"})
_RISK_STOP = ("electrical-risk rows need the user's approval: MCP never approves them. Show the user the risk table "
              "and ask them to run `{command}` themselves (it prints the table and approves exactly those rows)")

#: Altium design file types (N4). No MCP route writes, replaces or deletes one through a param it names: an
#: output-path value with one of these suffixes is refused, existing or not, on every route; so is any path given
#: to a destructive name. Design files change only through the planned, backed-up daily verbs.
DESIGN_SUFFIXES = (".pcblib", ".schlib", ".pcbdoc", ".schdoc", ".prjpcb", ".prjpcbstructure", ".prjmbd", ".intlib",
                   ".outjob", ".libpkg", ".dblib")
_PATH_ROLES = ("input-path", "output-path", "design-doc", "host-path", "host-output-path", "path-or-value",
               "embedded-paths")
_LOCAL_ROLES = ("input-path", "output-path", "design-doc", "path-or-value", "embedded-paths")
_WRITE_ROLES = ("output-path", "host-output-path", "write-flag")
_READ_ONLY_EFFECTS = ("read", "write-artifact")


class PolicyRefusal(ValueError):
    """An MCP call refused by authorize (a tool error for the caller, never a protocol error)."""

    def __init__(self, message: str, code: str = "INVALID", command: str | None = None):
        super().__init__(message)          # the code travels in .code only (one wire shape, quality 4)
        self.code, self.text, self.command = code, message, command


@dataclasses.dataclass(frozen=True)
class Call:
    """One MCP call: kind = action (native), verb (client verb) or tool (hand-written MCP tool)."""
    kind: str
    name: str
    params: Any


@dataclasses.dataclass(frozen=True)
class Allowed:
    params: dict[str, Any]


@dataclasses.dataclass(frozen=True)
class Refusal:
    code: str
    message: str
    command: str | None = None

    def __str__(self) -> str:
        return f"{self.code}: {self.message}"


@functools.lru_cache(maxsize=1)
def _catalogue_rows() -> dict[str, dict[str, Any]]:
    return {row["action"]: row for row in etch_actions.catalogue()}


def declaration(kind: str, name: str) -> dict[str, Any] | None:
    """The capability declaration of ``name`` (native rows come from generated/actions.json), or None."""
    if kind == "action":
        row = _catalogue_rows().get(etch_naming.wire_name(name))       # a canonical name declares as its wire id
        return row if row is not None and "effect" in row else None
    return (caps.VERBS if kind == "verb" else caps.TOOLS if kind == "tool" else {}).get(name)


def kind_of(name: str) -> str | None:
    if name in caps.VERBS:
        return "verb"
    if name in caps.TOOLS:
        return "tool"
    return "action" if name in _catalogue_rows() else None


def _role(spec: Any) -> str:
    return spec if isinstance(spec, str) else str(spec.get("role"))


def _step(decl: dict[str, Any], params: dict[str, Any]) -> str | None:
    """The user step this call is in restricted mode: a set restricted-flag that names its own ``step``, else the
    declared ``restricted`` (gated by the restricted-flag params without a step of their own)."""
    for key, spec in decl["params"].items():
        if _role(spec) == "restricted-flag" and isinstance(spec, dict) and spec.get("step") and params.get(key):
            return str(spec["step"])
    step = decl.get("restricted")
    flags = _gating_flags(decl)
    if step and (not flags or any(params.get(key) for key in flags)):
        return str(step)
    return None


def _gating_flags(decl: dict[str, Any]) -> list[str]:
    return [key for key, spec in decl["params"].items()
            if _role(spec) == "restricted-flag" and not (isinstance(spec, dict) and spec.get("step"))]


def _person_only() -> dict[str, str]:
    found = {}
    for kind, table in (("action", {row["action"]: row for row in etch_actions.catalogue()}),
                        ("verb", caps.VERBS), ("tool", caps.TOOLS)):
        for name, decl in table.items():
            if decl.get("restricted") and not _gating_flags(decl):
                found[name] = str(decl["restricted"])
            # A wrapper inherits the user step of a person-only action it always runs.
            for row in decl.get("reaches") or ():
                if row[0] in found and name not in found and not row[1:]:
                    found[name] = found[row[0]]
            if decl.get("forwards") in found and name not in found:
                found[name] = found[str(decl["forwards"])]
    return found


#: Names that are a user step in restricted mode (derived from the declarations): name -> step.
HUMAN_STEP_VERB: dict[str, str] = _person_only()
#: name -> the refusal text (restricted mode).
HUMAN_ONLY: dict[str, str] = {name: STEPS[step] for name, step in HUMAN_STEP_VERB.items()}


#: Commands of user steps that have no plan-approval text of their own.
_STEP_ONLY_COMMAND = {"clean-force": "etch clean --yes --force", "script apply": "etch call system.script.apply"}


def _upload_command(params: dict[str, Any] | None) -> str:
    """The user's own replacement of a host file (etch has no CLI upload): a copy on the Altium host."""
    params = params or {}
    source = params.get("source") if isinstance(params.get("source"), str) else None
    if source is None or not etch_platform.is_windows():
        source = "<the file, copied to the Altium host>"    # a Mac/Linux client path means nothing on the host
    target = str(params.get("native_path") or params.get("native_bundle_path") or "<host path>")
    # cmd /c copy runs the same in cmd.exe and PowerShell on the Altium host, so Windows quoting either way.
    return "cmd /c copy /Y " + " ".join('"' + word.replace('"', '""') + '"' for word in (source, target))


def human_command_for(name: str, params: dict[str, Any] | None, step: str | None = None) -> str | None:
    """The `etch` command the user runs instead (with the caller's params when they fit the verb)."""
    step = step or HUMAN_STEP_VERB.get(name)
    if step == "upload-overwrite":
        return _upload_command(params)
    if step in _STEP_ONLY_COMMAND:
        return _STEP_ONLY_COMMAND[step]
    if step not in HUMAN_STEP_COMMAND:
        return None
    if step == name and params:
        try:
            return human_command(step, params)
        except ValueError:
            pass
    return HUMAN_STEP_COMMAND[step]


def is_design_file(text: str) -> bool:
    """``text`` names an Altium design file (any case; Windows trailing dots/spaces and stream suffixes ignored)."""
    name = re.split(r"[\\/]", text.strip())[-1]
    return any(part.rstrip(" .").lower().endswith(DESIGN_SUFFIXES) for part in name.split(":"))


def _paths(value: Any) -> list[str]:
    if isinstance(value, str):
        return [value]
    if isinstance(value, list):
        return [item for item in value if isinstance(item, str)]
    return []


def _set(value: Any) -> bool:
    return value not in (None, "", [], False, {})


_ROLE_RANK = ("output-path", "host-output-path", "input-path", "design-doc", "path-or-value", "host-path",
              "embedded-paths", "handle", "value")


@functools.lru_cache(maxsize=1)
def _name_roles() -> dict[str, str]:
    """name -> role for keys inside options and nested native data: the strictest role the name is declared with
    anywhere (output-path beats input-path beats design-doc ...). Derived from the declarations, never guessed."""
    best: dict[str, str] = {}
    tables = [caps.VERBS, caps.TOOLS, {row["action"]: row for row in etch_actions.catalogue() if "params" in row}]
    for table in tables:
        for decl in table.values():
            for key, spec in decl["params"].items():
                role = _role(spec)
                role = "input-path" if role == "embedded-paths" else role
                if role not in _ROLE_RANK:
                    continue
                if key not in best or _ROLE_RANK.index(role) < _ROLE_RANK.index(best[key]):
                    best[key] = role
    return best


def _design_refusal(hits: list[str]) -> PolicyRefusal:
    return PolicyRefusal("MCP never writes over, creates or deletes an Altium design file through a path it names "
                         f"({', '.join(hits)}). Change design files with the daily verbs (etch apply, sync, eco, "
                         "board), which plan and back up, or ask the user", "DESIGN_FILE")


def _nested_design_hits(value: Any, prefix: str, depth: int = 0) -> list[str]:
    """Design files under output-role keys inside nested native data (roles by name from the declarations)."""
    hits: list[str] = []
    if depth > 32:
        return hits
    if isinstance(value, list):
        for index, item in enumerate(value):
            hits += _nested_design_hits(item, f"{prefix}[{index}]", depth + 1)
    elif isinstance(value, dict):
        for key, inner in value.items():
            if _name_roles().get(str(key)) in ("output-path", "host-output-path"):
                hits += [f"{prefix}.{key}={text}" for text in _paths(inner) if is_design_file(text)]
            hits += _nested_design_hits(inner, f"{prefix}.{key}", depth + 1)
    return hits


def _embedded_actions(value: Any, depth: int = 0) -> list[str]:
    """Every {action: <name>} object nested anywhere in ``value`` (defence in depth beside nested-actions)."""
    found: list[str] = []
    if depth > 32:
        return found
    if isinstance(value, dict):
        if isinstance(value.get("action"), str):
            found.append(value["action"])
        for inner in value.values():
            found += _embedded_actions(inner, depth + 1)
    elif isinstance(value, list):
        for inner in value:
            found += _embedded_actions(inner, depth + 1)
    return found


def _verb_keys(name: str, params: dict[str, Any]) -> dict[str, str]:
    """param key -> argparse dest for a verb (long-flag spellings accepted, as verb_argv does)."""
    rows, _ = _arguments(name)
    by_key: dict[str, str] = {}
    for action in rows:
        by_key[action.dest] = action.dest
        for flag in action.option_strings:
            if flag.startswith("--"):
                by_key.setdefault(flag[2:].replace("-", "_"), action.dest)
    return {key: by_key.get(key, key) for key in params}


def artifact_root() -> str:
    """etch's own MCP artifact folder (renders, screenshots, downloads in read-only mode)."""
    from .etch_platform import cache_dir
    return _real(cache_dir() / "mcp-artifacts")


def authorize(call: Call, mode: str | None = None, *, read_only_route: bool = False,
              _depth: int = 0) -> Allowed | Refusal:
    """The only MCP guard. Checks, in order: test.host, the declaration (name and every param), maturity,
    test-only params, the access mode (read-only: effect, write and restricted flags, native writers, host project
    opens; restricted: user steps and risk rows), etch_exec_read's no-write promise, replace flags, the design-file
    guard, read-only outputs, path rules by role (folder limits, deny list), options and embedded paths, nested
    actions. Returns the params to run (risk-row options may be added) or the refusal."""
    try:
        return Allowed(_authorize(call, access_mode() if mode is None else mode, read_only_route, _depth))
    except PolicyRefusal as exc:
        return Refusal(exc.code, exc.text, exc.command)


def enforce(call: Call, mode: str | None = None, *, read_only_route: bool = False) -> dict[str, Any]:
    """authorize() for routes that raise: PolicyRefusal on a refusal, else the params to run."""
    decision = authorize(call, mode, read_only_route=read_only_route)
    if isinstance(decision, Refusal):
        raise PolicyRefusal(decision.message, decision.code, decision.command)
    return decision.params


def guard_action(action: Any, params: Any) -> None:
    """authorize() for one native action (legacy call sites and tests)."""
    enforce(Call("action", str(action), {} if params is None else params))


def _authorize(call: Call, mode: str, read_only_route: bool, depth: int) -> dict[str, Any]:
    name, kind = str(call.name), call.kind
    if kind == "action" and name.startswith("test.host."):   # test-only host actions (overlay dev builds)
        raise PolicyRefusal(f"{name} is a test-only host action and not available over MCP", "TEST_ONLY")
    decl = declaration(kind, name)
    if decl is None:
        what = "a catalogued native action; MCP runs only catalogued actions (etch_search kind=action)" \
            if kind == "action" else f"a declared MCP {kind}"
        raise PolicyRefusal(f"{name} is not {what}", "UNDECLARED")
    if not isinstance(call.params, dict):
        raise PolicyRefusal(f"{name}: params must be an object", "INVALID")
    params = dict(call.params)
    shared = etch_paging.shared_keys(name) if kind == "action" else {}     # limit / page borrow the native role
    if kind == "action":                       # a canonical (new) param name stands for its wire (old) name
        wire = {canonical: old for old, canonical in etch_naming.param_aliases(name).items()}
        shared = {**{key: wire[key] for key in params if key in wire}, **shared}
    keys = _verb_keys(name, params) if kind == "verb" else {key: shared.get(key, key) for key in params}
    roles = {key: decl["params"].get(dest) for key, dest in keys.items()}
    undeclared = sorted(key for key, spec in roles.items() if spec is None)
    if undeclared and kind == "verb":
        raise PolicyRefusal(f"{name}: unknown param(s) {', '.join(undeclared)}; valid: {', '.join(decl['params'])} "
                            f"(etch_describe {name!r})", "UNDECLARED")
    if undeclared:
        raise PolicyRefusal(f"{name} has no declared param {', '.join(undeclared)} (etch_describe {name!r}); MCP "
                            "passes only declared params", "UNDECLARED")
    if kind == "action" and not str(decl.get("maturity", "")).startswith("available"):
        raise PolicyRefusal(f"{name} is {decl.get('maturity')} (its native canary is not promoted); MCP runs only "
                            "promoted actions, whatever the plugin's canary allowlist says", "NOT_PROMOTED")
    by_role: dict[str, list[str]] = {}
    for key, spec in roles.items():
        by_role.setdefault(_role(spec), []).append(key)
    test_only = [key for key in by_role.get("test-only", []) if key in params]
    if test_only:
        raise PolicyRefusal(f"{', '.join(test_only)} is a test-only parameter and not available over MCP", "TEST_ONLY")
    effect = str(decl["effect"])
    if mode == "read-only":
        flags = [key for key in by_role.get("write-flag", []) + by_role.get("restricted-flag", [])
                 if _set(params.get(key))]
        if effect not in _READ_ONLY_EFFECTS or flags:
            raise PolicyRefusal(f"{name} ({effect}{', ' + ', '.join(flags) if flags else ''}) can change documents, "
                                "files or host state; MCP access is read-only (the user's setting: `etch mcp access`)",
                                "READ_ONLY")
        if kind == "action" and effect == "write-artifact":
            raise PolicyRefusal(f"{name} writes its outputs on the Altium host, never into etch's artifact folder; MCP "
                                "access is read-only", "READ_ONLY")
        opens = [key for key in decl.get("opens_host_project") or () for text in _paths(params.get(key))
                 if _host_project(text)]
        if opens:
            raise PolicyRefusal(f"{name}: {', '.join(opens)} names a project on the host, which etch would open in "
                                "Altium; MCP access is read-only (render a local copy or an open document)",
                                "READ_ONLY")
    elif mode == "restricted":
        step = _step(decl, params)
        inherited = _reached_step(decl, keys, params) if kind != "action" and not step else None
        if inherited:
            command = None
            if kind == "verb":
                try:
                    command = human_command(name, params)
                except ValueError:
                    command = None
            raise PolicyRefusal(f"{name} runs {inherited}, which is not run over MCP (restricted mode): "
                                f"{HUMAN_ONLY[inherited]}", "USER_STEP", command or human_command_for(inherited, None))
        if step:
            raise PolicyRefusal(f"{name} is not run over MCP (restricted mode): {STEPS[step]}", "USER_STEP",
                                human_command_for(name, params if kind == "verb" or step == "upload-overwrite" else None, step))
        if decl.get("risk_rows"):
            params = _risk_rows(params)
    if mode == "read-only" and _option_writes(name, by_role, params):
        raise PolicyRefusal(f"{name}: options {', '.join(_option_writes(name, by_role, params))} would write a file; "
                            "MCP access is read-only", "READ_ONLY")
    if read_only_route:
        writes = sorted(key for key in by_role.get("output-path", []) + by_role.get("host-output-path", [])
                        + by_role.get("write-flag", []) if _set(params.get(key))) + _option_writes(name, by_role, params)
        if effect != "read":
            raise PolicyRefusal(f"{name} ({kind}) can change documents or host state: call etch_exec instead",
                                "NOT_READ_ONLY")
        if writes:
            raise PolicyRefusal(f"etch_exec_read writes no file: {name} with {', '.join(writes)} writes one; call "
                                "etch_exec instead", "NOT_READ_ONLY")
    replace = [key for key in by_role.get("replace-flag", []) if params.get(key) is True]
    if replace:
        raise PolicyRefusal(f"{name} with {replace[0]}=true replaces an existing file wholesale; MCP never does that. "
                            "Drop overwrite (a new file is fine) or ask the user to run it", "DESIGN_FILE")
    _design_guard(name, effect, roles, params)
    if mode == "read-only":
        params = _read_only_outputs(kind, name, decl, by_role, params)
    if kind != "action":
        _confine_declared(kind, name, roles, params)
        _reached(call, decl, keys, params, mode, read_only_route, depth)
    for embedded in _embedded_actions(list(params.values())):
        _nested_refusal(embedded, mode, name)
    for key in by_role.get("nested-actions", []):
        for index, inner, inner_params in _nested_rows(name, key, params.get(key)):
            if depth >= 2:
                raise PolicyRefusal(f"{name}: nested action carriers deeper than two levels are not run over MCP",
                                    "INVALID")
            _nested(Call("action", inner, inner_params), mode, read_only_route, depth + 1)
    for key in by_role.get("nested-action", []):
        if params.get(key) is not None:
            if not isinstance(params[key], str) or not params[key].strip():
                raise PolicyRefusal(f"{name}: {key} must be an action name", "INVALID")
            carried = next((k for k in by_role.get("action-params", [])), None)
            inner_params = params.get(carried) if carried else None
            _nested(Call("action", params[key], {} if inner_params is None else inner_params), mode,
                    read_only_route, depth + 1)
    return params


def _condition(values: dict[str, Any], condition: str) -> bool:
    """``if:<param>`` / ``unless:<param>`` (set or not), ``if:<param>=<value>`` (equal as text)."""
    sense, _, rest = condition.partition(":")
    key, equals, wanted = rest.partition("=")
    hit = str(values.get(key)) == wanted if equals else _set(values.get(key))
    return hit if sense == "if" else not hit


def _reached_step(decl: dict[str, Any], keys: dict[str, str], params: dict[str, Any]) -> str | None:
    """The person-only native action a wrapper runs with these params (its ``reaches`` rows), if any."""
    values = {keys.get(key, key): value for key, value in params.items()}
    for row in decl.get("reaches") or ():
        conditions = [str(item) for item in row[1:] if item != "writes"]
        if str(row[0]) in HUMAN_ONLY and all(_condition(values, condition) for condition in conditions):
            return str(row[0])
    return None


def _reached(call: Call, decl: dict[str, Any], keys: dict[str, str], params: dict[str, Any], mode: str,
             read_only_route: bool, depth: int) -> None:
    """The native actions a verb or tool runs on the host. ``forwards``: the tool passes its params (options
    merged) to that action, which gets the full authorize (read-only: no host output at all). ``reaches``: rows of
    [action, *conditions]; when the conditions hold, the wrapper inherits the action's host writes (read-only,
    etch_exec_read; the person-only step is inherited earlier, :func:`_reached_step`). ``writes`` marks an action the wrapper hands a host output."""
    name, kind = str(call.name), call.kind
    forward = decl.get("forwards")
    if forward:
        inner = {key: value for key, value in params.items()
                 if value is not None and _role(decl["params"].get(key)) != "options"}
        for key in params:
            if _role(decl["params"].get(key)) == "options" and isinstance(params[key], dict):
                inner.update(params[key])
        _nested(Call("action", str(forward), inner), mode, read_only_route, depth + 1)
    values = {keys.get(key, key): value for key, value in params.items()}
    for row in decl.get("reaches") or ():
        action, conditions = str(row[0]), [str(item) for item in row[1:] if item != "writes"]
        if not all(_condition(values, condition) for condition in conditions):
            continue
        inner_decl = declaration("action", action)
        writes = "writes" in row[1:] or inner_decl is None or inner_decl["effect"] != "read"
        if mode == "read-only" and writes:
            raise PolicyRefusal(f"{name} runs {action}, which writes on the Altium host; MCP access is read-only",
                                "READ_ONLY")
        if read_only_route and writes:
            raise PolicyRefusal(f"{name} runs {action}, which writes on the Altium host: call etch_exec instead",
                                "NOT_READ_ONLY")


def _nested(call: Call, mode: str, read_only_route: bool, depth: int) -> None:
    """A carried action gets the full authorize; its refusal keeps its own code. A canonical action or param name
    maps to its wire name first (etch_naming.resolve), as the carrier's own call path does before it runs."""
    from .etch_daily import InputError
    try:
        name, params, _ = etch_naming.resolve(str(call.name), call.params)
    except InputError as error:
        raise PolicyRefusal(f"{call.name}: {error}", "INVALID") from error
    _authorize(Call(call.kind, name, params), mode, read_only_route, depth)


def _host_project(text: str) -> bool:
    """A host-side (not client-local) Altium project path: etch would open it in Altium to work on it."""
    from .etch_daily import is_native_path
    return text.strip().lower().rstrip(" .").endswith(".prjpcb") and not os.path.lexists(text) and \
        is_native_path(text.strip())


def _option_writes(name: str, by_role: dict[str, list[str]], params: dict[str, Any]) -> list[str]:
    """Set option keys whose declared role writes (output-path, host-output-path, write-flag)."""
    found = []
    for key in by_role.get("options", []):
        value = params.get(key)
        if isinstance(value, str) and value.strip():
            if key.endswith("_file"):
                _refuse_bad([(key, value)], path_roots())   # confined before it is read (nothing leaks)
            value = _load_json(value) if key.endswith("_file") else _json_or_none(value)
        if isinstance(value, dict):
            found += [f"{key}.{item}" for item, inner in value.items()
                      if _name_roles().get(str(item)) in _WRITE_ROLES and _set(inner)]
    return found


def _json_or_none(text: str) -> Any:
    try:
        return json.loads(text)
    except ValueError:
        return None


def _nested_refusal(action: str, mode: str, carrier: str) -> None:
    """An {action: X} object nested anywhere in params: test.host, a user step or (read-only) a write is refused."""
    if action.startswith("test.host."):
        raise PolicyRefusal(f"{action} nested in {carrier} is a test-only host action and not run over MCP",
                            "TEST_ONLY")
    decl = declaration("action", action)
    if mode == "restricted" and action in HUMAN_ONLY:
        raise PolicyRefusal(f"{action} nested in {carrier} is not run over MCP: {HUMAN_ONLY[action]}",
                            "USER_STEP",
                            human_command_for(action, None))
    if mode == "read-only" and decl is not None and decl["effect"] not in _READ_ONLY_EFFECTS:
        raise PolicyRefusal(f"{action} nested in {carrier} can change documents; MCP access is read-only",
                            "READ_ONLY")


def _nested_rows(name: str, key: str, value: Any) -> list[tuple[int, str, Any]]:
    """The {action, params} rows of a nested-actions param (a list, or an object holding ``operations``)."""
    if value is None:
        return []
    rows = value.get("operations") if isinstance(value, dict) else value
    where = f"{key}.operations" if isinstance(value, dict) else key
    if rows is None and isinstance(value, dict):
        return []
    if not isinstance(rows, list):
        raise PolicyRefusal(f"{name}: {where} must be a list of {{action, params}} objects", "INVALID")
    found = []
    for index, item in enumerate(rows):
        if not isinstance(item, dict) or not isinstance(item.get("action"), str) or not item["action"].strip():
            raise PolicyRefusal(f"{name}: operation {index} must be an object with an action name", "INVALID")
        found.append((index, item["action"], {} if item.get("params") is None else item["params"]))
    return found


def _design_guard(name: str, effect: str, roles: dict[str, Any], params: dict[str, Any]) -> None:
    hits: list[str] = []
    for key, spec in roles.items():
        role, value = _role(spec), params.get(key)
        if role in ("output-path", "host-output-path") or (effect == "destructive" and role in _PATH_ROLES):
            hits += [f"{key}={text}" for text in _paths(value) if is_design_file(text)]
        if role == "value" and isinstance(value, (dict, list)):
            hits += _nested_design_hits(value, key)
    echo = _PLAN_PATH_ECHO.get(name)
    if echo is not None:
        nested, field, top = echo
        own = params.get(top)
        hits = [hit for hit in hits if not (isinstance(own, str) and hit.startswith(f"{nested}.{field}=")
                                            and _same_file(hit.split("=", 1)[1], own))]
    if hits:
        raise _design_refusal(hits)


#: Actions whose plan object repeats the action's own design path: (plan key, field, top-level param). That
#: echo is allowed only when it names the same file as the already-validated top-level param.
_PLAN_PATH_ECHO = {"pcb.groups.apply": ("plan", "path", "path")}


def _same_file(first: str, second: str) -> bool:
    """Same file after normalisation: case-insensitive, `.`/`..` resolved (Windows rules for host paths)."""
    import ntpath
    def norm(text: str) -> str:
        if re.match(r"^(?:[A-Za-z]:[\\/]|\\\\)", text):
            return ntpath.normcase(ntpath.normpath(text))
        return os.path.normcase(os.path.realpath(os.path.expanduser(text))).lower()
    return norm(first) == norm(second)


def _read_only_outputs(kind: str, name: str, decl: dict[str, Any], by_role: dict[str, list[str]],
                       params: dict[str, Any]) -> dict[str, Any]:
    """Read-only mode: outputs go only into etch's artifact folder (a host path is never one); an unset artifact
    param of a write-artifact name is pointed there."""
    root = artifact_root()
    artifact = decl.get("artifact")
    if artifact and not _set(params.get(artifact)):
        os.makedirs(root, exist_ok=True)
        slug = re.sub(r"[^a-z0-9]+", "-", name.lower()).strip("-")
        params = {**params, artifact: os.path.join(root, f"{slug}-{uuid.uuid4().hex[:12]}")}
    outside = []
    for key in by_role.get("output-path", []) + by_role.get("host-output-path", []):
        for text in _paths(params.get(key)):
            if not text.strip():
                continue
            resolved = os.path.realpath(os.path.join(os.getcwd(), os.path.expanduser(text.strip())))
            if kind == "action" or key in by_role.get("host-output-path", []) or not _inside(resolved, root):
                outside.append(key)
    if outside:
        raise PolicyRefusal(f"{name}: {', '.join(sorted(set(outside)))} would write outside etch's artifact folder "
                            f"({root}); MCP access is read-only, so outputs go only there", "READ_ONLY")
    return params


def _risk_rows(params: dict[str, Any], *, options_key: str = "options") -> dict[str, Any]:
    """Restricted mode, daily library convergence: require_risk_approval forced on, risk-approving options refused."""
    options = params.get(options_key)
    if isinstance(options, str) and options.strip():
        try:
            options = json.loads(options)
        except json.JSONDecodeError:
            raise PolicyRefusal("options must be a JSON object", "INVALID") from None
    file = params.get("options_file")
    if file:
        _refuse_bad([("options_file", str(file))], path_roots())
        try:
            loaded = json.loads(Path(str(file)).expanduser().read_text(encoding="utf-8-sig"))
        except (OSError, ValueError):
            raise PolicyRefusal("options_file must be a readable JSON object", "INVALID") from None
        options = {**(loaded if isinstance(loaded, dict) else {}), **(options if isinstance(options, dict) else {})}
    risky = sorted(RISK_APPROVAL_OPTIONS & set(options)) if isinstance(options, dict) else []
    if risky:
        raise PolicyRefusal(f"{', '.join(risky)} would approve electrical-risk rows on the agent's word; "
                            + _RISK_STOP.format(command=HUMAN_STEP_COMMAND["apply"]), "USER_STEP",
                            HUMAN_STEP_COMMAND["apply"])
    return {**params, "require_risk_approval": True}


def force_risk_approval(arguments: dict[str, Any], *, options_key: str = "options") -> dict[str, Any]:
    """The daily-apply arguments MCP runs (the adapter's second check): restricted mode applies the risk-row rule."""
    return _risk_rows(arguments, options_key=options_key) if restricted() else arguments


def risk_stop(value: dict[str, Any], library: Any, desired: Any) -> dict[str, Any]:
    """A daily apply blocked on electrical risk: name the `etch apply` command the user runs."""
    if value.get("status") == "blocked" and value.get("reason") == "electrical-risk approval required":
        command = "etch " + etch_platform.command_line([str(word) for word in ("apply", library, desired) if word])
        value = {**value, "command": command, "user_step": _RISK_STOP.format(command=command)}
    return value


#: Test-only params (fault injection), from the declarations: hidden from describe, refused on every route.
DENIED_PARAMS = frozenset(key for table in (caps.VERBS, caps.TOOLS, caps.ACTIONS) for decl in table.values()
                          for key, spec in decl["params"].items() if _role(spec) == "test-only")

#: Raw host tools (MCP-only, no CLI verb) reachable through etch_exec by their tool name.
RAW_TOOLS = ("etch_health", "etch_profile", "etch_profile_control", "etch_capabilities", "etch_activity", "etch_wait_idle", "etch_recovery", "etch_submit",
             "etch_cancel", "etch_replay", "etch_artifacts", "etch_download_artifact", "etch_upload_artifact",
             "etch_stage_library_bundle", "etch_capture_ui", "etch_converge", "etch_recover", "etch_capture_generator")

_HIDDEN = {"help", "json", "instance", "wait_timeout", "detach"}


@functools.lru_cache(maxsize=1)
def _parser() -> argparse.ArgumentParser:
    from .etch_cli import build_parser
    return build_parser()


def _subparsers(parser: argparse.ArgumentParser) -> argparse._SubParsersAction | None:
    return next((action for action in parser._actions if isinstance(action, argparse._SubParsersAction)), None)


def verb_parser(name: str) -> tuple[argparse.ArgumentParser, str, str | None]:
    """(sub-parser, summary, dest of the positional fixed by the name) of a catalogued verb."""
    if name not in VERBS:
        raise ValueError(f"unknown verb {name!r}")
    parser, summary, fixed = _parser(), "", None
    for word in name.split():
        sub = _subparsers(parser)
        if sub is not None and word in sub.choices:
            summary = next((action.help for action in sub._choices_actions if action.dest == word), None) or summary
            parser = sub.choices[word]
            continue
        choice = next(action for action in parser._actions
                      if not action.option_strings and action.choices and word in action.choices)
        fixed = choice.dest
    return parser, str(summary or ""), fixed


def _arguments(name: str) -> tuple[list[argparse.Action], bool]:
    parser, _, fixed = verb_parser(name)
    rows = [action for action in parser._actions
            if action.dest not in _HIDDEN and action.dest not in DENIED_PARAMS and action.dest != fixed
            and action.help != argparse.SUPPRESS
            and not isinstance(action, argparse._SubParsersAction)]
    return rows, any(action.dest == "json" for action in parser._actions)


def _is_flag(action: argparse.Action) -> bool:
    return isinstance(action, (argparse._StoreTrueAction, argparse._StoreFalseAction))


def _is_list(action: argparse.Action) -> bool:
    return isinstance(action, argparse._AppendAction) or action.nargs in ("+", "*") or isinstance(action.nargs, int)


def _type(action: argparse.Action) -> str:
    if _is_flag(action):
        return "boolean"
    base = {int: "integer", float: "number"}.get(action.type, "string")   # type: ignore[arg-type]
    return f"{base}[]" if _is_list(action) else base


def _required(action: argparse.Action) -> bool:
    return action.nargs not in ("?", "*") if not action.option_strings else bool(action.required)


def _param(action: argparse.Action) -> dict[str, Any]:
    row: dict[str, Any] = {"name": action.dest, "type": _type(action)}
    if _required(action):
        row["required"] = True
    if action.option_strings:
        row["flag"] = max(action.option_strings, key=len)
    else:
        row["positional"] = True
    default = action.default
    if default not in (None, False, [], argparse.SUPPRESS) and not (isinstance(action, argparse._StoreFalseAction)):
        row["default"] = str(default) if isinstance(default, Path) else default
    if action.choices:
        row["choices"] = list(action.choices)
    if action.help:
        row["help"] = action.help
    return row


def verb_schema_rows(name: str) -> tuple[list[dict[str, Any]], dict[str, str], list[list[str]]]:
    """(describe param rows, long-flag alias -> dest, required mutually exclusive groups) of a verb: the input of
    etch_schemas.verb_schema, read from the same argparse definitions as describe and verb_argv."""
    rows, _ = _arguments(name)
    dests = {action.dest for action in rows}
    aliases: dict[str, str] = {}
    for action in rows:
        for flag in action.option_strings:
            key = flag[2:].replace("-", "_")
            if flag.startswith("--") and key not in dests:
                aliases.setdefault(key, action.dest)
    groups = [[action.dest for action in group._group_actions] for group in verb_parser(name)[0]._mutually_exclusive_groups
              if group.required]
    return [_param(action) for action in rows], aliases, groups


def _placeholder(row: dict[str, Any]) -> Any:
    if row.get("choices"):
        return row["choices"][0]
    return {"string": f"<{row['name']}>", "integer": 0, "number": 0.0, "boolean": True}.get(row["type"], [f"<{row['name']}>"])


# --------------------------------------------------------------------------- catalog

def _raw_tool_rows(tools: list[dict[str, Any]]) -> list[dict[str, Any]]:
    by_name = {tool["name"]: tool for tool in tools}
    return [{**_entry("tool", name), "summary": etch_actions.summary(by_name[name]["description"])} for name in RAW_TOOLS]


def _entry(kind: str, name: str, *, effect: bool = False) -> dict[str, Any]:
    """name, kind and read_only (effect == read) of one catalogued name from its capability declaration: the one
    source behind etch_search rows and etch_describe. effect=True adds the declared effect (describe only; search
    rows stay compact)."""
    declared = (declaration(kind, etch_naming.wire_name(name) if kind == "action" else name) or {}).get("effect")
    return {"name": name, "kind": kind, "read_only": declared == "read", **({"effect": declared} if effect else {})}


def entries(tools: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """Every catalogued name: native actions, client verbs and raw host tools."""
    rows = []
    for name in VERBS:
        summary = verb_parser(name)[1] + (f": {name.split()[-1]}" if verb_parser(name)[2] else "")
        if name in HUMAN_ONLY:
            summary = "user step: " + summary
        rows.append({**_entry("verb", name), "summary": etch_actions.summary(summary)})
    actions = [{**_entry("action", row["action"]),
                "summary": etch_actions.summary(("user step: " if row["action"] in HUMAN_ONLY else "")
                                                + row["description"])} for row in etch_actions.catalogue()]
    renamed = etch_naming.renamed()        # canonical rows; the old (wire) rows stay as hidden legacy aliases
    actions += [{**row, "name": renamed[row["name"]]} for row in actions if row["name"] in renamed]
    return rows + _raw_tool_rows(tools) + actions


def classify(name: str, params: dict[str, Any] | None, tools: list[dict[str, Any]]) -> dict[str, Any]:
    """The catalog entry with the server's verdict for this call: read_only (effect read and no output set)."""
    entry = dict(lookup(name, tools))
    decision = authorize(Call(entry["kind"], name, params or {}), read_only_route=True)
    entry["read_only"] = isinstance(decision, Allowed)
    return entry


def lookup(name: str, tools: list[dict[str, Any]]) -> dict[str, Any]:
    if name in VERBS:
        return _entry("verb", name, effect=True)
    if name in RAW_TOOLS:
        return {**next(row for row in _raw_tool_rows(tools) if row["name"] == name), **_entry("tool", name, effect=True)}
    if name in _catalogue_rows():
        return _entry("action", name, effect=True)
    import difflib
    names = [entry["name"] for entry in entries(tools)]
    close = difflib.get_close_matches(name, names, n=5, cutoff=0.5)
    raise PolicyRefusal(f"unknown name {name!r}" + (f"; did you mean: {', '.join(close)}" if close
                                                    else "; see etch_search"), "UNDECLARED")


#: Search words an agent uses for a concept the catalogue names differently (query word -> extra words that
#: also count as a hit). Small and literal: it only widens matching, it never hides a row.
SEARCH_SYNONYMS: dict[str, tuple[str, ...]] = {
    "gerber": ("outputs", "fab"), "drill": ("outputs", "fab"), "fabrication": ("outputs", "fab"),
    "manufacturing": ("outputs",), "pick": ("outputs", "assembly"), "bom": ("outputs", "bom"),
    "step": ("step",), "netlist": ("view", "netlist"), "graph": ("netlist", "view"), "connections": ("netlist",),
    "connection": ("netlist",), "overview": ("summary",), "orientation": ("summary", "status"),
    "place": ("placement", "instantiate"), "part": ("component", "parts"), "parts": ("component", "part"),
    "sheet": ("schdoc",), "schematic": ("sheet", "schdoc"), "footprint": ("pcblib", "ipc"),
    "symbol": ("schlib",), "drc": ("drc", "check"), "erc": ("check", "erc"), "rule": ("rules",),
    "cluster": ("groups",), "group": ("groups",),
}


@functools.lru_cache(maxsize=None)
def _search_text(kind: str, name: str) -> str:
    """Everything an agent may search for besides the name and summary: the full description, the family and,
    for verbs, every option's help (lower case)."""
    if kind == "verb":
        parser, summary, _ = verb_parser(name)
        helps = " ".join(f"{' '.join(action.option_strings)} {action.dest} {action.help or ''}"
                         for action in parser._actions)
        return f"{summary} {parser.description or ''} {helps}".lower()
    if kind == "action":
        row = _catalogue_rows().get(etch_naming.wire_name(name)) or {}
        return f"{row.get('family', '')} {row.get('description', '')}".lower()
    return ""


def _long_summary(row: dict[str, Any]) -> str:
    """The whole one-line summary (a verb's help line, an action's description) rather than its first clause."""
    if row["kind"] == "verb":
        return verb_parser(row["name"])[1]
    if row["kind"] == "action":
        return str((_catalogue_rows().get(etch_naming.wire_name(row["name"])) or {}).get("description", ""))
    return row["summary"]


def _hits(word: str, text: str) -> bool:
    return word in text or any(alt in text for alt in SEARCH_SYNONYMS.get(word, ()))


#: Last name parts that make a set: one search row per name prefix holding two or more of them (same kind).
TRIAD = ("pull", "plan", "apply")


def _required_names(kind: str, name: str, tools: list[dict[str, Any]]) -> list[str] | None:
    """The required params of one catalogued name in call order (None: not derivable from the source)."""
    if kind == "action":
        hint = etch_actions.params().get(etch_naming.wire_name(name)) or {}
        if "params" not in hint:
            return None
        return [key for key, field in etch_naming.present_params(name, hint["params"]).items() if key not in DENIED_PARAMS
                and (field.get("required") is True or str(field.get("required", "")).startswith("required"))]
    if kind == "tool":
        tool = next((tool for tool in tools if tool["name"] == name), None) or {}
        return [key for key in (tool.get("inputSchema") or {}).get("required", []) if key not in DENIED_PARAMS]
    rows, _ = _arguments(name)
    names = [action.dest for action in rows if _required(action)]
    parser = verb_parser(name)[0]
    names += ["|".join(action.dest for action in group._group_actions) for group in parser._mutually_exclusive_groups
              if group.required]
    return names


def signature(kind: str, name: str, tools: list[dict[str, Any]]) -> str:
    """`name(required, params)`; `name(?)` when the params are not derivable (etch_describe has the details)."""
    names = _required_names(kind, name, tools)
    return f"{name}({'?' if names is None else ', '.join(names)})"


#: Legacy direct writers kept as aliases for one release: search hides them unless include_legacy, describe names the
#: replacement, and a call carries an ACTION_DEPRECATED warning. Each replacement is a promoted plan/apply (IR) route.
LEGACY_ACTIONS: dict[str, dict[str, str]] = {
    "outjob.apply": {"replacement": "design.outjob.plan", "then": "design.outjob.apply"},
    "variant.apply": {"replacement": "design.variant.plan", "then": "design.variant.apply"},
    "draftsman.apply": {"replacement": "design.draftsman.plan", "then": "design.draftsman.apply"},
    "library.plan": {"replacement": "library.state.plan", "then": "library.state.apply"},
}
LEGACY_REMOVAL = "next minor"

#: Hidden-row reason codes (the `hidden` breakdown keys) and the text a row carries.
HIDDEN_TEXT = {"not_promoted": "not promoted", "overlay_absent": "needs the private overlay (not in this build)",
               "legacy": "legacy alias",
               "script": "runs a host-allowlisted script (destructive; describe it by name)"}
#: Script execution (architecture invariant 10): callable by name, never offered in a default search.
SCRIPT_ACTIONS = frozenset({"system.script.plan", "system.script.apply"})


def deprecation(name: str) -> dict[str, str] | None:
    """describe's `deprecated` block of a legacy alias, or None."""
    legacy = LEGACY_ACTIONS.get(name)
    return None if legacy is None else {"replacement": legacy["replacement"], "then": legacy["then"],
                                        "removal": LEGACY_REMOVAL}


def deprecation_warning(name: str) -> dict[str, Any] | None:
    """The ACTION_DEPRECATED warning a call of a legacy alias carries (MCP and `etch call` alike), or None."""
    legacy = LEGACY_ACTIONS.get(name)
    if legacy is None:
        return None
    step = legacy["replacement"]
    return {"code": "ACTION_DEPRECATED",
            "message": f"{name} is a legacy alias, removed in the {LEGACY_REMOVAL} release: use {step} "
                       f"then {legacy['then']}",
            "replacement": step, "removal": LEGACY_REMOVAL,
            "next": {"mcp": f"etch_exec name={step}", "cli": f"etch call {step}"}}


def hidden_code(row: dict[str, Any]) -> str | None:
    """Why a search row is hidden by default (a HIDDEN_TEXT key): a native action whose canary is not promoted (MCP
    refuses it), one that needs the private overlay when this build has none, or a legacy alias (LEGACY_ACTIONS)."""
    if row["kind"] != "action":
        return None
    wire = etch_naming.wire_name(row["name"])
    if not str((_catalogue_rows().get(wire) or {}).get("maturity", "")).startswith("available"):
        return "not_promoted"
    if wire in etch_actions.overlay_requirements()["unavailable"] and not _overlay_build():
        return "overlay_absent"
    if row["name"] in LEGACY_ACTIONS or row["name"] in etch_naming.renamed():
        return "legacy"
    if row["name"] in SCRIPT_ACTIONS:
        return "script"
    return None


def hidden_reason(row: dict[str, Any]) -> str | None:
    """The text of :func:`hidden_code` a hidden row carries (a legacy row names its replacement)."""
    code = hidden_code(row)
    if code == "legacy":
        replacement = (LEGACY_ACTIONS.get(row["name"]) or {}).get("replacement") or etch_naming.canonical_name(row["name"])
        return f"legacy alias: use {replacement}"
    return HIDDEN_TEXT.get(code) if code else None


@functools.lru_cache(maxsize=1)
def _overlay_build() -> bool:
    from . import etch_ops, etch_site
    return etch_ops.re_overlay_root() is not None or etch_site.expect_re_overlay()


def _triad_base(row: dict[str, Any]) -> tuple[str, str] | None:
    sep = " " if row["kind"] == "verb" else "."
    base, _, last = row["name"].rpartition(sep)
    return (f"{row['kind']}:{base}", last) if base and last in TRIAD else None


def _collapse(rows: list[dict[str, Any]], tools: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """One row per pull/plan/apply set (the prefix named once, members as `plan(params)`), at the place of its
    best-ranked member; a set with one member left after filtering stays a plain row."""
    groups: dict[str, list[dict[str, Any]]] = {}
    for row in rows:
        key = _triad_base(row)
        if key:
            groups.setdefault(key[0], []).append(row)
    out, done = [], set()
    for row in rows:
        key = _triad_base(row)
        if not key or len(groups[key[0]]) < 2:
            out.append({**row, "sig": signature(row["kind"], row["name"], tools)})
            continue
        if key[0] in done:
            continue
        done.add(key[0])
        members = sorted(groups[key[0]], key=lambda item: TRIAD.index(_triad_base(item)[1]))   # type: ignore[index]
        lead = next((item for item in members if _triad_base(item)[1] == "plan"), members[0])   # type: ignore[index]
        base = key[0].split(":", 1)[1]
        out.append({"name": base, "kind": row["kind"], "read_only": all(item["read_only"] for item in members),
                    "members": [signature(item["kind"], item["name"], tools)[len(base) + 1:] for item in members],
                    "summary": lead["summary"],
                    **({"hidden": lead["hidden"]} if all(item.get("hidden") for item in members) else
                       {"hidden_members": {_triad_base(item)[1]: item["hidden"]   # type: ignore[index]
                                           for item in members if item.get("hidden")}}
                       if any(item.get("hidden") for item in members) else {})})
    return out


def triad_members(name: str, tools: list[dict[str, Any]]) -> list[str]:
    """The full names of the pull/plan/apply set a search row named ``name`` stands for ([] when none)."""
    members = [row["name"] for row in entries(tools) if (_triad_base(row) or ("", ""))[0].split(":", 1)[-1] == name
               and row["name"] != name]
    members.sort(key=lambda member: TRIAD.index(member.rsplit(" " if " " in member else ".", 1)[-1]))
    return members if len(members) >= 2 else []


def search(tools: list[dict[str, Any]], query: str | None = None, *, read_only: bool | None = None,
           kind: str | None = None, limit: int = 12, include_hidden: bool = False,
           include_legacy: bool = False) -> dict[str, Any]:
    """Rows whose name, summary, description or option help hold every query word (or a synonym of it), name hits
    first. With no row holding every word, the rows holding the most words come back with match = partial.
    Each row carries the required-param signature; a pull/plan/apply set is one row with its members. Rows that
    are hidden by default (hidden_code) are left out and counted per reason in `hidden`; include_legacy shows the
    legacy aliases, include_hidden every row. The reply stays under
    the inline cap: rows beyond it count as truncated."""
    from . import etch_ops
    words = (query or "").lower().split()
    pool = []
    for row in entries(tools):
        if (read_only is not None and row["read_only"] != read_only) or (kind and row["kind"] != kind):
            continue
        code = hidden_code(row)
        pool.append({**row, "hidden": hidden_reason(row), "_hidden": code} if code else row)

    def text(row: dict[str, Any]) -> str:
        return (f"{row['name']} {row['summary']} {(RECIPES.get(row['name']) or {}).get('keywords', '')} ".lower()
                + _search_text(row["kind"], row["name"]))

    rows = [row for row in pool if all(_hits(word, text(row)) for word in words)]
    value: dict[str, Any] = {}
    if rows:
        def rank(row: dict[str, Any]) -> tuple[bool, int]:
            name = row["name"].lower()
            short = f"{_long_summary(row)} {(RECIPES.get(row['name']) or {}).get('keywords', '')}".lower()
            return (not all(word in name for word in words),
                    -(2 * sum(_hits(word, name) for word in words) + sum(_hits(word, short) for word in words)))
        rows.sort(key=rank)          # every word in the name first, then by name and summary hits (stable)
    elif words:
        scored = [(sum(_hits(word, text(row)) for word in words)
                   + sum(word in row["name"].lower() for word in words), index, row) for index, row in enumerate(pool)]
        rows = [row for score, _, row in sorted(scored, key=lambda item: (-item[0], item[1])) if score > 0]
        if rows:
            value["match"] = "partial"
    shown = set(HIDDEN_TEXT) if include_hidden else {"legacy"} if include_legacy else set()
    hidden: dict[str, int] = {}
    for row in rows:
        if row.get("_hidden") and row["_hidden"] not in shown:
            hidden[row["_hidden"]] = hidden.get(row["_hidden"], 0) + 1
    rows = _collapse([{key: item for key, item in row.items() if key != "_hidden"} for row in rows
                      if not row.get("_hidden") or row["_hidden"] in shown], tools)
    limit = max(1, int(limit))
    value = {"count": len(rows), "results": rows[:limit], **value}
    budget = etch_ops.reply_inline_max_bytes() - 512
    while len(value["results"]) > 1 and len(json.dumps(value, separators=(",", ":"), ensure_ascii=False)
                                            .encode("utf-8")) > budget:
        value["results"] = value["results"][:max(1, len(value["results"]) * 9 // 10)]
    if len(rows) > len(value["results"]):
        value["truncated"] = len(rows) - len(value["results"])
        if len(value["results"]) < limit:
            value["truncated_by"] = "reply cap: narrow with query or kind"
    if hidden:
        value["hidden"] = dict(sorted(hidden.items()))
        value["hidden_hint"] = ("legacy aliases: include_legacy=true; " if "legacy" in hidden else "") + \
            "every row (also not callable here): include_hidden=true"
    if not rows:
        value["hint"] = "no match: try one word, a family (pcb, schematic, library, outjob) or etch_search with no query"
    return value


#: Worked parameters for actions whose shape the handler hints cannot show (nested recipes). Placeholders in <>.
RECIPES: dict[str, dict[str, Any]] = {
    "symbol.placement.apply": {
        "keywords": "place a part symbol component on a schematic sheet",
        "params": {"project_path": "<host .PrjPcb>", "library_path": "<host .SchLib>",
                   "expected_library_hash": "<native_sha256 of the SchLib from etch_exec name=pull>",
                   "desired": {"schema": "org.etch.symbol-placement"}, "expected_desired_hash": "<any plan label>",
                   "placement": {"objects": [{"kind": "component", "sheet": "<SchDoc name without .SchDoc>",
                                              "stable_id": "<new unique id, e.g. 8 upper-case letters>",
                                              "lib_reference": "<symbol name in the SchLib>", "designator": "U9",
                                              "part_id": 1, "at_nm": [50800000, 101600000]}]}},
        "note": "places a SchLib symbol on a sheet of the project (create only: an existing stable_id is skipped), "
                "then compiles the project. at_nm is the sheet position in nanometres (2.54 mm = 100 mil grid); "
                "expected_library_hash binds the placement to the library you read: pull it first and pass its "
                "native_sha256.",
    },
}

#: Keys of a native action description that only `verbose` returns (static source notes and side-effect tables).
_DESCRIBE_VERBOSE_KEYS = ("source", "guarantees", "errors", "common_errors")


def _example_tool(name: str, kind: str, read_only: bool, example: dict[str, Any]) -> str:
    """etch_exec_read only when the example call itself passes the read-only route (a required output path does not)."""
    if not read_only:
        return "etch_exec"
    try:
        decision = authorize(Call(kind, name, example), read_only_route=True)
    except PolicyRefusal as exc:
        return "etch_exec" if exc.code == "NOT_READ_ONLY" else "etch_exec_read"
    return "etch_exec" if isinstance(decision, Refusal) and decision.code == "NOT_READ_ONLY" else "etch_exec_read"


def describe(name: str, tools: list[dict[str, Any]], *, verbose: bool = False) -> dict[str, Any]:
    entry = lookup(etch_naming.wire_name(name), tools)
    if entry["kind"] == "action":
        entry["name"] = name                            # the canonical name as asked (etch_actions.describe maps it)
        value = {**etch_actions.describe(name), **entry}
        value.pop("action", None)                       # the same as name
        value.pop("mutating", None)                     # native "design bytes change" flag; effect is the one source
        value.pop("note", None)                         # the same for every action: stated once in the MCP instructions
        if not verbose:
            stripped = [key for key in _DESCRIBE_VERBOSE_KEYS if value.pop(key, None) is not None]
            if stripped:
                value["omitted"], value["more"] = stripped, "verbose=true"
        if isinstance(value.get("params"), dict):
            value["params"] = {key: field for key, field in value["params"].items() if key not in DENIED_PARAMS}
        if name in HUMAN_ONLY and restricted():
            value["human_only"] = HUMAN_ONLY[name]
        elif value.get("params"):
            example = {key: field.get("default", _placeholder({"name": key, "type": field.get("type", "string")}))
                       for key, field in value["params"].items() if str(field.get("required", "")).startswith("required")
                       or field.get("required") is True}
            value["example"] = {"tool": _example_tool(name, "action", entry["read_only"], example),
                                "arguments": {"name": name, "params": example}}
        if name in RECIPES:
            value["recipe"] = {key: item for key, item in RECIPES[name].items() if key != "keywords"}
        shared = etch_paging.shared_keys(name)
        if shared:
            value["paging"] = {"params": {key: f"alias of {native}" for key, native in shared.items()},
                               "reply": "result.paging: limit, page (0-based), truncated, next_page, hint; a read without a native page adds total and next_calls (complete params sets covering all rows)"}
        if name in LEGACY_ACTIONS:
            value["deprecated"] = deprecation(name)
        elif etch_naming.deprecation(name):
            value["deprecated"] = etch_naming.deprecation(name)
        return value
    if entry["kind"] == "tool":
        tool = next(tool for tool in tools if tool["name"] == name)
        schema = tool["inputSchema"]
        return {**entry, "description": tool["description"],
                "params": {key: field for key, field in schema.get("properties", {}).items() if key not in DENIED_PARAMS},
                "required": schema.get("required", [])}
    rows, _ = _arguments(name)
    params = [_param(action) for action in rows]
    example = {row["name"]: _placeholder(row) for row in params if row.get("required")}
    value = {**entry, "summary": verb_parser(name)[1], "params": params,
             "example": {"tool": _example_tool(name, "verb", entry["read_only"], example),
                         "arguments": {"name": name, "params": example}},
             "cli": human_command(name, example)}
    parser = verb_parser(name)[0]
    groups = [[action.dest for action in group._group_actions] for group in parser._mutually_exclusive_groups
              if group.required]
    if groups:
        value["one_of"] = groups
    if name in HUMAN_ONLY and restricted():
        value["human_only"] = HUMAN_ONLY[name]
    return value


def _cli_value(value: Any) -> str:
    if isinstance(value, (dict, list)):
        import json
        return json.dumps(value, separators=(",", ":"))
    return str(value).lower() if isinstance(value, bool) else str(value)


def verb_argv(name: str, params: dict[str, Any] | None, *, json: bool = True, readable: bool = False) -> list[str]:
    """The `etch` operands (after the verb words) for ``params`` keyed by describe's names (or long flags)."""
    rows, has_json = _arguments(name)
    by_key: dict[str, argparse.Action] = {}
    for action in rows:
        by_key[action.dest] = action
        for flag in action.option_strings:
            if flag.startswith("--"):
                by_key.setdefault(flag[2:].replace("-", "_"), action)
    params = dict(params or {})
    unknown = sorted(key for key in params if key not in by_key)
    if unknown:
        raise ValueError(f"{name}: unknown param(s) {', '.join(unknown)}; valid: "
                         f"{', '.join(action.dest for action in rows)} (etch_describe {name!r})")
    values = {by_key[key].dest: value for key, value in params.items()}
    parser, _, fixed = verb_parser(name)
    positionals: list[str] = []
    options: list[str] = []
    skipped: str | None = None
    for action in parser._actions:          # parser order: a fixed choice word sits where its positional is
        if action.option_strings or isinstance(action, argparse._SubParsersAction):
            continue
        if action.dest == fixed:
            positionals.append(name.split()[-1])
            continue
        if action not in rows:
            continue
        value = values.get(action.dest)
        if value is None or value == []:
            if _required(action):
                raise ValueError(f"{name}: missing required param {action.dest} (etch_describe {name!r})")
            skipped = skipped or action.dest
            continue
        if skipped:
            raise ValueError(f"{name}: {action.dest} needs {skipped} (positional order)")
        positionals += [_cli_value(item) for item in value] if isinstance(value, list) and _is_list(action) \
            else [_cli_value(value)]
    for action in rows:
        if not action.option_strings:
            continue
        value = values.get(action.dest)
        if value is None:
            if action.required:
                raise ValueError(f"{name}: missing required param {action.dest} (etch_describe {name!r})")
            continue
        flag = max(action.option_strings, key=len)
        if _is_flag(action):
            if bool(value) == isinstance(action, argparse._StoreTrueAction):
                options.append(flag)
        elif isinstance(action, argparse._AppendAction):
            options += [f"{flag}={_cli_value(item)}" for item in (value if isinstance(value, list) else [value])]
        elif _is_list(action):
            items = [_cli_value(item) for item in (value if isinstance(value, list) else [value])]
            if any(item.startswith("-") for item in items):
                raise ValueError(f"{name}: {action.dest} values must not start with '-'")
            options += [flag, *items]
        else:
            options.append(f"{flag}={_cli_value(value)}")
    if json and has_json and "--json" not in options:
        options.append("--json")
    if readable:            # display only (human_command): the usual order
        return [*positionals, *options]
    # Options first, then "--": a positional value such as "--prune" stays an operand, never an option.
    return [*options, "--", *positionals] if positionals else options


def command_words(name: str) -> list[str]:
    """The verb words that precede the operands (``board pull`` -> [board, pull]; ``dialog status`` -> [dialog])."""
    _, _, fixed = verb_parser(name)
    words = name.split()
    return words[:-1] if fixed else words


def human_command(name: str, params: dict[str, Any] | None) -> str:
    return "etch " + etch_platform.command_line([*command_words(name), *verb_argv(name, params, json=False, readable=True)])


# --------------------------------------------------------------------------- client-local paths (decision D)
# Every MCP argument that names a file or folder on the machine running etch-mcp must resolve (symlinks followed)
# inside the project folder (the server's working directory), the plugin's allowedRoots (local mode) or the
# folders in ETCH_MCP_ROOTS (os.pathsep-separated; set by the user in the MCP client config, never by the agent).
# UNC and device paths are refused. Native action params are host paths: the plugin's allowedRoots guard them.

_WINDOWS_DEVICE = re.compile(r"^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³]|conin\$|conout\$)(\.[^.]*)?$", re.IGNORECASE)


def _real(path: str | Path) -> str:
    return os.path.realpath(os.path.expanduser(str(path)))


def protected_paths(env: dict[str, str] | None = None) -> list[str]:
    """Folders and files (realpath) no MCP path may reach, whatever the roots say (N5): etch's ProgramData tree
    (plugin config, instances, server.json, approval-decision.key), the client config (token, hmac-secret),
    ~/.ssh, ~/.config and the Windows folder. An explicit ETCH_CONFIG / ETCH_SERVER_CONFIG protects that file and
    its credential siblings, not the whole folder it sits in."""
    from . import etch_platform
    env = dict(os.environ if env is None else env)
    home = Path.home()
    found: list[str | Path] = [home / ".ssh", home / ".config"]
    windows = etch_platform.is_windows()
    program_data = env.get("PROGRAMDATA") or env.get("ProgramData") or (r"C:\ProgramData" if windows else "")
    if program_data:
        found.append(Path(program_data) / "Etch")
    system_root = env.get("SystemRoot") or env.get("SYSTEMROOT") or (r"C:\Windows" if windows else "")
    if system_root:
        found.append(system_root)
    if env.get("ETCH_CONFIG"):
        config = Path(env["ETCH_CONFIG"]).expanduser()
        found += [config, *(config.parent / name for name in ("token", "hmac-secret", "host-ca.pem", "instances"))]
    else:
        found.append(etch_platform.config_dir(env))
    if env.get("APPDATA"):
        found.append(Path(env["APPDATA"]) / "etch")
    if env.get("ETCH_SERVER_CONFIG"):
        server = Path(env["ETCH_SERVER_CONFIG"]).expanduser()
        found += [server, server.parent / "approval-decision.key"]
    return list(dict.fromkeys(_real(item) for item in found))


def _filesystem_root(path: str) -> bool:
    return os.path.dirname(path) == path or bool(re.match(r"^[A-Za-z]:[\\/]?$", path))


def cwd_root_problem(cwd: str, protected: list[str] | None = None) -> str | None:
    """Why the MCP working folder may not count as a root (N5), or None: a filesystem root, the home folder
    itself, or a folder that is or contains a protected folder."""
    real = _real(cwd)
    if _filesystem_root(real):
        return "it is a filesystem root"
    if os.path.normcase(real) == os.path.normcase(_real(Path.home())):
        return "it is the home folder"
    for guard in protected_paths() if protected is None else protected:
        if _inside(guard, real):
            return f"it contains the protected folder {guard}"
    return None


def path_roots() -> list[str]:
    """The folders MCP may read or write on this machine (realpath). The working folder counts only when
    :func:`cwd_root_problem` finds nothing wrong with it."""
    roots = [] if cwd_root_problem(os.getcwd()) else [os.getcwd()]
    try:
        from .etch_daily import local_allowed_roots
        roots += local_allowed_roots()
    except Exception:  # noqa: BLE001  (no readable config: the project folder alone)
        pass
    roots += [item for item in (os.environ.get("ETCH_MCP_ROOTS") or "").split(os.pathsep) if item.strip()]
    return [os.path.realpath(os.path.expanduser(root.strip())) for root in roots] + [artifact_root()]


#: Set to "1" by the MCP server (its own process and every etch_exec child): client helpers that resolve extra local
#: files nobody declared as a param (bundle model assets) confine them like a declared input path.
CONFINE_ENV = "ETCH_MCP_CONFINE"


def confining() -> bool:
    return os.environ.get(CONFINE_ENV, "").strip() == "1"


#: Set to "1" by run_cli for an etch_exec_read child: the run may write nothing beside the user's files.
READ_ONLY_RUN_ENV = "ETCH_MCP_READ_ONLY_RUN"


def read_only_run() -> bool:
    """An MCP child run that must not write beside user files: an etch_exec_read run or read-only access."""
    return confining() and (os.environ.get(READ_ONLY_RUN_ENV, "").strip() == "1" or access_mode() == "read-only")


def confine_local_file(path: str | os.PathLike, label: str) -> None:
    """Under MCP (:func:`confining`), refuse a local file outside the MCP roots or inside a protected folder
    (PATH_OUTSIDE_ROOTS); outside MCP the CLI user's own paths are theirs."""
    if confining():
        _refuse_bad([(label, os.fspath(path))], path_roots())


def _inside(path: str, root: str) -> bool:
    path, root = os.path.normcase(path), os.path.normcase(root)
    return path == root or path.startswith(root.rstrip("\\/") + os.sep)


def _windows_name(text: str) -> str | None:
    """``text`` with Windows' per-segment trailing dots and spaces dropped (as Win32 does), or None when a segment
    is nothing but dots/spaces beyond ``.`` and ``..``."""
    parts = re.split(r"[\\/]", text)
    cleaned = []
    for part in parts:
        if part in ("", ".", ".."):
            cleaned.append(part)
            continue
        stripped = part.rstrip(" .")
        if not stripped:
            return None
        cleaned.append(stripped)
    return "/".join(cleaned) if "/" in text or "\\" not in text else "\\".join(cleaned)


def path_problem(value: str, roots: list[str]) -> str | None:
    """Why ``value`` may not be used as a client-local path, or None. Slashes are unified before the UNC/device
    check (``\\/host\\share`` is UNC on Windows); the protected/root checks run on the path as given and with
    Windows' trailing dots/spaces dropped (``.ssh \\id_rsa`` is ``.ssh\\id_rsa`` there): both must pass."""
    text = value.strip()
    unified = text.replace("\\", "/")
    if unified.startswith("//"):
        return "UNC and device paths are not allowed"
    if "\x00" in text:
        return "a NUL byte is not allowed"
    parts = re.split(r"[\\/]", text)
    if any(_WINDOWS_DEVICE.match(part.rstrip(" .")) for part in parts if part):
        return "Windows device names (CON, NUL, COM1, ...) are not allowed"
    if os.name == "nt" and ":" in (text[2:] if re.match(r"^[A-Za-z]:", text) else text):
        return "alternate data streams are not allowed"
    windows = _windows_name(text)
    if windows is None:
        return "a path segment made only of dots or spaces is not allowed"
    candidates = {os.path.realpath(os.path.join(os.getcwd(), os.path.expanduser(item))) for item in (text, windows)}
    guards = protected_paths()
    if any(_inside(resolved, guard) for resolved in candidates for guard in guards):
        return "inside a protected folder (etch/plugin config, credentials, ~/.ssh, ~/.config, Windows)"
    if not all(any(_inside(resolved, root) for root in roots) for resolved in candidates):
        return "outside the project folder and the allowed roots"
    return None


def _looks_like_path(text: str) -> bool:
    return any(mark in text for mark in "/\\~.:") or os.path.lexists(text)


def _load_json(path: str) -> Any:
    try:
        return json.loads(Path(path).expanduser().read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return None                 # unreadable: the handler fails on it itself and never follows its references


def _local_values(roles: dict[str, Any], params: dict[str, Any], prefix: str = "") -> list[tuple[str, str]]:
    """The client-local path values of ``params`` by declared role (path-or-value only when it looks like a path)."""
    found: list[tuple[str, str]] = []
    for key, spec in roles.items():
        role, value = _role(spec), params.get(key)
        if role not in _LOCAL_ROLES:
            continue
        texts = [text for text in _paths(value) if text.strip()]
        if role == "path-or-value":
            texts = [text for text in texts if _looks_like_path(text.strip())]
        found += [(f"{prefix}{key}", text) for text in texts]
    return found


def _option_values(name: str, key: str, value: Any, roots: list[str] | None = None) -> list[tuple[str, str]]:
    """Paths inside an ``options`` param (an object, a JSON string or, for ``*_file``, a JSON file): every key is
    looked up in the declared roles; a key no declaration knows is refused (fail closed)."""
    label = key
    if isinstance(value, str) and value.strip():
        if key.endswith("_file"):
            found = [(key, value)]
            _refuse_bad(found, path_roots() if roots is None else roots)   # confined before it is read
            parsed = _load_json(value)
            label = f"{key}:"
        else:
            found = []
            try:
                parsed = json.loads(value)
            except ValueError:
                parsed = None
            label = f"{key}."
    elif isinstance(value, dict):
        found, parsed, label = [], value, f"{key}."
    else:
        return []
    if not isinstance(parsed, dict):
        return found
    names = _name_roles()
    unknown = sorted(str(item) for item in parsed if str(item) not in names)
    if unknown:
        raise PolicyRefusal(f"{name}: {len(unknown)} option key(s) in {key} have no declared role; MCP passes only "
                            "declared option keys (etch_describe lists them)", "UNDECLARED")
    roles = {str(item): names[str(item)] for item in parsed}
    hits = [f"{label}{item}={text}" for item, role in roles.items() if role in ("output-path", "host-output-path")
            for text in _paths(parsed[item]) if is_design_file(text)]
    if hits:
        raise _design_refusal(hits)
    return found + _local_values(roles, {str(item): inner for item, inner in parsed.items()}, label)


def _embedded_values(name: str, key: str, spec: dict[str, Any], params: dict[str, Any]) -> list[tuple[str, str]]:
    """The paths named inside an embedded-paths file, at the declared JSON pointers (``*`` = every list item).
    Base per pointer: ``file`` (the file's folder), ``cwd`` or ``param:<name>`` (that param, else the file's folder)."""
    found: list[tuple[str, str]] = []
    for value in (text for text in _paths(params.get(key)) if text.strip()):
        found += _embedded_file(key, spec, params, value)
    return found


def _embedded_file(key: str, spec: dict[str, Any], params: dict[str, Any], value: str) -> list[tuple[str, str]]:
    loaded = _load_json(value)
    if not isinstance(loaded, (dict, list)):
        return []
    file = Path(value).expanduser()
    found: list[tuple[str, str]] = []
    for pointer in spec.get("pointers") or []:
        where, base_spec, *flags = pointer
        conditions = [flag.split(":", 1)[1] for flag in flags if flag.startswith("if:")]
        if conditions and not any(_set(params.get(condition)) for condition in conditions):
            continue
        if base_spec == "file":
            base = file.parent
        elif base_spec == "cwd":
            base = Path.cwd()
        else:
            other = params.get(str(base_spec).split(":", 1)[1])
            base = Path(other).expanduser() if other else file.parent
        for label, text in _pointer(loaded, [part for part in where.split("/") if part], key):
            if not isinstance(text, str) or not text.strip():
                continue
            if "skip-host" in flags and PureWindowsPath(text.strip()).drive:
                continue                # a host path: the plugin's allowedRoots guard it on the host
            if "no-design" in flags and is_design_file(text):
                raise PolicyRefusal(f"{label} names an Altium design file; staging it would write a design file on "
                                    "the host past plan and review", "DESIGN_FILE")
            path = Path(text).expanduser()
            found.append((label, str(path if path.is_absolute() else base / path)))
    return found


def _pointer(value: Any, parts: list[str], label: str) -> list[tuple[str, Any]]:
    if not parts:
        return [(label, value)]
    head, rest = parts[0], parts[1:]
    if head == "*":
        return [row for index, item in enumerate(value if isinstance(value, list) else [])
                for row in _pointer(item, rest, f"{label}[{index}]")]
    if isinstance(value, dict) and head in value:
        return _pointer(value[head], rest, f"{label}.{head}")
    return []


def _confine(name: str, roles: dict[str, Any], params: dict[str, Any], path_list: list[str] | None = None) -> None:
    """Refuse a client-local path outside the roots or inside a protected folder; then the paths inside options
    and embedded-paths files (the outer file first, its references only when it passes)."""
    roots = path_roots() if path_list is None else path_list
    _refuse_bad(_local_values(roles, params), roots)
    inner: list[tuple[str, str]] = []
    for key, spec in roles.items():
        if _role(spec) == "options":
            outer = _option_values(name, key, params.get(key), roots)
            _refuse_bad(outer[:1] if key.endswith("_file") and outer else [], roots)
            inner += outer[1:] if key.endswith("_file") and outer else outer
        elif isinstance(spec, dict) and spec.get("pointers"):
            inner += _embedded_values(name, key, spec, params)
    _refuse_bad(inner, roots)


#: Verbs whose path params may reach one etch-owned folder only, instead of the MCP roots (read-only verbs).
def _results_root() -> str:
    from .etch_result_pages import results_root
    return str(results_root())


OWN_ROOTS: dict[str, Callable[[], str]] = {"result": _results_root}


def _confine_declared(kind: str, name: str, roles: dict[str, Any], params: dict[str, Any]) -> None:
    """:func:`_confine` against the MCP roots, or for a verb in :data:`OWN_ROOTS` against its own folder alone
    (PATH_NOT_ALLOWED outside it; protected folders still win)."""
    own = OWN_ROOTS.get(name) if kind == "verb" else None
    if own is None:
        _confine(name, roles, params)
        return
    root = own()
    try:
        _confine(name, roles, params, [root])
    except PolicyRefusal as exc:
        raise PolicyRefusal(f"{name} reads only files etch wrote under {root}: {exc.text.split('. MCP reads')[0]}",
                            "PATH_NOT_ALLOWED") from None


def confine_paths(params: Any, roots: list[str] | None = None, *, verb: str | None = None,
                  tool: str | None = None) -> None:
    """Confine the client-local paths of one verb or tool call by its declared roles (authorize does this on every
    route; kept for callers that check one value set). Without a name, ``path`` is the one declared input."""
    kind, name = ("verb", verb) if verb else ("tool", tool) if tool else (None, None)
    decl = declaration(kind, name) if kind and name else {"params": {"path": "input-path"}}
    if decl is None or not isinstance(params, dict):
        return
    keys = _verb_keys(name, params) if kind == "verb" else {key: key for key in params}
    roles = {key: decl["params"][dest] for key, dest in keys.items() if dest in decl["params"]}
    _confine(name or "call", roles, params, roots)


def _refuse_bad(values: list[tuple[str, str]], roots: list[str]) -> None:
    bad = [f"{key}={value!r}: {problem}" for key, value in values if (problem := path_problem(value, roots))]
    if bad:
        fix = (" To allow a folder, run `etch mcp install --root <dir>` (then restart the client) or set "
               "ETCH_MCP_ROOTS in the MCP client config" if any("outside the project" in item for item in bad) else "")
        raise PolicyRefusal("; ".join(bad) + ". MCP reads and writes local files only inside the project folder, "
                            "the plugin's allowedRoots (local mode), ETCH_MCP_ROOTS or etch's artifact folder." + fix,
                            "PATH_OUTSIDE_ROOTS")

"""Compile a typed Python design source to canonical project IR (IR-1: parts, netlist, hierarchy, source map).

The netlist section uses the book ``expected_netlist`` row contract unchanged:
``{"net": name, "members": ["sheet:<PAGE>::<DESIGNATOR>.<PIN>", ...] (sorted), "scope": "project"}``.
"""
from __future__ import annotations

import ast
import hashlib
import importlib.util
import inspect
import json
import os
import re
import sys
from typing import Any

from .core import Board, DesignError, Module, Net, Part, Pin

IR_SCHEMA = "etch.design.ir"
IR_VERSION = 1

_FORBIDDEN_IMPORTS = {
    "asyncio", "builtins", "ctypes", "datetime", "glob", "http", "importlib", "io", "os", "pathlib", "random",
    "secrets", "shutil", "socket", "subprocess", "sys", "tempfile", "threading", "time", "urllib", "uuid",
}
_FORBIDDEN_CALLS = {"open", "eval", "exec", "compile", "__import__", "input", "breakpoint", "globals", "vars"}


def canonical_bytes(obj: Any) -> bytes:
    return json.dumps(obj, sort_keys=True, separators=(",", ":"), ensure_ascii=False).encode("utf-8")


def content_hash(ir: dict[str, Any]) -> str:
    body = {k: v for k, v in ir.items() if k not in ("source_map", "content_hash")}
    return "sha256:" + hashlib.sha256(canonical_bytes(body)).hexdigest()


# ---------------------------------------------------------------- source lint + loader

def lint_source(path: str) -> list[dict[str, Any]]:
    """Static determinism check: no file/network/clock/random access, no float literals."""
    with open(path, encoding="utf-8") as fh:
        tree = ast.parse(fh.read(), filename=path)
    name = os.path.basename(path)
    out: list[dict[str, Any]] = []

    def add(code: str, msg: str, node: ast.AST) -> None:
        out.append({"code": code, "message": msg, "source": f"{name}:{getattr(node, 'lineno', 0)}"})

    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for a in node.names:
                if a.name.split(".")[0] in _FORBIDDEN_IMPORTS:
                    add("SOURCE_IMPORT_FORBIDDEN", f"import {a.name}", node)
        elif isinstance(node, ast.ImportFrom):
            if node.module and node.level == 0 and node.module.split(".")[0] in _FORBIDDEN_IMPORTS:
                add("SOURCE_IMPORT_FORBIDDEN", f"from {node.module} import ...", node)
        elif isinstance(node, ast.Call) and isinstance(node.func, ast.Name) and node.func.id in _FORBIDDEN_CALLS:
            add("SOURCE_CALL_FORBIDDEN", f"{node.func.id}()", node)
        elif isinstance(node, ast.Constant) and isinstance(node.value, float):
            add("FLOAT_QUANTITY", f"float literal {node.value!r}; use a string or an integer", node)
    return out


def _local_imports(path: str) -> list[str]:
    with open(path, encoding="utf-8") as fh:
        tree = ast.parse(fh.read(), filename=path)
    names = []
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            names += [a.name.split(".")[0] for a in node.names]
        elif isinstance(node, ast.ImportFrom) and node.module and node.level == 0:
            names.append(node.module.split(".")[0])
    here = os.path.dirname(os.path.abspath(path))
    return sorted({n for n in names if os.path.isfile(os.path.join(here, n + ".py"))})


def load_design(path: str) -> Board:
    """Lint the entry file and its sibling imports, execute it, and return a new instance of its Board class."""
    path = os.path.abspath(path)
    here = os.path.dirname(path)
    siblings = _local_imports(path)
    findings = lint_source(path)
    for s in siblings:
        findings += lint_source(os.path.join(here, s + ".py"))
    if findings:
        raise DesignError("SOURCE_LINT", f"{len(findings)} determinism finding(s)", findings)
    saved = {s: sys.modules.pop(s) for s in siblings if s in sys.modules}
    sys.path.insert(0, here)
    try:
        spec = importlib.util.spec_from_file_location("_etch_design_" + re.sub(r"\W", "_", os.path.basename(path)[:-3]), path)
        assert spec and spec.loader
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
    finally:
        sys.path.remove(here)
        for s in siblings:
            sys.modules.pop(s, None)
        sys.modules.update(saved)
    boards = [v for v in vars(mod).values()
              if inspect.isclass(v) and issubclass(v, Board) and v is not Board and v.__module__ == mod.__name__]
    if len(boards) != 1:
        raise DesignError("SOURCE_BOARD_COUNT", f"{os.path.basename(path)} defines {len(boards)} Board classes; need 1")
    return boards[0]()


# ---------------------------------------------------------------- compile

def _page_key(m: Module) -> str:
    if m.sheet:
        return m.sheet
    return re.sub(r"[^A-Z0-9_]", "_", m.address.upper())


def _walk(m: Module, out_parts: list[tuple[Part, Module]], out_mods: list[Module]) -> None:
    out_mods.append(m)
    for child in m.children.values():
        if isinstance(child, Part):
            out_parts.append((child, m))
        else:
            _walk(child, out_parts, out_mods)


def _natural(s: str) -> tuple[tuple[int, int, str], ...]:
    """Natural order key: digit runs compare as numbers (C5 < C14, R9 < R10); typed so pin "K" vs "2" never mixes types."""
    return tuple((0, int(t), "") if t.isdigit() else (1, 0, t) for t in re.split(r"(\d+)", s) if t)


def altium_auto_net_name(members: list[str]) -> str:
    """Altium's name for a net without label, port or power object: ``Net<designator>_<pin>`` of the member that sorts
    first by designator, then pin, both in natural order. Members are ``sheet:PAGE::DES.PIN``.

    Evidence (Altium 26 readback, IR-2A): 23/23 unnamed multi-pin nets of a schematic.connectivity.inspect reply follow
    it (e.g. NetQ1_3 = Q1.3 R11.2 R12.2; NetLCD1_16 = LCD1.16 R11.1 R12.1); a compiler message names NetC5_2 for a net
    that also holds C14-2, which plain string order (C14 < C5) would get wrong. The pin choice inside one designator is
    unobserved and assumed natural as well."""
    def key(m: str) -> tuple[Any, ...]:
        des, pin = m.split("::", 1)[1].rsplit(".", 1)
        return (_natural(des), _natural(pin))
    des, pin = min(members, key=key).split("::", 1)[1].rsplit(".", 1)
    return f"Net{des}_{pin}"


def compile_design(board: Board, *, source_root: str | None = None) -> dict[str, Any]:
    """Build ``board`` (once) and compile it to canonical IR. Raises DesignError with every finding."""
    if not isinstance(board, Board):
        raise DesignError("COMPILE_TYPE", f"compile_design needs a Board, got {type(board).__name__}")
    if not board._built:
        board._run_build()
    if source_root is None:
        source_root = os.path.dirname(os.path.abspath(inspect.getsourcefile(type(board)) or "."))

    def where(site: tuple[str, int] | None) -> str:
        if not site:
            return ""
        f, line = site
        rel = os.path.relpath(os.path.abspath(f), source_root) if os.path.isabs(f) or os.path.exists(f) else f
        if rel.startswith(".."):
            rel = "<ext>/" + os.path.basename(f)
        return f"{rel.replace(os.sep, '/')}:{line}"

    findings: list[dict[str, Any]] = []

    def find(code: str, msg: str, site: tuple[str, int] | None = None, **extra: Any) -> None:
        findings.append({"code": code, "message": msg, "source": where(site), **extra})

    parts: list[tuple[Part, Module]] = []
    mods: list[Module] = []
    _walk(board, parts, mods)
    parts.sort(key=lambda pm: pm[0].address or "")

    # designators: explicit wishes first, then deterministic annotation in address order
    taken: dict[str, Part] = {}
    designator: dict[int, str] = {}
    for p, _ in parts:
        if p.ref:
            if p.ref in taken:
                find("DUPLICATE_DESIGNATOR", f"{p.ref} on {taken[p.ref].address} and {p.address}", p.site)
            taken.setdefault(p.ref, p)
            designator[id(p)] = p.ref
    counters: dict[str, int] = {}
    for p, _ in parts:
        if not p.ref:
            n = counters.get(p.prefix, 0)
            while True:
                n += 1
                if f"{p.prefix}{n}" not in taken:
                    break
            counters[p.prefix] = n
            designator[id(p)] = f"{p.prefix}{n}"
            taken[f"{p.prefix}{n}"] = p

    sheet_of = {id(p): _page_key(m) for p, m in parts}

    def member(pin: Pin) -> str:
        return f"sheet:{sheet_of[id(pin.part)]}::{designator[id(pin.part)]}.{pin.number}"

    # nets: merge Net objects that share a pin (union-find)
    all_pins = [pin for p, _ in parts for pin in p.all_pins()]
    nets: dict[int, Net] = {}
    for pin in all_pins:
        for n in pin.nets:
            nets[id(n)] = n
    parent = {k: k for k in nets}

    def root(k: int) -> int:
        while parent[k] != k:
            parent[k] = parent[parent[k]]
            k = parent[k]
        return k

    for pin in all_pins:
        ids = [id(n) for n in pin.nets]
        for other in ids[1:]:
            parent[root(other)] = root(ids[0])
    groups: dict[int, list[Net]] = {}
    for k, n in nets.items():
        groups.setdefault(root(k), []).append(n)

    rows: list[dict[str, Any]] = []
    source_map: dict[str, str] = {}
    name_owner: dict[str, str] = {}
    for group in groups.values():
        members = sorted({member(pin) for n in group for pin in n.pins})
        names = sorted({n.name for n in group if n.name})
        site = next((n.site for n in group if n.name), group[0].site)
        if len(names) > 1:
            find("NET_NAME_CONFLICT", f"one net carries names {names}", site, members=members)
        if names:
            name = names[0]
        else:  # Altium's automatic name from the first member
            name = altium_auto_net_name(members)
        if len(members) < 2 and not any(n.allow_single for n in group):
            find("NET_SINGLE_MEMBER", f"net {name} has one member {members}; connect it, nc() the pin or "
                 "Net(..., allow_single=True)", site)
        if name in name_owner:
            find("DUPLICATE_NET_NAME", f"two separate nets are named {name}", site)
        name_owner[name] = name
        rows.append({"net": name, "members": members, "scope": "project"})
        source_map[f"net:{name}"] = where(site)

    no_connects = []
    for pin in all_pins:
        addr = f"{pin.part.address}.{pin.number}"
        if pin.no_connect and pin.nets:
            find("NC_PIN_CONNECTED", f"{addr} ({pin.name}) is nc() and on net(s)", pin.nc_site)
        elif not pin.no_connect and not pin.nets:
            find("PIN_UNCONNECTED", f"{addr} ({pin.name}, {designator[id(pin.part)]}) is unconnected; connect it "
                 "or call nc()", pin.part.site, address=addr)
        elif pin.no_connect:
            m = member(pin)
            name = f"Net{designator[id(pin.part)]}_{pin.number}"
            if name in name_owner:
                find("DUPLICATE_NET_NAME", f"no-connect net {name} collides with a declared net", pin.nc_site)
            name_owner[name] = name
            # Altium reports every unconnected pin as its own single-pin net; the contract lists them.
            rows.append({"net": name, "members": [m], "scope": "project"})
            no_connects.append({"address": addr, "member": m})
            source_map[f"nc:{addr}"] = where(pin.nc_site)

    if findings:
        findings.sort(key=lambda f: (f["code"], f["message"]))
        raise DesignError("DESIGN_CHECK_FAILED", f"{len(findings)} offline check finding(s)", findings)

    parts_out: dict[str, Any] = {}
    for p, m in parts:
        addr = p.address or ""
        parts_out[addr] = {
            "class": type(p).__name__,
            "designator": designator[id(p)],
            "designator_source": "ref" if p.ref else "auto",
            "value": p.value,
            "value_parsed": p.value_parsed,
            "comment": p.comment,
            "symbol": p.symbol,
            "footprint": p.footprint,
            "library": p.library,
            "params": dict(sorted(p.params.items())),
            "sheet": sheet_of[id(p)],
            "pins": {pin.number: pin.name for pin in p.all_pins()},
        }
        source_map[addr] = where(p.site)

    hierarchy = []
    for m in sorted(mods, key=lambda x: x.address):
        hierarchy.append({
            "address": m.address,
            "class": type(m).__name__,
            "sheet": _page_key(m),
            "parts": sorted(n for n, c in m.children.items() if isinstance(c, Part)),
            "modules": sorted(n for n, c in m.children.items() if isinstance(c, Module)),
        })
        if m.address:
            source_map[m.address] = where(m.site)
    sheets = [h["sheet"] for h in hierarchy]
    dup_sheets = sorted({s for s in sheets if sheets.count(s) > 1})
    if dup_sheets:
        raise DesignError("DUPLICATE_SHEET", f"sheet page keys used twice: {dup_sheets}")

    ir: dict[str, Any] = {
        "schema": IR_SCHEMA,
        "version": IR_VERSION,
        "board": board.name or type(board).__name__,
        "parts": parts_out,
        "netlist": sorted(rows, key=lambda r: r["net"]),
        "no_connects": sorted(no_connects, key=lambda r: r["address"]),
        "hierarchy": hierarchy,
    }
    ir["content_hash"] = content_hash(ir)
    ir["source_map"] = dict(sorted(source_map.items()))
    return ir


def compile_file(path: str) -> dict[str, Any]:
    board = load_design(path)
    return compile_design(board, source_root=os.path.dirname(os.path.abspath(path)))

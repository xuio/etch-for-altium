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

from .header import compile_header
from .layout import compile_layout, placement_document, rooms_document
from .pours import compile_pours, pours_document
from .core import Board, DesignError, Footprint, Library, Module, Net, Part, Pin, Symbol

IR_SCHEMA = "etch.design.ir"
IR_VERSION = 1
BUNDLE_SCHEMA = "org.etch.library-bundle"
BUNDLE_VERSION = "1.0.0"
LINKS_SCHEMA = "org.etch.design-links"
LINKS_VERSION = "1.0.0"
_MAP_RE = re.compile(r"\(([^:()]+):([^()]*)\)")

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
    """Sibling modules ``path`` imports, transitively (a parts file may import a library data file)."""
    here = os.path.dirname(os.path.abspath(path))
    seen: set[str] = set()
    todo = _direct_imports(path)
    while todo:
        n = todo.pop()
        if n not in seen:
            seen.add(n)
            todo += _direct_imports(os.path.join(here, n + ".py"))
    return sorted(seen)


def _direct_imports(path: str) -> list[str]:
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


def compile_design(board: Board, *, source_root: str | None = None,
                   warnings: list[str] | None = None) -> dict[str, Any]:
    """Build ``board`` (once) and compile it to canonical IR. Raises DesignError with every finding. ``warnings``
    (optional) collects lint warnings that never enter the IR (RULE_WIDTH_CCC_DEFAULT, H213)."""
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

    libraries, links = _library_section(parts, designator, find)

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
            "symbol": p.symbol.name if isinstance(p.symbol, Symbol) else p.symbol,
            "footprint": p.footprint.name if isinstance(p.footprint, Footprint) else p.footprint,
            "library": p.symbol.library.name if isinstance(p.symbol, Symbol) else p.library,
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
    if libraries:
        ir["libraries"] = libraries
        ir["links"] = links
    sheets_fn = getattr(board, "sheets", None)
    if callable(sheets_fn):
        fn = getattr(sheets_fn, "__func__", sheets_fn)
        try:
            site = (inspect.getsourcefile(fn) or "?", inspect.getsourcelines(fn)[1])
        except (OSError, TypeError):
            site = None
        ir["book"] = _sheet_book(ir, sheets_fn(), where(site))
    names = {r["net"] for r in ir["netlist"]}
    header = compile_header(board, names or None)
    if header is not None:
        ir["header"] = header
        if warnings is not None:
            from ..rule_lint import width_ccc_warnings
            warnings.extend(width_ccc_warnings(
                header.get("rules", []), net_classes={c["name"]: c["nets"] for c in header.get("net_classes", [])},
                sites={r.name: where(r.site) for r in getattr(board, "rules", None) or []}))
    footprints = {designator[id(p)]: p.footprint.spec for p, _ in parts if isinstance(p.footprint, Footprint)}
    layout, layout_map = compile_layout(board, ir, where, _natural, footprints, warnings)
    ir.update(layout)
    source_map.update(layout_map)
    pours, pours_map = compile_pours(board, ir, where)
    ir.update(pours)
    source_map.update(pours_map)
    ir["content_hash"] = content_hash(ir)
    ir["source_map"] = dict(sorted(source_map.items()))
    return ir


def _current_footprint_models(spec: dict[str, Any]) -> list[str]:
    """Model names of the symbol's current footprint implementations, with the bundle-form defaults
    (``model_type`` PCBLIB, ``is_current`` True) applied as library_form does."""
    return [str(i.get("model_name")) for i in spec.get("implementations", [])
            if str(i.get("model_type", "PCBLIB")).upper() == "PCBLIB" and i.get("is_current", True) is not False]


def _pin_map(implementation: dict[str, Any]) -> dict[str, list[str]] | None:
    text = implementation.get("map_as_string")
    if not text:
        return None
    return {a.strip(): [x.strip() for x in b.split(",") if x.strip()] for a, b in _MAP_RE.findall(str(text))}


def _library_section(parts: list[tuple[Part, Module]], designator: dict[int, str],
                     find: Any) -> tuple[dict[str, Any], dict[str, Any]]:
    """IR-2: library bundles from the Symbol/Footprint objects the parts use, link data, and the binding checks.

    Checks: symbol pins = part pins; the symbol has an implementation for the footprint; every pin maps to a
    footprint pad; one content per resource address; one kind/profile per library name.
    """
    libs: dict[str, Library] = {}
    res: dict[str, dict[str, Any]] = {}
    seen: dict[tuple[str, str], Any] = {}
    links: dict[str, Any] = {}

    def use(r: Symbol | Footprint, p: Part) -> None:
        lib = r.library
        old = libs.setdefault(lib.name, lib)
        if old is not lib and (old.kind != lib.kind or old.layer_profile != lib.layer_profile):
            find("LIBRARY_CONFLICT", f"library {lib.name!r} declared twice with different kind or layer_profile",
                 lib.site)
        key = (lib.name, r.address)
        first = key not in seen
        prev = seen.setdefault(key, r)
        if first and isinstance(r, Symbol):
            current = _current_footprint_models(r.spec)
            if len(current) > 1:
                find("SYMBOL_CURRENT_MODEL_MULTIPLE", f"symbol {r.name} ({lib.name}) has {len(current)} current "
                     f"footprint models {current}; Altium keeps one: set is_current False on the others", r.site,
                     symbol=r.name, models=current)
        if prev is not r and prev.resource() != r.resource():
            find("LIBRARY_RESOURCE_CONFLICT", f"{lib.name}:{r.address} declared twice with different content", r.site)
        res.setdefault(lib.name, {})[r.address] = prev.resource()

    for p, _m in parts:
        sym, fp, addr = p.symbol, p.footprint, p.address or ""
        is_sym, is_fp = isinstance(sym, Symbol), isinstance(fp, Footprint)
        if not is_sym and not is_fp:
            continue
        if not (is_sym and is_fp):
            find("LIBRARY_BINDING_INCOMPLETE", f"{addr} ({type(p).__name__}): declare both symbol and footprint as "
                 f"Symbol/Footprint objects, or neither", p.site)
            continue
        assert isinstance(sym, Symbol) and isinstance(fp, Footprint)
        use(sym, p)
        use(fp, p)
        cls = type(p).__name__
        sym_pins = sorted((str(x.get("designator")), str(x.get("name"))) for x in sym.spec.get("primitives", [])
                          if x.get("kind") == "pin")
        part_pins = sorted((pin.number, pin.name) for pin in p.all_pins())
        if sym_pins != part_pins:
            diff = sorted(set(sym_pins) ^ set(part_pins))[:6]
            find("SYMBOL_PINS_MISMATCH", f"{cls}: pins differ from symbol {sym.name} (number, name): {diff}", p.site)
        impl = [i for i in sym.spec.get("implementations", []) if i.get("model_name") == fp.name]
        pads = {str(x.get("designator")) for x in fp.spec.get("primitives", []) if x.get("kind") == "pad"}
        if not impl:
            find("FOOTPRINT_MODEL_UNBOUND", f"{cls}: symbol {sym.name} has no implementation for footprint {fp.name}",
                 p.site)
        else:
            mapping = _pin_map(impl[0])
            missing = set()
            for n, _ in part_pins:
                targets = mapping.get(n) if mapping is not None else [n]
                if not targets or not set(targets) <= pads:
                    missing.add(n)
            missing = sorted(missing, key=_natural)
            if missing:
                find("PAD_MAP_INCOMPLETE", f"{cls}: pins {missing[:8]} have no pad in footprint {fp.name}", p.site)
        links[addr] = {"designator": designator[id(p)], "symbol": sym.name, "schlib": sym.library.name,
                       "footprint": fp.name, "pcblib": fp.library.name}

    bundles: dict[str, Any] = {}
    for name in sorted(libs):
        lib = libs[name]
        resources = [res[name][a] for a in sorted(res[name])]
        b: dict[str, Any] = {"schema": BUNDLE_SCHEMA, "version": BUNDLE_VERSION, "library_kind": lib.kind,
                             "library_name": name, "resources": resources}
        if lib.kind == "PcbLib":
            shas = sorted({str(x["model_sha256"]) for r in resources for x in r["spec"].get("primitives", [])
                           if x.get("kind") == "component-body" and x.get("model_sha256")})
            b["assets"] = [{"kind": "step", "path": f"{h}.step", "sha256": h} for h in shas]
            if lib.layer_profile is not None:
                b["layer_profile"] = lib.layer_profile
        bundles[name] = b
    return bundles, dict(sorted(links.items()))


BOOK_SCHEMA, BOOK_VERSION = "org.etch.sheet-drawing-plan", "0.3.0"
UNBOUND_SCHLIB = "sha256:" + "0" * 64  # stand-in: the book stays PLAN_STALE until bound to the published SchLib hash


_GENERATED_KINDS = ("wire", "net_label", "power_port", "port")  # ids the emitter counts (W/L/P/PT + n)


def _refuse_id_collisions(pages: list[tuple[str, list[dict[str, Any]]]], at: str) -> None:
    """SHEET-PWR1 Flag 4: a generated id (P1, W3, L2, PT1) that equals a user-named object id (part key, sheet
    symbol path) case-insensitively is a DUPLICATE_ID in the book; Altium compares UniqueIds that way."""
    user: dict[str, tuple[str, str]] = {}
    for name, objs in pages:
        for o in objs:
            if o["kind"] in ("symbol", "sheet_symbol"):
                user.setdefault(o["id"].casefold(), (o["id"], name))
    for name, objs in pages:
        for o in objs:
            if o["kind"] in _GENERATED_KINDS and o["id"].casefold() in user:
                key, where = user[o["id"].casefold()]
                raise DesignError("SHEET_ID_COLLISION",
                                  f"generated {o['kind']} id {o['id']} on sheet {name} equals the id {key!r} on "
                                  f"sheet {where} (ids compare case-insensitively); rename part {key!r} so it is "
                                  f"not a letter prefix W, L, P or PT followed by a number{at}")


def _sheet_book(ir: dict[str, Any], drawn: Any, site: str) -> dict[str, Any]:
    """``Board.sheets()`` -> the sheet book (``etch sheets plan|apply`` input, org.etch.sheet-drawing-plan 0.3.0)."""
    from .schematic import Sheet
    at = f" (sheets() at {site})" if site else ""
    if not isinstance(drawn, (list, tuple)) or not all(isinstance(s, Sheet) for s in drawn):
        raise DesignError("SHEETS_INVALID", f"sheets() must return a list of Sheet{at}")
    hier = {h["sheet"]: h for h in ir["hierarchy"]}
    by_name: dict[str, Any] = {}
    for s in drawn:
        if s.name in by_name:
            raise DesignError("SHEET_DUPLICATE", f"sheet {s.name} is drawn twice{at}")
        by_name[s.name] = s
    unknown = sorted(set(by_name) - set(hier))
    if unknown:
        raise DesignError("SHEET_UNKNOWN", f"sheets {unknown} are not hierarchy sheets {sorted(hier)}{at}")
    missing = sorted(set(hier) - set(by_name))
    if missing:
        raise DesignError("SHEET_MISSING", f"hierarchy sheets {missing} have no Sheet{at}")
    root = next(h["sheet"] for h in ir["hierarchy"] if not h["address"])

    seq: dict[str, int] = {}  # one counter set per book: object ids must be unique across the project

    def objects(s: Any) -> list[dict[str, Any]]:
        out = s.objects(seq)
        for o in out:
            if o["kind"] == "symbol" and o["id"] in ir["parts"]:
                part = ir["parts"][o["id"]]
                o["designator"] = part["designator"]
                if "comment" not in o and (part["comment"] or part["value"] is not None):
                    o["comment"] = str(part["comment"] or part["value"])
            elif o["kind"] == "sheet_symbol":
                child = by_name.get(o["id"])
                if child is None or o["id"] == root:
                    raise DesignError("SHEET_UNKNOWN", f"sheet symbol {o['id']} on {s.name} is not a child sheet{at}")
                o["file_name"], o["child_sheet"] = child.doc, child.name.lower()
                o["id"] = hier[child.name]["address"]  # instance path; the designator stays the page key
        return out

    def page(s: Any) -> dict[str, Any]:
        return {"format": s.format, "orientation": s.orientation}

    children = sorted((n for n in hier if n != root), key=lambda n: (-hier[n]["address"].count("."), hier[n]["address"]))
    top = by_name[root]
    top_objects = objects(top)
    child_objects = {n: objects(by_name[n]) for n in children}
    _refuse_id_collisions([(root, top_objects)] + [(n, child_objects[n]) for n in children], at)
    return {
        "schema": BOOK_SCHEMA, "version": BOOK_VERSION,
        "project": {"project_ref": ir["board"], "page_key": root, "doc_name": top.doc},
        "sheet": page(top), "provisional": [], "harness_definitions": [], "apply_order": children + [root],
        "objects": top_objects,
        "children": [{"id": n.lower(), "page_key": n, "doc_name": by_name[n].doc, "sheet": page(by_name[n]),
                      "provisional": [], "objects": child_objects[n]} for n in children],
        "expected_netlist": ir["netlist"],
        "bindings": {"schlib_content_hash": UNBOUND_SCHLIB, "prior_sheet_state": "new", "prior_project_state": "new",
                     "prior_children": {n.lower(): "new" for n in children}},
    }


def mcad_exchange(ir: dict[str, Any]) -> dict[str, Any]:
    """Header outline + holes -> an ``etch mcad import`` file (org.etch.mcad-exchange 1.0.0, mm, board origin).

    Only the sections the header owns are present (outline as line segments, holes as free pads), so an import
    never touches cutouts, keepouts or height zones."""
    from ..etch_mcad import SCHEMA, VERSION
    h = ir["header"]

    def mm(v: int) -> float:
        return v / 1_000_000

    out: dict[str, Any] = {"schema": SCHEMA, "version": VERSION, "source": {"tool": "etch-design", "pcb": f"{ir['board']}.PcbDoc"},
                           "units": "mm", "frame": "board origin; +x right, +y up, viewed from top"}
    if h.get("outline"):
        if h["outline"].get("kind") != "polygon":
            raise DesignError("MCAD_OUTLINE_KIND", f"board outline kind {h['outline'].get('kind')!r}: only polygon is emitted")
        out["board"] = {"outline": [{"type": "line", "start": [mm(x), mm(y)]} for x, y in h["outline"]["vertices_nm"]]}
    out["holes"] = [{"id": f"H{i + 1}", "kind": "free-pad", "at": [mm(c) for c in row["at_nm"]],
                     "diameter": mm(row["diameter_nm"]), "pad_diameter": mm(row["diameter_nm"]), "plated": row["plated"]}
                    for i, row in enumerate(h.get("holes") or [])]
    return out


def _stackup_rows(layers: list[dict[str, Any]]) -> list[dict[str, Any]]:
    """IR stackup -> ``pcb.stackup.apply`` rows: ``layer_kind`` by position and role (Top/Bottom, MidLayerN for inner
    signal layers, InternalPlaneN for planes), dielectric in the writer's form (float ``dielectric_constant`` and
    ``loss_tangent``, ``type`` as the PCB.TDielectricType ordinal). An IR dielectric without loss tangent or type
    (compiled before they were required) is HEADER_STACKUP_VALUE_MISSING, never a default."""
    from .header import DIELECTRIC_TYPES
    rows, plane, mid = [], 0, 0
    for index, L in enumerate(layers):
        if L.get("role") == "internal-plane":
            plane += 1
            kind = f"eV6_InternalPlane{plane}"
        elif index == 0:
            kind = "eV6_TopLayer"
        elif index == len(layers) - 1:
            kind = "eV6_BottomLayer"
        else:
            mid += 1
            kind = f"eV6_MidLayer{mid}"
        d = L["dielectric"]
        if d is not None:
            missing = [k for k in ("loss_tangent_ppm", "type") if k not in d]
            if missing:
                raise DesignError("HEADER_STACKUP_VALUE_MISSING",
                                  f"stackup layer {L['name']}: dielectric lacks {missing}; recompile from a source "
                                  "that states them")
            d = {"material": d["material"], "height_nm": d["height_nm"],
                 "dielectric_constant": d["dielectric_constant_ppm"] / 1_000_000,
                 "loss_tangent": d["loss_tangent_ppm"] / 1_000_000, "type": DIELECTRIC_TYPES.index(d["type"])}
        rows.append({"name": L["name"], "layer_kind": kind, "copper_thickness_nm": L["copper_thickness_nm"],
                     "dielectric": d})
    return rows


def board_setup(ir: dict[str, Any]) -> dict[str, Any]:
    """The IR header -> an ``etch board apply`` file (org.etch.board-setup, writers' shape: ``*_nm`` lengths).

    Carries stackup, rules (kinds with a write path; header gaps stay out) and net classes. Outline and holes go to
    ``<board>.mcad.json`` (:func:`mcad_exchange`), diff pairs to ``<board>.pairs.json``, plane nets to
    ``<board>.planes.json`` (``pcb.planes.apply``). Rule scopes carry the IR's unit-suffixed text: the file is etch
    input and pcb.rules.apply requires units inside ``InRegion`` (H170); the writer converts to Altium's stored bare
    mil (H171, SCOPE-EMIT1). Each scope is still checked for an Altium encoding with the design-plan scope
    normalizer (RULE_SCOPE_INVALID otherwise)."""
    from ..design_plan import _normalize_rule_scope
    from ..etch_board import SCHEMA
    h = ir["header"]

    def stored(text: str, rule: str) -> str:
        if _normalize_rule_scope(text, h["unit"]) is None:
            raise DesignError("RULE_SCOPE_INVALID", f"header.rules.{rule}: scope {text!r} has no Altium encoding")
        return text

    gaps = {g["address"] for g in h.get("gaps", [])}
    out: dict[str, Any] = {"schema": SCHEMA, "version": "1.0.0", "pcb": f"{ir['board']}.PcbDoc"}
    if h.get("stackup"):
        out["stackup"] = _stackup_rows(h["stackup"]["layers"])
    out["rules"] = [{"name": r["name"], "kind": r["altium_kind"], "scope1": stored(r.get("scope1", "All"), r["name"]),
                     "scope2": stored(r.get("scope2", "All"), r["name"]), "priority": r["priority"], "enabled": r["enabled"],
                     "comment": "", "properties": dict(r["constraints"])}
                    for r in h.get("rules", []) if f"header.rules.{r['name']}" not in gaps]
    out["classes"] = [{"kind": "upsert-net-class", "name": c["name"], "members": list(c["nets"]),
                       **({"enabled": c["enabled"]} if isinstance(c.get("enabled"), bool) else {})}  # NETCLASSEN1
                      for c in h.get("net_classes", [])]
    return out


def split_documents(ir: dict[str, Any]) -> dict[str, Any]:
    """Splitter: the documents a compiled IR carries, by file name (library bundles + link data).

    ``<library_name>.desired.json`` per library bundle and ``<board>.links.json`` (component address -> symbol,
    SchLib, footprint, PcbLib, designator). Empty for an IR without Symbol/Footprint objects. A Board with
    ``sheets()`` adds ``<board>.book.json`` (sheet book); a header adds ``<board>.board.json`` (board setup) and,
    when it declares them, ``<board>.mcad.json`` (outline/holes), ``<board>.pairs.json`` (diff pairs) and
    ``<board>.planes.json`` (internal plane nets). ``placement()`` adds ``<board>.placement.json`` (declared poses)
    and ``rooms()`` adds ``<board>.rooms.json`` (room-plan form); ``pours()`` adds ``<board>.pours.json`` (pour plan).
    """
    out: dict[str, Any] = {}
    for name, bundle in sorted((ir.get("libraries") or {}).items()):
        out[f"{name}.desired.json"] = bundle
    if ir.get("libraries"):
        out[f"{ir['board']}.links.json"] = {"schema": LINKS_SCHEMA, "version": LINKS_VERSION, "board": ir["board"],
                                            "ir_content_hash": ir["content_hash"], "components": ir["links"]}
    if ir.get("book"):
        out[f"{ir['board']}.book.json"] = ir["book"]
    if ir.get("header"):
        out[f"{ir['board']}.board.json"] = board_setup(ir)
        if ir["header"].get("outline") or ir["header"].get("holes"):
            out[f"{ir['board']}.mcad.json"] = mcad_exchange(ir)
        if ir["header"].get("diff_pairs"):
            out[f"{ir['board']}.pairs.json"] = {"pairs": [
                {"name": p["name"], "positive_net": p["positive"], "negative_net": p["negative"], "present": True}
                for p in ir["header"]["diff_pairs"]]}
        planes = [{"layer": L["name"], "net_name": L["plane_net"]}
                  for L in (ir["header"].get("stackup") or {}).get("layers", []) if L.get("plane_net")]
        if planes:
            out[f"{ir['board']}.planes.json"] = {"internal_planes": planes}
    if "placement" in ir:
        out[f"{ir['board']}.placement.json"] = placement_document(ir)
    if "rooms" in ir:
        out[f"{ir['board']}.rooms.json"] = rooms_document(ir)
    if "pours" in ir:
        out[f"{ir['board']}.pours.json"] = pours_document(ir)
    return out


def compile_file(path: str, *, warnings: list[str] | None = None) -> dict[str, Any]:
    board = load_design(path)
    return compile_design(board, source_root=os.path.dirname(os.path.abspath(path)), warnings=warnings)

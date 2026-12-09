from __future__ import annotations

"""Typed Python stubs (``etch_api/<family>.pyi``) generated from the action catalogue (preview).

One keyword-only function per canonical action; legacy aliases are not emitted. Param types come from the
handler-derived hints (generated/action-params.json), results are ``dict[str, Any]`` until actions carry result
schemas. The docstring is the catalogue summary (at most DOC_CHARS characters); the comment above each function
names the action and its effect. Params with the ``test-only`` role are left out. The output is deterministic:
scripts/generate_api_surface.py writes it to generated/etch_api/ and its --check (and tests/test_etch_stubs.py)
fails when the committed files drift. ``etch describe <name> --stub``, etch_describe sections=["stub"] and
``etch api stubs --out <dir>`` render the same text.
"""

import json
import re
from pathlib import Path
from typing import Any

#: Longest docstring (the catalogue summary, clipped at a word).
DOC_CHARS = 120
#: Longest one-line signature; longer ones put one param per line.
LINE_CHARS = 120
#: Param roles (actions.json) a script never passes.
SKIPPED_ROLES = frozenset({"test-only"})
TYPES = {"string": "str", "boolean": "bool", "integer": "int", "number": "float", "array": "list[Any]",
         "string[]": "list[str]", "object": "dict[str, Any]"}
HEADER = ('"""etch API stubs, family {family} ({count} actions). Generated from the action catalogue; do not edit.\n'
          'Preview: params come from handler-derived hints, results are dict until actions carry result schemas."""\n'
          "from __future__ import annotations\n\nfrom typing import Any, Literal\n")


def module_name(family: str) -> str:
    return re.sub(r"[^a-z0-9_]", "_", family.lower())


def function_name(action: str) -> str:
    return re.sub(r"[^a-z0-9_]", "_", action.lower())


def _doc(description: str) -> str:
    """The search-row rule: the whole text when it fits, else its first sentence, else cut at a word."""
    text = " ".join(description.split())
    if len(text) > DOC_CHARS:
        first = text.split(". ", 1)[0].rstrip(".")
        text = first if len(first) <= DOC_CHARS else text[:DOC_CHARS - 3].rsplit(" ", 1)[0].rstrip(",;:") + "..."
    return text.replace("\\", "\\\\").replace('"""', "'''")


def _annotation(spec: dict[str, Any]) -> str:
    allowed = spec.get("enum") or spec.get("allowed")
    if isinstance(allowed, list) and allowed and all(isinstance(item, (str, int, bool)) for item in allowed):
        return "Literal[" + ", ".join(json.dumps(item) if isinstance(item, str) else repr(item) for item in allowed) + "]"
    return TYPES.get(str(spec.get("type")), "Any")


def _default(spec: dict[str, Any]) -> str:
    value = spec.get("default")
    if isinstance(value, (bool, int, float)):
        return repr(value)
    if isinstance(value, str):
        return json.dumps(value)
    return "..."


def function(row: dict[str, Any], hint: dict[str, Any] | None) -> str:
    """The stub of one catalogue row: comment, def, docstring."""
    roles = row.get("params") or {}
    fields = (hint or {}).get("params")
    params: list[str] = []
    if isinstance(fields, dict):
        kept = [(name, spec) for name, spec in fields.items() if roles.get(name) not in SKIPPED_ROLES]
        required = [f"{name}: {_annotation(spec)}" for name, spec in kept if spec.get("required")]
        optional = [f"{name}: {_annotation(spec)} = {_default(spec)}" for name, spec in kept if not spec.get("required")]
        params = required + optional
        if hint.get("closed", True) is False:
            params.append("**extra: Any")
    else:
        params = ["**params: Any"]   # the handler's fields cannot be read statically
    if params and not params[0].startswith("**"):
        params.insert(0, "*")
    name = function_name(str(row["action"]))
    flags = ", restricted" if row.get("restricted") else ""
    head = f"def {name}({', '.join(params)}) -> dict[str, Any]:"
    if len(head) > LINE_CHARS:
        head = f"def {name}(\n" + "".join(f"    {param},\n" for param in params) + ") -> dict[str, Any]:"
    return (f"# {row['action']}  effect={row.get('effect', 'read')}{flags}\n{head}\n"
            f'    """{_doc(str(row.get("description") or ""))}"""\n')


def render(rows: list[dict[str, Any]], hints: dict[str, dict[str, Any]],
           legacy: set[str] | frozenset[str] = frozenset()) -> dict[str, str]:
    """File name -> text: one ``<family>.pyi`` per family (actions sorted by name) plus ``__init__.pyi``."""
    families: dict[str, list[dict[str, Any]]] = {}
    for row in rows:
        if row["action"] not in legacy:
            families.setdefault(module_name(str(row["family"])), []).append(row)
    files: dict[str, str] = {}
    for family in sorted(families):
        members = sorted(families[family], key=lambda row: str(row["action"]))
        body = "\n\n".join(function(row, hints.get(str(row["action"]))) for row in members)
        files[f"{family}.pyi"] = HEADER.format(family=family, count=len(members)) + "\n\n" + body
    count = sum(len(members) for members in families.values())
    files["__init__.pyi"] = (f'"""etch API stubs: {count} actions in {len(families)} families. Generated from the action '
                             'catalogue; do not edit."""\n'
                             + "".join(f"from . import {family} as {family}\n" for family in sorted(families)))
    return files


def legacy_names() -> frozenset[str]:
    from .etch_mcp_catalog import LEGACY_ACTIONS
    return frozenset(LEGACY_ACTIONS)


def files() -> dict[str, str]:
    """The stubs of the installed catalogue."""
    from . import etch_actions
    return render(etch_actions.catalogue(), etch_actions.params(), legacy_names())


def stub(name: str) -> str | None:
    """One action's stub (None for an unknown or legacy name)."""
    from . import etch_actions
    if name in legacy_names():
        return None
    row = next((row for row in etch_actions.catalogue() if row["action"] == name), None)
    return None if row is None else function(row, etch_actions.params().get(name))


def write(out_dir: str | Path) -> dict[str, Any]:
    """Write ``<out_dir>/etch_api/*.pyi``; stale .pyi files of a vanished family are removed."""
    target = Path(out_dir).expanduser().resolve() / "etch_api"
    target.mkdir(parents=True, exist_ok=True)
    content = files()
    for stale in sorted(set(path.name for path in target.glob("*.pyi")) - set(content)):
        (target / stale).unlink()
    for name, text in content.items():
        (target / name).write_text(text, encoding="utf-8")
    return {"out_dir": str(target), "files": len(content), "families": len(content) - 1,
            "functions": sum(text.count("\ndef ") for text in content.values())}

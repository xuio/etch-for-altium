"""``etch ibis-check``: read an IBIS file on this machine (no host) and report its components, models and pin table,
plus pin-map mismatches against a symbol's pin designators. Only the keywords a model assignment needs are read:
``[Component]``, ``[Pin]``, ``[Model]``, ``[Model Selector]`` and ``[Comment Char]``; the rest of the file is skipped."""
from __future__ import annotations

import re
from pathlib import Path
from typing import Iterable

#: Model names the IBIS specification reserves for pins without a buffer model.
RESERVED_MODELS = frozenset({"power", "gnd", "nc", "circuitcall"})
_KEYWORD = re.compile(r"^\[([^\]]+)\]\s*(.*)$")


def parse(text: str) -> dict:
    comment = "|"
    components: list[dict] = []
    models: list[str] = []
    selectors: list[str] = []
    section = None
    for raw in text.splitlines():
        line = raw.split(comment, 1)[0].rstrip() if comment else raw.rstrip()
        if not line.strip():
            continue
        match = _KEYWORD.match(line.strip())
        if match:
            keyword = re.sub(r"[\s_]+", " ", match.group(1).strip().lower())
            value = match.group(2).strip()
            section = keyword
            if keyword == "comment char":
                comment = value[:1] or comment
            elif keyword == "component":
                components.append({"name": value, "pins": []})
            elif keyword == "model":
                models.append(value.split()[0] if value else value)
            elif keyword == "model selector":
                selectors.append(value.split()[0] if value else value)
            elif keyword == "pin" and not components:
                raise ValueError("[Pin] appears before any [Component]")
            continue
        if section == "pin" and components:
            fields = line.split()
            if len(fields) >= 3:
                components[-1]["pins"].append({"pin": fields[0], "signal": fields[1], "model": fields[2]})
    if not components:
        raise ValueError("no [Component] keyword: not an IBIS component file")
    return {"components": components, "models": models, "model_selectors": selectors}


def check(path: str | Path, *, component: str | None = None, pins: Iterable[str] | None = None) -> dict:
    """The parsed file plus findings: pins naming an undefined model, and (with ``pins``) symbol pins the IBIS
    component lacks (``missing_in_ibis``, an error) and IBIS pins the symbol lacks (``extra_in_ibis``, a warning)."""
    parsed = parse(Path(path).read_text(encoding="utf-8", errors="replace"))
    names = [row["name"] for row in parsed["components"]]
    if component is None:
        if len(names) != 1:
            raise ValueError(f"the file has {len(names)} components ({', '.join(names)}); name one with --component")
        chosen = parsed["components"][0]
    else:
        chosen = next((row for row in parsed["components"] if row["name"].lower() == component.lower()), None)
        if chosen is None:
            raise ValueError(f"component {component!r} is not in the file ({', '.join(names)})")
    known = {name.lower() for name in parsed["models"] + parsed["model_selectors"]} | RESERVED_MODELS
    undefined = sorted({row["model"] for row in chosen["pins"] if row["model"].lower() not in known})
    ibis_pins = [row["pin"] for row in chosen["pins"]]
    result = {"file": Path(path).name, "component": chosen["name"], "components": names,
              "pin_count": len(ibis_pins), "models": parsed["models"], "model_selectors": parsed["model_selectors"],
              "undefined_models": undefined}
    errors = [f"pin model {name!r} has no [Model] or [Model Selector]" for name in undefined]
    if len(set(pin.lower() for pin in ibis_pins)) != len(ibis_pins):
        errors.append("the [Pin] table names a pin twice")
    if pins is not None:
        symbol = [str(pin) for pin in pins]
        ibis = {pin.lower() for pin in ibis_pins}
        sym = {pin.lower() for pin in symbol}
        result["missing_in_ibis"] = [pin for pin in symbol if pin.lower() not in ibis]
        result["extra_in_ibis"] = [pin for pin in ibis_pins if pin.lower() not in sym]
        errors += [f"symbol pin {pin} has no IBIS [Pin] row" for pin in result["missing_in_ibis"]]
    result["errors"] = errors
    result["ok"] = not errors
    return result


def format_check(result: dict) -> list[str]:
    lines = [f"{result['file']}: component {result['component']}, {result['pin_count']} pins, "
             f"{len(result['models'])} models"]
    if result.get("extra_in_ibis"):
        lines.append(f"  warning: IBIS pins not on the symbol: {', '.join(result['extra_in_ibis'])}")
    lines += [f"  error: {error}" for error in result["errors"]]
    lines.append("  ok" if result["ok"] else f"  {len(result['errors'])} error(s)")
    return lines

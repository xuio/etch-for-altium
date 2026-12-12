#!/usr/bin/env python3
"""Report (never fix) drift between the action catalogue and the managed plugin's handlers.

Catalogue side: ``etch_for_altium.etch_mcp_capabilities.ACTIONS[action]["params"]`` (the
hand-kept parameter list clients see) plus the required marks of the action-params document
(built from the handler source in this run, the same document generated/action-params.json holds).
Handler side: a static scan of the C# handler named by action-params' ``derived`` field
(``File.cs:Method``): the fields it reads (action-params' params, which follow ``JsonFields.Only``)
and the fields it refuses by name with a ``*_REQUIRED`` ApiException.

Rows (one per mismatch, sorted, deterministic):
  catalogue-only    the catalogue lists the key, the handler neither reads nor accepts it
  handler-only      the handler reads the key, the catalogue does not list it
  listed-rejected   the catalogue lists the key, the handler refuses it (outside its JsonFields.Only list,
                    or an explicit ``TryGetProperty("key", out _)) throw``)
  unmarked-required the handler throws *_REQUIRED naming the key, action-params marks it neither
                    required nor required_unless
  no-handler        the catalogue lists the action, action-params has no derived handler for it

Usage: scripts/param_drift.py [--output docs/param-drift.txt] [--check]
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
DEFAULT_OUTPUT = ROOT / "docs/param-drift.txt"
sys.path.insert(0, str(ROOT / "src"))
sys.path.insert(0, str(ROOT / "scripts"))

from action_params import PLAN_HANDLE_APPLIES, PLAN_HANDLE_LIFECYCLE, PLAN_HANDLE_PLANS, _body, params_manifest  # noqa: E402
from generate_api_surface import actions as catalogue_rows  # noqa: E402
from etch_for_altium.etch_mcp_capabilities import ACTIONS  # noqa: E402

REQUIRED_THROW = re.compile(r'throw\s+new\s+ApiException\(\s*400\s*,\s*"([A-Z_]*REQUIRED)"\s*,\s*"([a-z0-9_]+)"\s*[,)]')
TRY_GET = re.compile(r'TryGetProperty\(\s*"([a-z0-9_]+)"')
REJECT = re.compile(r'TryGetProperty\(\s*"([a-z0-9_]+)"\s*,\s*out\s+_\s*\)\s*\)\s*throw\s')
ONLY = re.compile(r'JsonFields\.Only\(\s*parameters\s*,')
LABELLED = re.compile(r'\?\s*"([^"]+)"\s*:\s*"([^"]+)"\s*,\s*\w+\s*\?\s*\[([^\]]*)\]\s*:\s*\[([^\]]*)\]')


def accepted(body: str, action: str) -> set[str] | None:
    """Union of the field names the handler's ``JsonFields.Only(parameters, ...)`` calls accept; None = no call.
    A call whose list is a named constant makes the result None (unknown). A ternary call (``cond ? "a params" : "b params", cond ? [..] : [..]``) contributes the list of this action's label."""
    names: set[str] = set()
    found = False
    for match in ONLY.finditer(body):
        depth, end = 1, match.end()
        while end < len(body) and depth:
            depth += {"(": 1, ")": -1}.get(body[end], 0)
            end += 1
        call = body[match.end():end - 1]
        found = True
        labelled = LABELLED.search(call)
        if labelled:
            first, second, list_a, list_b = labelled.groups()
            chosen = list_a if first == f"{action} params" else list_b if second == f"{action} params" else list_a + "," + list_b
            names |= set(re.findall(r'"([a-z0-9_]+)"', chosen))
        else:
            rest = call.split(",", 1)[1] if "," in call else ""
            if re.search(r'[A-Za-z_]', re.sub(r'"[^"]*"', "", rest)):
                return None  # a named field list (constant, helper): not read statically
            names |= set(re.findall(r'"([a-z0-9_]+)"', rest))
    return names if found else None


# plan_id / strict are resolved by the plan-handle layer before the handler runs (scripts/action_params.py).
HANDLE_LAYER = {action: {"plan_id", "strict"} for action in (*PLAN_HANDLE_APPLIES, *PLAN_HANDLE_LIFECYCLE, *PLAN_HANDLE_PLANS)}


def handler_body(derived: str) -> str | None:
    file_name, _, method = derived.partition(":")
    path = PLUGIN / file_name
    if not path.is_file():
        return None
    text = path.read_text(encoding="utf-8")
    match = re.search(rf'\bstatic\s+[\w<>?,\[\]\s.]+?\b{re.escape(method)}\s*\(', text)
    if match is None:
        return None
    start, end = _body(text, match.start())
    return text[start:end]


def source_params() -> dict:
    """The action-params document generate_api_surface writes, built from the handler source in this run (never
    from generated/action-params.json, so param_drift runs in any order relative to api_surface: GEN-ORDER3)."""
    return json.loads(params_manifest(PLUGIN, catalogue_rows(PLUGIN / "CapabilityCatalog.cs")))


def rows() -> list[tuple[str, str, str]]:
    params = source_params()["actions"]
    out: list[tuple[str, str, str]] = []
    for action in sorted(ACTIONS):
        catalogue = set(ACTIONS[action].get("params") or {})
        derived = params.get(action) or {}
        if not derived.get("derived"):
            out.append(("no-handler", action, "-"))
            continue
        fields: dict[str, dict] = derived.get("params") or {}
        body = handler_body(str(derived["derived"])) or ""
        handler = set(fields) | set(TRY_GET.findall(body))
        for key in sorted(catalogue - handler):
            out.append(("catalogue-only", action, key))
        allowed = accepted(body, action)
        rejected = set(REJECT.findall(body)) | ((catalogue & handler) - allowed if allowed is not None else set())
        for key in sorted((rejected & catalogue) - HANDLE_LAYER.get(action, set())):
            out.append(("listed-rejected", action, key))
        for key in sorted(set(fields) - catalogue):
            out.append(("handler-only", action, key))
        for _code, key in sorted(set(REQUIRED_THROW.findall(body))):
            spec = fields.get(key)
            if spec is not None and not spec.get("required") and not spec.get("required_unless") and not spec.get("required_if"):
                out.append(("unmarked-required", action, key))
    return out


# Rows the static scan reports but the source shows are not drift (file:line of the reason). Each entry must still
# match a row (a stale entry fails --check), and any row not listed here fails --check.
EXPLAINED: dict[tuple[str, str, str], str] = {
    ("catalogue-only", "library.apply", "fault_after"):
        "test-only SchLib hook (CLOSEAUDIT6): read by the dispatcher (LibraryMutationActions.cs Apply) and SchLibMutationActions.Apply",
    ("listed-rejected", "design.pcb.copper.apply", "drc_allowed_new"):
        "accepted in gate mode (PcbCopperApplyActions.cs:24); refused only with drc_mode report (:55, COPPER_DRC_MODE_CONFLICT)",
    ("listed-rejected", "library.inspect", "footprint"):
        "accepted (LibraryActions.cs:37); the throw at :43 only refuses component and footprint together",
    ("listed-rejected", "project.constraint_manager.migrate", "path"):
        "accepted for scope=board (PcbRuleSystem.cs:328 returns first); refused only with scope=project (:332)",
    ("listed-rejected", "settings.apply", "approval_path"):
        "required on approval-tier plans (SettingsUmbrella.cs:127); refused only on low-tier plans (:132)",
    ("listed-rejected", "project.compile", "max_diagnostics"):
        "compile_diagnostics only (WorkspaceActions.cs:839); listed because the shared Compile handler derives one param set for both actions",
    ("listed-rejected", "project.compile", "page_limit"):
        "compile_diagnostics only (WorkspaceActions.cs:839); listed because the shared Compile handler derives one param set for both actions",
    ("listed-rejected", "project.compile", "page_offset"):
        "compile_diagnostics only (WorkspaceActions.cs:839); listed because the shared Compile handler derives one param set for both actions",
    ("listed-rejected", "schematic.inspect", "max_primitives"):
        "listed so MCP passes it to the INSPECTION_PARAMETER_RENAMED hint (use page_limit, SchematicActions.cs:125)",
    ("listed-rejected", "schematic.sheet_plan.apply", "operator_approval"):
        "listed so MCP passes it to the 403 legacy-approval refusal (SheetDrawingPlanActions.cs:120)",
    ("unmarked-required", "pcb.components.inspect", "designators"):
        "optional; STRING_REQUIRED (PcbComponentStateActions.cs:117) checks each element of a given array",
    ("unmarked-required", "pcb.layout.replicate.plan", "target_rooms"):
        "optional; STRING_REQUIRED (RoomReplicateActions.cs:26) checks each element of a given array",
    ("unmarked-required", "pcb.room.inspect", "managed_addresses"):
        "optional; STRING_REQUIRED (RoomActions.cs:25) checks each element of a given array",
}


def render(found: list[tuple[str, str, str]]) -> str:
    counts: dict[str, int] = {}
    for kind, _action, _key in found:
        counts[kind] = counts.get(kind, 0) + 1
    lines = ["# param drift: catalogue (etch_mcp_capabilities.ACTIONS + action-params required marks) vs C# handler scan",
             "# generated by scripts/param_drift.py; --check fails on any row not in EXPLAINED (reason shown per row)",
             f"# actions={len(ACTIONS)} rows={len(found)} " + " ".join(f"{k}={v}" for k, v in sorted(counts.items()))]
    unexplained = [row for row in found if row not in EXPLAINED]
    lines[2] += f" unexplained={len(unexplained)}"
    lines += [f"{kind}\t{action}\t{key}" + (f"\texplained: {EXPLAINED[(kind, action, key)]}" if (kind, action, key) in EXPLAINED else "")
              for kind, action, key in found]
    return "\n".join(lines) + "\n"


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT)
    parser.add_argument("--check", action="store_true", help="fail when the output file is stale, a row is unexplained or an EXPLAINED entry is stale")
    args = parser.parse_args(argv)
    found = rows()
    text = render(found)
    if args.check:
        if not args.output.is_file() or args.output.read_text(encoding="utf-8") != text:
            print(f"param drift report is stale: run scripts/param_drift.py ({args.output})", file=sys.stderr)
            return 1
        unexplained = [row for row in found if row not in EXPLAINED]
        stale = [row for row in EXPLAINED if row not in found]
        for row in unexplained:
            print("unexplained param drift row: " + "\t".join(row), file=sys.stderr)
        for row in stale:
            print("stale EXPLAINED entry (no such row): " + "\t".join(row), file=sys.stderr)
        return 1 if unexplained or stale else 0
    args.output.write_text(text, encoding="utf-8")
    print(text.splitlines()[2])
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

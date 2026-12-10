"""Generate per-action reply schemas (code-mode "Returns:") from recorded replies, never by hand.

Sources are repo files only, so a rerun on any checkout is byte-identical (a root outside the repo is refused).
A recorded reply is either

- a fixture ``fixtures/action-replies/<action>/<source>.json`` (root ``fixtures``): ``{"header": {"action": ...},
  "replies": [...]}``, replies already in the compact etch_code shape (scripts/import_action_replies.py copies them
  from live sweeps and the instance cache, sanitized), or
- a job receipt anywhere under another root: ``{"action": <catalogue action>, "status": "succeeded",
  "result": {...}}``, or
- a file ``<name>.json`` in the ``repo`` root (fixtures/action-schemas/replies): ``{"job": {"result": ...}}`` or the
  reply itself (the MCP tools etch_ask / etch_summary).

Native jobs are first shaped like the reply an etch_code call gets (compact etch_exec_read, see :func:`code_reply`).
Per action the script infers one JSON Schema from all of its replies: field names, JSON types, optional (``?``) vs
always present (``required``), small token enums, nesting capped at :data:`MAX_DEPTH`; objects whose keys are data
(net names, paths) become maps. Values are never copied out, except enum tokens (lowercase identifiers seen at least
twice each). Each output names its sources (label path + sha256) and a digest over all of them.

Writes ``fixtures/action-schemas/returns/<action>.json`` and the bundle ``generated/reply-schemas.json``
(etch_schemas.RESULTS loads the bundle). The output is a pure function of the sources: a rerun over the same files is
byte-identical. ``--check`` (no sources needed) fails when a committed per-action file is not in canonical form or the
bundle differs from the per-action files.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
from pathlib import Path
from typing import Any
try:
    from generated_io import write_if_changed
except ImportError:  # loaded by path from the tests
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    from generated_io import write_if_changed

ROOT = Path(__file__).resolve().parents[1]
OUT_DIR = ROOT / "fixtures" / "action-schemas" / "returns"
BUNDLE = ROOT / "generated" / "reply-schemas.json"
REPO_REPLIES = ROOT / "fixtures" / "action-schemas" / "replies"
ACTION_REPLIES = ROOT / "fixtures" / "action-replies"
DEFAULT_ROOTS = (("repo", REPO_REPLIES), ("fixtures", ACTION_REPLIES))
SCHEMA = "org.etch.reply-schemas"
VERSION = "1.0.0"
GENERATOR = "scripts/generate_reply_schemas.py"
MAX_DEPTH = 6
MAX_ITEMS = 200
MAX_FILE_BYTES = 20_000_000
LISTED_SOURCES = 20
MAX_ENUM = 6
MAX_FIELDS = 60
_FIELD = re.compile(r"^[a-z][A-Za-z0-9_]{0,63}$")
_TOKEN = re.compile(r"^[a-z][a-z0-9_.:-]{0,31}$")
_HEX = re.compile(r"^[0-9a-f]{12,}$")
_SKIP_DIRS = {".git", "node_modules", "__pycache__", ".venv", "vendor"}


class Node:
    """What was seen at one path of the replies of one action."""

    def __init__(self) -> None:
        self.seen = 0
        self.types: set[str] = set()
        self.objects = 0
        self.props: dict[str, Node] = {}
        self.present: dict[str, int] = {}
        self.items: Node | None = None
        self.strings: dict[str, int] | None = {}

    def add(self, value: Any, depth: int = 0) -> None:
        self.seen += 1
        kind = _type(value)
        self.types.add(kind)
        if depth >= MAX_DEPTH:
            return
        if kind == "object":
            self.objects += 1
            for key, child in value.items():
                self.props.setdefault(key, Node()).add(child, depth + 1)
                self.present[key] = self.present.get(key, 0) + 1
        elif kind == "array":
            self.items = self.items or Node()
            for child in value[:MAX_ITEMS]:
                self.items.add(child, depth + 1)
        elif kind == "string" and self.strings is not None:
            if _TOKEN.match(value) and not _HEX.match(value):
                self.strings[value] = self.strings.get(value, 0) + 1
                if len(self.strings) > MAX_ENUM:
                    self.strings = None
            else:
                self.strings = None

    def merge(self, other: Node) -> None:
        self.seen += other.seen
        self.types |= other.types
        self.objects += other.objects
        for key, child in other.props.items():
            self.props.setdefault(key, Node()).merge(child)
            self.present[key] = self.present.get(key, 0) + other.present.get(key, 0)
        if other.items is not None:
            self.items = self.items or Node()
            self.items.merge(other.items)
        if self.strings is None or other.strings is None:
            self.strings = None
        else:
            for value, count in other.strings.items():
                self.strings[value] = self.strings.get(value, 0) + count
            if len(self.strings) > MAX_ENUM:
                self.strings = None

    def schema(self, depth: int = 0) -> dict[str, Any]:
        types = sorted(self.types - ({"integer"} if "number" in self.types else set()))
        out: dict[str, Any] = {"type": types[0] if len(types) == 1 else types}
        if depth >= MAX_DEPTH:
            return out
        if "object" in types and self.props:
            if len(self.props) > MAX_FIELDS or not all(_FIELD.match(key) for key in self.props):
                merged = Node()
                for child in self.props.values():
                    merged.merge(child)
                out["additionalProperties"] = merged.schema(depth + 1)
            else:
                out["properties"] = {key: self.props[key].schema(depth + 1) for key in sorted(self.props)}
                out["required"] = sorted(key for key in self.props if self.present[key] == self.objects)
        if "array" in types and self.items is not None and self.items.seen:
            out["items"] = self.items.schema(depth + 1)
        if types == ["string"] and self.strings and all(count >= 2 for count in self.strings.values()):
            out["enum"] = sorted(self.strings)
        return out


def _type(value: Any) -> str:
    if value is None:
        return "null"
    if isinstance(value, bool):
        return "boolean"
    if isinstance(value, int):
        return "integer"
    if isinstance(value, float):
        return "number"
    if isinstance(value, str):
        return "string"
    if isinstance(value, list):
        return "array"
    return "object"


def _receipts(obj: Any, actions: set[str], depth: int = 0) -> list[tuple[str, Any]]:
    """(action, result) of every succeeded job receipt in one JSON document (outermost receipt only)."""
    if depth > 6:
        return []
    if isinstance(obj, dict):
        action = obj.get("action")
        if (isinstance(action, str) and action in actions and obj.get("status") == "succeeded"
                and isinstance(obj.get("result"), (dict, list))):
            return [(action, code_reply(action, obj))]
        return [hit for value in obj.values() for hit in _receipts(value, actions, depth + 1)]
    if isinstance(obj, list):
        return [hit for value in obj[:MAX_ITEMS] for hit in _receipts(value, actions, depth + 1)]
    return []


def code_reply(action: str, job: dict[str, Any]) -> Any:
    """The value an etch_code call gets for this job: the compact etch_exec_read reply's ``result`` (MCP _shape_job,
    paging annotated from the recorded params when the job carries them). The schema documents that shape."""
    from etch_for_altium import etch_paging, mcp_server
    job = {"status": job["status"], "result": job["result"]} | ({"params": job["params"]} if "params" in job else {})
    if isinstance(job.get("params"), dict):
        try:
            _, spec = etch_paging.to_native(action, job["params"])
            job = etch_paging.annotate(job, spec)
        except Exception:  # noqa: BLE001 (a recording whose params the pager does not take: shape it unpaged)
            pass
    return mcp_server._shape_job(job, {"verbose": False, "fields": [], "name": action}).get("result")


def _files(root: Path) -> list[Path]:
    found: list[Path] = []
    for folder, dirs, names in os.walk(root):
        dirs[:] = sorted(d for d in dirs if d not in _SKIP_DIRS)
        found += [Path(folder) / name for name in sorted(names) if name.endswith(".json")]
    return found


def inside(path: Path) -> Path:
    """The path, if it lies in the repo (symlinks resolved); a source outside it raises ValueError."""
    resolved = Path(path).expanduser().resolve()
    if not resolved.is_relative_to(ROOT.resolve()):
        raise ValueError(f"reply source outside the repo: {path} (import it with scripts/import_action_replies.py)")
    return resolved


def collect(roots: list[tuple[str, Path]], actions: set[str]) -> dict[str, dict[str, Any]]:
    """action -> {"node": Node, "sources": {sha256: label path}} over all roots (a file counted once by content)."""
    per: dict[str, dict[str, Any]] = {}
    seen_files: set[str] = set()
    for label, root in roots:
        inside(root)
        for path in _files(root):
            inside(path)
            try:
                if path.stat().st_size > MAX_FILE_BYTES:
                    continue
                raw = path.read_bytes()
                obj = json.loads(raw.decode("utf-8-sig"))
            except (OSError, ValueError):
                continue
            digest = hashlib.sha256(raw).hexdigest()
            if digest in seen_files:
                continue
            seen_files.add(digest)
            header = obj.get("header") if isinstance(obj, dict) else None
            if isinstance(header, dict) and isinstance(obj.get("replies"), list):
                action = header.get("action")
                hits = [(action, r) for r in obj["replies"] if isinstance(r, (dict, list))] if action in actions else []
            else:
                hits = _receipts(obj, actions)
            if label == "repo" and not hits and isinstance(obj, dict):
                job = obj.get("job")
                reply = code_reply(path.stem, {**job, "params": obj.get("params")}) if (
                    isinstance(job, dict) and job.get("status") == "succeeded") else (None if "job" in obj else obj)
                if isinstance(reply, (dict, list)):
                    hits = [(path.stem, reply)]
                rows = job.get("result", {}).get("matches") if isinstance(job, dict) and isinstance(
                    job.get("result"), dict) else None
                if hits and isinstance(rows, list) and rows:   # a one-row page stays a row list: learn its rows too
                    one = {**job, "result": {**job["result"], "matches": rows[:1]}, "params": obj.get("params")}
                    hits.append((path.stem, code_reply(path.stem, one)))
            name = f"{label}:{path.relative_to(root).as_posix()}"
            for action, result in hits:
                entry = per.setdefault(action, {"node": Node(), "sources": {}})
                entry["node"].add(result)
                entry["sources"].setdefault(digest, name)
    return per


def render(per: dict[str, dict[str, Any]]) -> dict[str, dict[str, Any]]:
    """action -> the generated document (deterministic: sorted keys, sources sorted by label path)."""
    out: dict[str, dict[str, Any]] = {}
    for action in sorted(per):
        sources = sorted((name, digest) for digest, name in per[action]["sources"].items())
        combined = hashlib.sha256("\n".join(f"{d}  {n}" for n, d in sources).encode()).hexdigest()
        out[action] = {
            "action": action, "generator": GENERATOR, "version": VERSION,
            "source": {"replies": per[action]["node"].seen, "files": len(sources), "sha256": combined,
                       "listed": [{"path": n, "sha256": d} for n, d in sources[:LISTED_SOURCES]]},
            "result": per[action]["node"].schema(),
        }
    return out


def _dump(obj: Any) -> str:
    return json.dumps(obj, indent=1, sort_keys=True, ensure_ascii=False) + "\n"


def write(docs: dict[str, dict[str, Any]], out_dir: Path, bundle: Path) -> list[Path]:
    out_dir.mkdir(parents=True, exist_ok=True)
    written = []
    for action, doc in docs.items():
        path = out_dir / f"{action}.json"
        write_if_changed(path, _dump(doc), newline="\n")
        written.append(path)
    for stale in out_dir.glob("*.json"):
        if stale.stem not in docs:
            stale.unlink()
    bundle.parent.mkdir(parents=True, exist_ok=True)
    write_if_changed(bundle, _dump(bundle_of(docs)), newline="\n")
    return written


def bundle_of(docs: dict[str, dict[str, Any]]) -> dict[str, Any]:
    return {"schema": SCHEMA, "version": VERSION, "generator": GENERATOR,
            "note": "generated from recorded replies (fixtures/action-schemas/returns/<action>.json names the sources)",
            "results": {action: {"source": doc["source"]["sha256"], "result": doc["result"]}
                        for action, doc in sorted(docs.items())}}


def _actions() -> set[str]:
    """Catalogue action names, read from CapabilityCatalog.cs with generate_api_surface's reader (never from
    generated/actions.json, which that script writes), so the generators run in any order (GEN-ORDER2)."""
    from generate_api_surface import actions as catalogue_rows
    try:
        rows = catalogue_rows(ROOT / "native/managed-plugin/src/Etch.Plugin/CapabilityCatalog.cs")
    except ValueError as error:
        raise SystemExit(f"generate_reply_schemas: {error}") from None
    return {str(row["action"]) for row in rows}


def results(actions: set[str] | None = None) -> dict[str, dict[str, Any]]:
    """action -> result schema from the recorded replies of the default roots, the same documents a plain run
    writes; generate_action_schemas takes its results from here, never from generated/reply-schemas.json."""
    docs = render(collect(list(DEFAULT_ROOTS), _actions() if actions is None else actions))
    bundle = json.loads(_dump(bundle_of(docs)))    # the bundle text a run writes, read back (canonical key order)
    return {action: entry["result"] for action, entry in sorted(bundle["results"].items())}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--root", action="append", default=[], metavar="LABEL=PATH",
                        help="an extra labelled source root inside the repo (repeatable); always read: root 'repo' "
                             "(fixtures/action-schemas/replies) and root 'fixtures' (fixtures/action-replies)")
    parser.add_argument("--out", type=Path, default=OUT_DIR)
    parser.add_argument("--bundle", type=Path, default=BUNDLE)
    parser.add_argument("--check", action="store_true",
                        help="regenerate the bundle from the committed per-action files; fail on any difference")
    args = parser.parse_args(argv)
    if args.check:
        docs = {path.stem: json.loads(path.read_text(encoding="utf-8")) for path in sorted(args.out.glob("*.json"))}
        bad = [p.name for p in sorted(args.out.glob("*.json")) if p.read_text(encoding="utf-8") != _dump(docs[p.stem])]
        if args.bundle.read_text(encoding="utf-8") != _dump(bundle_of(docs)):
            bad.append(args.bundle.name)
        print("reply-schemas: " + ("stale: " + ", ".join(bad) if bad else f"ok ({len(docs)} actions)"))
        return 1 if bad else 0
    roots = list(DEFAULT_ROOTS)
    for spec in args.root:
        label, _, path = spec.partition("=")
        if not label or not path or label in ("repo", "fixtures"):
            parser.error(f"--root wants LABEL=PATH with a label other than repo/fixtures, got {spec!r}")
        try:
            roots.append((label, inside(Path(path))))
        except ValueError as exc:
            parser.error(str(exc))
    docs = render(collect(roots, _actions()))
    write(docs, args.out, args.bundle)
    print(f"reply-schemas: {len(docs)} actions written to {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

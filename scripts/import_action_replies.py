"""Import recorded job replies from outside the repo into ``fixtures/action-replies/<action>/<source>.json``.

The reply-schema generator (scripts/generate_reply_schemas.py) reads repo files only. This script is the one step
that looks outside: it walks ONE directory of live sweep logs (``--logs``; never the local instance cache, which holds
receipts of other sessions' projects), finds every succeeded job receipt of a catalogue action, keeps it only when its
project is a repo fixture (ALLOWLIST: every Altium document its result names must have the file name of a tracked
document under a ``fixtures/`` directory, e.g. the nodemcu-devkit fixture or a lane's scratch copy of it, or of a
demo board built by a repo script (DEMO_BUILDERS; its generic sheet names only together with the demo project or
library name); a result that names no document is dropped), shapes it like the reply an etch_code call gets (compact, see
generate_reply_schemas.code_reply) and writes one fixture per (source file, action)::

    {"header": {"action", "source_kind", "etch_version", "date", "original_sha256", "replies", "trimmed"},
     "replies": [<compact reply>, ...]}

``<source>`` is ``<label>-<first 16 hex of the original file's sha256>``, so no source path is copied.

Sanitized: strings and object keys that hold a user/home/drive path, an e-mail address, the local user or host name, the account's
full name or a ``--deny`` term become ``<redacted>``; values of host/user/machine fields too. Trimmed (the schema
generator reads no further): lists capped at MAX_ITEMS, containers below MAX_DEPTH emptied, strings over
MAX_STRING characters cut. The output is a pure function of the source files and the deny terms: a rerun over the
same files is byte-identical (compact JSON, sorted keys). Fixtures of an imported label whose source is gone are removed
only with ``--prune``, and ``--prune`` refuses (rc 2, nothing deleted) when the log directory yielded no fixture at all:
an empty or wrong ``--logs`` must never wipe the committed recordings (IMPORT-PRUNE-EMPTY).

Second guard (``--leak-patterns``, required): a Python file outside the repo that defines compiled regexes ``LEAK`` and
``NEVER`` (the leak scanner's private term list). It is read at runtime only, its terms are never written anywhere; a
fixture whose canonical text still matches either pattern after sanitizing is dropped whole.
"""
from __future__ import annotations

import argparse
import ast
import getpass
import hashlib
import importlib.util
import json
import os
import re
import socket
import subprocess
import sys
from pathlib import Path
from typing import Any, NamedTuple

sys.path.insert(0, str(Path(__file__).resolve().parent))
import generate_reply_schemas as gen  # noqa: E402
from generated_io import write_if_changed  # noqa: E402

ROOT = gen.ROOT
OUT_DIR = ROOT / "fixtures" / "action-replies"
MAX_STRING = 48
REDACTED = "<redacted>"
_PATHS = re.compile(r"/Us" r"ers/|/home/|\\Users\\|(?<![A-Za-z])[A-Za-z]:[\\/]|^\\\\[A-Za-z]|[\w.+-]+@[\w-]+\.[\w.]+",
                    re.IGNORECASE)
_PRIVATE_FIELDS = {"host", "hostname", "host_name", "machine", "machine_name", "machinename", "computer",
                   "computer_name", "computername", "user", "username", "user_name"}
_VERSION_KEYS = ("etch_version", "etchVersion", "etch")
LABEL = "logs"
_DOC_EXT = r"PrjPcb|PcbDoc|SchDoc|PcbLib|SchLib|PrjMbd|MbsDoc|IntLib|PrjPcbStructure"
_DOC = re.compile(rf"([^\\/:\"|=<>*?]+)\.(?:{_DOC_EXT})\b", re.IGNORECASE)


def fixture_documents(root: Path = ROOT) -> set[str]:
    """Lower-case file stems of the tracked Altium documents under any ``fixtures/`` directory (the allowlist)."""
    listed = subprocess.run(["git", "-C", str(root), "ls-files", "-z"], capture_output=True, check=True).stdout
    stems = set()
    for name in listed.decode("utf-8").split("\0"):
        parts = name.split("/")
        if ("fixtures" in parts[:-1] and "action-replies" not in parts
                and re.fullmatch(rf"[^/]+\.(?:{_DOC_EXT})", parts[-1], re.IGNORECASE)):
            stems.add(parts[-1].rsplit(".", 1)[0].lower())
    return stems


def _strings(value: Any, depth: int = 0) -> list[str]:
    if depth > gen.MAX_DEPTH + 2:
        return []
    if isinstance(value, str):
        return [value]
    if isinstance(value, dict):
        return [s for key, child in value.items() for s in [str(key), *_strings(child, depth + 1)]]
    if isinstance(value, list):
        return [s for child in value[:gen.MAX_ITEMS] for s in _strings(child, depth + 1)]
    return []


def documents(job: dict[str, Any]) -> set[str]:
    """Lower-case stems of every Altium document a job result names."""
    return {match.group(1).strip().lower() for text in _strings(job.get("result")) for match in _DOC.finditer(text)}


# Repo scripts that build the demo boards from repo data only; their documents count as fixtures.
DEMO_BUILDERS = ("scripts/build_demo_board.py", "scripts/build_mixsig_board.py")
# Etch-built test boards named one by one (never a directory), stem -> reason.
TEST_BOARDS = {"etchaudio4": "etch-built 4-channel room test board (test-board programme H89), no owner data"}


class Allowlist(NamedTuple):
    """Document stems a kept recording may name. ``sheets`` (generic demo sheet names such as Power or Main) pass
    only in a job that also names an ``anchor`` (a demo project or library name)."""

    stems: frozenset[str]
    sheets: frozenset[str] = frozenset()
    anchors: frozenset[str] = frozenset()


def demo_documents(root: Path = ROOT) -> tuple[set[str], set[str]]:
    """(anchors, sheets) of the demo boards: the PROJECT constant and library names, and the sheet names, read
    from the string constants of the repo's demo-board build scripts."""
    anchors: set[str] = set()
    sheets: set[str] = set()
    doc = re.compile(rf"([A-Za-z0-9_-]+)\.({_DOC_EXT})", re.IGNORECASE)
    for rel in DEMO_BUILDERS:
        tree = ast.parse((root / rel).read_text(encoding="utf-8"))
        for node in ast.walk(tree):
            if (isinstance(node, ast.Assign) and any(isinstance(t, ast.Name) and t.id == "PROJECT" for t in node.targets)
                    and isinstance(node.value, ast.Constant) and isinstance(node.value.value, str)):
                anchors.add(node.value.value.lower())
            elif isinstance(node, ast.Constant) and isinstance(node.value, str):
                match = doc.fullmatch(node.value)
                if match:
                    (sheets if match.group(2).lower() == "schdoc" else anchors).add(match.group(1).lower())
    return anchors, sheets - anchors


def allowlist(root: Path = ROOT) -> Allowlist:
    anchors, sheets = demo_documents(root)
    return Allowlist(frozenset(fixture_documents(root) | anchors | set(TEST_BOARDS)), frozenset(sheets),
                     frozenset(anchors))


def fixture_project(job: dict[str, Any], allow: Allowlist | set[str]) -> bool:
    if not isinstance(allow, Allowlist):
        allow = Allowlist(frozenset(allow))
    names = documents(job)
    if not names or not names <= allow.stems | allow.sheets:
        return False
    return not (names - allow.stems) or bool(names & allow.anchors)


def load_guard(path: Path) -> list[re.Pattern[str]]:
    """The leak scanner's LEAK / NEVER regexes, loaded from a file outside the repo at runtime."""
    resolved = path.expanduser().resolve()
    if resolved.is_relative_to(ROOT):
        raise SystemExit(f"--leak-patterns must live outside the repository: {path}")
    spec = importlib.util.spec_from_file_location("_leak_patterns", resolved)
    if spec is None or spec.loader is None:
        raise SystemExit(f"cannot load --leak-patterns {path}")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    patterns = [getattr(module, name, None) for name in ("LEAK", "NEVER")]
    if not all(isinstance(p, re.Pattern) for p in patterns):
        raise SystemExit(f"--leak-patterns {path} defines no compiled LEAK and NEVER")
    return patterns  # type: ignore[return-value]


def local_terms() -> list[str]:
    """User, host and full name of this machine (runtime only; never written to the repo)."""
    terms = {getpass.getuser(), socket.gethostname(), socket.gethostname().split(".")[0], Path.home().name}
    try:
        import pwd
        terms |= {part for part in re.split(r"[\s,]+", pwd.getpwnam(getpass.getuser()).pw_gecos) if part}
    except (ImportError, KeyError):
        pass
    return sorted(term for term in terms if len(term) >= 4)


class Sanitizer:
    def __init__(self, deny: list[str]) -> None:
        terms = sorted({t for t in deny if t}, key=lambda t: (-len(t), t))
        self.terms = re.compile("|".join(re.escape(t) for t in terms), re.IGNORECASE) if terms else None

    def private(self, text: str) -> bool:
        return bool(_PATHS.search(text) or (self.terms and self.terms.search(text)))

    def key(self, key: str) -> str:
        if not self.private(key):
            return key
        return f"<redacted:{hashlib.sha256(key.encode()).hexdigest()[:8]}>"

    def value(self, value: Any, depth: int = 0, field: str = "") -> tuple[Any, bool]:
        """(sanitized, trimmed) copy of one reply value."""
        if isinstance(value, str):
            if self.private(value) or (field.lower() in _PRIVATE_FIELDS and value):
                return REDACTED, False
            if len(value) > MAX_STRING:
                return value[:MAX_STRING] + "…", True
            return value, False
        if isinstance(value, dict):
            if depth >= gen.MAX_DEPTH:
                return {}, bool(value)
            out, trimmed = {}, False
            for key, child in value.items():
                out[self.key(key)], cut = self.value(child, depth + 1, key)
                trimmed |= cut
            return out, trimmed
        if isinstance(value, list):
            if depth >= gen.MAX_DEPTH:
                return [], bool(value)
            out_list, trimmed = [], len(value) > gen.MAX_ITEMS
            for child in value[:gen.MAX_ITEMS]:
                item, cut = self.value(child, depth + 1, field)
                out_list.append(item)
                trimmed |= cut
            return out_list, trimmed
        return value, False


def _jobs(obj: Any, actions: set[str], depth: int = 0) -> list[dict[str, Any]]:
    """Every succeeded job receipt in one document (outermost only; same walk as gen._receipts)."""
    if depth > 6:
        return []
    if isinstance(obj, dict):
        action = obj.get("action")
        if (isinstance(action, str) and action in actions and obj.get("status") == "succeeded"
                and isinstance(obj.get("result"), (dict, list))):
            return [obj]
        return [job for value in obj.values() for job in _jobs(value, actions, depth + 1)]
    if isinstance(obj, list):
        return [job for value in obj[:gen.MAX_ITEMS] for job in _jobs(value, actions, depth + 1)]
    return []


def _version(obj: Any, depth: int = 0) -> str | None:
    if isinstance(obj, dict) and depth <= 3:
        for key in _VERSION_KEYS:
            if isinstance(obj.get(key), str) and re.fullmatch(r"\d+\.\d+[\w.+-]*", obj[key]):
                return obj[key]
        for value in obj.values():
            found = _version(value, depth + 1)
            if found:
                return found
    return None


def _date(jobs: list[dict[str, Any]]) -> str | None:
    days = sorted(str(job[k])[:10] for job in jobs for k in ("completedUtc", "startedUtc")
                  if isinstance(job.get(k), str) and re.match(r"\d{4}-\d\d-\d\d", job[k]))
    return days[0] if days else None


def build(roots: list[tuple[str, Path]], actions: set[str], sanitizer: Sanitizer, skip: set[str],
          allow: Allowlist | set[str], guard: list[re.Pattern[str]]) -> dict[str, dict[str, Any]]:
    """relative fixture path -> fixture document (fixture projects only; guard hits dropped)."""
    out: dict[str, dict[str, Any]] = {}
    seen: set[str] = set()
    for label, root in roots:
        for path in gen._files(root):
            if skip & set(path.relative_to(root).parts[:-1]):
                continue
            try:
                if path.stat().st_size > gen.MAX_FILE_BYTES:
                    continue
                raw = path.read_bytes()
                obj = json.loads(raw.decode("utf-8-sig"))
            except (OSError, ValueError):
                continue
            digest = hashlib.sha256(raw).hexdigest()
            if digest in seen:
                continue
            seen.add(digest)
            per: dict[str, list[dict[str, Any]]] = {}
            for job in _jobs(obj, actions):
                if not fixture_project(job, allow):
                    continue
                per.setdefault(job["action"], []).append(job)
            for action, jobs in sorted(per.items()):
                replies, trimmed = [], False
                for job in jobs:
                    reply, cut = sanitizer.value(gen.code_reply(action, job))
                    replies.append(reply)
                    trimmed |= cut
                doc = {"header": {"action": action, "source_kind": label, "etch_version": _version(obj),
                                  "date": _date(jobs), "original_sha256": digest, "replies": len(replies),
                                  "trimmed": trimmed},
                       "replies": replies}
                if not any(pattern.search(dump(doc)) for pattern in guard):
                    out[f"{action}/{label}-{digest[:16]}.json"] = doc
    return out


def dump(doc: dict[str, Any]) -> str:
    """Compact canonical form (sorted keys, no spaces): the fixtures are read by tools, not people."""
    return json.dumps(doc, sort_keys=True, ensure_ascii=False, separators=(",", ":")) + "\n"


def write(docs: dict[str, dict[str, Any]], out_dir: Path, labels: set[str], prune: bool = False) -> None:
    for rel, doc in sorted(docs.items()):
        path = out_dir / rel
        write_if_changed(path, dump(doc), newline="\n")
    if not prune:
        return
    for stale in sorted(out_dir.glob("*/*.json")):
        rel = stale.relative_to(out_dir).as_posix()
        if rel not in docs and stale.name.split("-", 1)[0] in labels:
            stale.unlink()
    for folder in sorted(out_dir.glob("*")):
        if folder.is_dir() and not any(folder.iterdir()):
            folder.rmdir()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n", 1)[0])
    parser.add_argument("--logs", type=Path, default=os.environ.get("ETCH_GATE_LOGS"),
                        help="the live sweep log directory (default: $ETCH_GATE_LOGS); the only source")
    parser.add_argument("--leak-patterns", type=Path, required=True,
                        help="file outside the repo defining the leak scanner's LEAK / NEVER regexes")
    parser.add_argument("--deny", action="append", default=[], metavar="TERM",
                        help="extra private term to redact (repeatable; local user/host/full name always)")
    parser.add_argument("--skip", action="append", default=[], metavar="DIR", help="directory name to skip")
    parser.add_argument("--out", type=Path, default=OUT_DIR)
    parser.add_argument("--prune", action="store_true",
                        help="also remove fixtures of the imported label whose source is gone (refused on 0 fixtures)")
    args = parser.parse_args(argv)
    if not args.logs or not Path(args.logs).expanduser().is_dir():
        parser.error("--logs (or $ETCH_GATE_LOGS) must name the live sweep log directory")
    logs = Path(args.logs).expanduser().resolve()
    if ".cache" in logs.parts or logs.is_relative_to(ROOT):
        parser.error(f"--logs must be the sweep log directory, not a cache or the repo: {args.logs}")
    roots = [(LABEL, logs)]
    docs = build(roots, gen._actions(), Sanitizer(local_terms() + args.deny), set(args.skip),
                 allowlist(), load_guard(args.leak_patterns))
    if args.prune and not docs:
        print(f"action-replies: refusing --prune: {logs} yielded 0 fixtures; nothing was deleted "
              "(check --logs; IMPORT-PRUNE-EMPTY)", file=sys.stderr)
        return 2
    write(docs, args.out, {label for label, _ in roots}, prune=args.prune)
    print(f"action-replies: {len(docs)} fixtures, {len({d['header']['action'] for d in docs.values()})} actions, "
          f"{sum(d['header']['replies'] for d in docs.values())} replies -> {args.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

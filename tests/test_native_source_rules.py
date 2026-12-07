"""Lesson-carrying lint rules over the native C# plugin and host PowerShell sources.

Every rule lives in native/managed-plugin/native-source-rules.json and states the
AD26/native lesson it protects in ``reason``.  Rules are matched against a
normalized form of each source file so that reformatting never breaks them:

* comments are dropped;
* string and char literals are kept verbatim;
* whitespace in C# code is removed, except one space between two identifier characters;
  in PowerShell every whitespace run in code becomes one space (whitespace separates arguments).

So ``board . UpdateBoardOutline ( ) ;  // rebuild`` normalizes to
``board.UpdateBoardOutline();``.  Patterns are Python regexes over that text.  A pattern
that is a bare (dotted) identifier matches on identifier boundaries.

Kinds:
  forbid   no pattern may match in any selected file (or scope);
  require  every pattern must match in at least one selected file (or scope), or in
           every selected file when ``each_file`` is true;
  order    in every selected file (or scope) each pattern must occur, and the first
           occurrences must be strictly increasing.

``files``/``exclude`` are globs relative to native/managed-plugin/; a glob starting with
``windows/`` is relative to the tool's windows/ directory.  Each glob must select at
least one file.  ``scope`` narrows matching to the body of every member declaration with
that name.  ``symbol`` is the fully qualified API a forbid rule bans (feeds the Phase 1c
BannedSymbols.txt).
"""

from __future__ import annotations

import functools
import json
import re
from pathlib import Path

import pytest


ROOT = Path(__file__).parents[1]
PLUGIN = ROOT / "native/managed-plugin"
RULES_PATH = PLUGIN / "native-source-rules.json"
KINDS = {"forbid", "require", "order"}
FIELDS = {"id", "kind", "files", "exclude", "scope", "patterns", "each_file", "symbol", "reason", "source"}
IDENTIFIER = re.compile(r"[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*")
SYMBOL = re.compile(r"[A-Za-z_]\w*(?:\.[A-Za-z_]\w*(?:`\d+)?)+(?:\(.*\))?")
IDENT_CHAR = re.compile(r"\w")


# ---------------------------------------------------------------- lexing

def _cs_string_end(text: str, i: int, verbatim: bool, interpolated: bool) -> int:
    n = len(text)
    while i < n:
        ch = text[i]
        if interpolated and ch == "{":
            if text.startswith("{{", i):
                i += 2
                continue
            i = _cs_hole_end(text, i + 1)
            continue
        if interpolated and text.startswith("}}", i):
            i += 2
            continue
        if verbatim:
            if ch == '"':
                if text.startswith('""', i):
                    i += 2
                    continue
                return i + 1
        else:
            if ch == "\\":
                i += 2
                continue
            if ch == '"':
                return i + 1
        i += 1
    return n


def _cs_string_start(text: str, i: int) -> tuple[int, bool, bool] | None:
    for prefix, verbatim, interpolated in (('$@"', True, True), ('@$"', True, True), ('$"', False, True),
                                           ('@"', True, False), ('"', False, False)):
        if text.startswith(prefix, i):
            return len(prefix), verbatim, interpolated
    return None


def _cs_char_end(text: str, i: int) -> int:
    j = i + 1
    while j < len(text) and text[j] != "'":
        j += 2 if text[j] == "\\" else 1
    return j + 1


def _cs_hole_end(text: str, i: int) -> int:
    depth = 1
    while i < len(text):
        start = _cs_string_start(text, i)
        if start:
            size, verbatim, interpolated = start
            i = _cs_string_end(text, i + size, verbatim, interpolated)
            continue
        ch = text[i]
        if ch == "'":
            i = _cs_char_end(text, i)
            continue
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return i + 1
        i += 1
    return len(text)


def _cs_segments(text: str) -> list[tuple[str, str]]:
    segments: list[tuple[str, str]] = []
    i = start = 0
    n = len(text)
    while i < n:
        ch = text[i]
        end = None
        kind = ""
        if text.startswith("//", i):
            end = text.find("\n", i)
            end, kind = (n if end < 0 else end), "comment"
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            end, kind = (n if end < 0 else end + 2), "comment"
        elif ch == "'":
            end, kind = _cs_char_end(text, i), "string"
        elif ch in '"$@':
            literal = _cs_string_start(text, i)
            if literal:
                size, verbatim, interpolated = literal
                end, kind = _cs_string_end(text, i + size, verbatim, interpolated), "string"
        if end is None:
            i += 1
            continue
        if i > start:
            segments.append(("code", text[start:i]))
        segments.append((kind, text[i:end]))
        i = start = end
    if start < n:
        segments.append(("code", text[start:]))
    return segments


def _ps_segments(text: str) -> list[tuple[str, str]]:
    segments: list[tuple[str, str]] = []
    i = start = 0
    n = len(text)
    while i < n:
        ch = text[i]
        end = None
        kind = ""
        if text.startswith("<#", i):
            end = text.find("#>", i + 2)
            end, kind = (n if end < 0 else end + 2), "comment"
        elif ch == "#" and (i == 0 or text[i - 1] in " \t\r\n;({|"):
            end = text.find("\n", i)
            end, kind = (n if end < 0 else end), "comment"
        elif text.startswith('@"', i) or text.startswith("@'", i):
            close = "\n" + text[i + 1] + "@"
            end = text.find(close, i + 2)
            end, kind = (n if end < 0 else end + len(close)), "string"
        elif ch == "'":
            j = i + 1
            while j < n:
                if text[j] == "'":
                    if text.startswith("''", j):
                        j += 2
                        continue
                    break
                j += 1
            end, kind = j + 1, "string"
        elif ch == '"':
            j = i + 1
            while j < n:
                if text[j] == "`":
                    j += 2
                    continue
                if text[j] == '"':
                    if text.startswith('""', j):
                        j += 2
                        continue
                    break
                j += 1
            end, kind = j + 1, "string"
        if end is None:
            i += 1
            continue
        if i > start:
            segments.append(("code", text[start:i]))
        segments.append((kind, text[i:end]))
        i = start = end
    if start < n:
        segments.append(("code", text[start:]))
    return segments


def normalize(text: str, suffix: str = ".cs") -> tuple[str, str]:
    """Return (normalized source, same-length code view with literal contents masked)."""
    powershell = suffix.lower() in {".ps1", ".psm1"}
    segments = _ps_segments(text) if powershell else _cs_segments(text)
    pieces: list[tuple[bool, str]] = []
    for kind, chunk in segments:
        if kind == "string":
            pieces.append((True, chunk))
        else:
            chunk = " " if kind == "comment" else chunk
            if pieces and not pieces[-1][0]:
                pieces[-1] = (False, pieces[-1][1] + chunk)
            else:
                pieces.append((False, chunk))
    normalized: list[str] = []
    view: list[str] = []
    for index, (is_string, chunk) in enumerate(pieces):
        if is_string:
            normalized.append(chunk)
            view.append(chunk[0] + "\0" * (len(chunk) - 2) + chunk[-1] if len(chunk) > 1 else chunk)
            continue
        before = normalized[-1][-1:] if normalized and normalized[-1] else ""
        after = pieces[index + 1][1][:1] if index + 1 < len(pieces) else ""

        def squeeze(match: re.Match[str], chunk: str = chunk, before: str = before, after: str = after) -> str:
            left = chunk[match.start() - 1] if match.start() else before
            right = chunk[match.end()] if match.end() < len(chunk) else after
            if powershell:
                return " " if left and right else ""
            return " " if IDENT_CHAR.match(left or " ") and IDENT_CHAR.match(right or " ") else ""

        code = re.sub(r"\s+", squeeze, chunk)
        normalized.append(code)
        view.append(code)
    return "".join(normalized), "".join(view)


# ---------------------------------------------------------------- scopes

def _matching(view: str, i: int, opening: str, closing: str) -> int:
    depth = 0
    for j in range(i, len(view)):
        if view[j] == opening:
            depth += 1
        elif view[j] == closing:
            depth -= 1
            if depth == 0:
                return j
    raise ValueError(f"unbalanced {opening}{closing}")


def _expression_end(view: str, i: int) -> int:
    depth = 0
    for j in range(i, len(view)):
        if view[j] in "([{":
            depth += 1
        elif view[j] in ")]}":
            depth -= 1
        elif view[j] == ";" and depth == 0:
            return j
    return len(view) - 1


def member_bodies(normalized: str, view: str, name: str) -> list[str]:
    """Bodies (signature included) of every declaration of member ``name``."""
    bodies = []
    for match in re.finditer(r"(?<![\w.])" + re.escape(name) + r"(?:<[^()]*?>)?\(", view):
        if view[max(0, match.start() - 4):match.start()] == "new ":
            continue
        close = _matching(view, match.end() - 1, "(", ")")
        rest = close + 1
        where = re.match(r"where[^{;=]*", view[rest:])
        if where:
            rest += where.end()
        if view.startswith("{", rest):
            end = _matching(view, rest, "{", "}")
        elif view.startswith("=>", rest):
            end = _expression_end(view, rest)
        else:
            continue
        bodies.append(normalized[match.start():end + 1])
    return bodies


# ---------------------------------------------------------------- rules

def load_rules() -> list[dict]:
    return json.loads(RULES_PATH.read_text(encoding="utf-8"))["rules"]


def _as_list(value) -> list:
    return [] if value is None else [value] if isinstance(value, str) else list(value)


def _glob(pattern: str) -> list[Path]:
    base = ROOT if pattern.startswith("windows/") else PLUGIN
    return sorted(path for path in base.glob(pattern) if path.is_file() and not {"bin", "obj"} & set(path.parts))


def rule_files(rule: dict) -> list[Path]:
    selected: list[Path] = []
    for pattern in _as_list(rule["files"]):
        matches = _glob(pattern)
        assert matches, f"{rule['id']}: files glob {pattern!r} selects nothing (stale rule)"
        selected += [path for path in matches if path not in selected]
    excluded = {path for pattern in _as_list(rule.get("exclude")) for path in _glob(pattern)}
    selected = [path for path in selected if path not in excluded]
    assert selected, f"{rule['id']}: every selected file is excluded"
    return selected


def compile_pattern(pattern: str) -> re.Pattern[str]:
    if IDENTIFIER.fullmatch(pattern):
        return re.compile(r"(?<!\w)" + re.escape(pattern) + r"(?!\w)")
    return re.compile(pattern)


@functools.lru_cache(maxsize=None)
def normalized_file(path: Path) -> tuple[str, str]:
    return normalize(path.read_text(encoding="utf-8-sig"), path.suffix)


def rule_texts(rule: dict) -> list[tuple[str, str]]:
    texts = []
    for path in rule_files(rule):
        normalized, view = normalized_file(path)
        label = str(path.relative_to(ROOT))
        if rule.get("scope"):
            bodies = member_bodies(normalized, view, rule["scope"])
            assert bodies, f"{rule['id']}: {label} declares no member {rule['scope']!r} (stale rule)"
            texts.append((f"{label}::{rule['scope']}", "\n".join(bodies)))
        else:
            texts.append((label, normalized))
    return texts


def violations(rule: dict) -> list[str]:
    patterns = [(raw, compile_pattern(raw)) for raw in rule["patterns"]]
    texts = rule_texts(rule)
    found: list[str] = []
    if rule["kind"] == "forbid":
        for label, text in texts:
            for raw, pattern in patterns:
                hit = pattern.search(text)
                if hit:
                    found.append(f"{label}: forbidden {raw!r} matched {text[max(0, hit.start() - 60):hit.end() + 60]!r}")
    elif rule["kind"] == "require":
        groups = [[item] for item in texts] if rule.get("each_file") else [texts]
        for group in groups:
            for raw, pattern in patterns:
                if not any(pattern.search(text) for _, text in group):
                    found.append(f"{', '.join(label for label, _ in group)}: required {raw!r} not found")
    else:
        for label, text in texts:
            positions = []
            for raw, pattern in patterns:
                hit = pattern.search(text)
                if not hit:
                    found.append(f"{label}: ordered {raw!r} not found")
                    break
                positions.append((hit.start(), raw))
            else:
                for (first, a), (second, b) in zip(positions, positions[1:]):
                    if not first < second:
                        found.append(f"{label}: {a!r} must precede {b!r}")
    return found


RULES = load_rules()


def test_rules_file_is_well_formed():
    ids = [rule.get("id") for rule in RULES]
    assert len(ids) == len(set(ids)), "duplicate rule ids"
    for rule in RULES:
        rid = rule.get("id")
        assert isinstance(rid, str) and re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", rid), rid
        assert not set(rule) - FIELDS, (rid, set(rule) - FIELDS)
        assert rule.get("kind") in KINDS, rid
        assert _as_list(rule.get("files")), rid
        patterns = rule.get("patterns")
        assert isinstance(patterns, list) and patterns and all(isinstance(p, str) and p for p in patterns), rid
        if rule["kind"] == "order":
            assert len(patterns) >= 2, rid
        for pattern in patterns:
            compile_pattern(pattern)
        reason = rule.get("reason")
        assert isinstance(reason, str) and len(reason.split()) >= 8, f"{rid}: reason must state the lesson"
        for symbol in _as_list(rule.get("symbol")):
            assert rule["kind"] == "forbid" and SYMBOL.fullmatch(symbol), (rid, symbol)
        if rule["kind"] == "forbid" and any(IDENTIFIER.fullmatch(p) and "." in p for p in patterns):
            assert rule.get("symbol"), f"{rid}: a forbidden API call needs its fully qualified symbol"
        assert "each_file" not in rule or rule["kind"] == "require", rid


@pytest.mark.parametrize("rule", RULES, ids=[rule["id"] for rule in RULES])
def test_native_source_rule(rule):
    assert not violations(rule), f"{rule['id']}: {rule['reason']}\n" + "\n".join(violations(rule))


def test_normalization_survives_reformatting_and_ignores_comments():
    compact = 'x=Foo(a,"b  c");/*gone*/var y=@"q""//"+$"{z}";// Bar()\nif(c){Baz();}'
    spaced = 'x = Foo( a , "b  c" ) ;\n  var  y = @"q""//" + $"{z}" ;\nif ( c )\n{\n    Baz ( ) ;\n}\n'
    assert normalize(compact)[0] == normalize(spaced)[0] == 'x=Foo(a,"b  c");var y=@"q""//"+$"{z}";if(c){Baz();}'
    assert "Bar" not in normalize(compact)[0] and "gone" not in normalize(compact)[0]
    assert '"b  c"' in normalize(spaced)[0]
    normalized, view = normalize("static int Twice(int v)\n{\n    return v * 2; // {\n}\nint Other() => Twice(1);")
    assert member_bodies(normalized, view, "Twice") == ["Twice(int v){return v*2;}"]
    assert normalize("$a = 'x # y' # note\n<# block #>Get-Item  -Path $p", ".ps1")[0] == "$a = 'x # y' Get-Item -Path $p"


DISPATCH_FILES = ("src/Etch.Plugin/ManagedActions.cs",
                  "src/Etch.Plugin/MainThreadDispatcher.cs")
DISPATCH_ARM = re.compile(r'"([a-z0-9_]+(?:\.[a-z0-9_-]+)+)"=>')


def test_dispatch_tables_route_exactly_the_generated_action_manifest():
    dispatched = {name for relative in DISPATCH_FILES for name in DISPATCH_ARM.findall(normalized_file(PLUGIN / relative)[0])}
    manifest = {row["action"] for row in json.loads((ROOT / "generated/actions.json").read_text())["actions"]}
    assert dispatched == manifest, {"not_in_manifest": sorted(dispatched - manifest), "not_dispatched": sorted(manifest - dispatched)}


def test_banned_symbols_cite_existing_rules():
    """Every BannedApiAnalyzers entry (RS0030 on the host build) names the lesson rule it enforces."""
    root = Path(__file__).resolve().parents[1] / "native" / "managed-plugin"
    rule_ids = {rule["id"] for rule in json.loads((root / "native-source-rules.json").read_text(encoding="utf-8"))["rules"]}
    lines = [line for line in (root / "src" / "BannedSymbols.txt").read_text(encoding="utf-8").splitlines() if line.strip()]
    assert lines
    for line in lines:
        symbol, _, reason = line.partition(";")
        assert symbol[:2] in {"T:", "M:", "P:", "F:", "E:", "N:"}, line
        assert reason.split(":", 1)[0] in rule_ids, line


def test_only_the_two_sanctioned_launchers_may_start_a_process():
    """BannedSymbols forbids process launching; the owner-approved exceptions are exactly two: the dialog recovery
    helper (2026-12-04, fixed powershell.exe on the plugin's own shipped script) and the Git launcher (2026-12-07,
    git.exe only, fixed argument lists, no shell, non-interactive, push refused). Any other file is refused."""
    root = Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src"
    offenders = sorted(str(path.relative_to(root)) for path in root.rglob("*.cs")
                       if "#pragma warning disable RS0030" in path.read_text(encoding="utf-8", errors="replace"))
    assert offenders == ["Etch.Plugin/DialogRecovery.cs", "Etch.Plugin/GitProcess.cs"]
    for name in ("DialogRecovery.cs", "GitProcess.cs"):
        body = (root / "Etch.Plugin" / name).read_text(encoding="utf-8")
        assert body.count("#pragma warning disable RS0030") == 1 and body.count("#pragma warning restore RS0030") == 1, name
    rule = next(r for r in json.loads((root.parent / "native-source-rules.json").read_text(encoding="utf-8"))["rules"]
                if r["id"] == "plugin-never-starts-processes")
    assert rule["exclude"] == ["src/Etch.Plugin/DialogRecovery.cs", "src/Etch.Plugin/GitProcess.cs"]


def test_git_launcher_is_git_only_fixed_and_never_pushes():
    """The Git launcher starts one executable named git(.exe), refuses push before a process exists, keeps the
    non-interactive options and environment fixed, and builds no shell command line."""
    source = (Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "GitProcess.cs").read_text(encoding="utf-8")
    body = source[source.index("#pragma warning disable RS0030"):source.index("#pragma warning restore RS0030")]
    assert body.count("new ProcessStartInfo(") == 1 and body.count("Process.Start(") == 1
    assert "UseShellExecute = false" in body and "CreateNoWindow = true" in body and "ArgumentList.Add" in body
    assert ".Arguments =" not in source and "cmd.exe" not in source and "powershell" not in source.lower()
    run = source[source.index("internal static GitResult Run("):]
    assert run.index("Require(exe, args);") < run.index("#pragma warning disable RS0030")
    subcommands = source[source.index("Subcommands = new"):source.index("};", source.index("Subcommands = new"))]
    assert '"push"' not in subcommands and '"remote"' not in subcommands
    assert '"VCS_PUSH_REFUSED"' in source and '"VCS_PROCESS_REFUSED"' in source
    for fixed in ('"credential.interactive=never"', '["GIT_TERMINAL_PROMPT"] = "0"', '["GCM_INTERACTIVE"] = "never"',
                  '"ssh -o BatchMode=yes"'):
        assert fixed in source, fixed
    core = (Path(__file__).resolve().parents[1] / "native" / "managed-plugin" / "src" / "Etch.Plugin" / "VcsGitCore.cs").read_text(encoding="utf-8")
    assert "ProcessStartInfo" not in core and "GitProcess.Run(" in core
#!/usr/bin/env python3
from __future__ import annotations

"""Derive per-action parameter hints from the managed plugin's C# source.

The action catalogue (CapabilityCatalog.cs) carries name, family, maturity, mutating flag and
one description. Parameters live only in the handlers, so this module follows the dispatch
table in ManagedActions.cs into each handler and the helpers it passes ``parameters`` to, and
reads the field accessors there: ``JsonFields.Only`` (the accepted field list), typed getters
with their literal fallbacks (type, default), ``Required*`` / ``JsonFields.Require`` (required), simple
``is "a" or "b"`` checks (allowed values) and the ``ApiException`` codes thrown on that path.

``required`` means: read with a throw-if-missing at the handler's base level (or in a helper it always
calls) and not behind an early ``if (...) return ...;``. A field that is only required after such an
early return gets ``required_unless`` = the guard condition(s) instead, unless the returned branch's
helper requires it too. A field read with a throw at the first level of a base-level ``if (C) { ... }`` block gets
``required_if`` = C (several blocks: joined by `` || ``), when no open early return or earlier returning block
precedes that block; C is rewritten to the readable forms (``field is "a" or "b"``, ``field``) where the
source allows it (string-array ``Contains``, ``local == "x"`` on a lowercased local, ``TryGetProperty``, a Bool local as ``field is true``). Helpers at any followed depth count when every call on the way is unconditional; a
continuation line of a base-level statement (an initializer argument) is unconditional; a getter ``(JsonElement x,
string name)`` that hands ``name`` to a throwing read throws too. Checks inside other branches are not reported
as required. Limits: a line-based reading of C#, not a compiler; ``if`` blocks with braces around a
return, switch arms and loops are not followed as guards.

It is a static source reading, not a schema: results are hints, marked ``derived`` with the
handler they came from. ``etch describe`` prints them; an action whose fields cannot be read
statically says so instead of guessing.
"""

import json
import re
from pathlib import Path

DISPATCH = re.compile(r'^\s*"(?P<action>[a-z0-9_.-]+)"\s*=>\s*(?P<target>.+?),?\s*$', re.M)
CALL = re.compile(r'(?:(?P<cls>[A-Z]\w*)\.)?(?P<name>[A-Z]\w*)\s*\(')
METHOD = re.compile(
    r'(?:(?P<mod>internal|private|public|protected)\s+)?static\s+(?:async\s+)?(?P<ret>[\w<>\[\]?,.() ]+?)\s+(?P<name>[A-Z]\w*)\s*\((?P<sig>[^()]*(?:\([^()]*\)[^()]*)*)\)\s*(?:=>|\{|where)')
#: Methods (static or not) whose first parameter is a JsonObject: cores a handler hands a request object to.
OBJECT_METHOD = re.compile(
    r'(?:(?:internal|private|public|protected)\s+)?(?:static\s+)?[\w<>\[\]?,.]+\s+(?P<name>[A-Z]\w*)\s*\(\s*JsonObject\??\s+(?P<var>\w+)\b[^()]*\)\s*\{')
#: ``["key"] = Getter(parameters, "param")`` in a helper that builds the JsonObject a core reads.
OBJECT_KEY = re.compile(r'\["(?P<key>[a-z][a-z0-9_]*)"\]\s*=\s*(?:\w+\.)?[A-Z]\w*\(\s*(?P<var>\w+)\s*,\s*"(?P<param>[a-z][a-z0-9_]*)"')
CLASS = re.compile(r'\b(?:class|record|struct)\s+(?P<name>[A-Z]\w*)')
ERROR = re.compile(r'(?:ApiException|AnnotateRefusal)\(\s*(?P<status>\d{3}),\s*"(?P<code>[A-Z][A-Z0-9_]+)"')
GETTER = r'(?:JsonFields\.)?(?P<fn>[A-Z]\w*)\(\s*{var}\s*,\s*"(?P<field>[a-z][a-z0-9_]*)"(?=(?P<rest>[^;]*))'
LITERAL_DEFAULT = re.compile(r'^\s*,\s*(?P<value>-?\d+(?:\.\d+)?|true|false|"[^"]*"|[A-Z]\w*)\s*[,)]')
CONST = re.compile(r'\bconst\s+(?:int|long|double|bool|string)\s+(?P<name>[A-Z]\w*)\s*=\s*(?P<value>-?\d+(?:\.\d+)?|true|false|"[^"]*")\s*;')
STRING_SET = re.compile(r'\bstatic\s+readonly\s+[\w<>\[\],? ]+?\s+(?P<name>[A-Z]\w*)\s*=\s*'
                        r'(?:new\s*[\w<>\[\]]*\s*(?:\([^()]*\))?\s*)?[\[{](?P<items>\s*"[^"]*"(?:\s*,\s*"[^"]*")*\s*,?\s*)[\]}]\s*;')
EARLY_RETURN = re.compile(r'^(?P<indent>[ \t]*)if\s*\((?P<cond>.*)\)\s*return\b(?P<ret>[^;]*);', re.M)
# JsonFields helpers whose second argument is not "the one field read here" (Require lists fields,
# Only/UnknownFields take a context string): never read them as typed getters with a fallback.
NON_GETTERS = {"Only", "Require", "Missing", "UnknownFields"}
# Getters whose arguments after the field are bounds or an error code, not a fallback value.
NO_FALLBACK = {"Numbers"}
# An error code handed to a JsonFields reader (it throws 400 with that code).
READER_CODE = re.compile(r'JsonFields\.Numbers\([^;]*?"(?P<code>[A-Z][A-Z0-9_]+)"\s*\)')
ENUM = r'\b{var}\s+is\s+(?P<neg>not\s+)?\(?(?P<values>"[^"]*"(?:\s+or\s+"[^"]*")+)'

TYPE_BY_NAME = (("Strings", "string[]"), ("Array", "array"), ("Int", "integer"), ("Long", "integer"),
                ("Double", "number"), ("Number", "number"), ("Bool", "boolean"), ("Flag", "boolean"),
                ("Object", "object"), ("Hash", "string"), ("Path", "string"), ("String", "string"),
                ("Text", "string"), ("Name", "string"))


# C# return type of a field getter -> param type (generic: any getter whose return type says it).
_CS_SCALAR = {"string": "string", "int": "integer", "long": "integer", "short": "integer", "uint": "integer",
              "ulong": "integer", "double": "number", "float": "number", "decimal": "number", "bool": "boolean",
              "JsonArray": "array", "JsonObject": "object"}
_CS_LIST = re.compile(r'^(?:(?P<elem>\w+)\[\]|(?:I?ReadOnlyList|I?List|IEnumerable|IReadOnlyCollection|HashSet|ISet)<(?P<generic>\w+)\??>)$')
# What a TryGetProperty/GetProperty value is read as.
_ELEMENT_USE = (("GetString", "string"), ("GetInt32", "integer"), ("GetInt64", "integer"), ("TryGetInt32", "integer"),
                ("TryGetInt64", "integer"), ("GetDouble", "number"), ("TryGetDouble", "number"), ("GetBoolean", "boolean"),
                ("EnumerateArray", "array"), ("GetArrayLength", "array"), ("EnumerateObject", "object"),
                ("TryGetProperty", "object"), ("GetProperty", "object"))


def cs_type(ret: str) -> str | None:
    """Param type for a C# return type (``string?`` -> string, ``IReadOnlyList<string>`` -> string[]); None when it
    does not say (JsonElement, void, a record)."""
    ret = re.sub(r'\s+', '', ret or "").removesuffix("?")
    task = re.match(r'^(?:Task|ValueTask)<(.+)>$', ret)
    ret = task.group(1).removesuffix("?") if task else ret
    if ret in _CS_SCALAR:
        return _CS_SCALAR[ret]
    listed = _CS_LIST.match(ret)
    if listed:
        elem = listed.group("elem") or listed.group("generic")
        return "string[]" if elem == "string" else "array"
    return None


def _element_type(body: str, local: str, start: int) -> str | None:
    """How a JsonElement local is read within the next statements (``x.GetString()`` -> string)."""
    window = body[start:start + 600]
    for method, kind in _ELEMENT_USE:
        if re.search(rf'\b{re.escape(local)}\.{method}\(', window):
            return kind
    if re.search(rf'\b{re.escape(local)}\.ValueKind\s*(?:==|is)\s*(?:JsonValueKind\.)?(?:True|False)\b', window):
        return "boolean"
    kind = re.search(rf'\b{re.escape(local)}\.ValueKind\s*(?:==|!=|is|is not)\s*(?:JsonValueKind\.)?(Object|Array)\b', window)
    if kind:
        return kind.group(1).lower()
    return None


def _body(text: str, start: int) -> tuple[int, int]:
    """Span of the method body starting at ``start`` (block or expression body)."""
    brace = text.find("{", start)
    arrow = text.find("=>", start)
    if arrow != -1 and (brace == -1 or arrow < brace):
        end = text.find(";\n", arrow)
        return arrow, (end if end != -1 else len(text))
    depth = 0
    for index in range(brace, len(text)):
        char = text[index]
        if char == "{":
            depth += 1
        elif char == "}":
            depth -= 1
            if depth == 0:
                return brace, index + 1
    return brace, len(text)


class Source:
    def __init__(self, root: Path):
        self.methods: dict[tuple[str, str], list[tuple[str, str, str]]] = {}
        self.by_name: dict[str, list[tuple[str, str, str]]] = {}
        self.constants: dict[str, object] = {}
        self.string_sets: dict[str, list[str] | None] = {}  # static readonly string lists; None = name bound twice
        self.returns: dict[str, set[str | None]] = {}  # getter name -> param types of its overloads taking a JsonElement
        self.public: set[tuple[str, str, str]] = set()  # public methods: never followed for error codes
        self.owner_of: dict[tuple[str, str, str], set[str]] = {}
        self.object_methods: dict[str, list[tuple[str, str, str]]] = {}  # name -> (file, JsonObject param, body)
        self.throwing: set[str] = set()  # getters (JsonElement x, string name) that hand ``name`` to a throwing read
        self.kinds: dict[str, str] = {}  # getter -> param type its presence check demands (``x.ValueKind != Object``)
        self.suffixes: dict[str, str | None] = {}  # getter -> case-insensitive suffix its ``EndsWith`` check demands
        self.leading: dict[str, list[tuple[bool, str | None]]] = {}  # getters (..., JsonElement x, string name)
        passing: dict[str, list[bool]] = {}
        # Handlers may live in subfolders (e.g. OptionalRe/); build output is skipped.
        for path in sorted(root.rglob("*.cs")):
            if {"bin", "obj"} & set(path.relative_to(root).parts[:-1]):
                continue
            text = path.read_text(encoding="utf-8")
            # Nested records/classes make "the enclosing class" ambiguous for a regex reader, so a
            # method is registered under every type declared in its file.
            owners = {match.group("name") for match in CLASS.finditer(text)}
            for match in METHOD.finditer(text):
                start, end = _body(text, match.end() - 2)
                entry = (path.name, match.group("sig"), text[start:end])
                if match.group("mod") in ("public", "protected"):
                    self.public.add(entry)
                for owner in owners:
                    self.methods.setdefault((owner, match.group("name")), []).append(entry)
                self.by_name.setdefault(match.group("name"), []).append(entry)
                taker = re.fullmatch(r'\s*(?:this\s+)?JsonElement\??\s+(\w+)\s*,\s*string\s+(\w+)\s*', match.group("sig"))
                if taker:
                    passing.setdefault(match.group("name"), []).append(_hands_on(entry[2], taker.group(1), taker.group(2)))
                    kind = _demanded_kind(entry[2], taker.group(1), taker.group(2))
                    if kind and self.kinds.setdefault(match.group("name"), kind) != kind:
                        self.kinds[match.group("name")] = ""
                lead = re.fullmatch(r'\s*[^,]+(?:,[^,]+)*?,\s*JsonElement\??\s+(\w+)\s*,\s*string\s+(\w+)\s*', match.group("sig"))
                if lead:
                    self.leading.setdefault(match.group("name"), []).append(
                        (_hands_on(entry[2], lead.group(1), lead.group(2)), cs_type(match.group("ret"))))
                if taker or lead:
                    suffix = _demanded_suffix(entry[2])
                    if self.suffixes.setdefault(match.group("name"), suffix) != suffix:
                        self.suffixes[match.group("name")] = None
                if re.match(r'\s*(?:this\s+)?JsonElement\??\s', match.group("sig")):
                    self.returns.setdefault(match.group("name"), set()).add(cs_type(match.group("ret")))
            for match in OBJECT_METHOD.finditer(text):
                start, end = _body(text, match.end() - 1)
                self.object_methods.setdefault(match.group("name"), []).append((path.name, match.group("var"), text[start:end]))
            for found in STRING_SET.finditer(text):
                items = re.findall(r'"([^"]*)"', found.group("items"))
                known = self.string_sets.setdefault(found.group("name"), items)
                if known != items:
                    self.string_sets[found.group("name")] = None
            for const in CONST.finditer(text):
                self.constants.setdefault(const.group("name"), json.loads(const.group("value")))

        # a getter counts as throwing only when every (JsonElement, string) overload of that name throws
        self.throwing = {name for name, hands in passing.items() if all(hands) and not name.startswith("Require")}

    def resolve(self, cls: str | None, name: str, current: str) -> list[tuple[str, str, str]]:
        if cls:
            return self.methods.get((cls, name), [])
        return self.methods.get((current, name), []) or self.by_name.get(name, [])[:1]


def _hands_on(body: str, var: str, name: str) -> bool:
    """True when a getter body fails on a missing field: it hands its name argument to a ``Require*`` read or
    ends in ``: throw new ApiException(.., "..REQUIRED", ..)`` (ProjectOptionsActions.Path), or reads it with a
    coalescing throw ``Text(var, name) ?? throw`` (ProjectSnapshotActions.SnapshotPath, BATCH-FIX20 F26)."""
    return bool(re.search(rf'\bRequire\w*\(\s*{var}\s*,\s*{name}\s*\)', body)
                or re.search(rf'\b[A-Z]\w*\(\s*{var}\s*,\s*{name}\s*\)\s*\?\?\s*throw\b', body)
                or re.search(rf'TryGetProperty\(\s*{name}\b[^;]*:\s*throw\s+new\s+ApiException\(\s*\d{{3}}\s*,\s*"[A-Z_]*REQUIRED"', body)
                or _presence_throw(body, var, name) is not None)


def _presence_throw(body: str, var: str, name: str) -> "re.Match[str] | None":
    """``if (!var.TryGetProperty(name, out var t) [|| ...]) throw new ApiException(.., "..REQUIRED"`` on the getter's
    base level (alternatives only: an ``&&`` would let a missing field through)."""
    hit = re.search(rf'^[ \t]*if\s*\(\s*!\s*{var}\.TryGetProperty\(\s*{name}\s*,\s*out\s+(?:var|JsonElement)\s+(?P<out>\w+)\s*\)'
                    rf'(?P<rest>[^;]*?)\)\s*throw\s+new\s+ApiException\(\s*\d{{3}}\s*,\s*"[A-Z_]*REQUIRED"', body, re.M)
    return hit if hit and "&&" not in hit.group("rest") else None


_KINDS = {"Object": "object", "Array": "array", "String": "string", "Number": "number"}


def _demanded_kind(body: str, var: str, name: str) -> str | None:
    """The param type a presence check also demands: ``|| t.ValueKind != JsonValueKind.Object`` -> object."""
    hit = _presence_throw(body, var, name)
    kind = hit and re.fullmatch(rf'\s*\|\|\s*{hit.group("out")}\.ValueKind\s*!=\s*JsonValueKind\.(\w+)\s*', hit.group("rest"))
    return _KINDS.get(kind.group(1)) if kind else None


def _demanded_suffix(body: str) -> str | None:
    """``if (!x.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) throw new ApiException(400`` in a getter: the
    value must end in that suffix (any letter case)."""
    hits = set(re.findall(r'\bif\s*\(\s*!\s*\w+\.EndsWith\(\s*"([^"]+)"\s*,\s*StringComparison\.OrdinalIgnoreCase\s*\)\s*\)'
                          r'\s*throw\s+new\s+ApiException\(\s*400\b', body))
    return hits.pop() if len(hits) == 1 else None


def _base_indent(body: str) -> int:
    """Indentation of the body's first statement line (the unconditional level)."""
    for line in body.splitlines()[1:]:
        if line.strip() and not line.strip().startswith(("//", "{")):
            return len(line) - len(line.lstrip())
    return 0


def _unconditional(body: str, position: int) -> bool:
    """True when the statement at ``position`` sits at the body's base indentation (not inside an if/loop block),
    or is a continuation line of a base-level statement that is not a control statement and has no lambda,
    ``?``, ``&&`` or ``||`` before the read (``Call(new { a = Required(p, "a"), ... })``)."""
    start = body.rfind("\n", 0, position) + 1
    line = body[start:]
    base = _base_indent(body)
    if len(line) - len(line.lstrip()) <= base:
        return True
    while start > 0:
        start = body.rfind("\n", 0, start - 1) + 1
        line = body[start:body.find("\n", start)]
        if line.strip() not in ("", "{") and len(line) - len(line.lstrip()) <= base:   # a "{" opens an initializer
            break
    else:
        return False
    head = line.strip()
    segment = body[start:position]
    return (not re.match(r'(?:if|else|for|foreach|while|do|switch|try|catch|finally|using|lock|return|case)\b|[{}]', head)
            and not re.search(r';|=>|\?|&&|\|\|', segment))


#: Emptiness tests of a local (one conjunct of an either-of check).
_EMPTY = (r"(\w+)\.(?:Length|Count)\s*==\s*0", r"(\w+)\s+is\s+null", r"(\w+)\s*==\s*null",
          r"string\.IsNullOrWhiteSpace\((\w+)\)", r"string\.IsNullOrEmpty\((\w+)\)", r"!\s*(\w+)\.Any\(\)")
_EITHER = re.compile(r'\bif\s*\((?P<cond>[^()]*(?:\([^()]*\)[^()]*)*)\)\s*throw\s+new\s+\w+\(\s*400\b')


#: Emptiness tests that also count as one alternative (``||``) of a throwing check: ``x.Length is < 1 or > 16``.
_EMPTY_ALT = _EMPTY + (r"(\w+)\.(?:Length|Count)\s*(?:<\s*1|<=\s*0|is\s+0|is\s+<\s*1(?:\s+or\s+>\s*\d+)?)",)


def _top_split(text: str, operator: str) -> list[str]:
    """``text`` split at ``operator`` outside parentheses."""
    parts, depth, last, i = [], 0, 0, 0
    while i < len(text):
        depth += {"(": 1, ")": -1}.get(text[i], 0)
        if depth == 0 and text.startswith(operator, i):
            parts.append(text[last:i]); i += len(operator); last = i
            continue
        i += 1
    return [part.strip() for part in parts + [text[last:]]]


def _throw_400_checks(body: str):
    """(position, condition) of every ``if (<condition>) throw new X(400, ...)`` (balanced parentheses)."""
    for hit in re.finditer(r'\bif\s*\(', body):
        depth, end = 0, hit.end() - 1
        for end in range(hit.end() - 1, len(body)):
            depth += {"(": 1, ")": -1}.get(body[end], 0)
            if depth == 0:
                break
        if re.match(r'\s*throw\s+new\s+\w+\(\s*400\b', body[end + 1:]):
            yield hit.start(), body[hit.end():end]


_EMPTY_VALUE = re.compile(r'\[\]|null|default|Array\.Empty<[\w?]+>\(\)|new\s+\w+\??\[\s*0\s*\]|""|string\.Empty')


def _empty_fallback(before: str, local: str) -> bool:
    """True when the local's binding has no fallback (``a ? b : c``, ``a ?? c``) or only an empty one (``[]``,
    ``null``): a missing field then leaves the local empty. ``: KnownGenerators`` fills it instead."""
    rhs = re.search(rf'\bvar\s+{re.escape(local)}\s*=(?!=)(?P<rhs>[^;]*)', before).group("rhs")
    rhs = re.sub(r'\?\.', ".", re.sub(r'"[^"]*"', '""', rhs))
    fallbacks = [part.split(":")[-1] for part in _top_split(rhs, "??")[1:]]
    if re.search(r'\?(?!\?)', rhs.replace("??", "")):
        fallbacks.append(_top_split(rhs.replace("??", "\0\0"), ":")[-1])
    return all(_EMPTY_VALUE.fullmatch(re.sub(r'\.To(?:Array|List)\(\)$', "", fallback.strip())) for fallback in fallbacks)


def _empty_alternatives(body: str, var: str) -> list[tuple[str, int]]:
    """(field, position): a 400 check where one ``||`` alternative on its own is an emptiness test of a local bound
    from one param field (``if (components.Length is < 1 or > 16 || ...) throw``): a missing field fails the call."""
    found = []
    for position, condition in _throw_400_checks(body):
        for part in _top_split(condition, "||"):
            if len(_top_split(part, "&&")) > 1:
                continue
            local = next((match.group(1) for pattern in _EMPTY_ALT if (match := re.fullmatch(pattern, part))), None)
            field = _local_field(body[:position], local, [var]) if local else None
            if field and _empty_fallback(body[:position], local):
                found.append((field, position))
    return found


def _local_field(before: str, local: str, variables: list[str]) -> str | None:
    """The one param field the single ``var <local> = ...;`` binding before the check reads, else None."""
    var = "|".join(map(re.escape, variables))
    bound = list(re.finditer(rf'\bvar\s+{re.escape(local)}\s*=(?!=)(?P<rhs>[^;]*)', before))
    if len(bound) != 1:
        return None
    rhs = bound[0].group("rhs")
    found = set(re.findall(rf'\b(?:{var})\.(?:TryGetProperty|GetProperty)\(\s*"([a-z][a-z0-9_]*)"', rhs))
    found |= set(re.findall(rf'\b[\w.]+\(\s*(?:{var})\s*,\s*"([a-z][a-z0-9_]*)"', rhs))
    return found.pop() if len(found) == 1 else None


def _either_of(body: str, variables: list[str]) -> list[list[str]]:
    """Either-of groups: a base-level ``if (x.Length == 0 && y is null ...) throw new ...(400, ...)`` where every
    conjunct tests one local bound from one param field for emptiness. Each field of a group is required unless
    another one is given (pcb.diff_pairs.plan patterns/pairs)."""
    groups = []
    for hit in _EITHER.finditer(body):
        condition = hit.group("cond")
        parts = [part.strip() for part in condition.split("&&")]
        if len(parts) < 2 or "||" in condition or not _unconditional(body, hit.start()) or _guards(body, hit.start()):
            continue
        names: list[str] = []
        for part in parts:
            local = next((match.group(1) for pattern in _EMPTY if (match := re.fullmatch(pattern, part))), None)
            field = _local_field(body[:hit.start()], local, variables) if local else None
            if field is None:
                names = []
                break
            names.append(field)
        names = list(dict.fromkeys(names))
        if len(names) >= 2:
            groups.append(names)
    return groups


def _json_vars(signature: str) -> list[str]:
    return re.findall(r'JsonElement\??\s+(\w+)', signature)


Guard = tuple[str, str, str, tuple[str, ...]]  # (owner, condition, returned expression, json vars)


def _self_absence(condition: str, field: str) -> bool:
    """True when a guard condition returns early because ``field`` itself is absent or null."""
    return re.search(r'!\s*\w+\.TryGetProperty\("%s"' % re.escape(field), condition) is not None


def _guards(body: str, position: int) -> list[tuple[str, str]]:
    """Base-level ``if (...) return ...;`` statements before ``position``: code after them runs only
    when their condition is false."""
    base = _base_indent(body)
    return [(match.group("cond").strip(), match.group("ret")) for match in EARLY_RETURN.finditer(body, 0, position)
            if len(match.group("indent")) <= base]


def _passes(text: str, call: re.Match[str], variables: list[str] | tuple[str, ...]) -> bool:
    """True when the call's first argument list mentions one of the JsonElement variables."""
    args = text[call.end():call.end() + 200].split(")", 1)[0]
    return any(re.search(rf'\b{var}\b', args) for var in variables)


def _scope(source: Source, cls: str, name: str, limit: int = 4) -> list[tuple[tuple[str, str, str], int, str, list[Guard]]]:
    """The handler plus helpers it hands its JsonElement to (depth <= ``limit``), with the owner type and
    the early-return guards each one runs behind. The returned depth is the real depth for helpers called
    unconditionally and ``limit + 1`` for helpers reached through a conditional block, so callers can tell
    "always runs" from "runs on some branch"."""
    seen: list[tuple[str, str, str]] = []
    result: list[tuple[tuple[str, str, str], int, str, list[Guard]]] = []
    frontier = [(entry, cls, 0, True, []) for entry in source.resolve(cls, name, cls)[:1]]
    while frontier:
        (entry, owner, depth, always, guards) = frontier.pop(0)
        if entry in seen:
            continue
        seen.append(entry)
        result.append((entry, depth if always else limit + 1, owner, guards))
        if depth >= limit:
            continue
        variables = _json_vars(entry[1]) or ["parameters"]
        for call in CALL.finditer(entry[2]):
            if call.group("cls") == "JsonFields" or call.group("name") in {"ApiException", "Only"}:
                continue
            if not _passes(entry[2], call, variables):
                continue
            for target in source.resolve(call.group("cls"), call.group("name"), owner)[:1]:
                if _json_vars(target[1]):
                    here = [(owner, cond, ret, tuple(variables)) for cond, ret in _guards(entry[2], call.start())]
                    frontier.append((target, call.group("cls") or owner, depth + 1,
                                     always and _unconditional(entry[2], call.start()), guards + here))
    return result


def _reads(body: str, variables: list[str], throwing: "set[str] | frozenset[str]" = frozenset()) -> list[dict[str, object]]:
    """Field reads in one method body. ``throws`` = the read fails the call when the field is missing."""
    reads: list[dict[str, object]] = []
    for var in variables:
        for require in re.finditer(rf'JsonFields\.Require\(\s*{var}\s*((?:,\s*"[a-z0-9_]+"\s*)+)\)', body):
            for field in re.findall(r'"([a-z0-9_]+)"', require.group(1)):
                reads.append({"field": field, "pos": require.start(), "fn": "Require", "rest": "", "local": None, "throws": True})
        for getter in re.finditer(GETTER.format(var=var), body):
            field, fn, rest = getter.group("field"), getter.group("fn"), getter.group("rest")
            if fn in NON_GETTERS:
                continue
            no_fallback = re.match(r'\s*\)', rest) is not None
            throws = (fn.startswith("Require") or fn in {"Int", "Long"} and no_fallback or fn in throwing and no_fallback
                      or re.match(r'\s*\)(?:\?\.\w+\(\))*\s*\?\?\s*throw', rest) is not None      # x ?? throw, x?.M() ?? throw
                      or re.match(r'\s*\)\s*is\s*\{[^{};]*\}\s*(\w+)\s*\?\s*\1\s*:\s*throw', rest) is not None   # is {..} v ? v : throw
                      # if (string.IsNullOrWhiteSpace(Getter(p, "k"))) throw
                      or re.search(r'\bif\s*\(\s*string\.IsNullOr(?:WhiteSpace|Empty)\(\s*$', body[max(0, getter.start() - 60):getter.start()]) is not None
                      and re.match(r'\s*\)\s*\)\s*\)\s*throw\b', rest) is not None)
            local = re.search(rf'var\s+(\w+)\s*=\s*(?:\w+\.)?{re.escape(fn)}\(\s*{var}\s*,\s*"{field}"[^;()]*\);', body)
            if local and re.search(rf'\bif\s*\(\s*(?:string\.(?:IsNullOrWhiteSpace|IsNullOrEmpty)\(\s*{local.group(1)}\s*\)|{local.group(1)}\s+is\s+null'
                                   rf'|{local.group(1)}\.(?:Length|Count)\s*==\s*0)\s*\)\s*throw', body):
                throws = True
            reads.append({"field": field, "pos": getter.start(), "fn": fn, "rest": rest,
                          "local": local.group(1) if local else None, "throws": throws})
        for field, position in _empty_alternatives(body, var):
            reads.append({"field": field, "pos": position, "fn": "", "rest": "", "local": None, "throws": True})
        # Presence checks: ``if (!p.TryGetProperty("k", ...) ...) throw ..._REQUIRED`` and
        # ``p.TryGetProperty("k", ...) ... ? ... : throw ..._REQUIRED`` (the field's own statement only).
        for probe in re.finditer(rf'(?P<neg>if\s*\(\s*!\s*)?\b{var}\.TryGetProperty\(\s*"(?P<field>[a-z][a-z0-9_]*)"', body):
            statement = body[probe.start():body.find(";", probe.end()) + 1]
            required = (r'\)\s*throw\s+new\s+ApiException\(\s*\d{3}\s*,\s*"[A-Z_]*REQUIRED"' if probe.group("neg")
                        else rf':\s*throw\s+new\s+ApiException\(\s*\d{{3}}\s*,\s*"[A-Z_]*REQUIRED"\s*,\s*"{probe.group("field")}"')
            hit = re.search(required, statement)
            if hit and not (probe.group("neg") and "&&" in statement[:hit.start()]):   # !a && !b: either one is enough
                reads.append({"field": probe.group("field"), "pos": probe.start(), "fn": "TryGetProperty", "rest": "",
                              "local": None, "throws": True})
    return reads


def _element_fields(source: "Source", body: str, var: str, depth: int = 0) -> dict[str, dict[str, object]]:
    """Fields read from the JsonElement ``var`` in ``body`` (an object param handed to a validator): type, and required
    when the read fails on absence at the body's base level with no early return before it. An array field walked by
    ``foreach (var x in field.EnumerateArray())`` lists the fields read from ``x`` as its items (one level)."""
    fields: dict[str, dict[str, object]] = {}
    for read in _reads(body, [var], source.throwing):
        field, fn, position = str(read["field"]), str(read["fn"]), int(read["pos"])
        row = fields.setdefault(field, {})
        kind = _type(fn, source) if fn not in ("Require", "TryGetProperty") else None
        if kind and "type" not in row:
            row["type"] = kind
        if read["throws"] and _unconditional(body, position) and not _guards(body, position):
            row["required"] = True
    for probe in re.finditer(rf'\b{var}\.TryGetProperty\(\s*"([a-z][a-z0-9_]*)"\s*,\s*out\s+(?:var|JsonElement)\s+(\w+)', body):
        row = fields.setdefault(probe.group(1), {})
        kind = _element_type(body, probe.group(2), probe.start())
        if kind and "type" not in row:
            row["type"] = kind
        loop = re.search(rf'\bforeach\s*\(\s*var\s+(\w+)\s+in\s+{probe.group(2)}\.EnumerateArray\(\)\s*\)', body)
        if loop and depth == 0:
            start, end = _body(body, loop.end())
            items = _element_fields(source, body[start:end], loop.group(1), depth + 1)
            if items:
                row.setdefault("type", "array")
                row["items"] = {"type": "object", "properties": items}
    return dict(sorted(fields.items()))


def _handed_object(source: "Source", body: str, var: str, current: str) -> set[str]:
    """Params a core requires through a request object: ``x.Core(Helper(var), ...)`` where Helper builds a JsonObject
    ``["key"] = Getter(var, "param")`` and every ``Core(JsonObject request, ...)`` reads ``key`` with a throwing read at
    its base level (``Str(request, "key") ?? throw``)."""
    required: set[str] = set()
    for call in re.finditer(rf'\.(?P<core>[A-Z]\w*)\(\s*(?P<helper>[A-Z]\w*)\(\s*{var}\s*\)', body):
        cores = source.object_methods.get(call.group("core"), [])
        if not cores or not _unconditional(body, call.start()):
            continue
        keys = {key.group("key"): key.group("param") for entry in source.resolve(None, call.group("helper"), current)
                for key in OBJECT_KEY.finditer(entry[2])}
        required |= {keys[key] for key in _core_keys(source, call.group("core")) if key in keys}
    return required


#: How many core-to-core hand-ons of the request object ``_core_keys`` follows (``ApplyRefs`` -> ``PlanRefs``).
CORE_HOPS = 3


def _core_keys(source: "Source", name: str, hops: int = CORE_HOPS, seen: frozenset[str] = frozenset()) -> set[str]:
    """Keys every ``name(JsonObject request, ...)`` overload requires: its own throwing base-level reads plus, up to
    ``hops`` deep, the keys of each core it hands ``request`` on to unconditionally (``PlanRefs(request, gate)``).
    A core already on the path (cycle) adds nothing."""
    seen = seen | {name}
    found = []
    for _file, request, core in source.object_methods.get(name, []):
        keys = {str(read["field"]) for read in _reads(core, [request], source.throwing)
                if read["throws"] and _unconditional(core, int(read["pos"])) and not _guards(core, int(read["pos"]))}
        if hops > 0:
            for hop in re.finditer(rf'\b(?P<core>[A-Z]\w*)\(\s*{request}\s*[,)]', core):
                if (hop.group("core") in source.object_methods and hop.group("core") not in seen
                        and _unconditional(core, hop.start()) and not _guards(core, hop.start())):
                    keys |= _core_keys(source, hop.group("core"), hops - 1, seen)
        found.append(keys)
    return set.intersection(*found) if found else set()


def _blocks(body: str) -> list[tuple[str, int, int]]:
    """Base-level ``if (C) { ... }`` blocks (not ``else if``): (condition, block start, block end)."""
    base, blocks = _base_indent(body), []
    for head in re.finditer(r'^(?P<indent>[ \t]*)if\s*\(', body, re.M):
        if len(head.group("indent")) != base:
            continue
        depth, close = 0, -1
        for index in range(head.end() - 1, len(body)):
            depth += {"(": 1, ")": -1}.get(body[index], 0)
            if depth == 0:
                close = index
                break
        brace = re.match(r'\s*\{', body[close + 1:]) if close != -1 else None
        if brace:
            start, end = _body(body, close + brace.end())
            blocks.append((body[head.end():close].strip(), start, end))
    return blocks


def _returns(block: str) -> bool:
    """True when a block leaves the method on its own first level (``return`` or ``throw``)."""
    inner = _base_indent(block)
    return re.search(r'^[ \t]{%d}(?:return|throw)\b' % inner, block, re.M) is not None


def _readable(source: Source, body: str, var: str, condition: str) -> str:
    """Rewrite a block condition into the required_unless text forms where the source allows it."""
    if "||" in condition:
        return condition
    def field_of(local: str) -> tuple[str, bool] | None:
        bound = re.search(rf'\bvar\s+{local}\s*=\s*[^;]*?\(\s*{var}\s*,\s*"([a-z][a-z0-9_]*)"\s*\)(?P<tail>[^;]*);', body)
        return (bound.group(1), "ToLower" in bound.group("tail")) if bound else None
    parts = []
    for part in (piece.strip() for piece in condition.split("&&")):
        contains = re.fullmatch(r'(\w+)\.Contains\(\s*(\w+)\s*(?:,\s*StringComparer\.(\w+))?\s*\)', part)
        equals = re.fullmatch(r'(\w+)\s*==\s*("[^"]*")', part)
        flag = re.fullmatch(r'[a-z]\w*', part)
        probe = re.fullmatch(rf'{var}\.TryGetProperty\(\s*"([a-z][a-z0-9_]*)"\s*,\s*out\s+_\s*\)', part)
        if contains and source.string_sets.get(contains.group(1)) and (bound := field_of(contains.group(2))) \
                and (bound[1] or (contains.group(3) or "").endswith("IgnoreCase")):
            part = f'{bound[0]} is ' + " or ".join(f'"{item}"' for item in source.string_sets[contains.group(1)])
        elif equals and (bound := field_of(equals.group(1))) and bound[1]:
            part = f'{bound[0]} is {equals.group(2)}'
        elif probe:
            part = probe.group(1)
        elif flag:      # a C# local, never a field name: a Bool read reads as "field is true", anything else stays unread
            bound = re.search(rf'\bvar\s+{part}\s*=\s*(?:JsonFields\.)?Bool\(\s*{var}\s*,\s*"([a-z][a-z0-9_]*)"\s*(?:,\s*false\s*)?\)\s*;', body)
            part = f"{bound.group(1)} is true" if bound else f"{part} (local)"
        parts.append(part)
    return " && ".join(parts)


def _block_condition(source: Source, signature: str, body: str, variables: list[str], field: str, position: int,
                     inherited: list[Guard], owner: str) -> str | None:
    """The condition under which a throwing read inside a base-level ``if`` block makes ``field`` required, or
    None when the read is not on such a block's first level or an earlier exit may skip the block."""
    if any(field not in _branch_required(source, guard) for guard in inherited):
        return None
    for condition, start, end in _blocks(body):
        if not start < position < end:
            continue
        block = body[start:end]
        if not _unconditional(block, position - start) or _guards(block, position - start):
            return None
        if any(field not in _branch_required(source, (owner, cond, ret, tuple(variables)))
               for cond, ret in _guards(body, start)):
            return None
        for _, other_start, other_end in _blocks(body):
            other = body[other_start:other_end]
            if other_end <= start and _returns(other) and field not in _always_required(("", signature, other)):
                return None
        return _readable(source, body, variables[0], condition)
    return None


def _always_required(entry: tuple[str, str, str]) -> set[str]:
    """Fields one method body requires on its own base level, before any early return."""
    _, signature, body = entry
    return {str(read["field"]) for read in _reads(body, _json_vars(signature))
            if read["throws"] and _unconditional(body, int(read["pos"])) and not _guards(body, int(read["pos"]))}


class _Everything(frozenset):
    """A returned branch that always throws (e.g. a build-time stub) never succeeds without the field."""
    def __contains__(self, item: object) -> bool:
        return True


def _branch_required(source: Source, guard: Guard) -> set[str]:
    """Fields the helper(s) called in a guard's ``return`` expression always require."""
    owner, _, ret, variables = guard
    fields: set[str] = set()
    for call in CALL.finditer(ret):
        if call.group("cls") == "JsonFields" or not _passes(ret, call, variables):
            continue
        for target in source.resolve(call.group("cls"), call.group("name"), owner)[:1]:
            if re.fullmatch(r"\s*(?:=>\s*)?\{?\s*throw\b[^;]*;?\s*\}?\s*", target[2]):
                return _Everything()
            if _json_vars(target[1]):
                fields |= _always_required(target)
    return fields


def _type(fn: str, source: "Source | None" = None) -> str | None:
    """The getter's declared return type when every overload agrees, else the name heuristic."""
    declared = (source.returns.get(fn) if source is not None else None) or set()
    # a bool return is the param type only for a boolean reader (Bool/GetBool), not a predicate (Present, Matches)
    if len(declared) == 1 and None not in declared and (declared != {"boolean"} or re.search(r'Bool|Flag', fn)):
        return next(iter(declared))
    if source is not None and source.kinds.get(fn):
        return source.kinds[fn]
    for marker, kind in TYPE_BY_NAME:
        if marker in fn:
            return kind
    return None


#: Helpers whose codes always reach the caller (a project/document is resolved through them), attributed even
#: when they live in another class: ``Type.Method`` names.
#: ``QueryActions.PcbAttempt``: pcb.query's whole body, run once and again after a stale-board project reopen
#: (QFAULT3); it is handed request locals, not a rebuilt element, so the SerializeToElement rule does not reach it.
ERROR_HELPERS = ("WorkspaceActions.ResolveProject", "PcbEcoStateActions.RefuseBoardLevelAnnotation",
                 "QueryActions.PcbAttempt")
#: Shared precondition helpers (``Type.Method``, also in :data:`ERROR_HELPERS`): their codes always form a
#: "common errors" group named for the helper, referenced by every action that calls it, whatever the user count.
COMMON_HELPERS = ("DesignPcbStateActions.RequireWritablePcbDoc",)
ERROR_HELPERS += COMMON_HELPERS
#: An auto-followed helper called by more actions than this is a shared utility: its codes are listed once as a
#: "common errors" group, not per action.
SHARED_HELPER_ACTIONS = 5


def _helper_calls(source: Source, scope: list) -> tuple[list[tuple[str, tuple]], list[tuple[str, tuple]]]:
    """(followed, allow-listed) helpers one level below the handler scope: a bare ``Method(`` that is a non-public
    method of the caller's own class (same type or partial class) called with a request element rebuilt by
    ``JsonSerializer.SerializeToElement``, and ``Type.Method(`` / ``Method(`` named in :data:`ERROR_HELPERS` (also
    when called from a followed helper)."""
    seen = {entry for entry, *_ in scope}
    followed: list[tuple[str, tuple]] = []
    allowed: list[tuple[str, tuple]] = []

    def visit(body: str, owner: str, follow: bool) -> None:
        for call in CALL.finditer(body):
            cls, name = call.group("cls"), call.group("name")
            if cls == "JsonFields" or name in {"ApiException", "Only"}:
                continue
            listed = next((h for h in ERROR_HELPERS if h == f"{cls}.{name}" or (cls is None and h.endswith("." + name))), None)
            if listed:
                for target in source.methods.get(tuple(listed.split(".")), [])[:1]:
                    if target not in seen:
                        seen.add(target)
                        allowed.append((listed, target))
                continue
            # only a helper handed parameters rebuilt from the request (SerializeToElement): its checks are the
            # request's checks; other private helpers (validators, apply steps) are not listed per action
            if not follow or cls not in (None, owner) or "SerializeToElement(" not in body[call.end():call.end() + 120]:
                continue
            for target in source.methods.get((owner, name), [])[:1]:
                if target in seen or target in source.public or target[0] == "ManagedActions.cs":
                    continue
                seen.add(target)
                followed.append((f"{owner}.{name}", target))

    for entry, _depth, owner, _guards in scope:
        visit(entry[2], owner, True)
    for key, target in list(followed):
        visit(target[2], key.split(".")[0], False)       # allow-listed helpers one more level down
    for listed, target in _common_reach(source, scope):
        if target not in seen:
            seen.add(target)
            allowed.append((listed, target))
    return followed, allowed


#: How deep :func:`_common_reach` follows private helpers of the handler's own class.
COMMON_HOPS = 3


def _common_reach(source: Source, scope: list) -> list[tuple[str, tuple]]:
    """:data:`COMMON_HELPERS` called from a non-public method of the caller's own class that the handler scope
    reaches through bare ``Method(`` calls (depth <= :data:`COMMON_HOPS`, any arguments), e.g. a handler calling
    ``RequireClean`` or ``ApplyCore`` which calls the precondition. Static over-approximation: a conditional call
    still counts (the group text says the error applies only when the action writes)."""
    found: list[tuple[str, tuple]] = []
    visited: set[tuple] = set()
    frontier = [(entry[2], owner, 0) for entry, _depth, owner, _guards in scope]
    while frontier:
        body, owner, depth = frontier.pop(0)
        for call in CALL.finditer(body):
            cls, name = call.group("cls"), call.group("name")
            listed = next((h for h in COMMON_HELPERS if h == f"{cls}.{name}" or (cls is None and h.endswith("." + name))), None)
            if listed:
                for target in source.methods.get(tuple(listed.split(".")), [])[:1]:
                    if all(target != t for _l, t in found):
                        found.append((listed, target))
                continue
            if depth >= COMMON_HOPS or cls not in (None, owner):
                continue
            for target in source.methods.get((owner, name), [])[:1]:
                if target in visited or target in source.public or target[0] == "ManagedActions.cs":
                    continue
                visited.add(target)
                frontier.append((target[2], owner, depth + 1))
    return found


def _codes(body: str) -> dict[str, int]:
    return {error.group("code"): int(error.group("status")) for error in ERROR.finditer(body)}


#: Shared annotate transaction classes (plugin wrapper and ProviderData cores). Every method of them an action
#: calls is followed, transitively (each method once per action); a ``[ErrorStatus(N)] string code`` parameter takes the literal
#: passed at the action's call site; a code thrown in them that reaches no action fails generation.
FOLLOW_CLASSES = ("AnnotateTransaction", "AnnotateApply", "ReannotateCore", "SchematicAnnotationCore")
#: Followed codes that never reach a caller as the top-level error (they still count as reached): listed only when
#: the action throws them itself.
FOLLOW_WARNING_ONLY = {
    "DOCUMENT_CLOSE_FAILED": "AnnotateTransaction.Close: a warning (warnings[]) or nested in *_ROLLED_BACK / ROLLBACK_FAILED details",
}
#: (action, code) pairs a followed method can throw only for documents the action never opens.
FOLLOW_NOT_ON = {
    ("schematic.annotate.apply", "PCBDOC_OPEN_FAILED"): "AnnotateTransaction.Open's PcbDoc branch; the schematic apply opens SchDocs only",
}
#: ``new ApiException(422, cond ? "A_CODE" : "B_CODE", ...)``: both codes (read in the followed classes only).
TERNARY = re.compile(r'(?:ApiException|AnnotateRefusal)\(\s*(?P<status>\d{3}),[^;]*?\?\s*"(?P<a>[A-Z][A-Z0-9_]+)"\s*:\s*"(?P<b>[A-Z][A-Z0-9_]+)"')
ERROR_STATUS = re.compile(r'^\[ErrorStatus\((?P<status>\d{3})\)\]')


class GenerationError(ValueError):
    """The source has a code the manifest cannot attribute; generation (and ``--check``) fails."""


def _args(text: str, start: int, generics: bool = False) -> list[str]:
    """Top-level comma-separated arguments from ``start`` (just after ``(``) to the matching ``)``; with
    ``generics`` (a parameter list) ``<...>`` nests too."""
    args, depth, begin, index, quoted = [], 0, start, start, False
    while index < len(text):
        char = text[index]
        if quoted:
            if char == "\\":
                index += 1
            elif char == '"':
                quoted = False
        elif char == '"':
            quoted = True
        elif char in "([{" or (generics and char == "<"):
            depth += 1
        elif char in ")]}" or (generics and char == ">"):
            if depth == 0:
                args.append(text[begin:index].strip())
                return [arg for arg in args if arg]
            depth -= 1
        elif char == "," and depth == 0:
            args.append(text[begin:index].strip())
            begin = index + 1
        index += 1
    return [arg for arg in args if arg]


def _thrown(body: str) -> dict[str, int]:
    codes = _codes(body)
    for error in TERNARY.finditer(body):
        for code in (error.group("a"), error.group("b")):
            codes.setdefault(code, int(error.group("status")))
    return codes


class Follow:
    """Methods of :data:`FOLLOW_CLASSES` read from the plugin and, when present, its ProviderData sibling."""

    def __init__(self, *sources: Source):
        self.methods: dict[tuple[str, str], list[tuple[str, str, str]]] = {}
        for source in sources:
            for (cls, name), entries in source.methods.items():
                if cls in FOLLOW_CLASSES:
                    self.methods.setdefault((cls, name), []).extend(e for e in entries if e not in self.methods.get((cls, name), []))

    def thrown(self) -> dict[str, str]:
        """Every literal code thrown in the followed classes -> ``Class.Method``."""
        return {code: f"{cls}.{name}" for (cls, name), entries in sorted(self.methods.items())
                for entry in entries for code in _thrown(entry[2])}

    def codes(self, bodies: list[str]) -> tuple[dict[str, int], list[str]]:
        """Codes the action bodies reach through followed methods, and unresolved ErrorStatus arguments."""
        codes: dict[str, int] = {}
        problems: list[str] = []

        visited: set[tuple[str, str]] = set()

        def visit(body: str, owner: str | None) -> None:
            for call in CALL.finditer(body):
                cls = call.group("cls") or owner
                for entry in self.methods.get((cls, call.group("name")), []):
                    arguments = _args(body, call.end())
                    for index, parameter in enumerate(_args(entry[1] + ")", 0, generics=True)):
                        status = ERROR_STATUS.match(parameter)
                        if not status or index >= len(arguments):
                            continue
                        literal = re.fullmatch(r'"(?P<code>[A-Z][A-Z0-9_]+)"', arguments[index])
                        if literal:
                            codes.setdefault(literal.group("code"), int(status.group("status")))
                        elif owner is None:   # an action must name the code; followed methods pass theirs on
                            problems.append(f"{cls}.{call.group('name')}: ErrorStatus argument {arguments[index]!r} is not a literal code")
                key = (cls, call.group("name"))
                if key in self.methods and key not in visited:   # to a fixed point: every reachable followed method
                    visited.add(key)
                    for entry in self.methods[key]:
                        for code, value in _thrown(entry[2]).items():
                            codes.setdefault(code, value)
                        visit(entry[2], cls)

        for body in bodies:
            visit(body, None)
        return codes, problems


_SCOPE_LIMIT = 4  # _scope's default limit; a conditional helper reports limit + 1


def describe(source: Source, cls: str, method: str, follow: Follow | None = None) -> dict[str, object]:  # noqa: C901
    scope = _scope(source, cls, method)
    if not scope:
        return {"derived": "unresolved"}
    allowed: list[str] | None = None
    own_reads: list[str] = []   # fields the handler body itself reads through a JsonFields getter (depth 0)
    fields: dict[str, dict[str, object]] = {}
    errors: dict[str, int] = {}
    for (_, signature, body), depth, owner, inherited in scope:
        # Required flags from the handler, its direct helpers and deeper helpers reached through unconditional
        # calls only (_scope reports a helper behind a conditional block as limit + 1).
        strict = depth <= 1 or depth <= _SCOPE_LIMIT  # deeper: only when every hop is unconditional
        variables = _json_vars(signature) or ["parameters"]
        for var in variables:
            for only in re.finditer(rf'JsonFields\.Only\(\s*{var}\s*,\s*(?:\$?"[^"]*"|[^,]+)\s*((?:,\s*"[a-z0-9_]+"\s*)*)\)', body):
                names = re.findall(r'"([a-z0-9_]+)"', only.group(1))
                if allowed is None:
                    allowed = names
                    errors.setdefault("UNKNOWN_FIELD", 400)
            for probe in re.finditer(rf'\b{var}\.(?:TryGetProperty|GetProperty)\(\s*"([a-z][a-z0-9_]*)"(?=(?P<tail>[^;]{{0,120}}))', body):
                row = fields.setdefault(probe.group(1), {})
                tail = probe.group("tail")
                local = re.match(r'\s*,\s*out\s+(?:var|JsonElement)\s+(\w+)', tail)
                chained = re.match(r'\s*\)\s*\.(\w+)\(', tail)
                kind = (_element_type(body, local.group(1), probe.start()) if local
                        else dict(_ELEMENT_USE).get(chained.group(1)) if chained else None)
                if kind and "type" not in row:
                    row["type"] = kind
        if "JsonFields.Require(" in body:
            errors.setdefault("FIELD_REQUIRED", 400)
        for read in _reads(body, variables, source.throwing):
            field, fn, rest, position = str(read["field"]), str(read["fn"]), str(read["rest"]), int(read["pos"])
            if depth == 0 and body.startswith("JsonFields.", position) and field not in own_reads:
                own_reads.append(field)
            row = fields.setdefault(field, {})
            kind = _type(fn, source) if fn != "Require" else None
            if kind and "type" not in row:
                row["type"] = kind
            default = LITERAL_DEFAULT.match(rest) if fn not in NO_FALLBACK else None
            if default and "default" not in row:
                value = default.group("value")
                if value[0].isupper():
                    if value in source.constants:
                        row["default"] = source.constants[value]
                else:
                    row["default"] = json.loads(value)
            if read["local"]:
                enum = re.search(ENUM.format(var=read["local"]), body)
                if enum and "enum" not in row:
                    row["enum"] = re.findall(r'"([^"]*)"', enum.group("values"))
            if strict and read["throws"] and _unconditional(body, position):
                guards = inherited + [(owner, cond, ret, tuple(variables)) for cond, ret in _guards(body, position)]
                open_guards = [guard[1] for guard in guards if field not in _branch_required(source, guard)]
                if any(_self_absence(guard, field) for guard in open_guards):
                    # An early return on the field's own absence (`if (!p.TryGetProperty("k", ...)) return`)
                    # makes the field optional, not conditionally required (design.pcb.pull select).
                    pass
                elif open_guards:
                    if depth <= 1:   # deeper helpers: only plain requirements (their guards are rarely readable)
                        row.setdefault("required_unless", " || ".join(dict.fromkeys(open_guards)))
                else:
                    row["required"] = True
            elif strict and depth <= 1 and read["throws"]:
                condition = _block_condition(source, signature, body, variables, field, position, inherited, owner)
                if condition and field not in (part.strip() for part in condition.split("&&")):  # "if k given, k" says nothing
                    conditions = row.setdefault("required_if", [])
                    if condition not in conditions:
                        conditions.append(condition)
        for var in variables:   # Getter(config, p, "k"): getters taking leading arguments before (JsonElement, name)
            for call in re.finditer(rf'\b(?P<fn>[A-Z]\w*)\([^;()"]+?,\s*{var}\s*,\s*"(?P<field>[a-z][a-z0-9_]*)"\s*\)', body):
                overloads = source.leading.get(call.group("fn"))
                if not overloads:
                    continue
                row = fields.setdefault(call.group("field"), {})
                kinds = {kind for _, kind in overloads}
                if len(kinds) == 1 and None not in kinds:
                    row.setdefault("type", next(iter(kinds)))
                if (strict and all(throws for throws, _ in overloads) and _unconditional(body, call.start())
                        and not inherited and not _guards(body, call.start())):
                    row["required"] = True
        for read_fn, field in ((m.group("fn"), m.group("field")) for var in variables for m in re.finditer(
                rf'\b(?P<fn>[A-Z]\w*)\((?:[^;()"]+?,\s*)?{var}\s*,\s*"(?P<field>[a-z][a-z0-9_]*)"\s*\)', body)):
            if source.suffixes.get(read_fn) and field in fields:
                fields[field].setdefault("suffix", source.suffixes[read_fn])
        if strict and depth <= 1 and not inherited:
            for group in _either_of(body, variables):
                for field in group:
                    fields.setdefault(field, {}).setdefault(
                        "required_unless", " || ".join(name for name in group if name != field))
        if strict and depth <= 1:
            for var in variables:
                for field in _handed_object(source, body, var, owner):
                    fields.setdefault(field, {})["required"] = True
                for probe in re.finditer(rf'\b{var}\.TryGetProperty\(\s*"([a-z][a-z0-9_]*)"\s*,\s*out\s+(?:var|JsonElement)\s+(\w+)', body):
                    for call in re.finditer(rf'\b(?P<name>[A-Z]\w*)\(\s*{probe.group(2)}\s*\)', body):
                        for _file, signature, helper in source.resolve(None, call.group("name"), owner):
                            element = re.fullmatch(r'\s*JsonElement\s+(\w+)\s*', signature)
                            nested = _element_fields(source, helper, element.group(1)) if element else {}
                            if nested:
                                fields.setdefault(probe.group(1), {}).setdefault("properties", {}).update(nested)
        for error in ERROR.finditer(body):
            errors.setdefault(error.group("code"), int(error.group("status")))
        for error in READER_CODE.finditer(body):
            errors.setdefault(error.group("code"), 400)
        if "JsonFields.Missing(" in body or re.search(r'\bRequired\w*\(', body):
            errors.setdefault("FIELD_REQUIRED", 400)
    followed, listed_helpers = _helper_calls(source, scope)
    helpers = {}
    for key, target in followed:
        helpers[key] = _codes(target[2])
    for key, target in listed_helpers:
        helpers[key] = _codes(target[2])
    reached: dict[str, int] = {}
    problems: list[str] = []
    follow_added: list[str] = []
    if follow is not None:
        reached, problems = follow.codes([entry[2] for entry, *_ in scope] + [target[2] for _key, target in followed])
        follow_added = sorted(code for code in reached if code not in errors)
        for code, status in reached.items():
            errors.setdefault(code, status)
    for row in fields.values():
        if row.get("required"):
            row.pop("required_unless", None)
            row.pop("required_if", None)
        elif "required_if" in row:
            row["required_if"] = " || ".join(row["required_if"])
    if allowed is not None:
        # a dispatcher reads a branch-only field before its helpers' accepted list (library.apply fault_after on the
        # SchLib branch, CLOSEAUDIT6C): the handler's own reads are accepted too
        fields = {name: fields.get(name, {}) for name in allowed + [f for f in own_reads if f not in allowed]}
    result: dict[str, object] = {"derived": f"{scope[0][0][0]}:{method}", "params": fields,
                                 "errors": dict(sorted(errors.items())), "_helpers": helpers,
                                 "_followed": (sorted(reached), problems), "_follow_added": follow_added}
    if allowed is None:
        result["closed"] = False
    return result


def dispatch(managed_actions: Path) -> dict[str, tuple[str, str]]:
    text = managed_actions.read_text(encoding="utf-8")
    table: dict[str, tuple[str, str]] = {}
    for match in DISPATCH.finditer(text):
        target = match.group("target")
        if target.startswith("NoParams("):
            table[match.group("action")] = ("", "NoParams")
            continue
        call = CALL.search(target)
        if call:
            table[match.group("action")] = (call.group("cls") or "ManagedActions", call.group("name"))
    return table


#: Codes thrown from shared ProviderData code (not visible to the source reader), listed per action by hand.
_MINT_CODES = {"PRINCIPAL_TIER_NOT_ALLOWLISTED": 403, "APPROVAL_KEY_INVALID": 500}
_SEALED_APPLY_CODES = {"APPROVAL_DECISION_UNSEALED": 403, "APPROVAL_DECISION_MAC_INVALID": 403,
                       "APPROVAL_PRINCIPAL_MISMATCH": 403, "PRINCIPAL_TIER_NOT_ALLOWLISTED": 403,
                       "APPROVAL_REPLAYED": 409, "APPROVAL_KEY_INVALID": 500}
SHARED_CODE_ERRORS: dict[str, dict[str, int]] = {
    **{action: _MINT_CODES for action in ("plan.approve", "change_set.apply", "design.state.apply")},
    **{action: _SEALED_APPLY_CODES for action in (
        "design.annotation_swap.apply", "project.options.apply", "design.outjob.apply", "design.workspace.apply",
        "design.draftsman.apply", "pcb.eco_from_schematic", "project.convergence.apply", "library.state.apply",
        "design.pcb.apply",
        # N3: the variant ledger and the sheet-plan operator_approval no longer authorize on their own.
        "design.variant.apply", "design.variant.delete", "schematic.sheet_plan.apply",
        "system.script.apply")},
    # QFAULT4B: pcb.query refuses with ALTIUM_OPERATION_FAILED (PcbBoardLookup.NativeFailed via Fault) when a
    # stale-board recovery is skipped or fails; the scanner does not follow that helper.
    "pcb.query": {"ALTIUM_OPERATION_FAILED": 500},
}


# Plan handles: PlanHandles.cs wraps these actions in ManagedActions.Execute (outside the dispatch scan). A plan call
# defaults its plan file (and approval request) into the handle folder and returns plan_id; an apply or plan.review/
# approve/reject call with plan_id resolves every bound path and the plan hash from the handle.
PLAN_HANDLE_PLANS = {
    "design.pcb.plan": ("plan_path", "approval_request_path"), "design.outjob.plan": ("plan_path",),
    "design.draftsman.plan": ("plan_path",), "design.workspace.plan": ("plan_path",),
    "design.variant.plan": ("plan_path", "approval_request_path"), "library.state.plan": ("plan_path",),
    "design.state.plan": (),
}
PLAN_HANDLE_APPLIES = ("design.pcb.apply", "design.outjob.apply", "design.draftsman.apply", "design.workspace.apply",
                       "design.variant.apply", "library.state.apply", "design.state.apply")
PLAN_HANDLE_LIFECYCLE = ("plan.review", "plan.approve", "plan.reject")
# Params a plan_id call resolves from the handle (the rest keep their own required marks).
PLAN_HANDLE_BOUND = {"path", "project_path", "desired_bundle_path", "observed_bundle_path", "plan_path", "expected_plan_hash",
                     "approval_request_path", "migration_registry_fingerprint", "journal_path", "receipt_path",
                     "change_set", "desired_state_path", "review_path", "approval_path", "rejection_path"}
PLAN_HANDLE_ERRORS = {"PLAN_ID_INVALID": 400, "PLAN_ID_FAMILY_MISMATCH": 400, "PLAN_ID_NOT_FOUND": 404,
                      "PLAN_ID_PARAM_CONFLICT": 400, "PLAN_ID_PARAM_UNKNOWN": 400}


def _plan_handle_params(values: dict[str, dict]) -> None:
    def errors(value: dict, codes: dict[str, int]) -> None:
        if "errors" in value:
            value["errors"] = dict(sorted({**value["errors"], **codes}.items()))
    for action, defaulted in PLAN_HANDLE_PLANS.items():
        value = values.get(action)
        if value is None:
            continue
        params = value.setdefault("params", {})
        params["strict"] = {"type": "boolean", "default": False}
        for key in defaulted:
            if key in params:
                params[key].pop("required", None)
        errors(value, {"PLAN_ID_NOT_A_PLAN_PARAM": 400})
    for action in (*PLAN_HANDLE_APPLIES, *PLAN_HANDLE_LIFECYCLE):
        value = values.get(action)
        if value is None:
            continue
        params = value.setdefault("params", {})
        for key, spec in params.items():
            if key in PLAN_HANDLE_BOUND and spec.pop("required", None):
                spec["required_unless"] = "plan_id"
        params["plan_id"] = {"type": "string"}
        if action in PLAN_HANDLE_APPLIES:
            params["strict"] = {"type": "boolean", "default": False}
        extra = dict(PLAN_HANDLE_ERRORS)
        if action in PLAN_HANDLE_APPLIES:
            extra["PLAN_SCOPE_STALE"] = 409
        else:
            extra["PLAN_ID_NO_PLAN_FILE"] = 400
        errors(value, extra)


def dispatch_args(managed_actions: Path) -> dict[str, list[str]]:
    """Action -> the argument texts its dispatch line passes to the handler (``Sync(client, parameters, true)``)."""
    text = managed_actions.read_text(encoding="utf-8")
    table: dict[str, list[str]] = {}
    for match in DISPATCH.finditer(text):
        call = CALL.search(match.group("target"))
        if call:
            table[match.group("action")] = [arg.strip() for arg in _args(match.group("target"), call.end())]
    return table


def bind_literals(params: dict[str, dict[str, object]], signature: str, args: list[str]) -> None:
    """Resolve ``<p> (local)`` conjuncts of required_if where ``p`` is a bool handler parameter the dispatch binds to
    a literal: ``true`` drops the conjunct (an empty alternative makes the field required), ``false`` drops the
    alternative (none left: the field is optional)."""
    names = [re.split(r'\s+', piece.strip())[-1] for piece in signature.split(",") if piece.strip()]
    bound = {name: arg for name, arg, piece in zip(names, args, signature.split(","))
             if re.match(r'\s*bool\s', piece) and arg in ("true", "false")}
    if not bound:
        return
    for row in params.values():
        if not row.get("required_if"):
            continue
        alternatives, required = [], False
        for alternative in str(row["required_if"]).split(" || "):
            parts, dead = [], False
            for part in alternative.split(" && "):
                local = re.fullmatch(r'(\w+) \(local\)', part.strip())
                if local and local.group(1) in bound:
                    dead = dead or bound[local.group(1)] == "false"
                else:
                    parts.append(part.strip())
            if dead:
                continue
            if not parts:
                required = True
            alternatives.append(" && ".join(parts))
        row.pop("required_if")
        if required:
            row["required"] = True
        elif alternatives:
            row["required_if"] = " || ".join(alternatives)


def params_manifest(source_dir: Path, rows: list[dict[str, object]]) -> str:
    source = Source(source_dir)
    provider_dir = source_dir.parent / "Etch.ProviderData"
    follow = Follow(source, *([Source(provider_dir)] if provider_dir.is_dir() else []))
    table = dispatch(source_dir / "ManagedActions.cs")
    arguments = dispatch_args(source_dir / "ManagedActions.cs")
    lines = []
    values: dict[str, dict[str, object]] = {}
    for row in rows:
        action = str(row["action"])
        target = table.get(action)
        if target is None:
            value: dict[str, object] = {"derived": "no-dispatch"}
        elif target[1] == "NoParams":
            value = {"derived": "ManagedActions.cs:NoParams", "params": {}, "errors": {"UNKNOWN_FIELD": 400}}
        else:
            value = describe(source, *target, follow=follow)
            literal_args = arguments.get(action, [])
            overloads = [sig for _file, sig, _body in source.methods.get(target, [])
                         if len([p for p in sig.split(",") if p.strip()]) == len(literal_args)]
            if len(overloads) == 1 and "params" in value:
                bind_literals(value["params"], overloads[0], literal_args)
        values[action] = value
    reached: set[str] = set()
    problems: list[str] = []
    for action, value in values.items():
        codes, unresolved = value.pop("_followed", ((), []))
        reached.update(codes)
        for code in value.pop("_follow_added", []):   # reached, but never as this action's top-level error
            if code in FOLLOW_WARNING_ONLY or (action, code) in FOLLOW_NOT_ON:
                value["errors"].pop(code, None)
        problems += [f"{action}: {problem}" for problem in unresolved]
    problems += [f"{code} thrown in {where} reaches no action" for code, where in follow.thrown().items() if code not in reached]
    if problems:
        raise GenerationError("action-params: " + "; ".join(sorted(set(problems))))
    for action, codes in SHARED_CODE_ERRORS.items():
        if "errors" in values.get(action, {}):
            for code, status in codes.items():
                values[action]["errors"].setdefault(code, status)
    # Codes of followed helpers: per action, unless the helper is shared by many actions (then a common group).
    users: dict[str, int] = {}
    for value in values.values():
        for key in value.get("_helpers") or {}:
            users[key] = users.get(key, 0) + 1
    common: dict[str, dict[str, int]] = {}
    for value in values.values():
        helpers = value.pop("_helpers", None) or {}
        if "errors" not in value:
            continue
        shared = []
        for key, codes in sorted(helpers.items()):
            own = value["errors"]
            if users[key] > SHARED_HELPER_ACTIONS or key in COMMON_HELPERS:
                extra = {c: st for c, st in codes.items() if c not in own}
                if extra:
                    common[key] = dict(sorted(codes.items()))
                    shared.append(key)
            else:
                for code, status in codes.items():
                    own.setdefault(code, status)
        value["errors"] = dict(sorted(value["errors"].items()))
        if shared:
            value["common_errors"] = shared
    _plan_handle_params(values)
    # A field still without a type takes the one every other action reading the same field name agrees on
    # (helpers reached through other variables are not followed per action; field names are API-wide).
    seen: dict[str, set[str]] = {}
    for value in values.values():
        for field, spec in (value.get("params") or {}).items():
            if spec.get("type"):
                seen.setdefault(field, set()).add(str(spec["type"]))
    for action, value in values.items():
        for field, spec in (value.get("params") or {}).items():
            if not spec.get("type") and len(seen.get(field, ())) == 1:
                spec["type"] = next(iter(seen[field]))
        lines.append(f"  {json.dumps(action)}: {json.dumps(value, sort_keys=True, separators=(',', ':'))}")
    header = '{\n "schema": "org.etch.action-params",\n "version": "1.0.0",\n "note": "derived from handler source; hints, not a schema",\n'
    header += f' "common_errors": {json.dumps(dict(sorted(common.items())), sort_keys=True, separators=(",", ":"))},\n "actions": {{\n'
    return header + ",\n".join(lines) + "\n }\n}\n"

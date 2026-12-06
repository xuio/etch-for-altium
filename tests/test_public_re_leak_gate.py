"""Public leak gate for the reverse-engineering (RE) layer (owner D3/D3a 2026-12-04).

The etch tree (this directory, published as the public repository) carries no RE code: no
``[OptionalRe]`` members, no non-public reflection, no internal Altium types looked up by name, no
native structure offsets or undeclared exports, and no OPTIONAL-RE native-bindings entries. That code
lives in the monorepo's private overlay (tools/etch-re-overlay, outside this tree) and is compiled in
through the public seam ReOverlay.cs only when an ``etch-overlay.props`` is found above the tree.
Etch reflecting over its own assemblies is allowed on lines marked ``// etch-self-reflection``.
"""

from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
NATIVE = ROOT / "native"

# Constructs only reverse-engineered access needs (C#, PowerShell and C# snippets in scripts).
RE_CONSTRUCTS = re.compile(
    r"Marshal\.(Read|Write|Copy|PtrToStructure|StructureToPtr)"
    r"|NativeLibrary\."
    r"|GetDelegateForFunctionPointer"
    r"|BindingFlags\]?:{0,2}\.?NonPublic"
    r"|k__BackingField"
    r"|\[OptionalRe\("
    # Reflection by literal member/type name, with any BindingFlags (JsonElement.GetProperty("x") is not reflection): etch reaches SDK members through typed
    # interfaces; a literal name lookup is how internals were reached (e.g. view.UI / FitSheet).
    r"|GetType\(\)\??\.Get(Property|Method|Field|Event|Member|NestedType)s?\(\s*\""
    r"|typeof\([^)]*\)\.Get(Property|Method|Field|Event|Member|NestedType)\(\s*\""
    r"|\.Get(Property|Method|Field|Event|Member|NestedType)\(\s*\"[^\"]+\"\s*(,\s*(System\.Reflection\.)?BindingFlags|,\s*new\s*(Type)?\[|\)\??\.(GetValue|SetValue|Invoke)\()"
    r"|\.GetType\(\s*\"[^\"]+\""
    r"|Assembly\.(Load|LoadFrom|LoadFile)\("
    r"|DllImport\(\s*\"(?!(user32|gdi32|kernel32|dwmapi|shcore|ole32|oleaut32|shell32|advapi32|ntdll|comctl32|uxtheme)(\.dll)?\")"
)
# Non-public Altium types and members that RE code reached by name (reflection cannot be told apart from
# harmless reflection by pattern, so the names themselves are banned anywhere in the tree). Only names whose
# metadata is non-public (or native exports no managed member declares) are listed: public types and public
# members of shipped Altium assemblies (PainterFactory, GetMetafilePainter, PainterUtils, the SystemDesigner
# drawing-object adapters, DocumentViewInstance, ExternalDataSource) were lifted after a metadata review of
# 26.12.2.9; a public build may call them with typed code. The literal-name reflection construct above stays banned.
INTERNAL_NAMES = (
    "CSharpPlugin.", "AnnotationUtils", "CAMAPI_", "CAMDXP", "cachedMates", "EcoHelper",
    'Type.GetType("Altium.', "dataSerializationService", "AdaptedObject", "OPTIONAL-RE-AUDIT",
)
# GDI+ bitmap copies (Marshal.Copy to/from BitmapData.Scan0) are not native-internal access: only that one
# construct is waived on such a line; every other construct on it is still checked.
GDI_COPY = re.compile(r"Marshal\.Copy\(")
GDI_LINE = re.compile(r"LockBits|BitmapData|Scan0")
SELF_REFLECTION_NOTE = "// etch-self-reflection"
# Reviewed reflection on PUBLIC members of public types (BCL KeyValuePair, UIA LegacyIAccessible, SDK
# IClientHelper, public point X/Y, a public method-presence check); never on internal names.
PUBLIC_MEMBER_NOTE = "// public-member-reflection"
CODE_SUFFIXES = {".cs", ".csx", ".ps1", ".psm1"}
TEXT_SUFFIXES = CODE_SUFFIXES | {".csproj", ".targets", ".props", ".py", ".md", ".json", ".yaml", ".yml", ".txt", ".toml",
                                 ".cfg", ".ini", ".xml", ".svg", ".html", ".sh", ".bat", ".cmd", ".rst", ".csv", ""}
SKIP_PARTS = {"bin", "obj", "__pycache__", ".pytest_cache", ".git", "node_modules"}
GATE = Path(__file__).resolve()


def _tree() -> list[Path]:
    """Every text file of the public tree (docs, windows, tests, examples, fixtures), except this gate."""
    return [path for path in sorted(ROOT.rglob("*")) if path.is_file() and path.resolve() != GATE
            and path.suffix.lower() in TEXT_SUFFIXES and not SKIP_PARTS & set(path.relative_to(ROOT).parts)]


def re_construct_sites(paths) -> list[str]:
    sites = []
    for path in paths:
        if path.suffix.lower() not in CODE_SUFFIXES:
            continue
        for number, line in enumerate(path.read_text(encoding="utf-8-sig", errors="replace").splitlines(), 1):
            if SELF_REFLECTION_NOTE in line or PUBLIC_MEMBER_NOTE in line:
                continue
            code = line.split("//", 1)[0] if path.suffix.lower() != ".ps1" else line.split("#", 1)[0]
            if GDI_LINE.search(code):
                code = GDI_COPY.sub("", code)
            if RE_CONSTRUCTS.search(code):
                sites.append(f"{path}:{number}: {line.strip()[:120]}")
    return sites


def internal_name_sites(paths) -> list[str]:
    return [f"{path}:{number}: {name}"
            for path in paths
            for number, line in enumerate(path.read_text(encoding="utf-8-sig", errors="replace").splitlines(), 1)
            for name in INTERNAL_NAMES if name in line]


def test_public_tree_has_no_re_constructs() -> None:
    sites = re_construct_sites(_tree())
    assert not sites, "RE constructs belong in the private overlay:\n" + "\n".join(sites)


def test_public_tree_names_no_internal_altium_types() -> None:
    sites = internal_name_sites(_tree())
    assert not sites, "internal Altium names belong in the private overlay:\n" + "\n".join(sites)


# The former Draftsman canvas/fit-sheet code (now in the overlay): the gate must catch it if it returns.
_OLD_DRAFTSMAN = """
    private static IntPtr EditorHandle(IClient client)
    {
        var view = IClientHelper.GetCurrentView(client);
        var ui = view.GetType().GetProperty("UI", BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)?.GetValue(view);
        var handleValue = ui.GetType().GetProperty("CachedHandle", BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)?.GetValue(ui);
        return handleValue is IntPtr cached ? cached : IntPtr.Zero;
    }
    private static void FitDraftsman(IClient client)
    {
        var actions = ui.GetType().GetProperty("Actions")?.GetValue(ui);
        actions?.GetType().GetMethod("FitSheet")?.Invoke(actions, null);
    }
"""


def test_gate_catches_reinserted_draftsman_reflection(tmp_path) -> None:
    sample = tmp_path / "RenderActions.cs"
    sample.write_text(_OLD_DRAFTSMAN, encoding="utf-8")
    assert len(re_construct_sites([sample])) == 4
    gdi = tmp_path / "Gdi.cs"
    gdi.write_text("Marshal.Copy(data.Scan0, bytes, 0, n); var f = t.GetField(\"secret\", BindingFlags.NonPublic);\n", encoding="utf-8")
    assert len(re_construct_sites([gdi])) == 1   # the GDI copy is waived, the reflection on the same line is not
    native = tmp_path / "Cam.cs"
    native.write_text('[DllImport("CAMDXP.dll", EntryPoint = "X")] static extern int X();\n[DllImport("user32.dll")] static extern int Y();\n', encoding="utf-8")
    assert len(re_construct_sites([native])) == 1
    assert internal_name_sites([native])


def test_public_native_bindings_have_no_optional_re_entries() -> None:
    table = json.loads((ROOT / "config/native-bindings.json").read_text())
    entries = [name for build in table["builds"].values() for name, binding in build["operations"].items()
               if binding.get("classification") == "OPTIONAL-RE" or "OPTIONAL-RE" in json.dumps(binding.get("notes", ""))]
    assert not entries, entries


def test_overlay_is_reached_only_through_the_seam() -> None:
    seam = (NATIVE / "managed-plugin/src/Etch.Plugin/ReOverlay.cs").read_text()
    assert "static partial void Register(ref IReOverlay? overlay);" in seam
    assert '"OPTIONAL_RE_NOT_IN_BUILD"' in seam and "capability" in seam
    for path in _tree():
        if path.suffix.lower() not in {".cs", ".csproj", ".targets", ".props"}:
            continue
        text = path.read_text(encoding="utf-8-sig", errors="replace")
        assert "class EtchReOverlay" not in text and "etch-re-overlay\\src" not in text, path

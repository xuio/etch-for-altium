"""MBSYS plan: the advisory overlap check never fails the plan when the ModuleRects route throws (MACFIX item 2).

Etch.Plugin links Altium's assemblies, so no portable C# smoke can call TryModuleRects; this pins the plan source:
every ModuleRects route call goes through TryModuleRects, which catches and reports a "not checked" warning."""
import re
from pathlib import Path

SOURCE = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/MultiBoardSystemActions.cs"


def test_module_rects_route_failure_is_a_not_checked_warning() -> None:
    text = SOURCE.read_text(encoding="utf-8")
    warning = text.index("not checked for overlap")  # the plan's advisory check (apply's post-check may throw)
    at = text.rindex(".ModuleRects(", 0, warning)
    assert re.search(r"TryModuleRects\(\(\) => [\w.]+$", text[at - 60:at]), text[at - 120:at + 40]
    body = text[text.index("TryModuleRects(Func<object> read, out string? failure)"):]
    body = body[:body.index("\n    }\n")]
    assert "catch (Exception" in body and "return null;" in body and "failure =" in body
    assert "not checked for overlap" in text and "module-outline read failed" in text

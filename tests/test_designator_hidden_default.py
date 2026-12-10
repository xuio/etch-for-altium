"""H187: PCB component designators are hidden by default wherever etch creates or places PCB components.

Native behaviour is proven live on a par instance; these tests pin the wiring at every creation site, the
opt-in parameters, the hide/show route for existing components and that auto placement skips hidden ones.
The Altium-free rules (DesignatorVisibilityCore) run as PipeTests cases (test_etch_pipe.py).
"""
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
PLUGIN = SRC / "Etch.Plugin"


def _src(name: str) -> str:
    return (PLUGIN / name).read_text(encoding="utf-8")


def _between(text: str, start: str, end: str) -> str:
    return text[text.index(start):text.index(end, text.index(start))]


def _params(action: str) -> dict:
    return json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"][action]["params"]


def test_eco_hides_designators_of_new_components_before_the_save():
    apply = _between(_src("PcbEcoStateActions.cs"), "internal static object Apply(", "private static void RefuseBoardLevelAnnotation(")
    assert '"show_designators"' in apply
    snapshot = apply.index("PcbDesignatorVisibility.HideAdded(")
    assert apply.index("ExecuteSelected(") < snapshot < apply.index('target.DoSafeFileSave("")')
    assert "HideAdded(" in apply and "SetState_NameOn(" in _src("PcbDesignatorVisibility.cs")
    assert "show_designators" in _params("pcb.eco_from_schematic")


def test_snippet_placement_hides_designators_unless_asked():
    apply = _between(_src("SnippetActions.cs"), "internal static object PlaceApply(", "sealed record PlaceReq(")
    assert '"show_designators"' in apply
    assert apply.index("CopyPcb(") < apply.index("PcbDesignatorVisibility.Apply(") < apply.index('target.DoSafeFileSave("")')
    assert "show_designators" in _params("design.snippet.place.apply")


def test_design_pcb_overlay_designator_defaults_to_hidden():
    rooms = _src("RoomActions.cs")
    assert '"visible", true)' not in rooms                       # apply and plan compare share one default
    assert rooms.count("DesignatorVisibilityCore.OverlayDefault(name, showDesignators)") == 2


def test_silkscreen_hides_or_shows_existing_designators_and_reads_back():
    finish = _src("PcbBoardFinishActions.cs")
    plan = _between(finish, "internal static object SilkscreenPlan(", "internal static object SilkscreenApply(")
    apply = _between(finish, "internal static object SilkscreenApply(", "private static int[] TextCentre(")
    assert '"designator_visibility"' in plan and '"designator_visibility"' in apply
    assert "VisibilityRows(" in plan
    # visibility first, so the auto pass that follows already skips the newly hidden designators
    assert apply.index("PcbDesignatorVisibility.Apply(") < apply.index("if (request.Auto is not null)")
    assert apply.index("SaveReopen(") < apply.index("VisibilityRows(reopened")   # readback after reopen
    for action in ("pcb.silkscreen.plan", "pcb.silkscreen.apply"):
        assert "designator_visibility" in _params(action)


def test_auto_placement_skips_hidden_designators():
    finish = _src("PcbBoardFinishActions.cs")
    measure = _between(finish, "if (request.Auto is not null)", "auto = AutoPlace(context.Board, request, measured);")
    assert "!component.GetState_NameOn()" in measure
    auto = finish[finish.index("private static AutoResult AutoPlace("):]
    assert auto.count("GetState_NameOn()") >= 2                 # hidden ones are neither targets nor obstacles


def test_core_is_linked_where_the_plugin_files_are_compiled():
    for project in ("Etch.Worker/Etch.Worker.csproj", "../tools/PipeTests/PipeTests.csproj"):
        assert "DesignatorVisibilityCore.cs" in (SRC / project).read_text(encoding="utf-8")
    assert "PcbDesignatorVisibility.cs" in (SRC / "Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")

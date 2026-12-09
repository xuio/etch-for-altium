"""Post-apply untouched-resource guard (LIBEDGE7): the native PcbLib save rewrites every footprint, so a
converge must refuse when a footprint the plan did not touch reads back differently (live: a legacy-format
example library re-tessellated the extruded 3D bodies of 3 untouched footprints)."""
from __future__ import annotations

from providerdata_cli import run_json


def fp(name, *bodies, pads=1):
    primitives = [{"kind": "pad", "unique_id": f"pcb-p{i}", "name": str(i)} for i in range(pads)]
    primitives += [{"kind": "component-body", "unique_id": f"pcb-b{i}", "model_checksum": c} for i, c in enumerate(bodies)]
    return {"address": "pcblib.footprint." + name.lower(), "kind": "footprint", "name": name, "ownership": "managed",
            "spec": {"description": "", "primitives": primitives}}


BEFORE = [fp("CC1608", 1), fp("RUE160", 331424576), fp("PCB_SWITCH", 762497294, 2318837059), fp("NT")]


def guard(after, changes):
    return run_json("library-untouched-guard", [{"before": BEFORE, "after": after, "changes": changes}])[0]


def test_planned_changes_alone_pass():
    after = [fp("CC1608", 2), fp("RUE160", 331424576), fp("PCB_SWITCH", 762497294, 2318837059), fp("NT", 2)]
    changes = [{"action": "update", "address": "pcblib.footprint.cc1608"}, {"action": "update", "address": "pcblib.footprint.nt"}]
    assert guard(after, changes) == []


def test_collateral_body_change_is_reported_per_footprint():
    after = [fp("CC1608", 2), fp("RUE160", 88680735), fp("PCB_SWITCH", 2318837059, 172391999), fp("NT")]
    rows = guard(after, [{"action": "update", "address": "pcblib.footprint.cc1608"}])
    assert [(r["name"], r["change"], r["differing_kinds"]) for r in rows] == [
        ("PCB_SWITCH", "changed", ["component-body"]), ("RUE160", "changed", ["component-body"])]
    assert all(r["before_hash"].startswith("sha256:") and r["before_hash"] != r["after_hash"] for r in rows)


def test_vanished_and_appeared_untouched_resources_are_reported():
    after = [fp("CC1608", 1), fp("RUE160", 331424576), fp("NT"), fp("GHOST")]
    rows = guard(after, [])
    assert [(r["name"], r["change"]) for r in rows] == [("GHOST", "appeared"), ("PCB_SWITCH", "vanished")]


def test_move_and_delete_addresses_count_as_touched():
    after = [fp("CC1608", 1), fp("RUE160", 331424576), fp("NT2")]
    changes = [{"action": "move", "address": "pcblib.footprint.nt2", "from_address": "pcblib.footprint.nt"},
               {"action": "delete", "address": "pcblib.footprint.pcb_switch"}]
    assert guard(after, changes) == []


def test_hydrated_body_raw_hash_follows_the_imported_file():
    # Live LIBEDGE7 (job bb2d06b8): the apply's own observation re-exported the asset under the same semantic
    # name with a different writer counter, and the pulled raw hash then failed MODEL_HASH_MISMATCH.
    from pathlib import Path
    text = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/LibraryStateActions.cs").read_text(encoding="utf-8")
    hydrate = text[text.index("private static void HydrateExecutionAssets("):text.index("private static JsonObject Receipt(")]
    assert hydrate.index("StepSemanticIdentity.Matches(resolved") < hydrate.index('body["model_asset_sha256"] = HashFile(resolved);')

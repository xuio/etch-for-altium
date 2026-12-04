from __future__ import annotations

from copy import deepcopy
import unittest

from etch_for_altium.desired_state import (DESIRED_SCHEMA, STATE_SCHEMA, VERSION,
    apply_plan, canonical_graph, plan, state_from_observed, validate_graph)


def graph(resources, kind="schdoc"):
    return canonical_graph({"schema": DESIRED_SCHEMA, "version": VERSION,
                            "document_kind": kind, "resources": resources})


def resource(address, value, *, ownership="managed", prevent_destroy=True, ignore=()):
    return {"address": address, "type": "text", "properties": {"value": value},
            "ownership": {"mode": ownership},
            "lifecycle": {"prevent_destroy": prevent_destroy,
                          "ignore_changes": list(ignore)}}


class DesiredStateTests(unittest.TestCase):
    def test_three_way_plan_detects_create_update_delete_and_conflict(self):
        old = graph([resource("text.a", "old"), resource("text.b", "remove", prevent_destroy=False),
                     resource("text.c", "base")])
        old["schema"] = STATE_SCHEMA; old = canonical_graph(old)
        desired = graph([resource("text.a", "new"), resource("text.c", "desired"),
                         resource("text.d", "create")])
        observed = graph([resource("text.a", "old"), resource("text.b", "remove", prevent_destroy=False),
                          resource("text.c", "native")])
        result = plan(desired, observed, old, capabilities={"text": {"read", "create", "update", "delete"}})
        actions = {item["address"]: item["action"] for item in result["operations"]}
        self.assertEqual(actions, {"text.a": "update", "text.b": "delete",
                                   "text.c": "conflict", "text.d": "create"})

    def test_unmanaged_native_objects_are_preserved_and_destroy_defaults_blocked(self):
        old = state_from_observed(graph([resource("text.a", "x")]), ownership="managed")
        desired = graph([]); observed = graph([resource("text.a", "x"), resource("text.manual", "keep")])
        result = plan(desired, observed, old, capabilities={"text": {"read", "delete"}})
        actions = {item["address"]: item["action"] for item in result["operations"]}
        self.assertEqual(actions["text.a"], "blocked")
        self.assertEqual(actions["text.manual"], "preserve")

    def test_adoption_overrides_observation_ownership(self):
        observed = graph([resource("text.a", "x", ownership="observe")])
        state = state_from_observed(observed, ownership="imported")
        self.assertEqual(state["resources"][0]["ownership"]["mode"], "imported")

    def test_capability_and_stale_hashes_fail_closed(self):
        desired = graph([resource("text.a", "new")]); observed = graph([])
        result = plan(desired, observed, capabilities={"text": {"read"}})
        self.assertEqual(result["operations"][0]["action"], "blocked")
        with self.assertRaisesRegex(ValueError, "blocked"):
            apply_plan(result, desired, observed, lambda *_: {})
        tampered = deepcopy(result); tampered["counts"]["blocked"] = 0
        with self.assertRaisesRegex(ValueError, "content hash"):
            apply_plan(tampered, desired, observed, lambda *_: {})

    def test_ignore_changes_prevents_churn(self):
        desired = graph([resource("text.a", "wanted", ignore=("value",))])
        observed = graph([resource("text.a", "manual", ignore=("value",))])
        result = plan(desired, observed, capabilities={"text": {"read", "update"}})
        self.assertEqual(result["operations"][0]["action"], "no-op")
        self.assertTrue(validate_graph(desired)["valid"])

    def test_converged_plan_applies_without_native_mutation(self):
        desired = graph([resource("text.a", "same")]); observed = deepcopy(desired)
        result = plan(desired, observed, capabilities={"text": {"read"}})
        calls = []
        receipt = apply_plan(result, desired, observed, lambda *args: calls.append(args))
        self.assertEqual(receipt["status"], "applied")
        self.assertEqual(calls, [])

    def test_dependencies_order_operations_and_property_diff_is_explicit(self):
        parent = resource("text.parent", "p")
        child = resource("text.child", "new"); child["depends_on"] = ["text.parent"]
        desired = graph([child, parent])
        old_child = deepcopy(child); old_child["properties"]["value"] = "old"
        observed = graph([parent, old_child])
        result = plan(desired, observed, capabilities={"text": {"read", "update"}})
        self.assertEqual([item["address"] for item in result["operations"]],
                         ["text.parent", "text.child"])
        self.assertEqual(result["operations"][1]["changes"],
                         [{"path": "properties.value", "before": "old", "after": "new"}])

    def test_dependency_cycle_is_invalid(self):
        a = resource("text.a", "a"); b = resource("text.b", "b")
        a["depends_on"] = ["text.b"]; b["depends_on"] = ["text.a"]
        result = validate_graph(graph([a, b]))
        self.assertFalse(result["valid"])
        self.assertIn("dependency-cycle", {item["code"] for item in result["errors"]})

    def test_incomplete_native_observation_blocks_apply_even_when_geometry_converges(self):
        desired = graph([resource("text.a", "same")]); observed = deepcopy(desired)
        observed["blockers"] = [{"code": "native-property-unavailable"}]
        observed = canonical_graph(observed)
        result = plan(desired, observed, capabilities={"text": {"read"}})
        self.assertEqual(result["blockers"][0]["source"], "observed")
        with self.assertRaisesRegex(ValueError, "blocked"):
            apply_plan(result, desired, observed, lambda *_: {})


if __name__ == "__main__": unittest.main()

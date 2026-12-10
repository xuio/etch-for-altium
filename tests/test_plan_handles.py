"""Plan handles (plan_id) of the IR plan/apply triads: PlanHandleCore through the ProviderData CLI, plus source checks of
the plugin wiring (PlanHandles.cs runs inside ManagedActions.Execute; a live proof needs an Altium instance)."""
from __future__ import annotations

import json
import os
import re
import subprocess
import tempfile
import unittest
from pathlib import Path

from providerdata_cli import ensure_cli

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"


def run(spec: dict) -> object:
    with tempfile.TemporaryDirectory() as scratch:
        path = Path(scratch) / "spec.json"
        path.write_text(json.dumps(spec), encoding="utf-8")
        out = subprocess.check_output(["dotnet", str(ensure_cli()), "plan-handle", "--spec", str(path)], text=True)
    return json.loads(out)


PLAN = {
    "content_hash": "sha256:" + "a" * 64,
    "operations": [
        {"address": "pcb/rule/Clearance", "action": "update", "after_hash": "sha256:1"},
        {"address": "pcb/class/PWR", "action": "create", "after_hash": "sha256:2"},
        {"address": "pcb/rule/Width", "action": "delete", "after_hash": None},
    ],
    "blockers": [{"address": "pcb/room/R1", "action": "blocked"}],
}
DESIRED = {"rules": [{"address": "pcb/rule/Clearance", "spec": {"gap": 2}}, {"address": "pcb/rule/Keep", "spec": {}}],
           "classes": [{"address": "pcb/class/PWR", "spec": {}}]}
OBSERVED = {"rules": [{"address": "pcb/rule/Clearance", "spec": {"gap": 1}}, {"address": "pcb/rule/Keep", "spec": {}},
                      {"address": "pcb/rule/Width", "spec": {"w": 1}}],
            "rooms": [{"address": "pcb/room/R1", "spec": {}}],
            "other": [{"address": "pcb/component/U9", "spec": {"x": 1}}]}


def scope(observed: dict, plan: dict = PLAN) -> dict:
    return run({"op": "scope", "plan": plan, "desired": DESIRED, "observed": observed})


class PlanHandleCoreTests(unittest.TestCase):
    def test_families_match_catalogue(self):
        params = json.loads((ROOT / "generated/action-params.json").read_text(encoding="utf-8"))["actions"]
        for family in run({"op": "families"}):
            self.assertIn(family["plan"], params)
            accepted = set(params[family["apply"]]["params"]) - {"plan_id", "strict"}
            self.assertEqual(set(family["apply_keys"]), accepted, family["apply"])
            self.assertIn("plan_id", params[family["apply"]]["params"])
            self.assertIn("strict", params[family["plan"]]["params"])
            if family["pull"]:
                self.assertIn(family["pull"], params)

    def test_client_family_map_matches_the_core(self):
        from etch_for_altium import managed_bridge as mb
        core = {family["prefix"]: family["apply"] for family in run({"op": "families"})}
        self.assertEqual(mb.PLAN_ID_FAMILIES, core)
        for prefix, apply in core.items():
            self.assertEqual(mb.plan_id_apply_action(f"pl-{prefix}-20261209T061500-0a1b2c3d"), apply)
        for bad in ("pl-nope-20261209T061500-0a1b2c3d", "pl-pcb-20261209-0a1b2c3d", "", "C:/plan.json"):
            with self.assertRaises(ValueError):
                mb.plan_id_apply_action(bad)

    def test_id_round_trip_and_refusals(self):
        plan_id = run({"op": "id", "plan_action": "design.pcb.plan", "utc": "2026-12-09T06:15:00Z", "random_hex": "0a1b2c3d"})["plan_id"]
        self.assertEqual(plan_id, "pl-pcb-20261209T061500-0a1b2c3d")
        self.assertEqual(run({"op": "family_of", "plan_id": plan_id}), {"apply": "design.pcb.apply"})
        for bad in ("../pl-pcb-20261209T061500-0a1b2c3d", "pl-nope-20261209T061500-0a1b2c3d", "pl-pcb-x", ""):
            self.assertEqual(run({"op": "family_of", "plan_id": bad})["error"], "PLAN_ID_INVALID", bad)

    def test_summary_counts(self):
        summary = run({"op": "summary", "plan": PLAN})
        self.assertEqual(summary["operations"], 3)
        self.assertEqual(summary["ops"], {"create": 1, "delete": 1, "update": 1})
        self.assertEqual(summary["by_type"], {"class": 1, "rule": 2})
        self.assertEqual(summary["blockers"], 1)
        self.assertEqual(summary["plan_hash"], PLAN["content_hash"])

    def test_scope_covers_reads_and_writes_only(self):
        base = scope(OBSERVED)
        self.assertEqual(base["addresses"], ["pcb/class/PWR", "pcb/room/R1", "pcb/rule/Clearance", "pcb/rule/Keep", "pcb/rule/Width"])
        unrelated = json.loads(json.dumps(OBSERVED))
        unrelated["other"][0]["spec"]["x"] = 5          # not read, not written: same scope hash
        self.assertEqual(scope(unrelated)["scope_hash"], base["scope_hash"])
        for mutate in (lambda o: o["rules"][1]["spec"].update(k=1),            # read (desired-declared, unchanged)
                       lambda o: o["rules"][2]["spec"].update(w=2),            # written (deleted)
                       lambda o: o["rooms"][0]["spec"].update(z=1),            # blocker
                       lambda o: o["classes"].append({"address": "pcb/class/PWR", "spec": {}}) if "classes" in o
                       else o.update(classes=[{"address": "pcb/class/PWR", "spec": {}}])):  # created object appeared
            changed = json.loads(json.dumps(OBSERVED))
            mutate(changed)
            self.assertNotEqual(scope(changed)["scope_hash"], base["scope_hash"])
        reordered = dict(PLAN, operations=list(reversed(PLAN["operations"])))
        self.assertEqual(scope(OBSERVED, reordered)["operations_hash"], base["operations_hash"])

    def handle(self, **params):
        stored = {"path": "C:\\w\\b.PcbDoc", "desired_bundle_path": "C:\\w\\d", "observed_bundle_path": "C:\\w\\o",
                  "plan_path": "H\\plan.json", "approval_request_path": "H\\approval-request.json",
                  "migration_registry_fingerprint": "sha256:" + "b" * 64, **params}
        return {"schema": "etch.plan-handle/v1", "plan_id": "pl-pcb-20261209T061500-0a1b2c3d",
                "apply_action": "design.pcb.apply", "params": stored, "plan_hash": "sha256:" + "c" * 64}

    def resolve(self, explicit: dict | None = None, existing: list[str] | None = None, handle: dict | None = None,
                action: str = "design.pcb.apply") -> dict:
        return run({"op": "resolve", "apply_action": action, "handle": handle or self.handle(),
                    "explicit": explicit or {}, "handle_dir": "H", "existing": existing or []})

    def test_resolve_fills_bound_params_and_sidecars(self):
        sep = os.sep  # .NET Path.Combine uses the host separator
        out = self.resolve()
        self.assertEqual(out["expected_plan_hash"], "sha256:" + "c" * 64)
        self.assertEqual(out["plan_path"], "H\\plan.json")
        self.assertTrue(out["journal_path"].endswith("journal.json") and out["receipt_path"].endswith("receipt.json"))
        self.assertNotIn("approval_path", out)
        approved = self.resolve(existing=[f"H{sep}approval.json"])
        self.assertTrue(approved["approval_path"].endswith("approval.json"))
        self.assertEqual(self.resolve({"receipt_path": "C:\\r.json"})["receipt_path"], "C:\\r.json")

    def test_resolve_refusals(self):
        self.assertEqual(self.resolve({"path": "C:\\w\\other.PcbDoc"})["error"], "PLAN_ID_PARAM_CONFLICT")
        self.assertEqual(self.resolve({"expected_plan_hash": "sha256:" + "d" * 64})["error"], "PLAN_ID_PARAM_CONFLICT")
        self.assertEqual(self.resolve({"bogus": 1})["error"], "PLAN_ID_PARAM_UNKNOWN")
        self.assertEqual(self.resolve(action="design.outjob.apply")["error"], "PLAN_ID_FAMILY_MISMATCH")
        self.assertEqual(self.resolve({"path": "C:\\w\\b.PcbDoc"})["path"], "C:\\w\\b.PcbDoc")  # same value is fine

    def test_resolve_drops_plan_only_params(self):
        handle = {"schema": "etch.plan-handle/v1", "apply_action": "library.state.apply", "plan_hash": "sha256:" + "e" * 64,
                  "params": {"path": "L.PcbLib", "desired_bundle_path": "d.json", "plan_path": "H\\plan.json", "response_mode": "compact"}}
        out = self.resolve(handle=handle, action="library.state.apply")
        self.assertNotIn("response_mode", out)
        self.assertNotIn("expected_plan_hash", out)   # library.state.apply binds by plan_path content, no hash param
        self.assertEqual(out["plan_path"], "H\\plan.json")


class PlanHandleWiringTests(unittest.TestCase):
    """Source order without Altium: these pin the wiring a live proof then exercises."""

    def test_handle_folders_live_in_the_instance_work_root(self):
        # An allowed root of every instance (a folder under the automation root itself is refused PATH_NOT_ALLOWED).
        text = (PLUGIN / "PlanHandles.cs").read_text(encoding="utf-8")
        self.assertIn('Root => Path.Combine(ServerConfig.DailyWorkRoot, "_plans");', text)

    def test_execute_routes_through_plan_handles(self):
        text = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
        self.assertIn("PlanHandles.Run(action, parameters, (inner, innerParameters) =>", text)
        self.assertIn("return Dispatch(client, inner, innerParameters);", text)
        worker = (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")
        self.assertIn('Include="..\\Etch.Plugin\\PlanHandles.cs"', worker)

    def test_resolved_apply_declares_its_documents(self):
        # an apply by plan_id carries no document path in the job params; the resolved document must be leased to the
        # job's lifecycle before the first inner call or the reopened board fails UNEXPECTED_DOCUMENT_OPENED (live 12-09)
        text = (PLUGIN / "PlanHandles.cs").read_text(encoding="utf-8")
        apply = text[text.index("static object Apply("):text.index("static object Rebase(")]
        lease = apply.index("AutomationModule.LeaseDocumentPaths(LeasedPaths(family, resolved))")
        self.assertLess(apply.index("PlanHandleCore.ResolveApply("), lease)
        self.assertLess(lease, apply.index("inner(family.ApplyAction"))
        paths = re.search(r"static string\[\] LeasedPaths\(.*?\) =>(.*?);", text, re.S)
        self.assertIsNotNone(paths)
        self.assertIn("family.PathKey", paths.group(1))
        self.assertIn('"project_path"', paths.group(1))

    def test_rebase_only_on_native_stale_scope_binding(self):
        text = (PLUGIN / "PlanHandles.cs").read_text(encoding="utf-8")
        guard = re.search(r'catch \(ApiException error\) when \((.*?)\)\s*\{\s*return Rebase', text, re.S)
        self.assertIsNotNone(guard)
        for part in ("IsStaleRefusal(family, error.Code)", "!strict", "family.PullAction is not null", '== "scope"'):
            self.assertIn(part, guard.group(1))
        # the board apply refuses a changed document DESIGN_PLAN_STALE; only that family may rebase on it
        stale = re.search(r"static bool IsStaleRefusal\(.*?\) =>(.*?);", text, re.S)
        self.assertIsNotNone(stale)
        self.assertIn('code == "NATIVE_STATE_STALE"', stale.group(1))
        self.assertIn('code == "DESIGN_PLAN_STALE" && family.Prefix == "pcb"', stale.group(1))
        rebase = text[text.index("static object Rebase"):text.index("static ApiException Stale")]
        # scope compared before re-planning; operations compared before applying; apply gets the fresh plan hash
        self.assertLess(rebase.index("freshScope != "), rebase.index("inner(family.PlanAction"))
        self.assertLess(rebase.index("OperationsHash(rebased)"), rebase.index("inner(family.ApplyAction"))
        self.assertIn('resolved["expected_plan_hash"] = rebasedHash', rebase)


if __name__ == "__main__":
    unittest.main()

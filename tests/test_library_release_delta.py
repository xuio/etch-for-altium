from __future__ import annotations

import importlib.util
from pathlib import Path


SCRIPT = Path(__file__).parents[1] / "scripts" / "build-library-release-delta.py"
SPEC = importlib.util.spec_from_file_location("build_library_release_delta", SCRIPT)
assert SPEC and SPEC.loader
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


def bundle(address: str, value: int) -> dict:
    return {
        "schema": "org.etch.ecad.pcblib",
        "version": "1",
        "resources": [{"address": address, "name": "FP", "spec": {
            "description": "fixture", "primitives": [{"kind": "pad", "x_internal": value}],
        }}],
    }


def test_delta_is_desired_state_only_and_contribution_bound() -> None:
    address = "pcblib.footprint.fp"
    base = bundle(address, 1)
    target = bundle(address, 2)
    empty_sch = {"schema": "org.etch.ecad.schlib", "version": "1", "resources": []}
    report = MODULE.build_delta(
        base, empty_sch, target, empty_sch,
        {"content_hash": "sha256:source", "contributions": [{
            "resource": address, "changed": True, "source": "E2/fixture",
            "source_kind": "v1.1-remediation",
        }]},
        "v1.0", "v1.1", "deadbeef",
    )

    assert report["status"] == "passed"
    assert report["summary"]["changed_resources"] == 1
    assert report["summary"]["unexplained_changes"] == 0
    assert report["changes"][0]["contribution_chain"][0]["source"] == "E2/fixture"
    assert report["changes"][0]["field_changes"] == [{
        "path": "$/primitives/0/x_internal", "before": 1, "after": 2,
        "attributions": ["E2/fixture"],
    }]


def test_delta_fails_closed_on_unexplained_change() -> None:
    address = "pcblib.footprint.fp"
    empty_sch = {"schema": "org.etch.ecad.schlib", "version": "1", "resources": []}
    report = MODULE.build_delta(
        bundle(address, 1), empty_sch, bundle(address, 2), empty_sch,
        {"content_hash": "sha256:source", "contributions": []},
        "v1.0", "v1.1", "deadbeef",
    )
    assert report["status"] == "failed"
    assert report["unexplained"] == [address]


def test_atomic_rename_attributes_old_new_and_bound_symbols() -> None:
    old_address = "pcblib.footprint.fp_old"
    new_address = "pcblib.footprint.fp_new"
    symbol_address = "schlib.symbol.u1"
    base_pcb = bundle(old_address, 1)
    target_pcb = bundle(new_address, 1)
    base_sch = bundle(symbol_address, 1)
    target_sch = bundle(symbol_address, 2)
    report = MODULE.build_delta(
        base_pcb, base_sch, target_pcb, target_sch,
        {"content_hash": "sha256:source", "contributions": [{
            "resource": new_address,
            "previous_resource": old_address,
            "bound_symbols": [symbol_address],
            "changed": True,
            "source": "E17/atomic-rename",
            "source_kind": "v1.4-remediation",
        }]},
        "v1.3", "v1.4", "deadbeef",
    )

    assert report["status"] == "passed"
    assert report["unexplained"] == []
    assert {change["address"] for change in report["changes"]} == {
        old_address, new_address, symbol_address,
    }
    assert all(change["contribution_chain"][0]["source"] == "E17/atomic-rename"
               for change in report["changes"])


def test_cache_hit_compile_can_reuse_hash_bound_first_apply_lineage() -> None:
    address = "pcblib.footprint.fp"
    empty_sch = {"schema": "org.etch.ecad.schlib", "version": "1", "resources": []}
    report = MODULE.build_delta(
        bundle(address, 1), empty_sch, bundle(address, 2), empty_sch,
        {"content_hash": "sha256:cache-hit", "contributions": []},
        "v1.0", "v1.1", "deadbeef",
        [{"content_hash": "sha256:first-apply", "contributions": [{
            "resource": address, "changed": True, "source": "E2/fixture",
        }]}],
    )
    assert report["status"] == "passed"
    assert report["target_release"]["lineage_compilation_hashes"] == [
        "sha256:cache-hit", "sha256:first-apply",
    ]


def test_approved_remediation_plan_can_establish_hash_bound_lineage() -> None:
    address = "pcblib.footprint.fp"
    empty_sch = {"schema": "org.etch.ecad.schlib", "version": "1", "resources": []}
    plan_hash = "sha256:" + "a" * 64
    report = MODULE.build_delta(
        bundle(address, 1), empty_sch, bundle(address, 2), empty_sch,
        {"content_hash": "sha256:cache-hit", "contributions": []},
        "v1.1", "v1.2", "deadbeef", [], [{
            "schema": "org.etch.minimum-silk-remediation-plan",
            "plan_hash": plan_hash,
            "summary": {"resource_count": 1},
            "mutations": [{"resource_address": address}],
        }],
    )

    assert report["status"] == "passed"
    assert report["target_release"]["lineage_remediation_plan_hashes"] == [plan_hash]
    assert report["changes"][0]["contribution_chain"] == [{
        "source": f"org.etch.minimum-silk-remediation-plan#{plan_hash}",
        "source_kind": "approved-remediation-plan",
        "action": "update",
        "annotation": "1 hash-bound primitive mutations; plan resources=1",
    }]


def test_remediation_plan_without_hash_fails_closed() -> None:
    address = "pcblib.footprint.fp"
    empty_sch = {"schema": "org.etch.ecad.schlib", "version": "1", "resources": []}
    try:
        MODULE.build_delta(
            bundle(address, 1), empty_sch, bundle(address, 2), empty_sch,
            {"content_hash": "sha256:cache-hit", "contributions": []},
            "v1.1", "v1.2", "deadbeef", [], [{
                "schema": "org.etch.minimum-silk-remediation-plan",
                "mutations": [{"resource_address": address}],
            }],
        )
    except ValueError as error:
        assert str(error) == "remediation plan must carry a sha256 plan_hash"
    else:
        raise AssertionError("unhashed remediation lineage must fail closed")

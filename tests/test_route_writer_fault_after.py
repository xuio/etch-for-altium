"""H256 route writer, design.pcb.apply: route member deltas run after the component moves inside the same journal
transaction, so an injected fault (fault_after "first-setter") or a stale member (ROUTE_MEMBER_NOT_FOUND) rolls the
move and its dependent copper back together (source level; the live proof is a VM unit)."""
from __future__ import annotations

import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
STATE = (PLUGIN / "DesignPcbStateActions.cs").read_text()


def _method(source: str, signature: str) -> str:
    start = source.index(signature)
    end = source.find("\n    }\n", start)
    return source[start:end]


FAULT = "() => Fault(ref setters, faultAfter)"


def test_routes_apply_after_the_component_moves_in_the_mutating_block():
    mutating = STATE.index('journal["status"] = "mutating";')
    pre = STATE.index("server.PreProcess();", mutating)
    components = STATE.index("movedComponentKeys = ApplyComponents(", pre)
    # REPOURMOVE1: the route write also records its changed-copper boxes.
    routes = STATE.index("ApplyRoutes(board, server, routeOperations, desiredIndex, changedCopper, " + FAULT + ");", pre)
    post = STATE.index("finally { server.PostProcess(); }", pre)
    saved = STATE.index('journal["status"] = "saved";', pre)
    assert mutating < pre < components < routes < post < saved


def test_route_operations_are_refused_before_any_write():
    refusal = STATE.index('"ROUTE_OPERATION_UNSUPPORTED"')
    mutating = STATE.index('journal["status"] = "mutating";')
    assert refusal < mutating
    assert 'operation["action"]?.GetValue<string>() != "update" || operation["route_delta"] is not JsonObject' in STATE


def test_apply_routes_faults_after_every_native_write_and_fails_closed():
    body = _method(STATE, "private static void ApplyRoutes(")
    not_found = body.index('"ROUTE_MEMBER_NOT_FOUND"')
    remove = body.index("board.RemovePCBObject(primitive);")
    add = body.index("board.AddPCBObject(created);")
    # a stale member is detected before its copper is touched
    assert not_found < remove
    # fault() follows each remove and each create
    assert re.search(r"board\.RemovePCBObject\(primitive\);\s*fault\(\);", body)
    assert body.index("fault();", add) > add
    assert body.count("fault();") == 2
    assert '"ROUTE_MEMBER_NET_UNKNOWN"' in body and '"ROUTE_SEGMENT_KIND_INVALID"' in body


def test_a_failure_restores_the_backup_byte_exact_and_journals_the_rollback():
    catch = STATE.index("catch (Exception error)", STATE.index("ApplyRoutes(board, server, routeOperations"))
    block = STATE[catch:STATE.index("catch (Exception rollback)", catch)]
    assert "File.Copy(backup, input.Path, true);" in block
    assert "QualifiedFileHash(input.Path) != currentHash" in block
    assert 'journal["status"] = "rolled-back";' in block


def test_first_setter_fault_is_the_injected_fault():
    body = _method(STATE, "private static void Fault(ref int setters")
    assert 'faultAfter == "first-setter" && setters == 1' in body
    assert '"INJECTED_FAULT"' in body

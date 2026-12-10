"""Per-family Altium qualification records and the signed maintainer list (etch_compat.py).

Keys are generated in the test (the signer below is test-only); the real update key is never used.
"""
from __future__ import annotations

import hashlib
import json
import os
from pathlib import Path

import pytest

from etch_for_altium import ed25519_verify as ed, etch_compat as compat, etch_resources
from etch_for_altium.etch_compat import CompatError
from etch_for_altium.managed_bridge import ManagedBridgeError

from test_etch_update import _keypair, _sign

SEED = os.urandom(32)
KEY = _keypair(SEED)[0]
MODULES = {"Altium.Sch.DataModel.dll": "a" * 64, "Advpcb.dll": "b" * 64}
BUILD = {"altium_version": "26.12.2.9", "modules_sha256": MODULES}
FAMILIES = {"library": {"qualification": "unqualified"}, "pcb": {"qualification": "unqualified"}}


def _summary(**extra) -> dict:
    data = {"schema": "org.etch.altium-probe", "version": 1, **BUILD, "surface_sha256": "c" * 64,
            "host": {"state": "compatible", "reasons": []}, "families": FAMILIES,
            "actions": {"library.render": {"state": "compatible"}, "pcb.apply": {"state": "compatible"}},
            "counts": {"compatible": 2, "incompatible": 0, "unverified": 0}}
    data.update(extra)
    return data


class Bridge:
    def __init__(self, answer):
        self.answer = answer

    def altium_compat(self):
        if isinstance(self.answer, Exception):
            raise self.answer
        return self.answer


@pytest.fixture
def store(tmp_path, monkeypatch) -> Path:
    path = tmp_path / "plugin" / "upgrade-gate" / compat.FILE_NAME
    monkeypatch.setenv(compat.PATH_ENV, str(path))
    monkeypatch.setenv("LOCALAPPDATA", str(tmp_path / "local"))
    monkeypatch.setattr(compat, "list_dir", lambda env=None: tmp_path / "cache" / "altium-compat")
    return path


# --------------------------------------------------------------------------- records

def test_append_and_load_round_trip_with_sorted_atomic_json(store):
    record = compat.append_record("manual", ["pcb", "library", "pcb"], "alice", "checked by hand", None, build=BUILD)
    assert record["families"] == ["library", "pcb"] and record["etch_version"]
    data = json.loads(store.read_text(encoding="utf-8"))
    assert data["schema"] == compat.SCHEMA and data["version"] == 1 and data["records"] == [record]
    assert store.read_text(encoding="utf-8") == json.dumps(data, indent=2, sort_keys=True) + "\n"
    assert [p.name for p in store.parent.iterdir()] == [compat.FILE_NAME]      # no temp file left behind
    compat.append_record("selftest", ["*", "pcb"], "alice", "", {"receipt": "x"}, build=BUILD)
    assert [r["families"] for r in compat.load_records()] == [["library", "pcb"], ["*"]]


def test_missing_file_is_empty_and_broken_file_is_an_error_never_overwritten(store):
    assert compat.load_records() == []
    store.parent.mkdir(parents=True)
    store.write_text("{not json", encoding="utf-8")
    with pytest.raises(CompatError) as caught:
        compat.append_record("manual", ["pcb"], "alice", "r", None, build=BUILD)
    assert caught.value.code == "ALTIUM_QUALIFICATION_UNREADABLE"
    assert store.read_text(encoding="utf-8") == "{not json"


def test_manual_needs_a_reason_and_kind_and_build_are_checked(store):
    with pytest.raises(CompatError, match="reason"):
        compat.append_record("manual", ["pcb"], "alice", "  ", None, build=BUILD)
    with pytest.raises(CompatError, match="kind"):
        compat.append_record("trusted", ["pcb"], "alice", "r", None, build=BUILD)
    with pytest.raises(CompatError) as caught:
        compat.append_record("manual", ["pcb"], "alice", "r", None, build={"altium_version": "26.12.2.9"})
    assert caught.value.code == "ALTIUM_BUILD_UNKNOWN"
    assert not store.exists()


def test_a_record_applies_only_to_the_same_version_and_every_listed_module_hash(store):
    compat.append_record("manual", ["pcb"], "alice", "r", None, build=BUILD)
    assert len(compat.records_for("26.12.2.9", MODULES)) == 1
    assert len(compat.records_for("26.12.2.9", {**MODULES, "Extra.dll": "d" * 64})) == 1   # superset of the record
    assert compat.records_for("26.12.2.10", MODULES) == []
    assert compat.records_for("26.12.2.9", {**MODULES, "Advpcb.dll": "e" * 64}) == []
    assert compat.records_for("26.12.2.9", {"Advpcb.dll": "b" * 64}) == []                  # a listed module is gone


def test_family_qualification_prefers_maintainer_then_selftest_then_manual(store):
    compat.append_record("manual", ["pcb", "library"], "alice", "r", None, build=BUILD)
    compat.append_record("maintainer", ["*"], "maintainer list serial 3", "", {"serial": 3}, build=BUILD)
    best = compat.family_qualification(compat.records_for("26.12.2.9", MODULES), ["pcb", "outjob"])
    assert best["pcb"]["kind"] == "maintainer" and best["outjob"]["kind"] == "maintainer"
    assert compat.family_qualification([], ["pcb"]) == {"pcb": None}


def test_revoke_removes_only_my_manual_records_for_the_running_build(store):
    compat.append_record("manual", ["pcb"], "alice", "r", None, build=BUILD)
    compat.append_record("manual", ["pcb"], "bob", "r", None, build=BUILD)
    compat.append_record("manual", ["pcb"], "alice", "r", None, build={**BUILD, "altium_version": "27.1.0.4"})
    compat.append_record("selftest", ["pcb"], "alice", "", None, build=BUILD)
    removed = compat.revoke_manual(BUILD, by="alice")
    assert len(removed) == 1
    left = compat.load_records()
    assert [(r["kind"], r["by"], r["altium_version"]) for r in left] == [
        ("manual", "bob", "26.12.2.9"), ("manual", "alice", "27.1.0.4"), ("selftest", "alice", "26.12.2.9")]
    assert compat.revoke_manual(BUILD, by="alice") == []
    compat.append_record("manual", ["pcb", "library"], "alice", "r", None, build=BUILD)
    assert compat.revoke_manual(BUILD, by="alice", families=["pcb"]) == []
    assert len(compat.revoke_manual(BUILD, by="alice", families=["library", "pcb"])) == 1


def test_local_mode_path_sits_beside_the_plugin_canary_receipt(tmp_path, monkeypatch):
    monkeypatch.delenv(compat.PATH_ENV, raising=False)
    class Local:
        mode, instance_id, server_config, state_dir = "local", "default", str(tmp_path / "Plugin" / "server.json"), tmp_path
    class Remote:
        mode, state_dir = "remote", tmp_path / "state"
    assert compat.qualification_path(Local) == tmp_path / "Plugin" / "upgrade-gate" / compat.FILE_NAME
    assert compat.qualification_path(Remote) == tmp_path / "state" / "upgrade" / compat.FILE_NAME


# --------------------------------------------------------------------------- probe + doctor row

def test_probe_reports_a_too_old_plugin_without_a_traceback():
    old = Bridge(ManagedBridgeError(404, {"error": {"code": "NOT_FOUND", "message": "no route"}}))
    with pytest.raises(CompatError) as caught:
        compat.probe(old)
    assert caught.value.code == "ALTIUM_COMPAT_UNAVAILABLE" and "too old" in str(caught.value)
    assert compat.doctor_check(old)[:3] == ("warn", "altium", "plugin too old for the compatibility check")


def test_doctor_row_counts_actions_and_families_and_hints_when_unqualified(store):
    status, name, detail, line = compat.doctor_check(Bridge(_summary()))
    assert (status, name) == ("warn", "altium")
    assert detail == "Altium 26.12.2.9: API surface compatible for 2/2 actions; writes qualified for 0/2 families"
    assert line.startswith("Altium 26.12.2.9 is new for etch: run `etch upgrade check`")
    compat.append_record("manual", ["*"], "alice", "r", None, build=BUILD)
    assert compat.doctor_check(Bridge(_summary()))[::2] == (
        "ok", "Altium 26.12.2.9: API surface compatible for 2/2 actions; writes qualified for 2/2 families (manual)")


def test_doctor_row_says_when_a_qualification_rests_on_smoke_cases_only(store):
    """A2/A1: a self-test or maintainer record without the route basis is labelled "surface + smoke only"."""
    compat.append_record("selftest", ["*"], "alice", "r", {"sha256": "0" * 64}, build=BUILD)
    detail = compat.doctor_check(Bridge(_summary()))[2]
    assert detail.endswith("writes qualified for 2/2 families (selftest: surface + smoke only)")
    compat.append_record("selftest", ["*"], "alice", "r", {"sha256": "1" * 64, "basis": "routes"}, build=BUILD)
    assert compat.doctor_check(Bridge(_summary()))[2].endswith("2/2 families (selftest)")
    assert compat.smoke_only_kinds([{"kind": "maintainer", "evidence": {"basis": "smoke"}},
                                    {"kind": "manual", "evidence": None}]) == {"maintainer"}


def test_hint_names_the_family():
    assert "--family pcb --reason" in compat.hint("26.12.2.9", "pcb")


# --------------------------------------------------------------------------- maintainer list

def _list(serial=5, **entry) -> tuple[bytes, bytes]:
    item = {"etch_version": compat.__version__, "etch_surface_sha256": "c" * 64, "altium_version": "26.12.2.9",
            "altium_modules_sha256": MODULES, "families": ["*"], "selftest_receipt_sha256": "f" * 64}
    item.update(entry)
    data = json.dumps({"schema": compat.LIST_SCHEMA, "version": 1, "serial": serial,
                       "issued_utc": "2026-12-05T00:00:00Z", "entries": [item]}, sort_keys=True).encode()
    return data, _sign(SEED, data)


def test_verify_list_refuses_a_bad_signature_and_a_wrong_schema():
    data, sig = _list()
    assert compat.verify_list(data, sig, KEY)["serial"] == 5
    with pytest.raises(CompatError) as caught:
        compat.verify_list(data + b" ", sig, KEY)
    assert caught.value.code == "ALTIUM_COMPAT_SIGNATURE_INVALID"
    other = json.dumps({"schema": "x"}).encode()
    with pytest.raises(CompatError, match="not an"):
        compat.verify_list(other, _sign(SEED, other), KEY)


def test_accept_list_is_monotonic_in_serial(store):
    assert compat.accept_list(*_list(serial=5), KEY)["serial"] == 5
    assert compat.accept_list(*_list(serial=5), KEY)["serial"] == 5            # same serial again is fine
    with pytest.raises(CompatError) as caught:
        compat.accept_list(*_list(serial=4), KEY)
    assert caught.value.code == "ALTIUM_COMPAT_SERIAL_ROLLBACK"


def test_sync_writes_one_maintainer_record_for_the_matching_build_only(store, monkeypatch):
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [_list(), _list(altium_version="26.10.1.5"),
                                                                 _list(etch_version="0.0.1")])
    written = compat.sync_maintainer(_summary(), key=KEY)
    assert len(written) == 1
    record = written[0]
    assert record["kind"] == "maintainer" and record["by"] == "maintainer list serial 5" and record["families"] == ["*"]
    assert record["evidence"]["list_sha256"] == hashlib.sha256(_list()[0]).hexdigest()
    assert compat.sync_maintainer(_summary(), key=KEY) == []                    # idempotent


def test_sync_skips_lists_that_do_not_verify_or_name_another_surface(store, monkeypatch):
    data, sig = _list()
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [(data, sig[:-1] + bytes([sig[-1] ^ 1])),
                                                                 _list(etch_surface_sha256="d" * 64),
                                                                 _list(altium_modules_sha256={"Advpcb.dll": "b" * 64})])
    assert compat.sync_maintainer(_summary(), key=KEY) == []
    assert compat.load_records() == []


def test_the_bundled_and_cached_lists_are_both_read(store, tmp_path, monkeypatch):
    data, sig = _list(serial=7)
    compat.accept_list(data, sig, KEY)
    bundled = tmp_path / "bundle" / compat.LIST_ASSET
    bundled.parent.mkdir()
    bundled.write_bytes(_list(serial=1)[0])
    Path(str(bundled) + ".sig").write_bytes(_list(serial=1)[1])
    monkeypatch.setattr(etch_resources, "optional_path", lambda rel: bundled)
    assert [len(pair[0]) > 0 for pair in compat._candidate_lists(None)] == [True, True]
    assert ed.verify(KEY, data, sig)


def test_a_bundled_list_signed_as_released_qualifies(store, tmp_path, monkeypatch):
    """The release and the bundled copy carry the .sig as one base64 line (RELEASING.md), not the raw bytes."""
    import base64
    data, sig = _list(serial=3)
    bundled = tmp_path / "bundle" / compat.LIST_ASSET
    bundled.parent.mkdir()
    bundled.write_bytes(data)
    Path(str(bundled) + ".sig").write_bytes(base64.b64encode(sig) + b"\n")
    monkeypatch.setattr(etch_resources, "optional_path", lambda rel: bundled)
    assert compat._candidate_lists(None) == [(data, sig)]
    assert [r["kind"] for r in compat.sync_maintainer(_summary(), key=KEY)] == ["maintainer"]


# --------------------------------------------------------------------------- CLI, refusals, warnings, doctor, update

def _args(**values):
    import argparse
    base = dict(upgrade_action="qualify", manual=True, family=[], all=False, reason=None, revoke=False, yes=False, record=[])
    base.update(values)
    return argparse.Namespace(**base)


def test_cli_parses_upgrade_qualify_and_status():
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["upgrade", "qualify", "--manual", "--family", "pcb", "--family",
                                               "library", "--reason", "tried by hand"])
    assert (args.upgrade_action, args.manual, args.family, args.reason) == ("qualify", True, ["pcb", "library"], "tried by hand")
    assert etch_cli.build_parser().parse_args(["upgrade", "status"]).upgrade_action == "status"


def test_qualify_manual_records_and_revoke_removes_after_confirmation(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    out = []
    bridge = Bridge(_summary())
    assert compat.run_cli(_args(family=["pcb"], reason="checked"), bridge, emit=out.append) == 0
    record = out[-1]["recorded"]
    assert (record["kind"], record["families"], record["by"], record["reason"]) == ("manual", ["pcb"], "alice", "checked")
    assert record["modules_sha256"] == MODULES and record["altium_version"] == "26.12.2.9"
    with pytest.raises(CompatError, match="unknown family"):
        compat.run_cli(_args(family=["nope"], reason="r"), bridge, emit=out.append)
    with pytest.raises(CompatError, match="--manual"):
        compat.run_cli(_args(manual=False, all=True, reason="r"), bridge, emit=out.append)
    with pytest.raises(CompatError, match="--family <family>"):
        compat.run_cli(_args(revoke=True), bridge, emit=out.append)
    compat.run_cli(_args(revoke=True, all=True), bridge, emit=out.append)
    assert out[-1]["dry_run"] is True and out[-1]["revoked"] == 0 and len(out[-1]["remove"]) == 1
    assert len(compat.load_records()) == 1
    compat.run_cli(_args(revoke=True, all=True, yes=True), bridge, emit=out.append)
    assert out[-1]["revoked"] == 1 and out[-1]["altium_version"] == "26.12.2.9" and compat.load_records() == []


def test_revoke_family_scope_dry_run_lists_exactly_what_goes(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    for families in (["pcb"], ["test"], ["pcb", "library"], ["*"]):
        compat.append_record("manual", families, "alice", "r", None, build=BUILD)
    bridge, out = Bridge(_summary()), []
    compat.run_cli(_args(revoke=True, family=["pcb"]), bridge, emit=out.append)
    dry = out[-1]
    assert dry["dry_run"] is True and dry["revoked"] == 0 and dry["families"] == ["pcb"]
    assert [r["families"] for r in dry["remove"]] == [["pcb"]]
    assert [r["families"] for r in dry["keep"]] == [["test"], ["library", "pcb"], ["*"]]
    assert len(compat.load_records()) == 4
    compat.run_cli(_args(revoke=True, family=["pcb"], yes=True), bridge, emit=out.append)
    assert out[-1]["revoked"] == 1 and out[-1]["remove"] == dry["remove"]
    assert [r["families"] for r in compat.load_records()] == [["test"], ["library", "pcb"], ["*"]]
    with pytest.raises(CompatError, match="not both"):
        compat.run_cli(_args(revoke=True, family=["pcb"], all=True, yes=True), bridge, emit=out.append)


def test_revoke_family_scope_reaches_the_plugin_with_its_own_op(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    monkeypatch.setattr(compat, "plugin_holds_records", lambda path=None: True)
    compat.append_record("manual", ["pcb"], "alice", "r", None, build=BUILD)
    sent = []
    bridge = Bridge(_summary())
    bridge.altium_compat_record = lambda body: sent.append(body) or {"status": "revoked"}
    compat.run_cli(_args(revoke=True, family=["pcb"], yes=True), bridge, emit=[].append)
    assert sent == [{"op": "revoke-manual-families", "record": {"families": ["pcb"], "by": "alice"}}]


def _two_variant_bom_records():
    older = compat.append_record("manual", ["variant-bom"], "alice", "first try", None, build=BUILD,
                                 at="2026-12-09T00:07:51Z")
    newer = compat.append_record("manual", ["variant-bom"], "alice", "second try", None, build=BUILD,
                                 at="2026-12-10T00:37:47Z")
    return older, newer


def test_revoke_dry_run_lists_a_stable_id_per_record(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    older, newer = _two_variant_bom_records()
    bridge, out = Bridge(_summary()), []
    compat.run_cli(_args(revoke=True, family=["variant-bom"]), bridge, emit=out.append)
    ids = [r["id"] for r in out[-1]["remove"]]
    assert ids == [compat.record_id(older), compat.record_id(newer)] and len(set(ids)) == 2
    assert ids[0].startswith("2026-12-09T00:07:51Z-") and ids[1].startswith("2026-12-10T00:37:47Z-")
    compat.run_cli(_args(revoke=True, family=["variant-bom"]), bridge, emit=out.append)
    assert [r["id"] for r in out[-1]["remove"]] == ids
    assert compat.record_id({**older, "id": "kept-id"}) == "kept-id"


def test_revoke_one_record_by_id_keeps_the_other(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    older, newer = _two_variant_bom_records()
    bridge, out = Bridge(_summary()), []
    target = compat.record_id(older)
    compat.run_cli(_args(revoke=True, family=["variant-bom"], record=[target]), bridge, emit=out.append)
    dry = out[-1]
    assert dry["dry_run"] is True and [r["id"] for r in dry["remove"]] == [target]
    assert [r["id"] for r in dry["keep"]] == [compat.record_id(newer)] and dry["records"] == [target]
    assert len(compat.load_records()) == 2
    compat.run_cli(_args(revoke=True, family=["variant-bom"], record=[target], yes=True), bridge, emit=out.append)
    assert out[-1]["revoked"] == 1 and out[-1]["remove"] == dry["remove"]
    assert [r["at"] for r in compat.load_records()] == ["2026-12-10T00:37:47Z"]


def test_revoke_record_selector_accepts_recorded_at_and_needs_no_family(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    older, newer = _two_variant_bom_records()
    bridge, out = Bridge(_summary()), []
    compat.run_cli(_args(revoke=True, record=["2026-12-10T00:37:47Z"], yes=True), bridge, emit=out.append)
    assert out[-1]["revoked"] == 1 and [r["id"] for r in out[-1]["remove"]] == [compat.record_id(newer)]
    assert [r["at"] for r in compat.load_records()] == ["2026-12-09T00:07:51Z"]


def test_revoke_unknown_record_is_refused_with_the_list(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    older, newer = _two_variant_bom_records()
    bridge, out = Bridge(_summary()), []
    with pytest.raises(CompatError) as caught:
        compat.run_cli(_args(revoke=True, family=["variant-bom"], record=["nope"], yes=True), bridge, emit=out.append)
    assert caught.value.code == "ALTIUM_QUALIFICATION_RECORD" and "nope" in str(caught.value)
    assert compat.record_id(older) in str(caught.value.hint) and compat.record_id(newer) in str(caught.value.hint)
    assert len(compat.load_records()) == 2 and out == []
    compat.append_record("manual", ["pcb", "library"], "alice", "wide", None, build=BUILD, at="2026-12-08T00:00:00Z")
    wide = compat.record_id(compat.load_records()[-1])
    with pytest.raises(CompatError, match="not removed by this revoke"):
        compat.run_cli(_args(revoke=True, family=["pcb"], record=[wide], yes=True), bridge, emit=out.append)
    assert len(compat.load_records()) == 3


def test_revoke_selected_records_reach_the_plugin_with_their_own_op(store, monkeypatch):
    monkeypatch.setattr(compat, "user_name", lambda: "alice")
    monkeypatch.setattr(compat, "plugin_holds_records", lambda path=None: True)
    older, newer = _two_variant_bom_records()
    sent = []
    bridge = Bridge(_summary())
    bridge.altium_compat_record = lambda body: sent.append(body) or {"status": "revoked"}
    compat.run_cli(_args(revoke=True, family=["variant-bom"], record=[compat.record_id(older)], yes=True), bridge,
                   emit=[].append)
    assert sent == [{"op": "revoke-manual-records", "record": {"by": "alice"},
                     "select": [{"at": "2026-12-09T00:07:51Z", "families": ["variant-bom"], "reason": "first try"}]}]


def test_cli_parses_repeatable_record_selector():
    from etch_for_altium import etch_cli
    args = etch_cli.build_parser().parse_args(["upgrade", "qualify", "--manual", "--revoke", "--record", "a",
                                               "--record", "b"])
    assert args.record == ["a", "b"]


def test_status_lists_every_family(store, monkeypatch):
    compat.append_record("manual", ["pcb"], "alice", "r", None, build=BUILD)
    result = compat.status(Bridge(_summary()))
    assert result["families"]["pcb"]["qualification"] == "manual"
    assert result["families"]["library"]["qualification"] == "unqualified"
    assert result["families"]["library"]["why"][-1]["code"] == "no_selftest_or_manual_record"
    assert result["status"] == "warn" and "--family library" in result["hint"]


def test_qualify_fails_clearly_when_the_plugin_is_not_reachable(store):
    down = Bridge(ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR", "message": "refused"}}))
    with pytest.raises(ManagedBridgeError):
        compat.run_cli(_args(all=True, reason="r"), down, emit=print)
    assert not store.exists()


@pytest.mark.parametrize("code, expected", [
    ("ALTIUM_FAMILY_UNQUALIFIED", "Altium 26.12.2.9 is new for etch: run `etch upgrade check` (self test) or "
                                  "`etch upgrade qualify --manual --family pcb --reason"),
    ("ALTIUM_SURFACE_INCOMPATIBLE", "this action needs Altium API members that Altium 26.12.2.9 no longer has"),
])
def test_409_refusals_print_the_one_line_hint_in_cli_and_mcp(code, expected):
    from etch_for_altium import etch_daily
    exc = ManagedBridgeError(409, {"error": {"code": code, "message": "refused", "altium_version": "26.12.2.9",
                                             "family": "pcb"}})
    assert etch_daily.error_hint(exc).startswith(expected)
    own = ManagedBridgeError(409, {"error": {"code": code, "message": "refused", "hint": "the plugin's own line"}})
    assert etch_daily.error_hint(own) == "the plugin's own line"


def test_cli_prints_the_refusal_without_a_traceback(monkeypatch, capsys):
    from etch_for_altium import etch_cli
    exc = ManagedBridgeError(409, {"error": {"code": "ALTIUM_FAMILY_UNQUALIFIED", "message": "writes wait",
                                             "altium_version": "26.12.2.9", "family": "pcb"}})
    assert etch_cli._report_error(exc, _args(url="https://127.0.0.1:8766")) == 2
    err = capsys.readouterr().err
    assert "Traceback" not in err and "ALTIUM_FAMILY_UNQUALIFIED" in err and "etch upgrade check" in err


def test_the_unqualified_job_warning_gets_its_own_short_code(store):
    line = compat.unqualified_warning(_summary(), [])
    from etch_for_altium import etch_warnings
    assert line and etch_warnings.code_for(line).startswith("ALTIUM-NEW-")
    compat.append_record("manual", ["*"], "alice", "r", None, build=BUILD)
    assert compat.unqualified_warning(_summary(), compat.load_records()) is None


def test_doctor_has_an_altium_row_instead_of_the_whole_build_writes_gate():
    import inspect
    from etch_for_altium import etch_ops
    source = inspect.getsource(etch_ops.doctor)
    assert "etch_compat.doctor_check(bridge)" in source
    assert "system.upgrade_gate.status" not in source and '"writes"' not in source


class _Response:
    def __init__(self, body: bytes):
        self.body = body

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False

    def read(self, limit=-1):
        return self.body if limit < 0 else self.body[:limit]


def test_update_check_caches_the_verified_list_and_refuses_a_tampered_one(store, monkeypatch):
    import base64
    from etch_for_altium import etch_update as up
    data, sig = _list(serial=9)
    monkeypatch.setattr(up, "load_public_key", lambda text=None: KEY)
    assets = {"https://x/list": data, "https://x/sig": base64.b64encode(sig)}
    opener = lambda url, accept, override: _Response(assets[url])  # noqa: E731
    release = up.Release(version="9.9.9", tag="v9.9.9", notes="", installer=None, signature=None,
                         compat={"name": compat.LIST_ASSET, "browser_download_url": "https://x/list",
                                 "digest": "sha256:" + hashlib.sha256(data).hexdigest()},
                         compat_signature={"name": compat.LIST_SIGNATURE, "browser_download_url": "https://x/sig"})
    assert up.refresh_compat(release, {}, opener)["serial"] == 9
    assert (compat.list_dir() / compat.LIST_ASSET).read_bytes() == data
    assets["https://x/list"] = data.replace(b'"serial": 9', b'"serial": 10')
    tampered = up.refresh_compat(release, {}, opener)
    assert tampered["status"] == "refused" and tampered["code"] == "UPDATE_DIGEST_MISMATCH"
    release.compat["digest"] = "sha256:" + hashlib.sha256(assets["https://x/list"]).hexdigest()
    assert up.refresh_compat(release, {}, opener)["code"] == "ALTIUM_COMPAT_SIGNATURE_INVALID"
    assert up.refresh_compat(up.Release("9.9.9", "v9.9.9", "", None, None), {}, opener) == {"status": "absent"}


def test_pick_latest_finds_the_list_assets():
    from etch_for_altium import etch_update as up
    release = up.pick_latest([{"tag_name": "v9.9.9", "draft": False, "prerelease": False, "assets": [
        {"name": compat.LIST_ASSET}, {"name": compat.LIST_SIGNATURE}]}])
    assert release.compat == {"name": compat.LIST_ASSET} and release.compat_signature == {"name": compat.LIST_SIGNATURE}


def test_no_record_is_written_for_an_altium_older_than_26_12(store):
    with pytest.raises(compat.CompatError) as error:
        compat.append_record("manual", ["pcb"], "alice", "r", None, build={**BUILD, "altium_version": "26.10.1.5"})
    assert error.value.code == "ALTIUM_UNSUPPORTED"


def test_doctor_fails_on_an_altium_older_than_26_12(store):
    status, name, detail, hint = compat.doctor_check(Bridge({**_summary(), "altium_version": "26.10.1.5"}))
    assert (status, name) == ("fail", "altium") and "26.10.1.5 is not supported" in detail and "26.12 or newer" in detail


def test_the_shipped_maintainer_list_verifies_with_the_shipped_key():
    """The bundled list is the published serial-10 list, byte for byte, and verifies with config/update-signing-key.pub."""
    from etch_for_altium import etch_update
    root = Path(__file__).resolve().parents[1]
    key_text = (root / etch_update.KEY_RESOURCE).read_text(encoding="utf-8")
    if etch_update.KEY_PLACEHOLDER_MARK in key_text:
        pytest.skip("this checkout carries the placeholder update key")
    data = (root / "config" / compat.LIST_ASSET).read_bytes()
    signature = (root / "config" / (compat.LIST_ASSET + ".sig")).read_bytes()
    doc = compat.verify_list(data, compat._signature_bytes(signature), etch_update.load_public_key(key_text))
    assert doc["serial"] == 13
    assert hashlib.sha256(data).hexdigest() == "61b17eb538745fe4f3e884a90e0cd11b8d03fd645d69ab0dae9ebb03fc5d49a4"


# --------------------------------------------------------------------------- client and plugin agree (one answer)

class RemoteBridge(Bridge):
    """A plugin in remote mode: its own per-instance records decide; it accepts a pushed list or refuses it."""
    def __init__(self, answer, refuse=None):
        super().__init__(answer)
        self.refuse, self.pushed = refuse, []

    def altium_compat_record(self, body):
        if self.refuse:
            raise ManagedBridgeError(409, {"error": {"code": self.refuse, "message": "refused"}})
        self.pushed.append(body)
        return {"status": "recorded"}


@pytest.fixture
def remote(store, monkeypatch):
    """Remote mode: the client file is the per-user cache shared by every instance, not the plugin's file."""
    from etch_for_altium import etch_update
    monkeypatch.setattr(compat, "plugin_holds_records", lambda path=None, env=None: True)
    monkeypatch.setattr(etch_update, "load_public_key", lambda: KEY)
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [_list(serial=6, etch_version="1.8.2")])
    return store


def test_remote_status_reports_what_the_plugin_enforces_not_a_stale_client_record(remote):
    """The per-user client file holds a maintainer record from etch 1.8.2's list entry for this very build; the 1.8.4
    plugin has no record and refuses writes, so status and doctor must say unqualified, and why."""
    compat.append_record("maintainer", ["*"], "maintainer list serial 6", "", {"serial": 6}, build=BUILD,
                         etch_version="1.8.2")
    plugin = RemoteBridge(_summary(etch_version="1.8.4", records_path="C:/instances/x/upgrade-gate/q.json"))
    result = compat.status(plugin)
    assert {name: value["qualification"] for name, value in result["families"].items()} == {
        "library": "unqualified", "pcb": "unqualified"}
    assert [reason["code"] for reason in result["families"]["pcb"]["why"]] == [
        "no_list_entry", "no_selftest_or_manual_record"]
    assert "no entry for etch 1.8.4 on exactly this Altium 26.12.2.9 build" in result["families"]["pcb"]["why"][0]["text"]
    assert result["maintainer_list"] == {"loaded": True, "serial": 6, "entry_for_this_build": False}
    assert result["qualification_source"].startswith("plugin") and result["records_file"].startswith("C:/instances/x")
    assert plugin.pushed == []                                     # no entry for the plugin's version: nothing to push
    assert compat.doctor_check(plugin)[2].endswith("writes qualified for 0/2 families")


def test_remote_status_shows_a_plugin_qualification_the_client_file_lacks(remote):
    plugin = RemoteBridge(_summary(etch_version="1.8.4", families={
        "library": {"qualification": "manual", "record_at": "2026-12-08T00:00:00Z"},
        "pcb": {"qualification": "unqualified"}}))
    result = compat.status(plugin)
    assert result["families"]["library"] == {"qualification": "manual", "at": "2026-12-08T00:00:00Z", "by": None}
    assert result["families"]["pcb"]["qualification"] == "unqualified"


def test_the_list_entry_is_matched_against_the_plugins_etch_version_and_pushed(remote, monkeypatch):
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [_list(serial=7, etch_version="1.8.4", families=["pcb"])])
    plugin = RemoteBridge(_summary(etch_version="1.8.4"))
    result = compat.status(plugin)
    assert len(plugin.pushed) == 1 and plugin.pushed[0]["record"]["kind"] == "maintainer"
    record = [r for r in compat.load_records() if r["kind"] == "maintainer"][0]
    assert record["etch_version"] == "1.8.4" and record["families"] == ["pcb"]
    # the fake plugin still answers "unqualified" for pcb, so the client says the plugin did not record it
    assert result["families"]["pcb"]["why"][0]["code"] == "list_not_applied"
    assert result["families"]["library"]["why"][0]["code"] == "list_entry_without_family"
    assert result["maintainer_list"]["entry_for_this_build"] is True


def test_a_list_the_plugin_refuses_is_reported_not_raised(remote, monkeypatch):
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [_list(serial=5, etch_version="1.8.4")])
    result = compat.status(RemoteBridge(_summary(etch_version="1.8.4"), refuse="ALTIUM_COMPAT_SERIAL_ROLLBACK"))
    assert "ALTIUM_COMPAT_SERIAL_ROLLBACK" in result["families"]["pcb"]["why"][0]["text"]


def test_no_list_loaded_is_named(remote, monkeypatch):
    monkeypatch.setattr(compat, "_candidate_lists", lambda env: [])
    why = compat.status(RemoteBridge(_summary(etch_version="1.8.4")))["families"]["pcb"]["why"]
    assert why[0]["code"] == "list_not_loaded" and "etch update check" in why[0]["text"]
    assert why[1]["text"].endswith("on this etch instance")


def test_local_mode_counts_records_like_the_plugin_whichever_etch_version_wrote_them(store):
    """Local mode (the client file is the plugin's file): the plugin's rule, a record qualifies the build it names."""
    compat.append_record("maintainer", ["pcb"], "maintainer list serial 2", "", {"serial": 2}, build=BUILD,
                         etch_version="1.8.0")
    states = compat.family_states(_summary(etch_version="1.8.4"), compat.load_records())
    assert {name: value["qualification"] for name, value in states.items()} == {"library": "unqualified",
                                                                               "pcb": "maintainer"}

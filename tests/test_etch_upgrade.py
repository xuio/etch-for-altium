from etch_for_altium import etch_upgrade


class FakeBridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append(action)
        if action == "altium.settings.get":
            assert params == {"engine_only": True}
            return {"engine_fingerprint": "sha256:" + "e" * 64,
                    "settings": [{"section": "advanced", "key": "PCB.Rules.RuleSets", "value": True}]}
        return {"status": "accepted"}

    def upload_artifact(self, source, native, overwrite=False):
        return {}


def _stub_steps(monkeypatch, fail=None):
    def case(name):
        def run(*_):
            if name == fail:
                raise RuntimeError("boom")
            return {name: {"status": "passed", "evidence_sha256": "sha256:" + "0" * 64}}
        return run
    monkeypatch.setattr(etch_upgrade, "_policy_cases", case("policy"))
    monkeypatch.setattr(etch_upgrade, "_schematic_cases", case("schematic"))
    monkeypatch.setattr(etch_upgrade, "_sync_case", case("sync"))
    monkeypatch.setattr(etch_upgrade, "_render_cases", case("render"))
    monkeypatch.setattr(etch_upgrade, "_c6_cases", case("c6"))


def test_receipt_is_recorded_only_when_every_case_passes(tmp_path, monkeypatch):
    _stub_steps(monkeypatch)
    bridge = FakeBridge()
    summary = etch_upgrade.check(bridge, tmp_path, lambda line: None, pose=lambda run: {"pose": {"status": "passed"}})
    assert summary["status"] == "accepted" and bridge.calls == ["altium.settings.get", "system.upgrade_gate.accept_canary"]
    assert summary["settings"] == {"engine_fingerprint": "sha256:" + "e" * 64, "values": {"advanced/PCB.Rules.RuleSets": True}}
    assert sorted(summary["cases"]) == ["c6", "policy", "pose", "render", "schematic", "sync"]


def test_a_failed_case_blocks_the_receipt_but_later_cases_still_run(tmp_path, monkeypatch):
    _stub_steps(monkeypatch, fail="sync")
    bridge = FakeBridge()
    summary = etch_upgrade.check(bridge, tmp_path, lambda line: None, pose=lambda run: {"pose": {"status": "passed"}})
    assert summary["status"] == "failed" and "sync cold compare" in summary["failures"]
    assert "pose" in summary["cases"] and bridge.calls == ["altium.settings.get"]

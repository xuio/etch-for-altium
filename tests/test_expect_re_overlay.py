import json

from etch_for_altium import etch_site


def _env(tmp_path, site=None, config=None, **extra):
    env = {"ETCH_CONFIG": str(tmp_path / "config.json"), "ETCH_SITE_FILE": str(tmp_path / "site.json"), **extra}
    if site is not None:
        (tmp_path / "site.json").write_text(json.dumps(site))
    if config is not None:
        (tmp_path / "config.json").write_text(json.dumps(config))
    return env


def test_default_is_public(tmp_path):
    assert etch_site.expect_re_overlay(_env(tmp_path)) is False


def test_site_file_turns_it_on(tmp_path):
    assert etch_site.expect_re_overlay(_env(tmp_path, site={"expect_re_overlay": True})) is True


def test_config_beats_site(tmp_path):
    env = _env(tmp_path, site={"expect_re_overlay": True}, config={"expect_re_overlay": False})
    assert etch_site.expect_re_overlay(env) is False


def test_env_beats_config_and_site(tmp_path):
    env = _env(tmp_path, site={"expect_re_overlay": False}, config={"expect_re_overlay": False}, ETCH_EXPECT_RE_OVERLAY="1")
    assert etch_site.expect_re_overlay(env) is True
    env = _env(tmp_path, site={"expect_re_overlay": True}, ETCH_EXPECT_RE_OVERLAY="0")
    assert etch_site.expect_re_overlay(env) is False


def test_standalone_ignores_site(tmp_path):
    env = _env(tmp_path, site={"expect_re_overlay": True}, ETCH_STANDALONE="1")
    assert etch_site.expect_re_overlay(env) is False

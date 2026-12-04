from etch_for_altium.etch_policy import DEFAULT_SHEET_STYLE, load_policy, set_sheet_params, sheet_format


def test_default_policy_is_a4_landscape_not_custom():
    policy = load_policy()
    fmt = sheet_format(policy)
    assert fmt["style"] == DEFAULT_SHEET_STYLE == "A4"
    assert fmt["orientation"] == "landscape"
    assert fmt["use_custom"] is False
    assert "custom_width_nm" not in fmt


def test_set_sheet_params_are_hash_bound():
    params = set_sheet_params("/tmp/Top.SchDoc", "abc123")
    assert params["path"] == "/tmp/Top.SchDoc"
    assert params["expected_sha256"] == "abc123"
    assert params["style"] == "A4"
    assert params["use_custom"] is False


def test_document_options_override_policy():
    policy = load_policy()
    fmt = sheet_format(policy, {"sheet_style": "A3", "orientation": "portrait"})
    assert fmt == {"style": "A3", "orientation": "portrait", "use_custom": False}

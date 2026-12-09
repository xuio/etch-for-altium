"""ensure_cli() rebuilds etch.dll with the private overlay when ETCH_OVERLAY_DIR names one, so a staleness rebuild
inside a test run never drops the overlay verbs."""
import providerdata_cli


def test_build_command_without_overlay(monkeypatch):
    monkeypatch.delenv("ETCH_OVERLAY_DIR", raising=False)
    assert not any(arg.startswith("-p:EtchOverlayProps=") for arg in providerdata_cli.build_command())


def test_build_command_passes_overlay_props(monkeypatch, tmp_path):
    (tmp_path / "etch-overlay.props").write_text("<Project />\n")
    monkeypatch.setenv("ETCH_OVERLAY_DIR", str(tmp_path))
    command = providerdata_cli.build_command()
    assert f"-p:EtchOverlayProps={tmp_path / 'etch-overlay.props'}" in command
    assert command[:3] == ["dotnet", "build", str(providerdata_cli.PROJECT)]


def test_build_command_ignores_dir_without_props(monkeypatch, tmp_path):
    monkeypatch.setenv("ETCH_OVERLAY_DIR", str(tmp_path))
    assert not any(arg.startswith("-p:EtchOverlayProps=") for arg in providerdata_cli.build_command())

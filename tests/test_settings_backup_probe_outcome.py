"""altium.settings.backup_probe says what it found instead of reading like a backup.

On Altium 26.12.2.9 IServerInternalOptionsManager.SaveSettingsToFiles returns without writing a file. The probe
used to succeed with only a nested file_written=false; it now reports a top-level outcome, points to
settings.export for a real settings copy, and leaves no empty probe folder behind."""
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
SOURCE = (PLUGIN / "SettingsCensus.cs").read_text(encoding="utf-8")
CATALOG = (PLUGIN / "CapabilityCatalog.cs").read_text(encoding="utf-8")


def _probe() -> str:
    start = SOURCE.index("internal static object BackupProbe(")
    return SOURCE[start:SOURCE.index("\n    }\n", start)]


def test_outcome_is_top_level_and_names_the_real_route():
    body = _probe()
    assert 'outcome = written ? "file-written" : "no-file-written"' in body
    assert "settings.export" in body and "file_written = written" in body


def test_empty_probe_folder_is_removed():
    body = _probe()
    # Only a folder with no entries at all (no file, no subfolder) is removed; anything else is kept and reported.
    assert "var folderKept = Directory.EnumerateFileSystemEntries(folder).Any();" in body
    assert body.index("Directory.Delete(folder)") < body.index("return new")
    assert "folder_relative = folderKept ?" in body


def test_catalogue_does_not_call_it_a_backup():
    line = next(item for item in CATALOG.splitlines() if '"altium.settings.backup_probe"' in item)
    assert "not a backup" in line and "no-file-written" in line and "settings.export" in line
    assert 'new("settings.export"' in CATALOG

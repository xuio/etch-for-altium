"""Pre-rename user-data names live only in the private overlay (etch-re-overlay/provider-data/LegacyNames.cs and
etch-re-overlay/python/legacy_names.py), never in the etch tree. The public build compiles none of them in."""
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "native/managed-plugin/src"
# Spellings of persisted pre-rename data: schema ids, sidecar folders, room seed, project_ref prefix.
OLD_DATA = re.compile("org\\.bal" "dower|\\.bal" "dower-|bal" "dower-room|BAL" "DOWER-")


def _cs_files():
    for base in (SRC, ROOT / "native/managed-plugin/tools"):
        for path in base.rglob("*.cs"):
            if not {"bin", "obj"} & set(path.parts):
                yield path


def test_each_language_keeps_legacy_names_in_one_file():
    cs = sorted(p.relative_to(ROOT).as_posix() for p in _cs_files() if OLD_DATA.search(p.read_text(errors="ignore")))
    py = sorted(p.relative_to(ROOT).as_posix() for p in (ROOT / "src").rglob("*.py") if OLD_DATA.search(p.read_text(errors="ignore")))
    ps = sorted(p.relative_to(ROOT).as_posix() for p in (ROOT / "windows").glob("*.ps1") if OLD_DATA.search(p.read_text(errors="ignore"))
                and "test-managed-" not in p.name)   # host e2e scripts are export-excluded (export-manifest.json)
    assert cs == []
    assert py == []
    assert ps == []
    overlay = ROOT.parent / "etch-re-overlay"
    if overlay.is_dir():   # monorepo: each language keeps the names in exactly one overlay file
        assert OLD_DATA.search((overlay / "provider-data/LegacyNames.cs").read_text())
        assert OLD_DATA.search((overlay / "python/legacy_names.py").read_text())
        if os.environ.get("ETCH_RE_OVERLAY_DISCOVERY") != "0" and (ROOT.parent / "etch-overlay.props").is_file():
            from etch_for_altium import schema_ids
            assert schema_ids.LEGACY_PREFIXES   # the loader found the overlay copy
    stub = (SRC / "Etch.ProviderData/LegacyNamesPublic.cs").read_text()
    assert stub.startswith("#if !ETCH_LEGACY_NAMES\n") and "Compiled = false" in stub and not OLD_DATA.search(stub)


def test_python_package_without_the_legacy_module_reads_only_current_ids():
    probe = (
        "import sys\n"
        "from etch_for_altium import schema_ids, ir_namespace, schema_migrations\n"
        "assert schema_ids.LEGACY_PREFIXES == () and not schema_ids.is_legacy('org.x.y')\n"
        "assert ir_namespace.LEGACY_PREFIX is None and ir_namespace.STEP_ID == 'ir-namespace-legacy-to-org.etch'\n"
        "assert all(not s[0].startswith('legacy-') for s in schema_migrations._REGISTRY)\n"
        "assert set(schema_migrations._CURRENT) == {k for k in schema_migrations._CURRENT if k.startswith('org.etch.')}\n"
        "assert 'etch_for_altium.legacy_names' not in sys.modules\n"
        "print('public-ok')\n")
    env = {**os.environ, "PYTHONPATH": str(ROOT / "src"), "ETCH_RE_OVERLAY_DISCOVERY": "0"}
    done = subprocess.run([sys.executable, "-c", probe], capture_output=True, text=True, env=env)
    assert done.returncode == 0 and "public-ok" in done.stdout, done.stderr[-2000:]


@pytest.mark.skipif(shutil.which("dotnet") is None, reason="dotnet not installed")
def test_public_provider_data_build_has_no_legacy_names(tmp_path):
    # The export tree: Etch.ProviderData with no overlay props above it.
    src = tmp_path / "src"
    shutil.copytree(SRC / "Etch.ProviderData", src / "Etch.ProviderData", ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copy(SRC / "EtchReOverlay.targets", src / "EtchReOverlay.targets")
    out = tmp_path / "out"
    done = subprocess.run(["dotnet", "build", str(src / "Etch.ProviderData/Etch.ProviderData.csproj"), "-c", "Release", "-o", str(out),
                           "-p:NuGetAudit=false", "--ignore-failed-sources", "-v", "q", "-nologo"],
                          capture_output=True, text=True, timeout=600)
    assert done.returncode == 0, done.stdout[-3000:]
    data = (out / "Etch.ProviderData.dll").read_bytes()
    needle = "bal" "dower"
    for encoded in (needle.encode("utf-16-le"), needle.encode()):
        assert encoded not in data.lower() and encoded not in data
    # Positive control: the monorepo (overlay) build of ProviderDataCli carries them.
    overlay = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/Etch.ProviderData.dll"
    if overlay.is_file() and (ROOT.parent / "etch-overlay.props").is_file():
        assert needle.encode("utf-16-le") in overlay.read_bytes()

"""Files the client reads at run time (action catalogues, host scripts, the selftest library, the upgrade canary).

One lookup for both install forms: an installed wheel carries each file as package data under
``etch_for_altium/_data/<same relative path>`` (pyproject.toml maps ``etch_for_altium._data`` onto the
tool root and lists SHIPPED as its package data); a source checkout (``source_checkout()``) reads the file
from the tool root. Commands that build or deploy the plugin need the checkout (``require_source_checkout``).
tests/test_etch_resources.py builds the wheel and fails when a file listed here, or a literal passed to
``path()`` anywhere in the package, is missing from it.
"""
from __future__ import annotations

import atexit
import contextlib
from importlib import resources
from pathlib import Path

TOOL_ROOT = Path(__file__).resolve().parents[2]
DATA_DIR = "_data"

#: Every tool-root-relative file the client reads at run time. Keep in sync with
#: [tool.setuptools.package-data] "etch_for_altium._data" in pyproject.toml (checked by the test).
SHIPPED = (
    "generated/actions.json",
    "generated/action-params.json",
    "generated/action-aliases.json",
    "generated/action-schemas.json", "generated/reply-schemas.json",
    "native/managed-plugin/src/Etch.Plugin/ReOverlay.cs",
    "native/managed-plugin/fixtures/provider-pad-mask-seeds.PcbLib",
    # `etch upgrade check` canary (etch_upgrade.FIXTURES); the board's MIT notice ships with it.
    "fixtures/open-source/nodemcu-devkit/NODEMCU_ESP12.PrjPCB",
    "fixtures/open-source/nodemcu-devkit/NODEMCU_ESP12.PcbDoc",
    "fixtures/open-source/nodemcu-devkit/NODEMCU_ESP12.SchDoc",
    "fixtures/open-source/nodemcu-devkit/LICENSE.upstream",
    "fixtures/model-transform-calibration-matrix.json",
    "fixtures/dxf/native-import-mm.dxf",
    "windows/new-managed-api-certificate.ps1",
    "windows/configure-managed-http-listener.ps1",
    "windows/uninstall-managed-plugin.ps1",
    "windows/dismiss-altium-dialog.ps1",
    "windows/dismiss-altium-dialog.vbs",
    "windows/etch-update-prompt.ps1",
    "windows/etch-update-run.ps1",
    "config/update-signing-key.pub",
    # The signed maintainer list of known-good Altium builds; also reachable through optional_path().
    "config/etch-altium-compat.json",
    "config/etch-altium-compat.json.sig",
)

_files = contextlib.ExitStack()
atexit.register(_files.close)


def path(relative: str) -> Path:
    """Filesystem path of a SHIPPED file: package data when installed, else the source checkout.

    Raises FileNotFoundError naming both places when neither has it."""
    if relative not in SHIPPED:
        raise KeyError(f"{relative} is not a shipped etch resource (add it to etch_resources.SHIPPED)")
    try:
        data = resources.files("etch_for_altium").joinpath(DATA_DIR, *relative.split("/"))
        if data.is_file():
            return data if isinstance(data, Path) else _files.enter_context(resources.as_file(data))
    except (ModuleNotFoundError, OSError):
        pass
    checkout = source_checkout()
    if checkout is not None and (checkout / relative).is_file():
        return checkout / relative
    raise FileNotFoundError(f"etch resource {relative} is missing: not in the installed package "
                            f"(etch_for_altium/{DATA_DIR}) and not in a source checkout; reinstall etch")


#: Release-time files that ship only when the release adds them (not in SHIPPED: a build may lack them).
OPTIONAL = ("config/etch-altium-compat.json", "config/etch-altium-compat.json.sig")


def optional_path(relative: str) -> Path | None:
    """Filesystem path of an OPTIONAL file (package data, else the source checkout), or None when absent."""
    if relative not in OPTIONAL:
        raise KeyError(f"{relative} is not an optional etch resource (add it to etch_resources.OPTIONAL)")
    try:
        data = resources.files("etch_for_altium").joinpath(DATA_DIR, *relative.split("/"))
        if data.is_file():
            return data if isinstance(data, Path) else _files.enter_context(resources.as_file(data))
    except (ModuleNotFoundError, OSError):
        pass
    checkout = source_checkout()
    if checkout is not None and (checkout / relative).is_file():
        return checkout / relative
    return None


def source_checkout() -> Path | None:
    """The etch source tree this module runs from, or None for an installed wheel: TOOL_ROOT counts only when
    its pyproject.toml names the etch-for-altium project."""
    try:
        text = (TOOL_ROOT / "pyproject.toml").read_text(encoding="utf-8")
    except OSError:
        return None
    return TOOL_ROOT if '\nname = "etch-for-altium"' in text else None


def require_source_checkout(command: str) -> Path:
    """The checkout, or ValueError naming ``command`` (it builds or deploys the plugin from source)."""
    checkout = source_checkout()
    if checkout is None:
        raise ValueError(f"`{command}` needs a source checkout of etch (see BUILDING.md); this etch runs from an "
                         "installed package")
    return checkout


def read_json(relative: str) -> dict:
    import json
    return json.loads(path(relative).read_text(encoding="utf-8"))



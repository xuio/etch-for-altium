"""Product names, plugin identity and well-known Windows paths in ONE place (the S4 rename edits here).

The C# plugin and windows/*.ps1 carry the same values; keep them in step when renaming.
"""
from __future__ import annotations

#: CLI / MCP names.
CLI_NAME = "etch"
MCP_SERVER_NAME = "etch"
MCP_MODULE = "etch_for_altium.mcp_server"
MCP_SCRIPT = "etch-mcp"
PACKAGE_NAME = "etch-for-altium"

#: Altium extension identity (windows/install-plugin.ps1, native/managed-plugin/manifest/*).
PLUGIN_HRID = "Etch.Plugin"
PLUGIN_GUID = "6730802B-2CEF-45F0-AF88-4D9092A6F00A"
PLUGIN_VERSION_GUID = "093639B4-EB20-47AE-97C3-B5BBA6C66B22"
PLUGIN_DLL = f"{PLUGIN_HRID}.dll"
WORKER_DLL = "Etch.Worker.dll"
WORKER_PDB = "Etch.Worker.pdb"
PROVIDER_DLL = "Etch.ProviderData.dll"
PLUGIN_BINARIES = (PLUGIN_DLL, WORKER_DLL, PROVIDER_DLL)
PLUGIN_OPTIONAL_BINARIES = (WORKER_PDB,)
PLUGIN_MANIFESTS = (f"{PLUGIN_HRID}.ins", f"{PLUGIN_HRID}.rcs")
PLUGIN_RELEASES_DIR = f"{PLUGIN_HRID}-releases"
DIALOG_POLICY = "dialog-policy-registry.json"
#: Dialog recovery helper the plugin runs itself (system.dialog.dismiss); install-plugin.ps1 copies it next to the DLL.
DIALOG_RECOVERY_SCRIPT = "windows/dismiss-altium-dialog.ps1"
#: Embedded resource / obj file of the version-agnostic build stamp (NativeBuildStamp.targets).
BUILD_STAMP_FILE = "native-build-stamp.txt"

#: Source tree layout (relative to the tool root).
PLUGIN_PROJECT_DIR = f"native/managed-plugin/src/{PLUGIN_HRID}"
PLUGIN_BUILD_OUTPUT = f"{PLUGIN_PROJECT_DIR}/bin/Release/net8.0-windows"
#: The oldest supported Altium: every release compiles against its reference set (windows/build-plugin.ps1 keeps the
#: same value) and runs on it and on every later supported Altium.
ALTIUM_COMPILE_TARGET = "26.10.1.5"
#: Draftsman is an Altium extension outside System: the reference set also carries
#: ``Extensions/Draftsman/Altium.Designer.PcbDrawing.dll`` from this Altium, pinned by its sha256 (its file version is
#: a constant 1.0.0.0). windows/build-plugin.ps1 keeps the same values; a release build refuses another file.
ALTIUM_DRAFTSMAN_REFERENCE = "26.12.2.9"
ALTIUM_DRAFTSMAN_SHA256 = "c3d578334439087903d2ec8a32b158870c881d31ce376d53a8a13fe7b3c35e0f"
#: The oldest Altium etch supports (major.minor). The build still compiles against ALTIUM_COMPILE_TARGET's reference
#: set (an internal build detail); on an older Altium setup refuses, doctor fails and no new qualification is recorded.
ALTIUM_MINIMUM_SUPPORTED = "26.12"


def altium_supported(version: str | None) -> bool:
    """True when an Altium version (``26.12.2.9``, ``26.12``) is ALTIUM_MINIMUM_SUPPORTED or newer."""
    def key(text: str) -> tuple[int, ...]:
        return tuple(int(part) for part in text.split(".")[:2])
    try:
        return bool(version) and key(str(version)) >= key(ALTIUM_MINIMUM_SUPPORTED)
    except ValueError:
        return False
#: The build's Altium surface manifest (next to the build stamp); ``compiled_against.altium_version`` names the
#: Altium whose reference set the build compiled against.
PLUGIN_SURFACE_OUTPUT = f"{PLUGIN_PROJECT_DIR}/obj/Release/net8.0-windows/Etch.AltiumSurface.json"
PLUGIN_STAMP_OUTPUT = f"{PLUGIN_PROJECT_DIR}/obj/Release/net8.0-windows/{BUILD_STAMP_FILE}"
PLUGIN_MANIFEST_DIR = "native/managed-plugin/manifest"
BUILD_SCRIPT = "windows/build-plugin.ps1"
INSTALL_SCRIPT = "windows/install-plugin.ps1"

#: Plugin package (etch plugin package): zip root folder prefix and manifest schema.
PACKAGE_PREFIX = "etch-plugin"
PACKAGE_SCHEMA = "org.etch.plugin-package/1"

#: Windows paths. %ProgramData% is resolved at run time; these are the parts below it.
PROGRAMDATA_PLUGIN_PARTS = ("Etch", "Plugin")
ALTIUM_REGISTRY_KEY = r"SOFTWARE\Altium\Builds"
ALTIUM_PROCESS = "X2.exe"
AUTOMATION_ROOT = r"C:\Etch"
LOCAL_CERTIFICATE = r"C:\Etch\certificates\etch-host-only.cer"
#: Install receipt and registry backups steer elevated rollback steps, so they live under %ProgramData%\Etch, which
#: install-plugin.ps1 keeps writable by SYSTEM and Administrators only (the runtime user reads).
INSTALL_RECEIPT = r"C:\ProgramData\Etch\receipts\managed-plugin-install.json"
REGISTRY_BACKUP_DIR = r"C:\ProgramData\Etch\backups\managed-plugin"
SETUP_WORK_DIR = r"C:\Etch\incoming\etch-setup"
WATCHDOG_TASK = "EtchPluginLaunch"
DEFAULT_LISTENER = "http://127.0.0.1:8766"
#: ETCH_CONFIG already names the etch client settings file, so the plugin server.json path is ETCH_SERVER_CONFIG.


def env_get(name: str, default: str | None = None, environ=None) -> str | None:
    """The ETCH_* variable, else ``default``."""
    import os
    env = os.environ if environ is None else environ
    return env.get(name, default)


def env_has(name: str, environ=None) -> bool:
    """Whether the ETCH_* variable is set."""
    import os
    env = os.environ if environ is None else environ
    return name in env

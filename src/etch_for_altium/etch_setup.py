"""``etch setup`` / ``etch uninstall`` / ``etch plugin package``: one-command install on the Altium machine.

Setup on Windows: detect Altium (registry ``HKLM\\SOFTWARE\\Altium\\Builds``, then a Program Files scan),
check prerequisites, install the plugin from a prebuilt package (default, ``--plugin-zip``) or by building
from source against the detected ``System`` folder (``--from-source``), register it through the SAME
script ``etch dev install`` uses (windows/install-plugin.ps1: immutable release folder,
ExtensionsRegistry.xml entry with backup/rollback, worker/current), start Altium, wait for the listener,
write the etch config (``"mode": "local"``, no secrets), run doctor and print the MCP next step.
Re-running repairs or upgrades; ``--dry-run`` only detects and prints the plan.

Everything that touches the machine is behind small seams (``registry_builds``, ``run_script``,
``processes``) so tests drive every OS path with a fake Altium tree.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zipfile
from dataclasses import asdict, dataclass, field
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable, Mapping

from . import __version__, etch_platform, etch_resources
from . import etch_product as product

TOOL_ROOT = Path(__file__).resolve().parents[2]
MIN_PYTHON = (3, 11)
MIN_DOTNET_MAJOR = 8


# --------------------------------------------------------------------------- Altium detection

@dataclass
class AltiumInstall:
    version: str
    programs: str
    system: str
    executable: str
    extension_root: str | None
    unique_id: str = ""
    source: str = "registry"

    def label(self) -> str:
        return f"Altium Designer {self.version} ({self.programs})"


def registry_builds() -> list[dict[str, str]]:
    """Non-secret values of every ``HKLM\\SOFTWARE\\Altium\\Builds\\*`` key (Windows only)."""
    if not etch_platform.is_windows():
        return []
    import winreg  # type: ignore[import-not-found]
    wanted = {"Version", "FullBuild", "ProgramsInstallPath", "Application", "UniqueID", "Installed", "Display Name"}
    builds: list[dict[str, str]] = []
    try:
        root = winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, product.ALTIUM_REGISTRY_KEY, 0,
                              winreg.KEY_READ | getattr(winreg, "KEY_WOW64_64KEY", 0))
    except OSError:
        return []
    with root:
        index = 0
        while True:
            try:
                name = winreg.EnumKey(root, index)
            except OSError:
                break
            index += 1
            values: dict[str, str] = {"key": name}
            try:
                with winreg.OpenKey(root, name) as key:
                    position = 0
                    while True:
                        try:
                            value_name, value, _ = winreg.EnumValue(key, position)
                        except OSError:
                            break
                        position += 1
                        if value_name in wanted:
                            values[value_name] = str(value)
            except OSError:
                continue
            builds.append(values)
    return builds


def _version_key(version: str) -> tuple[int, ...]:
    return tuple(int(part) for part in re.findall(r"\d+", version)[:4]) or (0,)


def detect_altium(builds: list[dict[str, str]] | None = None, env: Mapping[str, str] | None = None) -> list[AltiumInstall]:
    """Installed Altium Designers, newest first. Registry first; without registry entries, scan
    ``%ProgramFiles%`` (two levels) for ``X2.exe`` - no hard-coded ``Program Files\\Altium``."""
    env = os.environ if env is None else env
    program_data = Path(env.get("PROGRAMDATA") or env.get("ProgramData") or r"C:\ProgramData")
    builds = registry_builds() if builds is None else builds
    found: list[AltiumInstall] = []
    for build in builds:
        programs = build.get("ProgramsInstallPath")
        if not programs or str(build.get("Installed", "True")).lower() in ("false", "0"):
            continue
        exe = Path(programs) / product.ALTIUM_PROCESS
        if not exe.is_file():
            continue
        registry = None
        if build.get("Application"):
            candidate = program_data.joinpath(*re.split(r"[\\/]+", build["Application"]), "Extensions")
            registry = str(candidate) if (candidate / "ExtensionsRegistry.xml").is_file() else None
        found.append(AltiumInstall(build.get("FullBuild") or build.get("Version") or "unknown", str(Path(programs)),
                                   str(Path(programs) / "System"), str(exe), registry, build.get("UniqueID", "")))
    if not found:
        roots = {env.get(name) for name in ("ProgramW6432", "ProgramFiles", "PROGRAMFILES")} - {None, ""}
        for root in sorted(roots):
            for exe in sorted(Path(root).glob(f"*/*/{product.ALTIUM_PROCESS}")) + sorted(Path(root).glob(f"*/{product.ALTIUM_PROCESS}")):
                found.append(AltiumInstall(_scan_version(exe.parent), str(exe.parent), str(exe.parent / "System"),
                                           str(exe), _scan_extension_root(program_data), source="scan"))
    unique: dict[str, AltiumInstall] = {}
    for install in found:
        unique.setdefault(install.programs.lower(), install)
    return sorted(unique.values(), key=lambda item: _version_key(item.version), reverse=True)


def _scan_version(programs: Path) -> str:
    match = re.search(r"AD\s*(\d+)", programs.name, re.I)
    return match.group(1) if match else "unknown"


def _scan_extension_root(program_data: Path) -> str | None:
    """Only an unambiguous single ExtensionsRegistry.xml (as install-plugin.ps1 requires)."""
    hits = [path.parent for path in (program_data / "Altium").glob("*/Extensions/ExtensionsRegistry.xml")
            if "_Security" not in str(path)]
    return str(hits[0]) if len(hits) == 1 else None


def choose_altium(installs: list[AltiumInstall], requested: str | None, *,
                  ask: Callable[[str], str] | None = None) -> AltiumInstall:
    if not installs:
        raise SetupError("ALTIUM_NOT_FOUND", "no Altium Designer installation found (registry HKLM\\SOFTWARE\\Altium\\Builds "
                         "and Program Files)", "install Altium Designer first, or pass --altium <install folder>")
    if requested:
        folder = [item for item in installs if os.path.normcase(item.programs) == os.path.normcase(str(Path(requested)))]
        wanted = requested.split(".")
        matches = folder or [item for item in installs if item.version.split(".")[:len(wanted)] == wanted]
        if len(matches) == 1:
            return matches[0]
        listing = "installed: " + "; ".join(item.label() for item in installs)
        if not matches:
            raise SetupError("ALTIUM_NOT_FOUND", f"no installed Altium matches --altium {requested}", listing)
        raise SetupError("ALTIUM_AMBIGUOUS", f"--altium {requested} matches several installations",
                         "give more version components or the install folder; " + listing)
    if len(installs) == 1:
        return installs[0]
    if ask is not None:
        lines = "\n".join(f"  {number}) {item.label()}" for number, item in enumerate(installs, 1))
        answer = ask(f"Several Altium installations:\n{lines}\nInstall into which one? [1] ").strip() or "1"
        if answer.isdigit() and 1 <= int(answer) <= len(installs):
            return installs[int(answer) - 1]
    raise SetupError("ALTIUM_AMBIGUOUS", "several Altium installations found",
                     "pass --altium <version or folder>: " + "; ".join(item.label() for item in installs))


class SetupError(RuntimeError):
    def __init__(self, code: str, message: str, hint: str = ""):
        super().__init__(message)
        self.code, self.hint = code, hint


# --------------------------------------------------------------------------- prerequisites

def altium_running() -> bool:
    if not etch_platform.is_windows():
        return False
    done = subprocess.run(["tasklist", "/FI", f"IMAGENAME eq {product.ALTIUM_PROCESS}", "/NH", "/FO", "CSV"],
                          capture_output=True, text=True)
    return product.ALTIUM_PROCESS.lower() in (done.stdout or "").lower()


def is_admin() -> bool:
    if not etch_platform.is_windows():
        return os.geteuid() == 0 if hasattr(os, "geteuid") else False
    try:
        import ctypes
        return bool(ctypes.windll.shell32.IsUserAnAdmin())  # type: ignore[attr-defined]
    except (AttributeError, OSError):
        return False


def dotnet_sdks(runner: Callable[[list[str]], str] | None = None) -> list[str]:
    exe = etch_platform.find_tool("dotnet")
    if exe is None:
        return []
    runner = runner or (lambda argv: subprocess.run(argv, capture_output=True, text=True).stdout or "")
    return [line.split()[0] for line in runner([exe, "--list-sdks"]).splitlines() if line.strip()]


def prerequisites(*, from_source: bool, running: bool, admin: bool, sdks: list[str] | None,
                  python: tuple[int, int] | None = None) -> list[dict]:
    rows: list[dict] = []

    def add(status: str, name: str, detail: str, hint: str = "") -> None:
        rows.append({"status": status, "check": name, "detail": detail, "hint": hint})

    python = python or sys.version_info[:2]
    add("ok" if python >= MIN_PYTHON else "fail", "python", f"{python[0]}.{python[1]} at {sys.executable}",
        "" if python >= MIN_PYTHON else f"install Python {MIN_PYTHON[0]}.{MIN_PYTHON[1]}+ from python.org")
    add("ok" if etch_platform.is_windows() else "fail", "windows",
        "Windows" if etch_platform.is_windows() else f"{sys.platform}: the plugin installs on the Altium (Windows) machine",
        "" if etch_platform.is_windows() else "run `etch setup` on the Windows machine with Altium; from here use remote mode")
    add("ok" if admin else "fail", "elevation", "elevated" if admin else "not elevated",
        "" if admin else "the install writes Altium's ExtensionsRegistry.xml: open the terminal with 'Run as administrator'")
    add("warn" if running else "ok", "altium", "Altium is running" if running else "Altium is closed",
        "close Altium (File > Exit) before installing; setup restarts it afterwards" if running else "")
    if from_source:
        good = [sdk for sdk in sdks or [] if _version_key(sdk)[0] >= MIN_DOTNET_MAJOR]
        add("ok" if good else "fail", "dotnet", f"SDK {good[-1]}" if good else "no .NET 8+ SDK found",
            "" if good else "install the .NET 8 SDK (dotnet.microsoft.com), or use a prebuilt --plugin-zip")
    return rows


# --------------------------------------------------------------------------- which etch a new terminal runs

def own_launcher(executable: str | None = None) -> Path | None:
    """``{app}\\bin\\etch.cmd`` when this etch runs from the installer layout (``{app}\\python\\python.exe``), else None."""
    exe = Path(executable or sys.executable)
    candidate = exe.parent.parent / "bin" / "etch.cmd"
    return candidate if exe.parent.name.lower() == "python" and candidate.is_file() else None


def path_launchers(env: Mapping[str, str] | None = None, *, windows: bool | None = None,
                   own: Path | None = None) -> list[Path]:
    """Every ``etch`` a shell with this PATH could run, in PATH order (PATHEXT names on Windows).
    A PATH entry naming ``own``'s folder yields ``own`` itself; with ``windows`` that match ignores case
    (Windows paths do), whatever the case rules of the filesystem this runs on."""
    env = os.environ if env is None else env
    windows = etch_platform.is_windows() if windows is None else windows
    names = ([f"etch{ext.lower()}" for ext in (env.get("PATHEXT") or ".COM;.EXE;.BAT;.CMD").split(";") if ext.strip()]
             if windows else ["etch"])
    key = (lambda path: str(path).lower()) if windows else str
    found: list[Path] = []
    seen: set[str] = set()
    for folder in (env.get("PATH") or "").split(";" if windows else os.pathsep):
        folder = folder.strip().strip('"')
        if not folder:
            continue
        if own is not None and key(Path(folder)) == key(own.parent):
            candidates = [own]
        else:
            candidates = [path for path in (Path(folder) / name for name in names) if path.is_file()]
        for candidate in candidates:
            if key(candidate) not in seen:
                seen.add(key(candidate))
                found.append(candidate)
    return found


def path_check(env: Mapping[str, str] | None = None, *, own: Path | None = None,
               windows: bool | None = None) -> tuple[str, str, str, str] | None:
    """`etch doctor` row and setup warning: does a new terminal run THIS installed etch? The installer appends
    ``{app}\\bin`` to the end of PATH and never reorders it, so an older pip-installed etch (Python3xx\\Scripts)
    earlier on PATH wins. None outside the installer layout."""
    own = own or own_launcher()
    if own is None:
        return None
    windows = etch_platform.is_windows() if windows is None else windows
    key = (lambda path: str(path).lower()) if windows else str
    found = path_launchers(env, windows=windows, own=own)
    first = next((path for path in found if key(path.parent) != key(own.parent)), None)
    mine = next((index for index, path in enumerate(found) if key(path.parent) == key(own.parent)), None)
    if first is None or (mine is not None and found.index(first) > mine):
        return "ok", "etch on PATH", f"a new terminal runs {own}", ""
    return ("warn", "etch on PATH", f"a new terminal runs {first}, not this etch ({own})",
            f"remove the other etch (a pip install: `pip uninstall etch-for-altium` with the Python that owns "
            f"{first.parent}) or move {own.parent} before {first.parent} in PATH; etch never changes the PATH order")


# --------------------------------------------------------------------------- package (etch plugin package)

def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as handle:
        for block in iter(lambda: handle.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def parse_stamp(text: str) -> dict[str, str]:
    """``<module file> <sha256>`` lines of the NativeBuildStamp (modules the build compiled against)."""
    rows = {}
    for line in text.splitlines():
        parts = line.strip().rsplit(" ", 1)
        if len(parts) == 2 and re.fullmatch(r"[0-9A-Fa-f]{64}", parts[1]):
            rows[parts[0]] = parts[1].lower()
    return rows


def package_layout(root: Path, build_output: Path | None = None) -> list[tuple[Path, str]]:
    """(source file, archive name) of a plugin package: the files install-plugin.ps1 reads,
    in the same relative layout so the zip is its ``-SourceRoot``."""
    build = build_output or root / product.PLUGIN_BUILD_OUTPUT
    rows = [(build / name, f"bin/{name}") for name in product.PLUGIN_BINARIES]
    rows += [(build / name, f"bin/{name}") for name in product.PLUGIN_OPTIONAL_BINARIES if (build / name).is_file()]
    rows += [(root / product.PLUGIN_MANIFEST_DIR / name, f"{product.PLUGIN_MANIFEST_DIR}/{name}") for name in product.PLUGIN_MANIFESTS]
    rows += [(root / "config" / product.DIALOG_POLICY, f"config/{product.DIALOG_POLICY}")]
    rows += [(root / product.DIALOG_RECOVERY_SCRIPT, product.DIALOG_RECOVERY_SCRIPT)]
    rows += [(root / product.INSTALL_SCRIPT, product.INSTALL_SCRIPT), (root / UNINSTALL_SCRIPT, UNINSTALL_SCRIPT)]
    return rows


UNINSTALL_SCRIPT = "windows/uninstall-managed-plugin.ps1"
#: Exit code of `etch setup --add-root/--remove-root/--revoke-remote` when the change was written but the running
#: plugin did not confirm it applied it (not reachable, older build, invalid config, still on another config).
UNCONFIRMED_EXIT = 3


#: Markers that exist only in a build with the test-only host approval channel (overlay ETCH_TEST_HOST_APPROVALS):
#: the test action names (UTF-8 in metadata, UTF-16 as string literals) and the overlay's gate method.
TEST_CHANNEL_MARKERS = (b"test.host.", "test.host.".encode("utf-16-le"), b"RequirePermitted")
#: Pre-rename schema prefix; no build reads it since 1.8.1 and packaging refuses a binary that carries it.
#: Joined at run time: adjacent literals would be folded into one string in the compiled .pyc.
_LEGACY_PREFIX = "".join(("org.bal", "dower"))
LEGACY_NAME_MARKERS = (_LEGACY_PREFIX.encode(), _LEGACY_PREFIX.encode("utf-16-le"))


def test_channel_hits(paths: list[Path], markers: tuple[bytes, ...] = TEST_CHANNEL_MARKERS) -> list[str]:
    """``<file>: <marker>`` for every built binary that carries one of ``markers`` (default: the test-only approval
    channel; :data:`LEGACY_NAME_MARKERS` for the pre-rename names). A plain string scan."""
    hits = []
    for path in paths:
        data = path.read_bytes()
        hits += [f"{path.name}: {marker.decode('utf-16-le' if 0 in marker else 'ascii')}"
                 for marker in markers if marker in data]
    return hits


def compiled_against(surface: Path) -> str | None:
    """The Altium version a build compiled against (its surface manifest's ``compiled_against``), or None."""
    try:
        value = json.loads(surface.read_text(encoding="utf-8-sig")).get("compiled_against", {}).get("altium_version")
    except (OSError, ValueError, AttributeError):
        return None
    return value if isinstance(value, str) and value and value != "unknown" else None


def package(output: Path, *, root: Path = TOOL_ROOT, build_output: Path | None = None, stamp: Path | None = None,
            altium_version: str | None = None, release: bool = False, surface: Path | None = None) -> dict:
    """Write a self-contained plugin zip + ``<zip>.sha256``; returns the manifest (also inside the zip).
    ``release``: refuse binaries that carry the test-only approval channel (build with -p:EtchReleaseBuild=true)
    and binaries not compiled against the pinned oldest supported Altium (``product.ALTIUM_COMPILE_TARGET``)."""
    layout = package_layout(root, build_output)
    missing = [str(source) for source, _ in layout if not source.is_file()]
    if missing:
        raise SetupError("PACKAGE_INPUT_MISSING", "missing: " + ", ".join(missing),
                         "build the plugin first (windows/build-plugin.ps1 or dotnet build -c Release)")
    dlls = [source for source, name in layout if name.endswith(".dll")]
    hits, legacy = test_channel_hits(dlls), test_channel_hits(dlls, LEGACY_NAME_MARKERS)
    if (hits or legacy) and release:
        raise SetupError("PACKAGE_TEST_CHANNEL", "the built plugin is not a release build (test-only approval channel "
                         "or pre-rename names): " + "; ".join(hits + legacy),
                         "rebuild with the release profile: windows/build-plugin.ps1 -Release (or dotnet build "
                         "-p:EtchReleaseBuild=true), then package again")
    compiled = compiled_against(surface or root / product.PLUGIN_SURFACE_OUTPUT)
    if release and compiled != product.ALTIUM_COMPILE_TARGET:
        raise SetupError("PACKAGE_ALTIUM_REFS", f"the built plugin was compiled against Altium {compiled or 'unknown'}, "
                         f"not the pinned reference set of Altium {product.ALTIUM_COMPILE_TARGET}",
                         "rebuild with windows/build-plugin.ps1 -Release -AltiumRefs <folder with that Altium's X2.EXE "
                         "and System> (docs/RELEASING.md), then package again")
    stamp = stamp or root / product.PLUGIN_STAMP_OUTPUT
    modules = parse_stamp(stamp.read_text(encoding="utf-8-sig")) if stamp.is_file() else {}
    manifest = {
        "schema": product.PACKAGE_SCHEMA, "hrid": product.PLUGIN_HRID, "etch_version": __version__,
        "created_utc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
        # the Altium the DLLs were compiled against wins over the detected installed one (a release built on 26.12
        # against the 26.10.1.5 reference set is "for 26.10.1.5"; its altium_modules are that set's)
        "altium_versions": [compiled] if compiled else ([altium_version] if altium_version else []),
        "altium_compiled_against": compiled,
        "altium_modules": modules,
        "test_host_approvals": bool(hits),
        "legacy_names": bool(legacy),
        "files": {name: {"sha256": _sha256(source), "size": source.stat().st_size} for source, name in layout},
    }
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_name(output.name + ".partial")
    with zipfile.ZipFile(temporary, "w", zipfile.ZIP_DEFLATED) as archive:
        for source, name in layout:
            archive.write(source, name)
        archive.writestr(MANIFEST_NAME, json.dumps(manifest, indent=2, sort_keys=True))
    os.replace(temporary, output)
    digest = _sha256(output)
    output.with_name(output.name + ".sha256").write_text(f"{digest}  {output.name}\n", encoding="utf-8")
    return {**manifest, "zip": str(output), "zip_sha256": digest}


MANIFEST_NAME = "etch-plugin.json"
#: Package data stamped into the release wheel (scripts/stamp_release_pin.py): the sha256 of the release plugin zip of
#: the same etch version. A source checkout or an unstamped wheel has none.
RELEASE_PIN = "release-pin.json"
RELEASE_PIN_SCHEMA = "org.etch.release-pin/1"
_HEX64 = re.compile(r"[0-9a-f]{64}")


def release_pin(path: Path | None = None) -> dict | None:
    """The plugin-zip digest this etch was released with (package data, or ``path``), or None when it has none."""
    from importlib import resources
    try:
        text = (path.read_text(encoding="utf-8") if path is not None
                else resources.files(__package__).joinpath(RELEASE_PIN).read_text(encoding="utf-8"))
    except (FileNotFoundError, OSError):
        return None
    try:
        pin = json.loads(text)
    except ValueError:
        pin = None
    if (not isinstance(pin, dict) or pin.get("schema") != RELEASE_PIN_SCHEMA
            or not _HEX64.fullmatch(str(pin.get("sha256", ""))) or pin.get("etch_version") != __version__):
        raise SetupError("RELEASE_PIN_INVALID", f"the release digest shipped with etch {__version__} is invalid or for "
                         "another version", "reinstall etch from the official release wheel")
    return pin


def _peek_version(data: bytes) -> str | None:
    """The etch_version a (not yet trusted) package claims; read from memory only, for error messages."""
    import io
    try:
        with zipfile.ZipFile(io.BytesIO(data)) as archive:
            return str(json.loads(archive.read(MANIFEST_NAME)).get("etch_version") or "") or None
    except (zipfile.BadZipFile, KeyError, ValueError, OSError):
        return None


def expected_digest(path: Path, *, expected_sha256: str | None, allow_unverified: bool,
                    pin: dict | None, log: Callable[[str], None]) -> tuple[str | None, str]:
    """(expected sha256 or None, where it came from). Trusted sources only: an explicit --sha256 or the digest
    stamped into this etch release. A ``<zip>.sha256`` next to the zip comes from the same place as the zip, so it
    is read only with --allow-unverified (integrity against corruption, never authenticity)."""
    if expected_sha256:
        digest = expected_sha256.strip().lower()
        if not _HEX64.fullmatch(digest):
            raise SetupError("SHA256_INVALID", f"--sha256 {expected_sha256!r} is not a 64-digit hex sha256", "")
        if pin and pin["sha256"] != digest:
            log(f"note: --sha256 overrides the plugin digest shipped with etch {__version__}")
        return digest, "--sha256"
    if pin and not allow_unverified:
        return pin["sha256"], f"the release digest shipped with etch {__version__}"
    if allow_unverified:
        if pin:                                  # explicit dev escape: an own build next to an installed release etch
            log(f"note: --allow-unverified ignores the plugin digest shipped with etch {__version__}")
        sidecar = path.with_name(path.name + ".sha256")
        digest = sidecar.read_text(encoding="utf-8").split()[0].lower() if sidecar.is_file() else None
        log("WARNING: --allow-unverified: the plugin zip is NOT authenticated; anyone who could replace it (and its "
            ".sha256) runs code here, elevated. Use this only for a zip you built yourself.")
        return digest, ("its .sha256 sidecar (integrity only)" if digest else "nothing (unverified)")
    raise SetupError("PACKAGE_UNVERIFIED", f"etch {__version__} carries no release digest for {path.name} and no --sha256 "
                     "was given (a .sha256 file next to the zip is not trusted)",
                     "install etch from the official release wheel (it pins the plugin zip of the same version), pass "
                     "--sha256 <hex> from a trusted channel (see SECURITY.md: gh attestation verify), or "
                     "--allow-unverified for a zip you built yourself")


def verify_package(path: Path, *, expected_sha256: str | None = None, extract: bool = True,
                   allow_unverified: bool = False, pin: dict | None | bool = True,
                   log: Callable[[str], None] | None = None) -> tuple[dict, Path | None]:
    """Authenticate the zip BEFORE anything is extracted (see :func:`expected_digest`; ``pin=True`` reads
    :func:`release_pin`), check every listed file and the etch version and, with ``extract``, unpack it into a fresh
    temporary folder; returns (manifest, folder or None). The zip is read once into memory, so the bytes that were
    hashed are the bytes that are unpacked. Without ``extract`` (dry run) nothing is written anywhere."""
    log = log or (lambda line: print(line, file=sys.stderr))
    pin = release_pin() if pin is True else (pin or None)
    expected, source = expected_digest(path, expected_sha256=expected_sha256, allow_unverified=allow_unverified,
                                       pin=pin, log=log)
    data = path.read_bytes()
    actual = hashlib.sha256(data).hexdigest()
    if expected and actual != expected:
        claimed = _peek_version(data)
        if source.startswith("the release digest") and claimed and claimed != __version__:
            raise SetupError("PACKAGE_VERSION_MISMATCH", f"{path.name} is the plugin of etch {claimed}, this is etch {__version__}",
                             f"use etch-plugin-{__version__}.zip from the etch {__version__} release, or install etch "
                             f"{claimed} (pip install etch-for-altium=={claimed})")
        raise SetupError("PACKAGE_HASH_MISMATCH", f"{path} (sha256 {actual}) does not match {source} ({expected})",
                         "the file is damaged or not the official release asset: download it again from the release "
                         "page and check it with `gh attestation verify` (SECURITY.md)")
    # One line for the setup log (the installer keeps it): which digest the zip was checked against.
    log(f"plugin zip {path.name}: sha256 {actual} matches {source}" if expected
        else f"plugin zip {path.name}: sha256 {actual} (not checked against any digest)")
    folder = private_temp_dir("etch-plugin-") if extract else None
    try:
        manifest, folder = _check_package(path, folder, data)
    except BaseException:
        if folder is not None:
            shutil.rmtree(folder, ignore_errors=True)
        raise
    if manifest.get("etch_version") != __version__ and not allow_unverified:
        if folder is not None:
            shutil.rmtree(folder, ignore_errors=True)
        raise SetupError("PACKAGE_VERSION_MISMATCH", f"{path.name} is the plugin of etch {manifest.get('etch_version')}, "
                         f"this is etch {__version__}", f"use etch-plugin-{__version__}.zip, or install the etch "
                         "version the zip belongs to")
    if manifest.get("test_host_approvals"):
        log("WARNING: this plugin build carries the test-only approval channel (a development build, not a release)")
    return manifest, folder


# Owner-only ACL for the unpack folder on Windows: SYSTEM, Administrators and OWNER RIGHTS (the account that created it),
# inheritance from %TEMP% cut. mkdtemp alone is owner-only there only on Python 3.12.4+, and as SYSTEM %TEMP% is
# C:\Windows\Temp, where every user may create entries.
PRIVATE_DIR_GRANTS = ("*S-1-5-18:(OI)(CI)(F)", "*S-1-5-32-544:(OI)(CI)(F)", "*S-1-3-4:(OI)(CI)(F)")


def private_temp_dir(prefix: str, *, windows: bool | None = None,
                     runner: Callable[..., subprocess.CompletedProcess] = subprocess.run) -> Path:
    """A fresh folder only its creator (plus SYSTEM/Administrators) can open, made private BEFORE anything is written
    into it: install-plugin.ps1 later runs from it elevated. ``mkdtemp`` creates the name exclusively; on Windows
    icacls then sets the protected owner-only ACL, and the folder must still be empty afterwards (nothing slipped in
    while it carried the inherited ACL). Any failure removes the folder and refuses."""
    folder = Path(tempfile.mkdtemp(prefix=prefix))
    if not (os.name == "nt" if windows is None else windows):
        return folder                                   # POSIX mkdtemp is mode 0700
    try:
        done = runner(["icacls", str(folder), "/inheritance:r", "/grant:r", *PRIVATE_DIR_GRANTS, "/Q"],
                      capture_output=True, text=True)
        if done.returncode != 0:
            raise SetupError("STAGING_NOT_PRIVATE", f"could not make {folder} owner-only (icacls {done.returncode}): "
                             f"{((done.stdout or '') + (done.stderr or ''))[-500:]}", "")
        if any(folder.iterdir()):
            raise SetupError("STAGING_NOT_PRIVATE", f"{folder} was not empty after it was made owner-only; "
                             "another account may have written into it", "re-run etch setup")
    except BaseException:
        shutil.rmtree(folder, ignore_errors=True)
        raise
    return folder


# --from-source builds and installs from TOOL_ROOT elevated. A tree a non-admin can change (owner, write/delete/ACL
# rights, links, or a rename right on any ancestor) is refused, exactly as run-managed-plugin-install.ps1 refuses its
# SourceRoot. The PowerShell rule is a verbatim copy of Get-EtchNonAdminWriters there (a test keeps them identical); it
# runs from here, never from the tree being checked. --allow-writable-source skips the refusal (dev only, warns).
SOURCE_WRITERS_PS = r'''# Who besides SYSTEM/Administrators (and this elevated account) can change the tree we are about to run elevated:
# a foreign owner, a write/delete/ACL right on the root or anything below it, a link, or (on EVERY ancestor up to the
# drive root) a foreign owner, a link, or a delete/delete-child/ACL right that would let someone rename the path away
# and put their own tree in its place. TrustedInstaller may own system ancestors such as C:\.
function Get-EtchNonAdminWriters([string]$Root){
    $admins=@('S-1-5-18','S-1-5-32-544',[Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
    $system=$admins+@('S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464')
    $tree=[Security.AccessControl.FileSystemRights]'WriteData,AppendData,WriteAttributes,WriteExtendedAttributes,DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership'
    $ancestorRights=[Security.AccessControl.FileSystemRights]'DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership'
    $full=[IO.Path]::GetFullPath($Root)
    $items=@()
    $up=Split-Path -Parent $full
    while($up){$items+=@{item=(Get-Item -LiteralPath $up -Force);rights=$ancestorRights;owners=$system};$next=Split-Path -Parent $up;if($next -eq $up){break};$up=$next}
    $items+=@(@(Get-Item -LiteralPath $full -Force)+@(Get-ChildItem -LiteralPath $full -Recurse -Force)|ForEach-Object{@{item=$_;rights=$tree;owners=$admins}})
    @($items|ForEach-Object{
        $item=$_.item;$rights=$_.rights;$owners=$_.owners
        if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){"$($item.FullName): link";return}
        $acl=Get-Acl -LiteralPath $item.FullName
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if($owners -notcontains $owner){"$($item.FullName): owner $owner"}
        foreach($rule in $acl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])){
            if($rule.AccessControlType -eq 'Allow' -and ($rule.FileSystemRights -band $rights) -ne 0 -and -not ($rule.PropagationFlags -band [Security.AccessControl.PropagationFlags]::InheritOnly) -and $owners -notcontains $rule.IdentityReference.Value){"$($item.FullName): $($rule.IdentityReference.Value) can change it"}
        }
    }|Select-Object -First 5)
}
'''


def source_root_writers(root: Path, *, runner: Callable[..., subprocess.CompletedProcess] | None = None) -> list[str]:
    """Who besides SYSTEM/Administrators/this account can change ``root`` (empty = admin-only). Fails closed."""
    literal = str(root).replace("'", "''")
    command = SOURCE_WRITERS_PS + f"ConvertTo-Json -Compress -InputObject @(Get-EtchNonAdminWriters '{literal}')"
    done = (runner or etch_platform.run_powershell)(command)
    try:
        if done.returncode != 0:
            raise ValueError(done.returncode)
        found = json.loads((done.stdout or "").strip().splitlines()[-1])
    except (ValueError, IndexError):
        raise SetupError("SOURCE_ROOT_UNCHECKED", f"could not check who can change {root}: "
                         f"{((done.stdout or '') + (done.stderr or ''))[-500:]}", "") from None
    return [str(item) for item in (found if isinstance(found, list) else [found])]


def check_source_root(root: Path, *, allow_writable: bool, log: Callable[[str], None],
                      runner: Callable[..., subprocess.CompletedProcess] | None = None) -> None:
    writers = source_root_writers(root, runner=runner)
    if not writers:
        return
    if not allow_writable:
        raise SetupError("SOURCE_ROOT_WRITABLE", f"refusing to build and install from {root}: a non-admin can change "
                         f"it ({'; '.join(writers)})", "use a source checkout only administrators can change, or a "
                         "release package (--plugin-zip); on a dev host: --allow-writable-source")
    log(f"WARNING (DEV): --allow-writable-source: building and installing elevated from {root}, which a non-admin can "
        f"change ({'; '.join(writers)}). Anyone who can write there runs code as administrator.")


def _check_package(path: Path, folder: Path | None, data: bytes | None = None) -> tuple[dict, Path | None]:
    import io
    with zipfile.ZipFile(io.BytesIO(data) if data is not None else path) as archive:
        names = archive.namelist()
        if MANIFEST_NAME not in names:
            raise SetupError("PACKAGE_INVALID", f"{path} has no {MANIFEST_NAME}", "use a zip made by `etch plugin package`")
        manifest = json.loads(archive.read(MANIFEST_NAME))
        if manifest.get("schema") != product.PACKAGE_SCHEMA or manifest.get("hrid") != product.PLUGIN_HRID:
            raise SetupError("PACKAGE_INVALID", f"{path}: unexpected package schema/hrid", "use a zip made by `etch plugin package`")
        files = manifest.get("files") or {}
        for name in names:
            if name != MANIFEST_NAME and name not in files:
                raise SetupError("PACKAGE_INVALID", f"{path}: {name} is not listed in the manifest", "")
            if name.startswith(("/", "\\")) or ".." in Path(name).parts or ":" in name:
                raise SetupError("PACKAGE_INVALID", f"{path}: unsafe member {name}", "")
        for name, info in files.items():
            if name not in names:
                raise SetupError("PACKAGE_INVALID", f"{path}: {name} is missing", "")
            data = archive.read(name)
            if hashlib.sha256(data).hexdigest() != str(info.get("sha256", "")).lower():
                raise SetupError("PACKAGE_HASH_MISMATCH", f"{path}: {name} does not match the manifest", "")
            if folder is not None:
                target = folder / name
                target.parent.mkdir(parents=True, exist_ok=True)
                target.write_bytes(data)
    return manifest, folder


def module_compatibility(modules: Mapping[str, str], system: Path) -> tuple[str, list[str]]:
    """``match`` / ``mismatch`` / ``unknown`` of a package's build stamp against an installed System folder."""
    if not modules:
        return "unknown", []
    differing = []
    for name, digest in modules.items():
        installed = system / name
        if not installed.is_file() or _sha256(installed) != digest:
            differing.append(name)
    return ("match" if not differing else "mismatch"), differing


# --------------------------------------------------------------------------- install / uninstall

@dataclass
class Plan:
    altium: AltiumInstall | None
    source: str                         # "package" | "source"
    package: str | None = None
    steps: list[str] = field(default_factory=list)
    rows: list[dict] = field(default_factory=list)


def run_script(script: Path, arguments: list[str]) -> dict:
    """Run a windows/*.ps1 locally and parse the JSON it prints last."""
    done = etch_platform.run_powershell(str(script), file=True, arguments=arguments)
    if done.returncode != 0:
        raise SetupError("SCRIPT_FAILED", f"{script.name} failed ({done.returncode}): "
                         f"{((done.stdout or '') + (done.stderr or ''))[-3000:]}", "")
    if script.name == Path(product.BUILD_SCRIPT).name:          # the build prints a file table, not JSON
        return {"output": (done.stdout or "")[-2000:]}
    try:
        return etch_platform.last_json(done.stdout or "")       # stdout only; stderr is diagnostics
    except ValueError:
        raise SetupError("SCRIPT_NO_RESULT", f"{script.name} printed no JSON result: "
                         f"{(done.stdout or '')[-1500:]} {(done.stderr or '')[-1500:]}", "") from None


def installed_receipt(path: str = product.INSTALL_RECEIPT) -> dict:
    try:
        data = json.loads(Path(path).read_text(encoding="utf-8-sig"))
        return data if isinstance(data, dict) else {}
    except (OSError, ValueError):
        return {}


#: Every package file install-plugin.ps1 copies into the release folder (installed name -> path in the package). The
#: build overlay has no files of its own: its sources, binding tables and stamp are compiled into the plugin and worker
#: DLLs, so an overlay-only change changes those hashes. The install/uninstall scripts run from the unpacked package.
INSTALLED_PAYLOAD = {
    **{name: f"bin/{name}" for name in product.PLUGIN_BINARIES},
    "Etch.Worker.pdb": "bin/Etch.Worker.pdb",
    product.DIALOG_POLICY: f"config/{product.DIALOG_POLICY}",
    Path(product.DIALOG_RECOVERY_SCRIPT).name: product.DIALOG_RECOVERY_SCRIPT,
    **{name: f"{product.PLUGIN_MANIFEST_DIR}/{name}" for name in product.PLUGIN_MANIFESTS},
}


def installed_payload_sources(source_root: Path, build_output: Path) -> dict[str, Path]:
    """INSTALLED_PAYLOAD for a source build: binaries from the build output, the rest from the source tree."""
    return {name: (build_output / Path(relative).name if relative.startswith("bin/") else source_root / relative)
            for name, relative in INSTALLED_PAYLOAD.items()}


def installed_payload_differs(release: Path, payload: Mapping[str, str | None]) -> list[str]:
    """The installed files (INSTALLED_PAYLOAD: plugin host, worker, provider data, worker symbols, dialog policy,
    dialog recovery script, plugin manifests) whose sha256 in the release folder differs from the package's, or that
    one side lacks. Empty: the installed release is this package."""
    differs = []
    for name in INSTALLED_PAYLOAD:
        expected, installed = payload.get(name), release / name
        actual = _sha256(installed) if installed.is_file() else None
        if expected != actual:
            differs.append(name)
    return differs


def receipt_targets(receipt: Mapping[str, Any], altium: AltiumInstall) -> bool:
    """True when an install receipt belongs to THIS Altium (its extension registry folder)."""
    if not altium.extension_root:
        return False
    root = os.path.normcase(os.path.abspath(altium.extension_root))
    registry = receipt.get("registry_path")
    if registry:
        return os.path.normcase(os.path.abspath(os.path.dirname(str(registry)))) == root
    release = os.path.normcase(os.path.abspath(str(receipt.get("extension_root", ""))))
    return release.startswith(root + os.sep)


def registered_plugin(registry_file: str | Path) -> tuple[str | None, str]:
    """The release folder Altium loads etch from: the ``Path`` of the ``Etch.Plugin`` item in its
    ``ExtensionsRegistry.xml`` (the entry install-plugin.ps1 writes). ``("", reason)`` when the registry holds no
    such item; ``(None, reason)`` when the registry cannot be read or is ambiguous."""
    import xml.etree.ElementTree as ElementTree
    try:
        root = ElementTree.parse(str(registry_file)).getroot()
    except (OSError, ElementTree.ParseError) as exc:
        return None, f"cannot read {registry_file}: {exc}"
    items = [item for item in root.findall("Item") if item.get("HRID") == product.PLUGIN_HRID]
    if not items:
        return "", f"no {product.PLUGIN_HRID} entry in {registry_file}"
    paths = {(item.findtext("Path") or "").strip() for item in items}
    if len(paths) != 1 or not next(iter(paths)):
        return None, f"{len(items)} {product.PLUGIN_HRID} entries without one clear Path in {registry_file}"
    return next(iter(paths)), ""


def _same_folder(left: str, right: str) -> bool:
    key = lambda path: os.path.normcase(os.path.normpath(path.replace("\\", os.sep))).rstrip(os.sep).lower()
    return bool(left and right) and key(left) == key(right)


def plugin_registration_check(receipt: Mapping[str, Any] | None = None) -> tuple[str, str, str, str] | None:
    """`etch doctor` row (host only): does Altium load the release the setup receipt names? A dev build
    (`etch dev install`) or a hand edit leaves the receipt behind. None without an installed receipt or when the
    registry cannot be read."""
    receipt = installed_receipt() if receipt is None else receipt
    if receipt.get("status") != "installed" or not receipt.get("registry_path"):
        return None
    installed = str(receipt.get("extension_root") or "")
    active, _why = registered_plugin(str(receipt["registry_path"]))
    if active is None:
        return None
    if _same_folder(active, installed):
        return "ok", "registration", f"Altium loads the installed release {installed}", ""
    return ("warn", "registration", f"Altium loads {active or 'no etch plugin'}, not the release etch setup installed "
            f"({installed})", "re-run the etch installer, or `etch setup --plugin-zip <etch-plugin-*.zip>` "
            "(switches Altium back to the release build)")


_ACCOUNT = re.compile(r"[^\\/:*?\"<>|@\s][^\\/:*?\"<>|@]*\\[^\\/:*?\"<>|@]+")


def runtime_facts() -> dict:
    """This process's Windows account and session, and the owner of every desktop (explorer.exe) per session."""
    script = ("$me=[Security.Principal.WindowsIdentity]::GetCurrent().Name;$session=(Get-Process -Id $PID).SessionId;"
              "$desktops=@(Get-CimInstance Win32_Process -Filter \"Name='explorer.exe'\"|ForEach-Object{"
              "$o=Invoke-CimMethod -InputObject $_ -MethodName GetOwner;if($o.ReturnValue -eq 0){"
              "[ordered]@{session=[int]$_.SessionId;user=\"$($o.Domain)\\$($o.User)\"}}});"
              "[ordered]@{user=$me;session=[int]$session;desktops=$desktops}|ConvertTo-Json -Compress -Depth 4")
    try:
        done = etch_platform.run_powershell(script, timeout=60)
        return etch_platform.last_json(done.stdout or "")
    except (RuntimeError, ValueError, OSError, subprocess.SubprocessError):
        return {}


def choose_runtime_user(requested: str | None, facts: Mapping[str, Any]) -> tuple[str, str]:
    """(account, reason) that gets the plugin's credential ACL and the listener's URL ACL. ``--runtime-user`` wins;
    otherwise the user of the desktop session setup runs in (the non-elevated user behind a UAC prompt), else the
    invoking account when no OTHER user has a desktop. Anything else is ambiguous and refused: never a guess such
    as the lowest session's desktop owner."""
    hint = "pass --runtime-user <DOMAIN\\user>: the Windows account that runs Altium"
    if requested:
        if not _ACCOUNT.fullmatch(requested):
            raise SetupError("RUNTIME_USER_INVALID", f"--runtime-user {requested!r} is not DOMAIN\\user", hint)
        return requested, "--runtime-user"
    me = str(facts.get("user") or "")
    if not me:
        raise SetupError("RUNTIME_USER_UNKNOWN", "could not read this process's Windows account and sessions", hint)
    desktops = [row for row in facts.get("desktops") or [] if isinstance(row, dict) and row.get("user")]
    fold = lambda name: str(name).casefold()
    mine = {fold(row["user"]): str(row["user"]) for row in desktops if row.get("session") == facts.get("session")}
    everyone = {fold(row["user"]): str(row["user"]) for row in desktops}
    if len(mine) == 1:
        user = next(iter(mine.values()))
        return user, ("the invoking user" if fold(user) == fold(me) else f"the desktop user of this session; setup runs elevated as {me}")
    if len(mine) > 1:
        raise SetupError("RUNTIME_USER_AMBIGUOUS", f"several desktop users in this session: {', '.join(sorted(mine.values()))}", hint)
    if not everyone or fold(me) in everyone:
        return me, "the invoking user"
    raise SetupError("RUNTIME_USER_AMBIGUOUS", f"setup runs as {me} without a desktop, and other users are logged on: "
                     f"{', '.join(sorted(everyone.values()))}", hint)


def build_from_source(altium: AltiumInstall, *, root: Path = TOOL_ROOT, script_runner: Callable = run_script) -> Path:
    exe = etch_platform.find_tool("dotnet")
    arguments = ["-SourceRoot", str(root), "-AltiumSystem", altium.system] + (["-Dotnet", exe] if exe else [])
    script_runner(root / product.BUILD_SCRIPT, arguments)
    return plugin_build_output(root)


def plugin_build_output(root: Path = TOOL_ROOT) -> Path:
    """The Release folder the last plugin build wrote. build-plugin.ps1 compiles for the .NET runtime of the Altium it
    builds against (src/AltiumRuntime.props), so a build against Altium 26.12 lands in net10.0-windows; released builds
    (26.10.1.5 reference set) stay in net8.0-windows (product.PLUGIN_BUILD_OUTPUT, also the answer before any build)."""
    default = root / product.PLUGIN_BUILD_OUTPUT
    built = [d for d in default.parent.glob("net*-windows") if (d / product.PLUGIN_DLL).is_file()]
    return max(built, key=lambda d: (d / product.PLUGIN_DLL).stat().st_mtime_ns) if built else default


def write_local_config(path: Path, *, instance_id: str = "default", dry_run: bool = False) -> tuple[bool, str]:
    """Merge ``"mode": "local"`` into the etch config (other keys kept, no secrets); returns (changed, diff)."""
    import difflib
    if instance_id != "default":
        path = path.parent / "instances" / instance_id / "config.json"
    before = path.read_text(encoding="utf-8-sig") if path.is_file() else ""
    data = json.loads(before) if before.strip() else {}
    if not isinstance(data, dict):
        raise SetupError("CONFIG_INVALID", f"{path} must contain a JSON object", "fix or remove it")
    data["mode"] = "local"
    after = json.dumps(data, indent=2, sort_keys=True) + "\n"
    if after == before:
        return False, ""
    diff = "".join(difflib.unified_diff(before.splitlines(True), after.splitlines(True), str(path), str(path)))
    if not dry_run:
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(after, encoding="utf-8")
    return True, diff


def start_altium(altium: AltiumInstall) -> None:
    flags = getattr(subprocess, "DETACHED_PROCESS", 0) | getattr(subprocess, "CREATE_NEW_PROCESS_GROUP", 0)
    subprocess.Popen([altium.executable], creationflags=flags, close_fds=True)


def wait_listener(instance_id: str, timeout_s: float, *, env: Mapping[str, str] | None = None,
                  sleep: Callable[[float], None] = time.sleep) -> str | None:
    """Wait until the plugin wrote server.json and its listener answers /v1/health; returns the url."""
    import socket
    from urllib.parse import urlsplit
    deadline = time.monotonic() + timeout_s
    server = etch_platform.server_config_path(instance_id, env)
    while time.monotonic() < deadline:
        url = etch_platform.listener_facts(server).get("url") if server.is_file() else None
        if url:
            parts = urlsplit(url)
            try:
                socket.create_connection((parts.hostname, parts.port or (443 if parts.scheme == "https" else 80)), timeout=2).close()
                return url
            except OSError:
                pass
        sleep(2)
    return None


def _instance(args: argparse.Namespace) -> str:
    """--instance, else the selected instance (ETCH_INSTANCE via etch's instance context), else default."""
    from .etch_instances import selected_instance, validate_instance
    return validate_instance(getattr(args, "instance", None) or selected_instance() or os.environ.get("ETCH_INSTANCE"))


def setup(args: argparse.Namespace, *, log: Callable[[str], None] = print,
          ask: Callable[[str], str] | None = None, doctor: Callable[[], list[dict]] | None = None,
          script_runner: Callable = run_script, builds: list[dict[str, str]] | None = None,
          running: bool | None = None, admin: bool | None = None, sdks: list[str] | None = None) -> dict:
    """The whole local install; see the module doc. Returns a JSON-able summary."""
    from .etch_ops import active_bar_advisory, format_doctor
    dry = bool(args.dry_run)
    result: dict[str, Any] = {"dry_run": dry, "os": sys.platform, "steps": []}

    def step(text: str) -> None:
        result["steps"].append(text)
        log(("would: " if dry else "") + text)

    if getattr(args, "add_root", None) or getattr(args, "remove_root", None):
        return _roots(args, result, log=log, step=step)
    if (getattr(args, "connect", None) or getattr(args, "allow_remote", None) or getattr(args, "rotate_credentials", False)
            or getattr(args, "renew_certificate", False) or getattr(args, "revoke_remote", None) is not None or getattr(args, "all", False)):
        return _remote(args, result, log=log, step=step, doctor=doctor, script_runner=script_runner, admin=admin)
    if not etch_platform.is_windows():
        log("etch setup installs the Altium plugin on the Windows machine that runs Altium (the host).")
        log("To use that host from here: on the host run `etch setup --allow-remote <this machine's address>`, "
            "then here run `etch setup --connect \"<the line it printed>\"` (README: Remote quick start).")
        result["status"] = "remote-only"
        return result
    if getattr(args, "user_config_only", False):
        return _user_config_only(args, result, step=step)
    installs = detect_altium(builds)
    altium = choose_altium(installs, args.altium, ask=ask)
    if not product.altium_supported(altium.version):
        raise SetupError("ALTIUM_UNSUPPORTED", f"Altium {altium.version} is not supported by this etch; it needs Altium "
                         f"{product.ALTIUM_MINIMUM_SUPPORTED} or newer",
                         "update Altium Designer (or pass --altium <a newer installation>); etch 1.8.0 still runs on 26.10")
    result["altium"] = asdict(altium)
    if removed := remove_legacy_dev_stages(dry_run=dry, step=step):
        result["removed_legacy_dev_stages"] = removed
    log(f"Altium: {altium.label()}" + (f"; extensions at {altium.extension_root}" if altium.extension_root else ""))
    from_source = bool(args.from_source)
    if from_source and etch_resources.source_checkout() is None:
        raise SetupError("SOURCE_CHECKOUT_REQUIRED", "--from-source builds the plugin from an etch source checkout",
                         "clone the etch repository (see BUILDING.md), or pass --plugin-zip <etch-plugin-*.zip>")
    if getattr(args, "skip_plugin", False):
        return _configure_only(args, altium, result, log=log, step=step, doctor=doctor)
    if not from_source and not args.plugin_zip:
        raise SetupError("PLUGIN_SOURCE_REQUIRED", "no plugin package given",
                         "pass --plugin-zip <etch-plugin-*.zip> (prebuilt release asset), or --from-source to build "
                         "with the .NET 8 SDK against this Altium")
    running = altium_running() if running is None else running
    admin = is_admin() if admin is None else admin
    rows = prerequisites(from_source=from_source, running=running, admin=admin,
                         sdks=(dotnet_sdks() if from_source and sdks is None else sdks))
    result["prerequisites"] = rows
    for line in format_doctor(rows):
        log(line)
    blocking = [row for row in rows if row["status"] == "fail"]
    if altium.extension_root is None:
        blocking.append({"check": "extensions", "detail": "Altium extension registry not found"})
        log("fail  extensions no ExtensionsRegistry.xml for this Altium\n      -> start Altium once, close it, re-run")
    if blocking and not dry:
        raise SetupError("PREREQUISITES_FAILED", "; ".join(f"{row['check']}: {row['detail']}" for row in blocking),
                         "fix the rows marked fail above and re-run `etch setup`")
    # Package or source build.
    receipt = installed_receipt()
    cleanup: list[Path] = []
    try:
        return _install_and_configure(args, altium, result, receipt=receipt, from_source=from_source, dry=dry,
                                      running=running, log=log, step=step, doctor=doctor,
                                      script_runner=script_runner, cleanup=cleanup)
    finally:
        for folder in cleanup:                    # the install script copied what it needs into the release
            shutil.rmtree(folder, ignore_errors=True)


def _remote(args: argparse.Namespace, result: dict, *, log: Callable[[str], None], step: Callable[[str], None],
            doctor: Callable[[], list[dict]] | None, script_runner: Callable, admin: bool | None, stdin: Any = None) -> dict:
    """``--allow-remote`` (host: https listener + firewall + connection line) or ``--connect`` (client)."""
    from . import etch_remote
    from .etch_ops import format_doctor
    try:
        revoking = getattr(args, "revoke_remote", None) is not None or getattr(args, "all", False)
        if getattr(args, "rotate_credentials", False) and not getattr(args, "allow_remote", None) and not revoking:
            raise etch_remote.RemoteSetupError(
                "ROTATE_NEEDS_ALLOW_REMOTE", "--rotate-credentials re-runs the remote listener setup",
                "run it on the host as `etch setup --allow-remote <current client addresses> --rotate-credentials`")
        if getattr(args, "renew_certificate", False) and not getattr(args, "allow_remote", None):
            raise etch_remote.RemoteSetupError(
                "RENEW_NEEDS_ALLOW_REMOTE", "--renew-certificate re-runs the remote listener setup with a new certificate",
                "run it on the host, elevated, as `etch setup --allow-remote <current client addresses> --renew-certificate`")
        if revoking and (getattr(args, "allow_remote", None) or getattr(args, "connect", None)):
            raise etch_remote.RemoteSetupError("SETUP_ARGS_CONFLICT", "--revoke-remote runs alone (not with --allow-remote/--connect)")
        if getattr(args, "all", False) and getattr(args, "revoke_remote", None) is None:
            raise etch_remote.RemoteSetupError("SETUP_ARGS_CONFLICT", "--all only goes with --revoke-remote")
        if getattr(args, "connect", None):
            if getattr(args, "allow_remote", None):
                raise etch_remote.RemoteSetupError("SETUP_ARGS_CONFLICT", "--connect and --allow-remote run on different machines")
            line = args.connect
            if line == "-":                              # recommended: keeps token/secret out of argv and shell history
                line = (stdin or sys.stdin).readline().strip()
            result["connect"] = etch_remote.connect(line, dry_run=bool(args.dry_run), log=log, step=step)
        else:
            if not etch_platform.is_windows():
                raise etch_remote.RemoteSetupError("HOST_ONLY", "--allow-remote configures the Windows host running Altium",
                                                   "run it on the host; on this machine use --connect with the line it prints")
            if revoking:
                result["revoke_remote"] = etch_remote.revoke_remote(
                    args, instance_id=_instance(args), log=log, step=step, script_runner=script_runner,
                    admin=is_admin() if admin is None else admin, tool_root=None)   # package data or checkout
                result["status"] = "dry-run" if args.dry_run else "ok"
                if result["revoke_remote"].get("status") == "written-not-confirmed":
                    result["exit_code"] = UNCONFIRMED_EXIT
                return result
            result["allow_remote"] = etch_remote.allow_remote(
                args, instance_id=_instance(args), log=log, step=step, script_runner=script_runner,
                admin=is_admin() if admin is None else admin, tool_root=None)
    except etch_remote.RemoteSetupError as error:
        raise SetupError(error.code, str(error).split(": ", 1)[-1], error.hint) from None
    result["status"] = "dry-run" if args.dry_run else "ok"
    if getattr(args, "connect", None) and not args.dry_run and doctor is not None:
        result["doctor"] = rows = doctor()
        for line in format_doctor(rows):
            log(line)
    return result


LEGACY_DEV_BASE = Path("C:/Etch")
FILE_ATTRIBUTE_REPARSE_POINT = 0x400


def _is_link(path: Path) -> bool:
    """A symbolic link, junction or other reparse point (never followed)."""
    try:
        info = os.lstat(path)
    except (FileNotFoundError, NotADirectoryError):
        return False
    return os.path.islink(path) or bool(getattr(info, "st_file_attributes", 0) & FILE_ATTRIBUTE_REPARSE_POINT)


def legacy_dev_stages(base: Path = LEGACY_DEV_BASE) -> list[Path]:
    """``<incoming>\\src`` trees that an `etch dev install` before the private staging unpacked into the
    runtime-user-writable ``C:\\Etch\\incoming\\etch-dev`` (or ``incoming-instances\\<id>``)."""
    roots = [base / "incoming" / "etch-dev"]
    instances = base / "incoming-instances"
    if instances.is_dir() and not _is_link(instances):
        roots += sorted(child for child in instances.iterdir() if child.is_dir() and not _is_link(child))
    return [root / "src" for root in roots if os.path.lexists(root / "src")]


def remove_legacy_dev_stages(*, dry_run: bool, step: Callable[[str], None], base: Path = LEGACY_DEV_BASE,
                             runner: Callable[..., Any] = subprocess.run) -> list[str]:
    """Remove stale dev staging trees so no script ever picks one up. ``rd /s`` removes a junction itself and never
    follows it; a link in a folder above the tree is refused."""
    removed = []
    for stage in legacy_dev_stages(base):
        if any(_is_link(folder) for folder in (stage.parent, *stage.parent.parents)):
            raise SetupError("LEGACY_DEV_STAGE_LINK", f"{stage.parent} or a folder above it is a link",
                             "remove the link (and the stale src folder), then re-run")
        step(f"remove the stale dev staging tree {stage} (left by an earlier etch dev install; the runtime user can change it)")
        if not dry_run:
            runner(["cmd.exe", "/d", "/c", "rd", "/s", "/q", str(stage)], capture_output=True, check=False)
            if os.path.lexists(stage):
                raise SetupError("LEGACY_DEV_STAGE", f"could not remove the stale dev staging tree {stage}",
                                 "remove it (rd /s /q), then re-run")
        removed.append(str(stage))
    return removed


WORKER_DLL = "Etch.Worker.dll"


def pe_file_version(path: Path) -> str | None:
    """The FileVersion string of a .NET/Win32 DLL's version resource (UTF-16), or None. Pure bytes: no Windows API,
    so it also runs in tests."""
    try:
        data = path.read_bytes()
    except OSError:
        return None
    key = "FileVersion".encode("utf-16-le") + b"\x00\x00"
    at = data.rfind(key)
    if at < 0:
        return None
    at += len(key)
    while at + 1 < len(data) and data[at:at + 2] == b"\x00\x00":     # DWORD padding before the value
        at += 2
    end = at
    while end + 1 < len(data) and data[end:end + 2] != b"\x00\x00" and end - at < 64:
        end += 2
    value = data[at:end].decode("utf-16-le", errors="ignore").strip()
    return value if re.fullmatch(r"\d+(\.\d+){1,3}", value) else None


def stale_dev_workers(release_version: str, root: Path | None = None, *,
                      release_worker_sha256: str | None = None) -> list[tuple[Path, str | None]]:
    """Per-instance dev workers (``<plugin root>\\worker\\current`` and ``instances\\<id>\\worker\\current``, staged by
    `etch dev reload`) older than the release being installed. The plugin loads such a worker instead of the
    release's own, so after an upgrade the instance would silently keep running the old actions. A worker whose
    version cannot be read counts as stale. With ``release_worker_sha256`` (the release package's worker) every staged
    worker whose SHA-256 differs is stale too, whatever its version: a dev build stamped with the release version
    (or a newer one) would otherwise keep shadowing the release; a byte-identical copy (the installer puts one in
    the default instance's ``worker\\current``) is the release and stays. Links are never followed."""
    root = root or etch_platform.plugin_root()
    folders = [root / "worker" / "current"]
    instances = root / "instances"
    if instances.is_dir() and not _is_link(instances):
        folders += [child / "worker" / "current" for child in sorted(instances.iterdir()) if child.is_dir() and not _is_link(child)]
    release = _version_key(release_version)
    stale = []
    for folder in folders:
        if _is_link(folder) or _is_link(folder.parent) or not (folder / WORKER_DLL).is_file():
            continue
        version = pe_file_version(folder / WORKER_DLL)
        if version is None or _version_key(version) < release:
            stale.append((folder, version))
        elif release_worker_sha256 and _sha256(folder / WORKER_DLL).lower() != release_worker_sha256.lower():
            stale.append((folder, version))
    return stale


def retire_stale_dev_workers(release_version: str | None, *, dry_run: bool, step: Callable[[str], None],
                             root: Path | None = None, now: datetime | None = None,
                             release_worker_sha256: str | None = None) -> list[dict[str, str | None]]:
    """Rename every stale per-instance dev worker folder to ``worker\\retired-<UTC time>-<version>`` (a dev build
    not older than the release, retired because its SHA-256 differs from the release worker:
    ``retired-<UTC time>-<version>-dev``); never delete: a developer can rename it back. The plugin then loads the
    release's worker at the next Altium start."""
    if not release_version:
        return []
    stamp = (now or datetime.now(timezone.utc)).strftime("%Y%m%dT%H%M%SZ")
    release = _version_key(release_version)
    retired = []
    for folder, version in stale_dev_workers(release_version, root, release_worker_sha256=release_worker_sha256):
        older = version is None or _version_key(version) < release
        target = folder.parent / f"retired-{stamp}-{version or 'unknown'}{'' if older else '-dev'}"
        why = f"older than {release_version}" if older else f"a dev build, not the {release_version} release worker"
        step(f"retire the per-instance dev worker {folder} ({version or 'unknown version'}, {why}): "
             f"rename it to {target.name}")
        if not dry_run:
            if os.path.lexists(target):
                raise SetupError("DEV_WORKER_RETIRE", f"{target} already exists", "rename or remove it, then re-run")
            try:
                folder.rename(target)
            except OSError as error:
                raise SetupError("DEV_WORKER_RETIRE", f"could not rename the stale dev worker {folder}: {error}",
                                 "close Altium (it may hold the folder), then re-run `etch setup`") from None
        retired.append({"folder": str(folder), "version": version, "renamed_to": str(target)})
    return retired


def _roots(args: argparse.Namespace, result: dict, *, log: Callable[[str], None], step: Callable[[str], None]) -> dict:
    """``--add-root`` / ``--remove-root``: edit the plugin's allowedRoots (etch_host_config)."""
    from . import etch_host_config
    if any(getattr(args, name, None) for name in ("connect", "allow_remote", "revoke_remote", "plugin_zip")):
        raise SetupError("SETUP_ARGS_CONFLICT", "--add-root/--remove-root run alone", "run the other setup step separately")
    try:
        result["roots"] = etch_host_config.change_roots(list(args.add_root or []), list(args.remove_root or []),
                                                        instance_id=_instance(args), dry_run=bool(args.dry_run), log=log, step=step)
    except etch_host_config.HostConfigError as error:
        raise SetupError(error.code, str(error).split(": ", 1)[-1], error.hint) from None
    result["status"] = "dry-run" if args.dry_run else result["roots"]["status"]
    if not args.dry_run and result["status"] == "written":
        result["exit_code"] = UNCONFIRMED_EXIT
    return result


def _install_and_configure(args: argparse.Namespace, altium: AltiumInstall, result: dict, *, receipt: dict,
                           from_source: bool, dry: bool, running: bool, log: Callable[[str], None],
                           step: Callable[[str], None], doctor: Callable[[], list[dict]] | None,
                           script_runner: Callable, cleanup: list[Path]) -> dict:
    from .etch_ops import active_bar_advisory, format_doctor
    if from_source:
        step(f"build the plugin from {TOOL_ROOT} against {altium.system} ({product.BUILD_SCRIPT})")
        # A dry run shows and hashes the folder the real run would deploy (the same pick as after the build).
        source_root, build_output = TOOL_ROOT, plugin_build_output(TOOL_ROOT)
        if not dry:
            check_source_root(TOOL_ROOT, allow_writable=bool(getattr(args, "allow_writable_source", False)), log=log)
            # Refuse before the (long) build, not after it: the build output is a new DLL, so it is always installed.
            if running:
                raise SetupError("ALTIUM_RUNNING", "Altium must be closed to register the plugin built from source",
                                 "close Altium (File > Exit), then re-run `etch setup --from-source`")
            build_output = build_from_source(altium, script_runner=script_runner)
        new_hash = _sha256(build_output / product.PLUGIN_DLL) if (build_output / product.PLUGIN_DLL).is_file() else None
        payload = {name: _sha256(path) for name, path in installed_payload_sources(source_root, build_output).items()
                   if path.is_file()}
    else:
        manifest, unpacked = verify_package(Path(args.plugin_zip), expected_sha256=args.sha256, extract=not dry,
                                            allow_unverified=bool(getattr(args, "allow_unverified", False)), log=log)
        if unpacked is not None:
            cleanup.append(unpacked)
        source_root = unpacked or Path(args.plugin_zip).with_suffix("")      # dry run: nothing unpacked
        build_output = source_root / "bin"
        new_hash = manifest["files"].get(f"bin/{product.PLUGIN_DLL}", {}).get("sha256")
        payload = {name: manifest["files"].get(relative, {}).get("sha256") for name, relative in INSTALLED_PAYLOAD.items()}
        compatibility, differing = module_compatibility(manifest.get("altium_modules") or {}, Path(altium.system))
        result["package"] = {"etch_version": manifest.get("etch_version"), "altium_versions": manifest.get("altium_versions"),
                             "compatibility": compatibility, "differing_modules": differing[:10]}
        log(f"package: etch {manifest.get('etch_version')} built for Altium "
            f"{', '.join(manifest.get('altium_versions') or ['?'])}; modules {compatibility}")
        if compatibility == "unknown" and not args.force:
            raise SetupError("PACKAGE_ALTIUM_UNKNOWN", "the package carries no Altium module stamp, so its fit "
                             "with this Altium cannot be checked", "use a package from `etch plugin package`, "
                             "--from-source, or --force")
        if compatibility == "mismatch":
            # One release serves every supported Altium: it compiles against the oldest one, so on a later Altium
            # the modules differ by design. The plugin checks each action's Altium API at load (incompatible ones
            # are hidden), and writes wait for a qualification record (`etch upgrade check`, the maintainer list).
            log(f"note: this Altium differs from the build's Altium ({len(differing)} modules); etch checks each "
                "action against it when Altium loads, and writes wait for `etch upgrade check` or the maintainer list")
    up_to_date = bool(new_hash and receipt.get("dll_sha256") == new_hash and receipt.get("status") == "installed"
                      and Path(str(receipt.get("extension_root", ""))).is_dir()
                      and receipt_targets(receipt, altium))
    if up_to_date:
        # The receipt alone is not enough: `etch dev install` re-points Altium at a dev build without touching it.
        active, why = registered_plugin(Path(str(altium.extension_root)) / "ExtensionsRegistry.xml")
        if active is None:
            log(f"cannot check which etch build Altium loads ({why}); trusting the install receipt")
        elif not _same_folder(active, str(receipt.get("extension_root", ""))):
            log(f"Altium loads {active or 'no etch plugin'}, not the installed release {receipt.get('extension_root')}; "
                "reinstalling the package")
            result["plugin_registration"] = {"active": active, "receipt": receipt.get("extension_root")}
            up_to_date = False
    if up_to_date:
        # The plugin DLL alone is not the release: a rebuild can change only the worker, the dialog policy, ...
        stale = installed_payload_differs(Path(str(receipt.get("extension_root", ""))), payload)
        if stale:
            log(f"installed release {receipt.get('extension_root')} differs from the package ({', '.join(stale)}); "
                "reinstalling the package")
            result["payload_differs"] = stale
            up_to_date = False
    if up_to_date and not args.force:
        log(f"plugin {new_hash[:12]} already installed at {receipt.get('extension_root')}; skipping (--force reinstalls)")
    else:
        if running and not dry:
            raise SetupError("ALTIUM_RUNNING", "Altium must be closed to register the plugin",
                             "close Altium (File > Exit), then re-run `etch setup`")
        user, why = choose_runtime_user(getattr(args, "runtime_user", None), runtime_facts())
        result["runtime_user"] = user
        log(f"runtime user (gets the plugin credentials and the listener): {user} ({why})")
        arguments = ["-SourceRoot", str(source_root), "-BuildOutput", str(build_output),
                     "-AltiumExtensionRoot", str(altium.extension_root), "-ReceiptPath", product.INSTALL_RECEIPT,
                     "-RuntimeUser", user]
        step(f"register the plugin: {product.INSTALL_SCRIPT} {' '.join(arguments)}")
        if not dry:
            result["install"] = script_runner(source_root / product.INSTALL_SCRIPT, arguments)
    # A per-instance dev worker staged by `etch dev reload` wins over the release's worker: retire every one that is
    # older than the release or not byte-identical to the release worker.
    release_version = __version__ if from_source else (result.get("package") or {}).get("etch_version")
    if retired := retire_stale_dev_workers(release_version, dry_run=dry, step=step,
                                           release_worker_sha256=payload.get(product.WORKER_DLL)):
        result["retired_dev_workers"] = retired
        if running and up_to_date:
            log("restart Altium to load the release worker in place of the retired dev worker(s)")
    # Start Altium, wait for the listener, write config, doctor.
    instance = _instance(args)
    if not running or not up_to_date:
        if args.no_start:
            step(f"start Altium yourself ({altium.executable}); then run `etch doctor`")
        else:
            step(f"start Altium: {altium.executable}")
            if not dry:
                start_altium(altium)
    step(f"wait up to {args.wait:g} s for the listener ({etch_platform.server_config_path(instance)})")
    url = None if dry else wait_listener(instance, 0 if args.no_start else args.wait)
    result["listener"] = url
    changed, diff = write_local_config(etch_platform.config_file(), instance_id=instance, dry_run=dry)
    if changed:
        step("write the etch config (mode local; the token stays in the plugin's server.json):\n" + diff.rstrip())
    if not dry and doctor is not None and (url or args.no_start):
        checks = doctor()
        result["doctor"] = checks
        for line in format_doctor(checks):
            log(line)
    if (row := path_check()) and row[0] != "ok":
        log(f"WARNING: {row[2]}; {row[3]}")
    log("next: connect an MCP client - `etch mcp install --client claude-code` (or claude-desktop / generic)")
    if advisory := active_bar_advisory(result.get("doctor") or []):
        log(advisory)
    result["status"] = "planned" if dry else ("ready" if url else "installed; start Altium, then run `etch doctor`")
    return result


def _user_config_only(args: argparse.Namespace, result: dict, *, step: Callable[[str], None]) -> dict:
    """``--user-config-only``: write ``"mode": "local"`` into THIS user's etch config and nothing else. The installer
    runs it un-elevated as the user who started setup, so an over-the-shoulder admin elevation (another account) does
    not leave the config only in the admin's profile. Needs no server.json and touches neither Altium nor the plugin."""
    instance = _instance(args)
    changed, diff = write_local_config(etch_platform.config_file(), instance_id=instance, dry_run=bool(args.dry_run))
    if changed:
        step("write the etch config (mode local; the token stays in the plugin's server.json):\n" + diff.rstrip())
    result["status"] = "planned" if args.dry_run else "configured"
    return result


def _configure_only(args: argparse.Namespace, altium: AltiumInstall, result: dict, *, log: Callable[[str], None],
                    step: Callable[[str], None], doctor: Callable[[], list[dict]] | None) -> dict:
    """``--skip-plugin``: the plugin is already installed (e.g. by `etch dev install`); only find its
    listener, write the config and run doctor. Never installs, starts or stops anything."""
    from .etch_ops import active_bar_advisory, format_doctor
    instance = _instance(args)
    server = etch_platform.server_config_path(instance)
    if not server.is_file():
        raise SetupError("PLUGIN_NOT_INSTALLED", f"no plugin config at {server}",
                         "install the plugin: etch setup --plugin-zip <zip> (or --from-source); then start Altium once")
    url = etch_platform.listener_facts(server).get("url")
    log(f"plugin listener: {url} ({server})")
    changed, diff = write_local_config(etch_platform.config_file(), instance_id=instance, dry_run=bool(args.dry_run))
    if changed:
        step("write the etch config (mode local; the token stays in the plugin's server.json):\n" + diff.rstrip())
    result["listener"] = url
    if not args.dry_run and doctor is not None:
        result["doctor"] = doctor()
        for line in format_doctor(result["doctor"]):
            log(line)
    log("next: connect an MCP client - `etch mcp install --client claude-code` (or claude-desktop / generic)")
    if advisory := active_bar_advisory(result.get("doctor") or []):
        log(advisory)
    result["status"] = "planned" if args.dry_run else "configured"
    return result


def uninstall(args: argparse.Namespace, *, log: Callable[[str], None] = print, builds: list[dict[str, str]] | None = None,
              script_runner: Callable = run_script, running: bool | None = None) -> dict:
    """Remove the plugin's ExtensionsRegistry.xml entry (backup kept); ``--remove-releases`` also deletes
    its release folders. The etch config and the plugin's ProgramData config stay unless ``--remove-settings``."""
    if not etch_platform.is_windows():
        raise SetupError("WINDOWS_ONLY", "the plugin is removed on the Windows machine running Altium", "")
    altium = choose_altium(detect_altium(builds), args.altium)
    if altium.extension_root is None:
        raise SetupError("EXTENSIONS_NOT_FOUND", f"no ExtensionsRegistry.xml for {altium.label()}", "")
    running = altium_running() if running is None else running
    if running and not args.dry_run:
        raise SetupError("ALTIUM_RUNNING", "Altium must be closed to remove the plugin", "close Altium (File > Exit)")
    arguments = ["-AltiumExtensionRoot", altium.extension_root] + (["-RemoveReleases"] if args.remove_releases else [])
    if args.dry_run:
        arguments.append("-WhatIf")
    log(f"{'would remove' if args.dry_run else 'removing'} the etch plugin from {altium.label()}")
    result = script_runner(etch_resources.path(UNINSTALL_SCRIPT), arguments)
    if getattr(args, "remove_settings", False):
        removed = remove_settings(dry_run=bool(args.dry_run), log=log)
        if isinstance(result, dict):
            result["removed_settings"] = removed
    return result


def settings_folders(env: Mapping[str, str] | None = None) -> list[Path]:
    """What ``etch uninstall --remove-settings`` deletes: the plugin's config root (%ProgramData%\\Etch\\Plugin:
    server.json, credentials, allowed roots) and this user's etch config folder. A config named by ``ETCH_CONFIG``
    is never removed (its folder may hold anything)."""
    env = os.environ if env is None else env
    folders = [etch_platform.plugin_root(env)]
    if not env.get("ETCH_CONFIG"):
        folders.append(etch_platform.config_dir(env))
    return folders


def remove_settings(*, env: Mapping[str, str] | None = None, dry_run: bool = False,
                    log: Callable[[str], None] = print) -> list[str]:
    """Delete :func:`settings_folders`. A link or junction is refused (nothing is deleted through it)."""
    folders = settings_folders(env)
    for folder in folders:
        if folder.is_symlink() or (hasattr(os.path, "isjunction") and os.path.isjunction(folder)):
            raise SetupError("SETTINGS_LINK", f"{folder} is a link or junction; nothing was removed",
                             "remove the link yourself, then re-run `etch uninstall --remove-settings`")
    removed = []
    for folder in folders:
        if not folder.exists():
            continue
        log(f"{'would remove' if dry_run else 'removing'} settings {folder}")
        if not dry_run:
            shutil.rmtree(folder)
        removed.append(str(folder))
    return removed


def add_arguments(sub: Any) -> None:
    """Register ``setup``, ``uninstall`` and ``plugin package`` on the etch subparsers."""
    setup_p = sub.add_parser("setup", help="Install/repair the etch plugin on this Altium machine and configure local mode")
    setup_p.add_argument("--plugin-zip", help="prebuilt plugin package (etch plugin package / release asset)")
    setup_p.add_argument("--sha256", help="expected sha256 of --plugin-zip from a trusted channel (default: the digest "
                                           "shipped with this etch release; a .sha256 file next to the zip is not trusted)")
    setup_p.add_argument("--allow-unverified", action="store_true",
                         help="DEV ONLY: accept a --plugin-zip that is not authenticated (own builds; prints a warning)")
    setup_p.add_argument("--from-source", action="store_true", help="build the plugin with the .NET 8 SDK against the detected Altium")
    setup_p.add_argument("--allow-writable-source", action="store_true",
                         help="DEV ONLY: with --from-source, build and install from a tree a non-admin can change "
                              "(prints a warning)")
    setup_p.add_argument("--altium", help="Altium version prefix or install folder when several are installed")
    setup_p.add_argument("--runtime-user", metavar="DOMAIN\\USER",
                         help="the Windows account that runs Altium (gets the plugin credentials); default: the invoking "
                              "user, refused when that is ambiguous")
    setup_p.add_argument("--skip-plugin", action="store_true",
                         help="plugin already installed: only find its listener, write the config and run doctor")
    setup_p.add_argument("--no-start", action="store_true", help="do not start Altium after installing")
    setup_p.add_argument("--user-config-only", action="store_true",
                         help="only write this user's etch config (mode local); no plugin, Altium or doctor. The "
                              "installer runs it as the user who started setup when an admin account elevates it")
    setup_p.add_argument("--wait", type=float, default=240.0, help="seconds to wait for the plugin listener (default 240)")
    setup_p.add_argument("--force", action="store_true", help="reinstall even when up to date / accept a package without a module stamp")
    setup_p.add_argument("--allow-remote", action="append", metavar="ADDRESS_OR_CIDR",
                         help="host: serve the plugin over https to this client address/CIDR (repeatable); "
                              "prints the connection line for `etch setup --connect`")
    setup_p.add_argument("--allow-broad-remote", action="store_true",
                         help="with --allow-remote: accept client blocks wider than /8 (deliberate only)")
    setup_p.add_argument("--rotate-credentials", action="store_true",
                         help="with --allow-remote or --revoke-remote: new bearer token and signing secret; old connection "
                              "lines stop working, clients must run --connect again (works with --dry-run)")
    setup_p.add_argument("--renew-certificate", action="store_true",
                         help="with --allow-remote: replace the host TLS certificate now (even if it is still valid), "
                              "then remove the old one; every client must run --connect again (works with --dry-run)")
    setup_p.add_argument("--revoke-remote", nargs="*", action="extend", metavar="ADDRESS_OR_CIDR",
                         help="host: remove these clients from the listener allowlist and firewall rule; with --all every "
                              "remote client (back to loopback only, credentials rotated)")
    setup_p.add_argument("--all", action="store_true", help="with --revoke-remote: revoke every remote client")
    setup_p.add_argument("--add-root", action="append", metavar="DIR",
                         help="host: allow artifact transfer and actions under this folder (validated, applies without restart)")
    setup_p.add_argument("--remove-root", action="append", metavar="DIR", help="host: stop allowing this folder")
    setup_p.add_argument("--listen-address", help="with --allow-remote: this host's IP to listen on (default: the route to the client)")
    setup_p.add_argument("--port", type=int, help="with --allow-remote: listener port (default: the current one, else 8766)")
    setup_p.add_argument("--connect", metavar="LINE",
                         help="client: store the connection line printed by `etch setup --allow-remote` (pinned certificate) and run doctor; "
                              "`-` reads it from stdin (recommended: keeps the credentials out of shell history)")
    setup_p.add_argument("--dry-run", action="store_true", help="detect and print the plan; change nothing")
    setup_p.add_argument("--json", action="store_true")
    uninstall_p = sub.add_parser("uninstall", help="Remove the etch plugin registration from Altium (backup kept)")
    uninstall_p.add_argument("--altium")
    uninstall_p.add_argument("--remove-releases", action="store_true", help="also delete the plugin's release folders")
    uninstall_p.add_argument("--remove-settings", action="store_true",
                             help="also delete the plugin settings (%%ProgramData%%\\Etch\\Plugin) and this user's etch config "
                                  "folder (default: kept for a reinstall)")
    uninstall_p.add_argument("--dry-run", action="store_true")
    uninstall_p.add_argument("--json", action="store_true")
    plugin_p = sub.add_parser("plugin", help="Plugin packaging: `etch plugin package` builds a prebuilt plugin zip")
    plugin_sub = plugin_p.add_subparsers(dest="plugin_command", required=True)
    package_p = plugin_sub.add_parser("package", help="Zip the built plugin with a manifest (etch version, Altium modules, sha256)")
    package_p.add_argument("--output", help=f"zip path (default dist/{product.PACKAGE_PREFIX}-<version>.zip)")
    package_p.add_argument("--build-output", help=f"folder with the built DLLs (default {product.PLUGIN_BUILD_OUTPUT})")
    package_p.add_argument("--stamp", help=f"native build stamp (default {product.PLUGIN_STAMP_OUTPUT})")
    package_p.add_argument("--altium-version", help="Altium version the DLLs were built against (default: detected on Windows)")
    package_p.add_argument("--release", action="store_true",
                           help="release asset: refuse binaries with the test-only approval channel (build -Release first)")

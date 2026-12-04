"""Check the inputs of the Windows installer before anything is bundled (scripts/build-installer.ps1 runs this).

Refuses, with a reason, unless:
- the wheel and the plugin zip carry the release version in their names;
- the wheel embeds the plugin zip's digest (etch_for_altium/release-pin.json, stamped by the release workflow)
  and that digest and version match the zip byte for byte;
- each file has its attestation sidecar (<file>.attestation.jsonl, from `gh attestation download`) and the
  sidecar names that file's sha256 as a subject.

The sidecar check here is structural (right file, right digest). build-installer.ps1 then verifies the
signatures with `gh attestation verify --bundle <sidecar> --repo <owner>/<repo>`; both must pass.
Prints a JSON summary on success; exit code 1 and `REFUSED <CODE>: <reason>` on stderr otherwise.
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import json
import re
import sys
import zipfile
from pathlib import Path

PIN_MEMBER = "etch_for_altium/release-pin.json"
SIDECAR_SUFFIX = ".attestation.jsonl"
VERSION_RE = re.compile(r"^\d+\.\d+\.\d+$")
REQUIREMENTS = Path(__file__).resolve().parents[1] / "windows" / "installer" / "requirements-installer.txt"
PINNED_RE = re.compile(r"^([A-Za-z0-9][A-Za-z0-9._-]*)==([0-9][A-Za-z0-9.+!-]*)((?:\s+--hash=sha256:[0-9a-f]{64})+)$")


class Refused(Exception):
    def __init__(self, code: str, reason: str) -> None:
        super().__init__(f"{code}: {reason}")
        self.code = code


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def sidecar_for(path: Path) -> Path:
    return path.with_name(path.name + SIDECAR_SUFFIX)


def read_pin(wheel: Path) -> dict:
    try:
        with zipfile.ZipFile(wheel) as archive:
            names = set(archive.namelist())
            if PIN_MEMBER not in names:
                raise Refused("DIGEST_MISSING", f"{wheel.name} has no {PIN_MEMBER}: it was not built by the release "
                                                "workflow (scripts/stamp_release_pin.py), so it pins no plugin zip")
            pin = json.loads(archive.read(PIN_MEMBER))
    except zipfile.BadZipFile as exc:
        raise Refused("WHEEL_INVALID", f"{wheel.name} is not a zip: {exc}") from exc
    if not isinstance(pin, dict) or not re.fullmatch(r"[0-9a-f]{64}", str(pin.get("sha256", ""))):
        raise Refused("DIGEST_MISSING", f"{PIN_MEMBER} in {wheel.name} has no sha256")
    return pin


def statement_digests(sidecar: Path) -> set[str]:
    """sha256 subjects of every in-toto statement in a `gh attestation download` JSON-lines file."""
    digests: set[str] = set()
    for number, line in enumerate(sidecar.read_text(encoding="utf-8").splitlines(), 1):
        if not line.strip():
            continue
        try:
            bundle = json.loads(line)
            envelope = bundle.get("dsseEnvelope") or bundle.get("dsse_envelope") or {}
            statement = json.loads(base64.b64decode(envelope["payload"]))
            for subject in statement.get("subject") or []:
                value = (subject.get("digest") or {}).get("sha256")
                if value:
                    digests.add(str(value).lower())
        except (ValueError, KeyError, TypeError, AttributeError) as exc:
            raise Refused("ATTESTATION_INVALID", f"{sidecar.name} line {number} is not a sigstore bundle with an "
                                                 f"in-toto statement ({exc})") from exc
    return digests


def check_attested(path: Path, digest: str) -> Path:
    sidecar = sidecar_for(path)
    if not sidecar.is_file() or sidecar.stat().st_size == 0:
        raise Refused("ATTESTATION_MISSING", f"no attestation sidecar {sidecar.name} next to {path.name}: run "
                                             f"`gh attestation download {path.name} --repo <owner>/<repo>` and save "
                                             f"it as {sidecar.name}")
    if digest not in statement_digests(sidecar):
        raise Refused("ATTESTATION_MISMATCH", f"{sidecar.name} does not attest {path.name} (sha256 {digest})")
    return sidecar


def normalize(name: str) -> str:
    return re.sub(r"[-_.]+", "-", name).lower()


def wheel_dependencies(wheel: Path) -> set[str]:
    """Names of the wheel's unconditional runtime dependencies (Requires-Dist without an extra marker)."""
    with zipfile.ZipFile(wheel) as archive:
        metadata = [name for name in archive.namelist() if name.endswith(".dist-info/METADATA")]
        if len(metadata) != 1:
            raise Refused("METADATA_MISSING", f"{wheel.name} has no single .dist-info/METADATA")
        text = archive.read(metadata[0]).decode("utf-8")
    names = set()
    for line in text.splitlines():
        if line.startswith("Requires-Dist:"):
            requirement, _, marker = line[len("Requires-Dist:"):].partition(";")
            if "extra" not in marker:
                names.add(normalize(re.match(r"\s*([A-Za-z0-9._-]+)", requirement).group(1)))
    return names


def check_requirements(wheel: Path, requirements: Path = REQUIREMENTS) -> dict[str, str]:
    """Every dependency the installer bundles is pinned by exact version AND sha256 (pip --require-hashes), and
    every unconditional dependency of the wheel is in the file: nothing is resolved from PyPI by range."""
    if not requirements.is_file():
        raise Refused("REQUIREMENTS_MISSING", f"{requirements} not found")
    pins: dict[str, str] = {}
    for raw in requirements.read_text(encoding="utf-8").splitlines():
        line = raw.split(" #", 1)[0].strip()
        if not line or line.startswith("#"):
            continue
        match = PINNED_RE.fullmatch(line)
        if not match:
            raise Refused("REQUIREMENT_UNPINNED", f"{requirements.name}: {line!r} needs name==version --hash=sha256:<64 hex>")
        pins[normalize(match.group(1))] = match.group(2)
    missing = sorted(wheel_dependencies(wheel) - set(pins))
    if missing:
        raise Refused("DEPENDENCY_UNPINNED", f"{wheel.name} depends on {', '.join(missing)}, which {requirements.name} does not pin")
    return pins


def check(version: str, wheel: Path, plugin_zip: Path, requirements: Path = REQUIREMENTS) -> dict:
    if not VERSION_RE.fullmatch(version):
        raise Refused("VERSION_INVALID", f"version {version!r} is not X.Y.Z")
    for path, expected in ((wheel, f"etch_for_altium-{version}-py3-none-any.whl"),
                           (plugin_zip, f"etch-plugin-{version}.zip")):
        if path.name != expected:
            raise Refused("NAME_MISMATCH", f"{path.name} is not {expected}")
        if not path.is_file():
            raise Refused("INPUT_MISSING", f"{path} not found")
    zip_sha = sha256(plugin_zip)
    pin = read_pin(wheel)
    if pin["sha256"] != zip_sha:
        raise Refused("DIGEST_MISMATCH", f"{wheel.name} pins sha256 {pin['sha256']}, but {plugin_zip.name} is {zip_sha}")
    if pin.get("etch_version") != version:
        raise Refused("DIGEST_MISMATCH", f"{wheel.name} pins a zip of etch {pin.get('etch_version')}, not {version}")
    pins = check_requirements(wheel, requirements)
    wheel_sha = sha256(wheel)
    wheel_sidecar = check_attested(wheel, wheel_sha)
    zip_sidecar = check_attested(plugin_zip, zip_sha)
    return {"version": version,
            "wheel": {"name": wheel.name, "sha256": wheel_sha, "attestation": wheel_sidecar.name},
            "plugin_zip": {"name": plugin_zip.name, "sha256": zip_sha, "attestation": zip_sidecar.name,
                           "pinned_by_wheel": True},
            "dependencies": pins}


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--version", required=True)
    parser.add_argument("--wheel", required=True, type=Path)
    parser.add_argument("--plugin-zip", required=True, type=Path)
    parser.add_argument("--requirements", type=Path, default=REQUIREMENTS,
                        help="hash-pinned dependencies (default windows/installer/requirements-installer.txt)")
    args = parser.parse_args(argv)
    try:
        result = check(args.version, args.wheel, args.plugin_zip, args.requirements)
    except Refused as exc:
        print(f"REFUSED {exc}", file=sys.stderr)
        return 1
    print(json.dumps(result, indent=2))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

"""Release check (installer.yml): is the installer's update signature good for the etch it installs?

usage: python -I scripts/check_update_signature.py --installer etch-for-altium-setup-X.Y.Z.exe
           --signature etch-for-altium-setup-X.Y.Z.exe.sig --public-pem <public key derived from the signing secret>

Exit 0 only when
  1. the shipped config/update-signing-key.pub is not the placeholder and is an Ed25519 public key,
  2. it is the same key as --public-pem (derived from the ETCH_UPDATE_SIGNING_KEY secret), so the installed etch will
     accept what this workflow signs, and
  3. the .sig (base64 of the 64-byte signature) verifies over the installer bytes with the shipped key.
It uses etch's own verifier (src/etch_for_altium/ed25519_verify.py), the code the updater runs. Prints no key material
beyond the public key's sha256.
"""
from __future__ import annotations

import argparse
import hashlib
import sys
from pathlib import Path

TOOL_ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(TOOL_ROOT / "src"))

from etch_for_altium import ed25519_verify, etch_update  # noqa: E402


def check(installer: Path, signature: Path, public_pem: Path, shipped: Path | None = None) -> str:
    """The shipped key's sha256 on success; SystemExit with the reason otherwise."""
    shipped = shipped or TOOL_ROOT / etch_update.KEY_RESOURCE
    try:
        key = etch_update.load_public_key(shipped.read_text(encoding="utf-8"))
    except etch_update.UpdateError as exc:
        raise SystemExit(f"{shipped}: {exc.code}: {exc} (put the public key of the signing secret there, "
                         "docs/RELEASING.md \"Update signing key\")") from None
    try:
        derived = ed25519_verify.public_key_from_pem(public_pem.read_text(encoding="utf-8"))
    except ValueError as exc:
        raise SystemExit(f"the signing secret is not an Ed25519 key: {exc}") from None
    if derived != key:
        raise SystemExit(f"the ETCH_UPDATE_SIGNING_KEY secret does not belong to the shipped {etch_update.KEY_RESOURCE}: "
                         "an installed etch would refuse this installer")
    try:
        raw = etch_update.decode_signature(signature.read_bytes())
    except etch_update.UpdateError as exc:
        raise SystemExit(str(exc)) from None
    with installer.open("rb") as handle:
        ok = ed25519_verify.verify_chunks(key, iter(lambda: handle.read(1 << 20), b""), raw)
    if not ok:
        raise SystemExit(f"the signature in {signature.name} does not verify over {installer.name}")
    return hashlib.sha256(key).hexdigest()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--installer", type=Path, required=True)
    parser.add_argument("--signature", type=Path, required=True)
    parser.add_argument("--public-pem", type=Path, required=True)
    args = parser.parse_args(argv)
    fingerprint = check(args.installer, args.signature, args.public_pem)
    print(f"update signature OK: {args.installer.name} (shipped key sha256 {fingerprint})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

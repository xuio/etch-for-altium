#!/bin/sh
# Maintainer step (docs/ALTIUM-UPDATES.md "Signed binding updates"): sign etch-native-bindings.json with the update key.
#
#   scripts/sign-native-bindings.sh <private key file> <etch-native-bindings.json>
#
# Writes <file>.sig next to it (one line: base64 of the raw 64-byte Ed25519 signature over the exact JSON bytes), then
# checks it with etch's own verifier against the shipped config/update-signing-key.pub. Run it on the machine that holds
# the private key; the key never leaves it and nothing here prints key material.
set -eu
key=$1
file=$2
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
openssl pkeyutl -sign -rawin -inkey "$key" -in "$file" | base64 | tr -d '\n' > "$file.sig"
PYTHONPATH="$root/src" python3 -c '
import sys
from pathlib import Path
from etch_for_altium import etch_native_bindings, etch_update
doc = etch_native_bindings.verify(Path(sys.argv[1]).read_bytes(), etch_native_bindings.signature_bytes(Path(sys.argv[2]).read_bytes()), etch_update.load_public_key())
print("signed: serial %s, Altium %s" % (doc["serial"], ", ".join(sorted(b["altium_version"] for b in doc["builds"].values()))))
' "$file" "$file.sig"

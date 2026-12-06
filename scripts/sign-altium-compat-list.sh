#!/bin/sh
# Maintainer step (docs/RELEASING.md "Known-good Altium list"): sign etch-altium-compat.json with the update key.
#
#   scripts/sign-altium-compat-list.sh <private key file> <etch-altium-compat.json>
#
# Writes <list>.sig next to the list (one line: base64 of the raw 64-byte Ed25519 signature over the exact JSON
# bytes), then checks it with etch's own verifier against the shipped config/update-signing-key.pub. Run it on the
# machine that holds the private key; the key never leaves it and nothing here prints key material.
set -eu
key=$1
list=$2
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
public=$(mktemp)
trap 'rm -f "$public"' EXIT
openssl pkeyutl -sign -rawin -inkey "$key" -in "$list" | base64 | tr -d '\n' > "$list.sig"
openssl pkey -in "$key" -pubout -out "$public"
python3 -I "$root/scripts/check_update_signature.py" --installer "$list" --signature "$list.sig" --public-pem "$public"
PYTHONPATH="$root/src" python3 -c '
import sys
from pathlib import Path
from etch_for_altium import etch_compat, etch_update
doc = etch_compat.verify_list(Path(sys.argv[1]).read_bytes(), etch_compat._signature_bytes(Path(sys.argv[2]).read_bytes()), etch_update.load_public_key())
print("signed: serial %s, %d entries" % (doc["serial"], len(doc["entries"])))
' "$list" "$list.sig"

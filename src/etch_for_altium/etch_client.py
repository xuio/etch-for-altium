from __future__ import annotations

"""Client construction shared by the `etch` CLI and the daily helpers: one ManagedBridge from CLI args."""

import argparse
import json
from pathlib import Path
import sys

from .etch_product import env_get
from .managed_bridge import ManagedBridge


def _bridge(args: argparse.Namespace, **options) -> ManagedBridge:
    """Build the client from CLI args; ``options`` are extra ManagedBridge fields (waits, callbacks)."""
    url=args.url;token=env_get("ETCH_TOKEN","");hmac_secret=options.pop("hmac_secret",None) or env_get("ETCH_HMAC_SECRET")
    if "ca_file" not in options and env_get("ETCH_CA_FILE"):options["ca_file"]=env_get("ETCH_CA_FILE")
    if args.token_file:token=Path(args.token_file).expanduser().read_text(encoding="utf-8-sig").strip()
    config_path=Path(args.config) if args.config else None
    if config_path and config_path.exists():
        from .etch_platform import read_server_config
        data=read_server_config(config_path)
        token=token or data.get("bearerToken") or data.get("token","")
        hmac_secret=hmac_secret or data.get("hmacSecret")
        if not args.url_explicit:
            if data.get("prefixes"):url=str(data["prefixes"][0]).rstrip("/")
            elif data.get("host") and data.get("port"):url=f"http://{data['host']}:{data['port']}"
    if not token:raise ValueError("set ETCH_TOKEN, --token-file, or a server config containing bearerToken")
    wait=getattr(args,"wait_timeout",None)
    if "wait_timeout_s" not in options and hasattr(args,"wait_timeout"):options["wait_timeout_s"]=wait
    return ManagedBridge(url,token,args.timeout,hmac_secret,**options)


def _print(value: object) -> None: print(json.dumps(value,indent=2,default=str))


def url_given(argv: list[str] | None) -> bool:
    """True when the command line names --url (as ``--url V`` or ``--url=V``); None means sys.argv."""
    return any(value == "--url" or value.startswith("--url=") for value in (sys.argv[1:] if argv is None else argv))

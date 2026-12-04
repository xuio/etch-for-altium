from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import sys

from .etch_product import env_get, env_has
from .managed_bridge import ManagedBridge, ManagedBridgeError


def _params(args: argparse.Namespace) -> dict:
    raw=Path(args.params_file).read_text(encoding="utf-8-sig") if args.params_file else args.params
    value=json.loads(raw)
    if not isinstance(value,dict):raise ValueError("params must decode to an object")
    return value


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


def main(argv: list[str] | None = None) -> int:
    parser=argparse.ArgumentParser(prog="etch-for-altium",description="Portable client for the in-process managed Altium API")
    default_url=env_get("ETCH_URL","http://127.0.0.1:8766")
    parser.add_argument("--url",default=default_url);parser.add_argument("--token-file",default=env_get("ETCH_TOKEN_FILE"));parser.add_argument("--config",default=env_get("ETCH_SERVER_CONFIG"));parser.add_argument("--timeout",type=float,default=float(env_get("ETCH_TIMEOUT","30")),help="per-request socket timeout in seconds")
    parser.add_argument("--wait-timeout",type=float,default=None,help="cap on how long to wait for a job (default: until it finishes)")
    sub=parser.add_subparsers(dest="command",required=True)
    for command in ("health","ready","capabilities","openapi","activity","recovery"):sub.add_parser(command)
    events=sub.add_parser("events");events.add_argument("--after",type=int,default=0)
    idle=sub.add_parser("wait-idle");idle.add_argument("--timeout-ms",type=int,default=30000);idle.add_argument("--stable-ms",type=int,default=250)
    for command in ("call","submit"):
        item=sub.add_parser(command);item.add_argument("action");item.add_argument("--params",default="{}");item.add_argument("--params-file");item.add_argument("--idempotency-key")
    job=sub.add_parser("job");job.add_argument("id");job.add_argument("--wait",action="store_true")
    cancel=sub.add_parser("cancel");cancel.add_argument("id")
    replay=sub.add_parser("replay");replay.add_argument("id");replay.add_argument("--idempotency-key",required=True)
    artifacts=sub.add_parser("artifacts");artifacts.add_argument("id")
    download=sub.add_parser("download");download.add_argument("id");download.add_argument("artifact_id");download.add_argument("destination",type=Path)
    capture=sub.add_parser("capture-ui");capture.add_argument("destination",type=Path);capture.add_argument("--target",choices=("window","dialog"),default="window");capture.add_argument("--width",type=int,default=1920);capture.add_argument("--height",type=int,default=1200)
    render=sub.add_parser("render-library");render.add_argument("path");render.add_argument("output_directory");render.add_argument("--options",default="{}");render.add_argument("--options-file")
    align=sub.add_parser("plan-model-alignment");align.add_argument("path");align.add_argument("native_output_directory");align.add_argument("host_output_directory",type=Path);align.add_argument("--component",action="append",dest="components");align.add_argument("--policies-file",type=Path);align.add_argument("--report-name",default="model-alignment-review.html")
    args=parser.parse_args(argv);args.url_explicit=url_given(argv) or env_has("ETCH_URL")
    try:
        bridge=_bridge(args)
        if args.command=="health":value=bridge.health()
        elif args.command=="ready":value=bridge.ready()
        elif args.command=="capabilities":value=bridge.capabilities()
        elif args.command=="openapi":value=bridge.openapi()
        elif args.command=="activity":value=bridge.activity()
        elif args.command=="recovery":value=bridge.recovery()
        elif args.command=="events":value=bridge.events(args.after)
        elif args.command=="wait-idle":value=bridge.wait_idle(timeout_ms=args.timeout_ms,stable_ms=args.stable_ms)
        elif args.command=="call":value=bridge.call_job(args.action,_params(args),idempotency_key=args.idempotency_key)
        elif args.command=="submit":value=bridge.submit(args.action,_params(args),idempotency_key=args.idempotency_key)
        elif args.command=="job":value=bridge.wait_job(args.id) if args.wait else bridge.get_job(args.id)
        elif args.command=="cancel":value=bridge.cancel_job(args.id)
        elif args.command=="replay":value=bridge.replay_job(args.id,idempotency_key=args.idempotency_key)
        elif args.command=="artifacts":value=bridge.job_artifacts(args.id)
        elif args.command=="download":value=bridge.download_job_artifact(args.id,args.artifact_id,args.destination)
        elif args.command=="capture-ui":value=bridge.capture_ui(args.destination,target=args.target,width=args.width,height=args.height)
        elif args.command=="render-library":
            raw=Path(args.options_file).read_text(encoding="utf-8-sig") if args.options_file else args.options
            options=json.loads(raw)
            if not isinstance(options,dict):raise ValueError("render options must decode to an object")
            value=bridge.render_library(args.path,args.output_directory,**options)
        elif args.command=="plan-model-alignment":
            policies=json.loads(args.policies_file.read_text(encoding="utf-8-sig")) if args.policies_file else None
            if policies is not None and not isinstance(policies,dict):raise ValueError("alignment policies must decode to an object keyed by footprint name")
            value=bridge.plan_library_model_alignment(args.path,args.native_output_directory,
                args.host_output_directory,components=args.components,policies=policies,
                report_name=args.report_name)
        else:raise AssertionError(args.command)
        _print(value);return 0
    except (ManagedBridgeError,ValueError,RuntimeError,TimeoutError) as exc:
        payload=exc.payload if isinstance(exc,ManagedBridgeError) else {"error":{"code":type(exc).__name__.upper(),"message":str(exc)}}
        print(json.dumps(payload,indent=2,default=str),file=sys.stderr);return 2


if __name__=="__main__":raise SystemExit(main())

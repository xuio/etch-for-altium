from __future__ import annotations
from .etch_product import env_get, env_has

import argparse
import json
from pathlib import Path

from . import ecad_ir
from . import library_ir
from . import library_state


def _module(document):
    if document.get("schema") in {library_state.BUNDLE_SCHEMA, library_state.STATE_SCHEMA,
                                   library_state.PLAN_SCHEMA, library_state.GENERATOR_SCHEMA,
                                   library_state.RECEIPT_SCHEMA, library_state.LAYER_PROFILE_SCHEMA}:
        return library_state
    return library_ir if str(document.get("schema", "")).startswith("org.etch.") and document.get("schema") != ecad_ir.SCHEMA else ecad_ir


def _print(value) -> None:
    print(json.dumps(value, ensure_ascii=False, indent=2, sort_keys=True))


def main(argv=None):
    parser = argparse.ArgumentParser(prog="altium-ir")
    commands = parser.add_subparsers(dest="command", required=True)
    validate_parser = commands.add_parser("validate")
    validate_parser.add_argument("path"); validate_parser.add_argument("--asset-root")
    hash_parser = commands.add_parser("hash"); hash_parser.add_argument("path")
    canonical = commands.add_parser("canonicalize")
    canonical.add_argument("path"); canonical.add_argument("--output")
    diff = commands.add_parser("diff"); diff.add_argument("before"); diff.add_argument("after")
    migration = commands.add_parser("migrate")
    migration.add_argument("path"); migration.add_argument("--output", required=True)
    release = commands.add_parser("plan-release")
    release.add_argument("path"); release.add_argument("--bundle-root", required=True)
    state_plan = commands.add_parser("plan-library")
    state_plan.add_argument("desired"); state_plan.add_argument("observed")
    state_plan.add_argument("--prior-state"); state_plan.add_argument("--allow-delete", action="store_true")
    state_plan.add_argument("--approvals", help="JSON array of exact hash-bound lifecycle approvals")
    state_plan.add_argument("--output")
    state_review = commands.add_parser("review-library-plan")
    state_review.add_argument("plan"); state_review.add_argument("--native-review")
    state_review.add_argument("--output", required=True)
    provider_gate=commands.add_parser("provider-release-gate")
    for name in ("closure","pcblib","schlib","lifecycle","review","rollback","intlib-compile","pcblib-plan","schlib-plan","operator-runbook"):
        provider_gate.add_argument("--"+name,required=True)
    provider_gate.add_argument("--output",required=True)
    provider_gate.add_argument("--cache-dir",help="P4 hash-keyed gate replay cache directory")
    provider_gate.add_argument("--force-live",action="store_true",help="Bypass P4 gate replay and execute live")
    release_compile=commands.add_parser("compile-library-release")
    release_compile.add_argument("draft");release_compile.add_argument("--output",required=True)
    release_apply=commands.add_parser("apply-library-release")
    release_apply.add_argument("manifest");release_apply.add_argument("--journal",required=True)
    release_apply.add_argument("--url",default="http://127.0.0.1:8766");release_apply.add_argument("--token-file")
    state_commit=commands.add_parser("commit-library-state")
    state_commit.add_argument("--root",required=True);state_commit.add_argument("--expected-head");state_commit.add_argument("--message",required=True);state_commit.add_argument("paths",nargs="+")
    copper_plan = commands.add_parser("plan-copper", help="Three-way copper plan (preview, output only): desired/actual/last applied")
    copper_plan.add_argument("--desired", required=True); copper_plan.add_argument("--actual", required=True)
    copper_plan.add_argument("--prior-state", help="Last applied copper resources"); copper_plan.add_argument("--output")
    copper_plan.add_argument("--resolve", action="append", default=[], metavar='ADDRESS=adopt|revert',
                             help='Resolve one drift op, e.g. pcb.copper.net["GND"]=adopt (repeatable)')
    copper_plan.add_argument("--full", action="store_true", help="Print member lists, not only counts")
    args = parser.parse_args(argv)
    if args.command == "plan-copper":
        from . import copper_ir
        resolutions = {}
        for item in args.resolve:
            key, _, value = item.rpartition("=")
            resolutions[key] = value
        load = lambda path: json.loads(Path(path).read_text(encoding="utf-8"))
        result = copper_ir.plan(load(args.desired), load(args.actual), load(args.prior_state) if args.prior_state else None,
                                resolutions)
        if args.output:
            Path(args.output).write_text(json.dumps(result, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        _print(result if args.full else copper_ir.compact_plan(result)); raise SystemExit(0 if result["applicable"] else 1)
    document = ecad_ir.load(args.path) if hasattr(args, "path") else None
    module = _module(document) if document is not None else ecad_ir
    if args.command == "plan-library":
        desired=library_state.load(args.desired);observed=library_state.load(args.observed)
        prior=library_state.load(args.prior_state) if args.prior_state else None
        approvals=library_state.load(args.approvals) if args.approvals else None
        if approvals is not None and not isinstance(approvals,list): raise ValueError("--approvals must contain a JSON array")
        result=library_state.plan(desired,observed,prior,allow_delete=args.allow_delete,approvals=approvals)
        if args.output: library_state.dump(args.output,result)
        _print(result);raise SystemExit(1 if result["blockers"] else 0)
    if args.command == "review-library-plan":
        proposed=library_state.load(args.plan)
        native=library_state.load(args.native_review) if args.native_review else None
        target=Path(args.output);target.parent.mkdir(parents=True,exist_ok=True)
        temporary=target.with_name(target.name+".tmp")
        temporary.write_text(library_state.plan_review_html(proposed,native),encoding="utf-8")
        temporary.replace(target);_print({"output":str(target),"plan_hash":proposed.get("content_hash")});return
    if args.command == "provider-release-gate":
        from .provider_release_gate import evaluate_paths
        result=evaluate_paths(closure_path=Path(args.closure),pcblib_path=Path(args.pcblib),
            schlib_path=Path(args.schlib),lifecycle_path=Path(args.lifecycle),review_path=Path(args.review),
            rollback_path=Path(args.rollback),intlib_compile_path=Path(args.intlib_compile),
            pcblib_plan_path=Path(args.pcblib_plan),schlib_plan_path=Path(args.schlib_plan),
            operator_runbook_path=Path(args.operator_runbook),
            cache_dir=Path(args.cache_dir) if args.cache_dir else None,
            force_live=args.force_live)
        library_state.dump(args.output,result);_print(result);raise SystemExit(0 if result["status"]=="pass" else 1)
    if args.command == "compile-library-release":
        from .library_release import compile_manifest
        result=compile_manifest(json.loads(Path(args.draft).read_text(encoding="utf-8-sig")))
        library_state.dump(args.output,result);_print(result);return
    if args.command == "apply-library-release":
        import os
        from .managed_bridge import ManagedBridge
        from .library_release import execute
        token=env_get("ETCH_TOKEN","")
        if not token and args.token_file:token=Path(args.token_file).read_text(encoding="utf-8-sig").strip()
        if not token:parser.error("ETCH_TOKEN or --token-file is required")
        bridge=ManagedBridge(args.url,token);result=execute(library_state.load(args.manifest),bridge.call_job,journal_path=Path(args.journal));_print(result);return
    if args.command == "commit-library-state":
        from .git_state_backend import GitStateBackend
        backend=GitStateBackend(Path(args.root));initial=backend.initialize();expected=args.expected_head if args.expected_head is not None else initial
        _print(backend.commit([Path(path) for path in args.paths],expected_head=expected,message=args.message));return
    if args.command == "plan-release":
        from .release_manifest import plan_release
        _print(plan_release(Path(args.path), Path(args.bundle_root))); return
    if args.command == "validate":
        report = (module.validate(document, root=args.asset_root) if module in {library_ir,library_state}
                  else module.validate(document, asset_root=args.asset_root)); _print(report)
        raise SystemExit(0 if report["valid"] else 1)
    if args.command == "hash":
        print(module.content_hash(document)); return
    if args.command == "canonicalize":
        document = module.canonical_document(document)
        text = json.dumps(document, ensure_ascii=False, sort_keys=True, indent=2) + "\n"
        if args.output:
            target = Path(args.output); temporary = target.with_name(target.name + ".tmp")
            temporary.write_text(text, encoding="utf-8"); temporary.replace(target)
        else:
            print(text, end="")
        return
    if args.command == "diff":
        before = ecad_ir.load(args.before); after = ecad_ir.load(args.after)
        diff_module = _module(before)
        if diff_module is not _module(after): raise ValueError("cannot diff different IR families")
        result = diff_module.semantic_diff(before, after); _print(result)
        raise SystemExit(1 if result["changed"] else 0)
    if module is library_ir: raise ValueError("library IR 0.1.0 has no older migration input")
    document, changes = ecad_ir.migrate(document); document = ecad_ir.canonical_document(document)
    target = Path(args.output); temporary = target.with_name(target.name + ".tmp")
    temporary.write_text(json.dumps(document, ensure_ascii=False, sort_keys=True, indent=2) + "\n",
                         encoding="utf-8"); temporary.replace(target)
    _print({"output": str(target), "changes": changes, "content_hash": document["content_hash"]})


if __name__ == "__main__":
    main()

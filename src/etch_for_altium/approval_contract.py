from __future__ import annotations

"""Independent Python cross-check for the shared .NET approval tuple.

The .NET core is the decision data plane.  This module deliberately reproduces
the small canonical contract without importing or invoking that implementation.
"""

from copy import deepcopy
import re
import unicodedata
from typing import Any

from .library_state import content_hash


SCHEMA = "org.etch.approval-decision"
VERSION = "1.1.0"
ASSERTION_SCHEMA = "org.etch.approval-principal-assertion"
ASSERTION_VERSION = "1.0.0"
HASH = re.compile(r"^sha256:[0-9a-f]{64}$")
IDENTITY = re.compile(r"^[a-z][a-z0-9._-]{1,31}:[A-Za-z0-9][A-Za-z0-9._@/-]{0,126}$")
DIRECTIVE = re.compile(r"^[^\x00-\x1f\x7f]{1,512}$")
PRINCIPAL_KINDS = {"operator", "llm"}
CHANNELS = {"cli", "mcp", "dashboard", "panel", "agent"}
MODES = {"operator-directed", "autonomous"}
TIERS = {"low", "elevated", "top"}


class ApprovalContractError(ValueError):
    def __init__(self, code: str, message: str):
        super().__init__(message)
        self.code = code


def create_decision(
    plan: dict[str, Any], *, principal_identity: str, principal_kind: str,
    channel: str, mode: str, tier: str, directive_ref: str | None,
    decision_unix_ms: int,
    assertion_hash: str,
) -> dict[str, Any]:
    _require_plan(plan)
    principal_identity = _required(principal_identity, "principal_identity")
    principal_kind = _required(principal_kind, "principal_kind").lower()
    channel = _required(channel, "channel").lower()
    mode = _required(mode, "mode").lower()
    tier = _required(tier, "tier").lower()
    directive_ref = _optional(directive_ref)
    assertion_hash = _qualified(assertion_hash, "assertion_hash")
    required_tier = _required_tier(plan)
    if tier != required_tier:
        raise ApprovalContractError("APPROVAL_TIER_MISMATCH", f"required={required_tier}; supplied={tier}")
    _validate_policy(principal_identity, principal_kind, channel, mode, tier,
                     directive_ref, decision_unix_ms)
    result = {
        "schema": SCHEMA,
        "version": VERSION,
        "principal": {"identity": principal_identity, "kind": principal_kind},
        "channel": channel,
        "mode": mode,
        "decision_unix_ms": decision_unix_ms,
        "plan_hash": plan["content_hash"],
        "policy_hash": plan["policy_hash"],
        "provider_hash": plan["provider_fingerprint"],
        "tier": tier,
        "directive_ref": directive_ref,
        "assertion_hash": assertion_hash,
    }
    result["content_hash"] = content_hash(result)
    return result


def verify_decision(value: dict[str, Any]) -> dict[str, Any]:
    allowed = {"schema", "version", "principal", "channel", "mode",
               "decision_unix_ms", "plan_hash", "policy_hash", "provider_hash",
               "tier", "directive_ref", "content_hash"}
    allowed.add("assertion_hash")
    unknown = sorted(set(value) - allowed)
    if unknown:
        raise ApprovalContractError("UNKNOWN_FIELDS", "approval decision: " + ", ".join(unknown))
    if value.get("schema") != SCHEMA or value.get("version") != VERSION:
        raise ApprovalContractError("APPROVAL_DECISION_SCHEMA_INVALID", "Unsupported approval decision schema/version.")
    principal = value.get("principal")
    if not isinstance(principal, dict) or set(principal) != {"identity", "kind"}:
        raise ApprovalContractError("PRINCIPAL_INVALID", "principal must contain exactly identity and kind.")
    expected = value.get("content_hash")
    actual = content_hash(value)
    if expected != actual:
        raise ApprovalContractError("APPROVAL_DECISION_HASH_STALE", f"supplied={expected}; actual={actual}")
    for field in ("plan_hash", "policy_hash", "provider_hash", "assertion_hash"):
        _qualified(value.get(field), field)
    _validate_policy(
        _required(principal.get("identity"), "principal.identity"),
        _required(principal.get("kind"), "principal.kind"),
        _required(value.get("channel"), "channel"),
        _required(value.get("mode"), "mode"),
        _required(value.get("tier"), "tier"),
        _optional(value.get("directive_ref")),
        value.get("decision_unix_ms"),
    )
    return deepcopy(value)


def verify_assertion(value: dict[str, Any], allowlisted_hashes: set[str]) -> dict[str, Any]:
    if set(value) != {"schema", "version", "principal", "channel", "mode", "allowed_tiers", "content_hash"}:
        raise ApprovalContractError("PRINCIPAL_ASSERTION_FIELDS_INVALID", "principal assertion has unknown or missing fields")
    if value.get("schema") != ASSERTION_SCHEMA or value.get("version") != ASSERTION_VERSION:
        raise ApprovalContractError("PRINCIPAL_ASSERTION_SCHEMA_INVALID", "Unsupported principal assertion schema/version.")
    actual = content_hash(value)
    if value.get("content_hash") != actual:
        raise ApprovalContractError("PRINCIPAL_ASSERTION_HASH_STALE", f"supplied={value.get('content_hash')}; actual={actual}")
    if actual not in allowlisted_hashes:
        raise ApprovalContractError("PRINCIPAL_ASSERTION_NOT_ALLOWLISTED", actual)
    principal = value.get("principal")
    if not isinstance(principal, dict) or set(principal) != {"identity", "kind"}:
        raise ApprovalContractError("PRINCIPAL_INVALID", "principal must contain exactly identity and kind.")
    tiers = value.get("allowed_tiers")
    if not isinstance(tiers, list) or not tiers:
        raise ApprovalContractError("PRINCIPAL_ASSERTION_TIERS_INVALID", "allowed_tiers must be a non-empty array")
    for tier in tiers:
        _validate_policy(principal["identity"], principal["kind"], value["channel"], value["mode"], tier,
                         "assertion-validation" if principal["kind"] == "operator" and tier == "top" else None, 1)
    return deepcopy(value)


def _require_plan(plan: dict[str, Any]) -> None:
    expected = _qualified(plan.get("content_hash"), "content_hash")
    actual = content_hash(plan)
    if expected != actual:
        raise ApprovalContractError("PLAN_HASH_STALE", f"supplied={expected}; actual={actual}")
    _qualified(plan.get("policy_hash"), "policy_hash")
    _qualified(plan.get("provider_fingerprint"), "provider_fingerprint")
    if not isinstance(plan.get("operations"), list) or not isinstance(plan.get("blockers"), list):
        raise ApprovalContractError("PLAN_SHAPE_INVALID", "Plan requires operations and blockers arrays.")


def _required_tier(plan: dict[str, Any]) -> str:
    def rank(value: Any) -> int:
        return 2 if value in {"top", "electrical", "electrical-risk", "drill", "layer-role", "pad-designator", "pin-number", "pin-pad-map", "plating"} else 1 if value in {"elevated", "mechanical", "layout-risk"} else 0
    summary = plan.get("summary") if isinstance(plan.get("summary"), dict) else {}
    result = rank(plan.get("required_tier") or summary.get("required_tier"))
    for operation in plan.get("operations", []):
        if not isinstance(operation, dict):
            continue
        result = max(result, rank(operation.get("required_tier") or operation.get("approval_tier") or operation.get("risk")))
        risks = operation.get("risks")
        if isinstance(risks, list):
            for risk in risks:
                result = max(result, rank(risk))
    return ("low", "elevated", "top")[result]


def _validate_policy(identity: str, kind: str, channel: str, mode: str,
                     tier: str, directive_ref: str | None, decision_unix_ms: Any) -> None:
    if not IDENTITY.fullmatch(identity):
        raise ApprovalContractError("PRINCIPAL_IDENTITY_INVALID", "principal_identity must be a namespaced stable identity.")
    if kind not in PRINCIPAL_KINDS:
        raise ApprovalContractError("PRINCIPAL_KIND_INVALID", kind)
    if channel not in CHANNELS:
        raise ApprovalContractError("APPROVAL_CHANNEL_INVALID", channel)
    if mode not in MODES:
        raise ApprovalContractError("APPROVAL_MODE_INVALID", mode)
    if tier not in TIERS:
        raise ApprovalContractError("APPROVAL_TIER_INVALID", tier)
    if isinstance(decision_unix_ms, bool) or not isinstance(decision_unix_ms, int) or decision_unix_ms <= 0:
        raise ApprovalContractError("DECISION_TIME_INVALID", str(decision_unix_ms))
    if directive_ref is not None and not DIRECTIVE.fullmatch(directive_ref):
        raise ApprovalContractError("DIRECTIVE_REF_INVALID", "directive_ref must be a non-control reference of at most 512 characters.")
    if kind == "operator" and mode != "operator-directed":
        raise ApprovalContractError("OPERATOR_MODE_INVALID", "Operator principals issue operator-directed decisions only.")
    if kind == "llm" and mode != "autonomous":
        raise ApprovalContractError("LLM_MODE_INVALID", "LLM principals issue autonomous decisions only.")
    if kind == "llm" and tier != "low":
        raise ApprovalContractError("AUTONOMOUS_LLM_TIER_FORBIDDEN", "Autonomous LLM approvals are LOW-only.")
    if kind == "llm" and directive_ref is not None:
        raise ApprovalContractError("AUTONOMOUS_DIRECTIVE_FORBIDDEN", "Autonomous LLM approval cannot claim an operator directive.")
    if tier == "top" and directive_ref is None:
        raise ApprovalContractError("TOP_TIER_DIRECTIVE_REQUIRED", "Top-tier approval requires an authorizing operator directive reference.")


def _qualified(value: Any, field: str) -> str:
    if not isinstance(value, str) or not HASH.fullmatch(value):
        raise ApprovalContractError("PLAN_BINDING_HASH_REQUIRED", field)
    return value


def _required(value: Any, field: str) -> str:
    if not isinstance(value, str) or not value.strip():
        raise ApprovalContractError("FIELD_REQUIRED", field)
    return unicodedata.normalize("NFC", value)


def _optional(value: Any) -> str | None:
    if value is None or value == "":
        return None
    return _required(value, "directive_ref")

"""Remote use over HTTPS only (no ssh): ``etch setup --allow-remote`` on the host, ``etch setup --connect`` on the client.

Host (the Windows machine running Altium + the etch plugin), as administrator:

    etch setup --allow-remote 192.0.2.20 [--allow-remote 198.51.100.0/24] [--listen-address IP] [--port N]

creates (or reuses) the host-only TLS certificate (windows/new-managed-api-certificate.ps1), switches the plugin
listener to https on a non-loopback address with signed requests (windows/configure-managed-http-listener.ps1),
restricts the firewall rule ``etch Altium API (host-only)`` to the given client addresses, and prints ONE
connection line (it also keeps ``http://127.0.0.1:<port>/`` so etch on the host itself still works; the firewall rule
of a named instance is ``etch Altium API (host-only) <instance>``). That line is the only place etch ever prints the credentials:

    etch-connect/1 url=https://<host>:<port> cert-sha256=<64 hex> token=<bearer> hmac=<signing secret> instance=<id>

Client (macOS / Linux / Windows):

    etch setup --connect -        # then paste the line (stdin keeps it out of argv and shell history)

fetches the host certificate, refuses unless its SHA-256 equals ``cert-sha256`` (trust stays pinned: the verified
certificate becomes the client's CA file), stores url, token, signing secret and certificate in the etch config
folder with owner-only permissions, then runs ``etch doctor``. A named instance's profile url is
``https://<host>:<port>/instances/<id>`` (derived from the line's base url and ``instance=<id>``; a line whose url
already carries that path is accepted too).
"""
from __future__ import annotations

import hashlib
import ipaddress
import json
import os
import re
import socket
import ssl
import stat
from pathlib import Path
from typing import Any, Callable, Mapping
from urllib.parse import urlsplit

from . import etch_platform

LINE_TAG = "etch-connect/1"
CERT_RECEIPT = r"C:\ProgramData\Etch\receipts\managed-api-certificate.json"  # admin-only: elevated setup trusts it
CERT_SCRIPT = "windows/new-managed-api-certificate.ps1"
LISTENER_SCRIPT = "windows/configure-managed-http-listener.ps1"
FIREWALL_RULE = "etch Altium API (host-only)"
MIN_PREFIX_IPV4 = 8
#: Renew the host certificate when fewer days than this remain (clients then reconnect with the new pin).
CERT_RENEW_DAYS = 30


def firewall_rule(instance_id: str = "default") -> str:
    """Per-instance firewall rule display name; the default instance keeps the pre-existing rule name."""
    return FIREWALL_RULE if instance_id == "default" else f"{FIREWALL_RULE} {instance_id}"
DEFAULT_PORT = 8766
CA_NAME = "host-ca.pem"
TOKEN_NAME = "token"
SECRET_NAME = "hmac-secret"
_HEX = re.compile(r"^[0-9a-fA-F]+$")
_INSTANCE_PATH = re.compile(r"/instances/([^/]+)/?")


class RemoteSetupError(ValueError):
    def __init__(self, code: str, message: str, hint: str = ""):
        super().__init__(f"{code}: {message}")
        self.code, self.hint = code, hint


# --------------------------------------------------------------------------- connection line

def format_line(url: str, cert_sha256: str, token: str, hmac_secret: str, instance: str = "default") -> str:
    return f"{LINE_TAG} url={url} cert-sha256={cert_sha256.lower()} token={token} hmac={hmac_secret} instance={instance}"


def profile_url(base_url: str, instance: str) -> str:
    """The client profile url of an instance behind ``base_url`` (``https://<host>:<port>``): a named instance
    listens under ``/instances/<id>`` (health at ``/instances/<id>/v1/health``), the default one at the root.
    The connection line keeps the base url plus ``instance=<id>`` (lines from older hosts stay valid)."""
    base = base_url.rstrip("/")
    return base if instance == "default" else f"{base}/instances/{instance}"


def parse_line(line: str) -> dict[str, str]:
    """Validate a connection line; raises RemoteSetupError (never echoing the secrets)."""
    parts = line.strip().split()
    if not parts or parts[0] != LINE_TAG:
        raise RemoteSetupError("CONNECTION_LINE_INVALID", f"the line must start with {LINE_TAG}",
                               "copy the whole line `etch setup --allow-remote` printed on the host")
    fields: dict[str, str] = {}
    for item in parts[1:]:
        key, sep, value = item.partition("=")
        if not sep or key not in ("url", "cert-sha256", "token", "hmac", "instance") or key in fields:
            raise RemoteSetupError("CONNECTION_LINE_INVALID", f"unexpected or repeated field {key!r}")
        fields[key] = value
    missing = [key for key in ("url", "cert-sha256", "token", "hmac") if not fields.get(key)]
    if missing:
        raise RemoteSetupError("CONNECTION_LINE_INVALID", "missing " + ", ".join(missing))
    url = urlsplit(fields["url"])
    try:
        port = url.port
    except ValueError:
        port = None
    path_instance = None
    if match := _INSTANCE_PATH.fullmatch(url.path):
        path_instance = match.group(1)
    if (url.scheme != "https" or not url.hostname or (url.path not in ("", "/") and path_instance is None) or url.query
            or url.fragment or url.username or url.password or port is None or not 1 <= port <= 65535):
        raise RemoteSetupError("CONNECTION_LINE_INVALID", "url must be https://<host>:<port> or "
                               "https://<host>:<port>/instances/<id> (port 1-65535, nothing else)")
    if etch_platform.is_loopback_url(fields["url"]):
        raise RemoteSetupError("CONNECTION_LINE_INVALID", "url must name the host's network address, not loopback")
    if len(fields["cert-sha256"]) != 64 or not _HEX.match(fields["cert-sha256"]):
        raise RemoteSetupError("CONNECTION_LINE_INVALID", "cert-sha256 must be 64 hex characters")
    for key in ("token", "hmac"):
        if len(fields[key]) < 16 or any(c.isspace() for c in fields[key]):
            raise RemoteSetupError("CONNECTION_LINE_INVALID", f"{key} is malformed")
    from .etch_instances import validate_instance
    if path_instance is not None:
        try:
            path_instance = validate_instance(path_instance)
        except ValueError:
            raise RemoteSetupError("CONNECTION_LINE_INVALID", "the url path names no valid instance id") from None
        if fields.get("instance") and validate_instance(fields["instance"]) != path_instance:
            raise RemoteSetupError("CONNECTION_LINE_INVALID", "the url path names another instance than instance=",
                                   "copy the whole line `etch setup --allow-remote` printed on the host")
    fields["instance"] = validate_instance(fields.get("instance") or path_instance or "default")
    fields["url"] = profile_url(f"https://{url.netloc}", fields["instance"])
    fields["cert-sha256"] = fields["cert-sha256"].lower()
    return fields


# --------------------------------------------------------------------------- host side

def parse_allowed(values: list[str], *, allow_broad: bool = False) -> list[str]:
    """IPv4 client addresses / CIDR blocks for the listener allowlist and firewall rule (normalised strings).
    Blocks wider than /8 need ``allow_broad`` (--allow-broad-remote). IPv6 is not supported yet."""
    if not values:
        raise RemoteSetupError("ALLOW_REMOTE_REQUIRED", "give at least one --allow-remote address or CIDR")
    out: list[str] = []
    for raw in values:
        try:
            network = ipaddress.ip_network(raw.strip(), strict=False)
        except ValueError:
            raise RemoteSetupError("ALLOW_REMOTE_INVALID", f"{raw!r} is not an IP address or CIDR block") from None
        if network.version != 4:
            raise RemoteSetupError("ALLOW_REMOTE_IPV6_UNSUPPORTED", f"{raw!r}: IPv6 clients are not supported yet",
                                   "use the client's IPv4 address")
        if network.prefixlen == 0 or network.is_loopback or network.is_unspecified or network.is_multicast:
            raise RemoteSetupError("ALLOW_REMOTE_INVALID", f"{raw!r} is too broad or not a client address")
        if network.prefixlen < MIN_PREFIX_IPV4 and not allow_broad:
            raise RemoteSetupError("ALLOW_REMOTE_TOO_BROAD", f"{raw!r} is wider than /{MIN_PREFIX_IPV4}",
                                   "name the client address or a narrow block (or pass --allow-broad-remote deliberately)")
        text = str(network.network_address) if network.num_addresses == 1 else str(network)
        if text not in out:
            out.append(text)
    return out


def detect_listen_address(allowed: list[str], *, probe: Callable[[str], str] | None = None) -> str:
    """The local address that routes toward the first allowed client (no packet is sent)."""
    network = ipaddress.ip_network(allowed[0], strict=False)
    target = str(network.network_address if network.num_addresses == 1 else next(network.hosts()))
    if network.version != 4:
        raise RemoteSetupError("ALLOW_REMOTE_IPV6_UNSUPPORTED", "IPv6 is not supported yet")

    def default_probe(address: str) -> str:
        family = socket.AF_INET6 if ":" in address else socket.AF_INET
        with socket.socket(family, socket.SOCK_DGRAM) as sock:
            sock.connect((address, 9))
            return sock.getsockname()[0]
    local = (probe or default_probe)(target)
    if ipaddress.ip_address(local).is_loopback:
        raise RemoteSetupError("LISTEN_ADDRESS_UNKNOWN", "no non-loopback route to the client", "pass --listen-address")
    return local


def certificate_sha256(path: Path) -> str:
    raw = path.read_bytes()
    der = ssl.PEM_cert_to_DER_cert(raw.decode("ascii")) if b"-----BEGIN" in raw else raw
    return hashlib.sha256(der).hexdigest()


def _port_of(server: Mapping[str, Any]) -> int:
    url = etch_platform.listener_url(server.get("prefixes"))
    return (urlsplit(url).port if url else None) or DEFAULT_PORT


def _script(tool_root: Path | None, relative: str) -> Path:
    """A host script under ``tool_root``, or (None) the installed package's copy via etch_resources."""
    from . import etch_resources
    return tool_root / relative if tool_root is not None else etch_resources.path(relative)


def allow_remote(args: Any, *, instance_id: str, log: Callable[[str], None], step: Callable[[str], None],
                 script_runner: Callable[[Path, list[str]], dict], admin: bool, tool_root: Path | None,
                 env: Mapping[str, str] | None = None, probe: Callable[[str], str] | None = None,
                 cert_receipt: str = CERT_RECEIPT) -> dict:
    """Host side of the remote flow; returns a JSON-able summary WITHOUT secrets (the line is only logged)."""
    dry = bool(args.dry_run)
    allowed = parse_allowed(list(args.allow_remote or []), allow_broad=bool(getattr(args, "allow_broad_remote", False)))
    rule = firewall_rule(instance_id)
    server_path = etch_platform.server_config_path(instance_id, env)
    if not server_path.is_file():
        raise RemoteSetupError("PLUGIN_NOT_CONFIGURED", f"no plugin server config at {server_path}",
                               "run `etch setup` (install) first, start Altium once, then re-run with --allow-remote")
    if not admin and not dry:
        raise RemoteSetupError("ADMIN_REQUIRED", "the TLS binding, URL ACL and firewall rule need an elevated shell",
                               "re-run from an administrator terminal")
    listen = args.listen_address or detect_listen_address(allowed, probe=probe)
    try:
        address = ipaddress.ip_address(listen)
        if address.is_loopback or address.version != 4:
            raise ValueError
    except ValueError:
        raise RemoteSetupError("LISTEN_ADDRESS_INVALID", f"{listen!r} must be this machine's non-loopback IPv4 address") from None
    before = etch_platform.read_json(server_path)
    port = int(args.port or _port_of(before))
    rotate = bool(getattr(args, "rotate_credentials", False))
    forced = bool(getattr(args, "renew_certificate", False))
    receipt = etch_platform.read_json(Path(cert_receipt)) if Path(cert_receipt).is_file() else {}
    certificate = Path(etch_platform.LOCAL_CERTIFICATE)
    reuse, certificate_state = (False, "renewed (on request)") if forced else certificate_reusable(receipt, listen, certificate)
    cert_script = _script(tool_root, CERT_SCRIPT)
    cert_paths = ["-ListenAddress", listen, "-PublicCertificatePath", str(certificate), "-ReceiptPath", cert_receipt]

    def cert_action(action: str, *extra: str) -> dict:
        return script_runner(cert_script, ["-Action", action, *cert_paths, "-Port", str(port), *extra])

    bound: dict = {}
    previous = ""                       # the certificate a renewal replaces (bound, else the recorded one)
    if not dry:
        # The certificate http.sys actually serves wins over the receipt: a missing receipt, or one that names another
        # thumbprint, must not mint a new certificate while a valid one is bound (clients pinned that one).
        bound = cert_action("Inspect") or {}
        bound_thumbprint = str(bound.get("bound_thumbprint") or "").upper()
        recorded = str(receipt.get("thumbprint") or "").upper()
        on_file = certificate_thumbprint(certificate.read_bytes()) if certificate.is_file() else ""
        previous = bound_thumbprint or recorded
        if bound_thumbprint and not forced and not (bound_thumbprint == recorded == on_file):
            usable, why = bound_reusable(bound, listen)
            if usable:
                step(f"reuse the certificate bound to {listen}:{port} ({bound_thumbprint}); rewrite {certificate} and its receipt")
                receipt = cert_action("Reuse", "-Thumbprint", bound_thumbprint)
                reuse, certificate_state = True, "reused (bound to the listener)"
            elif reuse:
                log(f"The certificate bound to {listen}:{port} ({bound_thumbprint}) is not reusable ({why}); "
                    f"the listener is rebound to {receipt.get('thumbprint')}.")
    summary: dict[str, Any] = {"listen_address": listen, "port": port, "allowed_clients": allowed,
                               "firewall_rule": rule, "server_config": str(server_path),
                               "certificate": certificate_state, "credentials": "rotated" if rotate else "kept"}
    new_thumbprint = ""
    if not reuse:
        renew = certificate_state.startswith("renewed")
        step(f"{'renew' if renew else 'create'} the host-only TLS certificate for {listen} "
             f"({CERT_SCRIPT}){' - ' + certificate_state if renew else ''}; it replaces {certificate} only after the "
             f"listener has bound it" + ("" if not dry or forced else f" (reused instead when the certificate bound to {listen}:{port} fits)"))
        if renew:
            step(f"then remove the old certificate from LocalMachine\\My ({CERT_SCRIPT} -Action Retire; kept while anything binds it); "
                 "every client re-pins with `etch setup --connect -` and the new line")
        if not dry:
            receipt = cert_action("Create", "-Status", "renewed" if renew else "created", "-Staged")
            new_thumbprint = str(receipt.get("thumbprint") or "").upper()
            if not re.fullmatch(r"[0-9A-F]{40}", new_thumbprint):
                raise RemoteSetupError("CERTIFICATE_NOT_CREATED", f"{CERT_SCRIPT} reported no thumbprint")
    step(f"listener https://{listen}:{port}/ + http://127.0.0.1:{port}/ (signed requests), firewall rule '{rule}' for {', '.join(allowed)}")
    if rotate:
        step("rotate the bearer token and signing secret: every existing etch-connect line stops working; "
             "each client must run `etch setup --connect -` again with the new line")
    if dry:
        log("would print (for `etch setup --connect -`): etch-connect/1 url=https://%s:%d cert-sha256=<sha256> token=<token> hmac=<secret> instance=%s"
            % (listen, port, instance_id))
        return {**summary, "status": "dry-run"}
    thumbprint = str(receipt.get("thumbprint") or "")
    try:
        listener = script_runner(_script(tool_root, LISTENER_SCRIPT),
                                 ["-Mode", "HostOnly", "-ListenAddress", listen, "-Port", str(port),
                                  "-ConfigPath", str(server_path), "-FirewallRule", rule,
                                  "-CertificateThumbprint", thumbprint,
                                  "-AllowedClientAddresses", ",".join(allowed)]
                                 + (["-RotateCredentials"] if rotate else [])) or {}
        reported = str(listener.get("bound_thumbprint") or "").upper()
        if reported and reported != thumbprint.upper():
            raise RemoteSetupError("CERTIFICATE_NOT_BOUND", f"the listener reports {reported} bound to {listen}:{port}, not {thumbprint}")
        if new_thumbprint and reported != new_thumbprint:
            raise RemoteSetupError("CERTIFICATE_NOT_BOUND", f"the listener did not report the new certificate {new_thumbprint} "
                                   f"bound to {listen}:{port} (reported {reported or 'nothing'})")
    except Exception as failure:
        if new_thumbprint:
            _settle_new_certificate(cert_action, new_thumbprint, listen, port, certificate, failure)
        raise
    if new_thumbprint:
        receipt = cert_action("Promote", "-Thumbprint", new_thumbprint)
        summary["thumbprint"] = new_thumbprint
        if certificate_state.startswith("renewed"):
            summary["previous_certificate"] = _retire_previous(cert_action, previous, new_thumbprint, receipt, log)
    server = etch_platform.read_json(server_path)
    token, secret = server.get("bearerToken"), server.get("hmacSecret")
    if not token or not secret:
        raise RemoteSetupError("SERVER_CONFIG_INCOMPLETE", "server.json has no bearer token or signing secret after configuration")
    if rotate and (token == before.get("bearerToken") or secret == before.get("hmacSecret")):
        raise RemoteSetupError("ROTATE_FAILED", "server.json still holds the old token or signing secret",
                               "check windows/configure-managed-http-listener.ps1 ran elevated, then re-run")
    if rotate:
        log("Credentials rotated: old etch-connect lines no longer work. Every client must run "
            "`etch setup --connect -` again with the line below.")
    url = f"https://{listen}:{port}"
    if new_thumbprint and certificate_state.startswith("renewed"):
        log(f"New TLS certificate {new_thumbprint}: clients still pin the old one, so every client (of every instance on "
            f"{listen}:{port}) must run `etch setup --connect -` again with its instance's line; this instance's line is below.")
    log("Restart Altium so the plugin listens on the new address. Then, on the client, run `etch setup --connect -`")
    log("and paste this line (it holds the credentials: pass it only to the client, keep it out of shell history):")
    log("  " + format_line(url, certificate_sha256(certificate), token, secret, instance_id))
    return {**summary, "status": "configured", "url": url, "connection_line_printed": True}


def _retire_previous(cert_action: Callable[..., dict], previous: str, new: str, promoted: Mapping[str, Any],
                     log: Callable[[str], None]) -> dict:
    """After a renewal: remove the replaced certificate from LocalMachine\\My once the new one is bound and promoted.
    A failure here is a warning (the renewal itself succeeded); the script refuses a certificate anything still binds."""
    if not re.fullmatch(r"[0-9A-F]{40}", previous) or previous == new:
        return {"thumbprint": previous or None, "status": "none"}
    if str(promoted.get("bound_thumbprint") or "").upper() != new:
        log(f"Warning: the new certificate {new} was not confirmed bound after promotion; the old certificate {previous} stays.")
        return {"thumbprint": previous, "status": "kept", "reason": "new certificate not confirmed bound"}
    try:
        result = cert_action("Retire", "-Thumbprint", previous) or {}
    except Exception as failure:  # noqa: BLE001  (the renewal stands; removing the old certificate is best effort)
        log(f"Warning: the old certificate {previous} could not be removed from LocalMachine\\My ({failure}); "
            f"remove it by hand once nothing binds it ({CERT_SCRIPT} -Action Retire -Thumbprint {previous}).")
        return {"thumbprint": previous, "status": "kept", "reason": str(failure)}
    removed = bool(result.get("removed"))
    log(f"Old certificate {previous} " + ("removed from LocalMachine\\My." if removed else "was not in LocalMachine\\My any more."))
    return {"thumbprint": previous, "status": "removed" if removed else "absent"}


def _settle_new_certificate(cert_action: Callable[..., dict], thumbprint: str, listen: str, port: int,
                            certificate: Path, failure: BaseException) -> None:
    """After a failed listener step: files follow whatever http.sys binds. Bound new certificate -> promote it;
    unbound -> remove it from LocalMachine\\My and keep the old .cer and receipt. Raises a named error either way."""
    try:
        bound = str((cert_action("Inspect") or {}).get("bound_thumbprint") or "").upper()
        if bound == thumbprint:
            cert_action("Promote", "-Thumbprint", thumbprint)
            outcome = f"http.sys already binds the new certificate {thumbprint}; {certificate} and the receipt now name it"
        else:
            cert_action("Discard", "-Thumbprint", thumbprint)
            outcome = (f"the new certificate {thumbprint} was removed from LocalMachine\\My; {certificate} and the receipt "
                       f"are unchanged (http.sys binds {bound or 'nothing'})")
    except Exception as cleanup:  # noqa: BLE001  (reported together with the first failure)
        raise RemoteSetupError("CERTIFICATE_CLEANUP_FAILED",
                               f"binding the new certificate {thumbprint} to {listen}:{port} failed ({failure}) and the "
                               f"cleanup failed too ({cleanup})",
                               f"run `{CERT_SCRIPT} -Action Inspect -ListenAddress {listen} -Port {port}` elevated and "
                               "remove the unbound certificate by hand") from failure
    raise RemoteSetupError("CERTIFICATE_NOT_BOUND", f"binding the new certificate to {listen}:{port} failed ({failure}); {outcome}",
                           "check that the shell is elevated and nothing else holds the binding, then re-run") from failure


def bound_reusable(facts: Mapping[str, Any], listen: str, *, now: Any = None) -> tuple[bool, str]:
    """Whether the certificate http.sys binds to listen:port (``-Action Inspect`` facts) can serve as the host
    certificate: in LocalMachine\\My with its private key, issued for ``listen`` (CN or IP SAN), CERT_RENEW_DAYS left."""
    from datetime import datetime, timedelta, timezone
    if not re.fullmatch(r"[0-9A-Fa-f]{40}", str(facts.get("bound_thumbprint") or "")):
        return False, "no certificate is bound"
    if not facts.get("found"):
        return False, "it is not in LocalMachine\\My"
    if facts.get("has_private_key") is not True:
        return False, "its private key is missing"
    if facts.get("subject") != f"CN={listen}" and listen not in (facts.get("ip_addresses") or []):
        return False, f"it is not issued for {listen}"
    try:
        not_after = datetime.fromisoformat(str(facts.get("not_after")).replace("Z", "+00:00"))
        if not_after.tzinfo is None:
            not_after = not_after.replace(tzinfo=timezone.utc)
    except ValueError:
        return False, "it has no readable expiry"
    if not_after - (now or datetime.now(timezone.utc)) < timedelta(days=CERT_RENEW_DAYS):
        return False, f"it expires {not_after.date().isoformat()}"
    return True, "reusable"


def certificate_thumbprint(der_or_pem: bytes) -> str:
    """Windows thumbprint (SHA-1 of the DER, upper-case hex) of a certificate."""
    der = ssl.PEM_cert_to_DER_cert(der_or_pem.decode("ascii")) if b"-----BEGIN" in der_or_pem else der_or_pem
    return hashlib.sha1(der).hexdigest().upper()  # noqa: S324  (identifier, not a security hash)


def certificate_reusable(receipt: Mapping[str, Any], listen: str, certificate: Path, *, now: Any = None) -> tuple[bool, str]:
    """Reuse the host certificate only for the same address and with at least CERT_RENEW_DAYS left."""
    from datetime import datetime, timedelta, timezone
    if receipt.get("listen_address") != listen or not receipt.get("thumbprint") or not certificate.is_file():
        return False, "created"
    try:
        not_after = datetime.fromisoformat(str(receipt.get("not_after")).replace("Z", "+00:00"))
        if not_after.tzinfo is None:
            not_after = not_after.replace(tzinfo=timezone.utc)
    except ValueError:
        return False, "renewed (the receipt records no expiry)"
    if not_after - (now or datetime.now(timezone.utc)) < timedelta(days=CERT_RENEW_DAYS):
        return False, f"renewed (expires {not_after.date().isoformat()})"
    return True, "reused"


LOOPBACK_CLIENTS = ("127.0.0.1", "::1")


def revoke_remote(args: Any, *, instance_id: str, log: Callable[[str], None], step: Callable[[str], None],
                  script_runner: Callable[[Path, list[str]], dict], admin: bool, tool_root: Path | None,
                  env: Mapping[str, str] | None = None, cert_receipt: str = CERT_RECEIPT,
                  health: Callable[[str], dict | None] | None = None) -> dict:
    """``etch setup --revoke-remote <ip|cidr>...`` / ``--revoke-remote --all``: drop clients from the listener
    allowlist and the firewall rule. When no remote client remains, the listener goes back to loopback only (https
    URL ACL and TLS binding removed) and the credentials rotate. Returns a summary WITHOUT secrets."""
    dry = bool(args.dry_run)
    every = bool(getattr(args, "all", False))
    requested = list(getattr(args, "revoke_remote", None) or [])
    if every and requested:
        raise RemoteSetupError("SETUP_ARGS_CONFLICT", "give addresses or --all, not both")
    if not every and not requested:
        raise RemoteSetupError("REVOKE_TARGET_REQUIRED", "name the client address/CIDR to revoke, or pass --all")
    rule = firewall_rule(instance_id)
    server_path = etch_platform.server_config_path(instance_id, env)
    if not server_path.is_file():
        raise RemoteSetupError("PLUGIN_NOT_CONFIGURED", f"no plugin server config at {server_path}")
    server = etch_platform.read_json(server_path)
    current = [str(value) for value in server.get("allowedClientAddresses") or [] if str(value) not in LOOPBACK_CLIENTS]
    remote = [urlsplit(str(prefix)) for prefix in server.get("prefixes") or [] if str(prefix).startswith("https://")]
    if not current and not remote:
        raise RemoteSetupError("REVOKE_NOTHING", "remote access is not enabled on this host (no remote clients)")
    normalized = {}
    for value in current:
        try:
            normalized[value] = ipaddress.ip_network(value, strict=False)
        except ValueError:
            normalized[value] = None                   # unparseable entry: only --all removes it
    if every:
        revoked = list(current)
    else:
        revoked = []
        for entry in parse_allowed(requested, allow_broad=True):
            target = ipaddress.ip_network(entry, strict=False)
            exact = [value for value, network in normalized.items() if network == target]
            if exact:
                revoked += [value for value in exact if value not in revoked]
                continue
            covering = [value for value, network in normalized.items() if network is not None and target.subnet_of(network)]
            if covering:
                raise RemoteSetupError("REVOKE_COVERED_BY_BLOCK", f"{entry} is allowed through the block {covering[0]}",
                                       f"revoke {covering[0]} (and re-allow the addresses that should stay)")
            raise RemoteSetupError("REVOKE_NOT_FOUND", f"{entry} is not an allowed remote client",
                                   "allowed: " + (", ".join(current) or "none"))
    remaining = [value for value in current if value not in revoked]
    port = (remote[0].port if remote else None) or _port_of(server)
    rotate = not remaining or bool(getattr(args, "rotate_credentials", False))
    summary: dict[str, Any] = {"revoked": revoked, "remaining_clients": remaining, "firewall_rule": rule,
                               "server_config": str(server_path), "credentials": "rotated" if rotate else "kept",
                               "listener": "https kept" if remaining else "loopback only"}
    if not admin and not dry:
        raise RemoteSetupError("ADMIN_REQUIRED", "the URL ACL, TLS binding and firewall rule need an elevated shell",
                               "re-run from an administrator terminal")
    if remaining:
        listen = remote[0].hostname if remote else None
        receipt = etch_platform.read_json(Path(cert_receipt)) if Path(cert_receipt).is_file() else {}
        if not listen or receipt.get("listen_address") != listen or not receipt.get("thumbprint"):
            raise RemoteSetupError("CERTIFICATE_RECEIPT_MISSING", f"no certificate receipt for the https listener {listen}",
                                   f"re-run `etch setup --allow-remote {' '.join(remaining)}` instead")
        step(f"revoke {', '.join(revoked)}: allowlist and firewall rule '{rule}' keep {', '.join(remaining)}")
        arguments = ["-Mode", "HostOnly", "-ListenAddress", listen, "-Port", str(port), "-ConfigPath", str(server_path),
                     "-FirewallRule", rule, "-CertificateThumbprint", str(receipt["thumbprint"]),
                     "-AllowedClientAddresses", ",".join(remaining)]
    else:
        step(f"revoke {', '.join(revoked) or 'every remote client'}: no remote client remains, so the listener goes back to "
             f"http://127.0.0.1:{port}/ only, firewall rule '{rule}' is removed and the https URL ACL and TLS binding are dropped")
        arguments = ["-Mode", "Loopback", "-Port", str(port), "-ConfigPath", str(server_path), "-FirewallRule", rule]
        if server.get("requireSignedRequests"):
            arguments.append("-RequireSignedRequests")         # local etch reads the new secret from server.json
    if remaining and not rotate:
        log(f"warning: {', '.join(revoked)} still hold the token and signing secret. The allowlist and firewall block "
            "them from now on, but anyone who has that connection line and reaches the host from an address that is "
            "still allowed can use it: add --rotate-credentials to replace it (remaining clients then reconnect).")
    if rotate:
        step("rotate the bearer token and signing secret: every existing etch-connect line stops working"
             + ("; remaining clients must run `etch setup --connect -` again with the new line" if remaining else ""))
        arguments.append("-RotateCredentials")
    if dry:
        return {**summary, "status": "dry-run"}
    from .etch_host_config import plugin_applied, plugin_generation
    generation = plugin_generation(server_path, health=health)
    script_runner(_script(tool_root, LISTENER_SCRIPT), arguments)
    after = etch_platform.read_json(server_path)
    left = [str(value) for value in after.get("allowedClientAddresses") or [] if str(value) not in LOOPBACK_CLIENTS]
    if sorted(left) != sorted(remaining):
        raise RemoteSetupError("REVOKE_FAILED", f"server.json still allows {', '.join(left) or 'no remote client'}",
                               "check windows/configure-managed-http-listener.ps1 ran elevated, then re-run")
    if rotate and (after.get("bearerToken") == server.get("bearerToken")
                   or (after.get("hmacSecret") and after.get("hmacSecret") == server.get("hmacSecret"))):
        raise RemoteSetupError("ROTATE_FAILED", "server.json still holds the old token or signing secret")
    plugin = plugin_applied(server_path, health=health, before_generation=generation)
    applied = plugin["applied"] is True
    log(("Plugin: " if applied else "NOT CONFIRMED: ") + plugin["detail"])
    if remaining:
        log("Firewall rule updated." + (" The plugin refuses the revoked clients from now on." if applied else
                                        " Until the plugin applies the new server.json, it may still accept the revoked clients."))
        if rotate:
            url = f"https://{remote[0].hostname}:{port}"
            log("Credentials rotated. Each remaining client runs `etch setup --connect -` with this line "
                "(it holds the credentials: pass it only to the client, keep it out of shell history):")
            log("  " + format_line(url, certificate_sha256(Path(etch_platform.LOCAL_CERTIFICATE)),
                                   after["bearerToken"], after["hmacSecret"], instance_id))
    else:
        log("No remote client remains. Restart Altium so the plugin stops listening on the network address; "
            "etch on this host keeps working.")
    return {**summary, "plugin": plugin, "status": "revoked" if applied else "written-not-confirmed"}


# --------------------------------------------------------------------------- client side

def fetch_certificate(host: str, port: int, timeout: float = 10.0) -> bytes:
    """DER of the certificate the server presents (unverified fetch; the caller pins it by SHA-256)."""
    context = ssl.create_default_context()
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    with socket.create_connection((host, port), timeout=timeout) as raw, context.wrap_socket(raw, server_hostname=host) as tls:
        der = tls.getpeercert(binary_form=True)
    if not der:
        raise RemoteSetupError("CERTIFICATE_UNAVAILABLE", f"{host}:{port} presented no certificate")
    return der


def _write_private(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    try:
        os.chmod(path.parent, stat.S_IRWXU)
    except OSError:
        pass
    temporary = path.with_name(path.name + ".partial")
    fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as handle:
        handle.write(text)
    os.chmod(temporary, 0o600)
    os.replace(temporary, path)


def connect(line: str, *, dry_run: bool, log: Callable[[str], None], step: Callable[[str], None],
            env: Mapping[str, str] | None = None, fetch: Callable[[str, int], bytes] | None = None) -> dict:
    """Client side: verify the pinned certificate, store the connection privately; returns a secret-free summary."""
    fields = parse_line(line)
    url = urlsplit(fields["url"])
    der = (fetch or fetch_certificate)(url.hostname, url.port or 443)
    actual = hashlib.sha256(der).hexdigest()
    if actual != fields["cert-sha256"]:
        raise RemoteSetupError("CERTIFICATE_PIN_MISMATCH",
                               f"{url.hostname}:{url.port} presents certificate sha256 {actual}, the line pins another",
                               "nothing was written; check the address, or re-run `etch setup --allow-remote` on the host")
    config = etch_platform.config_file(env)
    if fields["instance"] != "default":
        config = config.parent / "instances" / fields["instance"] / "config.json"
    folder = config.parent
    data = etch_platform.read_json(config) if config.is_file() else {}
    data.update({"url": fields["url"], "mode": "remote", "token_file": str(folder / TOKEN_NAME),
                 "hmac_secret_file": str(folder / SECRET_NAME), "ca_file": str(folder / CA_NAME)})
    summary = {"url": fields["url"], "instance": fields["instance"], "config": str(config),
               "cert_sha256": actual, "files": [str(folder / name) for name in (TOKEN_NAME, SECRET_NAME, CA_NAME)]}
    step(f"store url {fields['url']}, token, signing secret and the pinned certificate in {folder} (owner-only)")
    if dry_run:
        return {**summary, "status": "dry-run"}
    _write_private(folder / TOKEN_NAME, fields["token"] + "\n")
    _write_private(folder / SECRET_NAME, fields["hmac"] + "\n")
    _write_private(folder / CA_NAME, ssl.DER_cert_to_PEM_cert(der))
    _write_private(config, json.dumps(data, indent=2, sort_keys=True) + "\n")
    log(f"certificate pinned (sha256 {actual[:16]}...); connection stored in {folder}")
    return {**summary, "status": "connected"}

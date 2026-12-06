from __future__ import annotations
import contextlib as _contextlib
from .etch_product import env_get, env_has

"""Authenticated client for the HTTP server hosted inside the Altium extension."""

from dataclasses import dataclass, field
from collections import Counter
from typing import Any, Callable
import hmac
import http.client
import ssl
import threading
import uuid
import json
import math
import ntpath
import os
import re
import secrets
import shutil
import subprocess
import tempfile
import time
import xml.etree.ElementTree as ET
from functools import lru_cache
from urllib.error import HTTPError, URLError
from urllib.parse import unquote, urlencode, urlsplit
from urllib.request import HTTPHandler, HTTPRedirectHandler, HTTPSHandler, ProxyHandler, Request, build_opener
from pathlib import Path
import hashlib
from .model_alignment import build_alignment_html, build_alignment_plan
from . import library_state


_SVG_TRANSFORM_RE = re.compile(r"([A-Za-z]+)\s*\(([^)]*)\)")
_SVG_NUMBER_RE = re.compile(r"[-+]?(?:\d*\.\d+|\d+)(?:[eE][-+]?\d+)?")


def _svg_transform_scale(transform: str | None) -> float:
    """Return the area-equivalent linear scale for an SVG transform list."""
    scale = 1.0
    for match in _SVG_TRANSFORM_RE.finditer(transform or ""):
        name = match.group(1).lower()
        values = [float(value) for value in _SVG_NUMBER_RE.findall(match.group(2))]
        if name == "matrix" and len(values) == 6:
            determinant = values[0] * values[3] - values[1] * values[2]
            scale *= math.sqrt(abs(determinant))
        elif name == "scale" and values:
            sx, sy = values[0], values[1] if len(values) > 1 else values[0]
            scale *= math.sqrt(abs(sx * sy))
    return scale


def _normalize_schematic_cosmetic_strokes(root: ET.Element) -> int:
    """Keep Altium cosmetic-pen widths constant when the SVG is resized."""
    normalized = 0

    def visit(element: ET.Element, parent_scale: float) -> None:
        nonlocal normalized
        scale = parent_scale * _svg_transform_scale(element.get("transform"))
        stroke = element.get("stroke")
        raw_width = element.get("stroke-width")
        if (stroke and stroke.lower() != "none" and raw_width and
                element.get("vector-effect") != "non-scaling-stroke"):
            value = raw_width.strip()
            if value.lower().endswith("px"):
                value = value[:-2].strip()
            match = _SVG_NUMBER_RE.fullmatch(value)
            if match:
                effective = float(match.group(0)) * scale
                element.set("stroke-width", f"{effective:.4f}".rstrip("0").rstrip("."))
                element.set("vector-effect", "non-scaling-stroke")
                normalized += 1
        for child in element:
            visit(child, scale)

    visit(root, 1.0)
    return normalized



def client_header() -> str:
    """X-Etch-Client for the plugin's access log: "cli", or "mcp; mode=<full|restricted|read-only>" inside the MCP
    server (ETCH_CLIENT_KIND=mcp), plus "; label=<ETCH_CLIENT_LABEL>" when set. Carries no secret; the plugin keeps
    only [A-Za-z0-9 ._:/@+-] of the label."""
    kind = "mcp" if os.environ.get("ETCH_CLIENT_KIND") == "mcp" else "cli"
    value = kind
    if kind == "mcp":
        try:
            from .etch_mcp_catalog import access_mode
            value += "; mode=" + access_mode()
        except Exception:             # the header is informational; never fail a request over it
            pass
    label = re.sub(r"[^A-Za-z0-9 ._:/@+-]", "", os.environ.get("ETCH_CLIENT_LABEL", ""))[:64].strip()
    return value + ("; label=" + label if label else "")

class ManagedBridgeError(RuntimeError):
    def __init__(self, status: int, payload: dict):
        self.status = status
        self.payload = payload
        error = payload.get("error", payload)
        super().__init__(error.get("message", str(error)))


TERMINAL_JOB_STATES = frozenset({"succeeded", "failed", "canceled", "interrupted"})
#: Longest single long-poll request (the host caps wait_ms at 25 s).
LONG_POLL_S = 20.0
#: Long-poll cap while a progress display (``on_poll``) is installed, so it sees ``progress`` about once a second.
PROGRESS_POLL_S = 1.0
#: ``wait_timeout_s`` sentinel: reuse ``timeout_s`` as the job deadline (pre-2026-09-26 behaviour).
LEGACY_WAIT = -1.0
#: Push: the host sends a heartbeat every 2 s on GET /v1/jobs/{id}/stream; no byte for this long = fall back to polling.
STREAM_READ_TIMEOUT_S = 15.0
#: Hosts (base URLs) whose job stream route is missing; this process polls them instead.
_STREAM_UNSUPPORTED: set[str] = set()


class _StreamFallback(Exception):
    """The job stream is unavailable or ended early; the caller continues by polling."""


class JobWaitTimeout(TimeoutError):
    """The client stopped waiting; the job itself is still queued or running."""

    def __init__(self, job_id: str, waited_s: float, job: dict | None = None):
        self.job_id = job_id
        self.waited_s = waited_s
        self.job = job or {}
        super().__init__(f"managed Altium job {job_id} timed out after {waited_s:.0f}s of client wait "
                         f"(status {self.job.get('status', 'unknown')}); it is still running on the host")


class JobInterrupted(KeyboardInterrupt):
    """Ctrl-C while waiting; ``cancel`` holds the server's reply to the cancel request."""

    def __init__(self, job_id: str, cancel: dict | None = None, cancel_error: str | None = None):
        self.job_id = job_id
        self.cancel = cancel
        self.cancel_error = cancel_error
        super().__init__(job_id)


class JobDetached(Exception):
    """Raised by ``call_job`` in detach mode right after the job was accepted."""

    def __init__(self, job: dict):
        self.job = job
        self.job_id = str(job.get("id"))
        super().__init__(self.job_id)


#: Route-signature tag and empty-body hash (RequestSignatureCore.cs carries the same values).
ROUTE_SIGNATURE_TAG = "etch-route-v1"
EMPTY_SHA256 = hashlib.sha256(b"").hexdigest()
#: Read size for streamed downloads (artifact and job-artifact bodies go to disk, never into memory whole).
DOWNLOAD_CHUNK_BYTES = 1024 * 1024


def _sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with open(path, "rb") as handle:
        while chunk := handle.read(DOWNLOAD_CHUNK_BYTES):
            digest.update(chunk)
    return digest.hexdigest()
_RAW_READ_ROUTES = frozenset({"/v1/artifacts/content", "/v1/ui/snapshot.png"})


def signature_kind(method: str, path: str) -> str:
    """Which HMAC form the host checks on an authenticated request (RequestSignatureCore.Classify):
    ``job`` (typed action body), ``route`` (etch-route-v1) or ``none``. ``path`` may carry a query."""
    route = path.partition("?")[0].rstrip("/")
    if method == "POST":
        if route in ("/v1/jobs", "/v1/dialog-policy/dismiss") or (route.startswith("/v1/jobs/") and route.endswith("/replay")):
            return "job"
        return "route"
    if method == "DELETE":
        return "route"
    return "route" if method == "GET" and route in _RAW_READ_ROUTES else "none"


def _profiled(name: str, detail: str | None = None):
    """A client profiler span (etch_profile.CLIENT) while ``--profile`` runs; a no-op context otherwise."""
    from .etch_profile import CLIENT
    return CLIENT.span(name, detail) if CLIENT.enabled else _contextlib.nullcontext({})


@lru_cache(maxsize=8)
def _ssl_context(ca_file: str) -> ssl.SSLContext:
    """One verified TLS context per CA file (building one re-reads the CA every request); PEM or DER."""
    from .etch_platform import ssl_context
    return ssl_context(ca_file)


# --------------------------------------------------------------------------- transport (every client HTTP call)
# Proxies: a loopback URL never goes through a proxy (HTTP_PROXY, the Windows system proxy or WPAD would see the
# bearer token and the design data). A remote URL uses a proxy only when ETCH_PROXY names one explicitly.
# Redirects are refused: the plugin never redirects, and urllib would copy the Authorization header to the target.

def _is_loopback(url: str) -> bool:
    import ipaddress
    host = (urlsplit(url).hostname or "").strip("[]").lower()
    if host == "localhost" or host.endswith(".localhost"):
        return True
    try:
        return ipaddress.ip_address(host).is_loopback
    except ValueError:
        return False


def proxies_for(url: str) -> dict[str, str]:
    """The proxy map for ``url``: none for loopback; for remote only the explicit ETCH_PROXY (system proxies ignored)."""
    if _is_loopback(url):
        return {}
    explicit = (env_get("ETCH_PROXY", "") or "").strip()
    return {"http": explicit, "https": explicit} if explicit else {}


class _NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):  # noqa: ANN001  (urllib signature)
        raise HTTPError(req.full_url, code, f"redirect to another URL refused ({code})", headers, fp)


#: Keep-alive: a direct (no proxy) connection to the plugin is reused for the next request on the same thread while
#: it has been idle at most this long (GET/HEAD and requests with an Idempotency-Key) ...
KEEPALIVE_IDLE_S = 30.0
#: ... and at most this long for any other request (a POST is never retried on a connection the host closed).
KEEPALIVE_IDLE_UNSAFE_S = 5.0
_KEEPALIVE_PER_HOST = 4
_KEEPALIVE = threading.local()


class _TrackedResponse(http.client.HTTPResponse):
    """Remembers whether the body was read to its end before close(): only then may the connection be reused."""

    def close(self):  # noqa: D401
        if self.fp is not None:
            self._etch_dirty = True
        super().close()


def _keepalive_reusable(response: http.client.HTTPResponse) -> bool:
    return response.fp is None and not response.will_close and not getattr(response, "_etch_dirty", False)


def _keepalive_pool() -> dict:
    pool = getattr(_KEEPALIVE, "pool", None)
    if pool is None:
        pool = _KEEPALIVE.pool = {}
    return pool


def keepalive_enabled() -> bool:
    return (env_get("ETCH_KEEPALIVE", "1") or "1").strip() not in ("0", "false", "off", "no")


def _keepalive_open(connection_class, request: Request, context: ssl.SSLContext | None):
    """``AbstractHTTPHandler.do_open`` with per-thread connection reuse (HTTP/1.1 keep-alive)."""
    host = request.host
    if not host:
        raise URLError("no host given")
    method = request.get_method()
    headers = dict(request.unredirected_hdrs)
    headers.update({key: value for key, value in request.headers.items() if key not in headers})
    headers = {name.title(): value for name, value in headers.items()}
    headers["Connection"] = "keep-alive"
    retry_safe = method in ("GET", "HEAD") or "Idempotency-Key" in headers
    idle_limit = KEEPALIVE_IDLE_S if retry_safe else KEEPALIVE_IDLE_UNSAFE_S
    key = (connection_class.__name__, host, id(context))
    pool = _keepalive_pool()
    entries = pool.setdefault(key, [])
    now = time.monotonic()
    connection = None
    for index, (candidate, response, idle_since) in enumerate(entries):
        if response is not None and not _keepalive_reusable(response):
            if response.fp is None or getattr(response, "_etch_dirty", False):   # finished or abandoned: drop it
                candidate.close()
                entries[index] = (None, None, 0.0)
            continue                                                            # still being read (a stream)
        if now - idle_since <= idle_limit:
            connection = candidate
            entries[index] = (None, None, 0.0)
            break
    entries[:] = [entry for entry in entries if entry[0] is not None]
    for attempt in (0, 1):
        reused = connection is not None
        if connection is None:
            connection = (connection_class(host, timeout=request.timeout, context=context) if context is not None
                          else connection_class(host, timeout=request.timeout))
            connection.response_class = _TrackedResponse
        else:
            connection.timeout = request.timeout
            try:
                if connection.sock is not None:
                    connection.sock.settimeout(request.timeout)
            except OSError:                     # a dead socket: start over on a fresh connection
                connection.close()
                connection = connection_class(host, timeout=request.timeout, context=context) if context is not None \
                    else connection_class(host, timeout=request.timeout)
                connection.response_class = _TrackedResponse
                reused = False
        try:
            connection.request(method, request.selector, request.data, headers)
            response = connection.getresponse()
            break
        except (http.client.RemoteDisconnected, ConnectionResetError, BrokenPipeError, http.client.CannotSendRequest) as error:
            connection.close()
            connection = None
            if attempt == 0 and reused and retry_safe:
                continue                    # the host closed an idle keep-alive connection: once, on a fresh one
            raise URLError(error) from error
        except OSError as error:
            connection.close()
            raise URLError(error) from error
    if not response.will_close:
        entries.append((connection, response, time.monotonic()))
        while len(entries) > _KEEPALIVE_PER_HOST:
            stale = entries.pop(0)
            if stale[1] is None or _keepalive_reusable(stale[1]):
                stale[0].close()
            else:
                entries.append(stale)
                break
    response.url = request.get_full_url()
    response.msg = response.reason
    return response


class _KeepAliveHTTPHandler(HTTPHandler):
    def http_open(self, req):  # noqa: ANN001  (urllib signature)
        return _keepalive_open(http.client.HTTPConnection, req, None)


class _KeepAliveHTTPSHandler(HTTPSHandler):
    def __init__(self, context: ssl.SSLContext | None = None):
        super().__init__(context=context)
        self._etch_context = context

    def https_open(self, req):  # noqa: ANN001  (urllib signature)
        return _keepalive_open(http.client.HTTPSConnection, req, self._etch_context)


def _keepalive_idle_reset() -> None:
    """Close this thread's idle keep-alive connections (tests; after a listener restart)."""
    pool = _keepalive_pool()
    for entries in pool.values():
        for connection, response, _ in entries:
            if response is None or _keepalive_reusable(response):
                connection.close()
    pool.clear()


def urlopen(request: Request | str, *, timeout: float, context: ssl.SSLContext | None = None):
    """``urllib.request.urlopen`` with etch's proxy and redirect policy (see above), plus keep-alive on a direct
    connection (no proxy): the next request on this thread reuses the connection (ETCH_KEEPALIVE=0 turns it off)."""
    url = request.full_url if isinstance(request, Request) else str(request)
    proxies = proxies_for(url)
    handlers: list[Any] = [ProxyHandler(proxies), _NoRedirect()]
    if not proxies and keepalive_enabled():
        handlers += [_KeepAliveHTTPHandler(), _KeepAliveHTTPSHandler(context)]
    elif context is not None:
        handlers.append(HTTPSHandler(context=context))
    return build_opener(*handlers).open(request, timeout=timeout)


#: Server proof (F4): before a bearer token leaves the client over plain http, the listener must prove it knows the
#: token: GET /v1/health?proof_nonce=<random> answers server_proof.mac = HMAC-SHA256(token, TAG\nnonce\ninstance).
#: ManagedHttpHost.cs computes the same string. A squatter on the port cannot answer, so it never sees the token.
SERVER_PROOF_TAG = "etch-server-proof-v1"
#: A verified listener is trusted for this long per process (any connection error forgets it at once).
SERVER_PROOF_TTL_S = 2.0
_SERVER_PROOF_OK: dict[tuple[str, str, str], float] = {}


def server_proof_mac(token: str, nonce: str, instance_id: str) -> str:
    message = f"{SERVER_PROOF_TAG}\n{nonce}\n{instance_id}"
    return hmac.new(token.encode("utf-8"), message.encode("utf-8"), hashlib.sha256).hexdigest()


def server_proof_needed(url: str, ca_file: str | None) -> bool:
    """https with a pinned CA already authenticates the server (TLS); every other URL needs the proof."""
    return not (ca_file and url.lower().startswith("https:"))


def _proof_error(code: str, message: str) -> ManagedBridgeError:
    return ManagedBridgeError(0 if code == "CONNECTION_ERROR" else 502, {"error": {"code": code, "message": message}})


def _check_server_proof(base: str, token: str, *, instance_id: str | None, ca_file: str | None) -> None:
    """Raise unless the listener at ``base`` proves it holds ``token``. Never logs the token or the answer."""
    key = (base, instance_id or "", hashlib.sha256(token.encode("utf-8")).hexdigest())
    if time.monotonic() - _SERVER_PROOF_OK.get(key, float("-inf")) < SERVER_PROOF_TTL_S:
        return
    _SERVER_PROOF_OK.pop(key, None)
    nonce = secrets.token_hex(16)
    headers = {} if instance_id is None else {"X-Etch-Instance": instance_id}
    request = Request(base + "/v1/health?" + urlencode({"proof_nonce": nonce}), headers=headers)
    context = _ssl_context(ca_file) if ca_file and base.lower().startswith("https:") else None
    try:
        with urlopen(request, timeout=5, context=context) as response:
            value = json.loads(response.read())
    except (HTTPError, URLError, OSError, ValueError) as exc:
        raise _proof_error("CONNECTION_ERROR", f"{base} did not answer the server identity check "
                           f"({getattr(exc, 'reason', exc)}); the token was not sent") from exc
    proof = value.get("server_proof") if isinstance(value, dict) else None
    mac = proof.get("mac") if isinstance(proof, dict) else None
    if not isinstance(mac, str):
        raise _proof_error("SERVER_PROOF_UNSUPPORTED", f"the listener at {base} does not prove its identity: the etch "
                           "plugin is older than this client (upgrade it with `etch setup`), its server.json is invalid "
                           "(`etch doctor`), or another program holds the port; the token was not sent")
    expected = server_proof_mac(token, nonce, str(value.get("instance_id") or ""))
    if not hmac.compare_digest(expected, mac.strip().lower()):
        raise _proof_error("SERVER_PROOF_INVALID", f"the listener at {base} failed the server identity check: it is "
                           "not the etch plugin for this token (another program on the port, or a wrong token/server "
                           "config); the token was not sent")
    _SERVER_PROOF_OK[key] = time.monotonic()


def forget_server_proof() -> None:
    """Drop every cached server proof (tests; a client that saw a connection error)."""
    _SERVER_PROOF_OK.clear()


def open_request(request: Request, *, timeout: float, ca_file: str | None = None, instance_id: str | None = None):
    """Open one client request: server proof first when it carries a bearer token, then etch's transport policy."""
    url = request.full_url
    authorization = request.get_header("Authorization") or ""
    if authorization.startswith("Bearer ") and server_proof_needed(url, ca_file):
        parts = urlsplit(url)
        prefix = parts.path.rsplit("/v1/", 1)[0] if "/v1/" in parts.path else ""
        _check_server_proof(f"{parts.scheme}://{parts.netloc}{prefix}", authorization[len("Bearer "):],
                            instance_id=instance_id, ca_file=ca_file)
    context = _ssl_context(ca_file) if ca_file and url.lower().startswith("https:") else None
    try:
        return urlopen(request, timeout=timeout, context=context) if context is not None else urlopen(request, timeout=timeout)
    except URLError as exc:
        if not isinstance(exc, HTTPError):     # the listener is gone: prove the next one again
            forget_server_proof()
        raise


@dataclass(frozen=True)
class ManagedBridge:
    base_url: str
    token: str
    #: Per-request socket timeout. With the default ``wait_timeout_s`` it is also the job deadline.
    timeout_s: float = 240.0
    hmac_secret: str | None = None
    #: Job wait cap in seconds; ``None`` waits for as long as the job is healthy.
    wait_timeout_s: float | None = LEGACY_WAIT
    poll_initial_s: float = 0.05
    poll_max_s: float = 0.25
    #: Poll ``GET /v1/jobs/{id}?compact=true`` (no params/messages echo) while waiting.
    compact_poll: bool = False
    #: On Ctrl-C while waiting, POST ``/v1/jobs/{id}/cancel`` and raise :class:`JobInterrupted`.
    cancel_on_interrupt: bool = False
    #: ``call_job`` raises :class:`JobDetached` right after submit instead of waiting.
    detach: bool = False
    on_submit: Callable[[dict], Any] | None = field(default=None, compare=False, repr=False)
    on_poll: Callable[[dict, float], Any] | None = field(default=None, compare=False, repr=False)
    #: PEM CA bundle for an https base_url (the host's self-signed host-only certificate).
    ca_file: str | None = None
    #: Give every submitted job a fresh Idempotency-Key when the caller passes none.
    auto_idempotency: bool = False
    #: Called while waiting (``handler(False)``, throttled by the handler) and after a submit the
    #: host refused because a dialog blocks it (``handler(True)``, then the submit is retried once).
    dialog_handler: Callable[[bool], Any] | None = field(default=None, compare=False, repr=False)
    #: Warnings the host attached to finished jobs (e.g. an Altium version the behavioral canary has
    #: not confirmed), each distinct text once; ``on_warning`` is called when a new one arrives.
    job_warnings: list[str] = field(default_factory=list, compare=False, repr=False)
    on_warning: Callable[[str], Any] | None = field(default=None, compare=False, repr=False)
    #: Endpoint identity guard; named POSTs preflight and carry an enforced instance selector.
    instance_id: str | None = None
    #: Wait for jobs on the host's push stream (server-sent events) when the job reply offers one; polling otherwise.
    push: bool = True

    def __post_init__(self) -> None:
        if self.instance_id is not None:
            from .etch_instances import validate_instance
            object.__setattr__(self, "instance_id", validate_instance(self.instance_id))

    @classmethod
    def from_environment(cls) -> "ManagedBridge":
        """Create the portable host-only/local client from environment variables."""
        url = env_get("ETCH_URL", "http://127.0.0.1:8766")
        token = env_get("ETCH_TOKEN", "")
        token_file = env_get("ETCH_TOKEN_FILE")
        if not token and token_file:
            token = Path(token_file).read_text(encoding="utf-8-sig").strip()
        if not token:
            raise ValueError("ETCH_TOKEN or ETCH_TOKEN_FILE is required")
        return cls(url, token, float(env_get("ETCH_TIMEOUT", "240")),
                   env_get("ETCH_HMAC_SECRET"),
                   ca_file=env_get("ETCH_CA_FILE"),
                   instance_id=os.environ.get("ETCH_INSTANCE"))

    def _signed_headers(self, action: str, params: dict,
                        idempotency_key: str | None) -> dict[str, str]:
        if not self.hmac_secret:
            return {}
        timestamp = str(int(time.time()))
        nonce = secrets.token_hex(16)
        raw_params = json.dumps(params, separators=(",", ":"))
        canonical = "\n".join((timestamp, nonce, action, idempotency_key or "", raw_params))
        signature = hmac.new(self.hmac_secret.encode(), canonical.encode(), hashlib.sha256).hexdigest()
        return {"X-Etch-Timestamp": timestamp, "X-Etch-Nonce": nonce,
                "X-Etch-Signature": signature}

    def _route_signed_headers(self, method: str, path: str, body_sha256: str) -> dict[str, str]:
        """Route signature (etch-route-v1, RequestSignatureCore.RouteCanonical): every authenticated POST outside
        the job form and the raw artifact/snapshot reads. Binds the instance selector, method, route path, the raw
        query exactly as sent, and the body hash (an upload's declared sha256)."""
        if not self.hmac_secret or signature_kind(method, path) != "route":
            return {}
        route, _, query = path.partition("?")
        timestamp = str(int(time.time()))
        nonce = secrets.token_hex(16)
        canonical = "\n".join((ROUTE_SIGNATURE_TAG, timestamp, nonce, self.instance_id or "", method, route.rstrip("/"), query,
                               body_sha256.lower()))
        signature = hmac.new(self.hmac_secret.encode(), canonical.encode(), hashlib.sha256).hexdigest()
        return {"X-Etch-Timestamp": timestamp, "X-Etch-Nonce": nonce, "X-Etch-Signature": signature}

    def _request(self, method: str, path: str, payload: dict | None = None,
                 *, idempotency_key: str | None = None,
                 sign_action: str | None = None, sign_params: dict | None = None,
                 timeout: float | None = None) -> dict:
        if method != "GET" and self.instance_id not in (None, "default"):
            self.health()  # An older/wrong endpoint must fail before a mutation is submitted.
        data = None if payload is None else json.dumps(payload, separators=(",", ":")).encode()
        headers = {"Authorization": "Bearer " + self.token, "Content-Type": "application/json",
                   "X-Etch-Client": client_header()}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        if idempotency_key: headers["Idempotency-Key"] = idempotency_key
        if method == "POST" and self.hmac_secret:
            if path == "/v1/jobs" and payload is not None:
                sign_action, sign_params = payload["action"], payload.get("params") or {}
            if sign_action is not None:
                headers.update(self._signed_headers(sign_action, sign_params or {}, idempotency_key))
        headers.update(self._route_signed_headers(method, path, hashlib.sha256(data or b"").hexdigest()))
        request = Request(self.base_url.rstrip("/") + path, data=data, method=method, headers=headers)
        try:
            with _profiled("client.http", _route_template(method, path)) as span, \
                    self._urlopen(request, timeout=self.timeout_s if timeout is None else timeout) as response:
                raw = response.read()
                span["bytes_out"], span["bytes_in"] = len(data or b""), len(raw)
                value = json.loads(raw)
                if path == "/v1/health":
                    self._validate_instance(value)
                return value
        except HTTPError as exc:
            try: body = json.loads(exc.read())
            except Exception: body = {"error": {"code": "HTTP_ERROR", "message": str(exc)}}
            raise ManagedBridgeError(exc.code, body) from exc
        except URLError as exc:
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR",
                                     "message": str(exc.reason)}}) from exc

    def _request_bytes(self, path: str) -> tuple[bytes, dict[str, str]]:
        headers = {"Authorization": "Bearer " + self.token, "X-Etch-Client": client_header()}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        headers.update(self._route_signed_headers("GET", path, EMPTY_SHA256))
        request = Request(self.base_url.rstrip("/") + path,
                          headers=headers)
        try:
            with _profiled("client.download", _route_template("GET", path)) as span, self._urlopen(request, timeout=self.timeout_s) as response:
                raw = response.read()
                span["bytes_in"] = len(raw)
                return raw, {key.lower(): value for key, value in response.headers.items()}
        except HTTPError as exc:
            try: body = json.loads(exc.read())
            except Exception: body = {"error": {"code": "HTTP_ERROR", "message": str(exc)}}
            raise ManagedBridgeError(exc.code, body) from exc
        except URLError as exc:
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR",
                                     "message": str(exc.reason)}}) from exc

    def _request_to_file(self, path: str, destination: Path, *, expected_sha256: str | None = None,
                         announced_header: str | None = None) -> tuple[str, int, dict[str, str]]:
        """GET ``path`` streamed into ``destination`` (atomic replace), hashed while it is written.

        Never holds the body in memory. The file is replaced only when the sha256 equals ``expected_sha256`` and, if
        ``announced_header`` is given, that response header's value; otherwise the temporary file is removed and
        ValueError is raised.
        """
        headers = {"Authorization": "Bearer " + self.token, "X-Etch-Client": client_header()}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        headers.update(self._route_signed_headers("GET", path, EMPTY_SHA256))
        request = Request(self.base_url.rstrip("/") + path, headers=headers)
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_name("." + destination.name + ".tmp")
        digest, size = hashlib.sha256(), 0
        try:
            with _profiled("client.download", _route_template("GET", path)) as span, \
                    self._urlopen(request, timeout=self.timeout_s) as response, open(temporary, "wb") as sink:
                received = {key.lower(): value for key, value in response.headers.items()}
                while chunk := response.read(DOWNLOAD_CHUNK_BYTES):
                    digest.update(chunk)
                    sink.write(chunk)
                    size += len(chunk)
                span["bytes_in"] = size
            actual = digest.hexdigest()
            if expected_sha256 is not None and actual != expected_sha256.lower():
                raise ValueError(f"artifact hash mismatch: expected {expected_sha256}, got {actual}")
            announced = received.get(announced_header) if announced_header else None
            if announced and announced.lower() != actual:
                raise ValueError("job artifact hash did not match its response header")
            temporary.replace(destination)
            return actual, size, received
        except HTTPError as exc:
            try: body = json.loads(exc.read())
            except Exception: body = {"error": {"code": "HTTP_ERROR", "message": str(exc)}}
            raise ManagedBridgeError(exc.code, body) from exc
        except URLError as exc:
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR",
                                     "message": str(exc.reason)}}) from exc
        finally:
            temporary.unlink(missing_ok=True)

    def _urlopen(self, request: Request, timeout: float):
        return open_request(request, timeout=timeout, ca_file=self.ca_file, instance_id=self.instance_id)

    def _validate_instance(self, value: dict) -> None:
        if self.instance_id is None:
            return
        actual = value.get("instance_id")
        if actual != self.instance_id and not (actual is None and self.instance_id == "default"):
            raise ManagedBridgeError(409, {"error": {"code": "INSTANCE_MISMATCH", "message": "Selected etch instance does not match the endpoint; no mutation submitted."}})

    def health(self) -> dict:
        headers = {"X-Etch-Client": client_header()}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        request = Request(self.base_url.rstrip("/") + "/v1/health", headers=headers)
        try:
            with self._urlopen(request, timeout=5) as response:
                value = json.loads(response.read())
                self._validate_instance(value)
                return value
        except URLError as exc:
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR",
                                     "message": str(exc.reason)}}) from exc

    def ready(self) -> dict:
        request = Request(self.base_url.rstrip("/") + "/v1/ready", headers={"X-Etch-Client": client_header()})
        try:
            with self._urlopen(request, timeout=5) as response:
                return json.loads(response.read())
        except HTTPError as exc:
            try: return json.loads(exc.read())
            except Exception: raise ManagedBridgeError(exc.code, {"error": {"code": "HTTP_ERROR", "message": str(exc)}}) from exc
        except URLError as exc:
            raise ManagedBridgeError(0, {"error": {"code": "CONNECTION_ERROR",
                                     "message": str(exc.reason)}}) from exc

    def openapi(self) -> dict:
        return self._request("GET", "/v1/openapi.json")

    def capabilities(self) -> dict:
        return self._request("GET", "/v1/capabilities")

    def altium_compat(self) -> dict:
        """The plugin's per-action Altium compatibility and per-family qualification summary."""
        return self._request("GET", "/v1/altium-compat")

    def altium_compat_record(self, body: dict) -> dict:
        """Hand a qualification record (or a revoke of own manual records) to the plugin (route-signed)."""
        return self._request("POST", "/v1/altium-compat/records", body)

    def cleanup_self_test(self, work_dir: str) -> dict:
        """Delete one finished `etch upgrade check` work dir under C:\\Etch\\canaries on the host (route-signed)."""
        return self._request("POST", "/v1/upgrade-check/cleanup", {"work_dir": work_dir})

    def recovery(self) -> dict:
        return self._request("GET", "/v1/recovery")

    # ------------------------------------------------------------------ profiler (docs/PROFILING.md)
    def profile_status(self, *, top: int = 30, jobs: list[str] | None = None) -> dict:
        """Profiler status and aggregate table (read-only)."""
        query = {"top": str(top)}
        if jobs:
            query["job"] = ",".join(jobs)
        return self._request("GET", "/v1/profile?" + urlencode(query))

    def profile_start(self, *, scope: list[str] | None = None, max_events: int | None = None,
                      include_details: bool = False) -> dict:
        """Start profiling (clears the previous session). ``scope``: action names, or None for everything."""
        body: dict = {"scope": list(scope) if scope else "all", "include_details": bool(include_details)}
        if max_events is not None:
            body["max_events"] = int(max_events)
        return self._request("POST", "/v1/profile/start", body)

    def profile_stop(self) -> dict:
        return self._request("POST", "/v1/profile/stop", {})

    def profile_clear(self) -> dict:
        return self._request("DELETE", "/v1/profile")

    def profile_trace(self, *, jobs: list[str] | None = None) -> dict:
        """The plugin's Chrome trace-event JSON (retained events; ``jobs`` filters by job id)."""
        path = "/v1/profile/trace" + ("?" + urlencode({"job": ",".join(jobs)}) if jobs else "")
        raw, _ = self._request_bytes(path)
        return json.loads(raw)

    def access_log(self, limit: int = 50, since: str | None = None) -> dict:
        """Read the plugin's access log (newest first; read-only: no route writes or clears it)."""
        query = {"limit": str(limit)}
        if since:
            query["since"] = since
        return self._request("GET", "/v1/access-log?" + urlencode(query))

    def sync_status(self) -> dict:
        """Read the save-edge mirror freshness registry without dispatching Altium work."""
        return self._request("GET", "/v1/etch/status")

    def events(self, after: int = 0) -> dict:
        return self._request("GET", f"/v1/events?after={after}")

    def activity(self) -> dict:
        return self._request("GET", "/v1/activity")

    def wait_idle(self, *, timeout_ms: int = 30_000, stable_ms: int = 250) -> dict:
        query = urlencode({"timeout_ms": timeout_ms, "stable_ms": stable_ms})
        # The server holds this request open for up to timeout_ms; never let the
        # socket timeout cut a healthy long-poll short.
        return self._request("GET", "/v1/activity/wait?" + query,
                             timeout=max(self.timeout_s, timeout_ms / 1000 + 10))

    def download_artifact(self, native_path: str, expected_sha256: str,
                          destination: Path) -> dict:
        """Download one allowlisted native artifact and verify its content address.

        The body is streamed to a temporary file beside ``destination`` and hashed while it arrives (a job result file
        can be hundreds of MB); ``destination`` is replaced only when the sha256 matches.
        """
        from .etch_platform import same_path
        if same_path(destination, native_path) and destination.is_file():   # local mode: already in place
            actual = _sha256_file(destination)
            if actual.lower() != expected_sha256.lower():
                raise ValueError(f"artifact hash mismatch: expected {expected_sha256}, got {actual}")
            return {"path": str(destination), "sha256": actual, "size": destination.stat().st_size,
                    "media_type": None, "in_place": True}
        query = urlencode({"path": native_path, "sha256": expected_sha256})
        actual, size, headers = self._request_to_file("/v1/artifacts/content?" + query, destination,
                                                      expected_sha256=expected_sha256)
        return {"path": str(destination), "sha256": actual, "size": size,
                "media_type": headers.get("content-type")}

    def upload_artifact(self, source: Path, native_path: str, *, overwrite: bool = False,
                        expected_current_sha256: str | None = None) -> dict:
        """Atomically stage a content-addressed host file inside the allowed VM workspace."""
        payload=source.read_bytes();digest=hashlib.sha256(payload).hexdigest()
        query={"path":native_path,"sha256":digest,"overwrite":str(overwrite).lower()}
        if expected_current_sha256:query["expected_current_sha256"]=expected_current_sha256
        if self.instance_id not in (None, "default"):
            self.health()
        headers={"Authorization":"Bearer "+self.token,"X-Etch-Client":client_header(),
                 "Content-Type":"application/octet-stream","Content-Length":str(len(payload))}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        route="/v1/artifacts/content?"+urlencode(query)
        headers.update(self._route_signed_headers("POST", route, digest))
        request=Request(self.base_url.rstrip("/")+route,data=payload,method="POST",headers=headers)
        try:
            with _profiled("client.upload", "POST /v1/artifacts/content") as span, self._urlopen(request,timeout=self.timeout_s) as response:
                span["bytes_out"]=len(payload);return json.loads(response.read())
        except HTTPError as exc:
            try:body=json.loads(exc.read())
            except Exception:body={"error":{"code":"HTTP_ERROR","message":str(exc)}}
            raise ManagedBridgeError(exc.code,body) from exc
        except URLError as exc:
            raise ManagedBridgeError(0,{"error":{"code":"CONNECTION_ERROR","message":str(exc.reason)}}) from exc

    def stage_library_bundle(self, bundle: Path, native_bundle_path: str,
                             native_asset_directory: str, *,
                             asset_directory: Path | None = None,
                             overwrite: bool = False) -> dict:
        """Stage one portable canonical bundle and its binary assets for native apply.

        Provider-local paths and raw transport hashes are deliberately excluded from
        semantic identity.  This method resolves them at the transport boundary,
        uploads every asset atomically, rewrites body references, and proves the
        staged document retained the caller's canonical content hash.
        """
        source=library_state.load(bundle)
        validation=library_state.validate_bundle(source,require_complete=True)
        if not validation["valid"]:
            raise ValueError(f"cannot stage invalid library bundle: {validation['errors']}")
        root=asset_directory or bundle.parent
        staged=json.loads(json.dumps(source))
        by_semantic:dict[str,dict]={}
        uploads=[]
        for asset in staged.get("assets",[]):
            relative=asset.get("path")
            if not isinstance(relative,str) or not relative:
                raise ValueError("every library asset requires a portable path")
            local=(root/relative).resolve()
            try: local.relative_to(root.resolve())
            except ValueError as exc: raise ValueError(f"asset escapes its root: {relative}") from exc
            if not local.is_file(): raise FileNotFoundError(local)
            raw=hashlib.sha256(local.read_bytes()).hexdigest()
            expected=asset.get("raw_sha256")
            if expected and expected.lower()!=raw:
                raise ValueError(f"raw asset hash mismatch for {relative}: expected {expected}, got {raw}")
            native=ntpath.join(native_asset_directory,Path(relative).name)
            uploads.append(self.upload_artifact(local,native,overwrite=overwrite))
            asset["native_path"]=native;asset["raw_sha256"]=raw
            semantic=asset.get("sha256")
            if isinstance(semantic,str):by_semantic[semantic.removeprefix("sha256:").lower()]={"path":native,"raw":raw}
        def rewrite(value):
            if isinstance(value,dict):
                if value.get("kind")=="component-body" and isinstance(value.get("model_sha256"),str):
                    transport=by_semantic.get(value["model_sha256"].removeprefix("sha256:").lower())
                    if transport:
                        value["model_path"]=transport["path"];value["model_asset_sha256"]=transport["raw"]
                for child in value.values():rewrite(child)
            elif isinstance(value,list):
                for child in value:rewrite(child)
        rewrite(staged.get("resources",[]))
        with tempfile.TemporaryDirectory(prefix="altium-library-stage-") as temporary:
            local_bundle=Path(temporary)/Path(native_bundle_path).name
            written=library_state.dump_transport(local_bundle,staged)
            if written["content_hash"]!=validation["content_hash"]:
                raise ValueError("transport path resolution changed canonical bundle identity")
            bundle_upload=self.upload_artifact(local_bundle,native_bundle_path,overwrite=overwrite)
        return {"status":"staged","bundle":bundle_upload,"assets":uploads,
                "asset_count":len(uploads),"content_hash":written["content_hash"],
                "native_bundle_path":native_bundle_path,
                "native_asset_directory":native_asset_directory}

    def capture_ui(self, destination: Path, *, target: str = "window",
                   width: int = 1920, height: int = 1200) -> dict:
        """Capture the live Altium window/dialog without dispatching onto its busy UI thread."""
        query = urlencode({"target": target, "width": width, "height": height})
        payload, headers = self._request_bytes("/v1/ui/snapshot.png?" + query)
        actual = hashlib.sha256(payload).hexdigest()
        announced = headers.get("x-etch-sha256")
        if announced and announced.lower() != actual:
            raise ValueError("live UI snapshot hash did not match its response header")
        destination.parent.mkdir(parents=True, exist_ok=True)
        temporary = destination.with_name("." + destination.name + ".tmp")
        temporary.write_bytes(payload)
        temporary.replace(destination)
        return {"path": str(destination), "sha256": actual, "size": len(payload),
                "target": headers.get("x-etch-capture-target", target),
                "title": unquote(headers["x-etch-capture-title"])
                         if headers.get("x-etch-capture-title") else None}

    def submit(self, action: str, params: dict | None = None,
               *, idempotency_key: str | None = None, self_test: dict | None = None) -> dict:
        """Submit one job. ``self_test`` ({"work_dir", "run"}) marks a write of `etch upgrade check`: the plugin
        lets it through in a not-yet-qualified family only when every target path is inside that work dir.
        The field is part of the signed request body."""
        if idempotency_key is None and self.auto_idempotency:
            # One fresh key per submission: satisfies requireIdempotencyForMutations
            # and dedupes transport retries, while a re-run of the command is a new job.
            idempotency_key = "etch-" + uuid.uuid4().hex
        request: dict = {"action": action, "params": params or {}}
        if self_test is not None:
            request["self_test"] = dict(self_test)
        try:
            job = self._request("POST", "/v1/jobs", request, idempotency_key=idempotency_key)
        except ManagedBridgeError as exc:
            error = exc.payload.get("error") if isinstance(exc.payload, dict) else None
            if self.dialog_handler is None or not isinstance(error, dict) or error.get("code") != "DIALOG_OPERATOR_ATTENTION":
                raise
            self.dialog_handler(True)
            job = self._request("POST", "/v1/jobs", request, idempotency_key=idempotency_key)
        _note_profiled_job(job)
        return job

    def get_job(self, job_id: str, *, compact: bool = False, wait_ms: int = 0) -> dict:
        query = "&".join(part for part in ("compact=true" if compact else "", f"wait_ms={wait_ms}" if wait_ms else "") if part)
        return self._request("GET", "/v1/jobs/" + job_id + ("?" + query if query else ""),
                             timeout=max(self.timeout_s, wait_ms / 1000 + 10) if wait_ms else None)

    def cancel_job(self, job_id: str) -> dict:
        return self._request("POST", "/v1/jobs/" + job_id + "/cancel", {})

    def replay_job(self, job_id: str, *, idempotency_key: str) -> dict:
        # Replay signatures are verified against the immutable journaled request by
        # the host. Unsigned local mode needs no extra client-side material.
        source = self.get_job(job_id) if self.hmac_secret else {}
        return self._request("POST", "/v1/jobs/" + job_id + "/replay", {},
                             idempotency_key=idempotency_key,
                             sign_action=source.get("action"), sign_params=source.get("params"))

    def job_artifacts(self, job_id: str) -> dict:
        return self._request("GET", f"/v1/jobs/{job_id}/artifacts")

    def download_job_artifact(self, job_id: str, artifact_id: str,
                              destination: Path) -> dict:
        actual, size, headers = self._request_to_file(f"/v1/jobs/{job_id}/artifacts/{artifact_id}", destination,
                                                      announced_header="x-etch-sha256")
        return {"path": str(destination), "sha256": actual, "size": size,
                "media_type": headers.get("content-type")}

    def _wait_deadline_s(self) -> float | None:
        if self.wait_timeout_s is None:
            return None
        return self.timeout_s if self.wait_timeout_s < 0 else self.wait_timeout_s

    def wait_job(self, job_id: str) -> dict:
        """Poll until the job is terminal.

        The wait is bounded only by ``wait_timeout_s`` (``None`` = unbounded; the
        legacy default reuses ``timeout_s``). Polling backs off from
        ``poll_initial_s`` to ``poll_max_s``. A client-side timeout raises
        :class:`JobWaitTimeout` (a ``TimeoutError``); the job keeps running.
        """
        started = time.monotonic()
        limit = self._wait_deadline_s()
        delay = max(0.0, self.poll_initial_s)
        try:
            with _profiled("client.wait_job"):
                return self._wait_job(job_id, started, limit, delay)
        finally:
            finish = getattr(self.on_poll, "finish", None)
            if callable(finish):
                try: finish()
                except Exception: pass  # progress display must never fail a job wait

    def _stream_job(self, job_id: str, started: float, limit: float | None, last: dict) -> dict:
        """Wait on GET /v1/jobs/{id}/stream (server-sent events): ``progress`` events feed ``on_poll``, ``done``
        carries the finished job. Raises :class:`_StreamFallback` when the stream is unavailable or ends early."""
        query = "?compact=true" if self.compact_poll else ""
        headers = {"Authorization": "Bearer " + self.token, "Accept": "text/event-stream", "X-Etch-Client": client_header()}
        if self.instance_id is not None:
            headers["X-Etch-Instance"] = self.instance_id
        request = Request(self.base_url.rstrip("/") + f"/v1/jobs/{job_id}/stream{query}", headers=headers)
        try:
            response = self._urlopen(request, timeout=STREAM_READ_TIMEOUT_S)
        except HTTPError as exc:
            try: body = json.loads(exc.read())
            except Exception: body = {}
            code = (body.get("error") or {}).get("code") if isinstance(body, dict) else None
            if exc.code in (404, 405, 501) and code != "JOB_NOT_FOUND" or code in ("JOB_ID_INVALID", "ROUTE_NOT_FOUND"):
                _STREAM_UNSUPPORTED.add(self.base_url)
            raise _StreamFallback(str(exc)) from exc
        except (URLError, OSError) as exc:
            raise _StreamFallback(str(exc)) from exc
        with response:
            if "text/event-stream" not in (response.headers.get("Content-Type") or ""):
                _STREAM_UNSUPPORTED.add(self.base_url)
                raise _StreamFallback("not an event stream")
            event, data = "message", []
            while True:
                elapsed = time.monotonic() - started
                if limit is not None and elapsed >= limit:
                    raise JobWaitTimeout(job_id, elapsed, last)
                try:
                    raw = response.readline()
                except (OSError, http.client.HTTPException) as exc:
                    raise _StreamFallback(str(exc)) from exc
                if not raw:
                    raise _StreamFallback("stream ended")
                line = raw.decode("utf-8", "replace").rstrip("\r\n")
                if line.startswith(":"):                     # heartbeat
                    if self.dialog_handler is not None:
                        try: self.dialog_handler(False)
                        except Exception: pass  # dialog handling must never fail a job wait
                    continue
                if line.startswith("event:"):
                    event = line[6:].strip()
                    continue
                if line.startswith("data:"):
                    data.append(line[5:].lstrip())
                    continue
                if line or not data:
                    continue
                payload = "\n".join(data)
                current, data = event, []
                event = "message"
                if current == "timeout":
                    raise _StreamFallback("stream window ended")
                try:
                    value = json.loads(payload)
                except ValueError as exc:
                    raise _StreamFallback("bad event payload") from exc
                if not isinstance(value, dict):
                    continue
                last = value
                if current == "done" or value.get("status") in TERMINAL_JOB_STATES:
                    return value
                if self.on_poll is not None:
                    try: self.on_poll(value, time.monotonic() - started)
                    except Exception: pass  # progress display must never fail a job wait
                if self.dialog_handler is not None:
                    try: self.dialog_handler(False)
                    except Exception: pass  # dialog handling must never fail a job wait

    def _wait_job(self, job_id: str, started: float, limit: float | None, delay: float) -> dict:
        try:
            job = self.get_job(job_id, compact=self.compact_poll)
            # Push first: a host that offers the job stream answers each progress change and the end at once.
            # A stream that ends with its window (long jobs) is reopened; after two failures the wait polls.
            failures = 0
            while (self.push and job.get("stream") and self.base_url not in _STREAM_UNSUPPORTED
                   and job.get("status") not in TERMINAL_JOB_STATES and failures < 2):
                try:
                    job = self._stream_job(job_id, started, limit, job)
                except _StreamFallback as exc:
                    if str(exc) != "stream window ended":
                        failures += 1
                    job = self.get_job(job_id, compact=self.compact_poll)
            while job.get("status") not in TERMINAL_JOB_STATES:
                elapsed = time.monotonic() - started
                if limit is not None and elapsed >= limit:
                    raise JobWaitTimeout(job_id, elapsed, job)
                if self.on_poll is not None:
                    try: self.on_poll(job, elapsed)
                    except Exception: pass  # progress display must never fail a job wait
                if self.dialog_handler is not None:
                    try: self.dialog_handler(False)
                    except Exception: pass  # dialog handling must never fail a job wait
                # Long poll: the host answers the moment the job is terminal (older hosts ignore
                # wait_ms and answer at once; then fall back to sleeping between polls).
                cap = PROGRESS_POLL_S if self.on_poll is not None else LONG_POLL_S
                wait_ms = int(min(cap, max(0.5, limit - elapsed) if limit is not None else cap) * 1000)
                asked = time.monotonic()
                job = self.get_job(job_id, compact=self.compact_poll, wait_ms=wait_ms)
                if job.get("status") not in TERMINAL_JOB_STATES and time.monotonic() - asked < wait_ms / 2000:
                    time.sleep(delay)
                    delay = min(max(self.poll_max_s, self.poll_initial_s), delay * 1.5 if delay else self.poll_initial_s)
            for warning in job.get("warnings") or []:
                if warning not in self.job_warnings:
                    self.job_warnings.append(warning)
                    if self.on_warning is not None:
                        self.on_warning(warning)
            return job
        except KeyboardInterrupt:
            if not self.cancel_on_interrupt:
                raise
            try:
                reply = self.cancel_job(job_id)
                raise JobInterrupted(job_id, reply) from None
            except ManagedBridgeError as exc:
                raise JobInterrupted(job_id, None, str(exc)) from None

    def call_job(self, action: str, params: dict | None = None,
                 *, idempotency_key: str | None = None) -> dict:
        job = self.submit(action, params, idempotency_key=idempotency_key)
        if self.on_submit is not None:
            self.on_submit(job)
        if self.detach:
            raise JobDetached(job)
        job = self.wait_job(job["id"])
        if job["status"] != "succeeded":
            raise ManagedBridgeError(500, {"error": job.get("error") or {
                "code": "JOB_NOT_SUCCEEDED", "message": f"job ended as {job['status']}"}})
        return self._expand_spilled(job)

    def _expand_spilled(self, job: dict) -> dict:
        """A result over the plugin's 16 MiB in-memory job limit comes back as a file (``result_spilled``, under
        ``<work root>\\_results\\job-<id>\\``): download it (streamed, sha256-checked) and return the job with
        the full result as ``result`` and the file reference as ``result_file``."""
        reply = job.get("result")
        if not (isinstance(reply, dict) and reply.get("result_spilled") is True and isinstance(reply.get("artifact"), dict)):
            return job
        meta = reply["artifact"]
        with tempfile.TemporaryDirectory(prefix="etch-job-result-") as scratch:
            local = Path(scratch) / "result.json"
            self.download_artifact(str(meta["path"]), str(meta["sha256"]), local)
            result = json.loads(local.read_text(encoding="utf-8"))
        return {**job, "result": result, "result_file": meta}

    def call(self, action: str, params: dict | None = None,
             *, idempotency_key: str | None = None) -> dict:
        return self.call_job(action, params, idempotency_key=idempotency_key).get("result", {})

    def call_bulk(self, operations: list[dict], *, continue_on_error: bool = False,
                  idempotency_key: str | None = None) -> dict:
        """Execute one bounded ordered managed-IR batch in a single UI-thread job."""
        if not operations:
            raise ValueError("operations must not be empty")
        return self.call("bulk.execute", {
            "operations": operations, "continue_on_error": continue_on_error},
            idempotency_key=idempotency_key)

    def call_with_visual_review(self, action: str, params: dict, *, before: dict,
                                after: dict, output: Path,
                                idempotency_key: str | None = None) -> dict:
        """Production mutation hook: native before/after captures surround exactly one action."""
        from .visual_inspection import run_visual_change_review
        if action not in {item["action"] for item in self.capabilities().get("actions", [])
                          if item.get("mutating") is True}:
            raise ValueError(f"action is not a promoted mutating capability: {action}")
        return run_visual_change_review(self, before=before,
            mutate=lambda: self.call(action, params, idempotency_key=idempotency_key),
            after=after, output=output)

    def inspect_library_model_transforms(self, path: str, output_directory: str,
                                         *, components: list[str] | None = None,
                                         export_models: bool = True,
                                         artifact_path: str | None = None) -> dict:
        params: dict = {"path": path, "output_directory": output_directory,
                        "export_models": export_models}
        if components: params["components"] = components
        if artifact_path: params["artifact_path"] = artifact_path
        return self.call("library.model_transform.inspect", params)

    def plan_library_model_alignment(self, path: str, native_output_directory: str,
                                     host_output_directory: str | Path, *,
                                     components: list[str] | None = None,
                                     policies: dict[str, dict] | None = None,
                                     report_name: str = "model-alignment-review.html") -> dict:
        """Export native STEP assets and build conservative hash-bound alignment plans."""
        host = Path(host_output_directory); host.mkdir(parents=True, exist_ok=True)
        inspection = self.inspect_library_model_transforms(path, native_output_directory,
            components=components, export_models=True)
        plans = []
        for component in inspection.get("components", []):
            for model in component.get("models", []):
                native_path, digest = model.get("exported_path"), model.get("exported_sha256")
                if not native_path or not digest:
                    raise ValueError(f"native model export is incomplete for {component.get('footprint')}")
                stem = Path(str(native_path).replace("\\", "/")).name
                local = host / "models" / stem
                self.download_artifact(native_path, digest, local)
                contract = {"schema": "org.etch.altium-model-alignment-input",
                    "source_path": inspection["path"], "source_sha256": inspection["source_sha256"],
                    "footprint": component["footprint"], "pads": component.get("pads", []),
                    "assembly_bounds_mm": component.get("assembly_bounds_mm"),
                    "courtyard_bounds_mm": component.get("courtyard_bounds_mm"),
                    "model": {"body_unique_id": model["body_unique_id"], "asset_path": str(local),
                              "asset_sha256": digest, "transform": model["transform"]},
                    "policy": (policies or {}).get(component["footprint"], {})}
                plans.append(build_alignment_plan(contract))
        plan_path = host / "model-alignment-plans.json"
        plan_path.write_text(json.dumps({"schema": "org.etch.altium-model-alignment-plan-set",
            "version": "1.0.0", "source_path": inspection["path"],
            "source_sha256": inspection["source_sha256"], "plans": plans}, indent=2) + "\n")
        html = build_alignment_html(plans, host / report_name)
        return {"status": "planned", "source_path": inspection["path"],
                "source_sha256": inspection["source_sha256"], "plan_count": len(plans),
                "auto_applicable_count": sum(item["disposition"] == "auto-applicable" for item in plans),
                "review_required_count": sum(item["disposition"] == "review-required" for item in plans),
                "blocked_count": sum(item["disposition"] == "blocked" for item in plans),
                "plans": plans, "plan_path": str(plan_path), "review": html,
                "native_inspection": inspection}

    def apply_library_model_alignment(self, plans: list[dict], *,
                                      reviewed_body_ids: set[str] | None = None,
                                      validation_output_directory: str | None = None,
                                      width: int = 1600, height: int = 1000) -> dict:
        raise ValueError("legacy reviewed-body model alignment is retired; use etch model preview/apply (receipt-bound library.model_transform.apply)")

    def _convert_schematic_vectors(self, result: dict, output_directory: Path,
                                   converter: str | None, text_mode: str) -> dict:
        if text_mode != "text":
            raise ValueError("svg_text_mode currently supports only 'text'")
        executable = converter or os.environ.get("ALTIUM_EMF2SVG") or shutil.which("emf2svg-conv")
        if not executable:
            raise RuntimeError("SVG rendering requires emf2svg-conv; set ALTIUM_EMF2SVG to its executable")
        output_directory.mkdir(parents=True, exist_ok=True)
        if not result.get("vectors"):
            raise ValueError("native SchLib render returned no EMF vectors for SVG conversion")
        converted = []
        for vector in result.get("vectors", []):
            native = vector.get("native") or {}
            if native.get("format") != "emf" or not native.get("path") or not native.get("sha256"):
                raise ValueError("native SchLib vector result is missing its hash-bound EMF")
            stem = Path(str(native["path"]).replace("\\", "/")).stem
            emf_path = output_directory / f"{stem}.emf"
            svg_path = output_directory / f"{stem}.svg"
            self.download_artifact(native["path"], native["sha256"], emf_path)
            process = subprocess.run([executable, "-i", str(emf_path), "-o", str(svg_path)],
                                     capture_output=True, text=True, timeout=30, check=False)
            if process.returncode != 0 or not svg_path.is_file():
                raise RuntimeError(f"EMF-to-SVG conversion failed for {native['path']}: {process.stderr.strip()}")
            try:
                root = ET.parse(svg_path).getroot()
            except ET.ParseError as error:
                raise ValueError(f"converter produced invalid SVG for {native['path']}: {error}") from error
            if root.tag.rsplit("}", 1)[-1].lower() != "svg":
                raise ValueError(f"converter output is not SVG for {native['path']}")
            width_match = re.fullmatch(r"\s*([0-9]+(?:\.[0-9]+)?)\s*(?:px)?\s*", root.get("width", ""))
            height_match = re.fullmatch(r"\s*([0-9]+(?:\.[0-9]+)?)\s*(?:px)?\s*", root.get("height", ""))
            if not width_match or not height_match or float(width_match.group(1)) <= 0 or float(height_match.group(1)) <= 0:
                raise ValueError(f"converter produced invalid SVG bounds for {native['path']}")
            root.set("viewBox", f"0 0 {width_match.group(1)} {height_match.group(1)}")
            root.set("preserveAspectRatio", "xMidYMid meet")
            cosmetic_stroke_count = _normalize_schematic_cosmetic_strokes(root)
            parameter_text = {str(value) for value in vector.get("parameter_text", []) if value}
            protected_text = Counter(str(value) for value in vector.get("protected_text", []) if value)
            filtered_hidden = 0
            if parameter_text:
                for parent in list(root.iter()):
                    for child in list(parent):
                        if child.tag.rsplit("}", 1)[-1].lower() != "text":
                            continue
                        value = "".join(child.itertext())
                        if value not in parameter_text:
                            continue
                        if protected_text[value] > 0:
                            protected_text[value] -= 1
                        else:
                            parent.remove(child); filtered_hidden += 1
            elements = list(root.iter())
            text_count = sum(item.tag.rsplit("}", 1)[-1].lower() == "text" for item in elements)
            path_count = sum(item.tag.rsplit("}", 1)[-1].lower() == "path" for item in elements)
            geometry = " ".join(str(value) for item in elements for key, value in item.attrib.items()
                                if key in {"x", "y", "x1", "y1", "x2", "y2", "cx", "cy", "r", "rx", "ry", "d", "points"})
            numbers = [float(value) for value in re.findall(r"[-+]?(?:\d*\.\d+|\d+)(?:[eE][-+]?\d+)?", geometry)]
            if not numbers or not any(abs(value) > 1e-9 for value in numbers):
                raise ValueError(f"converter produced degenerate SVG geometry for {native['path']}")
            if text_count == 0:
                raise ValueError(f"converter did not preserve SVG text for {native['path']}")
            ET.register_namespace("", "http://www.w3.org/2000/svg")
            ET.register_namespace("xlink", "http://www.w3.org/1999/xlink")
            ET.ElementTree(root).write(svg_path, encoding="utf-8", xml_declaration=True)
            digest = hashlib.sha256(svg_path.read_bytes()).hexdigest()
            svg = {"format": "svg", "path": str(svg_path), "sha256": digest,
                   "bytes": svg_path.stat().st_size, "text_mode": "text",
                   "text_element_count": text_count, "path_element_count": path_count,
                   "filtered_hidden_text_count": filtered_hidden,
                   "cosmetic_stroke_count": cosmetic_stroke_count,
                   "stroke_policy": "Altium effective EMF pen width at natural size; non-scaling in SVG viewport",
                   "source_format": "emf", "source_sha256": native["sha256"],
                   "converter": Path(executable).name}
            vector["local_emf_path"] = str(emf_path)
            vector["svg"] = svg
            converted.append(svg)
        result["svg_text_mode"] = "text"
        result["svg_count"] = len(converted)
        result["svg"] = converted
        result["formats"] = sorted(set(result.get("formats", [])) | {"svg"})
        result["vector_backend"] = "Altium IComponentMetafilePainter.DrawToMetafile + emf2svg-conv"
        return result

    def _convert_pcb_vectors(self, result: dict, output_directory: Path,
                             _converter: str | None, rasterizer: str | None) -> dict:
        """Materialize typed Altium footprint geometry as inspectable SVG.

        ``RenderToDC`` is deliberately not recorded into EMF: Altium flattens that
        path to one embedded bitmap.  The SVG is instead built from the exact
        ``IPCB_LibComponent`` primitive state captured beside the native PNG.  The
        PNG remains the visual authority; SVG/JSON are the geometry authority.
        """
        output_directory.mkdir(parents=True, exist_ok=True)
        vectors = result.get("vectors") or []
        if not vectors:
            raise ValueError("native PcbLib render returned no typed vector IR for SVG conversion")
        captures = {(item.get("name"), item.get("view"), item.get("layer")): item
                    for item in result.get("captures", [])}
        converted = []

        def layer_color(name: str) -> str:
            value = name.lower()
            if "overlay" in value: return "#ffff00"
            if "paste" in value: return "#808080"
            if "solder" in value: return "#ff00ff"
            if "multilayer" in value: return "#c0c0c0"
            if "bottom" in value: return "#4080ff"
            if "top" in value: return "#ff0000"
            if "mechanical2" in canonical_layer(name): return "#800080"
            if "mechanical" in value: return "#008000"
            if "keepout" in value: return "#ff80c0"
            return "#f0f0f0"

        def canonical_layer(value: object) -> str:
            text = re.sub(r"[^a-z0-9]", "", str(value).lower())
            text = re.sub(r"^e?v\d+", "", text)
            return text[1:] if text.startswith("e") else text

        def primitive_geometry_bounds(primitive: dict) -> tuple[float, float, float, float] | None:
            """Return geometry bounds without trusting Altium's display paint bounds.

            Rotated pads can have paint bounds containing editor-only selection/mask
            inflation.  Using those bounds made the SVG use a different fit than the
            native 2D painter, most visibly on 90-degree passive pads.
            """
            common, specific = primitive.get("common", {}), primitive.get("specific", {})
            kind = specific.get("kind")
            if kind == "pad":
                x, y = float(specific["x_internal"]), float(specific["y_internal"])
                half_x = abs(float(specific["top_x_internal"])) / 2
                half_y = abs(float(specific["top_y_internal"])) / 2
                angle = math.radians(float(specific.get("rotation_deg", 0)))
                extent_x = abs(math.cos(angle)) * half_x + abs(math.sin(angle)) * half_y
                extent_y = abs(math.sin(angle)) * half_x + abs(math.cos(angle)) * half_y
                hole_size = abs(float(specific.get("hole_size_internal", 0) or 0))
                if hole_size:
                    hole_width = abs(float(specific.get("hole_width_internal", 0) or hole_size))
                    hole_angle = math.radians(float(specific.get("hole_rotation_deg", 0)))
                    hole_extent_x = abs(math.cos(hole_angle)) * hole_width / 2 + abs(math.sin(hole_angle)) * hole_size / 2
                    hole_extent_y = abs(math.sin(hole_angle)) * hole_width / 2 + abs(math.cos(hole_angle)) * hole_size / 2
                    extent_x, extent_y = max(extent_x, hole_extent_x), max(extent_y, hole_extent_y)
                return x - extent_x, y - extent_y, x + extent_x, y + extent_y
            if kind == "track":
                radius = abs(float(specific["width_internal"])) / 2
                return (min(float(specific["x1_internal"]), float(specific["x2_internal"])) - radius,
                        min(float(specific["y1_internal"]), float(specific["y2_internal"])) - radius,
                        max(float(specific["x1_internal"]), float(specific["x2_internal"])) + radius,
                        max(float(specific["y1_internal"]), float(specific["y2_internal"])) + radius)
            if kind == "fill":
                x, y = float(specific["location_x_internal"]), float(specific["location_y_internal"])
                half_x = abs(float(specific["length_internal"])) / 2
                half_y = abs(float(specific["width_internal"])) / 2
                angle = math.radians(float(specific.get("rotation_deg", 0)))
                extent_x = abs(math.cos(angle)) * half_x + abs(math.sin(angle)) * half_y
                extent_y = abs(math.sin(angle)) * half_x + abs(math.cos(angle)) * half_y
                return x - extent_x, y - extent_y, x + extent_x, y + extent_y
            if kind == "arc":
                x, y = float(specific["center_x_internal"]), float(specific["center_y_internal"])
                radius = abs(float(specific["radius_internal"]))
                stroke = abs(float(specific.get("width_internal", 0))) / 2
                start = float(specific["start_angle_deg"]) % 360
                raw_delta = float(specific["end_angle_deg"]) - float(specific["start_angle_deg"])
                if abs(raw_delta) >= 360 - 1e-7:
                    return x - radius - stroke, y - radius - stroke, x + radius + stroke, y + radius + stroke
                delta = raw_delta % 360
                angles = [start, (start + delta) % 360]
                for candidate in (0.0, 90.0, 180.0, 270.0):
                    if (candidate - start) % 360 <= delta:
                        angles.append(candidate)
                points = [(x + radius * math.cos(math.radians(angle)),
                           y + radius * math.sin(math.radians(angle))) for angle in angles]
                return (min(point[0] for point in points) - stroke,
                        min(point[1] for point in points) - stroke,
                        max(point[0] for point in points) + stroke,
                        max(point[1] for point in points) + stroke)
            box = common.get("paint_bounds_internal")
            if box and None not in box.values():
                return float(box["x1"]), float(box["y1"]), float(box["x2"]), float(box["y2"])
            return None

        for vector in vectors:
            semantic = vector.get("semantic") or {}
            if semantic.get("format") != "json" or not semantic.get("path") or not semantic.get("sha256"):
                raise ValueError("native PcbLib vector result is missing its semantic primitive manifest")
            capture = captures.get((vector.get("name"), "2d", vector.get("layer")))
            if not capture or not capture.get("path") or not capture.get("sha256"):
                raise ValueError("native PcbLib vector has no matching hash-bound PNG capture")
            stem = Path(str(semantic["path"]).replace("\\", "/")).name.removesuffix(".native-ir.json")
            svg_path = output_directory / f"{stem}.svg"
            png_path = output_directory / f"{stem}.native.png"
            semantic_path = output_directory / f"{stem}.native-ir.json"
            self.download_artifact(capture["path"], capture["sha256"], png_path)
            self.download_artifact(semantic["path"], semantic["sha256"], semantic_path)
            semantic_document = json.loads(semantic_path.read_text(encoding="utf-8-sig"))
            if (semantic_document.get("source_sha256") != result.get("source_sha256")
                    or semantic_document.get("footprint") != vector.get("name")
                    or int(semantic_document.get("primitive_count", 0)) < 1
                    or len(semantic_document.get("primitives", [])) != int(semantic_document.get("primitive_count", 0))):
                raise ValueError(f"PcbLib vector semantic manifest failed identity/completeness gates: {semantic_path}")
            width, height = int(semantic.get("width", 0)), int(semantic.get("height", 0))
            if width < 1 or height < 1:
                raise ValueError(f"native PcbLib vector has invalid viewport dimensions: {semantic['path']}")
            primitives = semantic_document["primitives"]
            bounds = [primitive_geometry_bounds(item) for item in primitives]
            bounds = [item for item in bounds if item]
            if not bounds:
                raise ValueError(f"PcbLib vector IR has no native painting bounds: {semantic_path}")
            x1, y1 = min(item[0] for item in bounds), min(item[1] for item in bounds)
            x2, y2 = max(item[2] for item in bounds), max(item[3] for item in bounds)
            if x2 <= x1 or y2 <= y1:
                raise ValueError(f"PcbLib vector IR has degenerate native painting bounds: {semantic_path}")
            from PIL import Image
            with Image.open(png_path) as native_image:
                if native_image.size != (width,height):
                    raise ValueError(f"PcbLib SVG/native PNG viewport mismatch for {semantic['path']}")
                native_content_bounds = native_image.convert("RGB").getbbox()
            if not native_content_bounds:
                raise ValueError(f"native PcbLib PNG contains no visible geometry: {png_path}")
            native_left, native_top, native_right, native_bottom = native_content_bounds
            scale = min((native_right - native_left) / (x2 - x1),
                        (native_bottom - native_top) / (y2 - y1))
            cx, cy = (x1 + x2) / 2, (y1 + y2) / 2
            viewport_cx = (native_left + native_right) / 2
            viewport_cy = (native_top + native_bottom) / 2
            sx = lambda value: viewport_cx + (float(value) - cx) * scale
            sy = lambda value: viewport_cy - (float(value) - cy) * scale
            length = lambda value: max(.75, abs(float(value)) * scale)
            ns = "http://www.w3.org/2000/svg"; ET.register_namespace("", ns)
            root = ET.Element(f"{{{ns}}}svg", {"width": str(width), "height": str(height),
                "viewBox": f"0 0 {width} {height}", "preserveAspectRatio": "xMidYMid meet",
                "data-etch-footprint": str(vector.get("name")),
                "data-etch-semantic-sha256": str(semantic["sha256"])})
            metadata_node = ET.SubElement(root, f"{{{ns}}}metadata", {"id": "etch-native-link"})
            metadata_node.text = json.dumps({"schema": "org.etch.altium-pcblib-svg-link",
                "version": "1.0.0", "footprint": vector.get("name"), "view": "2d",
                "layer": vector.get("layer"), "semantic_sha256": semantic["sha256"],
                "primitive_count": semantic_document["primitive_count"]}, separators=(",", ":"))
            ET.SubElement(root, f"{{{ns}}}title").text = f"{vector.get('name')} — Altium typed 2D footprint geometry"
            ET.SubElement(root, f"{{{ns}}}rect", {"width": str(width), "height": str(height), "fill": "#000"})
            definitions = ET.SubElement(root, f"{{{ns}}}defs")
            body_pattern = ET.SubElement(definitions, f"{{{ns}}}pattern", {"id": "component-body-hatch",
                "width": "6", "height": "6", "patternUnits": "userSpaceOnUse",
                "patternTransform": "rotate(45)"})
            ET.SubElement(body_pattern, f"{{{ns}}}line", {"x1": "0", "y1": "0", "x2": "0", "y2": "6",
                "stroke": "#ff00ff", "stroke-width": "1"})
            represented = 0; fallback_count = 0
            requested_layer = canonical_layer(vector.get("layer")) if vector.get("layer") else ""
            def paint_priority(index_and_primitive: tuple[int, dict]) -> tuple[int, int]:
                index, primitive = index_and_primitive
                common, specific = primitive.get("common", {}), primitive.get("specific", {})
                kind, layer = specific.get("kind", "other"), canonical_layer(common.get("layer_name", ""))
                if kind == "component-body": return 0, index
                if kind == "pad": return 30, index
                if "overlay" in layer: return 40, index
                return 20, index

            for index, primitive in sorted(enumerate(primitives), key=paint_priority):
                common, specific = primitive.get("common", {}), primitive.get("specific", {})
                kind, layer_name = specific.get("kind", "other"), str(common.get("layer_name", ""))
                if requested_layer and canonical_layer(layer_name) not in {requested_layer, "multilayer"}:
                    continue
                color = layer_color(layer_name); attrs = {"data-primitive-index": str(index),
                    "data-kind": kind, "data-layer": layer_name, "fill": "none", "stroke": color}
                group = ET.SubElement(root, f"{{{ns}}}g", attrs)
                if kind == "pad":
                    if canonical_layer(layer_name) == "multilayer" and int(specific.get("mode", 0) or 0) != 0:
                        color = "#ff0000"
                        group.set("stroke", color)
                    px, py = sx(specific["x_internal"]), sy(specific["y_internal"])
                    pw, ph = length(specific["top_x_internal"]), length(specific["top_y_internal"])
                    shape = re.sub(r"[^a-z]", "", str(specific.get("top_shape_name", "")).lower())
                    if shape.startswith("e"): shape = shape[1:]
                    pad_transform = f"rotate({-float(specific.get('rotation_deg', 0)):.9g} {px:.9g} {py:.9g})"
                    if shape == "rounded":
                        # Altium's eRounded pad is a round-ended rectangle, not
                        # an ellipse.  The distinction is material for long
                        # gull-wing lands: an ellipse pinches the copper along
                        # its whole length, whereas the native painter keeps
                        # straight sides between semicircular ends.
                        radius = min(pw, ph) / 2
                        ET.SubElement(group, f"{{{ns}}}rect", {
                            "x": f"{px-pw/2:.9g}", "y": f"{py-ph/2:.9g}",
                            "width": f"{pw:.9g}", "height": f"{ph:.9g}",
                            "rx": f"{radius:.9g}", "ry": f"{radius:.9g}",
                            "fill": color, "transform": pad_transform,
                            "data-altium-pad-shape": "rounded"})
                    elif shape == "octagonal":
                        cut = min(pw, ph) * .22; points=[(px-pw/2+cut,py-ph/2),(px+pw/2-cut,py-ph/2),(px+pw/2,py-ph/2+cut),(px+pw/2,py+ph/2-cut),(px+pw/2-cut,py+ph/2),(px-pw/2+cut,py+ph/2),(px-pw/2,py+ph/2-cut),(px-pw/2,py-ph/2+cut)]
                        ET.SubElement(group, f"{{{ns}}}polygon", {"points": " ".join(f"{a:.9g},{b:.9g}" for a,b in points), "fill": color, "transform": pad_transform})
                    elif shape in {"rectangular", "roundedrectangular"}:
                        rect={"x":f"{px-pw/2:.9g}","y":f"{py-ph/2:.9g}","width":f"{pw:.9g}","height":f"{ph:.9g}","fill":color,"transform":pad_transform}
                        if shape == "roundedrectangular":
                            # Corner radius is geometry, not a stroke.  Do not
                            # feed it through length(), whose minimum-pixel
                            # floor visibly over-rounds tiny native corners.
                            corner = abs(float(specific.get("corner_radius_internal", 0) or 0)) * scale
                            if not corner: corner = min(pw, ph) * .2
                            radius = min(corner, min(pw, ph) / 2)
                            rect["rx"] = f"{radius:.9g}"; rect["ry"] = f"{radius:.9g}"
                            rect["data-altium-pad-shape"] = "rounded-rectangular"
                        ET.SubElement(group, f"{{{ns}}}rect", rect)
                    else:
                        raise ValueError(f"unsupported Altium pad shape {specific.get('top_shape_name')!r} in {semantic_path}")
                    hole=float(specific.get("hole_size_internal",0) or 0)
                    if hole>0:
                        hw=float(specific.get("hole_width_internal",0) or hole); hd=length(hole); hwd=length(hw)
                        hole_type = int(specific.get("hole_type", 0) or 0)
                        hole_attrs = {"data-hole-type": str(hole_type), "fill": "#009999",
                            "transform": f"rotate({-float(specific.get('hole_rotation_deg',0)):.9g} {px:.9g} {py:.9g})"}
                        if hole_type == 1:
                            # Altium's eRectangularHole: used for routed square or
                            # rectangular locator slots.  It is intentionally not
                            # rounded into an obround.
                            ET.SubElement(group, f"{{{ns}}}rect", {**hole_attrs,
                                "x": f"{px-hwd/2:.9g}", "y": f"{py-hd/2:.9g}",
                                "width": f"{hwd:.9g}", "height": f"{hd:.9g}",
                                "data-altium-hole-shape": "rectangular"})
                        elif hole_type == 2:
                            # Altium's rounded slot/obround.  rx/ry is limited by
                            # the minor axis so long slots retain straight sides.
                            radius = min(hwd, hd) / 2
                            ET.SubElement(group, f"{{{ns}}}rect", {**hole_attrs,
                                "x": f"{px-hwd/2:.9g}", "y": f"{py-hd/2:.9g}",
                                "width": f"{hwd:.9g}", "height": f"{hd:.9g}",
                                "rx": f"{radius:.9g}", "ry": f"{radius:.9g}",
                                "data-altium-hole-shape": "slot"})
                        elif hole_type == 0:
                            ET.SubElement(group, f"{{{ns}}}ellipse", {**hole_attrs,
                                "cx": f"{px:.9g}", "cy": f"{py:.9g}",
                                "rx": f"{hwd/2:.9g}", "ry": f"{hd/2:.9g}",
                                "data-altium-hole-shape": "round"})
                        else:
                            raise ValueError(f"unsupported Altium hole type {hole_type} in {semantic_path}")
                elif kind == "track":
                    ET.SubElement(group, f"{{{ns}}}line", {"x1":f"{sx(specific['x1_internal']):.9g}","y1":f"{sy(specific['y1_internal']):.9g}","x2":f"{sx(specific['x2_internal']):.9g}","y2":f"{sy(specific['y2_internal']):.9g}","stroke-width":f"{length(specific['width_internal']):.9g}","stroke-linecap":"round"})
                elif kind == "arc":
                    acx, acy, radius=sx(specific["center_x_internal"]),sy(specific["center_y_internal"]),length(specific["radius_internal"])
                    start,end=map(math.radians,(float(specific["start_angle_deg"]),float(specific["end_angle_deg"])))
                    raw_delta=float(specific["end_angle_deg"])-float(specific["start_angle_deg"])
                    if abs(raw_delta)>=360-1e-7:
                        ET.SubElement(group,f"{{{ns}}}circle",{"cx":f"{acx:.9g}","cy":f"{acy:.9g}","r":f"{radius:.9g}","stroke-width":f"{length(specific['width_internal']):.9g}"})
                    else:
                        ax1,ay1=acx+radius*math.cos(start),acy-radius*math.sin(start); ax2,ay2=acx+radius*math.cos(end),acy-radius*math.sin(end)
                        delta=raw_delta%360
                        ET.SubElement(group,f"{{{ns}}}path",{"d":f"M {ax1:.9g} {ay1:.9g} A {radius:.9g} {radius:.9g} 0 {1 if delta>180 else 0} 0 {ax2:.9g} {ay2:.9g}","stroke-width":f"{length(specific['width_internal']):.9g}"})
                elif kind == "fill":
                    fx,fy=sx(specific["location_x_internal"]),sy(specific["location_y_internal"]); fw,fh=length(specific["length_internal"]),length(specific["width_internal"])
                    ET.SubElement(group,f"{{{ns}}}rect",{"x":f"{fx-fw/2:.9g}","y":f"{fy-fh/2:.9g}","width":f"{fw:.9g}","height":f"{fh:.9g}","fill":color,"transform":f"rotate({-float(specific.get('rotation_deg',0)):.9g} {fx:.9g} {fy:.9g})"})
                elif kind == "text":
                    tx,ty=sx(specific["x_internal"]),sy(specific["y_internal"])
                    node=ET.SubElement(group,f"{{{ns}}}text",{"x":f"{tx:.9g}","y":f"{ty:.9g}","fill":color,"stroke":"none","font-family":str(specific.get("font_name") or "sans-serif"),"font-size":f"{length(specific.get('size_internal',1)):.9g}","transform":f"rotate({-float(specific.get('rotation_deg',0)):.9g} {tx:.9g} {ty:.9g})"}); node.text=str(specific.get("text") or specific.get("underlying") or "")
                elif kind == "region" and specific.get("main_contour",{}).get("points"):
                    contours=[specific["main_contour"],*specific.get("holes",[])]
                    path=[]
                    for contour in contours:
                        points=contour.get("points",[])
                        if points: path.append("M "+" L ".join(f"{sx(point['x_internal']):.9g} {sy(point['y_internal']):.9g}" for point in points)+" Z")
                    ET.SubElement(group,f"{{{ns}}}path",{"d":" ".join(path),"fill":color,"fill-rule":"evenodd"})
                elif kind == "component-body":
                    box = common.get("paint_bounds_internal")
                    if not box: raise ValueError(f"component body has no native projection bounds: {semantic_path}")
                    bx1,bx2=sx(box["x1"]),sx(box["x2"]); by1,by2=sy(box["y1"]),sy(box["y2"])
                    ET.SubElement(group,f"{{{ns}}}rect",{"x":f"{min(bx1,bx2):.9g}","y":f"{min(by1,by2):.9g}",
                        "width":f"{abs(bx2-bx1):.9g}","height":f"{abs(by2-by1):.9g}","fill":"url(#component-body-hatch)",
                        "stroke":"#ff00ff","stroke-width":"1"})
                else:
                    box=common.get("paint_bounds_internal")
                    if not box: raise ValueError(f"unrepresentable PcbLib primitive {index} in {semantic_path}")
                    bx1,bx2=sx(box["x1"]),sx(box["x2"]); by1,by2=sy(box["y1"]),sy(box["y2"])
                    ET.SubElement(group,f"{{{ns}}}rect",{"x":f"{min(bx1,bx2):.9g}","y":f"{min(by1,by2):.9g}","width":f"{abs(bx2-bx1):.9g}","height":f"{abs(by2-by1):.9g}","stroke-dasharray":"4 3"}); fallback_count+=1
                represented += 1
            ET.ElementTree(root).write(svg_path, encoding="utf-8", xml_declaration=True)
            if rasterizer:
                raster_path=output_directory/f"{stem}.svg-validation.png"
                process=subprocess.run([rasterizer,"-w",str(width),"-h",str(height),"-o",str(raster_path),str(svg_path)],capture_output=True,text=True,timeout=60,check=False)
                if process.returncode!=0 or not raster_path.is_file(): raise RuntimeError(f"SVG raster validation failed for {svg_path}: {process.stderr.strip()}")
            digest = hashlib.sha256(svg_path.read_bytes()).hexdigest()
            svg = {"format": "svg", "path": str(svg_path), "sha256": digest,
                   "bytes": svg_path.stat().st_size, "width": width, "height": height,
                   "vector_element_count": represented, "bitmap_element_count": 0,
                   "source_format": "altium-typed-ir", "source_sha256": semantic["sha256"],
                   "native_png_sha256": capture["sha256"], "semantic_sha256": semantic["sha256"],
                   "semantic_path": str(semantic_path), "primitive_count": semantic_document["primitive_count"],
                   "converter": "typed-ir-to-svg", "fallback_bounds_count": fallback_count,
                   "validation": {"passed": True, "identity_bound": True,
                                  "represented_primitive_count": represented,
                                  "native_png_viewport_match": True,
                                  "native_png_content_bounds": list(native_content_bounds),
                                  "fit_source": "native PNG content bounds + typed primitive geometry bounds",
                                  "native_png_role": "pixel-authoritative visual referee",
                                  "semantic_ir_role": "dimension-authoritative geometry"}}
            vector["local_png_path"] = str(png_path)
            vector["local_semantic_path"] = str(semantic_path); vector["svg"] = svg
            svg_path.with_suffix(".svg.json").write_text(json.dumps(svg, indent=2) + "\n", encoding="utf-8")
            converted.append(svg)
        result["svg_count"] = len(converted); result["svg"] = converted
        result["formats"] = sorted(set(result.get("formats", [])) | {"svg"})
        result["vector_backend"] = "typed IPCB_LibComponent primitive IR to text-preserving SVG"
        result["vector_validation"] = "no embedded bitmap + hash-bound native PNG + complete typed primitive manifest + exact viewport"
        return result

    def render_library(self, path: str, output_directory: str, **options) -> dict:
        """Render a library, transparently splitting requests at the native 512-capture limit.

        Every chunk still runs through Altium's native ``render.library`` action.  The
        client only schedules bounded chunks and verifies their combined accounting;
        it never synthesizes or substitutes a render.
        """
        requested_formats = [str(value).lower() for value in options.get("formats", [])]
        wants_svg = "svg" in requested_formats
        svg_output = options.pop("svg_output_directory", None)
        svg_converter = options.pop("svg_converter", None)
        svg_rasterizer = options.pop("svg_rasterizer", None)
        svg_text_mode = options.pop("svg_text_mode", "text")
        if wants_svg:
            if not path.lower().endswith((".schlib", ".pcblib")):
                raise ValueError("SVG vector rendering is supported for SchLib and PcbLib files")
            if svg_output is None:
                raise ValueError("svg_output_directory is required when formats includes svg")
            native_formats = [value for value in requested_formats if value != "svg"]
            vector_format = "emf" if path.lower().endswith(".schlib") else "ir"
            if vector_format not in native_formats:
                native_formats.append(vector_format)
            options["formats"] = native_formats
        base = {"path": path, "output_directory": output_directory, **options}
        chunks: list[dict] = []
        if path.lower().endswith(".pcblib") and options.get("components"):
            views = options.get("views") or ([] if options.get("layers") else ["2d"])
            captures_per_component = len(views) + len(options.get("layers") or [])
            if captures_per_component <= 0:
                captures_per_component = 1
            chunk_size = max(1, 512 // captures_per_component)
            components = list(options["components"])
            chunks = [{**base, "components": components[index:index + chunk_size]}
                      for index in range(0, len(components), chunk_size)]
        elif path.lower().endswith(".schlib") and options.get("symbols"):
            current: list[dict] = []; current_count = 0
            for symbol in options["symbols"]:
                parts = int(symbol.get("parts", 1))
                if parts > 512:
                    raise ValueError(f"one symbol exceeds the native 512-capture limit: {symbol.get('name')}")
                if current and current_count + parts > 512:
                    chunks.append({**base, "symbols": current}); current = []; current_count = 0
                current.append(symbol); current_count += parts
            if current:
                chunks.append({**base, "symbols": current})
        if len(chunks) <= 1:
            result = self.call("render.library", chunks[0] if chunks else base)
            if not wants_svg:return result
            return (self._convert_schematic_vectors(result,Path(svg_output),svg_converter,svg_text_mode)
                    if path.lower().endswith(".schlib") else
                    self._convert_pcb_vectors(result,Path(svg_output),svg_converter,svg_rasterizer))

        results = [self.call("render.library", chunk) for chunk in chunks]
        source_hashes = {result.get("source_sha256") for result in results}
        kinds = {result.get("kind") for result in results}
        if len(source_hashes) != 1 or None in source_hashes:
            raise ValueError("render batches do not describe one hash-identical library")
        if len(kinds) != 1 or None in kinds:
            raise ValueError("render batches do not describe one library kind")
        captures = [capture for result in results for capture in result.get("captures", [])]
        vectors = [vector for result in results for vector in result.get("vectors", [])]
        keys = [(capture.get("name"), capture.get("part"), capture.get("view"), capture.get("layer"))
                for capture in captures]
        if len(keys) != len(set(keys)):
            raise ValueError("render batches returned duplicate component/part/view/layer captures")
        expected = sum(int(result.get("capture_count", -1)) for result in results)
        if expected != len(captures):
            raise ValueError(f"render batch capture accounting mismatch: declared {expected}, returned {len(captures)}")
        merged = {
            "status": "succeeded", "kind": next(iter(kinds)), "path": path,
            "source_sha256": next(iter(source_hashes)), "capture_count": len(captures),
            "vector_count": len(vectors), "vectors": vectors,
            "formats": sorted({str(value) for result in results for value in result.get("formats", [])}),
            "elapsed_ms": sum(float(result.get("elapsed_ms", 0)) for result in results),
            "captures": captures, "batch_count": len(results),
            "batches": [{"capture_count": result.get("capture_count"),
                         "elapsed_ms": result.get("elapsed_ms")} for result in results],
            "layer_render_mode": results[0].get("layer_render_mode"),
            "authority": "bounded client batching of Altium native render.library actions",
        }
        if not wants_svg:return merged
        return (self._convert_schematic_vectors(merged,Path(svg_output),svg_converter,svg_text_mode)
                if path.lower().endswith(".schlib") else
                self._convert_pcb_vectors(merged,Path(svg_output),svg_converter,svg_rasterizer))

    def run_outjob(self, project_path: str, path: str, output_directory: str,
                   *, output_kind: str, output_medium: str | None = None,
                   overwrite_existing: bool = True, open_output: bool = False,
                   pdf_page: dict | None = None, variant_name: str | None = None) -> dict:
        """Run one exact persisted native OutJob container with fresh-output gates."""
        params = {"project_path": project_path, "path": path,
                  "output_directory": output_directory, "output_kind": output_kind,
                  "overwrite_existing": overwrite_existing, "open_output": open_output}
        if output_medium is not None:
            params["output_medium"] = output_medium
        if pdf_page is not None:
            params["pdf_page"] = pdf_page
        if variant_name is not None:
            params["variant_name"] = variant_name
        return self.call("outjob.run", params)

    def apply_outjob(self, project_path: str, path: str, expected_sha256: str,
                     target_medium: str, outputs: list[dict], *,
                     output_path: str | None = None) -> dict:
        params = {"project_path": project_path, "path": path,
                  "expected_sha256": expected_sha256, "target_medium": target_medium,
                  "outputs": outputs}
        if output_path is not None: params["output_path"] = output_path
        return self.call("outjob.apply", params)

    def inspect_outjob(self, project_path: str, path: str, **options) -> dict:
        return self.call("outjob.inspect", {
            "project_path": project_path, "path": path, **options})

    def validate_bom(self, project_path: str, bom_path: str, **options) -> dict:
        return self.call("bom.validate", {
            "project_path": project_path, "bom_path": bom_path, **options})

    def inspect_bom(self, project_path: str, **options) -> dict:
        return self.call("bom.inspect", {"project_path": project_path, **options})

    def diff_bom(self, before_path: str, after_path: str, **options) -> dict:
        return self.call("bom.diff", {"before_path": before_path,
            "after_path": after_path, **options})

    def plan_bom(self, project_path: str, expected_project_sha256: str,
                 updates: list[dict], **options) -> dict:
        return self.call("bom.plan", {"project_path": project_path,
            "expected_project_sha256": expected_project_sha256,
            "updates": updates, **options})

    def apply_bom(self, project_path: str, expected_project_sha256: str,
                  updates: list[dict], expected_plan_hash: str, **options) -> dict:
        return self.call("bom.apply", {"project_path": project_path,
            "expected_project_sha256": expected_project_sha256,
            "updates": updates, "expected_plan_hash": expected_plan_hash, **options})

    def export_bom(self, project_path: str, output_path: str, **options) -> dict:
        return self.call("bom.export", {"project_path": project_path,
            "output_path": output_path, **options})

    def apply_pcb_construction(self, path: str, expected_sha256: str, **desired) -> dict:
        return self.call("pcb.construction.apply", {
            "path": path, "expected_sha256": expected_sha256, **desired})

    def inspect_routing(self, path: str, **constraints) -> dict:
        return self.call("pcb.routing.inspect", {"path": path, **constraints})

    def apply_routing_constraints(self, path: str, expected_sha256: str,
                                  rules: list[dict], *, allow_replace: bool = False) -> dict:
        return self.call("pcb.routing.constraints.apply", {"path": path,
            "expected_sha256": expected_sha256, "rules": rules,
            "allow_replace": allow_replace})

    def import_pcb_geometry(self, path: str, expected_sha256: str,
                            source_path: str, format: str, **mapping) -> dict:
        return self.call("pcb.import", {"path": path,
            "expected_sha256": expected_sha256, "source_path": source_path,
            "format": format, **mapping})

    def export_pcb(self, format: str, **params) -> dict:
        return self.call("pcb.export", {"format": format, **params})

    def inspect_project_parameters(self, project_path: str, *, artifact_path: str | None = None) -> dict:
        params = {"project_path": project_path}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("project.parameters.inspect", params)

    def inspect_schematic_topology(self, project_path: str, *, compile: bool = True,
                                   artifact_path: str | None = None) -> dict:
        """Return native source bus/harness topology and compiled harness impact."""
        params: dict = {"project_path": project_path, "compile": compile}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("schematic.topology.inspect", params)

    def snapshot_project(self, project_path: str, *, compile: bool = True,
                         artifact_path: str | None = None) -> dict:
        params: dict = {"project_path": project_path, "compile": compile}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("project.snapshot", params)

    def diff_project_snapshots(self, before_path: str, after_path: str,
                               *, artifact_path: str | None = None) -> dict:
        params: dict = {"before_path": before_path, "after_path": after_path}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("project.semantic_diff", params)

    def compile_project_incremental(self, project_path: str, previous_snapshot_path: str,
                                    *, verify_full: bool = True,
                                    artifact_path: str | None = None) -> dict:
        params: dict = {"project_path": project_path,
                        "previous_snapshot_path": previous_snapshot_path,
                        "verify_full": verify_full}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("project.compile_incremental", params)

    def explain_project_compile(self, project_path: str, previous_snapshot_path: str,
                                *, verify_full: bool = True,
                                artifact_path: str | None = None) -> dict:
        params = {"project_path": project_path,
                  "previous_snapshot_path": previous_snapshot_path,
                  "verify_full": verify_full}
        if artifact_path is not None: params["artifact_path"] = artifact_path
        return self.call("project.compile.explain", params)

    def inspect_design_state(self, project_path: str, **options) -> dict:
        return self.call("design.state.inspect", {"project_path": project_path, **options})

    def diff_design_state(self, before_path: str, after_path: str, **options) -> dict:
        return self.call("design.state.diff", {"before_path": before_path,
            "after_path": after_path, **options})

    def plan_design_state(self, project_path: str, desired_state_path: str,
                          *, change_set: dict | None = None) -> dict:
        params = {"project_path": project_path, "desired_state_path": desired_state_path}
        if change_set is not None: params["change_set"] = change_set
        return self.call("design.state.plan", params)

    def apply_design_state(self, project_path: str, desired_state_path: str,
                           change_set: dict, expected_plan_hash: str) -> dict:
        return self.call("design.state.apply", {"project_path": project_path,
            "desired_state_path": desired_state_path, "change_set": change_set,
            "expected_plan_hash": expected_plan_hash})

    def describe_pcb_eco(self, **params) -> dict:
        return self.call("pcb.eco.describe", params)

    def apply_multiboard_collision_waivers(self, path: str, expected_sha256: str,
                                           waivers: list[dict], **options) -> dict:
        return self.call("multiboard.assembly.waivers.apply", {"path": path,
            "expected_sha256": expected_sha256, "waivers": waivers, **options})

    def plan_multiboard_assembly(self, path: str, expected_sha256: str,
                                 **desired) -> dict:
        return self.call("multiboard.assembly.plan", {"path": path,
            "expected_sha256": expected_sha256, **desired})

    def apply_multiboard_assembly(self, path: str, expected_sha256: str,
                                  expected_plan_hash: str, **desired) -> dict:
        return self.call("multiboard.assembly.apply", {"path": path,
            "expected_sha256": expected_sha256,
            "expected_plan_hash": expected_plan_hash, **desired})

    def apply_project_parameters(self, project_path: str, expected_sha256: str,
                                 variables: dict[str, str], *, remove: list[str] | None = None) -> dict:
        return self.call("project.parameters.apply", {"project_path": project_path,
            "expected_sha256": expected_sha256, "variables": variables, "remove": remove or []})

    def messages(self, **filters) -> dict:
        """Return Altium's typed native Messages-panel snapshot."""
        return self.call("workspace.messages", filters)

    def inspect_pcb_grids(self, path: str) -> dict:
        return self.call("pcb.grids.inspect", {"path": path})

    def apply_pcb_grids(self, path: str, expected_sha256: str, **settings) -> dict:
        return self.call("pcb.grids.apply", {"path": path,
            "expected_sha256": expected_sha256, **settings})

    def inspect_vcs(self, project_path: str, *, files: list[str] | None = None) -> dict:
        params = {"project_path": project_path}
        if files is not None: params["files"] = files
        return self.call("vcs.inspect", params)

    def initialize_local_git(self, project_path: str, *, files: list[str] | None = None,
                             initial_commit_message: str | None = None) -> dict:
        params: dict = {"project_path": project_path}
        if files is not None: params["files"] = files
        if initial_commit_message is not None:
            params["initial_commit_message"] = initial_commit_message
        return self.call("vcs.initialize", params)

    def vcs_stage(self, project_path: str, files: list[str], *, comment: str = "") -> dict:
        return self.call("vcs.stage", {"project_path": project_path,
            "files": files, "comment": comment})

    def vcs_commit(self, project_path: str, files: list[str], message: str,
                   *, stage: bool = True) -> dict:
        return self.call("vcs.commit", {"project_path": project_path,
            "files": files, "message": message, "stage": stage})

    def vcs_update(self, project_path: str, files: list[str], *, recurse: bool = True) -> dict:
        return self.call("vcs.update", {"project_path": project_path,
            "files": files, "recurse": recurse})

    def vcs_revert(self, project_path: str, files: list[str]) -> dict:
        return self.call("vcs.revert", {"project_path": project_path, "files": files})

    def vcs_push(self, project_path: str, *, remote: str | None = None) -> dict:
        params = {"project_path": project_path}
        if remote is not None: params["remote"] = remote
        return self.call("vcs.push", params)

    def inspect_draftsman(self, path: str, artifact_path: str) -> dict:
        """Inspect native PCBDwf pages and items into an atomic JSON artifact."""
        return self.call("draftsman.inspect", {"path": path, "artifact_path": artifact_path})

    def initialize_draftsman(self, *, project_path: str, pcb_path: str, path: str,
                             template_path: str, items: list[dict] | None = None,
                             overwrite: bool = False) -> dict:
        """Create, bind, refresh and populate a native project-owned PCBDwf."""
        return self.call("draftsman.initialize", {
            "project_path": project_path, "pcb_path": pcb_path, "path": path,
            "template_path": template_path, "items": items or [], "overwrite": overwrite})

    def apply_draftsman(self, path: str, expected_sha256: str,
                        operations: list[dict]) -> dict:
        """Apply hash-bound native Draftsman page/item operations with rollback."""
        return self.call("draftsman.apply", {
            "path": path, "expected_sha256": expected_sha256,
            "operations": operations})

    def export_draftsman_pdf(self, path: str, output_path: str,
                             *, overwrite: bool = True) -> dict:
        """Export a PCBDwf through Draftsman's native silent PDF action."""
        return self.call("draftsman.export_pdf", {
            "path": path, "output_path": output_path, "overwrite": overwrite})

    def visual_inspect(self, path: str, output_directory: str, manifest_path: str,
                       semantic_artifact_path: str, **options) -> dict:
        """Capture native editor evidence and typed semantic state in one Altium job."""
        return self.call("visual.inspect", {
            "path": path, "output_directory": output_directory,
            "manifest_path": manifest_path,
            "semantic_artifact_path": semantic_artifact_path, **options})

    def initialize_library(self, path: str, template_path: str | None = None, *, overwrite: bool = False) -> dict:
        """Create an empty native SchLib or PcbLib and return its close/reopen state hash.

        A PcbLib needs ``template_path``; a SchLib without one is created by Altium (OpenNewDocument).
        """
        params = {"path": path, "overwrite": overwrite}
        if template_path:
            params["template_path"] = template_path
        return self.call("library.initialize", params)

    def refresh_library_state(self, path: str, bundle_path: str, **options) -> dict:
        """Export exact whole-library native state and its fail-closed loss report."""
        return self.call("library.refresh", {"path": path, "bundle_path": bundle_path, **options})

    def import_library_state(self, path: str, desired_bundle_path: str, state_path: str,
                             adoption_report_path: str, **options) -> dict:
        """Adopt a native library into desired/state artifacts without mutating it."""
        return self.call("library.import", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "state_path": state_path, "adoption_report_path": adoption_report_path,
            **options})

    def plan_library_state(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Create a fresh, hash-bound semantic plan without mutating Altium state."""
        return self.call("library.state.plan", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def plan_design_pcb(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Create a hash-bound PcbDoc IR-v2 plan without native mutation."""
        return self.call("design.pcb.plan", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def plan_design_outjob(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Create a hash-bound low-tier OutJob IR-v2 plan without native mutation."""
        return self.call("design.outjob.plan", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def plan_design_draftsman(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Create a hash-bound low-tier Draftsman IR-v2 plan."""
        return self.call("design.draftsman.plan", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def plan_design_workspace(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Create a hash-bound low-tier workspace IR-v2 plan."""
        return self.call("design.workspace.plan", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def review_library_state(self, path: str, desired_bundle_path: str, plan_path: str,
                             review_path: str, output_directory: str, **options) -> dict:
        """Stale-check a saved plan and natively render only affected resources."""
        return self.call("library.state.review", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, "review_path": review_path,
            "output_directory": output_directory, **options})

    def apply_library_state(self, path: str, desired_bundle_path: str,
                            plan_path: str, **options) -> dict:
        """Apply an approved plan transactionally and prove an empty second plan."""
        return self.call("library.state.apply", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, **options})

    def apply_design_pcb(self, path: str, desired_bundle_path: str,
                         plan_path: str, **options) -> dict:
        """Apply an exact approved PcbDoc IR-v2 plan and prove convergence."""
        return self.call("design.pcb.apply", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, **options})

    def apply_design_outjob(self, path: str, desired_bundle_path: str,
                            plan_path: str, **options) -> dict:
        """Apply a clean OutJob plan and prove exact native convergence."""
        return self.call("design.outjob.apply", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, **options})

    def apply_design_draftsman(self, path: str, desired_bundle_path: str,
                               plan_path: str, **options) -> dict:
        """Apply a clean Draftsman plan and prove exact native convergence."""
        return self.call("design.draftsman.apply", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, **options})

    def apply_design_workspace(self, path: str, desired_bundle_path: str,
                               plan_path: str, **options) -> dict:
        """Apply a clean workspace plan and prove exact native convergence."""
        return self.call("design.workspace.apply", {
            "path": path, "desired_bundle_path": desired_bundle_path,
            "plan_path": plan_path, **options})

    def converge_library_state(self, path: str, desired_bundle_path: str, **options) -> dict:
        """Refresh, plan, stage, apply, re-export and prove native convergence."""
        return self.call("library.converge", {
            "path": path, "desired_bundle_path": desired_bundle_path, **options})

    def converge_library_states(self, items: list[dict], *,
                                continue_on_error: bool = False) -> dict:
        """Converge 1..256 libraries serially inside one native Altium job.

        Each item is the params object for ``library.converge``. The plugin is
        still the sole planner; this helper only wraps the ordered items in the
        promoted in-plugin bulk executor.
        """
        if not 1 <= len(items) <= 256:
            raise ValueError("library convergence batch requires 1..256 items")
        if any(not isinstance(item, dict) for item in items):
            raise TypeError("every library convergence batch item must be a dict")
        return self.call("bulk.execute", {
            "operations": [{"action": "library.converge", "params": item}
                           for item in items],
            "continue_on_error": continue_on_error,
        })

    def recover_library_state(self, path: str, *, mode: str = "inspect") -> dict:
        """Inspect or roll back durable whole-library transaction journals."""
        return self.call("library.recover", {"path": path, "mode": mode})

    def capture_library_generator(self, path: str, bundle_path: str, inputs: dict,
                                  **options) -> dict:
        """Capture an Altium-native generator result as a content-addressed data source."""
        return self.call("library.generator.capture", {
            "path": path, "bundle_path": bundle_path, "inputs": inputs, **options})

    def validate_component_template(self, path: str) -> dict:
        """Validate one hash-pinned local component-template inheritance chain."""
        return self.call("library.template.validate", {"path": path})

    def plan_component_template(self, instance_path: str, *, observed_path: str | None = None) -> dict:
        """Resolve an instance and plan canonical Component IR create/update/no-op."""
        params = {"instance_path": instance_path}
        if observed_path is not None:
            params["observed_path"] = observed_path
        return self.call("library.template.plan", params)

    def apply_component_template(self, instance_path: str, output_path: str,
                                 expected_plan_hash: str, *,
                                 expected_output_sha256: str | None = None) -> dict:
        """Publish an approved component-template plan with stale-state protection."""
        params = {"instance_path": instance_path, "output_path": output_path,
                  "expected_plan_hash": expected_plan_hash}
        if expected_output_sha256 is not None:
            params["expected_output_sha256"] = expected_output_sha256
        return self.call("library.template.apply", params)

    def plan_library_schema_migration(self, source_path: str,
                                      *, target_version: str | None = None,
                                      plan_path: str | None = None,
                                      expected_plan_output_sha256: str | None = None) -> dict:
        """Dry-run an ordered, lossless library/provider-state migration chain."""
        params = {"source_path": source_path}
        if target_version is not None:
            params["target_version"] = target_version
        if plan_path is not None:
            params["plan_path"] = plan_path
        if expected_plan_output_sha256 is not None:
            params["expected_plan_output_sha256"] = expected_plan_output_sha256
        return self.call("library.schema.plan", params)

    def apply_library_schema_migration(self, source_path: str, destination_path: str,
                                       expected_source_sha256: str, expected_plan_hash: str,
                                       *, expected_destination_sha256: str | None = None,
                                       target_version: str | None = None,
                                       receipt_path: str | None = None,
                                       expected_receipt_sha256: str | None = None) -> dict:
        """Publish an approved migration atomically with durable lossless receipt."""
        params = {"source_path": source_path, "destination_path": destination_path,
                  "expected_source_sha256": expected_source_sha256,
                  "expected_plan_hash": expected_plan_hash}
        if expected_destination_sha256 is not None:
            params["expected_destination_sha256"] = expected_destination_sha256
        if target_version is not None:
            params["target_version"] = target_version
        if receipt_path is not None:
            params["receipt_path"] = receipt_path
        if expected_receipt_sha256 is not None:
            params["expected_receipt_sha256"] = expected_receipt_sha256
        return self.call("library.schema.apply", params)

    def apply_footprint_ir(self, path: str, expected_sha256: str, document: dict,
                           *, asset_root: Path, asset_native_paths: dict[str, str] | None = None,
                           layer_map: dict[str, str] | None = None,
                           action: str = "create") -> dict:
        """Apply one validated Footprint IR resource through the managed native writer."""
        from .managed_library import managed_apply_request
        request = managed_apply_request(path, expected_sha256, document,
                                        asset_root=asset_root, asset_native_paths=asset_native_paths,
                                        layer_map=layer_map, action=action)
        self.call("library.plan", request)
        return self.call("library.apply", request)

    def apply_symbol_ir(self, path: str, expected_sha256: str, documents: list[dict], *,
                        action: str = "create", allow_delete: bool = False) -> dict:
        """Plan and apply validated Symbol IR documents to a native SchLib."""
        from .managed_symbol import managed_symbol_request
        request = managed_symbol_request(path, expected_sha256, documents,
                                         action=action, allow_delete=allow_delete)
        self.call("library.plan", request)
        return self.call("library.apply", request)

    def plan_schematic_ir(self, path: str, expected_sha256: str, document: dict, *,
                          asset_root: Path | None = None,
                          asset_native_paths: dict[str, str] | None = None,
                          operation: str = "create", allow_delete: bool = False) -> dict:
        """Plan the promoted subset of canonical SchDoc IR using stable native IDs."""
        from .managed_schematic import managed_schematic_request
        request = managed_schematic_request(path, expected_sha256, document,
                                            asset_root=asset_root,
                                            asset_native_paths=asset_native_paths,
                                            operation=operation, allow_delete=allow_delete)
        return self.call("schematic.plan", request)

    def apply_schematic_ir(self, path: str, expected_sha256: str, document: dict, *,
                           asset_root: Path | None = None,
                           asset_native_paths: dict[str, str] | None = None,
                           operation: str = "create", allow_delete: bool = False) -> dict:
        """Plan and apply the promoted subset of canonical SchDoc IR."""
        from .managed_schematic import managed_schematic_request
        request = managed_schematic_request(path, expected_sha256, document,
                                            asset_root=asset_root,
                                            asset_native_paths=asset_native_paths,
                                            operation=operation, allow_delete=allow_delete)
        self.call("schematic.plan", request)
        return self.call("schematic.apply", request)


def _route_template(method: str, path: str) -> str:
    from .etch_profile import route_template
    return route_template(method, path)


def _note_profiled_job(job: object) -> None:
    from .etch_profile import CLIENT
    if CLIENT.enabled and isinstance(job, dict):
        CLIENT.note_job(job.get("id"))

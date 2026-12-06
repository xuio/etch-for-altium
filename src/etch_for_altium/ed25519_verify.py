"""Ed25519 signature VERIFICATION only (RFC 8032, section 5.1.7), pure Python, standard library only.

etch uses it to check the Windows installer an update downloads against the public key shipped with etch
(etch_update.py). There is deliberately no signing code here: the release workflow signs with OpenSSL.

The arithmetic follows the RFC's reference description (extended homogeneous coordinates, section 5.1.4):
point decoding rejects non-canonical y and points not on the curve, S must be below the group order L, and
the check is the cofactorless group equation [S]B == R + [k]A. It is not constant-time, which does not matter for
verification (everything it handles is public). tests/test_etch_update.py runs it against the RFC 8032 test vectors.
"""
from __future__ import annotations

import hashlib
from typing import Iterable

__all__ = ["verify", "verify_chunks", "public_key_from_pem", "SIGNATURE_BYTES", "PUBLIC_KEY_BYTES"]

SIGNATURE_BYTES = 64
PUBLIC_KEY_BYTES = 32

_P = 2 ** 255 - 19
_L = 2 ** 252 + 27742317777372353535851937790883648493
_D = -121665 * pow(121666, _P - 2, _P) % _P
_SQRT_M1 = pow(2, (_P - 1) // 4, _P)

# DER prefix of an Ed25519 SubjectPublicKeyInfo (RFC 8410): SEQUENCE { SEQUENCE { OID 1.3.101.112 } BIT STRING }.
_SPKI_PREFIX = bytes.fromhex("302a300506032b6570032100")


def _inv(x: int) -> int:
    return pow(x, _P - 2, _P)


def _recover_x(y: int, sign: int) -> int | None:
    if y >= _P:
        return None
    x2 = (y * y - 1) * _inv(_D * y * y + 1) % _P
    if x2 == 0:
        return None if sign else 0
    x = pow(x2, (_P + 3) // 8, _P)
    if (x * x - x2) % _P != 0:
        x = x * _SQRT_M1 % _P
    if (x * x - x2) % _P != 0:
        return None
    if (x & 1) != sign:
        x = _P - x
    return x


_GY = 4 * _inv(5) % _P
_GX = _recover_x(_GY, 0)
_G = (_GX, _GY, 1, _GX * _GY % _P)
_IDENTITY = (0, 1, 1, 0)


def _add(a: tuple[int, int, int, int], b: tuple[int, int, int, int]) -> tuple[int, int, int, int]:
    x1, y1, z1, t1 = a
    x2, y2, z2, t2 = b
    pa = (y1 - x1) * (y2 - x2) % _P
    pb = (y1 + x1) * (y2 + x2) % _P
    pc = t1 * 2 * _D * t2 % _P
    pd = z1 * 2 * z2 % _P
    e, f, g, h = pb - pa, pd - pc, pd + pc, pb + pa
    return (e * f % _P, g * h % _P, f * g % _P, e * h % _P)


def _mul(scalar: int, point: tuple[int, int, int, int]) -> tuple[int, int, int, int]:
    result = _IDENTITY
    while scalar > 0:
        if scalar & 1:
            result = _add(result, point)
        point = _add(point, point)
        scalar >>= 1
    return result


def _equal(a: tuple[int, int, int, int], b: tuple[int, int, int, int]) -> bool:
    x1, y1, z1, _ = a
    x2, y2, z2, _ = b
    return (x1 * z2 - x2 * z1) % _P == 0 and (y1 * z2 - y2 * z1) % _P == 0


def _decode_point(data: bytes) -> tuple[int, int, int, int] | None:
    if len(data) != 32:
        return None
    y = int.from_bytes(data, "little")
    sign = y >> 255
    y &= (1 << 255) - 1
    x = _recover_x(y, sign)
    if x is None:
        return None
    return (x, y, 1, x * y % _P)


def verify_chunks(public_key: bytes, chunks: Iterable[bytes], signature: bytes) -> bool:
    """True only when ``signature`` is a valid Ed25519 signature by ``public_key`` over the concatenated ``chunks``
    (streamed, so a large installer is never held in memory). Any malformed input gives False, never an exception."""
    if len(public_key) != PUBLIC_KEY_BYTES or len(signature) != SIGNATURE_BYTES:
        return False
    a = _decode_point(public_key)
    r_bytes = signature[:32]
    r = _decode_point(r_bytes)
    s = int.from_bytes(signature[32:], "little")
    if a is None or r is None or s >= _L:
        return False
    digest = hashlib.sha512(r_bytes + public_key)
    for chunk in chunks:
        digest.update(chunk)
    k = int.from_bytes(digest.digest(), "little") % _L
    return _equal(_mul(s, _G), _add(r, _mul(k, a)))


def verify(public_key: bytes, message: bytes, signature: bytes) -> bool:
    """True only when ``signature`` is a valid Ed25519 signature by ``public_key`` over ``message``."""
    return verify_chunks(public_key, (message,), signature)


def public_key_from_pem(text: str) -> bytes:
    """The 32-byte key of a PEM ``PUBLIC KEY`` block as ``openssl pkey -pubout`` writes it for an Ed25519 key.
    Lines outside the block (comments) are ignored. ValueError for anything else."""
    import base64
    import binascii
    begin, end = "-----BEGIN PUBLIC KEY-----", "-----END PUBLIC KEY-----"
    if text.count(begin) != 1 or text.count(end) != 1:
        raise ValueError("expected exactly one PEM PUBLIC KEY block")
    body = text.split(begin, 1)[1].split(end, 1)[0]
    try:
        der = base64.b64decode("".join(body.split()), validate=True)
    except (binascii.Error, ValueError) as exc:
        raise ValueError(f"the PEM block is not valid base64: {exc}") from None
    if len(der) != len(_SPKI_PREFIX) + PUBLIC_KEY_BYTES or not der.startswith(_SPKI_PREFIX):
        raise ValueError("the PEM block is not an Ed25519 public key")
    key = der[len(_SPKI_PREFIX):]
    if _decode_point(key) is None:
        raise ValueError("the Ed25519 public key is not a point on the curve")
    return key

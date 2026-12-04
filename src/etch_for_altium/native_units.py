from __future__ import annotations

"""Single audited coordinate boundary for the AD26 automation clients.

The managed extension independently uses AD26's EDP.Utils as runtime authority.
These exact decimal helpers prepare requests and interpret snapshots without
binary-float drift.  Native canaries cross-check their results against EDP.Utils.
"""

from decimal import Decimal, ROUND_HALF_UP


COORDS_PER_MIL = 10_000
NM_PER_COORD = Decimal("2.54")


def _integer(value: int, name: str) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError(f"{name} must be an integer")
    return value


def nm_to_coord(value: int) -> int:
    value = _integer(value, "nanometre value")
    return int((Decimal(value) / NM_PER_COORD).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def mean_nm_to_coord(first: int, second: int) -> int:
    first = _integer(first, "first nanometre value")
    second = _integer(second, "second nanometre value")
    value = Decimal(first + second) / Decimal(2) / NM_PER_COORD
    return int(value.quantize(Decimal(1), rounding=ROUND_HALF_UP))


def coord_to_nm(value: int) -> int:
    value = _integer(value, "native coordinate")
    return int((Decimal(value) * NM_PER_COORD).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def mil_to_coord(value: int) -> int:
    return _integer(value, "mil value") * COORDS_PER_MIL


def coord_to_mil(value: int | float) -> int:
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        raise TypeError("native coordinate must be numeric")
    return int((Decimal(str(value)) / COORDS_PER_MIL).quantize(Decimal(1), rounding=ROUND_HALF_UP))

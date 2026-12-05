"""Compiled modules must not carry the pre-rename project name.

The source keeps that name split so it never appears as one string, but adjacent string literals are folded
into a single constant when Python compiles a module, so the split must survive compilation too.
"""
from __future__ import annotations

import py_compile
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "src" / "etch_for_altium"
# Joined at run time for the same reason as in the product code.
NEEDLE = "".join(("bal", "dower")).encode()


def test_no_compiled_module_contains_the_old_name(tmp_path: Path) -> None:
    hits = []
    for source in sorted(SRC.rglob("*.py")):
        target = tmp_path / (source.relative_to(SRC).as_posix().replace("/", "__") + "c")
        # dfile: a neutral file name, so the checkout path (embedded in every .pyc) does not count.
        py_compile.compile(str(source), cfile=str(target), dfile=source.name, doraise=True)
        if NEEDLE in target.read_bytes().lower():
            hits.append(source.relative_to(SRC).as_posix())
    assert hits == []

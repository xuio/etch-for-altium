"""Tests import etch_for_altium from this checkout's src, also in child Pythons, never an installed copy."""

import os
import subprocess
import sys
from pathlib import Path

SRC = Path(__file__).resolve().parents[1] / "src"

_CHILD = (
    "import etch_for_altium, json\n"
    "from etch_for_altium import design_merkle as m\n"
    "try:\n"
    "    m.canonical_bytes({\"k\": \"a\\ufffe\"}); refused = False\n"
    "except ValueError as error:\n"
    "    refused = \"INVALID_UNICODE_CODE_POINTS\" in str(error)\n"
    "print(json.dumps([etch_for_altium.__file__, refused]))\n"
)


def test_in_process_import_is_the_checkout_src() -> None:
    import etch_for_altium
    assert Path(etch_for_altium.__file__).resolve().is_relative_to(SRC)


def test_child_python_imports_the_checkout_src() -> None:
    """A child started with the inherited environment (as CLI subprocess tests do) runs this checkout's code:
    the src copy refuses U+FFFE, so a broken src fails here even with an older etch installed."""
    out = subprocess.run([sys.executable, "-c", _CHILD], capture_output=True, text=True, env=dict(os.environ),
                         cwd=Path(__file__).resolve().parents[2], check=True).stdout
    import json
    path, refused = json.loads(out)
    assert Path(path).resolve().is_relative_to(SRC), path
    assert refused

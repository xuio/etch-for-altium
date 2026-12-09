"""Every Python source under src/, tests/ and scripts/ compiles without a SyntaxWarning (for example an invalid escape
sequence such as "\\;" in a docstring). Compiled from source here because cached bytecode hides the warning from a
plain `pytest -W error::SyntaxWarning` run."""
from __future__ import annotations

from pathlib import Path
import warnings

ROOT = Path(__file__).resolve().parents[1]


def test_sources_compile_without_syntax_warnings():
    problems = []
    for folder in ("src", "tests", "scripts"):
        for path in sorted((ROOT / folder).rglob("*.py")):
            with warnings.catch_warnings():
                warnings.simplefilter("error", SyntaxWarning)
                try:
                    compile(path.read_bytes(), str(path), "exec")
                except SyntaxWarning as warning:
                    problems.append(f"{path.relative_to(ROOT)}: {warning}")
                except SyntaxError as error:
                    if isinstance(error.__cause__, SyntaxWarning) or "escape sequence" in str(error):
                        problems.append(f"{path.relative_to(ROOT)}:{error.lineno}: {error.msg}")
    assert not problems, "\n".join(problems)

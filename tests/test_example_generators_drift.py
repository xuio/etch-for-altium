"""The example generators reproduce the committed examples/ tree byte for byte.

Lanes run every scripts/generate_*.py as their generate step. A generator that rewrites a committed example (an
output never regenerated, a block another script adds, a stray default output file) leaves the tree dirty on a clean
checkout. The generators run on a copy of scripts/ and examples/ (src/ linked), never on the working tree.
"""
import filecmp
import os
import shutil
import subprocess
import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
# The generators that write under examples/ when run without arguments (the book generators that need an output
# path and a library hash are build steps, run by scripts/build_*_board.py into a temporary directory).
GENERATORS = (
    "generate_demo_footprints.py", "generate_demo_library.py", "generate_demo_enclosure.py", "generate_demo_board.py",
    "generate_mixsig_library.py", "generate_mixsig_board.py", "generate_bga6_library.py", "generate_bga6_book.py",
)


def _tree(root: Path) -> set[str]:
    return {p.relative_to(root).as_posix() for p in root.rglob("*") if p.is_file()}


@pytest.fixture(scope="module")
def regenerated(tmp_path_factory) -> Path:
    copy = tmp_path_factory.mktemp("examples-regen")
    shutil.copytree(ROOT / "scripts", copy / "scripts")
    shutil.copytree(ROOT / "examples", copy / "examples")
    (copy / "src").symlink_to(ROOT / "src", target_is_directory=True)
    env = {**os.environ, "PYTHONPATH": os.pathsep.join([str(ROOT / "src"), str(copy / "scripts")])}
    for name in GENERATORS:
        run = subprocess.run([sys.executable, str(copy / "scripts" / name)], cwd=copy, env=env, capture_output=True,
                             text=True, timeout=300)
        assert run.returncode == 0, f"{name}: {run.stderr[-2000:]}"
    return copy / "examples"


def test_generators_add_or_remove_no_files_under_examples(regenerated):
    assert sorted(_tree(regenerated) ^ _tree(ROOT / "examples")) == []


def test_generators_reproduce_committed_examples(regenerated):
    drift = [rel for rel in sorted(_tree(ROOT / "examples"))
             if (regenerated / rel).exists() and not filecmp.cmp(ROOT / "examples" / rel, regenerated / rel, shallow=False)]
    assert drift == []

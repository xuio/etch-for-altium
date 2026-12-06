"""The committed demo board inputs are exactly what scripts/generate_demo_board.py writes."""

import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def test_demo_board_json_is_current():
    assert subprocess.run([sys.executable, str(ROOT / "scripts/generate_demo_board.py"), "--check"]).returncode == 0

import subprocess
import sys
from pathlib import Path

from shapes.rect import Rect
from shapes.triangle import Triangle

ROOT = Path(__file__).resolve().parents[1]


def run_cli(*args):
    return subprocess.run(
        [sys.executable, "-m", "shapes.cli", *args],
        cwd=ROOT,
        capture_output=True,
        text=True,
    )


def test_rect_area():
    assert Rect(3, 4).area() == 12


def test_triangle_area():
    assert Triangle(6, 4).area() == 12.0


def test_cli_rect():
    result = run_cli("rect", "3", "4")
    assert result.returncode == 0
    assert result.stdout.strip() == "12"


def test_cli_triangle():
    result = run_cli("triangle", "6", "4")
    assert result.returncode == 0
    assert result.stdout.strip() == "12.0"


def test_cli_negative():
    result = run_cli("rect", "-1", "4")
    assert result.returncode == 2
    assert result.stdout.strip() == "invalid"

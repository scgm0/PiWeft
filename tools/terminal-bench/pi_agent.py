"""Harbor adapters for upstream Pi and Pi codemode arms."""

from __future__ import annotations

from pathlib import Path
from typing import override

from piweft_agent import PiWeft


class Pi(PiWeft):
    """Upstream Pi CLI as a Harbor installed agent."""

    binary_name = "pi"
    host_binary_env_names = ("BENCH_PI_BIN", "PI_BIN")
    default_host_binary = Path("/usr/bin/pi")

    @staticmethod
    @override
    def name() -> str:
        return "pi"


class PiCodemode(Pi):
    """Upstream Pi with --tools +codemode."""

    default_tools = "+codemode"

    @staticmethod
    @override
    def name() -> str:
        return "pi-codemode"

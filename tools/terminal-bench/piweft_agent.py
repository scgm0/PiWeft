"""Harbor agent adapter for PiWeft.

Run a locally published PiWeft CLI binary inside a Harbor task container:

    PYTHONPATH=tools/terminal-bench \
      harbor run -d terminal-bench/terminal-bench-2-1 -i terminal-bench/fix-git \
      -a piweft_agent:PiWeft ...

The container gets an isolated models.json that only references the API key
environment variable selected by Harbor's model connection. The binary is
uploaded by ``install`` and the instruction is piped through stdin so it does
not appear in process arguments.
"""

from __future__ import annotations

import json
import os
import shlex
import uuid
from pathlib import Path, PurePosixPath
from typing import Any, override

from pydantic import Field

from harbor.agents.capabilities import AgentCapabilities
from harbor.agents.installed.base import with_prompt_template
from harbor.agents.installed.pi import Pi, PiOptions
from harbor.environments.base import BaseEnvironment
from harbor.models.agent.context import AgentContext
from harbor.models.model_api_format import ModelApiFormat

_REPO_ROOT = Path(__file__).resolve().parents[2]
_DEFAULT_BINARY = Path.home() / ".cache" / "piweft-terminal-bench" / "bin" / "pi"
_REMOTE_BINARY = PurePosixPath("/usr/local/bin/piweft")
_REMOTE_CONFIG_DIR = PurePosixPath("/tmp/harbor-piweft-agent")
_MODELS_FILENAME = "models.json"
_CUSTOM_PROVIDER = "harbor-endpoint"

_API_FORMATS = {
    ModelApiFormat.OPENAI_CHAT_COMPLETIONS: "openai-completions",
    ModelApiFormat.OPENAI_RESPONSES: "openai-responses",
    ModelApiFormat.ANTHROPIC_MESSAGES: "anthropic-messages",
    ModelApiFormat.GOOGLE_GENERATE_CONTENT: "google-generative-ai",
    ModelApiFormat.BEDROCK_CONVERSE: "bedrock-converse-stream",
}


class PiWeftOptions(PiOptions):
    """Harbor options for the PiWeft adapter."""

    binary_path: str | None = Field(
        default=None,
        description=(
            "Host path to the linux-x64 PiWeft CLI binary. Defaults to "
            "BENCH_PIWEFT_BIN, PIWEFT_BIN, or the Release publish output."
        ),
    )


class PiWeft(Pi):
    """Install and run PiWeft as a Harbor installed agent."""

    capabilities = AgentCapabilities(
        base_url=True,
        reasoning_effort=True,
        atif=True,
    )
    options_model = PiWeftOptions
    options: PiWeftOptions

    _OUTPUT_FILENAME = "pi.txt"
    _TRAJECTORY_FILENAME = "trajectory.json"
    _SESSIONS_DIRECTORY = Path("pi/sessions")

    @staticmethod
    @override
    def name() -> str:
        return "piweft"

    @override
    def get_version_command(self) -> str | None:
        return f"{_REMOTE_BINARY.as_posix()} --version"

    def _host_binary(self) -> Path:
        configured = (
            self.options.binary_path
            or os.environ.get("BENCH_PIWEFT_BIN")
            or os.environ.get("PIWEFT_BIN")
        )
        path = (
            Path(configured).expanduser()
            if configured
            else _DEFAULT_BINARY
        )
        path = path.resolve()
        if not path.is_file():
            raise FileNotFoundError(
                f"PiWeft CLI binary not found at {path}. Build a portable binary "
                "with tools/terminal-bench/run.py, or pass --ak binary_path=<path>."
            )
        if not os.access(path, os.X_OK):
            raise PermissionError(f"PiWeft CLI binary is not executable: {path}")
        return path

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        binary = self._host_binary()
        await self.exec_as_root(environment, command="mkdir -p /usr/local/bin")
        await environment.upload_file(binary, _REMOTE_BINARY.as_posix())
        await self.exec_as_root(
            environment,
            command=f"chmod 755 {shlex.quote(_REMOTE_BINARY.as_posix())}",
        )

    def _build_models_json(self, access: Any, model_id: str) -> dict[str, Any]:
        model_api = (self.options.model_api or "").strip() or None
        if self._model_api_format or (
            model_api is None
            and access.resolved_base_url
            and access.model_api_format is not None
        ):
            model_api = _API_FORMATS.get(access.model_api_format or "")
        endpoint = access.execution_base_url
        if endpoint is None:
            raise ValueError(
                "PiWeft requires an explicit inference endpoint; pass --base-url."
            )
        if model_api is None:
            raise ValueError(
                "PiWeft requires --api-format (for example openai_responses) "
                "or --ak model_api=openai-responses."
            )
        api_key_env = self._api_key_env_name(access)
        if api_key_env is None:
            raise ValueError(
                "PiWeft requires an API-key environment-variable reference; "
                "pass --api-key-name."
            )

        model: dict[str, Any] = {"id": model_id}
        if self.options.reasoning_effort not in (None, "off"):
            model["reasoning"] = True
            if self.options.reasoning_effort in ("xhigh", "max"):
                model["thinkingLevelMap"] = {
                    self.options.reasoning_effort: self.options.reasoning_effort
                }
        if self.options.max_output_tokens is not None:
            model["maxTokens"] = self.options.max_output_tokens
        if self.options.context_window is not None:
            model["contextWindow"] = self.options.context_window

        return {
            "providers": {
                _CUSTOM_PROVIDER: {
                    "baseUrl": endpoint,
                    "apiKey": f"${api_key_env}",
                    "api": model_api,
                    "models": [model],
                }
            }
        }

    async def _write_models_json(
        self,
        environment: BaseEnvironment,
        models_json: dict[str, Any],
    ) -> None:
        config_dir = shlex.quote(_REMOTE_CONFIG_DIR.as_posix())
        await self.exec_as_agent(
            environment,
            command=f"mkdir -p {config_dir} && chmod 700 {config_dir}",
        )
        await self._upload_config_text(
            environment,
            content=json.dumps(models_json, indent=2) + "\n",
            remote_path=(_REMOTE_CONFIG_DIR / _MODELS_FILENAME).as_posix(),
            filename=_MODELS_FILENAME,
        )

    @override
    @with_prompt_template
    async def run(
        self,
        instruction: str,
        environment: BaseEnvironment,
        context: AgentContext,
    ) -> None:
        if not self.model_name:
            raise ValueError("Model name must be in the format provider/model_name")

        _, model_id = self._parse_model_name(self.model_name)
        access = self.model_connection
        env = dict(access.env)
        models_json = self._build_models_json(access, model_id)
        await self._write_models_json(environment, models_json)

        session_dir = self.environment_logs_dir / self._SESSIONS_DIRECTORY
        output_path = self.environment_logs_dir / self._OUTPUT_FILENAME
        log_path = shlex.quote(str(output_path))

        cli_flags = self.build_cli_flags()
        if cli_flags:
            cli_flags += " "

        instruction_shell_var = f"piweft_instruction_{uuid.uuid4().hex}"
        instruction_env_var = instruction_shell_var.upper()
        env[instruction_env_var] = instruction

        config_env = shlex.quote(_REMOTE_CONFIG_DIR.as_posix())
        binary = shlex.quote(_REMOTE_BINARY.as_posix())

        await self.exec_as_agent(
            environment,
            command=(
                f'{instruction_shell_var}="${instruction_env_var}"; '
                f"unset {instruction_env_var}; "
                f"mkdir -p {shlex.quote(str(session_dir))} && "
                "{ status=$(exec 3>&1; { "
                f'printf "%s" "${instruction_shell_var}" | '
                f"PI_CODING_AGENT_DIR={config_env} "
                f"{binary} --print --mode json --offline "
                f"--session-dir {shlex.quote(str(session_dir))} "
                f"--provider {_CUSTOM_PROVIDER} "
                f"--model {shlex.quote(model_id)} "
                f"{cli_flags}"
                "3>&- 2>&1; echo \"$?\" >&3; } "
                f"> {log_path} ) || status=$?; "
                'if [ "$status" != 0 ]; then '
                f"tail -c 8192 {log_path} >&2; "
                'exit "${status:-1}"; fi; }'
            ),
            env=env,
        )

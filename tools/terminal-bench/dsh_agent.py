"""Harbor adapters for DeepSeek Harness and the flash-presets bundle.

Both adapters reuse a host-mounted runtime at /opt/piweft-runtime containing
Node, pnpm, the dsh package and dsh-flash-presets. The runtime mount avoids
installing Node/dsh on every fresh task container. Without the mount the plain
dsh adapter falls back to Harbor's built-in install path.
"""

from __future__ import annotations

import os
import re
import shlex
import uuid
from pathlib import Path, PurePosixPath
from typing import Any, override

from pydantic import Field

from harbor.agents.installed.base import AgentAuthenticationError
from harbor.agents.installed.deepseek_harness import (
    _NODE_PATH_PREFIX,
    DeepSeekHarness,
    DeepSeekHarnessOptions,
)
from harbor.environments.base import BaseEnvironment
from harbor.models.agent.context import AgentContext


class DshOptions(DeepSeekHarnessOptions):
    """Harbor options for the dsh adapters."""

    runtime_dir: str = Field(
        default="/opt/piweft-runtime",
        description=(
            "Container path with Node, pnpm, dsh and dsh-flash-presets. "
            "Mount the host runtime cache here read-only."
        ),
    )


def _extract_persona_suffix(preset_path: Path) -> str:
    text = preset_path.read_text(encoding="utf-8").replace("\r\n", "\n")
    lines = text.split("\n")
    start = next(
        (i for i, line in enumerate(lines) if re.match(r"^\s*suffix: \|-", line)),
        -1,
    )
    if start < 0:
        raise ValueError(f"persona suffix not found in {preset_path}")
    base_indent = len(lines[start]) - len(lines[start].lstrip())
    body: list[str] = []
    end = start + 1
    while end < len(lines):
        line = lines[end]
        if line.strip() == "":
            body.append("")
            end += 1
            continue
        indent = len(line) - len(line.lstrip())
        if indent <= base_indent:
            break
        body.append(line[base_indent + 2 :])
        end += 1
    while body and body[-1] == "":
        body.pop()
    return "\n".join(body)


class Dsh(DeepSeekHarness):
    """DeepSeek Harness as a Harbor installed agent."""

    options_model = DshOptions
    options: DshOptions

    _needs_flash_plugin = False

    def __init__(self, *args: Any, **kwargs: Any) -> None:
        super().__init__(*args, **kwargs)
        self._use_runtime = False

    @staticmethod
    @override
    def name() -> str:
        return "dsh"

    def _runtime_prefix(self) -> str:
        runtime = self.options.runtime_dir.rstrip("/")
        return (
            f"export LD_LIBRARY_PATH={shlex.quote(runtime + '/lib')}${{LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}}; "
            f"export PATH={shlex.quote(runtime + '/node/bin')}:"
            f"{shlex.quote(runtime + '/pnpm/node_modules/.bin')}:"
            "$PATH; "
        )

    def _runtime_dsh_command(self) -> str:
        runtime = self.options.runtime_dir.rstrip("/")
        return (
            f"{shlex.quote(runtime + '/node/bin/node')} "
            f"{shlex.quote(runtime + '/dsh/lib/bin.js')}"
        )

    @override
    async def install(self, environment: BaseEnvironment) -> None:
        runtime = self.options.runtime_dir.rstrip("/")
        probe = await self.exec_as_agent(
            environment,
            command=(
                f"if [ -x {shlex.quote(runtime + '/node/bin/node')} ] && "
                f"[ -f {shlex.quote(runtime + '/dsh/lib/bin.js')} ]; "
                "then echo present; fi"
            ),
        )
        if "present" in (probe.stdout or ""):
            self._use_runtime = True
            if self._needs_flash_plugin:
                plugin = await self.exec_as_agent(
                    environment,
                    command=(
                        f"if [ -d {shlex.quote(runtime + '/dsh-flash-presets')} ]; "
                        "then echo present; fi"
                    ),
                )
                if "present" not in (plugin.stdout or ""):
                    raise RuntimeError(
                        f"dsh-flash-presets runtime directory is missing under {runtime}"
                    )
            return
        if self._needs_flash_plugin:
            raise RuntimeError(
                "dsh-flash-presets requires the mounted runtime directory "
                f"{runtime} with node, pnpm, dsh and dsh-flash-presets"
            )
        await super().install(environment)

    @override
    def get_version_command(self) -> str | None:
        if self._use_runtime:
            return f"{self._runtime_prefix()}{self._runtime_dsh_command()} --version"
        return super().get_version_command()

    def _build_patch_document(self, **kwargs: Any) -> list[dict[str, Any]]:
        return super()._build_patch_document(**kwargs)

    async def _prepare_flash_plugin(
        self,
        environment: BaseEnvironment,
        dsh_home: PurePosixPath,
    ) -> None:
        pass

    @override
    async def run(
        self,
        instruction: str,
        environment: BaseEnvironment,
        context: AgentContext,
    ) -> None:
        del context
        if self.model_name is None or not self.model_name.strip():
            raise ValueError("Model name is required for deepseek-harness.")

        connection = self.model_connection
        api_key = connection.api_key
        if api_key is None or not api_key.strip():
            raise AgentAuthenticationError(
                f"No API key found for deepseek-harness (provider={connection.provider!r}). "
                "Set the provider API key environment variable or pass --api-key-name."
            )
        model_id = (
            connection.model_id
            if connection.model_id is not None and connection.model_id.strip()
            else self.model_name
        )
        base_url = self._resolve_base_url(connection)
        wire_protocol = self._resolve_wire_protocol(connection)

        patch_doc = self._build_patch_document(
            model_id=model_id,
            base_url=base_url,
            wire_protocol=wire_protocol,
            provider=connection.provider,
        )
        patch_yaml = self._dump_patch_yaml(patch_doc)

        run_dir = PurePosixPath(f"{self._REMOTE_RUNTIME_PREFIX}-{uuid.uuid4().hex}")
        dsh_home = run_dir / "home"
        patch_path = run_dir / "dsh-harbor-patch.yml"
        instruction_path = run_dir / "dsh-instruction.txt"

        await self.exec_as_agent(
            environment,
            command=(
                f"mkdir -p -m 700 {shlex.quote(run_dir.as_posix())} "
                f"{shlex.quote(dsh_home.as_posix())} && "
                f"mkdir -p {shlex.quote(self.environment_logs_dir.as_posix())}"
            ),
        )

        self._last_instruction = instruction
        await self._upload_config_text(
            environment,
            content=patch_yaml,
            remote_path=patch_path.as_posix(),
            filename="dsh-harbor-patch.yml",
        )
        await self._upload_config_text(
            environment,
            content=instruction,
            remote_path=instruction_path.as_posix(),
            filename="dsh-instruction.txt",
        )
        if self._needs_flash_plugin:
            await self._prepare_flash_plugin(environment, dsh_home)

        permission_mode = self.options.permission_mode
        approval_policy = self.options.approval_policy
        events_path = (self.environment_logs_dir / self._EVENTS_FILENAME).as_posix()

        run_env: dict[str, str] = {
            **connection.env,
            **self.mcp_header_env.env,
            "DSH_HOME": dsh_home.as_posix(),
            "DSH_HARBOR_API_KEY": api_key,
            "DSH_PERMISSION_MODE": permission_mode,
        }
        if not self.options.disable_web_search and self._is_native_deepseek_web_route(
            connection=connection,
            base_url=base_url,
        ):
            run_env["DEEPSEEK_API_KEY"] = api_key

        if self._use_runtime:
            prefix = self._runtime_prefix()
            dsh_command = self._runtime_dsh_command()
        else:
            prefix = f"{_NODE_PATH_PREFIX}; "
            dsh_command = "dsh"

        cmd = (
            f"{prefix}"
            "{ exec 4>&1; status=$(exec 3>&1; { "
            f"{dsh_command} --profile headless "
            f"--patch {shlex.quote(patch_path.as_posix())} "
            "--json "
            f"--permission-mode {shlex.quote(permission_mode)} "
            f"--approval-policy {shlex.quote(approval_policy)} "
            f"- < {shlex.quote(instruction_path.as_posix())} "
            '3>&- 4>&- 2>&1; echo "$?" >&3; } | '
            f"tee {shlex.quote(events_path)} 3>&- >&4"
            ") || status=$?; exec 4>&-; "
            'if [ "${status:-1}" != 0 ]; then exit "${status:-1}"; fi; }'
        )

        await self.exec_as_agent(environment, command=cmd, env=run_env)


class DshFlashPresets(Dsh):
    """DeepSeek Harness with the dsh-flash-presets bundle and lean persona."""

    _needs_flash_plugin = True

    @staticmethod
    @override
    def name() -> str:
        return "dsh-flash-presets"

    def _flash_presets_host_dir(self) -> Path:
        configured = os.environ.get("BENCH_DSH_FLASH_PRESETS_DIR")
        if configured:
            return Path(configured).expanduser()
        return Path.home() / ".cache" / "piweft-terminal-bench" / "runtime" / "dsh-flash-presets"

    def _build_patch_document(self, **kwargs: Any) -> list[dict[str, Any]]:
        patches = super()._build_patch_document(**kwargs)
        preset = self._flash_presets_host_dir() / "presets" / "flash-lean-ptc-v3-5.patch.yml"
        patches.append(
            {
                "id": "system-prompt",
                "name": "@deepseek-ai/dsh-system-prompt",
                "config": {"personaSuffix": _extract_persona_suffix(preset)},
            }
        )
        return patches

    @override
    async def _prepare_flash_plugin(
        self,
        environment: BaseEnvironment,
        dsh_home: PurePosixPath,
    ) -> None:
        runtime = self.options.runtime_dir.rstrip("/")
        plugin_dir = f"{runtime}/dsh-flash-presets"
        command = (
            f"export DSH_HOME={shlex.quote(dsh_home.as_posix())}; "
            f"{self._runtime_prefix()}"
            f"{self._runtime_dsh_command()} plugin --profile headless add "
            f"file:{shlex.quote(plugin_dir)}"
        )
        await self.exec_as_agent(environment, command=command, timeout_sec=300)

#!/usr/bin/env python3
"""任务级多臂基准：每题独立工作区，自动判分，统计正确率 / token / 费用 / 步数 / 墙钟。

模型只从环境变量读取，仓库里不保存 provider 与模型名：
  BENCH_PROVIDER / BENCH_MODEL   未设置时回退到当前 PI_PROVIDER / PI_MODEL。
  BENCH_PI_BIN                   原版 pi 可执行文件，默认 /usr/bin/pi。
  BENCH_PIWEFT_BIN               PiWeft CLI 可执行文件，默认 Debug 产物。
  BENCH_DSH_BIN                  DSH 可执行文件，默认 dsh。
  BENCH_DSH_FLASH_PRESETS_DIR    本地 dsh-flash-presets 仓库，默认 /tmp/dsh-flash-presets。
  BENCH_DSH_API_KEY              可选；未设置时从隔离 agent 目录 models.json 的 provider 配置读取。
"""
from __future__ import annotations

import argparse
import concurrent.futures
import json
import os
import shutil
import signal
import statistics
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
CASES_DIR = HERE / "cases"
AGENT_FILES = (
    "models.json",
    "auth.json",
    "model-catalog.json",
    "model-catalog.meta.json",
    "models-store.json",
)
DEFAULT_TIMEOUT = 420
DSH_ROUTE = "bench"
DSH_API_KEY_ENV = "DSH_BENCH_API_KEY"
DSH_DEFAULT_PRESETS_DIR = "/tmp/dsh-flash-presets"


def resolve_provider_model() -> tuple[str, str]:
    provider = os.environ.get("BENCH_PROVIDER") or os.environ.get("PI_PROVIDER") or ""
    model = os.environ.get("BENCH_MODEL") or os.environ.get("PI_MODEL") or ""
    if not provider or not model:
        raise SystemExit("缺少 BENCH_PROVIDER / BENCH_MODEL（或 PI_PROVIDER / PI_MODEL）")
    return provider, model


def prepare_agent_dir(agent_dir: Path) -> None:
    agent_dir.mkdir(parents=True, exist_ok=True)
    agent_dir.chmod(0o700)
    source = Path.home() / ".pi" / "agent"
    copied = []
    for name in AGENT_FILES:
        src = source / name
        dst = agent_dir / name
        if src.exists() and not dst.exists():
            shutil.copyfile(src, dst)
            dst.chmod(0o600)
            copied.append(name)
    if not (agent_dir / "models.json").exists():
        raise SystemExit(f"隔离 agent 目录缺少 models.json：{agent_dir}")
    if copied:
        print(f"agent dir 已从全局目录复制 {len(copied)} 个文件到 {agent_dir}")


def yaml_string(value: object) -> str:
    return json.dumps(str(value), ensure_ascii=False)


def compat_yaml_lines(api: str, compat: object) -> list[str]:
    if not isinstance(compat, dict):
        return []
    allowed = {
        "openai-responses": (
            "supportsDeveloperRole",
            "supportsMaxOutputTokens",
            "supportsStrictMode",
            "promptCacheKeyMode",
            "supportsLongCacheRetention",
        ),
        "openai-completions": (
            "supportsStore",
            "supportsDeveloperRole",
            "supportsReasoningEffort",
            "supportsUsageInStreaming",
            "supportsFinishReason",
            "maxTokensField",
            "requiresToolResultName",
            "requiresAssistantAfterToolResult",
            "requiresNonNullAssistantContent",
            "requiresToolsWithToolHistory",
            "requiresThinkingAsText",
            "requiresReasoningContentOnAssistantMessages",
            "thinkingFormat",
            "supportsMaxOutputTokens",
            "supportsStrictMode",
            "cacheControlFormat",
            "promptCacheKeyMode",
            "supportsLongCacheRetention",
        ),
        "anthropic-messages": (
            "supportsEagerToolInputStreaming",
            "supportsCacheControlOnTools",
            "supportsTemperature",
            "forceAdaptiveThinking",
            "allowEmptySignature",
            "supportsStrictTools",
            "supportsMessageThreads",
            "supportsMidConvoSystemMessages",
            "supportsMidConvoToolChanges",
            "supportsLongCacheRetention",
        ),
    }.get(api, ())
    lines: list[str] = []
    for key in allowed:
        if key not in compat:
            continue
        value = compat[key]
        if isinstance(value, bool):
            lines.append(f"          {key}: {'true' if value else 'false'}")
        elif isinstance(value, str):
            lines.append(f"          {key}: {yaml_string(value)}")
        elif isinstance(value, (int, float)):
            lines.append(f"          {key}: {value}")
    return lines


def load_model_pricing(agent_dir: Path, provider: str, model: str) -> dict[str, float]:
    pricing = {"input": 0.0, "output": 0.0, "cacheRead": 0.0, "cacheWrite": 0.0}
    try:
        data = json.loads((agent_dir / "models.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return pricing
    providers = data.get("providers") if isinstance(data, dict) else None
    provider_cfg = providers.get(provider) if isinstance(providers, dict) else None
    if not isinstance(provider_cfg, dict):
        return pricing
    models = provider_cfg.get("models")
    if not isinstance(models, list):
        return pricing
    model_cfg = next(
        (item for item in models if isinstance(item, dict) and item.get("id") == model),
        None,
    )
    if not isinstance(model_cfg, dict) or not isinstance(model_cfg.get("cost"), dict):
        return pricing
    cost = model_cfg["cost"]
    for key in pricing:
        value = cost.get(key)
        if isinstance(value, (int, float)):
            pricing[key] = float(value)
    return pricing


def read_dsh_model_route(agent_dir: Path, provider: str, model: str) -> dict[str, object]:
    try:
        data = json.loads((agent_dir / "models.json").read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise SystemExit(f"无法读取隔离 agent 目录的 models.json：{exc}") from exc
    providers = data.get("providers") if isinstance(data, dict) else None
    provider_cfg = providers.get(provider) if isinstance(providers, dict) else None
    if not isinstance(provider_cfg, dict):
        raise SystemExit(f"models.json 缺少 provider {provider!r} 的配置")
    base_url = provider_cfg.get("baseUrl") or provider_cfg.get("baseURL")
    api = provider_cfg.get("api")
    api_key = os.environ.get(DSH_API_KEY_ENV) or provider_cfg.get("apiKey")
    if not base_url or not api:
        raise SystemExit(f"provider {provider!r} 缺少 baseUrl 或 api，无法生成 DSH 路由")
    if not isinstance(api_key, str) or not api_key:
        raise SystemExit(
            f"缺少 DSH API 凭据：设置 {DSH_API_KEY_ENV} 或在 models.json 的 provider 配置中提供 apiKey"
        )
    model_cfg: dict[str, object] = {}
    models = provider_cfg.get("models")
    if isinstance(models, list):
        found = next(
            (item for item in models if isinstance(item, dict) and item.get("id") == model),
            None,
        )
        if isinstance(found, dict):
            model_cfg = found
    if isinstance(model_cfg.get("input"), list):
        input_modes = [
            str(item)
            for item in model_cfg["input"]
            if str(item) in ("text", "image")
        ]
    else:
        input_modes = ["text"]
    if not input_modes:
        input_modes = ["text"]
    if "reasoning" in model_cfg:
        reasoning = bool(model_cfg.get("reasoning"))
    else:
        reasoning = bool(model_cfg.get("thinkingLevelMap"))
    route: dict[str, object] = {
        "provider": provider,
        "model": model,
        "api": str(api),
        "base_url": str(base_url),
        "api_key": api_key,
        "input": input_modes,
        "reasoning": reasoning,
        "compat": provider_cfg.get("compat"),
    }
    for key in ("contextWindow", "maxTokens"):
        value = model_cfg.get(key)
        if isinstance(value, (int, float)) and value > 0:
            route[key] = int(value)
    return route


def build_model_overlay(route: dict[str, object]) -> str:
    reasoning = bool(route.get("reasoning"))
    lines = [
        "- id: agent-default-model",
        "  config:",
        f"    provider: {yaml_string(DSH_ROUTE)}",
        f"    model: {yaml_string(route['model'])}",
    ]
    if reasoning:
        lines.append("    reasoningEffort: \"high\"")
    lines += [
        "- id: llm-pi-ai",
        "  config:",
        "    providers:",
        f"      {DSH_ROUTE}:",
        f"        apiKeyEnv: {yaml_string(DSH_API_KEY_ENV)}",
        f"        api: {yaml_string(route['api'])}",
        f"        baseURL: {yaml_string(route['base_url'])}",
        "        timeoutMs: 600000",
    ]
    if reasoning:
        lines.append("        reasoning: \"high\"")
    compat_lines = compat_yaml_lines(str(route["api"]), route.get("compat"))
    if compat_lines:
        lines.append("        compat:")
        lines.extend(compat_lines)
    lines += [
        "        models:",
        f"          - id: {yaml_string(route['model'])}",
        f"            name: {yaml_string(route['model'])}",
    ]
    if "contextWindow" in route:
        lines.append(f"            contextWindow: {route['contextWindow']}")
    if "maxTokens" in route:
        lines.append(f"            maxTokens: {route['maxTokens']}")
    input_modes = [str(item) for item in route.get("input", ["text"])]
    lines.append(f"            input: [{', '.join(input_modes)}]")
    if reasoning:
        lines += [
            "            reasoningEfforts:",
            "              off:",
            "              high: high",
            "              max: max",
        ]
    else:
        lines.append("            reasoningEfforts: false")
    lines += [
        "- id: session-title-llm",
        "  disabled: true",
    ]
    return "\n".join(lines) + "\n"


def prepare_dsh_arm(
    arm_def: dict[str, object],
    work_dir: Path,
    agent_dir: Path,
    provider: str,
    model: str,
    pricing: dict[str, float],
) -> None:
    dsh_bin = str(arm_def["binary"])
    is_flash = bool(arm_def.get("flash"))
    key = "flash" if is_flash else "base"
    home = work_dir / "dsh-homes" / key
    if home.exists():
        shutil.rmtree(home)
    home.mkdir(parents=True)
    env = {name: value for name, value in os.environ.items() if not name.startswith("PI_")}
    env["DSH_HOME"] = str(home)
    try:
        init = subprocess.run(
            [dsh_bin, "--profile", "headless", "--dump-config"],
            cwd=str(home),
            env=env,
            capture_output=True,
            text=True,
            timeout=90,
        )
    except FileNotFoundError as exc:
        raise SystemExit(f"无法启动 DSH（{dsh_bin}）：{exc}") from exc
    if init.returncode != 0:
        raise SystemExit(
            f"初始化 DSH headless profile 失败：{(init.stderr or init.stdout)[-500:]}"
        )
    presets_dir: Path | None = None
    if is_flash:
        presets_dir = Path(
            os.environ.get("BENCH_DSH_FLASH_PRESETS_DIR", DSH_DEFAULT_PRESETS_DIR)
        ).expanduser().resolve()
        if not (presets_dir / "package.json").is_file():
            raise SystemExit(
                "缺少 dsh-flash-presets 目录：把仓库按精确版本克隆到 "
                f"{DSH_DEFAULT_PRESETS_DIR} 或设置 BENCH_DSH_FLASH_PRESETS_DIR"
            )
        plugin = subprocess.run(
            [dsh_bin, "plugin", "--profile", "headless", "add", f"file:{presets_dir}"],
            cwd=str(home),
            env=env,
            capture_output=True,
            text=True,
            timeout=180,
        )
        if plugin.returncode != 0:
            raise SystemExit(
                "安装 dsh-flash-presets 到隔离 profile 失败："
                f"{(plugin.stderr or plugin.stdout)[-500:]}"
            )
    route = read_dsh_model_route(agent_dir, provider, model)
    overlay_text = build_model_overlay(route)
    if is_flash and presets_dir is not None:
        preset = presets_dir / "presets" / "flash-lean-ptc-v3-5.patch.yml"
        script = presets_dir / "scripts" / "ab-overlay.mjs"
        if not preset.is_file() or not script.is_file():
            raise SystemExit("dsh-flash-presets 缺少 lean v3.5 预设或 scripts/ab-overlay.mjs")
        persona_path = home / "persona-overlay.yml"
        overlay = subprocess.run(
            ["node", str(script), "--from", str(preset), "--out", str(persona_path)],
            cwd=str(presets_dir),
            env=env,
            capture_output=True,
            text=True,
            timeout=60,
        )
        if overlay.returncode != 0 or not persona_path.is_file():
            raise SystemExit(
                "生成 lean v3.5 persona overlay 失败："
                f"{(overlay.stderr or overlay.stdout)[-500:]}"
            )
        overlay_text += "\n" + persona_path.read_text(encoding="utf-8")
    overlay_path = home / "overlay.yml"
    overlay_path.write_text(overlay_text, encoding="utf-8")
    check = subprocess.run(
        [dsh_bin, "--profile", "headless", "--patch", str(overlay_path), "--dump-config"],
        cwd=str(home),
        env=env,
        capture_output=True,
        text=True,
        timeout=90,
    )
    if check.returncode != 0:
        raise SystemExit(
            f"DSH overlay 配置校验失败：{(check.stderr or check.stdout)[-800:]}"
        )
    if is_flash and "id: flash-presets" not in check.stdout:
        raise SystemExit("dsh-flash-presets 安装后未在组合配置中找到 flash-presets 行")
    arm_def["home"] = home
    arm_def["overlay"] = overlay_path
    arm_def["api_key"] = route["api_key"]
    arm_def["pricing"] = pricing


def build_arms() -> dict[str, dict[str, object]]:
    pi_bin = os.environ.get("BENCH_PI_BIN", "/usr/bin/pi")
    weft_bin = os.environ.get(
        "BENCH_PIWEFT_BIN",
        str(REPO / "src/PiWeft.Cli/bin/Debug/net11.0/pi"),
    )
    dsh_bin = os.environ.get("BENCH_DSH_BIN", "dsh")
    return {
        "pi": {"binary": pi_bin, "extra": ["--no-mcp"]},
        "piweft": {"binary": weft_bin, "extra": []},
        "piweft-codemode": {"binary": weft_bin, "extra": ["--tools", "+codemode"]},
        "dsh": {"kind": "dsh", "binary": dsh_bin, "profile": "headless", "flash": False},
        "dsh-flash-presets": {
            "kind": "dsh",
            "binary": dsh_bin,
            "profile": "headless",
            "flash": True,
        },
    }


def load_cases(selected: list[str] | None) -> list[dict[str, object]]:
    cases = []
    for directory in sorted(CASES_DIR.iterdir()):
        meta_path = directory / "meta.json"
        if not directory.is_dir() or not meta_path.is_file():
            continue
        meta = json.loads(meta_path.read_text(encoding="utf-8"))
        case_id = directory.name
        if selected and case_id not in selected:
            continue
        prompt = (directory / "prompt.md").read_text(encoding="utf-8").strip()
        cases.append(
            {
                "id": case_id,
                "dir": directory,
                "title": meta.get("title", case_id),
                "category": meta.get("category", ""),
                "timeout_s": int(meta.get("timeout_s", DEFAULT_TIMEOUT)),
                "prompt": prompt,
            }
        )
    if selected:
        missing = sorted(set(selected) - {case["id"] for case in cases})
        if missing:
            raise SystemExit(f"未知题目：{', '.join(missing)}")
    return cases


def clean_child_env(agent_dir: Path) -> dict[str, str]:
    env = {k: v for k, v in os.environ.items() if not k.startswith("PI_")}
    env["PI_CODING_AGENT_DIR"] = str(agent_dir)
    env["PI_OFFLINE"] = "1"
    return env


def clean_dsh_env(arm_def: dict[str, object], dsh_home: Path) -> dict[str, str]:
    env = {k: v for k, v in os.environ.items() if not k.startswith("PI_")}
    env["DSH_HOME"] = str(dsh_home)
    env[DSH_API_KEY_ENV] = str(arm_def["api_key"])
    env["DSH_PERMISSION_MODE"] = "danger-full-access"
    return env


def minimal_env() -> dict[str, str]:
    keys = ("PATH", "HOME", "LANG", "LC_ALL", "TMPDIR")
    env = {k: os.environ[k] for k in keys if k in os.environ}
    env.setdefault("LANG", "C.UTF-8")
    return env


def parse_events(path: Path) -> dict[str, object]:
    stats: dict[str, object] = {
        "assistant_turns": 0,
        "tool_calls": 0,
        "tool_executions": 0,
        "stop_reason": None,
        "input_tokens": 0,
        "output_tokens": 0,
        "cache_read_tokens": 0,
        "cache_write_tokens": 0,
        "reasoning_tokens": 0,
        "cost_usd": 0.0,
        "model_seen": None,
        "provider_seen": None,
        "parse_errors": 0,
    }
    if not path.is_file():
        return stats
    saw_assistant_usage = False
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            event = json.loads(line)
        except json.JSONDecodeError:
            stats["parse_errors"] += 1
            continue
        etype = event.get("type")
        if etype == "tool_execution_start":
            stats["tool_executions"] += 1
            continue
        if etype != "message_end":
            continue
        message = event.get("message")
        if not isinstance(message, dict) or message.get("role") != "assistant":
            continue
        usage = message.get("usage")
        if not isinstance(usage, dict):
            continue
        saw_assistant_usage = True
        stats["assistant_turns"] += 1
        stats["input_tokens"] += int(usage.get("input") or 0)
        stats["output_tokens"] += int(usage.get("output") or 0)
        stats["cache_read_tokens"] += int(usage.get("cacheRead") or 0)
        stats["cache_write_tokens"] += int(usage.get("cacheWrite") or 0)
        stats["reasoning_tokens"] += int(usage.get("reasoning") or 0)
        cost = usage.get("cost")
        if isinstance(cost, dict):
            total = cost.get("total")
            if total is None:
                total = sum(
                    float(cost.get(key) or 0)
                    for key in ("input", "output", "cacheRead", "cacheWrite")
                )
            stats["cost_usd"] += float(total)
        content = message.get("content")
        if isinstance(content, list):
            stats["tool_calls"] += sum(
                1
                for block in content
                if isinstance(block, dict) and block.get("type") in ("toolCall", "tool_call")
            )
        stats["stop_reason"] = message.get("stopReason") or stats["stop_reason"]
        stats["model_seen"] = message.get("model") or stats["model_seen"]
        stats["provider_seen"] = message.get("provider") or stats["provider_seen"]
    stats["saw_assistant_usage"] = saw_assistant_usage
    total_input = (
        stats["input_tokens"] + stats["cache_read_tokens"] + stats["cache_write_tokens"]
    )
    stats["total_input_tokens"] = total_input
    stats["total_tokens"] = total_input + stats["output_tokens"]
    return stats


def read_dsh_identity(dsh_home: Path) -> tuple[str | None, str | None]:
    try:
        sessions = sorted(
            dsh_home.rglob("session.v4.jsonl.zstd"),
            key=lambda path: path.stat().st_mtime,
            reverse=True,
        )
    except OSError:
        return None, None
    for session in sessions:
        try:
            proc = subprocess.Popen(
                ["zstd", "-dc", str(session)],
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                text=True,
            )
        except OSError:
            return None, None
        provider: str | None = None
        model: str | None = None
        try:
            if proc.stdout is not None:
                for line in proc.stdout:
                    line = line.strip()
                    if not line:
                        continue
                    try:
                        event = json.loads(line)
                    except json.JSONDecodeError:
                        continue
                    etype = event.get("type")
                    data = event.get("data") if isinstance(event.get("data"), dict) else {}
                    if etype == "request/context":
                        provider = data.get("provider") or provider
                        model = data.get("model") or model
                    elif etype == "request/header":
                        header = data.get("header") if isinstance(data.get("header"), dict) else {}
                        config = (
                            header.get("config")
                            if isinstance(header.get("config"), dict)
                            else {}
                        )
                        provider = config.get("provider") or provider
                        model = config.get("model") or model
                    if provider and model:
                        break
        finally:
            try:
                proc.terminate()
                proc.wait(timeout=3)
            except Exception:  # noqa: BLE001
                proc.kill()
        if provider and model:
            return str(provider), str(model)
    return None, None


def parse_dsh_events(path: Path, pricing: dict[str, float]) -> dict[str, object]:
    stats: dict[str, object] = {
        "assistant_turns": 0,
        "tool_calls": 0,
        "tool_executions": 0,
        "stop_reason": None,
        "input_tokens": 0,
        "output_tokens": 0,
        "cache_read_tokens": 0,
        "cache_write_tokens": 0,
        "reasoning_tokens": 0,
        "cost_usd": 0.0,
        "model_seen": None,
        "provider_seen": None,
        "parse_errors": 0,
    }
    if not path.is_file():
        return stats
    saw_assistant_usage = False
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            event = json.loads(line)
        except json.JSONDecodeError:
            continue
        etype = event.get("type")
        if etype == "tool_call":
            stats["tool_calls"] += 1
            continue
        if etype == "tool_result":
            stats["tool_executions"] += 1
            continue
        if etype == "final":
            reason = event.get("reason")
            if isinstance(reason, dict) and reason.get("kind"):
                stats["stop_reason"] = str(reason["kind"])
            continue
        if etype != "status":
            continue
        phase = event.get("phase")
        if phase == "turn_end":
            reason = event.get("reason")
            if isinstance(reason, dict) and reason.get("kind"):
                stats["stop_reason"] = str(reason["kind"])
            continue
        if phase != "step_end":
            continue
        usage = event.get("usage")
        if not isinstance(usage, dict):
            continue
        saw_assistant_usage = True
        stats["assistant_turns"] += 1
        input_tokens = int(usage.get("inputTokens") or usage.get("input") or 0)
        output_tokens = int(usage.get("outputTokens") or usage.get("output") or 0)
        cache_read = int(usage.get("cacheReadTokens") or usage.get("cacheRead") or 0)
        cache_write = int(usage.get("cacheWriteTokens") or usage.get("cacheWrite") or 0)
        stats["input_tokens"] += input_tokens
        stats["output_tokens"] += output_tokens
        stats["cache_read_tokens"] += cache_read
        stats["cache_write_tokens"] += cache_write
        stats["cost_usd"] += (
            input_tokens * pricing.get("input", 0.0)
            + output_tokens * pricing.get("output", 0.0)
            + cache_read * pricing.get("cacheRead", 0.0)
            + cache_write * pricing.get("cacheWrite", 0.0)
        ) / 1_000_000.0
    stats["saw_assistant_usage"] = saw_assistant_usage
    total_input = (
        int(stats["input_tokens"])
        + int(stats["cache_read_tokens"])
        + int(stats["cache_write_tokens"])
    )
    stats["total_input_tokens"] = total_input
    stats["total_tokens"] = total_input + int(stats["output_tokens"])
    return stats


def judge(case_dir: Path, workspace: Path) -> tuple[bool, str]:
    try:
        proc = subprocess.run(
            [sys.executable, "-I", str(case_dir / "grade.py"), str(workspace)],
            cwd=str(case_dir),
            env=minimal_env(),
            capture_output=True,
            text=True,
            timeout=120,
        )
    except subprocess.TimeoutExpired:
        return False, "grader timeout (120s)"
    detail = ""
    for line in reversed(proc.stdout.splitlines()):
        line = line.strip()
        if not line.startswith("{"):
            continue
        try:
            payload = json.loads(line)
        except json.JSONDecodeError:
            continue
        if isinstance(payload, dict) and "passed" in payload:
            detail = str(payload.get("detail", ""))
            passed = proc.returncode == 0 and bool(payload["passed"])
            return passed, detail
    detail = (proc.stdout + "\n" + proc.stderr).strip()
    return proc.returncode == 0, detail[-500:]


def run_one(
    case: dict[str, object],
    arm: str,
    arm_def: dict[str, object],
    rep: int,
    provider: str,
    model: str,
    agent_dir: Path,
    result_root: Path,
    pricing: dict[str, float],
) -> dict[str, object]:
    case_id = str(case["id"])
    case_dir = Path(case["dir"])
    run_dir = result_root / case_id / arm / f"r{rep + 1}"
    if run_dir.exists():
        shutil.rmtree(run_dir)
    workspace = run_dir / "workspace"
    session_dir = run_dir / "session"
    run_dir.mkdir(parents=True)
    shutil.copytree(case_dir / "workspace", workspace)
    session_dir.mkdir()

    events_path = run_dir / "events.jsonl"
    stderr_path = run_dir / "stderr.log"
    kind = str(arm_def.get("kind", "pi"))
    if kind == "dsh":
        dsh_home = run_dir / "dsh-home"
        dsh_home.mkdir()
        os.symlink(
            Path(str(arm_def["home"])) / "profiles",
            dsh_home / "profiles",
            target_is_directory=True,
        )
        env = clean_dsh_env(arm_def, dsh_home)
        cmd = [
            str(arm_def["binary"]),
            "--profile",
            str(arm_def.get("profile", "headless")),
            "--patch",
            str(arm_def["overlay"]),
            "--json",
            str(case["prompt"]),
        ]
    else:
        env = clean_child_env(agent_dir)
        cmd = [
            str(arm_def["binary"]),
            "-p",
            "--mode",
            "json",
            "--provider",
            provider,
            "--model",
            model,
            "--no-skills",
            "--no-extensions",
            "--no-prompt-templates",
            "--no-context-files",
            "--offline",
            "--session-dir",
            str(session_dir),
            *[str(a) for a in arm_def.get("extra", [])],
            str(case["prompt"]),
        ]
    started = time.monotonic()
    timed_out = False
    exit_code: int | None = None
    error = ""
    try:
        with events_path.open("wb") as out, stderr_path.open("wb") as err:
            proc = subprocess.Popen(
                cmd,
                cwd=str(workspace),
                env=env,
                stdout=out,
                stderr=err,
                start_new_session=True,
            )
            try:
                exit_code = proc.wait(timeout=int(case["timeout_s"]))
            except subprocess.TimeoutExpired:
                timed_out = True
                try:
                    os.killpg(os.getpgid(proc.pid), signal.SIGKILL)
                except ProcessLookupError:
                    pass
                proc.wait(timeout=10)
                exit_code = proc.returncode
    except FileNotFoundError as exc:
        error = f"binary missing: {exc}"
    wall_s = round(time.monotonic() - started, 3)

    if kind == "dsh":
        stats = parse_dsh_events(events_path, pricing)
        seen_provider, seen_model = read_dsh_identity(run_dir / "dsh-home")
        stats["provider_seen"] = seen_provider
        stats["model_seen"] = seen_model
        model_matches = seen_provider == DSH_ROUTE and seen_model == model
    else:
        stats = parse_events(events_path)
        model_matches = stats["model_seen"] == model and stats["provider_seen"] == provider
    if not error and not timed_out and kind == "dsh" and exit_code not in (0, None):
        try:
            tail = stderr_path.read_text(encoding="utf-8", errors="replace").strip().splitlines()
            if tail:
                error = tail[-1][:300]
        except OSError:
            pass
    passed, detail = judge(case_dir, workspace)
    if timed_out:
        passed = False
        detail = f"model run timeout ({case['timeout_s']}s); " + detail
        stats["stop_reason"] = stats["stop_reason"] or "timeout"

    result: dict[str, object] = {
        "case": case_id,
        "title": case["title"],
        "category": case["category"],
        "arm": arm,
        "run": rep + 1,
        "passed": bool(passed),
        "grade_detail": detail[:600],
        "timed_out": timed_out,
        "exit_code": exit_code,
        "error": error,
        "wall_s": wall_s,
        "model_matches_request": bool(model_matches),
        "saw_assistant_usage": bool(stats["saw_assistant_usage"]),
    }
    for key in (
        "assistant_turns",
        "tool_calls",
        "tool_executions",
        "stop_reason",
        "input_tokens",
        "output_tokens",
        "cache_read_tokens",
        "cache_write_tokens",
        "reasoning_tokens",
        "total_input_tokens",
        "total_tokens",
        "cost_usd",
        "parse_errors",
    ):
        result[key] = stats[key]
    (run_dir / "result.json").write_text(
        json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )
    return result


def mean(values: list[float]) -> float:
    return sum(values) / len(values) if values else 0.0


def write_summary(
    label: str, results: list[dict[str, object]], arms: list[str], result_root: Path
) -> str:
    aggregate: dict[str, dict[str, object]] = {}
    for arm in arms:
        rows = [r for r in results if r["arm"] == arm]
        passed = sum(1 for r in rows if r["passed"])
        aggregate[arm] = {
            "runs": len(rows),
            "passed": passed,
            "pass_rate": round(passed / len(rows), 4) if rows else 0,
            "timeouts": sum(1 for r in rows if r["timed_out"]),
            "input_tokens": sum(int(r["input_tokens"]) for r in rows),
            "cache_read_tokens": sum(int(r["cache_read_tokens"]) for r in rows),
            "cache_write_tokens": sum(int(r["cache_write_tokens"]) for r in rows),
            "output_tokens": sum(int(r["output_tokens"]) for r in rows),
            "total_input_tokens": sum(int(r["total_input_tokens"]) for r in rows),
            "cache_hit_rate": round(
                sum(int(r["cache_read_tokens"]) for r in rows)
                / sum(int(r["total_input_tokens"]) for r in rows),
                4,
            )
            if sum(int(r["total_input_tokens"]) for r in rows)
            else 0,
            "total_tokens": sum(int(r["total_tokens"]) for r in rows),
            "cost_usd": round(sum(float(r["cost_usd"]) for r in rows), 6),
            "avg_cost_usd": round(mean([float(r["cost_usd"]) for r in rows]), 6),
            "avg_turns": round(mean([int(r["assistant_turns"]) for r in rows]), 2),
            "avg_tool_calls": round(mean([int(r["tool_calls"]) for r in rows]), 2),
            "avg_wall_s": round(mean([float(r["wall_s"]) for r in rows]), 2),
            "median_total_tokens": round(
                statistics.median([int(r["total_tokens"]) for r in rows])
            )
            if rows
            else 0,
            "median_wall_s": round(
                statistics.median([float(r["wall_s"]) for r in rows]), 2
            )
            if rows
            else 0,
            "model_mismatches": sum(1 for r in rows if not r["model_matches_request"]),
        }

    summary = {
        "label": label,
        "arms": aggregate,
        "runs": [
            {
                key: value
                for key, value in row.items()
                if key
                not in (
                    "grade_detail",
                    "error",
                    "model_matches_request",
                    "saw_assistant_usage",
                )
            }
            for row in results
        ],
    }
    (result_root / "summary.json").write_text(
        json.dumps(summary, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
    )

    lines = [
        f"# Agent bench {label}",
        "",
        "| 臂 | 正确 / 总数 | 正确率 | 平均步数 | 平均工具调用 | 总 token | 中位 token | 未缓存输入 | 缓存读 | 缓存命中 | 输出 | 总费用 (USD) | 平均费用 (USD) | 平均墙钟 (s) | 中位墙钟 (s) | 超时 |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]
    for arm in arms:
        row = aggregate[arm]
        lines.append(
            f"| {arm} | {row['passed']} / {row['runs']} | {row['pass_rate'] * 100:.1f}% | "
            f"{row['avg_turns']} | {row['avg_tool_calls']} | {row['total_tokens']:,} | "
            f"{row['median_total_tokens']:,} | {row['input_tokens']:,} | "
            f"{row['cache_read_tokens']:,} | {row['cache_hit_rate'] * 100:.1f}% | "
            f"{row['output_tokens']:,} | {row['cost_usd']:.6f} | {row['avg_cost_usd']:.6f} | "
            f"{row['avg_wall_s']} | {row['median_wall_s']} | {row['timeouts']} |"
        )

    case_ids = []
    for row in results:
        if row["case"] not in case_ids:
            case_ids.append(row["case"])
    repeats = sorted({int(row["run"]) for row in results})
    lines += [
        "",
        f"## 逐题结果（{len(repeats)} 遍汇总：通过数 / 平均 token / 平均费用 / 平均步数 / 平均墙钟）",
        "",
    ]
    for case_id in case_ids:
        title = next(r["title"] for r in results if r["case"] == case_id)
        lines += [
            f"### {case_id} {title}",
            "",
            "| 臂 | 通过 | 平均 token | 平均费用 (USD) | 平均步数 | 平均工具调用 | 平均墙钟 (s) |",
            "| --- | ---: | ---: | ---: | ---: | ---: | ---: |",
        ]
        for arm in arms:
            rows = sorted(
                (r for r in results if r["case"] == case_id and r["arm"] == arm),
                key=lambda r: int(r["run"]),
            )
            if not rows:
                continue
            passed = sum(1 for r in rows if r["passed"])
            if len(rows) == 1:
                mark = "PASS" if rows[0]["passed"] else "FAIL"
            else:
                mark = f"{passed}/{len(rows)}"
            lines.append(
                f"| {arm} | {mark} | {mean([int(r['total_tokens']) for r in rows]):,.0f} | "
                f"{mean([float(r['cost_usd']) for r in rows]):.6f} | "
                f"{mean([int(r['assistant_turns']) for r in rows]):.2f} | "
                f"{mean([int(r['tool_calls']) for r in rows]):.2f} | "
                f"{mean([float(r['wall_s']) for r in rows]):.2f} |"
            )
        lines.append("")

    failures = [r for r in results if not r["passed"]]
    if failures:
        lines += ["## 失败详情", ""]
        for row in failures:
            detail = str(row.get("grade_detail", "")).replace("|", "\\|")[:300]
            lines.append(
                f"- {row['case']} / {row['arm']} / r{row['run']}: {detail}"
            )
        lines.append("")

    text = "\n".join(lines) + "\n"
    (result_root / "summary.md").write_text(text, encoding="utf-8")
    return text


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--label", default="pilot")
    parser.add_argument(
        "--arms", default="pi,piweft,piweft-codemode,dsh,dsh-flash-presets"
    )
    parser.add_argument("--cases", default="")
    parser.add_argument("--repeat", type=int, default=1)
    parser.add_argument("--jobs", type=int, default=2)
    parser.add_argument("--work-dir", default="")
    parser.add_argument("--agent-dir", default="")
    parser.add_argument("--timeout", type=int, default=0, help="覆盖题目默认超时秒数")
    args = parser.parse_args()

    provider, model = resolve_provider_model()
    all_arms = build_arms()
    arms = [a.strip() for a in args.arms.split(",") if a.strip()]
    for arm in arms:
        if arm not in all_arms:
            raise SystemExit(f"未知臂 {arm}；可选：{', '.join(all_arms)}")
    selected_cases = [c.strip() for c in args.cases.split(",") if c.strip()]
    cases = load_cases(selected_cases or None)
    if not cases:
        raise SystemExit("没有题目")

    work_dir = (Path(args.work_dir) if args.work_dir else Path("/tmp/piweft-agent-bench")).resolve()
    work_dir.mkdir(parents=True, exist_ok=True)
    agent_dir = Path(args.agent_dir).resolve() if args.agent_dir else work_dir / "agentdir"
    prepare_agent_dir(agent_dir)
    pricing = load_model_pricing(agent_dir, provider, model)
    for arm in arms:
        arm_def = all_arms[arm]
        if arm_def.get("kind") == "dsh":
            prepare_dsh_arm(arm_def, work_dir, agent_dir, provider, model, pricing)
    result_root = work_dir / "runs" / args.label
    result_root.mkdir(parents=True, exist_ok=True)
    if args.timeout:
        for case in cases:
            case["timeout_s"] = args.timeout

    tasks: list[tuple[dict[str, object], str, int]] = []
    for rep in range(args.repeat):
        for case_index, case in enumerate(cases):
            rotated = arms[(case_index + rep) % len(arms) :] + arms[: (case_index + rep) % len(arms)]
            for arm in rotated:
                tasks.append((case, arm, rep))

    print(
        f"题目 {len(cases)} × 臂 {len(arms)} × repeat {args.repeat} = {len(tasks)} 次运行；并发 {args.jobs}；结果目录 {result_root}"
    )
    print("模型参数来自环境变量（provider/model 不落仓库）")

    results: list[dict[str, object]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
        futures = {
            pool.submit(
                run_one,
                case,
                arm,
                all_arms[arm],
                rep,
                provider,
                model,
                agent_dir,
                result_root,
                pricing,
            ): (case, arm, rep)
            for case, arm, rep in tasks
        }
        for future in concurrent.futures.as_completed(futures):
            case, arm, rep = futures[future]
            try:
                result = future.result()
            except Exception as exc:  # noqa: BLE001
                result = {
                    "case": case["id"],
                    "title": case["title"],
                    "category": case["category"],
                    "arm": arm,
                    "run": rep + 1,
                    "passed": False,
                    "grade_detail": f"harness error: {exc}",
                    "timed_out": False,
                    "exit_code": None,
                    "error": str(exc),
                    "wall_s": 0.0,
                    "model_matches_request": False,
                    "saw_assistant_usage": False,
                    "assistant_turns": 0,
                    "tool_calls": 0,
                    "tool_executions": 0,
                    "stop_reason": None,
                    "input_tokens": 0,
                    "output_tokens": 0,
                    "cache_read_tokens": 0,
                    "cache_write_tokens": 0,
                    "reasoning_tokens": 0,
                    "total_input_tokens": 0,
                    "total_tokens": 0,
                    "cost_usd": 0.0,
                    "parse_errors": 0,
                }
            results.append(result)
            mark = "PASS" if result["passed"] else "FAIL"
            print(
                f"[{mark}] {result['case']} / {arm} / r{rep + 1} "
                f"tokens={int(result['total_tokens']):,} cost=${float(result['cost_usd']):.5f} "
                f"turns={result['assistant_turns']} tools={result['tool_calls']} "
                f"wall={result['wall_s']}s"
                + (" TIMEOUT" if result["timed_out"] else "")
                + ("" if result["model_matches_request"] else " MODEL-MISMATCH")
            )

    order = {case["id"]: index for index, case in enumerate(cases)}
    results.sort(key=lambda r: (order.get(r["case"], 999), r["run"], arms.index(r["arm"])))
    (result_root / "runs.jsonl").write_text(
        "".join(json.dumps(row, ensure_ascii=False) + "\n" for row in results),
        encoding="utf-8",
    )
    summary_text = write_summary(args.label, results, arms, result_root)
    print()
    print(summary_text)


if __name__ == "__main__":
    main()

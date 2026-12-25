#!/usr/bin/env python3
"""Run a Terminal-Bench task through Harbor with PiWeft.

Reads provider/model configuration from BENCH_PROVIDER/BENCH_MODEL (falling
back to PI_PROVIDER/PI_MODEL) and the matching entry in the host models.json.
API keys stay in the child process environment and are never written into the
repository or passed on the command line.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_BUILD_DIR = Path.home() / ".cache" / "piweft-terminal-bench" / "bin"
DEFAULT_BINARY = DEFAULT_BUILD_DIR / "pi"
DEFAULT_AGENT_DIR = Path.home() / ".pi" / "agent"
DEFAULT_OUTPUT = Path("/tmp/piweft-terminal-bench")

API_FORMATS = {
    "openai-responses": "openai_responses",
    "openai-completions": "openai_chat_completions",
    "anthropic-messages": "anthropic_messages",
}


def _resolve_key(value: object, env: dict[str, str]) -> str:
    if not isinstance(value, str) or not value:
        return ""
    if value.startswith("$"):
        name = value[1:]
        if name.startswith("{") and name.endswith("}"):
            name = name[1:-1]
        return env.get(name, "")
    return value


def _find_model_entry(models: list[object], model_id: str) -> dict | None:
    for item in models:
        if isinstance(item, dict) and item.get("id") == model_id:
            return item
    return None


def _load_provider_config(
    provider_name: str, model_id: str, agent_dir: Path
) -> tuple[dict, dict]:
    models_path = agent_dir / "models.json"
    try:
        data = json.loads(models_path.read_text(encoding="utf-8"))
    except OSError as exc:
        raise SystemExit(f"无法读取 models.json（{models_path}）：{exc}") from exc
    providers = data.get("providers")
    if not isinstance(providers, dict):
        raise SystemExit(f"{models_path} 缺少 providers")
    provider = providers.get(provider_name)
    if not isinstance(provider, dict):
        raise SystemExit(
            f"{models_path} 中没有 provider {provider_name!r}；"
            "可通过 BENCH_PROVIDER 指定"
        )
    models = provider.get("models")
    model = _find_model_entry(models if isinstance(models, list) else [], model_id)
    if model is None:
        raise SystemExit(
            f"provider {provider_name!r} 中没有模型 {model_id!r}；"
            "可通过 BENCH_MODEL 指定"
        )
    return provider, model


def _resolve_harbor() -> str:
    binary = shutil.which("harbor") or os.environ.get("HARBOR_BIN")
    if binary:
        return binary
    candidate = Path.home() / ".local" / "bin" / "harbor"
    if candidate.is_file():
        return str(candidate)
    raise SystemExit("找不到 harbor 可执行文件；先运行 uv tool install harbor")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--task",
        default="terminal-bench/fix-git",
        help="完整任务名（包含数据集命名空间），默认 terminal-bench/fix-git",
    )
    parser.add_argument(
        "--dataset",
        default="terminal-bench/terminal-bench-2-1",
        help="Harbor 数据集名",
    )
    parser.add_argument(
        "--attempts", "--n-attempts", type=int, default=1, dest="attempts"
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=Path(os.environ.get("BENCH_TB_OUT", str(DEFAULT_OUTPUT))),
        help="Harbor 输出目录",
    )
    parser.add_argument(
        "--agent-dir",
        type=Path,
        default=Path(
            os.environ.get("BENCH_AGENT_DIR")
            or os.environ.get("PI_CODING_AGENT_DIR")
            or str(DEFAULT_AGENT_DIR)
        ),
        help="包含 models.json 的宿主 pi 配置目录",
    )
    parser.add_argument(
        "--binary",
        type=Path,
        default=Path(os.environ.get("BENCH_PIWEFT_BIN", str(DEFAULT_BINARY))),
        help=(
            "宿主 PiWeft linux-x64 可执行文件路径；默认 "
            "~/.cache/piweft-terminal-bench/bin/pi"
        ),
    )
    parser.add_argument(
        "--rebuild",
        action="store_true",
        help="运行前重新发布 PiWeft CLI",
    )
    parser.add_argument(
        "--no-build",
        action="store_true",
        help="二进制不存在时不自动发布",
    )
    parser.add_argument(
        "--aot",
        action="store_true",
        help=(
            "发布 NativeAOT 单文件代替默认的自包含单文件；AOT 二进制依赖"
            "构建机的 glibc 版本，需与任务镜像兼容"
        ),
    )
    parser.add_argument(
        "--effort",
        default=os.environ.get("BENCH_THINKING", "high"),
        help="传给 --effort 的思考级别，默认 high；设为空字符串则省略",
    )
    parser.add_argument(
        "--harbor-arg",
        action="append",
        default=[],
        help="追加给 harbor run 的原样参数，可重复（放在 -- 之后也行）",
    )
    parser.add_argument("passthrough", nargs=argparse.REMAINDER)
    return parser


def _publish_binary(output_dir: Path, aot: bool) -> None:
    output_dir.mkdir(parents=True, exist_ok=True)
    command = [
        "dotnet",
        "publish",
        "src/PiWeft.Cli",
        "-c",
        "Release",
        "-r",
        "linux-x64",
        "-o",
        str(output_dir),
    ]
    if not aot:
        command.extend([
            "-p:PublishAot=false",
            "--self-contained",
            "true",
            "-p:PublishSingleFile=true",
            "-p:InvariantGlobalization=true",
        ])
    result = subprocess.run(command, cwd=REPO_ROOT)
    if result.returncode != 0:
        raise SystemExit(result.returncode)


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    passthrough = list(args.passthrough)
    if passthrough and passthrough[0] == "--":
        passthrough = passthrough[1:]
    extra_harbor_args = [*args.harbor_arg, *passthrough]

    env = dict(os.environ)
    provider_name = env.get("BENCH_PROVIDER") or env.get("PI_PROVIDER")
    model_id = env.get("BENCH_MODEL") or env.get("PI_MODEL")
    if not provider_name or not model_id:
        raise SystemExit(
            "请设置 BENCH_PROVIDER 和 BENCH_MODEL（或 PI_PROVIDER 和 PI_MODEL）"
        )

    provider, model = _load_provider_config(provider_name, model_id, args.agent_dir)
    base_url = provider.get("baseUrl")
    if not isinstance(base_url, str) or not base_url:
        raise SystemExit(f"provider {provider_name!r} 缺少 baseUrl")
    api_key = _resolve_key(provider.get("apiKey"), env)
    if not api_key:
        raise SystemExit(
            f"provider {provider_name!r} 无法解析 apiKey；"
            "请检查 models.json 或对应环境变量"
        )
    api = provider.get("api")
    api_format = API_FORMATS.get(api if isinstance(api, str) else "")
    if api_format is None:
        raise SystemExit(
            f"provider {provider_name!r} 的 api {api!r} 尚未映射到 Harbor api_format；"
            f"已支持：{', '.join(sorted(API_FORMATS))}"
        )

    binary = args.binary.expanduser().resolve()
    if args.rebuild or not binary.is_file():
        if args.no_build:
            raise SystemExit(
                f"找不到 PiWeft 二进制：{binary}；去掉 --no-build 让脚本自动发布"
            )
        print(
            f"发布 PiWeft CLI（{'NativeAOT' if args.aot else '自包含单文件'}）...",
            flush=True,
        )
        _publish_binary(binary.parent, args.aot)
    if not binary.is_file():
        raise SystemExit(f"发布后仍找不到 PiWeft 二进制：{binary}")

    harbor = _resolve_harbor()
    agent_path = Path(__file__).resolve().parent
    pythonpath = str(agent_path)
    if env.get("PYTHONPATH"):
        pythonpath = os.pathsep.join([pythonpath, env["PYTHONPATH"]])
    env["PYTHONPATH"] = pythonpath
    env["OPENAI_API_KEY"] = api_key

    args.output.expanduser().mkdir(parents=True, exist_ok=True)
    command = [
        harbor,
        "run",
        "-d",
        args.dataset,
        "-i",
        args.task,
        "-a",
        "piweft_agent:PiWeft",
        "-y",
        "-k",
        str(args.attempts),
        "-o",
        str(args.output.expanduser()),
        "--model",
        f"openai/{model_id}",
        "--base-url",
        base_url,
        "--api-format",
        api_format,
        "--api-key-name",
        "OPENAI_API_KEY",
        "--ak",
        f"binary_path={binary}",
    ]
    context_window = model.get("contextWindow")
    if isinstance(context_window, int) and context_window > 0:
        command.extend(["--ak", f"context_window={context_window}"])
    max_tokens = model.get("maxTokens")
    if isinstance(max_tokens, int) and max_tokens > 0:
        command.extend(["--ak", f"max_output_tokens={max_tokens}"])
    if args.effort:
        command.extend(["--effort", args.effort])
    command.extend(extra_harbor_args)

    print(
        f"运行 {args.task}（{args.attempts} 次），provider={provider_name}，"
        f"model={model_id}，binary={binary}",
        flush=True,
    )
    result = subprocess.run(command, env=env)
    return result.returncode


if __name__ == "__main__":
    sys.exit(main())

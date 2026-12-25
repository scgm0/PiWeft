#!/usr/bin/env python3
"""Run the six Terminal-Bench arms in one Harbor job and summarize the ranking.

The model/provider come from BENCH_PROVIDER/BENCH_MODEL (falling back to
PI_PROVIDER/PI_MODEL) and the host models.json. All arms share the mounted
runtime cache (Node, pnpm, dsh, dsh-flash-presets and CLI binaries) so task
container setup does not install dependencies per trial.
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_RUNTIME_DIR = Path.home() / ".cache" / "piweft-terminal-bench" / "runtime"
DEFAULT_JOBS_DIR = Path.home() / ".cache" / "piweft-terminal-bench" / "jobs"
DEFAULT_AGENT_DIR = Path.home() / ".pi" / "agent"
NODE_VERSION = "26.15.0"
PNPM_VERSION = "12.29.0"
UV_VERSION = "0.9.5"
RUNTIME_TARGET = "/opt/piweft-runtime"

API_FORMATS = {
    "openai-responses": "openai_responses",
    "openai-completions": "openai_chat_completions",
    "anthropic-messages": "anthropic_messages",
}

ARM_DEFS = {
    "piweft": {
        "import_path": "piweft_agent:PiWeft",
        "binary": "piweft",
        "option_key": "max_output_tokens",
    },
    "piweft-codemode": {
        "import_path": "piweft_agent:PiWeftCodemode",
        "binary": "piweft",
        "option_key": "max_output_tokens",
    },
    "pi": {
        "import_path": "pi_agent:Pi",
        "binary": "pi",
        "option_key": "max_output_tokens",
    },
    "pi-codemode": {
        "import_path": "pi_agent:PiCodemode",
        "binary": "pi",
        "option_key": "max_output_tokens",
    },
    "dsh": {
        "import_path": "dsh_agent:Dsh",
        "binary": None,
        "option_key": "max_tokens",
    },
    "dsh-flash-presets": {
        "import_path": "dsh_agent:DshFlashPresets",
        "binary": None,
        "option_key": "max_tokens",
    },
}
DEFAULT_ARMS = list(ARM_DEFS)


def _run(command: list[str], *, env: dict[str, str] | None = None, cwd: Path | None = None) -> str:
    result = subprocess.run(
        command,
        cwd=str(cwd) if cwd else None,
        env=env,
        text=True,
        capture_output=True,
    )
    if result.returncode != 0:
        raise SystemExit(
            f"命令失败：{' '.join(command)}\n{result.stdout[-2000:]}\n{result.stderr[-2000:]}"
        )
    return result.stdout


def _resolve_key(value: object, env: dict[str, str]) -> str:
    if not isinstance(value, str) or not value:
        return ""
    if value.startswith("$"):
        name = value[1:]
        if name.startswith("{") and name.endswith("}"):
            name = name[1:-1]
        return env.get(name, "")
    return value


def _load_model_config(
    provider_name: str, model_id: str, agent_dir: Path
) -> tuple[dict, dict]:
    path = agent_dir / "models.json"
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except OSError as exc:
        raise SystemExit(f"无法读取 {path}：{exc}") from exc
    provider = (data.get("providers") or {}).get(provider_name)
    if not isinstance(provider, dict):
        raise SystemExit(f"{path} 中没有 provider {provider_name!r}")
    models = provider.get("models") or []
    model = next(
        (m for m in models if isinstance(m, dict) and m.get("id") == model_id), None
    )
    if model is None:
        raise SystemExit(f"provider {provider_name!r} 中没有模型 {model_id!r}")
    return provider, model


def _resolve_harbor() -> str:
    binary = shutil.which("harbor") or os.environ.get("HARBOR_BIN")
    if binary:
        return binary
    candidate = Path.home() / ".local" / "bin" / "harbor"
    if candidate.is_file():
        return str(candidate)
    raise SystemExit("找不到 harbor；先运行 uv tool install harbor")


def _runtime_node(runtime: Path) -> Path:
    return runtime / "node" / "bin" / "node"


def _runtime_pnpm(runtime: Path) -> Path:
    return runtime / "pnpm" / "node_modules" / ".bin" / "pnpm"


def _uv_bin_dir(runtime: Path) -> Path:
    return runtime / "uv-bin"


def _ensure_uv_helper(runtime: Path) -> None:
    uv_dir = _uv_bin_dir(runtime)
    uv = uv_dir / "uv"
    uvx = uv_dir / "uvx"
    env_file = uv_dir / "env"
    if uv.is_file() and uvx.is_file() and env_file.is_file():
        return
    print(f"下载 uv {UV_VERSION}（供任务 verifier 使用）...", flush=True)
    uv_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="piweft-uv-") as tmp:
        archive = Path(tmp) / "uv.tar.gz"
        _run(
            [
                "curl",
                "-fsSL",
                f"https://github.com/astral-sh/uv/releases/download/{UV_VERSION}/uv-x86_64-unknown-linux-gnu.tar.gz",
                "-o",
                str(archive),
            ]
        )
        _run(["tar", "-xzf", str(archive), "-C", tmp])
        extracted = Path(tmp) / "uv-x86_64-unknown-linux-gnu"
        shutil.copy2(extracted / "uv", uv)
        shutil.copy2(extracted / "uvx", uvx)
    uv.chmod(0o755)
    uvx.chmod(0o755)
    env_file.write_text('export PATH="/root/.local/bin:$PATH"\n', encoding="utf-8")


def _ensure_runtime(runtime: Path, rebuild_cli: bool) -> None:
    runtime = runtime.resolve()
    (runtime / "bin").mkdir(parents=True, exist_ok=True)
    (runtime / "lib").mkdir(parents=True, exist_ok=True)
    _ensure_uv_helper(runtime)

    piweft = runtime / "bin" / "piweft"
    if rebuild_cli or not piweft.is_file():
        print("发布便携 PiWeft CLI...", flush=True)
        with tempfile.TemporaryDirectory(prefix="piweft-portable-") as tmp:
            _run(
                [
                    "dotnet",
                    "publish",
                    "src/PiWeft.Cli",
                    "-c",
                    "Release",
                    "-r",
                    "linux-x64",
                    "-o",
                    tmp,
                    "-p:PublishAot=false",
                    "--self-contained",
                    "true",
                    "-p:PublishSingleFile=true",
                    "-p:InvariantGlobalization=true",
                ],
                cwd=REPO_ROOT,
            )
            shutil.copy2(Path(tmp) / "pi", piweft)
        piweft.chmod(0o755)

    pi_bin = runtime / "bin" / "pi"
    if not pi_bin.is_file():
        source = Path(os.environ.get("BENCH_PI_BIN", "/usr/bin/pi")).resolve()
        if not source.is_file():
            raise SystemExit(f"找不到上游 pi 二进制：{source}")
        shutil.copy2(source, pi_bin)
        pi_bin.chmod(0o755)

    node = _runtime_node(runtime)
    if not node.is_file():
        print(f"下载 Node v{NODE_VERSION}...", flush=True)
        tmp = runtime / "node-download.tar.xz"
        _run(
            [
                "curl",
                "-fsSL",
                f"https://nodejs.org/dist/v{NODE_VERSION}/node-v{NODE_VERSION}-linux-x64.tar.xz",
                "-o",
                str(tmp),
            ]
        )
        node_dir = runtime / "node"
        node_dir.mkdir(parents=True, exist_ok=True)
        _run(["tar", "-xJf", str(tmp), "-C", str(node_dir), "--strip-components=1"])
        tmp.unlink()

    libatomic = runtime / "lib" / "libatomic.so.1"
    if not libatomic.is_file():
        for candidate in (
            Path("/usr/lib/libatomic.so.1"),
            Path("/usr/lib64/libatomic.so.1"),
            Path("/usr/lib/x86_64-linux-gnu/libatomic.so.1"),
        ):
            if candidate.exists():
                shutil.copy2(candidate.resolve(), libatomic)
                break

    cert = runtime / "certs" / "ca-certificates.crt"
    if not cert.is_file():
        cert.parent.mkdir(parents=True, exist_ok=True)
        for candidate in (
            Path("/etc/ssl/certs/ca-certificates.crt"),
            Path("/etc/pki/tls/certs/ca-bundle.crt"),
        ):
            if candidate.exists():
                shutil.copy2(candidate.resolve(), cert)
                cert.chmod(0o644)
                break

    dsh = runtime / "dsh"
    if not (dsh / "lib" / "bin.js").is_file():
        host_dsh = shutil.which("dsh")
        package = None
        if host_dsh:
            resolved = Path(host_dsh).resolve()
            candidate = resolved.parents[1]
            if (candidate / "lib" / "bin.js").is_file():
                package = candidate
            elif (candidate / "dsh" / "lib" / "bin.js").is_file():
                package = candidate / "dsh"
        if package is None:
            raise SystemExit(
                "运行时缓存缺少 dsh，且宿主找不到可复制的 dsh 安装；"
                "先安装 dsh 或准备 runtime 缓存"
            )
        print(f"复制 dsh 运行时 {package} -> {dsh}", flush=True)
        shutil.copytree(package, dsh, dirs_exist_ok=True)

    if not _runtime_pnpm(runtime).exists():
        print(f"安装 pnpm {PNPM_VERSION}...", flush=True)
        pnpm_dir = runtime / "pnpm"
        pnpm_dir.mkdir(parents=True, exist_ok=True)
        env = dict(os.environ)
        env["PATH"] = f"{runtime / 'node' / 'bin'}:{env.get('PATH', '')}"
        _run(
            [
                str(runtime / "node" / "bin" / "npm"),
                "install",
                "--prefix",
                str(pnpm_dir),
                "--no-audit",
                "--no-fund",
                f"pnpm@{PNPM_VERSION}",
            ],
            env=env,
        )

    flash = runtime / "dsh-flash-presets"
    if not (flash / "presets" / "flash-lean-ptc-v3-5.patch.yml").is_file():
        source = os.environ.get("BENCH_DSH_FLASH_PRESETS_DIR")
        candidate = Path(source).expanduser() if source else Path("/tmp/dsh-flash-presets")
        if candidate.is_dir():
            shutil.copytree(candidate, flash, dirs_exist_ok=True, symlinks=True)
        else:
            _run(
                [
                    "git",
                    "clone",
                    "--depth",
                    "1",
                    "https://github.com/LarryE135/dsh-flash-presets",
                    str(flash),
                ]
            )


def _task_image_map() -> dict[str, str]:
    import tomllib

    base = Path.home() / ".cache" / "harbor" / "tasks" / "packages" / "terminal-bench"
    result: dict[str, str] = {}
    for path in base.rglob("task.toml"):
        data = tomllib.loads(path.read_text())
        name = (data.get("task") or {}).get("name")
        image = (data.get("environment") or {}).get("docker_image")
        if name and image:
            result[name] = image
    return result


def _ensure_images(task_names: list[str], workers: int) -> None:
    images = _task_image_map()
    missing = [
        (name, images[name])
        for name in task_names
        if name in images
        and subprocess.run(
            ["docker", "image", "inspect", images[name]],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        ).returncode
        != 0
    ]
    if not missing:
        return
    print(f"预拉 {len(missing)} 个缺失任务镜像...", flush=True)
    env = dict(os.environ)
    crane = shutil.which("crane") or str(Path.home() / ".local" / "bin" / "crane")
    env["PATH"] = f"{Path.home() / '.local' / 'bin'}:{env.get('PATH', '')}"
    import concurrent.futures

    def load_one(item: tuple[str, str]) -> None:
        name, image = item
        if subprocess.run(
            ["docker", "image", "inspect", image],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        ).returncode == 0:
            return
        temp = Path(tempfile.gettempdir()) / f"tb-{abs(hash(image))}.tar"
        try:
            _run(
                [crane, "pull", "--platform", "linux/amd64", image, str(temp)],
                env=env,
            )
            _run(["docker", "load", "-i", str(temp)])
            print(f"  已加载 {image}", flush=True)
        finally:
            temp.unlink(missing_ok=True)

    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as executor:
        list(executor.map(load_one, missing))


def _parse_time(value: object) -> datetime | None:
    if not isinstance(value, str) or not value:
        return None
    try:
        return datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None


def _duration_seconds(block: object) -> float | None:
    if not isinstance(block, dict):
        return None
    start = _parse_time(block.get("started_at"))
    end = _parse_time(block.get("finished_at"))
    if start is None or end is None:
        return None
    return max(0.0, (end - start).total_seconds())


def summarize_job(job_dir: Path, cost: dict[str, float] | None) -> dict:
    trials: list[dict] = []
    for path in sorted(job_dir.rglob("result.json")):
        try:
            data = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, json.JSONDecodeError):
            continue
        if "task_name" in data and "agent_result" in data:
            trials.append(data)

    by_arm: dict[str, list[dict]] = defaultdict(list)
    for trial in trials:
        arm = ((trial.get("agent_info") or {}).get("name")) or "unknown"
        by_arm[arm].append(trial)

    def estimate_cost(
        input_tokens: int, cache_tokens: int, output_tokens: int
    ) -> float | None:
        if not cost:
            return None
        uncached = max(0, input_tokens - cache_tokens)
        return (
            uncached * float(cost.get("input", 0.0))
            + cache_tokens * float(cost.get("cacheRead", 0.0))
            + output_tokens * float(cost.get("output", 0.0))
        ) / 1_000_000.0

    arms: dict[str, dict] = {}
    task_matrix: dict[str, dict[str, list[float]]] = defaultdict(lambda: defaultdict(list))
    for arm, arm_trials in by_arm.items():
        completed = len(arm_trials)
        errored = 0
        rewards: list[float] = []
        exceptions: Counter[str] = Counter()
        input_total = cache_total = output_total = 0
        wall_total = 0.0
        wall_count = 0
        trial_total = 0.0
        trial_count = 0
        for trial in arm_trials:
            task_name = trial.get("task_name") or "?"
            err = trial.get("exception_info")
            if err:
                errored += 1
                if isinstance(err, dict):
                    exceptions[str(err.get("exception_type") or err.get("type") or "error")] += 1
                else:
                    exceptions["error"] += 1
            reward = None
            verifier = trial.get("verifier_result")
            if isinstance(verifier, dict):
                reward = (verifier.get("rewards") or {}).get("reward")
            if isinstance(reward, (int, float)):
                rewards.append(float(reward))
                task_matrix[arm][task_name].append(float(reward))
            else:
                rewards.append(0.0)
                task_matrix[arm][task_name].append(0.0)
            agent_result = trial.get("agent_result") or {}
            inp = int(agent_result.get("n_input_tokens") or 0)
            cache = int(agent_result.get("n_cache_tokens") or 0)
            out = int(agent_result.get("n_output_tokens") or 0)
            input_total += inp
            cache_total += cache
            output_total += out
            wall = _duration_seconds(trial.get("agent_execution"))
            if wall is not None:
                wall_total += wall
                wall_count += 1
            elapsed = _duration_seconds(
                {"started_at": trial.get("started_at"), "finished_at": trial.get("finished_at")}
            )
            if elapsed is not None:
                trial_total += elapsed
                trial_count += 1
        cost_est = estimate_cost(input_total, cache_total, output_total)
        arm_summary = {
            "trials": completed,
            "errored": errored,
            "reward_mean": sum(rewards) / completed if completed else 0.0,
            "passed": sum(1 for r in rewards if r >= 1.0),
            "exceptions": dict(exceptions),
            "input_tokens": input_total,
            "uncached_input_tokens": max(0, input_total - cache_total),
            "cache_read_tokens": cache_total,
            "output_tokens": output_total,
            "total_tokens": input_total + output_total,
            "avg_total_tokens": (input_total + output_total) / completed if completed else 0.0,
            "cache_hit_rate": (cache_total / input_total) if input_total else 0.0,
            "cost_usd_estimate": cost_est,
            "avg_cost_usd_estimate": (cost_est / completed) if cost_est is not None and completed else None,
            "avg_agent_wall_sec": (wall_total / wall_count) if wall_count else None,
            "avg_total_wall_sec": (trial_total / trial_count) if trial_count else None,
            "total_agent_wall_sec": wall_total,
            "by_task_reward": {
                task: sum(vals) / len(vals)
                for task, vals in sorted(task_matrix[arm].items())
            },
            "by_task_trials": {
                task: len(vals) for task, vals in sorted(task_matrix[arm].items())
            },
        }
        arms[arm] = arm_summary

    ranked = sorted(
        arms.items(),
        key=lambda item: (
            -item[1]["reward_mean"],
            item[1]["cost_usd_estimate"] if item[1]["cost_usd_estimate"] is not None else float("inf"),
            item[1]["total_tokens"],
        ),
    )
    return {"job_dir": str(job_dir), "trials": len(trials), "arms": arms, "ranking": [name for name, _ in ranked]}


def write_summary(summary: dict, out_dir: Path) -> None:
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "ranking-summary.json").write_text(
        json.dumps(summary, indent=2, ensure_ascii=False) + "\n", encoding="utf-8"
    )
    lines = [
        "# Terminal-Bench 六臂排名",
        "",
        "模型与 provider 由运行环境注入，不写入仓库。",
        "",
        "| 排名 | 臂 | 平均 reward | 通过 | 错误 | 总 token | 未缓存输入 | 缓存读 | 输出 | 缓存命中 | 估算费用 USD | 平均 agent 秒 | 平均总秒 |",
        "| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |",
    ]
    for index, arm in enumerate(summary["ranking"], start=1):
        a = summary["arms"][arm]
        cost_text = (
            f"{a['cost_usd_estimate']:.6f}"
            if a["cost_usd_estimate"] is not None
            else "n/a"
        )
        lines.append(
            f"| {index} | {arm} | {a['reward_mean']:.4f} | {a['passed']}/{a['trials']} | "
            f"{a['errored']} | {a['total_tokens']:,} | {a['uncached_input_tokens']:,} | "
            f"{a['cache_read_tokens']:,} | {a['output_tokens']:,} | {a['cache_hit_rate']*100:.1f}% | "
            f"{cost_text} | "
            f"{(a['avg_agent_wall_sec'] or 0):.1f} | {(a['avg_total_wall_sec'] or 0):.1f} |"
        )
    lines.append("")
    exceptions = [
        (arm, a["exceptions"]) for arm, a in summary["arms"].items() if a["exceptions"]
    ]
    if exceptions:
        lines.append("## 异常")
        for arm, counts in exceptions:
            lines.append(f"- {arm}: {counts}")
    (out_dir / "ranking-summary.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dataset", default="terminal-bench/terminal-bench-2-1")
    parser.add_argument("--include", action="append", default=[], help="任务名，可重复")
    parser.add_argument("--exclude", action="append", default=[], help="排除任务名，可重复")
    parser.add_argument("--arms", default=",".join(DEFAULT_ARMS))
    parser.add_argument("--n-samples", "-k", type=int, default=1)
    parser.add_argument("--concurrency", "-n", type=int, default=4)
    parser.add_argument("--effort", default=os.environ.get("BENCH_THINKING", "high"))
    parser.add_argument("--quiet", action="store_true", help="减少 Harbor 进度输出")
    parser.add_argument("--output", type=Path, default=None)
    parser.add_argument("--job-name", default=None)
    parser.add_argument("--agent-dir", type=Path, default=Path(
        os.environ.get("BENCH_AGENT_DIR")
        or os.environ.get("PI_CODING_AGENT_DIR")
        or str(DEFAULT_AGENT_DIR)
    ))
    parser.add_argument("--runtime-dir", type=Path, default=Path(
        os.environ.get("BENCH_TB_RUNTIME", str(DEFAULT_RUNTIME_DIR))
    ))
    parser.add_argument("--rebuild-cli", action="store_true")
    parser.add_argument("--skip-prepare", action="store_true")
    parser.add_argument("--skip-images", action="store_true")
    parser.add_argument("--image-workers", type=int, default=3)
    parser.add_argument("--prepare-only", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--summarize-only", type=Path, default=None)
    parser.add_argument("--archive-summary", type=Path, default=None)
    return parser


def main(argv: list[str] | None = None) -> int:
    args = _build_parser().parse_args(argv)
    env = dict(os.environ)
    provider_name = env.get("BENCH_PROVIDER") or env.get("PI_PROVIDER")
    model_id = env.get("BENCH_MODEL") or env.get("PI_MODEL")

    if args.summarize_only:
        job_dir = args.summarize_only.resolve()
        summary = summarize_job(job_dir, None)
        write_summary(summary, job_dir)
        if args.archive_summary:
            write_summary(summary, args.archive_summary)
        print((job_dir / "ranking-summary.md").read_text(encoding="utf-8"))
        return 0

    if not provider_name or not model_id:
        raise SystemExit("请设置 BENCH_PROVIDER 和 BENCH_MODEL（或 PI_PROVIDER 和 PI_MODEL）")
    provider, model = _load_model_config(provider_name, model_id, args.agent_dir)
    base_url = provider.get("baseUrl")
    api_key = _resolve_key(provider.get("apiKey"), env)
    api_format = API_FORMATS.get(provider.get("api", ""))
    if not isinstance(base_url, str) or not base_url:
        raise SystemExit(f"provider {provider_name!r} 缺少 baseUrl")
    if not api_key:
        raise SystemExit(f"provider {provider_name!r} 无法解析 apiKey")
    if api_format is None:
        raise SystemExit(f"不支持的 api 协议：{provider.get('api')!r}")
    cost = model.get("cost") if isinstance(model.get("cost"), dict) else None

    if not args.skip_prepare:
        _ensure_runtime(args.runtime_dir, args.rebuild_cli)
    if args.prepare_only:
        return 0
    runtime = args.runtime_dir.expanduser().resolve()
    if not _runtime_node(runtime).is_file() or not (runtime / "dsh" / "lib" / "bin.js").is_file():
        raise SystemExit(f"runtime 缓存不完整：{runtime}")

    arms = [a.strip() for a in args.arms.split(",") if a.strip()]
    unknown = [a for a in arms if a not in ARM_DEFS]
    if unknown:
        raise SystemExit(f"未知臂：{unknown}")

    if not args.skip_images:
        image_tasks = list(args.include) if args.include else list(_task_image_map())
        if args.exclude:
            image_tasks = [t for t in image_tasks if t not in set(args.exclude)]
        _ensure_images(image_tasks, args.image_workers)

    context_window = model.get("contextWindow")
    max_tokens = model.get("maxTokens")
    agents_cfg: list[dict] = []
    for arm in arms:
        definition = ARM_DEFS[arm]
        kwargs: dict[str, object] = {}
        if args.effort:
            kwargs["reasoning_effort"] = args.effort
        if isinstance(context_window, int) and context_window > 0:
            kwargs["context_window"] = context_window
        if isinstance(max_tokens, int) and max_tokens > 0:
            kwargs[definition["option_key"]] = max_tokens
        if definition["binary"]:
            kwargs["binary_path"] = str(runtime / "bin" / definition["binary"])
        agent: dict[str, object] = {
            "name": definition["import_path"],
            "model_name": f"openai/{model_id}",
            "base_url": base_url,
            "model_api_key_name": "OPENAI_API_KEY",
            "model_api_format": api_format,
            "kwargs": kwargs,
        }
        agents_cfg.append(agent)

    stamp = time.strftime("%Y%m%d-%H%M%S")
    job_name = args.job_name or f"tb-ranking-{stamp}"
    out_root = args.output.expanduser().resolve() if args.output else DEFAULT_JOBS_DIR
    out_root.mkdir(parents=True, exist_ok=True)
    job_dir = out_root / job_name

    dataset_cfg: dict[str, object] = {"name": args.dataset}
    if args.include:
        dataset_cfg["task_names"] = args.include
    if args.exclude:
        dataset_cfg["exclude_task_names"] = args.exclude
    config: dict[str, object] = {
        "schema_version": 2,
        "job_name": job_name,
        "jobs_dir": str(out_root),
        "n_samples": args.n_samples,
        "n_concurrent_trials": args.concurrency,
        "quiet": args.quiet,
        "environment": {
            "type": "docker",
            "mounts": [
                {
                    "type": "bind",
                    "source": str(runtime),
                    "target": RUNTIME_TARGET,
                    "read_only": True,
                },
                *[
                    {
                        "type": "bind",
                        "source": str(_uv_bin_dir(runtime.resolve()) / name),
                        "target": f"/root/.local/bin/{name}",
                        "read_only": True,
                    }
                    for name in ("env", "uv", "uvx")
                ],
            ],
        },
        "agents": agents_cfg,
        "datasets": [dataset_cfg],
    }
    config_path = out_root / f"{job_name}.json"
    config_path.write_text(json.dumps(config, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Job 配置：{config_path}", flush=True)
    if args.dry_run:
        print(config_path.read_text(encoding="utf-8"))
        return 0

    harbor = _resolve_harbor()
    run_env = dict(env)
    run_env["PYTHONPATH"] = os.pathsep.join(
        [str(Path(__file__).resolve().parent), env.get("PYTHONPATH", "")]
    ).rstrip(os.pathsep)
    run_env["OPENAI_API_KEY"] = api_key
    run_env["BENCH_DSH_FLASH_PRESETS_DIR"] = str(runtime / "dsh-flash-presets")
    started = time.time()
    print(
        f"开始 Harbor 排名：{len(arms)} 臂 × {args.n_samples} 遍，并发 {args.concurrency}，"
        f"任务过滤={args.include or '全部'}",
        flush=True,
    )
    process = subprocess.run([harbor, "run", "-c", str(config_path), "-y"], env=run_env)
    print(f"Harbor 退出码 {process.returncode}，耗时 {time.time() - started:.1f}s", flush=True)
    # Harbor writes the job under out_root/job_name; tolerate timestamp suffix layouts.
    candidates = [job_dir] + sorted(
        p for p in out_root.iterdir() if p.is_dir() and p.name >= job_name
    )
    actual_job = next((p for p in candidates if (p / "result.json").is_file()), job_dir)
    summary = summarize_job(actual_job, cost)
    summary["elapsed_sec"] = round(time.time() - started, 1)
    write_summary(summary, actual_job)
    if args.archive_summary:
        write_summary(summary, args.archive_summary)
    print((actual_job / "ranking-summary.md").read_text(encoding="utf-8"))
    print(f"结果目录：{actual_job}", flush=True)
    return 0 if process.returncode == 0 else process.returncode


if __name__ == "__main__":
    sys.exit(main())

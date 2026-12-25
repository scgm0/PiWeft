# Terminal-Bench 接入

用 Harbor 在任务容器里运行 PiWeft CLI，判分交给 Terminal-Bench 官方任务脚本。仓库里不保存模型名、provider 或凭据。

## 分工

- 外部主证据：Harbor + Terminal-Bench 2.1 任务，固定任务集、官方判分器、记录 reward 与 token。
- 内部单元/集成测试：`tests/PiWeft.*`，验证 PiWeft 自身行为，不拿来当能力排名。
- 内部冒烟/回归：`tools/agent-bench/` 的 14 道自建题，只查 CLI 工具面、思考级别、缓存、刷新等固定链路，不引用百分比外包。

## 前置

- Harbor 0.30.0（`uv tool install harbor`），Docker 与 `docker compose` 插件可用。
- 任务数据集缓存：`harbor datasets download terminal-bench/terminal-bench-2-1 --cache`。
- Docker daemon 无法直连镜像仓库时，先用 `crane pull --platform linux/amd64 <image> /tmp/image.tar` 再 `docker load -i /tmp/image.tar` 预装任务镜像。
- 宿主机 `models.json` 里有 `BENCH_PROVIDER` 对应的 provider 与 `BENCH_MODEL` 对应的模型条目。脚本只把解析出的 API key 放进子进程环境，不写仓库，也不放到命令行。

## 运行

```sh
BENCH_PROVIDER=<provider> BENCH_MODEL=<model> \
python3 tools/terminal-bench/run.py --task terminal-bench/fix-git --attempts 1
```

- `BENCH_PROVIDER` / `BENCH_MODEL` 未设置时回退到 `PI_PROVIDER` / `PI_MODEL`。
- 默认先发布 Linux x64 自包含单文件 CLI 到 `~/.cache/piweft-terminal-bench/bin/pi`，再调用 Harbor。`--rebuild` 强制重发，`--binary <path>` 使用现有二进制，`--aot` 改发 NativeAOT 单文件。
- 任务镜像的 glibc 版本决定二进制能否运行。本机 CachyOS glibc 2.44 的 NativeAOT 产物在 Debian 12（glibc 2.36）镜像中报 `version 'GLIBC_2.44' not found`；默认自包含单文件加 `InvariantGlobalization=true`，实测可在 Debian 12 镜像运行，不依赖 ICU。
- `--attempts` 传给 Harbor 的 `-k`；`--output` 是 Harbor 结果目录；`--effort` 默认取 `BENCH_THINKING` 或 `high`；其他 Harbor 参数写在 `--` 后或重复 `--harbor-arg`。
- 可用环境变量：`BENCH_PIWEFT_BIN`、`BENCH_AGENT_DIR`、`BENCH_TB_OUT`、`BENCH_THINKING`、`HARBOR_BIN`。

## 适配器

`piweft_agent.py:PiWeft` 继承 Harbor 的 `Pi` agent：

- `install` 把本地二进制上传到容器 `/usr/local/bin/piweft` 并设 755；`setup` 校验版本。
- `run` 用 Harbor 模型连接生成隔离的 `/tmp/harbor-piweft-agent/models.json`（apiKey 用 `$OPENAI_API_KEY` 引用），把题面经 stdin 管道传给 `piweft --print --mode json --offline --provider harbor-endpoint --model <model>`，避免题面出现在进程参数。
- 会话写到 `/logs/agent/pi/sessions/`，日志写 `/logs/agent/pi.txt`；`populate_context_post_run` 复用 Harbor Pi 的 session 转换与 usage 统计，生成 `trajectory.json` 并写入输入、缓存读、输出 token。
- 当前能力：自定义 base URL、思考级别、ATIF 轨迹；未实现 MCP、技能、会话恢复。

## 验证

先确认判分链路本身正常：

```sh
harbor run -d terminal-bench/terminal-bench-2-1 -i terminal-bench/fix-git \
  -a oracle --yes -n 1 -o /tmp/harbor-oracle-test
```

oracle 结果应为 reward 1.0。再用 `tools/terminal-bench/run.py` 跑同一任务；结果在 `<output>/<timestamp>/result.json`，单题结果在 `fix-git__*/result.json`，轨迹在 `fix-git__*/agent/trajectory.json`。首次冒烟记录见 `results/fix-git-smoke.md`。

## 局限

- 单题单遍冒烟只验证 Harbor 适配、容器运行、轨迹转换和官方判分器能通，不是 Terminal-Bench 排名。
- 适配器未传模型价表，Harbor 的 `cost_usd` 为空；输入/缓存/输出 token 正常统计。
- 某些任务镜像可能缺少 `libstdc++`、使用 musl 或架构不同；当前只验证 x64 Debian 12 镜像。
- 容器网络由 Harbor/Docker 决定；模型端点需容器可达。

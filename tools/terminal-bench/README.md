# Terminal-Bench 接入

用 Harbor 在任务容器里运行 PiWeft、Pi、DeepSeek Harness 及各自 codemode / flash-presets 组合，判分交给 Terminal-Bench 官方任务脚本。仓库里不保存模型名、provider 或凭据。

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

## 六臂排名

`run_ranking.py` 在一个 Harbor job 中同时跑六个臂，按同一任务集对比 reward、token、估算费用和耗时。

```sh
BENCH_PROVIDER=<provider> BENCH_MODEL=<model> \
python3 tools/terminal-bench/run_ranking.py --n-samples 1 --concurrency 4 --quiet
```

- 六个臂：`piweft`（`piweft_agent:PiWeft`）、`piweft-codemode`（`--tools +codemode`）、`pi`（`pi_agent:Pi`）、`pi-codemode`、`dsh`（`dsh_agent:Dsh`）、`dsh-flash-presets`（加载 dsh-flash-presets，叠加 lean v3.5 persona 规则）。
- 第一次运行会准备 `~/.cache/piweft-terminal-bench/runtime`：便携 PiWeft、宿主 pi 二进制、官方 Node v26.15.0、pnpm 12.29.0、宿主 dsh 包和 dsh-flash-presets（可用 `BENCH_DSH_FLASH_PRESETS_DIR` 指定）。运行时只读挂载到容器 `/opt/piweft-runtime`，避免每个新容器重新安装 Node/dsh。
- 缺少任务镜像时，默认用 `crane pull` + `docker load` 预加载全部任务镜像；`--skip-images` 跳过。`--include` 可限定任务，`--arms` 可限定臂，`--skip-prepare` 跳过缓存准备，`--dry-run` 只写配置。
- Harbor job 目录默认在 `~/.cache/piweft-terminal-bench/jobs/<job-name>`；job 结束后生成 `ranking-summary.md` 与 `ranking-summary.json`，含每臂 reward、通过数、错误、token、缓存命中、按宿主模型价表估算的费用、耗时和逐题 reward。`--archive-summary <目录>` 可把脱敏汇总另存到仓库外或 `results/`。
- 费用估算用 `models.json` 的 input/output/cacheRead 单价乘 token，不是账单。

### 15 题子集试跑

`results/terminal-bench-subset-15/` 保存 2026-12-26 的单遍试跑汇总。范围：六臂 × 15 题 = 90 次运行；其中 6 题复用中断的全量试跑中已完成的同配置结果，9 题在新 job 中补跑。完整 89 题单机约需 9–10 小时，因此停掉全量 job；这张表只代表该子集单遍结果，不是 Terminal-Bench 2.1 全量官方排名。

子集：`constraints-scheduling`、`crack-7z-hash`、`custom-memory-heap-crash`、`dna-assembly`、`extract-elf`、`fix-git`、`kv-store-grpc`、`log-summary-date-ranges`、`openssl-selfsigned-cert`、`overfull-hbox`、`polyglot-c-py`、`prove-plus-comm`、`pypi-server`、`raman-fitting`、`write-compressor`。

| 排名 | 臂 | 平均 reward | 通过 | 错误 | 总 token | 未缓存输入 | 缓存读 | 输出 | 缓存命中 | 估算费用 USD | 平均 agent 秒 | 平均总秒 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| 1 | piweft | 0.8667 | 13/15 | 0 | 3,282,295 | 157,222 | 2,945,024 | 180,049 | 94.9% | 0.075842 | 130.0 | 201.9 |
| 2 | pi-codemode | 0.7333 | 11/15 | 1 | 3,156,800 | 159,320 | 2,798,208 | 199,272 | 94.6% | 0.082002 | 141.0 | 207.6 |
| 3 | dsh-flash-presets | 0.7333 | 11/15 | 0 | 7,886,840 | 160,792 | 7,441,792 | 284,256 | 97.9% | 0.117179 | 198.9 | 265.4 |
| 4 | dsh | 0.7333 | 11/15 | 1 | 8,984,759 | 237,388 | 8,388,096 | 359,275 | 97.2% | 0.149222 | 230.3 | 303.4 |
| 5 | pi | 0.6667 | 10/15 | 1 | 6,411,561 | 176,293 | 5,980,672 | 254,596 | 97.1% | 0.106458 | 196.5 | 258.7 |
| 6 | piweft-codemode | 0.6000 | 9/15 | 0 | 5,388,527 | 197,071 | 4,958,848 | 232,608 | 96.2% | 0.099361 | 158.9 | 226.7 |

错误均为 `raman-fitting` 上的 `AgentTimeoutError`（dsh、pi、pi-codemode 各 1 次，按 reward 0 计入）；逐题 reward 见归档 JSON。

## 适配器

- `piweft_agent.py` 提供 `PiWeft`、`PiWeftCodemode`；`pi_agent.py` 提供 `Pi`、`PiCodemode`；`dsh_agent.py` 提供 `Dsh`、`DshFlashPresets`。
- 有 `/opt/piweft-runtime/bin` 时优先复用挂载二进制，没有时回退上传本地二进制（DSH 回退 Harbor 内置安装；flash 臂要求运行时缓存）。

`piweft_agent.py:PiWeft` 继承 Harbor 的 `Pi` agent：

- `install` 优先使用 `/opt/piweft-runtime/bin/<name>`，否则把本地二进制上传到 `/usr/local/bin/piweft` 并设 755；`setup` 校验版本。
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

- 默认单遍运行用于快速排名验证；单题单遍冒烟只验证 Harbor 适配、容器运行、轨迹转换和官方判分器能通，不是 Terminal-Bench 排名。
- 六臂使用统一的 `--effort high`、上下文窗口和最大输出 token；不启用 MCP、技能或会话恢复。
- 适配器未传模型价表，Harbor 的 `cost_usd` 为空；输入/缓存/输出 token 正常统计。
- 某些任务镜像可能缺少 `libstdc++`、使用 musl 或架构不同；当前只验证 x64 Debian 12 镜像。
- 容器网络由 Harbor/Docker 决定；模型端点需容器可达。

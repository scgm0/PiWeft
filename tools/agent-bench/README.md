# 内部任务冒烟基准

内部冒烟/回归：每题独立工作区，自动判分，按臂统计正确率、token、费用、步数和墙钟。它是第二类内部测试，和 `tests/PiWeft.*` 一起保留；外部主评测见 `tools/terminal-bench/`，本目录不能作为对外能力排名。模型只从环境变量读取，仓库里不保存 provider、模型名或凭据。

## 运行

```sh
BENCH_PROVIDER=<provider> BENCH_MODEL=<model> \
python3 tools/agent-bench/run_bench.py --label pilot --jobs 3 --repeat 3
```

- `BENCH_PROVIDER` / `BENCH_MODEL` 未设置时回退到当前 `PI_PROVIDER` / `PI_MODEL`。
- 默认臂：`pi`（`/usr/bin/pi`）、`piweft`（`src/PiWeft.Cli/bin/Debug/net11.0/pi`）、`piweft-codemode`（`--tools +codemode`）、`dsh`（`dsh --profile headless --json`）、`dsh-flash-presets`（同上，加载 dsh-flash-presets 组合包）。可用 `--arms`、`--cases` 选取；二进制路径可用 `BENCH_PI_BIN`、`BENCH_PIWEFT_BIN`、`BENCH_DSH_BIN` 覆盖。
- 隔离配置目录默认在 `/tmp/piweft-agent-bench/agentdir`，首次运行从 `~/.pi/agent` 复制 `models.json`、`auth.json`、模型目录缓存等（目录 700、文件 600）。会话、工作副本、事件流都在 `--work-dir`（默认 `/tmp/piweft-agent-bench`），不进仓库。
- pi / PiWeft 臂用 `-p --mode json`，统一关闭技能发现、扩展、提示模板与项目上下文文件，并清掉继承的 `PI_*` 会话环境，避免当前会话污染。
- DSH 臂需要本机 `dsh` 与本地 `dsh-flash-presets` 仓库；默认目录 `/tmp/dsh-flash-presets`，可用 `BENCH_DSH_FLASH_PRESETS_DIR` 指定。当前验证环境：`dsh` 0.3.0-rc.4、`dsh-flash-presets` 0.4.3。首次运行用隔离的临时 `DSH_HOME` 初始化 `headless` profile，`dsh-flash-presets` 臂再执行 `dsh plugin --profile headless add file:<目录>`；不会改动 `~/.dsh`。
- DSH 的模型路由在运行时从隔离 agentdir 的 `models.json` 生成到临时 overlay：provider 地址、协议、模型参数和单价来自该文件；API 凭据从 `BENCH_DSH_API_KEY` 或 `models.json` 的 provider 配置读取，只通过子进程环境变量传给 DSH，不写进仓库和 overlay。
- DSH 两个臂都传 `--patch` 临时 overlay，禁用 `session-title-llm`（标题生成会额外调用一次模型且不进入 `step_end` 用量），并用 `DSH_PERMISSION_MODE=danger-full-access` 避免交互审批。
- `dsh-flash-presets` 臂把组合包安装进隔离 headless profile，运行时 `flash-presets` 行生效（glob/grep 并发、提示缓存稳定、别名等）；DSH headless 不激活 preset 卡片，所以用上游 `scripts/ab-overlay.mjs` 注入 lean v3.5 的 persona 规则文本。预设作用域内的压缩阈值、计划模式和前缀等其他行在 headless 下不生效，见「局限」。
- 不调用模型的题目自检：`python3 tools/agent-bench/selftest.py`。初始工作区应判失败，叠加参考解后应通过。

## 口径

- **正确**：`grade.py` 在题目目录内、以 `python3 -I` 运行，退出码 0 为通过。判分脚本与隐藏断言不在模型工作区里。
- **token**：累加事件流中带 usage 的助手消息。未缓存输入 = `usage.input`，缓存读 = `usage.cacheRead`，缓存写 = `usage.cacheWrite`，输出 = `usage.output`；总 token = 未缓存输入 + 缓存读 + 缓存写 + 输出；缓存命中率 = 缓存读 /（未缓存输入 + 缓存读 + 缓存写）。
- **费用**：pi / PiWeft 臂累加 `usage.cost.total`，DSH 臂用同一份 `models.json` 里该模型的 `cost` 单价乘用量，单位 USD。
- **步数**：pi / PiWeft 为带 usage 的助手消息条数，DSH 为带 usage 的 `status` `step_end` 事件数；**工具调用**：pi / PiWeft 为助手消息 `content` 里 `toolCall` 块的条数，DSH 为 `tool_call` 事件数（另存 `tool_executions`）。
- **DSH 字段映射**：`step_end` 的 `usage.inputTokens` 记未缓存输入，`cacheReadTokens` 记缓存读，`outputTokens` 记输出；DSH 不提供 reasoning token 与 `usage.cost`。DSH 的模型/提供方一致性从持久化 session 的 `request/context` 读取，与运行时生成的 `bench` 路由和模型比对。`dsh-flash-presets` 启动日志会混在 stdout JSON 前，解析时忽略非 JSON 行。
- **墙钟**：子进程启动到退出的时间（含启动和工具执行，不扣除），秒；超时由题目 `meta.json` 的 `timeout_s` 控制，超时记失败。

## 题目

| 题目 | 类别 | 判分方式 |
| --- | --- | --- |
| `01-slugify` | 实现 | 导入 `slugify`，13 组输入断言 |
| `02-fix-inventory` | 修复 | 导入 `apply_transactions`，归一化/错误顺序/不改入参 |
| `03-csv-report` | 数据/CLI | 检查 `report.json`，重跑 `report.py`（主数据 + 隐藏数据） |
| `04-log-triage` | 检索 | 从日志、配置、runbook 查四个字段写 `answer.json` |
| `05-calc-edge` | 修复 | `Decimal`、`ROUND_HALF_UP`、除零、非法输入的边界断言 |
| `06-shapes-refactor` | 重构 | 新模块 `geometry.py`、调用关系、CLI 输出与退出码 |
| `07-top-k` | 算法/性能 | 正确性断言 + 20 万元素子进程限时 4 秒 |
| `08-contacts-csv` | 数据/指令 | CSV 内容、脚本重跑（主数据 + 隐藏数据） |
| `09-kvstore-expiry` | 修复 | TTL 边界、过期删除、版本、键与 TTL 校验、持久化 |
| `10-expr-eval` | 算法/解析 | 优先级、一元符号、向零截断除法、变量、非法输入、禁用 eval/exec |
| `11-repo-audit` | 检索/长文 | 66 文件合成仓库跨文件汇总，四个字段写 `audit.json` |
| `12-pricing-engine` | 多文件实现 | `pricing` 包计价规则、`ROUND_HALF_UP`、异常与 CLI |
| `13-log-audit` | 数据/长上下文 | 1.1 MB 多文件 JSONL 日志去重/轮询/审计，脚本重跑主数据 + 隐藏数据 |
| `14-semver-resolve` | 算法/解析 | 严格 SemVer、约束匹配、依赖闭包解析与 CLI |

每道题包含 `meta.json`、`prompt.md`、`workspace/`、`grade.py` 与 `solution/`。`solution/` 只用于 `selftest.py`，不会进入模型工作区。

## 结果文件

`run_bench.py` 在 `--work-dir/runs/<label>/` 写 `summary.md`、`summary.json`、`runs.jsonl` 和每次运行的 `result.json`、`events.jsonl`、工作区副本。汇总文件不包含 provider 与模型名，可以拷到 `tools/agent-bench/results/` 归档；事件流留在本机临时目录，不要提交。

`results/pilot3/` 是 11 题 × 3 臂 × 3 遍的小样本试点汇总；`results/pilot4/` 是 CLI 默认工具面（4 个）与默认思考级别对齐 pi 后的复测；`results/pilot5/` 是加入 12–14 题后 14 题 × 3 臂 × 3 遍的复测；`results/pilot6/` 加入 `dsh` 与 `dsh-flash-presets` 两臂后的 5 臂复测。

## 新增题目

在 `cases/<id>/` 下放 `meta.json`（`title`、`category`、`timeout_s`）、`prompt.md`、`workspace/` 初始文件、`grade.py` 和 `solution/` 参考解。`grade.py` 接收工作区路径为第一个参数，向 stdout 打一行 `{"passed": true|false, "detail": "..."}`，并以退出码 0/1 表示结果。加完跑一遍 `selftest.py` 确认初始失败、参考解通过。

## 局限

- 题目是自建合成题，共 14 题，以中小任务为主，天花板效应仍明显；pilot6 五臂都 42/42，不能和 Terminal-Bench、DSH-Bench 等公开榜单跨表比较。
- 只测 CLI 非交互模式；pi / PiWeft 臂关闭技能、扩展、上下文文件与 MCP，DSH 臂用 headless profile 默认工具面（含 skill、web、job、subagent 等）。日常桌面环境的默认配置不同。
- DSH 两个臂只跑 headless：它不激活 preset 卡片，`dsh-flash-presets` 臂只额外得到运行时 `flash-presets` 行和 lean v3.5 persona 规则文本，预设作用域内的压缩阈值、计划模式、工具面等仍按 headless 默认执行。DSH 臂关闭了标题生成调用，用 `danger-full-access`，并按 DSH 支持的兼容字段生成模型路由。
- 费用按模型价表估算，不代表账单；缓存读价在不同供应商上可能不同。
- 每遍都是新会话，但各臂按题轮转顺序执行，同一题的不同遍之间可能受服务端缓存和负载波动影响。

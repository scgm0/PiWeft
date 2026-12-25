# fix-git 冒烟

- 日期：2026-12-25
- 数据集/任务：`terminal-bench/terminal-bench-2-1` / `terminal-bench/fix-git`
- Harbor：0.30.0；PiWeft CLI：1.10.0
- 运行方式：`python3 tools/terminal-bench/run.py --task terminal-bench/fix-git --attempts 1`（自动发布自包含单文件 CLI）
- 判分：1/1 通过，reward 1.0，官方 verifier 两项测试全过
- 用量：输入 token 24163（含缓存读 19968），输出 token 1361；轨迹 7 步；`cost_usd` 为空
- 耗时：agent 执行约 17 秒，Harbor job 总耗时约 39 秒
- oracle 基线：同一任务同一镜像 reward 1.0
- 说明：单题单遍冒烟，不构成能力结论。宿主机 NativeAOT 产物依赖 GLIBC_2.44，在 Debian 12 镜像（glibc 2.36）不可运行；本次用自包含单文件、`InvariantGlobalization=true` 的便携发布。完整 Harbor 输出目录留在 `/tmp/piweft-tb-run3/`，不入库。

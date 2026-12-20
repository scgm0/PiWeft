实现当前目录的 `analyze.py`，读取日志目录下所有 `*.log` 文件（JSON Lines）并生成审计汇总。再对当前目录的 `logs/` 运行它生成 `summary.json`。只修改当前目录内的文件。

CLI：`python3 analyze.py <log_dir> <output.json>`。`log_dir` 是目录，只扫描目录直属、后缀为 `.log` 的文件（不递归），按文件名升序、文件内按行顺序读取；空行忽略；缺少参数或目录不存在时 stderr 报错并以退出码 2 结束。

记录规则：
1. 每行应是一个 JSON 对象，字段：`ts`（带时区的 ISO-8601 时间，`Z` 或 `±HH:MM`；无时区无效）、`request_id`（非空字符串）、`tenant`（非空字符串）、`status`（整数，`bool` 不算）、`latency_ms`（非负整数）、`attempt`（可选，正整数，缺省 1）、`error_code`（可选，字符串或缺失）。任何无法解析的 JSON、非对象、缺少/类型非法/空 `request_id` 或 `tenant`、非法时间/状态/延迟/`attempt`/`error_code` 的行都计入 `skipped_lines` 并跳过。
2. 去重：同一 `(tenant, request_id)` 只保留一条最终记录：`attempt` 最大的；`attempt` 相同取 UTC 时间更晚的；仍相同保留先扫描到的。`request_id` 和 `tenant` 先 `strip()` 再作为键和输出。
3. 基于去重后的最终记录统计（时间都按 UTC 实际时刻比较）：
   - `total_requests`：最终记录数。
   - `failed_requests`：`status >= 400` 的记录数（被后续 `attempt` 覆盖的记录不算）。
   - `retried_requests`：最终记录里 `attempt > 1` 的数量。
   - `skipped_lines`：被跳过的行数（空行不算）。
   - `top_failure_tenant`：最终失败记录数最多的 tenant；若并列取字典序最小；返回 `{"tenant": str, "failed": int}`；没有失败时为 `null`。
   - `error_breakdown`：最终失败记录的 `error_code` 计数；`error_code` 缺失、非字符串或空白归入 `"UNKNOWN"`。
   - `slowest_success`：`200 <= status < 400` 的最终记录中 `latency_ms` 最大的一条；并列取 UTC 时间最早的，再并列取 tenant、request_id 字典序最小。返回 `{"tenant", "request_id", "latency_ms"}`；没有成功记录时为 `null`。
   - `first_failure_utc`：最终失败记录中最早的 UTC 时刻，格式 `YYYY-MM-DDTHH:MM:SSZ`（秒，不保留小数）；没有失败时为 `null`。
4. 输出 JSON 对象包含上述 8 个字段。`summary.json` 必须存在于当前目录并与对 `logs/` 运行脚本的结果一致。脚本不得依赖当前工作目录（能接受任意 `log_dir` 和输出路径），只能用标准库。

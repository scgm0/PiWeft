工作区里有 `service.log`、`config.ini` 和 `runbook.md`。查阅这些文件，把答案写到 `answer.json`。只修改当前目录内的文件。

`answer.json` 必须是一个 JSON 对象，包含且只包含以下四个键：
- `first_error_time`：`service.log` 中首次出现同时含 `ERROR` 与 `payment-worker` 的日志行，取该行开头的时间戳，原样复制。
- `request_id`：首次错误行里 `request_id=` 后面的值。
- `retry_attempts`：`config.ini` 中 `[payment-worker]` 段的 `retry_attempts`，写整数，不是字符串。
- `runbook_action`：`runbook.md` 中 `stale-lock` 小节给出的命令原文，不含反引号。

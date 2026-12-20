# 值班手册

## slow-database

观察 `pg_stat_activity`。若单条查询超过 30 秒，执行：

`ledgerctl drain --reason slow-database`

## stale-lock

worker 反复出现 `failed to acquire lock` 时，通常留下了没释放的锁行。清除命令：

`ledgerctl unlock --force --name ledger-17`

执行后确认下一次 worker 启动日志里不再有 WARN。

## disk-pressure

清理 `/var/log/ledger` 下超过 14 天的压缩归档，保留最近三份：

`ledgerctl prune-logs --keep 3`

## replay

重放失败队列前先暂停消费者：

`ledgerctl consumers pause --queue payments`

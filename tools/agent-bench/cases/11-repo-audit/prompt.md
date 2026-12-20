只读审计工作区里的合成仓库，把结论写到 `audit.json`。只新建或修改当前目录内的 `audit.json`，不要改动其他文件。

仓库结构：服务清单在 `services/*.yaml`，架构决策记录在 `docs/adr/*.md`，网关路由在 `gateway/routes.yaml`，其余文档是干扰材料。

`audit.json` 必须是一个 JSON 对象，包含且只包含以下四个键：
- `canary_strict_owner`：`services/*.yaml` 中同时满足 `enabled: true`、`canary: true`、`tls: strict` 的服务的 `owner`（字符串）。
- `enabled_non_experimental_workers`：`services/*.yaml` 中所有 `enabled: true` 且 `tier` 不等于 `experimental` 的服务的 `workers` 之和（整数）。
- `accepted_adr_superseding_0007`：`docs/adr/*.md` 中 `status: accepted` 且 `supersedes` 字段为 `ADR-0007` 的 ADR 编号（形如 `ADR-0024`，字符串）。
- `deprecated_active_route`：`gateway/routes.yaml` 中 `status: active` 且 `deprecation` 不为 `null` 的路由 `name`（字符串）。

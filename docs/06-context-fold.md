# 上下文折叠（builtin:context-fold）

把会话历史里已经消费掉的区间换成模型自己写的摘要块，原文留在会话文件里，可随时解压回来。移植自 [billion-context](https://github.com/ranxianglei/billion-context) 的压缩内核语义，用 C# 重写为内置扩展。

默认关闭。在 `settings.json` 里显式打开：

```json
{
  "extensions": ["+builtin:context-fold"]
}
```

或者在设置 → 扩展 → Pi 内置扩展里打开 `builtin:context-fold`。开关在下次新建会话或重启后生效。

阈值、保留窗口、块操作等 `contextFold` 配置在设置 → 运行时 → 上下文折叠里修改，写入全局 `settings.json`，新会话生效。

`leanPrompts: true` 启用精简提示词包：系统提示只保留精简版压缩契约、ACP 标签与摘要说明，工具描述压成一行，nudge 复用精简契约并省略完整哲学与分层细则。默认关闭，保持现有完整提示词行为。

压缩提示在哲学与操作规则之间固定一段 `WHEN NOT TO COMPRESS`：任务中途不压当前步骤正在读的内容，讨论中的提案/约束不压，收尾和过小区间不压；精简包保留三行版。

## 模型看到什么

- 用户正文与助手正文前加标签：`<acp tokens="2.1K" type="text">m00175</acp>`。标签只是元数据，提示词要求模型不要回显；工具结果不贴标签，避免输出被当正文。
- 标签在 provider 流结束与会话载入时清掉，持久化助手消息也清理；工具调用参数和工具结果原文保留。
- 被折叠的区间从请求里消失，在最早覆盖位置留下一条 `[Compressed conversation section]` 摘要。
- 开场用户消息永远可见；最近 3 条消息与最近 5000 token 原文保留。
- `compress` 调用本身保留最新 3 次，让模型看得到自己刚折了什么。
- 会话统计弹层多一行「摘要块」：resident/总块数，有 retired 时附停用数量，以及上一次请求的原文→折叠后 token 比。详情页按块列出 id、层级、主题、状态、消息数、原文→摘要 token、起止引用与摘要预览；active 块右侧有解压按钮，直接把原文恢复到请求视图，超过 100 块时明确提示还有多少块未列出。
- 解压后重新压同一段会原地更新原块（块 id 不变），引用不会因为一次来回失效。

## 工具

| 工具 | 作用 |
| --- | --- |
| `compress` | `content` 是一整段字符串，每个块一行 `m00150–m00220 主题` 头，后面跟摘要。一次调用可以带多个区间。 |
| `decompress` | 按 `blockId` 恢复：默认恢复一层（tier-2 还原成 tier-1 摘要），`full:true` 恢复原文，`toFile` 写到文件。`blockId` 也可以传被折叠消息的引用（如 `m00123`），自动找到所属块。 |
| `search_context` | 在摘要块与被折叠的原文里按关键词检索；命中片段取自实际消息文本并围绕第一个命中词，消息行带归属块，按用户 1.5 / 助手 1.0 / 工具 0.6 加权。排序用 BM25 词频/IDF/长度归一，混合字符 bigram fuzzy 与整词优先的子串回退；拉丁词干扩展，CJK 按二元组分词（`compressing`、近似拼写都能找到 `compression`）。 |
| `acp_status` | 上下文构成、块账本、可压缩区间；`scope:"uncompressed"` + `view:"messages"` 逐条列引用。CLI 里用 `/acp [compressed|uncompressed|messages]` 看同一份报告。 |

## 块操作

`blockOpsEnabled` 打开后多三个工具，只对仍 active 的块生效：

| 工具 | 作用 |
| --- | --- |
| `acp_retire` | 摘要退出请求视图，覆盖的消息继续折叠；`decompress`、`search_context` 仍可访问。可用 `ids[]` 批量停用。 |
| `acp_restore` | 把 retired 摘要放回视图，覆盖范围不变。可用 `ids[]` 批量恢复。 |
| `acp_rewrite` | 替换摘要，保留上一版与改写时间，块的 token 估计不变；摘要与原文相同按失败返回。可用 `ids[]` 把同一摘要写给多个块。 |

`acp_status` 把块分成 resident 与 retired 两栏。`decompress` 后块变为 inactive，不能再 retire/restore/rewrite，需要重新 `compress`。默认关闭，避免模型在普通压缩里误操作。

## 触发

不按固定轮次压缩。同时满足两个条件才注入 nudge：

- 上下文达到窗口的 45%；
- 自上次 nudge（或上次压缩）以来增长超过 50K token。

块 id 可以简写：`5`、`b5`、`b005` 都指向 `b5`（规范编号不补零）。`endId` 超过最高已发号时自动钳到最后一条真实消息，并在回执里说明；`startId` 仍按未知引用拒绝。

token 估算按中日韩字符 1:1、其余 4 字符 1 token；延迟存储的正文直接扫 UTF-8 数码点，不解回 UTF-16。tier-2/3 决策与被消费摘要的 token 记账也走同一估算，中文摘要不会被按 4 字符 1 token 低估。

折叠带图片的区间时，宿主机械追加 `MEDIA REFS` 段，按消息引用列出 `[image: m00123]`；tier-2 蒸馏从被消费块的摘要继承这些引用。

nudge 只给指令与候选区间，不报百分比。模型可以拒绝，稍后由下一次增长再提示。摘要块本身累积到阈值时提示 tier-2 蒸馏（`b1–b5` 这种块边界），tier-2 再累积提示 tier-3 凝结。T1 提示发过一轮、实际折回的 token 不到候选的一半时记为收成停滞，下一次仲裁让攒够量的 T2/T3 先走。

摘要沿用会话主语言；混合语言按段保留，代码、命令与标识符不翻译。

手动触发：统计弹层的「折叠上下文」按钮、命令面板同名命令或 `Ctrl+Alt+F` 会把一条固定指令作为可见的用户消息发给模型，模型再调用 `compress`。桌面不生成摘要，只负责发起。

窗口 95% 以上时，最后的兜底是把最大的工具输出裁成首尾两段。

## 默认参数

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `preserveRecentMessages` | 3 | 最近区消息数 |
| `preserveRecentTokens` | 5000 | 最近区 token 数（从尾部往前扩） |
| `minCompressRange` | 5000 字符 | 一段区间的最小真实字符数，低于它拒折 |
| `maxSummaryLength` | 20000 字符 | 单条摘要上限 |
| `minSummaryLength` | 50 字符 | 摘要下限（多区间按合计算） |
| `growthFloor` / `growthCap` | 50000 / 50000 | 增长门，自适应值夹在两者之间 |
| `minContextLimitPct` | 0.45 | 进入 nudge 考虑的最低占比 |
| `maxContextLimitPct` | 0.75 | 高压提醒线 |
| `emergencyThresholdPct` | 0.95 | 紧急提醒线 |
| `truncateThreshold` | 0.95 | 应急截断线 |
| `promotionThreshold` | 5 | 块存活多少轮后算老世代 |
| `blockOpsEnabled` | false | 启用 `acp_retire` / `acp_restore` / `acp_rewrite` |
| `leanPrompts` | false | 启用精简提示词包，压缩规则、系统提示与工具说明换成 lean 版 |

在 `settings.json` 的 `contextFold` 块里只写要改的键，项目层覆盖全局层：

```json
{
  "contextFold": {
    "preserveRecentMessages": 5,
    "minCompressRange": 8000,
    "protectedTools": ["skill"]
  }
}
```

设置页保存其它设置时不会覆盖这个块。

## 与自动压缩的关系

折叠开启时，阈值自动压缩停用：压缩检查点会把旧条目整体挤出投影，块的锚点随之失效。手动 `/compact` 仍可用，它会让之前的块失效，需要重新压缩；统计弹层的压缩按钮会提示这一点，压缩完成后也会给一条通知。

内置折叠与外部 billion-context 代理（`baseUrl` 里的 `/bili/` 前缀或 `BILLION_CONTEXT_PROXY`）都会改写上下文，同时开启会双重压缩。会话打开时检测到这种组合会给出警告，请二选一。

上游 PiDeck 的对应经验：它把上下文压缩的「接管者」单独建模，提示用户哪个扩展在管压缩、手动压缩为什么不可用；本端口采用同样的思路，只是把接管者换成了内置折叠。

## 与上游实现的差异

- 引用锚在会话条目 id 上，不是内容指纹；分支改写与编辑重发只影响可见性，不复用引用号。
- 摘要与状态写在 `custom` 会话条目里（每次变更一份完整快照）。快照正文用 Brotli 压缩后 base64 存放。打开会话时 `SessionJsonReader` 不为这类条目解析 `data`，只留行偏移；`FoldStore` 第一次要状态（统计、下一轮请求、恢复分支）时才回读最后一份，旧快照始终不解析。正文仍在文件里，格式与 pi 无关，写回或 fork 前会先按偏移读回。不放在旁挂状态文件，分支、fork、恢复都不需要额外同步。
- wire 层的 provider 差异交给 PiWeft 现有实现，折叠只改 `Message` 列表。
- `search_context` 已有 BM25、字符 bigram fuzzy、英文词干、CJK 二元组分词、子串回退，以及按正文内容缓存的 2 MiB / 256 条有界 LRU 文档特征；超过 128 KiB 的单条正文不建全量词表，只为当前查询计数，超过 2 MB 跳过 fuzzy。仍没有上游的完整词法分词与向量/语义检索。
- `acp_retire` / `acp_restore` / `acp_rewrite` 默认关闭，由 `blockOpsEnabled` 打开；压力下连续 3 轮没有可行压缩通道时会给一次 terminal escape 提示。没有 `ccr` / `absorb` / `crush`，也没有缓存账本。

## 没有移植的部分

网络代理、MITM 证书、四套 wire 协议适配、会话 id 指纹与引用钉、统一存储与 index.db、增量轮次、缓存账本、自动更新、远程公告、web 面板、`absorb`。这些是服务所有宿主的成本，内置到单一宿主里没有对应收益。

## 署名

算法语义与提示词文本来自 [billion-context](https://github.com/ranxianglei/billion-context)（MIT，作者 ranxianglei），其附加条款要求使用者注明来源。本项目的实现是 C# 重写，没有引入其代码依赖。

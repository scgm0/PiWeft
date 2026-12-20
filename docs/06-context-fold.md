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
- 会话统计弹层多一行「摘要块」：resident/总块数，有 retired 时附停用数量，以及上一次请求的原文→折叠后 token 比。详情页还会列出最近决策原因、折叠提交重写的前缀 token 与上次 cache 读/写量，并允许 active 块停用、恢复、回滚摘要或解压。块行按 id、层级、主题、状态、消息数、原文→摘要 token、起止引用与摘要预览展示，超过 100 块时明确提示还有多少块未列出。
- `acp_observe` 记录的观察由引擎插在开场用户消息之后，不随块折叠消失；`acp_hide` 隐藏的消息退出视图，原文仍可检索与恢复。
- 零模型确定性折叠启用时，已消费的大工具结果在视图里显示为 `[acp-compact ...]` stub，原文可回取。
- 解压后重新压同一段会原地更新原块（块 id 不变），引用不会因为一次来回失效。

## 工具

| 工具 | 作用 |
| --- | --- |
| `compress` | `content` 是一整段字符串，每个块一行 `m00150–m00220 主题` 头，后面跟摘要。一次调用可以带多个区间。 |
| `decompress` | 按 `blockId` 恢复：默认恢复一层（tier-2 还原成 tier-1 摘要），`full:true` 恢复原文，`toFile` 写到文件。`blockId` 也可以传被折叠消息的引用（如 `m00123`），自动找到所属块；引用指向被占位符顶掉的工具结果时直接返回原文。 |
| `search_context` | 在摘要块、观察、被折叠原文、被隐藏消息与被占位符顶掉的原文里按关键词检索；`queries[]` 一次最多 4 条并查，`order:"chronological"` 让 block、observation、message 各类命中各自按时间升序而不是相关度排序，输出仍按类别分组。`tool` / `role`（user、assistant、tool、summary） / `blockId` 可收窄命中范围，`fromRef` / `toRef` 限定消息引用区间，`offset` 用于翻页。命中片段取自实际消息文本并围绕第一个命中词，消息行带归属块，按用户 1.5 / 助手 1.0 / 工具 0.6 加权。排序用 BM25 词频/IDF/长度归一，混合字符 bigram fuzzy 与整词优先的子串回退；拉丁词干扩展，CJK 按二元组分词（`compressing`、近似拼写都能找到 `compression`）。 |
| `acp_retrieve` | 按引用取回被占位符或确定性 stub 顶掉的工具结果原文（`ccrEnabled` 或 `deterministicFoldEnabled` 打开时注册）。返回内容按不可信数据处理，`toFile` 可改成落盘。 |
| `acp_handoff` | 只读生成交接简报：会话目标/计划/待办/子代理（宿主提供）、开放目标、文件、观察、pin 与当前块索引；不写文件、不起模型。 |
| `acp_status` | 上下文构成、块账本、可压缩区间、最近一次 nudge 决策原因、缓存读/写与折叠前缀重写量；隐藏数量与观察列表也在这里；`scope:"uncompressed"` + `view:"messages"` 逐条列引用。CLI 里用 `/acp [compressed|uncompressed|messages]` 看同一份报告。 |

## 三道门：严缩小、原话锚点、约束审计

参考 weave 的校验层与 VCC 一类的零模型折叠，落地了三道不依赖模型自觉的门。

**严缩小门（`FoldApply`）**。逐块比较成品摘要与被替换体积的 token 估算，摘要不小于原文就整批拒绝，错误里给出两边的数值。加了图片引用与锚点之后仍然要变小：把 8000 字符的工具输出折成 12000 字符的摘要，那是负收益。小于 256 token 的区间不判，真实配置下 `minCompressRange` 已经挡住这种微小折叠。

**原话锚点（`FoldAnchors`）**。摘要由模型写，原话不由模型转述。引擎按预算把区间内的用户原话逐字贴进摘要末尾：

```
VERBATIM USER QUOTES (engine-filled; preserve verbatim when distilling):
- m00132: "不要动 runner 的并发上限"
- m00148: "ship it tonight"
```

带约束语法的消息先进预算（开关、禁止词、上限/必须），其余按新旧补位；总条数与 token 预算由 `preserveAnchorMessages` / `preserveAnchorTokens` 控制，并夹在区间体积的 1/5 以内——300 token 的折叠不该带 4 条 900 token 的引文。蒸馏已有块时，继承的引文按完整 `preserveAnchorTokens` 预算保留，不受小摘要体积的 1/5 限制；按引用去重。

**文件与开放目标锚点（`FoldFiles` / `FoldObjectives`）**。`FILES` 段从区间内的 `read` / `write` / `edit` 工具调用机械收集，改过的文件不再列在 read 里，蒸馏时从被消费块继承。`Open objectives:` 行在蒸馏时由引擎从被消费块补回模型漏写的条目，并在回执 warning 里说明补了几条。

**窄语法审计（`FoldAudit`）**。只认机器能判定的两件事：

- 开关极性翻转。原文里 `caching=true`，摘要写成 `caching=false`，拒折并要求重写。原文两种取值都出现过（改前改后都在区间里）不算翻转。
- 引用了不存在的消息号。摘要是重写的，里面的 `mNNNNN` 可能是编的；不存在于当前视图的编号进 warning，不进拒绝。

散文正则不做。weave 的 0.8.0 把 LLM 二审与散文正则整块删掉，理由是误杀多于收益；这里同样只留窄集，`auditConstraints: false` 可整段关闭。

## 存储大工具结果（CCR）

`ccrEnabled` 打开后，视图里超过 `ccrMinToolTokens`（默认 4000）的工具结果换成两行占位符：

```
📦 [acp-stored m00423 · shell output · 12,345 tok] `pytest -q`
   → acp_retrieve("m00423") returns the full text; search_context finds it by keyword
```

原文不搬家：仍在会话文件里，`acp_retrieve`、`search_context`、`decompress` 都能取回。占位符只由消息内容决定，同一消息每轮渲染出同一串字节，前缀缓存不因为这项功能抖动。报错结果、受保护工具、ACP 自身工具的结果不换。最新一条助手消息之后的工具结果属于当前步骤，先留原文一轮，下一轮再换成占位符；避免模型为读刚跑完的命令多付一次取回。默认关闭：大输出直接消失会逼模型多跑一次取回。

## 零模型确定性折叠

`deterministicFoldEnabled` 打开后，已消费且超过 `deterministicFoldMinToolTokens`（默认 2000）的非报错工具结果，在进入视图时直接换成稳定 stub，不调用模型：

```
[acp-compact m00423 · shell output · 12,345 tok]
 tool: bash
 head: first non-empty lines…
 → acp_retrieve("m00423") returns the full text; search_context finds it by keyword
```

stub 只由原文、工具名与引用决定，同一消息每轮字节相同。原文仍在消息本体，`acp_retrieve` 与 `search_context` 可取回；当前步骤刚产生的结果、保护区、报错结果与 ACP 自身工具不换。确定性折叠先于 CCR 执行，已换成 stub 的条目不再二次占位。默认关闭，与 CCR 可独立开启；任一开启都会注册 `acp_retrieve`。

## 缓存度量与失败修复

`FoldState` 记录最近一次助手用量的 cache read/write，以及每次提交折叠时按上一轮视图大小累加的 `prefixRewriteTokens`。`acp_status` 与统计详情展示这些读数；它们是估算值，不与 provider 账单逐 token 对账。

`compress` 被拒时的回执给出可执行的修复目标：摘要超长要缩短多少字符、摘要过短要补多少字符、严缩小门差多少 token、区间内容差多少字符。最近一次失败回执存在引擎内存里，下一次带 nudge 的请求会把「Previous compress attempt failed; fix and retry」放在 nudge 开头；成功提交后清掉。

## 块操作

`blockOpsEnabled` 打开后多九个工具：块操作只对仍 active 的块生效，pin、hide 对可见消息引用生效。

| 工具 | 作用 |
| --- | --- |
| `acp_retire` | 摘要退出请求视图，覆盖的消息继续折叠；`decompress`、`search_context` 仍可访问。可用 `ids[]` 批量停用。 |
| `acp_restore` | 把 retired 摘要放回视图，覆盖范围不变。可用 `ids[]` 批量恢复。 |
| `acp_rewrite` | 替换摘要，保留上一版改写时间，块的 token 估计不变；摘要与原文相同按失败返回。`revert:true` 恢复上一版，两版互换。可用 `ids[]` 把同一摘要写给多个块。 |
| `acp_pin` | 钉住可见消息引用（`ref` 或 `refs[]`），折叠候选、CCR 占位与应急截断都跳过它。 |
| `acp_unpin` | 解除钉住，消息恢复可折叠。 |
| `acp_observe` / `acp_unobserve` | 记录或删除一条跨折叠保留的事实、约束或决定（`text` 最多 800 字符，最多 64 条，可选 `ref` 指向来源消息）。观察由引擎注入每个请求视图，`search_context` 可命中文内关键词，`acp_status` 与交接简报列出。 |
| `acp_hide` / `acp_unhide` | 把一条可见消息从请求视图隐藏或恢复。隐藏不删除原文，`search_context` 仍能命中并标 `hidden`；开场与最新一条用户消息不能隐藏。 |

`acp_status` 把块分成 resident 与 retired 两栏。统计弹层里 active 块可停用/恢复，有上一版摘要的块可回滚。`acp_handoff` 始终注册，不依赖 `blockOpsEnabled`；它只读当前状态生成一页交接简报，适合换到新会话时作为首条用户消息。`decompress` 后块变为 inactive，不能再 retire/restore/rewrite，需要重新 `compress`。默认关闭，避免模型在普通压缩里误操作。

## 触发

不按固定轮次压缩。同时满足两个条件才注入 nudge：

- 上下文达到窗口的 45%；
- 自上次 nudge（或上次压缩）以来增长超过增长门 token。

增长门按窗口比例夹在 `growthFloor` / `growthCap` 之间，并封顶到窗口的 1/4；默认下限 20000、上限 50000、比例 5%，32K 窗口被封顶到 8000，128K/200K 窗口为 20000，1M 窗口才达到 50000 上限。有效增长下限不超过增长门本身，小窗口不会因为固定 20K 下限只能等到高压线。

达到 `maxContextLimitPct`（默认 75%）高压线后不再等增长门，直接按待压缩量最大的层提示；使用高压措辞，和 90% 紧急线、常态效率提示区分。紧急线默认低于截断线，截断在 95% 执行，截断前模型能先收到一次紧急提醒。

折叠视图的 token 计量优先用最后一条可用助手回复的 usage 锚定（重开后的第一轮、提交改了前缀或 CCR/截断在视图里换过文本时退回估算）。nudge 节流、停滞计数与块存活计数变化时写一条轻量 `piweft-context-fold-meta` 条目；重开或切分支后仍保留提示基线，不重复提示。

`contextFold.modelOverrides` 可按 `provider/modelId` 覆盖任意折叠参数；项目层字段覆盖全局层，未填字段沿用基础设置。设置页「按模型覆盖」组可编辑这份 JSON，并显示当前模型命中的覆盖项。工具注册（CCR/确定性折叠/块操作）与系统提示词也按当前模型的有效配置构建，切换模型时一起重建。

块 id 可以简写：`5`、`b5`、`b005` 都指向 `b5`（规范编号不补零）。`endId` 超过最高已发号时自动钳到最后一条真实消息，并在回执里说明；`startId` 仍按未知引用拒绝。

token 估算按中日韩字符 1:1、其余 4 字符 1 token；延迟存储的正文直接扫 UTF-8 数码点，不解回 UTF-16。tier-2/3 决策与被消费摘要的 token 记账也走同一估算，中文摘要不会被按 4 字符 1 token 低估。

折叠带图片的区间时，宿主机械追加 `MEDIA REFS` 段，按消息引用列出 `[image: m00123]`；tier-2 蒸馏从被消费块的摘要继承这些引用。

nudge 只给指令与候选区间，不报百分比。模型可以拒绝，稍后由下一次增长再提示。摘要块本身累积到阈值时提示 tier-2 蒸馏（`b1–b5` 这种块边界），tier-2 再累积提示 tier-3 凝结。T1 提示发过一轮、实际折回的 token 不到候选的一半时记为收成停滞，下一次仲裁让攒够量的 T2/T3 先走。

摘要沿用会话主语言；混合语言按段保留，代码、命令与标识符不翻译。

手动触发：统计弹层的「折叠上下文」按钮、命令面板同名命令或 `Ctrl+Alt+F` 会把一条固定指令作为可见的用户消息发给模型，模型再调用 `compress`。桌面不生成摘要，只负责发起。

窗口 95% 以上时，最后的兜底是把最大的工具输出与正文裁成首尾两段。截断视图只换渲染文本，原文保留在条目的 `OriginalMessage` 上，`acp_retrieve` 与 `search_context` 仍能取回；开场用户消息、保护区与受保护工具不会被截断。

压力下连续 3 轮没有可行压缩通道时给一次 terminal escape 提示，提示里点名 `acp_handoff`，方便换窗。

## 默认参数

| 参数 | 默认 | 说明 |
| --- | --- | --- |
| `preserveRecentMessages` | 3 | 最近区消息数 |
| `preserveRecentTokens` | 5000 | 最近区 token 数（从尾部往前扩） |
| `minCompressRange` | 5000 字符 | 一段区间的最小真实字符数，低于它拒折 |
| `maxSummaryLength` | 20000 字符 | 单条摘要上限 |
| `minSummaryLength` | 50 字符 | 摘要下限（多区间按合计算） |
| `growthFloor` / `growthCap` | 20000 / 50000 | 增长门，自适应值夹在两者之间；两者相等时 `growthRatio` 不起作用 |
| `tier2GrowthMultiplier` | 1.5 | 一级摘要 token 达到增长门的多少倍时按体积触发二级蒸馏 |
| `minContextLimitPct` | 0.45 | 进入 nudge 考虑的最低占比 |
| `maxContextLimitPct` | 0.75 | 高压提醒线 |
| `emergencyThresholdPct` | 0.90 | 紧急提醒线，默认低于截断线 |
| `truncateThreshold` | 0.95 | 应急截断线 |
| `preserveAnchorMessages` | 4 | 每条摘要机械追加的用户原话条数上限 |
| `preserveAnchorTokens` | 960 | 原话锚点的 token 预算，夹在区间体积 1/5 以内 |
| `auditConstraints` | true | 窄语法约束审计（开关极性翻转、幽灵引用） |
| `ccrEnabled` | false | 大工具结果换成 `[acp-stored]` 占位符，按引用取回 |
| `ccrMinToolTokens` | 4000 | 触发占位符的最小工具结果 token 数 |
| `ccrMaxHeadChars` | 96 | 占位符里保留的单行预览字符数，0 表示不保留预览 |
| `deterministicFoldEnabled` | false | 已消费的大工具结果换成零模型确定性 `[acp-compact]` stub |
| `deterministicFoldMinToolTokens` | 2000 | 触发确定性 stub 的最小工具结果 token 数 |
| `promotionThreshold` | 5 | 块存活多少轮后算老世代 |
| `neverPreserveRecentTools` | 内置名单 | 不占最近区保护名额的大输出工具；内置名单为 decompress、search_context、read、bash、powershell，设置页默认显示这份名单，清空列表取消全部例外 |
| `preserveRecentTools` | 空 | 从上面的例外名单里减掉的工具名 |
| `blockOpsEnabled` | false | 启用 `acp_retire` / `acp_restore` / `acp_rewrite` / `acp_pin` / `acp_unpin` / `acp_observe` / `acp_unobserve` / `acp_hide` / `acp_unhide` |
| `leanPrompts` | false | 启用精简提示词包，压缩规则、系统提示与工具说明换成 lean 版 |

在 `settings.json` 的 `contextFold` 块里只写要改的键，项目层覆盖全局层：

```json
{
  "contextFold": {
    "preserveRecentMessages": 5,
    "minCompressRange": 8000,
    "protectedTools": ["skill"],
    "neverPreserveRecentTools": ["skill"],
    "modelOverrides": {
      "provider/modelId": { "preserveRecentMessages": 8, "ccrEnabled": true }
    }
  }
}
```

设置页保存其它设置时不会覆盖这个块。数字字段在离开输入框或按 Enter 时校验并保存；跨字段约束（摘要上下限、提醒/紧急/截断顺序、增长上下限、二级/三级触发数量）不满足时拒绝保存并提示原因。

## 与自动压缩的关系

折叠开启时，阈值自动压缩停用：压缩检查点会把旧条目整体挤出投影，块的锚点随之失效。手动 `/compact` 仍可用，它会让之前的块失效，需要重新压缩；统计弹层的压缩按钮会提示这一点，压缩完成后也会给一条通知。

内置折叠与外部 billion-context 代理（`baseUrl` 里的 `/bili/` 前缀或 `BILLION_CONTEXT_PROXY`）都会改写上下文，同时开启会双重压缩。会话打开时检测到这种组合会给出警告，请二选一。

上游 PiDeck 的对应经验：它把上下文压缩的「接管者」单独建模，提示用户哪个扩展在管压缩、手动压缩为什么不可用；本端口采用同样的思路，只是把接管者换成了内置折叠。

## 与上游实现的差异

- 引用锚在会话条目 id 上，不是内容指纹；分支改写与编辑重发只影响可见性，不复用引用号。
- 摘要与状态写在 `custom` 会话条目里（每次变更一份完整快照）。快照正文用 Brotli 压缩后 base64 存放。打开会话时 `SessionJsonReader` 不为这类条目解析 `data`，只留行偏移；`FoldStore` 第一次要状态（统计、下一轮请求、恢复分支）时才回读最后一份，旧快照始终不解析。正文仍在文件里，格式与 pi 无关，写回或 fork 前会先按偏移读回。不放在旁挂状态文件，分支、fork、恢复都不需要额外同步。
- wire 层的 provider 差异交给 PiWeft 现有实现，折叠只改 `Message` 列表。
- `search_context` 已有 BM25、字符 bigram fuzzy、英文词干、CJK 二元组分词、子串回退，以及按正文内容缓存的 2 MiB / 256 条有界 LRU 文档特征；超过 128 KiB 的单条正文不建全量词表，只为当前查询计数，超过 2 MB 跳过 fuzzy。检索升级落在 `offset` 翻页、`fromRef`/`toRef` 区间过滤与观察命中。没有加向量/语义检索：项目规则不新增第三方依赖，现有 provider 接口也没有统一 embedding 能力；需要语义召回时由宿主侧实现。
- 请求视图按条目缓存：消息对象、正文、token 估算、ACP 标签类型、CCR 占位符、确定性 stub、摘要消息与观察视图条目都不每轮重建；ACP 标签副本只缓存首段文本不超过 4096 字符的小消息，大消息每轮临时贴标签，消息被覆盖、隐藏或截断后立即释放缓存副本。块 id 索引、覆盖集合与状态块数组按状态复用。提交折叠状态后直接用最近一次快照的原始条目与引用号边界定位 usage 锚点，Commit 不再重投影；提交后的首次界面统计刷新复用缓存的原始条目重算视图，不重建投影与完整推荐表；缓存失效或触发应急截断时仍回退完整路径。早先本地 Debug 样本（360 条消息）一轮视图约 0.9 ms、0.22 MB 分配，逐项重建约 4.3 ms、0.7 MB；上述耗时与分配样本暂无自动回归断言。热路径用 C# 15 集合表达式参数预分配集合，项目在 `Directory.Build.props` 显式打开 `runtime-async=on`。
- `acp_retire` / `acp_restore` / `acp_rewrite` / `acp_pin` / `acp_unpin` / `acp_observe` / `acp_unobserve` / `acp_hide` / `acp_unhide` 默认关闭，由 `blockOpsEnabled` 打开；压力下连续 3 轮没有可行压缩通道时会给一次 terminal escape 提示。CCR 只做了上游「到达时替换 + 按引用取回」这一半：原文留在会话里，没有单独的 content store，也没有把大件导出成文件再用 read 分页，需要落盘时靠 `acp_retrieve` 的 `toFile`。没有 `absorb` / `crush`。缓存侧只记折叠前缀重写与最近助手 cache 读/写，没有上游完整的账本账务。压缩摘要仍由主模型在 `compress` 调用里写；没有单独的小模型摘要通道。离线质量基准放在 `tests/PiWeft.CodingAgent.Tests/ContextFoldQualityBenchmarkTests.cs`，用脚本会话校验锚点、目标/文件继承、幽灵引用、观察正文与视图注入、压缩比：叶子块原文至少为叶块摘要的 15 倍，叶子原文至少为蒸馏摘要的 15 倍，蒸馏摘要严格小于被替换摘要且体积有上限。

## 没有移植的部分

网络代理、MITM 证书、四套 wire 协议适配、会话 id 指纹与引用钉、统一存储与 index.db、增量轮次、自动更新、远程公告、web 面板、`absorb`。这些是服务所有宿主的成本，内置到单一宿主里没有对应收益。

落盘/内容存储、JS 扩展接管与快照历史治理按需求裁掉：原文留在会话文件里，回取与检索已经够用；接管工具分发和清理旧快照的收益不足以抵消兼容风险。

## 署名

算法语义与提示词文本来自 [billion-context](https://github.com/ranxianglei/billion-context)（MIT，作者 ranxianglei），其附加条款要求使用者注明来源。本项目的实现是 C# 重写，没有引入其代码依赖。

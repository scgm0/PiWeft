# pi / PiDeck 兼容与差距

PiWeft 复用 pi 兼容核心；桌面用 MewUI + NativeAOT，PiDeck 用 Electron + React。本文记录桌面功能、配置安全边界与剩余差距。当前实现见 [状态](00-status.md)，视觉契约见 [DESIGN.md](../DESIGN.md)。

对照基准（只读）：pi `v1.12.0`（`145f6b3a1f`，2026-12-25），并跟随到 `32ce1851c8`（2026-12-26）的未发布修复；PiDeck `0.14.1`（`e0f82c60d`，2026-11-29）；pi_agent_rust / pi-go 仅作方向参考。

## 视觉与主题

配色源于 PiDeck `foundation.css`，集中在 `AppPalette`；尺寸与字号在 `AppTheme`；完整规则见 DESIGN.md。

| 维度 | 深色 / 浅色 |
|---|---|
| 背景 | app `#121212` / `#ffffff`；侧栏 `#171717` / `#ffffff`；弱化底 `#262626` / `#f4f4f5` |
| 文本 | primary `#ecece7` / `#202124`；secondary `#b8b8b2` / `#4b5563` |
| 边框 | `#2e2e2e` / `#dfdfdf` |
| 强调 | `#fafafa` / `#18181b` |
| 字号 / 圆角 | 12–18；4/6/8/10/12 |
| 控件高 | 28 / 32 / 36 |

换肤调用 `Application.SetTheme`，不重建界面：命名样式按主题解析；`TextBlock` 用 `Tag` 角色刷新前景；图标缓存按颜色刷新（弱引用）；消息卡片、工具、思考、diff 原位换色，保留 Markdown 实例、选区、展开状态与草稿。MewUI 只从 `external/MewUI` 源码子模块构建。Linux 用 X11 + MewVG，Windows 用 Win32 + Direct2D，macOS 用 MacOS + MewVG。字体：HarmonyOS Sans SC Regular（正文）、Maple Mono NF CN（代码/终端）；Lucide SVG 内嵌。

## 桌面功能对照

| 能力 | 已实现 | 尚未覆盖 |
|---|---|---|
| 项目/会话 | cwd 分组、添加/移除项目（空目录也保留）、环境隔离、并行标签、会话与项目置顶、命名、归档/恢复（父会话恢复时按旁挂清单带回关联子会话）、行尾悬停菜单与右键菜单、点项目行展开/收起、项目行「+」常显、最近项目 | 项目拖拽排序、标签拖拽/分屏、批量操作 |
| 搜索 | 元数据 + 有界正文搜索、会话内过滤、正文命中跳转到对应消息 | 正则、命中高亮 |
| 消息 | Markdown（本地文件链接经校验后打开）、高亮、复制、图片放大、思考折叠 | 代码行号、跨行块注释、更多语言 |
| 工具 | 折叠摘要、状态/耗时、按工具分栏的参数与输出、统一/并排 diff、大文本固定视口虚拟化；shell 侧删除前备份进回收站、Windows `> nul` 改写、模型专用代理不传给 agent 命令；截断输出落盘失败时把原因写进工具结果与会话消息 | 完整文件交互 |
| 历史 | 编辑重发、重试、继续生成、编辑助手回复（`context_edit`）、fork、分支树、跳转、HTML 导出 | 多选批量、删除消息、分支比较 |
| 诊断提示 | `AssistantMessage.diagnostics` 随会话落盘；`notices.*` 四项读写，旧键 `showCacheMissNotices` 迁移到四项；已渲染缓存未命中与思考丢弃两类，文案与 pi 一致 | 缓存预热与压缩费用两类提示、压缩费用回执、缓存浪费总览 |
| 输入/模型 | 斜杠命令、命令面板、改键、快捷消息（插入/直发）、模型筛选/搜索/刷新、记住上次使用、每模型思考档 | 模型收藏 |
| 附件 | 路径引用、图片文件/字节、粘贴、复制预览；进上下文前按模型限制应用 EXIF 方向并缩放/转码，`images.autoResize` 可关，`images.blockImages` 可拦（含历史图片），`images.maxRequestBytes` 超预算时最旧的落盘只留路径 | 更多媒体类型、回复转图片 |
| 用量 | 会话统计、上下文、费用、缓存、压缩；供应商余额/套餐；Sub2API 面板余额与续期；跨会话热力图 | 火山 AK/SK、热力图下钻 |
| 设置 | 模型/供应商、供应商认证台（40+ 内置、OAuth / API Key 双方法、搜索、状态来源）、Agent、MCP、JSON、作用域、快捷消息、草稿保护、安全门、导入 | 技能/提示词管理、商店、安全门图形编辑与审批 |
| MCP | 启动连接、状态、stdio 热刷新、手动重连 | 自动重连、跨项目运行时管理 |
| Git | 状态、目录树、文件差异浮层、暂存、放弃更改、提交（含 revert / cherry-pick / soft reset）、分支、AI 摘要、图、比较（分支间与工作区范围、审查层与已看）、多仓库切换、fetch/pull/push、stash、隔离副本列表与新建、自动刷新 | rebase 交互、hard/mixed reset、多远端 |
| 文件 | 目录导航、Git 标记、内置编辑器、修改汇总 | 多文件标签、语法高亮编辑、正则搜索 |
| 终端 | MiniPty、shell、scrollback、选择、SGR/备用屏、缩放重排、字素对齐、字格光标、OSC 4/8/10/11/12/52、鼠标、bracketed paste、IME、PRIMARY | 完整 VT100 边界、终端内搜索、多标签、快照回放 |
| 关联会话 | 子会话工具（开 / 发消息 / 列表）、提议卡片（offer / own_initiative）、回合回报、自动续跑额度 6、子会话条、以后台标签打开、关系与提议落盘 | 跨进程恢复联动 |
| 主题/窗口 | 深浅/系统、侧栏收起与宽度恢复、尺寸/位置恢复、单实例、关闭隐藏到托盘（后台继续跑）、正文行距三档 | 自定义强调色、多显示器可见性 |

内嵌浏览器、自动更新、系统通知不在范围内。

## 交互与约束

- 正文/输入居中，阅读宽度 760/1060/1360（默认 1060）；字号 14–22（默认 16），修改立即生效且保留草稿/选区。
- 输入框占位提示自绘：正文为空且 `ITextCompositionClient.IsComposing == false` 时显示；IME 组合期间让位，组合结束后按提交正文决定是否恢复。
- 消息时间线可变高度虚拟化，只建视口附近控件；离屏释放正文/Markdown/图片，保留工具/思考展开状态；分支树首次打开才构建。
- 折叠工具首次展开才建原文/图片/diff；步骤展开后重测行高并重发组体 extent。过程组限高 300 DIP；≤24 条用内容驱动栈，超过切虚拟化列表。
- 会话先落盘、视图模型还没收到 `message_end` 时，同一条助手消息会同时有落盘行与流式行：投影按时间戳只留流式那一份，正文不会既作为中间回复放进过程组、又作为助手消息行出现。
- 行被移除或替换时整视口重画一次：离场元素里溢出的绘制不属于任何场景节点，部分重绘与滚动都不会带走，会留下贴在旧屏幕位置、滚动不变的残影。流式原位更新不触发这次重画。
- 过程组组头跟着最新一步换词：最新一步是思考时给「正在思考」与 sparkles 图标，不沿用上一次工具的「正在运行命令」；其余按最近一次工具调用给「正在…」并附参数详情。
- 组体滚动条置底时跟最新步骤（几何判定，读者上滚才暂停，回到底部恢复）；工具步骤展开用预览行锚点停住，流式思考展开则跟随末尾。
- 组内展开项标题吸顶，只对「已展开且高于视口」的步骤生效；从吸顶标题收起时先把本项开头对齐到视口顶部。
- 消息区右缘定位轴只取真实用户消息；悬浮/键盘聚焦显示摘要与时间，点击/Enter 跳转；长会话先压缩间距再抽稀，保留首尾；窄于 540 DIP 或分支视图隐藏。
- 会话搜索先匹配标题/首条摘要（侧栏只留最新 200 条，弹窗打开后后台补一份全量列表），220 ms 后扫描正文全文（按 1 MB 分块、字节级比较、按文件并行，总读盘预算 512 MB），结果最多 200 行。正文比较按大写折叠，与 `OrdinalIgnoreCase` 同口径（覆盖 BMP 字母）。会话内过滤同时匹配正文、思考、工具名与过程步骤。
- 流式正文与思考共用增量 Markdown：只解析尾块、按模型哈希 diff、原位更新尾块；40 ms 合并刷新。向上浏览立即停跟底，回车/回到底部恢复。思考段以 `thinking_end` 或正文块开始为终点；provider 不补 `thinking_end` 时，正文一开始过程组就停止「正在思考…」的秒表。
- 跟随状态只由滚轮/触控板/键盘/滚动条改变；近底 1–2 px 抖动累计到 25 DIP 才逃逸。嵌套视口到边界后把滚轮交还祖先。
- 代码块不嵌套纵向视口：普通滚轮滚会话，Shift+滚轮/横向触控板滚代码；复制按钮是宿主注入的 Lucide 图标。
- 并排 diff 是两列可选中、可横向滚动的整篇文档：列宽均分宿主，长行在列内横向滚动且两列偏移同步到同一绝对值，行号列固定在左缘；大补丁正文限高、两侧与行号列共用纵向偏移。
- 右侧 Git 面板不再内嵌 diff 卡片：点一行改动直接把补丁交给文件差异浮层（工作区/暂存可「在编辑器中打开」，提交与分支比较只读）；浮层里的「引用到输入框」把路径、来源与增删行数拼成一段追问追加进当前会话草稿；有选区时只引用选中的 diff 行。切走会话、收起面板或切到别的分段时浮层一起收起。
- 用户消息把 `<skill>` 块折叠为 chip；`@"path"` 显示为行内文件 chip（复制/编辑/发送保留原文）；正文中的 `/skill:名称` 也画成 chip。代码块、行内代码与 URL 不参与识别。
- 轮末修改按文件聚合：chip 显示文件名、本轮改写次数与增删行数；只占一行，放不下的收进 +N 展开。左键打开本轮该文件的补丁浮层（统一/并排，Esc 关闭），补丁取自工具结果。
- 文件可拖入会话区；目录/文件插入引用，图片后台读取为附件，不自动发送。图片在发送或排队消息出队时（线程池上）按当前模型的 `inputLimits.images.resize` 处理：限制内原样保留，超限才缩放/重编码，失败的那张以一句括注代替；`settings.images.autoResize` 关掉后只做格式归一。
- 命令面板每次打开取一份命令快照，最多 12 项；模型选择用虚拟化供应商树，搜索覆盖全部模型。
- 快捷消息入口在输入区底栏（Ctrl+Shift+M），弹层贴在按钮上方打开，搜索 + 每页 8 条：点条目把原文换行追加到草稿尾，行尾按钮直发且不动草稿与附件。清单存 `desktop.json` 的 `quickMessages`，最多 30 条、单条 200 字；设置「快捷消息」分区一行一条编辑，与出厂清单相同时不写键，显式清空写空数组。运行中、有待发附件或编辑重发未决时直发置灰。
- 可用模型要求 API 已实现且能解析凭据；不执行命令型凭据、不发网络探测。
- 命令/模型/图片面板是窗口级覆盖层，同一窗口只开一个；Esc 关闭，切换标签清理。
- 计划模式在回合结束时从 `Plan:` / `计划：` 下的编号行取步骤，推 `pi-deck-plan-todos` 草案，再弹 `[PI_DECK_PLAN_NEXT]` 选单：执行会恢复写权限并立刻起一轮，`[DONE:n]` 逐条勾进度；先不执行保持只读，之后可在计划卡上开始执行，新计划会覆盖旧草案；关闭选单只收起评审，草案与只读状态保留，退出走模式 chip 或 `/plan off`，运行被取消则保持模式与草案。系统提示写明标题与逐步格式，模型没按格式写时提示一次；解析跳过代码块与步骤后的说明段。计划模式同时声明 `submit_plan(steps[])`，结构化步骤直接成为计划卡与评审内容，文本解析只给旧宿主兜底。只读边界按 `ToolPlanAccess` 白名单：MCP 只放行 `annotations.readOnlyHint`，扩展工具默认拒绝，`start_session` / `send_to_session` 与 `submit_plan` 不进子代理；bash 仍过命令判据，`find -delete`、`git branch <name>`、`git log --output`、`sort -o`、`curl -o`、`env <cmd>` 等写参数已拦。执行段随 `[DONE:n]` 勾选重建，结束或完成后把执行指令换成收尾说明。桌面把计划步骤渲染成独立「计划」卡，草案态有「开始执行」、执行态有进度条与「结束执行」，动作固定在滚动区外，步骤行可点勾选；执行期间待办卡让位，避免两份进度；切模式不再被锁住。评审卡抬头是「计划评审」，计划正文放进可滚动正文区并可展开、一键复制，自定义输入即修改意见（保持只读并作为用户消息重写计划；新计划到达前旧草案保留）。步骤状态写 `pi-deck-plan-mode` 条目，只在执行态随分支恢复。
- 目标模式带 `__PI_DECK_GOAL_MODE__` 标记进入，续轮指令以隐藏 follow-up 交给模型（首行 `[GOAL MODE ACTIVE] Round: n/m`，目标全文只在系统提示 section 里）；`GOAL_COMPLETE` / `GOAL_BLOCKED: 原因` / 轮次上限（`settings.goal.maxRounds`，默认 32）结束。完整标记要独占一行，允许整行包在 Markdown 粗体/行内代码里与句末句号；展示时删掉所有标记行（代码块内示例保留）。只有带目标标记的首轮与自动续轮计一轮；子代理回报、关联会话消息、继续生成这类普通 run 不占目标轮次，也不改目标阶段、终态、失败计数或预算，结束后若目标仍 active 且没有活跃子代理就排下一轮续轮；每轮以模型停止调用工具为界，普通正文收尾同样占一轮，目标规则与续轮提示要求工具结果后继续调用工具、不要以状态汇报结束回合；目标驱动 run 的代次与暂停/恢复/改目标/清空绑定，旧 run 的收尾不改新目标。目标驱动的一轮可能夹带 follow-up：终态标记按本轮各条最终回复（不含带工具调用的中间回复）里最后一条标记判断，排在 GOAL_COMPLETE 后面的排队回复不会把标记盖掉；用户中止与空回复仍会暂停目标。中止落 paused、请求失败与输出截断落 blocked 并带原因码，空回复落 paused 并写原因，都不推进轮次；中止与失败阻塞同时收掉投影里的续轮指令，排队中的续轮在起跑前复查目标状态，历史里只保留最新一条续轮指令。轮次上限阻塞时恢复按钮换成「+10 轮」文字按钮；token 预算按当前分支用量累计，阻塞时恢复从当前分支用量重新起算；请求失败与输出截断连续 3 轮同因才阻塞，单次失败先重试；设置页「目标模式」可改新建目标的默认上限。暂停/阻塞时带标记的正文只当本轮指令，目标保持不变；阻塞原因显示在目标位置，目标全文进 tooltip。完成/阻塞写一条 `piweft-goal-ended` 时间线记录，带轮次与 token 收据；状态写 `pi-deck-goal-mode` 条目，目标全文只在变化时落盘、重启只恢复为暂停并保留阻塞原因、阻塞码与 token 预算字段，恢复态的阻塞原因与 +10 轮按钮照常显示；分支切换、派生、编辑重发与重启按分支恢复计划执行态与目标状态，启动时清理残留续轮指令（只读文件或 IO 失败不拦打开会话）；恢复目标会退出计划模式。`/goal resume` 与目标条的恢复走同一条路径，空闲时真的补一轮，停在轮次上限时先加预算；`/goal` 无参数状态带阻塞原因与 token 进度。目标条可编辑全文并保留阶段与轮次；暂停中改目标（`/goal <新文本>` 或目标条编辑）保留轮次与总预算；计划与目标互斥切换时给一条暂停提示。桌面与交互式 CLI 的 `/goal <目标>` 设置后立刻起首轮（旧 RPC 重载只返回 handled，由宿主决定）；CLI 的 `/plan`、`/goal` 复用会话命令，`/plan` 进入只读前先暂停目标，`/goal <目标>` 先退出计划模式。内置阻塞原因（轮次上限、token 预算、空回复、请求失败、输出长度）在目标条、`/goal` 状态与结束记录里显示中文，状态条目仍保留原始原因与原因码。子代理回报被停止投递、停止运行或已被读走而没有新投递时，最后一批子代理静默后父目标继续下一轮。阻塞码缺失时按原因文案推断，兼容 PiDeck 写的阻塞条目；目标累计耗时按活跃区间结清并随状态落盘，`/goal` 状态、结束记录与桌面目标条显示用时；已知凭据、配额类错误立即阻塞并保留错误原文，不再耗满三轮；子代理仍活跃时终态标记延后到子代理静默后再落阶段；RPC `get_state` 带 `goal` 快照。桌面发送路径接管 `/plan`、`/goal`、`/reload`，不再当正文发给模型。
- 关联会话由 `start_session` / `send_to_session` / `list_linked_sessions` 驱动（名字与 PiDeck 扩展一致）：子会话是同一项目的完整后台会话，独立标签、不影响当前标签。每轮结束把最后一条回复前 400 字回报父会话；父会话空闲时直接起一轮，忙时 steer（当前工具批次结束、下一次模型请求前）。`send_to_session` 的 `mode` 可取 `auto` / `steer` / `follow_up`。连续 6 次回报自动续跑后停止，用户在父会话发消息清零额度。关系与提议落在 `<agentDir>/linked-sessions.json`（字段与 PiDeck 同名），重启后子会话与 `own_initiative` 提议仍在，子会话按 `stopped` 恢复（没有活运行时）；`offer` 提议的等待者随进程消失，不恢复。纯 CLI 没有宿主，不注册这三个工具。
- 提议卡片分两种：`offer` 默认，`start_session` 等用户点「新会话 / 在此做 / 不要」，最长 10 分钟，超时按没回答返回；`own_initiative` 只登记卡片、工具立即返回，用户点「在此做」会把简报作为用户消息发回父会话。桌面子会话条列出待决定提议与已开子会话，子会话行点击切到后台标签。
- `ask_question` 是会话内联卡片（非遮罩）：题卡标签 + 进度 + 整行选项 + 自定义输入 + 「跳过」 + review 确认页；卡片打开时输入区折叠，页签标题加 `●`。文本题与自定义输入统一用多行输入框，拖入本地路径插入 `@` 引用并按主输入框的 chip 渲染；普通输入 Enter 提交、Shift+Enter 换行，编辑题 Ctrl+Enter 提交。正文区、题卡标签与长计划小窗用同一套平滑滚动，小窗到底后滚轮交还正文。切题与多选重绘保留未提交草稿。逐题可跳过；关闭卡片时已答内容照样交回模型（`closed`），只有一题都没答才是取消。调用展开后按题号列出题目，答完的题在题干下贴选中的选项文案（自定义输入贴原文），未答/跳过各自标明。
- 等待态常驻输入卡上方，阶段优先级退避 → 压缩 → 工具 → 正文 → 思考 → 预热/空窗；预热期三句轮播，回合内空窗只说「正在处理」；静默 2 秒补「本轮已 N 秒」。时间线尾部的等待占位行只在等首 token 时出现，条件是最后一行是用户消息且没有任何一行在流；它报时的时候状态条不再重复同一个数字。
- 提示音：完成/出错/等待输入三类，默认完成与出错开、音量 0.6；会话完成 8 秒、全局 1.5 秒冷却；出错按边沿、等待输入按批去重；「仅失焦提醒」在前台静默。
- 跨项目会话使用各自 cwd；运行时发送键变中断，保留草稿并禁用模型切换与历史修改。Split Send 菜单支持 steer / follow-up / 中断，排队卡可撤回或丢弃。
- 继续生成：上一轮是瞬态失败、输出被截断，或换模型/供应商后可能恢复的失败（配额、余额、凭据、模型不存在、上下文超限）后，草稿为空、没有排队的用户消息时，发送键变「继续生成」。点它不新增提问，先落一条空的隐藏 custom message（`piweft-continue`）当新回合的准入标记；时间线上只留一行「已请求继续生成」，失败那轮保持独立，半截回答不会被下一轮挤进过程组。请求参数、内容过滤、证书校验失败不接，重跑不会变好。主动中断总能继续：正文与思考一起重放接着写；连思考都没有、只剩半截工具调用时按重提跑一轮，不新增用户提问；工具批次已落盘时模型接着处理结果。配额/余额这类不自动重试，可换模型后点继续，省掉手打一条「继续」。排队中的注入上下文（子代理回报、关联会话消息）不拦继续，随本次请求一起送出。有草稿、有待发附件、有排队的用户消息或编辑重发未决时不接管主按钮；空草稿回车仍不动作。
- Markdown 链接只放行 http/https；编辑器优先 `$VISUAL` / `$EDITOR`；HTML 导出无脚本且自包含。

### 历史思考耗时

桌面以 `recordInitialThinkingLevel: false` 打开会话，不追加条目或改 mtime。标准 pi 会话没有独立思考计时字段，`durationMs` 是整次回复耗时，不能据此推测思考耗时；`firstTokenMs` / `streamingDurationMs` 口径见 [性能](02-performance.md)。

## Linux PRIMARY 与图片剪贴板

- Linux 下选中的正文、Markdown、代码/工具输出和输入框文本自动发布到 PRIMARY；中键在可点击位置插入，不自动发送，可撤销。普通 Ctrl+C/V 走 CLIPBOARD；密码框不发布。
- PRIMARY/CLIPBOARD 由 MewUI 的 X11 宿主进程内管理（复用主连接与隐藏窗口，大文本按 ICCCM INCR 分块；退出时 CLIPBOARD 交给剪贴板管理器，Wayland 下优先 `wl-copy` helper）。应用只把 Markdown 与终端选区和终端粘贴接到 `PlatformServices.PrimarySelection`；文本框的中键粘贴走 MewUI 原生路径，只发布用户手势产生的选区，`Gtk/EnablePrimaryPaste=0` 时关闭中键粘贴。
- 图片粘贴：剪贴板有图片就作为附件，否则交回文本粘贴；右键「粘贴」走同一命令；预览可「复制图片」。
- 解码统一用 MewUI `ImageDecoders` / `ImageSource.CopyPixels`；Windows DIB↔PNG 为纯托管最小实现。

## 外部会话导入

`pi import` 与桌面「导入外部会话」共用 `src/PiWeft.CodingAgent/Import/`。

| 来源 | 根目录 | 形态 |
|---|---|---|
| Claude Code | `~/.claude/projects/<slug>/<sessionId>.jsonl` | user/assistant + content 块 |
| Codex CLI | `~/.codex/sessions/<Y>/<M>/<D>/rollout-*.jsonl` | session_meta + response_item，兼容旧 event_msg |

- 列举只读头部（每文件 ≤256 KiB，单来源 ≤500 条），导入时才逐行全量读取。
- `tool_result` 还原为 pi `toolResult`；一个 `tool_use` 收尾一条助手消息，保证调用/结果相邻；跳过 `isSidechain` / `isMeta`；保留模型、用量、时间戳。
- 同目录临时文件 + rename 原子落盘；链尾追加 `piweft-import` 标记（不能 `parentId: null`，否则叶子断链）。
- 重复导入产生新会话，不覆盖；只读源库，不写回；无 SQLite 依赖（不支持 OpenCode/ZCode/Cursor/Kimi）。

## 扩展宿主

`src/PiWeft.CodingAgent/Extensions/`。一个扩展 = 一个 Jint 引擎 + 专属线程；注册与回调都投递到该线程。

- 发现 `<agentDir>/extensions` 与受信项目的 `.pi/extensions`（`.js/.mjs/.cjs`、`.ts/.mts/.cts/.tsx`，排除 `.d.ts`）；显式 `-e` 与 `settings.extensions` 不受信任门控；同一路径只加载一次。
- `settings.extensions` 的 `!glob`/`+path`/`-path` 过滤发现结果（`!` 只实现 `*`/`**`/`?`，不支持字符类）：全局按「排除 → 包含 → 排除」、项目最后一条匹配覆盖，与 pi 的 package-manager 一致。停用的扩展仍出现在设置页，只是不进宿主。
- 内置扩展是原生实现；`-builtin:mcp`/`-builtin:llama.cpp`/`-builtin:codemode`/`-builtin:tool-search`/`-builtin:subagent` 分别关掉 MCP 连接、`/llama`、codemode、`tool_search` 与子代理委派；`+builtin:context-fold` 打开上下文折叠（默认关闭，见 `docs/06-context-fold.md`），`+builtin:browser-user` 打开浏览器工具（默认关闭，见 `docs/07-browser-use.md`），`+builtin:computer-user` 打开桌面操作工具（默认关闭，见 `docs/08-computer-use.md`）。设置页开关写 `settings.json`，改动在新建会话或重启后生效。
- 桌面设置页另列「桌面内置扩展」：只列已移植的 PiDeck `pi-deck-*`（去 `.ts` 后缀），随应用提供、不写 `settings.extensions`，开关只读。
- `tool_search` 与 pi 的 `builtin:tool-search` 一样默认不启用；CLI 默认 4 个工具，桌面默认保留它。MCP 或扩展声明 deferred 暴露的工具时自动补进声明，`deferred` 工具消失后自动补的条目也摘掉。显式 `-tool_search`、纯名字 `defaultTools` 替换或 `--exclude-tools` 关掉时不再自动补；`-builtin:tool-search` 直接禁用它。
- 「Agent 设置」的工具清单是整份目录：被 `settings.extensions` 挡住的内置扩展仍列在「内置扩展工具」里，名字压暗并提示原因；已写在 `defaultTools` 里的同样压暗，计数只算真会加载的工具。
- 注册面：`pi.on`、`pi.registerTool`、`pi.registerCommand`、`pi.registerFlag`/`getFlag`、`pi.ui.*`。未知 `--flag` 交给注册者，无注册者时报错退出 2。
- 事件：实际派发 `session_start`、`session_info_changed`、`session_shutdown`、`tool_call`、`tool_result`、`before_agent_start`、`agent_start`、`agent_end`、`turn_start`、`turn_end`、`message_start`、`message_end`、`tool_execution_start`、`tool_execution_end`、`model_select`、`thinking_level_select`；`session_start`/`session_shutdown` 带 `reason` 与 `previousSessionFile`。`message_update`、`tool_execution_update`、provider/context 类事件尚未派发。
- 事件处理器可返回对象；返回值合并进 payload，与就地改写等价。`before_agent_start` 提供可变的 `systemPromptOptions.sections`，返回的 `systemPrompt` 覆盖整段提示词，返回的 `message` 作为隐藏 custom message 跟在用户消息后进入本轮并落盘。只改 `sections` 时改动以中段 system 发出，开头提示词保持逐字节不变（模型声明 `supportsMidConvoSystemMessages` 且协议能就地渲染时，Anthropic/OpenAI 各协议就地发；其余折成末尾的 `system-reminder` 用户消息，Bedrock Converse 要求严格交替，只能拼回开头：章节按名覆盖，工具增删合并成完整工具集）。首条提示词按 pi 的章节顺序组装，含 `model` 章节（`You are powered by the model …`）。首次请求后开头提示词冻结：工具、模型、cwd 等章节的变化也写成中段补丁，head 逐字节不变。中段 system 发出去就落盘，只带与已落盘状态不同的章节与工具增删，内容没变就不发；压缩检查点的 system 靠正文非空与补丁区分。首条 system 的工具声明冻结成初始全集，增删与改定义以中段 system 的差量发出（同名但描述或 schema 变了算删再加）；声明 `supportsMidConvoToolChanges` 的 Anthropic 模型把请求级工具列表固定成初始声明加一个永不激活的占位工具，增删以 `tool_addition`/`tool_removal` 块挂在尾部 system 上。
- 沙箱无 `fs`/`net`/`require`/动态 import；出口只有显式 `__pi*` 宿主函数，桥一律 `ClrFunction`（AOT 无警告）。
- 扩展的 `tool_call` 钩子排在安全门之前，但放行的调用仍过档位检查；内置工具优先于同名扩展工具。
- `/reload` 重建宿主；注入的宿主生命周期归注入方；并表从内置基线重建。单个扩展抛错只记自身诊断；卡死扩展 10 秒切断。
- 限制：TypeScript 需构建期转译；自定义 renderer 与 `ctx.executeTool` 未接。ESM 与异步处理器已支持；`message_update`、`tool_execution_update` 与 provider/context 类事件尚未派发。

## Git 远端同步与 stash

`GitWriter` 覆盖 fetch/pull/push/stash，全部用 `ArgumentList` 传参；以 `-` 开头的名字拒绝，stash 引用只收 `stash@{n}`。本地命令 30 秒、网络 120 秒超时，stdout/stderr 并发读。

- pull 只用 `--ff-only`：没有冲突界面，不能快进就让用户去终端。
- 首次推送自动建跟踪：只有一个远端用它；多个远端有 `origin` 用 `origin`；都没有则不猜。分离头指针拒绝。
- 无远端/无上游时按钮变灰并说明原因。
- 网络操作设 `GIT_TERMINAL_PROMPT=0`，避免等待密码。
- 所有 git 子进程钉住 `LC_ALL=C`/`LANG`/`LANGUAGE`，分类表按英文特征串匹配；原始输出留在 `GitResult.Detail`。
- 未跟踪文件 diff 不走 `git diff --no-index`（Windows 无 `/dev/null`），自行合成整份新增的 unified diff。
- 状态读取用 `--porcelain=v1 -z`（原始 UTF-8、无引号）；改名条目按 `R`/`C` 多消费原路径字段。中文/空格/emoji/换行/改名路径有回归测试。
- 分离头指针归一为空分支名并置 `Detached`，不出现在分支下拉。
- 面板三段：分支栏、「更改」区（提交框 + AI 摘要 + 改动树 + diff）、折叠「更多」（stash、隔离副本、提交摘要设置、无远端提示）。改动按「合并冲突/已暂存/未暂存」分节；目录链合并为一行，可整树暂存/取消暂存。
- 放弃更改：文件 / 目录 / 未暂存整节都有入口，确认后先 `Checkpoints.Create("before-discard")`，再 `git restore --worktree` 已跟踪文件、`git clean -f -d` 未跟踪文件；检查点建不出来就中止（不可撤销的动作要有一份能恢复的快照）。已暂存的那一侧不丢；未跟踪项里套着仓库时拒绝并说明（clean 会静默跳过或整棵删掉）。未暂存的改名按 git 的 `D old + ?? new` 两条一起放弃。
- 冲突节可「标记为已解决」（`git add`），文件、目录与整节各一个入口；解决完才能在面板里提交。
- 自动刷新：签名向上找包含 cwd 的 `.git`（会话在仓库子目录里也生效），读取在线程池；面板可见时每 2 秒比对仓库签名（`HEAD`/`index`/`packed-refs`/`refs/**` 的 stat，不启动 git），`git status` 之后才记签名（status 自己会重写 index）；窗口回到前台与回合结束（流式→空闲边沿）各刷一次；提交框有焦点时自动刷新让路。
- stash 提供「应用（保留条目）」与「弹出」两种，都按行传入 `stash@{n}`（不是永远作用于最近一条）；隔离副本列出 `git worktree list` 的非主工作区，可打开目录、在新会话中打开或删副本（保留分支）；目录已丢失的登记只显示「清理残留记录」（`git worktree prune`），不删分支；「+」在面板内新建副本：分支名必填、基线默认 `HEAD`、目录落在 `<agentDir>/worktrees`，分支名/基线/路径三个参数在 `WorktreeAdd` 收口校验（以 `-` 开头的分支名与相对路径直接拒绝），同名分支或目录映射成「已存在」的提示。提交详情可复制全哈希。
- AI 提交摘要读暂存区 diff（≤8000 字符），默认跟随会话模型/思考档，可在设置固定；模板用 `{diff}` 占位，空则回退内置 Gitmoji 模板。输出剥掉围栏/前缀/引号；失败按原因内联提示，原始错误进展开条；进度按 90 秒上限爬升。
- 网络操作后台执行，完成后回 UI 线程；暂存与 `git init` 仍同步。推送/拉取徽标显示 ahead/behind，只在该方向有差异时出现。
- 面板按节独立宿主，选行只换 diff、折叠只重画改动树、展开提交只重画图；行的显示内容不参与命中，避免悬停叶子频繁切换。
- 四节可折叠、可拖高（6 DIP 命中，正文最小 60 DIP，三节合计 ≤ 面板六成），状态按仓库写入 `desktop.json` 的 `gitPanes`。拖动量按「按下时的窗口坐标 + 当时高度」换算绝对值，不能用增量累加。
- 源代码管理图：`git log --all --topo-order -n40`（排除检查点与 stash），最多 8 条泳道；引用筛选、刷新、加载更多各自失效缓存；提交详情按 hash 缓存。
- 比较更改：`git diff base...target` + `rev-list --left-right --count`，只读本地仓库；点击文件把三点 diff 送浮层。
- 审查层与已看：仓库根 `.gitattributes` 优先（`piweft-review-layer=test|interface|implementation`，`linguist-generated` 归测试，后行覆盖前行，带 `!` 的行跳过），未命中再按路径分层（测试目录/后缀、快照、锁文件 → 测试；清单、项目文件、接口定义 → 接口；其余 → 实现）；下拉筛选不读文件内容。行首圆圈与「已看 x/y」；分支间比较的标记按 `仓库|baseHash|targetHash` 存 `desktop.json`（最多 24 对、每对 500 条），工作区范围不落盘，换结果清空内存；审查层按仓库记住（最多 24 个仓库）。
- 一键提交：没有暂存但有改动时，提交框下方给「全部暂存并提交」，确认后 `git add` 全部再提交；有冲突直接拒绝（避免把冲突标记标成已解决）。
- 提交操作：提交详情里的菜单提供 `git revert --no-edit`、`git cherry-pick` 与 `git reset --soft`，只接受完整对象名（40/64 位十六进制），合并提交的 revert/cherry-pick 不猜主线直接置灰；失败照常走 `GitFailure` 分类。
- 写操作收口：所有带路径的 git 调用设 `GIT_LITERAL_PATHSPECS=1`（文件名里的 `*?[` 不再当通配符）；副本删除校验路径与分支并补 `--`；unborn 分支的取消暂存退回 `git rm --cached`；子代理应用 patch 前确认并打 `before-apply` 检查点。
- 多仓库：会话目录向下最多 4 层扫 `.git`（目录或 gitfile，含 submodule），跳过 node_modules/dist/build/target 等依赖与产物目录、隐藏目录与重解析点；根仓库在首位，单仓库不显示切换器。
- 审查入口：命令面板「审查当前改动」把只读审查提示词追加进输入框（P0-P3、最后给提交结论），不自动发送；配合比较节的审查层与已看标记，人工与 agent 两条审查路都齐。
- 交接简报：命令面板与会话页签菜单复制一页 Markdown（目标、计划、待办、分支与未提交清单、本轮工具改动、子代理、最近三条用户消息与最后一条助手正文），git status 在线程池读，正文有长度上限。
- 比较的目标可选「工作区（含未提交）」：基准与 HEAD 先取 `merge-base` 分叉点，再 `git diff <fork>` 取分支提交与未提交改动，未跟踪文件由 `ls-files --others --exclude-standard` 补在末尾（字母 `?`，没有行数），单文件补丁走 `git diff <fork> -- path`，未跟踪仍是合成整份新增。结果缓存在比较节里，改完工作区点「比较」重读；读取仍在线程池。
- 冲突与分叉不假装能处理：`--ff-only` 失败、push 被拒、stash 冲突都只给「去终端解决」的指引。

## 配置管理与安全边界

| PiDeck | 行为 | 本端口 |
|---|---|---|
| `ModelsTab` | 供应商/模型编辑、复制、导入导出、保留高级字段 | `ConfigurationView.Forms.cs`、`ConfigurationModels.cs` |
| `AuthTab` | API Key 与 OAuth 分开 | 同一供应商合并两种方法；API Key 表单按供应商生成字段，覆盖 OAuth 前确认 |
| `McpTab` | 全局/项目、enabled、stdio/HTTP，保存不启动 | `ConfigurationView.Mcp.cs` |
| `piConfigFileStore` | revision、未知字段、原子替换、外部修改冲突 | `ConfigurationStore.cs` |
| `ConfigManager` | 配置领域与视图分离 | `ProviderProbe`、`RemoteModelCatalog` |

- 设置分系统设置/配置管理；自定义供应商支持新增、编辑端点/协议、复制、删除、导入 JSON、脱敏导出；模型字段补丁保留 `headers`/`cost`/`compat`。
- 模型表单可选该模型支持哪些思考档位：勾选写 `thinkingLevelMap`（关闭 off..high 写 `null`，xhigh/max 勾选后写同名值，已有非恒等 wire 值保留），列表行摘要显示 `off → high`；保存后重新选择该模型时按新档位生效。
- 「拉取远程模型」按协议先试 `/v1/models`，失败回退 `/models`；Anthropic 不重复 `/v1`，Google 补 `/v1beta`。Google 的 `nextPageToken` 与 Anthropic 的 `has_more`/`last_id` 按官方游标翻页（上限 20 页、总 30 秒、共 4 MiB，游标重复或无效直接报错，不返回半份目录）；`data`/`models` 数组与按 id 键控的 `models` 对象都认，容量读 `limit.context`/`limit.output`、`max_completion_tokens` 等别名。配置省略 `api`/`baseUrl` 时按内置目录补全并展开 `{ENV}`；请求带供应商 `headers`，key 走会话语义相同的凭据链（models.json 内联值、auth.json 的 credential env/命令/OAuth access token、provider 环境变量）。项目范围未受信任时拒绝拉取；HTML 拦截、非 JSON 与超限响应给出可排查的原因。拉取后在面板里搜索、全选或逐条勾选要保存的模型（已配置的条目只读），保存只写入所选条目；端点实报的容量/推理/模态/思考档写入新模型，端点没声明的能力按内置目录补空；Anthropic/Mistral 的 capabilities 与 Google 的 `predict` 图像模型也纳入解析；探测补过版本段时把 `baseUrl` 写回配置。
- 认证：内置供应商目录（42 个）同时展示 OAuth 与 API Key；API Key 支持遮罩输入、命令型凭据、`${VAR}` 模板、环境变量来源和供应商专属字段（Cloudflare 账户/网关、Vertex 项目/区域/ADC、Bedrock AWS 密钥）。保存 API Key 会替换同名 OAuth，必须在界面确认；删除会清掉 auth.json 条目但不动环境变量。Agent 设置含默认供应商/模型/思考档、自动压缩/重试；未修改的继承值不写项目覆盖。
- MCP：全局/项目配置、stdio/HTTP、参数数组、启停/删除，保留 env/headers；保存不自动重连。
- 源文件（模型、认证、设置、MCP、`usage-probes.json`）可显示、编辑和修复损坏文件；草稿独立于主题刷新，切页/重载/关闭均保护未保存修改。
- 文件读写限制在 agent 目录与固定项目 `.pi` 路径；认证不写项目作用域；读写 ≤2 MiB；只接受对象根节点并校验关键字段。
- 写入用同目录临时文件 + flush + 原子替换；Unix 新配置 0600；桌面写入有排他锁并检测 pi `.lock` 与 revision；不宣称与非协作编辑器事务互斥。
- 导出移除 API Key、认证字段、headers/env/OAuth 与 URL 查询/userinfo；不自动导出 auth.json。日志与诊断包不输出配置内容：凭据与异常原文先过脱敏再落盘或外发。
- 模型目录/Agent 设置只作用于新会话；已有会话不运行时替换。MCP 保存后需手动重连。

### 供应商认证

桌面复用 `PiWeft.Ai.Auth` 的 OAuth（与 `pi login` 同一套流程和 `auth.json`）：Anthropic（授权码）、OpenAI ChatGPT（回环）、Codex（设备码）、GitHub Copilot（设备码 + 企业域名）、xAI、Kimi、Meta、Radius（设备码）、OpenRouter（浏览器换取 Key）。面板实时输出日志，提取授权 URL/设备码，支持输入授权码/回调 URL、取消和重试；凭据由 `OAuthStore`/`CodexAuth` 原子写入全局 `auth.json`（Unix 0600），界面不显示 token。登录/退出后重建模型环境并推给所有标签页。

API Key 目录在 `ProviderAuthCatalog`，与 `pi login <provider> [oauth|api-key]` 共用同一份供应商事实：标准供应商一个 `key`，Cloudflare / Vertex / Bedrock 使用额外 `env` 字段或环境变量 marker。这些字段参与请求：Cloudflare 占位符由凭据 env 展开、网关令牌走 `cf-aig-authorization`，Vertex API Key 走 express 端点、ADC 读取凭据文件与项目/区域，Bedrock AWS 密钥参与 SigV4 签名。认证页把 OAuth 与 API Key 合并成一行，显示已保存 / 环境变量 / 命令型 / 外部凭据 / 未配置与过期状态；内置 API Key 目录覆盖 42 个供应商（`openai-codex` 只有 OAuth），自定义 auth.json 条目也能编辑或删除。API Key 面板不回显已保存密钥，留空表示保留；覆盖 OAuth 前必须确认。

- Qwen Token Plan 拆成 Team / Individual 两组网关与模型清单，新变量 `QWEN_TOKEN_PLAN_TEAM_API_KEY` / `..._TEAM_CN_...` / `..._INDIVIDUAL_...` / `..._INDIVIDUAL_CN_...` 优先于旧的 `QWEN_TOKEN_PLAN_API_KEY` / `..._CN_...`，旧变量继续可用。

### 供应商请求头与会话亲和

- OpenCode / OpenCode Go：所有请求补 `x-opencode-session`（当前会话 ID）与 `x-opencode-client: piweft`；显式同名头优先，缺失会被网关 400。
- 会话亲和：按模型 `compat.sendSessionAffinityHeaders` / `sessionAffinityFormat` 发送 `x-session-id`、`session_id`（Completions）或 `session-id`（Responses）、`x-client-request-id`、`x-session-affinity` 的子集；OpenRouter 默认 `x-session-id`。
- GitHub Copilot：静态目录头之外，补 `X-Initiator`、`Openai-Intent: conversation-edits`，含图片补 `Copilot-Vision-Request: true`；Anthropic 代理用 Bearer + `anthropic-dangerous-direct-browser-access`。
- Claude OAuth：Bearer + `claude-cli/2.1.322` UA、`x-app: cli`、浏览器直连标记、`claude-code-20250219,oauth-2025-04-20` beta，并在 system 首块注入 Claude Code 身份提示。自适应思考、`supportsTemperature`、错误工具结果图片后置、会话级严格工具降级与 message thread 续聊已接入。工具声明默认带 `eager_input_streaming`，不支持时退回 `fine-grained-tool-streaming` beta；`allowEmptySignature` 保留空签名 thinking 块；中段工具块配 `inline-tools` beta，thread 模式配 `message-threads` beta。
- OpenAI 兼容端点：`maxTokensField` 决定 `max_tokens` / `max_completion_tokens`；OpenRouter 的 Anthropic 模型按 `cacheControlFormat: anthropic` 透传 `cache_control` 断点（首条 system、最后一个工具、最后一条对话消息）；只支持追加工具变化的端点（`supportsMidConvoToolAdditions`）把折叠点前的声明放顶层、之后的工具走带 `tools` 的 system 消息。Responses 的 `supportsAdditionalTools` 把全部工具声明放进 input 的 `additional_tools` 项，后续增量项前带 pi 同措辞的增量说明，真移除用文本告知、同名重定义只算新增；只支持 tool search 的端点（`supportsToolSearch`）改用成对的 `tool_search_call` / `tool_search_output` 输入项，声明带 `defer_loading`，call_id 与 pi 的 `shortHash` 同算法；`zaiToolStream` 打开发起工具参数的流式（`tool_stream`），baseten 的 `chatTemplateArgs` 按当前思考状态展开后发 `chat_template_args`。
- provider 级 `headers`/`authHeader` 同时作用于内置、远程缓存与自定义模型，模型同名头优先；`authHeader: true` 追加 `Authorization: Bearer <key>`。
- OpenRouter `HTTP-Referer`/`X-Title` 与 TokenDance `X-App-URL` 不是功能必需；不伪造公共 app URL。

### 用量查询

配置在 `~/.pi/agent/usage-probes.json`（与 PiDeck 同构）：`providers` 由弹窗维护，`probes` 供手写，运行时按 `baseUrl` 合并。旧 `usage-queries.json` 只读兼容。默认关闭，需显式启用。超时预算覆盖整次探测（预检 + 所有候选 URL），失败也会沿用配置的自动查询间隔。

Sub2API 模板除网关 apiKey 的 `/v1/usage` 外，还用 `panelJwt` 查面板钱包余额（`GET {origin}/api/v1/auth/me`，取 `data.balance`）。JWT 的 `exp` 提前 60 秒视作过期，或 `/auth/me` 返回 401 时，用 `panelRefreshToken` 调 `POST /api/v1/auth/refresh` 续期一次并重试；上游轮转后的 token 对立刻回写 `usage-probes.json`（单次轮转，不落盘下次就废）。这两个字段不在弹窗里编辑，保存其它字段时原样保留。

内置候选：OpenCode Go、DeepSeek、OpenRouter、Kimi、Moonshot、SiliconFlow、智谱 GLM、Codex、xAI、Command Code、TokenDance、MiniMax、OpenDesign、通用 `/usage`。OpenCode Go 走 origin 下的 `/zen/go/v1/usage`；OpenCode Zen 的用量在 Console 预算接口，需要 workspace 凭据，暂不内置。结果统一为 `periods` / `balance` / `credits`。展示为进度条（≥90% 红、≥70% 橙）与剩余量；失败显示尝试过的 URL、HTTP 状态/超时与脱敏摘要。安全边界：不跟 3xx；仅 HTTPS 或本机 HTTP；内置候选按 host（可带路径前缀）匹配，用户 probes 仍按 `baseUrlContains` 子串匹配；跨域只允许内置官方地址；模型自定义头只回发供应商域；响应 ≤1 MiB；明细抹掉 Key 并截断 240 字符。

OpenDesign（Vela / AMR）的推理网关 `amr-link.open-design.ai` 没有额度端点，余额在控制面 `https://amr-api.open-design.ai/api/v1/wallet/balance`（`balanceUsd` 美元字符串）。那里只认 `vela login` 写进 `~/.amr/config.json` 的 `ck-` 控制键，推理用的 `sk-amr-` key 返回 401。因此 provider 条目 `apiKey` 填 `ck-…` 时直接用；填其它值或留空时读 `$AMR_HOME/config.json`（默认 `~/.amr`）里 profile（`AMR_PROFILE` / `VELA_PROFILE`，默认 `prod`）的 `controlKey`，`pendingLogin` 为真时视为未登录不借。借不到就退回原 key，让 401 出现在失败明细里。

### 工具调用安全门

配置为 `SecurityConfig`（总开关 + 默认档 + 档位表 + `sessionLevels`），入口 `ToolSecurity.Evaluate(tool, args, cwd)` 返回 `Allow`/`Ask`/`Deny`，挂在 `GuardedBeforeToolCallAsync`（直接调用、codemode 嵌套、MCP 工具唯一汇合点）。

| level | 行为 |
|---|---|
| `off`（默认） | 全部放行，不改变既有行为 |
| `standard` | 敏感文件读写拒绝；危险 shell 模式拒绝；目录不限 |
| `strict` | 在 standard 上增加工作目录边界：写入目录外拒绝，读取降级放行 |

- `ask` 在桌面与交互式 CLI 上给三选一：本次允许 / 本会话允许 / 拒绝。本会话允许按工具名记住，不跨会话也不落盘。没有审批人（RPC/print/守护进程）就拒绝；确认前先过路径边界与危险命令检查。
- 允许按工具名在本会话记住（不跨会话、不落盘）；会话覆盖写全局 `settings.security.sessionLevels`，不写项目设置。
- 只读全局设置；`level` 写错或缺失按 `off`。敏感路径解析符号链接真实路径；目录边界同样解析真实路径，`../` 与软链绕不过；Windows/macOS 大小写不敏感，Linux 敏感。空 `denyDirs` 条目丢弃（空目录会被当成 `/`）。
- 危险命令表只收不可逆动作（删除根/家目录、`mkfs`、写块设备、fork bomb、关机、提权、Windows `format`/`rd /s /q`）；日常 `cp`/`mv`/`npm install`/`git commit` 在 standard 仍放行。
- 不覆盖 MCP 与自定义工具（无可判定路径），bash 只按命令文本匹配。
- 入口：设置 → 运行 → 安全门（总开关、默认档、档位编辑、自定义档、会话覆盖）和输入框 shield 按钮；改动即时写盘并推给会话。

## PiDeck 私有名字与互通契约

`pi-deck-*`、`__PI_DECK_*`、`[PI_DECK_*]` 是 PiDeck 内置扩展的私有标识，不是 pi 的协议。把 `customPiPath` 指向本端口时，PiDeck 仍会 `--extension` 注入这些 `.ts`，而本端口只跑 JS，功能由原生实现接管；PiDeck 的渲染层与历史读取器只认这些名字，因此它们是互通契约，集中声明在 `src/PiWeft.CodingAgent/Compatibility/PiDeckProtocol.cs`。

| 名字 | 用途 | PiDeck 读取点 |
|---|---|---|
| `__piDeckBatchAsk` / `__piDeckBatchAsk__` | `ask_question` 批量信封与哨兵 placeholder | `feishu/AskCard.ts`、`pi/extensionUiGate.ts` |
| `pi-deck-todo`（custom 条目） | v3 待办快照：`version/activePlan/previousPlan/nextPlanId/nextTodoId` | `pi/SessionHistoryReader.ts`、`ipc/sessionIpc.ts`、`pi/AgentManager.ts` |
| `pi-deck-todo`（widget key） | 待办 widget，首行 `[[pid:todo-plan:<leafId>:<planId>]]` | `components/session/SessionTodoStrip.tsx`、`agentTodoParser.ts` |
| `pi-deck-todo-brief` | 压缩后补注的不可见消息 | todo 扩展的补注判定 |
| `pi-deck-plan-mode`（custom 条目） | `enabled/todos[].step,text,completed/executing` | plan 扩展 `session_start` 恢复执行态 |
| `pi-deck-plan-todos`（widget key） | 计划草案/进度 widget | `SessionTodoStrip.tsx`、`ComposerComponents.tsx` |
| `submit_plan`（工具） | 结构化计划提交：`steps[]`；只在计划模式声明，普通模式与子代理不注册 | 无对应，PiWeft 自有扩展 |
| `[PI_DECK_PLAN_NEXT]` | 计划确认选单标题前缀 | `renderer/src/utils/askUi.ts` |
| `pi-deck-plan-execute` / `pi-deck-plan-complete` | 执行指令与完成消息（可见 custom message） | 无按名过滤；沿用只为让 PiDeck 会话历史保持同一形态 |
| `pi-deck-goal-mode`（custom 条目） | `enabled/phase/objective/roundsStarted/maxGoalRounds/blockReason`；objective 只在变化时写 | goal 扩展 `session_start` |
| `pi-deck-goal`（widget key） | 目标进度 widget：首行 `phase · n/m`，第二行目标，阻塞原因第三行；完成不出现 | `components/session/SessionGoalStrip.tsx`、`parsePiGoalWidget` |
| `__PI_DECK_PLAN_MODE__` / `__PI_DECK_GOAL_MODE__` | composer 注入的模式标记，正文即指令/目标 | `shared/composerModeMarkers.ts` |

- ask 信封的答案在 0.12 增加 `skipped:true`；用户答了一部分后关闭卡片时返回 `{cancelled:true,answers:[...]}`，已答内容有效、未答题目按未作答处理。结果文本逐题列出 `(未作答)` 与 `(用户跳过，未作答)`，details 带 `closed:true`。
- 关联会话三个工具由 `pi-deck-linked-sessions.ts` 定义；`start_session` 支持 `proposal_id` 启动已登记提议，结果同时给 `sessionId`/`session_id` 与 `proposalId`/`proposal_id`（PiDeck 卡片读 camelCase）。关系与提议存 `<agentDir>/linked-sessions.json`，形状对齐 `shared/types/linkedSessions.ts`。
- 形状比名字更容易漂移：PiDeck 的待办快照从 v2 变到 v3。名字对、字段错的表现是「静默不显示」，`tests/PiWeft.CodingAgent.Tests/PiDeckProtocolTests.cs` 逐条断言字面量与字段名。
- 纯内部名字不借前缀：目标续轮消息角色是 `piweft-goal-continue`，继续生成的空标记是 `piweft-continue`，都以 `display:false` 的 custom message 落进会话。
- 升级 PiDeck 时检查：`resources/extensions/pi-deck-*.ts` 的条目/widget 形状、`src/renderer` 的 key 表、`src/main` 的 `customType` 过滤。改名或改形状要同步 `PiDeckProtocol` 与形状测试。

## PiDeck 宿主通道

PiDeck 用环境变量把宿主能力交给 pi；把 `customPiPath` 指向本端口时这些通道要能接上，否则对应功能在切换后静默消失。

| 变量 | PiDeck 侧 | 本端口 |
|---|---|---|
| `PIDECK_SECURITY_CONFIG` / `PIDECK_SESSION_ID` | 策略快照 `security-policy.json` + 会话 id | 读快照映射成 `SecurityConfig`（档位、工具动作、路径边界、危险命令），按会话 id 取覆盖；坏快照按 off 放行 |
| `PIDECK_MODEL_TRACE_URL` / `PIDECK_MODEL_TRACE_TOKEN` | 回环端点，`POST` 请求/响应帧 | 请求体发出前推 `kind:"request"`（1.5 MB 头部截断），响应头到达推 `kind:"response"`，按到达顺序配对；最多 4 条并发，2 秒超时，失败只丢这一条 |
| `PIDECK_AUTO_SESSION_TITLE` | `1` / `0` | 为 `1` 时在首轮结束后给空白会话自动命名：先 `setStatus("pideck:auto-title", 标题)` 再改名，PiDeck 只认紧邻的那次 `session_info_changed`；手动改名取消自动命名 |
| `PIDECK_LINKED_SESSIONS_URL` / `PIDECK_LINKED_SESSIONS_TOKEN` | 关联会话端点 | 本端口原生实现三个工具，不读这两个变量 |

- 自动标题的旁路请求用独立 Context（只带标题 system prompt 与首条用户/助手文本），30 秒预算、最多两次（第二次升输出预算），失败只是本轮不命名。只命名空白会话；`/命令` 开头的输入不参与；只插模板/技能的消息直接用块标签当标题。
- 导出 HTML 把工具输出里的 ANSI 转成内联样式、OSC 8 超链接转成 `<a>`（只放行 http/https/mailto），其余转义序列丢弃；与 pi 1.5.2+ 的 `ansi-to-html.ts` 同义。

## 启动迁移、CLI 与网络

### 启动迁移

| 迁移 | 行为 | 失败 |
|---|---|---|
| 凭据 | `oauth.json` 与 `settings.apiKeys` 并入 `auth.json`；`oauth.json` 改名 `.migrated`，settings 删除 `apiKeys` | 只警告，不删来源、不写 auth |
| 会话落点 | agent 根 `*.jsonl` 按头部 cwd 移入 `sessions/<编码 cwd>/`；重名保留两份 | 单文件警告 |
| 资源目录 | `commands/` → `prompts/`；项目级仅受信时执行 | 警告 |
| 会话格式 | v1 补 id/parentId、`firstKeptEntryIndex`→id；v2 `hookMessage`→`custom`；原子回写 | v3 逐字节不变；`--export` 不落盘 |
| settings 旧键 | `queueMode`→`steeringMode`、`websockets`→`transport`、`retry.maxDelayMs`→`retry.provider.maxRetryDelayMs` | 无法识别按未设置 |
| 扩展路径 | 用户级相对 `agentDir`，项目级相对 `<cwd>/.pi`，`-e` 相对 cwd | 原样保留，加载期报不存在 |

`AgentMigrations.Run` 由 CLI/桌面启动时调用，幂等。

### 命令行与网络

- `--agent-dir <dir>` 等价于 `PI_CODING_AGENT_DIR`，在日志、设置与子命令分发之前生效；`--` 之后的同名文本不当开关。
- `--version` 报告**兼容的 pi 版本**（`1.12.0`），不是 RPC 契约版本：PiDeck 拿它做功能门槛与更新比较，报契约版本会让它一直提示升级到用不上的 npm 包。RPC 契约版本（`1.3.0`）留在 `/changelog` 与 `--bug` 报告里。
- `--offline` / `PI_OFFLINE=1` 跳过模型目录刷新、包更新和启动目录拉取；显式登录、安装与对话照常。
- `pi update` 在 NativeAOT 构建里提示用发行页更新本体；`pi update --extensions` 更新包并报告 npm 版本或 git commit 变化；`--all` 同时提示本体与更新包。
- 未知长选项按 `--flag=value` / `--flag value` / 布尔 `--flag` 收集，交给扩展；无人注册报错退出 2。短选项立即报错。
- `-e/--extension`、`-ne/--no-extensions`、`--theme`、`--skill`、`--prompt-template` 已接线；`--use-theme`、`--tui-mode`、`--autocomplete-max-visible` 只提示一次。
- `settings.httpProxy` 与扩展键 `settings.httpProxyBypass`、`settings.httpProxyDirect` 只读全局。桌面系统设置「网络代理」有跟随系统环境、自定义代理、强制直连三态，可配置、测试、清除并即时生效：自定义代理只接受 `http://`/`https://`（缺协议自动补 `http://`），写入 `HTTP_PROXY`/`HTTPS_PROXY` 及其小写形式并设置 `PIDECK_PI_PROXY_SCOPE=model-only`，agent shell 不继承；绕过列表与系统 `NO_PROXY`/`no_proxy`、回环地址合并，回环与 `*.localhost` 始终直连。强制直连覆盖代理地址，清空 `HTTP(S)_PROXY`/`ALL_PROXY`（大小写）并写 `NO_PROXY=*`，系统与环境代理都不生效。`PI_SHARE_VIEWER_URL` 覆盖 `/share` 查看器。
- 显式超时只覆盖等响应头；`httpIdleTimeoutMs` 兜底响应体/错误体，按读取续期，一个流一个定时器。错误体另限 1 MiB。用户中止 → `aborted`，空闲超时 → `error` 且可重试；`SseParser` 的取消必须转异常，避免把半截流当正常结束。
- `settings.transport` 目前只影响 Codex responses；写错收敛到 `auto`。OpenCode 会话头覆盖压缩、摘要、缓存预热、探测与 Git 摘要。
- `/share` 只导出当前分支并在链尾追加 `pi.share`（系统提示 + 工具 schema）；优先 `gh gist create`，回退 `GITHUB_TOKEN`/`GH_TOKEN`；Radius 上传 ndjson。`/share --safe`、`/export --safe` 与 RPC `export_html` 的 `safe` 隐藏思考、工具结果与系统提示，抹掉常见凭据与工作目录；上传用的临时文件在 Unix 上 0600。
- `edit`/`write` 按规范化路径条带锁串行化；原子写入与会话头部补写跟随符号链接写目标，不替换链接本身。

## 虚拟模型 route

```json
{
  "providers": {
    "router": {
      "models": [{
        "id": "auto", "name": "Auto",
        "virtual": {
          "thinkingLevels": ["off", "high"],
          "route": "const t = ctx.modelRegistry.find('p', request.reason === 'retry' ? 'b' : 'a'); return { model: t, thinkingLevel: 'low', state: { reason: request.reason } };",
          "timeoutMs": 5000
        }
      }]
    }
  }
}
```

- `request`：`model`、`thinkingLevel`、`reason`（`user`/`continuation`/`retry`/`direct`）、`previous`、`failed`、`state`、`messages`。
- `ctx.modelRegistry`：`find`、`findOfType`、`getModelsOfType`、`getAvailableOfType`、`models`；只能路由到物理模型。
- 返回 `{ model: { provider, id }, thinkingLevel?, state? }`；`route` 可为源码字符串或 `{ "code": "...", "timeoutMs": 5000 }`。
- `state` 写成 `pi.virtual-model-state` 条目，按分支恢复；`direct` 请求不读写状态。
- 路由失败、目标非物理模型或超时 → 本次请求报错，不落回 `pi-virtual`。

## 剩余差距

| 编号 | 能力 | 状态 |
|---|---|---|
| PI-01 | JS/TS 扩展 | JS 可用（发现、`-e npm:`/`git:`、专属线程、工具/命令、会话/回合/消息/工具执行/模型等 16 个事件、flag、reload）；ESM 的 `import`/`export`、相对 import、`typebox` 与 `@earendil-works/pi-*` 宿主模块、异步处理器可用；流式 update 与 provider/context 事件、TypeScript 不支持 |
| PI-02 | 扩展 UI | 对话框与 setStatus/setWidget/setTitle/set_editor_text 已实现；扩展工具支持 `promptSnippet`/`promptGuidelines`/`outputSchema`/`exposure`/`namespace`/`executionMode`，`pi.registerPendingNamespace()` 与 `getPendingNamespaces()` 已接；`before_agent_start` 支持 sections 与注入 message；无自定义 renderer、无 `ctx.executeTool` 扩展入口 |
| PI-03 | 包管理 | 安装/列表/移除/更新已实现，npm/git 更新报告版本或 commit 变化；无自更新执行、依赖冲突治理与资源筛选界面 |
| PI-04 | 完整 TUI | 行式 REPL；缺多行编辑、`$EDITOR`、TUI 图片粘贴、补全、选择器、终端图片与完整键位 |
| PI-05 | codemode / tool_search | 已实现（含 worker 排队、`PI_CODEMODE_MAX_WORKERS`、检索 `$ref`、prelude lockdown、`api()`、系统提示 `codemode` 章节、pending 命名空间与大小写/标点不敏感成员解析）；余项只有顶层 `arguments`、titled 类型复用等轻微差异 |
| PI-06 | MCP 高级运行时 | OAuth/PKCE/客户端凭据、`callbackUrl`、`clientRegistration` 的 `auto`/`dcr`/`cimd`、与 pi 共享 `mcp-auth.json`、401 重放、HTTP 通知、瞬时故障重试、`mcp.log`、后台并行连接与首轮 direct 等待、direct 工具的参数名可声明性降级、宿主退出时杀 stdio 进程树已覆盖；缺跨进程刷新锁 |
| PI-07 | 认证 | OAuth + API Key 全覆盖；桌面与 `pi login` 共用供应商目录，支持 Cloudflare/Vertex/Bedrock 多字段与凭据 env；缺 AWS 配置文件/实例元数据链、OIDC/SSO、多账号 |
| PI-08 | 动态模型目录 | 远程刷新、离线缓存、账号目录（Radius 解析 models/decision/images 与 defaultModel；OpenRouter 按 key 过滤 chat 并保留 image/classifier 与目录元数据）、条件请求、6 小时节流、scoped refresh 按 provider 节流与并发 generation 代际、内嵌 catalog `generatedAt` 旧缓存校验、Copilot/OpenAI OAuth 凭据级模型过滤已实现；缺账号能力同步与增量合并 |
| PI-09 | 高级模型运行时 | 虚拟模型、cache warming、samplingParams、Codex WebSocket、生图/分类已实现（图像含 Radius 的 `pi-image` 与 OpenDesign 的 `opendesign-images`（任务式轮询，含参考图 uploads/commit）；分类含 `pi-decision`）；缺扩展注册 route、连接复用、生图入口 |
| PI-10 | 资源/主题 | 发现、解析、热重载已实现；缺资源编辑界面与包筛选可视化 |
| PI-11 | 项目信任 | 已实现 |
| PI-12 | 行内 shell 与环境变量 | 已实现 |
| PI-13 | powershell 工具 | 已实现：全平台都在工具目录里、默认不启用，非 Windows 执行时返回 pi 原文 `The powershell tool is only available on Windows.` |
| PI-14 | CLI 键位 | 未实现 `keybindings.json` |
| PI-15 | 斜杠命令 | `/copy`、`/import`、`/share`、`/bug`、`/llama`、`/settings` 已实现 |
| PI-16 | 子工具账本 | `nestedCalls` / `parentToolCallId` 尚未产出 |
| PI-17 | 分类器方言 | `openai-decisions`、`typesafe-system-one`、`cloudflare-workers-ai-system-one` 已实现；缺其它供应商的私有分类协议 |
| PI-18 | 网络细项 | Codex `websocket-cached` 复用、zstd/continuation；AWS ambient 链 |
| PI-19 | Google AI Ultra | 内嵌目录不收录 `google-ai-ultra`：pi 把它排除在 `builtinProviders()` 之外，接入需要应用自注册的 Google `Desktop app` OAuth 客户端、DPoP 与 `google-interactions` SSE 协议，PiWeft 没有应用客户端可配；目录下载若带回该 provider，模型会因缺少 auth 条目而无法选用 |
| D-01 | 问询/待办/计划 | 已实现，含计划步骤跟踪（`Plan:` 解析、`pi-deck-plan-todos` 进度、`[DONE:n]`、执行确认选单）与目标模式（自动续轮、`GOAL_COMPLETE`/`GOAL_BLOCKED`、轮次上限、桌面目标条）；缺独立后台 Ask 工作流 |
| D-02 | 文件工作台 | 导航、编辑、汇总、diff 已实现；缺多文件标签、草稿本、跨行块注释、内嵌浏览器 |
| D-03 | 内置终端 | MiniPty 与主要 VT 行为；缺 Windows/macOS 实机回归、完整 VT100、多标签、快照回放 |
| D-04 | Git 工作流 | 暂存/放弃/提交/分支/图/比较（含工作区范围与审查层）/revert/cherry-pick/soft reset/多仓库/远端/stash/隔离副本已实现；缺 rebase 交互、hard/mixed reset、多远端 |
| D-05 | 检查点 | 快照/概览/恢复已实现；缺与回合关联、恢复后清理未跟踪文件、分页、按范围回退 |
| D-06 | 配置深度 | 连接测试、远程目录（含协议回退与实报参数）、价格、订阅 OAuth 已实现；缺供应商迁移、收藏/排序、专用目录、多账号 |
| D-07 | 用量 | `usage-probes.json`、三种形态、多窗口、自动查询、失败明细已实现；Sub2API 面板 JWT 余额与 refresh token 轮转回写已接入；桌面「使用统计」按本地会话聚合日/周/月/全部区间、按模型堆叠的趋势、模型/供应商/项目占比、可下钻的活动热力图、费用三态（实记/估算/未知）与缓存节省；缺火山 AK/SK |
| D-08 | 技能/插件生态 | 资源发现与资源页；缺商店、中文提示词库、包安装可视化、独立宿主插件 |
| D-09 | 多后端/导入 | Claude Code / Codex CLI 导入；缺 DSH/ACP 与 SQLite 格式 |
| D-10 | 多模态 | 图片输入/预览；缺视觉桥、生图入口、语音/视频 |
| D-11 | 远程/自动化 | 缺局域网 Web、实时推送、隧道、飞书、定时任务 |
| D-12 | 桌面集成 | 缺系统通知、自动更新、快捷浮窗、桌面宠物；诊断包与环境体检未对齐 |
| D-13 | 交互/长历史 | 缺项目级置顶/排序、拖拽/分屏、删除消息、Mermaid/KaTeX；历史分页经实测不做 |
| D-14 | 工具审批 | 安全门已实现；`PIDECK_SECURITY_CONFIG` 快照接管档位与路径边界；缺 PiDeck 的独立会话存储位置与 CLI 档位切换 |
| D-15 | 关联会话 | 子会话工具、提议卡片（offer / own_initiative）、回合回报、自动续跑额度 6、子会话条、后台标签、关系与提议落盘已实现；跨进程恢复联动已补：关系表带子会话文件，`send_to_session` 遇到只剩文件的子会话时按文件重开、恢复订阅与回报（`ILinkedSessionHost.ReopenChildAsync`） |
| D-16 | PiDeck 0.14 增量 | 编辑助手回复、正文行距三档、归档/恢复父会话时带子会话、每轮模型进时间线、最终失败的重试次数与原因已接；缺过程组统一纵向滚动（仍是组内 300 DIP 视口）、活动页 GTD |

## 验证

```sh
xvfb-run -a dotnet test PiWeft.slnx --no-restore -v minimal
dotnet publish src/PiWeft.Desktop/PiWeft.Desktop.csproj -c Release -r linux-x64 --no-restore -v minimal
xvfb-run -a -s '-screen 0 1440x900x24' bash tools/desktop-parity-smoke.sh
xvfb-run -a -s '-screen 0 1280x820x24' bash tools/desktop-ask-smoke.sh
xvfb-run -a -s '-screen 0 1280x820x24' bash tools/desktop-waiting-smoke.sh
xvfb-run -a -s '-screen 0 1440x900x24' bash tools/desktop-checkpoints-smoke.sh
```

截图脚本使用独立 fixture agent 目录，不读取真实密钥或会话。修改进程环境变量的测试必须加入 `process-environment` 串行集合。

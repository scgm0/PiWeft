# 子代理

`delegate` 把一个自包含任务交给带角色的子会话，最终回复作为消息回到父会话。纯 C# 实现，不依赖 JS、Node 或外部 CLI。

## 为什么是异步

同步调用把父回合卡在工具调用里。子级要用户拍板时没有出口，用户中断父回合又要额外决定子会话怎么收尾。异步把启动和等待拆开：

1. `delegate` 立即返回子代理名字。
2. 每轮结束，最终回复作为一条用户消息回到父会话。父会话空闲时直接起一轮；父会话正在跑别的回合时先攒着，等这一轮结束再投。父会话阻塞在 `wait_subagents` 上时由 wait 提前取走，不等回合结束。
3. 下一步依赖结果时，用 `wait_subagents` 显式等；取走的结果不再重复投递（同一段正文只进一次上下文）。工具结果的 `Details` 里每个子代理带 `returned`（正文已随本次调用返回）与 `result`，桌面据此补一张只读回报卡：看得见，不写会话，不多起一轮。

这和三家参考实现的取舍一致：deepseek 的 `delivery: 'caller'` 就是「调用方等结果，不发父级通知」；pi-subagents 的完成通知只带 2 KB 以内预览，与 `bg_wait` 的完整返回并存，靠 run key 去重；PiDeck 的关联会话没有等待概念，每轮都回报。这里取前者的语义，再用只读卡补上后两者的可见性。

结果回父会话有两条路径，差别只在「要不要把结果交给模型继续做」：

| 路径 | 写会话 | 进上下文 | 起一轮请求 | 时间线 |
|---|---|---|---|---|
| 没人等，子代理跑完 | 是（`piweft-subagent-result` user 消息） | 是 | 父会话空闲就起一轮 | 回报步骤（默认一行） |
| `wait_subagents` 取走 | 否，只在工具结果的 `Details` 里 | 只经工具结果进一次 | 否 | 只读回报步骤 |

第一条是异步委派的默认语义：结果到了就让父会话接着做，否则模型根本不知道子代理说了什么。第二条是「同一轮里就要用它」时的捷径，代价是不再另发消息。

投递时机：父会话空闲就直接起一轮；父会话运行中先留在待投队列，等 `agent_end` 再投。父会话阻塞在 `wait_subagents` 上时，wait 提前取走结果；投递与 wait 在 `_gate` 下按 `DeliveredTurn` 二选一，谁先取走这一轮谁标记，另一条路径只报状态，同一段正文不会同时进工具结果和回报消息。200ms 合并窗口内父会话刚好起一轮时，交付会走 `steer`，它在下一个工具边界被模型看到。

`pi` 的 pi-subagents 默认也是异步，deepseek 的委派工具只提供异步。这条路线不是简化版。

失败的那一轮在回报里多一行诊断码，供父模型判断该不该重试：`code=transient`（瞬态，稍后重试可能成功）、`code=terminal`（重试不会变好，按错误原文处理）、`code=aborted`（被中断，不是失败原因）。分类用 `RetryClassifier.IsRetryableErrorMessage`，不新加正则；正文仍是 provider 原文，分类只是前面的一行。

## 工具

| 工具 | 用途 |
|---|---|
| `delegate` | `{ agent, task, label?, name?, context?, model?, thinking?, cwd?, output_schema?, verify?, max_tokens?, max_cost?, max_tool_calls?, timeout_ms?, worktree?, worktree_base?, carry_changes? }`，启动子代理，立即返回；`label` 是卡片上的一句话，省略时取任务首行；`model`/`thinking` 按次覆盖角色设置；`cwd` 指向父工作区内的子目录；`worktree` 在独立 Git 工作区里跑，`carry_changes` 顺带把未提交改动拷进去 |
| `wait_subagents` | `{ names?, timeout_ms?, any? }`，等到结束一轮或超时；`any: true` 第一个结束就返回，其余仍按未投递处理 |
| `list_subagents` | `{ status?, agent? }`，本会话的子代理与可用角色；`status` 接受 `active`/`starting`/`running`/`idle`/`completed`/`failed`/`stopped`，`agent` 按角色过滤。开头一行带 `running 2/4` 容量，每行带轮数、工具调用数与改动文件数；可用角色带模型、思考级别、工具白名单与角色级预算 |
| `read_subagent` | `{ id, max_chars?, include_tools? }`，读子会话最近的助手正文；`include_tools: true` 连用户消息、工具调用与工具结果一起读；截断或重启后取全文。读到本轮完整正文后把该轮标成已投递（失败与带验证证据的结果也一样），之后不再作为回报补投 |
| `send_to_subagent` | `{ id, message, mode? }`，追加消息，不等回复；`mode` 为 `follow_up`（默认）、`steer` 或 `auto`。`steer` 在模型读到之前标 `steer_pending`，队列更新里消失后清除 |
| `stop_subagent` | `{ id }`，停当前回合，子会话仍可读 |
| `ask_parent`（只给子会话） | `{ question, options? }`，子代理问父会话并等回答；与问用户的 `ask_question` 分工 |
| `send_to_agent`（只给子会话） | `{ agent, message, mode? }`，给树里另一个成员发消息：`lead` 是父会话，其余名字来自 `list_agents`。运行中的目标按 steer 收，空闲的目标起一轮，冷掉的先恢复；不等回复 |
| `list_agents`（只给子会话） | `{}`，列出树里的成员：`lead` 加每个子代理的名字、状态与启动描述 |

工具只在宿主支持子会话且深度未到上限时注册。纯 CLI、`--tools none`、子代理会话本身都拿不到这些工具。`ask_parent`、`send_to_agent`、`list_agents` 属于委派边界：不进角色白名单，`--exclude-tools` 与 `--tools none` 仍能关掉单个工具。

子代理之间直接说话，不必让父会话转发。同伴发来的留言以 `来自子代理「scout-1」：` 开头、`piweft-subagent-message` 类型进对方会话；发给 `lead` 的是 `piweft-subagent-note`，父会话空闲时像回报一样拉起一轮，运行中按 steer 送进去。同伴的留言不会当成 `ask_parent` 的回答，那个问题只由父会话回答。`read_subagent` 从活会话的投影或会话文件读最近 40 段助手正文，默认 12k、上限 48k。

开启 codemode 后，脚本可以 `await tools.delegate(...)` 批量启动，再用 `await tools.wait_subagents(...)` 收集结果。Jint 已经在依赖里，不需要第二个 JS 运行时。

`wait_subagents` 默认等全部目标，`any: true` 改成第一个结束就返回：返回的正文只带已完成的目标，其余保持未投递，下一次 wait 还能取。已经结束的目标不会让 `any` 继续等还在跑的兄弟。

`read_subagent` 读到本轮完整正文后就把该轮记成已投递，之后不再补发同一段；失败、带验证证据或有结构化结果的结果也一样。运行中读到中间正文不拦结束时的投递；截断（`length`）不销账。

子代理每完成一条助手消息，首行摘要记进运行快照的 `progress`；工具结束会清掉 `activity`。卡片、`list_subagents` 的 `Details` 与 wait 心跳都读这两个字段，长回合里能看到子代理写到了哪一句。

## 运行上限与验证

刹车有五道：时间、token、费用、工具调用、宿主验证。

- **时限**：默认 30 分钟，`delegate.timeout_ms` 按次覆盖，角色文件写 `timeoutMinutes`。到期前先 steer 一句「停止开新工作，把已完成的与剩下的写进回复」；提前量是本次计时剩余时间的 10%，最多 2 分钟，剩余不到 3 分钟时不提醒（暂停恢复后按剩下那一截算）。到点后硬停，投递的结果带上子会话最后一条助手正文，父会话手里的半份结论不会因为超时被扔掉。
- **等人回答时暂停计时**。子代理在 `ask_question` 或在 `ask_parent` 上停住时回合是活的，但读题的时间不该算进它的运行预算。不暂停的话，用户离开半小时回来只会看到一个被判超时、问题也丢了的子代理。暂停由子会话自己的工具起止驱动，父标签没开着也一样生效；桌面的展示同步不必参与计时。回答后按剩余时间重新起表，最少补回原预算的一半（上限 30 秒），验证期间不再起表。
- **token 上限**：`delegate.max_tokens`，或角色文件 `maxTokens`，或 `settings.subagents.maxTokens`，0 表示不限。按每条助手消息的输入加输出累加，超了就停这一轮并投递失败结果。数字是整轮累计的计费量，不是上下文大小。
- **费用上限**：`delegate.max_cost` 或角色文件 `maxCost`，0 表示不限。按 provider 回报的累计费用判断，超了与 token 超限一样停这一轮。provider 不回报费用时这条闸不会触发。
- **工具调用上限**：`delegate.max_tool_calls` 或角色文件 `maxToolCalls`，0 表示不限。超过后停这一轮并投递失败结果，防止工具循环把子代理拖住。
- **宿主验证**：`verify` 是一组 shell 命令，回合成功结束后由宿主自己在子会话的 cwd 里执行（同一套进程容器与 `shellPath`/`shellCommandPrefix`）。第一条失败的就算定论，后面的不再跑。退出码与输出尾巴附进结果正文的 `verify` 段，同时进 `Details[].verify`；一条没过，这一轮标 `failed`。子会话的系统提示词会写明会被复核，模型不容易交一份「测试通过」的口头声明。验证期间运行状态仍是 `running`，卡片第三行显示 `verify: <命令>`；超时按 `settings.subagents.verifyTimeoutSeconds` 走，默认 10 分钟。
- 计划模式下只接受只读的验证命令（与 `bash` 同一判据），否则 `delegate` 直接拒绝：宿主跑的命令不经过子会话的工具闸，不能成为写工作区的后门。

这几个默认值都可以在 `settings.json` 的 `subagents` 里改：`maxActive`、`maxSpawns`、`maxWriters`、`runTimeoutMinutes`、`maxTokens`、`verifyTimeoutSeconds`、`openTabs`。桌面设置页的「子代理」卡片能改这七个。

## 父会话回答问题

子代理停在 `ask_parent` 上时，谁都能回答它，但顺序有讲究：

1. 父会话阻塞在 `wait_subagents` 上时，wait 与「完成」一样**提前返回**：`reason: "question"`，正文带问题与「回答用 `send_to_subagent`」。父会话自己回答时 `send_to_subagent` 把消息当作答案投递给那个工具调用，不另起一轮。
2. 等 20 秒还没有人答，问题摊到父标签的问询卡上（标题旁标「来自子代理「reviewer-1」」），用户直接答。卡片正文先说明这是 `ask_parent` 升级：子代理原本在问父会话，父会话没有在等待，用户可以代答。父会话随后再答也不会重复：先答的那条取走问题，后到的按普通消息处理。
3. 5 分钟没人答，`ask_parent` 返回「没人回答」，子代理按提示自行决定或转问用户。

约束：

- 答案必须落在用户已经给出的指示内。工具描述与 wait 的返回文本都写了这一句：越权的事（凭据、任务外的选择、计划模式下的写操作）转给用户，不替用户拍板。
- 单次运行最多由父会话回答 3 次（`SubagentHub.MaxParentQuestions`），到上限后只剩用户能答。
- 只回答「父会话有上下文」的问题：它做过的决定、给过的范围、偏好。纯实现细节由子代理自己定。
- 等人回答期间不计入运行时限；停止、关标签、父会话关闭都会把挂起的问题按「没人回答」收尾，不会把子代理卡在工具调用里。

`wait_subagents` 的 `Details` 多了 `reason`（`completed` / `any` / `timeout` / `question`）与 `questions`（`[{ name, question, options }]`）；每个子代理的 `Details` 里也有 `question`。

## 上下文

- `fresh`（默认）：子会话只看得到任务本身。
- `fork`：把本会话当前分支投影里最后一条不含工具调用的助手消息及其之前的内容写进子会话。当前回合的助手消息一定带 `delegate` 调用，所以截到这里就避开了半截回合。历史超过 100k 字符时只保留最近一段，并以一条「历史已截断」的用户消息开头；没有已完成回合时直接拒绝，提示改用 `fresh`。
- fork 复制助手消息时清掉 `Usage`、`DurationMs`、`FirstTokenMs` 与 `StreamingDurationMs`。父历史只是上下文，不是子代理花掉的用量；原样复制会让子代理卡、会话统计与全局用量把 fork 之前的花费再算一遍。

fork 的子会话仍用角色的系统提示词与委派边界，不会复用父会话的请求前缀。

父会话在计划模式下，子会话建好就进入计划模式：`edit`/`write` 从工具面拿掉，`bash` 仍保留但只允许只读命令。计划模式是创建时的快照，冷恢复沿用 `planMode` 条目。子代理不注册 `submit_plan`：计划评审只属于顶层会话，子代理提交没人评审。

`wait_subagents` 的单次正文预算 24k。装不下的结果标成 `returned: false` 留在未投递状态，下一次 `wait_subagents` 还能取；不再出现「正文被丢掉但仍报已投递」。工具结果的 `Details` 里每行带 `session_file`，截断时正文末尾也给这个路径。

## 结构化结果

`delegate` 的 `output_schema` 要求子代理最终回复返回一个符合 schema 的 JSON 值。schema 只接受一个子集，遇到不认识的 keyword 直接拒绝，不会静默放宽：

- 根节点必须是 `object`。
- 支持 `type`（`object`/`array`/`string`/`number`/`integer`/`boolean`/`null`）、`properties`、`required`、`items`、`enum`、`additionalProperties`（布尔或 schema）、`description`/`title`/`default`/`examples`/`$schema`。
- 不支持 `pattern`、`anyOf`、`oneOf`、`allOf`、`$ref` 等；定义阶段就会报错。
- 默认与 JSON Schema 一致：未写 `additionalProperties` 时允许多余字段，写 `false` 才拒绝。

子代理的系统提示词里会附上 schema。结束时从最终回复提取 JSON：整段是 JSON 就直接用，否则取最后一个 ` ```json ` 围栏块，再退回首尾大括号之间的内容。校验失败把这一轮标成 `failed`，正文后追加错误原因；校验通过的结果同时出现在：

- 投递消息里的 `structured_output:` 段；
- `wait_subagents` 的 `Details[].structured_output` 与结果正文；
- `list_subagents` 的 `Details[].structured_output`；
- `read_subagent` 读回的正文。

schema 只在 `start` 条目落盘一次，`structuredOutput` 随 `idle`/`failed` 条目落盘；重启后列表与 `wait` 仍能看到结构化结果。

## 系统提示词

- 父会话不读单独的「子代理说明文件」。六个工具各带 `Snippet` 与 `Guidelines`，只在工具真正注册时才进 `<tools>` 与 `<rules>`；`delegate` 的工具描述只列 `advertise: true` 的角色，最多 24 个、每个描述 200 字，其余用 `list_subagents` 查。内置角色默认广告；新角色默认不广告，覆盖同名内置角色时沿用内置值，写 `advertise: false` 可以隐藏。`-builtin:subagent`、没有宿主、子代理深度到上限时，这些文字一起消失，不会留下过期的委派指令。
- `delegate` 的 snippet 与 guidelines 直接说明使用时机：直接工作为默认，独立侦察/审查/实现切片才委派；scout 用于不熟悉代码，reviewer 用于非平凡改动，oracle 用于风险决策，worker 用于自包含实现。只有工具可见时才出现。
- 子会话的系统提示词是「基础提示词 + 角色正文 + 委派边界」。边界写明父会话与子代理名字、能否看到历史、结论写进最终回复、不要开新子代理；角色白名单里被父会话拒绝的工具也追加在这里。`output_schema` 附在边界末尾。
- `fresh` 的边界说「看不到父会话的历史，任务写在第一条用户消息里」；`fork` 说「继承了到上一个完整回合为止的历史，本次任务写在最后一条用户消息里」；冷恢复的继续会话说「之前的对话在上下文里，新消息写在后续用户消息里」。三种措辞不能共用，否则模型会误判历史范围。
- 不把运行中的子代理列表塞进系统提示词。它每次变化都会改前缀，破坏 provider 的缓存；要看谁在跑，用 `list_subagents` 或 `wait_subagents`。pi-subagents 的 `active_subagents` 与 `advertised_subagents` 是可选章节，deepseek 的 `tool:subagent` 是固定章节；这里取前者「按需查」的语义，避免每轮变提示词。

## 提示词模板

有子代理宿主的会话额外提供三个内置模板，纯 CLI 不出现：

- `/scout`：在规划或实现前并行启动 scout，收集入口、数据流、约束与风险。
- `/parallel-review`：并行启动 fresh-context reviewer，按正确性、测试、简洁性等角度审查当前改动。
- `/review-loop`：在 worker 与 reviewer 之间循环，最多 3 轮，只修被接受的 P0/P1。

模板本身只是普通 `PromptTemplate`，用户或项目的 `prompts/<name>.md` 同名覆盖；`--no-prompt-templates` 仍然优先，不会把内置模板塞回去。`PromptTemplates.Discover` 不带内置项，`CodingAgentSession` 只在 `Subagents != null` 时合并。

## 角色文件

发现顺序：内置、`<agentDir>/agents/**/*.md`、项目的 `.pi/agents/**/*.md`。同名后发现的覆盖先发现的。

```markdown
---
name: api-reviewer
description: Review HTTP handlers for input validation and error mapping
tools: read, grep, find, ls
excludeTools: write
model: anthropic/claude-sonnet-4
thinking: high
advertise: true
---

You review HTTP handlers. Report findings with file and line references.
```

- `name`：小写字母开头，只含小写字母、数字与连字符，最长 32，不能是 `lead`。省略时用文件名。
- `tools`：子会话工具白名单。支持逗号列表与 `- item` 块列表，也接受 MCP 工具名。省略时沿用父会话可用的工具。
- `excludeTools`：在白名单之上再排除。
- 白名单只做收窄。父会话用 `--tools` 给了纯名字列表时，白名单不能再加回列表外的工具；父会话没显式收窄时，白名单可以补 `read`/`grep`/`find`/`ls` 这类只读发现工具，内置 `scout` 依赖这一点。写工具、shell 和已停用的内置扩展不能这样加回来。
- 被拒的工具写进子会话系统提示词，模型不会按白名单猜；`--exclude-tools`、`NoBuiltinTools` 与计划模式同样先生效。
- 计划模式下 `edit`/`write` 即使在白名单里也会被拿掉，`submit_plan` 不注册；`bash` 留下，但子会话本身也在计划模式，会拦只读命令以外的调用。
- `model`：`provider/id`，或唯一 id。`delegate.model` 按次覆盖它；两者都解析失败时回落父会话模型。
- `thinking`：子会话思考级别，`delegate.thinking` 按次覆盖它；都省略时沿用父会话当前级别。
- `timeoutMinutes`：单次运行的时限（分钟）；省略时用 `settings.subagents.runTimeoutMinutes`。
- `maxTokens`：单次运行的 token 上限；省略时用设置里的默认值。
- `maxCost`：单次运行的费用上限；省略表示不限。
- `maxToolCalls`：单次运行的工具调用上限；省略表示不限。
- `worktree`：是否在独立 Git 工作区里跑；只对写角色有意义，计划模式下拒绝。
- `worktreeBase`：隔离副本的基线 ref；省略时 `HEAD`。
- `carryChanges`：与 `worktree` 同用时，把父工作区的未提交改动（已跟踪差异 + 未跟踪文件）拷进副本；没有副本时忽略。
- `verify`：宿主在回合结束后执行的命令，支持逗号列表与 `- item` 块列表。只读类角色通常不需要。
- `advertise`：是否把角色名与描述放进 `delegate` 的工具描述。内置角色为 `true`；新角色省略为 `false`，覆盖同名内置角色时沿用内置值。完整目录始终用 `list_subagents` 查。
- 正文：追加在子会话系统提示词后面，再后面是委派边界。

内置四个角色：`scout`（只读侦察）、`reviewer`（只读审查）、`oracle`（第二意见，挑战假设但不改文件）、`worker`（实现，带 `edit`/`write`/`bash`）。

## 在界面里长什么样

- 工具行收起时给一句人话：`委派 scout · 找出登录流程的入口。`、`等待子代理 code-review, widget-wiring`。
- 展开后按字段分栏：角色、名字、上下文、任务全文、等待目标、超时；结果区是给模型的那段文本，不是 JSON。
- 代码块底色改成 `CardBackgroundAlt`（比页面高一档），行内代码取两者的中间色：原来深色主题里 `#0f0f0f` 的块贴在 `#141414` 的页面上几乎看不出边界。
- 工具结果的正文是可读文本，结构化数据在 `Details` 里。`JsonNode.ToJsonString()` 默认把中文写成 `\uXXXX`，这里统一用 `PiJson.NodeOptions`。
- 回报消息会触发新的一次请求，但不另起「执行过程」组：从用户视角它仍是同一问一答里的又一步，折进当前组，避免时间线上并排两个组。`子代理回报「scout-1」` 加首句预览（跳过 `session_id:` 那层信封），点开才是 Markdown 全文。组头摘要把它算成单独一类（「收到子代理回报」），不会被「执行了命令」概括掉；组头计数也单列一项。
- 展开后的回报按助手排版渲染：Markdown、代码块复制、图片预览、链接、PRIMARY 选择都和其它消息共用一套接线。超过 1600 字给固定视口自己滚，长审阅不会把时间线顶走。
- 回报不是用户提问：`UserMessage.IsUserAuthored` = `CustomType is null`。分叉点（`get_fork_messages`、桌面分叉列表）、重试取的最后一条提问、会话标题、HTML 导出都按这个过滤，否则机器文本会冒充用户发言。
- `customType` 与 `display` 跟 pi 同一形状落盘（`{"role":"user","customType":"…"}`，隐藏注入才写 `"display":false`）。漏写会让重启后的回报变回普通提问：分叉、重试、标题与导出全跟着错。
- 修落盘之前的旧会话没有类型标记：桌面按正文前缀（`子代理「`、`子会话「`、`来自父会话「`）认回来，只影响显示，不改文件，也不让它们从分叉点里消失。
- 排队卡里回报没有「撤回输入框」与「丢弃」：把机器文本撤进草稿没有意义。
- 子代理卡第三行右侧写改动：`3 个文件`、`可能写入`（跑过 shell，无法列出文件）或空（只读）。`edit`/`write` 的 `path` 在工具开始时记进运行快照；展开区列出绝对路径，可复制。`changedFiles` 随 `start`/`idle`/`failed` 条目落盘，重启后仍在；`list_subagents` 的 `Details` 里是 `changed_files` / `may_write`。
- 侧栏父行：有子代理在跑或等回答时优先报活动；都没有时才轮到父会话自己「运行中」或「3 文件」。项目行写「1 个在写」，只数确定改动，不数 `bash` 的可能写入。
- 同一项目里另一个会话在跑或改过文件时，本会话输入框上方出现一行提示（不是卡）：「A」的子代理正在这个项目里运行，带「查看」跳到那边。提示不阻塞发送，只在有其它写者时出现。
- 同一仓库的 Git 写操作（commit/checkout/stash/reset/merge/rebase/pull/push）在桌面上按 cwd 串行，避免一个会话的 stash 卷走另一个会话的未提交改动。`bash` 里的 git 不经过这条约束，脚本仍要自己确认。
- 隔离副本开着的行在第三行下面写「隔离副本 · piweft/worker-1-…」，展开区有路径、分支、基线与「应用改动 / 丢弃副本」；行尾的「打开目录」在文件管理器里打开副本。
- 子代理条的状态：启动中 / 运行中 / **已完成** / 失败 / 已停止。`已完成` 表示这一轮做完了、还能继续发消息。行首是状态图标（勾 / 圈 / 叉 / 停止方块），第一行左边名字与一句任务，右边耗时与 token / 费用；设了上限时写成 `12k/50k tk`。第二行是状态与轮数（历史项带「可继续」），行尾是角色 · 模型 · 思考级别。第二行状态还会出现「第 N 轮回报未自动投递 · wait 可取」与「消息待送达」。第三行左边按情况取一个：运行中是当前工具（`read src/Auth.cs`）或 `verify: <命令>`；失败行是一行失败原因（错误色）；跑过验证且通过时是「验证通过：<命令>」，回复被截断时是「回复被 max tokens 截断」。验证失败的原因行直接写命令与退出码，因为那时模型那句「都改好了」不能当原因。完整原因与验证输出在悬停与展开区。进度摘要显示在展开区，`list_subagents` 与 wait 心跳也带上。完成的行带输入 + 输出 token 与总耗时：耗时就是行右侧那个秒表，从 delegate 到回合结束，含工具与等待；`list_subagents` 的 `Details` 里是 `tokens` / `max_tokens` / `cost` / `max_cost` / `max_tool_calls` / `elapsed_ms` / `stop_reason` / `verify` / `delivery_suppressed` / `suppressed_turn` / `steer_pending` / `cwd`。卡头摘要带全部子代理的累计 token 与费用。旧条目里的 `tokens` 曾按 `TotalTokens`（含 cacheRead）记录，恢复时会按子会话文件重算成与标签页「输入 / 输出 token」一致的口径。
- 活动态第一次翻成失败时自动展开一次，用户收起后不再自动撑开。侧栏的失败行带原因首行；命令面板里失败的子代理描述也带原因。`SubagentStatusIndex` 只把原因首行放进索引，不复制整段正文。
- 运行中的当前工具带「多久以前」：`bash dotnet test · 3 分钟前没有新动作`。卡片每秒自己走一次，不等 hub 的事件；2 分钟内只写「12 秒前」，超过才提示没有新动作。总耗时看行右侧的秒表，两个数一起才分得清「在跑长命令」与「卡住」：总耗时从 `delegate` 起算，活动时间只跟最后一次工具起止或助手消息。
- 侧栏也给子行写状态：运行中 / 等待回答 / 问父会话 / 失败；父行写「2 个子代理在跑」或「1 个等待回答」，没有活动时写「2 子代理 · 1 关联」。状态来自窗口级索引，只收状态边沿，工具活动与 token 不触发侧栏重建。离开父标签后仍看得出谁卡住了。
- 命令面板列出每个子代理（等待回答的最前），回车打开它的转录，不必先回父标签找卡片；运行中的子代理另有一条「停止 · 名字」，不必先切标签。
- 子代理失败时给一条错误色轻提示。失败原因先取宿主验证结论，再取回复首行；卡片、侧栏、命令面板与 toast 共用同一条原因。成功只在父标签（或子代理标签）不在前台时弹一条完成提示，当前正看着对应标签就不重复。会话文件被删或打不开时，点「打开」给一句「打不开这个会话」，不再静默不动。
- 卡片展开区除任务、进度、最近回复与会话文件外，还有：`output_schema` 校验通过的结构化结果；`ask_parent` 的问题与内联回答框（父会话不在这里也能答，不必等 20 秒摊到问询卡）；给子代理发消息的输入框（运行中按 `auto` 走 steer，空闲时排下一轮）；最近回复与结构化结果的复制键。失败行行尾的「继续」按 `send_to_subagent` 的 follow-up 路径接着做，会话已被回收时走冷恢复。steer 消息在模型读到前，卡片写「消息待送达」，侧栏写「待送达」；`list_subagents` / `read_subagent` 的 Details 带 `steer_pending`。
- 关父标签前问一句，并说出还有几个子代理在跑；批量关闭只问一次。删除会话已经确认过，不再叠一次。
- 每行可展开：任务全文、进度、最近回复与会话文件都在卡里；失败行展开后的回复段标题是「失败原因」。行是扁平行，悬停才提亮；状态变化只改文字，行与行的重建靠结构比较。第三行常驻：当前工具、失败原因与验证结论在同一格里换字，工具起止与文件计数不再增删行，运行中卡片高度不跳。运行中的耗时自己走秒，不靠工具活动刷新。行按「运行中在前、其余按结束时间倒序」排，刚结束的一轮不用翻到列表底部。卡片最多画 20 行，更早的运行留在侧栏与 `list_subagents` 里；卡头写「显示 20 · 命令面板看全部」，长会话不会把整棵 UI 拖重。
- 子代理在自己的标签里 `ask_question` 时，卡片状态改成「等待回答」，父会话标签带圆点，窗口弹一次 toast。回答后自动恢复。
- `wait_subagents` 阻塞期间每 5 秒把「在等谁、在干什么」推一次，界面不会只剩一行「等了十分钟」。

## 生命周期

- 深度上限 1。子代理会话不注册 `delegate` 系列工具，也不带关联会话工具，递归停在第一层；找父会话与同伴用 `send_to_agent`。
- 并发上限 4，超了直接拒绝，不排队。给空闲子代理发消息也算开一轮，同样受这个上限约束；首轮还在建会话时 `send_to_subagent` 等它建好（最多 30 秒）再排 follow-up，不会按历史项冷恢复失败，也不会和首轮抢子会话。
- `maxWriters` 是严格写者上限，默认 0（不限）。开启后同一工作目录同时最多 N 个写子代理：角色工具面含 `edit`/`write`/`bash`/`powershell`（`tools` 省略视为可能写）就算写者，超了直接拒绝并给 `settings.subagents.maxWriters` 的下一步。只算正在跑的写者；已结束的写子代理 `send_to_subagent` 继续时重新申请，恢复的历史项按角色重新占名额。默认关：同项目开第二个会话做另一件事是常见用法，默认互斥会挡住它。
- 每个用户回合最多启动 32 个；子代理回报触发的父会话轮次不重置预算，用户自己发消息才清零。
- 连续 6 次回报拉起父会话后停止自动投递，用户发消息清零。停投的正文仍在 `Result` 与子会话文件里，`wait_subagents` 还能取；卡片、侧栏与 `list_subagents` 标「未投递」，并记录最近停投的轮次；新开一轮不会清掉这个标记。`wait_subagents` 或 `read_subagent` 读到该轮后标记清除，重启后仍保留停投状态且不会自动补投。子代理回报触发的父会话轮次不计目标轮次，也不改目标阶段、终态、失败计数或预算；回报处理完后若目标仍 active 且没有活跃子代理就接回下一轮目标。若回报被停投、子代理被停止或结果已被读走而没有投递，最后一批子代理静默后会唤醒进行中的目标续轮。父目标回合已给出完成/阻塞标记而子代理仍活跃时，终态延后到回报投递完再落阶段。
- 单次运行默认 30 分钟超时。到点把状态落到 `failed` 并投递一条带 `timed out` 的结果，迟到的 `agent_end` 不会把失败改回 idle；再发消息就是新的一次运行，重新计时。
- `send_to_subagent` 的 `steer` 把消息放进当前运行的 steering 队列，下一个工具边界生效；空闲时用 `follow_up`，`auto` 在运行中选 steer、否则退回 follow_up。
- 子代理默认不开标签：会话与它的界面宿主留在 hub 里，卡片行上的打开键按需把**活的**会话挂成标签（不是从文件冷开一份快照）。已被回收的会话先按文件冷恢复再挂，所以同一份文件始终只有一个会话对象。侧栏仍按会话文件把子会话挂在父会话下面，不占顶层行；点那一行挂的也是活会话。有 UI 宿主，所以子代理可以自己用 `ask_question` 问用户。
- 没有标签的子代理提问时，卡片显示在**父标签**上，标题旁标注「来自子代理「reviewer-1」」，等待提示音归子会话。面板一次只显示一批，多个子代理同时问就排队，答完一张接下一张；`settings.subagents.openTabs` 打开时回到「每个子代理一个后台标签」的旧行为。
- 详情标签只是视图：关掉它不会停子会话，提问回到父标签；父标签关闭或退出应用才把没有标签的子会话一并收掉（hub 记下 `stopped`）。`stop_subagent` 仍然只停当前回合。
- 子会话不加载扩展，工具面只有角色白名单。
- 子会话只弱引用父会话：父标签关掉、子标签还开着时，父会话的整份消息不会被吊住。父标签关闭会停掉正在跑的子代理，避免结果无处投递还继续烧 token；子会话标签与文件保留，仍可读取或继续。
- 子会话头写 `parentSession`，父会话写 `piweft-subagent` 自定义条目（`start` / `started` / `idle` / `failed` / `stopped`，结束条目带 400 字摘要）。重启后按条目恢复列表（`list_subagents` 里 `restored: true`）；恢复项没有活会话，但 `send_to_subagent` 会按会话文件冷恢复，重新订阅并继续对话。计划模式下建的关系把 `planMode` 一起落盘，恢复后仍只读。任务全文只在 `start` 条目写一次；cwd、模型与思考级别随状态条目落盘，`startedAt`/`finishedAt` 随状态条目落盘；卡片展开与总耗时在重启后仍有内容。最后一条条目是 `start`/`started` 的运行算「被进程退出打断」：恢复后仍是 stopped，但 `list_subagents` 的 `Details` 带 `interrupted: true`、文本行与卡片标「被重启打断」，免得父模型把没结果的一轮当成做完了；冷恢复接着跑完一轮之后这个标记清掉。名字会被复用（忘掉一个子代理后下一个可能拿到同一个名字），墓碑只挡它之前那一轮：后来的 `start` 重新建，否则这轮连同结果一起从恢复列表里消失。
- 桌面的子代理状态索引是窗口级的：每个标签的 hub 快照汇进一张表，只比状态、等待与问题，工具活动与 token 不进比较。关父标签与删会话按父会话 id 清条目，迟到的刷新不会把行挂回来。
- 同一时刻结束的多个子代理合并成一条消息，避免一次拉起多轮父会话。
- `stop_subagent` 只停当前回合；子会话还在，可以继续读，也可以再 `send_to_subagent`。关掉子会话标签也同理：状态落到 stopped，会话文件还在，发消息就会冷恢复。停过之后再发消息，新一轮的结论照常回报（`Stopping` 只属于被停的那一轮）。停掉时若还有一条排队未投的 steer，正文会随结果带回（`never arrived`），不让发送方以为送到了。
- 建子会话是慢活：这期间被停掉，首轮不会再起，工具调用收到「stopped before its first turn」。

## 性能实现

- 角色目录每个会话建一次，`FrozenDictionary` 查找；子代理复用父会话的目录与资源快照，不重扫技能与模板目录。
- `System.Threading.Lock` 保护 hub 状态，事件回调返回 `ValueTask`。
- `wait_subagents` 用 .NET 9 的 `Task.WhenEach`：完成一个就推进一次，另有一条 5 秒心跳只负责「还在跑」的进度；截止时间用 `CancellationTokenSource.CancelAfter` 表达，超时只停止等待，子代理继续跑。
- 桌面子代理卡按结构比较：行数、名字、角色、轮数、会话 id、状态变了才重建行；活动、进度、用量、失败原因先比源值再写文本。易变列放在可变的 `LiveState` 里原地写，不用 record `with` 复制整行；稳定期每次刷新只剩一份 hub 快照数组（单行约 40 B，`SubagentCardTests` 守着这个下限），不拼字符串也不改布局。重建时旧行 `UiLifetime.Release`，行里的 100 ms 秒表不会留到进程结束；`LiveDurationText` 也从窗口摘掉即停表。
- 结果投递有 200ms 合并窗口，N 个子代理同时结束只拉起一轮父会话；投递走 `Task.Run`，不捕获 UI 上下文。
- 结果截断用 span，不切数组；正文超过 12k 字符只保留头部并指向子会话文件。工具结果 `Details` 里给界面卡片留的正文压到 4k，避免同一段正文在会话文件里存两份。
- 全部代码无反射、无动态、无第三方依赖，NativeAOT 安全。

## 共享任务板

`settings.subagents.team` 打开后，父会话与每个子代理都拿到四个工具：

| 工具 | 用途 |
|---|---|
| `team_task_create` | `{ subject, description, blocked_by?, write_scopes? }`，建一个 pending、未领取的任务 |
| `team_task_list` | `{ status?, owner?, unowned? }`，列未删除任务；`unowned` 不填列全部，`true` 只列未领取，`false` 只列已分配 |
| `team_task_get` | `{ id }`，读 revision、owner、依赖与 ready |
| `team_task_update` | `{ id, expected_revision, action, ... }`，`claim` / `release` / `complete` / `reopen` / `edit` / `set_dependencies` / `reassign` / `delete` |

- `settings.subagents.team` 只是新会话的默认值：`/team on|off`（CLI 与桌面输入框都认，运行中的回合会拦住并提示等收尾）与输入区卡片上的开关按会话覆盖，写一条 `piweft-team-mode`，重开按最后一条恢复。开关只换工具与 `agent_team` 章节：已经开着的子代理保持原来的工具集，之后开出的走新状态；关掉时板子丢弃、任务快照仍在会话文件里，再打开原样恢复。
- 父会话的系统提示词多一节 `agent_team`（`TeamBoard.Policy`），子代理的委派边界里带同一段：任务就绪不唤醒任何人、写范围只是建议，这两条只写在工具描述里模型容易忽略。Team 关掉这一节随之消失。
- owner 是 `lead` 或子代理名；`reassign` 只有 lead 能做，其他成员自己 claim / complete 自己的任务。
- 每次修改带 `expected_revision`，过期写回 `stale team task ... current revision is ...`，不做静默覆盖。
- `claim` 要求 `pending` 且依赖全部 completed；否则 `unfinished dependencies`。`blocked_by` 会查缺失、自己依赖自己与环。
- `write_scopes` 是工作区相对路径，只用于提示重叠，不锁文件，也不能授权写。要改任务的任务与进行中的任务写范围重叠时（相等或一个是另一个的目录前缀），结果里多一句「写范围与 task-3 重叠」，`team_task_list` 的行尾标注 `overlaps=`，`Details.task.write_overlap` 给任务 id；完成后不再提示，也不拦操作。
- 任务变更不唤醒任何成员、不结束 `wait_subagents`。要另一个子代理动手，父会话用 `send_to_subagent`。`wait_subagents` / `list_subagents` / `read_subagent` 的 `Details` 里带 `team_tasks`，列出该子代理名下仍在进行中的任务。
- 任务快照 append 到父会话的 `piweft-team-task` 条目，重启后按最后一条恢复；一个团队最多 256 个未删除任务。落盘失败时修改仍然生效，但结果里写明「未确认落盘」并给 `code=TEAM_TASK_PERSISTENCE_UNCONFIRMED`，`Details.persisted` 为 false；重试前先读一次该任务。
- Team 工具不进角色白名单：它是委派边界的一部分，开了 Team 每个成员都有。计划模式允许它，因为改的是任务板，不是工作区。
- 输入区上方多一条「团队任务」：进行中在前、待领取其次、已完成最后，默认 5 行，其余用「显示其余 N 个」展开；行里是状态、标题、owner，悬停看描述与依赖。点行展开描述、revision、依赖与写范围，并可一键复制完整详情；owner 是子代理时给「打开」直接挂它的转录，也可「只看该 owner」筛选，任务条标题显示当前筛选并可清除。owner 已经结束但任务仍是进行中时，行尾标「已结束」，并弹一次轻提示。Team 打开就出现：有任务列出任务，没任务给一句「还没有任务」，否则用户看不出这一节存在。展开区与悬停提示里带写范围重叠（`写范围与 task-1 重叠`），判断与工具结果同一套。
- 限制：共享同一个 checkout，`write_scopes` 只是建议；跨进程、跨团队与任务 board 的联动不做；顶层会话自己的隔离见下。

### 顶层会话的隔离副本

- 顶层会话可用 `enter_worktree` / `exit_worktree`。桌面宿主建 `<agentDir>/worktrees/<repo>-<name>-<short>`，分支 `piweft/<name>`；已有同分支的副本时进入它，否则新建。`from` 默认 `HEAD`。
- 当前目录记录为 `piweft-worktree` 条目（`enter` / `exit`），重开时重放恢复；副本被删则回退到原项目并给一条 warning。
- `Cwd` 仍是原项目：侧栏分组、MCP、扩展与项目设置不变；文件、Git、新开的终端、`@` 引用、检查点跟 `WorkingDirectory`。标签上出现「副本 · 分支」，点开 Git 面板。
- 退出只换目录，不删副本与分支；合并/删除走 Git 面板。父会话进副本后，之后开出的子代理默认以副本为 cwd；已经开着的子代理保持原目录。子代理角色目录与 MCP、扩展一样在会话创建时加载，副本里新增的角色要重开会话才可见。
- 工具只在桌面宿主存在时注册；CLI 没有这个入口。Team 任务板仍按父会话树共享，不跨会话。

## 限制

- 不支持外部 CLI 角色（claude-code / codex / cursor）。
- 父会话只在 `wait_subagents` 里能回答问题；它空闲时不会被叫醒（pi 会，代价是额外一轮 token）。
- `delegate.cwd` 只接受父工作区内的子目录（相对路径按父会话 cwd 解析），拒绝不存在、越界目录与 `worktree` 同用。跨仓库任务仍在父会话里做，或另开会话。
- 不开标签的子代理一回合做完就释放会话对象，只留条目、结果与会话文件。扫描 5 秒一拍，所以回收落在回合结束后的 0–5 秒。子代理基本一次性，结果已经投递、上下文在文件里，冷恢复（打开转录或再发消息）只要几毫秒到几十毫秒；真的马上追问时，活会话还没被扫到，根本不用恢复。回收前只看三件事：还在跑、还在等回答、详情标签开着，任何一条成立就不动。
- 模型选择：角色文件是默认，`delegate` 的 `model`/`thinking` 可按次覆盖。模型解析失败按角色/父会话回落；未知 `thinking` 由会话夹到模型可用级别。
- worktree 隔离默认关。`worktree: true` 时子代理在 `<agentDir>/worktrees/<repo>-<name>-<short>` 开出新分支 `piweft/<name>-<session>`，基线默认 `HEAD`；`git worktree add` 失败即不启动，创建失败会回滚目录与分支。
- `carry_changes: true` 时副本先接主工作区的未提交改动：`git diff --binary --no-ext-diff --no-textconv HEAD` 打补丁（外部 diff 驱动产出的不是可应用 patch）、`git ls-files --others` 逐个拷贝（超过 8 MB 的按构建产物看待，只计数不拷），然后把这一份状态提交成副本自己的基线。提交不是留历史，是为了让之后的 patch 只含子代理的改动：不提交的话，应用改动会把父会话的未提交改动也再带一遍。没开 `worktree` 就传 `carry_changes` 直接报错，不静默忽略。
- 子代理的 `cwd` 是隔离副本，`SessionManager` 与工具都以它为根；侧栏仍把会话归到父项目下。结果正文带 `worktree:` 行，`list_subagents` / `read_subagent` 的 `Details` 带 `worktree_path` / `worktree_branch` / `worktree_base`；`start` / 终态条目落盘，重启后冷恢复仍用副本路径，副本被删则拒绝恢复。
- 卡片显示「隔离副本 · 分支」，行尾可打开目录；展开区列出路径、分支与基线短 SHA，终态时给「查看改动」「应用改动」「丢弃副本」。查看改动把整份 worktree patch 放进现有 diff 浮层，不重读主工作区。应用 = `git diff <base> --binary` → `git apply --check` → `git apply`，不自动提交；冲突就停在检查，主工作区不动。丢弃要确认，删副本与分支，主工作区不受影响。
- 父会话默认在主工作区写；需要隔离时用 `enter_worktree`（见上）。子代理副本只隔离写子代理。`bash` 里的 git 写不经过桌面 Git 写锁，副本内可以随意；跨会话的主工作区冲突仍靠占用提示与 `STALE_FILE` 兜底，`maxWriters` 只算子代理。
- 副本登记在 `<agentDir>/worktrees/index.json`。父会话文件已不存在、目录还在的副本算孤儿：总在创建满一天后才出现在命令面板的「清理隔离副本」里，确认后逐个删副本与分支；不自动清理，避免把刚归档会话的改动删掉。删任何副本之前都查 `ActiveRunsInWorktree` 与会话的副本栈（含父副本）：还在跑、空闲但绑在那个副本上的运行，或打开着的会话正在使用它，都会让删除被拒（「丢弃副本」弹提示，「清理隔离副本」跳过并计数），否则子代理或会话之后的写会落到一个不存在的目录上。
- 子代理在自己的标签里提问。父会话阻塞在 `wait_subagents` 时也能在子标签作答，因为标签与回合是独立的。
- `wait_subagents` 默认等 10 分钟；超时后结果里直接给出下一步（结束回合等消息），免得模型再等一轮。
- 子代理条上的历史项标「可继续」：给它发消息就会从会话文件重新打开；点行打开转录。

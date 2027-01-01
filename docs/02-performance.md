# 性能与基准

本文只保留当前性能结论、口径与复现入口；功能对齐见 [01-parity](01-parity.md)。所有数字是本机局部观测（x64 Debug / Xvfb / MewVG X11），不是所有硬件的保证。

## 会话统计口径

- 缓存命中率 = `cacheRead / (input + cacheRead + cacheWrite)`；平均命中率按有效助手消息算术平均，加权命中率按累计 token 计算。
- 当前分支轮次按原始用户消息计数；压缩摘要与分支摘要不计轮次。
- 「上次模型回复」与平均首 token 样本只收有效最终回复：`stopReason` 为 `stop` / `length` 且有正文、思考或图片；`error`、`aborted`、空回复与纯工具调用的中间消息不计入，耗时只留在累计计时与端到端墙钟里。
- 首 token 延迟取正文首个非空 delta，无正文时回退思考；生成速度 = 输出 token / 首个 delta 到回复结束；端到端速度除以整次请求耗时。输出 0 token 且时长有效时记 `0 tok/s`，缺字段显示 `-`。
- 生成速度护栏与 PiDeck 同值：流式窗口不足 200 毫秒，或输出 ÷ 有效 delta 数超过 50 tok/delta（整段送达）时不给出速度，也不进会话流式均速；旧记录缺 `deltaCount` 只按窗口判据。
- 新回复持久化 `firstTokenMs` / `streamingDurationMs` / `deltaCount` / `durationMs`（`deltaCount` 只数过滤后非空的正文与思考 delta）；旧会话缺失显示 `-`，不推测。
- 会话均速按有效回复活跃区间的并集计算（重叠只计一次）；缺时间戳的旧记录不入样本；端到端分子只算进入该区间的助手输出，不含会话级 `usage` 条目。
- 执行过程组的「总耗时」是整轮墙钟：首个过程条目的起点到最后一个条目的结束，扣除 `ask_question` 等用户作答时间；无时间戳的旧记录退回最终回复的 `durationMs`。
- 工具累计耗时是各次执行之和，并行会重叠，不代表墙钟时间；人民币按固定 `1 USD = 7.2 CNY` 估算。
- 上下文三段（系统/工具/对话）按 `系统 + 工具 + (总占用 − 系统 − 工具)` 展示，估算超出时优先系统，进度条不越界。

## 使用统计口径

- 四个 token 桶来自助手回复与会话级 `usage` 条目；`totalTokens` 大于桶之和时取供应商总量。思考 token 只记单独回报的 `reasoning`，不重复加进输出。
- 费用 = 会话写入的 `cost` + 未定价 token 按当前价格表估算。`$` 后面带 `*` 表示含估算；没有价格的模型显示 `--`，不当成 0。
- 缓存节省 =（输入价 − 缓存读价）× 缓存读取 token，只按价格表估算；缓存读单价高于输入价时记 0。
- 会话数按会话去重：同一天多个模型算一个，跨天仍算一个；子代理会话（头部 `origin=subagent`）单列，仍计入总数。
- 轮次只计用户亲手消息，按行时间戳归日；缺 `message.timestamp` 的回复用行时间戳兜底算时长。
- 周期切片只重算内存里的聚合，不重扫文件；首次载入时若当前周期没有用量，锚点自动落到最近有数据的那一周。
- 「较上一段」取同长度、紧邻的前一段；上一段没有用量时写「新增」，不算百分比。
- 中间态落在 `~/.pi/agent/cache/usage-stats-state.bin`：按文件存聚合，头部记录 sessions 根、时区、`since`、单行上限，任一不符就整体作废。只有文件集合真的变过才写，两次写之间至少隔 5 分钟（活跃会话每轮都会摘脏），写临时文件后原子换名；读取校验文件尾、子记录条数上限与合法日号，截断、越界、版本不符、残留临时文件一律静默走全量。

## 关键实测

| 场景 | 结果 |
|---|---|
| 92 会话 / 331 MiB 侧栏启动 | 冷启动 **1046 ms** → 摘要热启动 **52 ms** |
| 摘要文件体积 | 38.5 KiB（预览 200 字符、条目上限 4096） |
| 11 MiB / 1 万条会话续扫 | 每轮 0.2–1.4 ms；失效整扫 63–83 ms |
| 45 MiB / 26,985 行会话打开 | 解析 0.84–0.88 s；建投影 0.27–0.36 s；标签页构造 0.35–0.73 s（冷）/ ~0.04 s（热） |
| 常规会话打开合计 | 中位 ~5 ms、p90 80 ms、18 MiB 262 ms、45 MiB 1.7 s |
| 堆占用 | 约为文件 3×（45.3 MiB → 137–172 MiB） |
| 含图像会话 | 12 张 1 MiB 原图 / 16.0 MiB 文件：打开稳态堆 **32.0 → 12.0 MiB**（2.00× → 0.75×），打开中位 15 → 6.5–18 ms，写回 12.3 → 3.6–7.6 ms；请求体的图像字段从 32 MiB 分配降到 0（`SessionBench -- images`） |
| 历史图像重读（12 × 1 MiB，`SessionBench -- images`） | 读缓冲改 `ArrayPool` + `File.OpenHandle`/`RandomAccess`，不再每条图临时分配 4/3 倍编码长度的 base64：写回 31–32 → 17–21 ms，请求体 18–23 → 18–19 ms；两者分配各 40.0 → 24.0 MiB。单条 1 MiB 读取 720 → 355 µs |
| 269 MB / 174 份折叠快照的实时会话 | 折叠快照只留行偏移：`SessionBench -- memory` 稳态堆 **138.3 → 37.7 MiB**（折叠本身 34.3，工具参数读入去重再占 3.4），每次打开分配 159.7 → 59.6 MiB，打开中位不变（I/O 占大头）。桌面同文件冷开后的托管堆 **390 → 约 104 MB**（字符串 217.6 → 44.7 MB，字节数组 126.9 → 15.6 MB），RSS **697 → 407 MB**；`--ui-smoke stream` 45 s 后 RSS 427 MB、gen2 碎片 4.6 MB |
| 一轮内重复写同一文件 | 累计补丁串改为缓存拼接结果，且只挂在轮末助手行：该会话 177 次 `edit` 的 18,694 个 `ChatFileChange` 快照不再各持一份 5–30 KB 补丁 |
| 流式每帧分配（时间线 + Markdown） | ~0.7 KiB；`Entries()` 重建约 1.3 KB/帧（修复前 394 KB/帧） |
| 流式每帧分配（`--ui-smoke stream`，诊断 `alloc/frame` 逐秒采样） | 文档最大时（末尾）299 KB/帧 → 174 KB/帧；全程均值 143 KB → 111 KB，中位 174 KB → 156 KB（同一脚本、Release、80 s，语料无上限地往同一条回复追加） |
| 32 K 尾部追加 | 中位 0.7–2 ms，p90 1–4 ms，~0.1 MiB/帧 |
| 569 会话 / 2.7 GiB 使用统计全量扫描 | 页缓存热 **0.9 s**（改前 3.4 s）；磁盘冷读 10 s 级，受吞吐限制。时间戳从 `DateTimeOffset.TryParse` 改为定长字节解析，顶层字段只扫行首 512 字节 |
| 使用统计增量扫描（文件未变） | 5–6 ms（569 次 stat + 首尾哈希核对），改前 9–11 ms |
| 使用统计跨进程首屏（569 会话 / 2.7 GiB） | 全量 12.4 s（磁盘冷读）→ 读中间态 **26–33 ms**，其中读盘 15 ms；中间态 2.4 MiB |
| 使用统计单次扫描的分配与常驻 | 分配 36 MiB，Gen2 3 次；状态常驻 **16.8 MiB** |
| 点击热力格展开当天明细 | **0.8 ms**（改前 7–9 ms）：只换选中边框与明细卡，364 个格子不再重建 |
| 24 K 单段落逐段追加 | 中位 4–7 ms，p90 8–15 ms，~0.5 MiB/帧 |
| 60 K 单段落（每行含 `</br>`）流式追加（Release，24 字/帧） | 中位 3.15 → 2.84 ms，p90 6.93 → 4.36 ms，分配中位 2.2 → 1.4 MiB/帧；71,363 字符首次排版 ~91 ms（19 chunk，最大 1,993，总高与整段一致） |
| 49 K 纯文本单行流式追加（Release，24 字/帧） | 中位 0.56 → 0.24 ms，p90 0.81 → 0.46 ms，分配中位 72.8 → 51.4 KiB/帧 |
| 32 K 单段落一次性全量布局 | ~79 ms（历史消息首次进入的一次性成本） |
| 纯文本追加 32 K | 全量替换 42.5 ms → 增量追加 0.78 ms |
| 1000 轮会话冷启动局部 | Markdown 视图 1000 → 3；累计分配 253.6 MB → 5.3 MB；4445 ms → 767 ms |
| 10,000 条追加 2 条后投影 | 4.13 ms / 1.26 MB → 0.016 ms / 9 KB |
| 1000 轮追加一条 user 后重建 | 2.53 ms / 1.25 MB → 0.25–0.6 ms / 36 KB |
| 16.8 MB / 2691 条 / 17 个折叠块的实时会话追加消息 | `ChatViewModel.Entries()` 追加 user 171.9 ms / 42.9 MiB → 12.9 ms / 0.08 MiB（投影尾部每次修订都生成新的动态 system 消息，旧尾部判定恒假；改为按 `lastUser` 之前的引用前缀 + 尾部重放） |
| 同一会话折叠热路径（Release 探针，均值） | `FoldProtect.ComputeProtectedRefs` 2.21 → 0.32 ms / 397 → 46 KiB；`FoldRanges.Build` 7.83 → 1.01 ms / 719 → 123 KiB；`Fold.Status()` 每次新修订 19.9 → 6.6 ms / 1024 → 428 KiB（被覆盖条目不再参与保护/撤回收集） |
| 2,000 行流式过程投影 | 1.15 ms / 233 KB → 0.07–0.12 ms |
| 40 会话侧栏冷扫 | 39–67 ms / 34.4 MB → 19–24 ms / 0.26 MB |
| 使用统计 343 会话 / 867 MiB | 全扫 0.72–1.0 s → 按文件并行 0.28–0.42 s，新进程首扫 2.4 → 0.50 s；冷页缓存（`fadvise DONTNEED` 后）4.1 → 2.8 s，其中 867 MiB / 400 MB/s 的读盘下限约 2.2 s；分配 21.4 MiB；无变化刷新 2.2 ms；20.7 MiB 活跃会话追加一条 0.12–0.22 ms / 43.6 KiB；报告 + 文件聚合常驻 1.97 MiB |
| 本仓 14,208 文件遍历（rg 语义，8 线程） | 1.3 s → 0.09–0.10 s，分配 10 MiB |
| 请求体图片落盘（12 张 2 MB 截图，超 8 MiB 预算） | 首次 136.7 ms（材料化 + SHA256 + 写盘），之后 **0.1 ms**：投影复用同一批 `ImageContent` 实例，路径按实例缓存在 `ConditionalWeakTable` 里，文件被 trim 删掉时才重写 |
| 4000×3000 照片进上下文（缩到 2000×1500） | 886 ms / 101 MiB：其中 PNG 解码 40 MiB 源图占大头，缩放与「PNG + 一次 JPEG」两次编码合计不到三成。尺寸没超、字节没超的图走早退分支，0.4 ms |
| 桌面截图 PNG 编码（1600×900） | 71.4 ms / 43,440 B → 25.4 ms / 30,350 B：不透明时 `DiscardAlpha` 只写三通道，IDAT 按 CPU 拆四段并行 deflate。`CompressionLevel.Fastest` 单独用（46 ms / 61 KB）反而不如并行，两者合用无额外收益 |
| 整幅 alpha 扫描（1600×900） | 逐字节跳查 5.6 ms → 按 `uint` 读再向量比较 2.0 ms（JIT 不会自动向量化步长 4 的循环，仍要手写） |
| 桌面截图转 RGBA（1920×1080） | 掩码解码 101 ms → 字节重排 9.2 ms；`X11` 最常见的 32bpp 真彩色走指针里的字节重排，其余格式用预解码的掩码表（8 位通道不再除） |
| 浏览器树连读第二次（400 行表格 / 1250 ref） | 16,238 字符 → **0 字符**（1250 行全部省略）；单次快照 138–215 ms 不变，省下的是 token |
| 桌面树连读第二次（25 应用 / 285 元素） | 17,292 字符 → **0 字符**（桌面静止时全部行省略，标 285 行未变）；ref 编号按 `bus + path` 跨读取保留 |
| 桌面无障碍树抓取（25 应用 / 364 节点） | 1.2 s → 769 ms；每节点的子节点、角色、名字、状态、范围五条查询并发发出，单次调用超时 10 → 3 s |
| 桌面截图编码前的缩放 | 只缩一次：长边取 1600 与模型 `inputLimits.images.resize` 的较小值 |
| `find` 全量列举 / `*.cs`（limit 1e6） | 0.76 s → 0.06–0.07 s / 0.043 s（fd 0.10–0.12 s / 0.09 s） |
| 本仓 279 MiB `grep` 无命中 | 5.6 s → 0.09–0.11 s（rg 0.045 s） |
| `grep` 命中若干条（额度内） | 1.6 s → 6–10 ms（rg 0.05 s：我们命中够了就停遍历） |
| 23 MB 单文件 `grep` | 3.5 ms（mmap，6.6 GB/s；rg 3.7 ms） |
| `write` 1 MB / 10 MB | 分块编码写入后 0.78 ms / 8.9 ms（pi 1.33 ms / 11.9 ms）；100 B–2 KB 均 0.04 ms（pi 0.07–0.17 ms） |
| CLI NativeAOT 产物（linux-x64，Release） | 当前提交 40,306,960 B（上一版依赖 36,863,056 B）。runtime-async 的 A/B 是更早树的记录：关 32,060,744 B → 开 31,321,368 B（-739,376 B，**-2.3%**） |
| `SessionManager.Open` 46 MB / 26,984 行（只读+建索引，9 轮中位） | `List<object>` 管线 402 ms / 249.2 MiB → `List<SessionLine>` union 管线 403 ms / 249.2 MiB（各 5 次采样，无差异） |
| SSE 事件解析 | 192 B/事件 → 72 B/事件，快 15–20% |
| NativeAOT 桌面体积（linux-x64，Release，当前提交） | 91.3 MiB（95,696,064 B），配置含 `EventSourceSupport`（换来 `dotnet-counters`/`dotnet-trace` 可附着）与显式 `Aprillz.MewUI.Automation.Enabled=false`。上一版 90.1 MiB（94,468,800 B）；更早记录 86.8 MiB（90,987,936 B）与 86.6 / 84.7 / 84.3 / 82.9 / 82.5 / 82.1 / 80.6 / 80.0 / 75.8 / 77.4 MiB、62.4 / 64.0 MB |
| 桌面托盘驻留的产物体积代价 | 同一份代码只加托盘入口：86,539,488 B → 86,706,856 B，+167,368 B（+0.19%）。托盘后端此前已由 X11 宿主带进产物，增量是 `TrayIcon` 实例、菜单与设置项 |
| MewUI 子模块更新（75626315 → 7b001707）的产物体积代价 | 本次 linux-x64 NativeAOT 产物 95,696,064 B，较上一版当前提交 94,468,800 B 增加 1,227,264 B（+1.30%，含本轮项目改动）。85 个提交里进产物的是 X11 进程内 PRIMARY/CLIPBOARD 选区管理（含 INCR）、异步剪贴板接口、平台 PRIMARY 服务、新增可绑定属性与变高列表/文本布局改动；Direct2D、Win32 与 macOS 后端不在 Linux 路径 |
| MewUI 子模块更新（5a7f5b7c → 75626315）的产物体积代价 | 只换子模块 90,841,696 B（上一条记录 90,304,656 B，+537,040 B / +0.59%）；加上本轮项目改动仍为 90,841,696 B。32 个提交里进产物的是所有者样式层与条目样式缓存、ItemsControl/TreeView 边框与缩进重写、弹层阴影圆角、X11 按输出刷新率查询、渲染脏区与透明度分组修正、Grid 布局分配去除、MewVG 0.11.2；Direct2D、Win32 字体目录扫描与 macOS 窗口修复不在 Linux 产物路径 |
| MewUI 子模块更新（8dca070e → 5a7f5b7c）的产物体积代价 | 只换子模块 90,300,560 B，加上本轮项目改动为 90,304,656 B（+4,096 B）。上一条 MewUI 记录是 a53d98cd 的 89,926,688 B；之后 1d83759c 升到 0.23.0 没单记体积，累计 +377,968 B（+0.42%）。24 个提交里进产物的是 X11 扩展标题栏的命中判定与手势、窗口状态 atom 成对发送、非阻塞 wake pipe、MewVG 渐变 LUT 回收、Direct2D 渐变 stop 共享；GDI 修正、backdrop scope 判定与 Framebuffer 元包不在本项目路径 |
| MewUI 子模块更新（84dd74c8 → a53d98cd）的产物体积代价 | 上一轮记录 88,814,384 B → 本次 89,926,688 B，+1,112,304 B（+1.25%，同一条 `dotnet publish` 命令，含本轮几处项目改动）。40 个提交里进产物的是样式层重写（`FrameworkElement.Styling`、`TemplatePart`、内置控件模板与 `StyleDeclarationOrder`）、`Popup`/`PopupManager` 的 `IsOpen` 化重写、`ScrollViewer`/`ToolBar`/`GridView`/`ComboBox` 的模板化，以及 `OuterBoxShadow` 与 backdrop pass；`ShaderFilter`、`SystemBackdropElement`、`ColorEditor` 本项目不引用，GL/Direct2D/Metal 三份 shader 后端里只有 Linux 的 GL 那份在可达范围 |
| MewUI 子模块更新（2f6943d → 84dd74c8）的产物体积代价 | 88,255,824 B → 88,814,384 B，+558,560 B（+0.63%）。两份都是增量发布的产物（先用旧子模块量一次，换新子模块后连量两次一致），差额里同时含本轮几十行项目改动。45 个提交里进产物的主要是 MewVG 按最终缩放栅格化文字（`TextRasterScale`、字形图集分线性/非线性格）与 `ItemsLayout`、`TreeView` 行容器重写；DirectWrite 的字形提取只有 Windows 后端可达 |
| MewUI 子模块更新（c2cd7ef → 2f6943d）的产物体积代价 | 86,926,312 B → 86,926,248 B，-64 B。6 个提交落在窗口后端（X11 撤销后重新映射、macOS orderOut 的状态记录）与 Direct2D 的裁剪读取、DWrite 字族回退，Linux 的 MewVG 产物没有新增符号；同期删掉的 `X11WindowMapping` 也在这一份差额里 |
| MewUI 子模块更新（45428e1 → c2cd7ef）的产物体积代价 | 同一份代码只换子模块：86,067,872 B → 86,539,488 B，+471,616 B（+0.55%）。11 个提交新增 Linux 托盘（StatusNotifierItem）与应用标识；托盘后端挂在 `X11PlatformHost` 上，产物里保留了 `Tmds.DBus.Protocol` 与 `TrayIcon` 符号，AT-SPI2 关闭已不足以把 DBus 栈裁掉 |
| MewUI 子模块更新（553f28d → 45428e1）的产物体积代价 | 同一份代码只换子模块：85,719,760 B → 86,067,872 B，+348,112 B（+0.41%）。新增的 system backdrop、托盘、多源绑定与自动化代码在不引用时不进产物；增量来自 retained 渲染（组合层缓存、backdrop pass）与 MewVG 0.11.1 |
| MewUI 子模块更新（2b93028 → 553f28d）的产物体积代价 | 同一份代码只换子模块：84,459,584 B → 84,475,952 B，+16,368 B（+0.02%）。新增的 X11 AT-SPI2 代码与 `Tmds.DBus.Protocol` 依赖在 automation 关掉后被裁掉 |
| `Aprillz.MewUI.Automation.Enabled` 不写 vs 写 false | 84,830,160 B → 84,475,952 B，省 354,208 B：不写这一项时裁剪器拿不到 feature 值，ILLink 里 `featurevalue="false"` 的替换不生效，整条 automation 树留在产物里 |
| 第三方包升级的产物体积代价（linux-x64，Release，NativeAOT） | ZLogger 2.6.2 / Markdig 1.6.0 / MiniPty 1.6.0 / Test.Sdk 18.12.0 / Jint 2428 / Sdcb.SimdCodecs 2.0.0：CLI +337,712 B（+1.08%），桌面 +433,544 B（+0.52%）；其中 Jint 单独占 +41,200 B |
| 第三方包升级的产物体积代价（linux-x64，Release，NativeAOT） | Markdig 1.8.0 / MiniPty 1.7.1 / Logging 11.0.1 / Test.Sdk 18.13.0 / xunit.runner 4.0.2 / Jint 2846 / Sdcb.SimdCodecs 2.1.0：CLI 36,863,056 → 40,306,960 B（+3,443,904 B，+9.34%），桌面 90,987,936 → 94,468,800 B（+3,480,864 B，+3.83%）。Jint 2846 单独占 CLI +3,435,328 B（改回 2428、其余包不变时 36,871,632 B），其余包合计 +8,576 B。差额含本轮少量代码改动（ToHtml 池化渲染器、Jint Execute） |

内存读法：工作集包含字体映射、GPU/驱动共享表面与保留合成；判断泄漏看趋势与 `runtime.window` 的 `rtext/rgeom/ratlas/rpersist/rscratch/rdecoded/rbitmap/rvector/rencoded` 台账，再用 `dotnet-counters`/`dotnet-trace` 与 `smaps_rollup` 对照。 `runtime.window` 同时输出 `loop/vsync/targetfps` 循环状态；`fonts/fontmb/gpu` 为 `/proc/self/smaps` 的常驻 RSS，不再是虚拟映射长度。发布版已打开 NativeAOT 的 `EventSourceSupport`（实测 +1.6 MiB），`dotnet-counters collect` 已验证可附着；但 NativeAOT 仍不支持 `dotnet-gcdump` 的堆分析，托管堆趋势以自带窗口值为准。打开含大量截图的会话会一次性抬高工作集，不属于逐帧增长；图像载荷按原始字节常驻，不再乘 base64 的 8/3。

## 已落地的热路径

- 图像块按原始字节常驻：`ImageContent` 的 `Data` 每次访问重新生成 base64，会话读写与请求体都直接吃字节。读会话时规范 base64 走 `Utf8JsonReader.GetBytesFromBase64`，非规范写法（空白、缺填充）保留原字符串，写回逐字节不变；写会话用 `WriteBase64String`，Anthropic/Google/Bedrock 同一个调用，OpenAI 的 data URI 拼进池化 UTF-8 缓冲。请求体逐字段写入，不再为每张图造一份 UTF-16 base64。桌面 `ChatImage` 同样持字节，缩略图解码、预览复制与编辑回填都不经过 base64 中转；解码缓存以会话块为键，跨投影复用。12 张 1 MiB 原图 / 16.0 MiB 会话：稳态堆 32.0 → 12.0 MiB、打开分配 42.6 → 22.6 MiB、写回 12.3 → 3.6–7.6 ms；每轮请求的图像字段 32 MiB 分配 → 0。`dotnet run --project tools/PiWeft.SessionBench -c Release -- images` 复现。
- 大段工具结果正文延迟物化：`TextContent` 超过 2 KiB 只留 UTF-8，`Text` 按需解码；桌面 `DeferredText` 在摘要、行高估算与多块搜索时只读前缀和相邻边界，展开才解全文。30.2 MiB / 600 条 50 KiB 工具结果的 v3 会话，打开后稳态堆 30.4 MiB（1.01× 文件，同形状此前 2.10×，8 KiB 阈值时为 33.5 MiB），打开中位 91 ms。`dotnet run --project tools/PiWeft.SessionBench -c Release -- memory` 复现。
- 长会话正文与思考延迟物化：`ChatViewModel` 投影对短消息即时拼字符串；用户与助手正文、助手思考超过 2 KiB 改持 `DeferredText`，阅读、搜索、预览按需物化。`ThinkingContent` 超过 2 KiB 同样只留 UTF-8，解析、写回、上下文 token 估算与 ACP 标签检查直接走字节或长度，不物化整段。折叠标签、终态标记与 DSML 残片只在出现标记提示时扫描，物化时再剥离；思考块按原双换行口径拼接，含纯空白块或引用标签时退回旧路径。95–100 MiB 真实会话探针：SessionManager 68.4 MiB，CodingAgentSession 增量 1.0 MiB，ChatViewModel 投影增量 24.7 MiB（思考延迟前 37 MiB），总稳态托管堆 94.1 MiB；2–8 KiB 正文与思考从 UTF-16 改存 UTF-8 后，SessionManager 比 8 KiB 阈值时再少 10.9 MiB。全文搜索改走 UTF-8 字节匹配，单轮全行搜索分配从 37 MiB 降到约 0.2–0.5 MiB，`error`、`TODO`、`中文` 等词实测。
- 非活动标签冷休眠：`MainWindow.Hibernation` 每 30 秒扫描一次，热标签超过 4 个时 2 分钟未活动、其余 15 分钟未活动的标签卸载为 `DormantTab`。休眠保留标题、草稿与光标、附件、模型与思考档位、滚动锚点、分支视图、右侧面板开合与分段，释放标签视图、`ChatViewModel`、`CodingAgentSession`、`SessionManager`、终端与右侧面板。正在运行、流式、压缩、队列或待确认、子代理活动、待处理编辑或分支、搜索打开、开过终端、面板有文件编辑或 Git 草稿、带无标签子代理或关联会话的标签不参与；选中的标签与刚停用的标签不参与。切回走原会话打开路径，重载后还原状态与阅读点；`--ui-smoke hibernate` 覆盖休眠、恢复与草稿、面板还原。
- 右侧面板视图释放：切走分段或停用标签时释放不可见分段视图，切回按原分段重建；文件浏览器正在编辑文件、Git 有草稿或在途操作时保留视图，也不参与冷休眠。休眠与关标签后后台请求一次 LOH 压缩（30 秒限流，`Forced` 非阻塞整堆回收）并清文本渲染缓存；工作集超过 900 MiB 时清理文本渲染缓存，诊断面板的手动压堆同样请求一次 LOH 压缩。
- 后台标签与隐藏窗口不再画帧：渲染计时器、等待心跳、事件回调与 `Render()` 入口都检查 `_active && _windowVisible`，切回或恢复窗口时补一帧；非选中新挂上的关联/子代理标签与恢复的非选中休眠标签保持熄火。定位轴 `ConversationOutline.Dispose()` 释放全部刻度按钮与状态，关闭标签不再把刻度树与事件闭包留给 GC。
- `piweft-context-fold` 快照同理：每条 `custom` 条目带一份完整状态，会话里能积累上百份。`SessionJsonReader` 读到 `customType` 后不再解析 `data`，只留与图片同一种行偏移标记；`FoldStore.LoadWithMarker` 第一次要状态时读最后一行，旧快照始终不解析。`ReadCustomData` 关掉这条捷径，写回/分叉前仍能拿回全文。269 MB / 174 份快照 / 177 次 `edit` 的实时会话：`SessionBench -- memory` 稳态堆 138.3 → 34.3 MiB，每次打开分配 159.7 → 55.8 MiB；桌面 JIT 冷开后的托管堆 390 → 100 MB、RSS 697 → 407 MB。`--ui-smoke stream` 45 s 后 RSS 427 MB、gen2 碎片 4.6 MB。
- 工具参数从延迟节点改成读入即去重。模型偶尔写出重复键（实测 deepseek 给出 `"timeout":10,"timeout":10`），延迟建字典的 `JsonObject` 在校验或取属性时会抛 `ArgumentException`，而 `JSON.parse` 只留最后一个。`JsonRepair.ParseObject`、`SessionJsonReader` 与 `PiJsonValue.ReadBlock` 统一按这个语义收敛；`JsonSchemaValidator` 再兜一层，把重复键变成模型看得到的校验错误。同一会话参数总量 2.9 MB，稳态堆多 3.4 MiB（上面 34.3 → 37.7）。
- `Truncate.Head`/`Tail` 改成按 span 扫行：不再 `Split` 出整份行列表，`Tail` 也从 `List.Insert(0)` 改为反向切片。3.79 MiB / 12 万行的 shell 尾部截断从 23–32 ms、12.3 MiB 分配降到 1.3–2.5 ms、100 KiB（同一进程 20 次均值，Release）。
- 侧栏摘要持久化到 `<agentDir>/session-summaries.json`，键为长度 + mtime + 首行指纹；追加时用尾巴指纹续扫，原地重写则整扫。缓存损坏退化为全扫；删除会话的条目下次构建时清除。读写走 System.Text.Json 源生成（141 条 83 KB 的缓存：装载 1.08 MB 分配 → 0.38 MB，2.3 ms → 1.4 ms），落盘在后台线程单飞，关窗时同步补一次。
- 折叠搜索的命中列表只存 `FoldItem` 引用与分数，正文在前 50 条输出时才物化；此前全篇命中会把整段会话的字符串一起钉在返回列表里。工具 schema 的 JSON 文本在 `Tool.ParametersJson` / `AgentTool.ParametersJson` 首次访问后缓存（记录相等不比较该字段）；压缩保护表一次收集 `compress` 调用 id，不再对每条工具结果重扫消息表；完整性撤回按被移除条目关联的调用排队重查，级联撤回不再每轮扫全表。CJK 计量对 UTF-8 用向量化找非 ASCII 字节、对已解码文本按 64 字符小块跳过 ASCII 段。
- 折叠请求视图的 ACP 标签副本有界缓存：首段文本超过 4096 字符的大消息不常驻带标签克隆，覆盖、隐藏、截断后释放旧副本，小消息仍每轮复用。400 条 300 字消息稳态堆 500.9 KiB、每轮分配 81.8 KB，与改前持平；200 条 8 KiB 消息稳态堆 3271.9 → 88.4 KiB、每轮分配 58.9 KB → 3.35 MB；200 条 300 字 + 20 条 16 KiB 混合稳态堆 896.9 → 266.0 KiB、每轮分配 45.8 KB → 695.3 KB。`dotnet run --project tools/PiWeft.SessionBench -c Release -- tagged` 复现。
- 折叠的保护区、截断与 usage 校正合并到一条视图构建路径；桌面提交折叠状态后的首次统计刷新复用最近一次原始条目重算视图，缓存有效且未触发应急截断时不重建投影与完整推荐表，`SnapshotBuilds` / `StatusRecomputes` / `RecommendationBuilds` 回归测试守住这条路径。
- 保护区、工具配对与完整性撤回只扫未被折叠块覆盖的可见条目（`FoldRanges.Build` 与 `FoldProtect.ComputeProtectedRefs` 共用一份过滤结果），长会话里被块盖住的历史不再每修订重新分类；`ContextFold.Status()` 每次新修订仍走完整快照，测试守住 `SnapshotBuilds` / `RecommendationBuilds` 的口径。
- 会话搜索的正文扫描按 1 MB 分块扫全文，块间留关键字长度减一的重叠；比较在 UTF-8 字节上做：没有 ASCII 字母的关键字（中日韩）走向量化 `IndexOf`，带大小写的逐个 rune 折成大写，先用 `SearchValues<byte>` 筛候选首字节再比。只有命中行前后 8 KB 才解码，摘要仍从 JSON 里取字符串值。总读盘预算 512 MB，按列表顺序预先摊好每份读多少字节（额度不够的那份读尾部，再后面的整份跳过），命中范围不随线程调度变。实测 141 份会话 / 470 MB：命中 20–25 ms / 0.3 MB 分配，未命中 59 ms（无大小写、精确路径）到 80–173 ms（带大小写的折叠路径，要逐候选解 rune）/ 0.02–0.07 MB；此前的「只读尾部 512 KB」是 110–136 ms / 118 MB，覆盖范围反而只有全文的七分之一。
- 使用统计按会话文件增量：`UsageStats.ScanState` 缓存每个文件的按日/模型聚合，只重读长度或写入时间变化的文件；追加时校验文件头 256 字节与断点前 64 字节后从断点续读；文件重写、末尾没换行或读失败就整扫，读失败时保留旧数据并把报告标成截断。价格只在对齐报告时应用一次，改模型价格不必重读文件。单行超过 256 KiB 时不复制进行缓冲，按空行交回，断点仍落在行边界。
- 全量扫描按文件并行（上限 8 线程，大文件先开始），增量场景（≤2 个文件）仍走串行：每个文件的聚合互相独立，合并顺序不影响结果。单线程口径下 20.3 万行里 9.3 万行带 `usage`，`Utf8JsonReader` 走一遍要 650 ms（约 10 µs/行，与纯 token 前进等价，正文 token 在 `usage` 之前所以省不掉），整条链路 850 ms 中 I/O 只占 160 ms；并行后稳态 280–420 ms，新进程首扫 0.50 s。实测过的两个方案都不划算：启动预热把热路径先跑 300 次只省 10 ms；手写跳过 `message.content` 只快 1.4 倍（含 `SearchValues` 向量化估计 2 倍），却要把 JSON 逐字节走一遍。
- 会话解析用 `Utf8LineReader` + `SessionJson.ParseLine`；大文件按 2–3 段并行，顺序与单线程一致；进度按字节汇报。`Utf8LineReader` 的大行缓冲交给 `PooledArray` 统一处理：≤128 KiB 元素回共享池，128 KiB–1 MiB 元素进有界大池，>1 MiB 直接交给 GC。
- 会话行改用 `Utf8JsonReader` 解析（`SessionJsonReader`），不再逐行建 `JsonNode` 树，也不走 `GetString()`：大文本块未转义时直接接管 `ValueSpan`，含转义（工具输出几乎都带换行）时用 `SessionJsonUnescape` 解到池化缓冲，最后只复制实际长度。30.2 MiB / 600 条 50 KiB 工具结果的会话，打开分配 125.84 → 31.78 MiB、中位 173 → 84 ms、稳态堆 33.52 → 30.28 MiB（1.00× 文件），gen2 从 1–4 次降到 0–1 次。`dotnet run --project tools/PiWeft.SessionBench -c Release -- memory` 复现；`-- parse` 对比逐行解析（`SessionJson` 14.4 ms / 31.4 MB vs `JsonDocument` + `GetString` 28.7 ms / 61.6 MB）。`SessionJsonReaderTests` 把 reader 路径与 JsonNode 路径的序列化结果逐字节对比，覆盖转义、代理对、未知字段与未知角色。
- 轮末文件改动的补丁串按轮累计、只挂在最后一条助手行：`TurnFileChanges.Entry` 缓存拼接结果，同一轮里的多次快照共享同一个字符串；新助手行接手时把上一行的 `ChangedFiles` 置空。以前一轮几十条助手行各存一份累计补丁，`edit` 历史里实测约 172 MB 的 5–30 KB 字符串。
- 写回也走 UTF-8：延迟存储的正文直接 `WriteRawValue` 写原始字节（`JsonUtf8String`），转义用 `SearchValues<byte>` 找下一个待转义字节、中间整段复制，不再解码成 UTF-16 再编码。600 条 50 KiB 工具结果写回 253.4 → 165.9 ms、分配 62.5 MB → 0.1 MB（`SessionBench -- write`）。
- 请求体不再复制：`JsonPayload.Write` 直接把 `ArrayBufferWriter.WrittenMemory` 交给 `ReadOnlyMemoryContent`，省掉 `ToArray` 那一份与请求体等量的分配（长会话每轮几十 MB）。Bedrock 的 SigV4 与 Codex 的 WebSocket 也接受 `ReadOnlyMemory<byte>`，签名哈希与帧发送都直接取 span。
- 流式正文与思考用 `TextContent.FromStreaming` / `ThinkingContent.FromStreaming`：provider 每个 delta 只往 `StringBuilder` 追加，快照共享同一个实例，文本第一次被读时物化并缓存。此前每 delta 一次 `ToString()`，一条 50 KiB 回复在 2000 个 delta 下是约 50 MB 的 O(n²) 分配。`ThinkingContent` 的相等性按正文比较，不比较 buffer 引用。
- RPC / JSON 的事件序列化复用线程静态 `ArrayBufferWriter` + `Utf8JsonWriter`（`Reset`），不再为每个流式事件新建 `MemoryStream` 与 writer。
- 会话 JSONL 追加用 `File.AppendAllBytes` + 可复用 `ArrayBufferWriter<byte>`；SSE 每流复用 UTF-8 缓冲。
- 分支快照用不可变列表结构共享；`BuildProjectedMessages()` 在纯追加时复用前缀；`ChatViewModel.Rebuild()` 只重算最后一个用户轮次，投影尾部挂着动态 system 消息（章节/工具差量）时按最后一条用户消息之前的引用前缀判断，`lastUser` 之后整体重放；过程投影只重投当前轮；统计只消费新增条目。
- 继续生成的资格查询走「投影倒扫 + 错误文本定性」：定性结果按助手消息对象缓存（`ConditionalWeakTable`），错误文本可以带整段供应商响应体。带 146 字错误的 2000 条会话，每次查询 17.7 µs → 0.24 µs、0 分配（Release，100 万次）；界面每个按键与每帧都会问一次。
- 流式正文/思考改为追加式 `StreamedText` 快照，长度与行相等判定 O(1)，整篇物化只在复制/导出发生。
- Markdown 解析按尾块增量，块级模型哈希做前后缀 diff；段落按已闭合行分块，只重排开放尾块；代码块 `ReplaceRange`；定稿只切 `IsStreaming`。
- 增量解析的文档簿记不再按整篇重建：文本单元下标直接记在 `MarkdownBlock.TextUnitIndex`（原来每帧为整份文档重建一张 块→下标 字典），锚点表在尾块没有标题/锚点、被替掉的旧块也没有锚点时按引用共享上一版（原来每帧复制两份）。800 块、每帧都带一个新标题（最坏形状）的逐帧追加从 151 KB 降到 100 KB；无标题的纯段落递增约 20 B/块（100→400 块时 12–18 KB/帧）。
- 段落渲染的 paint span 按「run 版本 + 块边界 + 链接色/标记色」缓存：流式期逐帧重绘可见块时，不再为每个块新建 `List` 与 `ToArray()`。
- 长段落渲染去掉了三类按 run 膨胀的开销：首屏超长段落先按 2 K 切片版面找行起点，切成预算内的 chunk（71,363 字符单段落 Debug 首次排版 13.9 s → 0.26 s，chunk 2 个 → 19 个，最大 1,993 字符）；`TextLayoutRequest.Runs` 只留默认样式之外的连续区段，paint span 只为链接/标记生成并合并；绘制按裁剪框只画相交 chunk（Release 真窗口下流式 `OnRender` 均值 0.08 ms、滚动 0.4 ms，帧间隔中位 17 ms；修复前日志 370–400 ms/帧、每帧 10,175 次 text run）。
- 分块与解析再降一档：超预算 chunk 用一个 2 K 切片版面一次切出多个预算内冻结块，≤2 K 但超 64 行复用已有版面按行切，尾切片直接建缓存布局；段落直接共享 `MarkdownBlock.Runs`，`_runStarts` 用 `GC.AllocateUninitializedArray<int>` 按几何增长复用，`EnsureLayout` 对未变输入直接返回缓存的文本宽高，纯追加释放旧 layout owner；`HitLink` 先按 Y 二分 chunk。解析侧 `MapInlines` 按块内换行数用 C# 15 集合表达式 `[with(capacity: ...)]` 预分配，`Concat` 用 `string.Create` 精确分配，`ShiftSourceOffsets` 对尾块 List 原地移位、offset=0 早退，哈希/文本单元/锚点循环改 span 与下标。60 K 全量解析的 PiWeft 额外分配 1.7 → 0.8 MiB/次，49 K 单行流式分配 72.8 → 51.4 KiB/帧。
- `MarkdownView` 的前缀和数组按几何增长复用，重算循环走 `CollectionsMarshal.AsSpan`；尾块检测 `ContainsLinkReferenceDefinition` 先用一次向量化 `IndexOf("]:")` 排掉没有链接定义的帧（每帧都会调用）。
- 流式每帧的账单还有一条固定项：开放尾块每帧都要重新解析与重排，单段落追加的成本与段落长度成正比（文档里的 0.5 MiB/帧就是这一项），不属于簿记开销。
- 虚拟化只建视口附近控件；离屏释放正文/Markdown/图片，保留展开状态；分支树延迟构建；Replace 只覆盖变化的连续行段。
- 标题栏页签只在条目增删/重排时重建按钮；标题与选中项在原控件上更新，不再为每次状态刷新拼整条标题签名或换掉按钮，焦点与悬停提示保持。页签超出宽度时横向滚动，滚轮映射到横向轴，选中项在布局后用 `Bounds` 对齐。
- 平滑滚动按帧合并输入、Hermite 续接、设备像素提交；虚拟化高度校正时平移动画目标，避免「滚很多却回退」。
- 会话时间线与执行过程组体共用 PiWeft 自己的虚拟化面板（`VirtualRowsPanel`）：每行独立估算高度、维护前缀和与阅读锚点，不再依赖 MewUI presenter 的全局运行平均；前缀和只在行数/高度/宽度变化时重算（滚动通知里的阅读点捕获是 O(log n)），高度缓存与快照缓冲按几何增长复用，行回收遍历零分配。结构变化（插入/删除/过程组重排）按顶部行身份补偿坐标系平移（跟底时让位给追末尾）；extent 收缩把 reader 夹到新末尾后，再用行内偏移映射回原处。
- 行内容在自己的 arrange 里长高（Markdown 滚动中补实现新块）时，`VirtualRowsPanel` 同一帧重测这些行再摆一遍：否则下一行停在旧位置，被长出来的正文压住。变高的行在阅读锚点上方时，同一段差额补进偏移，浏览中的读者不会看到正文往上跳。
- 块级 `HasImage`（子树里有没有图片 run）在哈希阶段随子块一起算好：跨实例高度缓存不必在每次块测量时递归子树查图片。
- 过程组跟底由几何决定；展开工具行用步骤索引锚定预览行，虚拟化换宿主也不失效；流式思考只续跟、不反复锁底。组体内容在测量里长高时同帧补跟底（订阅内容尺寸，而不是等 Render 阶段那次），新露出的一行不会先贴在视口底边被切掉一截。总耗时只在轮次定稿后显示，与「收起」同一行，显隐不改过程组高度：逐帧伸缩会把夹回的偏移误判成读者上滚，凭空弹出「回到最新」。
- 过程组只在步骤内容真的变化时作废组体排列：未变帧不再每 40 ms 重排一次行表（41 步虚拟化组体：3.6 KB / 0.20 ms → 0 B / 0.035 ms）。≤24 步的栈组体只追加/释放差异行，不再整块重建，展开步骤里的焦点与选区不会因为下一步到了就丢。节点成员按区间直接写进复用数组，每帧少一趟成员缓冲的二次搬运。
- 链接解析（`MessageLinkTarget`）改用源生成正则，控制字符用 span 范围查找：每次渲染链接少两次全局 Regex 缓存查表，也不再分配 `CharEnumerator` 与委托。
- 工具展开参数用 `JsonDocument`/`JsonElement` 读取，不为只读字段建 `JsonNode` 树；行数用 `MemoryExtensions.Count`，参数/结果换行裁剪走 `ReadOnlySpan<char>`。过程组表头只在参数变化（或参数缺失时正文长度变化）时重解析，流式输出增长不再反复拆同一段 JSON。
- 工具参数值、write 内容、read 结果与 diff 的长文本走 `MultiLineTextBox` 的虚拟化布局：超过 32 KB 或 400 行时限制为 240 DIP 视口，`SizeToDocument` 不再把整份文档逐行物化；并排 diff 的正文与行号列共享纵向偏移。
- 图片/文件面板、Git 状态/图/分支、检查点列表放后台线程，generation 丢弃过期结果；面板按节独立宿主，选行只换 diff。
- Git 改动列表改按固定行高（28 DIP）虚拟化，行模型是一份扁平行表（分节标题 / 目录 / 文件各占一行），容器回收后重新绑定。此前一次建出全部行，每行约 20 个控件：1000 条改动 0.71 s、2 万条 13.7 s 都花在建树与布局上。现在 1000 条 33 ms、2 万条 97 ms，只实例化 12 行；改动列表本身也不再随刷新换宿主，暂存后滚动位置不跳回顶部。行文本不参与列表宽度估算，超长文件名不会撑出横向滚动条。行尾的 `+N −M` 与五格比例条来自 `git diff --numstat -z`，跟着状态刷新一起在线程池上读；只跑有改动的一侧（只有未跟踪产物时不跑工作区 diff、没有暂存改动时不跑 `--cached`），解析按 span 切分不提字段子串，也不逐文件开进程。
- 刷新合并：一轮状态读取在途时再来的刷新请求只置一个待办位，等这一轮落地后再补一轮；忙碌态（暂存/切换分支等）的重绘复用上一次快照，不再多开一组 `git status` + numstat。
- 「更多」区展开时，stash 与 worktree 列表在后台读、按脏位缓存；收起时连读都不发起；比较节的审查层按比较结果缓存（路径 → 层），重画只做字典查找；`.gitattributes` 在设置比较结果时读一次（上限 256 KB），不在重画里碰文件。已看标记每次点击写一次 `desktop.json`（原子写、小文件）。
- 多仓库扫描只在面板构造与手动刷新时跑：按目录结构 stat `.git`，深度 ≤4、上限 32 个仓库，跳过 node_modules/dist/build/bin/obj 等依赖与产物目录、隐藏目录与重解析点，不起 git 子进程；面板里的其他读盘仍跟着当前选中的仓库。审查层按路径字符串分类，不读文件内容。
- Git 面板可见时每 2 秒在后台做签名 stat（`HEAD`、`index`、`packed-refs` 与 `refs/**`，单次微秒级，不启动 git）；签名没变就不读状态。签名向上找包含 cwd 的 `.git`，读取在 `Task.Run` 里跑，UI 线程只比较结果。签名是两个 64 位累加哈希（引用与索引分开，不排序、不留引用目录的字符串），引用那一半变了才重读提交图，暂存不会多跑一遍 `git log`。签名在 `git status` 之后才记，因为 status 自己会重写 index，先记会把那次重写当成「又变了」。面板收起、切到别的分段、窗口最小化或隐藏到托盘时整条轮询跳过；提交框有焦点时自动刷新让路。
- 图与比较的文件列表「加载更多」只追加下一页行，不重建整节；图的重建只替换滚动视口的内容，视口实例与滚动位置保留（展开提交、翻页都不会跳回顶部）。比较节的正文有 120 DIP 下限，旧布局读回时抬到下限，基准/目标与比较按钮不会被节高裁掉。
- 提交详情与分支比较的文件列表各只折出前 50 行，其余走「加载更多」；两份读取（`git show --name-status`、`git diff --name-status`）连同各自的 `--numstat` 一趟在线程池上跑，加载期间显示「正在读取提交文件…」/「正在比较…」，不再在点击那一刻冻住面板。
- 图片管线（`PiWeft.Imaging`）按「解码一次、重采样一次、编码候选最小者」组织：限制内的图只做解码校验后原样返回（1920×1080 ≈ 15 ms）；超限图应用 EXIF 方向后 Lanczos3 重采样，PNG 与 JPEG 质量阶梯里取进预算的最小者，仍超再按 0.75 递减。重采样器是分离式两遍：水平方向「源驱动散射」（每个源像素只预乘一次，按反向权重写目标行）+ 垂直方向 `Vector<float>` 累加，分带相互独立并行；`ArrayPool` 复用行缓冲、`ref` 局部写避开边界检查、不透明图走无预乘快路径。12 MP（4032×3024 → 2000×1500）端到端从 ~2.4 s 降到 ~0.62 s（其中重采样 1.9 s → 0.33 s，8 核），2560×1440 ≈ 0.25 s，1920×1080 只做解码校验 ≈ 14 ms。方向变换按 `uint`（RGBA 四字节）整体搬，并给 8 个方向各写一条专用循环。附件归一化在线程池上跑，`read` 工具也把读文件与解码移出 UI 线程。
- 诊断分帧档（约百纳秒/0 B）、计数档（30–50 ns/0 B）、明细档（约 2 µs/~870 B）；`Slow` 的 detail 延迟到超过阈值才格式化，流式追加只计数+采慢样本。空闲也写 `runtime.window`，便于判断堆趋势。
- 滚动/首次打开复杂会话的剩余长帧主要来自框架的文本重录、交换缓冲与 GL 上下文初始化，应用侧不再收窄。
- `grep`/`find` 的 ignore 匹配不再用正则：每条规则编译成 `/` 分段 + 段内 `*`、`?`、`[...]` 的 glob。纯名字与 `*.ext` 进字典；名字通配按首字符分桶（`[Bb]in`、`[Dd]ebug*/`），`*` 开头的再按末字符分一次；路径规则按首段分桶，`**/x/...` 按 x 或 x 的首字符分桶，`**/x` 直接退化成名字规则。路径按段切一次、所有路径模式复用切好的段（旧实现每次试 `**` 都重新 `IndexOf` 切一遍）。
- 命中后的求值不再全表扫描：正向命中且没有否定规则命中时，最后命中的必然是正向规则，直接返回「忽略」；只有真的存在否定命中才按序逐条求值。vendored 的 196 条规则层因此从 11 µs/条目降到 5 µs，80 条规则层从 2.4 µs 降到 0.85 µs（单线程测量）。
- 遍历改成流式：一个目录一个工作项，`ConcurrentBag`（线程本地 LIFO + 窃取，对应 `ignore` crate 的 crossbeam-deque）分发，`ProcessorCount` 个 worker 消费；第一个子目录就地继续、其余入队。条目在 worker 线程上直接交给访问者，非空结果入 `BlockingCollection`，消费方边遍历边取，不再有「整棵节点树 + 按序装配」那一层。**输出顺序因此是完成顺序**（rg/fd 也不保证顺序），换来每趟少一次树构建与一次全量装配。
- 规则链写时复制：没有 ignore 文件的目录（绝大多数）直接共享父节点的层列表，只有真的压栈才复制。目录列举列表、路径缓冲按 worker 复用；`grep` 的 `FileScan` 里显示路径、行表、前导上下文队列全部惰性分配（无命中的文件不产生这些分配，也不进结果队列）。每趟遍历分配 12 → 10 MiB。路径缓冲每个 worker 复用（对应 `ignore` 的 `PathBuf` push/pop），只有留下来的条目才 `new string`。单趟 `FileSystemEnumerable` 拿名字与 d_type（不再 `GetFiles` + `GetDirectories` 两趟），相对路径按「当前目录前缀 + 名字」切片，规则基准目录只做一次前缀比较。子模块边界按整栈快照还原（此前进入嵌套仓库会永久丢掉祖先规则，本仓多列出 7,213 个 `bin`/`obj` 文件）。输出与 `rg --files --hidden` 逐行相同。
- `find` 的 glob 匹配与 `grep` 的扫描都在 worker 线程上做（访问者返回匹配结果或扫描结果），消费方只收集/合并。`grep` 的合并就地做：每到达一个文件结果就按上限与尾随上下文裁决，不再攒一份 `List<FileScan>` 再遍历。命中额度用完时遍历停止下探（`rg` 命中够数也会杀掉搜索），因此**撞到上限时的结果集不保证顺序一致**，与 rg 相同。
- `grep` 读大文件走 mmap（≥1 MiB）：映射出来的字节直接做 SIMD 查找，不复制、不用池化缓冲（`MemoryMappedFile` 只能通过指针取 span，`PiWeft.CodingAgent` 为此打开 `AllowUnsafeBlocks`）。映射失败或非普通文件退回分块读。匹配分两条路。字面量（`literal`，或 pattern 里没有正则元字符）走字节匹配：`SearchValues<byte>`/`IndexOf` 直接在字节上找，命中后才解码那一行；无命中时整份文件只做一次 SIMD 查找。正则走字符路径，但先用 pattern 里最长的字面量片段做块级预筛，整块不含该片段就不解码。小文件按 32 KiB 分块读（切点对齐换行符），缓冲落在共享线程本地槽位，避免为 20 MB 以上的文件租 LOH 数组。上限与尾随上下文在合并阶段裁决。
- `write` 不再整份 `Encoding.GetBytes`：改成 16 KiB 字符分块 + `Encoder.Convert` 写进池化缓冲（峰值分配从「内容大小」降到 ~48 KiB），`FileStream` 关掉内部缓冲并声明顺序写。10 MB 写入 16 ms → 8.9 ms。有测试逐字节比对一次性编码结果（含分块边界上的代理对与孤立代理项）。
- `edit` 的行级 diff 从全表 LCS（2 万行两侧 1.6 GB、23 s）换成「公共前后缀 + 两侧唯一行锚点 + 最长递增子序列」，内存与行数线性；2 万行单处替换 24.7 s → 24 ms，patch 只含改动附近的 hunk。
- JSON Schema 的 `$ref` 解析按 schema 根缓存（`ConditionalWeakTable` + `ConcurrentDictionary`），同一工具每次调用的参数校验不再重走 pointer。
- `auth.json` 只读缓存按路径 + mtime + 长度判新鲜，写入路径（`WriteRoot`、`OAuthStore.Write`、`CodexAuth.Save`）显式失效。模型选择器每次打开都问一遍 `ReadApiKeys`，此前每次都是读盘 + 解析。
- 模型目录的 `List` / `ChatModels` / `ImageModels` / `ClassifierModels` / `FindById` 缓存成不可变快照，`Add`/`Remove` 推进版本号后清空；并发读不会把旧快照写回。桌面模型选择器与 `ResolveModel` 不再每次分配新列表。
- 系统提示文本（`GetText(SystemMessage)` 的章节拼接）按实例缓存，用 `ConditionalWeakTable` 而不是 record 字段：`with` 出来的检查点快照不会继承旧文本。每请求省一次几十 KB 的拼接。
- `Transcript.Normalize` 把章节拼进 `Content` 后不再保留 `Sections`：此前 provider 的 `GetInitialSystemText` 会再追加一遍，系统提示整段发两次。
- 纯追加的 `CustomMessageEntry`（子代理回报、关联会话消息、todo brief）进入增量投影，不再每条整段重建投影。
- 重复工具调用签名直接遍历 `JsonNode` 算 FNV，字符串只取前 512 字符加长度：`write` 带 MB 级正文时不再为 64 位签名生成整串。
- 会话事件订阅分两类：外部订阅（UI、RPC 输出）异常隔离并记 `Trace`，内部落盘订阅仍传播异常；一个渲染回调抛错不再让整轮会话失败。
- `SessionManager.Entries` 改成增量快照：缓冲区持条目引用，已扫描到 `_fileEntries` 的哪一行与那一行的载荷引用都记着，追加时只接新增的几行，只有列表被整体改写或插入/删除才重建。视图是 `(数组, 计数)`，扩容换数组，已经发出去的快照不会被后续追加改写；结构体枚举器让每轮 `foreach` 不再分配。2 万条会话再追加 2000 条、每次都读 `Entries`：1829 ms / 337 MB → 1.9 ms / 0.94 MB。`dotnet run -c Release --project tools/PiWeft.SessionBench -- entries` 复现。
- `FoldEngine.Status()` 复用请求路径刚算过的数值：`Transform` 把 `_statusRevision` 一并推进，缓存命中时不再摊整份投影（此前每追加一条，界面那一次读都要重跑 `ItemsFor` + `FoldPrune.BuildView`）。`StatusRecomputes` 计数供 `StatusAfterARequestReusesTheFreshSnapshot` 断言。

## 为什么不做历史分页

- 桌面打开会话必须拿到全部条目（分支、fork/编辑、搜索、todo、`context_edit` 重放、压缩边界）。
- 字节偏移索引与全量解析成本几乎相等；唯一收益「同文件未变更再打开更快」需要一个只靠索引工作的读取路径，正是被砍掉的分页。
- 条数不是内存上界：199 条短消息 + 1 条 20 MB 工具输出仍是 20 MB；按字节预算切页会破坏「一页 = N 轮」语义。
- 常态打开中位 ~5 ms、p90 80 ms；唯一 1.7 s 的样本是 45 MiB 外部 transcript 导入产物。
- 若将来接入，触发条件应按字节阈值（如 32 MiB）隔离异常，而不是全局替换。

## 为什么行模型不用 union

轨迹面板/时间线的行模型（`LedgerRow`、`TrajectoryLedgerItem`）保持 `class`，不换成 C# 15 的 struct union：

- MewUI 的条目管道是 `object` 的：`IItemsView.GetItem(int)` 返回 `object?`，`IDataTemplate.Bind` 的公共入口接收 `object?`。行对象进列表时就装箱了，换成 struct 只会多箱几次，每次 rebind 都算一次。
- 自注册 `MewProperty<LedgerRow>` 也不行：`PropertyValueStore.Entry` 的 `Value`/`RawValue` 都是 `object?`，任何 `MewProperty<T>` 的 `T` 都会装箱。
- `Tag` 换强类型字段只能省一次属性查找与一次转型，与分配无关；行控件已改用 `LedgerRowView.Row`（`TrajectoryView.cs`）就是这个微清理，不再扩。
- 真要零分配，前提是把 MewUI 的条目管道泛型化（`IItemsView<T>`、模板只走强类型），那是改上游子模块。而账本按 `turnWindow` 分窗、行数几百、每秒重建一次，单行 32 B，收益 ~10 KB/s，不值。
- 这一块真正值得做的是**行视图复用与增量 diff**（重建行表时复用未变的行），不涉及 MewUI 也不涉及 union。

## 第三方包升级记录（2026-12-26）

- Markdig 1.6.0 → 1.8.0、MiniPty 1.6.0 → 1.7.1、Microsoft.Extensions.Logging 11.0.0 → 11.0.1、Test.Sdk 18.12.0 → 18.13.0、xunit.runner.visualstudio 4.0.1 → 4.0.2、Jint 5.0.0-preview.2428 → 5.0.0-preview.2846、Sdcb.SimdCodecs 2.0.0 → 2.1.0。Tmds.DBus.Protocol 继续跟随 `external/MewUI` 的 0.94.2，不跨 0.95.2。
- 已改：`MarkdownHtml` 用 Markdig 1.8 的 `ConfigureHtmlRenderer` 把 `SafeLinkRenderer` 挂进管线，导出走 `Markdown.ToHtml` 的池化 `HtmlRenderer`，不再每次 new 一套渲染器重跑 Setup；Jint 丢弃完成值的顶层脚本改用 `Engine.Execute`（扩展注册表/prelude/入口与 codemode 启动），`ManualPromise.Resolve` 直接传 CLR 字符串。
- 已补：Markdig 1.8 的 `TomlFrontMatterBlock` 继承 `YamlFrontMatterBlock`，沿用元数据跳过；`MarkdownViewTests.TomlFrontMatterIsSkippedLikeYaml` 守着。
- 已核对不改：MiniPty 1.7.1 的 Windows 输出合并已并入 `ReadOutputAsync`（`ReadOutputCoalescedAsync` 仍是 internal），Unix `KillProcessTree` 默认关，交互式终端不启用；Sdcb 2.1 的 PNG 编码 session 默认单帧（项目只用 `PngWriter.Encode`），流式 API 不适用于内存字节管线；Jint 5 的主机错误消息脱敏不影响现有桥（失败都以字符串落定）。
- 验证：`dotnet build PiWeft.slnx` 0 错误（MewUI 子模块原有 6 条 CS1573 警告）；`xvfb-run -a dotnet test PiWeft.slnx` 全量通过；linux-x64 CLI/桌面 NativeAOT 发布成功，`pi --version` 报 `1.12.0`、桌面 `--self-check` 正常；独立 NativeAOT 探针跑通 `ScriptFunction` 与 codemode 的 `Engine.Execute`、工具桥、正则路径。

## MewUI 7b001707 升级记录

- MewUI 子模块 75626315 → 7b001707，85 个提交。全量重建 0 错误，MewUI 上游原有 6 条 CS1573 警告，与上一版相同；增量构建 0 警告。
- 已改：删除 `LinuxPrimarySelection.cs`、`X11PrimarySelection.cs` 和 `PrimarySelectionText` 的文本框观察者与扩展方法，改用 MewUI `PlatformServices.PrimarySelection` 与原生 `TextBox`/`MultiLineTextBox` 中键粘贴。应用只保留 Markdown 与终端屏幕的发布、终端读取桥接；全部 `.PrimarySelection()` 调用点清理，多行文本框原先默认的平滑滚动改显式 `.SmoothScrolling()`。
- 已改：剪贴板读取改为异步。`SessionTab` 的粘贴命令返回 `_composer.PasteAsync(context.CancellationToken)`，`TerminalDock` 用 `Clipboard.GetTextAsync` / `PrimarySelectionText.ReadAsync`，X11 选区往返不再占住 UI 线程；MewUI 的粘贴过期保护负责丢弃读取期间草稿、选区或窗口已变化的文本。
- 已改：`PrimarySelectionText` 保持 4M 字符上限，空选区和清空不覆盖上一次 PRIMARY；Markdown 与终端的去重逻辑不变。新增 `ReadReturnsPlatformTextAndTreatsCancellationAsEmpty` 与 `ContextMenuPasteCommandWaitsForClipboardReadWithoutBlocking` 测试；删除的自写 X11 测试由真实 X11 smoke 覆盖。
- 已改：`tools/desktop-primary-smoke.py` 用真实点击加 Ctrl+A 产生用户手势选区（MewUI 不再为程序化 `SelectAll` 发布 PRIMARY），检查 Markdown 导出、外部 xclip 读取与持有 PRIMARY、CLIPBOARD 不串、原生中键粘贴。脚本注明 Xvfb 需 `-screen 0 1280x820x24`；默认 640x480 会把输入框裁到屏幕外。
- 已核对不改代码：`FrameRendered` 改在提交呈现后触发，`Diagnostics.ObserveFrame` 仍覆盖应用请求到帧结束，注释与帧档口径不变；`ScrollViewer` 与 `TextBase` 新绑定属性、变高列表按实测行填充与高度平衡、文本测量加速、内存与保留合成修正均不需要项目侧接线。`MainWindow.Startup` 的 X11 图标重设规避仍保留：`X11WindowBackend.CreateWindow` 里 `ApplyIcon()`（926 行）仍在 `_cardinalAtom`（939 行）赋值前调用。`SmoothScroll` 的像素吸附继续保留。
- 已更新文档：`docs/01-parity.md` 的 Linux PRIMARY 节改描述 MewUI X11 宿主管理 PRIMARY/CLIPBOARD 与中键开关；上一版记录里 `PrimarySelectionText` 两处绑定已随观察者一起删除。
- 自动获得：X11 选区服务复用主连接与隐藏窗口，进程退出时 CLIPBOARD 交给剪贴板管理器或 Wayland `wl-copy` helper；不再需要项目内的自写选区实现与事件线程。
- 验证：`dotnet build PiWeft.slnx -t:Rebuild` 0 错误，6 条 MewUI CS1573 警告，增量构建 0 警告；`xvfb-run -a dotnet test PiWeft.slnx --no-build` 10 个项目 4761 项全部通过（Desktop 1823）；`xvfb-run -a -s '-screen 0 1280x820x24' python3 tools/desktop-primary-smoke.py` 通过；`dotnet publish src/PiWeft.Desktop/PiWeft.Desktop.csproj -c Release -r linux-x64` 成功，产物 95,696,064 B，`--self-check` 正常，发布版同一 PRIMARY smoke 通过。

## MewUI 75626315 升级记录

- MewUI 子模块 5a7f5b7c → 75626315，32 个提交。PiWeft 各项目构建 0 警告；MewUI 新补的 XML 文档注释有 6 条 CS1573（`FrameworkElement.Styling.cs`、`StyleScopeResolver.cs`）。`xvfb-run -a dotnet test PiWeft.slnx` 4567 项通过；linux-x64 桌面 NativeAOT 发布成功，`--self-check` 与 `--ui-smoke thinking` 通过；Xvfb 下 `--ui-smoke stream` 到 `ui smoke ok` 退出码 0，无异常。
- 已改：`FadePopup` 的动画时钟附着到淡变内容。MewUI `329dc806` 修了 `Opacity` 跨零时父级合成不失效，之前“附着后弹层停在淡入早期帧”的根因消失；`AnimationClock.AttachTo` 经弹层 portal 解析到宿主 `PopupWindow`，弹层淡入淡出期间只有弹层窗口按帧重绘，不再带动所有窗口。用 `--ui-smoke thinking` 逐帧抓 root 比对：淡入中间帧逐级变化，终帧与改前逐像素一致。
- 已核对不改代码：`b0ab245d`、`562194eb`、`05549648` 让条目容器从自身样式取 padding、边框画在条目之上、行样式变化后重排条目值。PiWeft 已用 `ItemsLayout` / `RowsLayout` 与 `.ItemPadding(...)`，`ModelPicker` 的 `ItemContainer` 样式规则继续落在所有者默认样式之上；`TreeView.ItemPadding` 改为可空后两处赋值语义不变。
- 已核对不改代码：`14d8fd34` 只改 MenuBar 下拉与子菜单的字体/指标传递，`9ce0ae55` 只改子菜单跟随窗口；PiWeft 只用根 `ContextMenu`，没有子菜单或 MenuBar。`f557dc1b` 让弹层阴影跟随内容圆角，PiWeft 的 `FadePopup` 卡片已设 `CornerRadius`，阴影自动对齐。
- 已核对不改代码：`951f8304` 修扩展标题栏命中偏移，PiWeft 的 `MainWindow` 窗口 `Padding` 为 0，标题栏命中仍由应用侧 `AttachTitleBarDrag` 接管。`89a5f9a9` / `e80586b4` / `56de350e` 改模板部件状态绑定，PiWeft 没有这些控件的自定义模板，`StickyExpander` 的 `Template = null` 不受影响。`e40b70f8` 恢复过时 API，但 PiWeft 仍走 `ItemsLayout` 与 `MouseEventArgs` 重载，构建没有过时警告。`c5a3648f` 只改文档，`PrimarySelectionText` 的两处绑定没有本地值覆盖。
- 已核对不改代码：`b816bb8b`、`01b52e49`、`6da9d4f1` 的 ButtonGroup / ToolBar 默认样式本项目不用；`ceba5f7b`、`f15d3c72`、`f0e267cf` 的 macOS 可调整大小与关键窗口切换只影响 MewUI 内置对话框，`MainWindow` 本就 `Resizable`。`b029c1ae` 的 `GetPopupWorkArea` 未采纳，弹层继续限制在显示器工作区。
- 自动获得：X11 按输出读取刷新率并按其节奏重绘，渲染循环上限取所有窗口所在输出中最快的一档；PiWeft 诊断的掉帧阈值已经从实际帧间隔反推目标 FPS，不需要改动。Windows 的字体目录扫描改为只加载 `FontResources` 注册的文件，`AppFonts` 三个内嵌字体受益。Direct2D 的图层复用、可见区透明度层、设备丢失释放与嵌套文本设置，`Grid` 分配去除，MewVG 0.11.2 与字形图集两格间隔，透明度分组 / 位图缓存 / 离屏绘制 / 分数缩放滚动噪声修正，均不需要项目代码适配。
- 仍保留：`MainWindow.Startup` 的 X11 图标重设规避。`X11WindowBackend.cs` 的 `ApplyIcon()` 仍在 `_cardinalAtom` 初始化之前（624 / 918 行），首次设图标仍被跳过。`SmoothScroll` 的中间步进像素吸附继续保留：它跳过同像素重复写，避免无谓的 `ScrollChanged` 与 arrange；`a2a38607` 只补齐了分数缩放下的位置噪声判断。`tools/PiWeft.AotSmoke` 在升级前已因内嵌模型目录不再含 `anthropic/claude-sonnet-4-5` 而失败，本次未改它；桌面 NativeAOT 已改用 `--self-check` 与 `--ui-smoke thinking` 验证。

## MewUI 5a7f5b7c 升级记录

- MewUI 子模块 8dca070e → 5a7f5b7c，24 个提交（原 v0.23.0）。不改代码就能构建（0 警告）；全量测试 4222 项通过；linux-x64 NativeAOT 自检通过。
- 已改：标题栏在 X11 上按下只记起点并捕获鼠标，指针离开 4 DIP 后才调 `DragMove()`。按下立刻发起 WM move 会让窗口管理器拿走指针，双击的第二下落不到窗口，MewUI 的 X11 标题栏也改成同一套阈值手势。Win32/macOS 保留单击立即拖动，macOS 的 AppKit 拖动要 mouse-down 事件。
- 已补：右侧面板页签条接入同一套拖动与双击，三段标题栏的空白处都能拖窗（原来只有左段与中段）。`RightPanel` 增加可选构造参数 `attachTitleBarDrag`，`MainWindow` 传入 `AttachTitleBarDrag`；指针来源判定跳过按钮等可聚焦控件，因为 `MouseDoubleClick` 单独冒泡且按钮不处理它，否则双击页签会最大化窗口。`RightPanelChromeTests` 守着接线与判定。
- 已核对不改代码：`9b546db5` 把 `_NET_WM_STATE` 的 MAXIMIZED_HORZ / VERT 放在同一条消息里，xfwm4 下最大化/还原才生效；`966e12e5` 把 X11 wake pipe 改成非阻塞并每轮排空，渲染慢于帧上限时不再写满管道后卡住 UI 线程；`53622f01` 让子元素持有捕获时祖先保持 Hot，内置 Slider 拖动圆钮离开控件不再丢悬停态；`e72da9ae` 把 MewVG 渐变 LUT 上限从 128 提到 1024 并回收闲置 120 帧的项；`ad9a8cc5` 让 Direct2D 渐变 stop 按值共享；`ca4d3c25` 的 opaque scope 与 `e389ad93` / `5a7f5b7c` 的 GDI 修正不在本项目路径。
- 未采纳：X11 的 `ExtendClientAreaTitleBarHeight` 会去掉全部 WM 装饰并接管空白标题栏的移动、双击与触摸，但 `Window.IsExtendedTitleBarCaption` 只把非焦点 `Panel` 当空白。PiWeft 的三段标题栏空格子命中的是 `Border` / `TextBlock`，页签按钮内容又是 `StackPanel`，它的间隙会被当成 caption，点页签空隙会变成拖窗。圆角与 `ShadowDecorator` 落影还要 `AllowsTransparency`，继续用应用侧拖动。
- 仍保留：`MainWindow.Startup` 的 X11 图标重设规避。`X11WindowBackend.CreateWindow` 里 `ApplyIcon()` 仍早于 `_cardinalAtom` 初始化，首次设图标仍被跳过。`MewUI.Framebuffer` 元包、样例与文档改动不涉及本项目。

## MewUI a53d98cd 升级记录

- MewUI 子模块 84dd74c8 → a53d98cd（40 个提交）。要改代码才能构建：`Popup.ShowAt(...)` / `MoveTo(...)` 换成属性锚点（`PlacementTarget`、`PlacementRect`、`Placement`，再置 `IsOpen = true`），落在 `FadePopup`、`HoverHints`、`ConversationOutline` 三处。`PlacementRect` 与 `Element.Bounds` 同一套窗口坐标，Viewbox 这类祖先只在绘制时套的变换由框架补，`HoverHints` 里手工 `TranslateRect` 反算的那一层因此删掉。
- `Popup` 的 chrome（落影与材质）不再对应用暴露（`PopupChrome` 是 internal）：`FadePopup` 只淡内容，落影随首帧出现、随末帧消失。`FadePopup.IsOpen` 也不再是 `Popup.IsOpen` 的别名——后者是打开意图，锚点还不在窗口里时同样为 true，现在按内容有没有视觉根判定。
- 默认样式的状态触发器现在排在应用样式 setter 之上（`StyleDeclarationOrder` 的 `DefaultStateTriggers` 阶段）。`AccentSegmentButton` 的禁用触发器补回 `Background`，否则禁用时底色落回内置按钮的深灰。
- `Expander` 的默认样式自带控件模板（`ExpanderTemplate`，带 `PART_HeaderToggle`），正文可见性由模板里绑到 `IsExpanded` 的 `IsVisible` 控制。`StickyExpander` 显式 `Template = null` 保持 Header/Content 直接可见，代价是模板承担的测量与标题点击要自己实现：`MeasureContent` 收起时不量正文（否则组体缩不回去），`OnMouseDown` 与吸顶分支共用「同一次事件对象」判定按下是否起于标题。
- 不改代码就得到的：`SystemBackdropElement`、`ShaderFilter`、`ColorEditor`/`ColorWheel`、`GridView` 列头，以及模板部分（`TemplatePart`、`PART_*`）与 `IsOpen` 式弹层。`SegmentedBase`/`SegmentButton`/`SegmentStrip` 删除，换成 `SegmentedControl` + `SegmentedItem`（本项目只用样式名 `pi-segment-button`，不涉及）；`MewDock` 的 `Flex*` 类型整体改名 `Dock*`（不引用）。
- 验证：`dotnet build PiWeft.slnx` 0 警告 0 错误；桌面 1631 项测试通过，全量其余项目通过。

## MewUI 84dd74c8 升级记录

- MewUI 子模块 2f6943d → 84dd74c8（45 个提交）。要改代码才能构建：`MouseEnter`/`MouseLeave` 现在带 `MouseEventArgs`（7 个文件里的订阅、`PaneSash` 与 `MarkdownParagraphView` 的重写）；`ItemsControl`/`TreeView` 的 `FixedHeightPresenter(...)` 与 `ItemHeight` 换成 `ItemsLayout`（8 处，`RowsLayout { ItemHeight = ... }`，默认 `Anchor = Top` 与旧扩展一致）。
- 已采用 `AnimationClock.AttachTo(Element)`（本轮转公开）：`SmoothScroll`、`StreamPump`、`MarqueeLine` 扫光、`OverlayFade` 的时钟附着到目标元素。未附着的时钟把渲染需求标成「全应用」，流式、滚动、淡出期间每个窗口都逐帧重绘；附着后只有元素所在窗口重绘。`NeedsFrames` 那几道闸保留：附着只管重绘需求，回调仍会每帧跑。
- `FadePopup` 的时钟没有附着，这是踩过的坑：附着后淡入只走 retained 重绘，弹层子树不会被重新录制，屏上停在淡入早期那一帧（卡片发黑、文字发灰），指针移到弹层上才恢复。200/120 ms 内所有窗口陪着重绘的代价可以接受；`OverlayFade` 不适用这个结论，它在设置页与命令面板（两种都是静态内容）上实测淡入完成后的帧与「无附着」一致。
- 已采用 `Window.CaptureMouse(UIElement, Action?)`：`PaneSash` 拖动与 `MarkdownView` 拖选在捕获被抢走或平台收回时收尾，不再把 `_dragging`/`_dragSelecting` 留在「正在拖」。`PaneSash` 因此删掉 `OnMewPropertyChanged` 重写。
- 已采用 `Window.PreviewMouseDown`：`HoverHints` 改在预览阶段取消。内层控件把按下标成已处理后冒泡就断了，窗口的 `MouseDown` 收不到，提示会一直留到指针离开。
- 不改代码就得到的：Linux MewVG 的文字按最终缩放栅格化，缩放或变换下的文本不再从 1x 位图放大；`Lerp.Color` 改在预乘 alpha 下插值，样式颜色过渡不再经过透明色的色相；「溢出型缓动提前结束动画」修的是 `PropertyAnimator` 按 progress 判完成，本项目时钟走线性与自定义 ease，不受影响。
- 未采纳：`Panel.ZIndex`（层级都靠固定的 `Grid`/`DockPanel` 子序）；`ScrollMode.Hidden`（滚动宿主依赖滚动条槽位与 `AutoHideScrollBars`，隐藏滚动条会改布局）；`Style.Conditions`、`StateTrigger.Transitions`、`Transition.Delay`（选中态靠两个命名样式切换，条件触发器要求先把它写成属性）；`TextElement.LineHeight`/`LetterSpacing`（Markdown 自己排版，走 `TextParagraphStyle.LineSpacing`）；`TextHintingMode`（项目没有会动的 transform）；automation 附加属性（`Aprillz.MewUI.Automation.Enabled=false` 已把整条链裁掉）；`MewObject.ObserveProperty`（`PrimarySelectionText` 那两处绑定的值没人读，能少两个属性注册，但改的是 Linux PRIMARY 的触发路径，不值）；`ImageSource.TryDecode`、`ScrollViewer.Extent*`（`SmoothScroll.Maximum()` 现在读滚动条 `Maximum`，与 `GetMaxDip` 是同一份取整结果，换 extent 会引入亚 DIP 偏差，边界与跟底容差要重测）；`GridView` 列对象化（项目不用 `GridView`）。
- 验证：`dotnet build PiWeft.slnx` 0 警告 0 错误；桌面 1573 项测试通过；xvfb 下 `--ui-smoke` 与 `--smoke-tab settings` 起窗截图核对起始页、设置页、展开的侧栏、Git 面板、命令面板，滚动与弹层淡入逐帧对齐；AOT 体积见上表。

## MewUI 2f6943d 升级记录

- MewUI 子模块 c2cd7ef → 2f6943d（6 个提交）。不改代码就能构建；桌面 1422 项测试通过，全量其余项目通过。
- 已删 `X11WindowMapping`。X11 后端的 `Hide` 改成 `XWithdrawWindow`，`PresentSurface` 对撤销过的窗口重新 `XMapWindow`，并把尺寸提示标成 `USPosition`，让 WM 用窗口自己记住的位置。托盘唤回、二次启动唤回都走这条路径，不再需要应用侧另开 X 连接补一次映射。`tools/desktop-tray-smoke.sh` 通过：关窗即隐藏、后台流式继续、二次启动把隐藏窗口唤回可见。
- 已核对不改代码：`FrameworkElement` 的 arrange 用 `UnclippedDesiredSize` 补回被测量约束裁掉的部分，只在 arrange 槽比测量约束宽时生效；本项目自绘面板都传显式 arrange 矩形，`MarqueeLine` 的 `_lineWidth` 也来自无限宽测量，语义不变。Direct2D 的 `ITargetReadScopeContext`、圆角裁剪下的 backdrop、DWrite 字族回退只让彩色字族吃 emoji 区间，都只走 Windows 后端。macOS 的 `PresentSurface` / `IsHidden` 与 X11 是同一处改动。

## MewUI c2cd7ef 升级记录

- MewUI 子模块 45428e1 → c2cd7ef（11 个提交）。升级后不改项目代码能构建；桌面 1315 项测试通过，全量其余项目通过。
- 已采用：`Application.Create().WithApplicationId(...)`。桌面把 `com.mystivaid.piweft` 交给平台，与 `scripts/package.ps1` 的 `CFBundleIdentifier` 一致；Windows 得到 AppUserModelID，Linux 的 `WM_CLASS` res_class 用它。xprop 实测 `WM_CLASS(STRING) = "dotnet", "com.mystivaid.piweft"`：res_name 是启动进程名，AOT 原生启动时是 `PiWeft`。
- 已核对：X11 `MewVGX11GraphicsFactory` 的 display 关闭通知、macOS MewVG `Clear` 的裁剪修正都落在本项目的调用路径之外；项目没有 `TrayIcon`。
- 已量：AOT 体积见上表，+471,616 B。产物里能看到 `Tmds.DBus.Protocol` 与 `TrayIcon` 符号。

## MewUI 45428e1 升级记录

- MewUI 子模块 553f28d → 45428e1（75 个提交）。升级后不改项目代码就能构建，桌面测试 1237 个全部通过。
- 已采用：`Application.ShutdownRequested`。系统注销/关机时先标位，`MainWindow.OnClosing` 跳过设置页的未保存确认：系统退出不等人，一个确认框会拖住整个会话结束。
- 已核对：SIGTERM 的清理由 MewUI 兜住。X11 后端 `Dispose` 先 `RaiseClosed` 再销毁原生窗口，窗口 `Closed` 里的收尾（中止在途轮次、终端子进程、摘要落盘、窗口几何）照常执行，原生窗口此时仍可读 `Position`；升级前进程被运行时直接终止，这些都不会执行。
- 已修：桌面测试偶发 `VisualTree.Visit` 越界（`SettingsUsageSectionReusesTheSamePanel`，全量约 3 次 1 次）。根因是 `UsageStatsPanel` 在没有 dispatcher 的测试里直接从扫描线程完成 UI 更新，与测试线程的树操作撞上 MewUI 的进程级静态遍历栈。`SettingsView` 现在保存分区后台任务（`WaitForSectionWorkAsync`），测试等它落地再动树；另补程序集级 `CollectionBehavior(DisableTestParallelization = true)` 兜底。连跑 3 次全量 1237 项无失败。
- 未采纳的新能力：`Window.SystemBackdrop` 要求 `AllowsTransparency`，本项目窗口是不透明自绘框，Linux 的 MewVG 后端也不提供材质；`BackdropFilter` 是毛玻璃视觉，DESIGN.md 不用；`TrayIcon` 没有常驻托盘需求；`MultiBinding` 面向多来源复合绑定，本项目 7 处绑定都是单来源；`IGraphicsContext.GlobalAlpha` 改为相对框架 alpha，项目没有直接使用它。
- 已核对仍要保留的项目侧规避：`SvgImageSource.Tint` 只替换 fill，Lucide 是 stroke 图标，仍需加载时预替换 `currentColor`；TextBox 的 Placeholder 聚焦即隐藏，选择器与搜索框仍自绘提示；`ThemeManager` 的 seed 仍禁止在 `Application` 运行后修改。

## 本轮审计记录（2026-11-22）

口径：`dotnet build -p:AnalysisMode=All` 加人工读码；再用 `dotnet-trace`（`dotnet-sampled-thread-time`）与 `dotnet-gcdump` 对照运行时。

- 已修：`UsageStatsPanel` 的完成回调在无 dispatcher 时直接改树（测试竞态根因）。详见上方升级记录。
- 已修：7 处写配置的 `new JsonSerializerOptions { WriteIndented = true, Encoder = ... }` 改为共享 `PiJson.IndentedNodeOptions`。`JsonSerializerOptions` 构造要初始化转换器与缓存，每次写盘重建是白花；`ProjectTrust` 顺带从默认编码器换成可读转义，中文路径不再写成 `\uXXXX`。
- 已补：`ShellRunner` 最后一个 `DllImport` 换 `LibraryImport`（AOT 源生成，与其余 53 处一致）；`PumpAsync` 的局部锁换成 `Lock`，顺带消除 `CS9216` 装箱警告。
- 已补：`ProcessPrimarySelection.Dispose` 取消后释放 `_shutdown`；两处 `TaskCompletionSource` 加 `RunContinuationsAsynchronously`，continuation 不再内联在 dispatcher 回调里。
- 已删：`SessionTab.ComposerAttachments`（无调用方）。
- 采样结论：`--ui-smoke stream` 下应用侧函数只占主线程 0.3%，`SessionTab.Render` 之外全是 MewUI 的 Measure/Arrange（7.5% / 4.3%）与 MewVG 呈现；宿主的 `WaitForFrameBudget` + `WaitForWorkOrEvents` 占 34%。应用侧优化空间已经不在渲染路径。
- 堆对比：30 秒流式前后 20.6 → 20.9 MiB（+326 KiB），增长是字形/布局缓存与图标缓存；`HoverHints`、`TextFocusScrollGuard` 的按键都是 `ConditionalWeakTable`，无泄漏。
- 已核对仍不修：`CodingAgentSession._runAbort/_retryAbort` 由 `using` 释放（CA2213 误报）；`McpClient._output` 归 `McpProcess` 所有；`McpConnection._refreshGate` 等 `SemaphoreSlim` 无 `AvailableWaitHandle`，不 Dispose 不泄露；`ShellRunner` 每 25 ms 的 `Task.Delay` 是轮询空闲检测，换 `PeriodicTimer` 不减少分配。

## 本轮审计记录（MewUI 553f28d 之后）

只列有代码证据的结论。口径：`dotnet build -p:AnalysisMode=All` 加人工读码，再用 `--ui-smoke stream` + 诊断 `alloc/frame` 对照。

- 已修：流式增量解析的文档簿记每帧按整篇重建（文本单元下标字典、锚点表复制）。见上方「已落地的热路径」前四条。
- 已核对无问题：会话追加在 `_stateGate` 内写文件并在失败时回滚；`Utf8LineReader` 的零拷贝快路径与池化上限；`grep`/`find` 的字节扫描、`SearchValues` 预筛、mmap 阈值与上限即停；SSE 复用字节缓冲、每事件只留一份 `JsonDocument`；`Agent._listeners` 写时复制 + `volatile`；`CodingAgentSession` 的 run CTS 由 `using` 持有；诊断帧档/计数档常态零分配（有测试守着）。
- 分析器全量模式共 7571 条，逐类看过：`CA2000` 的 `StringContent`/`FormUrlEncodedContent` 是 GC 压力不是句柄泄漏（冷路径）；`CA2213` 命中的 UI 控件由可视树释放；`CA2012` 的 `List<ValueTask>` 是「收集后各 await 一次」的合法用法；`CA1508` 在 `union` 模式匹配上误报（`SessionLine` 的 `is` 分支被当成必真）。没有发现功能 bug。
- 没有采纳：`MewUITouch`/`MewUIEnvironmentDebugLogging` 等开关的裁剪收益未测，改行为不值；条目管道泛型化是改上游，理由见上一节。

## 本轮审计记录（2026-11-23）

口径：`dotnet build -p:AnalysisMode=All` 与人工读码；运行时用 `--ui-smoke tray` / `tray-idle` 的隐藏阶段读 `/proc/<pid>/stat` 的 utime+stime（4 秒窗口），AOT 发布版复测。

- 已修：隐藏到托盘后 CPU 99% 的根因是思考预览的 `AnimationClock`（`StreamPump` 逐字泵、`MarqueeLine` 扫光）只判断节点可见/在视口，不知道窗口已隐藏；MewUI 宿主因此持续渲染。`StreamPump.HiddenByWindow` 标记挂到 `SessionTab` 根，`SetActive`（后台标签）与 `SetWindowVisible`（隐藏/最小化）统一更新；排队中的 `_renderTimer.Start` 与 `Render()` 里的 `_busyTimer` 再判一次 `_windowVisible`，隐藏瞬间的在途 delta 不会把帧泵点着。`--ui-smoke tray` 隐藏阶段 3.97 s/4 s → 0.20 s/4 s（AOT 0.17 s），流式输出继续；`tray-idle` 隐藏 0.24 s/4 s，说明不是 MewVG 空转。
- 已修：单实例第二实例退出时无条件删 socket 文件（`Dispose` 不看是否持有监听 socket），下一次启动会把它当残留，同一项目能开出第二个实例。现在只有持有监听 socket 的首实例删除；测试覆盖第二实例退出后文件仍在。
- 已修：单实例监听循环把 `ReceiveAsync`/`onActivate` 放在 try 外，一次客户端 RST 或 dispatcher 已停就让激活通道永久失效。整轮包 try/catch，取消/释放退出，其它异常记日志后继续；测试用 `LingerState(0)` 造 RST。
- 已修：`desktop.json` 直接覆盖写，进程在写盘中途被杀会留下半截 JSON，下次 Load 回退默认值（窗口几何、项目、置顶、快捷消息一起丢）。改成同目录 `.tmp` + `File.Move(overwrite)`；测试断言无残留且可解析。
- 已修：设置页关窗确认只捕 `InvalidOperationException`，其它异常让窗口带着未保存草稿关闭且 `_exitRequested` 不复位。现在任何异常都按取消处理并记日志。
- 已核对未修：`LiveActivityClock`/`LiveDurationClock` 在隐藏时仍每 100 ms/1 s 改文本（剩余约 5% CPU 的一部分）；`AgentLoop` 单条消息内的工具并发无上限；`CloseTabAsync` 仍是 fire-and-forget。三项收益小或改动面大，暂留。

## 本轮审计记录（2026-12-04）

口径：`dotnet build PiWeft.slnx` 零警告；浏览器侧用 Wikipedia 的 Chromium 条目做样本（`Accessibility.getFullAXTree` 的 result 3 008 538 字节），同一进程内预热一轮后取 5 次最小值，分配用 `GC.GetAllocatedBytesForCurrentThread()`，输出哈希用来确认两条路径渲染结果逐字节相同。

- 已修（性能）：AX 树先 `JsonNode.Parse` 再渲染，3 MB JSON 摊成几十万个 JsonObject，耗时 121.8 ms、分配 39.1 MB。改成 `CdpConnection.SendRawAsync` 切出 result 的原始字节（`Utf8JsonReader` 只扫顶层键，不建对象），`AxTree.Render` 流式读成节点：23.3 ms、5.4 MB，渲染文本的 SHA-256 与旧路径一致。
- 已修（性能）：`PumpAsync` 每条消息 `MemoryStream.ToArray()` 复制一次，快照响应几百 KB 直接落进大对象堆。改成 `GetBuffer().AsSpan(0, Length)` 直接解析。
- 已修（性能）：发送侧 `Encoding.UTF8.GetBytes(message.ToJsonString())` 先生成一条 JSON 字符串再转字节。改成复用 `ArrayBufferWriter<byte>` 加 `Utf8JsonWriter` 直接写 UTF-8（不用 `JsonSerializer`：对 JsonNode 会走反射序列化，AOT 下有 IL3050 警告）。
- 已修（性能）：截图响应走 `JsonNode` 再用 `Convert.FromBase64String`，几百 KB 的 base64 会先变成同长度字符串。`ScreenshotPayload` 直接拿值的 UTF-8 切片走 `Base64.DecodeFromUtf8`。
- 已修（性能）：每次动作前后各问一次 `Page.getNavigationHistory`（响应带整段历史）。改为在快照与动作里记下地址，动作前用缓存比，动作后问一次。
- 已修（性能）：`AxTree` 里 `Collapse` 对每个名字都新建 StringBuilder，`StaticText` 判定还会把同一个父节点的名字折叠几十遍；根节点靠 childIds 反推要多建一个集合、多遍历一遍。改为无空白时直接返回原串、按节点缓存折叠结果、根判定直接用 `ParentId`。单看这几项在总耗时里只占几个百分点，主要成本在解析，但没有理由留着。
- 已修（bug）：`SendRawAsync` 遇到 `{"id":x,"error":{...}}` 会把错误当成空结果，AX 树失败会表现成「页面没有无障碍树」。空 result 时解析一次 error 并抛 `BrowserException`。
- 已修（bug）：`Base64.DecodeFromUtf8` 的参数顺序是 `bytesConsumed` 在前、`bytesWritten` 在后；用错会把消耗长度当写入长度，截图直接抛 `ArgumentOutOfRangeException`。由新增的 `ScreenshotPayloadTests`（3 项，纯函数不联网）抓到。
- 已核对未改：`ReadCrossOriginFramesAsync` 每次快照问一次 `Target.getTargets`，多标签页时带几十个 target 信息。改成事件缓存要引入 `Target.setDiscoverTargets` 的订阅状态，收益在快照量级下不明显，暂留。

## 多会话共享浏览器（2026-12-11）

口径同上一节：`dotnet build PiWeft.slnx` 零警告；浏览器用例真开 Chromium；AX 渲染用 5000 节点合成树（含基准自己的 `ToJsonString` + `GetBytes`，所以是上界）。

- 已修（bug）：`browser_read close` 原先杀浏览器，多会话下会打断别人。现在只关本会话的标签页；会话 Dispose 只让出宿主引用，最后一个让出的关 Chrome。
- 已修（bug）：用户手动关掉 agent 的标签页后，后续 CDP 命令全部报 `No session with given id`，会话永久报废。`EnsureAsync` 现在每秒最多验证一次 `Target.getTargetInfo`，失效就重建标签页并重算 ref，不在每次调用上多付一个往返。
- 已修（bug）：没有配置 profile 的会话每次崩溃重连都生成新的临时目录，登录态随之丢失。`BrowserHost` 在构造时把临时目录固定下来。
- 已修（性能）：`SendRawAsync` 的 result 从 `ToArray` 改为租用 8 MB 池（每桶 2 块）。3 MB 的 AX 树不再每次快照进 LOH；取消时已经交付的缓冲也会归还。第二次租同样大小实测分配 < 4 KB。
- 已修（性能）：AX 节点字典按 payload 字节数预估容量（`/256`，夹在 16–8192），5000 节点页面不再反复扩容重哈希。合成树渲染 16–18 ms。
- 已修（性能）：快照的 `Page.getLayoutMetrics`、`Page.getNavigationHistory` 与 `Target.getTargets`（跨源帧）并发发出，只等一个往返；AX 树仍等地址读完再发，避开「旧树配新地址」。
- 已修（性能）：`BrowserHost.EnsureConnectedAsync` 命中活连接时直接返回，不再每次工具调用抢一次信号量。
- 已修（性能）：`AxTree` 的节点身份从字符串改成 `AxKey`（int + 可选路径），有 `backendNodeId` 的节点不再为每次快照拼 `b123` 键；路径用共享 `StringBuilder` 维护，只在无 id 的节点上物化。热读未变化的行直接用 builder 的 chunk 比较，不先 `ToString`。
- 已修（性能）：`AxTree` 的 `string.Concat` + `ToString` 拼接换成 `string.Create`；消失节点从 LINQ `Where().ToArray()` 改成先收集再删。
- 实测：本地 10001 个按钮的页面，冷读（导航 + 全量快照）550–620 ms，热读（只回变化）390–410 ms；热读的 10001 行全部未变时不再物化行字符串。
- 已用（语言）：C# 15 集合表达式参数（`with(capacity:, comparer:)`）用在 AX 角色集合、状态集合与工具列表上，去掉构造再扩容的几步。
- 已用（运行时）：`Process.TryGetProcessById` 判断 `SingletonLock` 指向的 pid 是否还活着，崩溃残留的锁不再被当成「profile 被占用」。

## 本轮审计记录（2026-12-26）

口径：`dotnet build PiWeft.slnx` 零警告；基准用 Release 配置的 `tools/PiWeft.SessionBench` 与 `tools/PiWeft.DesktopBench`，分配量取 `GC.GetAllocatedBytesForCurrentThread()`。

- 已修（功能）：OpenAI Responses 只发 `output_item.done` 或 `response.completed` 时工具参数会丢，现在两条路径都补齐 ToolCall；五个 provider 流结束没收到终止事件时不再当成功；Codex WebSocket 首事件/空闲超时真正生效；Anthropic 线程续接在第二次锁内校验原条目，避免并发重复续接。
- 已修（功能）：`ChatViewModel.RunAsync` 遇到监听器/落盘异常会把 `_isStreaming` 留在 true，界面卡在「中断」；流式助手定稿原位更新后缺编辑按钮；`DeferredText.Contains` 跨多个短块会丢前缀。三处都有回归测试。
- 已修（功能/资源）：MCP 工具刷新重新执行暴露策略、schema 降级与命名空间说明，单服务器失败保留旧工具，取消/释放不再泄漏传输；Browser 导航 waiter 只删除自己的订阅，`BrowserHost` 租约计数与关闭放进同一把锁；窗口隐藏/最小化同步全部标签；UsageStatsPanel、GitView、CacheWarmer、TerminalDock、主题切换的 CTS 不再在后台还在用时提前释放；JavaScript 取消能打断同步死循环，AT-SPI 并发初始化和 Portal 截图释放补齐清理。
- 已修（性能）：`SessionJson.WriteEntryLine` 每条新建 `Utf8JsonWriter`，改为线程静态复用并停靠到空缓冲。600 条 50 KiB 工具结果写回基准：149.5 ms/105,613 B → 73.2 ms/24,013 B（约 2 倍速度，分配降 77%）。
- 已修（性能）：会话搜索过滤按条目缓存匹配结果，只在实际投影时计算，流式期间不再每帧重扫并物化整段 `StreamedText`/`DeferredText`；`DeferredText`/`StreamedText` 搜索改为跨块扫描，不再强制作化；`SearchHighlight` 分类器直接写输出，不再每行新建 List；Diagnostics 队列满时在序列化前丢弃，计数上限走原子计数。
- 已用（新 API）：`Base64.EncodeToString`/`DecodeFromChars` 替换 Content 的 Base64 转换；`JsonSerializerOptions.GetTypeInfo<SessionSummaryFile>()` 取代 typeof 强转；OpenAI reasoning_details 直接读 `JsonElement`，不再每 delta `GetRawText` + `JsonNode.Parse`；Bedrock 帧缓冲复用；集合过滤列表用 C# 15 `with(capacity:)`。
- 已实测（未退化）：DesktopBench `legacyTypedScan` 78.1 → 81.2 ms、`coldSummaryScan` 0.71 → 0.72 ms、`cachedSummaryScan` 0.32 → 0.30 ms，在波动范围内；tagged 三个场景的 retained/alloc 基本持平。
- 已修（性能）：BMP 转 PNG 后原路径会把刚写出的 PNG 再完整解码一遍；`TryNormalize` 现在带回显示方向的 RGBA 与尺寸，`ProcessBytes` 在缩放与原样返回路径都直接复用，Normal 方向也不再额外复制像素。`ImagePipelineTests` 断言 BMP 处理只完整解码一次。
- 已核对未改：`SessionManager.ListSessions` 仍完整解析每个会话文件，`CliRunner` RPC 仍有 string→JsonNode→string 往返，扩展监听 provider 事件仍深拷贝转换，ComputerUse 截图缓冲仍可继续池化。前两项涉及缓存失效与 RPC 契约，后两项需要调整生命周期，留作后续。

## 本轮审计记录（2026-12-27）

口径：`dotnet build PiWeft.slnx` 零警告；重点看每轮请求/响应、会话序列化、MCP SSE 与 PNG 编解码的分配与重复解析。

- 已修（功能）：RPC `get_tree` / `get_entries` 分别在取快照后再读 `LeafId`，后台追加落在两步之间时树的最深节点与 `leafId` 不一致，`TreeReflectsTheActiveBranchAndLabels` 偶发失败。`SessionManager.CaptureTree` / `CaptureEntriesWithLeaf` 在同一把 `_stateGate` 内捕获条目/树与叶子，RPC 改用同一快照；该用例连续 10 次通过。
- 已修（功能）：Copilot 策略启用遇到 429 且 `Retry-After` 超过 5 秒预算时仍会先 `Task.Delay`，登录可能长时间挂起；现在等待前检查预算并停止批处理，补测试。
- 已修（功能）：OpenRouter 账号刷新有三处问题：并发刷新被取代时漏捕取消异常会向外抛；无效模型列表错误回调没走 `Report` 锁；pricing 为数字时 `GetValue<string>()` 抛 `InvalidOperationException`。同时远程目录 404/304 时会丢掉缓存里的远程独有模型且不保存 ETag/LastModified。Radius/Copilot 刷新对类型不符的 JSON 字段也补了安全读取与异常捕获。
- 已修（性能）：`TextSanitizer` / `FoldText.ScrubLoneSurrogates` 改用 .NET 11 `Utf16.IsValid` / `IndexOfInvalidSubsequence` 向量化校验，删掉按区间构造的 `SearchValues<char>`；合法文本零分配早退，非法代理项按旧语义丢弃或替换。
- 已修（性能）：`PiJson.SerializeMessageNode` / `DeserializeBlocks(JsonNode)` 走源生成与 .NET 11 `JsonSerializer.Deserialize(JsonNode, JsonTypeInfo)`；`SessionJson.SerializeEntryNode` 用线程复用 `Utf8JsonWriter` 写字节后 `JsonNode.Parse(ReadOnlySpan<byte>)`，不再 UTF-16 中转。`CodingAgentSession` 扩展事件、`VirtualModelScript`、`CliRunner get_messages`、RPC `get_entry` 全部改用节点直通；`tool_call` 参数用 `DeepClone`；`EmitEntryAppended` 无监听器时直接返回，不查会话不序列化。
- 已修（性能）：Provider `OnPayload` 改写与图像/分类器请求体改 `JsonPayload.WriteNode` / `NodeContent` 直接写 UTF-8 缓冲，替换 `Encoding.UTF8.GetBytes(ToJsonString)` 与 `StringContent` 字符串中转，覆盖 11 个 provider、Codex WebSocket 与 4 处 JSON 请求；`ProviderHttp.FromResponse` 头部字典用 C# 15 `[with(16, StringComparer.OrdinalIgnoreCase)]` 预估容量。未用反射式 `JsonSerializer` options 重载，AOT 分析器零警告。
- 已修（性能）：MCP SSE 帧直接 `JsonNode.Parse(ReadOnlySpan<byte>)` 返回 `JsonObject`，去掉每帧 `ToArray()` + `JsonDocument` + `GetRawText()` 二次解析的三处路径；成功 JSON 响应走 `ReadAsByteArrayAsync` + 字节解析（`McpHttpClient` / `McpProtocol.Parse(ReadOnlySpan<byte>)`）。
- 已修（性能）：`LlamaRouter` 默认复用静态 `HttpClient` 连接池（外部注入 handler 时仍单独建临时 client），响应按字节解析、错误时才解 UTF-8 字符串。
- 已修（性能）：`PngCodec.Encode` 用 `ZLibEncoder.Compress` 一次写入单块输出缓冲并按 PNG 结构直接带偏移写 chunk，去掉两个 `MemoryStream` 与 `ToArray()`，压缩结果与旧 `ZLibStream(Optimal)` 逐字节一致；`PngCompat` 16 位解码改 `ZLibDecoder` span API，8 位路径不再创建 `MemoryStream`。
- 未采纳：`JsonUtf8String` 手工转义改 `Utf8JsonWriter.WriteStringValue(ReadOnlySpan<byte>)` 实测旧 174–188 µs/op、新 385–414 µs/op（相同分配），保留手工路径；`JsonObject.Create(JsonElement)` 惰性引用 `JsonDocument`，文档释放后访问抛 `ObjectDisposedException`，不批量替换；`Process.RunAndCaptureText` 无现有 Git 调用的输出上限、超时与进程树控制，保留原实现。
- 已修（功能）：`tools/PiWeft.AotSmoke` 仍解析已从目录移除的 `claude-sonnet-4-5`，启动即抛 `claude-sonnet-4-5 is missing from the catalog`；改为 `claude-sonnet-5-6`。
- 已修（测试稳定性）：`IdleTimeoutStreamTests.ProgressKeepsTheStreamAlivePastTheTimeout` 原本 80 ms 间隔、300 ms 超时、8 字节；全量并行时一次 `Task.Delay` 抖动就会误判超时。改为 12 字节、700 ms 超时，仍跨过超时窗口验证续期，抖动余量从 220 ms 提到 620 ms。
- 并行审查后补修（正确性）：MCP SSE 订阅 JSON 分支遇到非法 JSON 不再静默当成功；`ParseFrame` 复用 `McpProtocol.Parse` 让订阅循环正常进入退避。Markdown 图片额外拒绝无 scheme 的绝对/UNC/盘符路径，`ImageSchemes=null` 仍回退 `LinkSchemes`。`BuildTree()` 与桌面 `BranchPanel` 改用 `CaptureTree()`，树与叶子同一修订且不再无锁读 `_labelsById`。
- 并行审查后补修（目录/认证）：OpenRouter 账号刷新以缓存目录为基线并补入 `/models/user` 新模型；普通 provider 404 保留 `lastModified`，重启后仍能加载旧缓存。Copilot `/models` 跳过 `capabilities.type` 非 chat 项且只从 chat 模板生成；Copilot 刷新或登录时目录请求失败仍保存已换到的 token。`ModelsFile` 按转换后的类型计算 `Output`（chat→image 默认 `["image"]`，image→chat 清空）；API key/explicit/configured/env/command 任一覆盖存在时跳过 OAuth 账号目录过滤；`ModelRegistry.Get(provider,id)` 仅在非 chat 唯一时回落；`GitProcessEnvironment.Apply` 同时尊重 `GIT_SSH`。
- 并行审查后补修（性能/稳定）：`OAuthStore.HasCredential` 复用 `AuthStore.ReadRoot` 的 mtime+length 缓存，计费标签不再每个 2xx 重读 auth.json；`JsonPayload.NodeContent` 按 JSON 树估算初始容量，OnPayload 传入现有字节数；`PngCodec` 压缩缓冲改 `ArrayPool<byte>`，`PngCompat` 改 `ArrayBufferWriter<byte>`，LlamaRouter 临时 client 不释放注入的 handler；补 Markdown 图片闸门/PNG 字节一致与损坏输入/JSON 节点/SessionJson 节点/并发快照/OpenRouter 目录/ModelsFile 类型转换测试。
- 审查未采纳：Radius 旧网关 token 泄漏为误报，`ReadRadiusCredentialAsync` 已检查 `RadiusOAuth.IsCurrentGateway`；Google `DisabledThinkingConfig` 回退 `Budget=0` 与 pi `packages/ai/src/api/google-shared.ts` 的 `getDisabledGoogleThinkingConfig` 一致；`CaptureTree` 持锁建树与 `SerializeEntryNode` 缓冲复用暂缓。
- 验证：`dotnet build PiWeft.slnx` 0 警告 0 错误；`xvfb-run -a dotnet test PiWeft.slnx --no-build` 10 个项目共 4700 项全部通过；`dotnet publish tools/PiWeft.AotSmoke -c Release -r linux-x64` 后运行输出 `AOT SMOKE OK`。

## 诊断面板

设置 → 维护 → 性能诊断，默认关闭；关闭时调用点只做一次布尔判断。打开后实时区每秒原地更新文本与帧条，不重建控件树；面板摘下或暂停刷新后脉冲停止。按钮提供暂停/继续、刷新、压堆、清空、打开目录与导出 Chrome Trace。

- 帧档用「应用侧重绘请求 → `FrameRendered`」量本帧成本，不用两次呈现之间的空闲间隔：`SessionTab.Render`、流式打字机、平滑滚动、输入都会标记请求，请求之前的空闲被切掉。MewUI 源码不需要改动；覆盖不到的框架内部重绘（悬停、框架动画）间隔 <50 ms 时按帧成本算，≥50 ms 时按空闲处理。`≥400 ms` 的停顿单独计数，不混入帧成本。
- 掉帧阈值取目标帧率；未设置时用连续循环的帧间隔中位数，且只接受 4–40 ms、吸附到 144/120/90/60/30 Hz 的常见刷新率，偏离太远回退 60 fps。不再固定 20 ms；长帧仍是 ≥50 ms 的独立阈值。
- 产出窗口 p50/p95/max、掉帧/长帧/停顿、每帧分配、GC 暂停占比、输入→绘制、draw/cull/text/shape/image/clip；`runtime.window` 同时写窗口值（`frames`/`window.fps`/`p50`/`p95`/`dropped`/`long`/`stall`/`alloc/frame`/`gc`）和 `total.*` 累计值，文件里既有逐秒曲线也能看整个采集期峰值。
- 输入采样：键盘用 `Window.PreviewKeyDown`；指针/滚轮除窗口冒泡点外，还会话视口、阅读守卫、输入区、发送键、标签页、会话行、侧栏滚动各记一次，覆盖主要交互；更深的按钮点击可能收不到样本，这是不改框架前提下的已知限制。一帧内保留最早的待处理输入，记最坏等待。
- 计数档给每帧路径（`row.build`/`row.release`/`row.inplace`/`render.stats`/`timeline.realize`/`ui.render`）；`Slow` 的 detail 延迟到超过阈值才格式化，流式 Markdown 追加只计数 + 慢样本，不再每帧写明细。
- 每秒采样工作集/私有内存/托管堆/LOH/POH/碎片/累计分配/GC 次数/CPU/提交内存/pinned/待终结/线程池；CPU 用 `TimeSpan.TicksPerMillisecond` 换算（`Process.TotalProcessorTime` 是 100 ns tick，不是 Stopwatch tick）。
- 落盘 `<agentDir>/diagnostics/timings-<时间戳>-<pid>-<序号>.jsonl`：首行 `diagnostics.meta` 带 schema 版本/运行时/OS/架构/核数，每条记录带 `kind/cat/tid/v`。16 MiB 轮转、保留最近 12 份/7 天；队列有上限，写盘跟不上时丢弃并计数，不阻塞 UI。
- 明细档只给低频或超阈值样本；单条 ≥200 ms 记 `Slow path`。两种导出：`trace-*.json`（Chrome Trace Event Format）可直接打开 Perfetto / Chrome DevTools，Firefox Profiler 也能导入为 marker；`profile-*.json`（Gecko profile v37，已用 Firefox Profiler 的真实导入器验证）在 profiler.firefox.com 打开，span 是 marker、逐秒指标是 counter 轨道，与 Ultra 的 trace 用同一个查看器。counter 的 `count` 按「值 × 间隔秒数」编码，让 line-rate 画出来等于指标值。speedscope 读的是 Chrome DevTools CPU profile，不是 Chrome Trace Event Format，不能直接打开。
- 诊断不改 `external/MewUI` 源码：帧起点来自应用侧请求，指针采样靠已有事件与各交互宿主的取样点；`scripts/mewui-source.sh` 可随时把子模块重置回上游。
- Debug 下 MewUI DevTools（`Ctrl+Shift+P` 帧叠层、`Ctrl+Alt+Shift+P` profiler、`Ctrl+Shift+T` 视觉树、`Ctrl+Shift+I` 拾取）可用；AOT 发布会折叠。CPU 采样、堆转储、ETW/perf 仍交给外部工具；发布版已开 EventPipe，`dotnet-gcdump` 的堆分析在 NativeAOT 下不可用。

- 计划/目标解析按行切片：`MarkdownScan.Lines` 用 `ref struct` 枚举 `ReadOnlySpan<char>`，长回复不再 `Split('\n')` 为每行分配字符串；编号行、`[DONE:n]` 与终态标记手工扫描，只有真正成为步骤的文本转成 string。
- 工具守卫与 codemode 嵌套调用按 `FrozenDictionary` 查工具名，不再每次线性扫工具表；计划步骤统计一次循环，widget 行用固定数组，不再每次 Linq 委托与 List 扩容。
- 延迟正文的搜索、标记预检与思考读取都留在 UTF-8 上：`ContentSearch` 的 ASCII 忽略大小写查询按不超过 32 KiB 的块解码并复用缓冲（更大的块切 8K 字符窗口加尾部重叠，不把整块租成 LOH 数组），无大小写查询与单字符直接走字节；`ChatViewModel` 的终态/DSML 预检、`AcpTags` 清理、`ContextTokens` 估算与 `DeferredText` 多块搜索不再为判定整段解码。`TextContent` 补 `Slice`/`At`，思考补 `CopyPrefix`，`DeferredText.Slice` 按逻辑剥离长度切片并只在标记确实存在时物化。109 MiB 真实会话的全行搜索在预热后 `error` 25/8 ms、`TODO` 9/6 ms、`中文` 43/14 ms（正文/思考），每词分配 0–0.5 MiB；`error` 在分块前实测 36 ms。查询含引号、反斜杠或控制符时改按 JSONL 字符串值解码搜索，避免 JSON 键与转义序列造成假命中。
- 轨迹页的有界读取与跨模型转换：`TrajectoryText.ThinkingSummary`/`ThinkingText`/`CopyThinkingBlocks` 用长度、前缀与切片，给 96 字摘要不再解整段思考；用户消息摘要最多取 64K 前缀。`MessageTransform` 跨模型只清 `TextSignature`，保留延迟 UTF-8；`FoldText.WithTag` 对没有前导 ACP 标签的延迟大正文直接拼 UTF-8 前缀，不解码成新 UTF-16；`ContextTokens` 对仍在增长的流式思考只按长度估算，避免把前缀缓存后漏掉后续增量。
- 思考签名与延迟解码缓冲：长度 ≥512 字符的 `ThinkingContent.ThinkingSignature` 以 UTF-8 延迟保存，JSON 写回与 OpenAI/Anthropic/Google 请求直接写字节，投影与消息转换不触发解码；Anthropic 流式签名用共享 `StringBuilder` 累积，块收尾才编码一次。`TextContent`/`ThinkingContent` 的 `Prefix`、`Suffix`、`Slice` 对超过 256 字符的窗口用 `string.Create` 直接写进最终字符串，≤256 字符用栈缓冲，移除整块 `char` 租借；思考 `Slice` 从起点按 Rune 定位字节偏移，不再解码整段前缀。`PiWeft.Ai.PooledArray<T>` 对 ≤128 KiB 元素的缓冲走共享线程本地池，128 KiB–1 MiB 元素走每桶最多 1 块的有界大池，更大直接分配；`SearchTools` 与 `SessionCatalog` 的扫描块取 32 KiB，落在共享线程本地槽位，避免多 worker 并发争抢大池单块，也避免每文件重新分配 LOH 数组。`Utf8LineReader` 的大行归还统一交给 `PooledArray`；`JsonUtf8String` 转义先精确计数再租精确长度。延迟路径接管 raw UTF-8 前校验 `Utf8.IsValid`，解转义遇到孤立代理项返回失败，让长值与短值一样经 `GetString()` 抛校验异常。旧进程 gcdump 中 `ArrayPool.Shared` 线程本地大数组约 21.5 MiB，`ThinkingContent` 名下字符串约 26 MiB，大头是回放签名。真实 4 会话探针（会话文件继续增长）总稳态堆 102.4 → 95.3 MiB；折叠状态合计约 7.5 MiB（每会话 0.6–3.1 MiB），不是本轮主要占用。
## 复现

```sh
dotnet run --project tools/PiWeft.SessionBench
dotnet run -c Release --project tools/PiWeft.SessionBench -- entries
xvfb-run -a dotnet test PiWeft.slnx
xvfb-run -a dotnet test tests/PiWeft.Desktop.Tests --filter FullyQualifiedName~ConversationPerformanceTests --logger 'console;verbosity=detailed'
PI_WORKSPACE_SMOKE_APP="$PWD/artifacts/desktop-optimized-linux-x64/PiWeft" \
  xvfb-run -a -s '-screen 0 1600x1000x24' python3 tools/desktop-workspace-smoke.py 0 4 9 10 11
```

`--ui-smoke stream` 每秒打印工作集/托管堆/渲染缓存，是流式内存曲线的固定入口；`PI_WORKSPACE_SMOKE_TURNS=0` 使用原工具 fixture。

## 外部 CPU 采样

自带诊断是应用级 span：能看到「打开会话 884 ms」「这一帧 41 ms」「工具执行 8 s」，看不到「CPU 时间花在哪个函数/栈」。后者交给外部采样器，三者互补：

- `ultra profile --pid <pid> --duration 30`（xoofx/ultra，采样 profiler，输出 Firefox Profiler 格式）。Linux 需要 root 或 `kernel.perf_event_paranoid ≤ 0`；Windows 需要管理员（或 `--elevate`）；macOS 仅 Apple Silicon 且只能 launch。它的 trace 与本项目导出的 `profile-*.json` 在同一个查看器（profiler.firefox.com）里打开，可以对照「自带 span 慢在哪一段」和「CPU 花在哪个栈」。
- NativeAOT 下 Linux 的 perf 采样能看到 native 栈，但 AOT 代码没有 JIT map，.NET 方法名解析有限；这时它更适合定位渲染/原生库热点。
- `dotnet-trace collect -p <pid> --profile dotnet-sampled-thread-time` 是另一条不依赖 Ultra 的路径；发布版已开 `EventSourceSupport`，可以直接附着。
- 这些都不作为运行依赖、不打包进发布物；给出 PID 与权限即可复现。

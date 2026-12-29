namespace PiWeft.Desktop;

/// 界面文案。中文是这里的第一方语言，其它语言按需增加；界面代码只引用这里的常量，不再出现字面量。
public static partial class Strings
{
	// 窗口
	/// <summary>桌面上的应用显示名：任务栏、托盘与桌面条目都用它；可执行名是 PiWeft。</summary>
	public const string AppDisplayName = "PiWeft Desktop";

	public static string WindowTitle(string cwd) => $"PiWeft Desktop — {cwd}";

	// 侧栏
	public const string RecentProjects = "最近项目";
	public const string OpenProjectDirectory = "打开工作目录";
	public const string SelectModel = "选择模型";
	public const string ModelSearchPlaceholder = "搜索模型、供应商或能力…";
	public const string RefreshModels = "刷新可用模型";
	public const string ModelsCountUnit = "个模型";
	public const string ModelNoneAvailable = "没有可用模型。请在模型设置中配置供应商和凭据，再刷新列表。";
	public const string ModelNoMatch = "没有匹配的模型。";
	public const string ModelVision = "图片";
	public const string ModelReasoning = "推理";
	public const string ModelTextOnly = "文本";
	public const string CurrentModel = "当前";
	public const string RecentModel = "最近";
	public const string CancelEdit = "取消编辑";
	public const string CopyUserMessage = "复制这条提问";
	public const string CloseTabsToRight = "关闭右侧标签";
	public const string KeepCurrentTab = "保留此标签";
	public static string ModelResultCount(int shown, int total) => $"{shown} / {total} 个模型";

	public static string SessionSearchTruncated(int shown, int total) => $"显示前 {shown} / {total} 个会话，继续输入以缩小范围";
	public static string ProjectAddFailed(string reason) => $"添加项目失败：{reason}";
	public static string ModelMeta(PiWeft.Ai.Model model) =>
		$"{model.ContextWindow / 1000.0:0.#}k · {(model.SupportsImages ? ModelVision : ModelTextOnly)}{(model.Reasoning ? $" · {ModelReasoning}" : string.Empty)}";

	public static string ModelCapabilities(PiWeft.Ai.Model model) =>
		$"{model.Provider} · {ModelMeta(model)}";
	public const string NewSession = "新建会话";

	public const string NewSessionInWorktree = "在新隔离副本中新建会话";

	public const string NewSessionInWorktreeDetail = "从当前工作区 HEAD 建副本，新会话在里面工作";
	public const string UntitledSession = "未命名会话";
	public const string Rename = "重命名";
	public const string TogglePin = "置顶";
	public static string Pinned(string name) => $"已置顶「{name}」。";
	public static string Unpinned(string name) => $"已取消置顶「{name}」。";
	public const string Delete = "删除";
	public const string SessionNamePlaceholder = "会话名称（可留空清除）";
	public const string SelectSessionFirst = "请先在左侧选择一个会话。";
	public static string DeleteConfirm(string name) => $"把会话「{name}」移到 .trash 目录？文件会被保留，可手动恢复。";
	public static string Deleted(string path) => $"已移动到 {path}";
	public const string NoSessions = "此目录下暂无会话，点「新建会话」开始一个。";
	public const string SessionsScanning = "正在读取会话列表…";
	public const string DismissNotice = "关闭提示";
	public const string SessionSearch = "搜索会话";
	public const string SessionSearchHelp = "↑↓ 选择 · Enter 打开 · Esc 收起";
	public static string EnvironmentFallback(string cwd, string reason) => $"目录 {cwd} 的环境不可用（{reason}），已回退到启动环境。";
	public const string NoMatches = "没有匹配的会话。";
	public const string ContentHit = "内容命中";

	// 输入区
	public const string ComposerPlaceholder = "输入消息，@ 引用文件，/ 运行命令，& 引用会话…";
	public const string Send = "发送";
	public const string Continue = "继续生成";
	public const string ContinueRequested = "已请求继续生成";
	public const string Abort = "中断";
	public const string CopyLastReply = "复制回复";
	public const string CopyMessage = "复制这条回复";

	public const string CopyReport = "复制这条回报";
	public const string Retry = "重试";
	public const string BranchHere = "在此分支";
	public const string EditAndResend = "编辑重发";
	public const string EditPending = "已载入该提问：修改后发送会在新分支上继续。";
	public const string EditAssistantMessage = "编辑这条回复";
	public static string RetryAttempts(int count) => $"自动重试 {count} 次";
	public const string EditAssistantPending = "正在编辑助手回复：发送只改模型看到的正文，不重跑这一轮。";
	public static string Branched(string path) => $"已在该处开新分支：{path}";

	public static string LinkedSessionStarted(string title) => $"已开始子会话「{title}」，它在后台跑；每轮结束会把结果回报到当前会话。";
	public static string SubagentStarted(string name) => $"已启动子代理「{name}」，它在后台跑；每轮结束会把最终回复送回当前会话。";
	public static string BranchFailed(string reason) => $"分支失败：{reason}";
	public const string CloseCurrentTab = "关闭标签";
	public const string Copied = "已复制。";
	public const string CopyImage = "复制图片";
	public const string NothingToCopy = "还没有可复制的回复。";
	public const string ClipboardUnavailable = "剪贴板不可用。";
	public const string ClipboardImageUnavailable = "剪贴板里读不到可用的图片。";
	public const string ClipboardFileUnavailable = "剪贴板里读不到可用的文件路径。";
	public const string ComposerSuggestHint = "上下键选择 · Tab/Enter 采纳 · Esc 关闭";
	public const string FileReferenceMissing = "路径不存在，发送前确认一下";
	public const string ComposerSuggestDirectory = "目录";
	public const string ComposerSuggestFile = "文件";
	public const string ComposerInputName = "消息输入框";
	public const string ComposerInputHelp = "输入消息；/ 打开命令，@ 引用文件，Enter 发送，Shift+Enter 换行";
	public const string BrokenImage = "（图片数据无法解码）";
	public const string PaletteButton = "命令";

	public const string PinnedMark = "★";
	public const string RemoveAttachment = "移除";
	public const string EditImageLabel = "随消息图片";
	public static string AttachFailed(string reason) => $"附加图片失败：{reason}";
	public static string SendFailed(string reason) => $"发送失败：{reason}";
	public static string ContinueFailed(string reason) => $"继续生成失败：{reason}";

	// 顶栏与欢迎页
	public const string AppName = "PiWeft Desktop";

	public const string BrandShort = "PiWeft";

	public const string MinimizeWindow = "最小化";
	public const string MaximizeWindow = "最大化";
	public const string RestoreWindow = "还原";
	public const string CloseWindow = "关闭窗口";
	public const string WelcomeTitle = "开始一次会话";
	public const string WelcomeSlogan = "把想法放到织机上。";
	public const string WelcomeBody = "左侧是历史会话；点一个继续，或用搜索按名称、目录、编号查找。";
	public const string WelcomePlaceholder = "描述要做的事，Enter 开始一次会话…";
	public const string WelcomeStart = "开始";
	public const string WelcomeTargetTip = "新会话放在哪个目录";
	public const string WelcomeTargetAdd = "添加项目…";
	public const string WelcomeNotReady = "运行环境还没准备好，稍后再试。";
	public const string EmptySessionHint = "描述要做的事，或从下面挑一个开始。";
	// 起步建议只填进输入框、不直接发送：用户还能改措辞，也不会因为点错就花掉一次模型调用。
	public const string StarterProjectLabel = "了解这个项目";
	public const string StarterProjectPrompt = "读一遍这个项目的关键文件，说明它是做什么的、从哪里入手。";
	public const string StarterChangesLabel = "解释最近的改动";
	public const string StarterChangesPrompt = "看一下当前的未提交改动，说明每处改动的目的和风险。";
	public const string StarterTestsLabel = "跑测试并修复失败";
	public const string StarterTestsPrompt = "运行测试，定位失败原因并修复。";

	// 设置面板
	public const string Settings = "设置";
	public const string ToggleTheme = "主题";
	public const string PalettePlaceholder = "输入命令名或关键字…";
	public const string PaletteNoMatch = "没有匹配的命令。";
	public const string PaletteHelp = "↑↓ 选择 · Enter 运行 · Esc 收起";
	public const string ThemeLight = "浅色";
	public const string ThemeDark = "深色";
	public const string ThemeSystem = "跟随系统";
	public static string ThemeChanged(string theme) => $"已切换到{theme}主题。";
	public static string ThemeChangeFailed(string reason) => $"主题偏好写入失败：{reason}";
	public const string SettingsTitle = "设置与环境";
	public const string SettingsEnvironment = "运行环境";
	public const string SettingsLogs = "日志";

	public const string LogGroup = "日志文件";

	// 设置搜索：入口在内容列顶部，结果替换分区内容。
	public const string SettingsSearchPlaceholder = "搜索设置项…";
	public const string SettingsSearchHint = "搜索分区与设置项。↑↓ 选择，Enter 打开，Esc 清除；Ctrl/Cmd+F 随时回到搜索框。";
	public const string SettingsSearchKeyHint = "Ctrl+F 搜索";
	public const string SettingsSearchResults = "搜索结果";
	public const string SettingsSearchNoResults = "没有匹配的设置项。换个说法，或只输入一个词。";
	public const string SettingsSearchClear = "清除搜索";
	public const string SettingsCopyValue = "复制";
	public const string SettingsOpenFolder = "打开目录";
	public static string SettingsSearchCount(int count) => $"{count} 个结果";
	public const string SettingsSearchHelp = "↑↓ 选择 · Enter 打开 · Esc 清除";

	public static string DiagnosticsExportInline(string path) => $"导出：{path}";
	public static string ConfigDirtyNamed(string section) => $"{section} · 未保存";
	public static string ConfigDiscardNamed(string section) => $"「{section}」有未保存的修改，放弃这些修改？";

	// 性能诊断（对齐 PiDeck 设置里的同名开关）
	public const string SettingsDiagnostics = "性能诊断";
	public const string SettingsDiagnosticsToggle = "性能诊断开关";
	public const string DiagnosticsDesc =
		"采样帧成本、事件次数与关键路径耗时，写入诊断目录。默认关闭。";

	public const string DiagnosticsSamplingGroup = "实时采样";

	public const string DiagnosticsOffTitle = "性能诊断未启用";
	public const string DiagnosticsRefresh = "刷新采样";
	public const string DiagnosticsOpenFolder = "打开诊断目录";
	public const string DiagnosticsReset = "清空统计";
	public const string DiagnosticsPause = "暂停刷新";
	public const string DiagnosticsSampling = "采样中 · 每秒刷新";
	public const string DiagnosticsPaused = "已暂停刷新 · 采样仍在继续";
	public const string DiagnosticsResume = "继续刷新";
	public const string DiagnosticsExportTrace = "导出 Chrome Trace";
	public const string DiagnosticsExportFirefox = "导出 Firefox Profile";
	public const string DiagnosticsExportHint =
		"Perfetto 与 Chrome DevTools 可直接打开。Firefox Profiler 可导入为 marker，speedscope 不支持。";
	public const string DiagnosticsExportFirefoxHint =
		"在 profiler.firefox.com 打开：span 显示为 marker，逐秒指标是 counter 轨道。";
	public const string DiagnosticsExporting = "正在导出 Trace…";
	public const string DiagnosticsExportEmpty = "还没有可导出的采集文件。";
	public const string DiagnosticsCompacting = "正在压堆…";
	public static string DiagnosticsExported(string path) => $"Trace 已导出：{path}";
	public static string DiagnosticsStartFailed(string? error) =>
		string.IsNullOrWhiteSpace(error) ? "诊断启动失败：目录不可写或磁盘已满。应用会继续运行。" : $"诊断启动失败：{error}";
	public const string DiagnosticsMemory = "内存";
	public const string DiagnosticsQueueLag = "UI 队列延迟";
	public const string DiagnosticsQueue = "诊断队列";
	public const string DiagnosticsOff = "打开开关后操作一次，即可看到各阶段耗时。";
	public const string DiagnosticsNoData = "还没有记录；打开开关后的操作才会被记录。";
	public const string DiagnosticsStatsHeader = "按名称汇总（次数 · 总耗时 · p95 · 最大）";
	public const string DiagnosticsRecentHeader = "最近耗时";
	public const string DiagnosticsPath = "耗时文件";
	public const string DiagnosticsStarted = "性能诊断已开始采样";
	public const string DiagnosticsStopped = "性能诊断已停止";
	public const string DiagnosticsFrameHeader = "帧档";
	public const string DiagnosticsOverview = "概览";
	public const string DiagnosticsMemoryHeader = "内存与 GC";
	public const string LabelPoh = "POH";
	public const string DiagnosticsMemoryHint =
		"点「压一次堆」看剩余；重复同一操作，剩余持续抬高才是泄漏。";
	public const string DiagnosticsLoopHeader = "渲染循环";
	public const string DiagnosticsLoopHint =
		"连续循环按帧间隔中位数算 FPS；按请求重绘时只看帧成本。";
	public const string DiagnosticsCompact = "压一次堆";
	public const string DiagnosticsCompactHint = "压堆后的剩余";
	public static string DiagnosticsCompactResult(long before, long after, double pauseMs) =>
		$"回收前 {FormatBytes(before)} → 剩余 {FormatBytes(after)}（GC 用了 {pauseMs:0}ms）";
	public const string LabelWorkingSet = "工作集";
	public const string LabelHeap = "托管堆";
	public const string LabelLoh = "大对象堆";
	public const string LabelAllocated = "累计分配";
	public const string LabelCommitted = "提交内存";
	public const string LabelFragmented = "堆碎片";
	public const string LabelGcCounts = "GC 次数";
	public const string LabelGcPause = "GC 暂停占比";
	public const string LabelFinalizers = "待终结对象";
	public const string LabelPinned = "固定对象";
	public const string LabelCpu = "CPU 占比";
	public const string LabelPool = "线程池";
	public const string LabelQueueLag = "UI 队列延迟";
	public const string LabelInputLatency = "输入→绘制";
	public const string LabelFrameGap = "帧成本";
	public const string LabelFrameRate = "帧率 / 帧间隔";
	public const string LabelFrameBudget = "预算";
	public const string LabelFrameCounts = "掉帧 / 长帧 / 停顿（最近一秒）";
	public const string LabelAllocPerFrame = "每帧分配";
	public const string LabelDrawCalls = "绘制调用";
	public const string DiagnosticsCountersHeader = "事件计数";
	public static string FormatBytes(long bytes) => bytes switch
	{
		>= 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024 * 1024):0.##} GiB",
		>= 1024L * 1024 => $"{bytes / (1024.0 * 1024):0.#} MiB",
		>= 1024 => $"{bytes / 1024.0:0} KiB",
		_ => $"{bytes} B",
	};

	public const string OpenLogDirectory = "打开日志目录";
	public const string CopyLogDirectory = "复制日志目录";
	public const string LogLevel = "日志级别";
	public const string LogLevelTrace = "跟踪";
	public const string LogLevelDebug = "调试";
	public const string LogLevelInfo = "信息";
	public const string LogLevelWarning = "警告";
	public const string LogLevelError = "错误";
	public const string LogLevelAll = "全部";
	public const string LogFilterLevel = "筛选级别";
	public const string LogSearchPlaceholder = "搜索类别或正文…";
	public const string LogRefresh = "刷新";
	public const string LogCopyPage = "复制本页";
	public const string LogExportBundle = "导出诊断包";
	public const string LogClear = "清空日志";
	public const string LogPagePrev = "上一页";
	public const string LogPageNext = "下一页";
	public static string LogViewerHint(int files) => $"只扫描最近 {files} 个日志文件的尾部；更早的记录用「打开日志目录」查看。";
	public const string LogLevelHint = "级别只影响之后写入的记录，改动立即生效，下方查看器的筛选跟着切换。设置 PI_LOG_LEVEL 环境变量会盖过这里。";
	public const string LogClearEmpty = "没有可删除的日志文件。";
	public const string LogCopyEmpty = "本页没有可复制的记录。";
	public const string LogExporting = "正在打包诊断包…";
	public static string LogClearConfirm(int files) => $"删除 {files} 个日志文件？正在写入的文件会保留。";
	public static string LogCleared(int removed) => $"已删除 {removed} 个日志文件。";
	public static string LogLevelUpdated(string level) => $"日志级别已切到{level}。";
	public static string LogExported(string path) => $"诊断包已导出：{path}";
	public static string LogExportFailed(string reason) => $"导出诊断包失败：{reason}";
	public static string LogReadFailed(string reason) => $"读取日志失败：{reason}";
	public static string LogSummary(int total, int files, long bytes) => $"{total} 条匹配 · {files} 个文件 · {FormatBytes(bytes)}";
	public static string LogPage(int page, int pages) => $"第 {page} / {pages} 页";
	public static string CrashNotice(DateTimeOffset time) =>
		$"上次运行异常退出（{time:yyyy-MM-dd HH:mm}）。设置 → 日志 里可以查看详情或导出诊断包。";
	public const string SettingsAgentDir = "agent 目录";
	public const string SettingsCwd = "工作目录";
	public const string SelfCheckUiFont = "内嵌正文字体";
	public const string SelfCheckMonoFont = "内嵌等宽字体";
	public const string SelfCheckLocalization = "框架文案";
	public const string SettingsModels = "可用模型";
	public const string SettingsTools = "当前工具";
	public const string SettingsSkills = "技能";
	public const string SettingsMcp = "MCP 服务器";
	public const string SettingsMcpGlobalConfig = "全局配置";
	public const string SettingsMcpProjectConfig = "项目配置";
	public const string SettingsMcpEmptyTitle = "还没有配置 MCP 服务器";
	public const string SettingsMcpEmptyHint = "支持 stdio 与 HTTP 两种服务。改完文件后点「重连」。";
	public static string SettingsSkillsCount(int count) => $"{count} 个";
	public static string SettingsSkillsEmpty(string agentDir) => $"在 {agentDir}/skills 或项目的 .pi/skills 下放置 SKILL.md。";
	public const string SettingsSkillsEmptyTitle = "还没有发现技能";
	public const string SettingsEnvironmentHint = "本机路径、可用模型与当前工具集。";
	public const string ThemeFollowHint = "跟随系统时按操作系统外观切换；自定义主题来自 themes 目录。";
	public const string ReadingSampleTitle = "阅读区域预览";
	public const string WaitingTipsGroup = "状态条";
	public const string SettingsToolsHint = "本次会话注入的工具集。";
	public const string SettingsSkillsHint = "任务匹配时按描述进入系统提示词，也可以用 /skill:name 显式触发。";
	public const string SettingsMcpHint = "stdio / HTTP 服务器；配置改动保存后点「重连」生效。";
	public const string ShortcutUnbound = "未绑定";
	public const string ShortcutsRestart = "快捷键已保存，重启后生效。";
	public const string ShortcutsConflict = "有快捷键冲突：";
	public const string ShortcutsInvalid = "这个组合无法识别，示例：Ctrl+Shift+K、F2、Alt+Enter。";
	public const string ShortcutsEdit = "改键";
	public const string ShortcutsReset = "恢复默认";
	public const string ShortcutsPress = "请按下新的组合键…";
	public const string ShortcutsFixedKeys = "固定键位不参与改键：Ctrl+1…9 切换标签，Esc 关闭浮层或搜索。";
	public const string ShortcutsNeedsModifier = "这个键不能单独做快捷键，请加 Ctrl 或 Alt，或改用 F1–F24。";
	public const string Save = "保存";
	public const string Cancel = "取消";
	public static string ShortcutsIgnored(string ids) => $"配置里有无法识别的快捷键项，已忽略：{ids}";
	public const string ShortcutsEditHint = "点键帽后按新的组合键即可绑定；改过的键会多出「恢复默认」。";
	public static string ShortcutsConflictLine(string first, string second, string binding) =>
		$"{binding} 同时绑给了「{first}」和「{second}」";
	public const string MakeDefaultModel = "把当前模型设为默认";
	public static string DefaultModelSaved(string provider, string model) => $"已把 {provider}/{model} 写进全局设置。";
	public const string SettingsShortcuts = "快捷键";

	public const string ShortcutsGroup = "按键绑定";
	public const string SettingsAbout = "关于";
	public const string AboutVersion = "版本";

	public const string AboutVersionInfo = "版本信息";

	public const string AboutLinksGroup = "相关项目";

	public const string AboutLinksHint = "各项目的文档与源码地址。";

	public const string AboutLinkPiDocs = "pi 文档";

	public const string AboutLinkPiWeft = "PiWeft 仓库";

	public const string AboutLinkMarkdown = "PiWeft.Markdown 源码";

	public const string AboutLinkMewUi = "MewUI 仓库";

	public const string AboutLinkPiDeck = "PiDeck 桌面参考";

	public const string AboutLinkLucide = "Lucide 图标库";

	public const string AboutLinkDotNet = ".NET 官网";

	public const string AboutTagline = "C# 编码智能体与 MewUI 桌面工作台。";

	public const string SettingsSessionHint = "当前会话的文件、模型与轮次。";

	public const string SessionUsageGroup = "用量与耗时";

	public const string SessionUsageHint = "上下文、缓存、token 与耗时。";
	public const string AboutUiFont = "界面字体";
	public const string AboutMonoFont = "等宽字体";
	public const string AboutFramework = "界面框架";
	public const string AboutIcons = "图标";
	public const string AboutRuntime = "运行时";
	public const string ShortcutPalette = "打开命令面板";
	public const string ShortcutSend = "发送输入框内容";
	public const string ShortcutSearch = "聚焦会话搜索";
	public const string ShortcutSettingsPanel = "打开设置";
	public const string ShortcutGitPanel = "打开 Git 状态";
	public const string ShortcutNew = "新建会话";
	public const string ShortcutClose = "关闭当前标签";
	public const string ShortcutSwitch = "切换到第 N 个标签";
	public const string ShortcutClosePalette = "关闭命令面板或搜索框";
	public const string ShortcutMoveTabLeft = "把当前标签左移一格";
	public const string ShortcutMoveTabRight = "把当前标签右移一格";
	public const string MoveTabLeft = "标签左移";
	public const string MoveTabRight = "标签右移";
	public const string SettingsArchive = "归档（已删除）";

	public const string ArchiveGroup = "已删除会话";
	public const string ArchiveEmpty = "归档为空。删除的会话会移动到这里，可随时恢复。";
	public const string ArchiveRestore = "恢复";
	public const string ArchivePurge = "清空归档";
	public const string ArchivePurgeConfirm = "永久删除归档里的所有会话？此操作不可撤销。";
	public static string ArchiveMessages(int count) => $"{count} 条消息";
	public const string SettingsSession = "当前会话";

	public const string SessionInfoGroup = "会话信息";
	public const string SettingsSessionFile = "会话文件";
	public const string SettingsSessionId = "会话 id";
	public const string SettingsModel = "模型";
	public const string SettingsEntries = "条目数";
	public const string SettingsNone = "（无）";
	public static string SettingsMcpFailed(string reason) => $"连接失败：{reason}";
	public static string SettingsMcpTools(int count) => $"已连接，{count} 个工具";

	public const string SettingsMcpReconnect = "重连 MCP";

	public const string SettingsMcpConfig = "配置 MCP";

	public const string SettingsMcpReconnecting = "正在重连 MCP…";

	public const string SettingsMcpReconnected = "MCP 已重连";

	public const string SettingsGit = "Git 提交摘要";

	public const string GitSummaryGeneration = "生成设置";
	public const string SettingsResources = "资源";
	public const string ResourcesPrompts = "提示词模板";
	public const string ResourcesThemes = "主题";
	public const string ResourcesPackages = "pi 包";

	public const string ResourcesSkillHint = "技能在任务匹配时按描述进入系统提示词，也可以用 /skill:name 显式触发。";
	public const string ResourcesPromptHint = "提示词模板以文件名作为斜杠命令，例如 review.md 对应 /review。";
	public const string ResourcesThemeHint = "主题在「外观」页选择；这里列出已发现的主题文件与解析结果。";
	public const string ResourcesPackageHint = "用 pi install <source> 添加包，或直接编辑 settings.json 的 packages。";
	public const string ResourcesPromptsEmpty = "没有发现提示词模板";

	public const string ResourcesPromptsEmptyHint = "在 commands 目录放置 .md 文件，文件名就是斜杠命令。";

	public const string ResourcesThemesEmpty = "没有发现主题";

	public const string ResourcesThemesEmptyHint = "在用户或项目的 themes 目录放置 pi 主题文件。";

	public const string ResourcesPackagesEmpty = "没有安装 pi 包";

	public const string ResourcesPackagesEmptyHint = "用 pi install <source> 添加包。";
	public static string ResourcesCount(int count) => $"{count} 项";
	public const string ResourcesReload = "重载资源";
	public const string ResourcesReloaded = "资源已重载";
	public const string ResourcesOpen = "打开文件";
	public const string ResourcesDiagnostics = "诊断";
	public const string ResourcesInvalid = "无法解析";
	public const string ResourcesLight = "浅色";
	public const string ResourcesDark = "深色";
	public const string ResourcesUnknown = "未知";

	public const string UsageStatsRefresh = "刷新";

	public const string UsageStatsLoading = "正在刷新…";

	public const string UsageStatsTimeout = "统计超时";

	public const string UsageStatsUnavailable = "无法读取会话目录。";

	public const string UsageStatsHeatmap = "Token 活动";

	public const string UsageStatsHeatmapHint = "颜色越深表示当天 Token 越多。点有颜色的格子看当天明细。";

	public const string UsageStatsProjects = "项目用量";

	public static string McpConnected(int servers, int tools) => $"已连接 {servers} 个 MCP 服务器，共 {tools} 个工具。";

	// 分支树
	public const string BranchPanelTitle = "会话分支";
	public const string BranchPanelHint = "每个条目一行；「跳到此处」把当前叶子移回该条目，之后的对话落在新分支，不改写历史。";
	public const string JumpHere = "跳到此处";
	public const string JumpWithSummary = "摘要后跳转";
	public const string BranchEntrySystem = "系统提示";
	public const string BranchEntryCompaction = "压缩检查点";
	public const string BranchEntryBranchSummary = "分支摘要";
	public const string BranchEntryModelChange = "切换模型 →";
	public const string BranchEntryThinkingChange = "切换思考级别 →";
	public const string ViewChat = "对话";
	public const string ViewBranches = "分支";
	public static string JumpFailed(string reason) => $"跳转失败：{reason}";

	// 命令面板的说明与快捷键
	public const string RefreshSessions = "刷新会话列表";
	public const string ShortcutNewSession = "Ctrl+T";
	public const string ShortcutSearchSessions = "Ctrl+K";
	public const string ShortcutSettings = "环境、技能与 MCP 状态";
	public const string ShortcutGit = "当前分支与工作区改动";
	public const string ShortcutRightPanel = "打开或收起当前会话的右侧边栏";
	public const string ShortcutTheme = "立即在深色与浅色之间切换";
	public const string ShortcutRefresh = "重新读取磁盘上的会话";
	public const string ShortcutCloseTab = "Ctrl+W";
	public const string CloseOtherTabs = "关闭其它标签";
	public const string CloseAllTabs = "关闭全部标签";
	public const string ShortcutCloseOtherTabs = "只留下当前会话";
	public const string ShortcutCloseAllTabs = "关闭所有会话标签（设置弹窗不受影响）";
	public const string ShortcutBranches = "查看当前会话的分支树";
	public const string ShortcutChat = "回到对话视图";
	public const string ShortcutSlashCommand = "斜杠命令：填入输入框";
	public static string ShortcutSwitchTo(int index) => $"切换到第 {index} 个标签";

	// 相对时间
	public const string TimeJustNow = "刚刚";
	public static string TimeMinutes(int minutes) => $"{minutes} 分钟前";
	public static string TimeHours(int hours) => $"{hours} 小时前";
	public static string TimeDays(int days) => $"{days} 天前";

	public static string EmptySessionContext(string provider, string model, string cwd) =>
		$"{provider}/{model}\n{cwd}";

	// 空状态与标签
	public const string Commands = "命令";
	public const string SearchInSession = "在对话中搜索";
	public const string SearchPreviousMatch = "上一处匹配";
	public const string SearchNextMatch = "下一处匹配";
	public const string ScrollToLatest = "移动到最新";
	public const string Git = "Git 状态";
	public const string ExportSession = "导出会话为 HTML";
	public const string ExportSessionAndOpen = "导出会话并打开";
	public const string ShortcutExportSession = "导出到会话目录，便于分享或归档";
	public const string ShortcutExportAndOpen = "导出后用默认程序打开";
	public static string Exported(string path) => $"已导出：{path}";
	public static string ExportFailed(string reason) => $"导出失败：{reason}";
	public const string GitNotRepository = "不是 Git 仓库";

	public const string GitLoading = "正在读取仓库…";

	public const string GitLoadingHint = "换仓库后会重新读状态、分支、提交图与比较结果。";
	public const string GitUnavailable = "找不到 git 命令";
	public const string GitTimeout = "git status 超时";
	public const string GitClean = "工作区干净";
	public const string GitCleanHint = "工作区没有未提交的改动。";
	public const string GitNoDiff = "这个文件没有可显示的 diff。";
	public const string LinkUnsupported = "无法打开此链接：仅支持网页和本地文件路径。";
	public const string OpenInEditor = "在编辑器中打开";
	public static string OpenedInEditor(string path) => $"已用编辑器打开：{path}";
	public static string OpenFailed(string path) => $"打开失败（未配置 $EDITOR，也没有默认程序）：{path}";
	public static string OpenLinkFailed(string url) => $"打开链接失败（没有可用的浏览器）：{url}";
	public static string FileMissing(string path) => $"文件不存在：{path}";
	public static string DirectoryMissing(string path) => $"文件夹不存在：{path}";
	public static string OpenDirectoryFailed(string path) => $"打不开文件夹（没有默认文件管理器）：{path}";
	public const string ReviewChanges = "审查当前改动";

	public const string ShortcutReviewChanges = "把审查提示词放进输入框，按 P0-P3 给结论";
	public const string ShortcutFoldContext = "让模型折叠已消费的上下文，生成可还原的摘要块";

	public const string ChangeReviewPromptInserted = "已把审查提示词放进输入框。";

	public const string ChangeReviewPrompt =
		"请审查当前工作区相对上次提交的改动（含未跟踪文件）：先看 git status 与 git diff，再按 P0/P1/P2/P3 " +
		"列出问题，每条给出文件与行号；最后给出是否可以提交的结论。只报告，不改文件。";

	public const string HandoffBrief = "复制交接简报";

	public const string ShortcutHandoffBrief = "把当前进度压成一页 Markdown，便于换人接手";

	public static string HandoffCopied(int characters) => $"已复制交接简报（{characters} 字）。";

	public static string HandoffFailed(string reason) => $"生成交接简报失败：{reason}";

	public const string CopySessionPath = "复制会话文件路径";
	public const string CopySessionId = "复制会话 ID";
	public const string ShortcutCopyPath = "便于在终端里继续查看或分享";
	public const string ShortcutCopyId = "用于在别处引用这个会话";
	public static string GitNotRepositoryHint(string cwd) => $"{cwd} 不在 Git 仓库里；点下面的按钮初始化，或在终端运行 git init。";
	public const string RefreshGit = "刷新 Git 状态";

	public const string GitNoSelection = "请先选择要操作的改动。";

	public const string GitCommitMessageRequired = "请先填写提交信息。";

	public const string GitBranchNameInvalid = "分支名不能为空、不能以 - 开头，也不能含空白。";

	public const string GitDone = "已完成。";

	public const string GitWorktreeAdded = "隔离副本已创建。";

	public const string GitWorktreeRemoved = "隔离副本已删除。";

	public const string GitWorktreeBranchKept = "隔离副本已删除，但分支还在。";

	public static string GitWorktreeBaseMissing(string reference) => $"基线 commit 不存在：{reference}";

	public const string GitPatchApplied = "改动已应用到主工作区。";

	public const string GitPatchConflict = "patch 与主工作区冲突，未应用。";

	public const string GitPatchWriteFailed = "写临时 patch 文件失败。";

	public const string GitWorktreeDirtyMain = "主工作区有未提交改动，patch 可能冲突。";

	public const string GitWorktreeInUse = "这个副本还有会话或子代理在用，先退出或停掉它们。";

	public const string GitCwdChanged = "工作目录已切换，未提交的输入已清空。";

	public static string WorktreeChip(string branch) =>
		$"副本 · {branch.Replace("piweft/", string.Empty, StringComparison.Ordinal)}";

	public static string WorktreeChipTip(string path, string branch) =>
		$"隔离副本：{path}\n分支：{branch}\n点击查看 Git";

	public const string GitWorktreeNoChanges = "隔离副本没有改动。";

	public const string WorktreeCleanup = "清理隔离副本";

	public static string WorktreeCleanupDetail(int count) => $"{count} 个父会话已不在的副本";

	public static string WorktreeCleanupConfirm(int count) => $"删除 {count} 个孤儿隔离副本与分支？主工作区不受影响。";

	public const string WorktreeCleanupNone = "没有需要清理的隔离副本。";

	public static string WorktreeCleanupDone(int count) => $"已清理 {count} 个隔离副本。";

	public static string WorktreeCleanupPartial(int removed, int failed) => $"清理了 {removed} 个，{failed} 个失败。";

	public const string GitWorktreeSeeded = "隔离副本已带上父工作区的未提交改动。";

	public static string GitWorktreeSeedSkipped(int skipped) =>
		$"隔离副本已带上未提交改动，{skipped} 个超过 8 MB 的未跟踪文件没有拷。";

	public static string WorktreeCleanupSkipped(int removed, int failed, int skipped) =>
		failed == 0
			? $"清理了 {removed} 个，{skipped} 个还有会话或子代理在用，先退出或停掉再清理。"
			: $"清理了 {removed} 个，{failed} 个失败，{skipped} 个还有会话或子代理在用。";

	public const string GitStage = "暂存";

	public const string GitUnstage = "取消暂存";

	public const string GitCommit = "提交";

	public const string GitCommitPlaceholder = "提交信息";

	public const string GitNewBranch = "新建分支";

	public const string GitBranch = "分支";

	public const string GitBranchPlaceholder = "新分支名";

	public const string GitStageAll = "全部暂存";

	public const string GitUnstageAll = "全部取消暂存";

	// 外部会话导入（D-09）。
	public const string ImportTitle = "导入外部会话";

	public const string ImportAll = "全部导入";

	public const string ImportOne = "导入";

	public const string ImportAllSources = "全部来源";

	public const string ImportUntitled = "（无标题）";

	public const string ImportScanning = "正在扫描本机的外部会话…";

	public const string ImportHint = "导入只读源文件，不改原工具的会话库。重复导入会再留一份产物，不覆盖上一次结果。";

	public const string ImportEmptyHint = "没有找到可导入的外部会话。Claude Code 在 ~/.claude/projects，Codex CLI 在 ~/.codex/sessions。";

	public static string ImportDone(string label, int messages) => $"已导入 {label} 会话（{messages} 条消息）。";

	public static string ImportFailed(string reason) => $"导入失败：{reason}";

	public static string ImportAllDone(int count) => $"已导入 {count} 条会话。";

	public static string ImportImporting(int count) => $"正在导入 {count} 条会话…";

	public static string ImportAllPartial(int imported, int failed) => $"导入 {imported} 条成功、{failed} 条失败。";

	public static string ImportScanFailed(string reason) => $"扫描失败：{reason}";

	public const string GitStaged = "已暂存";

	public const string GitUnstaged = "未暂存";

	// 远端同步与 stash（D-04）。失败提示按「用户能照着做」来写，不转述 git 的英文报错。
	public const string GitPull = "拉取";

	public const string GitPush = "推送";

	public const string GitFetch = "获取远端";

	public const string GitStash = "暂存改动";

	public const string GitStashApply = "应用并保留条目";

	public const string GitStashApplied = "已应用最近一条 stash（条目保留）。";

	// 放弃更改：面板里唯一会丢数据的动作，文案要写清楚丢什么、能不能找回。
	public const string GitDiscard = "放弃更改";

	public const string GitDiscardUntracked = "删除未跟踪文件";

	public const string GitDiscardDirectory = "放弃此目录的更改";

	public const string GitDiscardAll = "放弃全部";

	public const string GitDiscardDone = "已放弃更改。";

	public static string GitDiscardConfirm(int files) =>
		$"放弃 {files} 个文件的未暂存改动？已跟踪文件回到暂存区里的版本（没有暂存就是上次提交），未跟踪文件从磁盘删除。";

	public static string GitDiscardConfirmNamed(string name) =>
		$"放弃「{name}」的未暂存改动？已跟踪文件回到暂存区里的版本（没有暂存就是上次提交），未跟踪文件从磁盘删除。";

	public static string GitDiscardConfirmDirectory(string name) =>
		$"放弃「{name}」下所有未暂存改动？已跟踪文件回到暂存区里的版本（没有暂存就是上次提交），未跟踪文件从磁盘删除。";

	public const string GitDiscardConfirmDetail =
		"放弃前会先打一个检查点，可在右侧「检查点」里恢复。未跟踪文件不在 git 里，只能靠这个检查点找回。";

	public const string GitDiscardEmpty = "这一节没有可放弃的改动。";

	public static string GitDiscardNestedRepository(string path) =>
		$"「{path.TrimEnd('/', '\\')}」里还是一个 Git 仓库，放弃不会删它。需要的话手动删除目录。";

	public const string GitDiscardBusy = "正在放弃更改…";

	public const string GitDiscardCheckpointFailed =
		"没能建检查点，已取消放弃更改。放弃不可撤销，先要一份能恢复的快照。";

	// 合并冲突：面板里只有「标记为已解决」，真正的合并仍由人决定。
	public const string GitMarkResolved = "标记为已解决";

	public const string GitMarkAllResolved = "全部标记为已解决";

	public const string GitResolvedDone = "已标记为已解决，解决后即可提交。";

	// 隔离副本（git worktree）：子代理与多人并行时各自一份目录，这里统一看得见。
	public const string GitWorktrees = "隔离副本";

	public const string GitWorktreeMain = "主工作区";

	public const string GitWorktreeOpen = "打开目录";

	public const string GitWorktreeNew = "新建隔离副本";

	public const string GitWorktreeCreate = "创建副本";

	public const string GitWorktreeCreated = "已创建隔离副本。";

	public const string GitWorktreeCreateBusy = "正在创建隔离副本…";

	public const string GitWorktreeNamePlaceholder = "新分支名（也用作副本目录名）";

	public const string GitWorktreeBasePlaceholder = "基线（默认 HEAD，可写分支或 tag）";

	public const string GitWorktreeExists = "同名分支或目录已存在。换一个名字，或先删掉旧的副本。";

	public const string GitWorktreeNewHint = "副本从基线新建分支，不带走当前未提交的改动；建好后可在这里开新会话。";

	public static string GitWorktreePathInvalid(string path) => $"副本目录必须是绝对路径：{path}";


	public const string GitWorktreeSession = "在新会话中打开";

	public const string GitWorktreeRemove = "删除副本";

	public const string GitWorktreeNone = "没有隔离副本。子代理用 worktree 隔离时会出现在这里。";

	public const string GitWorktreeMissing = "目录已丢失";

	public const string GitWorktreePrune = "清理残留记录";

	public const string GitWorktreePruneDone = "已清理隔离副本的残留记录。";

	public const string GitMoreLoading = "正在读取…";

	public static string GitWorktreeRemoveConfirm(string branch, string path) =>
		$"删除隔离副本「{(branch.Length > 0 ? branch : path)}」？分支会保留，目录里的未提交改动会一起删掉。";

	public const string GitWorktreeRemoveDetail = "分支不会删。目录里的未提交改动不在 git 里，删了就找不回来。";

	public const string GitCopyHash = "复制提交哈希";

	// 提交图上的提交操作：都改写历史或新建提交，全部要确认。
	public const string GitCommitActions = "提交操作";

	public const string GitRevertCommit = "撤销此提交";

	public const string GitCherryPick = "拣选到当前分支";

	public const string GitResetSoft = "软重置到此提交";

	public const string GitCommitHashInvalid = "提交哈希不合法。";

	public const string GitCommitSequenceRunning = "上一个 revert 或 cherry-pick 还没收尾，先去终端解决。";

	public const string GitRevertBusy = "正在撤销提交…";

	public const string GitCherryPickBusy = "正在拣选提交…";

	public const string GitResetSoftBusy = "正在软重置…";

	public const string GitRevertDone = "已生成反向提交。";

	public const string GitCherryPickDone = "已拣选到当前分支。";

	public const string GitResetSoftDone = "已软重置，改动留在暂存区。";

	public const string GitRevertMergeUnsupported = "合并提交要先指定主线，请在终端用 git revert -m。";

	public static string GitRevertConfirm(string hash, string subject) =>
		$"撤销 {hash}「{subject}」？会生成一个新提交把它的改动反向应用。";

	public static string GitCherryPickConfirm(string hash, string subject) =>
		$"把 {hash}「{subject}」拣选到当前分支？会生成一个新提交。";

	public static string GitResetSoftConfirm(string hash, string subject) =>
		$"把 HEAD 软重置到 {hash}「{subject}」？之后的提交会从分支上消失，改动留在暂存区。";

	public const string GitRevertDetail = "工作区有冲突时操作会停下，按提示去终端处理。";

	public const string GitResetSoftDetail = "这条只移动分支指针，不删工作区文件；提交对象仍可找回。";

	public static string GitHashCopied(string hash) => $"已复制 {hash}";

	public const string GitStashPop = "应用";

	public const string GitStashResolved = "丢弃";

	public const string GitRemotes = "远端同步";

	public const string GitStashes = "stash";

	public const string GitStashCreated = "工作区改动已收进 stash。";

	public const string GitStashPopped = "已应用最近一条 stash。";

	public const string GitStashNothing = "工作区没有可暂存的改动。";

	public const string GitStashEmpty = "没有 stash 条目。";

	public const string GitNoInitialCommit = "仓库还没有第一个提交，暂存改动需要一个基线提交。先提交一次。";

	public const string GitStashReferenceInvalid = "stash 引用不合法。";

	public const string GitNoRemote = "这个仓库没有远端，推送和拉取都不可用。先 git remote add origin <url>。";

	public const string GitNoUpstream = "当前分支没有上游。先推送一次建立跟踪，或 git branch --set-upstream-to。";

	public const string GitUnknownRemote = "远端名不存在，先 git remote add 配置。";

	public const string GitAmbiguousRemote = "多个远端且没有 origin，无法确定推送目标。先 git branch --set-upstream-to 指定。";

	public const string GitDetachedHead = "处于分离头指针状态，没有可推送的分支。先切回一个分支。";

	public const string GitUpToDate = "已经是最新的。";

	public const string GitPullDone = "已拉取到最新。";

	public const string GitPushDone = "已推送。";

	public const string GitFetchDone = "已获取远端更新。";

	public const string GitNothingToCommit = "没有可提交的改动。";

	public const string GitNothingStaged = "还没有暂存的改动。勾选要提交的文件，或用「全部暂存」。";

	public const string GitStageAllAndCommit = "全部暂存并提交";

	public static string GitStageAllAndCommitConfirm(int files) =>
		$"把 {files} 个改动全部暂存并提交？没勾选过的文件也会一起进来。";

	public const string GitStageAllAndCommitDetail =
		"确认后会先全部暂存再提交；只想提交其中几个文件时，用行尾的暂存键挑。";

	public const string GitPushRejected = "远端有你本地没有的提交，推送被拒绝。先拉取再推送。";

	public const string GitAuthFailed = "认证失败：本机没有可用凭据。先在终端 git push 登录，或配置 credential helper / SSH key。";

	public const string GitNetworkFailed = "连不上远端：检查网络、代理与远端地址。";

	public const string GitLocalChangesBlock = "本地改动会被覆盖，拉取中止。先把改动提交或「暂存改动」后再拉取。";

	public const string GitNotFastForward = "分支已分叉，不能快进。合并还是变基要人工决定，请在终端处理。";

	public const string GitConflict = "有冲突。请在终端解决后提交；stash 应用的冲突会让条目保留下来。";

	public const string GitFailed = "操作失败。";

	public const string GitPushUpstreamCreated = "已推送并建立上游跟踪。";

	// Git 面板（PiDeck 式三段布局）：紧凑分支栏、变更树、提交摘要、折叠更多区。
	public const string GitChanges = "更改";

	public const string GitMore = "更多";

	public const string GitDiff = "差异";

	public const string GitNoPendingChanges = "没有待处理的更改。";

	public const string GitMergeChanges = "合并冲突";

	public const string GitStageDirectory = "暂存此目录";

	public const string GitUnstageDirectory = "取消暂存此目录";

	public const string GitCloseDiff = "关闭差异";

	public const string DiffQuoteToInput = "引用到输入框";

	public const string DiffQuotedToInput = "已引用到输入框。";

	public const string GitBranchMenu = "切换分支";

	public const string GitRepositoryMenu = "切换仓库（会话目录里的根仓库与子仓库）";

	public const string GitNewBranchMenu = "新建分支…";

	public static string GitCommitPlaceholderTo(string branch) => $"消息（Ctrl+Enter 提交到“{branch}”）";

	public const string GitInit = "初始化 Git 仓库";

	public const string GitInitDone = "已初始化 Git 仓库。";

	public const string GitSummary = "提交摘要";

	public const string GitGenerateCommitSummary = "AI 生成提交摘要";

	public const string GitGeneratingCommitSummary = "正在生成提交摘要…";

	public const string GitStageBeforeGenerate = "先暂存要提交的更改，再生成提交摘要。";

	public const string GitSummaryEmpty = "模型没有返回提交摘要。";

	public const string GitSummaryTruncated = "模型只做了推理，没返回正文（输出被长度上限截断）。把提交摘要的思考级别调低一档再试。";

	public const string GitSummaryBusy = "会话正在运行，完成后再生成提交摘要。";

	public const string GitLastFailure = "上次操作失败";

	public const string GitSummaryFailed = "生成提交摘要失败。";

	public const string GitSummaryGenerated = "已生成提交摘要。";

	// 源代码管理图 / 比较更改
	public const string GitGraph = "源代码管理图";

	public const string GitGraphFilterAll = "全部";

	public const string GitGraphFilter = "筛选引用";

	public const string GitGraphEmpty = "没有提交。";

	public const string GitGraphNoFilteredCommits = "当前筛选没有提交。";

	public const string GitLoadMore = "加载更多";

	public const string GitCommitFilesLoading = "正在读取提交文件…";

	public const string GitCompareRunning = "正在比较…";

	public const string GitCommitDetailUnavailable = "无法读取提交详情。";

	public const string GitNoCommitFiles = "没有文件变更。";

	public const string GitNoCommitMessage = "（无提交信息）";

	public const string GitCompare = "比较更改";

	public const string GitCompareBase = "基准";

	public const string GitCompareTarget = "目标";

	public const string GitCompareAction = "比较";

	public const string GitCompareNeedsBranches = "仓库还没有分支，无法比较。";

	public const string GitCompareHint = "选基准与目标后点比较；目标可选「工作区」，连同未提交改动一起看。";

	public const string GitCompareWorkingTree = "工作区（含未提交）";

	public const string GitCompareWorkingTreeShort = "工作区";

	public static string GitCompareWorkingTreeSummary(int ahead) => $"分叉点之后 {ahead} 个提交 · 含未提交与未跟踪文件";

	public const string GitCompareEmptyWorktree = "工作区与分叉点之间没有差异。";

	// 审查层与已看标记：比较列表按 interface / implementation / tests 分层，已看是人工进度。
	public const string GitReviewLayerAll = "全部文件";

	public const string GitReviewLayerImplementation = "实现";

	public const string GitReviewLayerInterface = "接口";

	public const string GitReviewLayerTests = "测试";

	public const string GitCompareMarkViewed = "标记已看";

	public const string GitCompareUnmarkViewed = "取消已看";

	public static string GitCompareViewed(int viewed, int total) => $"已看 {viewed}/{total}";

	public static string GitCompareLensEmpty(string layer) => $"{layer}里没有文件。";

	public const string GitCompareLens = "审查层";

	public const string GitCompareEmpty = "两个分支之间没有差异。";

	public const string GitCompareFailed = "比较失败。";

	public static string GitCompareFailedReason(string reason) => $"比较失败：{reason}";

	public static string GitAheadBehind(int ahead, int behind) => $"领先 {ahead} · 落后 {behind}";

	public static string GitCommitFiles(int files, int insertions, int deletions) =>
		$"{files} 个文件 · +{insertions} −{deletions}";

	public const string GitDiffFailed = "读取差异失败。";

	public static string GitDiffFailedReason(string reason) => $"读取差异失败：{reason}";

	public const string GitJustNow = "刚刚";

	public static string GitMinutesAgo(int count) => $"{count} 分钟前";

	public static string GitHoursAgo(int count) => $"{count} 小时前";

	public static string GitDaysAgo(int count) => $"{count} 天前";

	public static string GitMonthsAgo(int count) => $"{count} 个月前";

	public static string GitYearsAgo(int count) => $"{count} 年前";

	public static string GitSummaryFailedReason(string reason) => $"生成提交摘要失败：{reason}";

	public const string GitSummaryModel = "模型";

	public const string GitSummaryThinking = "思考级别";

	public const string GitFollowSession = "跟随当前会话";

	public const string GitSummarySettings = "提交摘要默认配置";

	public const string GitSummarySettingsHint = "AI 按钮默认用当前会话的模型与思考级别；这里可改成固定模型、级别和模板。";

	public const string GitSummarySettingsOpen = "更改默认配置";

	public const string GitSummarySettingsSaved = "已保存提交摘要默认配置。";

	public static string GitSummaryCurrent(string model, string thinking) => $"{model} · 思考 {thinking}";

	public static string GitPushAhead(int count) => $"推送 {count} 个本地提交";

	public static string GitPullBehind(int count) => $"拉取 {count} 个远端提交";

	public const string GitBusy = "正在执行 Git 操作…";

	public const string GitCommitBusy = "正在提交…";

	public const string GitSummaryTimeout = "生成提交摘要超时。";

	public const string GitFetchBusy = "正在获取远端…";

	public const string GitPullBusy = "正在拉取…";

	public const string GitPushBusy = "正在推送…";

	public const string GitSummaryNoModel = "没有可用模型";

	// 提交摘要的结构化失败原因（对齐 PiDeck 的 GIT_COMMIT_* 错误码）。
	public const string GitSummaryDiffFailed = "读取暂存区 diff 失败。";

	public const string GitSummaryModelMissing = "没有可用的对话模型，先在设置里配置供应商与模型。";

	public static string GitSummaryModelMissingDetail(string model) => $"虚拟模型 {model} 没有在模型目录里注册。";

	public const string GitSummaryGoSettings = "去设置";

	// 提示词模板（对齐 PiDeck 的 gitCommitMessagePrompt）：{diff} 是暂存区 diff 的占位符。
	public const string GitSummaryPrompt = "提示词模板";

	public static string GitSummaryPromptHint(string placeholder) =>
		$"用 {placeholder} 表示暂存区 diff；留空使用默认模板（Gitmoji + 分点正文）。";

	public const string GitSummaryPromptReset = "恢复默认";

	public const string GitSummaryPromptSaved = "已保存提交摘要提示词。";

	public const string GitSummaryPromptDefault = "默认模板";

	public const string GitSummaryPromptCustom = "自定义模板";

	public static string GitSummaryPromptState(string state) => $"提示词：{state}";

	// 提示音设置页（设置 → 运行 → 提示音）。文案与默认值对齐 PiDeck 的声音提醒。
	public const string SettingsSounds = "提示音";

	public const string SoundAlertGroup = "声音提醒";

	public const string SoundAlertEventsGroup = "通知事件";

	public const string SoundAlertEnabled = "启用提示音";

	public const string SoundAlertOnlyWhenUnfocused = "仅在窗口失焦时提醒";

	public const string SoundAlertVolume = "音量";

	public const string SoundAlertDone = "会话完成";

	public const string SoundAlertError = "会话出错";

	public const string SoundAlertWaiting = "等待你的输入";

	public const string SoundAlertPreview = "试听";

	public const string SoundAlertHint = "完成与出错默认开启，等待输入默认关闭。同一会话 8 秒内只响一次，多会话只响最近一次。改动立即保存。";

	public const string SoundAlertEnabledHint = "新回复完成、出错或等待输入时播放提示音。";

	public const string SoundAlertOnlyWhenUnfocusedHint = "窗口在前台时不响，避免打断正在读的回复。";

	public const string SoundAlertVolumeHint = "试听与提示音使用同一个音量。";

	public const string SoundAlertDoneHint = "一轮回复结束时。";

	public const string SoundAlertErrorHint = "本轮失败时。";

	public const string SoundAlertWaitingHint = "等待你回答时。";

	// 安全门设置页（设置 → 运行 → 安全门）。文案对齐 PiDeck 的安全管理面板。
	public const string SettingsSecurity = "安全门";

	public const string SecurityScope = "改动写入全局 settings.json，对后续工具调用生效。项目级 security 段被忽略。";

	public const string SecurityGroup = "安全门";

	public const string SecurityToggleGroup = "启用与档位";

	public const string SecurityEnabled = "启用安全门";

	public const string SecurityEnabledHint = "关闭时完全放行，不看档位。";

	public const string SecurityDefaultLevel = "默认档位";

	public const string SecurityLevels = "档位";

	public const string SecurityDefaultLevelHint = "新会话与没有单独覆盖的会话使用这一档。";

	public const string SecurityLevelsHint = "每一档独立控制工具动作、路径边界与危险命令。";

	public const string SecurityLevelName = "档位名称";

	public const string SecurityLevelDefault = "默认";

	public const string SecurityLevelBuiltin = "内建";

	public const string SecurityLevelCustom = "自定义";

	public const string SecurityLevelDefaultName = "自定义档";

	public const string SecurityLevelNamePlaceholder = "档位名";

	public const string SecurityMakeDefault = "设为默认";

	public const string SecurityDeleteLevel = "删除档位";

	public const string SecurityExpand = "编辑";

	public const string SecurityCollapse = "收起";

	public const string SecurityNewLevel = "新建自定义档位";

	public const string SecurityRename = "应用名称";

	public const string SecurityProtectSensitive = "保护敏感文件（.env、密钥、.git 元数据一律拒绝读写）";

	public const string SecurityPathPolicy = "路径边界";

	public const string SecurityPolicyUnrestricted = "不限制";

	public const string SecurityPolicyWorkspace = "仅限工作目录";

	public const string SecurityPolicyCustom = "工作目录 + 允许目录";

	public const string SecurityCustomAllowDirs = "额外允许的目录";

	public const string SecurityCustomAllowDirsHint = "一行一条，仅在路径边界为「工作目录 + 允许目录」时生效；支持 ~ 和相对会话目录的路径。";

	public const string SecurityDenyDirs = "禁地（无条件拒绝）";

	public const string SecurityDenyDirsHint = "一行一条。命中的路径读写都拒绝，没有绕过出口；空行忽略。";

	public const string SecurityDenyBash = "危险命令模式";

	public const string SecurityDenyBashHint = "一行一条正则（忽略大小写），命中即拒绝。内建表只含不可逆操作，清空就什么都不拦。";

	public const string SecurityApplyList = "应用列表";

	public const string SecurityToolActions = "工具动作";

	public const string SecurityToolActionsHint = "放行、确认、拒绝。确认会弹框；没有界面时按拒绝处理。路径边界与危险命令检查独立于这里。";

	public const string SecurityDefaultAction = "其它工具（含 MCP 与自定义工具）";

	public const string SecurityActionAllow = "放行";

	public const string SecurityActionAsk = "确认";

	public const string SecurityActionDeny = "拒绝";

	public const string SecuritySessionLevels = "按会话覆盖";

	public const string SecuritySessionHint = "以下会话用自己的档位（在输入框的「安全」按钮切换），其余用默认档。";

	public const string SecurityClearOverride = "清除该会话的覆盖";

	public static string SecurityLoadFailedText(string reason) => $"读取安全配置失败，暂按默认档位显示：{reason}";

	public const string SecurityFollowDefault = "跟随默认档位";

	public const string SecurityMenuHint = "为会话选择档位；立即写入 settings.json，对后续工具调用生效。";

	public const string SecurityDisabledHint = "安全门总开关已关闭，所有工具调用直接放行。到设置 → 安全门里开启。";

	public static string SecurityFollowHint(string name, string description) =>
		$"安全档位：跟随默认「{name}」\n{description}\n点击按本会话切换档位";

	public static string SecurityOverrideHint(string name, string description) =>
		$"安全档位：本会话「{name}」\n{description}\n点击按本会话切换档位";

	public static string SecuritySaveFailed(string reason) => $"保存安全配置失败：{reason}";

	public const string ConfigFetchModels = "拉取远程模型";

	/// 项目配置未受信任时拒绝执行其中的凭据或请求头命令。
	public const string ConfigFetchProjectUntrusted = "项目配置未受信任，不能拉取远程模型。";

	public const string ConfigFetchingModels = "正在拉取远程模型…";

	public const string ConfigFetchSearch = "搜索模型 ID 或名称";

	public const string ConfigFetchSelectAll = "全选";

	public const string ConfigFetchSelectNone = "取消全选";

	public const string ConfigFetchSaveSelected = "保存所选模型";

	public const string ConfigFetchedConfigured = "已配置";

	public const string ConfigFetchNoMatch = "没有匹配的模型";

	public static string ConfigFetchSelectionSummary(int selected, int total) => $"已选择 {selected} / {total} 个获取到的模型";

	public static string ConfigFetchRepaired(int count) => $"已修正 {count} 个图像模型的类型，保存后生效。";

	public static string ConfigFetchFetched(int count) => $"已获取 {count} 个模型，勾选后保存。";

	/// 拉取面板里「端点的模态声明与内置目录不一致」的分组标题。
	public static string ConfigFetchSuggestionTitle(int count) => $"图片输入建议（{count}）";

	public const string ConfigFetchSuggestionCatalog = "端点只声明文本，内置目录声明支持图片。勾选后写入图片输入。";

	public const string ConfigFetchSuggestionEndpoint = "端点已声明图片输入，配置里还是文本。勾选后写入。";

	/// 建议行的短理由，完整解释放 hover。
	public const string ConfigFetchSuggestionCatalogShort = "目录说能读图";

	public const string ConfigFetchSuggestionEndpointShort = "端点已报图片";

	/// chip 角标：端点已声明图片输入，配置里还是文本。
	public const string ConfigFetchChipEndpointImage = "端点：图片";

	/// chip 角标：端点没报图片，内置目录说这条能读图。
	public const string ConfigFetchChipCatalogImage = "目录：图片";

	public static string ConfigFetchSuggestionApplied(int count) => $"已给 {count} 个模型写入图片输入。";

	public static string ConfigFetchSuggestionPending(int count) => $"{count} 条图片输入建议已勾选";

	public static string ConfigFetchShowAll(int count) => $"显示全部 {count} 个";

	public const string ConfigCostInput = "输入价";

	public const string ConfigCostOutput = "输出价";

	public const string ConfigCostCacheRead = "缓存读价";

	public const string ConfigCostCacheWrite = "缓存写价";

	public const string ConfigCostInvalid = "价格必须是非负数字。";

	public const string ConfigFetchNoNew = "拉取到的模型都已存在，没有新增。";

	public static string ConfigFetchDone(int added, int total) => $"拉取到 {total} 个模型，新增 {added} 个，参数可在表单里改。";

	public static string ConfigFetchBaseUrlUpdated(string url) => $"Base URL 已补上版本段：{url}";

	public static string ConfigFetchUnsupported(string api) => $"该 API 不支持远程拉取：{api}";

	public static string ConfigFetchFailed(string reason) => $"拉取失败：{reason}";
	public static string GitChangeCount(int count) => $"{count} 个改动";

	public static string GitDiffStat(int added, int removed) => $"+{added} −{removed}";

	// 改动行尾的增删数：两侧分开展示并各自着色，只显示非零的一侧。
	public static string GitAddedLines(int added) => $"+{added}";

	public static string GitRemovedLines(int removed) => $"−{removed}";
	public static string FilterMatches(int matched, int total) => $"{matched} / {total} 条匹配";
	public const string CloseTab = "关闭";
	public const string NoOpenSession = "从左侧选择一个会话，或点「新建会话」开始。";

	// 聊天行
	public const string RoleUser = "你";
	public const string RoleAssistant = "pi";
	public const string RoleAssistantStreaming = "pi（正在回复…）";
	public const string RoleError = "错误";

	public const string MessageExpand = "展开全文";
	public const string MessageCollapse = "收起";

	public const string TodoPlanTitle = "待办";

	// 输入区上方的「排队中」卡（PiDeck 的 queued-track 同义）：
	// 运行中再发一条消息时它先进队列，这里逐条列出来、可以撤回或丢弃。
	public const string QueuedMessagesTitle = "排队中";
	public const string QueuedSteer = "本轮";
	public const string QueuedFollowUp = "下一轮";
	public const string QueuedRetract = "撤回输入框";
	public const string QueuedDiscard = "丢弃这条排队消息";
	public const string QueuedSendNow = "立即发送";
	public const string QueuedSendNowHint = "置顶并插入当前回合；空闲时直接起一轮。";
	public const string QueuedSwitchToSteer = "改为加入当前回合";
	public const string QueuedSwitchToFollowUp = "改为排队到下一轮";
	public const string QueuedMovedToSteer = "已改为加入当前回合。";
	public const string QueuedMovedToFollowUp = "已改为排队到下一轮。";
	public const string QueuedPromoted = "已置顶，下一次模型调用前投递。";
	public const string QueuedStarted = "已立即发送这条排队消息。";
	public const string QueuedRetracted = "已撤回，可以继续编辑。";
	public const string QueuedGone = "这条消息已经发出去了，撤回不了。";
	public const string QueuedImageOnly = "图片消息";

	public static string QueuedMessagesMeta(int count, int steer, int followUp)
	{
		var parts = new List<string>(3) { $"{count} 条" };
		if (steer > 0) parts.Add($"{steer} {QueuedSteer}");
		if (followUp > 0) parts.Add($"{followUp} {QueuedFollowUp}");
		return string.Join("\u2002·\u2002", parts);
	}

	public static string QueuedRowTip(int index, bool steer, string text) =>
		$"第 {index} 条 · {(steer ? QueuedSteer : QueuedFollowUp)}\n{text}";

	public static string QueuedPreview(string text, int images)
	{
		var body = text.ReplaceLineEndings(" ").Trim();
		if (body.Length == 0)
		{
			body = images > 0 ? QueuedImageOnly : string.Empty;
		}

		return images > 0 && text.Length > 0 ? $"[{images} 图] {body}" : body;
	}

	public static string TodoPlanProgress(int completed, int inProgress, int pending)
	{
		var parts = new List<string>(3);
		if (completed > 0) parts.Add($"{completed} 完成");
		if (inProgress > 0) parts.Add($"{inProgress} 进行中");
		if (pending > 0) parts.Add($"{pending} 待处理");
		return string.Join("\u2002·\u2002", parts);
	}

	public const string ExtensionWidgetsTitle = "扩展";

	public static string ExtensionWidgetsCount(int count) => $"{count} 项";

	public const string AskTitle = "需要你的输入";

	/// 父标签替子代理显示提问时的来源标签。
	public static string AskFromSubagent(string name) => $"来自子代理「{name}」";

	/// `ask_parent` 升级到用户时说明为什么用户会看到它：原本问父会话，父会话没在等。
	public static string ParentQuestionEscalated(string name) =>
		$"子代理「{name}」原本在问父会话；父会话没有在等待，你可以代答。";

	public const string AskSubmit = "提交";

	public const string AskCancel = "关闭";

	public const string AskYes = "是";

	public const string AskNo = "否";

	public const string AskWaitingForAnswer = "等待回答…";

	public const string AskCustomPlaceholder = "也可直接输入自定义内容";

	public const string AskCollapse = "收起选项";

	public const string AskExpand = "展开选项";

	public const string AskPrevious = "上一题";

	public const string AskNext = "下一题";

	public const string AskSubmitAll = "提交全部";

	public const string AskReviewTab = "确认";

	public const string AskReviewTitle = "确认全部答案";

	public const string AskReviewHint = "核对每一题后提交；未作答的题目会以取消返回给模型。";

	public const string AskCustomUse = "使用";

	public const string AskCustomAdd = "添加";

	public const string AskCustomRemove = "删除这条自定义选项";

	public const string AskAnswered = "已作答";

	public const string AskUnanswered = "未作答";

	public const string AskSkip = "跳过";

	public const string AskSkipped = "已跳过";

	public const string AskHintSkip = "跳过本题；跳过算已处理，不影响其它题。";

	public static string AskProgress(int answered, int total) => $"{answered}/{total}";

	public static string AskQuestionProgress(int index, int total) => $"第 {index}/{total} 题";

	// 卡片里不写“怎么推进”，就没人知道点一下选项算不算答完：一行提示把规则写当场。
	public const string AskHintSelect = "点选项即答完本题，自动到下一题；也可直接输入。";

	public const string AskHintSelectLast = "点选项即答完并提交整张卡片；也可直接输入。";

	public const string AskHintConfirm = "选是/否即答完本题，并自动到下一题。";

	public const string AskHintConfirmLast = "选是/否即答完并提交整张卡片。";

	public const string AskHintMultiSelect = "可勾选多个；勾完后点「下一题」（勾一个不会自动推进）。";

	public const string AskHintMultiSelectLast = "可勾选多个；勾完后点「提交」。";

	public const string AskHintInput = "输入后回车或点「下一题」；Shift+Enter 换行，可拖入文件；留空不算作答。";

	public const string AskHintInputLast = "输入后回车或点「提交」；Shift+Enter 换行，可拖入文件；留空不算作答。";

	public const string AskHintEditor = "多行输入，Ctrl+Enter 提交；可拖入文件；留空不算作答。";

	public const string PlanMode = "计划";

	public const string PlanModeOn = "计划中";

	public const string PlanModeHint = "只读探索并生成计划；开启期间不能修改文件，下一条普通消息自动退出。";

	public const string TestConnection = "测试连接";

	public const string TestingConnection = "正在测试连接…";

	public static string ConnectionOk(string provider, string model, long latencyMs) => $"连接正常：{provider}/{model} · {latencyMs}ms";

	public static string ConnectionFailed(string reason) => $"连接失败：{reason}";

	public const string FileBrowser = "文件";

	public const string FileBrowserRefresh = "刷新文件列表";

	public const string FileBrowserSave = "保存";

	public const string FileBrowserParent = "上一级";

	public const string FileBrowserEmpty = "没有可显示的文件";
	public const string FileBrowserEmptyHint = "目录为空，或只有被忽略的构建与依赖目录。";

	public const string FileBrowserLoading = "正在读取文件列表…";

	public const string FileBrowserMissing = "文件不存在。";

	public const string FileBrowserTooLarge = "文件过大，无法在编辑器里打开。";

	public const string FileBrowserBinary = "二进制文件不能以文本方式编辑。";

	public const string FileBrowserInvalidPath = "路径不合法。";

	public const string FileBrowserConflict = "文件已被外部修改，请刷新后再保存。";

	public const string FileBrowserNoFile = "请先在左侧选择一个文件。";

	public const string FileBrowserCwdChanged = "工作目录已切换，文件编辑器已关闭。";

	public const string ShortcutFilesPanel = "在右侧面板打开文件浏览器";

	public const string ShortcutCheckpoints = "查看工作区检查点并回滚";

	public const string FileBrowserBack = "返回文件列表";

	public static string FileBrowserOpened(string path) => $"已打开 {path}";

	public static string FileBrowserSaved(string path) => $"已保存 {path}";

	public const string Terminal = "终端";

	public const string TerminalRestart = "重启 shell";

	public const string TerminalClear = "清屏";

	public const string TerminalCopy = "复制";

	public const string CopyCodeTooltip = "复制代码";

	public const string TerminalPaste = "粘贴";

	public static string TerminalPasteConfirm(int lines) => $"粘贴 {lines} 行内容？（可能直接执行）";

	public const string TerminalSelectAll = "全选";

	public const string TerminalShell = "选择 Shell";

	public const string TerminalShellAuto = "自动（系统默认）";

	public const string TerminalShellCustom = "自定义…";

	public const string TerminalShellPrompt = "Shell 可执行文件路径，例如 /bin/zsh";

	public const string TerminalShellInvalid = "找不到这个 Shell，仍使用当前设置。";

	public const string TerminalHint = "在项目目录里启动交互式 shell。";

	public const string CloseTerminal = "收起终端";

	public const string ShortcutTerminal = "在会话底部开关终端";

	public static string TerminalExited(int? exitCode) => $"[shell 已退出，退出码 {exitCode?.ToString() ?? "?"}]";

	public static string TerminalFailed(string reason) => $"[错误] {reason}";

	public const string Checkpoints = "检查点";

	public const string CreateCheckpoint = "创建检查点";

	public const string RestoreCheckpoint = "恢复";

	public const string CheckpointMissing = "检查点不存在。";

	public const string CheckpointEmpty = "还没有检查点。";

	public const string CheckpointCreated = "已创建检查点。";

	public const string CheckpointRestored = "已恢复工作区文件；快照后新增的未跟踪文件保留。";

	public const string CheckpointRefresh = "刷新检查点";

	public const string CheckpointHint = "每轮发送前自动快照（同一仓库每分钟最多一次）。恢复只回写工作区，不动分支、索引与提交；快照后新增的未跟踪文件保留。";

	public const string CheckpointDiff = "查看变更概览";

	public const string CheckpointOpenPatch = "在编辑器中打开完整补丁";

	public const string CheckpointPatchHint = "概览只列变更文件；完整补丁在编辑器中查看。";

	public const string CheckpointLoading = "读取中…";

	public const string CheckpointUnchanged = "与当前工作区一致";

	public const string CheckpointStatFailed = "无法读取变更统计";

	public const string CheckpointNotRepository = "检查点需要 Git 仓库：当前工作目录不在仓库里。";

	public const string CheckpointCreateFailed = "创建检查点失败（需要已初始化的 Git 仓库，且有可写入的 .git 目录）。";

	public const string CheckpointAuto = "自动";

	public const string CheckpointManual = "手动";

	public const string CheckpointBeforeRestore = "恢复前";

	public static string CheckpointCount(int count) => $"{count} 个";

	public static string CheckpointDiffFailed(string reason) => $"读取变更概览失败：{reason}";

	public static string CheckpointPatchFailed(string reason) => $"打开完整补丁失败：{reason}";

	public static string CheckpointRestoreConfirm(string label) =>
		$"把工作区文件恢复到这个检查点（{label}）？\n" +
		"只回写工作区，不改分支、索引与提交；快照之后新增的未跟踪文件会保留。恢复前会自动再打一个「恢复前」检查点。";

	public static string CheckpointStat(int files, int insertions, int deletions)
	{
		if (files == 0 && insertions == 0 && deletions == 0)
		{
			return CheckpointUnchanged;
		}

		var parts = new List<string>(3);
		if (files > 0) parts.Add($"{files} 个文件");
		if (insertions > 0) parts.Add($"+{insertions}");
		if (deletions > 0) parts.Add($"−{deletions}");
		return parts.Count == 0 ? CheckpointUnchanged : string.Join("，", parts);
	}

	public static string ChangedFilesCaption(int count) => $"本轮修改 {count} 个文件";

	public static string ChangedFilesMore(int count) => $"+{count}";

	/// 增删行数：为 0 的部分不显示，与 chip 上的写法一致。
	public static string ChangedFilesDelta(int added, int removed) =>
		added > 0 && removed > 0 ? $"+{added} −{removed}" : added > 0 ? $"+{added}" : removed > 0 ? $"−{removed}" : string.Empty;

	public const string ChangedFilesCollapse = "收起";

	public const string DiffUnified = "统一";

	public const string DiffSideBySide = "并排";

	public static string RoleTool(string? toolName) => $"工具 · {toolName}";

	// 工具卡片展开后的分区标题与状态文案。
	public const string ToolCommandLabel = "命令";
	public const string ToolContentLabel = "内容";
	public const string ToolCodeLabel = "代码";
	public const string ToolPlanLabel = "计划";
	public const string ToolArgsLabel = "参数";
	public const string ToolQuestionLabel = "问题";
	public const string ToolAnswersLabel = "问答";
	public const string CopyToolArguments = "复制参数";
	public const string ToolResultLabel = "结果";

	public static string ToolImageUnsupported(string model) => $"当前模型 {model} 不支持图片；这张图片不会随请求发送。";
	public const string ToolDiffLabel = "差异";
	public const string ToolRunning = "运行中";
	public const string ToolCompleted = "已完成";
	public const string ToolFailed = "失败";

	// 工具参数的关键字面：不译参数名，展开后按中文标签分栏。
	public const string ToolFieldPath = "路径";
	public const string ToolFieldPattern = "模式";
	public const string ToolFieldGlob = "文件";
	public const string ToolFieldRange = "范围";
	public const string ToolFieldLimit = "上限";
	public const string ToolFieldLines = "行数";
	public const string ToolFieldEdits = "修改";
	public const string ToolFieldTimeout = "超时";
	public const string ToolFieldAction = "操作";
	public const string ToolFieldTodo = "待办";
	public const string ToolFieldStatus = "状态";
	public const string ToolFieldId = "编号";
	public const string ToolFieldContext = "上下文";
	public const string ToolFieldLabel = "标签";
	public const string ToolFieldAny = "等待方式";

	public const string ToolAnyOne = "任一完成";
	public const string ToolFieldIgnoreCase = "忽略大小写";
	public const string ToolFieldLiteral = "字面匹配";

	public static string ToolReadRange(long? offset, long? limit) => (offset, limit) switch
	{
		({ } start, { } count) => $"第 {start} 行起，最多 {count} 行",
		({ } start, null) => $"第 {start} 行起",
		(null, { } count) => $"最多 {count} 行",
		_ => string.Empty,
	};

	public static string ToolLineCount(int lines) => $"{lines} 行";

	public static string ToolEditCount(int edits) => $"{edits} 处";

	public static string ToolTimeout(double seconds) =>
		$"{seconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} 秒";

	public static string ToolTodoAction(string action) => action switch
	{
		"list" => "查看计划",
		"add" => "新增待办",
		"update" => "更新待办",
		"delete" => "删除待办",
		"replace" => "重写计划",
		"restore" => "恢复计划",
		"clear" => "清空计划",
		_ => action,
	};

	public static string ToolTodoCount(int count) => $"{count} 项";

	public static string ToolTodoStatus(string status) => status switch
	{
		"completed" => "已完成",
		"in_progress" => "进行中",
		_ => "待处理",
	};

	public static string ToolDetail(string text) => Summarize(text);

	/// 步骤行、思考/回复耗时、过程组总计与会话轨迹共用的计时读数。
	/// 单位紧贴数字（500ms / 1.2s / 1m04s），秒档固定一位小数：等宽字里「2s」比邻近读数窄一格，
	/// 运行中的秒表每 100 ms 刷新一次，读数宽度一变就会把后面的预览推来推去。
	/// 一位小数由截断得到（不提前进位），59.9s 之后才进入分钟段，不会出现「60.0s」。
	/// 分钟以上补零（1m04s、24h24m56s），小时档保留秒：长任务里秒在跳才说明还在跑。
	/// 毫秒档只在 1ms 以下给一位小数：工具真的会 0.3ms 就返回，取整就会读成「0ms」，
	/// 而 2–999ms 的十分位只是调度噪声；低于显示分辨率的读数记 <0.1ms，不写 0ms。
	/// 先在整数微秒上量化一次，之后全部整数除法：既没有二进制浮点缩放误差（0.7 存成 0.6999…
	/// 会截成 0.6ms），也不靠 epsilon 补偿；微秒比显示分辨率还细两个量级，四舍五入看不出来。
	public static string FormatDuration(double milliseconds)
	{
		if (!double.IsFinite(milliseconds) || milliseconds < 0) milliseconds = 0;
		var micros = (long)Math.Round(milliseconds * 1000, MidpointRounding.AwayFromZero);
		if (micros < 100) return "<0.1ms";
		if (micros < 1_000) return $"0.{micros / 100}ms";
		if (micros < 1_000_000) return $"{micros / 1000}ms";

		var tenths = micros / 100_000;
		if (tenths < 600) return $"{tenths / 10}.{tenths % 10}s";

		var totalSeconds = micros / 1_000_000;
		if (totalSeconds < 3600) return $"{totalSeconds / 60}m{totalSeconds % 60:00}s";
		return $"{totalSeconds / 3600}h{totalSeconds % 3600 / 60:00}m{totalSeconds % 60:00}s";
	}

	private static string Summarize(string text)
	{
		Span<char> preview = stackalloc char[81];
		var length = 0;
		var whitespace = false;
		foreach (var character in text.AsSpan())
		{
			if (char.IsWhiteSpace(character))
			{
				whitespace = length > 0;
				continue;
			}

			if (whitespace && length < preview.Length)
			{
				preview[length++] = ' ';
			}

			whitespace = false;
			if (length >= 80)
			{
				return string.Concat(preview[..Math.Min(length, 80)], "…");
			}

			preview[length++] = character;
		}

		return new string(preview[..length]);
	}

	// 状态栏
	public const string NoSession = "尚未打开会话";
	public const string Thinking = "思考";
	public static string ThinkingLevelName(string level) => level switch
	{
		"off" => "关闭",
		"minimal" => "最少",
		"low" => "低",
		"medium" => "中",
		"high" => "高",
		"xhigh" => "极高",
		"max" => "最高",
		_ => level,
	};
	public static string ThinkingShort(string level) => $"思考 {ThinkingLevelName(level)}";
	public const string ThinkingLevelTitle = "思考强度";
	public const string Context = "上下文";
	public const string Tokens = "令牌";
	public const string CacheHit = "缓存命中";
	public const string Cost = "费用";
	public const string Compacting = "正在压缩…";
	public const string Streaming = "正在生成…";

	// 自动重试（与 PiDeck 的状态条同义：先报「第几次/上限」，有退避再补一句倒计时）。
	// 这里不写尾部的「…」：状态条左边另有一段呼吸点，两处同时省略会把行数撑乱。
	public static string Retrying(int attempt, int maxAttempts) =>
		maxAttempts > 0 ? $"正在自动重试 {attempt}/{maxAttempts}" : $"正在自动重试（第 {attempt} 次）";
	public static string RetryingIn(int attempt, int maxAttempts, int seconds) =>
		$"{Retrying(attempt, maxAttempts)} · {seconds} 秒后重试";
	public static string RetrySucceeded(int attempt) => $"自动重试成功，共重试 {attempt} 次。";
	public static string RetryFailed(int attempt, int maxAttempts, string? error)
	{
		var count = maxAttempts > 0 ? $"{attempt}/{maxAttempts}" : attempt.ToString();
		var reason = string.IsNullOrWhiteSpace(error) ? string.Empty : $"：{error.Trim()}";
		return $"自动重试失败，已重试 {count} 次{reason}";
	}

	public const string ThinkingActive = "正在思考…";
	public const string ThinkingComplete = "思考过程";
	public static string ThinkingDuration(double milliseconds) => $"思考了 {FormatDuration(milliseconds)}";
	public static string ResponseDuration(double milliseconds) => $"回复耗时 {FormatDuration(milliseconds)}";

	// 错误与提示
	public static string StartupFailed(string reason) => $"启动失败：{reason}";
	public static string OpenSessionFailed(string reason) => $"无法打开会话：{reason}";
	public static string StartSessionFailed(string reason) => $"无法开始会话：{reason}";
	// 打开长会话时的加载提示：解析整份 JSONL 要上百毫秒到数秒，必须让 UI 有话可说。
	// 提示与错误都显示在会话面板中央的加载卡片上，不进横幅。
	public static string OpeningSession(string name) => $"正在打开会话「{name}」…";
	public static string OpeningSessionProgress(string name, int percent, int lines) =>
		$"正在读取「{name}」{percent}%（{lines} 行）";
	public static string OpeningSessionLines(int lines) => $"正在读取 {lines} 行…";
	public const string PreparingSession = "正在准备会话…";
	public const string RenamingSession = "正在保存会话名称…";
	public const string OpenSessionFailedTitle = "打开会话失败";
	public const string RenameSessionFailedTitle = "保存会话名称失败";
	public const string AnotherInstance = "该目录已经打开了一个窗口。";
	public static string NoSuchDirectory(string path) => $"目录不存在：{path}";
	public static string WindowStartFailed(string reason) => $"无法打开窗口：{reason}";

	// 自检
	public const string SelfCheckTitle = "PiWeft Desktop 自检";
	public const string SelfCheckCwd = "工作目录";
	public const string SelfCheckAgentDir = "agent 目录";
	public const string SelfCheckModel = "模型";
	public const string SelfCheckTools = "工具";
	public const string SelfCheckModels = "可用模型";
	public const string SelfCheckSessions = "本目录会话";
	public const string SelfCheckOk = "结果：正常";
	public static string SelfCheckFailed(string reason) => $"环境装配失败：{reason}";
}

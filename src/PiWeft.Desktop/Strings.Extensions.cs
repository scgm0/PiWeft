namespace PiWeft.Desktop;

public static partial class Strings
{
	public const string SettingsExtensions = "扩展";
	public const string SettingsBuiltinExtensions = "Pi 内置扩展";
	public const string SettingsBuiltinExtensionsHint =
		"Pi 随 CLI 分发，默认加载的内置扩展。开关写入全局 settings.json 的 extensions（builtin: 条目），与命令行 pi config 等价；项目规则仍可覆盖，改动在下次新建会话或重启后生效。";
	public const string SettingsDesktopExtensions = "桌面内置扩展";
	public const string SettingsDesktopExtensionsHint =
		"PiDeck 随桌面分发的内置扩展，本端口由 C# 原生实现，随应用提供，不能单独关闭。";
	public const string SettingsDesktopExtensionBadge = "内置";
	public const string SettingsDesktopExtensionNative = "原生实现 · 随应用提供";
	public const string SettingsInstalledExtensions = "已安装扩展";
	public const string SettingsInstalledExtensionsHint =
		"按 pi 约定发现的全局与项目扩展。开关写入全局 settings.json 的 extensions（+/- 规则）；项目规则仍可覆盖。失败或需要转译的扩展会写出原因。";
	public const string SettingsExtensionsEnabled = "已启用";
	public const string SettingsExtensionsDisabled = "已停用";
	public const string SettingsExtensionsUnavailable = "不可用";
	public const string SettingsExtensionsEmpty = "没有发现扩展。把 .js 文件放进 ~/.pi/agent/extensions 或项目的 .pi/extensions。";

	public const string SettingsExtensionsEmptyTitle = "没有发现扩展";

	public const string SettingsExtensionsEmptyHint = "把 .js 文件放进 ~/.pi/agent/extensions 或项目的 .pi/extensions。";
	public const string SettingsExtensionsRestart = "改动在下次新建会话或重启后生效。";
	public const string SettingsExtensionsRefresh = "刷新";
	public const string SettingsExtensionsSaved = "扩展开关已保存。";
	public const string SettingsExtensionDiagnostics = "扩展诊断";
	public const string SettingsExtensionDiagnosticsHint =
		"本次运行中扩展加载与处理器失败的记录。不作对话内容，模型看不到；清空只影响这张列表。";
	public const string SettingsExtensionDiagnosticsEmpty = "没有扩展诊断。";
	public const string SettingsExtensionDiagnosticsClear = "清空";
	public static string ExtensionDiagnosticsReported(int count) => $"有 {count} 条扩展诊断，在设置的扩展页可以查看。";

	public const string SettingsBuiltinMcpHint = "内置 MCP：读取 mcp.json 并把服务器工具提供给模型。";
	public const string SettingsBuiltinLlamaHint = "本地 llama.cpp provider 支持。";
	public const string SettingsBuiltinCodemodeHint = "codemode 脚本工具；MCP 默认 exposure 依赖它。";
	public const string SettingsBuiltinToolSearchHint = "tool_search 工具；deferred exposure 的服务器依赖它。";
	public const string SettingsBuiltinSubagentHint = "delegate 系列工具：把任务交给子代理，最终回复回到父会话。";
	public const string SettingsBuiltinContextFoldHint = "上下文折叠：模型自己把已消费的区间压成可还原的摘要块，compress / decompress / search_context / acp_status 四个工具。";
	public const string SettingsBuiltinComputerHint = "桌面操作：读屏幕截图与 Linux 无障碍元素树，把点击、键入、滚动注入真实桌面。默认关，打开后才有 computer_read 与 computer_act。";
	public const string SettingsBuiltinBrowserHint = "浏览器：启动一个独立 profile 的 Chrome，用 CDP 把页面读成带 ref 的无障碍树，或截图。默认关，打开后才有 browser_read。";
	public const string SettingsImagesGroup = "图片";

	public const string SettingsImagesGroupHint = "进上下文前怎么处理图片。请求体太大时，最旧的几张写到 agent 目录的 attachments 下，上下文只留路径。";

	public const string SettingsImagesAutoResize = "按模型上限缩放转码";

	public const string SettingsImagesAutoResizeHint = "关掉后仍把 AVIF/HEIC 转成 PNG，尺寸与编码原样发送。";

	public const string SettingsImagesBlock = "禁止图片进上下文";

	public const string SettingsImagesBlockHint = "打开后所有图片换成一句括注，包括历史里已有的。";

	public const string SettingsImagesMaxRequestKb = "请求体图片上限（KB）";

	public const string SettingsImagesRanges = "上限范围 256–262144 KB（256 KB 到 256 MB）。超出的图按从旧到新的顺序落盘，路径写进上下文。";

	public const string SettingsBrowserGroup = "浏览器";
	public const string SettingsBrowserGroupHint = "builtin:browser-user 的启动参数与各项上限，写进 settings.json 的 browser。留空回到默认值，改动在下次新建会话生效。";
	public const string SettingsBrowserLaunch = "启动";
	public const string SettingsBrowserExecutable = "可执行文件";
	public const string SettingsBrowserExecutableHint = "留空则自动探测 Chrome / Chromium / Edge / Brave；填绝对路径就用指定的浏览器。";
	public const string SettingsBrowserExecutableMissing = "没有探测到浏览器，请填写路径。";
	public const string SettingsBrowserProfile = "profile 目录";
	public const string SettingsBrowserProfilePlaceholder = "默认放在 agent 目录下的 browser-profile";
	public const string SettingsBrowserHeadless = "无头运行";
	public const string SettingsBrowserHeadlessHint = "关掉会弹出浏览器窗口，方便看它到底在点什么。";
	public const string SettingsBrowserIsolated = "每个会话独立浏览器";
	public const string SettingsBrowserIsolatedHint = "关：会话共用一个浏览器、各占一个标签页，登录态通用。开：每个会话一份 profile，能同时维持两套登录态，但不再共享登录。";
	public const string SettingsBrowserViewportWidth = "视口宽";
	public const string SettingsBrowserViewportHeight = "视口高";
	public const string SettingsBrowserViewport = "视口";
	public const string SettingsBrowserSnapshot = "快照";
	public const string SettingsBrowserScreenshot = "截图";
	public const string SettingsBrowserTimeouts = "超时";
	public const string SettingsBrowserMaxElements = "元素上限";
	public const string SettingsBrowserMaxChars = "字符上限";
	public const string SettingsBrowserMaxName = "无障碍名长度";
	public const string SettingsBrowserQuality = "截图质量";
	public const string SettingsBrowserPngKb = "PNG 阈值 (KB)";
	public const string SettingsBrowserNavigateSeconds = "导航超时 (秒)";
	public const string SettingsBrowserActionSeconds = "动作超时 (秒)";
	public const string SettingsBrowserLaunchSeconds = "启动超时 (秒)";
	public const string SettingsComputerGroup = "桌面操作";

	public const string SettingsComputerGroupHint = "computer_read 与 computer_act 的截图尺寸、动作等待与无障碍树预算。默认值适合大多数机器。";

	public const string SettingsComputerCapture = "截图与动作";

	public const string SettingsComputerMaxLongEdge = "长边像素";

	public const string SettingsComputerSettleMs = "动作后等待（毫秒）";

	public const string SettingsComputerActionSeconds = "动作超时（秒）";

	public const string SettingsComputerPngKb = "PNG 超过多少 KB 改发 JPEG";

	public const string SettingsComputerQuality = "JPEG 质量";

	public const string SettingsComputerTree = "无障碍树";

	public const string SettingsComputerTreeMaxNodes = "总节点上限";

	public const string SettingsComputerTreePerAppNodes = "每应用节点";

	public const string SettingsComputerTreeMaxDepth = "最大深度";

	public const string SettingsComputerTreeMaxChars = "文本字符上限";

	public const string SettingsComputerTreeBudgetSeconds = "抓取预算（秒）";

	public const string SettingsComputerRanges = "长边 320–7680（实际还会跟模型图片上限取小）；每应用节点不超过总上限才生效。超出范围会拒绝保存，清空则回到默认值。";

	public const string SettingsBrowserRanges = "超出范围会拒绝保存；清空则回到默认值。截图质量 1–100，PNG 阈值 16–65536 KB。";
	public static string SettingsBrowserRangeError(string label) => $"{label}超出允许范围。";

	public const string DesktopExtensionRequestSizeRecovery =
		"请求体超限自动恢复：识别网关 413/请求体过大错误，允许临时切换大上限模型压缩，解除无法发送的死锁。";
	public const string DesktopExtensionAskQuestion =
		"统一提问卡片：单选、多选、确认与输入，多问题时以 Tab 展开，支持自定义输入。";
	public const string DesktopExtensionGoalMode =
		"目标模式：围绕一条目标自动续轮，直到完成、阻塞、暂停或到达轮次上限。";
	public const string DesktopExtensionLinkedSessions =
		"关联会话：开一个完整后台会话做独立任务，每轮结束回报父会话。";
	public const string DesktopExtensionModelTrace =
		"模型请求快照：按 PIDECK_MODEL_TRACE_URL 把请求体与响应头回送给宿主，用于调试。";
	public const string DesktopExtensionSessionTitle =
		"首轮自动命名：PIDECK_AUTO_SESSION_TITLE 为 1 时，首轮结束后给空白会话起标题。";
	public const string DesktopExtensionSubagents =
		"子代理委派：delegate 系列工具，异步子会话跑完把结果回报父会话。";
	public const string DesktopExtensionNulRedirectFix =
		"NUL 重定向修复：把 Windows 的 > nul 改写为 /dev/null，避免 Git Bash 产生删不掉的 nul 文件。";
	public const string DesktopExtensionPlanMode =
		"计划模式：只读探索并产出编号计划，确认后恢复写工具，[DONE:n] 驱动进度。";
	public const string DesktopExtensionRetryNoBody =
		"瞬态错误重试：网关空响应、400/413 等落在 pi 默认名单外的错误按可重试处理。";
	public const string DesktopExtensionSecurityGate =
		"安全门：按策略在工具调用前拦截或确认危险操作。";
	public const string DesktopExtensionTodo =
		"分支级待办：工作计划的增删改查与 widget 展示。";
	public const string DesktopExtensionTrashGuard =
		"回收站守卫：删除前把字面量目标复制进系统回收站，删除照常放行。";

	public const string McpBuiltinDisabled = "内置扩展 mcp 已在 settings.extensions 中停用；未连接 MCP 服务器。";
	public const string McpDisabledByFlag = "命令行参数停用了 MCP；未连接服务器。";

	public static string SettingsExtensionsFile(string path) => "配置文件：" + path;

	public static string SettingsExtensionsFailed(string reason) => "扩展开关保存失败：" + reason;
}

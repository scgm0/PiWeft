namespace PiWeft.Desktop;

public static partial class Strings
{
	public const string ReadingSettings = "阅读与输入";
	public const string ChatFontSize = "正文与输入字号";
	public const string ReadingWidth = "阅读区域宽度";
	public const string ReadingCompact = "紧凑";
	public const string ReadingWidthStandard = "标准";
	public const string ReadingComfortable = "舒适";
	public const string ReadingWide = "宽屏";
	public const string ChatLineHeight = "正文行距";
	public const string ReadingLineDefault = "标准";
	public const string ReadingLineRelaxed = "宽松";
	public const string ReadingLineLoose = "最宽";
	public const string ReadingSample = "清晰的正文与统计信息，让长时间阅读更轻松。";
	public const string StatisticsOverview = "概览";
	public const string StatisticsDetails = "明细";
	public const string StatisticsContext = "上下文";
	public const string ToggleSidebar = "展开 / 收起项目侧栏";

	public const string OpenRightPanel = "打开右侧边栏";
	public const string CloseRightPanel = "关闭右侧边栏";
	public const string RightPanelTooNarrow = "窗口太窄，右侧面板会把对话区挤得没法读。先收起侧栏或加宽窗口。";
	public const string RightPanelAutoClosed = "窗口太窄，已收起右侧面板。收起侧栏或加宽窗口后可再次打开。";
	public const string RightPanel = "右侧边栏";
	public const string SessionList = "项目";
	public const string SettingsHint = "管理外观、快捷键和运行环境；模型与认证在配置管理中。";
	public const string SettingsClose = "关闭设置";
	public const string AppearanceHint = "选择适合当前环境的明暗模式，立即生效。";
	public const string NavigationGroup = "工作区";
	public const string SettingsGroupGeneral = "通用";
	public const string SettingsGroupRuntime = "运行";
	public const string ConfigurationGroup = "配置文件";
	public const string MaintenanceGroup = "维护";
	public const string ConfigPath = "配置文件";
	public const string ConfigDefaults = "默认供应商与模型";
	public const string ConfigBehavior = "通用行为";
	public const string ConfigDefaultsHint = "留空时自动选择；项目配置中留空则继承全局设置。";
	public const string ConfigBehaviorHint = "控制新会话的思考级别、自动压缩和失败重试。";
	public const string ConfigMcpEmpty = "还没有 MCP 服务器";

	public const string McpAuthorize = "授权";

	public const string McpReauthorize = "重新授权";

	public const string McpSignout = "清除凭据";

	public const string McpAuthorized = "已授权";

	public const string McpTokenExpired = "令牌已过期";

	public const string McpNotAuthorized = "未授权";

	public static string McpAuthorizing(string name) => $"正在为 {name} 授权…";

	public static string McpAuthorizedDone(string name) => name + " 已授权。";

	public static string McpSignedOut(string name) => "已清除 " + name + " 的凭据。";

	public static string McpBrowserFailed(string url) => "打不开浏览器，请手动访问：" + url;
	public const string ConfigMcpHint = "添加 stdio 或 HTTP 服务，为 Agent 扩展工具。保存后重启生效。";
	public const string ConfigCredentialsHint = "API Key 保存在本机；已有凭据仅显示供应商和认证类型。";
	public const string ToolExpandHint = "展开查看参数、输出或差异";

	// 侧栏「对话 | 项目」双视图与行级菜单。
	public const string SidebarTabChats = "对话";
	public const string SidebarTabProjects = "项目";

	// 空态拆成标题与说明两行：整句在窄侧栏里会从逗号处折行，标点落到下一行行首。
	public const string ChatsEmptyTitle = "还没有对话";
	public const string ChatsEmptyHint = "不属于任何项目的聊天放这里。\n点「新建会话」开始一个。";
	public static string ChatWorkspaceFailed(string reason) => $"无法使用聊天目录：{reason}";
	public const string AddProject = "添加项目";
	public const string ProjectsEmptyTitle = "还没有项目";
	public const string ProjectsEmptyHint = "点上方「添加项目」选一个文件夹，\n之后可在它下面新建会话。";
	public static string ProjectAdded(string name) => $"项目已添加：{name}";
	public const string ProjectChatWorkspace = "聊天目录属于「对话」分段，不能添加为项目。";
	public static string ProjectRemoveFailed(string reason) => $"移除项目失败：{reason}";
	public const string SessionMenuRename = "重命名会话";
	public const string SessionMenuArchive = "归档会话";
	public const string SessionMenuPin = "置顶会话";
	public const string SessionMenuUnpin = "取消置顶";
	public const string SessionMenuReveal = "打开所在文件夹";
	public const string ProjectMenuRemove = "移除";
	public const string ProjectMenuReveal = "在文件管理器中打开";
	public const string ProjectMenuNewSession = "新建会话";

	/// 项目行右缘的常显「+」：悬停才出现会让用户在选加号时误点其他入口。
	public static string ProjectNewSession(string name) => $"在「{name}」新建会话";
	public const string ProjectMenuPin = "置顶项目";
	public const string ProjectMenuUnpin = "取消置顶";
	public static string ProjectPinned(string name) => $"已置顶项目「{name}」。";
	public static string ProjectUnpinned(string name) => $"已取消置顶项目「{name}」。";
	public static string ProjectSessions(int count) => $"{count} 个会话";

	/// 项目行右侧的写入数用短写法：右侧单列放不下「个」。
	public static string ProjectWritingShort(int count) => $"{count} 在写";

	// 侧栏行的时间：只到「刚发生 / 几分钟 / 几小时 / 几天 / 几个月」，
	// 不带「前」也不带日期。固定宽度的右侧单列里，日期会把标题挤掉一截。
	public static string SidebarTimeMinutes(int minutes) => $"{minutes} 分钟";
	public static string SidebarTimeHours(int hours) => $"{hours} 小时";
	public static string SidebarTimeDays(int days) => $"{days} 天";
	public static string SidebarTimeMonths(int months) => $"{months} 个月";
	public const string SidebarGit = "Git";
	public const string MoreActions = "更多操作";
	public const string SessionArchived = "会话已归档（可在会话目录的 .trash 里找回）";
	public const string ProjectRemoved = "已从列表移除该项目（会话文件保留在磁盘上）";
}

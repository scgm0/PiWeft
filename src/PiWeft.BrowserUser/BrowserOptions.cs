namespace PiWeft.BrowserUser;

/// 浏览器的启动与预算参数。
/// <para>
/// 快照预算按实测定：四个真实页面（example.com / Hacker News / MDN / GitHub）的完整
/// AX 树是 659–885 行、27k–33k 字符，约 9k token。所以元素上限取 2000、字符上限取 48k，
/// 留出约 1.5 倍余量，比 PiDeck 的 200 宽松一个档——它那条 200 限制的是页面内 DOM 扫描
/// 预算（算包围盒、画 overlay），不是 token 预算，AX 树用不着那么紧。
/// </para>
/// <para>
/// 截图不缩放：视口就是 1280×800、DPR=1，拍出来即所见。默认 PNG（无损，小字不糊），
/// 超过 <see cref="ScreenshotMaxPngBytes"/> 才回退到 JPEG q90。图片 token 按像素算，
/// 与格式无关，所以选格式只看体量与保真，不看 token。
/// </para>
/// <para>
/// 这里的默认值只是兜底：会话从 <c>settings.browser</c> 构造参数，用户改过的值覆盖它们。
/// 默认值两边要一致，改一处就要同步 <c>BrowserSettings</c>（桌面设置页的范围校验也读那里）。
/// </para>
public sealed record BrowserOptions
{
	/// <summary>Chrome/Chromium/Edge 可执行文件；空则由 <see cref="ChromeLocator"/> 探测。</summary>
	public string? ExecutablePath { get; init; }

	/// <summary>独立 profile 目录。Chrome 136 起默认 profile 拒绝开调试端口，必须给一个。</summary>
	public string? UserDataDir { get; init; }

	public bool Headless { get; init; } = true;

	public int ViewportWidth { get; init; } = 1280;

	public int ViewportHeight { get; init; } = 800;

	/// <summary>一次快照最多回给模型的元素数。实测最大完整树 885 行。</summary>
	public int MaxSnapshotElements { get; init; } = 2_000;

	/// <summary>快照文本预算，真正的上限（约 12k token）。元素闸在长页面上通常先触发。</summary>
	public int MaxSnapshotChars { get; init; } = 48_000;

	/// <summary>快照里单个 accessible name 的字符上限。StaticText 的名字就是正文。</summary>
	public int MaxNameChars { get; init; } = 200;

	public int NavigateTimeoutMs { get; init; } = 30_000;

	public int ActionTimeoutMs { get; init; } = 20_000;

	/// <summary>回退到 JPEG 时用的质量。</summary>
	public int ScreenshotQuality { get; init; } = 90;

	/// <summary>
	/// PNG 超过这个字节数就改用 JPEG 重拍。实测：文本/UI 页 PNG 是 JPEG q90 的 0.78–1.22 倍，
	/// 照片页是 6.67 倍（1570K vs 235K）。512K 让文本页走无损、图片密集页走有损。
	/// </summary>
	public int ScreenshotMaxPngBytes { get; init; } = 512 * 1024;

	/// <summary>启动后等 DevToolsActivePort 出现的上限。</summary>
	public int LaunchTimeoutMs { get; init; } = 20_000;

	/// <summary>
	/// 只读环境变量构造，用于没有会话设置的地方（测试、脚本）。设置文件在场的路径走
	/// 「先按设置构造，再叠 <see cref="WithEnvironmentOverrides"/>」。
	/// </summary>
	public static BrowserOptions FromEnvironment(string? defaultUserDataDir = null) =>
		new BrowserOptions { UserDataDir = defaultUserDataDir }.WithEnvironmentOverrides();

	/// <summary>
	/// 环境变量是临时调试入口，优先级高于设置文件：<c>PI_BROWSER_CHROME</c>、
	/// <c>PI_BROWSER_USER_DATA_DIR</c>、<c>PI_BROWSER_HEADLESS</c>。
	/// </summary>
	public BrowserOptions WithEnvironmentOverrides() => this with
	{
		ExecutablePath = Trimmed(Environment.GetEnvironmentVariable("PI_BROWSER_CHROME")) ?? ExecutablePath,
		UserDataDir = Trimmed(Environment.GetEnvironmentVariable("PI_BROWSER_USER_DATA_DIR")) ?? UserDataDir,
		Headless = Flag(Environment.GetEnvironmentVariable("PI_BROWSER_HEADLESS")) ?? Headless,
	};

	private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

	// 不用 ToLowerInvariant 再 switch：规范化大小写会让 "TRUE" 这类输入被误读，比较本身忽略大小写更直接。
	private static bool? Flag(string? value)
	{
		var text = Trimmed(value);
		if (text is null)
		{
			return null;
		}

		if (bool.TryParse(text, out var flag))
		{
			return flag;
		}

		if (text.Equals("1", StringComparison.Ordinal) || text.Equals("yes", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		return text.Equals("0", StringComparison.Ordinal) || text.Equals("no", StringComparison.OrdinalIgnoreCase)
			? false
			: null;
	}
}

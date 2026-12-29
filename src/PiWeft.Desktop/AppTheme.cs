using Aprillz.MewUI;

namespace PiWeft.Desktop;

/// 桌面端的视觉常量：颜色转发到 <see cref="AppPalette"/>（按当前主题解析），尺寸是固定值。
/// 颜色在这里读取是**即时**的：界面里长期存在的容器应该用 <see cref="AppStyles"/> 的命名样式，
/// 让 MewUI 在主题变化时重新解析（不必重建界面）；这里的属性适合构建瞬间就要定色的内容，
/// 例如消息气泡、图标与语法高亮。
public static class AppTheme
{
	/// 是否使用浅色配色。应用运行期间读取当前生效的主题（因此运行时切换主题后重新取色即可跟随）；
	/// 启动之前只有偏好可用，此时退回 <see cref="ThemeManager.Default"/>。
	private static bool IsLight => Application.IsRunning
		? !Application.Current.Theme.IsDark
		: ThemeManager.Default == ThemeVariant.Light;

	public static bool IsLightTheme => IsLight;

	private static AppPalette? _customLight;
	private static AppPalette? _customDark;

	/// 应用自定义主题配色（两个方向都可为空）。传 null 恢复内建深浅配色。
	/// 命名样式通过 <see cref="For"/> 解析颜色，因此换肤不需要重建界面。
	public static void UseCustomPalette(AppPalette? light, AppPalette? dark)
	{
		_customLight = light;
		_customDark = dark;
	}

	public static AppPalette For(Theme theme) => theme.IsDark
		? _customDark ?? AppPalette.Dark
		: _customLight ?? AppPalette.Light;

	public static ThemeSeed Seed(AppPalette palette) => new()
	{
		WindowBackground = palette.WindowBackground,
		WindowText = palette.TextPrimary,
		ControlBackground = palette.CardBackground,
		ButtonFace = palette.CardBackgroundAlt,
		ButtonDisabledBackground = palette.HoverBackground,
		Error = palette.Error,
	};

	public static AppPalette Current => IsLight
		? _customLight ?? AppPalette.Light
		: _customDark ?? AppPalette.Dark;

	public static Color WindowBackground => Current.WindowBackground;

	public static Color SidebarBackground => Current.SidebarBackground;

	public static Color CardBackground => Current.CardBackground;

	public static Color CardBackgroundAlt => Current.CardBackgroundAlt;

	public static Color HoverBackground => Current.HoverBackground;

	public static Color CodeBackground => Current.CodeBackground;

	public static Color CodeText => Current.CodeText;

	public static Color TerminalBackground => Current.TerminalBackground;

	public static Color TerminalForeground => Current.TerminalForeground;

	public static Color TerminalBorder => Current.TerminalBorder;

	public static Color TerminalSelection => Current.TerminalSelection;

	public static Color TerminalCursor => Current.TerminalCursor;

	public static Color TerminalLink => Current.TerminalLink;

	public static Color TextPrimary => Current.TextPrimary;

	public static Color TextMuted => Current.TextMuted;

	public static Color TextSubtle => Current.TextSubtle;

	public static Color TextFaint => Current.TextFaint;

	public static Color TextOnAccent => Current.TextOnAccent;

	public static Color Accent => Current.Accent;

	public static Color AccentSoft => Current.AccentSoft;

	public static Color Border => Current.Border;

	public static Color BorderSubtle => Current.BorderSubtle;

	public static Color Error => Current.Error;

	public static Color Success => Current.Success;

	public static Color Warning => Current.Warning;

	public static Color Info => Current.Info;

	public static Color Thinking => Current.Thinking;

	public static Color Transparent => Current.Transparent;

	/// 浮层遮罩：深浅主题同档，遮罩底下是界面自身而不是壁纸。
	internal static Color Scrim(ScrimStrength strength) => strength switch
	{
		ScrimStrength.None => Transparent,
		ScrimStrength.Light => new Color(0x60, 0x00, 0x00, 0x00),
		ScrimStrength.Regular => new Color(0x80, 0x00, 0x00, 0x00),
		ScrimStrength.Strong => new Color(0x9a, 0x00, 0x00, 0x00),
		_ => new Color(0xE0, 0x00, 0x00, 0x00),
	};

	// 「织机」形制（DESIGN.md）：小圆角，表面靠色阶与发丝线区分，最大圆角 10。
	public const double RadiusXs = 4;
	public const double RadiusSm = 6;
	public const double RadiusMd = 8;
	public const double RadiusLg = 10;
	public const double RadiusXl = 10;

	public const double ThreadWidth = 2;

	public const double Space1 = 4;
	public const double Space2 = 8;
	public const double Space3 = 12;
	public const double Space4 = 16;
	public const double Space6 = 24;

	/// <summary>滚动条命中区宽度。卡内滚动体让出这一段，滚动条不压内容，左右边距也保持一致。</summary>
	public static readonly double ScrollBarSlot = ThemeMetrics.Default.ScrollBarHitThickness;

	public const double ControlHeightSm = 28;
	public const double ControlHeightMd = 32;
	public const double ControlHeightLg = 36;

	public const double SidebarWidth = 280;
	public const double ComposerHeight = 64;
	/// 输入框随内容增高的上限；超过后内部滚动（与 PiDeck / deepseek-harness 的 336 同值）。
	public const double ComposerMaxHeight = 336;

	/// 右侧功能面板的默认宽度与可拖拽范围：面板页签与窗口按钮共用标题栏那一行，
	/// 所以下限要留出「三段页签 + 窗口按钮」的宽度；对话区保底见下方。
	public const double RightPanelWidth = 420;
	public const double RightPanelMinWidth = 360;
	public const double RightPanelMaxWidth = 720;

	public const double MinChatWidth = 480;

	public const double TerminalDockHeight = 260;
	public const double TerminalDockMinHeight = 140;
	public const double TerminalDockMaxHeight = 640;

	public const double TitleBarHeight = 40;

	public const double TitleBarButtonWidth = 46;
	public static double MessageMaxWidth => ReadingPreferences.Width;

	// 正文对齐 PiDeck 16px；辅助信息提高一档，避免大屏过小。
	public const double FontSizeMicro = 12;
	public const double FontSizeCaption = 13;
	public const double FontSizeControl = 14;
	public static double FontSizeChat => ReadingPreferences.FontSize;

	/// <summary>过程层与展开文本字号：max(14, 会话正文 - 2)。</summary>
	public static double FontSizeChatRow => Math.Max(14, ReadingPreferences.FontSize - 2);

	/// <summary>过程细节字号，当前与过程主行统一。</summary>
	public static double FontSizeChatDetail => FontSizeChatRow;

	public const double FontSizeTitle = 17;
	public const double FontSizeBrand = 18;

	public static string MonoFont => AppFonts.Mono;
}

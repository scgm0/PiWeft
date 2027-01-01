using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 命名样式表：界面里长期存在的容器与文本用它上色，颜色由 <see cref="Setter.Create{T}"/> 从主题解析。
/// 切换主题时 MewUI 会重新解析样式并重绘，不需要重建界面；官方示例也是这个做法。
/// 只给跟随主题的颜色定义样式；字号、内边距等静态值写在构建代码里。
/// 消息气泡和工具卡片同样使用命名样式，换肤保留正文控件与 Markdown。
public static class AppStyles
{
	// 容器
	public const string Window = "pi-window";
	public const string FramedWindow = "pi-window-framed";
	public const string FramedSidebar = "pi-sidebar-framed";
	public const string TextInput = "pi-text-input";
	public const string TextInputLine = "pi-text-input-line";
	public const string Sidebar = "pi-sidebar";
	public const string Panel = "pi-panel";
	public const string RightPanelHeader = "pi-right-panel-header";
	public const string Card = "pi-card";
	public const string CardMuted = "pi-card-muted";
	public const string PopupCard = "pi-popup-card";

	public const string RightPanel = "pi-right-panel";

	public const string TerminalDock = "pi-terminal-dock";

	public const string UserMessage = "pi-message-user";
	public const string ToolMessage = "pi-message-tool";
	public const string ToolError = "pi-message-tool-error";
	public const string Code = "pi-code";
	public const string Terminal = "pi-terminal";
	public const string Composer = "pi-composer";
	public const string SelectedRow = "pi-row-selected";

	// 弹窗（设置 / 配置管理）：窗口级浮层里的整块界面。
	public const string Dialog = "pi-dialog";
	public const string DialogHeader = "pi-dialog-header";
	public const string DialogNav = "pi-dialog-nav";
	public const string DialogContent = "pi-dialog-content";

	public const string CardHeader = "pi-card-header";

	public const string SegmentTrack = "pi-segment-track";
	public const string SegmentButton = "pi-segment-button";
	public const string SegmentButtonActive = "pi-segment-button-active";

	// 窗框（自定义标题栏）
	public const string TitleBarSidebar = "pi-title-bar-sidebar";
	public const string TitleBarMain = "pi-title-bar-main";
	public const string TitleBarSeparator = "pi-title-bar-separator";
	public const string TitleBarButton = "pi-title-bar-button";
	public const string TitleBarIconButton = "pi-title-bar-icon";

	public const string TitleBarIconButtonActive = "pi-title-bar-icon-active";
	public const string TitleBarCloseButton = "pi-title-bar-close";
	public const string TitleBarTab = "pi-title-bar-tab";
	public const string TitleBarTabActive = "pi-title-bar-tab-active";
	public const string TitleBarTabClose = "pi-title-bar-tab-close";
	public const string WindowFrame = "pi-window-frame";

	/// 与 <see cref="Card"/> 同色但目标是 <see cref="Button"/> 的版本。
	/// 样式是按控件类型校验的：把 Border 的样式套到 Button 上会在运行时抛异常，
	/// 所以可点击的卡片必须用这一组。
	public const string CardButton = "pi-button-card";

	public const string CardMutedButton = "pi-button-card-muted";

	/// 轮末文件 chip：浅底色、悬停提亮文字；点击打开该文件的 diff。
	public const string ChangedFileChip = "pi-button-file-chip";
	/// chip 行尾的 +N / 收起：透明底 + 发丝描边，与文件 chip 区分。
	public const string ChangedFilesMore = "pi-button-file-more";

	// 文本
	public const string TextPrimary = "pi-text-primary";
	public const string TextMuted = "pi-text-muted";
	public const string TextSubtle = "pi-text-subtle";
	public const string TextFaint = "pi-text-faint";
	public const string AccentText = "pi-text-accent";
	public const string OnAccentText = "pi-text-on-accent";

	// 按钮
	public const string PrimaryButton = "pi-button-primary";

	/// 主按钮旁的展开段：与主按钮共用强调色底，禁用时只压暗图标，不换成一块深灰。
	public const string AccentSegmentButton = "pi-button-accent-segment";

	/// 发送键：主按钮的强调底，悬停与按下都不变色。
	public const string SendButton = "pi-button-send";

	/// 发送键右侧的展开段：与发送键拼成同一块，同样不随悬停变化。
	public const string SendSegmentButton = "pi-button-send-segment";

	/// 页脚一类的安静入口：可点，但没有悬停底色。
	public const string QuietButton = "pi-button-quiet";
	public const string CodeButton = "pi-button-code";
	public const string GhostButton = "pi-button-ghost";
	public const string SelectedButton = "pi-button-selected";

	// 文本角色（记在 TextBlock.Tag 上，换主题时遍历刷新）
	public const string RolePrimary = "primary";
	public const string RoleMuted = "muted";
	public const string RoleSubtle = "subtle";
	public const string RoleFaint = "faint";
	public const string RoleAccent = "accent";
	public const string RoleOnAccent = "on-accent";
	public const string RoleInfo = "info";
	public const string RoleThinking = "thinking";
	public const string RoleError = "error";
	public const string RoleSuccess = "success";
	public const string RoleWarning = "warning";

	public static Color ColorForRole(string role) => ColorForRole(AppTheme.Current, role);

	/// 按回调传入的主题解析角色颜色；主题回调里不能用当前全局主题取色。
	public static Color ColorForRole(Theme theme, string role) => ColorForRole(AppTheme.For(theme), role);

	private static Color ColorForRole(AppPalette palette, string role) => role switch
	{
		RolePrimary => palette.TextPrimary,
		RoleMuted => palette.TextMuted,
		RoleSubtle => palette.TextSubtle,
		RoleFaint => palette.TextFaint,
		RoleAccent => palette.Accent,
		RoleOnAccent => palette.TextOnAccent,
		RoleInfo => palette.Info,
		RoleThinking => palette.Thinking,
		RoleError => palette.Error,
		RoleSuccess => palette.Success,
		RoleWarning => palette.Warning,
		_ => palette.TextPrimary,
	};

	/// 换肤后重建文本视图，并显式失效排布。
	/// MewUI 的 <c>MultiLineTextBox</c> 换肤重建视图时只调用 <c>InvalidateMeasure</c>；
	/// 控件此前已被标成测量失效时（换肤广播通常如此），这次调用提前返回，排布标记不会重新置位。
	/// 外层横向 ScrollViewer 以无限宽测量，新视图的视口宽度停在 0，<c>TextViewLayout</c>
	/// 不物化任何行，代码块与差异文本只剩背景。这里补一次排布失效，
	/// 让 ArrangeContent 把真实宽度写回视口后再绘制。
	public static void RefreshTextView(MultiLineTextBox view)
	{
		view.InvalidateTextView();
		view.InvalidateArrange();
	}

	/// 遍历子树，把带角色标记的文本重新上色。换主题时调用，只改颜色，
	/// 不重建控件、不重解析 Markdown。
	public static void ApplyTextColors(Element root)
	{
		if (root is TextBlock text && text.Tag is string role)
		{
			text.Foreground(ColorForRole(role));
		}
		else if (root is MultiLineTextBox { IsReadOnly: true, Tag: string textRole } message)
		{
			message.Foreground(ColorForRole(textRole));
		}

		if (root is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				ApplyTextColors(child);
				return true;
			});
		}
	}

	private static readonly Style ButtonInteraction = new(typeof(Button))
	{
		Setters = [Setter.Create<CursorType?>(UIElement.CursorProperty, CursorType.Hand)],
		Triggers =
		[
			new StateTrigger
			{
				Exclude = VisualStateFlags.Enabled,
				Setters = [Setter.Create<CursorType?>(UIElement.CursorProperty, CursorType.Arrow)],
			},
		],
	};

	// 键盘焦点不改边框厚度：MewUI 会把边框厚度算进内容内缩，动态加粗会让按钮尺寸跳动。
	// 无边框样式改用焦点底色；已有 1px 边框的样式只换边框色。
	private static StateTrigger CreateFocusFillTrigger(
		Func<Theme, Color> background, Func<Theme, Color> foreground) => new()
	{
		Match = VisualStateFlags.FocusVisible | VisualStateFlags.Enabled,
		Setters =
		[
			Setter.Create(Control.BackgroundProperty, background),
			Setter.Create(Control.ForegroundProperty, foreground),
		],
	};

	private static StateTrigger CreateFocusBorderTrigger(Func<Theme, Color> brush) => new()
	{
		Match = VisualStateFlags.FocusVisible | VisualStateFlags.Enabled,
		Setters = [Setter.Create(Control.BorderBrushProperty, brush)],
	};

	/// 主按钮与发送键共用一份定义：主按钮用透明度做悬停/按下反馈，发送键连这个反馈也不要。
	/// 底色必须写进状态触发器：框架默认样式的悬停/按下色排在应用 setter 之后，
	/// 不写就会把强调底换成深灰，与旁边的分段拼不成一块。
	private static Style CreatePrimaryButtonStyle(bool hoverFeedback)
	{
		var background = (Func<Theme, Color>)(t => AppTheme.For(t).Accent);
		return new Style(typeof(Button))
		{
			BasedOn = ButtonInteraction,
			Transitions = [Transition.Create(UIElement.OpacityProperty)],
			Setters =
			[
				Setter.Create(Control.BackgroundProperty, background),
				Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextOnAccent)),
				Setter.Create(Control.BorderThicknessProperty, 0.0),
				Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
				// 常态不透明度写进样式：悬停/按下触发退出后能可靠回到 1。
				Setter.Create(UIElement.OpacityProperty, 1.0),
			],
			Triggers =
			[
				CreateAccentStateTrigger(VisualStateFlags.Hot, hoverFeedback ? 0.9 : null, background),
				CreateAccentStateTrigger(VisualStateFlags.Pressed, hoverFeedback ? 0.78 : null, background),
				// 禁用态整体变灰，不保留醒目的强调白。
				// 字色取 TextSubtle，不用 TextFaint：底色是 HoverBackground，Faint 在深色主题下
				// 只有 1.5:1 对比，「保存」读不出来；Subtle 仍明确弱于可用态。
				new StateTrigger
				{
					Exclude = VisualStateFlags.Enabled,
					Setters =
					[
						Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
						Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextSubtle)),
					],
				},
				// 强调底与 Accent 同色，边框焦点环看不见；键盘聚焦时切成高对比的中性底。
				CreateFocusFillTrigger(
					(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
					(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
			],
		};
	}

	/// 发送键右侧的展开段。与主按钮同一块强调底色，显隐与圆角由外面切。
	private static Style CreateAccentSegmentStyle(bool hoverFeedback)
	{
		var background = (Func<Theme, Color>)(t => AppTheme.For(t).Accent);
		return new Style(typeof(Button))
		{
			BasedOn = ButtonInteraction,
			Transitions = [Transition.Create(UIElement.OpacityProperty)],
			Setters =
			[
				// 与主按钮同一块强调色底：两段拼起来才是完整的发送按钮。
				Setter.Create(Control.BackgroundProperty, background),
				Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextOnAccent)),
				Setter.Create(Control.BorderThicknessProperty, 0.0),
				Setter.Create(Control.CornerRadiusProperty, 0.0),
				Setter.Create(UIElement.OpacityProperty, 1.0),
			],
			Triggers =
			[
				CreateAccentStateTrigger(VisualStateFlags.Hot, hoverFeedback ? 0.9 : null, background),
				CreateAccentStateTrigger(VisualStateFlags.Pressed, hoverFeedback ? 0.78 : null, background),
				// 禁用只压暗箭头，底色保持强调色，和主按钮仍是同一块。
				// Background 要在触发器里再写一遍：内置默认样式的禁用触发器排在应用 setter 之上。
				new StateTrigger
				{
					Exclude = VisualStateFlags.Enabled,
					Setters =
					[
						Setter.Create(Control.BackgroundProperty, background),
						Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextSubtle)),
					],
				},
				CreateFocusFillTrigger(
					(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
					(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
			],
		};
	}

	/// 悬停/按下触发器：钉住强调底色，可选的透明度就是反馈本身；null 表示这一态不变色也不变淡。
	private static StateTrigger CreateAccentStateTrigger(
		VisualStateFlags state, double? opacity, Func<Theme, Color> background)
	{
		Setter baseFill = Setter.Create(Control.BackgroundProperty, background);
		return new StateTrigger
		{
			Match = state | VisualStateFlags.Enabled,
			Setters = opacity is { } dimmed
				? [baseFill, Setter.Create(UIElement.OpacityProperty, dimmed)]
				: [baseFill],
		};
	}

	/// 幽灵按钮与页脚入口共用一份定义；后者不要悬停底色。
	private static Style CreateGhostButtonStyle(bool hoverFeedback)
	{
		// 底色用「悬停色的零 alpha」，不用 Transparent：黑色全透明到浅灰的插值会经过深灰，
		// 悬停进出时肉眼看到闪一下（MewUI 的 flat 按钮样式也是这么处理的）。
		var background = (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0));
		// 不要反馈时，触发器把常态底色再写一遍，只负责压住框架默认样式的悬停色。
		// 有反馈时，悬停色取「轨道与活动段之间」的一档：深色 #141414→#252525→#2b2b2b，
		// 浅色 #e0e0e0→#f0f0f0→#ffffff。不再和轨道同色，浅色也能看见反馈。
		var hotFill = hoverFeedback
			? (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)
			: background;
		var pressedFill = hoverFeedback
			? (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)
			: background;
		return new Style(typeof(Button))
		{
			BasedOn = ButtonInteraction,
			Transitions = [Transition.Create(UIElement.OpacityProperty)],
			Setters =
			[
				Setter.Create(Control.BackgroundProperty, background),
				Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
				Setter.Create(Control.BorderThicknessProperty, 0.0),
				Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
				// 常态不透明度写进样式：禁用触发退出后能可靠回到 1。
				Setter.Create(UIElement.OpacityProperty, 1.0),
			],
			Triggers =
			[
				new StateTrigger
				{
					Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
					Setters = [Setter.Create(Control.BackgroundProperty, hotFill)],
				},
				new StateTrigger
				{
					Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
					Setters = [Setter.Create(Control.BackgroundProperty, pressedFill)],
				},
				// 禁用只把内容压淡，不铺灰底：工具条里那块灰比待读的模型铭牌更抢眼。
				// Background 要在触发器里再写一遍：内置默认样式的禁用触发器排在应用 setter 之上。
				new StateTrigger
				{
					Exclude = VisualStateFlags.Enabled,
					Setters =
					[
						Setter.Create(Control.BackgroundProperty, background),
						Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
						Setter.Create(UIElement.OpacityProperty, 0.55),
					],
				},
				CreateFocusFillTrigger(
					(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
					(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
			],
		};
	}

	public static StyleSheet Create()
	{
		var sheet = new StyleSheet()
			.With<Button>(ButtonInteraction)
			.With(Window, () => Fill(typeof(Border), p => p.WindowBackground))
			.With(FramedWindow, () => CardStyle(typeof(Border), p => p.WindowBackground))
			.With(FramedSidebar, () => CardStyle(typeof(Border), p => p.SidebarBackground))
			.With(TextInput, () => new Style(typeof(MultiLineTextBox))
			{
				Setters = [Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border))],
			})
			.With(TextInputLine, () => new Style(typeof(TextBox))
			{
				Setters =
				[
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					// 单行输入统一内嵌表面：搜索框、重命名框、分支输入与表单字段是同一类东西。
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
				],
			})
			.With(Sidebar, () => Fill(typeof(Border), p => p.SidebarBackground))
			.With(Panel, () => Fill(typeof(Border), p => p.CardBackground))
			.With(RightPanelHeader, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).SidebarBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 0, 1)),
				]
			})
			.With(Card, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusMd),
				],
			})
			.With(CardMuted, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
				],
			})
			.With(PopupCard, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusMd),
				],
			})
			.With(Composer, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusLg),
				],
			})
			// 用户气泡：内嵌表面 + 一条发丝线，和 PiDeck 一样靠边界与色阶区分，不铺大面积纯色。
			.With(UserMessage, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusMd),
				],
			})
			// 工具调用条：无描边的色调条（图标 + 命令摘要 + 状态），展开后内容再进卡片。
			.With(ToolMessage, () => Fill(typeof(Border), p => p.CardBackground))
			.With(ToolError, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error)),
				],
			})
			.With(Code, () => Fill(typeof(Border), p => p.CodeBackground))
			.With(Terminal, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TerminalBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TerminalBorder)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusMd),
				],
			})
			.With(SelectedRow, () => Fill(typeof(Border), p => p.AccentSoft))
			.With(RightPanel, () => Fill(typeof(Border), p => p.SidebarBackground))
			// 底部终端面板：与主区同色，顶部一条发丝线就是它与对话之间的分界。
			.With(TerminalDock, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).WindowBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 1, 0, 0)),
				]
			})
			// 设置弹窗：浮起表面 + 一条结构线，圆角由调用方给到 Lg（弹窗是唯一的“大”表面）。
			.With(Dialog, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusLg),
					Setter.Create(Border.ClipToBoundsProperty, true),
				]
			})
			// 弹窗头尾都用发丝线分区：标题栏只有一条底边，不铺重背景。
			.With(DialogHeader, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 0, 1)),
				]
			})
			// 弹窗里的导航轨：与主区同属一块表面，但比内容区深一档，右侧一条结构线。
			.With(DialogNav, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).SidebarBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 1, 0)),
				]
			})
			.With(DialogContent, () => Fill(typeof(Border), p => p.WindowBackground))
			.With(CardHeader, () => new Style(typeof(Border))
			{
				Setters =
				[
					// 组头与行线用同一档结构色：卡头线比行线淡会读成两条不同层级的结构。
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 0, 1)),
				]
			})
			// 分段切换：轨道用内嵌表面，活动段用卡片底色 + 结构线浮起。
			.With(SegmentTrack, () => new Style(typeof(Border))
			{
				Setters =
				[
					// 轨道压在导航轨上：深色用比侧栏稍亮的主区底色，浅色用比导航轨暗一档的
					// 结构色，让「轨道 < 悬停 < 活动」的亮度阶梯在两个主题里都成立。
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => t.IsDark
						? AppTheme.For(t).WindowBackground : AppTheme.For(t).Border)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => t.IsDark
						? AppTheme.For(t).BorderSubtle : AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusMd),
				]
			})
			.With(SegmentButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						// 悬停色取「轨道与活动段之间」的一档：深色 #141414→#252525→#2b2b2b，
						// 浅色 #e0e0e0→#f0f0f0→#ffffff。不再和轨道同色，浅色也能看见反馈。
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt))],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft))],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			.With(SegmentButtonActive, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					// 活动段要比轨道明显跳一档：深色用悬停灰、浅色用白底，各带一条结构线。
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => t.IsDark
						? AppTheme.For(t).HoverBackground : AppTheme.For(t).CardBackground)),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => t.IsDark
						? AppTheme.For(t).Border : AppTheme.For(t).BorderSubtle)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft))],
					},
					CreateFocusBorderTrigger((Func<Theme, Color>)(t => AppTheme.For(t).Accent)),
				],
			})
			// 标题栏左右两段：左段与侧栏同色、右段与主区同色，拼成 PiDeck 式的连续窗框。
			.With(TitleBarSidebar, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).SidebarBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 0, 1)),
				],
			})
			.With(TitleBarMain, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).WindowBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).BorderSubtle)),
					Setter.Create(Border.NonUniformBorderThicknessProperty, new Thickness(0, 0, 0, 1)),
				],
			})
			// 无边框窗口没有系统外框：由应用补圆角、可见边界与裁剪；阴影由 ShadowDecorator 负责。
			.With(WindowFrame, () => new Style(typeof(Border))
			{
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).WindowBackground)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusLg),
					Setter.Create(Border.ClipToBoundsProperty, true),
				],
			})
			.With(TitleBarSeparator, () => Fill(typeof(Border), p => p.BorderSubtle))
			// 标题栏图标的悬停块：小圆角，不撑满整行。
			.With(TitleBarIconButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusXs),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			// 开关型标题栏按钮的「已打开」态：与悬停同档的浮起，再加一条强调弱底，
			// 让用户一眼看出右侧面板是从这个键唤醒的、现在正开着。
			.With(TitleBarIconButtonActive, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusXs),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					// 已打开态本来就是 AccentSoft 底，焦点改用卡片底色才看得出变化。
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).CardBackground),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			// 窗口按钮是窗框的一部分，不是正文按钮：直角、等高、悬停才浮起。
			.With(TitleBarButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, 0.0),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			// 关闭键是唯一的语义色窗口按钮：悬停只给极淡的错误色底，不抢正文注意力。
			.With(TitleBarCloseButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, 0.0),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0x2e))),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error)),
						],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0x4a))),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0x3a)),
						(Func<Theme, Color>)(t => AppTheme.For(t).Error)),
				],
			})
			// 页签：非活动态透明、活动态浮起；文字色由 Button 的前景继承给标签。
			.With(TitleBarTab, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			.With(TitleBarTabActive, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			.With(TitleBarTabClose, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextSubtle)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusXs),
					Setter.Create(Control.PaddingProperty, new Thickness(0)),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0x2e))),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Error)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).Error.WithAlpha(0x3a)),
						(Func<Theme, Color>)(t => AppTheme.For(t).Error)),
				],
			})
			.With(CardButton, () => CardStyle(typeof(Button), p => p.CardBackground))
			.With(CardMutedButton, () => CardStyle(typeof(Button), p => p.CardBackgroundAlt))
			.With(TextPrimary, () => Text(p => p.TextPrimary))
			.With(TextMuted, () => Text(p => p.TextMuted))
			.With(TextSubtle, () => Text(p => p.TextSubtle))
			.With(TextFaint, () => Text(p => p.TextFaint))
			.With(AccentText, () => Text(p => p.Accent))
			.With(OnAccentText, () => Text(p => p.TextOnAccent))
			// 深色代码表面（工具输出/diff、图片预览遮罩）上的按钮：前景始终取 CodeText，
			// 悬停是白色低透明度，不跟随浅色主题的 Ghost 底。
			.With(CodeButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText.WithAlpha(0x1a))),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText)),
						],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText.WithAlpha(0x2e))),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CodeText)),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).CodeText.WithAlpha(0x2e)),
						(Func<Theme, Color>)(t => AppTheme.For(t).CodeText)),
				],
			})
			// 轮末文件 chip：底色用内嵌表面，chip 是轮末副产物，亮度低于正文。
			// 悬停时文字提到主色、底色亮一档，与 PiDeck 的 chip 一样靠「变清楚」反馈。
			.With(ChangedFileChip, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextMuted)),
					Setter.Create(Control.BorderThicknessProperty, 0.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusXs),
					Setter.Create(UIElement.OpacityProperty, 1.0),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
						],
					},
					// 已配置的模型 chip 会整个禁用：保留 chip 底色与形状，只压淡内容，
					// 换成框架的禁用灰会在旁边同排 chip 里多出一块异色方块。
					new StateTrigger
					{
						Exclude = VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
							Setter.Create(UIElement.OpacityProperty, 0.6),
						],
					},
					CreateFocusFillTrigger(
						(Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft),
						(Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
				],
			})
			// +N / 收起：透明底 + 发丝描边。与文件 chip 同形，但没有文件图标与底色，一眼看出是控件。
			.With(ChangedFilesMore, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.ForegroundProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground.WithAlpha(0))),
					Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextSubtle)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusXs),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
							Setter.Create(Control.ForegroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextPrimary)),
							Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).TextSubtle)),
						],
					},
					CreateFocusBorderTrigger((Func<Theme, Color>)(t => AppTheme.For(t).Accent)),
				],
			})
			// 发送键与主按钮共用一份定义，只是不要悬停反馈。
			.With(PrimaryButton, () => CreatePrimaryButtonStyle(hoverFeedback: true))
			.With(SendButton, () => CreatePrimaryButtonStyle(hoverFeedback: false))
			.With(AccentSegmentButton, () => CreateAccentSegmentStyle(hoverFeedback: true))
			.With(SendSegmentButton, () => CreateAccentSegmentStyle(hoverFeedback: false))
			.With(SelectedButton, () => new Style(typeof(Button))
			{
				BasedOn = ButtonInteraction,
				// 选中不等于冻结：悬停仍要有一档反馈，但不能抹掉选中的底色与描边。
				Transitions = [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.BorderBrushProperty)],
				Setters =
				[
					Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)),
					Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					Setter.Create(Control.BorderThicknessProperty, 1.0),
					Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
					Setter.Create(UIElement.OpacityProperty, 1.0),
				],
				Triggers =
				[
					new StateTrigger
					{
						Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
						Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground))],
					},
					new StateTrigger
					{
						Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
						Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground))],
					},
					// 选中项被禁用（例如已配置的模型 chip）仍要保持选中底色：
					// 换成框架禁用灰就看不出它和未选中项的区别了。
					new StateTrigger
					{
						Exclude = VisualStateFlags.Enabled,
						Setters =
						[
							Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).AccentSoft)),
							Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
							Setter.Create(UIElement.OpacityProperty, 0.6),
						],
					},
					CreateFocusBorderTrigger((Func<Theme, Color>)(t => AppTheme.For(t).Accent)),
				],
			})
			.With(GhostButton, () => CreateGhostButtonStyle(hoverFeedback: true))
			.With(QuietButton, () => CreateGhostButtonStyle(hoverFeedback: false));

		// 未命名输入框（设置、供应商、分支等）统一发丝级边框与内嵌底色；
		// 框架默认的亮描边在深色主题里像一圈白线，和 PiWeft 的结构线不属于同一套语言。
		sheet.Define<TextBox>(new Style(typeof(TextBox))
		{
			Transitions = [Transition.Create(Control.BorderBrushProperty)],
			Setters =
			[
				Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
				Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).CardBackgroundAlt)),
				// 控件统一 13px；表单里的输入框不再比旁边的标签大一号。
				Setter.Create(TextElement.FontSizeProperty, AppTheme.FontSizeCaption),
			],
			Triggers =
			[
				new StateTrigger
				{
					Match = VisualStateFlags.Focused | VisualStateFlags.Enabled,
					Setters = [Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Accent))],
				},
			],
		});

		return sheet;
	}

	private static Style CardStyle(Type target, Func<AppPalette, Color> pick) => new(target)
	{
		BasedOn = typeof(Button).IsAssignableFrom(target) ? ButtonInteraction : null,
		// 可点击卡片（主题选择、问询选项、轨迹记录）必须有悬停反馈：原来只有光标变化，
		// 鼠标扫过时整块卡片毫无反应，看起来像静态容器。
		Transitions = typeof(Button).IsAssignableFrom(target)
			? [Transition.Create(Control.BackgroundProperty), Transition.Create(Control.BorderBrushProperty)]
			: [],
		Setters =
		[
			Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => pick(AppTheme.For(t)))),
			Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
			Setter.Create(Control.BorderThicknessProperty, 1.0),
			Setter.Create(Control.CornerRadiusProperty, AppTheme.RadiusSm),
		],
		Triggers = typeof(Button).IsAssignableFrom(target)
			?
			[
				new StateTrigger
				{
					Match = VisualStateFlags.Hot | VisualStateFlags.Enabled,
					Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground))],
				},
				new StateTrigger
				{
					Match = VisualStateFlags.Pressed | VisualStateFlags.Enabled,
					Setters =
					[
						Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => AppTheme.For(t).HoverBackground)),
						Setter.Create(Control.BorderBrushProperty, (Func<Theme, Color>)(t => AppTheme.For(t).Border)),
					],
				},
				CreateFocusBorderTrigger((Func<Theme, Color>)(t => AppTheme.For(t).Accent)),
			]
			: [],
	};

	private static Style Fill(Type target, Func<AppPalette, Color> pick) => new(target)
	{
		Setters = [Setter.Create(Control.BackgroundProperty, (Func<Theme, Color>)(t => pick(AppTheme.For(t))))],
	};

	private static Style Text(Func<AppPalette, Color> pick) => new(typeof(TextBlock))
	{
		Setters = [Setter.Create(TextElement.ForegroundProperty, (Func<Theme, Color>)(t => pick(AppTheme.For(t))))],
	};
}

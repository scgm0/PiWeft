using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

internal sealed class HoverHints : IOverlayService, IDisposable
{
	internal static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(350);

	// 浮层是独立的原生窗口：X11 上它压住指针就夺走指针，主窗口收到 LeaveNotify 清掉整条悬停链，
	// 浮层随即被自己的 MouseLeave 取消，指针不动就再也弹不出来。锚点与指针之间留这道缝，
	// 窗口自带的阴影内边距（上 4、下 8）还要再吃掉几个像素。
	private const double PointerGap = 12;

	// 锚点矩形贴着指针取一段小高度：Popup 按下沿置顶、上沿置底，两侧都留出 PointerGap。
	private const double PointerHalfWidth = 6;

	private static readonly ConditionalWeakTable<FrameworkElement, Hint> Hints = new();
	private readonly Window _window;
	private readonly DispatcherTimer _timer = new(Delay);
	private FrameworkElement? _owner;
	private Rect? _anchor;
	private Point? _pointer;
	private Popup? _popup;
	private bool _keyboardFocus;

	private HoverHints(Window window)
	{
		_window = window;
		_timer.Tick += Show;
		window.Deactivated += Cancel;
		// Popup 是独立的原生窗口，owner 最小化时它不会跟着隐藏（X11 尤其明显）。
		// 原生 ToolTip 由窗口的 popup 管理器在失焦时收起，这里补上窗口状态这一路。
		window.WindowStateChanged += OnWindowStateChanged;
		window.Closed += Dispose;
		window.MouseMove += OnMouseMove;
		// 预览事件：内层控件吃掉按下后冒泡就断了，窗口这一层收不到，提示会留到指针离开。
		window.PreviewMouseDown += OnMouseDown;
		window.MouseWheel += OnWheel;
		window.KeyDown += OnKeyDown;
	}

	/// <summary>
	/// 给元素挂悬停提示。锚点写窗口客户区坐标（与 <see cref="Element.Bounds"/> 同一套），
	/// 不给就落在指针旁边。
	/// </summary>
	public static T Set<T>(T element, string? text, Rect? anchor = null) where T : FrameworkElement
	{
		var hint = Hints.GetValue(element, static owner => new Hint(owner));
		if (hint.Text == text && hint.Anchor == anchor) return element;
		// 动态换字的图标按钮（复制/已复制、打开/收起）把可访问名跟着换掉，
		// 只改仍由提示文案自动生成的名称，不覆盖调用方自己设置的名字。
		var name = AutomationProperties.GetName(element);
		if (element is Button && (name.Length == 0 || name == hint.Text))
		{
			AutomationProperties.SetName(element, text ?? string.Empty);
		}
		hint.Text = text;
		hint.Anchor = anchor;
		// 浮层已经为这个元素开着时就地换字：状态行那类秒级刷新的提示每改一次都重计时，
		// 永远不会到点；行走 chip 时也能直接换到下一枚的锚点上。
		if (Refresh(element)) return element;
		CancelOwner(element);
		// 行内 chip 的提示是在鼠标移动中换文本的；鼠标已经在元素上时直接开始计时，
		// 否则要等下一次 MouseEnter 才出现，行内悬浮永远看不到。
		if (!string.IsNullOrEmpty(text) && element.IsMouseOver) Begin(element);
		return element;
	}

	internal static string? Text(FrameworkElement element) => Hints.TryGetValue(element, out var hint) ? hint.Text : null;

	internal static Rect? AnchorOf(FrameworkElement element) => Hints.TryGetValue(element, out var hint) ? hint.Anchor : null;

	internal static bool IsOpen(Window window) => window.OverlayLayer.GetService<HoverHints>()?._popup?.IsOpen == true;

	private static void Begin(FrameworkElement owner, bool keyboard = false)
	{
		if (!Application.IsRunning || string.IsNullOrEmpty(Text(owner)) || owner.FindVisualRoot() is not Window window) return;
		if (!CanShow(window, requireFocus: true)) return;
		var service = window.OverlayLayer.GetOrCreateService(_ => new HoverHints(window));
		service.Cancel();
		service._owner = owner;
		service._anchor = AnchorOf(owner);
		service._keyboardFocus = keyboard;
		service._timer.Start();
	}

	public static void Cancel(Element element)
	{
		if (element.FindVisualRoot() is Window window) window.OverlayLayer.GetService<HoverHints>()?.Cancel();
	}

	private static void CancelOwner(Element owner)
	{
		if (owner.FindVisualRoot() is Window window && window.OverlayLayer.GetService<HoverHints>() is { } service &&
			ReferenceEquals(service._owner, owner)) service.Cancel();
	}

	// 键盘焦点打开的提示在指针移出时保留，等焦点离开或按键再收；
	// 鼠标悬停打开的提示仍按原规则随指针离开关闭。
	private static void OnOwnerMouseLeave(FrameworkElement owner)
	{
		if (owner.FindVisualRoot() is Window window && window.OverlayLayer.GetService<HoverHints>() is { } service &&
			ReferenceEquals(service._owner, owner) && !service._keyboardFocus) service.Cancel();
	}

	/// 提示已为这个元素打开且仍停在它身上时，直接把文本与锚点换到浮层上。
	private static bool Refresh(FrameworkElement owner)
	{
		if (string.IsNullOrEmpty(Text(owner)) || owner.FindVisualRoot() is not Window window) return false;
		if (window.OverlayLayer.GetService<HoverHints>() is not { _popup: { IsOpen: true } popup } service) return false;
		if (!ReferenceEquals(service._owner, owner)) return false;
		service._anchor = AnchorOf(owner);
		FillContent(popup, owner);
		var anchor = service.AnchorInWindow(owner);
		Place(popup, owner, anchor, service.SideFor(owner, anchor));
		return true;
	}

	/// 窗口最小化后不应再有悬停提示：此时 owner 没有可视客户区，计时器到点或
	/// 残留的 IsMouseOver 都会把置顶的 popup 留在桌面上。
	/// <param name="requireFocus">
	/// 悬停提示要求窗口处于激活态：Linux 下未聚焦窗口仍会收到指针进入/移动，
	/// 否则切到别的应用后桌面顶层仍会冒出 tooltip。
	/// </param>
	internal static bool CanShow(Window window, bool requireFocus = false) =>
		window.WindowState != WindowState.Minimized && (!requireFocus || window.IsActive);

	private void OnWindowStateChanged(WindowState state)
	{
		if (state == WindowState.Minimized) Cancel();
	}

	private void OnMouseMove(MouseEventArgs args) => _pointer = args.GetPosition(_window);

	private void Show()
	{
		_timer.Stop();
		if (!CanShow(_window, requireFocus: true) || _owner is not { } owner ||
			!ReferenceEquals(owner.FindVisualRoot(), _window) || string.IsNullOrEmpty(Text(owner)) ||
			!(_keyboardFocus ? owner.IsFocused : owner.IsMouseOver))
		{ Cancel(); return; }
		for (Element? ancestor = owner; ancestor is not null; ancestor = ancestor.Parent)
			if (ancestor is UIElement { IsVisible: false }) { Cancel(); return; }

		var popup = _popup ??= new Popup().IsHitTestVisible(false);
		FillContent(popup, owner);
		var anchor = AnchorInWindow(owner);
		Place(popup, owner, anchor, SideFor(owner, anchor));
	}

	// 新 Popup 用属性描述锚点：PlacementRect 与 Bounds 同一套窗口坐标，祖先的绘制变换由框架补；
	// 已经打开时改锚点会重新排布，等价于旧的 MoveTo。
	private static void Place(Popup popup, FrameworkElement owner, Rect anchor, PopupAnchorSide side)
	{
		popup.PlacementTarget = owner;
		popup.PlacementRect = anchor;
		popup.Placement = side;
		popup.IsOpen = true;
	}

	// 浮层内容每次重造：文本可能一行变三行，旧 Border 留着只会带着旧尺寸。
	private static void FillContent(Popup popup, FrameworkElement owner)
	{
		if (popup.Content is { } oldContent) UiLifetime.Release(oldContent);
		popup.Content = new Border().StyleName(AppStyles.Card).CornerRadius(AppTheme.RadiusMd)
			.MaxWidth(420).Padding(new Thickness(10, 6, 10, 6)).IsHitTestVisible(false)
			.Child(new TextBlock().Text(Text(owner) ?? string.Empty).FontSize(AppTheme.FontSizeCaption)
				.PrimaryText().TextWrapping(TextWrapping.Wrap));
	}

	// 窗口下半部分向上弹，免得盖住输入框底部的工具条；Popup 自己还会按屏幕边界翻转。
	private PopupAnchorSide SideFor(FrameworkElement owner, Rect anchor)
	{
		var drawn = DrawnRect(owner, anchor);
		return drawn.Y + (drawn.Height / 2) > _window.ClientSize.Height / 2 ? PopupAnchorSide.Above : PopupAnchorSide.Below;
	}

	/// 浮层的锚点，窗口客户区坐标（与 <see cref="Element.Bounds"/> 同一套）。默认贴着指针：
	/// 按元素整块摆放时，宽行宽列的中点离指针很远，浮层还会落到指针下面（见 <see cref="PointerGap"/>）。
	private Rect AnchorInWindow(FrameworkElement owner)
	{
		if (_anchor is { } anchor)
		{
			// 上下各留 PointerGap，浮层不会压住 chip 上的指针。
			return new Rect(anchor.X, anchor.Y - PointerGap, anchor.Width, anchor.Height + (PointerGap * 2));
		}

		if (_keyboardFocus)
		{
			// 键盘焦点没有指针锚点：贴着焦点控件整块摆放。
			var drawn = DrawnRect(owner, owner.Bounds);
			return new Rect(drawn.X, drawn.Y - PointerGap, drawn.Width, drawn.Height + (PointerGap * 2));
		}

		var point = _pointer ?? new Point(owner.Bounds.X + (owner.Bounds.Width / 2), owner.Bounds.Y + (owner.Bounds.Height / 2));
		return new Rect(point.X - PointerHalfWidth, point.Y - PointerGap, PointerHalfWidth * 2, PointerGap * 2);
	}

	/// 窗口坐标换成绘制坐标。MewUI 按窗口坐标安排元素，Viewbox 这类祖先只在绘制与命中时套变换，
	/// Bounds 不带；少了这一段，判定会落在变换前的位置上。
	private static Rect DrawnRect(Element element, Rect windowRect) =>
		element.FindVisualRoot() is Window window
			? element.TranslateRect(new Rect(windowRect.X - element.Bounds.X, windowRect.Y - element.Bounds.Y,
				windowRect.Width, windowRect.Height), window)
			: windowRect;

	/// 菜单类弹层贴着元素摆放时的锚点，上下各留 6px，交给 Popup 做边界翻转。
	/// 与 <see cref="Element.Bounds"/> 同一套窗口坐标，祖先的绘制变换由 Popup 自己补。
	internal static Rect Anchor(Element owner)
	{
		var bounds = owner.Bounds;
		return new Rect(bounds.X, bounds.Y - 6, bounds.Width, bounds.Height + 12);
	}

	private void Cancel()
	{
		_timer.Stop();
		_owner = null;
		_anchor = null;
		_keyboardFocus = false;
		_popup?.Close();
	}

	private void OnMouseDown(MouseEventArgs _) => Cancel();
	private void OnWheel(MouseWheelEventArgs _) => Cancel();
	private void OnKeyDown(KeyEventArgs _) => Cancel();

	public void Dispose()
	{
		Cancel();
		if (_popup?.Content is { } content) UiLifetime.Release(content);
		_popup?.Dispose();
		_popup = null;
		_timer.Dispose();
		_window.Deactivated -= Cancel;
		_window.WindowStateChanged -= OnWindowStateChanged;
		_window.Closed -= Dispose;
		_window.MouseMove -= OnMouseMove;
		_window.PreviewMouseDown -= OnMouseDown;
		_window.MouseWheel -= OnWheel;
		_window.KeyDown -= OnKeyDown;
	}

	private sealed class Hint
	{
		public string? Text;
		public Rect? Anchor;
		public Hint(FrameworkElement owner)
		{
			owner.MouseEnter += _ => Begin(owner);
			owner.MouseLeave += _ => OnOwnerMouseLeave(owner);
			owner.MouseDown += _ => Cancel(owner);
			owner.MouseWheel += _ => Cancel(owner);
			owner.KeyDown += _ => Cancel(owner);
			// 鼠标点击也会让控件获得焦点；指针正压在控件上时交给悬停路径，
			// 只在指针不压着时按键盘焦点提示，避免点击后平白冒出提示框。
			owner.GotFocus += () => { if (!owner.IsMouseOver) Begin(owner, keyboard: true); };
			owner.LostFocus += () => CancelOwner(owner);
		}
	}
}

internal static class HoverHintExtensions
{
	public static T HoverTip<T>(this T element, string? text) where T : FrameworkElement => HoverHints.Set(element, text);
}

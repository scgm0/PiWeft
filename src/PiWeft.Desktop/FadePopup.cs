using Aprillz.MewUI;
using Aprillz.MewUI.Animation;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 原生 <see cref="Popup"/> 的进出场动效：进入 200ms ease-out-quint，退出 120ms ease-out-cubic。
/// 退出用 ease-out、时长也比 PiDeck 的 200ms 短：ease-in 开头几乎不动，关弹层像先卡一下。
/// 淡出留在弹层自己的原生窗口里做完，再关窗：窗口一藏，像素就只剩别的表面能画，
/// 而另一块表面的首帧最早也要下一帧才上屏——实测中间空 2–3 帧（≈50ms），
/// 菜单先整个消失、再以 81% 不透明度浮回来，比不做淡出更晃眼。框架自己关掉的路径
/// （外点、切窗、标签页收起）没有窗口可淡，直接收。
/// 淡的是内容，弹层的落影与材质由框架的 chrome 画，不跟淡。
internal sealed class FadePopup : IDisposable
{
	internal const int FadeInMs = 200;
	internal const int FadeOutMs = 120;
	internal static readonly Func<double, double> FadeInEasing = Easing.EaseOutQuint;
	internal static readonly Func<double, double> FadeOutEasing = Easing.EaseOutCubic;

	// 起点低于这个值就等于没画出来过，直接收，不再空跑一段动画。
	private const double HiddenThreshold = 0.01;

	private readonly Popup _popup = new();
	private readonly AnimationClock _clock;
	// 淡入淡出的目标：新 Popup 把内容交给框架的 chrome 宿主，应用只拿得到内容本身。
	private UIElement? _surface;
	private double _from;
	private double _to;
	private bool _closing;
	private bool _disposed;

	public FadePopup()
	{
		_popup.Closed += OnPopupClosed;
		_clock = new AnimationClock(TimeSpan.FromMilliseconds(FadeInMs), FadeInEasing)
		{
			TickCallback = OnFadeTick,
			CompletedCallback = OnFadeCompleted,
		};
	}

	/// 淡出期间算已关闭：调用方靠它决定「再按一次是收起还是重开」，
	/// 收尾的 120ms 不该吃掉下一次打开。
	/// 锚点还不在窗口里时 Popup 只记下打开意图，这种情况也算没开。
	public bool IsOpen =>
		_popup.IsOpen && !_closing && _popup.Content?.FindVisualRoot() is Window;

	/// 关闭时是否释放内容。菜单每次打开都重建，关掉即释放；常驻面板（会话统计）复用同一棵树，
	/// 关闭只卸载，内容由调用方自己的 Dispose 释放。
	public bool ReleaseContentOnClose { get; init; } = true;

	public UIElement? Content => _popup.Content;

	/// 原生弹层真正拆掉后触发；窗口级生命周期关闭不保证还会走到这里。
	public event EventHandler<PopupClosedEventArgs>? Closed;

	public void Show(UIElement content, UIElement anchor, Rect anchorInWindow, PopupAnchorSide side)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		// 淡出还没走完就要重开：先收干净，旧内容不该再留在窗口上。
		CloseInstantly();

		content.Opacity = 0;
		// 复用内容（ReleaseContentOnClose = false）时，上一次淡出把命中关了，重开必须恢复。
		content.IsHitTestVisible = true;
		_popup.Content = content;
		// PlacementRect 与 anchor.Bounds 同一套窗口坐标；祖先的绘制变换由 Popup 补。
		_popup.PlacementTarget = anchor;
		_popup.PlacementRect = anchorInWindow;
		_popup.Placement = side;
		_popup.IsOpen = true;
		if (_popup.Content?.FindVisualRoot() is not Window)
		{
			content.Opacity = 1;
			return;
		}

		// 弹层 chrome（落影与材质）不对应用暴露，淡入淡出只能做在内容上。
		StartFade(content, 0, 1, FadeInMs, FadeInEasing);
	}

	public void Close()
	{
		if (_closing)
		{
			return;
		}

		var surface = _surface;
		if (!Application.IsRunning || !_popup.IsOpen || surface is null || SurfaceHidden(surface))
		{
			CloseNow();
			return;
		}

		_closing = true;
		// 淡出的弹层不再接输入：点中的那一项已经执行过一次，再点一次只会重放一遍。
		if (_popup.Content is { } content)
		{
			content.IsHitTestVisible = false;
		}

		StartFade(surface, surface.Opacity, 0, FadeOutMs, FadeOutEasing);
	}

	/// 立即关掉，不做淡出。同一个 Popup 马上要再开一次，或会话切走、浮层跟随标签页一起消失时用：
	/// 那时淡出只会把旧菜单多留在窗口上 120ms。
	public void CloseInstantly() => CloseNow();

	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		CloseNow();
		_popup.Closed -= OnPopupClosed;
		_popup.Dispose();
	}

	private void OnPopupClosed(object? sender, PopupClosedEventArgs e)
	{
		// 框架自己关掉的路径（外点、切窗、生命周期）不会先经过 Close：停下淡出，别让
		// 收尾回调再去关一个已经拆掉的弹层。
		_clock.Stop();
		_closing = false;
		_surface = null;
		ReleaseContent();
		Closed?.Invoke(this, e);
	}

	private void StartFade(UIElement surface, double from, double to, int durationMs, Func<double, double> easing)
	{
		_clock.Stop();
		_surface = surface;
		_from = from;
		_to = to;
		surface.Opacity = from;
		if (!Application.IsRunning || DesktopMotion.ReducedMotion)
		{
			surface.Opacity = to;
			if (_closing) CloseNow();
			return;
		}

		_clock.Duration = TimeSpan.FromMilliseconds(durationMs);
		_clock.EasingFunction = easing;
		// 附着到弹层内容：AttachTo 沿 portal 解析到装载它的 PopupWindow，只让弹层窗口按帧重绘。
		// 淡入从 0 开始，靠 Opacity 跨零时上报父级合成；被裁剪的子树自己唤不醒窗口。
		_clock.AttachTo(surface);
		_clock.Start();
	}

	private void OnFadeTick(double progress)
	{
		if (_surface is { } surface)
		{
			surface.Opacity = _from + ((_to - _from) * progress);
		}
	}

	private void OnFadeCompleted()
	{
		if (_surface is { } surface)
		{
			surface.Opacity = _to;
		}

		if (_closing)
		{
			CloseNow();
		}
	}

	/// 拆窗本身是同步的：已经开过的弹层由 <see cref="OnPopupClosed"/> 交还内容，
	/// 不在这里释放，免得同一次关闭里放两遍。
	private void CloseNow()
	{
		_clock.Stop();
		_closing = false;
		_surface = null;
		if (_popup.IsOpen)
		{
			_popup.Close();
			// 正常关闭：内容由 Closed 回调交还并清掉 Content，不在这里再放一遍。
			if (_popup.Content is null)
			{
				return;
			}
		}

		// 从来没过上屏（窗口不在、锚点不在树里）的弹层不会发 Closed，这里自己收。
		ReleaseContent();
	}

	// 已经看不见的表面上再跑一段淡出等于什么都不画，直接收。
	private static bool SurfaceHidden(UIElement surface) =>
		!surface.IsVisible || surface.Opacity <= HiddenThreshold;

	private void ReleaseContent()
	{
		if (_popup.Content is not { } content)
		{
			return;
		}

		_popup.Content = null;
		if (ReleaseContentOnClose)
		{
			UiLifetime.Release(content);
		}
	}
}

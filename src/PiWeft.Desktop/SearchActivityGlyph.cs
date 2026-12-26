using Aprillz.MewUI;
using Aprillz.MewUI.Animation;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;

namespace PiWeft.Desktop;

/// 搜索框左侧的固定槽活动图标：空闲是放大镜，后台扫描时折成加载环，宽度不随状态变化。
internal sealed class SearchActivityGlyph : Panel
{
	private const double SlotSize = 20;
	private readonly Image _icon;
	private readonly ActivitySpinner _spinner = new();
	private readonly AnimationClock _morph = new(TimeSpan.FromMilliseconds(220), Easing.CubicBezier(.2, 0, 0, 1));
	private double _progress;
	private double _from;
	private double _target;

	internal SearchActivityGlyph()
	{
		Width = Height = SlotSize;
		VerticalAlignment = VerticalAlignment.Center;
		IsHitTestVisible = false;
		_icon = AppIcons.Icon("search", AppStyles.RoleSubtle, 20);
		_icon.Width = double.NaN;
		_icon.Height = double.NaN;
		_spinner.Foreground(AppTheme.TextMuted).Opacity(0);
		_spinner.WithTheme((theme, spinner) => spinner.Foreground = AppTheme.For(theme).TextMuted);
		Add(_icon);
		Add(_spinner);
		_morph.TickCallback = amount =>
		{
			_progress = _from + (_target - _from) * amount;
			InvalidateArrange();
		};
		_morph.CompletedCallback = () =>
		{
			if (!Loading) _spinner.IsActive = false;
		};
	}

	internal bool Loading { get; private set; }
	internal bool Animating => _morph.IsRunning;
	internal double Progress => _progress;
	internal bool SpinnerRunning => _spinner.Running;

	internal void SetWindowVisible(bool visible) => _spinner.SetWindowVisible(visible);

	internal void SetLoading(bool value)
	{
		if (Loading == value) return;
		Loading = value;
		_morph.Stop();
		_from = _progress;
		_target = value ? 1 : 0;
		if (value) _spinner.IsActive = true;
		if (!DesktopMotion.ReducedMotion && FindVisualRoot() is Window && Math.Abs(_from - _target) > 0.0001)
		{
			_morph.Start();
		}
		else
		{
			_progress = _target;
			_spinner.IsActive = value;
			InvalidateArrange();
		}
	}

	protected override Size MeasureContent(Size availableSize)
	{
		_icon.Measure(new Size(SlotSize, SlotSize));
		_spinner.Measure(new Size(SlotSize, SlotSize));
		return new Size(SlotSize, SlotSize);
	}

	protected override Size ArrangeOverride(Size finalSize)
	{
		double size = SlotSize * (1 - 0.35 * _progress);
		_icon.Opacity = 1 - _progress;
		_icon.Arrange(new Rect(Bounds.X + (SlotSize - size) / 2 + 2 * _progress, Bounds.Y + (SlotSize - size) / 2, size, size));
		size = (SlotSize - 2) * (0.65 + 0.35 * _progress);
		_spinner.Opacity = _progress;
		_spinner.Arrange(new Rect(Bounds.X + (SlotSize - size) / 2, Bounds.Y + (SlotSize - size) / 2, size, size));
		return finalSize;
	}

	protected override void OnVisualRootChanged(Element? oldRoot, Element? newRoot)
	{
		base.OnVisualRootChanged(oldRoot, newRoot);
		if (newRoot is null)
		{
			_morph.Stop();
			_progress = _target = 0;
			Loading = false;
			_spinner.IsActive = false;
		}
	}

	protected override void OnDispose()
	{
		_morph.Stop();
		base.OnDispose();
	}
}

/// 极简不定加载环；只在窗口可见、未最小化且未开启减少动效时推进相位。
internal sealed class ActivitySpinner : Control
{
	private readonly AnimationClock _motion = new(TimeSpan.FromMilliseconds(1400), Easing.Linear) { RepeatCount = -1 };
	private readonly PathGeometry _arc = new();
	private Window? _window;
	private bool _windowVisible = true;
	private double _phaseOrigin;
	private double _phase;
	private bool _active;
	private bool _disposed;

	internal ActivitySpinner()
	{
		IsHitTestVisible = false;
		_motion.TickCallback = value =>
		{
			_phase = (_phaseOrigin + value) % 1;
			InvalidateVisual();
		};
	}

	internal bool IsActive
	{
		get => _active;
		set
		{
			if (_active == value) return;
			_active = value;
			UpdateHost();
		}
	}

	internal bool Running => _motion.IsRunning;

	internal void SetWindowVisible(bool visible)
	{
		if (_windowVisible == visible) return;
		_windowVisible = visible;
		UpdateHost();
	}

	private void UpdateHost()
	{
		Window? next = !_disposed && _active ? FindVisualRoot() as Window : null;
		if (!ReferenceEquals(_window, next))
		{
			if (_window is not null)
			{
				_window.FrameRendered -= RefreshAnimation;
				_window.WindowStateChanged -= OnWindowStateChanged;
			}
			_motion.Stop();
			_window = next;
			if (_window is not null)
			{
				_window.FrameRendered += RefreshAnimation;
				_window.WindowStateChanged += OnWindowStateChanged;
			}
		}
		RefreshAnimation();
		InvalidateVisual();
	}

	private void OnWindowStateChanged(WindowState _) => RefreshAnimation();

	private void RefreshAnimation()
	{
		bool visible = !_disposed && _active && _windowVisible && _window is not null &&
			_window.WindowState != WindowState.Minimized && !DesktopMotion.ReducedMotion;
		if (visible && _window is FrameworkElement { Tag: var rootTag } &&
			ReferenceEquals(rootTag, StreamPump.HiddenByWindow))
		{
			visible = false;
		}
		for (Element? element = this; visible && element is not null; element = element.Parent)
		{
			if (element is UIElement { IsVisible: false } or UIElement { Opacity: <= 0 })
			{
				visible = false;
			}
			else if (element is FrameworkElement { Tag: var tag } && ReferenceEquals(tag, StreamPump.HiddenByWindow))
			{
				visible = false;
			}
		}
		if (visible && !_motion.IsRunning)
		{
			_phaseOrigin = _phase;
			_motion.Start();
		}
		else if (!visible)
		{
			_motion.Stop();
		}
		if (!visible && _active && _window is not null)
		{
			InvalidateVisual();
		}
	}

	protected override Size MeasureContent(Size availableSize) => new(18, 18);

	protected override void OnVisualRootChanged(Element? oldRoot, Element? newRoot)
	{
		base.OnVisualRootChanged(oldRoot, newRoot);
		// 父控件重挂或先 SetLoading 再挂树时，补上/撤掉 FrameRendered 订阅。
		if (!_disposed) UpdateHost();
	}

	protected override void OnRender(IGraphicsContext context)
	{
		base.OnRender(context);
		if (!_active) return;
		DrawArc(context, Bounds, Foreground, _phase);
	}

	private void DrawArc(IGraphicsContext context, Rect bounds, Color foreground, double phase)
	{
		double size = Math.Min(bounds.Width, bounds.Height);
		double thickness = Math.Clamp(size * 0.085, 1.5, 3);
		double radius = (size - thickness) / 2 - 1;
		if (radius <= 0) return;
		double cx = bounds.X + bounds.Width / 2;
		double cy = bounds.Y + bounds.Height / 2;
		context.Save();
		try
		{
			context.GlobalAlpha *= 0.10f;
			context.DrawEllipse(new Rect(cx - radius, cy - radius, radius * 2, radius * 2), foreground, thickness);
		}
		finally
		{
			context.Restore();
		}

		const double minimum = Math.PI / 4;
		const double maximum = Math.PI * 1.5;
		double sweep = minimum + (maximum - minimum) * (0.5 - 0.5 * Math.Cos(phase * Math.Tau));
		double start = phase * Math.Tau * 2 - Math.PI / 2 - (sweep - minimum) / 2;
		_arc.Reset();
		_arc.Arc(cx, cy, radius, radius, start, start + sweep, false);
		context.DrawPath(_arc, foreground, thickness);
		double half = thickness / 2;
		for (int end = 0; end < 2; end++)
		{
			double angle = start + end * sweep;
			context.FillEllipse(new Rect(cx + radius * Math.Cos(angle) - half, cy + radius * Math.Sin(angle) - half, thickness, thickness), foreground);
		}
	}

	protected override void OnDispose()
	{
		_disposed = true;
		UpdateHost();
		base.OnDispose();
	}
}

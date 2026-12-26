#if MEWUI_X11
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Cli;
using ZLogger;

namespace PiWeft.Desktop;

/// 跟踪窗口所在显示器的刷新率，写入公开的 RenderLoopSettings.TargetFps。
/// MewUI 在 GNOME Wayland 下会把 XWayland 的 60Hz 当真，Mutter 返回真实模式后连续动画才不掉节奏。
internal sealed class DisplayRefreshTracker : IDisposable
{
	private const int ConfigureNotify = 22;
	private const int DebounceMs = 150;

	private readonly Window _window;
	private readonly DispatcherTimer _debounce;
	private bool _disposed;
	private bool _firstFrameSeen;
	private bool _ownsTargetFps;
	private bool _externallyOverridden;
	private int _generation;
	private int _appliedHz;

	internal DisplayRefreshTracker(Window window)
	{
		_window = window;
		_debounce = new DispatcherTimer(TimeSpan.FromMilliseconds(DebounceMs));
		_debounce.Tick += OnDebounceTick;
		window.NativeMessage += OnNativeMessage;
		window.Loaded += OnLoaded;
		window.FirstFrameRendered += OnFirstFrameRendered;
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		_generation++;
		_window.NativeMessage -= OnNativeMessage;
		_window.Loaded -= OnLoaded;
		_window.FirstFrameRendered -= OnFirstFrameRendered;
		_debounce.Tick -= OnDebounceTick;
		_debounce.Stop();
		_debounce.Dispose();
	}

	private void OnLoaded() => StartQuery();

	private void OnFirstFrameRendered()
	{
		// Loaded 时 Handle 可能还没就绪；首帧之后再补一次，不必等用户拖动窗口。
		if (_firstFrameSeen) return;
		_firstFrameSeen = true;
		StartQuery();
	}

	private void OnNativeMessage(NativeMessageEventArgs args)
	{
		if (args is not X11NativeMessageEventArgs { EventType: ConfigureNotify } || _disposed) return;
		// 拖动窗口时 ConfigureNotify 很密，停下来再查一次，不每次事件都开 DBus 连接。
		_debounce.Stop();
		_debounce.Start();
	}

	private void OnDebounceTick()
	{
		_debounce.Stop();
		StartQuery();
	}

	private void StartQuery()
	{
		if (_disposed || _window.Handle == 0 || !LinuxDisplayRefresh.CanQuery()) return;
		if (!Application.IsRunning || Application.Current is not { } app || app.Dispatcher is not { } dispatcher) return;
		var loop = app.RenderLoopSettings;
		var origin = _window.ClientToScreen(Point.Zero);
		var scale = _window.DpiScale;
		var bounds = new Rect(origin.X, origin.Y,
			LayoutRounding.RoundToPixelInt(_window.ClientSize.Width, scale),
			LayoutRounding.RoundToPixelInt(_window.ClientSize.Height, scale));
		var generation = ++_generation;
		_ = ReadAndApplyAsync(bounds, generation, dispatcher, loop);
	}

	private async Task ReadAndApplyAsync(Rect bounds, int generation, IDispatcher dispatcher, RenderLoopSettings loop)
	{
		int hz;
		try
		{
			hz = await Task.Run(() => LinuxDisplayRefresh.ReadRefreshHz(bounds)).ConfigureAwait(false);
		}
		catch (Exception)
		{
			return;
		}
		if (hz <= 0 || _disposed) return;
		try
		{
			dispatcher.BeginInvoke(DispatcherPriority.Normal, () => Apply(hz, generation, loop));
		}
		catch (ObjectDisposedException)
		{
			// 窗口关闭时 dispatcher 先释放，后台查询结果丢弃即可。
		}
	}

	private void Apply(int hz, int generation, RenderLoopSettings loop)
	{
		if (_disposed || generation != _generation || _externallyOverridden) return;
		if (_ownsTargetFps)
		{
			// 谁把它改成别的值（包括显式设回 0 交给后端节拍）都算接管，之后不再覆盖。
			if (loop.TargetFps != _appliedHz)
			{
				_ownsTargetFps = false;
				_externallyOverridden = true;
				_appliedHz = 0;
				return;
			}
		}
		else if (loop.TargetFps != 0)
		{
			_externallyOverridden = true;
			return;
		}

		if (loop.TargetFps == hz && _ownsTargetFps && _appliedHz == hz) return;
		loop.TargetFps = hz;
		_appliedHz = hz;
		_ownsTargetFps = true;
		AppLog.For<MainWindow>().ZLogDebug($"Display refresh rate: {hz} Hz");
	}
}
#endif

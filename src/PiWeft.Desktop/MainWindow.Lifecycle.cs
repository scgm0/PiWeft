using Aprillz.MewUI;
using PiWeft.Cli;

namespace PiWeft.Desktop;

public sealed partial class MainWindow
{
	/// 窗口隐藏/最小化时同步到所有标签页，新开标签也按当前窗口状态初始化。
	private void SetAllTabsWindowVisible(bool visible)
	{
		_tabsWindowVisible = visible;
		// 标记在窗口根上：搜索弹窗等窗口级浮层的帧泵/加载环也靠它停帧。
		Tag = visible ? null : StreamPump.HiddenByWindow;
		_sessionSearch?.SetWindowVisible(visible);
		foreach (var tab in _tabEntries.OfType<SessionTab>())
		{
			tab.SetWindowVisible(visible);
		}
	}

	/// 关窗收尾与驻留判定在构造时挂上，而不是等 StartupCore：
	/// 项目信任询问可能让 StartupCore 晚几百毫秒，这段时间点关闭也必须走隐藏与收尾。
	private void RegisterWindowLifecycle()
	{
		// 最小化后窗口同样不可见：停掉帧泵，否则后台流式会话会继续以满帧空转。
		this.WindowStateChanged += state => SetAllTabsWindowVisible(state != Aprillz.MewUI.Controls.WindowState.Minimized && IsVisible);
#if MEWUI_X11
		_displayRefresh = new DisplayRefreshTracker(this);
#endif

		// 关闭时记住窗口状态，下次打开原位恢复。
		this.OnClosed(() =>
		{
			if (Application.Current is { } application)
			{
				application.ShutdownRequested -= OnShutdownRequested;
			}
			// 窗口都没了，后台读取与投影不必再跑完。
			_sessionHostClosed = true;
			_sessionSearch?.DisposeForWindowClose();
			_sessionAbort.Cancel();
			// 落盘并释放诊断文件句柄；开关状态仍留在偏好里，下次启动继续采。
			Diagnostics.Close();
			_themeWatcher?.Dispose();
#if MEWUI_X11
			_displayRefresh?.Dispose();
			_displayRefresh = null;
#endif
			_welcomeSurface.Dispose();
			_startTargetMenu.Dispose();
			_themeApplyCancellation?.Cancel();
			_themeApplyCancellation?.Dispose();
			_themeApplyCancellation = null;
			// 每个会话面板里的伪终端都要显式收掉，否则窗口关闭后 shell 子进程可能继续挂着。
			// 先摘离共享宿主再释放，避免窗口树随后再遍历这些面板一遍。
			foreach (var panel in _sessionPanels.Values)
			{
				_panelHost.Remove(panel.View);
				panel.Dispose();
			}

			_sessionPanels.Clear();
			// 没有标签的子代理：父会话还活着时先收，让 hub 记下 stopped 条目。
			_detachedSweep?.Stop();
			_detachedSweep?.Dispose();
			_detachedSweep = null;
			DisposeHibernateSweep();
			foreach (var dormant in _tabEntries.OfType<DormantTab>())
			{
				UiLifetime.Release(dormant.Placeholder);
			}

			_sidebarClock?.Stop();
			_sidebarClock?.Dispose();
			_sidebarClock = null;
			foreach (var id in _detachedChildren.Keys.ToArray()) DisposeDetachedChild(id);
			foreach (var tab in _tabEntries.OfType<SessionTab>()) tab.Dispose();
			// 标签销毁时各自落了草稿；这里收掉未触发的防抖写入并释放计时器。
			_composerDraftTimer?.Stop();
			_composerDraftTimer?.Dispose();
			_composerDraftTimer = null;
			FlushComposerDrafts();
			DrainComposerDrafts();
			// 侧栏摘要平时在后台线程写，关窗时同步落一次：最后一轮的会话状态不能随进程退出丢掉。
			_catalog.FlushSummaries();
			CapturePanelWidth();
			SaveWindowState();
			// 托盘释放放最后：它失败也不能挡住上面的会话收尾。
			try
			{
				_tray?.Dispose();
				_tray = null;
			}
			catch (Exception ex)
			{
				AppLog.Warning(AppLog.For<MainWindow>(), "Dispose tray", ex);
			}
		});
		this.OnClosing(args =>
		{
			// 先于设置页确认：隐藏后草稿随窗口保留，不需要弹「放弃修改」。
			if (ShouldHideOnClose())
			{
				args.Cancel = true;
				HideToTray();
				return;
			}

			if (_systemShutdownRequested) return;
			if (_settingsView is not { IsDirty: true } settings) return;
			var deferral = args.GetDeferral();
			_ = ConfirmSettingsCloseAsync(settings, args, deferral);
		});
	}
}

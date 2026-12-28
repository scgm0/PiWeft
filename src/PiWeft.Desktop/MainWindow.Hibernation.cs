using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Cli;
using PiWeft.CodingAgent;

namespace PiWeft.Desktop;

public sealed partial class MainWindow
{
	// 热标签上限与空闲阈值：超过上限时按 LRU 把置空更久的标签休眠；未超限则只休眠长时间没看的。
	internal const int MaxHotSessionTabs = 4;
	internal static readonly TimeSpan HibernateIdle = TimeSpan.FromMinutes(15);
	internal static readonly TimeSpan HibernateOverCapIdle = TimeSpan.FromMinutes(2);
	private static readonly TimeSpan HibernateSweepInterval = TimeSpan.FromSeconds(30);

	/// 每拍扫一次空闲标签；没有活标签时停表。
	private DispatcherTimer? _hibernateSweep;

	private void EnsureHibernateSweep()
	{
		if (_hibernateSweep is { } timer)
		{
			timer.Start();
			return;
		}

		var created = new DispatcherTimer(HibernateSweepInterval);
		created.Tick += SweepHibernateTabs;
		_hibernateSweep = created;
		created.Start();
	}

	private void DisposeHibernateSweep()
	{
		_hibernateSweep?.Stop();
		_hibernateSweep?.Dispose();
		_hibernateSweep = null;
	}

	private void SweepHibernateTabs()
	{
		if (_sessionHostClosed || !_tabEntries.OfType<SessionTab>().Any())
		{
			_hibernateSweep?.Stop();
			return;
		}

		// 加载/改名期间主区被加载面板占用，别在这时同步释放一批会话卡住进度刷新。
		if (_sessionLoading.Showing)
		{
			return;
		}

		HibernateIdleTabs(Environment.TickCount64);
	}

	/// 按当前时间挑出可休眠的非当前标签并逐个卸载；返回卸载数量，供测试与基准断言。
	internal int HibernateIdleTabs(long nowTicks, TimeSpan? idle = null, TimeSpan? overCapIdle = null)
	{
		var idleMs = (long)(idle ?? HibernateIdle).TotalMilliseconds;
		var overCapMs = (long)(overCapIdle ?? HibernateOverCapIdle).TotalMilliseconds;
		var tabs = _tabEntries.OfType<SessionTab>().ToArray();
		if (tabs.Length == 0)
		{
			return 0;
		}

		var active = CurrentTab();
		var hot = tabs.Length;
		var candidates = new List<SessionTab>(tabs.Length);
		foreach (var tab in tabs)
		{
			if (ReferenceEquals(tab, active) || ReferenceEquals(tab, _lastSessionTab))
			{
				continue;
			}

			if (!CanHibernateTab(tab))
			{
				continue;
			}

			var idleFor = nowTicks - tab.LastActiveTick;
			if (idleFor >= idleMs || (hot > MaxHotSessionTabs && idleFor >= overCapMs))
			{
				candidates.Add(tab);
			}
		}

		candidates.Sort(static (left, right) => left.LastActiveTick.CompareTo(right.LastActiveTick));
		var count = 0;
		foreach (var tab in candidates)
		{
			var idleFor = nowTicks - tab.LastActiveTick;
			var overCap = hot - count > MaxHotSessionTabs;
			if (idleFor >= idleMs || (overCap && idleFor >= overCapMs))
			{
				if (TryHibernateTab(tab))
				{
					count++;
				}
			}
		}

		if (count > 0)
		{
			// 休眠放掉的会话多是几十 MB 的字符串与数组：回收并压缩 LOH，顺便清掉文本渲染缓存。
			Diagnostics.ScheduleReclaim();
			if (Application.IsRunning && Application.Current is { } application && application.Dispatcher is { } dispatcher)
			{
				var renderCache = application.GraphicsFactory.TextEngine.ManagedCache;
				dispatcher.BeginInvoke(() => renderCache.Trim());
			}
		}

		return count;
	}

	private bool CanHibernateTab(SessionTab tab)
	{
		if (!tab.CanHibernate)
		{
			return false;
		}

		var path = tab.Session.Session.SessionFile;
		if (string.IsNullOrEmpty(path))
		{
			return false;
		}

		if (_sessionPanels.TryGetValue(tab, out var panel) && !panel.CanSuspend)
		{
			return false;
		}

		// 这个父会话还挂着无标签子代理：卸载父会话会拆掉 hub 与子会话的活绑定。
		foreach (var child in _detachedChildren.Values)
		{
			if (string.Equals(child.ParentFile, path, StringComparison.Ordinal))
			{
				return false;
			}
		}

		return true;
	}

	/// 卸载一个非当前标签：留下 DormantTab 轻壳，释放会话、视图、投影与右侧面板。
	private bool TryHibernateTab(SessionTab tab)
	{
		if (!CanHibernateTab(tab))
		{
			return false;
		}

		var index = _tabEntries.IndexOf(tab);
		if (index < 0 || index >= _tabControl.Tabs.Count)
		{
			return false;
		}

		var path = tab.Session.Session.SessionFile;
		if (string.IsNullOrEmpty(path))
		{
			return false;
		}

		var sessionId = SessionIdOf(tab);
		var state = tab.CaptureHibernationState();
		var panelOpen = false;
		var panelSection = RightPanelSection.Files;
		if (_sessionPanels.TryGetValue(tab, out var panel))
		{
			if (!panel.CanSuspend)
			{
				return false;
			}

			panelOpen = panel.IsOpen;
			panelSection = panel.Section;
			panel.View.IsVisible(false);
			_sessionPanels.Remove(tab);
			_panelHost.Remove(panel.View);
			panel.Dispose();
		}

		var dormant = new DormantTab(path, sessionId, tab.Title, tab.Session.Cwd, state, panelOpen, panelSection);
		_tabEntries[index] = dormant;
		// 先摘下旧视图再释放，避免释放已挂在逻辑树上的内容。
		_tabControl.Tabs[index].Content = dormant.Placeholder;
		if (ReferenceEquals(_lastSessionTab, tab))
		{
			_lastSessionTab = null;
		}

		_sessionActivity.Remove(sessionId);
		if (_subagentStatus.RemoveParent(sessionId) && _sessionsLoaded)
		{
			FilterSessions();
		}

		SoundAlerts.Shared.Forget(sessionId);
		UpdateTabHeaders();
		tab.Dispose();
		return true;
	}

	private void RemoveDormantEntry(DormantTab dormant)
	{
		var index = _tabEntries.IndexOf(dormant);
		if (index < 0)
		{
			return;
		}

		_tabEntries.RemoveAt(index);
		if (index < _tabControl.Tabs.Count)
		{
			_tabControl.RemoveTabAt(index);
		}

		UiLifetime.Release(dormant.Placeholder);
		UpdateTabHeaders();
	}

	private void CloseDormantTab(DormantTab dormant)
	{
		if (!_tabEntries.Contains(dormant))
		{
			return;
		}

		RemoveDormantEntry(dormant);
		UpdateStatus();
	}

	private DormantTab? CurrentDormantTab()
	{
		var index = _tabControl.SelectedIndex;
		return index >= 0 && index < _tabEntries.Count ? _tabEntries[index] as DormantTab : null;
	}

	private DormantTab? FindDormantTabByPath(string path) =>
		_tabEntries.OfType<DormantTab>()
			.FirstOrDefault(tab => string.Equals(tab.Path, path, StringComparison.Ordinal));

	private void SelectDormantTab(DormantTab dormant)
	{
		var index = _tabEntries.IndexOf(dormant);
		if (index < 0)
		{
			return;
		}

		if (_tabControl.SelectedIndex != index)
		{
			_tabControl.SelectedIndex = index;
		}
		else
		{
			UpdateStatus();
		}
	}

	private async Task ResumeDormantAsync(DormantTab dormant)
	{
		try
		{
			await OpenSessionPathAsync(dormant.Path, dormant).ConfigureAwait(true);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<MainWindow>(), "Resume dormant session", ex);
			if (_tabEntries.Contains(dormant))
			{
				dormant.Restoring = false;
			}
		}
		finally
		{
			if (dormant.Restoring && _tabEntries.Contains(dormant))
			{
				dormant.Restoring = false;
			}
		}
	}
}

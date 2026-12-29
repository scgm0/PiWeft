using Aprillz.MewUI;
using PiWeft.Cli;

namespace PiWeft.Desktop;

public sealed partial class MainWindow
{
	private const int ComposerDraftSaveDelayMs = 500;
	private const string WelcomeDraftKey = "welcome";

	private ComposerDraftStore? _composerDrafts;
	private readonly Dictionary<string, string> _pendingComposerDrafts = new(StringComparer.Ordinal);
	private DispatcherTimer? _composerDraftTimer;
	private Task _composerDraftWrite = Task.CompletedTask;

	/// 为会话标签接上草稿持久化：启动时恢复磁盘草稿，文本变化防抖回写，标签销毁时立即落盘。
	private void AttachComposerDraft(SessionTab tab)
	{
		var store = EnsureComposerDraftStore();
		var key = tab.DraftKey;
		if (store.TryGet(key, out var saved) && tab.ComposerText.Length == 0)
		{
			tab.RestorePersistedDraft(saved);
		}

		var weakTab = new WeakReference<SessionTab>(tab);
		Func<(string Key, string Text)?> draftState = () =>
			weakTab.TryGetTarget(out var current) ? current.ReadDraftState() : null;
		void OnDraftChanged() => QueueComposerDraft(draftState);
		void OnForked(SessionTab _)
		{
			var next = tab.DraftKey;
			if (string.Equals(key, next, StringComparison.Ordinal)) return;
			var previous = key;
			key = next;
			// 分支换新会话文件与新 id：草稿跟当前标签走，不留在旧会话文件下。
			_pendingComposerDrafts.Remove(previous);
			var updates = new Dictionary<string, string>(StringComparer.Ordinal) { [previous] = string.Empty };
			if (tab.ComposerText.Length > 0)
			{
				updates[next] = tab.ComposerText;
			}
			EnqueueComposerDraftWrite(updates);
		}
		void OnViewDisposed()
		{
			tab.DraftChanged -= OnDraftChanged;
			tab.ViewDisposed -= OnViewDisposed;
			tab.Forked -= OnForked;
			// 视图树已经释放，不能再去读输入框：防抖队列里的最后一份文本就是最新的。
			if (_pendingComposerDrafts.Remove(key, out var pending))
			{
				EnqueueComposerDraftWrite(new Dictionary<string, string>(StringComparer.Ordinal)
				{
					[key] = pending,
				});
			}
		}

		tab.DraftChanged += OnDraftChanged;
		tab.ViewDisposed += OnViewDisposed;
		tab.Forked += OnForked;
	}

	/// 起始页草稿也用同一份防抖存储，键固定为 welcome（会话键是绝对路径或 session: 前缀）。
	private void AttachWelcomeDraft(WelcomeSurface surface)
	{
		var store = EnsureComposerDraftStore();
		if (store.TryGet(WelcomeDraftKey, out var saved) && surface.DraftText.Length == 0)
		{
			surface.RestorePersistedDraft(saved);
		}

		Func<(string Key, string Text)?> draftState = () => (WelcomeDraftKey, surface.DraftText);
		surface.DraftChanged += () => QueueComposerDraft(draftState);
	}

	private ComposerDraftStore EnsureComposerDraftStore() => _composerDrafts ??= ComposerDraftStore.Load();

	private void QueueComposerDraft(Func<(string Key, string Text)?> draftState)
	{
		if (_sessionHostClosed)
		{
			return;
		}

		// 程序化赋值可能来自后台线程（发送收尾、检查点之后），统一回到 UI 线程再入队；
		// 键和文本都等回到 UI 线程再取，避免排队的旧键/旧文本在分支换键后覆盖新会话。
		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		if (dispatcher is not null && !dispatcher.IsOnUIThread)
		{
			// 排队只带目标标签的弱引用：关标签后标签可回收，回调只检查存活、不再补写。
			dispatcher.BeginInvoke(() =>
			{
				if (draftState() is { } state)
				{
					QueueComposerDraftState(state);
				}
			});
			return;
		}

		// 标签可能在异步回调落到 UI 线程前就已销毁；读不到状态就别把旧草稿写回已删会话。
		if (draftState() is not { } state)
		{
			return;
		}

		QueueComposerDraftState(state);
	}

	private void QueueComposerDraftState((string Key, string Text) state)
	{
		_pendingComposerDrafts[state.Key] = state.Text;
		var timer = _composerDraftTimer ??= CreateComposerDraftTimer();
		timer.Stop();
		timer.Start();
	}

	// 计时器回调不捕获局部队列闭包：否则 Timer.Tick 会把 draftState 连同它引用的
	// SessionTab 一起挂到 MainWindow 生命周期里，关掉的标签永远回收不了。
	private DispatcherTimer CreateComposerDraftTimer()
	{
		var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(ComposerDraftSaveDelayMs));
		timer.Tick += OnComposerDraftTimerTick;
		return timer;
	}

	private void OnComposerDraftTimerTick()
	{
		_composerDraftTimer?.Stop();
		FlushComposerDrafts();
	}

	private void FlushComposerDrafts()
	{
		if (_pendingComposerDrafts.Count == 0)
		{
			return;
		}

		var pending = new Dictionary<string, string>(_pendingComposerDrafts, StringComparer.Ordinal);
		_pendingComposerDrafts.Clear();
		EnqueueComposerDraftWrite(pending);
	}

	/// 删除会话时也走同一条写队列，排在关标签触发的草稿写入之后，避免旧草稿复活。
	private void RemoveComposerDraft(string key)
	{
		if (string.IsNullOrEmpty(key))
		{
			return;
		}

		_pendingComposerDrafts.Remove(key);
		EnqueueComposerDraftWrite(new Dictionary<string, string>(StringComparer.Ordinal)
		{
			[key] = string.Empty,
		});
	}

	/// 草稿写盘串行放到线程池：UI 线程只更新内存，停顿时不再同步序列化整库。
	/// 每次写入都取存储里的当前全量草稿，后完成的任务自然带最新值。
	private void EnqueueComposerDraftWrite(Dictionary<string, string> updates)
	{
		if (updates.Count == 0)
		{
			return;
		}

		var store = EnsureComposerDraftStore();
		var previous = _composerDraftWrite;
		_composerDraftWrite = Task.Run(() =>
		{
			try
			{
				previous.GetAwaiter().GetResult();
			}
			catch (Exception ex)
			{
				// 上一批失败不能卡死后续草稿写入。
				AppLog.Failure(AppLog.For<MainWindow>(), "Previous composer draft write", ex);
			}
			store.SaveBatch(updates);
		});
	}

	/// 关窗时等后台草稿写入收尾，避免最后一份防抖草稿随进程退出丢掉。
	internal void DrainComposerDrafts()
	{
		try
		{
			if (!_composerDraftWrite.Wait(TimeSpan.FromSeconds(3)))
			{
				AppLog.Warning(AppLog.For<MainWindow>(), "Composer draft write still running on close", new TimeoutException());
			}
		}
		catch (AggregateException)
		{
		}
	}
}

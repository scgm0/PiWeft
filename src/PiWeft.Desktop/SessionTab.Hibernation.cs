using Aprillz.MewUI;
using PiWeft.Ai;
using PiWeft.CodingAgent;

namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	private bool _pendingHibernationScroll;
	private bool _pendingHibernationFollowing;
	private ConversationTimeline.ReadingPoint _pendingHibernationAnchor;

	/// <summary>休眠标签页要留下的用户状态；其余内容都从会话文件按需恢复。</summary>
	internal sealed record HibernationState(
		string Draft,
		int Caret,
		IReadOnlyList<(string Path, ImageContent Content)> Attachments,
		bool Following,
		ConversationTimeline.ReadingPoint ScrollAnchor,
		Model Model,
		string ThinkingLevel,
		bool BranchView,
		ComposerMode Mode = ComposerMode.Normal);

	/// <summary>最近一次激活或切离当前标签的时间；空闲休眠按它判断顺序。</summary>
	internal long LastActiveTick { get; private set; } = Environment.TickCount64;

	/// <summary>是否有在途工作或未完成的输入态，有就不能卸载会话与视图。</summary>
	internal bool CanHibernate
	{
		get
		{
			if (_disposed || DetachedSession || IsStreaming || Session.IsRunning || Session.IsCompacting || HasRunningMode || _testing)
			{
				return false;
			}

			if (AskPending || HasAwaitingSubagent || RunningSubagentCount > 0)
			{
				return false;
			}

			// 改提问/编辑回复的中间态与终端会话都落在本进程里，卸载等于丢掉用户正在做的事。
			if (_pendingBranchEntryId is not null || _pendingAssistantEditEntryId is not null)
			{
				return false;
			}

			if (_terminal is not null || _terminalOpen)
			{
				return false;
			}

			if (_filter.Length > 0 || _searchHost.IsVisible || _searchBox.Text is { Length: > 0 })
			{
				return false;
			}

			if (_loadingAttachments > 0 || !_pendingSend.IsCompleted || !_pendingPaste.IsCompleted)
			{
				return false;
			}

			if (_chat.QueuedMessages().Count > 0)
			{
				return false;
			}

			if (Session.Subagents is { } subagents && (subagents.HasAwaitingUser || subagents.ActiveRunCount() > 0))
			{
				return false;
			}

			// 关联会话的父子联系只在活会话之间成立：有父级、子级或待决定提议时都不卸载。
			if (Session.Linked is { } linked &&
				(linked.Parent is not null || linked.Children.Count > 0 ||
					linked.Proposals.Any(static proposal => proposal.Status == LinkedSessionProposal.Pending)))
			{
				return false;
			}

			return true;
		}
	}

	/// <summary>截取卸载前必须保留的输入与阅读状态。</summary>
	internal HibernationState CaptureHibernationState()
	{
		var draft = _composer.Text ?? string.Empty;
		return new HibernationState(
			draft,
			Math.Clamp(_composer.CaretPosition, 0, draft.Length),
			[.. _attachments],
			_conversationScroll.Following,
			_timeline.CaptureReadingPoint(),
			Session.Model,
			Session.ThinkingLevel,
			_branchPanel.View.IsVisible,
			Mode);
	}

	/// <summary>把休眠快照写回冷恢复出来的标签页；滚动位置等首次布局后再落位。</summary>
	internal void RestoreHibernationState(HibernationState state)
	{
		if (_disposed)
		{
			return;
		}

		if (state.Draft.Length > 0 || _composer.Text is { Length: > 0 })
		{
			SetComposerTextUndoable(state.Draft, state.Caret);
		}

		if (state.Attachments.Count > 0)
		{
			_attachments.AddRange(state.Attachments);
			RefreshAttachments();
		}

		var restoredModel = ModelResolver?.Invoke(state.Model) ?? state.Model;
		if (!SameModel(Session.Model, restoredModel))
		{
			Session.SetModel(restoredModel);
		}

		Session.SetThinkingLevel(ThinkingLevelResolver.Clamp(Session.Model, state.ThinkingLevel));
		ApplyMode(state.Mode);
		RefreshPickers();
		// 非选中的休眠标签恢复时不该在后台画整帧：SetActive(true) 会补这一帧。
		if (_active && _windowVisible)
		{
			Render();
		}

		if (state.BranchView)
		{
			ShowView(showChat: false);
		}

		_pendingHibernationScroll = true;
		_pendingHibernationFollowing = state.Following;
		_pendingHibernationAnchor = state.ScrollAnchor;
		SchedulePendingHibernationScroll();
	}

	private static bool SameModel(Model left, Model right) =>
		string.Equals(left.Provider, right.Provider, StringComparison.Ordinal) &&
		string.Equals(left.Id, right.Id, StringComparison.Ordinal);

	private void SchedulePendingHibernationScroll()
	{
		if (!_pendingHibernationScroll)
		{
			return;
		}

		if (!Application.IsRunning || Application.Current.Dispatcher is not { } dispatcher)
		{
			ApplyPendingHibernationScroll();
			return;
		}

		dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
		{
			if (!_disposed)
			{
				ApplyPendingHibernationScroll();
			}
		});
	}

	private void ApplyPendingHibernationScroll()
	{
		if (!_pendingHibernationScroll || _disposed || !_active || !_windowVisible || !_messages.IsVisible)
		{
			return;
		}

		_pendingHibernationScroll = false;
		if (_pendingHibernationFollowing)
		{
			_conversationScroll.ScrollToLatest();
			return;
		}

		_conversationScroll.Browse();
		if (_timeline.IndexOfEntryId(_pendingHibernationAnchor.EntryId) is var index && index >= 0)
		{
			_timeline.JumpToRow(index, _pendingHibernationAnchor.WithinRow);
		}
		else
		{
			// 锚点行已不存在（会话被编辑重写）：退回末尾，别停在随机的旧偏移。
			_conversationScroll.ScrollToLatest();
		}
	}
}

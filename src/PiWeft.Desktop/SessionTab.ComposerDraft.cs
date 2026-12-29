using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;

namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	/// 发送前留在输入框里的那一份内容。会话接受本轮之前失败或用户中断，就把它放回去。
	internal sealed record ComposerDraftSnapshot(
		string Text,
		int Caret,
		IReadOnlyList<(string Path, ImageContent Content)> Attachments);

	/// 编辑重发会覆盖草稿；记下点击编辑前的内容，取消时原样还原。
	private ComposerDraftSnapshot? _editDraftBackup;

	private bool _suppressDraftChanged;

	/// 草稿文本变化：宿主按会话防抖落盘，标签自己不碰磁盘。
	internal event Action? DraftChanged;

	/// 草稿持久化的会话键。有会话文件用文件路径，内存会话退化到 id。
	internal string DraftKey => Session.Session.SessionFile ?? $"session:{Session.Session.SessionId}";

	/// 读当前草稿状态供防抖持久化；标签已释放时返回 null，避免异步入队把旧文本写回已关会话。
	internal (string Key, string Text)? ReadDraftState()
	{
		return _disposed ? null : (DraftKey, ComposerText);
	}

	private ComposerDraftSnapshot CaptureComposerDraft()
	{
		var text = _composer.Text;
		return new ComposerDraftSnapshot(text, Math.Clamp(_composer.CaretPosition, 0, text.Length), [.. _attachments]);
	}

	/// 恢复上次退出前保存的草稿。只在当前输入框为空时写，不把睡眠恢复路径的内容冲掉。
	internal void RestorePersistedDraft(string text)
	{
		if (_disposed || text.Length == 0 || _composer.Text.Length > 0)
		{
			return;
		}

		_suppressDraftChanged = true;
		try
		{
			SetComposerTextUndoable(text, text.Length);
		}
		finally
		{
			_suppressDraftChanged = false;
		}
	}

	/// 进入编辑重发/编辑助手回复前留一份草稿快照。已有备份时不覆盖：
	/// 连续点两条消息的编辑，取消后要回到最初的草稿，而不是上一条被编辑的消息。
	private void BackupComposerBeforeEdit() => _editDraftBackup ??= CaptureComposerDraft();

	/// 取消编辑：清掉待重发/待改写状态，把进入编辑前的草稿和附件放回来。
	private void CancelComposerEdit()
	{
		if (_disposed)
		{
			return;
		}

		_pendingBranchEntryId = null;
		_pendingAssistantEditEntryId = null;
		_editNotice.IsVisible(false);
		if (_editDraftBackup is { } backup)
		{
			_editDraftBackup = null;
			SetComposerTextUndoable(backup.Text, Math.Clamp(backup.Caret, 0, backup.Text.Length));
			_attachments.Clear();
			_attachments.AddRange(backup.Attachments);
			RefreshAttachments();
		}

		FocusComposer();
		Render();
	}

	/// 发送在会话接受之前失败时放回输入框：原草稿排到当前草稿前面（发送期间新打的字保留），
	/// 附件前插并去重。排序规则与撤回排队消息一致。
	private void RestoreFailedDraft(ComposerDraftSnapshot snapshot)
	{
		var original = snapshot.Text.TrimEnd();
		var current = _composer.Text;
		string restored;
		int caret;
		if (string.IsNullOrWhiteSpace(current))
		{
			restored = snapshot.Text;
			caret = snapshot.Text.Length;
		}
		else if (original.Length == 0)
		{
			restored = current;
			caret = current.Length;
		}
		else
		{
			restored = $"{original}\n\n{current}";
			caret = original.Length;
		}

		SetComposerTextUndoable(restored, caret);
		InsertDraftAttachmentsFirst(snapshot.Attachments);
		if (_active)
		{
			FocusComposer();
		}
	}

	/// 附件前插。发送失败恢复与撤回队列共用这一份容量与去重规则。
	private void InsertDraftAttachmentsFirst(IReadOnlyList<(string Path, ImageContent Content)> items)
	{
		if (items.Count == 0)
		{
			return;
		}

		var paths = new HashSet<string>(ComposerDrop.PathComparer);
		var total = 0L;
		foreach (var (path, content) in _attachments)
		{
			paths.Add(path);
			total += content.DataLength * 3L / 4;
		}

		var accepted = new List<(string Path, ImageContent Content)>(items.Count);
		var rejected = false;
		var count = _attachments.Count;
		foreach (var (path, content) in items)
		{
			if (!paths.Add(path))
			{
				continue;
			}

			var bytes = content.DataLength * 3L / 4;
			if (count >= ComposerDrop.MaxImages || total + bytes > ComposerDrop.MaxTotalBytes)
			{
				rejected = true;
				break;
			}

			accepted.Add((path, content));
			count++;
			total += bytes;
		}

		if (accepted.Count > 0)
		{
			_attachments.InsertRange(0, accepted);
			RefreshAttachments();
		}

		if (rejected)
		{
			NotifyError(Strings.AttachmentLimit);
		}
	}
}

using Aprillz.MewUI;
using Aprillz.MewUI.Input;

namespace PiWeft.Desktop;

public sealed partial class SessionTab
{
	private const int ComposerHistoryLimit = 50;
	private readonly List<string> _sentPrompts = [];
	private string? _historyDraft;
	private int _historyDraftCaret;
	private int _historyIndex = -1;
	private bool _applyingHistory;
	private List<string>? _historyItems;

	internal void RememberSentPromptForTests(string text) => RememberSentPrompt(text);
	internal IReadOnlyList<string> ComposerHistoryForTests() => BuildComposerHistory();
	internal int ComposerHistoryIndexForTests => _historyIndex;

	private void ResetComposerHistory()
	{
		_historyIndex = -1;
		_historyDraft = null;
		_historyDraftCaret = 0;
		_historyItems = null;
	}

	private void RememberSentPrompt(string text)
	{
		if (string.IsNullOrWhiteSpace(text)) return;
		ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
		if (trimmed.Length > 0 && trimmed[0] == '!') return;
		_sentPrompts.Add(text);
		if (_sentPrompts.Count > ComposerHistoryLimit)
		{
			_sentPrompts.RemoveRange(0, _sentPrompts.Count - ComposerHistoryLimit);
		}
		_historyItems = null;
	}

	private List<string> BuildComposerHistory()
	{
		// 连续 ↑/↓ 复用同一次构建结果，不在每次按键重扫整份会话并解析每条用户消息。
		if (_historyItems is { } cached) return cached;
		var items = new List<string>(ComposerHistoryLimit);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		void Add(string? value)
		{
			if (items.Count >= ComposerHistoryLimit || string.IsNullOrWhiteSpace(value)) return;
			ReadOnlySpan<char> trimmed = value.AsSpan().TrimStart();
			if (trimmed.Length > 0 && trimmed[0] == '!') return;
			if (seen.Add(value)) items.Add(value);
		}
		for (int index = _sentPrompts.Count - 1; index >= 0; index--)
		{
			Add(_sentPrompts[index]);
		}
		var entries = _chat.Entries();
		for (int index = entries.Count - 1; index >= 0; index--)
		{
			if (items.Count >= ComposerHistoryLimit) break;
			if (entries[index].Role != ChatRole.User) continue;
			Add(UserMessageText.Parse(entries[index].Text).Body);
		}
		_historyItems = items;
		return items;
	}

	private bool HandleComposerHistoryKey(KeyEventArgs key)
	{
		if (_composer.IsReadOnly || _attachments.Count > 0) return false;
		if (key.Key is not (Key.Up or Key.Down)) return false;
		if (key.ShiftKey || key.AltKey || key.ControlKey || key.MetaKey || key.PrimaryKey) return false;
		if (IsComposingNow() || _composer.SelectionLength > 0) return false;

		bool up = key.Key == Key.Up;
		if (_historyIndex < 0)
		{
			if (!up || !ComposerHistory.IsCaretOnVisualEdge(_composer, top: true)) return false;
			var history = BuildComposerHistory();
			if (history.Count == 0) return false;
			_historyDraft = _composer.Text;
			_historyDraftCaret = Math.Clamp(_composer.CaretPosition, 0, _historyDraft.Length);
			_historyIndex = 0;
			ApplyHistoryText(history[0]);
			key.Handled = true;
			return true;
		}

		if (up)
		{
			if (!ComposerHistory.IsCaretOnVisualEdge(_composer, top: true)) return false;
			var history = BuildComposerHistory();
			if (history.Count == 0)
			{
				RestoreHistoryDraft();
				key.Handled = true;
				return true;
			}
			_historyIndex = Math.Min(_historyIndex + 1, history.Count - 1);
			ApplyHistoryText(history[_historyIndex]);
			key.Handled = true;
			return true;
		}

		if (!ComposerHistory.IsCaretOnVisualEdge(_composer, top: false)) return false;
		key.Handled = true;
		if (_historyIndex == 0)
		{
			RestoreHistoryDraft();
			return true;
		}
		var older = BuildComposerHistory();
		if (older.Count == 0)
		{
			RestoreHistoryDraft();
			return true;
		}
		_historyIndex = Math.Max(0, Math.Min(_historyIndex - 1, older.Count - 1));
		ApplyHistoryText(older[_historyIndex]);
		return true;
	}

	private void ApplyHistoryText(string text)
	{
		_applyingHistory = true;
		try
		{
			SetComposerTextUndoable(text, text.Length);
		}
		finally
		{
			_applyingHistory = false;
		}
	}

	private void RestoreHistoryDraft()
	{
		var draft = _historyDraft ?? string.Empty;
		int caret = Math.Clamp(_historyDraftCaret, 0, draft.Length);
		ResetComposerHistory();
		_applyingHistory = true;
		try
		{
			SetComposerTextUndoable(draft, caret);
		}
		finally
		{
			_applyingHistory = false;
		}
	}

	private void SetComposerTextUndoable(string text, int caret)
	{
		int length = _composer.Text.Length;
		if (length != text.Length || !string.Equals(_composer.Text, text, StringComparison.Ordinal))
		{
			// 直接赋 Text 会清空文档的 undo 栈；ReplaceRange 把整段替换记成可撤销的一步。
			_composer.ReplaceRange(0, length, text);
		}
		_composer.MoveCaret(Math.Clamp(caret, 0, text.Length), false);
	}
}

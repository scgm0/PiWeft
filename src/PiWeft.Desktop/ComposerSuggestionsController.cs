using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 系统斜杠命令与候选条目的统一构造：会话与起始页共用同一份名称、描述与图标。
internal static class ComposerCommandCatalog
{
	/// 系统命令排前面：`/` 列表只取前 8 项，模板与技能可能把它挤掉。
	public static readonly (string Name, string Description)[] SystemCommands =
	[
		("plan", "切换计划模式（on / off）"),
		("goal", "目标模式：<目标> / pause / resume / clear"),
		("reload", "重载技能、提示词、主题与上下文文件"),
	];

	/// 把命令名与描述包成候选条目；搜索串预留，过滤时不再每次归一化。
	public static ComposerSuggestion Build(string name, string description)
	{
		var search = string.IsNullOrEmpty(description)
			? SearchText.Normalize(name)
			: string.Concat(SearchText.Normalize(name), " ", SearchText.Normalize(description));
		return new ComposerSuggestion(Icon(name), "/" + name, description, "/" + name + " ", search);
	}

	private static string Icon(string name) => name switch
	{
		"plan" => "list-checks",
		"goal" => "target",
		"reload" => "refresh-cw",
		_ when name.StartsWith("skill:", StringComparison.Ordinal) => "sparkles",
		_ => "file-text",
	};
}

/// 输入框的 `/` 与 `@` 候选浮层：触发检测、键盘导航、采纳替换与工作区文件下钻。
/// 会话页与起始页共用同一套行为，宿主只提供命令目录与当前工作目录。
internal sealed class ComposerSuggestionsController : IDisposable
{
	private const int CommandSuggestionLimit = 8;
	private const int FileSuggestionLimit = 15;
	private const int DirectoryCacheMs = 1000;

	private readonly MultiLineTextBox _box;
	private readonly ComposerSuggestionPanel _panel;
	private readonly Func<string?> _workingDirectory;
	private readonly Func<IReadOnlyList<ComposerSuggestion>> _commandCatalog;
	private IReadOnlyList<ComposerSuggestion> _items = [];
	private int _tokenStart;
	private int _tokenEnd;
	private char _trigger;
	private string _query = string.Empty;
	private bool _suppressed;
	private bool _applying;
	private int _caret = -1;
	private int _selection = -1;
	private bool _disposed;
	private string _cachedDirectoryKey = string.Empty;
	private IReadOnlyList<CachedFileEntry> _cachedDirectoryEntries = [];
	private long _cachedDirectoryAt;

	private readonly record struct SuggestionToken(int Start, int End, char Trigger, string Query);

	/// 目录清单缓存条目：归一化搜索串、标题与插入文本按需算一次，后续按键只做子串比对。
	private sealed class CachedFileEntry(ProjectEntry entry, string cwd)
	{
		private string? _relative;
		private string? _search;
		private string? _title;
		private string? _insert;

		public ProjectEntry Entry { get; } = entry;

		private string Relative => _relative ??= Entry.RelativePath.Replace('\\', '/');

		public string Search => _search ??= SearchText.Normalize(Entry.Name);

		public string Title => _title ??= Entry.IsDirectory ? Relative + "/" : Relative;

		public string Insert => _insert ??= FileInsert(cwd, Entry, Relative);
	}

	public ComposerSuggestionsController(
		MultiLineTextBox box,
		ComposerSuggestionPanel panel,
		Func<string?> workingDirectory,
		Func<IReadOnlyList<ComposerSuggestion>> commandCatalog)
	{
		_box = box;
		_panel = panel;
		_workingDirectory = workingDirectory;
		_commandCatalog = commandCatalog;
		box.EditingStateChanged += OnEditingStateChanged;
	}

	/// 当前候选列表。
	public IReadOnlyList<ComposerSuggestion> Items => _items;

	/// 候选浮层是否展开。
	public bool IsOpen => _panel.IsOpen;

	/// 当前高亮项下标。
	public int SelectedIndex => _panel.SelectedIndex;

	/// 文本变化后重新求值；Esc 关闭的抑制状态在下一次输入时解除。
	public void Refresh()
	{
		if (_disposed || _applying) return;
		RefreshCore(resetSuppressed: true);
	}

	/// 测试用：强制按当前文本与光标重新求值。
	internal void RefreshForTests()
	{
		if (_disposed) return;
		_applying = false;
		RefreshCore(resetSuppressed: true);
	}

	/// 候选面板打开时优先处理导航键；返回 false 的按键继续走发送与文本框逻辑。
	public bool HandleKey(KeyEventArgs key)
	{
		if (_disposed || !_panel.IsOpen) return false;
		var plain = !key.ShiftKey && !key.AltKey && !key.ControlKey && !key.MetaKey;
		switch (key.Key)
		{
			case Key.Down when plain:
				_panel.Move(1);
				key.Handled = true;
				return true;
			case Key.Up when plain:
				_panel.Move(-1);
				key.Handled = true;
				return true;
			case Key.Tab when plain:
				AcceptSelected();
				key.Handled = true;
				return true;
			case Key.Enter when plain:
				// 用户已经把斜杠命令打完整时，回车直接执行命令，不再多按一次。
				if (_trigger == '/' && HasExactCommandMatch()) return false;
				AcceptSelected();
				key.Handled = true;
				return true;
			case Key.Escape:
				key.Handled = true;
				if (_query.Length == 0)
				{
					RemoveToken();
				}
				else
				{
					_suppressed = true;
					Hide();
				}

				return true;
			default:
				return false;
		}
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		_box.EditingStateChanged -= OnEditingStateChanged;
		Hide();
	}

	/// 光标移动只重新检测触发词，不解除 Esc 的抑制。
	private void OnEditingStateChanged()
	{
		if (_disposed || _applying) return;
		var caret = _box.CaretPosition;
		var selection = _box.SelectionLength;
		if (caret == _caret && selection == _selection) return;
		RefreshCore(resetSuppressed: false);
	}

	private void RefreshCore(bool resetSuppressed)
	{
		_caret = _box.CaretPosition;
		_selection = _box.SelectionLength;
		if (resetSuppressed) _suppressed = false;
		if (_box.IsReadOnly || _box.SelectionLength > 0 || _suppressed)
		{
			Hide();
			return;
		}

		if (FindToken() is not { } token)
		{
			Hide();
			return;
		}

		var items = token.Trigger == '/'
			? CommandSuggestions(token.Query)
			: FileSuggestions(token.Query);
		if (items.Count == 0)
		{
			Hide();
			return;
		}

		_items = items;
		_tokenStart = token.Start;
		_tokenEnd = token.End;
		_trigger = token.Trigger;
		_query = token.Query;
		_panel.Show(items, Apply);
	}

	private void Hide()
	{
		_items = [];
		_query = string.Empty;
		_panel.Hide();
	}

	private SuggestionToken? FindToken()
	{
		var text = _box.Text;
		var caret = Math.Clamp(_box.CaretPosition, 0, text.Length);
		if (caret == 0) return null;

		// 触发符必须在当前词首：从光标往回扫到空白或句读边界。
		var start = caret;
		while (start > 0 && !IsBoundary(text[start - 1])) start--;
		if (start >= caret) return null;
		var trigger = text[start];
		if (trigger != '/' && trigger != '@') return null;

		// 引用引号写法 @"..." 不做补全，避免在转义串里改坏路径。
		if (trigger == '@' && start + 1 < text.Length && text[start + 1] == '"') return null;
		var query = text[(start + 1)..caret];
		if (trigger == '@' && query.Contains('"')) return null;

		var end = caret;
		while (end < text.Length && !IsBoundary(text[end])) end++;
		return new SuggestionToken(start, end, trigger, query);
	}

	private static bool IsBoundary(char value) =>
		char.IsWhiteSpace(value) ||
		value is '，' or '。' or '；' or '：' or '！' or '？' or '、' or
			'（' or '）' or '【' or '】' or '「' or '」' or '『' or '』' or '《' or '》' or '〈' or '〉' or
			'…' or '—' or '～' or ',' or ';' or '!';

	private bool HasExactCommandMatch()
	{
		var title = "/" + _query;
		foreach (var item in _items)
		{
			if (string.Equals(item.Title, title, StringComparison.OrdinalIgnoreCase)) return true;
		}

		return false;
	}

	private void AcceptSelected()
	{
		if (_panel.Selected is { } item) Apply(item);
	}

	private void Apply(ComposerSuggestion item)
	{
		if (_disposed) return;
		var text = _box.Text;
		var start = Math.Clamp(_tokenStart, 0, text.Length);
		var end = Math.Clamp(_tokenEnd, start, text.Length);
		var insert = item.Insert;
		_applying = true;
		try
		{
			_box.ReplaceRange(start, end - start, insert);
			_box.MoveCaret(start + insert.Length, false);
		}
		finally
		{
			_applying = false;
		}

		_box.Focus();
		_suppressed = false;
		// 重新求值：选到目录后触发词还在，面板继续列出下一级；选到文件/命令则自然收起。
		RefreshCore(resetSuppressed: false);
	}

	private void RemoveToken()
	{
		var text = _box.Text;
		var start = Math.Clamp(_tokenStart, 0, text.Length);
		var end = Math.Clamp(_tokenEnd, start, text.Length);
		_applying = true;
		try
		{
			_box.ReplaceRange(start, end - start, string.Empty);
			_box.MoveCaret(start, false);
		}
		finally
		{
			_applying = false;
		}

		_suppressed = true;
		_caret = _box.CaretPosition;
		_selection = _box.SelectionLength;
		Hide();
		_box.Focus();
	}

	private IReadOnlyList<ComposerSuggestion> CommandSuggestions(string query)
	{
		var words = SearchText.Words(query);
		List<ComposerSuggestion> results = [with(capacity: CommandSuggestionLimit)];
		foreach (var item in _commandCatalog())
		{
			if (words.Length > 0 && !SearchText.ContainsAll(item.Search, words)) continue;
			results.Add(item);
			if (results.Count >= CommandSuggestionLimit) break;
		}

		return results;
	}

	private IReadOnlyList<ComposerSuggestion> FileSuggestions(string query)
	{
		var normalized = query.Replace('\\', '/');
		if (normalized.Length > 0 &&
			(normalized[0] == '/' || normalized.Contains(':') || normalized.Contains("..", StringComparison.Ordinal)))
		{
			return [];
		}

		var slash = normalized.LastIndexOf('/');
		var directory = slash >= 0 ? normalized[..slash] : string.Empty;
		var leaf = slash >= 0 ? normalized[(slash + 1)..] : normalized;
		var words = SearchText.Words(leaf);
		var cwd = _workingDirectory();
		if (string.IsNullOrEmpty(cwd)) return [];
		var relativeDirectory = directory.Replace('/', Path.DirectorySeparatorChar);
		var key = string.Concat(cwd, "\n", relativeDirectory);
		var now = Environment.TickCount64;
		IReadOnlyList<CachedFileEntry> entries;
		if (string.Equals(key, _cachedDirectoryKey, StringComparison.Ordinal) &&
			now - _cachedDirectoryAt < DirectoryCacheMs)
		{
			entries = _cachedDirectoryEntries;
		}
		else
		{
			var listed = ProjectFiles.List(cwd, relativeDirectory);
			var cached = new List<CachedFileEntry>(listed.Count);
			foreach (var entry in listed)
			{
				cached.Add(new CachedFileEntry(entry, cwd));
			}

			entries = cached;
			_cachedDirectoryKey = key;
			_cachedDirectoryEntries = entries;
			_cachedDirectoryAt = now;
		}

		List<ComposerSuggestion> results = [with(capacity: FileSuggestionLimit)];
		foreach (var cached in entries)
		{
			if (words.Length > 0 && !SearchText.ContainsAll(cached.Search, words)) continue;
			var entry = cached.Entry;
			results.Add(new ComposerSuggestion(
				entry.IsDirectory ? "folder-open" : "file-text",
				cached.Title,
				entry.IsDirectory ? Strings.ComposerSuggestDirectory : Strings.ComposerSuggestFile,
				cached.Insert,
				cached.Search,
				entry.IsDirectory));
			if (results.Count >= FileSuggestionLimit) break;
		}

		return results;
	}

	private static string FileInsert(string cwd, ProjectEntry entry, string relative)
	{
		var needsQuotes = relative.AsSpan().IndexOfAny(' ', '\t', '"') >= 0;
		if (!needsQuotes)
		{
			return entry.IsDirectory ? "@" + relative.TrimEnd('/') + "/" : "@" + relative + " ";
		}

		var full = Path.GetFullPath(Path.Combine(cwd, entry.RelativePath));
		if (entry.IsDirectory)
		{
			full = Path.TrimEndingDirectorySeparator(full) + Path.DirectorySeparatorChar;
		}

		var reference = ComposerDrop.Reference(full);
		return entry.IsDirectory ? reference : reference + " ";
	}
}

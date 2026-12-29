using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Cli;
using PiWeft.CodingAgent.Session;

namespace PiWeft.Desktop;

/// 按会话保存输入框草稿文本。附件、图片与撤销栈不落盘。
/// 单独放 <c>&lt;agentDir&gt;/composer-drafts.json</c>：草稿变化频繁且可能很长，
/// 不和 desktop.json 一起每次重读。
internal sealed class ComposerDraftStore
{
	/// 超过这个长度的草稿不保存，避免一次误粘贴撑大磁盘文件。与 PiDeck 同值。
	internal const int MaxDraftChars = 200_000;

	private static readonly JsonWriterOptions WriterOptions = new()
	{
		Indented = true,
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	private readonly string _path;
	private readonly Dictionary<string, string> _drafts;
	private readonly Lock _gate = new();

	private ComposerDraftStore(string path, Dictionary<string, string> drafts)
	{
		_path = path;
		_drafts = drafts;
	}

	/// 草稿文件路径。
	internal static string FilePath(string? agentDir = null) =>
		System.IO.Path.Combine(agentDir ?? SessionPaths.GetAgentDir(), "composer-drafts.json");

	/// 读取草稿库。文件缺失、损坏或不可读时返回空库，不阻挡启动。
	internal static ComposerDraftStore Load(string? agentDir = null)
	{
		var path = FilePath(agentDir);
		var drafts = new Dictionary<string, string>(StringComparer.Ordinal);
		try
		{
			if (File.Exists(path) &&
				JsonNode.Parse(File.ReadAllText(path)) is JsonObject root &&
				root["drafts"] is JsonObject entries)
			{
				foreach (var pair in entries)
				{
					if (pair.Value is JsonValue value &&
						value.TryGetValue<string>(out var text) &&
						text.Length > 0 &&
						text.Length <= MaxDraftChars)
					{
						drafts[pair.Key] = text;
					}
				}
			}
		}
		catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or
			ArgumentException or NotSupportedException)
		{
			AppLog.Failure(AppLog.For<ComposerDraftStore>(), "Read composer drafts", ex);
		}

		return new ComposerDraftStore(path, drafts);
	}

	/// 取某个会话的草稿文本；空表示没有保存的草稿。
	internal bool TryGet(string key, out string text)
	{
		lock (_gate)
		{
			if (_drafts.TryGetValue(key, out var value))
			{
				text = value;
				return true;
			}
		}

		text = string.Empty;
		return false;
	}

	/// 写入或清除一条草稿。空串、超过上限都删除条目，不截断保存半句。
	internal void Save(string key, string text)
	{
		if (string.IsNullOrEmpty(key))
		{
			return;
		}

		lock (_gate)
		{
			if (ApplyLocked(key, text)) WriteLocked();
		}
	}

	/// 批量写入或清除草稿；有变化时只重写一次磁盘，避免多个标签同时收尾时反复整文件写。
	internal void SaveBatch(IReadOnlyDictionary<string, string> updates)
	{
		if (updates.Count == 0)
		{
			return;
		}

		lock (_gate)
		{
			var changed = false;
			foreach (var (key, text) in updates)
			{
				if (!string.IsNullOrEmpty(key) && ApplyLocked(key, text))
				{
					changed = true;
				}
			}

			if (changed) WriteLocked();
		}
	}

	/// 丢掉一条草稿，例如会话被删除。
	internal void Remove(string key) => Save(key, string.Empty);

	/// 应用一条更新，返回草稿表是否真的变了。空串与超限都按删除处理。
	private bool ApplyLocked(string key, string text)
	{
		if (text.Length == 0 || text.Length > MaxDraftChars)
		{
			return _drafts.Remove(key);
		}

		if (_drafts.TryGetValue(key, out var existing) &&
			string.Equals(existing, text, StringComparison.Ordinal))
		{
			return false;
		}

		_drafts[key] = text;
		return true;
	}

	private void WriteLocked()
	{
		var temporary = _path + ".tmp";
		try
		{
			var directory = System.IO.Path.GetDirectoryName(_path);
			if (!string.IsNullOrEmpty(directory))
			{
				Directory.CreateDirectory(directory);
			}

			// 直接流写 UTF-8 JSON：避免 JsonNode 树 + 整份 JSON 字符串 + UTF-8 字节三份临时拷贝。
			using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
			using (var writer = new Utf8JsonWriter(stream, WriterOptions))
			{
				writer.WriteStartObject();
				writer.WriteNumber("version", 1);
				writer.WriteStartObject("drafts");
				foreach (var (key, text) in _drafts.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
				{
					writer.WriteString(key, text);
				}

				writer.WriteEndObject();
				writer.WriteEndObject();
			}

			// 先写临时文件再原子替换：写盘中途被杀时旧文件仍是完整的一份。
			File.Move(temporary, _path, overwrite: true);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
			ArgumentException or NotSupportedException)
		{
			try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
			AppLog.Failure(AppLog.For<ComposerDraftStore>(), "Write composer drafts", ex);
		}
	}
}

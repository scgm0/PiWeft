using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;

using PiWeft.Ai.Json;
namespace PiWeft.CodingAgent.Compaction;

public static class ContextTokens
{
	public const long EstimatedImageChars = 4800;

	public static long CalculateContextTokens(Usage usage) =>
		usage.TotalTokens != 0
			? usage.TotalTokens
			: usage.Input + usage.Output + usage.CacheRead + usage.CacheWrite;

	private static bool IsUsableUsage(AssistantMessage message) =>
		message.StopReason is not (StopReason.Aborted or StopReason.Error) &&
		CalculateContextTokens(message.Usage) > 0;

	public static (int Index, Usage Usage)? LastAssistantUsage(IReadOnlyList<Message> messages)
	{
		for (var i = messages.Count - 1; i >= 0; i--)
		{
			if (messages[i] is AssistantMessage assistant && IsUsableUsage(assistant))
			{
				return (i, assistant.Usage);
			}
		}

		return null;
	}

	/// 单段文本的估计：CJK 字按 1 token，其余按 4 字符 1 token。
	public static long EstimateTextTokens(string? text)
	{
		var meter = new TextMeter();
		meter.Add(text);
		return meter.Tokens;
	}

	public static long EstimateTokens(Message message)
	{
		var meter = new TextMeter();
		switch (message)
		{
			case SystemMessage system:
				AddSystem(system, ref meter);
				break;
			case UserMessage user:
				AddContent(user.Content, ref meter);
				break;
			case AssistantMessage assistant:
				AddAssistant(assistant, ref meter);
				break;
			case ToolResultMessage result:
				AddBlocks(result.Content, ref meter);
				break;
			case CustomMessage custom:
				if (custom.Raw is { } raw)
				{
					AddRaw(raw, ref meter);
				}
				else
				{
					AddContent(custom.Content, ref meter);
				}

				break;
		}

		return meter.Tokens;
	}

	/// 估算的上下文大小：以最后一次可用用量为基准，其后的内容按估算累加；pi 也这么做，
	/// 以免很长的工具结果被重复计算。
	public static (long Tokens, int? LastUsageIndex) EstimateContextTokens(IReadOnlyList<Message> messages)
	{
		var last = LastAssistantUsage(messages);
		if (last is null)
		{
			long total = 0;
			foreach (var message in messages)
			{
				total += EstimateTokens(message);
			}

			return (total, null);
		}

		long tokens = CalculateContextTokens(last.Value.Usage);
		for (var i = last.Value.Index + 1; i < messages.Count; i++)
		{
			tokens += EstimateTokens(messages[i]);
		}

		return (tokens, last.Value.Index);
	}

	public static bool ShouldCompact(long contextTokens, int contextWindow, CompactionSettings settings) =>
		settings.Enabled && contextTokens > contextWindow - settings.ReserveTokens;

	// CJK 字按 1 token、其余按 4 字符 1 token（billion-context 的 defaultCountTokens）。
	// 延迟正文直接从 UTF-8 数 CJK 码点，不为了计量把整篇解码回 UTF-16。
	private struct TextMeter
	{
		public long Chars;
		public long Cjk;

		public readonly long Tokens => Cjk + (Chars - Cjk + 3) / 4;

		public void Add(string? text)
		{
			if (string.IsNullOrEmpty(text))
			{
				return;
			}

			Chars += text.Length;
			Cjk += CountCjkChars(text);
		}

		public void Add(TextContent text)
		{
			// 流式缓冲还在增长：读 Text 会把当前前缀缓存成快照，后面的增量就再也数不到。
			// 这一拍按纯 ASCII 估，回合结束后 Materialize 过再按 CJK 精确计。
			if (text.IsStreaming)
			{
				Chars += text.TextLength;
				return;
			}

			if (text.IsTextDeferred && text.TryGetUtf8(out var utf8))
			{
				Chars += text.TextLength;
				Cjk += CountCjkUtf8(utf8);
			}
			else
			{
				Add(text.Text);
			}
		}

		public void Add(ThinkingContent thinking)
		{
			// 与正文同理：流式思考一读就缓存当前前缀，之后追加的增量数不到；这拍按长度粗估。
			if (thinking.IsStreaming)
			{
				Chars += thinking.ThinkingLength;
				return;
			}

			if (thinking.IsThinkingDeferred && thinking.TryGetUtf8(out var utf8))
			{
				Chars += thinking.ThinkingLength;
				Cjk += CountCjkUtf8(utf8);
			}
			else
			{
				Add(thinking.Thinking);
			}
		}

		public void AddImage() => Chars += EstimatedImageChars;
	}

	private static bool IsCjk(int codepoint) =>
		codepoint is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3040 and <= 0x30FF) or (>= 0xAC00 and <= 0xD7AF);

	// 跳过 ASCII 段，再按 64 字符小块走托管循环：纯英文工具输出不逐字符走托管码，
	// 中文正文也不会为每个字付一次 IndexOfAny 调用。
	private static long CountCjkChars(string text)
	{
		long count = 0;
		var span = text.AsSpan();
		while (!span.IsEmpty)
		{
			var offset = span.IndexOfAnyExceptInRange('\0', '\x7F');
			if (offset < 0)
			{
				break;
			}

			span = span[offset..];
			var take = Math.Min(64, span.Length);
			for (var index = 0; index < take; index++)
			{
				if (IsCjk(span[index]))
				{
					count++;
				}
			}

			span = span[take..];
		}

		return count;
	}

	private static long CountCjkUtf8(ReadOnlySpan<byte> utf8)
	{
		long count = 0;
		var index = 0;
		while (index < utf8.Length)
		{
			// 先向量化跳过 ASCII 段：工具输出大多是大段英文，逐字节扫浪费在不可能命中的字节上。
			var offset = utf8[index..].IndexOfAnyInRange((byte)0x80, (byte)0xFF);
			if (offset < 0)
			{
				break;
			}

			index += offset;
			var lead = utf8[index];
			if (lead < 0xE0)
			{
				// ASCII 与两字节序列都不是 CJK；两字节再跳一个续字节。
				index += lead >= 0xC0 ? 2 : 1;
				continue;
			}

			if (lead < 0xF0)
			{
				if (index + 2 >= utf8.Length)
				{
					break;
				}

				var codepoint = ((lead & 0x0F) << 12) | ((utf8[index + 1] & 0x3F) << 6) | (utf8[index + 2] & 0x3F);
				if (IsCjk(codepoint))
				{
					count++;
				}

				index += 3;
			}
			else
			{
				// 四字节序列（emoji、少见文字）每个占两个 UTF-16 单元，直接跳过。
				index += 4;
			}
		}

		return count;
	}

	private static void AddSystem(SystemMessage system, ref TextMeter meter)
	{
		AddContent(system.Content, ref meter);
		if (system.Sections is { Count: > 0 } sections)
		{
			foreach (var section in sections.Values)
			{
				meter.Add(section);
			}
		}

		if (system.ToolsAdded is { Count: > 0 } tools)
		{
			foreach (var tool in tools)
			{
				meter.Add(tool.Name);
				meter.Add(tool.Description);
				meter.Add(tool.ParametersJson);
			}
		}
	}

	private static void AddAssistant(AssistantMessage assistant, ref TextMeter meter)
	{
		foreach (var block in assistant.Content)
		{
			switch (block)
			{
				case TextContent text:
					meter.Add(text);
					break;
				case ThinkingContent thinking:
					meter.Add(thinking);
					break;
				case ToolCall call:
					meter.Add(call.Name);
					meter.Add(call.Arguments.ToJsonString(PiJson.NodeOptions));
					break;
			}
		}
	}

	private static void AddContent(MessageContent content, ref TextMeter meter)
	{
		if (content.IsText)
		{
			meter.Add(content.Text);
			return;
		}

		AddBlocks(content.Blocks ?? [], ref meter);
	}

	private static void AddBlocks(IReadOnlyList<ContentBlock> blocks, ref TextMeter meter)
	{
		foreach (var block in blocks)
		{
			switch (block)
			{
				case TextContent text:
					meter.Add(text);
					break;
				case ImageContent:
					meter.AddImage();
					break;
				case ThinkingContent thinking:
					meter.Add(thinking);
					break;
			}
		}
	}

	private static void AddRaw(JsonObject raw, ref TextMeter meter)
	{
		var start = meter.Chars;
		AddRawString(raw, "output", ref meter);
		AddRawString(raw, "command", ref meter);
		AddRawString(raw, "summary", ref meter);

		if (meter.Chars == start && raw["content"] is { } content)
		{
			if (content.GetValueKind() == System.Text.Json.JsonValueKind.String)
			{
				meter.Add(content.GetValue<string>());
			}
			else
			{
				meter.Add(content.ToJsonString(PiJson.NodeOptions));
			}
		}
	}

	private static void AddRawString(JsonObject raw, string name, ref TextMeter meter)
	{
		if (raw[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String)
		{
			meter.Add(raw[name]!.GetValue<string>());
		}
	}
}

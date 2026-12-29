using System.Buffers;
using System.Text;

namespace PiWeft.Ai;

/// ACP 引用标签只属于上下文元数据。所有进入会话、离开 provider、展示正文的路径
/// 共用这一份清理逻辑；工具调用参数与工具结果 details 不经过这里。
public static class AcpTags
{
	public const string Open = "<acp ";
	public const string Close = "</acp>";

	/// 截断的闭标签。写成常量，避免每次切片都生成新的空串。
	private const string CloseHead = "</acp";

	/// 三种标签头合成一份搜索集：绝大多数正文里没有标签，一次扫描就能确定。
	/// 分开做三次 IndexOf 会让每条消息都多扫两遍（会话解析与落盘都走这里）。
	private static readonly SearchValues<string> TagMarkers =
		SearchValues.Create([Open, Close, CloseHead], StringComparison.OrdinalIgnoreCase);

	/// 字符串里是否可能出现标签：只做一次标记扫描，调用方据此跳过整段清理。
	internal static bool HasMarker(string text) => text.AsSpan().ContainsAny(TagMarkers);

	/// 延迟 UTF-8 正文的标记扫描；没有标记时不物化整段正文。
	internal static bool HasMarker(ReadOnlySpan<byte> utf8) => ContentSearch.HasAcpTagMarker(utf8);

	/// 去掉正文里的标签；成对标签包着引用时整段删除，包着正文时保留正文。
	public static string Strip(string text)
	{
		if (!text.AsSpan().ContainsAny(TagMarkers))
		{
			return text;
		}

		var open = text.IndexOf(Open, StringComparison.OrdinalIgnoreCase);
		var loneClose = text.IndexOf(Close, StringComparison.OrdinalIgnoreCase);
		var partialClose = text.IndexOf(CloseHead, StringComparison.OrdinalIgnoreCase);
		if (open < 0 && loneClose < 0 && partialClose < 0)
		{
			return text;
		}

		var builder = new StringBuilder(text.Length);
		var start = 0;
		while (open >= 0)
		{
			var openEnd = text.IndexOf('>', open + Open.Length);
			builder.Append(text, start, open - start);
			if (openEnd < 0)
			{
				// 截断的开标签没有可信的正文边界，整段丢弃。
				start = text.Length;
				break;
			}

			var close = text.IndexOf(Close, openEnd + 1, StringComparison.OrdinalIgnoreCase);
			if (close < 0)
			{
				var truncatedClose = text.IndexOf(CloseHead, openEnd + 1, StringComparison.OrdinalIgnoreCase);
				if (truncatedClose >= 0)
				{
					var truncatedBody = text[(openEnd + 1)..truncatedClose];
					if (!IsRefsOnly(truncatedBody))
					{
						builder.Append(truncatedBody);
					}

					start = text.Length;
					break;
				}

				// 孤立标签：删标签，后面的内容继续保留。
				start = openEnd + 1;
				if (start < text.Length && text[start] == '\n')
				{
					start++;
				}
				open = text.IndexOf(Open, start, StringComparison.OrdinalIgnoreCase);
				continue;
			}

			var body = text[(openEnd + 1)..close];
			if (!IsRefsOnly(body))
			{
				builder.Append(body);
			}

			start = close + Close.Length;
			if (start < text.Length && text[start] == '\n')
			{
				start++;
			}
			open = text.IndexOf(Open, start, StringComparison.OrdinalIgnoreCase);
		}

		var tail = start == 0 ? text : builder.Append(text, start, text.Length - start).ToString();
		return tail
			.Replace(Close, string.Empty, StringComparison.OrdinalIgnoreCase)
			.Replace(CloseHead, string.Empty, StringComparison.OrdinalIgnoreCase);
	}

	/// 同一消息重复打标签时，删掉开头属于引用或旧引用的标签。
	public static string StripLeading(string? text, string reference)
	{
		if (text is null || !text.StartsWith(Open, StringComparison.OrdinalIgnoreCase))
		{
			return text ?? string.Empty;
		}

		var openEnd = text.IndexOf('>');
		if (openEnd < 0)
		{
			return text;
		}

		var close = text.IndexOf(Close, openEnd + 1, StringComparison.OrdinalIgnoreCase);
		if (close < 0)
		{
			return text;
		}

		if (!IsLeadingBody(text[(openEnd + 1)..close], reference))
		{
			return text;
		}

		var after = close + Close.Length;
		if (after < text.Length && text[after] == '\n')
		{
			after++;
		}

		return text[after..];
	}

	/// 只清模型生成的正文与思考；工具结果、ToolCall.Arguments、工具 details 原样保留。
	public static Message Clean(Message message) => message switch
	{
		UserMessage user => user with { Content = CleanContent(user.Content) },
		CustomMessage custom => custom with { Content = CleanContent(custom.Content) },
		AssistantMessage assistant => Clean(assistant),
		_ => message,
	};

	public static AssistantMessage Clean(AssistantMessage message)
	{
		var content = Clean(message.Content);
		return ReferenceEquals(content, message.Content) ? message : message with { Content = content };
	}

	public static MessageContent CleanContent(MessageContent content)
	{
		if (content.IsText)
		{
			var text = content.Text ?? string.Empty;
			var cleaned = Strip(text);
			return string.Equals(text, cleaned, StringComparison.Ordinal) ? content : MessageContent.FromText(cleaned);
		}

		var blocks = content.Blocks;
		if (blocks is null || blocks.Count == 0)
		{
			return content;
		}

		List<ContentBlock>? cleanedBlocks = null;
		for (var index = 0; index < blocks.Count; index++)
		{
			var block = blocks[index];
			switch (block)
			{
				case TextContent text:
				{
					if (!text.HasAcpTagMarker())
					{
						break;
					}

					var original = text.Text;
					var cleaned = Strip(original);
					if (!string.Equals(original, cleaned, StringComparison.Ordinal))
					{
						cleanedBlocks ??= [with(capacity: blocks.Count), .. blocks];
						cleanedBlocks[index] = text with { Text = cleaned };
					}
					break;
				}
				case ThinkingContent thinking:
				{
					if (!thinking.HasAcpTagMarker())
					{
						break;
					}

					var original = thinking.Thinking;
					var cleaned = Strip(original);
					if (!string.Equals(original, cleaned, StringComparison.Ordinal))
					{
						cleanedBlocks ??= [with(capacity: blocks.Count), .. blocks];
						cleanedBlocks[index] = thinking with { Thinking = cleaned };
					}
					break;
				}
			}
		}

		return cleanedBlocks is null ? content : MessageContent.FromBlocks(cleanedBlocks);
	}

	private static IReadOnlyList<ContentBlock> Clean(IReadOnlyList<ContentBlock> source)
	{
		List<ContentBlock>? cleaned = null;
		for (var index = 0; index < source.Count; index++)
		{
			var block = source[index];
			switch (block)
			{
				case TextContent text:
				{
					if (!text.HasAcpTagMarker())
					{
						break;
					}

					var original = text.Text;
					var value = Strip(original);
					if (!string.Equals(original, value, StringComparison.Ordinal))
					{
						cleaned ??= [with(capacity: source.Count), .. source];
						cleaned[index] = text with { Text = value };
					}
					break;
				}
				case ThinkingContent thinking:
				{
					if (!thinking.HasAcpTagMarker())
					{
						break;
					}

					var original = thinking.Thinking;
					var value = Strip(original);
					if (!string.Equals(original, value, StringComparison.Ordinal))
					{
						cleaned ??= [with(capacity: source.Count), .. source];
						cleaned[index] = thinking with { Thinking = value };
					}
					break;
				}
			}
		}

		return cleaned ?? source;
	}

	/// 判断一段开标签正文是否属于「旧引用/空引用」：是的话贴新标签时应把它删掉。
	internal static bool IsLeadingBody(string body, string reference)
	{
		var trimmed = body.Trim();
		return string.Equals(trimmed, reference, StringComparison.Ordinal) || IsRefsOnly(trimmed);
	}

	private static bool IsRefsOnly(string body)
	{
		var index = 0;
		var any = false;
		while (index < body.Length)
		{
			while (index < body.Length && (char.IsWhiteSpace(body[index]) || body[index] is '-' or ',' or '–' or '—'))
			{
				index++;
			}

			if (index >= body.Length)
			{
				break;
			}

			if (body[index] != 'm')
			{
				return false;
			}

			index++;
			var digits = 0;
			while (index < body.Length && char.IsAsciiDigit(body[index]))
			{
				index++;
				digits++;
			}

			if (digits < 4)
			{
				return false;
			}

			any = true;
		}

		return any || body.Trim().Length == 0;
	}
}

/// 流式正文的 ACP 标签过滤：标签可能被 provider 拆到多个 delta，先扣住
/// 未完成的标签头/尾，等下一段补齐后再整段删除，避免半个标签漏到界面上。
public sealed class AcpTagStreamFilter
{
	private string _pending = string.Empty;

	/// 推入一段 delta，返回可以立即显示的文本。
	public string Push(string delta)
	{
		if (delta.Length == 0)
		{
			return string.Empty;
		}

		var text = _pending.Length == 0 ? delta : string.Concat(_pending, delta);
		_pending = string.Empty;
		var hold = HoldStart(text);
		if (hold < 0)
		{
			return AcpTags.Strip(text);
		}

		_pending = text[hold..];
		return AcpTags.Strip(text[..hold]);
	}

	/// 流结束或换轮时吐出暂存内容；未闭合的标签在这里按孤立标签处理。
	public string Flush()
	{
		if (_pending.Length == 0)
		{
			return string.Empty;
		}

		var text = _pending;
		_pending = string.Empty;
		return AcpTags.Strip(text);
	}

	public void Reset() => _pending = string.Empty;

	private static int HoldStart(string text)
	{
		// 用不带空格的 "<acp" 找头，才能扣住 "<acp t" 这种切在标签内部的 delta。
		var open = text.LastIndexOf("<acp", StringComparison.OrdinalIgnoreCase);
		var close = text.LastIndexOf("</acp", StringComparison.OrdinalIgnoreCase);
		if (open > close)
		{
			var openEnd = text.IndexOf('>', open + 4);
			var afterName = open + 4;
			if (openEnd < 0)
			{
				// 标签名后面只能接空格或 '>'，或者文本刚好结束（前缀没传完）；
				// 像 <acpfoo 这样的普通文本不扣住，否则流式会一直卡到 Flush。
				return afterName < text.Length && text[afterName] is not (' ' or '>') ? -1 : open;
			}

			if (afterName >= text.Length || text[afterName] is ' ' or '>')
			{
				return open;
			}
		}

		for (var length = Math.Min(AcpTags.Open.Length, text.Length); length > 0; length--)
		{
			var suffix = text[^length..];
			if (IsPrefix(suffix, AcpTags.Open) && length < AcpTags.Open.Length)
			{
				return text.Length - length;
			}
			if (IsPrefix(suffix, AcpTags.Close) && length < AcpTags.Close.Length)
			{
				// close 还没到齐时，前面的 open 也不能先当孤立标签删掉，否则 ref 会漏出来。
				return open >= 0 ? open : text.Length - length;
			}
		}

		return -1;
	}

	private static bool IsPrefix(string value, string target) =>
		target.StartsWith(value, StringComparison.OrdinalIgnoreCase);
}

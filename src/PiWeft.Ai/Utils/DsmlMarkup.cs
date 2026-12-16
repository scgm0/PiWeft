using System.Text;
using System.Text.RegularExpressions;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai;

/// DeepSeek 的 DSML 工具调用标记。模型偶尔只吐出孤立的闭合标签或半截参数标签，
/// 网关当成普通正文返回，消息以 stop 结束、没有工具调用。残片既不该展示给用户，
/// 也不该回放给模型，否则下一轮会被当成上下文继续模仿。
public static partial class DsmlMarkup
{
	internal const string TagMarker = "DSML";

	private static readonly string[] TagNames = ["tool_calls", "tool_call", "function_calls", "invoke", "parameter", "calls"];

	/// 模型名或供应商名带 DeepSeek 时才清理；其他模型的正文原样保留。
	public static bool IsTarget(string? modelId, string? provider) =>
		(modelId?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ?? false) ||
		(provider?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ?? false);

	/// 按模型对象判断，额外认 compat 里的 <c>streamMarkupHealingPattern=dsml</c>。
	public static bool IsTarget(Model model) =>
		IsTarget(model.Id, model.Provider) ||
		string.Equals(ModelCompat.Text(model, "streamMarkupHealingPattern"), "dsml", StringComparison.OrdinalIgnoreCase);

	/// 去掉正文里的 DSML 标记。代码块与行内代码里的示例保留。
	public static string Strip(string text)
	{
		// 大多数正文既不含标签也不含标记；先做一次向量化的 '<' 扫描。
		if (text.IndexOf('<') < 0 || !text.Contains(TagMarker, StringComparison.OrdinalIgnoreCase))
		{
			return text;
		}

		var quoted = QuotedCode().EnumerateMatches(text.AsSpan());
		if (!quoted.MoveNext())
		{
			return StripUnquoted(text.AsSpan()) ?? text;
		}

		var builder = new StringBuilder(text.Length);
		var cursor = 0;
		var changed = false;
		do
		{
			var match = quoted.Current;
			AppendStripped(builder, text, cursor, match.Index - cursor, ref changed);
			builder.Append(text, match.Index, match.Length);
			cursor = match.Index + match.Length;
		}
		while (quoted.MoveNext());

		AppendStripped(builder, text, cursor, text.Length - cursor, ref changed);
		return changed ? builder.ToString() : text;
	}

	/// 清理助手消息里的 DSML 残片；仅处理正文块，清空的正文块直接删掉。
	public static AssistantMessage Clean(AssistantMessage message)
	{
		if (!IsTarget(message.Model, message.Provider))
		{
			return message;
		}

		IReadOnlyList<ContentBlock> source = message.Content;
		List<ContentBlock>? cleaned = null;
		for (var index = 0; index < source.Count; index++)
		{
			var block = source[index];
			if (block is not TextContent text)
			{
				cleaned?.Add(block);
				continue;
			}

			var value = text.Text;
			var stripped = Strip(value);
			if (ReferenceEquals(stripped, value))
			{
				cleaned?.Add(block);
				continue;
			}

			if (cleaned is null)
			{
				cleaned = [with(capacity: source.Count)];
				for (var copy = 0; copy < index; copy++)
				{
					cleaned.Add(source[copy]);
				}
			}

			if (stripped.AsSpan().Trim().Length > 0)
			{
				cleaned.Add(text with { Text = stripped });
			}
		}

		return cleaned is null ? message : message with { Content = cleaned };
	}

	/// 清理历史投影里的助手消息，避免旧会话的残片继续回放给模型。
	public static IReadOnlyList<Message> CleanMessages(IReadOnlyList<Message> messages)
	{
		List<Message>? cleaned = null;
		for (var index = 0; index < messages.Count; index++)
		{
			var message = messages[index];
			if (message is not AssistantMessage assistant)
			{
				continue;
			}

			var value = Clean(assistant);
			if (ReferenceEquals(value, assistant))
			{
				continue;
			}

			cleaned ??= [with(capacity: messages.Count), .. messages];
			cleaned[index] = value;
		}

		return cleaned ?? messages;
	}

	internal static bool IsClosingTag(ReadOnlySpan<char> tag)
	{
		if (tag.Length < 2 || tag[0] != '<')
		{
			return false;
		}

		var index = 1;
		SkipTagSpace(tag, ref index);
		return index < tag.Length && tag[index] == '/';
	}

	/// 从正则命中的标签开头读出是否闭合与标签名，免得再跑一遍正则。
	internal static bool TryParseTagHead(ReadOnlySpan<char> tag, out bool closing, out int nameStart, out int nameLength)
	{
		closing = false;
		nameStart = 0;
		nameLength = 0;
		if (tag.Length < 2 || tag[0] != '<')
		{
			return false;
		}

		var index = 1;
		SkipTagSpace(tag, ref index);
		if (index < tag.Length && tag[index] == '/')
		{
			closing = true;
			index++;
			SkipTagSpace(tag, ref index);
		}

		if (SkipTagBars(tag, ref index) == 0 ||
			index + TagMarker.Length > tag.Length ||
			!tag.Slice(index, TagMarker.Length).Equals(TagMarker.AsSpan(), StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		index += TagMarker.Length;
		SkipTagSpace(tag, ref index);
		if (SkipTagBars(tag, ref index) == 0)
		{
			return false;
		}

		var start = index;
		while (index < tag.Length && IsTagNameWord(tag[index]))
		{
			index++;
		}

		if (index == start)
		{
			return false;
		}

		nameStart = start;
		nameLength = index - start;
		return true;
	}

	internal static bool IsTagNameWord(char value) => char.IsLetterOrDigit(value) || value == '_';

	internal static string[] Names => TagNames;

	private static void AppendStripped(StringBuilder builder, string text, int start, int length, ref bool changed)
	{
		if (length <= 0)
		{
			return;
		}

		var stripped = StripUnquoted(text.AsSpan(start, length));
		if (stripped is null)
		{
			builder.Append(text, start, length);
			return;
		}

		changed = true;
		builder.Append(stripped);
	}

	/// 去掉未引用片段里的 DSML 标签；没有标签时返回 <see langword="null"/>，调用方保留原串。
	private static string? StripUnquoted(ReadOnlySpan<char> segment)
	{
		if (segment.IndexOf('<') < 0 || !segment.Contains(TagMarker.AsSpan(), StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		var firstIndex = -1;
		var firstLength = 0;
		var lastIndex = -1;
		var lastLength = 0;
		var matches = Tag().EnumerateMatches(segment);
		while (matches.MoveNext())
		{
			var match = matches.Current;
			if (firstIndex < 0)
			{
				firstIndex = match.Index;
				firstLength = match.Length;
			}

			lastIndex = match.Index;
			lastLength = match.Length;
		}

		if (firstIndex < 0)
		{
			return null;
		}

		var first = segment.Slice(firstIndex, firstLength);
		var start = firstIndex;

		// 残缺的调用常留下单独一行的工具名："bash\n<｜DSML｜invoke ...>"。
		// 只在 invoke/parameter 开标签前清理；闭标签或 calls 包裹前那行是正常正文。
		if (!IsClosingTag(first) &&
			TryParseTagHead(first, out _, out var nameStart, out var nameLength))
		{
			var name = first.Slice(nameStart, nameLength);
			if (name.Equals("invoke".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
				name.Equals("parameter".AsSpan(), StringComparison.OrdinalIgnoreCase))
			{
				var lineMatches = TrailingToolLine().EnumerateMatches(segment[..start]);
				if (lineMatches.MoveNext())
				{
					start = lineMatches.Current.Index;
				}
			}
		}

		var last = segment.Slice(lastIndex, lastLength);
		var end = lastIndex + lastLength;
		if (!IsClosingTag(last))
		{
			var blankMatches = BlankLine().EnumerateMatches(segment[end..]);
			end = blankMatches.MoveNext() ? end + blankMatches.Current.Index : segment.Length;
		}

		var before = segment[..start].TrimEnd();
		var after = segment[end..].TrimStart();
		if (before.Length == 0)
		{
			return after.Length == 0 ? string.Empty : after.ToString();
		}

		if (after.Length == 0)
		{
			return before.ToString();
		}

		return string.Concat(before, "\n\n".AsSpan(), after);
	}

	[GeneratedRegex(@"<\s*\/?\s*[\s\u200B]*[｜|]{1,2}[\s\u200B]*DSML[\s\u200B]*[｜|]{1,2}[\s\u200B]*(?:tool_calls|tool_call|function_calls|invoke|parameter|calls)\b[^<>]*>?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex Tag();

	[GeneratedRegex(@"(```|~~~)[\s\S]*?(?:\1|$)|`[^`\n]*`", RegexOptions.CultureInvariant)]
	private static partial Regex QuotedCode();

	[GeneratedRegex(@"\r?\n[ \t]*\r?\n", RegexOptions.CultureInvariant)]
	private static partial Regex BlankLine();

	[GeneratedRegex(@"^[ \t]*[A-Za-z_][\w.-]*[ \t]*\r?\n[ \t]*\z", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
	private static partial Regex TrailingToolLine();

	[GeneratedRegex(@"<\s*\/?\s*[\s\u200B]*[｜|]{1,2}[\s\u200B]*DSML[\s\u200B]*[｜|]{1,2}[\s\u200B]*(?:tool_calls|tool_call|function_calls|invoke|parameter|calls)\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex CompleteTag();

	[GeneratedRegex(@"<\s*\/\s*[\s\u200B]*[｜|]{1,2}[\s\u200B]*DSML[\s\u200B]*[｜|]{1,2}[\s\u200B]*(?:tool_calls|tool_call|function_calls|calls)\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex WrapperCloser();

	[GeneratedRegex(@"<\s*\/\s*[\s\u200B]*[｜|]{1,2}[\s\u200B]*DSML[\s\u200B]*[｜|]{1,2}[\s\u200B]*invoke\b[^<>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex InvokeCloser();

	private static void SkipTagSpace(ReadOnlySpan<char> text, ref int index)
	{
		while (index < text.Length && (char.IsWhiteSpace(text[index]) || text[index] == '\u200B'))
		{
			index++;
		}
	}

	private static int SkipTagBars(ReadOnlySpan<char> text, ref int index)
	{
		var start = index;
		while (index < text.Length && index - start < 2 && text[index] is '｜' or '|')
		{
			index++;
		}

		SkipTagSpace(text, ref index);
		return index - start;
	}
}

/// 流式正文的 DSML 标记过滤：孤立标签直接剥掉；完整包裹块或 invoke 打开后扣住
/// 直到对应闭合标签；可能成为标签前缀的结尾先扣住，等下一个 delta 补齐再判断。
public sealed class DsmlTagStreamFilter
{
	private enum MarkupState
	{
		None,
		Block,
		Invoke,
	}

	private string _pending = string.Empty;
	private MarkupState _markup;

	/// 推入一段 delta，返回可以立即显示的正文。
	public string Push(string delta)
	{
		if (delta.Length == 0)
		{
			return string.Empty;
		}

		var text = _pending.Length == 0 ? delta : string.Concat(_pending, delta);
		_pending = string.Empty;
		if (_markup == MarkupState.None)
		{
			if (text.IndexOf('<') < 0)
			{
				return text;
			}

			if (!text.Contains(DsmlMarkup.TagMarker, StringComparison.OrdinalIgnoreCase))
			{
				var hold = HoldStart(text.AsSpan());
				if (hold < 0)
				{
					return text;
				}

				_pending = text[hold..];
				return hold == 0 ? string.Empty : text[..hold];
			}
		}

		StringBuilder? output = null;
		var cursor = 0;
		while (cursor < text.Length)
		{
			if (_markup != MarkupState.None)
			{
				var closer = _markup == MarkupState.Block
					? DsmlMarkup.WrapperCloser()
					: DsmlMarkup.InvokeCloser();
				var closerMatches = closer.EnumerateMatches(text.AsSpan(cursor));
				if (!closerMatches.MoveNext())
				{
					_pending = text[cursor..];
					return output?.ToString() ?? string.Empty;
				}

				var closerMatch = closerMatches.Current;
				cursor += closerMatch.Index + closerMatch.Length;
				_markup = MarkupState.None;
				continue;
			}

			var tagMatches = DsmlMarkup.CompleteTag().EnumerateMatches(text.AsSpan(cursor));
			if (!tagMatches.MoveNext())
			{
				var hold = HoldStart(text.AsSpan(cursor));
				if (hold < 0)
				{
					if (output is null)
					{
						return cursor == 0 ? text : text[cursor..];
					}

					Append(ref output, text.AsSpan(cursor));
					return output!.ToString();
				}

				var visible = cursor + hold;
				_pending = text[visible..];
				if (output is null)
				{
					if (visible == 0)
					{
						return string.Empty;
					}

					return cursor == 0 ? text[..visible] : text[cursor..visible];
				}

				if (hold > 0)
				{
					Append(ref output, text.AsSpan(cursor, hold));
				}

				return output!.ToString();
			}

			var tag = tagMatches.Current;
			if (tag.Index > 0)
			{
				Append(ref output, text.AsSpan(cursor, tag.Index));
			}

			var tagStart = cursor + tag.Index;
			var tagSpan = text.AsSpan(tagStart, tag.Length);
			cursor = tagStart + tag.Length;
			if (!DsmlMarkup.IsClosingTag(tagSpan) &&
				DsmlMarkup.TryParseTagHead(tagSpan, out _, out var nameStart, out var nameLength))
			{
				var name = tagSpan.Slice(nameStart, nameLength);
				if (IsWrapperName(name))
				{
					_markup = MarkupState.Block;
				}
				else if (name.Equals("invoke".AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					_markup = MarkupState.Invoke;
				}
			}
		}

		return output?.ToString() ?? string.Empty;
	}

	/// 流结束或换轮时丢掉暂存内容；最终消息由 <see cref="DsmlMarkup.Clean"/> 统一清理。
	public void Reset()
	{
		_pending = string.Empty;
		_markup = MarkupState.None;
	}

	private static bool IsWrapperName(ReadOnlySpan<char> name) =>
		name.Equals("calls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("tool_calls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("function_calls".AsSpan(), StringComparison.OrdinalIgnoreCase);

	private static void Append(ref StringBuilder? builder, ReadOnlySpan<char> value)
	{
		if (value.Length == 0)
		{
			return;
		}

		builder ??= new StringBuilder(value.Length);
		builder.Append(value);
	}

	private static int HoldStart(ReadOnlySpan<char> text)
	{
		var open = text.LastIndexOf('<');
		if (open < 0 || text[open..].IndexOf('>') >= 0)
		{
			return -1;
		}

		return CouldBeTagPrefix(text[open..]) ? open : -1;
	}

	private static bool CouldBeTagPrefix(ReadOnlySpan<char> candidate)
	{
		if (candidate.Length == 0 || candidate[0] != '<')
		{
			return false;
		}

		var index = 1;
		SkipSpace(candidate, ref index);
		if (index < candidate.Length && candidate[index] == '/')
		{
			index++;
			SkipSpace(candidate, ref index);
		}

		var bars = SkipBars(candidate, ref index);
		if (index >= candidate.Length)
		{
			return true;
		}

		if (bars == 0)
		{
			return false;
		}

		foreach (var expected in DsmlMarkup.TagMarker)
		{
			if (index >= candidate.Length)
			{
				return true;
			}

			if (char.ToUpperInvariant(candidate[index]) != expected)
			{
				return false;
			}

			index++;
		}

		SkipSpace(candidate, ref index);
		bars = SkipBars(candidate, ref index);
		if (index >= candidate.Length)
		{
			return true;
		}

		if (bars == 0)
		{
			return false;
		}

		var remaining = candidate[index..];
		foreach (var name in DsmlMarkup.Names)
		{
			if (remaining.Length >= name.Length)
			{
				if (!remaining[..name.Length].Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				var next = index + name.Length;
				if (next == candidate.Length || !DsmlMarkup.IsTagNameWord(candidate[next]))
				{
					return true;
				}
			}
			else if (name.AsSpan().StartsWith(remaining, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
		}

		return false;
	}

	private static int SkipBars(ReadOnlySpan<char> text, ref int index)
	{
		var start = index;
		while (index < text.Length && index - start < 2 && text[index] is '｜' or '|')
		{
			index++;
		}

		SkipSpace(text, ref index);
		return index - start;
	}

	private static void SkipSpace(ReadOnlySpan<char> text, ref int index)
	{
		while (index < text.Length && (char.IsWhiteSpace(text[index]) || text[index] == '\u200B'))
		{
			index++;
		}
	}
}

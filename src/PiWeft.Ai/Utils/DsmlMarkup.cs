using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiWeft.Ai.Json;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai;

/// DeepSeek 系模型的文本工具调用标记（带 <c>｜DSML｜</c> 前缀的 DSML 标记，以及不带前缀的
/// Anthropic 风格 <c>&lt;invoke&gt;</c> / <c>&lt;parameter&gt;</c> XML）。模型偶尔只吐出孤立的
/// 闭合标签、半截参数标签或整块调用文本，网关像普通正文一样返回，消息以 stop 结束、没有工具调用。
/// 残片既不该展示给用户，也不该回放给模型，否则下一轮会被当成上下文继续模仿。
public static partial class DsmlMarkup
{
	internal const string TagMarker = "DSML";

	private const string AllTagNames = "tool_calls|tool_call|function_calls|function_call|invoke|parameter|calls|codemode";

	private const string WrapperTagNames = "tool_calls|tool_call|function_calls|function_call|calls";

	private const string DsmlTagPrefix = @"[\s\u200B]*[｜|]{1,2}[\s\u200B]*DSML[\s\u200B]*[｜|]{1,2}[\s\u200B]*";

	// DSML 前缀的闭标签不限定名字：截断或损坏时常出现 </｜DSML｜｜ invocation>、</｜DSML｜｜ c> 这类残片。
	private const string TagHeadPattern = @"<\s*(?:/\s*(?:(?:" + DsmlTagPrefix + @")[A-Za-z0-9_]+\b|(?:antml:)?(?:" + AllTagNames + @")\b)"
		+ @"|(?:(?:" + DsmlTagPrefix + @")(?:" + AllTagNames + @")\b"
		+ @"|(?:antml:)?(?:" + WrapperTagNames + @"|codemode)\b"
		+ @"|(?:antml:)?(?:invoke|parameter)\b(?=[^<>]*\sname\s*=)))";

	private const string TagPattern = TagHeadPattern + @"[^<>]*>?";

	private const string CompleteTagPattern = TagHeadPattern + @"[^<>]*>";

	// DSML 前缀的闭合名放宽到任意词，覆盖 </｜DSML｜｜ invocation> 这类截断残片；
	// 用否定前瞻排除其它已知标签名，免得 </invoke> 提前关掉外层 wrapper 或 parameter 提前关掉 invoke。
	private const string WrapperCloserPattern = @"<\s*\/\s*(?:" + DsmlTagPrefix + @"(?!(?:invoke|parameter|codemode)\b)[A-Za-z0-9_]+\b|(?:antml:)?(?:" + WrapperTagNames + @")\b)[^<>]*>";

	private const string InvokeCloserPattern = @"<\s*\/\s*(?:" + DsmlTagPrefix + @"(?!(?:parameter|codemode|" + WrapperTagNames + @")\b)[A-Za-z0-9_]+\b|(?:antml:)?invoke\b)[^<>]*>";

	private const string CodeModeCloserPattern = @"<\s*\/\s*(?:" + DsmlTagPrefix + @"(?!(?:invoke|parameter|" + WrapperTagNames + @")\b)[A-Za-z0-9_]+\b|(?:antml:)?codemode\b)[^<>]*>";

	private static readonly string[] TagNames =
		["tool_calls", "tool_call", "function_calls", "function_call", "invoke", "parameter", "calls", "codemode"];

	private static readonly string[] TagHintStrings =
		["DSML", "invoke", "parameter", "function_call", "tool_call", "calls", "codemode"];

	private static readonly SearchValues<string> TagHints =
		SearchValues.Create(TagHintStrings, StringComparison.OrdinalIgnoreCase);

	private static readonly byte[][] TagHintUtf8 = Array.ConvertAll(
		TagHintStrings, static hint => Encoding.ASCII.GetBytes(hint.ToLowerInvariant()));

	private static readonly SearchValues<char> QuoteMarkers = SearchValues.Create("`~");

	/// 模型名或供应商名带 DeepSeek 时才清理；其他模型的正文原样保留。
	public static bool IsTarget(string? modelId, string? provider) =>
		(modelId?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ?? false) ||
		(provider?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) ?? false);

	/// 按模型对象判断，额外认 compat 里的 <c>streamMarkupHealingPattern=dsml</c>。
	public static bool IsTarget(Model model) =>
		IsTarget(model.Id, model.Provider) ||
		string.Equals(ModelCompat.Text(model, "streamMarkupHealingPattern"), "dsml", StringComparison.OrdinalIgnoreCase);

	/// 去掉正文里的工具调用标记。代码块与行内代码里的示例保留。
	public static string Strip(string text)
	{
		// 截断的思考常以 </th>、</antml:thinking> 这类思维闭合标签开头；没有后续工具标签时也要先剥掉。
		if (text.IndexOf('<') >= 0 && text.AsSpan().TrimStart().StartsWith("</".AsSpan(), StringComparison.Ordinal))
		{
			var withoutClosers = TrimLeadingLeakClosers(text.AsSpan());
			if (withoutClosers.Length != text.Length)
			{
				text = withoutClosers.ToString();
			}
		}

		// 大多数正文既不含标签也不含标记；先做一次向量化的 '<' 扫描。
		if (text.IndexOf('<') < 0 || !HasTagHint(text.AsSpan()))
		{
			return text;
		}

		if (!text.AsSpan().ContainsAny(QuoteMarkers))
		{
			return StripUnquoted(text.AsSpan(), knownTagged: true) ?? text;
		}

		var span = text.AsSpan();
		var cursor = 0;
		StringBuilder? builder = null;
		while (TryFindQuoted(span, cursor, out var matchIndex, out var matchLength))
		{
			AppendUnquoted(ref builder, text, cursor, matchIndex - cursor);
			if (builder is not null)
			{
				builder.Append(text, matchIndex, matchLength);
			}

			cursor = matchIndex + matchLength;
		}

		AppendUnquoted(ref builder, text, cursor, text.Length - cursor);
		return builder?.ToString() ?? text;
	}

	/// 清理助手消息里的工具调用标记残片；正文和思考块分开处理，清空的块直接删掉。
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
			if (block is TextContent text)
			{
				// 延迟正文里没有 '<' 就不可能含标记；不为一次预检把整段 UTF-8 解成字符串。
				if (text.TryGetUtf8(out var utf8) && utf8.IndexOf((byte)'<') < 0)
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

				EnsureCleaned(ref cleaned, source, index);
				if (stripped.AsSpan().Trim().Length > 0)
				{
					cleaned!.Add(text with { Text = stripped });
				}

				continue;
			}

			if (block is ThinkingContent thinking)
			{
				// 签名里可能单独带着 reasoning summary 文本；即使思考正文延迟且无 '<' 也要先检查签名。
				var signatureChanged = TryCleanThinkingSignature(thinking, out var strippedSignature);
				if (!signatureChanged && thinking.TryGetUtf8(out var utf8) && utf8.IndexOf((byte)'<') < 0)
				{
					cleaned?.Add(block);
					continue;
				}

				var value = thinking.Thinking;
				var stripped = Strip(value);
				if (ReferenceEquals(stripped, value) && !signatureChanged)
				{
					cleaned?.Add(block);
					continue;
				}

				EnsureCleaned(ref cleaned, source, index);
				if (stripped.AsSpan().Trim().Length > 0 || signatureChanged)
				{
					cleaned!.Add(signatureChanged
						? thinking with { Thinking = stripped, ThinkingSignature = strippedSignature }
						: thinking with { Thinking = stripped });
				}

				continue;
			}

			cleaned?.Add(block);
		}

		return cleaned is null ? message : message with { Content = cleaned };

		static void EnsureCleaned(ref List<ContentBlock>? target, IReadOnlyList<ContentBlock> blocks, int upTo)
		{
			if (target is not null)
			{
				return;
			}

			target = [with(capacity: blocks.Count)];
			for (var copy = 0; copy < upTo; copy++)
			{
				target.Add(blocks[copy]);
			}
		}
	}

	// 延迟签名的预检直接在 UTF-8 上做，命中标记才解码成字符串；无泄漏的历史不物化大签名。
	private static bool TryCleanThinkingSignature(ThinkingContent thinking, out string? stripped)
	{
		stripped = null;
		if (!thinking.HasSignature)
		{
			return false;
		}

		if (thinking.TryGetSignatureMemory(out var memory) && !MightStrip(memory.Span))
		{
			return false;
		}

		var signature = thinking.ThinkingSignature;
		var value = StripReasoningSignature(signature);
		if (ReferenceEquals(value, signature))
		{
			return false;
		}

		stripped = value;
		return true;
	}

	/// 回放用的思考签名常原样携带 reasoning summary 文本；只清文本字段，id 与不透明状态保持不动。
	/// 没有命中标记时返回原串，免得为无泄漏的历史重复解析与分配。
	internal static string? StripReasoningSignature(string? signature)
	{
		if (string.IsNullOrEmpty(signature) || !MightStrip(signature))
		{
			return signature;
		}

		JsonNode? root;
		try
		{
			root = JsonNode.Parse(signature);
		}
		catch (JsonException)
		{
			return signature;
		}

		return StripJsonNode(root) ? root!.ToJsonString(PiJson.NodeOptions) : signature;
	}

	private static bool StripJsonNode(JsonNode? node)
	{
		if (node is JsonObject obj)
		{
			List<(string Name, JsonNode Value)>? replacements = null;
			var changed = false;
			foreach (var (name, value) in obj)
			{
				if (value is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
				{
					if (name is "text" or "summary")
					{
						var stripped = Strip(text);
						if (!ReferenceEquals(stripped, text))
						{
							(replacements ??= []).Add((name, JsonValue.Create(stripped)!));
							changed = true;
						}
					}
				}
				else if (StripJsonNode(value))
				{
					changed = true;
				}
			}

			// JsonObject 枚举期间不能改键值（版本号变化会抛），先收集再替换。
			if (replacements is not null)
			{
				foreach (var (name, value) in replacements)
				{
					obj[name] = value;
				}
			}

			return changed;
		}

		if (node is JsonArray array)
		{
			var changed = false;
			for (var index = 0; index < array.Count; index++)
			{
				if (array[index] is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text))
				{
					var stripped = Strip(text);
					if (!ReferenceEquals(stripped, text))
					{
						array[index] = stripped;
						changed = true;
					}
				}
				else if (StripJsonNode(array[index]))
				{
					changed = true;
				}
			}

			return changed;
		}

		return false;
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

		var probe = index;
		if (SkipTagBars(tag, ref probe) > 0)
		{
			index = probe;
			if (index + TagMarker.Length > tag.Length ||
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
		}
		else if (index + 6 <= tag.Length &&
			tag.Slice(index, 6).Equals("antml:".AsSpan(), StringComparison.OrdinalIgnoreCase))
		{
			index += 6;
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

	internal static bool HasTagHint(ReadOnlySpan<char> text) => text.ContainsAny(TagHints);

	/// 文本可能含可剥离的 DSML/XML 工具调用标记：只做 `&lt;` 与标签提示的快速判断。
	public static bool MightStrip(string text) => text.IndexOf('<') >= 0 && HasTagHint(text.AsSpan());

	/// 延迟 UTF-8 正文的标记预检：不把整段正文解成 UTF-16，命中时再由调用方物化清理。
	internal static bool MightStrip(ReadOnlySpan<byte> utf8)
	{
		if (utf8.IndexOf((byte)'<') < 0)
		{
			return false;
		}

		foreach (var hint in TagHintUtf8)
		{
			if (ContentSearch.ContainsAsciiIgnoreCase(utf8, hint))
			{
				return true;
			}
		}

		return false;
	}

	internal static string[] Names => TagNames;

	internal static bool IsWrapperName(ReadOnlySpan<char> name) =>
		name.Equals("calls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("tool_calls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("tool_call".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("function_calls".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
		name.Equals("function_call".AsSpan(), StringComparison.OrdinalIgnoreCase);

	/// 裸 XML 完整开标签要和后面的内容一起判断，否则正文里提一句 <c>&lt;invoke name="bash"&gt;</c>
	/// 会被当成调用头一直删到段尾。带 DSML 标记的标签和闭标签则无歧义。
	internal static bool IsActionableTag(ReadOnlySpan<char> text, int index, int length)
	{
		var tag = text.Slice(index, length);
		if (!TryParseTagHead(tag, out var closing, out var nameStart, out var nameLength))
		{
			return false;
		}

		if (closing || tag[..nameStart].Contains(TagMarker.AsSpan(), StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var hasClosingAngle = tag.Length > 0 && tag[^1] == '>';
		if (!hasClosingAngle)
		{
			// 残缺开标签：到文本末尾或紧邻下一个标签时才当调用残片。
			var after = index + length;
			return after >= text.Length || text[after] == '<';
		}

		var rest = text[(index + length)..];
		if (rest.Length == 0)
		{
			return true;
		}

		if (rest[0] is '\r' or '\n' || !char.IsWhiteSpace(rest[0]))
		{
			// 换行或直接贴正文/子标签是调用泄漏的常见形态；行内 "Use <invoke ...> to ..." 才会走到后面的正文判断。
			return true;
		}

		var probe = 0;
		while (probe < rest.Length && char.IsWhiteSpace(rest[probe]))
		{
			probe++;
		}

		if (probe >= rest.Length)
		{
			// 截断在开标签处，仍按泄漏处理；流式侧会在下一段到达前暂扣这个标签。
			return true;
		}

		if (rest[probe] == '<')
		{
			return true;
		}

		var firstLt = rest.IndexOf('<');
		if (firstLt < 0)
		{
			return false;
		}

		// 行内标签后隔空格接正文时，后面遇到的下一个标签必须就是这个标签的闭标签，
		// 否则只是正文提了一句标签（后面另有真正的调用从另一个开标签开始）。
		var afterFirstLt = rest[firstLt..];
		var name = tag.Slice(nameStart, nameLength);
		var closer = name.Equals("invoke".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
			name.Equals("parameter".AsSpan(), StringComparison.OrdinalIgnoreCase)
			? InvokeCloser()
			: name.Equals("codemode".AsSpan(), StringComparison.OrdinalIgnoreCase)
				? CodeModeCloser()
				: IsWrapperName(name) ? WrapperCloser() : null;
		if (closer is null)
		{
			return false;
		}

		var closerMatches = closer.EnumerateMatches(afterFirstLt);
		return closerMatches.MoveNext() && closerMatches.Current.Index == 0;
	}

	/// 裸 XML 开标签（无 DSML 标记、非闭标签）。
	internal static bool IsBareOpeningTag(ReadOnlySpan<char> tag) =>
		TryParseTagHead(tag, out var closing, out var nameStart, out _) &&
		!closing &&
		!tag[..nameStart].Contains(TagMarker.AsSpan(), StringComparison.OrdinalIgnoreCase);

	private static void AppendUnquoted(ref StringBuilder? builder, string text, int start, int length)
	{
		if (length <= 0)
		{
			return;
		}

		var stripped = StripUnquoted(text.AsSpan(start, length));
		if (stripped is null)
		{
			if (builder is not null)
			{
				builder.Append(text, start, length);
			}

			return;
		}

		if (builder is null)
		{
			builder = new StringBuilder(text.Length);
			builder.Append(text, 0, start);
		}

		builder.Append(stripped);
	}

	/// 去掉未引用片段里的工具调用标签；没有标签时返回 <see langword="null"/>，调用方保留原串。
	private static string? StripUnquoted(ReadOnlySpan<char> segment, bool knownTagged = false)
	{
		if (!knownTagged && (segment.IndexOf('<') < 0 || !HasTagHint(segment)))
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
			if (!IsActionableTag(segment, match.Index, match.Length))
			{
				continue;
			}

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
				var lineStart = FindTrailingToolLineStart(segment[..start]);
				if (lineStart >= 0)
				{
					start = lineStart;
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

		var before = TrimLeadingLeakClosers(segment[..start]).TrimEnd();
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

	/// 找下一段代码引用：三反引号/三波浪号围栏（可跨行到同名闭栏或文末）或行内反引号。
	/// 与原先的惰性正则口径一致，避免每次 Strip 都跑一次回溯正则。
	private static bool TryFindQuoted(ReadOnlySpan<char> text, int start, out int index, out int length)
	{
		index = 0;
		length = 0;
		var cursor = start;
		while (cursor < text.Length)
		{
			var offset = text[cursor..].IndexOfAny(QuoteMarkers);
			if (offset < 0)
			{
				return false;
			}

			var candidate = cursor + offset;
			var marker = text[candidate];
			if (marker == '`' && candidate + 2 < text.Length && text[candidate + 1] == '`' && text[candidate + 2] == '`')
			{
				MatchFence(text, candidate, "```".AsSpan(), out index, out length);
				return true;
			}

			if (marker == '~' && candidate + 2 < text.Length && text[candidate + 1] == '~' && text[candidate + 2] == '~')
			{
				MatchFence(text, candidate, "~~~".AsSpan(), out index, out length);
				return true;
			}

			if (marker == '`')
			{
				var close = candidate + 1;
				while (close < text.Length && text[close] != '`' && text[close] != '\n')
				{
					close++;
				}

				if (close < text.Length && text[close] == '`')
				{
					index = candidate;
					length = close - candidate + 1;
					return true;
				}
			}

			cursor = candidate + 1;
		}

		return false;
	}

	private static void MatchFence(
		ReadOnlySpan<char> text,
		int open,
		ReadOnlySpan<char> delimiter,
		out int index,
		out int length)
	{
		index = open;
		var close = text[(open + delimiter.Length)..].IndexOf(delimiter);
		length = close < 0
			? text.Length - open
			: delimiter.Length * 2 + close;
	}

	/// 匹配残缺调用前单独一行的工具名（如 <c>run\nbash\n&lt;invoke ...&gt;</c>），
	/// 返回该行起始下标。只检查文本末尾一行，避免对长正文跑多行正则。
	private static int FindTrailingToolLineStart(ReadOnlySpan<char> text)
	{
		var end = text.Length;
		while (end > 0 && text[end - 1] is ' ' or '\t')
		{
			end--;
		}

		if (end == 0 || text[end - 1] != '\n')
		{
			return -1;
		}

		var lineEnd = end - 1;
		if (lineEnd > 0 && text[lineEnd - 1] == '\r')
		{
			lineEnd--;
		}

		var lineStart = lineEnd;
		while (lineStart > 0 && text[lineStart - 1] != '\n')
		{
			lineStart--;
		}

		var index = lineStart;
		while (index < lineEnd && text[index] is ' ' or '\t')
		{
			index++;
		}

		if (index >= lineEnd)
		{
			return -1;
		}

		var first = text[index];
		if (first is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z' or '_'))
		{
			return -1;
		}

		index++;
		while (index < lineEnd &&
			(char.IsLetterOrDigit(text[index]) || text[index] is '_' or '.' or '-'))
		{
			index++;
		}

		while (index < lineEnd && text[index] is ' ' or '\t')
		{
			index++;
		}

		return index == lineEnd ? lineStart : -1;
	}

	private static ReadOnlySpan<char> TrimLeadingLeakClosers(ReadOnlySpan<char> text)
	{
		var matches = LeadingLeakClosers().EnumerateMatches(text);
		return matches.MoveNext() ? text[(matches.Current.Index + matches.Current.Length)..] : text;
	}

	[GeneratedRegex(TagPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex Tag();

	[GeneratedRegex(@"\A[ \t\r\n]*(?:</(?:antml:)?(?:think(?:ing)?|thought|analysis|commentary|th)>[ \t]*(?:\r?\n[ \t]*|$))+[ \t\r\n]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex LeadingLeakClosers();

	[GeneratedRegex(@"\r?\n[ \t]*\r?\n", RegexOptions.CultureInvariant)]
	private static partial Regex BlankLine();

	[GeneratedRegex(CompleteTagPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex CompleteTag();

	[GeneratedRegex(WrapperCloserPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex WrapperCloser();

	[GeneratedRegex(InvokeCloserPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex InvokeCloser();

	[GeneratedRegex(CodeModeCloserPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	internal static partial Regex CodeModeCloser();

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

/// 流式正文的工具调用标记过滤：孤立标签直接剥掉；完整包裹块、invoke 或 codemode 打开后扣住
/// 直到对应闭合标签；可能成为标签前缀的结尾先扣住，等下一个 delta 补齐再判断。
public sealed class DsmlTagStreamFilter
{
	private enum MarkupState
	{
		None,
		Block,
		Invoke,
		CodeMode,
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

		if (_markup != MarkupState.None && _pending.Length == 0 && delta.IndexOf('<') < 0)
		{
			// 包裹块内容没有 '<' 就不可能包含闭合标签，直接丢弃整段，不用再跑闭合正则。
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

			if (!DsmlMarkup.HasTagHint(text.AsSpan()))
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
				var closer = _markup switch
				{
					MarkupState.Block => DsmlMarkup.WrapperCloser(),
					MarkupState.CodeMode => DsmlMarkup.CodeModeCloser(),
					_ => DsmlMarkup.InvokeCloser(),
				};
				var closerMatches = closer.EnumerateMatches(text.AsSpan(cursor));
				if (!closerMatches.MoveNext())
				{
					var hold = HoldCloserStart(text.AsSpan(cursor), _markup);
					_pending = hold < 0 ? string.Empty : text[(cursor + hold)..];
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
			var tagStart = cursor + tag.Index;
			var tagSpan = text.AsSpan(tagStart, tag.Length);
			var rest = text.AsSpan(tagStart + tag.Length);
			if (DsmlMarkup.IsBareOpeningTag(tagSpan) && IsWhitespaceOnly(rest))
			{
				// 裸 XML 开标签是否算泄漏取决于后面跟的是调用体还是正文；本段还没给出上下文时先扣住。
				if (tag.Index > 0)
				{
					Append(ref output, text.AsSpan(cursor, tag.Index));
				}

				_pending = text[tagStart..];
				return output?.ToString() ?? string.Empty;
			}

			if (!DsmlMarkup.IsActionableTag(text, tagStart, tag.Length))
			{
				if (tag.Index > 0)
				{
					Append(ref output, text.AsSpan(cursor, tag.Index));
				}

				Append(ref output, tagSpan);
				cursor = tagStart + tag.Length;
				continue;
			}

			if (tag.Index > 0)
			{
				Append(ref output, text.AsSpan(cursor, tag.Index));
			}

			cursor = tagStart + tag.Length;
			if (!DsmlMarkup.IsClosingTag(tagSpan) &&
				DsmlMarkup.TryParseTagHead(tagSpan, out _, out var nameStart, out var nameLength))
			{
				var name = tagSpan.Slice(nameStart, nameLength);
				if (DsmlMarkup.IsWrapperName(name))
				{
					_markup = MarkupState.Block;
				}
				else if (name.Equals("invoke".AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					_markup = MarkupState.Invoke;
				}
				else if (name.Equals("codemode".AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					_markup = MarkupState.CodeMode;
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

	private static readonly string[] WrapperNames = ["tool_calls", "tool_call", "function_calls", "function_call", "calls"];
	private static readonly string[] InvokeNames = ["invoke"];
	private static readonly string[] CodeModeNames = ["codemode"];

	private enum PrefixMatch
	{
		Invalid,
		Partial,
		Complete,
	}

	private static bool IsWhitespaceOnly(ReadOnlySpan<char> text)
	{
		foreach (var ch in text)
		{
			if (!char.IsWhiteSpace(ch))
			{
				return false;
			}
		}

		return true;
	}

	private static int HoldCloserStart(ReadOnlySpan<char> text, MarkupState markup)
	{
		var open = text.LastIndexOf('<');
		if (open < 0)
		{
			return -1;
		}

		var candidate = text[open..];
		if (candidate.IndexOf('>') >= 0)
		{
			return -1;
		}

		return CouldBeCloserPrefix(candidate, markup) ? open : -1;
	}

	private static bool CouldBeCloserPrefix(ReadOnlySpan<char> candidate, MarkupState markup)
	{
		var index = 1;
		SkipSpace(candidate, ref index);
		if (index >= candidate.Length)
		{
			return true;
		}

		if (candidate[index] != '/')
		{
			return false;
		}

		index++;
		SkipSpace(candidate, ref index);
		if (index >= candidate.Length)
		{
			return true;
		}

		if (candidate[index] is '｜' or '|')
		{
			var prefix = MatchDsmlPrefix(candidate, ref index);
			return prefix switch
			{
				PrefixMatch.Invalid => false,
				PrefixMatch.Partial => true,
				// DSML 前缀的闭标签不限定名字：截断名为 invocation/c 的残片也应关掉当前块。
				_ => CouldMatchAnyTagNamePrefix(candidate, index),
			};
		}

		ReadOnlySpan<char> ns = "antml:";
		var remaining = candidate.Length - index;
		if (remaining < ns.Length && ns[..remaining].Equals(candidate[index..], StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		if (remaining >= ns.Length && candidate.Slice(index, ns.Length).Equals(ns, StringComparison.OrdinalIgnoreCase))
		{
			return CouldMatchCloserName(candidate, index + ns.Length, markup);
		}

		return CouldMatchCloserName(candidate, index, markup);
	}

	private static PrefixMatch MatchDsmlPrefix(ReadOnlySpan<char> text, ref int index)
	{
		var bars = 0;
		while (index < text.Length && bars < 2 && text[index] is '｜' or '|')
		{
			index++;
			bars++;
		}

		SkipSpace(text, ref index);
		ReadOnlySpan<char> marker = DsmlMarkup.TagMarker;
		var matched = 0;
		while (matched < marker.Length && index < text.Length)
		{
			if (char.ToUpperInvariant(text[index]) != marker[matched])
			{
				return PrefixMatch.Invalid;
			}

			index++;
			matched++;
		}

		if (matched < marker.Length)
		{
			return PrefixMatch.Partial;
		}

		SkipSpace(text, ref index);
		if (index >= text.Length)
		{
			return PrefixMatch.Partial;
		}

		if (text[index] is not ('｜' or '|'))
		{
			return PrefixMatch.Invalid;
		}

		var closingBars = 0;
		while (index < text.Length && closingBars < 2 && text[index] is '｜' or '|')
		{
			index++;
			closingBars++;
		}

		SkipSpace(text, ref index);
		return PrefixMatch.Complete;
	}

	private static bool CouldMatchAnyTagNamePrefix(ReadOnlySpan<char> candidate, int index)
	{
		while (index < candidate.Length)
		{
			if (!DsmlMarkup.IsTagNameWord(candidate[index]))
			{
				return false;
			}

			index++;
		}

		return true;
	}

	private static bool CouldMatchCloserName(ReadOnlySpan<char> candidate, int index, MarkupState markup)
	{
		if (index >= candidate.Length)
		{
			return true;
		}

		ReadOnlySpan<string> names = markup switch
		{
			MarkupState.Block => WrapperNames,
			MarkupState.Invoke => InvokeNames,
			_ => CodeModeNames,
		};
		var remaining = candidate[index..];
		foreach (var name in names)
		{
			if (remaining.Length >= name.Length)
			{
				if (!remaining[..name.Length].Equals(name.AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				var next = index + name.Length;
				if (next >= candidate.Length || !DsmlMarkup.IsTagNameWord(candidate[next]))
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
		var closing = index < candidate.Length && candidate[index] == '/';
		if (closing)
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
			return closing && candidate.Length - index == 0
				? true
				: CouldBeBareTagPrefix(candidate, index);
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

		if (closing)
		{
			return CouldMatchAnyTagNamePrefix(candidate, index);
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

	private static bool CouldBeBareTagPrefix(ReadOnlySpan<char> candidate, int index)
	{
		const string NamespacePrefix = "antml:";
		var remaining = candidate[index..];
		if (remaining.Length <= NamespacePrefix.Length &&
			NamespacePrefix.AsSpan().StartsWith(remaining, StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		if (remaining.StartsWith(NamespacePrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
		{
			index += NamespacePrefix.Length;
			remaining = candidate[index..];
			if (remaining.Length == 0)
			{
				return true;
			}
		}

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

	private static void SkipTagSpace(ReadOnlySpan<char> text, ref int index)
	{
		while (index < text.Length && (char.IsWhiteSpace(text[index]) || text[index] == '\u200B'))
		{
			index++;
		}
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

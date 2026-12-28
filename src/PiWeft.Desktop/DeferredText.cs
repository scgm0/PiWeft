using System.Buffers;
using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.ContextFold;

namespace PiWeft.Desktop;

/// 已落盘消息正文的延迟来源：只持有内容块，真的要字符串时才拼接。
/// 工具结果常在几十 KB 量级，投影时拼一次就等于把这段 UTF-16 常驻到时间线里；
/// 表头摘要、行高估算这类有界消费方走 <see cref="Prefix"/>，只解码开头那一小段。
/// 不缓存拼好的整篇：缓存一次就等于把省下的常驻又请回来。
internal sealed class DeferredText
{
	private readonly IReadOnlyList<ContentBlock> _blocks;
	private readonly int _length;
	private readonly bool _stripTags;
	private readonly bool _stripTerminal;
	private readonly bool _stripDsml;
	// 思考块按原 ThinkingOf 的口径用双换行拼接；只有确认不含标签与非空判定歧义时才走延迟来源。
	private readonly bool _thinking;
	private bool? _hasTagMarkers;
	private int _logicalLength = -1;

	public DeferredText(
		IReadOnlyList<ContentBlock> blocks, bool stripTags = false, bool stripTerminal = false, bool stripDsml = false,
		bool thinking = false)
	{
		_blocks = blocks;
		_stripTags = stripTags;
		_stripTerminal = stripTerminal;
		_stripDsml = stripDsml;
		_thinking = thinking;
		var length = 0;
		var first = true;
		foreach (var block in blocks)
		{
			if (thinking)
			{
				if (block is ThinkingContent { Redacted: not true } thought && thought.ThinkingLength > 0)
				{
					if (!first) length += 2;
					length += thought.ThinkingLength;
					first = false;
				}
			}
			else if (block is TextContent text)
			{
				length += text.TextLength;
			}
		}

		_length = length;
	}

	public int Length => _logicalLength >= 0
		? _logicalLength
		: !_thinking && NeedsTransformedMaterialization()
			? (_logicalLength = Materialize().Length)
			: _length;

	/// 正文为空时不必建来源：空块表比一个对象更省，也让「没有正文」这件事只有一个表示。
	public static DeferredText? Of(
		IReadOnlyList<ContentBlock>? blocks, bool stripTags = false, bool stripTerminal = false, bool stripDsml = false)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return null;
		}

		var source = new DeferredText(blocks, stripTags, stripTerminal, stripDsml);
		return source._length == 0 ? null : source;
	}

	/// 思考正文的延迟来源：多个 ThinkingContent 以双换行拼接，不额外复制一份整段字符串。
	public static DeferredText? OfThinking(IReadOnlyList<ContentBlock>? blocks)
	{
		if (blocks is null || blocks.Count == 0)
		{
			return null;
		}

		var source = new DeferredText(blocks, thinking: true);
		return source._length == 0 ? null : source;
	}

	/// 两份来源内容相同：同一批内容块（消息对象在会话生命周期内不变）且剥离规则一致才算同一段正文。
	public bool SameAs(DeferredText? other) => other is not null &&
		ReferenceEquals(_blocks, other._blocks) &&
		_stripTags == other._stripTags && _stripTerminal == other._stripTerminal && _stripDsml == other._stripDsml &&
		_thinking == other._thinking;

	/// 零物化的子串判定：搜索每按一个键会问每一行一次，整篇 Materialize
	/// 会为几十 KB 的工具结果各造一个大字符串。这里逐块扫描；跨块用可跨多块的尾重叠缓冲比对。
	public bool Contains(string value, StringComparison comparison)
	{
		if (value.Length == 0) return true;
		if (value.Length > _length) return false;
		if (_thinking)
		{
			return ContainsThinking(value, comparison);
		}

		// 折叠标签、终态行与 DSML 标记会改写正文；绝大多数正文没有这些标记，无标记时直接走原块扫描。
		if (NeedsTransformedMaterialization())
		{
			return Materialize().Contains(value, comparison);
		}
		if (_blocks.Count == 1 && _blocks[0] is TextContent only)
		{
			return only.Contains(value, comparison);
		}
		if (value.Length == 1)
		{
			foreach (var block in _blocks)
			{
				if (block is TextContent text && text.Contains(value[0], comparison)) return true;
			}
			return false;
		}

		// 多块拼接：块内用字节级搜索，块边界只拼相邻的尾部/前缀，避免每按一个键解码整篇。
		var overlap = value.Length - 1;
		var tail = string.Empty;
		foreach (var block in _blocks)
		{
			if (block is not TextContent text) continue;
			if (text.Contains(value, comparison)) return true;
			var head = text.Prefix(Math.Min(overlap, text.TextLength));
			if (tail.Length > 0 && string.Concat(tail, head).Contains(value, comparison)) return true;
			var piece = text.TextLength <= overlap
				? text.Prefix(text.TextLength)
				: text.Suffix(overlap);
			if (piece.Length >= overlap)
			{
				tail = piece.Length == overlap ? piece : piece[^overlap..];
			}
			else
			{
				var combined = string.Concat(tail, piece);
				tail = combined.Length <= overlap ? combined : combined[^overlap..];
			}
		}
		return false;
	}

	private bool ContainsThinking(string value, StringComparison comparison)
	{
		if (_blocks.Count == 1 && TryThinkingBlock(_blocks[0], out var single))
		{
			return single.Contains(value, comparison);
		}

		if (value.Length == 1)
		{
			var count = 0;
			foreach (var block in _blocks)
			{
				if (!TryThinkingBlock(block, out var thought)) continue;
				count++;
				if (thought.Contains(value[0], comparison)) return true;
			}
			return count > 1 && value[0] == '\n';
		}

		// 多块按双换行拼接：块内字节搜索，跨块只拼相邻尾部/前缀，避免把整段思考解码出来。
		var overlap = value.Length - 1;
		var tail = string.Empty;
		var firstBlock = true;
		foreach (var block in _blocks)
		{
			if (!TryThinkingBlock(block, out var thought)) continue;
			if (thought.Contains(value, comparison)) return true;
			var head = thought.Prefix(Math.Min(overlap, thought.ThinkingLength));
			if (!firstBlock && string.Concat(tail, "\n\n", head).Contains(value, comparison)) return true;
			var piece = thought.ThinkingLength <= overlap
				? thought.Prefix(thought.ThinkingLength)
				: thought.Suffix(overlap);
			var combined = firstBlock ? piece : string.Concat(tail, "\n\n", piece);
			tail = combined.Length <= overlap ? combined : combined[^overlap..];
			firstBlock = false;
		}
		return false;
	}

	private static bool TryThinkingBlock(ContentBlock block, out ThinkingContent thinking)
	{
		if (block is ThinkingContent { Redacted: not true } found && found.ThinkingLength > 0)
		{
			thinking = found;
			return true;
		}

		thinking = null!;
		return false;
	}

	private bool HasTagMarkers()
	{
		if (_hasTagMarkers is { } cached)
		{
			return cached;
		}

		var found = false;
		foreach (var block in _blocks)
		{
			if (block is TextContent text && text.HasAcpTagMarker())
			{
				found = true;
				break;
			}
		}

		_hasTagMarkers = found;
		return found;
	}

	private bool NeedsTransformedMaterialization() =>
		_stripTerminal || _stripDsml || (_stripTags && HasTagMarkers());

	public string Materialize()
	{
		if (_length == 0)
		{
			return string.Empty;
		}

		if (_thinking)
		{
			var thoughtBuilder = new StringBuilder(_length);
			var firstThought = true;
			foreach (var block in _blocks)
			{
				if (!TryThinkingBlock(block, out var thought)) continue;
				if (!firstThought) thoughtBuilder.Append("\n\n");
				firstThought = false;
				thoughtBuilder.Append(thought.Thinking);
			}

			return thoughtBuilder.ToString();
		}

		var builder = new StringBuilder(_length);
		foreach (var block in _blocks)
		{
			if (block is TextContent text)
			{
				builder.Append(text.Text);
			}
		}

		var value = builder.ToString();
		if (_stripTerminal)
		{
			value = GoalMode.StripTerminal(value);
		}

		if (_stripTags)
		{
			value = FoldText.StripTags(value);
		}

		return _stripDsml ? DsmlMarkup.Strip(value) : value;
	}

	/// 取区间内的字符，只解码与该区间相交的内容块。
	public string Slice(int start, int count)
	{
		if (!_thinking && NeedsTransformedMaterialization())
		{
			var full = Materialize();
			var from = Math.Clamp(start, 0, full.Length);
			return full.Substring(from, Math.Clamp(count, 0, full.Length - from));
		}

		var total = Length;
		start = Math.Clamp(start, 0, total);
		count = Math.Clamp(count, 0, total - start);
		if (count == 0)
		{
			return string.Empty;
		}

		var builder = new StringBuilder(Math.Min(count, 4096));
		if (_thinking)
		{
			AppendThinkingSlice(builder, start, count);
			return builder.ToString();
		}

		var offset = 0;
		foreach (var block in _blocks)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			var blockLength = text.TextLength;
			if (offset + blockLength <= start)
			{
				offset += blockLength;
				continue;
			}

			var localStart = Math.Max(0, start - offset);
			var take = Math.Min(blockLength - localStart, count - builder.Length);
			builder.Append(localStart == 0 ? text.Prefix(take) : text.Slice(localStart, take));
			offset += blockLength;
			if (builder.Length >= count)
			{
				break;
			}
		}

		return builder.ToString();
	}

	/// 有界预览：只解码开头需要的那几个字符，不产生整篇字符串。
	public string Prefix(int maxCharacters)
	{
		if (maxCharacters <= 0 || _length == 0)
		{
			return string.Empty;
		}

		if (!_thinking && NeedsTransformedMaterialization())
		{
			var full = Materialize();
			return full[..Math.Min(maxCharacters, full.Length)];
		}

		if (_thinking)
		{
			return Slice(0, Math.Min(maxCharacters, _length));
		}

		var builder = new StringBuilder(Math.Min(_length, maxCharacters));
		foreach (var block in _blocks)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			var need = maxCharacters - builder.Length;
			if (need <= 0)
			{
				break;
			}

			builder.Append(text.Prefix(need));
		}

		var value = builder.ToString();
		if (_stripTerminal)
		{
			value = GoalMode.StripTerminal(value);
		}

		if (_stripTags)
		{
			value = FoldText.StripTags(value);
		}

		return _stripDsml ? DsmlMarkup.Strip(value) : value;
	}

	/// 第 <paramref name="index"/> 个字符。随机访问要解码所在块；打字机只用在流式行上，这里不是热路径。
	public char At(int index)
	{
		if (!_thinking && NeedsTransformedMaterialization())
		{
			var full = Materialize();
			return (uint)index < (uint)full.Length ? full[index] : '\0';
		}

		if ((uint)index >= (uint)_length)
		{
			return '\0';
		}

		var offset = 0;
		if (_thinking)
		{
			var first = true;
			foreach (var block in _blocks)
			{
				if (!TryThinkingBlock(block, out var thought)) continue;
				if (!first)
				{
					if (index < offset + 2)
					{
						return '\n';
					}

					offset += 2;
				}

				var blockLength = thought.ThinkingLength;
				if (index < offset + blockLength)
				{
					return thought.At(index - offset);
				}

				offset += blockLength;
				first = false;
			}

			return '\0';
		}

		foreach (var block in _blocks)
		{
			if (block is not TextContent text)
			{
				continue;
			}

			var blockLength = text.TextLength;
			if (index < offset + blockLength)
			{
				return text.At(index - offset);
			}

			offset += blockLength;
		}

		return '\0';
	}

	private void AppendThinkingSlice(StringBuilder builder, int start, int count)
	{
		var offset = 0;
		var first = true;
		foreach (var block in _blocks)
		{
			if (!TryThinkingBlock(block, out var thought)) continue;
			if (!first)
			{
				AppendSlice(builder, "\n\n", offset, start, count);
				offset += 2;
			}

			AppendThinkingSlice(builder, thought, offset, start, count);
			offset += thought.ThinkingLength;
			first = false;
			if (offset >= start + count)
			{
				break;
			}
		}
	}

	private static void AppendSlice(StringBuilder builder, string source, int segmentOffset, int start, int count)
	{
		var segmentEnd = segmentOffset + source.Length;
		var from = Math.Max(start, segmentOffset);
		var to = Math.Min(start + count, segmentEnd);
		if (to > from)
		{
			builder.Append(source, from - segmentOffset, to - from);
		}
	}

	private static void AppendThinkingSlice(
		StringBuilder builder, ThinkingContent thought, int segmentOffset, int start, int count)
	{
		var segmentEnd = segmentOffset + thought.ThinkingLength;
		var from = Math.Max(start, segmentOffset);
		var to = Math.Min(start + count, segmentEnd);
		if (to > from)
		{
			builder.Append(thought.Slice(from - segmentOffset, to - from));
		}
	}
}

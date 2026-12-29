using System.Buffers.Text;
using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using PiWeft.Ai.Json;

namespace PiWeft.Ai;

/// 助手或用户消息中的一个内容块，对应 <c>TextContent | ThinkingContent | ImageContent | ToolCall</c>
/// （来自 <c>@earendil-works/pi-ai</c>）。序列化时带显式的 <c>type</c> 判别字段。
/// <c>closed</c> 把可行类固定在程序集内，处理内容块的 switch 由编译器验证是否兑尽所有情形。
[JsonConverter(typeof(ContentBlockJsonConverter))]
public closed record ContentBlock
{
	public abstract string Type { get; }
}

/// 正文块。超过 <see cref="DeferredTextThreshold"/> 的正文只留 UTF-8 字节，<see cref="Text"/> 访问时再解码。
/// 工具输出常在几十 KB 量级，常驻 UTF-16 是大会话托管堆占用的主要来源（约为文件的 2×）。
public sealed record TextContent : ContentBlock
{
	/// 正文超过这个字符数就改存 UTF-8。2 KiB 以下解码开销和字符串本身都不值得延迟；
	/// 会话里 2–8 KiB 的正文块数量多，常驻 UTF-16 仍能省出可观的堆。
	public const int DeferredTextThreshold = 2048;

	private byte[]? _utf8;
	private int _length;
	private string? _text;
	// 流式来源：provider 每个 delta 只 append 进 StringBuilder，快照共享同一个实例。
	// 没有它就变成每个 delta 一次 ToString()，长回复的分配是 O(n²)。
	private StringBuilder? _streaming;
	private string? _streamingText;

	public override string Type => "text";

	/// 正文。延迟存储的正文每次访问都重新解码，不做常驻缓存：一旦缓存，第一次读就把省下的
	/// UTF-16 又常驻回来了。反复读同一段大正文的调用方应当自己持有结果。
	/// 流式来源不同：它只在读取时物化一次并缓存，否则最终消息被渲染、写盘、导出会各解一遍。
	public string Text
	{
		get
		{
			if (_streaming is { } streaming)
			{
				return _streamingText ??= streaming.ToString();
			}

			return _text ?? (_utf8 is null ? string.Empty : Encoding.UTF8.GetString(_utf8));
		}
		init
		{
			_text = value ?? string.Empty;
			_utf8 = null;
			_streaming = null;
			_streamingText = null;
			_length = _text.Length;
		}
	}

	/// 正文字符数。延迟存储时不需要解码。
	public int TextLength => _streaming?.Length ?? _length;

	/// 流式正文：delta 追加进 <paramref name="buffer"/>，本实例共享它，读取 <see cref="Text"/> 时才物化。
	internal static TextContent FromStreaming(StringBuilder buffer) => new() { _streaming = buffer };

	/// 是否还挂着流式缓冲。
	internal bool IsStreaming => _streaming is not null;

	/// 落成普通块：物化正文并松开 StringBuilder，最终消息不再按三倍占内存。
	internal TextContent Materialize() => _streaming is null ? this : this with { Text = Text };

	/// 正文前 <paramref name="maxCharacters"/> 个字符。延迟存储时只解码覆盖这段的字节：
	/// 摘要、单行预览这类有界消费方不该为一两个前缀字符把几十 KB 的正文整篇解出来。
	public string Prefix(int maxCharacters)
	{
		if (maxCharacters <= 0 || TextLength == 0)
		{
			return string.Empty;
		}

		if (_streaming is { } streaming)
		{
			// 直接取 buffer，不走 Text 的缓存：缓存只服务整篇读取，前缀不该依赖它是否已经物化。
			return streaming.Length <= maxCharacters
				? streaming.ToString()
				: streaming.ToString(0, maxCharacters);
		}

		if (_text is not null)
		{
			return _text.Length <= maxCharacters ? _text : _text[..maxCharacters];
		}

		if (_utf8 is null)
		{
			return string.Empty;
		}

		if (maxCharacters >= _length)
		{
			return Text;
		}

		var limit = Math.Min(maxCharacters, _length);
		return Utf8Decode.Exact(_utf8, 0, _utf8.Length, limit)
			?? Text[..limit];
	}

	/// 取 <paramref name="start"/> 起 <paramref name="count"/> 个 UTF-16 字符；延迟正文从起点附近开始解码，不整块物化。
	internal string Slice(int start, int count)
	{
		start = Math.Clamp(start, 0, TextLength);
		count = Math.Clamp(count, 0, TextLength - start);
		if (count == 0)
		{
			return string.Empty;
		}

		if (start == 0)
		{
			return Prefix(count);
		}

		if (_streaming is { } streaming)
		{
			return streaming.ToString(start, count);
		}

		if (_text is not null)
		{
			return _text.Substring(start, count);
		}

		if (_utf8 is not { } utf8)
		{
			return string.Empty;
		}

		var remaining = start;
		var byteOffset = 0;
		while (remaining > 0)
		{
			if (byteOffset >= utf8.Length)
			{
				return string.Empty;
			}

			var status = Rune.DecodeFromUtf8(utf8.AsSpan(byteOffset), out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				break;
			}

			var length = rune.Utf16SequenceLength;
			if (remaining < length)
			{
				// 切片起点落在代理对中间：退回字符串路径保持与内联 Substring 一致。
				return Text.Substring(start, count);
			}

			remaining -= length;
			byteOffset += consumed;
		}

		if (remaining != 0)
		{
			return Text.Substring(start, count);
		}

		var take = count;
		var byteCount = (int)Math.Min(utf8.Length - byteOffset, ((long)take * 4) + 4);
		if (Utf8Decode.Exact(utf8, byteOffset, byteCount, take) is { } sliced)
		{
			return sliced;
		}

		// 切在代理对中间等边界：退回完整字符串路径，保持 UTF-16 切片语义。
		var full = Text;
		var from = Math.Min(start, full.Length);
		return full.Substring(from, Math.Min(take, full.Length - from));
	}

	/// 第 <paramref name="index"/> 个 UTF-16 字符；延迟正文按字节扫描定位，不整块解码。
	internal char At(int index)
	{
		if ((uint)index >= (uint)TextLength)
		{
			return '\0';
		}

		if (_streaming is { } streaming)
		{
			return streaming[index];
		}

		if (_text is not null)
		{
			return _text[index];
		}

		if (_utf8 is not { } utf8)
		{
			return '\0';
		}

		var remaining = index;
		var span = utf8.AsSpan();
		Span<char> pair = stackalloc char[2];
		while (!span.IsEmpty)
		{
			var status = Rune.DecodeFromUtf8(span, out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				return '\uFFFD';
			}

			span = span[consumed..];
			var length = rune.Utf16SequenceLength;
			if (remaining < length)
			{
				_ = rune.EncodeToUtf16(pair);
				return pair[remaining];
			}

			remaining -= length;
		}

		return '\0';
	}

	/// 末尾 <paramref name="maxCharacters"/> 个 UTF-16 字符；延迟正文只解码尾部字节。
	internal string Suffix(int maxCharacters)
	{
		if (maxCharacters <= 0 || TextLength == 0)
		{
			return string.Empty;
		}

		if (_streaming is not null)
		{
			var streamed = Text;
			return streamed.Length <= maxCharacters ? streamed : streamed[^maxCharacters..];
		}

		if (_text is not null)
		{
			return _text.Length <= maxCharacters ? _text : _text[^maxCharacters..];
		}

		if (_utf8 is null)
		{
			return string.Empty;
		}

		var take = Math.Min(maxCharacters, _length);
		if (take >= _length)
		{
			return Text;
		}

		var remaining = take;
		var bytesEnd = _utf8.Length;
		var filled = 0;
		while (bytesEnd > 0 && filled < remaining)
		{
			var status = Rune.DecodeLastFromUtf8(_utf8.AsSpan(0, bytesEnd), out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				break;
			}

			var length = rune.Utf16SequenceLength;
			if (filled + length > remaining)
			{
				break;
			}

			bytesEnd -= consumed;
			filled += length;
		}

		if (filled < take)
		{
			var full = Text;
			return full[^take..];
		}

		return Utf8Decode.Exact(_utf8, bytesEnd, _utf8.Length - bytesEnd, take)
			?? Text[^take..];
	}

	/// <summary>把正文前 <paramref name="maxCharacters"/> 个字符复制到 <paramref name="destination"/>，返回写入字符数。</summary>
	public int CopyPrefix(int maxCharacters, Span<char> destination)
	{
		var limit = Math.Min(Math.Min(Math.Max(0, maxCharacters), destination.Length), TextLength);
		if (limit <= 0)
		{
			return 0;
		}

		if (_streaming is { } streaming)
		{
			streaming.CopyTo(0, destination[..limit], limit);
			return limit;
		}

		if (_text is not null)
		{
			_text.AsSpan(0, limit).CopyTo(destination);
			return limit;
		}

		if (_utf8 is not { } utf8)
		{
			return 0;
		}

		// UTF-8 解码直接写进调用方的缓冲；多取 4 字节保证末尾字符不被截断，
		// DestinationTooSmall 时已写满目标容量，不会写半个字符。
		var byteCount = (int)Math.Min(utf8.Length, ((long)limit * 4) + 4);
		_ = System.Text.Unicode.Utf8.ToUtf16(utf8.AsSpan(0, byteCount), destination[..limit], out _, out var charsWritten);
		if (charsWritten < limit)
		{
			// 目标窗口切在代理对中间：内联字符串语义允许半个代理项，回退到字符串拷贝。
			Text.AsSpan(0, limit).CopyTo(destination);
			return limit;
		}

		return charsWritten;
	}

	/// 正文是否只存在 UTF-8 里（调试、测试与诊断用）。
	public bool IsTextDeferred => _utf8 is not null;

	/// 正文是否含有非空白字符。延迟正文按 UTF-8 逐码点扫描，不物化整段文本。
	internal bool HasNonWhitespace()
	{
		if (_streaming is { } streaming)
		{
			foreach (var chunk in streaming.GetChunks())
			{
				if (!IsWhiteSpaceOnly(chunk.Span))
				{
					return true;
				}
			}

			return false;
		}

		if (_utf8 is { } utf8)
		{
			return ContentSearch.HasNonWhitespace(utf8);
		}

		return !string.IsNullOrWhiteSpace(_text);
	}

	internal static bool IsWhiteSpaceOnly(ReadOnlySpan<char> chars)
	{
		foreach (var ch in chars)
		{
			if (!char.IsWhiteSpace(ch))
			{
				return false;
			}
		}

		return true;
	}

	/// 搜索用子串判定：延迟正文直接在 UTF-8 上找，避免每按一个键把大段正文解码成字符串。
	internal bool Contains(string value, StringComparison comparison)
	{
		if (value.Length == 0)
		{
			return true;
		}

		if (value.Length > TextLength)
		{
			return false;
		}

		if (_streaming is not null)
		{
			return Text.Contains(value, comparison);
		}

		if (_text is not null)
		{
			return _text.Contains(value, comparison);
		}

		return _utf8 is not null && ContentSearch.Contains(_utf8, value, comparison);
	}

	/// 单字符搜索判定：延迟正文只扫字节。
	internal bool Contains(char value, StringComparison comparison)
	{
		if (_streaming is not null)
		{
			return Text.Contains(value, comparison);
		}

		if (_text is not null)
		{
			return _text.Contains(value, comparison);
		}

		return _utf8 is not null && ContentSearch.Contains(_utf8, value, comparison);
	}

	/// 是否可能含有 ACP 引用标签；延迟正文只扫 UTF-8 字节，不物化整段文本。
	internal bool HasAcpTagMarker()
	{
		if (_streaming is not null)
		{
			return AcpTags.HasMarker(Text);
		}

		if (_text is not null)
		{
			return AcpTags.HasMarker(_text);
		}

		return _utf8 is not null && AcpTags.HasMarker(_utf8);
	}

	/// 是否可能含有 DSML/XML 工具调用标记；延迟正文只做字节预检，不预先整段解码。
	internal bool MightContainDsml()
	{
		if (_streaming is not null)
		{
			return DsmlMarkup.MightStrip(Text);
		}

		if (_text is not null)
		{
			return DsmlMarkup.MightStrip(_text);
		}

		return _utf8 is not null && DsmlMarkup.MightStrip(_utf8);
	}

	/// 延迟存储的 UTF-8 正文。写回会话时直接写这份字节，不再解码成 UTF-16。
	internal bool TryGetUtf8(out ReadOnlySpan<byte> utf8)
	{
		utf8 = _utf8;
		return _utf8 is not null;
	}

	public string? TextSignature { get; init; }

	public static TextContent Of(string text) => new() { Text = text };

	/// 直接用 UTF-8 正文建块。<paramref name="characterLength"/> 是解码后的字符数，解码前必须已知。
	/// 传入的是 span，内部会复制一份。非法 UTF-8 退回字符串，避免直接写字节时产出无效 JSON。
	public static TextContent FromUtf8(ReadOnlySpan<byte> utf8, int characterLength)
	{
		if (!System.Text.Unicode.Utf8.IsValid(utf8))
		{
			return new TextContent { Text = Encoding.UTF8.GetString(utf8) };
		}

		return FromOwnedUtf8(utf8.ToArray(), characterLength);
	}

	/// 接管 <paramref name="utf8"/> 所有权，不再复制：解析路径上这份数组刚分配好，
	/// 再拷一遍会白白多出与正文等量的一次分配（600 条工具输出就是几十 MB）。
	internal static TextContent FromOwnedUtf8(byte[] utf8, int characterLength) => new()
	{
		_utf8 = utf8,
		_length = characterLength,
	};

	public bool Equals(TextContent? other) =>
		other is not null && TextSignature == other.TextSignature && string.Equals(Text, other.Text, StringComparison.Ordinal);

	// 相等性按正文语义：两份内容相同的块不能因为「一份在字符串里、一份在 UTF-8 里」而不等。
	// 代价是散列会解码大正文，所以不要把大块正文放进字典/集合的键里。
	public override int GetHashCode() => HashCode.Combine(Text, TextSignature);
}

public sealed record ThinkingContent : ContentBlock
{
	private string? _thinking = string.Empty;
	private byte[]? _utf8;
	private int _length;
	// 流式来源：provider 每个 delta 只 append 进 StringBuilder，快照共享同一个实例。
	private StringBuilder? _streaming;
	private string? _streamingText;

	public override string Type => "thinking";

	/// 思考正文。流式块在第一次读取时物化并缓存；延迟块每次读取都从 UTF-8 解码，不常驻字符串。
	public string Thinking
	{
		get => _streaming is { } streaming
			? _streamingText ??= streaming.ToString()
			: _thinking ?? (_utf8 is null ? string.Empty : Encoding.UTF8.GetString(_utf8));
		init
		{
			_thinking = value ?? string.Empty;
			_utf8 = null;
			_length = _thinking.Length;
			_streaming = null;
			_streamingText = null;
		}
	}

	/// 思考正文字符数。流式与延迟来源都不需要物化。
	public int ThinkingLength => _streaming?.Length ?? _length;

	/// 正文是否只存在 UTF-8 里（调试、测试与诊断用）。
	public bool IsThinkingDeferred => _utf8 is not null;

	/// 流式思考：delta 追加进 <paramref name="buffer"/>，本实例共享它。
	internal static ThinkingContent FromStreaming(StringBuilder buffer, string? signature = null) =>
		new() { _streaming = buffer, ThinkingSignature = signature };

	/// 流式签名也共享 builder：每个 signature_delta 不再把整段签名重编码成 UTF-8。
	internal static ThinkingContent FromStreaming(StringBuilder buffer, StringBuilder signature) =>
		new() { _streaming = buffer, _streamingSignature = signature };

	/// 是否还挂着流式缓冲。
	internal bool IsStreaming => _streaming is not null;

	/// 落成普通块：物化正文并冻结签名，松开共享的 StringBuilder。
	internal ThinkingContent Materialize()
	{
		if (_streamingSignature is { } signatureBuilder)
		{
			var signature = signatureBuilder.ToString();
			return this with { Thinking = Thinking, ThinkingSignature = signature };
		}

		return _streaming is null ? this : this with { Thinking = Thinking };
	}

	/// 直接用 UTF-8 正文建块。<paramref name="characterLength"/> 是解码后的 UTF-16 字符数。
	public static ThinkingContent FromUtf8(ReadOnlySpan<byte> utf8, int characterLength) =>
		System.Text.Unicode.Utf8.IsValid(utf8)
			? FromOwnedUtf8(utf8.ToArray(), characterLength)
			: new ThinkingContent { Thinking = Encoding.UTF8.GetString(utf8) };

	internal static ThinkingContent FromOwnedUtf8(byte[] utf8, int characterLength) => new()
	{
		_thinking = null,
		_utf8 = utf8,
		_length = characterLength,
	};

	/// 延迟存储的 UTF-8 思考正文，写回会话时直接写这份字节。
	internal bool TryGetUtf8(out ReadOnlySpan<byte> utf8)
	{
		utf8 = _utf8;
		return _utf8 is not null;
	}

	/// 思考是否含非空白字符；延迟块只扫字节，不物化整段文本。
	internal bool HasNonWhitespace()
	{
		if (_streaming is { } streaming)
		{
			foreach (var chunk in streaming.GetChunks())
			{
				if (!TextContent.IsWhiteSpaceOnly(chunk.Span))
				{
					return true;
				}
			}

			return false;
		}

		if (_thinking is not null)
		{
			return !string.IsNullOrWhiteSpace(_thinking);
		}

		return _utf8 is not null && ContentSearch.HasNonWhitespace(_utf8);
	}

	/// 是否可能含有 ACP 引用标签；延迟块只扫字节。
	internal bool HasAcpTagMarker()
	{
		if (_streaming is { } streaming)
		{
			return AcpTags.HasMarker(streaming.ToString());
		}

		if (_thinking is not null)
		{
			return AcpTags.HasMarker(_thinking);
		}

		return _utf8 is not null && AcpTags.HasMarker(_utf8);
	}

	/// 是否可能含有 DSML/XML 工具调用标记；延迟思考只做字节预检，不预先整段解码。
	internal bool MightContainDsml()
	{
		if (_streaming is not null)
		{
			return DsmlMarkup.MightStrip(Thinking);
		}

		if (_thinking is not null)
		{
			return DsmlMarkup.MightStrip(_thinking);
		}

		return _utf8 is not null && DsmlMarkup.MightStrip(_utf8);
	}

	/// 搜索用子串判定：延迟正文直接在 UTF-8 上找。
	internal bool Contains(string value, StringComparison comparison)
	{
		if (value.Length == 0)
		{
			return true;
		}

		if (value.Length > ThinkingLength)
		{
			return false;
		}

		if (_streaming is { } streaming)
		{
			return streaming.ToString().Contains(value, comparison);
		}

		if (_thinking is not null)
		{
			return _thinking.Contains(value, comparison);
		}

		return _utf8 is not null && ContentSearch.Contains(_utf8, value, comparison);
	}

	/// 单字符搜索判定：延迟正文只扫字节。
	internal bool Contains(char value, StringComparison comparison)
	{
		if (_streaming is { } streaming)
		{
			return streaming.ToString().Contains(value, comparison);
		}

		if (_thinking is not null)
		{
			return _thinking.Contains(value, comparison);
		}

		return _utf8 is not null && ContentSearch.Contains(_utf8, value, comparison);
	}

	/// 前 <paramref name="maxCharacters"/> 个字符；延迟块只解码前缀字节。
	internal string Prefix(int maxCharacters)
	{
		if (maxCharacters <= 0 || ThinkingLength == 0)
		{
			return string.Empty;
		}

		if (_streaming is { } streaming)
		{
			return streaming.Length <= maxCharacters ? streaming.ToString() : streaming.ToString(0, maxCharacters);
		}

		if (_thinking is not null)
		{
			return _thinking.Length <= maxCharacters ? _thinking : _thinking[..maxCharacters];
		}

		if (_utf8 is null)
		{
			return string.Empty;
		}

		if (maxCharacters >= _length)
		{
			return Thinking;
		}

		var limit = Math.Min(maxCharacters, _length);
		if (Utf8Decode.Exact(_utf8, 0, _utf8.Length, limit) is { } prefix)
		{
			return prefix;
		}

		var full = Thinking;
		return full[..Math.Min(limit, full.Length)];
	}

	/// <summary>把思考前 <paramref name="maxCharacters"/> 个字符复制到 <paramref name="destination"/>，返回写入字符数。</summary>
	public int CopyPrefix(int maxCharacters, Span<char> destination)
	{
		var limit = Math.Min(Math.Min(Math.Max(0, maxCharacters), destination.Length), ThinkingLength);
		if (limit <= 0)
		{
			return 0;
		}

		if (_streaming is { } streaming)
		{
			streaming.CopyTo(0, destination[..limit], limit);
			return limit;
		}

		if (_thinking is not null)
		{
			_thinking.AsSpan(0, limit).CopyTo(destination);
			return limit;
		}

		if (_utf8 is not { } utf8)
		{
			return 0;
		}

		if (limit >= ThinkingLength)
		{
			var all = Thinking;
			all.AsSpan(0, Math.Min(all.Length, destination.Length)).CopyTo(destination);
			return Math.Min(all.Length, destination.Length);
		}

		var byteCount = (int)Math.Min(utf8.Length, ((long)limit * 4) + 4);
		_ = System.Text.Unicode.Utf8.ToUtf16(utf8.AsSpan(0, byteCount), destination[..limit], out _, out var written);
		if (written < limit)
		{
			var full = Thinking;
			var copy = Math.Min(limit, Math.Min(full.Length, destination.Length));
			full.AsSpan(0, copy).CopyTo(destination);
			return copy;
		}

		return written;
	}

	/// 末尾 <paramref name="maxCharacters"/> 个 UTF-16 字符；延迟块只解码尾部字节。
	internal string Suffix(int maxCharacters)
	{
		if (maxCharacters <= 0 || ThinkingLength == 0)
		{
			return string.Empty;
		}

		if (_streaming is not null)
		{
			var streamed = Thinking;
			return streamed.Length <= maxCharacters ? streamed : streamed[^maxCharacters..];
		}

		if (_thinking is not null)
		{
			return _thinking.Length <= maxCharacters ? _thinking : _thinking[^maxCharacters..];
		}

		if (_utf8 is null)
		{
			return string.Empty;
		}

		var take = Math.Min(maxCharacters, _length);
		if (take >= _length)
		{
			return Thinking;
		}

		var remaining = take;
		var bytesEnd = _utf8.Length;
		var filled = 0;
		while (bytesEnd > 0 && filled < remaining)
		{
			var status = Rune.DecodeLastFromUtf8(_utf8.AsSpan(0, bytesEnd), out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				break;
			}

			var length = rune.Utf16SequenceLength;
			if (filled + length > remaining)
			{
				break;
			}

			bytesEnd -= consumed;
			filled += length;
		}

		if (filled < take)
		{
			var full = Thinking;
			return full[^take..];
		}

		return Utf8Decode.Exact(_utf8, bytesEnd, _utf8.Length - bytesEnd, take)
			?? Thinking[^take..];
	}

	/// 取 <paramref name="start"/> 起 <paramref name="count"/> 个 UTF-16 字符；延迟块只解码到区间末端。
	internal string Slice(int start, int count)
	{
		start = Math.Clamp(start, 0, ThinkingLength);
		count = Math.Clamp(count, 0, ThinkingLength - start);
		if (count == 0)
		{
			return string.Empty;
		}

		if (start == 0)
		{
			return Prefix(count);
		}

		if (_streaming is { } streaming)
		{
			return streaming.ToString(start, count);
		}

		if (_thinking is not null)
		{
			return _thinking.Substring(start, count);
		}

		if (_utf8 is null)
		{
			return string.Empty;
		}

		var remaining = start;
		var byteOffset = 0;
		while (remaining > 0)
		{
			if (byteOffset >= _utf8.Length)
			{
				return Thinking.Substring(start, count);
			}

			var status = Rune.DecodeFromUtf8(_utf8.AsSpan(byteOffset), out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				return Thinking.Substring(start, count);
			}

			var length = rune.Utf16SequenceLength;
			if (remaining < length)
			{
				return Thinking.Substring(start, count);
			}

			remaining -= length;
			byteOffset += consumed;
		}

		var byteCount = (int)Math.Min(_utf8.Length - byteOffset, ((long)count * 4) + 4);
		return Utf8Decode.Exact(_utf8, byteOffset, byteCount, count)
			?? Thinking.Substring(start, count);
	}

	/// 第 <paramref name="index"/> 个 UTF-16 字符；延迟块按 UTF-8 扫描定位，不物化整段。
	internal char At(int index)
	{
		if ((uint)index >= (uint)ThinkingLength)
		{
			return '\0';
		}

		if (_streaming is { } streaming)
		{
			return streaming[index];
		}

		if (_thinking is not null)
		{
			return _thinking[index];
		}

		if (_utf8 is null)
		{
			return '\0';
		}

		var remaining = index;
		var utf8 = _utf8.AsSpan();
		Span<char> pair = stackalloc char[2];
		while (!utf8.IsEmpty)
		{
			var status = Rune.DecodeFromUtf8(utf8, out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				return '\uFFFD';
			}

			utf8 = utf8[consumed..];
			var length = rune.Utf16SequenceLength;
			if (remaining < length)
			{
				_ = rune.EncodeToUtf16(pair);
				return pair[remaining];
			}

			remaining -= length;
		}

		return '\0';
	}

	private const int SignatureDeferredThreshold = 512;

	private string? _signature;
	private byte[]? _signatureUtf8;
	// 流式签名与思考正文一样只追加：每个 delta 都 with 一次会把整段签名反复编码成 UTF-8。
	private StringBuilder? _streamingSignature;

	/// <summary>思考回放签名。较长的签名按 UTF-8 延迟保存，读取时按需解码。</summary>
	public string? ThinkingSignature
	{
		get => _streamingSignature is { } streaming
			? streaming.ToString()
			: _signature ?? (_signatureUtf8 is null ? null : Encoding.UTF8.GetString(_signatureUtf8));
		init
		{
			_streamingSignature = null;
			_signature = null;
			_signatureUtf8 = null;
			if (string.IsNullOrEmpty(value))
			{
				_signature = value;
				return;
			}

			if (value.Length >= SignatureDeferredThreshold && TryEncodeSignature(value, out var utf8))
			{
				_signatureUtf8 = utf8;
				return;
			}

			_signature = value;
		}
	}

	// 区分「没有签名」与空签名，写回 JSON 时保持原先的 optional 字段行为。
	internal string? RawSignature => _streamingSignature is null ? _signature : null;

	/// <summary>是否设置了非空签名，不触发延迟解码。</summary>
	internal bool HasSignature =>
		_streamingSignature is { Length: > 0 } || _signatureUtf8 is { Length: > 0 } || !string.IsNullOrEmpty(_signature);

	/// <summary>是否还有共享的流式签名缓冲。</summary>
	internal bool IsSignatureStreaming => _streamingSignature is not null;

	/// <summary>是否设置了非空白签名，不触发延迟解码。</summary>
	internal bool HasNonWhitespaceSignature()
	{
		if (_streamingSignature is { } streaming)
		{
			foreach (var chunk in streaming.GetChunks())
			{
				if (!TextContent.IsWhiteSpaceOnly(chunk.Span))
				{
					return true;
				}
			}

			return false;
		}

		if (_signatureUtf8 is { } utf8)
		{
			var remaining = utf8.AsSpan();
			while (!remaining.IsEmpty)
			{
				var status = Rune.DecodeFromUtf8(remaining, out var rune, out var consumed);
				if (status != OperationStatus.Done || !Rune.IsWhiteSpace(rune))
				{
					return true;
				}

				remaining = remaining[consumed..];
			}

			return false;
		}

		return !string.IsNullOrWhiteSpace(_signature);
	}

	/// <summary>延迟保存的签名 UTF-8 字节；未延迟时返回 false。</summary>
	internal bool TryGetSignatureUtf8(out ReadOnlySpan<byte> utf8)
	{
		utf8 = _signatureUtf8;
		return _signatureUtf8 is not null;
	}

	/// <summary>延迟保存的签名 UTF-8 存储；未延迟时返回 false。</summary>
	internal bool TryGetSignatureMemory(out ReadOnlyMemory<byte> memory)
	{
		memory = _signatureUtf8;
		return _signatureUtf8 is not null;
	}

	private static bool TryEncodeSignature(string text, out byte[] utf8)
	{
		var bytes = GC.AllocateUninitializedArray<byte>(Encoding.UTF8.GetByteCount(text));
		if (System.Text.Unicode.Utf8.FromUtf16(text, bytes, out _, out var written, replaceInvalidSequences: false) != OperationStatus.Done)
		{
			utf8 = [];
			return false;
		}

		utf8 = written == bytes.Length ? bytes : bytes[..written];
		return true;
	}

	public bool? Redacted { get; init; }

	// record 自动生成的相等性会比较 _streaming 引用：两个内容相同的块不能因为来源不同而不等。
	public bool Equals(ThinkingContent? other) =>
		other is not null &&
		string.Equals(Thinking, other.Thinking, StringComparison.Ordinal) &&
		string.Equals(ThinkingSignature, other.ThinkingSignature, StringComparison.Ordinal) &&
		Redacted == other.Redacted;

	public override int GetHashCode() => HashCode.Combine(Thinking, ThinkingSignature, Redacted);
}

/// 把延迟 UTF-8 的一段直接解码进最终字符串存储，不租用临时的整块 char 缓冲。
internal static class Utf8Decode
{
	private sealed class State
	{
		public byte[] Source = [];
		public int Offset;
		public int Length;
		public int Written = -1;
	}

	/// 解码源字节的前 <paramref name="count"/> 个 UTF-16 字符；解码不满时返回 null，由调用方走边界回退。
	internal static string? Exact(byte[] source, int offset, int length, int count)
	{
		if (count == 0)
		{
			return string.Empty;
		}

		if ((uint)offset > (uint)source.Length || length < 0 || offset + length > source.Length)
		{
			return null;
		}

		if (count <= 256)
		{
			Span<char> buffer = stackalloc char[count];
			var status = System.Text.Unicode.Utf8.ToUtf16(
				source.AsSpan(offset, length), buffer, out _, out var written, replaceInvalidSequences: false);
			return status is OperationStatus.Done or OperationStatus.DestinationTooSmall && written == count
				? new string(buffer[..count])
				: null;
		}

		var state = new State { Source = source, Offset = offset, Length = length };
		var result = string.Create(count, state, static (span, st) =>
		{
			var status = System.Text.Unicode.Utf8.ToUtf16(
				st.Source.AsSpan(st.Offset, st.Length), span, out _, out var written, replaceInvalidSequences: false);
			st.Written = status is OperationStatus.Done or OperationStatus.DestinationTooSmall ? written : -1;
		});
		return state.Written == count ? result : null;
	}
}

/// 延迟 UTF-8 正文与思考共用的字节级搜索：多数检索词是 ASCII，直接在 UTF-8 上找，
/// 不为了判断命中把整段正文解码成 UTF-16 字符串。
internal static class ContentSearch
{
	internal static bool Contains(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> value, StringComparison comparison)
	{
		if (comparison == StringComparison.Ordinal ||
			(comparison == StringComparison.OrdinalIgnoreCase && IsUncased(value)))
		{
			return Utf8ContainsExact(utf8, value);
		}

		if (comparison == StringComparison.OrdinalIgnoreCase && IsAscii(value))
		{
			return AsciiIgnoreCaseContains(utf8, value);
		}

		return Encoding.UTF8.GetString(utf8).Contains(value, comparison);
	}

	private static bool Utf8ContainsExact(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> value)
	{
		Span<byte> stack = stackalloc byte[256];
		byte[]? rented = null;
		var max = Encoding.UTF8.GetMaxByteCount(value.Length);
		var buffer = max <= stack.Length ? stack : (rented = PooledArray<byte>.Rent(max));
		try
		{
			var written = Encoding.UTF8.GetBytes(value, buffer);
			return utf8.IndexOf(buffer[..written]) >= 0;
		}
		finally
		{
			if (rented is not null)
			{
				PooledArray<byte>.Return(rented);
			}
		}
	}

	internal static bool Contains(ReadOnlySpan<byte> utf8, char value, StringComparison comparison)
	{
		if (comparison == StringComparison.OrdinalIgnoreCase && value < 0x80)
		{
			var lower = FoldAscii((byte)value);
			var upper = ToUpperAscii(lower);
			return utf8.IndexOf(lower) >= 0 || (upper != lower && utf8.IndexOf(upper) >= 0);
		}

		if (comparison is not (StringComparison.Ordinal or StringComparison.OrdinalIgnoreCase) ||
			(comparison == StringComparison.OrdinalIgnoreCase && !IsUncasedChar(value)))
		{
			return Encoding.UTF8.GetString(utf8).Contains(value, comparison);
		}

		Span<char> chars = stackalloc char[1];
		chars[0] = value;
		Span<byte> bytes = stackalloc byte[4];
		var length = Encoding.UTF8.GetBytes(chars, bytes);
		return utf8.IndexOf(bytes[..length]) >= 0;
	}

	internal static bool HasNonWhitespace(ReadOnlySpan<byte> utf8)
	{
		var index = 0;
		while (index < utf8.Length)
		{
			var value = utf8[index];
			if (value < 0x80)
			{
				if (!char.IsWhiteSpace((char)value))
				{
					return true;
				}

				index++;
				continue;
			}

			var status = Rune.DecodeFromUtf8(utf8[index..], out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				return true;
			}

			if (!Rune.IsWhiteSpace(rune))
			{
				return true;
			}

			index += consumed;
		}

		return false;
	}

	internal static bool HasAcpTagMarker(ReadOnlySpan<byte> utf8)
	{
		var position = 0;
		while (position < utf8.Length)
		{
			var relative = utf8[position..].IndexOf((byte)'<');
			if (relative < 0)
			{
				return false;
			}

			var index = position + relative;
			var remaining = utf8[index..];
			if (MatchesAscii(remaining, "<acp "u8) || MatchesAscii(remaining, "</acp"u8))
			{
				return true;
			}

			position = index + 1;
		}

		return false;
	}

	private static bool IsAscii(ReadOnlySpan<char> value)
	{
		foreach (var ch in value)
		{
			if (ch >= 0x80)
			{
				return false;
			}
		}

		return true;
	}

	private static bool IsUncased(ReadOnlySpan<char> value)
	{
		var remaining = value;
		while (!remaining.IsEmpty)
		{
			var status = Rune.DecodeFromUtf16(remaining, out var rune, out var consumed);
			if (status != OperationStatus.Done)
			{
				return false;
			}

			if (Rune.ToLowerInvariant(rune) != Rune.ToUpperInvariant(rune))
			{
				return false;
			}

			remaining = remaining[consumed..];
		}

		return true;
	}

	private static bool IsUncasedChar(char value)
	{
		if (char.IsSurrogate(value))
		{
			return false;
		}

		var rune = new Rune(value);
		return Rune.ToLowerInvariant(rune) == Rune.ToUpperInvariant(rune);
	}

	private const int AsciiSearchChunkChars = 8192;

	private const int AsciiSearchFullDecodeBytes = 32768;

	private static bool AsciiIgnoreCaseContains(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> value)
	{
		if (value.Length > utf8.Length)
		{
			return false;
		}

		if (utf8.Length <= AsciiSearchFullDecodeBytes)
		{
			return CharsContain(utf8, value, stackalloc char[Math.Min(AsciiSearchFullDecodeBytes, 1024)]);
		}

		return ChunkedCharsContain(utf8, value);
	}

	private static bool CharsContain(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> value, Span<char> stack)
	{
		char[]? rented = null;
		var chars = utf8.Length <= stack.Length
			? stack[..utf8.Length]
			: (rented = PooledArray<char>.Rent(utf8.Length));
		try
		{
			var status = System.Text.Unicode.Utf8.ToUtf16(utf8, chars, out _, out var written);
			if (status != OperationStatus.Done)
			{
				return Encoding.UTF8.GetString(utf8).Contains(value, StringComparison.OrdinalIgnoreCase);
			}

			return chars[..written].Contains(value, StringComparison.OrdinalIgnoreCase);
		}
		finally
		{
			if (rented is not null)
			{
				PooledArray<char>.Return(rented);
			}
		}
	}

	// 大块正文按固定字符窗口解码：整块租 char 缓冲会超过 LOH 门槛并被 ArrayPool 长期留在池里；
	// 分块解码只租不超 8K+overlap 的缓冲，每块用向量化的 char Contains，边界靠尾部重叠衔接。
	private static bool ChunkedCharsContain(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> value)
	{
		if (value.Length > AsciiSearchChunkChars)
		{
			return Encoding.UTF8.GetString(utf8).Contains(value, StringComparison.OrdinalIgnoreCase);
		}

		var overlap = value.Length - 1;
		var bufferLength = AsciiSearchChunkChars + overlap;
		var rented = PooledArray<char>.Rent(bufferLength);
		try
		{
			var buffer = rented.AsSpan(0, bufferLength);
			var carry = 0;
			var position = 0;
			while (position < utf8.Length)
			{
				var room = bufferLength - carry;
				var bytesBudget = (long)room * 3;
				var end = (int)Math.Min(utf8.Length, position + bytesBudget);
				if (end < utf8.Length)
				{
					while (end > position && (utf8[end] & 0xC0) == 0x80)
					{
						end--;
					}
				}

				var slice = utf8[position..end];
				if (slice.IsEmpty)
				{
					return Encoding.UTF8.GetString(utf8).Contains(value, StringComparison.OrdinalIgnoreCase);
				}

				var status = System.Text.Unicode.Utf8.ToUtf16(slice, buffer[carry..], out var bytesRead, out var charsWritten);
				if (status is not (OperationStatus.Done or OperationStatus.DestinationTooSmall))
				{
					return Encoding.UTF8.GetString(utf8).Contains(value, StringComparison.OrdinalIgnoreCase);
				}

				position += bytesRead;
				var total = carry + charsWritten;
				if (buffer[..total].Contains(value, StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}

				carry = Math.Min(overlap, total);
				if (carry > 0)
				{
					Array.Copy(rented, total - carry, rented, 0, carry);
				}

				if (bytesRead == 0)
				{
					return false;
				}
			}

			return false;
		}
		finally
		{
			PooledArray<char>.Return(rented);
		}
	}

	/// <summary>在 UTF-8 字节上按 ASCII 大小写折叠匹配；<paramref name="folded"/> 须为全小写 ASCII。</summary>
	internal static bool ContainsAsciiIgnoreCase(ReadOnlySpan<byte> utf8, ReadOnlySpan<byte> folded)
	{
		if (folded.Length == 0)
		{
			return true;
		}

		if (folded.Length > utf8.Length)
		{
			return false;
		}

		var first = folded[0];
		var maxStart = utf8.Length - folded.Length;
		var position = 0;
		while (position <= maxStart)
		{
			var remaining = utf8[position..];
			var offset = first is >= (byte)'a' and <= (byte)'z'
				? remaining.IndexOfAny(first, ToUpperAscii(first))
				: remaining.IndexOf(first);
			if (offset < 0)
			{
				return false;
			}

			var start = position + offset;
			if (start > maxStart)
			{
				return false;
			}

			var candidate = utf8.Slice(start, folded.Length);
			var matched = true;
			for (var index = 0; index < folded.Length; index++)
			{
				if (FoldAscii(candidate[index]) != folded[index])
				{
					matched = false;
					break;
				}
			}

			if (matched)
			{
				return true;
			}

			position = start + 1;
		}

		return false;
	}

	private static bool MatchesAscii(ReadOnlySpan<byte> source, ReadOnlySpan<byte> ascii)
	{
		if (source.Length < ascii.Length)
		{
			return false;
		}

		for (var index = 0; index < ascii.Length; index++)
		{
			if (FoldAscii(source[index]) != FoldAscii(ascii[index]))
			{
				return false;
			}
		}

		return true;
	}

	private static byte FoldAscii(byte value) =>
		value is >= (byte)'A' and <= (byte)'Z' ? (byte)(value + ('a' - 'A')) : value;

	private static byte ToUpperAscii(byte value) =>
		value is >= (byte)'a' and <= (byte)'z' ? (byte)(value - ('a' - 'A')) : value;
}

/// 把流式块落成普通块：最终消息只留正文，不再同时持有 StringBuilder 与物化后的字符串。
internal static class ContentBlocks
{
	public static List<ContentBlock> Materialize(IReadOnlyList<ContentBlock> blocks)
	{
		var result = new List<ContentBlock>(blocks.Count);
		foreach (var block in blocks)
		{
			result.Add(block switch
			{
				TextContent { IsStreaming: true } text => text.Materialize(),
				ThinkingContent { IsStreaming: true } thinking => thinking.Materialize(),
				_ => block,
			});
		}

		return result;
	}
}

public sealed record ImageContent : ContentBlock
{
	private string? _data;
	private byte[]? _bytes;
	private Func<byte[]?>? _loader;
	private int _byteLength;

	public override string Type => "image";

	/// base64 编码的图像数据。字节表示时每次访问都重新编码，不做常驻缓存：
	/// 一次读取就把整张图的 UTF-16（原始字节的 2×）留下来了。热路径用
	/// <see cref="TryGetBytes"/>：会话读写、provider 请求体与桌面解码都直接吃字节。
	public string Data
	{
		get => _data ?? (_bytes is not null
			? Base64.EncodeToString(_bytes)
			: TryGetByteArray(out var loaded) ? Base64.EncodeToString(loaded) : string.Empty);
		init
		{
			_data = value ?? string.Empty;
			_bytes = null;
			_loader = null;
			_byteLength = 0;
		}
	}

	/// base64 长度。字节表示时按 4/3 估算，不需要编码。
	public int DataLength => _data?.Length ?? Base64Length(_bytes?.Length ?? _byteLength);

	/// 载荷是否以字节常驻。延迟来源也算：调用方应走 <see cref="TryGetByteArray"/>。
	public bool IsByteBacked => _bytes is not null || _loader is not null;

	/// 原始编码字节（PNG/JPEG 等）。构造时只给了 base64 字符串且解不开时返回 false。
	/// 字符串来源的块每次调用都重新解码，不把第二份表示常驻下来。
	public bool TryGetBytes(out ReadOnlyMemory<byte> bytes)
	{
		if (_bytes is not null)
		{
			bytes = _bytes;
			return true;
		}

		if (!TryGetByteArray(out var decoded))
		{
			bytes = ReadOnlyMemory<byte>.Empty;
			return false;
		}

		bytes = decoded;
		return true;
	}

	/// 原始编码字节的数组。字节表示时就是块自己的数组；字符串来源时解码并返回新数组。
	public bool TryGetByteArray(out byte[] bytes)
	{
		if (_bytes is not null)
		{
			bytes = _bytes;
			return true;
		}

		if (_loader is not null)
		{
			try
			{
				bytes = _loader() ?? [];
				return bytes.Length > 0;
			}
			catch (IOException)
			{
				bytes = [];
				return false;
			}
			catch (UnauthorizedAccessException)
			{
				bytes = [];
				return false;
			}
			catch (FormatException)
			{
				// 文件在加载后被改写或截断：位置读出来的不是 base64，当作读不到。
				bytes = [];
				return false;
			}
		}

		if (string.IsNullOrEmpty(_data))
		{
			bytes = [];
			return true;
		}

		try
		{
			bytes = Base64.DecodeFromChars(_data.AsSpan());
			return true;
		}
		catch (FormatException)
		{
			// 解不开的 base64（缺填充、非法字符）不认；保留原字符串，
			// 写回会话时仍按原文输出，不替用户改写历史。
			bytes = [];
			return false;
		}
	}

	public string MimeType { get; init; } = string.Empty;

	/// 用原始编码字节建块。<paramref name="bytes"/> 会被复制。
	public static ImageContent FromBytes(ReadOnlySpan<byte> bytes, string mimeType) =>
		new() { _bytes = bytes.ToArray(), _byteLength = bytes.Length, MimeType = mimeType };

	/// 接管 <paramref name="bytes"/> 所有权，不再复制：解析路径上这份数组刚分配好。
	internal static ImageContent FromOwnedBytes(byte[] bytes, string mimeType) =>
		new() { _bytes = bytes, _byteLength = bytes.Length, MimeType = mimeType };

	/// 按需读取原始字节。<paramref name="loader"/> 每次调用都重新读，不在块上保留结果；
	/// 大会话的历史图片因此不必常驻。字节长度用于在读取前估算 base64 长度。
	internal static ImageContent FromLoader(Func<byte[]?> loader, int byteLength, string mimeType) =>
		new() { _loader = loader, _byteLength = byteLength, MimeType = mimeType };

	/// 载荷是否来自文件读取。文件被整体重写前，调用方要先把这类块读回内存。
	internal bool IsLazy => _loader is not null;

	/// 把惰性载荷读成常驻字节。重写会话文件会改变行偏移，旧 loader 不能再留着；
	/// 读取失败返回 false，调用方应放弃重写，不能带着失效偏移落盘。
	internal bool MaterializeBytes()
	{
		if (_bytes is not null)
		{
			return true;
		}

		if (!TryGetByteArray(out var bytes))
		{
			return false;
		}

		_bytes = bytes;
		_byteLength = bytes.Length;
		_loader = null;
		_data = null;
		return true;
	}

	/// 把常驻载荷换成按需读取。会话追加完成后原消息仍被界面和 provider 引用，
	/// 直接把它的字节或 base64 字符串摘掉，长会话不会因为新发的图片继续堆在托管堆里。
	internal void AdoptLoader(ImageContent source)
	{
		if (source._loader is null || (_bytes is null && string.IsNullOrEmpty(_data)))
		{
			return;
		}

		_loader = source._loader;
		_byteLength = source._byteLength;
		_bytes = null;
		_data = null;
	}

	// record 自动生成的相等性会看 _data/_bytes 字段：同一张图不能因为一份是字符串、
	// 一份是字节而不等。字节对字节按内容比；有 lazy 来源时也读字节，不把两张图
	// 分别编成 base64 字符串再比，大会话里一次比较就能多出两份完整编码。
	public bool Equals(ImageContent? other)
	{
		if (other is null || DataLength != other.DataLength || !string.Equals(MimeType, other.MimeType, StringComparison.Ordinal))
		{
			return false;
		}

		if (ReferenceEquals(_bytes, other._bytes) && _bytes is not null)
		{
			return true;
		}

		if (_bytes is { } mine && other._bytes is { } theirs)
		{
			return mine.AsSpan().SequenceEqual(theirs);
		}

		if ((_loader is not null || other._loader is not null) &&
			TryGetByteArray(out var loaded) &&
			other.TryGetByteArray(out var otherLoaded))
		{
			return loaded.AsSpan().SequenceEqual(otherLoaded);
		}

		return string.Equals(Data, other.Data, StringComparison.Ordinal);
	}

	// 只按长度与 MIME 散列，不为求哈希把整张图编成 base64。
	// 图像块几乎不作字典键；真要作键，碰撞也只是多几次相等比较。
	public override int GetHashCode() => HashCode.Combine(MimeType, DataLength);

	private static int Base64Length(int byteCount) => (int)(((long)byteCount + 2) / 3 * 4);
}

public sealed record ToolCall : ContentBlock
{
	public override string Type => "toolCall";

	public string Id { get; init; } = string.Empty;

	public string Name { get; init; } = string.Empty;

	public JsonObject Arguments { get; init; } = new();

	/// 模型给出的完整参数不是合法 JSON 对象时为错误文本，<see cref="Arguments"/> 则为空对象。
	/// 工具参数校验会用它失败并把原文反馈给模型。
	public string? ArgumentsError { get; init; }

	public string? ThoughtSignature { get; init; }

	[JsonPropertyName("namespace")]
	public string? Namespace { get; init; }
}

public sealed record TextSignatureV1
{
	public int V { get; init; } = 1;

	public string Id { get; init; } = string.Empty;

	public string? Phase { get; init; }
}

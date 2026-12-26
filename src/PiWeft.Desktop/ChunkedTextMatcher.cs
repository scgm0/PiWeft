namespace PiWeft.Desktop;

/// <summary>跨多个文本块的子串判定：保留上一块尾部与下一块头部拼接检查，不物化整篇。</summary>
internal ref struct ChunkedTextMatcher
{
	private readonly string _value;
	private readonly StringComparison _comparison;
	private readonly int _overlap;
	private readonly Span<char> _buffer;
	private int _tailLength;

	internal ChunkedTextMatcher(string value, StringComparison comparison, Span<char> buffer)
	{
		_value = value;
		_comparison = comparison;
		_overlap = value.Length - 1;
		_buffer = buffer;
		_tailLength = 0;
	}

	/// <summary>喂入下一块文本；命中返回 true。调用方保证 value 非空且 buffer 长度至少 2*(value.Length-1)。</summary>
	internal bool Feed(ReadOnlySpan<char> chunk)
	{
		if (chunk.Length == 0) return false;
		var query = _value.AsSpan();
		if (_tailLength > 0)
		{
			var head = Math.Min(_overlap, chunk.Length);
			chunk[..head].CopyTo(_buffer[_tailLength..]);
			var combinedLength = _tailLength + head;
			var combined = _buffer[..combinedLength];
			if (combined.Contains(query, _comparison)) return true;
			var keep = Math.Min(_overlap, combinedLength);
			combined[^keep..].CopyTo(_buffer[..keep]);
			_tailLength = keep;
			if (chunk.Length > head)
			{
				if (chunk.Contains(query, _comparison)) return true;
				var tail = Math.Min(_overlap, chunk.Length);
				chunk[^tail..].CopyTo(_buffer[..tail]);
				_tailLength = tail;
			}

			return false;
		}

		if (chunk.Contains(query, _comparison)) return true;
		if (_overlap > 0)
		{
			var keep = Math.Min(_overlap, chunk.Length);
			chunk[^keep..].CopyTo(_buffer[..keep]);
			_tailLength = keep;
		}

		return false;
	}
}

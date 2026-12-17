namespace PiWeft.Ai.Providers.Anthropic;

/// SSE 的最后一个事件需要空行才会派发；有些网关在 `message_stop` 的数据行后
/// 只留一个换行。到 EOF 时补一个换行，让已经完整的尾帧被解析出来，再由
/// 状态机判断是否真的缺少 `message_stop`。
internal sealed class TrailingNewlineStream(Stream inner) : Stream
{
	private bool _hasBytes;
	private byte _lastByte;
	private bool _flushed;

	public override bool CanRead => true;
	public override bool CanSeek => false;
	public override bool CanWrite => false;
	public override long Length => throw new NotSupportedException();
	public override long Position
	{
		get => throw new NotSupportedException();
		set => throw new NotSupportedException();
	}

	public override void Flush()
	{
	}

	public override int Read(byte[] buffer, int offset, int count) =>
		Read(buffer.AsSpan(offset, count));

	public override int Read(Span<byte> buffer)
	{
		var read = inner.Read(buffer);
		return Advance(buffer, read);
	}

	public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
	{
		if (buffer.Length == 0)
		{
			return ValueTask.FromResult(0);
		}

		var read = inner.ReadAsync(buffer, cancellationToken);
		if (read.IsCompletedSuccessfully)
		{
			return ValueTask.FromResult(Advance(buffer.Span, read.Result));
		}

		return Await(read, buffer);
	}

	private async ValueTask<int> Await(ValueTask<int> read, Memory<byte> buffer)
	{
		var count = await read.ConfigureAwait(false);
		return Advance(buffer.Span, count);
	}

	private int Advance(Span<byte> buffer, int read)
	{
		if (read > 0)
		{
			_hasBytes = true;
			_lastByte = buffer[read - 1];
			return read;
		}

		if (!_flushed && _hasBytes && _lastByte == (byte)'\n' && buffer.Length > 0)
		{
			_flushed = true;
			buffer[0] = (byte)'\n';
			return 1;
		}

		_flushed = true;
		return 0;
	}

	public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
	public override void SetLength(long value) => throw new NotSupportedException();
	public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

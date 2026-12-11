using System.Buffers;

namespace PiWeft.BrowserUser;

/// <summary>
/// 一条 CDP 命令的原始结果，缓冲从池里租。AX 树一次三 MB 左右，每次快照都新分配会持续压
/// 大对象堆；这里借用后由调用方的 using 归还。
/// </summary>
internal sealed class CdpPayload : IDisposable
{
	// 默认共享池只缓存到 1MB，装不下整页 AX 树。8MB 上限覆盖四核快照，每桶留两块：
	// 常驻最多 16MB，换来快照路径上几乎不再分配大对象。
	private static readonly ArrayPool<byte> Pool = ArrayPool<byte>.Create(8 * 1024 * 1024, 2);

	private byte[]? _buffer;

	public CdpPayload(byte[] buffer, int length)
	{
		_buffer = buffer;
		Length = length;
	}

	public int Length { get; }

	public ReadOnlySpan<byte> Span => (_buffer ?? throw new ObjectDisposedException(nameof(CdpPayload))).AsSpan(0, Length);

	public static CdpPayload Rent(ReadOnlySpan<byte> source)
	{
		var buffer = Pool.Rent(source.Length);
		source.CopyTo(buffer);
		return new CdpPayload(buffer, source.Length);
	}

	public void Dispose()
	{
		var buffer = Interlocked.Exchange(ref _buffer, null);
		if (buffer is not null)
		{
			Pool.Return(buffer);
		}
	}
}

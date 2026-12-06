using System.IO.Compression;
using Sdcb.SimdCodecs.Png;

namespace PiWeft.Imaging;

/// <summary>PNG 编码的统一入口。</summary>
/// <remarks>
/// 1600×900 一屏实测：默认 71 ms / 43 KB；不透明时丢 alpha 加四段并行 deflate 25 ms / 30 KB。
/// 丢 alpha 只对确认全不透明的图安全，屏幕上常见的截图都满足，带透明的照片则原样保留四通道。
/// </remarks>
internal static class PngEncoding
{
	/// <summary>deflate 分段数。跟核数一路加上去没有用，片段太小反而并行不开。</summary>
	private static readonly int Fragments = Math.Clamp(Environment.ProcessorCount, 1, 4);

	private static readonly PngWriteOptions OpaqueOptions = new()
	{
		DiscardAlpha = true,
		ParallelFragments = Fragments,
	};

	private static readonly PngWriteOptions TransparentOptions = new()
	{
		ParallelFragments = Fragments,
	};

	/// <summary>编码 RGBA 像素。整幅扫描一次 alpha 决定要不要丢通道。</summary>
	public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height) =>
		Encode(rgba, width, height, !LanczosResampler.HasTransparency(rgba));

	/// <summary>编码 RGBA 像素；<paramref name="opaque"/> 由调用方已经确认时省掉扫描。</summary>
	public static byte[] Encode(ReadOnlySpan<byte> rgba, int width, int height, bool opaque) =>
		PngWriter.Encode(rgba, width, height, opaque ? OpaqueOptions : TransparentOptions);
}

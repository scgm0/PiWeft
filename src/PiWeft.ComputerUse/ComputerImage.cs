using PiWeft.Imaging;
using Sdcb.SimdCodecs.Jpeg;

namespace PiWeft.ComputerUse;

/// <summary>截图的编码入口。像素在库里是裸 RGBA，交出去之前要变成模型能看的图片字节。</summary>
public static class ComputerImage
{
	/// <summary>把一次截图编码成 PNG。</summary>
	/// <remarks>
	/// 1600×900 一屏实测：默认 71 ms / 43 KB，不透明时丢 alpha 加四段并行 deflate 25 ms / 30 KB。
	/// </remarks>
	public static byte[] EncodePng(ComputerScreen screen)
	{
		ArgumentNullException.ThrowIfNull(screen);
		return PngEncoding.Encode(screen.Rgba, screen.Width, screen.Height, ComputerAnalysis.IsOpaque(screen.Rgba));
	}

	/// <summary>
	/// 编码一张截图：小图用 PNG，超过 <paramref name="maxPngBytes"/> 就改发 JPEG。
	/// 文本界面上 PNG 与 JPEG q90 体积相当且无损，但照片、视频、游戏画面 PNG 能到 JPEG 的六七倍，
	/// 十几张这样的图叠进一次请求就会超过网关上限。
	/// </summary>
	/// <param name="screen">截好的图。</param>
	/// <param name="maxPngBytes">PNG 的字节上限，超过就换 JPEG。</param>
	/// <param name="quality">JPEG 质量。</param>
	public static (byte[] Bytes, string MimeType) Encode(ComputerScreen screen, int maxPngBytes, int quality)
	{
		ArgumentNullException.ThrowIfNull(screen);
		var opaque = ComputerAnalysis.IsOpaque(screen.Rgba);
		var png = PngEncoding.Encode(screen.Rgba, screen.Width, screen.Height, opaque);
		if (maxPngBytes <= 0 || png.Length <= maxPngBytes)
		{
			return (png, "image/png");
		}

		// channels 是输入每像素的采样数，不是输出通道：screen.Rgba 永远是 4 字节一像素，
		// 这里写 3 会让编码器按 3 字节的行宽去读，出来是一张斜切的花屏。
		var jpeg = JpegEncoder.Encode(
			screen.Rgba,
			screen.Width,
			screen.Height,
			channels: 4,
			new JpegEncodeOptions { Quality = Math.Clamp(quality, 1, 100) });
		// 画面太碎时 JPEG 也可能更大：谁小用谁。
		return jpeg.Length < png.Length ? (jpeg, "image/jpeg") : (png, "image/png");
	}
}

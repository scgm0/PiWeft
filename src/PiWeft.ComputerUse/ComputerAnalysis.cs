namespace PiWeft.ComputerUse;

/// <summary>截图的低层判断。放在这里是为了不把像素扫描塞进工具层。</summary>
internal static class ComputerAnalysis
{
	/// <summary>
	/// 整屏都是同一种颜色。最正常的原因是最小化或锁屏，最糟的是没拿到屏幕录制权限、
	/// 合成器拒绝共享画面，或者抓错了显示。调用方据此加一句提示。
	/// </summary>
	public static bool IsUniform(ScreenImage image, int samples = 4_096)
	{
		var total = image.Width * image.Height;
		if (total == 0 || image.Rgba.Length < total * 4)
		{
			return false;
		}

		// 按行采样，不要沿线性下标步进：步长与宽度不互素时只会落在少数几列上，
		// 屏幕上一个中间的小窗口就容易被漏掉，整屏被判成「同色」。
		var rows = Math.Min(image.Height, Math.Max(1, (int)Math.Sqrt(samples)));
		var columns = Math.Max(1, samples / rows);
		var rowStep = Math.Max(1, image.Height / rows);
		var columnStep = Math.Max(1, image.Width / columns);
		var first = Packed(image.Rgba, 0);
		for (var y = 0; y < image.Height; y += rowStep)
		{
			for (var x = 0; x < image.Width; x += columnStep)
			{
				if (Packed(image.Rgba, (y * image.Width) + x) != first)
				{
					return false;
				}
			}
		}

		return true;
	}

	private static int Packed(byte[] rgba, int index)
	{
		var offset = index * 4;
		return (rgba[offset] << 16) | (rgba[offset + 1] << 8) | rgba[offset + 2];
	}

	/// <summary>
	/// 整张图是否完全不透明。桌面截图基本都是，确认之后 PNG 与 JPEG 都能少写一个通道。
	/// </summary>
	/// <param name="pixels">RGBA 像素，长度是 4 的倍数。</param>
	public static bool IsOpaque(ReadOnlySpan<byte> pixels) =>
		!PiWeft.Imaging.LanczosResampler.HasTransparency(pixels);
}

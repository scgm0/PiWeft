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

		var step = Math.Max(1, total / Math.Max(1, samples));
		var first = Packed(image.Rgba, 0);
		for (var index = step; index < total; index += step)
		{
			if (Packed(image.Rgba, index) != first)
			{
				return false;
			}
		}

		return true;
	}

	private static int Packed(byte[] rgba, int index)
	{
		var offset = index * 4;
		return (rgba[offset] << 16) | (rgba[offset + 1] << 8) | rgba[offset + 2];
	}
}

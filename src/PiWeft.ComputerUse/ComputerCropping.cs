namespace PiWeft.ComputerUse;

/// <summary>
/// 截图区域裁剪。元素边界可能有一半在屏幕外（窗口贴边、窗口被拖出边界），
/// 所以先把矩形夹回图内，夹成空矩形就直接报错，别返回一张 0×0 的图。
/// </summary>
internal static class ComputerCropping
{
	public static (int X, int Y, int Width, int Height) Clamp(int x, int y, int width, int height, int imageWidth, int imageHeight)
	{
		// 空图没有可裁的区域。不先挡掉的话 Math.Clamp 的 min > max 会直接抛出来。
		if (imageWidth <= 0 || imageHeight <= 0)
		{
			return (0, 0, 0, 0);
		}

		var left = Math.Clamp(x, 0, imageWidth - 1);
		var top = Math.Clamp(y, 0, imageHeight - 1);
		var right = Math.Clamp(x + Math.Max(width, 1), left + 1, imageWidth);
		var bottom = Math.Clamp(y + Math.Max(height, 1), top + 1, imageHeight);
		return (left, top, right - left, bottom - top);
	}

	public static ScreenImage Crop(ScreenImage image, int x, int y, int width, int height)
	{
		if (image is not { Width: > 0, Height: > 0 })
		{
			return image;
		}

		var (left, top, w, h) = Clamp(x, y, width, height, image.Width, image.Height);
		if (left == 0 && top == 0 && w == image.Width && h == image.Height)
		{
			// 区域就是整屏：白拷一块显存（4K 是 33MB，直接进 LOH），紧接着还会被缩掉。
			return image;
		}

		var pixels = new byte[w * h * 4];
		for (var row = 0; row < h; row++)
		{
			var source = ((top + row) * image.Width + left) * 4;
			Buffer.BlockCopy(image.Rgba, source, pixels, row * w * 4, w * 4);
		}

		return new ScreenImage(w, h, pixels);
	}
}

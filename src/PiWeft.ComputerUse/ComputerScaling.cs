using PiWeft.Imaging;

namespace PiWeft.ComputerUse;

/// <summary>截图缩放。整屏 4K 原样交给模型要四张图的钱，缩到长边 1600 以内文字仍然认得。</summary>
internal static class ComputerScaling
{
	public static ScreenImage LimitLongEdge(ScreenImage image, int maxLongEdge)
	{
		var longEdge = Math.Max(image.Width, image.Height);
		if (maxLongEdge <= 0 || longEdge <= maxLongEdge || longEdge == 0)
		{
			return image;
		}

		var scale = (double)maxLongEdge / longEdge;
		// 两边各自四舍五入，浮点边界上可能得到 maxLongEdge + 1，夹一下免得超预算。
		var width = Math.Clamp((int)Math.Round(image.Width * scale), 1, maxLongEdge);
		var height = Math.Clamp((int)Math.Round(image.Height * scale), 1, maxLongEdge);
		return new ScreenImage(width, height, LanczosResampler.Resize(image.Rgba, image.Width, image.Height, width, height));
	}
}

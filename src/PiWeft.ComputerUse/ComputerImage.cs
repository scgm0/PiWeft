using Sdcb.SimdCodecs.Png;

namespace PiWeft.ComputerUse;

/// <summary>截图的编码入口。像素在库里是裸 RGBA，交出去之前要变成模型能看的图片字节。</summary>
public static class ComputerImage
{
	/// <summary>把一次截图编码成 PNG。</summary>
	public static byte[] EncodePng(ComputerScreen screen)
	{
		ArgumentNullException.ThrowIfNull(screen);
		return PngWriter.Encode(screen.Rgba, screen.Width, screen.Height);
	}
}

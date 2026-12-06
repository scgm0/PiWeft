using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// 编码策略：小图保 PNG，大图换 JPEG。桌面里的游戏帧、照片按 PNG 存会撑爆请求体。
public sealed class ComputerImageTests
{
	[Fact]
	public void KeepsPngWhenTheImageIsSmall()
	{
		var screen = Flat(320, 200);

		var (bytes, mime) = ComputerImage.Encode(screen, 512 * 1024, 90);

		Assert.Equal("image/png", mime);
		Assert.True(bytes.Length < 8 * 1024);
		Assert.Equal(ComputerImage.EncodePng(screen), bytes);
	}

	[Fact]
	public void FallsBackToJpegWhenPngExceedsTheBudget()
	{
		// 满屏噪点是最坏情况：PNG 一点压不动，正好用来验证回退。
		var screen = Noise(1_600, 900);
		var png = ComputerImage.EncodePng(screen);
		Assert.True(png.Length > 512 * 1024, $"png={png.Length}");

		var (bytes, mime) = ComputerImage.Encode(screen, 512 * 1024, 90);

		Assert.Equal("image/jpeg", mime);
		// 噪点是最费 JPEG 的输入，实测仍是 PNG 的三成上下。
		Assert.True(bytes.Length < png.Length * 35 / 100, $"jpeg={bytes.Length} png={png.Length}");
		Assert.Equal(0xFF, bytes[0]);
		Assert.Equal(0xD8, bytes[1]);
	}

	[Fact]
	public void JpegFallbackKeepsThePictureInOnePiece()
	{
		// channels 是输入采样数：传 3 会让编码器按三字节行宽读 RGBA，出来是斜切的花屏。
		// 左红右蓝的图只要串了行，四个角的颜色就对不上。
		var screen = Halves(512, 512);

		var (bytes, mime) = ComputerImage.Encode(screen, 1, 90);

		Assert.Equal("image/jpeg", mime);
		var pixels = new byte[512 * 512 * 4];
		Sdcb.SimdCodecs.Jpeg.JpegDecoder.DecodeTo(bytes, pixels, 512 * 4, Sdcb.SimdCodecs.Jpeg.JpegPixelFormat.Rgba32);
		AssertRed(pixels, 0, 0, 512);
		AssertBlue(pixels, 511, 511, 512);
		AssertRed(pixels, 0, 511, 512);
		AssertBlue(pixels, 511, 0, 512);
	}

	private static void AssertRed(byte[] pixels, int x, int y, int width)
	{
		var index = ((y * width) + x) * 4;
		Assert.True(pixels[index] > 190 && pixels[index + 2] < 80,
			$"({x}, {y}) = {pixels[index]}, {pixels[index + 1]}, {pixels[index + 2]}");
	}

	private static void AssertBlue(byte[] pixels, int x, int y, int width)
	{
		var index = ((y * width) + x) * 4;
		Assert.True(pixels[index + 2] > 190 && pixels[index] < 80,
			$"({x}, {y}) = {pixels[index]}, {pixels[index + 1]}, {pixels[index + 2]}");
	}

	// 左半红、右半蓝：错位一个像素就会串色，错一行就整片错。
	// 每个像素再加 ±40 的扰动，否则纯色 PNG 会被压到比 JPEG 还小，走不到回退分支。
	private static ComputerScreen Halves(int width, int height)
	{
		var pixels = new byte[width * height * 4];
		var random = new Random(42);
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var index = ((y * width) + x) * 4;
				var left = x < width / 2;
				// 每个像素都抖一下：纯色块 PNG 压得比 JPEG 还小，走不到回退分支。
				pixels[index] = left ? (byte)(200 + random.Next(56)) : (byte)random.Next(40);
				pixels[index + 1] = (byte)random.Next(40);
				pixels[index + 2] = left ? (byte)random.Next(40) : (byte)(200 + random.Next(56));
				pixels[index + 3] = 255;
			}
		}

		return new ComputerScreen
		{
			SnapshotId = 3, Width = width, Height = height, Rgba = pixels, Backend = "halves", Uniform = false,
		};
	}

	[Fact]
	public void KeepsPngWhenTheBudgetIsDisabled()
	{
		var screen = Noise(320, 200);

		var (_, mime) = ComputerImage.Encode(screen, 0, 90);

		Assert.Equal("image/png", mime);
	}

	private static ComputerScreen Flat(int width, int height)
	{
		var pixels = new byte[width * height * 4];
		for (var index = 3; index < pixels.Length; index += 4)
		{
			pixels[index] = 255;
		}

		return new ComputerScreen
		{
			SnapshotId = 1, Width = width, Height = height, Rgba = pixels, Backend = "flat", Uniform = true,
		};
	}

	private static ComputerScreen Noise(int width, int height)
	{
		var pixels = new byte[width * height * 4];
		Random.Shared.NextBytes(pixels);
		for (var index = 3; index < pixels.Length; index += 4)
		{
			pixels[index] = 255;
		}

		return new ComputerScreen
		{
			SnapshotId = 1, Width = width, Height = height, Rgba = pixels, Backend = "noise", Uniform = false,
		};
	}
}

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
		// 噪点是最费 JPEG 的输入，实测仍是 PNG 的三成左右。
		Assert.True(bytes.Length < png.Length * 3 / 10, $"jpeg={bytes.Length} png={png.Length}");
		Assert.Equal(0xFF, bytes[0]);
		Assert.Equal(0xD8, bytes[1]);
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

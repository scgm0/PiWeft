using Xunit;

namespace PiWeft.ComputerUse.Tests;

public sealed class ComputerScalingTests
{
	[Fact]
	public void LeavesImagesWithinTheLimitUntouched()
	{
		var rgba = new byte[1_600 * 900 * 4];
		var image = new ScreenImage(1_600, 900, rgba);

		var scaled = ComputerScaling.LimitLongEdge(image, 1_600);

		Assert.Same(rgba, scaled.Rgba);
		Assert.Equal(1_600, scaled.Width);
		Assert.Equal(900, scaled.Height);
	}

	[Fact]
	public void ScalesWideScreensByTheLongEdge()
	{
		var image = new ScreenImage(3_200, 1_800, new byte[3_200 * 1_800 * 4]);

		var scaled = ComputerScaling.LimitLongEdge(image, 1_600);

		Assert.Equal(1_600, scaled.Width);
		Assert.Equal(900, scaled.Height);
		Assert.Equal(1_600 * 900 * 4, scaled.Rgba.Length);
	}

	[Fact]
	public void ScalesTallScreensByHeight()
	{
		var image = new ScreenImage(1_080, 1_920, new byte[1_080 * 1_920 * 4]);

		var scaled = ComputerScaling.LimitLongEdge(image, 960);

		Assert.Equal(540, scaled.Width);
		Assert.Equal(960, scaled.Height);
	}

	[Fact]
	public void KeepsAtLeastOnePixel()
	{
		var image = new ScreenImage(4_000, 1, new byte[4_000 * 1 * 4]);

		var scaled = ComputerScaling.LimitLongEdge(image, 100);

		Assert.Equal(100, scaled.Width);
		Assert.True(scaled.Height >= 1);
	}
}

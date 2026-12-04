using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// 区域裁剪的边界：贴边的窗口、拖出屏幕的窗口都不能让截图变成 0×0。
public sealed class ComputerCroppingTests
{
	[Fact]
	public void KeepsARegionThatFitsInsideTheImage()
	{
		Assert.Equal((10, 20, 30, 40), ComputerCropping.Clamp(10, 20, 30, 40, 100, 100));
	}

	[Fact]
	public void ClampsARegionHangingOffTheRightEdge()
	{
		Assert.Equal((90, 0, 10, 20), ComputerCropping.Clamp(90, 0, 50, 20, 100, 100));
	}

	[Fact]
	public void ClampsARegionStartingOutsideTheImageToOnePixel()
	{
		Assert.Equal((99, 99, 1, 1), ComputerCropping.Clamp(400, 400, 10, 10, 100, 100));
	}

	[Fact]
	public void TreatsAZeroSizedElementAsOnePixel()
	{
		Assert.Equal((5, 5, 1, 1), ComputerCropping.Clamp(5, 5, 0, 0, 100, 100));
	}

	[Fact]
	public void CopiesTheRequestedPixelsInRowOrder()
	{
		// 4×3 的图，每像素填它的索引，裁 (1,1) 2×2 应该拿到索引 5、6、9、10。
		var pixels = new byte[4 * 3 * 4];
		for (var index = 0; index < 12; index++)
		{
			pixels[index * 4] = (byte)index;
		}

		var cropped = ComputerCropping.Crop(new ScreenImage(4, 3, pixels), 1, 1, 2, 2);
		Assert.Equal(2, cropped.Width);
		Assert.Equal(2, cropped.Height);
		Assert.Equal([5, 6, 9, 10], new[] { cropped.Rgba[0], cropped.Rgba[4], cropped.Rgba[8], cropped.Rgba[12] });
	}
}

using System.Runtime.Versioning;
using PiWeft.ComputerUse.Linux;
using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// 像素转换是整屏逐点跑的，两条路径（字节重排、掩码解码）都要对。
[SupportedOSPlatform("linux")]
public sealed class X11PixelTests
{
	[Fact]
	public void ReordersBgrxBytesOnTheFastPath()
	{
		// 小端 32bpp 真彩色：内存里是 B,G,R,X。
		var rgba = X11Backend.ToRgba([0x11, 0x22, 0x33, 0x00], 4, 1, 1, 32, 0x00ff0000, 0x0000ff00, 0x000000ff, true);
		Assert.Equal([0x33, 0x22, 0x11, 0xff], rgba);
	}

	[Fact]
	public void ReordersRgbxBytesOnTheFastPath()
	{
		var rgba = X11Backend.ToRgba([0x11, 0x22, 0x33, 0x00], 4, 1, 1, 32, 0x000000ff, 0x0000ff00, 0x00ff0000, true);
		Assert.Equal([0x11, 0x22, 0x33, 0xff], rgba);
	}

	[Fact]
	public void SkipsRowPaddingWhenReordering()
	{
		// 两行，每行 4 字节像素加 2 字节填充：填充不能被当成像素。
		byte[] source =
		[
			0x11, 0x22, 0x33, 0x00, 0xee, 0xee,
			0x44, 0x55, 0x66, 0x00, 0xff, 0xff,
		];
		var rgba = X11Backend.ToRgba(source, 6, 1, 2, 32, 0x00ff0000, 0x0000ff00, 0x000000ff, true);
		Assert.Equal([0x33, 0x22, 0x11, 0xff, 0x66, 0x55, 0x44, 0xff], rgba);
	}

	[Fact]
	public void DecodesRgb565ThroughTheMaskPath()
	{
		// 纯红 0xF800，小端两字节是 0x00,0xF8。
		var rgba = X11Backend.ToRgba([0x00, 0xF8], 2, 1, 1, 16, 0xF800, 0x07E0, 0x001F, true);
		Assert.Equal([0xff, 0x00, 0x00, 0xff], rgba);
	}

	[Fact]
	public void DecodesBigEndianPixels()
	{
		// 大端 32bpp：内存里是 X,R,G,B。
		var rgba = X11Backend.ToRgba([0x00, 0x11, 0x22, 0x33], 4, 1, 1, 32, 0x00ff0000, 0x0000ff00, 0x000000ff, false);
		Assert.Equal([0x11, 0x22, 0x33, 0xff], rgba);
	}

	[Fact]
	public void LeavesChannelsWithoutAMaskBlack()
	{
		// 8bpp 调色板索引，没有掩码：输出全黑，alpha 仍是实心。
		var rgba = X11Backend.ToRgba([0x07], 1, 1, 1, 8, 0, 0, 0, true);
		Assert.Equal([0x00, 0x00, 0x00, 0xff], rgba);
	}

	[Fact]
	public void RejectsAFormatItCannotRead()
	{
		var error = Assert.Throws<ComputerException>(
			() => X11Backend.ToRgba([0x00], 1, 1, 1, 0, 0, 0, 0, true));
		Assert.Contains("不支持的 X11 像素格式", error.Message, StringComparison.Ordinal);
	}
}

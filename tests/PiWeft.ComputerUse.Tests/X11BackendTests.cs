using System.Runtime.Versioning;
using PiWeft.ComputerUse.Linux;
using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// <summary>真 X11 集成测试。没有 DISPLAY 时直接返回，与浏览器测试遇到没有 Chrome 时的处理一致。</summary>
[SupportedOSPlatform("linux")]
[Collection(X11DisplayCollection.Name)]
public sealed class X11BackendTests
{
	[Fact]
	public async Task CapturesTheRootWindowAsRgba()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
		{
			return;
		}

		using var backend = new X11Backend(new ComputerOptions());
		var image = await backend.CaptureAsync(CancellationToken.None);

		Assert.Equal("x11", backend.Name);
		Assert.True(image.Width > 0);
		Assert.True(image.Height > 0);
		Assert.Equal(image.Width * image.Height * 4, image.Rgba.Length);
		// 空桌面上每个像素仍然是不透明的：alpha 由后端补齐，不是残留的 0。
		Assert.Equal(255, image.Rgba[3]);
	}

	[Fact]
	public async Task MovesThePointerToTheRequestedPixel()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
		{
			return;
		}

		using var backend = new X11Backend(new ComputerOptions());
		var (x, y) = await backend.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = 300, Y = 200 },
			CancellationToken.None);

		Assert.Equal(300, x);
		Assert.Equal(200, y);
	}

	[Fact]
	public async Task ClampsCoordinatesIntoScreenBounds()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
		{
			return;
		}

		using var backend = new X11Backend(new ComputerOptions());
		var image = await backend.CaptureAsync(CancellationToken.None);
		var (x, y) = await backend.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = image.Width + 500, Y = image.Height + 500 },
			CancellationToken.None);

		Assert.Equal(image.Width - 1, x);
		Assert.Equal(image.Height - 1, y);
	}

	[Fact]
	public async Task RejectsUnknownButtons()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
		{
			return;
		}

		using var backend = new X11Backend(new ComputerOptions());
		var error = await Assert.ThrowsAsync<ComputerException>(() => backend.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Click, X = 10, Y = 10, Button = "thumb" },
			CancellationToken.None));

		Assert.Contains("thumb", error.Message, StringComparison.Ordinal);
	}
}

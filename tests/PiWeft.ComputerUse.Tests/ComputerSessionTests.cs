using System.Runtime.Versioning;
using PiWeft.ComputerUse.Linux;
using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// 会话层的两条硬规则：没看过屏幕不许点，坐标超出屏幕就报错。
[SupportedOSPlatform("linux")]
[Collection(X11DisplayCollection.Name)]
public sealed class ComputerSessionTests
{
	[Fact]
	public async Task RefusesToActBeforeAnyScreenshot()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var error = await Assert.ThrowsAsync<ComputerException>(() => session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Click, X = 10, Y = 10 },
			CancellationToken.None));

		Assert.Contains("computer_read", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task RefusesCoordinatesOutsideTheScreen()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var screen = await session.CaptureAsync(CancellationToken.None);

		var error = await Assert.ThrowsAsync<ComputerException>(() => session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Click, X = screen.Width, Y = 10 },
			CancellationToken.None));
		Assert.Contains("超出范围", error.Message, StringComparison.Ordinal);

		var negative = await Assert.ThrowsAsync<ComputerException>(() => session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = -1, Y = 10 },
			CancellationToken.None));
		Assert.Contains("超出范围", negative.Message, StringComparison.Ordinal);

		// 越界的拖拽终点同样要拦住，否则会拖到屏幕外。
		var drag = await Assert.ThrowsAsync<ComputerException>(() => session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Drag, X = 5, Y = 5, ToX = screen.Width + 5, ToY = 5 },
			CancellationToken.None));
		Assert.Contains("toX/toY", drag.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task AcceptsCoordinatesInsideTheScreen()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var screen = await session.CaptureAsync(CancellationToken.None);
		var result = await session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = screen.Width - 1, Y = screen.Height - 1 },
			CancellationToken.None);

		Assert.Equal(screen.Width - 1, result.X);
		Assert.Equal(screen.Height - 1, result.Y);
	}

	[Fact]
	public async Task ReportsAUniformScreenAndStillReturnsIt()
	{
		// 纯色屏用一个假后端造，别依赖 Xvfb 的根窗口：别的用例在屏幕上画了什么就判不出来了。
		using var session = new ComputerSession(new FlatBackend(64, 32, null), NoScale);
		var screen = await session.CaptureAsync(CancellationToken.None);

		Assert.True(screen.Uniform);
		Assert.True(screen.SnapshotId >= 1);
		Assert.Equal(64, screen.Width);
	}

	[Fact]
	public async Task FollowsTheSizeTheModelActuallySees()
	{
		// 工具层交给模型前还会缩一次图：缩完的尺寸要回写，否则坐标仍按缩之前的尺寸换算。
		using var session = new ComputerSession(new FlatBackend(64, 32, null), NoScale);
		await session.CaptureAsync(CancellationToken.None);
		session.AdjustViewSize(32, 16);

		var moved = await session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = 16, Y = 8 },
			CancellationToken.None);

		Assert.Equal((32, 16), (moved.X, moved.Y));
	}

	[Fact]
	public async Task SeesASmallWindowOnAnOtherwiseFlatScreen()
	{
		// 采样要按行铺开：只沿线性下标步进时，一个落在中间的窗口很容易被漏掉。
		using var session = new ComputerSession(new FlatBackend(640, 480, (40, 30)), NoScale);
		var screen = await session.CaptureAsync(CancellationToken.None);

		Assert.False(screen.Uniform);
	}

	[Fact]
	public async Task TypesNonAsciiThroughATemporaryKeyMapping()
	{
		if (!HasX11())
		{
			return;
		}

		using var backend = new X11Backend(NoScale);
		await backend.CaptureAsync(CancellationToken.None);

		// Xvfb 里没有应用接收，这里验证的是临时 keymap 能建、能发、能恢复而不抛。
		var (x, y) = await backend.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Type, Text = "中文 ok" },
			CancellationToken.None);

		// 键码发完要把光标位置读回来，说明这把锁内没有留下半截状态。
		Assert.True(x >= 0);
		Assert.True(y >= 0);
	}

	/// 不缩放：断言里的坐标才与屏幕像素一一对应。
	private static readonly ComputerOptions NoScale = new() { MaxLongEdge = 100_000 };

	[Fact]
	public async Task ReadsTheAccessibilityTreeAndItsRefs()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var tree = await session.TreeAsync(48_000, CancellationToken.None);
		if (tree is null)
		{
			// 没有 accessibility 总线：工具层会退回截图，这里不算失败。
			return;
		}

		Assert.Contains("[ref=e", tree.Text, StringComparison.Ordinal);
		Assert.NotEmpty(tree.Elements);
		Assert.StartsWith("e", tree.Elements[0].Ref, StringComparison.Ordinal);
		Assert.True(tree.AppCount > 0);
	}

	[Fact]
	public async Task RefusesAStaleElementReference()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		if (await session.TreeAsync(48_000, CancellationToken.None) is null)
		{
			return;
		}

		var error = await Assert.ThrowsAsync<ComputerException>(
			() => session.ActOnElementAsync("e9999", type: false, text: null, CancellationToken.None));
		Assert.Contains("失效", error.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task ZoomsIntoAnElementWithoutChangingTheCoordinateBase()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var screen = await session.CaptureAsync(CancellationToken.None);
		var zoomed = await session.ZoomAsync(
			new ComputerElement { Ref = "e1", Role = "test", Name = "test", X = 8, Y = 6, Width = 64, Height = 32 },
			CancellationToken.None);
		Assert.Equal(64, zoomed.Width);
		Assert.Equal(32, zoomed.Height);
		Assert.Equal((8, 6), (zoomed.X, zoomed.Y));
		Assert.Equal((screen.Width, screen.Height), (zoomed.ScreenWidth, zoomed.ScreenHeight));
		Assert.Equal(64 * 32 * 4, zoomed.Screen.Rgba.Length);

		// 放大之后动作仍按整屏解释：右上角附近的位置不该被裁成「超出范围」。
		var moved = await session.ExecuteAsync(
			new ComputerAction { Kind = ComputerActionKind.Move, X = screen.Width - 1, Y = screen.Height - 1 },
			CancellationToken.None);
		Assert.Equal((screen.Width - 1, screen.Height - 1), (moved.X, moved.Y));
	}

	[Fact]
	public async Task RefusesSetValueOnANonNumericElement()
	{
		if (!HasX11())
		{
			return;
		}

		using var session = new ComputerSession(new X11Backend(NoScale), NoScale);
		var tree = await session.TreeAsync(48_000, CancellationToken.None);
		if (tree is null)
		{
			return;
		}

		// 按钮没有 Value 接口：设值必须报错，而不是静默地什么都没发生。
		var button = tree.Elements.FirstOrDefault(static element => element.Role.Contains("button", StringComparison.Ordinal));
		if (button is null)
		{
			return;
		}

		var error = await Assert.ThrowsAsync<ComputerException>(
			() => session.SetElementValueAsync(button.Ref, 5, CancellationToken.None));
		Assert.Contains("不接受直接设值", error.Message, StringComparison.Ordinal);
	}

	/// <summary>纯色屏，可选在 (x, y) 起画一个 8×8 的异色方块。</summary>
	private sealed class FlatBackend(int width, int height, (int X, int Y)? block) : IComputerBackend
	{
		public string Name => "flat";

		public Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken)
		{
			var pixels = new byte[width * height * 4];
			Array.Fill(pixels, (byte)0);
			for (var index = 3; index < pixels.Length; index += 4)
			{
				pixels[index] = 255;
			}

			if (block is { } spot)
			{
				for (var y = spot.Y; y < spot.Y + 8 && y < height; y++)
				{
					for (var x = spot.X; x < spot.X + 8 && x < width; x++)
					{
						pixels[(((y * width) + x) * 4) + 1] = 200;
					}
				}
			}

			return Task.FromResult(new ScreenImage(width, height, pixels));
		}

		public Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken) =>
			Task.FromResult((action.X, action.Y));

		public void Dispose()
		{
		}
	}

	private static bool HasX11() => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
}

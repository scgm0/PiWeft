using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Resources;
using Aprillz.MewUI.Svg;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class AppIconTests
{
	// 资源名与 Window.Icon 的设置共用一个字面量；拼错时启动会抛异常，这里先把问题挡在测试里。
	[Fact]
	public void EmbeddedIconCoversTaskbarSizes()
	{
		var icon = IconSource.FromResource<MainWindow>("PiWeft.Desktop.Resources.appicon.piweft.ico");

		foreach (var size in new[] { 16, 24, 32, 48, 64, 128, 256 })
		{
			Assert.NotNull(icon.Pick(size));
		}
	}

	// 起始页的品牌标直接取同一份 SVG：资源名写错会让欢迎页构建时抛异常，先把名字挡在测试里。
	[Fact]
	public void BrandMarkSvgIsEmbeddedAndParses()
	{
		using var source = SvgImageSource.FromResource(
			typeof(MainWindow).Assembly, "PiWeft.Desktop.Resources.appicon.piweft.svg");

		Assert.Equal(1024, source.IntrinsicSize.Width, 1);
		Assert.Equal(1024, source.IntrinsicSize.Height, 1);
	}

	// macOS 图标按 Big Sur 规范要求四周透明边距（主体 824 居中于 1024），满画布会在 Dock 里显得过大。
	[Fact]
	public void MacIconKeepsTheBigSurSafeAreaMargin()
	{
		var project = FindDesktopProject();
		var path = Path.Combine(project, "Resources", "appicon", "png", "piweft-mac-1024.png");
		Assert.True(File.Exists(path), $"缺少 macOS 图标源：{path}");

		Assert.True(ImageDecoders.TryDecode(File.ReadAllBytes(path), out var decoded));
		Assert.Equal(1024, decoded.WidthPx);
		Assert.Equal(1024, decoded.HeightPx);

		var minX = decoded.WidthPx;
		var minY = decoded.HeightPx;
		var maxX = -1;
		var maxY = -1;
		for (var y = 0; y < decoded.HeightPx; y++)
			for (var x = 0; x < decoded.WidthPx; x++)
			{
				if (decoded.Data[(y * decoded.WidthPx + x) * 4 + 3] == 0) continue;
				minX = Math.Min(minX, x);
				minY = Math.Min(minY, y);
				maxX = Math.Max(maxX, x);
				maxY = Math.Max(maxY, y);
			}

		// 四角与四边都透明，非透明主体落在 100..923 之间（约 824 像素）。
		Assert.InRange(minX, 98, 102);
		Assert.InRange(minY, 98, 102);
		Assert.InRange(maxX, 921, 925);
		Assert.InRange(maxY, 921, 925);
		Assert.Equal(0, decoded.Data[3]);
		Assert.Equal(0, decoded.Data[((512 * decoded.WidthPx) + 0) * 4 + 3]);
	}

	// 共享图标源不能暴露 Changed：Image 会强订阅它，并因此在关闭会话标签后把控件树留在堆里。
	[Fact]
	public void SharedIconSourcesDoNotNotifyImageConsumers()
	{
		var icon = AppIcons.Get("plus");
		var brand = AppIcons.Brand();

		Assert.IsAssignableFrom<IVectorImageSource>(icon);
		Assert.IsAssignableFrom<IVectorImageSource>(brand);
		Assert.IsNotAssignableFrom<INotifyImageChanged>(icon);
		Assert.IsNotAssignableFrom<INotifyImageChanged>(brand);
	}

	// 共享源仍被别的活控件使用时，旧标签里的图标绑定也不能把标签留在堆里。
	[Fact]
	public void ReleasedTabIsCollectedWhileSharedIconSourceStaysAlive()
	{
		var anchor = new Image().Source(AppIcons.Icon("check", "primary").Source);
		Assert.NotNull(anchor.Source);
		var weak = CreateAndReleaseTab();
		for (var attempt = 0; attempt < 20 && weak.IsAlive; attempt++)
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			Thread.Sleep(10);
		}

		GC.KeepAlive(anchor);
		Assert.False(weak.IsAlive);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference CreateAndReleaseTab()
	{
		var root = Path.Combine(Path.GetTempPath(), "piweft-icon-release-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(root);
		try
		{
			var model = new Model { Id = "test-model", Name = "Test", Provider = "fixture", Api = "openai-completions" };
			var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = root,
				Model = model,
				StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "done"),
				Session = SessionManager.InMemory(root),
				Persist = false,
				Skills = [],
				PromptTemplates = [],
			});
			var tab = new SessionTab(session, [model], "图标回收");
			var weak = new WeakReference(tab);
			tab.Dispose();
			session.Dispose();
			return weak;
		}
		finally
		{
			if (Directory.Exists(root))
			{
				Directory.Delete(root, recursive: true);
			}
		}
	}

	private static string FindDesktopProject()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);

		while (directory is not null)
		{
			var candidate = Path.Combine(directory.FullName, "src", "PiWeft.Desktop");
			if (Directory.Exists(Path.Combine(candidate, "Resources", "icons")))
			{
				return candidate;
			}

			directory = directory.Parent;
		}

		throw new DirectoryNotFoundException("没有找到 src/PiWeft.Desktop");
	}
}

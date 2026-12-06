using System.Diagnostics;
using System.Runtime.Versioning;
using PiWeft.ComputerUse;
using PiWeft.ComputerUse.Linux;
using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// <summary>
/// Wayland 下打中文的端到端验证：klipper 写剪贴板 + uinput 发 Ctrl+V，落到一个 X11 输入框里。
/// 会往真实桌面注入按键，所以默认跳过；本机手工验证时设 <c>PI_COMPUTER_PASTE_TEST=1</c>。
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class WaylandPasteTests
{
	private static readonly ComputerOptions NoScale = new() { MaxLongEdge = 100_000 };

	[Fact]
	public async Task PastesChineseIntoAnX11Entry()
	{
		if (!OperatingSystem.IsLinux() ||
			Environment.GetEnvironmentVariable("PI_COMPUTER_PASTE_TEST") != "1" ||
			string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
		{
			return;
		}

		var output = Path.Combine(Path.GetTempPath(), $"piweft-paste-{Guid.NewGuid():N}.txt");
		using var entry = Process.Start(new ProcessStartInfo("python3", ["-c", EntryScript, output])
		{
			UseShellExecute = false,
			RedirectStandardError = true,
		});
		Assert.NotNull(entry);

		try
		{
			// 等窗口映射出来，再确认它真的拿到了焦点：焦点没拿到就按 Ctrl+V 会打进别的窗口。
			await Task.Delay(2_000);
			if (!ActivateWindow())
			{
				return;
			}

			await Task.Delay(500);

			using var session = new ComputerSession(new WaylandBackend(NoScale), NoScale);
			await session.ExecuteAsync(
				new ComputerAction { Kind = ComputerActionKind.Type, Text = "中文粘贴测试" },
				CancellationToken.None);

			for (var attempt = 0; attempt < 25 && ReadOutput(output) is null; attempt++)
			{
				await Task.Delay(200);
			}

			Assert.Equal("中文粘贴测试", ReadOutput(output));
		}
		finally
		{
			if (!entry.HasExited)
			{
				entry.Kill();
			}

			File.Delete(output);
		}
	}

	[Fact]
	public async Task RestoresTheClipboardAfterPasting()
	{
		if (!OperatingSystem.IsLinux() ||
			Environment.GetEnvironmentVariable("PI_COMPUTER_PASTE_TEST") != "1" ||
			string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
		{
			return;
		}

		using var clipboard = await ClipboardWriter.TryCreateAsync(CancellationToken.None);
		if (clipboard is null)
		{
			// 没有 klipper 的桌面走不到粘贴这条路，也就没有要还原的东西。
			return;
		}

		var original = "piweft-original-" + Guid.NewGuid().ToString("N");
		Assert.True(await clipboard.WriteAsync(original, CancellationToken.None));

		var output = Path.Combine(Path.GetTempPath(), $"piweft-paste-{Guid.NewGuid():N}.txt");
		using var entry = Process.Start(new ProcessStartInfo("python3", ["-c", EntryScript, output])
		{
			UseShellExecute = false,
			RedirectStandardError = true,
		});
		Assert.NotNull(entry);

		try
		{
			await Task.Delay(2_000);
			if (!ActivateWindow())
			{
				return;
			}

			await Task.Delay(500);

			using var session = new ComputerSession(new WaylandBackend(NoScale), NoScale);
			await session.ExecuteAsync(
				new ComputerAction { Kind = ComputerActionKind.Type, Text = "piweft pasted" },
				CancellationToken.None);

			for (var attempt = 0; attempt < 25 && ReadOutput(output) is null; attempt++)
			{
				await Task.Delay(200);
			}

			Assert.Equal("piweft pasted", ReadOutput(output));
			await Task.Delay(500);
			Assert.Equal(original, await clipboard.ReadAsync(CancellationToken.None));
		}
		finally
		{
			if (!entry.HasExited)
			{
				entry.Kill();
			}

			File.Delete(output);
		}
	}

	private static bool ActivateWindow()
	{
		using var search = Process.Start(new ProcessStartInfo(
			"sh", ["-c", "xdotool search --name piweft-paste-test windowactivate --sync"])
		{
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		});
		if (search is null)
		{
			return false;
		}

		search.WaitForExit();
		return search.ExitCode == 0;
	}

	private static string? ReadOutput(string path) =>
		File.Exists(path) && File.ReadAllText(path) is { Length: > 0 } text ? text : null;

	// Tk 的 Entry 把 Ctrl+V 绑成 <<Paste>>，内容每 200 毫秒落盘，测试不必等窗口关闭。
	private const string EntryScript = """
		import sys, tkinter as tk
		out = sys.argv[1]
		root = tk.Tk()
		root.title("piweft-paste-test")
		entry = tk.Entry(root, width=48)
		entry.pack()
		entry.focus_set()
		def tick():
		    try:
		        open(out, "w").write(entry.get())
		    except Exception:
		        pass
		    root.after(200, tick)
		tick()
		root.after(20000, root.destroy)
		root.mainloop()
		""";
}

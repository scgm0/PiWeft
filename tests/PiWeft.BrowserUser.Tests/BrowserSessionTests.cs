using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 真开一个 Chrome 跑 CDP 的集成测试。机器上没有 Chromium 时直接返回：
/// 这条要看的是「启动 → 附加 → 快照 → 截图」这条链，不是环境本身。
public sealed class BrowserSessionTests
{
	[Fact]
	public async Task ClosingLeavesTheSessionRestartable()
	{
		await using var browser = new BrowserSession(new BrowserOptions
		{
			ExecutablePath = "/nonexistent/chrome-for-test",
		});

		await browser.CloseAsync();

		// 关的是浏览器不是会话：下一次调用应当重新去启动，「找不到」才是对的结果。
		var error = await Record.ExceptionAsync(() => browser.SnapshotAsync(CancellationToken.None));
		var failure = Assert.IsType<BrowserException>(error);
		Assert.DoesNotContain("disposed", failure.Message, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public async Task ReadingTheSamePageTwiceReportsOnlyChangesAndNavigationStartsOver()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-diff-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				Headless = true,
				UserDataDir = profile,
			});
			using var page = new LoopbackPage(
				"<!doctype html><html><head><title>Diff</title></head>" +
				"<body><h1>Hello</h1><button>Search</button><a href=\"/inner\">Docs</a></body></html>",
				"<html><head><title>Inner</title></head><body><p>inner</p></body></html>");

			var first = await browser.NavigateAsync(page.Url, CancellationToken.None);
			Assert.False(first.Diff);
			Assert.Contains("Search", first.Text, StringComparison.Ordinal);

			var second = await browser.SnapshotAsync(CancellationToken.None);
			Assert.True(second.Diff);
			Assert.Empty(second.Text);
			Assert.True(second.Unchanged >= 3);
			// 没变的页面里 ref 还是原来那批，模型可以接着用。
			Assert.Equal(first.Refs.Count, second.Refs.Count);

			// 换页面之后旧索引不再指同一个元素，必须回到全量。
			var navigated = await browser.NavigateAsync(page.UrlFor("/inner", "127.0.0.1"), CancellationToken.None);
			Assert.False(navigated.Diff);
			Assert.Contains("inner", navigated.Text, StringComparison.Ordinal);
		}
		finally
		{
			try
			{
				Directory.Delete(profile, true);
			}
			catch (IOException)
			{
			}
		}
	}

	[Fact]
	public async Task NavigatesSnapshotsAndScreenshotsALocalPage()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-test-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				UserDataDir = profile,
				ViewportWidth = 800,
				ViewportHeight = 600,
			});
			using var page = new LoopbackPage(
				"<!doctype html><html><head><title>Fixture</title></head>" +
				"<body><h1>Hello</h1><a href=\"/next\">Docs</a><button>Search</button></body></html>");

			var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);

			Assert.Equal("Fixture", snapshot.Title);
			Assert.StartsWith(page.Url, snapshot.Url.OriginalString);
			Assert.Equal(800, snapshot.ViewportWidth);
			Assert.Equal(600, snapshot.ViewportHeight);
			Assert.Contains("Hello", snapshot.Text, StringComparison.Ordinal);
			Assert.Contains("\"Search\"", snapshot.Text, StringComparison.Ordinal);
			Assert.Contains("\"Docs\" [ref=e", snapshot.Text, StringComparison.Ordinal);
			Assert.True(snapshot.Refs.Count >= 2);

			var second = await browser.SnapshotAsync(CancellationToken.None);
			Assert.True(second.SnapshotId > snapshot.SnapshotId);

			// 文本页走 PNG：无损、小字不糊，体积与 JPEG q90 相当。
			var screenshot = await browser.ScreenshotAsync(fullPage: false, CancellationToken.None);
			Assert.Equal("image/png", screenshot.MimeType);
			Assert.True(screenshot.Bytes.Length > 1_000);
			Assert.Equal(0x89, screenshot.Bytes[0]);
			Assert.Equal((byte)'P', screenshot.Bytes[1]);

			var tabs = await browser.ListTabsAsync(CancellationToken.None);
			Assert.Contains(tabs, static tab => tab.Active);
		}
		finally
		{
			if (Directory.Exists(profile))
			{
				try
				{
					Directory.Delete(profile, recursive: true);
				}
				catch (IOException)
				{
					// Chrome 可能还有收尾中的句柄：测试用的临时目录，留给系统清理。
				}
			}
		}
	}

	[Fact]
	public async Task PhotoHeavyPagesFallBackToJpeg()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-test-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				UserDataDir = profile,
				ViewportWidth = 800,
				ViewportHeight = 600,
			});

			// 满屏噪声：PNG 会到几 MB，触发回退。文本页正好相反，见上一条用例。
			using var page = new LoopbackPage(
				"<!doctype html><html><body style=\"margin:0;background:#000\">" +
				"<canvas id=c width=800 height=600></canvas>" +
				"<script>const ctx=document.getElementById('c').getContext('2d');" +
				"const image=ctx.createImageData(800,600);" +
				"for(let i=0;i<image.data.length;i+=4){" +
				"image.data[i]=Math.random()*255;image.data[i+1]=Math.random()*255;" +
				"image.data[i+2]=Math.random()*255;image.data[i+3]=255;}" +
				"ctx.putImageData(image,0,0);</script></body></html>");

			await browser.NavigateAsync(page.Url, CancellationToken.None);
			var shot = await browser.ScreenshotAsync(fullPage: false, CancellationToken.None);

			Assert.Equal("image/jpeg", shot.MimeType);
			Assert.Equal(0xFF, shot.Bytes[0]);
			Assert.Equal(0xD8, shot.Bytes[1]);
		}
		finally
		{
			if (Directory.Exists(profile))
			{
				try
				{
					Directory.Delete(profile, recursive: true);
				}
				catch (IOException)
				{
				}
			}
		}
	}

	[Fact]
	public async Task CrossOriginIframeIsReportedButNotExpanded()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-test-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				UserDataDir = profile,
				ViewportWidth = 800,
				ViewportHeight = 600,
			});

			// 同一端口、不同 host：127.0.0.1 与 localhost 是不同 site，iframe 会进独立进程。
			using var page = new LoopbackPage(
				"<!doctype html><html><body><h1>OUTER-TEXT</h1>" +
				"<iframe src=\"{{inner}}\" width=400 height=200></iframe></body></html>",
				"<!doctype html><html><body><h1>INNER-TEXT</h1><button>Inner</button></body></html>");

			var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);

			Assert.Contains("OUTER-TEXT", snapshot.Text, StringComparison.Ordinal);
			// OOPIF 的节点不在主帧的 AX 树里：能看见 Iframe 本身，看不见里面的内容。
			Assert.Contains("Iframe", snapshot.Text, StringComparison.Ordinal);
			Assert.DoesNotContain("INNER-TEXT", snapshot.Text, StringComparison.Ordinal);
			Assert.Contains(snapshot.CrossOriginFrames, static url => url.Contains("/inner", StringComparison.Ordinal));
		}
		finally
		{
			if (Directory.Exists(profile))
			{
				try
				{
					Directory.Delete(profile, recursive: true);
				}
				catch (IOException)
				{
				}
			}
		}
	}

	[Fact]
	public async Task UnreachableHostReportsAnErrorInsteadOfHanging()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-test-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				UserDataDir = profile,
				NavigateTimeoutMs = 5_000,
			});

			await Assert.ThrowsAnyAsync<BrowserException>(() =>
				browser.NavigateAsync("http://127.0.0.1:1/never", CancellationToken.None));
		}
		finally
		{
			if (Directory.Exists(profile))
			{
				try
				{
					Directory.Delete(profile, recursive: true);
				}
				catch (IOException)
				{
				}
			}
		}
	}

	// 找浏览器的逻辑在 TestChrome：动作测试也要用同一份。
	private static string? FindChrome() => TestChrome.Find();
}

using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// 多会话共用一个浏览器：各自标签页、各自 ref 表，关会话不等于关浏览器。
/// 真开 Chrome 跑 CDP；机器上没有浏览器时直接返回。
public sealed class BrowserSessionSharingTests
{
	[Fact]
	public async Task TwoSessionsShareOneBrowserAndKeepTheirOwnTabs()
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profile = TemporaryProfile();
		try
		{
			await using var first = new BrowserSession(Options(chrome, profile));
			await using var second = new BrowserSession(Options(chrome, profile));
			using var pageA = new LoopbackPage(
				"<!doctype html><html><head><title>Alpha</title></head>" +
				"<body><h1>ALPHA</h1><button>First</button></body></html>");
			using var pageB = new LoopbackPage(
				"<!doctype html><html><head><title>Beta</title></head>" +
				"<body><h1>BETA</h1><button>Second</button></body></html>");

			var a = await first.NavigateAsync(pageA.Url, CancellationToken.None);
			var b = await second.NavigateAsync(pageB.Url, CancellationToken.None);
			Assert.Equal("Alpha", a.Title);
			Assert.Equal("Beta", b.Title);

			// 同一个浏览器：各自都能看见对方的标签页，但只有一条属于自己。
			var tabs = await first.ListTabsAsync(CancellationToken.None);
			Assert.True(tabs.Count >= 2, "两个会话应当共用一个浏览器");
			Assert.Single(tabs, static tab => tab.Owned);

			// 另一个会话导航不会把本会话的页面带走：同一页面重读只回变化，正文为空。
			var reread = await first.SnapshotAsync(CancellationToken.None);
			Assert.StartsWith(pageA.Url, reread.Url.OriginalString, StringComparison.Ordinal);
			Assert.True(reread.Diff);

			// ref 表按会话隔离：每个会话只看得到自己快照发出的编号。
			Assert.NotSame(a.Refs, b.Refs);
			var error = await Assert.ThrowsAsync<BrowserException>(() =>
				second.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = "e9999" },
					CancellationToken.None));
			Assert.Contains("当前快照", error.Message, StringComparison.Ordinal);
		}
		finally
		{
			DeleteProfile(profile);
		}
	}

	[Fact]
	public async Task ClosingOneSessionLeavesTheOtherAndTheBrowserAlive()
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profile = TemporaryProfile();
		try
		{
			await using var first = new BrowserSession(Options(chrome, profile));
			await using var second = new BrowserSession(Options(chrome, profile));
			using var pageA = new LoopbackPage(
				"<!doctype html><html><head><title>Alpha</title></head><body><h1>ALPHA</h1></body></html>");
			using var pageB = new LoopbackPage(
				"<!doctype html><html><head><title>Beta</title></head><body><h1>BETA</h1></body></html>");

			var a = await first.NavigateAsync(pageA.Url, CancellationToken.None);
			await second.NavigateAsync(pageB.Url, CancellationToken.None);

			// 关的是本会话的标签页：另一个会话的页面与浏览器都要留下。
			await second.CloseAsync();
			var reread = await first.SnapshotAsync(CancellationToken.None);
			Assert.StartsWith(pageA.Url, reread.Url.OriginalString, StringComparison.Ordinal);

			// 关过的会话还能用：下一次调用新开一个标签页。
			var rebound = await second.NavigateAsync(pageB.Url, CancellationToken.None);
			Assert.Equal("Beta", rebound.Title);

			// 第一个会话的对象仍然指向原来那个标签页，没有被新开的顶掉。
			var still = await first.SnapshotAsync(CancellationToken.None);
			Assert.StartsWith(pageA.Url, still.Url.OriginalString, StringComparison.Ordinal);
			Assert.True(a.SnapshotId < still.SnapshotId);
		}
		finally
		{
			DeleteProfile(profile);
		}
	}

	[Fact]
	public async Task SessionsWithDifferentProfilesDoNotShareABrowser()
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profileA = TemporaryProfile();
		var profileB = TemporaryProfile();
		try
		{
			await using var first = new BrowserSession(Options(chrome, profileA));
			await using var second = new BrowserSession(Options(chrome, profileB));
			using var pageA = new LoopbackPage(
				"<!doctype html><html><head><title>Alpha</title></head><body><h1>ALPHA</h1></body></html>");
			using var pageB = new LoopbackPage(
				"<!doctype html><html><head><title>Beta</title></head><body><h1>BETA</h1></body></html>");

			await first.NavigateAsync(pageA.Url, CancellationToken.None);
			await second.NavigateAsync(pageB.Url, CancellationToken.None);

			// 不同 profile 是两个浏览器，各自只看得到自己的标签页。
			var tabs = await first.ListTabsAsync(CancellationToken.None);
			Assert.Contains(tabs, static tab => tab.Owned);
			Assert.DoesNotContain(tabs, tab => tab.Url.OriginalString.StartsWith(pageB.Url, StringComparison.Ordinal));
		}
		finally
		{
			DeleteProfile(profileA);
			DeleteProfile(profileB);
		}
	}

	[Fact]
	public async Task ConnectingToAnAlreadyRunningProfileReusesIt()
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profile = TemporaryProfile();
		try
		{
			var options = Options(chrome, profile);
			var (first, owned) = await ChromeProcess.ConnectOrStartAsync(options, CancellationToken.None);
			try
			{
				Assert.NotNull(owned);

				// 第二个进程（桌面与 CLI 同时用 agent 目录）不启动新 Chrome，直接连上已有的。
				var (second, reused) = await ChromeProcess.ConnectOrStartAsync(options, CancellationToken.None);
				await using (second)
				{
					Assert.Null(reused);
					var targets = await second.SendAsync("Target.getTargets", null, null, CancellationToken.None);
					Assert.NotNull(targets["targetInfos"]);
				}
			}
			finally
			{
				await first.DisposeAsync();
				if (owned is not null)
				{
					await owned.DisposeAsync();
				}
			}
		}
		finally
		{
			DeleteProfile(profile);
		}
	}

	[Fact]
	public async Task ConcurrentReadsFromTwoSessionsDoNotInterleave()
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profile = TemporaryProfile();
		try
		{
			await using var first = new BrowserSession(Options(chrome, profile));
			await using var second = new BrowserSession(Options(chrome, profile));
			using var pageA = new LoopbackPage(
				"<!doctype html><html><head><title>Alpha</title></head><body><button>One</button></body></html>");
			using var pageB = new LoopbackPage(
				"<!doctype html><html><head><title>Beta</title></head><body><button>Two</button></body></html>");
			await first.NavigateAsync(pageA.Url, CancellationToken.None);
			await second.NavigateAsync(pageB.Url, CancellationToken.None);

			// 两个会话同时读：共享 socket 的发送必须串行，响应要回到各自的调用。
			var reads = Enumerable.Range(0, 4)
				.Select(index => index % 2 == 0
					? first.SnapshotAsync(CancellationToken.None)
					: second.SnapshotAsync(CancellationToken.None))
				.ToArray();
			var snapshots = await Task.WhenAll(reads);

			Assert.All(snapshots, static snapshot => Assert.True(snapshot.ElementCount > 0));
			Assert.Equal(
				["Alpha", "Beta", "Alpha", "Beta"],
				snapshots.Select(static snapshot => snapshot.Title).ToArray());
		}
		finally
		{
			DeleteProfile(profile);
		}
	}

	private static BrowserOptions Options(string chrome, string profile) => new()
	{
		ExecutablePath = chrome,
		UserDataDir = profile,
		Headless = true,
	};

	private static string TemporaryProfile() =>
		Path.Combine(Path.GetTempPath(), "piweft-browser-shared-" + Guid.NewGuid().ToString("N")[..8]);

	private static void DeleteProfile(string profile)
	{
		if (!Directory.Exists(profile))
		{
			return;
		}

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

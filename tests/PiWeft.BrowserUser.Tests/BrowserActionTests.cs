using System.Text.RegularExpressions;
using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// browser_act 的集成测试：真开 Chrome，点真实按钮、输真实文本。
/// 机器上没有 Chromium 时直接返回，和 BrowserSessionTests 的口径一致。
public sealed class BrowserActionTests
{
	[Fact]
	public async Task HoversAndClicksAButtonUsingRefsFromTheSnapshot()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Actions</title></head><body>
			<h1>Actions</h1>
			<button id="hit"
				onmouseover="document.getElementById('hover').textContent='hovered'"
				onclick="document.getElementById('out').textContent='clicked'">Press me</button>
			<div id="hover">not hovered</div>
			<div id="out">idle</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var button = RefOf(snapshot, "button \"Press me\"");

				var hover = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Hover, Ref = button },
					CancellationToken.None);
				Assert.False(hover.Navigated);
				Assert.True(hover.X > 0);
				Assert.True(hover.Y > 0);
				Assert.Contains("hovered", (await browser.SnapshotAsync(CancellationToken.None)).Text, StringComparison.Ordinal);

				var click = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = button },
					CancellationToken.None);
				Assert.False(click.Navigated);
				Assert.Contains("clicked", (await browser.SnapshotAsync(CancellationToken.None)).Text, StringComparison.Ordinal);

				// 旧 ref 只属于产出它的那次快照。
				var stale = await Assert.ThrowsAsync<BrowserException>(() => browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = "e999" },
					CancellationToken.None));
				Assert.Contains("不在当前快照", stale.Message, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task ClickingALinkReportsTheNavigationAndDropsOldRefs()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Link</title></head><body>
			<a href="/next">Next page</a>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var link = RefOf(snapshot, "link \"Next page\"");

				var clicked = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = link },
					CancellationToken.None);
				Assert.True(clicked.Navigated);
				Assert.EndsWith("/next", clicked.Url.OriginalString, StringComparison.Ordinal);
				// 导航后的等待不能靠 load 事件：事件注册在动作之后，快页面早就发完了。
				Assert.True(clicked.ElapsedMs < 5_000, $"导航型点击花了 {clicked.ElapsedMs:0} ms");

				// 旧编号在新页面上没有意义，不该继续解析。
				var stale = await Assert.ThrowsAsync<BrowserException>(() => browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = link },
					CancellationToken.None));
				Assert.Contains("不在当前快照", stale.Message, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task ScrollingAnInnerContainerReportsItsOwnOffset()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Box</title></head><body>
			<div role="region" aria-label="Scroll box" style="height:120px;overflow:auto">
			<div style="height:900px">tall content</div>
			</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var box = RefOf(snapshot, "Scroll box");

				var scrolled = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Scroll, Ref = box, DeltaY = 300 },
					CancellationToken.None);

				// 滚的是内层容器：window.scrollY 恒为 0，回读必须看元素自己的 scrollTop。
				Assert.True(scrolled.ScrollY > 0, $"内层容器没有滚动，回读到 {scrolled.ScrollY}");
			});
	}

	[Fact]
	public async Task RefusesToClickWhenSomethingCoversTheTarget()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Covered</title></head><body>
			<button id="hit" onclick="document.getElementById('out').textContent='clicked'">Press me</button>
			<div style="position:fixed;left:0;top:0;width:100%;height:100%;z-index:5"></div>
			<div id="out">idle</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var button = RefOf(snapshot, "button \"Press me\"");

				var covered = await Assert.ThrowsAsync<BrowserException>(() => browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = button },
					CancellationToken.None));
				Assert.Contains("盖住", covered.Message, StringComparison.Ordinal);

				// 没点下去：页面状态不变。
				var after = await browser.SnapshotAsync(CancellationToken.None);
				Assert.DoesNotContain("clicked", after.Text, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task TypesIntoAnInputAndSubmitsItWithEnter()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Form</title></head><body>
			<form onsubmit="event.preventDefault(); document.getElementById('out').textContent='submitted:' + document.getElementById('q').value">
			<input id="q" aria-label="Query" value="old">
			<button type="submit">Go</button>
			</form>
			<div id="out">idle</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var input = RefOf(snapshot, "textbox \"Query\"");

				// 默认先清空：原来的 value 不是要保留的内容。
				var typed = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Type, Ref = input, Text = "piweft" },
					CancellationToken.None);
				Assert.Equal("piweft", typed.Value);

				var submitted = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.PressKey, Key = "Enter" },
					CancellationToken.None);
				Assert.False(submitted.Navigated);
				Assert.Contains(
					"submitted:piweft",
					(await browser.SnapshotAsync(CancellationToken.None)).Text,
					StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task ScrollsThePageByPixels()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Scroll</title></head><body>
			<div style="height:3000px"></div>
			<div id="pos" style="position:fixed;top:0;left:0">scrollY:0</div>
			<script>
				addEventListener('scroll', () => {
					document.getElementById('pos').textContent = 'scrollY:' + Math.round(window.scrollY);
				});
			</script>
			</body></html>
			""",
			async (browser, page) =>
			{
				await browser.NavigateAsync(page.Url, CancellationToken.None);
				var scrolled = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Scroll, DeltaY = 800 },
					CancellationToken.None);
				Assert.Equal(400, scrolled.X);
				Assert.Equal(300, scrolled.Y);

				// 结果里直接给滚动位置：模型不用再猜滚到哪了。
				Assert.Equal(800, scrolled.ScrollY);

				await Task.Delay(200);
				var snapshot = await browser.SnapshotAsync(CancellationToken.None);
				Assert.Contains("scrollY:800", snapshot.Text, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task TypesIntoAContentEditableDiv()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Editor</title></head><body>
			<div contenteditable="true" aria-label="Editor">old text</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var editor = RefOf(snapshot, "\"Editor\"");

				// 没有 value 也没有 select()：清空走 Range，插入走 insertText。
				var typed = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Type, Ref = editor, Text = "hello" },
					CancellationToken.None);
				Assert.True(typed.Value is null or "");

				var text = (await browser.SnapshotAsync(CancellationToken.None)).Text;
				Assert.Contains("hello", text, StringComparison.Ordinal);
				Assert.DoesNotContain("old text", text, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task ClicksAnElementThatStartsBelowTheViewport()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Far</title></head><body>
			<div style="height:3000px"></div>
			<button onclick="document.getElementById('out').textContent='clicked'">Deep button</button>
			<div id="out">idle</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var button = RefOf(snapshot, "button \"Deep button\"");

				// 元素在 3000px 处：定位时先 scrollIntoViewIfNeeded，再点。
				var clicked = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = button },
					CancellationToken.None);
				Assert.True(clicked.Y >= 0);
				Assert.Contains(
					"clicked",
					(await browser.SnapshotAsync(CancellationToken.None)).Text,
					StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task SelectsADropdownOptionByItsLabel()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Select</title></head><body>
			<select aria-label="Color" onchange="document.getElementById('out').textContent='picked:' + this.value">
			<option value="red">Red</option>
			<option value="blue">Blue</option>
			</select>
			<div id="out">none</div>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var select = RefOf(snapshot, "Color");

				var picked = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.SelectOption, Ref = select, Text = "Blue" },
					CancellationToken.None);
				Assert.Equal("blue", picked.Value);
				Assert.Equal("Blue", picked.Label);
				Assert.Contains(
					"picked:blue",
					(await browser.SnapshotAsync(CancellationToken.None)).Text,
					StringComparison.Ordinal);

				// 没有这一项时把可选项列出来，模型不用再猜。
				var missing = await Assert.ThrowsAsync<BrowserException>(() => browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.SelectOption, Ref = select, Text = "Green" },
					CancellationToken.None));
				Assert.Contains("可选", missing.Message, StringComparison.Ordinal);
			});
	}

	[Fact]
	public async Task WaitsForTextThatAppearsLater()
	{
		await WithBrowserAsync(
			"""
			<!doctype html><html><head><title>Wait</title></head><body>
			<button onclick="setTimeout(() => { document.body.insertAdjacentHTML('beforeend', '<div>ready now</div>'); }, 400)">Load</button>
			</body></html>
			""",
			async (browser, page) =>
			{
				var snapshot = await browser.NavigateAsync(page.Url, CancellationToken.None);
				var button = RefOf(snapshot, "button \"Load\"");
				await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Click, Ref = button },
					CancellationToken.None);

				// 已经存在的条件立刻成立。
				var immediate = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Wait, Text = "Load", TimeoutMs = 2_000 },
					CancellationToken.None);
				Assert.True(immediate.Settled);

				// 400ms 后才插入的节点：轮询会等到它。耗时取决于点击后的静置窗口，这里不断言具体值。
				var waited = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Wait, Text = "ready now", TimeoutMs = 3_000 },
					CancellationToken.None);
				Assert.True(waited.Settled);
				Assert.Contains(
					"ready now",
					(await browser.SnapshotAsync(CancellationToken.None)).Text,
					StringComparison.Ordinal);

				// 等不到时不抛异常，交给工具层决定怎么报（这里给的是结果本身）。
				var missed = await browser.ActAsync(
					new BrowserActionRequest { Kind = BrowserActionKind.Wait, Text = "never appears", TimeoutMs = 300 },
					CancellationToken.None);
				Assert.False(missed.Settled);
			});
	}

	private static async Task WithBrowserAsync(
		string html,
		Func<BrowserSession, LoopbackPage, Task> body)
	{
		var chrome = TestChrome.Find();
		if (chrome is null)
		{
			return;
		}

		var profile = Path.Combine(Path.GetTempPath(), "piweft-browser-act-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			await using var browser = new BrowserSession(new BrowserOptions
			{
				ExecutablePath = chrome,
				UserDataDir = profile,
				ViewportWidth = 800,
				ViewportHeight = 600,
			});
			using var page = new LoopbackPage(html);
			await body(browser, page);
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
					// Chrome 还有收尾中的句柄：临时目录留给系统清理。
				}
			}
		}
	}

	/// <summary>按快照里的一行文字找它的 ref，模拟模型从树里挑元素的过程。</summary>
	private static string RefOf(BrowserSnapshot snapshot, string fragment)
	{
		foreach (var line in snapshot.Text.Split('\n'))
		{
			// 根节点的名字就是页面标题，按名字找元素时它会先撞上。
			if (line.Contains("RootWebArea", StringComparison.Ordinal) ||
				!line.Contains(fragment, StringComparison.Ordinal))
			{
				continue;
			}

			var match = Regex.Match(line, @"\[ref=(e\d+)\]");
			if (match.Success)
			{
				return match.Groups[1].Value;
			}
		}

		throw new Xunit.Sdk.XunitException($"快照里找不到包含「{fragment}」的 ref：\n{snapshot.Text}");
	}
}

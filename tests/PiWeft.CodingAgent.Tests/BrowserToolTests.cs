using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// builtin:browser-user 的接线：开关决定工具在不在，真调一次走完 工具 → 会话 → CDP → 页面。
[Collection("process-environment")]
public sealed class BrowserToolTests : IDisposable
{
	private static readonly ExtensionRules BrowserOn = new([], ["+builtin:browser-user"]);

	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-browser-tool-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;
	private readonly string? _previousChrome;

	public BrowserToolTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		_previousChrome = Environment.GetEnvironmentVariable("PI_BROWSER_CHROME");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		Environment.SetEnvironmentVariable("PI_BROWSER_CHROME", _previousChrome);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Fact]
	public void TheToolFollowsTheBuiltinSwitch()
	{
		using var off = Create(EditorSettings());
		Assert.DoesNotContain(off.Tools, static tool => tool.Name == BrowserTools.ReadName);
		Assert.DoesNotContain(off.Tools, static tool => tool.Name == BrowserTools.ActName);

		using var on = Create(EditorSettings() with { ExtensionRules = BrowserOn });
		var read = Assert.Single(on.Tools, static candidate => candidate.Name == BrowserTools.ReadName);
		Assert.Equal(ToolPlanAccess.Allowed, read.PlanAccess);
		Assert.Equal(ToolExecutionMode.Sequential, read.ExecutionMode);

		// 动作用同一个开关，但计划模式不给：计划只能读页面。
		var act = Assert.Single(on.Tools, static candidate => candidate.Name == BrowserTools.ActName);
		Assert.Equal(ToolPlanAccess.Denied, act.PlanAccess);
		Assert.Equal(ToolExecutionMode.Sequential, act.ExecutionMode);
	}

	[Fact]
	public void ActParametersCoverEveryAction()
	{
		var properties = BrowserTools.ActParameters()["properties"]!.AsObject();
		var actions = properties["action"]!["enum"]!.AsArray()
			.Select(static node => node!.GetValue<string>())
			.ToArray();
		Assert.Equal(
			["click", "hover", "type", "press_key", "scroll", "select_option", "wait"],
			actions);

		// 每个动作至少有一个自己的参数可写，否则模型只能靠猜。
		Assert.Contains("ref", properties.Select(static pair => pair.Key));
		Assert.Contains("text", properties.Select(static pair => pair.Key));
		Assert.Contains("key", properties.Select(static pair => pair.Key));
		Assert.Contains("selector", properties.Select(static pair => pair.Key));
		Assert.Contains("timeoutMs", properties.Select(static pair => pair.Key));
	}

	[Fact]
	public async Task NavigatesALocalPageAndReturnsTheSnapshot()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		using var page = new LoopbackPage(
			"<!doctype html><html><head><title>Fixture</title></head>" +
			"<body><h1>Hello</h1><button>Search</button></body></html>");
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});
		script.EnqueueText("done");

		using var session = Create(
			EditorSettings() with { ExtensionRules = BrowserOn },
			script,
			new BrowserSettings { ExecutablePath = chrome });

		await session.PromptAsync("open the fixture");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("Hello", text, StringComparison.Ordinal);
		Assert.Contains("\"Search\"", text, StringComparison.Ordinal);
		Assert.Contains("[ref=e", text, StringComparison.Ordinal);
		Assert.False(result.IsError);
	}

	[Fact]
	public async Task ReadingTheSamePageAgainThroughTheToolOnlyReturnsTheChanges()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		using var page = new LoopbackPage(
			"<!doctype html><html><head><title>Fixture</title></head>" +
			"<body><h1>Hello</h1><button>Search</button></body></html>");
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});
		script.EnqueueToolCall("c2", BrowserTools.ReadName, new JsonObject { ["action"] = "snapshot" });
		script.EnqueueText("done");

		using var session = Create(
			EditorSettings() with { ExtensionRules = BrowserOn },
			script,
			new BrowserSettings { ExecutablePath = chrome });

		await session.PromptAsync("open the fixture twice");

		var second = Assert.IsType<ToolResultMessage>(
			script.Requests[2].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', second.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("0 changed", text, StringComparison.Ordinal);
		Assert.Contains("unchanged since the last read", text, StringComparison.Ordinal);
		Assert.Contains("still on the page with the same ref", text, StringComparison.Ordinal);
	}

	[Fact]
	public async Task ClosingThroughTheToolLetsItStartAgain()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		using var page = new LoopbackPage(
			"<!doctype html><html><head><title>Close</title></head><body><p>Hello</p></body></html>");
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});
		script.EnqueueToolCall("c2", BrowserTools.ReadName, new JsonObject { ["action"] = "close" });
		// close 之后重新打开：会话被 Dispose 掉的话，这里会收到 ObjectDisposedException。
		script.EnqueueToolCall("c3", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});
		script.EnqueueText("done");

		using var session = Create(
			EditorSettings() with { ExtensionRules = BrowserOn },
			script,
			new BrowserSettings { ExecutablePath = chrome });

		await session.PromptAsync("close and open again");

		var results = script.Requests[^1].OfType<ToolResultMessage>().ToList();
		Assert.Equal(3, results.Count);
		Assert.All(results, static result => Assert.False(
			result.IsError,
			string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text))));
		var reopened = string.Join('\n', results[^1].Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("Hello", reopened, StringComparison.Ordinal);
	}

	[Fact]
	public async Task ClicksAButtonThroughTheTool()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		using var page = new LoopbackPage(
			"<!doctype html><html><head><title>Act</title></head>" +
			"<body><button onclick=\"document.body.textContent='clicked'\">Press</button></body></html>");
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});

		// 第二轮照着上一轮的快照挑 ref，走的正是模型该走的那条路。
		script.Enqueue(model =>
		{
			var navigate = Assert.IsType<ToolResultMessage>(
				script.Requests[^1].Last(static message => message is ToolResultMessage));
			var tree = string.Join('\n', navigate.Content.OfType<TextContent>().Select(static block => block.Text));
			// 行里可能夹着 {invalid=false} 这类状态，ref 在行尾：按行找，不按整行正则。
			var line = tree.Split('\n').FirstOrDefault(candidate => candidate.Contains("button \"Press\"", StringComparison.Ordinal));
			Assert.False(string.IsNullOrEmpty(line), tree);
			var reference = Regex.Match(line!, @"\[ref=(e\d+)\]").Groups[1].Value;
			Assert.False(string.IsNullOrEmpty(reference), tree);
			return ScriptedSessions.ToolCall(model, "c2", BrowserTools.ActName, new JsonObject
			{
				["action"] = "click",
				["ref"] = reference,
			});
		});
		script.EnqueueText("done");

		using var session = Create(
			EditorSettings() with { ExtensionRules = BrowserOn },
			script,
			new BrowserSettings { ExecutablePath = chrome });

		await session.PromptAsync("press the button");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[2].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.False(result.IsError, text);
		Assert.Contains("Clicked e", text, StringComparison.Ordinal);
		Assert.Contains("No navigation", text, StringComparison.Ordinal);
	}

	[Fact]
	public async Task ActToolReportsAStaleRefInsteadOfThrowing()
	{
		var chrome = FindChrome();
		if (chrome is null)
		{
			return;
		}

		using var page = new LoopbackPage(
			"<!doctype html><html><head><title>Stale</title></head><body><button>Press</button></body></html>");
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", BrowserTools.ReadName, new JsonObject
		{
			["action"] = "navigate",
			["url"] = page.Url,
		});
		script.EnqueueToolCall("c2", BrowserTools.ActName, new JsonObject
		{
			["action"] = "click",
			["ref"] = "e999",
		});
		script.EnqueueText("done");

		using var session = Create(
			EditorSettings() with { ExtensionRules = BrowserOn },
			script,
			new BrowserSettings { ExecutablePath = chrome });

		await session.PromptAsync("click the missing element");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[2].Last(static message => message is ToolResultMessage));
		Assert.True(result.IsError);
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("不在当前快照", text, StringComparison.Ordinal);
	}

	private static CodingAgentSettings EditorSettings() => new()
	{
		Images = new ImagesSettings { AutoResize = false },
	};

	private CodingAgentSession Create(
		CodingAgentSettings settings,
		ScriptedStreamFn? script = null,
		BrowserSettings? browser = null)
	{
		script ??= new ScriptedStreamFn();
		return new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = ScriptedSessions.Model(),
			StreamFn = script.Invoke,
			Session = SessionManager.InMemory(_root),
			Skills = [],
			PromptTemplates = [],
			CustomSystemPrompt = "custom",
			LoadExtensions = false,
			DiscoverExtensions = false,
			Settings = settings with { Browser = browser ?? new BrowserSettings() },
		});
	}

	/// PI_BROWSER_CHROME 优先，其次系统浏览器，最后是本机 Playwright/Puppeteer 下载的 Chromium。
	private static string? FindChrome()
	{
		if (Environment.GetEnvironmentVariable("PI_BROWSER_CHROME") is { Length: > 0 } configured && File.Exists(configured))
		{
			return configured;
		}

		if (PiWeft.BrowserUser.ChromeLocator.Find() is { } system)
		{
			return system;
		}

		var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		foreach (var root in new[]
		{
			Path.Combine(home, ".cache", "ms-playwright"),
			Path.Combine(home, ".cache", "puppeteer"),
		})
		{
			if (Directory.Exists(root) &&
				Directory.EnumerateFiles(root, "chrome", SearchOption.AllDirectories).FirstOrDefault() is { } found)
			{
				return found;
			}
		}

		return null;
	}

	/// 只回一个页面的最小 HTTP 服务，给浏览器当夹具。
	private sealed class LoopbackPage : IDisposable
	{
		private readonly TcpListener _listener;
		private readonly CancellationTokenSource _cancellation = new();
		private readonly Task _serve;
		private bool _disposed;

		public LoopbackPage(string html)
		{
			_listener = new TcpListener(IPAddress.Loopback, 0);
			_listener.Start();
			Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
			_serve = Task.Run(() => ServeAsync(html, _cancellation.Token));
		}

		public string Url { get; }

		private async Task ServeAsync(string html, CancellationToken cancellationToken)
		{
			var body = Encoding.UTF8.GetBytes(html);
			var head = Encoding.ASCII.GetBytes(
				"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nCache-Control: no-store\r\n" +
				$"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
			while (!cancellationToken.IsCancellationRequested)
			{
				TcpClient client;
				try
				{
					client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
				{
					return;
				}

				using (client)
				{
					try
					{
						var stream = client.GetStream();
						var buffer = new byte[4096];
						await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
						await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
						await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
						await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
					}
					catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
					{
					}
				}
			}
		}

		public void Dispose()
		{
			if (_disposed)
			{
				return;
			}

			_disposed = true;
			_cancellation.Cancel();
			_listener.Stop();
			try
			{
				_serve.Wait(TimeSpan.FromSeconds(5));
			}
			catch (Exception exception) when (exception is AggregateException or OperationCanceledException)
			{
			}

			_cancellation.Dispose();
		}
	}
}

using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// builtin:computer-user 的接线：开关决定工具在不在，真调一次走完 工具 → 会话 → 桌面后端。
[Collection("process-environment")]
public sealed class ComputerToolTests : IDisposable
{
	private static readonly ExtensionRules ComputerOn = new([], ["+builtin:computer-user"]);

	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-computer-tool-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir;

	public ComputerToolTests()
	{
		Directory.CreateDirectory(_root);
		_previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Fact]
	public void TheToolFollowsTheBuiltinSwitch()
	{
		using var off = Create(EditorSettings());
		Assert.DoesNotContain(off.Tools, static tool => tool.Name == ComputerTools.ReadName);
		Assert.DoesNotContain(off.Tools, static tool => tool.Name == ComputerTools.ActName);

		using var on = Create(EditorSettings() with { ExtensionRules = ComputerOn });
		var read = Assert.Single(on.Tools, static candidate => candidate.Name == ComputerTools.ReadName);
		Assert.Equal(ToolPlanAccess.Allowed, read.PlanAccess);
		Assert.Equal(ToolExecutionMode.Sequential, read.ExecutionMode);

		// 动作用同一个开关，但计划模式不给：计划只能看屏幕。
		var act = Assert.Single(on.Tools, static candidate => candidate.Name == ComputerTools.ActName);
		Assert.Equal(ToolPlanAccess.Denied, act.PlanAccess);
		Assert.Equal(ToolExecutionMode.Sequential, act.ExecutionMode);
	}

	[Fact]
	public void ActParametersCoverEveryAction()
	{
		var properties = ComputerTools.ActParameters()["properties"]!.AsObject();
		var actions = properties["action"]!["enum"]!.AsArray()
			.Select(static node => node!.GetValue<string>())
			.ToArray();
		Assert.Equal(["click", "move", "drag", "type", "key", "scroll", "set_value"], actions);

		// 每个动作至少有一个自己的参数可写，否则模型只能靠猜。
		Assert.Contains("ref", properties.Select(static pair => pair.Key));
		Assert.Contains("x", properties.Select(static pair => pair.Key));
		Assert.Contains("toX", properties.Select(static pair => pair.Key));
		Assert.Contains("text", properties.Select(static pair => pair.Key));
		Assert.Contains("key", properties.Select(static pair => pair.Key));
		Assert.Contains("deltaY", properties.Select(static pair => pair.Key));
		Assert.Contains("value", properties.Select(static pair => pair.Key));
	}

	[Fact]
	public void ReadOnlyKnowsTheScreenshotAction()
	{
		var actions = ComputerTools.Parameters()["properties"]!["action"]!["enum"]!.AsArray()
			.Select(static node => node!.GetValue<string>())
			.ToArray();
		Assert.Equal(["snapshot", "screenshot"], actions);
		// screenshot 带 ref 就放大到那一个元素，用来截单个窗口或一小段文字。
		Assert.Contains("ref", ComputerTools.Parameters()["properties"]!.AsObject().Select(static pair => pair.Key));
	}

	[Fact]
	public async Task SnapshotsTheTreeThroughTheTool()
	{
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", ComputerTools.ReadName, new JsonObject { ["action"] = "snapshot" });
		script.EnqueueText("done");

		using var session = Create(EditorSettings() with { ExtensionRules = ComputerOn }, script);
		await session.PromptAsync("what is on screen");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.False(result.IsError, text);
		// 有无障碍总线时是树，没有时退回截图并明说。
		Assert.True(
			text.Contains("application(s)", StringComparison.Ordinal) ||
			text.Contains("no accessibility bus", StringComparison.Ordinal),
			text);
	}

	[Fact]
	public async Task TakesAScreenshotThroughTheTool()
	{
		if (!HasHeadlessX11())
		{
			return;
		}

		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", ComputerTools.ReadName, new JsonObject { ["action"] = "screenshot" });
		script.EnqueueText("done");

		using var session = Create(EditorSettings() with { ExtensionRules = ComputerOn }, script);
		await session.PromptAsync("look at the screen");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		Assert.False(result.IsError);
		Assert.Contains(result.Content, static block => block is ImageContent);
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.Contains("x11", text, StringComparison.Ordinal);
	}

	[Fact]
	public async Task MovesThePointerThroughTheTool()
	{
		if (!HasHeadlessX11())
		{
			return;
		}

		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", ComputerTools.ActName, new JsonObject
		{
			["action"] = "move",
			["x"] = 120,
			["y"] = 90,
		});
		script.EnqueueText("done");

		using var session = Create(EditorSettings() with { ExtensionRules = ComputerOn }, script);
		await session.PromptAsync("move the pointer");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.False(result.IsError, text);
		Assert.Contains("(120, 90)", text, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("type", null)]
	[InlineData("scroll", null)]
	[InlineData("set_value", null)]
	public async Task RejectsAnActionMissingItsRequiredArgument(string action, string? _)
	{
		var arguments = new JsonObject { ["action"] = action };
		if (action == "set_value")
		{
			arguments["ref"] = "e1";
		}

		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", ComputerTools.ActName, arguments);
		script.EnqueueText("done");

		using var session = Create(EditorSettings() with { ExtensionRules = ComputerOn }, script);
		await session.PromptAsync("do something useful");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.True(result.IsError, text);
		// 报错要说清楚缺哪个参数，别回一句「未知 action」。
		Assert.Contains(action, text, StringComparison.Ordinal);
		Assert.Contains("需要", text, StringComparison.Ordinal);
	}

	[Fact]
	public async Task RejectsSetValueWithoutARef()
	{
		var script = new ScriptedStreamFn();
		script.EnqueueToolCall("c1", ComputerTools.ActName, new JsonObject
		{
			["action"] = "set_value",
			["value"] = 5,
		});
		script.EnqueueText("done");

		using var session = Create(EditorSettings() with { ExtensionRules = ComputerOn }, script);
		await session.PromptAsync("set it");

		var result = Assert.IsType<ToolResultMessage>(
			script.Requests[1].Last(static message => message is ToolResultMessage));
		var text = string.Join('\n', result.Content.OfType<TextContent>().Select(static block => block.Text));
		Assert.True(result.IsError, text);
		Assert.Contains("set_value 需要 ref", text, StringComparison.Ordinal);
	}

	/// 只能在 X11 上跑：Wayland 会话下截图会走 portal、输入会真的动用户的鼠标。
	private static bool HasHeadlessX11() =>
		!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
		string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));

	private static CodingAgentSettings EditorSettings() => new()
	{
		Images = new ImagesSettings { AutoResize = false },
	};

	private CodingAgentSession Create(CodingAgentSettings settings, ScriptedStreamFn? script = null)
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
			Settings = settings,
		});
	}
}

using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 扩展宿主的可执行契约：发现 → 沙箱执行 → 注册 → 回调。
/// 全部用临时目录里的真实扩展文件，因为「宿主能跑」这件事只能靠真的跑一遍来证明。
/// 其中一个用例改 <c>PI_CODING_AGENT_DIR</c>（会话按它发现扩展），所以整个类归到串行集合；
/// 并行跑时别的测试会读到对方设置的 agent 目录。
[Collection("process-environment")]
public sealed class ExtensionHostTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-ext-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string _agentDir;
	private readonly string _cwd;

	public ExtensionHostTests()
	{
		_agentDir = Path.Combine(_root, "agent");
		_cwd = Path.Combine(_root, "project");
		Directory.CreateDirectory(Path.Combine(_agentDir, ExtensionDescriptor.DirectoryName));
		Directory.CreateDirectory(_cwd);
	}

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
			// 临时目录清理失败不影响断言结论。
		}
	}

	private string Write(string name, string source, bool project = false)
	{
		var directory = project
			? Path.Combine(_cwd, SessionPaths.ConfigDirName, ExtensionDescriptor.DirectoryName)
			: Path.Combine(_agentDir, ExtensionDescriptor.DirectoryName);
		Directory.CreateDirectory(directory);
		var path = Path.Combine(directory, name);
		File.WriteAllText(path, source);
		return path;
	}

	private ExtensionState Load(string name, string source, bool project = false)
	{
		using var host = new ExtensionHost();
		Write(name, source, project);
		host.Load(_cwd, trusted: true, _agentDir);
		Assert.Single(host.States);
		return host.States[0];
	}


	[Fact]
	public void FailedExtensionIsReportedThroughDiagnostics()
	{
		var path = Write("broken.js", "throw new Error('boom');");
		using var host = new ExtensionHost();
		var reported = new List<ExtensionDiagnostic>();
		host.Reported += reported.Add;

		host.Load(_cwd, trusted: true, _agentDir);

		var diagnostic = Assert.Single(host.Diagnostics);
		Assert.Equal(path, diagnostic.ExtensionPath);
		Assert.Null(diagnostic.Event);
		Assert.Contains("boom", diagnostic.Message, StringComparison.Ordinal);
		Assert.Single(reported);
	}

	[Fact]
	public void GlobalAndProjectExtensionsAreBothDiscovered()
	{
		Write("global.js", "module.exports = function (pi) { pi.registerCommand('g', 'd', function () {}); };");
		Write("project.js", "module.exports = function (pi) { pi.registerCommand('p', 'd', function () {}); };", project: true);

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.Equal(2, host.States.Count);
		Assert.All(host.States, state => Assert.True(state.Loaded, string.Join(" / ", state.Diagnostics)));
		Assert.Equal(["g", "p"], host.Commands.Select(static command => command.Name).OrderBy(static name => name, StringComparer.Ordinal));
	}

	[Fact]
	public void ProjectExtensionsAreSkippedWhenUntrusted()
	{
		// 扩展能注册工具与命令、能改工具调用；让克隆下来的仓库自带扩展就生效，
		// 等于让仓库在用户机器上执行代码。
		Write("project.js", "module.exports = function (pi) { pi.registerCommand('p', 'd', function () {}); };", project: true);

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: false, _agentDir);

		Assert.Empty(host.States);
	}

	[Fact]
	public void DisabledExtensionStaysDiscoverableButDoesNotLoad()
	{
		var path = Path.GetFullPath(Write("off.js", "module.exports = function (pi) {};"));
		var rules = new ExtensionRules(["-" + path], []);

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, rules: rules);

		// 停用只阻止执行，发现结果仍保留，设置页才能把开关重新打开。
		Assert.Empty(host.States);
		var descriptor = Assert.Single(ExtensionDescriptor.Discover(_cwd, trusted: true, _agentDir, rules: rules));
		Assert.False(descriptor.Enabled);
	}

	[Fact]
	public void DeclarationFilesAreNotTreatedAsExtensions()
	{
		Write("types.d.ts", "export declare const x: number;");
		Write("notes.txt", "not an extension at all");

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.Empty(host.States);
	}


	[Fact]
	public void TypeScriptIsReportedInsteadOfSilentlySkipped()
	{
		var state = Load("thing.ts", "export default function (pi: unknown) {}");

		Assert.False(state.Loaded);
		Assert.Contains(state.Diagnostics, message => message.Contains("TypeScript", StringComparison.Ordinal));
	}

	[Fact]
	public void UnresolvableEsmImportIsReported()
	{
		// ESM 现在走宿主模块加载器；宿主没提供的模块要在诊断里说清，而不是抛解析错。
		var state = Load("esm.js", "import missing from 'a-package-that-does-not-exist';\nexport default function (pi) {}");

		Assert.False(state.Loaded);
		Assert.Contains(state.Diagnostics, message => message.Contains("ESM", StringComparison.Ordinal));
	}

	[Fact]
	public void ExtensionThatExportsNothingIsReported()
	{
		var state = Load("noop.js", "const helper = 1;");

		// 没导出也允许：有的扩展只挂全局副作用。至少不能崩。
		Assert.True(state.Loaded, string.Join(" / ", state.Diagnostics));
	}

	[Fact]
	public void ThrowingExtensionIsIsolatedAndReported()
	{
		var state = Load("boom.js", "module.exports = function (pi) { throw new Error('扩展内部错误'); };");

		Assert.False(state.Loaded);
		Assert.Contains(state.Diagnostics, message => message.Contains("扩展内部错误", StringComparison.Ordinal));
	}

	[Fact]
	public void UnsupportedEventIsReportedAtRegistrationTime()
	{
		using var host = new ExtensionHost();
		Write("listener.js", "module.exports = function (pi) { pi.on('session_started', function () {}); };");
		host.Load(_cwd, trusted: true, _agentDir);

		// 收下却永远不触发是最难查的失效；注册时就说明白。
		Assert.Contains(host.States[0].Diagnostics, message => message.Contains("session_started", StringComparison.Ordinal));
		Assert.Contains("session_started", host.UnsupportedEvents, StringComparer.Ordinal);
	}

	[Fact]
	public void AsyncHandlerResultIsAppliedAfterThePromiseSettles()
	{
		using var host = new ExtensionHost();
		Write("async.js", """
			module.exports = function (pi) {
				pi.on('tool_call', async function (payload) { await Promise.resolve(); return { note: "async" }; });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var payload = host.Dispatch("tool_call", new JsonObject { ["toolName"] = "bash" });

		Assert.Equal("async", payload["note"]!.GetValue<string>());
		Assert.DoesNotContain(host.States[0].Diagnostics, message => message.Contains("Promise", StringComparison.Ordinal));
	}


	private sealed class StatusProbe : IUiHost
	{
		public bool HasUi => true;

		public ConcurrentDictionary<string, string?> Statuses { get; } = new();

		public Task<string?> InputAsync(UiInputRequest request, CancellationToken cancellationToken) =>
			Task.FromResult<string?>(null);

		public void SetStatus(UiStatusRequest request) => Statuses[request.Key] = request.Text;
	}

	[Fact]
	public async Task AfterProviderResponseFiresForEveryHttpResponse()
	{
		var extension = Path.Combine(_root, "response-ext.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.on("after_provider_response", function (event) {
					pi.ui.setStatus("probe", "status=" + event.status + " x=" + event.headers["x-test"]);
				});
			};
			""");

		var probe = new StatusProbe();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _cwd,
			Model = ScriptedSessions.Model(),
			StreamFn = (model, _, options) =>
			{
				options.OnResponse?.Invoke(
					new ProviderResponse
					{
						Status = 429,
						Headers = new Dictionary<string, string> { ["x-test"] = "1" },
					},
					model);
				return ScriptedSessions.Text(model, "ok");
			},
			Session = SessionManager.InMemory(_cwd),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			ExtensionPaths = [extension],
			DiscoverExtensions = false,
			UiHost = probe,
		});

		await session.PromptAsync("hi");

		Assert.Equal("status=429 x=1", probe.Statuses["probe"]);
	}

	[Fact]
	public async Task ProviderStreamEventsReachExtensions()
	{
		var extension = Path.Combine(_root, "stream-ext.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.on("provider_stream_event", function (event) {
					pi.ui.setStatus("probe", event.data.type + ":" + event.provider + "/" + event.model);
				});
			};
			""");

		var probe = new StatusProbe();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _cwd,
			Model = ScriptedSessions.Model(),
			StreamFn = (model, _, options) =>
			{
				options.OnProviderStreamEvent?.Invoke(
					System.Text.Json.Nodes.JsonNode.Parse("""{"type":"content_block_delta"}""")!,
					model);
				return ScriptedSessions.Text(model, "ok");
			},
			Session = SessionManager.InMemory(_cwd),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			ExtensionPaths = [extension],
			DiscoverExtensions = false,
			UiHost = probe,
		});

		await session.PromptAsync("hi");

		Assert.Equal("content_block_delta:test/test-model", probe.Statuses["probe"]);
	}

	[Fact]
	public void BeforeProviderRequestDispatchReplacesThePayload()
	{
		using var host = new ExtensionHost();
		Write("dispatch-ext.js", """
			module.exports = function (pi) {
				pi.on("before_provider_request", function (event) {
					return { ...event.payload, temperature: 0, model: "rewritten" };
				});
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);
		Assert.True(host.ListensTo("before_provider_request"));

		var payload = host.Dispatch("before_provider_request", new JsonObject
		{
			["type"] = "before_provider_request",
			["payload"] = new JsonObject { ["model"] = "original", ["messages"] = new JsonArray() },
		});

		Assert.True(
			(string?)payload["payload"]?["model"] == "rewritten",
			"诊断: " + string.Join(" / ", host.States[0].Diagnostics) + " | out: " + payload.ToJsonString());
	}

	[Fact]
	public async Task BeforeProviderRequestCanReplaceThePayload()
	{
		var extension = Path.Combine(_root, "payload-ext.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.on("before_provider_request", function (event) {
					return { ...event.payload, temperature: 0, model: "rewritten" };
				});
			};
			""");

		System.Text.Json.Nodes.JsonNode? seen = null;
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _cwd,
			Model = ScriptedSessions.Model(),
			StreamFn = (model, _, options) =>
			{
				var payload = System.Text.Json.Nodes.JsonNode.Parse("""{"model":"original","messages":[]}""")!;
				seen = options.OnPayload?.Invoke(payload, model) ?? payload;
				return ScriptedSessions.Text(model, "ok");
			},
			Session = SessionManager.InMemory(_cwd),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			ExtensionPaths = [extension],
			DiscoverExtensions = false,
		});

		Assert.True(session.Extensions!.ListensTo("before_provider_request"),
			"诊断: " + string.Join(" / ", session.Extensions.States[0].Diagnostics) +
			" / unsupported: " + string.Join(" / ", session.Extensions.UnsupportedEvents));
		await session.PromptAsync("hi");

		Assert.NotNull(seen);
		// 扩展返回的 payload 替换整份请求体（pi 的「返回值替换」语义）。
		Assert.True(
			(string?)seen!["model"] == "rewritten",
			"诊断: " + string.Join(" / ", session.Extensions!.States[0].Diagnostics) + " | seen: " + seen.ToJsonString());
		Assert.Equal(0, (int?)seen["temperature"]);
	}

	[Fact]
	public async Task RegisteredToolExecutesItsJavascriptImplementation()
	{
		using var host = new ExtensionHost();
		Write("echo.js", """
			module.exports = function (pi) {
				pi.registerTool({
					name: "echo",
					label: "Echo",
					description: "把输入原样返回",
					parameters: { type: "object", properties: { text: { type: "string" } }, required: ["text"] },
					execute: function (args) { return { text: " echoed:" + args.text }; },
				});
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.True(host.States[0].Loaded, "诊断: " + string.Join(" / ", host.States[0].Diagnostics));
		var tool = Assert.Single(host.Tools);
		Assert.Equal("echo", tool.Name);
		Assert.Equal("把输入原样返回", tool.Description);
		Assert.NotNull(tool.Parameters["properties"]);

		var result = await tool.Execute(new AgentToolInvocation
		{
			ToolCallId = "c1",
			ToolName = "echo",
			Arguments = new System.Text.Json.Nodes.JsonObject { ["text"] = "hi" },
			CancellationToken = CancellationToken.None,
		});

		Assert.False(result.IsError);
		Assert.Equal(" echoed:hi", Assert.IsType<PiWeft.Ai.TextContent>(result.Content[0]).Text);
	}

	[Fact]
	public void ExtensionAppendUsageWritesAUsageEntry()
	{
		var extension = Path.Combine(_root, "usage-ext.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.appendUsage({
					kind: "subagent",
					provider: "anthropic",
					model: "claude-sonnet-5",
					usage: {
						input: 10,
						output: 5,
						cacheRead: 2,
						cacheWrite: 0,
						totalTokens: 17,
						cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0, total: 0.25 },
					},
					note: "explorer",
				});
			};
			""");

		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _cwd,
			Model = ScriptedSessions.Model(),
			StreamFn = new ScriptedStreamFn().Invoke,
			Session = SessionManager.InMemory(_cwd),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			ExtensionPaths = [extension],
			DiscoverExtensions = false,
		});

		var usage = Assert.Single(session.Session.Entries.OfType<UsageEntry>());
		Assert.Equal("subagent", usage.Kind);
		Assert.Equal("anthropic", usage.Provider);
		Assert.Equal("claude-sonnet-5", usage.Model);
		Assert.Equal("explorer", usage.Note);
		Assert.Equal(10, usage.Usage.Input);
		Assert.Equal(5, usage.Usage.Output);
		Assert.Equal(2, usage.Usage.CacheRead);
		Assert.Equal(0.25, usage.Usage.Cost.Total, 6);
	}

	[Fact]
	public void RegisteredToolCanDeclareConstrainedSampling()
	{
		using var host = new ExtensionHost();
		Write("strict.js", """
			module.exports = function (pi) {
				pi.registerTool({
					name: "strict",
					description: "d",
					parameters: { type: "object", properties: { path: { type: "string" } }, required: ["path"] },
					constrainedSampling: { type: "json_schema", strict: "prefer" },
					execute: function () { return "ok"; },
				});
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var tool = Assert.Single(host.Tools);
		Assert.True(PiWeft.Ai.ConstrainedSampling.PrefersStrictJsonSchema(tool.ToDeclaration()));
		Assert.NotNull(tool.ToDeclaration().ConstrainedSampling);
	}

	[Fact]
	public void RegisteredToolCarriesPromptMetadataExposureAndOutputSchema()
	{
		using var host = new ExtensionHost();
		Write("meta.js", """
			module.exports = function (pi) {
				pi.registerTool({
					name: "meta",
					description: "d",
					promptSnippet: "Use meta for things",
					promptGuidelines: ["Always call meta twice."],
					outputSchema: { type: "object", properties: { ok: { type: "boolean" } }, required: ["ok"] },
					exposure: "model-only",
					namespace: { name: "meta-ns", aliases: ["mn"], description: "meta tools", instructions: "read me" },
					executionMode: "sequential",
					parameters: { type: "object", properties: {} },
					execute: function () { return { ok: true }; },
				});
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var tool = Assert.Single(host.Tools);
		Assert.Equal("model-only", tool.Exposure);
		Assert.Equal("meta-ns", tool.Namespace);
		Assert.Equal(["mn"], tool.NamespaceAliases);
		Assert.Equal("read me", tool.NamespaceInstructions);
		Assert.Equal(ToolExecutionMode.Sequential, tool.ExecutionMode);
		Assert.NotNull(tool.OutputSchema);
		Assert.Equal("boolean", tool.OutputSchema!["properties"]!["ok"]!["type"]!.GetValue<string>());

		var registration = Assert.Single(host.ToolRegistrations);
		Assert.Equal("Use meta for things", registration.PromptSnippet);
		Assert.Equal(["Always call meta twice."], registration.PromptGuidelines);
	}

	[Fact]
	public void SessionUsesExtensionPromptMetadataAndKeepsModelOnlyToolsUncallable()
	{
		var cwd = Path.Combine(_root, "meta-project");
		Directory.CreateDirectory(cwd);
		var extension = Path.Combine(_root, "meta-ext.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.registerTool({
					name: "meta",
					description: "d",
					promptSnippet: "Meta snippet",
					promptGuidelines: ["Meta guideline."],
					exposure: "direct",
					execute: function () { return "ok"; },
				});
				pi.registerTool({
					name: "quiet",
					description: "no snippet",
					exposure: "model-only",
					execute: function () { return "ok"; },
				});
			};
			""");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _agentDir);
		try
		{
			using var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = cwd,
				Model = ScriptedSessions.Model(),
				StreamFn = new ScriptedStreamFn().Invoke,
				Session = SessionManager.InMemory(cwd),
				Persist = false,
				Skills = [],
				PromptTemplates = [],
				ExtensionPaths = [extension],
				DiscoverExtensions = false,
			});

			Assert.Contains(session.Tools, tool => tool.Name == "meta");
			Assert.DoesNotContain(session.Tools, tool => tool.Name == "quiet");
			Assert.Contains(session.DeclaredTools, tool => tool.Name == "quiet");

			var system = Assert.IsType<PiWeft.Ai.SystemMessage>(session.ProjectedMessages[0]);
			var tools = system.Sections!["tools"];
			Assert.Contains("meta: Meta snippet", tools);
			Assert.DoesNotContain("quiet", tools);
			Assert.Contains("Meta guideline.", system.Sections["rules"]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", null);
		}
	}

	[Fact]
	public void DeferredExtensionToolAutoEnablesToolSearch()
	{
		var extension = Path.Combine(_root, "deferred.js");
		File.WriteAllText(extension, """
			module.exports = function (pi) {
				pi.registerTool({
					name: "remote_lookup",
					description: "lookup remote",
					exposure: "deferred",
					execute: function () { return "ok"; },
				});
			};
			""");

		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _agentDir);
		try
		{
			using var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = _cwd,
				Model = ScriptedSessions.Model(),
				StreamFn = new ScriptedStreamFn().Invoke,
				Session = SessionManager.InMemory(_cwd),
				Persist = false,
				Skills = [],
				PromptTemplates = [],
				ExtensionPaths = [extension],
				DiscoverExtensions = false,
			});

			// 扩展在构造后期才并表；默认集不再带 tool_search，合并后必须补上。
			Assert.Contains(session.Tools, static tool => tool.Name == "tool_search");
			Assert.Contains(session.DeclaredTools, static tool => tool.Name == "tool_search");

			session.ReloadResources();
			Assert.Contains(session.Tools, static tool => tool.Name == "tool_search");
		}
		finally
		{
			Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", null);
		}
	}

	[Fact]
	public async Task ToolReturningAStringIsAccepted()
	{
		using var host = new ExtensionHost();
		Write("plain.js", """
			module.exports = function (pi) {
				pi.registerTool({ name: "plain", description: "d", execute: function () { return "直接给字符串"; } });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var result = await host.Tools[0].Execute(new AgentToolInvocation
		{
			ToolCallId = "c1",
			ToolName = "plain",
			Arguments = new JsonObject(),
		});

		Assert.Equal("直接给字符串", Assert.IsType<PiWeft.Ai.TextContent>(result.Content[0]).Text);
	}

	[Fact]
	public async Task ToolErrorsReachTheModelAsErrors()
	{
		using var host = new ExtensionHost();
		Write("bad.js", """
			module.exports = function (pi) {
				pi.registerTool({ name: "bad", description: "d", execute: function () { return { isError: true, error: "参数不对" }; } });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var result = await host.Tools[0].Execute(new AgentToolInvocation { ToolCallId = "c", ToolName = "bad", Arguments = new JsonObject() });

		Assert.True(result.IsError);
		Assert.Equal("参数不对", Assert.IsType<PiWeft.Ai.TextContent>(result.Content[0]).Text);
	}

	[Fact]
	public void CommandHandlersRunOnTheExtensionThread()
	{
		using var host = new ExtensionHost();
		Write("cmd.js", """
			module.exports = function (pi) {
				pi.registerCommand("greet", { description: "打招呼", handler: function (argument) { globalThis.seen = "hi " + argument; } });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var command = Assert.Single(host.Commands);
		Assert.Equal("greet", command.Name);
		host.RunCommand("greet", "weft");

		Assert.Equal("hi weft", host.States[0].Engine!.GetValue("seen").AsString());
	}

	[Fact]
	public async Task AsyncCommandEntryRunsTheHandler()
	{
		using var host = new ExtensionHost();
		Write("cmd-async.js", """
			module.exports = function (pi) {
				pi.registerCommand("hello", { description: "异步打招呼", handler: function (argument) { globalThis.asyncSeen = "hi " + argument; } });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.True(await host.TryRunCommandAsync("hello", "async"));
		Assert.Equal("hi async", host.States[0].Engine!.GetValue("asyncSeen").AsString());
		Assert.False(await host.TryRunCommandAsync("missing", "x"));
	}

	[Fact]
	public void EventHandlerCanRewriteThePayloadAndTheHostSeesIt()
	{
		using var host = new ExtensionHost();
		Write("guard.js", """
			module.exports = function (pi) {
				pi.on("tool_call", function (payload) { payload.blocked = payload.toolName === "bash"; });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.True(host.ListensTo("tool_call"));
		Assert.False(host.ListensTo("tool_result"));

		var updated = host.Dispatch("tool_call", new JsonObject { ["toolName"] = "bash" });
		Assert.True((bool)updated["blocked"]!);

		var other = host.Dispatch("tool_call", new JsonObject { ["toolName"] = "read" });
		Assert.False((bool)other["blocked"]!);
	}

	[Fact]
	public void MultipleHandlersOnOneEventAllRunInOrder()
	{
		using var host = new ExtensionHost();
		Write("chain.js", """
			module.exports = function (pi) {
				pi.on("tool_result", function (payload) { payload.text = payload.text + "|一"; });
				pi.on("tool_result", function (payload) { payload.text = payload.text + "|二"; });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var updated = host.Dispatch("tool_result", new JsonObject { ["text"] = "x" });
		Assert.Equal("x|一|二", (string?)updated["text"]);
	}

	[Fact]
	public void OneFailingExtensionDoesNotBreakTheOthers()
	{
		using var host = new ExtensionHost();
		Write("a-first.js", """
			module.exports = function (pi) { pi.on("tool_call", function () { throw new Error("这个扩展坏了"); }); };
			""");
		Write("b-second.js", """
			module.exports = function (pi) { pi.on("tool_call", function (payload) { payload.marked = true; }); };
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.Equal(2, host.States.Count);
		var updated = host.Dispatch("tool_call", new JsonObject { ["toolName"] = "read" });

		// 坏扩展的错误记在它自己身上；事件仍继续派给其余扩展，payload 的改写也保留。
		Assert.True((bool?)updated["marked"] ?? false, "后一个扩展的改写应当仍然生效");
	}

	[Fact]
	public void DisposeStopsWorkersAndLaterDispatchesAreInert()
	{
		var host = new ExtensionHost();
		Write("life.js", "module.exports = function (pi) { pi.on('tool_call', function () {}); };");
		host.Load(_cwd, trusted: true, _agentDir);
		Assert.True(host.ListensTo("tool_call"));

		host.Dispose();

		Assert.False(host.ListensTo("tool_call"));
		var payload = new JsonObject { ["toolName"] = "read" };
		Assert.Same(payload, host.Dispatch("tool_call", payload));
		host.RunCommand("nope", "x"); // 释放后调用不该抛
	}

	[Fact]
	public async Task ReloadResourcesReloadsExtensions()
	{
		// 改完扩展文件还要重启应用才生效，等于没有热更新：/reload 必须重建扩展宿主。
		var agent = Path.Combine(_root, "agent");
		var cwd = Path.Combine(_root, "project");
		Directory.CreateDirectory(Path.Combine(agent, "extensions"));
		Directory.CreateDirectory(cwd);
		var extension = Path.Combine(agent, "extensions", "growing.js");
		File.WriteAllText(extension, "module.exports = function (pi) { pi.registerTool({ name: 'v1', description: 'd', execute: function () { return { text: 'one' }; } }); };");
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", agent);
		try
		{
			using var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = cwd,
				Model = ScriptedSessions.Model(),
				StreamFn = new ScriptedStreamFn().Invoke,
				Session = SessionManager.InMemory(cwd),
				Persist = false,
				Skills = [],
				PromptTemplates = [],
			});

			Assert.Contains(session.Tools, tool => tool.Name == "v1");

			File.WriteAllText(extension, "module.exports = function (pi) { pi.registerTool({ name: 'v2', description: 'd', execute: function () { return { text: 'two' }; } }); };");
			session.ReloadResources();

			Assert.DoesNotContain(session.Tools, tool => tool.Name == "v1");
			Assert.Contains(session.Tools, tool => tool.Name == "v2");
		}
		finally
		{
			Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", null);
		}
	}


	[Fact]
	public void ExplicitExtensionPathLoadsWithoutDiscovery()
	{
		var path = Path.Combine(_root, "explicit.js");
		File.WriteAllText(path, "module.exports = function (pi) { pi.registerCommand('e', 'd', function () {}); };");

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: [path]);

		var state = Assert.Single(host.States);
		Assert.True(state.Loaded, string.Join(" / ", state.Diagnostics));
		Assert.Equal("e", Assert.Single(host.Commands).Name);
	}

	[Fact]
	public void NoDiscoveryStillLoadsExplicitPaths()
	{
		Write("discovered.js", "module.exports = function (pi) { pi.registerCommand('discovered', 'd', function () {}); };");
		var path = Path.Combine(_root, "explicit.js");
		File.WriteAllText(path, "module.exports = function (pi) { pi.registerCommand('explicit', 'd', function () {}); };");

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: [path], includeDiscovered: false);

		Assert.Equal("explicit", Assert.Single(host.Commands).Name);
	}

	[Fact]
	public void DiscoveryAndExplicitPathLoadTheSameFileOnce()
	{
		var path = Write("duplicate.js", "module.exports = function (pi) { pi.registerCommand('d', 'd', function () {}); };");

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: [path]);

		Assert.Single(host.States);
		Assert.Single(host.Commands);
	}

	[Fact]
	public void RelativeExplicitPathFallsBackToTheAgentDirectory()
	{
		var path = Path.Combine(_agentDir, "user-extension.js");
		File.WriteAllText(path, "module.exports = function (pi) { pi.registerCommand('u', 'd', function () {}); };");

		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: ["user-extension.js"], includeDiscovered: false);

		var state = Assert.Single(host.States);
		Assert.True(state.Loaded, string.Join(" / ", state.Diagnostics));
		Assert.Equal("u", Assert.Single(host.Commands).Name);
	}

	[Fact]
	public void BuiltinExtensionPathIsAcceptedAsANoop()
	{
		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: ["builtin:codemode"], includeDiscovered: false);

		var state = Assert.Single(host.States);
		Assert.True(state.Loaded);
		Assert.Equal("内置", state.Descriptor.Origin);
	}

	[Fact]
	public void MissingExplicitPathIsReportedInsteadOfIgnored()
	{
		using var host = new ExtensionHost();
		host.Load(_cwd, trusted: true, _agentDir, explicitPaths: [Path.Combine(_root, "missing.js")], includeDiscovered: false);

		var state = Assert.Single(host.States);
		Assert.False(state.Loaded);
		Assert.Contains("不存在", string.Join(" / ", state.Diagnostics));
	}

	[Fact]
	public async Task ExtensionFlagsReceiveValuesAndUnknownFlagsAreReturned()
	{
		using var host = new ExtensionHost();
		Write("flags.js", """
			module.exports = function (pi) {
				pi.registerFlag("plan", { type: "string", default: "off", description: "plan mode" });
				pi.registerFlag("verbose", { type: "boolean" });
				pi.registerTool({
					name: "flags",
					description: "d",
					execute: function () { return { text: pi.getFlag("plan") + ":" + pi.getFlag("verbose") }; }
				});
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		var unknown = host.ApplyFlagValues(new Dictionary<string, string?>
		{
			["plan"] = "strict",
			["verbose"] = null,
			["nope"] = null,
		});

		Assert.Equal(["nope"], unknown);
		Assert.Equal("strict", host.Flags["plan"].Default is "off" ? "strict" : "unexpected");

		var result = await host.Tools[0].Execute(new AgentToolInvocation
		{
			ToolCallId = "c1",
			ToolName = "flags",
			Arguments = new JsonObject(),
		});

		Assert.Equal("strict:true", Assert.IsType<PiWeft.Ai.TextContent>(result.Content[0]).Text);
	}

	[Fact]
	public void FlagsFromFailedExtensionsDoNotSwallowCommandLineOptions()
	{
		using var host = new ExtensionHost();
		Write("broken-flag.js", """
			module.exports = function (pi) {
				pi.registerFlag("ghost", { type: "boolean" });
				throw new Error("boom");
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		Assert.False(host.States[0].Loaded);
		Assert.Empty(host.Flags);
		Assert.Equal(["ghost"], host.ApplyFlagValues(new Dictionary<string, string?> { ["ghost"] = null }));
	}

	[Fact]
	public void StringExtensionFlagWithoutAValueIsAnError()
	{
		using var host = new ExtensionHost();
		Write("string-flag.js", """
			module.exports = function (pi) {
				pi.registerFlag("plan", { type: "string" });
			};
			""");
		host.Load(_cwd, trusted: true, _agentDir);

		host.ApplyFlagValues(new Dictionary<string, string?> { ["plan"] = null });

		Assert.Contains(host.FlagErrors, message => message.Contains("--plan"));
	}

	[Fact]
	public void SessionLoadsExplicitExtensionPathsAndHonorsNoDiscovery()
	{
		var cwd = Path.Combine(_root, "session-project");
		Directory.CreateDirectory(cwd);
		var explicitPath = Path.Combine(_root, "session-ext.js");
		File.WriteAllText(explicitPath,
			"module.exports = function (pi) { pi.registerTool({ name: 'explicit', description: 'd', execute: function () { return { text: 'x' }; } }); };");
		Write("hidden.js", "module.exports = function (pi) { pi.registerTool({ name: 'hidden', description: 'd', execute: function () { return { text: 'x' }; } }); };");

		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _agentDir);
		try
		{
			using var session = new CodingAgentSession(new CodingAgentSessionOptions
			{
				Cwd = cwd,
				Model = ScriptedSessions.Model(),
				StreamFn = new ScriptedStreamFn().Invoke,
				Session = SessionManager.InMemory(cwd),
				Persist = false,
				Skills = [],
				PromptTemplates = [],
				ExtensionPaths = [explicitPath],
				DiscoverExtensions = false,
			});

			Assert.Contains(session.Tools, tool => tool.Name == "explicit");
			Assert.DoesNotContain(session.Tools, tool => tool.Name == "hidden");
		}
		finally
		{
			Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", null);
		}
	}

	[Fact]
	public void PendingNamespacesAreRegistered()
	{
		var state = Load("pending.js", """
			module.exports = function (pi) {
				pi.registerPendingNamespace({
					name: "mcp__docs",
					aliases: ["docs"],
					description: "Docs server",
					instructions: "Search first.",
				});
			};
			""");

		var pending = Assert.Single(state.Registration.PendingNamespaces);
		Assert.Equal("mcp__docs", pending.Name);
		Assert.Equal(["docs"], pending.Aliases);
		Assert.Equal("Docs server", pending.Description);
		Assert.Equal("Search first.", pending.Instructions);
	}
}

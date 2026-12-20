using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;
using PiWeft.Ai.Providers;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compaction;
using PiWeft.CodingAgent.Extensions;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using PiWeft.CodingAgent.Stats;
using PiWeft.Mcp;
using PiWeft.JavaScript;
using ZLogger;

namespace PiWeft.Cli;

public sealed partial class CliRunner(CliEnvironment environment, TextWriter output, TextWriter error)
{
	private readonly Lock _outputGate = new();
	private readonly List<Task> _backgroundRuns = [];
	private IReadOnlyList<AgentTool> _extraTools = [];

	private IReadOnlyList<AgentTool> _resourceTools = [];

	private bool _environmentWarningsReported;

	/// 启动期警告写 stderr：不拦启动，但用户要知道实际用的是哪个模型。
	/// 环境的模式警告是进程级的，只报一次；会话的模型回退警告跟着每次新会话。
	private void ReportWarnings(CodingAgentSession session)
	{
		if (!_environmentWarningsReported)
		{
			_environmentWarningsReported = true;
			foreach (var warning in environment.Warnings)
			{
				error.WriteLine($"pi: {warning}");
			}
		}

		foreach (var warning in session.Warnings)
		{
			error.WriteLine($"pi: {warning}");
		}
	}

	private McpConnection? _mcp;
	private CodingAgentSession? _session;
	private int _extraToolsVersion;

	private CliArguments? _arguments;
	private string _cwd = string.Empty;
	private CancellationTokenSource? _bashCancellation;

	public async Task<int> RunAsync(CliArguments arguments, string cwd, TextReader input, CancellationToken cancellationToken)
	{
		if (arguments.ShowHelp)
		{
			output.WriteLine(CliArguments.HelpText);
			return 0;
		}

		if (arguments.ShowVersion)
		{
			output.WriteLine(VersionString);
			return 0;
		}

		if (arguments.ListModels)
		{
			foreach (var model in CliEnvironment.ListModels(cwd, arguments.ListModelsSearch, arguments.ProjectTrustOverride))
			{
				output.WriteLine($"{model.Provider}/{model.Id}");
			}

			return 0;
		}

		_arguments = arguments;
		AppLog.For<CliRunner>().ZLogInformation($"CLI run: mode={arguments.Mode.ToString()}");

		// 兼容参数被静默吞掉，用户会以为功能生效了（例如 -e 期望扩展加载）；显式提示一次。
		foreach (var flag in arguments.AcceptedCompatFlags)
		{
			error.WriteLine($"pi: warning: {flag} is accepted for pi/PiDeck compatibility but not implemented in this port (see --help).");
		}

		if (arguments.Mode == CliMode.Rpc && arguments.FileArgs.Count > 0)
		{
			// pi 在 RPC 模式下拒绝 @file：stdin 已被协议占用，无法再读附件。
			error.WriteLine("pi: @file arguments are not supported in RPC mode");
			return 1;
		}

		if (arguments.Export is { Length: > 0 } exportSource)
		{
			try
			{
				return ExportSession(exportSource, arguments, cwd);
			}
			catch (Exception ex)
			{
				AppLog.Failure(AppLog.For<CliRunner>(), "Session export", ex);
				error.WriteLine($"pi: {ex.Message}");
				return 1;
			}
		}

			try
			{
				if (!arguments.NoMcp
					&& !arguments.NoTools
					&& environment.Settings.IsBuiltinExtensionEnabled(ExtensionRules.McpBuiltin))
				{
					// 服务器在后台连接。RPC 是控制面：客户端拿 get_state 就要看到完整工具表，
					// 所以等全部连完；其它模式只为 direct 工具等（pi 的 10 秒上限）。
					await ConnectMcpAsync(cwd, environment.ProjectTrusted, cancellationToken).ConfigureAwait(false);
					if (_mcp is { } mcp)
					{
						if (arguments.Mode == CliMode.Rpc)
						{
							await mcp.WaitForAllAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
						}
						else
						{
							await mcp.WaitForDirectToolsAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
						}

						RefreshExtraTools();
					}
				}

			return arguments.Mode switch
			{
				CliMode.Rpc => await RunRpcAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false),
				CliMode.Json => await RunJsonAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false),
				_ => arguments.Print || arguments.Prompts.Count > 0
					? await RunPrintAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false)
					: await RunInteractiveAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false),
			};
		}
		catch (OperationCanceledException)
		{
			return 130;
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<CliRunner>(), "CLI run", ex);
			error.WriteLine($"pi: {ex.Message}");
			return 1;
		}
		finally
		{
			_session = null;

			if (_mcp is not null)
			{
				await _mcp.DisposeAsync().ConfigureAwait(false);
				_mcp = null;
			}
		}
	}

	private async Task ConnectMcpAsync(string cwd, bool includeProject, CancellationToken cancellationToken)
	{
		// 后台连接：会话立刻可用，服务器连上后把工具补进当前会话与后续会话。
		_mcp = await McpServers.ConnectConfiguredInBackgroundAsync(
			cwd,
			onError: static message => Console.Error.WriteLine($"pi: mcp {message}"),
			includeProject: includeProject).ConfigureAwait(false);

		// 资源工具会指向所有声明了 resources 能力的已连接服务器。
		_resourceTools = McpResourceTools.Create(() => _mcp.ResourceServers);

		// 先挂监听再取快照：反过来的话，两步之间连上的服务器会把工具漏掉。
		// 服务器在运行期间增删工具时，会刷新当前会话与后续会话的工具集。
		_mcp.ToolsChanged += connection =>
		{
			RefreshExtraTools();
			var session = _session;
			if (session is null)
			{
				return;
			}

			try
			{
				session.SetTools(environment.ComposeTools(_arguments!, _extraTools));
				ApplyPendingNamespaces(session);
			}
			catch (Exception ex)
			{
				AppLog.Failure(AppLog.For<CliRunner>(), "MCP tool refresh", ex);
				Console.Error.WriteLine($"pi: mcp tool refresh failed: {ex.Message}");
			}
		};

		RefreshExtraTools();
	}

	private void EnsureCurrentExtraTools(CodingAgentSession session, int extraToolsVersion)
	{
		if (_extraToolsVersion == extraToolsVersion) return;
		try
		{
			session.SetTools(environment.ComposeTools(_arguments!, _extraTools));
			ApplyPendingNamespaces(session);
		}
		catch (Exception ex)
		{
			AppLog.Failure(AppLog.For<CliRunner>(), "MCP tool refresh", ex);
			Console.Error.WriteLine($"pi: mcp tool refresh failed: {ex.Message}");
		}
	}

	private IDisposable TrackSession(CodingAgentSession session, int extraToolsVersion)
	{
		_session = session;
		EnsureCurrentExtraTools(session, extraToolsVersion);
		return new SessionLease(this, session);
	}

	private sealed class SessionLease(CliRunner runner, CodingAgentSession session) : IDisposable
	{
		public void Dispose()
		{
			if (ReferenceEquals(runner._session, session)) runner._session = null;
		}
	}

	private void RefreshExtraTools()
	{
		// 资源工具只在连上的服务器实际提供 resources 后才声明（pi 同义）；
		// 零配置或还没连上时只保留已连服务器的普通 MCP 工具。
		if (_mcp is null)
		{
			_extraTools = [];
			_extraToolsVersion++;
			return;
		}

		_extraTools = _mcp.SnapshotTools(_resourceTools);
		_extraToolsVersion++;
	}

	/// 把仍在连接的 MCP 服务器交给会话：codemode 的 pending 命名空间章节与脚本等待都读这一份。
	private void ApplyPendingNamespaces(CodingAgentSession session) =>
		session.SetPendingCodemodeNamespaces(_mcp is null
			? []
			: [.. _mcp.PendingNamespaces.Select(static entry => new CodeModeNamespace
			{
				Name = entry.Name,
				Aliases = entry.Aliases,
				Description = entry.Description,
				Pending = true,
			})]);

	private JsonObject McpStatus()
	{
		var servers = new List<JsonNode?>(_mcp?.Servers.Count ?? 0);
		foreach (var server in _mcp?.Servers ?? [])
		{
			servers.Add(new JsonObject
			{
				["name"] = server.Name,
				["connected"] = server.Connected,
				["toolCount"] = server.ToolCount,
				["error"] = server.Error,
			});
		}

		var errors = new List<JsonNode?>(_mcp?.Errors.Count ?? 0);
		foreach (var message in _mcp?.Errors ?? [])
		{
			errors.Add(JsonValue.Create(message));
		}

		return new JsonObject
		{
			["connected"] = _mcp is not null,
			["servers"] = new JsonArray([.. servers]),
			["errors"] = new JsonArray([.. errors]),
			["toolCount"] = _extraTools.Count,
		};
	}

	private static JsonObject UsageStatsJson(UsageStatsReport report, int weeks)
	{
		var days = new List<JsonNode?>(report.Days.Count);
		foreach (var day in report.Days)
		{
			days.Add(new JsonObject { ["date"] = day.Date, ["totals"] = TotalsJson(day.Totals) });
		}

		var models = new List<JsonNode?>(report.Models.Count);
		foreach (var model in report.Models)
		{
			models.Add(new JsonObject
			{
				["provider"] = model.Provider,
				["model"] = model.Model,
				["totals"] = TotalsJson(model.Totals),
			});
		}

		var projects = new List<JsonNode?>(report.Projects.Count);
		foreach (var project in report.Projects)
		{
			projects.Add(new JsonObject { ["directory"] = project.Directory, ["totals"] = TotalsJson(project.Totals) });
		}

		var heatmap = new List<JsonNode?>();
		foreach (var cell in UsageStats.Heatmap(report, weeks))
		{
			heatmap.Add(new JsonObject { ["date"] = cell.Date, ["tokens"] = cell.Tokens, ["level"] = cell.Level });
		}

		var dailyModels = new List<JsonNode?>(report.DailyModels.Count);
		foreach (var day in report.DailyModels)
		{
			dailyModels.Add(new JsonObject
			{
				["date"] = day.Date,
				["models"] = new JsonArray([.. day.Models.Select(static model => (JsonNode?)new JsonObject
				{
					["provider"] = model.Provider,
					["model"] = model.Model,
					["totals"] = TotalsJson(model.Totals),
				})]),
			});
		}

		return new JsonObject
		{
			["totals"] = TotalsJson(report.Totals),
			["sessions"] = report.Sessions,
			["turns"] = report.Turns,
			["longestSessionMs"] = report.LongestSessionMs,
			["truncated"] = report.Truncated,
			["days"] = new JsonArray([.. days]),
			["dailyModels"] = new JsonArray([.. dailyModels]),
			["models"] = new JsonArray([.. models]),
			["projects"] = new JsonArray([.. projects]),
			["heatmap"] = new JsonArray([.. heatmap]),
		};
	}

	private static JsonObject TotalsJson(StatsTotals totals) => new()
	{
		["input"] = totals.Input,
		["output"] = totals.Output,
		["cacheRead"] = totals.CacheRead,
		["cacheWrite"] = totals.CacheWrite,
		["tokens"] = totals.Tokens,
		["messages"] = totals.Messages,
		["cost"] = totals.Cost,
		["cacheHitPercent"] = totals.CacheHitPercent,
	};

	internal static string ExportJsonl(CodingAgentSession session, string? outputPath, bool safe = false)
	{
		var path = outputPath is { Length: > 0 }
			? Path.GetFullPath(outputPath)
			: Path.Combine(
				session.Session.SessionDir,
				$"{session.Session.SessionId}.jsonl");

		var directory = Path.GetDirectoryName(path);
		if (directory is { Length: > 0 })
		{
			Directory.CreateDirectory(directory);
		}

		// 安全导出不能回写原会话：没给输出路径时重新选一个名字。
		if (safe &&
			session.Session.SessionFile is { Length: > 0 } sessionFile &&
			string.Equals(Path.GetFullPath(sessionFile), path, StringComparison.Ordinal))
		{
			path = Path.Combine(
				directory ?? ".",
				Path.GetFileNameWithoutExtension(path) + ".safe" + Path.GetExtension(path));
		}

		if (!safe &&
			session.Session.SessionFile is { Length: > 0 } source &&
			File.Exists(source) &&
			!string.Equals(Path.GetFullPath(source), path, StringComparison.Ordinal))
		{
			File.Copy(source, path, overwrite: true);
			return path;
		}

		var scope = safe ? RedactionScope.From(session.Session.Cwd) : null;
		var lines = new List<string>();
		if (session.Session.Header is { } header)
		{
			lines.Add(SessionJson.Serialize(scope is null ? header : SessionRedaction.Header(header, scope)));
		}

		foreach (var entry in session.Session.Entries)
		{
			lines.Add(SessionJson.Serialize(scope is null ? entry : SessionRedaction.Entry(entry, scope)));
		}

		File.WriteAllText(path, string.Join('\n', lines) + "\n");
		return path;
	}

	private int ExportSession(string source, CliArguments arguments, string cwd)
	{
		var sessionPath = CliEnvironment.ResolveSessionPath(source, cwd, arguments.SessionDir)
			?? throw new InvalidOperationException($"Session not found: {source}");

		// 导出是只读操作：不记录初始思考级别，也不把旧版会话回写成新格式，内存里仍按当前格式解释。
		using var session = environment.CreateSession(
			arguments,
			cwd,
			session: SessionManager.Open(sessionPath, arguments.SessionDir, upgradeFile: false),
			recordInitialThinkingLevel: false);

		ReportWarnings(session);

		var requested = arguments.Prompts.Count > 0 ? arguments.Prompts[0] : null;
		var outputPath = requested is not null &&
			requested.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
				? ExportJsonl(session, requested, arguments.Safe)
				: ExportHtml(session, requested, arguments.Safe);
		output.WriteLine($"Exported to: {outputPath}");
		return 0;
	}

	/// OSC 7577 的发送端：只在命令变化时发；退出时清除并给用户打印可抄的命令。
	private sealed class ProgramResumeReporter(string token, TextWriter output)
	{
		private string? _reported;

		public void Report(CodingAgentSession session)
		{
			var argv = ResumeArgv(session);
			var key = argv is null ? string.Empty : string.Join("\u0000", argv);
			if (key == _reported)
			{
				return;
			}

			_reported = key;
			output.Write(argv is null || argv.Length == 0
				? ProgramResume.Clear(token)
				: ProgramResume.Report(token, argv, session.Cwd));
			output.Flush();
		}

		public void Finish(CodingAgentSession session)
		{
			output.Write(ProgramResume.Clear(token));
			output.Flush();
			if (ResumeArgv(session) is { Length: > 0 } argv)
			{
				output.WriteLine($"To resume this session:\n{ProgramResume.FormatCommand(argv)}");
			}
		}

		/// 与 pi 相同：非默认 agent 目录、自定义 session 目录都写回参数；会话目录里按 id 找，
		/// 从别处打开的文件按路径找（id 只在会话目录里搜）。
		private static string[]? ResumeArgv(CodingAgentSession session)
		{
			var file = session.Session.SessionFile;
			if (file is null || !File.Exists(file))
			{
				return null;
			}

			var argv = new List<string> { "pi" };
			if (Environment.GetEnvironmentVariable(SessionPaths.EnvAgentDir) is { Length: > 0 } agentDir)
			{
				argv.Add("--agent-dir");
				argv.Add(agentDir);
			}

			var sessionDir = session.Session.SessionDir;
			if (!string.Equals(
				Path.GetFullPath(sessionDir),
				Path.GetFullPath(SessionPaths.GetDefaultSessionDir(session.Cwd)),
				StringComparison.Ordinal))
			{
				argv.Add("--session-dir");
				argv.Add(sessionDir);
			}

			var inSessionDir = string.Equals(
				Path.GetFullPath(Path.GetDirectoryName(file)!),
				Path.GetFullPath(sessionDir),
				StringComparison.Ordinal);
			argv.Add("--session");
			argv.Add(inSessionDir ? session.Session.SessionId : file);
			return [.. argv];
		}
	}

	public const string RpcContractVersion = "1.3.0";

	/// `--version` 报告的是**兼容的 pi 版本**，不是本端口的契约版本：PiDeck 拿它做功能门槛
	/// （`piVersionAtLeast(version, "0.99.0")`、`MIN_PI_VERSION = "1.0.0"`）与「有新版本」比较。
	/// 报 1.3.0 会让 PiDeck 每轮都提示升级到一个它实际用不上的 npm 包；
	/// 报得比实现高又会让它启用本端口没有的能力。这里取对齐基准 pi `v1.10.0`。
	public const string PiCompatibilityVersion = "1.10.0";

	public static string VersionString => PiCompatibilityVersion;


	/// 扩展 flag 的收口：没有注册者的未知选项、string 类型缺值，都按 pi 的语义报错退出。
	/// 放在会话建好之后，只有加载过扩展才知道哪些 flag 合法。
	private int? RejectUnknownExtensionFlags(CodingAgentSession session)
	{
		var failed = false;
		foreach (var message in session.ExtensionFlagErrors)
		{
			error.WriteLine($"pi: {message}");
			failed = true;
		}

		foreach (var name in session.UnknownExtensionFlags)
		{
			error.WriteLine($"pi: Unknown option --{name}");
			failed = true;
		}

		return failed ? 2 : null;
	}

	private async Task<int> RunPrintAsync(CliArguments arguments, string cwd, TextReader input, CancellationToken cancellationToken)
	{
		var extraToolsVersion = _extraToolsVersion;
		using var session = environment.CreateSession(arguments, cwd, extraTools: _extraTools);
		using var sessionLease = TrackSession(session, extraToolsVersion);
		if (RejectUnknownExtensionFlags(session) is { } flagError)
		{
			return flagError;
		}

		ReportWarnings(session);

		var (prompts, images) = await PreparePromptsAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false);
		for (var index = 0; index < prompts.Count; index++)
		{
			// 图片附件只挂在第一条提示上（与 pi 的 initialImages 一致）。
			var message = session.PrepareInput(prompts[index], index == 0 ? images : null);
			await RunAndPrintAsync(session, message, cancellationToken).ConfigureAwait(false);
		}

		// 与 pi 一致：被输出上限截断时打印部分文本，在 stderr 说明原因，并以 1 退出。
		// 静默以 0 退出，脚本会把半截回答当成完整结果。
		if (LastStopReasonIsTruncated(session))
		{
			error.WriteLine("Response was truncated: the model reached its output token limit.");
			return 1;
		}

		// 提供方错误也以非零退出，不管是带 stopReason 的助手消息还是提前失败。
		return LastStopReasonWasError(session) || session.ErrorMessage is { Length: > 0 } ? 1 : 0;
	}

	/// 把管道 stdin、<c>@file</c> 附件与第一个命令行提示合成初始提示，其余提示保持顺序。
	/// 返回列表至少一项（可能为空字符串），无参数调用也会跑一轮。
	private static async Task<(List<string> Prompts, List<ImageContent> Images)> PreparePromptsAsync(
		CliArguments arguments,
		string cwd,
		TextReader input,
		CancellationToken cancellationToken)
	{
		var fileText = string.Empty;
		var images = new List<ImageContent>();
		if (arguments.FileArgs.Count > 0)
		{
			(fileText, images) = CliInput.ProcessFiles(arguments.FileArgs, cwd);
		}

		// 仅在 stdin 被重定向时读取，否则交互式 TTY 会在这里阻塞。RPC 模式由协议占用 stdin。
		string? stdin = null;
		if (arguments.Mode != CliMode.Rpc && Console.IsInputRedirected)
		{
			stdin = await input.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
			if (stdin.Length == 0)
			{
				stdin = null;
			}
		}

		var prompts = new List<string>(arguments.Prompts.Count + 1);
		var first = new StringBuilder();
		if (stdin is not null)
		{
			first.Append(stdin);
		}

		first.Append(fileText);
		if (arguments.Prompts.Count > 0)
		{
			first.Append(arguments.Prompts[0]);
			for (var index = 1; index < arguments.Prompts.Count; index++)
			{
				prompts.Add(arguments.Prompts[index]);
			}
		}

		if (first.Length > 0 || prompts.Count == 0)
		{
			prompts.Insert(0, first.ToString());
		}

		return (prompts, images);
	}

	private Task RunAndPrintAsync(CodingAgentSession session, Message message, CancellationToken cancellationToken) =>
		RunAndPrintAsync(session, token => session.PromptAsync(message, token), cancellationToken);

	/// 没有新用户消息的运行（目标恢复续跑）：与 Prompt 共用同一份输出收集。
	private async Task RunAndPrintAsync(CodingAgentSession session, Func<CancellationToken, Task> run, CancellationToken cancellationToken)
	{
		var collected = new StringBuilder();
		AssistantMessage? lastAssistant = null;

		using var subscription = session.Subscribe(@event =>
		{
			switch (@event)
			{
				case MessageEndEvent { Message: AssistantMessage assistant }:
					lock (_outputGate)
					{
						lastAssistant = assistant;
						foreach (var block in assistant.Content.OfType<TextContent>())
						{
							collected.Append(block.Text);
						}
					}

					break;
			}

			return ValueTask.CompletedTask;
		});

		try
		{
			await run(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			// 取消（Ctrl+C）时也要把已经生成的部分写出来：用户等了很久的回答不该凭空消失。
			lock (_outputGate)
			{
				var text = collected.ToString();
				if (text.Length > 0)
				{
					output.WriteLine(text);
				}
			}
		}

		if (session.ErrorMessage is { Length: > 0 } errorMessage)
		{
			error.WriteLine($"pi: {errorMessage}");
		}

		// pi 的 transcript 提示：供应商剔掉了思考块、或本轮明显没命中提示词缓存时提醒一句。
		if (session.Settings.Notices.ReasoningDrops &&
			AssistantDiagnostics.DroppedReasoningOf(lastAssistant?.Diagnostics) is { } dropped)
		{
			error.WriteLine($"pi: {dropped.Notice}");
		}

		if (session.Settings.Notices.CacheMisses &&
			CacheMissDetector.Detect(session.Messages, session.Registry) is { IsNoteworthy: true } miss)
		{
			error.WriteLine($"pi: {miss.Notice}");
		}
	}

	private Task RunAndPrintAsync(CodingAgentSession session, string prompt, CancellationToken cancellationToken) =>
		RunAndPrintAsync(session, session.PrepareInput(prompt), cancellationToken);

	private static bool LastStopReasonIsTruncated(CodingAgentSession session) =>
		session.Session.Entries
			.OfType<SessionMessageEntry>()
			.Select(static entry => entry.Message)
			.OfType<AssistantMessage>()
			.LastOrDefault() is { StopReason: StopReason.Length };

	private static bool LastStopReasonWasError(CodingAgentSession session) =>
		session.Session.Entries
			.OfType<SessionMessageEntry>()
			.Select(static entry => entry.Message)
			.OfType<AssistantMessage>()
			.LastOrDefault() is { StopReason: StopReason.Error or StopReason.Aborted };

	private static bool LastStopReasonWasAborted(CodingAgentSession session) =>
		session.Session.Entries
			.OfType<SessionMessageEntry>()
			.Select(static entry => entry.Message)
			.OfType<AssistantMessage>()
			.LastOrDefault() is { StopReason: StopReason.Aborted };


	private async Task<int> RunJsonAsync(CliArguments arguments, string cwd, TextReader input, CancellationToken cancellationToken)
	{
		// JSON 模式也给扩展一个宿主：session_start 里的 notify/status 要能写进事件流。
		// 没有交互通道，对话框按取消返回。
		_uiInteractive = false;
		var extraToolsVersion = _extraToolsVersion;
		using var session = environment.CreateSession(arguments, cwd, extraTools: _extraTools, uiHost: this);
		using var sessionLease = TrackSession(session, extraToolsVersion);
		if (RejectUnknownExtensionFlags(session) is { } flagError)
		{
			return flagError;
		}

		ReportWarnings(session);

		WriteRecord(SessionHeaderRecord(session.Session));

		using var subscription = session.Subscribe(@event =>
		{
			WriteRecord(AgentEventWriter.Write(@event));
			return ValueTask.CompletedTask;
		});

		var (prompts, images) = await PreparePromptsAsync(arguments, cwd, input, cancellationToken).ConfigureAwait(false);
		for (var index = 0; index < prompts.Count; index++)
		{
			await session.PromptAsync(session.PrepareInput(prompts[index], index == 0 ? images : null), cancellationToken)
				.ConfigureAwait(false);
		}

		WriteRecord(AgentEventWriter.AgentSettled(LastStopReasonWasAborted(session)));
		// 与 pi 一致：被输出上限截断时打印部分文本，在 stderr 说明原因，并以 1 退出。
		// 静默以 0 退出，脚本会把半截回答当成完整结果。
		if (LastStopReasonIsTruncated(session))
		{
			error.WriteLine("Response was truncated: the model reached its output token limit.");
			return 1;
		}

		return LastStopReasonWasError(session) || session.ErrorMessage is { Length: > 0 } ? 1 : 0;
	}

	public static string SessionHeaderRecord(SessionManager session)
	{
		var header = session.Header;
		var record = new JsonObject
		{
			["type"] = "session",
			["version"] = SessionFormat.CurrentVersion,
			["id"] = session.SessionId,
			["timestamp"] = header?.Timestamp ?? SessionPaths.ToIso8601(DateTimeOffset.UtcNow),
			["cwd"] = session.Cwd,
		};

		if (header?.ParentSession is { Length: > 0 } parent)
		{
			record["parentSession"] = parent;
		}

		return CliJson.Serialize(record);
	}


	private IDisposable? _sessionEvents;

	/// 补发会话加载期的扩展诊断。客户端在会话建立之后才订阅，加载期发生的失败
	/// 没有听众；只报一次，重复发会让客户端在每次换会话时重刷同样的错误。
	private void ReportPendingExtensionDiagnostics(CodingAgentSession session, bool toStdErr = false)
	{
		foreach (var diagnostic in session.TakeUnreportedExtensionDiagnostics())
		{
			if (toStdErr)
			{
				var suffix = diagnostic.Event is { Length: > 0 } handlerEvent ? $" [{handlerEvent}]" : string.Empty;
				error.WriteLine($"pi: extension error ({diagnostic.ExtensionPath}){suffix}: {diagnostic.Message}");
				continue;
			}

			WriteRecord(AgentEventWriter.Write(new ExtensionErrorEvent
			{
				ExtensionPath = diagnostic.ExtensionPath,
				Event = diagnostic.Event,
				Error = diagnostic.Message,
			}));
		}
	}

	/// 订阅当前会话的代理事件并写成 JSONL。订阅绑定在会话实例上，<c>new_session</c> 换实例后
	/// 要重新订阅，否则客户端只收到 response，收不到 message_* / tool_* 事件。
	private void SubscribeSessionEvents()
	{
		_sessionEvents?.Dispose();
		_sessionEvents = _session?.Subscribe(@event =>
		{
			WriteRecord(AgentEventWriter.Write(@event));
			return ValueTask.CompletedTask;
		});
	}

	/// RPC 模式：在 stdin/stdout 上运行长驻的 JSONL 命令、响应与事件协议。不输出会话头部，
	/// 客户端改调 <c>get_state</c>。
	private async Task<int> RunRpcAsync(CliArguments arguments, string cwd, TextReader input, CancellationToken cancellationToken)
	{
		_arguments = arguments;
		_cwd = cwd;
		// 当前 RPC 会话的事件订阅；换会话实例时必须重建。
		var extraToolsVersion = _extraToolsVersion;
		_session = environment.CreateSession(arguments, cwd, extraTools: _extraTools, uiHost: this);
		EnsureCurrentExtraTools(_session, extraToolsVersion);
		ApplyPendingNamespaces(_session);
		if (RejectUnknownExtensionFlags(_session) is { } flagError)
		{
			return flagError;
		}

		ReportWarnings(_session);

		SubscribeSessionEvents();
		if (_session is { } loadedSession)
		{
			ReportPendingExtensionDiagnostics(loadedSession);
		}

		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				string? line;
				try
				{
					line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					break;
				}

				if (line is null)
				{
					break; // stdin 已关闭
				}

				if (line.Trim().Length == 0)
				{
					continue;
				}

				var shouldExit = await HandleRpcCommandAsync(line, cancellationToken).ConfigureAwait(false);
				if (shouldExit)
				{
					break;
				}
			}

			// 命令在提示被接受时即返回；让已接受的运行跑完，使事件能送达客户端，
			// 并在进程退出前把会话写入磁盘。
			// stdin 关闭后不应再等待客户端回答扩展 UI，否则会挂住退出。
			CancelPendingUiRequests();
			Task[] pending;
			lock (_backgroundRuns)
			{
				pending = [.. _backgroundRuns];
			}

			await Task.WhenAll(pending).ConfigureAwait(false);
			return 0;
		}
		finally
		{
			_bashCancellation?.Dispose();
			_bashCancellation = null;
			_session?.Dispose();
			_session = null;
		}
	}

	private async Task<bool> HandleRpcCommandAsync(string line, CancellationToken cancellationToken)
	{
		var session = _session ?? throw new InvalidOperationException("No active session");

		JsonObject? command;
		try
		{
			command = JsonNode.Parse(line) as JsonObject;
		}
		catch (JsonException ex)
		{
			WriteRecord(Response(null, "unknown", success: false, data: null, errorMessage: $"Invalid JSON: {ex.Message}"));
			return false;
		}

		if (command is null)
		{
			WriteRecord(Response(null, "unknown", success: false, data: null, errorMessage: "Record must be a JSON object"));
			return false;
		}

		// id 按协议是字符串，但客户端发数字时也必须回显（否则响应无法关联）；
		// 数字原样字符串化，保持与请求值一致的可读形式。
		var id = command["id"] switch
		{
			JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
			JsonValue value when value.GetValueKind() == JsonValueKind.Number => value.ToJsonString(),
			_ => null,
		};
		var type = command["type"]?.GetValueKind() == JsonValueKind.String ? command["type"]!.GetValue<string>() : null;

		try
		{
			switch (type)
			{
				case "prompt":
					await HandlePromptAsync(session, id, command, cancellationToken).ConfigureAwait(false);
					break;

				case "steer":
				case "follow_up":
				{
					// 排队输入也要展开技能命令/提示词模板并保留图片内容块。
					var message = session.PrepareInput(TextMessage(command), ImagesOf(command));
					if (type == "steer")
					{
						session.Steer(message);
					}
					else
					{
						session.FollowUp(message);
					}

					WriteRecord(Response(id, type, true, new JsonObject { ["disposition"] = "queued" }, null));
					break;
				}

				case "abort":
					await session.AbortAsync(cancellationToken).ConfigureAwait(false);
					WriteRecord(Response(id, "abort", true, new JsonObject(), null));
					break;

				case "get_state":
					WriteRecord(Response(id, "get_state", true, StateRecord(session), null));
					break;

				case "get_session_stats":
					WriteRecord(Response(id, "get_session_stats", true, SessionStatsRecord(session), null));
					break;

				case "get_entries":
				{
					var since = command["since"]?.GetValue<string>();
					IReadOnlyList<SessionEntry>? entries = session.Session.Entries;

					if (since is { Length: > 0 })
					{
						entries = session.Session.EntriesSince(since);
						if (entries is null)
						{
							WriteRecord(Response(id, "get_entries", false, null, $"Unknown entry id: {since}"));
							break;
						}
					}

					WriteRecord(Response(id, "get_entries", true, EntriesRecord(session.Session, entries!), null));
					break;
				}

				case "get_tree":
					WriteRecord(Response(id, "get_tree", true, TreeRecord(session.Session), null));
					break;

				case "get_last_assistant_text":
					WriteRecord(Response(
						id,
						"get_last_assistant_text",
						true,
						new JsonObject { ["text"] = session.Session.LastAssistantText() },
						null));
					break;

				case "get_fork_messages":
				{
					var messages = new List<JsonNode?>();
					foreach (var message in session.Session.GetUserMessagesForForking())
					{
						messages.Add(new JsonObject
						{
							["entryId"] = message.EntryId,
							["text"] = message.Text,
						});
					}

					WriteRecord(Response(
						id,
						"get_fork_messages",
						true,
						new JsonObject { ["messages"] = new JsonArray([.. messages]) },
						null));
					break;
				}

				case "fork":
				{
					var entryId = command["entryId"]?.GetValue<string>()
						?? throw new InvalidOperationException("entryId is required");
					var position = command["position"]?.GetValue<string>() ?? "before";
					var text = session.ForkAt(entryId, position);

					WriteRecord(Response(id, "fork", true, new JsonObject
					{
						["text"] = text,
						["cancelled"] = false,
					}, null));
					break;
				}

				case "clone":
					session.CloneAsync();
					WriteRecord(Response(id, "clone", true, new JsonObject { ["cancelled"] = false }, null));
					break;

				case "switch_session":
				{
					var path = command["sessionPath"]?.GetValue<string>()
						?? throw new InvalidOperationException("sessionPath is required");

					if (!File.Exists(path))
					{
						WriteRecord(Response(id, "switch_session", false, null, $"Session file not found: {path}"));
						break;
					}

					session.SwitchSession(SessionManager.Open(path, _arguments?.SessionDir));
					WriteRecord(Response(id, "switch_session", true, new JsonObject { ["cancelled"] = false }, null));
					break;
				}

				case "set_session_name":
				{
					var name = command["name"]?.GetValue<string>()
						?? throw new InvalidOperationException("name is required");
					session.SetSessionName(name);
					WriteRecord(Response(id, "set_session_name", true, new JsonObject(), null));
					break;
				}

				case "get_commands":
					WriteRecord(Response(id, "get_commands", true, CommandsRecord(session), null));
					break;

				case "get_resources":
					WriteRecord(Response(id, "get_resources", true, ResourcesRecord(session), null));
					break;

				case "reload_resources":
					session.ReloadResources();
					WriteRecord(Response(id, "reload_resources", true, ResourcesRecord(session), null));
					break;

				case "export_html":
				{
					var safe = command["safe"] is JsonValue flag && flag.TryGetValue<bool>(out var requested) && requested;
					var path = ExportHtml(session, command["outputPath"]?.GetValue<string>(), safe);
					WriteRecord(Response(id, "export_html", true, new JsonObject { ["path"] = path }, null));
					break;
				}

				case "cycle_model":
				{
					var data = CycleModel(session);
					WriteRecord(Response(id, "cycle_model", true, data, null));
					break;
				}

				case "cycle_thinking_level":
				{
					var data = CycleThinkingLevel(session);
					WriteRecord(Response(id, "cycle_thinking_level", true, data, null));
					break;
				}

				case "set_auto_retry":
					_autoRetry = command["enabled"]?.GetValue<bool>() ?? true;
					session.SetAutoRetryEnabled(_autoRetry);
					WriteRecord(Response(id, "set_auto_retry", true, new JsonObject { ["enabled"] = _autoRetry }, null));
					break;

				case "abort_retry":
					session.AbortRetry();
					WriteRecord(Response(id, "abort_retry", true, null, null));
					break;


				case "extension_ui_response":
					// 客户端回答扩展 UI 请求；命中等待中的 ask_question 时唤醒它。
					ResolveUiResponse(command);
					break;

				case "get_messages":
				{
					// 一次性从节点构建数组：JsonArray.Add<T> 需要运行时代码生成。
					// 系统提示词是运行时注入的，不属于会话消息（与 pi 一致）。
					var visible = session.Messages.Where(static message => message is not SystemMessage).ToList();
					var messages = new List<JsonNode?>(visible.Count);
					foreach (var message in visible)
					{
						messages.Add(JsonNode.Parse(SerializeMessage(message)));
					}

					WriteRecord(Response(
						id,
						"get_messages",
						true,
						new JsonObject { ["messages"] = new JsonArray([.. messages]) },
						null));
					break;
				}

				case "set_model":
				{
					var pattern = command["modelId"]?.GetValue<string>() ?? command["model"]?.GetValue<string>();
					var provider = command["provider"]?.GetValue<string>();
					if (pattern is null)
					{
						WriteRecord(Response(id, "set_model", false, null, "modelId is required"));
						break;
					}

					var model = CliEnvironment.FindModel(environment.Registry, pattern, provider);
					if (model is null)
					{
						WriteRecord(Response(id, "set_model", false, null, $"Model not found: {pattern}"));
						break;
					}

					if (!CliEnvironment.SupportsApi(model.Api))
					{
						WriteRecord(Response(id, "set_model", false, null, $"Unsupported api: {model.Api}"));
						break;
					}

					session.SetModel(model);
					WriteRecord(Response(id, "set_model", true, ModelRecord(model), null));
					break;
				}

				case "get_available_models":
				{
					var models = new List<JsonNode?>();
					foreach (var model in environment.ListAvailableModels(_arguments?.ApiKey))
					{
						models.Add(ModelRecordWithThinking(model));
					}

					WriteRecord(Response(
						id,
						"get_available_models",
						true,
						new JsonObject { ["models"] = new JsonArray([.. models]) },
						null));
					break;
				}

				case "set_thinking_level":
				{
					var level = command["level"]?.GetValue<string>()
						?? command["thinkingLevel"]?.GetValue<string>()
						?? throw new InvalidOperationException("level is required");
					session.SetThinkingLevel(level);

					// pi 在这里不返回 data；客户端读的是 `level`，因此两个名字都发。
					WriteRecord(Response(
						id,
						"set_thinking_level",
						true,
						new JsonObject
						{
							["level"] = session.ThinkingLevel,
							["thinkingLevel"] = session.ThinkingLevel,
						},
						null));
					break;
				}

				case "get_available_thinking_levels":
				{
					// 用 JsonValue.Create 保持 AOT 安全；JsonArray.Add<T> 需要运行时代码生成。
					var levels = new List<JsonNode?>();
					foreach (var level in ThinkingLevelResolver.GetSupported(session.Model))
					{
						levels.Add(JsonValue.Create(level));
					}

					WriteRecord(Response(
						id,
						"get_available_thinking_levels",
						true,
						new JsonObject { ["levels"] = new JsonArray([.. levels]) },
						null));
					break;
				}

				case "new_session":
				{
					var parent = command["parentSession"]?.GetValue<string>();
					var manager = SessionManager.Create(
						_cwd,
						_arguments?.SessionDir,
						parentSession: parent);

					// 先给旧会话 shutdown（reason: new），新会话构造时派发 session_start（reason: new +
					// previousSessionFile）：扩展据此分清「换会话」与「退出」。
					var previous = _session;
					var previousFile = previous?.Session.SessionFile;
					previous?.Shutdown("new");
					var extraToolsVersion = _extraToolsVersion;
					_session = environment.CreateSession(
						_arguments!,
						_cwd,
						session: manager,
						extraTools: _extraTools,
						uiHost: this,
						sessionStartReason: "new",
						previousSessionFile: previousFile);
					previous?.Dispose();

					EnsureCurrentExtraTools(_session, extraToolsVersion);
					ApplyPendingNamespaces(_session!);
					ReportWarnings(_session!);

									// 新实例需要新的订阅：旧订阅随旧会话一起失效。
					SubscribeSessionEvents();
					ReportPendingExtensionDiagnostics(_session!);

					WriteRecord(Response(id, "new_session", true, new JsonObject { ["cancelled"] = false }, null));
					break;
				}

				case "clear_queue":
				{
					var (steering, followUp) = session.ClearQueue();
					WriteRecord(Response(id, "clear_queue", true, new JsonObject
					{
						["steering"] = ToTextArray(steering),
						["followUp"] = ToTextArray(followUp),
					}, null));
					break;
				}

				case "set_steering_mode":
				{
					session.SteeringMode = ParseQueueMode(command["mode"]?.GetValue<string>());
					WriteRecord(Response(id, "set_steering_mode", true, new JsonObject
					{
						["mode"] = session.SteeringMode == AgentQueueMode.All ? "all" : "one-at-a-time",
					}, null));
					break;
				}

				case "set_follow_up_mode":
				{
					session.FollowUpMode = ParseQueueMode(command["mode"]?.GetValue<string>());
					WriteRecord(Response(id, "set_follow_up_mode", true, new JsonObject
					{
						["mode"] = session.FollowUpMode == AgentQueueMode.All ? "all" : "one-at-a-time",
					}, null));
					break;
				}

				case "set_auto_compaction":
				{
					session.AutoCompactionEnabled = command["enabled"]?.GetValue<bool>() ?? true;
					WriteRecord(Response(id, "set_auto_compaction", true, new JsonObject
					{
						["enabled"] = session.AutoCompactionEnabled,
					}, null));
					break;
				}

				case "set_plan_mode":
				{
					session.SetPlanMode(command["enabled"]?.GetValue<bool>() ?? true);
					WriteRecord(Response(id, "set_plan_mode", true, new JsonObject
					{
						["enabled"] = session.PlanModeEnabled,
					}, null));
					break;
				}

				case "fetch_remote_models":
				{
					var pattern = command["modelId"]?.GetValue<string>() ?? command["model"]?.GetValue<string>();
					var provider = command["provider"]?.GetValue<string>();
					var model = pattern is null
						? session.Model
						: CliEnvironment.FindModel(environment.Registry, pattern, provider);

					if (model is null)
					{
						WriteRecord(Response(id, "fetch_remote_models", false, null, $"Model not found: {pattern}"));
						break;
					}

					var api = command["api"]?.GetValue<string>() ?? model.Api;
					var baseUrl = ProviderEnvironment.ExpandBaseUrl(
						model.Provider, command["baseUrl"]?.GetValue<string>() ?? model.BaseUrl);
					// 会话在请求时才解析 auth.json / OAuth；拉取也要用同一条凭据链，否则登录过也会 401。
					var apiKey = _arguments?.ApiKey ?? environment.ProviderApiKeys.GetValueOrDefault(model.Provider);
					if (string.IsNullOrEmpty(apiKey))
					{
						apiKey = await ProviderEnvironment
							.ResolveApiKeyAsync(model.Provider, new StreamOptions(), cancellationToken)
							.ConfigureAwait(false);
					}

					var catalog = await RemoteModelCatalog
						.FetchAsync(api, baseUrl, apiKey, headers: model.Headers, cancellationToken: cancellationToken,
							authHeader: model.AuthHeader)
						.ConfigureAwait(false);

					var models = new List<JsonNode?>(catalog.Models.Count);
					foreach (var entry in catalog.Models)
					{
						models.Add(JsonValue.Create(entry.Id));
					}

					WriteRecord(Response(id, "fetch_remote_models", true, new JsonObject
					{
						["ok"] = catalog.Ok,
						["models"] = new JsonArray([.. models]),
						["error"] = catalog.Error,
					}, null));
					break;
				}

				case "get_usage_stats":
				{
					// 跨会话统计：有界扫描会话 JSONL，按需触发，不做轮询。
					var weeks = command["weeks"]?.GetValue<int>() ?? 26;
					var since = command["since"]?.GetValue<string>();
					var project = command["project"]?.GetValue<string>();
					var options = new UsageStatsOptions
					{
						Project = string.IsNullOrEmpty(project) ? null : project,
						Since = DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var cutoff) ? cutoff : null,
						Rates = (provider, model) => environment.Registry.Get(provider, model)?.Cost,
					};
					var root = string.IsNullOrEmpty(_arguments?.SessionDir) ? UsageStats.DefaultRoot() : _arguments!.SessionDir!;
					var report = await Task.Run(() => UsageStats.Scan(root, options, cancellationToken), cancellationToken).ConfigureAwait(false);

					WriteRecord(Response(id, "get_usage_stats", true, UsageStatsJson(report, weeks), null));
					break;
				}

				case "list_mcp":
				{
					WriteRecord(Response(id, "list_mcp", true, McpStatus(), null));
					break;
				}

				case "reconnect_mcp":
				{
					// 保持会话不变，只重建 MCP 连接并热替换工具集。
					var previous = _mcp;
					_mcp = null;
					if (previous is not null)
					{
						await previous.DisposeAsync().ConfigureAwait(false);
					}

					if (!_arguments!.NoMcp
						&& !_arguments.NoTools
						&& environment.Settings.IsBuiltinExtensionEnabled(ExtensionRules.McpBuiltin))
					{
						await ConnectMcpAsync(_cwd, environment.ProjectTrusted, cancellationToken).ConfigureAwait(false);
					}
					else
					{
						// 关掉内置 mcp 后重建工具集，旧连接的工具不能留在会话里。
						RefreshExtraTools();
					}

					session.SetTools(environment.ComposeTools(_arguments!, _extraTools));
					WriteRecord(Response(id, "reconnect_mcp", true, McpStatus(), null));
					break;
				}

				case "test_model":
				{
					var pattern = command["modelId"]?.GetValue<string>() ?? command["model"]?.GetValue<string>();
					var provider = command["provider"]?.GetValue<string>();
					var model = pattern is null
						? session.Model
						: CliEnvironment.FindModel(environment.Registry, pattern, provider);

					if (model is null)
					{
						WriteRecord(Response(id, "test_model", false, null, $"Model not found: {pattern}"));
						break;
					}

					if (!CliEnvironment.SupportsApi(model.Api))
					{
						WriteRecord(Response(id, "test_model", false, null, $"Unsupported api: {model.Api}"));
						break;
					}

					var apiKey = _arguments?.ApiKey ?? environment.ProviderApiKeys.GetValueOrDefault(model.Provider);
					var result = await ProviderProbe
						.TestAsync(environment.ProbeStreamFn, model, new StreamOptions { ApiKey = apiKey }, cancellationToken)
						.ConfigureAwait(false);

					WriteRecord(Response(id, "test_model", true, new JsonObject
					{
						["ok"] = result.Ok,
						["latencyMs"] = result.LatencyMs,
						["error"] = result.Error,
						["usage"] = result.Usage is null ? null : AgentEventWriter.UsageRecord(result.Usage),
					}, null));
					break;
				}

				case "bash":
					// bash 可能跑很久：主循环不能被它占住，否则 abort_bash、abort 与 steer 都读不到。
					StartRpcBash(session, id, command, cancellationToken);
					break;

				case "abort_bash":
					_bashCancellation?.Cancel();
					WriteRecord(Response(id, "abort_bash", true, new JsonObject(), null));
					break;

				case "compact":
				{
					var instructions = command["customInstructions"]?.GetValue<string>()
						?? command["instructions"]?.GetValue<string>();
					var result = await session.CompactAsync(instructions, cancellationToken).ConfigureAwait(false);

					if (result is null)
					{
						// 没有值得压缩的内容时，pi 返回成功但不带 data。
						WriteRecord(Response(id, "compact", true, null, null));
						break;
					}

					// pi 返回 CompactionResult，客户端据此渲染检查点。
					WriteRecord(Response(
						id,
						"compact",
						true,
						new JsonObject
						{
							["summary"] = result.Summary,
							["firstKeptEntryId"] = result.FirstKeptEntryId,
							["tokensBefore"] = result.TokensBefore,
							["estimatedTokensAfter"] = session.ContextTokens().Tokens,
							["usage"] = AgentEventWriter.UsageRecord(result.Usage),
							["details"] = result.Details?.DeepClone(),
						},
						null));
					break;
				}

				case "exit":
					WriteRecord(Response(id, "exit", true, new JsonObject(), null));
					return true;

				default:
					WriteRecord(Response(id, type ?? "unknown", false, null, $"Unsupported command: {type}"));
					break;
			}
		}
		catch (Exception ex)
		{
			WriteRecord(Response(id, type ?? "unknown", success: false, data: null, errorMessage: ex.Message));
		}

		return false;
	}

	private static AgentQueueMode ParseQueueMode(string? mode) =>
		mode == "all" ? AgentQueueMode.All : AgentQueueMode.OneAtATime;

	private static JsonArray ToTextArray(IReadOnlyList<Message> messages)
	{
		var array = new List<JsonNode?>();
		foreach (var message in messages)
		{
			array.Add(JsonValue.Create(MessageText(message)));
		}

		return new JsonArray([.. array]);
	}

	private static string MessageText(Message message) => message switch
	{
		UserMessage user => user.Content.Text ?? string.Empty,
		AssistantMessage assistant => string.Concat(assistant.Content.OfType<TextContent>().Select(static block => block.Text)),
		CustomMessage custom => custom.Content.Text ?? string.Empty,
		_ => string.Empty,
	};

	private void StartRpcBash(
		CodingAgentSession session,
		string? id,
		JsonObject command,
		CancellationToken cancellationToken)
	{
		var shellCommand = command["command"]?.GetValueKind() == JsonValueKind.String
			? command["command"]!.GetValue<string>()
			: throw new InvalidOperationException("command is required");
		var excludeFromContext = command["excludeFromContext"]?.GetValue<bool>() ?? false;

		// 同步登记取消令牌：紧随其后的 abort_bash 不必等后台任务真正排到线程池才生效。
		var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		_bashCancellation = cancellation;
		var run = Task.Run(
			async () =>
			{
				try
				{
					await RunRpcBashAsync(session, id, shellCommand, excludeFromContext, cancellation.Token)
						.ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					WriteRecord(Response(id, "bash", false, null, ex.Message));
				}
				finally
				{
					if (ReferenceEquals(_bashCancellation, cancellation))
					{
						_bashCancellation = null;
					}
					cancellation.Dispose();
				}
			},
			CancellationToken.None);
		TrackBackgroundRun(run);
	}

	private async Task RunRpcBashAsync(
		CodingAgentSession session,
		string? id,
		string shellCommand,
		bool excludeFromContext,
		CancellationToken cancellationToken)
	{
		void OnOutput(string delta)
		{
			// 与 pi 的 bash_execution_update 对齐：delta 是清洗后的文本块，不是按行拆分。
			// 回调在 ShellRunner 的锁内串行触发；WriteRecord 自己也会加锁。
			var update = new JsonObject
			{
				["type"] = "bash_execution_update",
				["delta"] = delta,
			};
			if (!string.IsNullOrEmpty(id))
			{
				update["id"] = id;
			}

			WriteRecord(CliJson.Serialize(update));
		}

		var result = await session
			.RunBashAsync(shellCommand, excludeFromContext, OnOutput, cancellationToken)
			.ConfigureAwait(false);

		var data = new JsonObject
		{
			["output"] = result.Output,
			["cancelled"] = result.Cancelled,
			["truncated"] = result.Truncated,
		};
		if (result.ExitCode is { } exitCode)
		{
			data["exitCode"] = exitCode;
		}

		if (result.FullOutputPath is { Length: > 0 } path)
		{
			data["fullOutputPath"] = path;
		}

		WriteRecord(Response(id, "bash", true, data, null));
	}

	private async Task HandlePromptAsync(
		CodingAgentSession session,
		string? id,
		JsonObject command,
		CancellationToken cancellationToken)
	{
		var text = command["message"]?.GetValueKind() == JsonValueKind.String
			? command["message"]!.GetValue<string>()
			: throw new InvalidOperationException("message is required");

		// 系统/扩展命令先于 streaming 判定：pi 的 prompt 也是先执行扩展命令、再处理队列。
		// PiDeck 0.12 的目标条、计划开关与重载菜单都走这条路，命中后不能写成用户消息。
		if (session.TryExecuteSystemCommand(text, cancellationToken, out _))
		{
			WriteRecord(Response(id, "prompt", true, new JsonObject { ["disposition"] = "handled" }, null));
			return;
		}

		if (session.IsStreaming)
		{
			var behavior = command["streamingBehavior"]?.GetValue<string>();
			var queued = session.PrepareInput(text, ImagesOf(command));

			switch (behavior)
			{
				case "steer":
					session.Steer(queued);
					break;
				case "followUp":
					session.FollowUp(queued);
					break;
				default:
					WriteRecord(Response(
						id,
						"prompt",
						false,
						null,
						"Agent is already streaming; pass streamingBehavior \"steer\" or \"followUp\"."));
					return;
			}

			WriteRecord(Response(id, "prompt", true, new JsonObject { ["disposition"] = "queued" }, null));
			return;
		}

		// 空闲路径同样保留图片内容块，并把展开交给会话（技能命令 + 提示词模板）。
		var started = session.PrepareInput(text, ImagesOf(command));
		WriteRecord(Response(id, "prompt", true, new JsonObject { ["disposition"] = "started" }, null));

		// 响应只表示“已接受”；运行期间事件会继续在 stdout 上流式输出。
		var run = Task.Run(
			async () =>
			{
				try
				{
					await session.PromptAsync(started, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex)
				{
					error.WriteLine($"pi: prompt failed: {ex.Message}");
				}
				finally
				{
					// pi 的客户端（含 PiDeck）以 agent_settled 判定「本次运行不会再自动继续」，
					// 只等 agent_end 会在自动重试/压缩后提前收尾。
					WriteRecord(AgentEventWriter.AgentSettled(LastStopReasonWasAborted(session)));
				}
			},
			CancellationToken.None);

		TrackBackgroundRun(run);
	}

	private void TrackBackgroundRun(Task run)
	{
		lock (_backgroundRuns)
		{
			_backgroundRuns.Add(run);
		}

		// 完成即摘掉：RPC 进程长驻，逐条都留着会把每次输入的图片与消息钉在内存里。
		_ = run.ContinueWith(
			completed => { lock (_backgroundRuns) _backgroundRuns.Remove(completed); },
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);
	}

	private static string TextMessage(JsonObject command) =>
		command["message"]?.GetValueKind() == JsonValueKind.String
			? command["message"]!.GetValue<string>()
			: throw new InvalidOperationException("message is required");

	private static List<ImageContent> ImagesOf(JsonObject command)
	{
		if (command["images"] is not JsonArray images || images.Count == 0)
		{
			return [];
		}

		var result = new List<ImageContent>(images.Count);
		foreach (var image in images)
		{
			if (image is not JsonObject obj)
			{
				continue;
			}

			result.Add(new ImageContent
			{
				Data = obj["data"]?.GetValue<string>() ?? string.Empty,
				MimeType = obj["mimeType"]?.GetValue<string>() ?? "image/png",
			});
		}

		return result;
	}

	private static JsonObject ModelRecord(Model model) => new()
	{
		["id"] = model.Id,
		["name"] = model.Name.Length > 0 ? model.Name : model.Id,
		["api"] = model.Api,
		["provider"] = model.Provider,
		["baseUrl"] = model.BaseUrl,
		["reasoning"] = model.Reasoning,
		["input"] = new JsonArray([.. model.Input.Select(static value => (JsonNode?)JsonValue.Create(value))]),
		["type"] = model.Type switch
		{
			ModelType.Image => "image",
			ModelType.Classifier => "classifier",
			_ => "chat",
		},
		["contextWindow"] = model.ContextWindow,
		["maxTokens"] = model.MaxTokens,
		["cost"] = new JsonObject
		{
			["input"] = model.Cost?.Input ?? 0,
			["output"] = model.Cost?.Output ?? 0,
			["cacheRead"] = model.Cost?.CacheRead ?? 0,
			["cacheWrite"] = model.Cost?.CacheWrite ?? 0,
		},
	};

	private static JsonObject ModelRecordWithThinking(Model model)
	{
		var record = ModelRecord(model);
		if (model.Compat is { Count: > 0 } compat)
		{
			record["compat"] = compat.DeepClone();
		}

		if (model.InputLimits is { Count: > 0 } limits)
		{
			record["inputLimits"] = limits.DeepClone();
		}

		if (model.PromptCache is { Count: > 0 } cache)
		{
			var lifetimes = new JsonObject();
			foreach (var (tier, seconds) in cache)
			{
				lifetimes[tier] = seconds;
			}

			record["promptCache"] = lifetimes;
		}

		if (model.SamplingParams is { Count: > 0 } sampling)
		{
			record["samplingParams"] = sampling.DeepClone();
		}

		if (model.ThinkingLevelMap is { Count: > 0 } map)
		{
			// 值为 null 表示模型不支持该级别，pi 也会显式发出。
			var levels = new JsonObject();
			foreach (var (level, value) in map)
			{
				levels[level] = value is null ? null : JsonValue.Create(value);
			}

			record["thinkingLevelMap"] = levels;
		}

		return record;
	}

	private static string Response(string? id, string commandType, bool success, JsonObject? data, string? errorMessage)
	{
		var record = new JsonObject
		{
			["type"] = "response",
			["command"] = commandType,
			["success"] = success,
		};

		if (id is not null)
		{
			record["id"] = id;
		}

		if (success && data is not null)
		{
			record["data"] = data;
		}

		if (!success)
		{
			record["error"] = errorMessage ?? "Command failed";
		}

		return CliJson.Serialize(record);
	}


	private async Task<int> RunInteractiveAsync(CliArguments arguments, string cwd, TextReader input, CancellationToken cancellationToken)
	{
		// 终端给了 OSC 7577 的 token 才报告：没 token 就没人校验，不发序列。
		var resumeReporter = ProgramResume.TakeToken() is { } resumeToken
			? new ProgramResumeReporter(resumeToken, output)
			: null;

		var extraToolsVersion = _extraToolsVersion;
		using var session = environment.CreateSession(
			arguments,
			cwd,
			extraTools: _extraTools,
			uiHost: new ConsoleUiHost(input, error));
		using var sessionLease = TrackSession(session, extraToolsVersion);
		if (RejectUnknownExtensionFlags(session) is { } flagError)
		{
			return flagError;
		}

		ReportWarnings(session);

		error.WriteLine($"pi (PiWeft) — model {session.Model.Provider}/{session.Model.Id}. Type /exit to quit.");
		resumeReporter?.Report(session);

		// 交互模式不读管道 stdin（会把 TTY 阻塞），但 <c>@file</c> 附件仍作为第一条提示发出。
		if (arguments.FileArgs.Count > 0)
		{
			var (fileText, images) = CliInput.ProcessFiles(arguments.FileArgs, cwd);
			await RunAndPrintAsync(session, session.PrepareInput(fileText, images), cancellationToken).ConfigureAwait(false);
		}

		while (!cancellationToken.IsCancellationRequested)
		{
			// 会话文件在第一条消息写入后才出现，切换会话后命令也会变：每轮看一眼，只在变化时发。
			resumeReporter?.Report(session);

			error.Write("> ");
			error.Flush();

			var line = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
			if (line is null)
			{
				break;
			}

			var trimmed = line.Trim();
			if (trimmed.Length == 0)
			{
				continue;
			}

			if (trimmed is "/exit" or "/quit")
			{
				break;
			}

			if (trimmed == "/model")
			{
				error.WriteLine($"{session.Model.Provider}/{session.Model.Id} (thinking {session.ThinkingLevel})");
				continue;
			}

			if (trimmed == "/compact")
			{
				var result = await session.CompactAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
				error.WriteLine(result is null ? "Nothing to compact." : $"Compacted {result.TokensBefore} tokens.");
				continue;
			}

			if (trimmed == "/plan" || trimmed.StartsWith("/plan ", StringComparison.Ordinal))
			{
				// 与会话命令同一条实现：/plan on/off 显式切换，进入计划模式前暂停目标。
				if (session.TryExecuteSystemCommand(trimmed, cancellationToken, out var planMessage))
				{
					error.WriteLine(planMessage ?? string.Empty);
				}

				continue;
			}

			if (trimmed == "/team" || trimmed.StartsWith("/team ", StringComparison.Ordinal))
			{
				// 与 PiDeck/桌面同一条实现：解析、运行中拦截与文案都在会话的系统命令里。
				if (session.TryExecuteSystemCommand(trimmed, cancellationToken, out var teamMessage))
				{
					error.WriteLine(teamMessage ?? string.Empty);
				}

				continue;
			}

			if (trimmed == "/goal" || trimmed.StartsWith("/goal ", StringComparison.Ordinal))
			{
				// 与 PiDeck 的 /goal 同义：/goal resume 要等整轮输出，单独走流式执行；
				// 其余子命令复用会话命令，保证计划/目标互斥与状态文案只有一份。
				var argument = trimmed.Length > "/goal".Length ? trimmed["/goal".Length..].Trim() : string.Empty;
				var normalized = argument.ToLowerInvariant();
				if (normalized is "resume" or "on" or "enable")
				{
					if (session.Goal.Objective.Length == 0)
					{
						error.WriteLine("没有可恢复的目标，请先输入目标。");
					}
					else
					{
						error.WriteLine($"目标已恢复：{session.Goal.Objective}");
						// 恢复必须真的跑一轮：只把 phase 标回 active，空闲的代理不会动。
						await RunAndPrintAsync(session, token => session.ResumeGoalAsync(token), cancellationToken).ConfigureAwait(false);
					}

					continue;
				}

				if (session.TryExecuteSystemCommand(trimmed, cancellationToken, out var goalMessage, out var kickGoal))
				{
					error.WriteLine(goalMessage ?? string.Empty);
					if (kickGoal)
					{
						await RunAndPrintAsync(session, token => session.ResumeGoalAsync(token), cancellationToken).ConfigureAwait(false);
					}
				}

				continue;
			}

			if (trimmed == "/reload")
			{
				// 与 pi 的 /reload 对应：重新发现技能、提示词模板与主题，不重建会话。
				session.ReloadResources();
				error.WriteLine(
					$"已重载 {session.Resources.Skills.Count} 个技能、{session.Resources.Templates.Count} 个提示词模板、{session.Resources.Themes.Count} 个主题。");
				continue;
			}

			if (trimmed == "/copy")
			{
				// 与 pi 的 /copy 对应：把最近一条助手回复放进系统剪贴板。
				var lastText = session.Session.LastAssistantText();
				if (string.IsNullOrEmpty(lastText))
				{
					error.WriteLine("还没有可复制的助手回复。");
				}
				else
				{
					error.WriteLine(CliClipboard.TryCopy(lastText)
						? $"已复制 {lastText.Length} 个字符到剪贴板。"
						: "复制失败：未找到可用的剪贴板工具（wl-copy/xclip/pbcopy/clip）。");
				}

				continue;
			}

			if (trimmed.StartsWith("/import", StringComparison.Ordinal))
			{
				// 与 pi 的 /import 对应：把另一个会话的当前分支消息追加进本会话。
				var source = trimmed["/import".Length..].Trim().Trim('"');
				if (source.Length == 0)
				{
					error.WriteLine("用法：/import <会话文件路径>");
					continue;
				}

				var resolved = PiWeft.CodingAgent.Session.UserPath.Resolve(source);
				if (!File.Exists(resolved))
				{
					error.WriteLine($"pi: 找不到会话文件 {resolved}");
					continue;
				}

				try
				{
					var imported = ImportSession(resolved);
					session.SwitchSession(imported);
					error.WriteLine($"Session imported from: {resolved}");
				}
				catch (Exception exception) when (exception is InvalidOperationException or IOException
					or UnauthorizedAccessException or System.Text.Json.JsonException)
				{
					error.WriteLine($"pi: 导入失败：{exception.Message}");
				}

				continue;
			}

			if (trimmed == "/bug" || trimmed.StartsWith("/bug ", StringComparison.Ordinal))
			{
				var description = trimmed.Length > 5 ? trimmed[5..].Trim() : null;
				try
				{
					var report = BugReport.Create(session, description);
					error.WriteLine($"Bug report written to: {report}");
					error.WriteLine("包含会话记录；分享前请自行检查敏感内容。");
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
				{
					error.WriteLine($"pi: 生成诊断包失败：{exception.Message}");
				}

				continue;
			}

			// pi 的内联 shell：`!cmd` 把输出并入对话，`!!cmd` 只执行不进模型上下文。
			if (trimmed.StartsWith('!'))
			{
				await RunInlineShellAsync(session, trimmed, cancellationToken).ConfigureAwait(false);
				continue;
			}

			// pi 的其余内置斜杠命令；未识别的 `/…` 仍然回落到技能命令与提示词模板展开。
			if (await HandleSlashCommandAsync(session, arguments, trimmed, input, cancellationToken).ConfigureAwait(false))
			{
				continue;
			}

			// 技能命令与提示词模板由 session.PromptAsync 展开，交互模式不再重复展开。
			await RunAndPrintAsync(session, trimmed, cancellationToken).ConfigureAwait(false);
		}

		resumeReporter?.Finish(session);

		return 0;
	}

	/// 导入并 resume 一个 JSONL 会话：返回打开后的会话，由调用方替换当前会话。
	internal static SessionManager ImportSession(string sourcePath)
	{
		if (!File.Exists(sourcePath))
		{
			throw new InvalidOperationException($"Session file not found: {sourcePath}");
		}

		// pi 的 /import 是「导入并 resume」：替换当前会话，不把消息追加到当前分支。
		return SessionManager.Open(Path.GetFullPath(sourcePath));
	}


	private const string InteractiveHelpText = """
		命令：
		  /model                    查看当前 provider/model/thinking
		  /thinking [级别]          查看/设置思考级别（off…max）
		  /compact                  压缩上下文
		  /plan                     切换计划模式（只读）
		  /team [on|off]            开关共享任务板；不带参数取反，重开按会话恢复
		  /goal [目标|pause|resume|clear]  目标模式：自动续轮直到完成或阻塞
		  /reload                   重新发现技能/提示词模板/主题
		  /new                      开始新会话
		  /resume                   选择并恢复历史会话
		  /session                  查看会话文件、消息数与用量
		  /name <名称>              给当前会话命名
		  /tree                     查看分支树
		  /fork                     从某条用户消息分叉
		  /clone                    把当前分支复制为新会话
		  /export [路径] [--safe]   导出 HTML；路径以 .jsonl 结尾时导出 JSONL；--safe 脱敏
		  /share [gist|radius] [--safe]  分享当前分支；--safe 隐藏思考、工具结果与凭据
		  /scoped-models            查看 --models 轮换范围
		  /mcp                      查看已连接的 MCP 服务器与工具
		  /trust                    查看当前项目信任状态
		  /settings                 查看设置文件路径与生效值
		  /login [provider] [oauth|api-key]  登录供应商（默认 openai-codex）
		  /logout [provider]        移除已存凭据
		  /copy                     复制最近一条助手回复
		  /todo [list|clear|restore] 查看/清空/恢复当前待办计划
		  /acp [compressed|uncompressed|messages]  上下文折叠状态、块账本与可压缩区间
		  /import <路径>            导入并切换到另一个 JSONL 会话
		  /bug [描述]               生成脱敏诊断包（zip）
		  /export、/exit            导出 / 退出
		  !<命令>                   执行 shell 并把输出加入对话
		  !!<命令>                  执行 shell，输出不进模型上下文
		/hotkeys 仅有桌面快捷键；/llama 需要 LLAMA_BASE_URL 指向 router 模式服务器。
		""";

	private async Task RunInlineShellAsync(CodingAgentSession session, string line, CancellationToken cancellationToken)
	{
		var excludeFromContext = line.StartsWith("!!");
		var command = (excludeFromContext ? line[2..] : line[1..]).Trim();
		if (command.Length == 0)
		{
			error.WriteLine("用法：!<命令>（输出进入对话）或 !!<命令>（输出不进模型上下文）");
			return;
		}

		var result = await session
			.RunBashAsync(command, excludeFromContext, onOutput: null, cancellationToken)
			.ConfigureAwait(false);

		if (result.Output.Length > 0)
		{
			output.WriteLine(result.Output.TrimEnd());
		}

		if (result.ExitCode is { } exitCode && exitCode != 0)
		{
			error.WriteLine($"退出码 {exitCode}");
		}

		if (excludeFromContext)
		{
			error.WriteLine("（输出未加入模型上下文）");
		}
	}

	/// pi 内置斜杠命令的行式实现。返回 true 表示已消费；未识别的 <c>/…</c> 继续走
	/// 技能命令与提示词模板展开（与既有行为一致）。
	private async Task<bool> HandleSlashCommandAsync(
		CodingAgentSession session,
		CliArguments arguments,
		string line,
		TextReader input,
		CancellationToken cancellationToken)
	{
		var space = line.IndexOf(' ');
		var command = space < 0 ? line : line[..space];
		var rest = space < 0 ? string.Empty : line[(space + 1)..].Trim();

		switch (command)
		{
			case "/todo":
			{
				var todo = session.Tools.FirstOrDefault(static tool => tool.Name == PiWeft.CodingAgent.Tools.TodoTool.Name);
				if (todo is null)
				{
					error.WriteLine("当前工具集未启用 todo。");
					return true;
				}

				var action = rest.Length == 0 ? "list" : rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
				if (action is not ("list" or "clear" or "restore"))
				{
					error.WriteLine("用法：/todo [list|clear|restore]");
					return true;
				}

				try
				{
					var result = await todo.Execute(new AgentToolInvocation
					{
						ToolCallId = Guid.NewGuid().ToString("N"),
						ToolName = todo.Name,
						Arguments = new JsonObject { ["action"] = action },
						CancellationToken = cancellationToken,
					}).ConfigureAwait(false);
					var text = string.Join("\n", result.Content.OfType<TextContent>().Select(static content => content.Text));
					if (result.IsError)
					{
						error.WriteLine(text);
					}
					else
					{
						output.WriteLine(text);
					}
				}
				catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
				{
					error.WriteLine($"pi: {exception.Message}");
				}

				return true;
			}

			case "/acp":
			{
				var status = session.Tools.FirstOrDefault(static tool => tool.Name == PiWeft.CodingAgent.ContextFold.FoldItems.StatusToolName);
				if (status is null)
				{
					error.WriteLine("上下文折叠未开启：在 settings.json 的 extensions 里加 +builtin:context-fold。");
					return true;
				}

				var request = new JsonObject();
				switch (rest)
				{
					case "":
						break;
					case "compressed":
					case "uncompressed":
						request["scope"] = rest;
						break;
					case "messages":
						request["scope"] = "uncompressed";
						request["view"] = "messages";
						break;
					default:
						error.WriteLine("用法：/acp [compressed|uncompressed|messages]");
						return true;
				}

				try
				{
					var result = await status.Execute(new AgentToolInvocation
					{
						ToolCallId = Guid.NewGuid().ToString("N"),
						ToolName = status.Name,
						Arguments = request,
						CancellationToken = cancellationToken,
					}).ConfigureAwait(false);
					var text = string.Join("\n", result.Content.OfType<TextContent>().Select(static content => content.Text));
					if (result.IsError)
					{
						error.WriteLine(text);
					}
					else
					{
						output.WriteLine(text);
					}
				}
				catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
				{
					error.WriteLine($"pi: {exception.Message}");
				}

				return true;
			}

			case "/help":
				error.WriteLine(InteractiveHelpText);
				return true;

			case "/thinking":
			{
				if (rest.Length == 0)
				{
					error.WriteLine($"thinking: {session.ThinkingLevel}（可选 off/minimal/low/medium/high/xhigh/max）");
					return true;
				}

				try
				{
					session.SetThinkingLevel(rest);
					error.WriteLine($"thinking → {session.ThinkingLevel}");
				}
				catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
				{
					error.WriteLine($"pi: {exception.Message}");
				}

				return true;
			}

			case "/name":
				if (rest.Length == 0)
				{
					error.WriteLine("用法：/name <名称>（再次 /name 新名称可修改）");
					return true;
				}

				session.SetSessionName(rest);
				error.WriteLine($"会话名称 → {rest}");
				return true;

			case "/session":
			{
				var stats = session.Statistics();
				error.WriteLine($"文件: {session.Session.SessionFile ?? "（未落盘）"}");
				error.WriteLine($"ID: {(session.Session.SessionId.Length > 0 ? session.Session.SessionId : "（未生成）")}");
				error.WriteLine($"名称: {session.SessionName ?? "（未命名）"}");
				error.WriteLine(
					$"消息条目: {session.Session.Entries.Count(static entry => entry is SessionMessageEntry)}  " +
					$"令牌: {stats.Tokens:N0}  费用: ${stats.Cost:F4}");
				return true;
			}

			case "/new":
				if (session.IsStreaming)
				{
					error.WriteLine("pi: 正在生成回复，稍后再试");
					return true;
				}

				session.Session.StartNew();
				session.SwitchSession(session.Session);
				error.WriteLine($"已开始新会话：{session.Session.SessionFile ?? "（未落盘）"}");
				return true;

			case "/resume":
				await ResumeInteractiveAsync(session, input, cancellationToken).ConfigureAwait(false);
				return true;

			case "/tree":
				PrintSessionTree(session);
				return true;

			case "/fork":
				await ForkInteractiveAsync(session, input).ConfigureAwait(false);
				return true;

			case "/clone":
				if (session.IsStreaming)
				{
					error.WriteLine("pi: 正在生成回复，稍后再试");
					return true;
				}

				try
				{
					session.CloneAsync();
					error.WriteLine($"已克隆到 {session.Session.SessionFile}");
				}
				catch (InvalidOperationException exception)
				{
					error.WriteLine($"pi: {exception.Message}");
				}

				return true;

			case "/export":
			{
				var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				var safe = tokens.Contains("--safe", StringComparer.Ordinal);
				var exportPath = tokens.FirstOrDefault(token => token != "--safe") is { Length: > 0 } path ? path : null;
				output.WriteLine(exportPath is not null &&
					exportPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
						? $"Exported to: {ExportJsonl(session, exportPath, safe)}"
						: $"Exported to: {ExportHtml(session, exportPath, safe)}");
				return true;
			}

			case "/scoped-models":
				error.WriteLine(arguments.Models.Count == 0
					? "未设置 --models（启动时用 --models <模式列表> 限定轮换范围）。"
					: $"--models: {string.Join(", ", arguments.Models)}\n当前: {session.Model.Provider}/{session.Model.Id}");
				return true;

			case "/mcp":
				PrintMcpServers();
				return true;

			case "/trust":
				error.WriteLine(session.ProjectTrusted
					? "当前项目：受信任（项目级设置、MCP 与资源会加载）。"
					: "当前项目：不受信任（项目级设置、MCP 与资源未加载）。");
				error.WriteLine("覆盖：启动时 -a / -na，或全局 settings.defaultProjectTrust（always/never/ask）。");
				return true;

			case "/settings":
				error.WriteLine($"全局设置: {CodingAgentSettings.GlobalPath()}");
				error.WriteLine($"项目设置: {CodingAgentSettings.ProjectPath(session.Cwd)}");
				error.WriteLine(
					$"默认模型: {session.Settings.DefaultProvider ?? "*"}/{session.Settings.DefaultModel ?? "*"}  " +
					$"thinking: {session.Settings.DefaultThinkingLevel ?? "(默认)"}");
				return true;

			case "/login":
				await AuthCommands.RunAsync("login", rest.Length == 0 ? [] : [rest], output, error, input, cancellationToken)
					.ConfigureAwait(false);
				return true;

			case "/logout":
				await AuthCommands.RunAsync("logout", rest.Length == 0 ? [] : [rest], output, error, input, cancellationToken)
					.ConfigureAwait(false);
				return true;

			case "/hotkeys":
				error.WriteLine("行式 REPL 没有键位绑定；桌面端的快捷键在「设置 → 快捷键」里自定义。");
				return true;

			case "/changelog":
				error.WriteLine($"PiWeft（兼容 pi {PiCompatibilityVersion}，RPC 契约 {RpcContractVersion}）。上游变更：https://github.com/earendil-works/pi/blob/main/packages/coding-agent/CHANGELOG.md");
				return true;

			case "/share":
			{
				var tokens = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				var safe = tokens.Contains("--safe", StringComparer.Ordinal);
				var destination = tokens.FirstOrDefault(token => token is "gist" or "radius") ?? "auto";
				var (ok, url, message) = await SessionSharing.ShareAsync(session, destination, safe, cancellationToken).ConfigureAwait(false);
				if (ok && url is not null)
				{
					output.WriteLine($"Shared: {url}");
				}
				else
				{
					error.WriteLine($"pi: {message}");
				}

				return true;
			}

			case "/llama":
			{
				if (!session.Settings.IsBuiltinExtensionEnabled(ExtensionRules.LlamaCppBuiltin))
				{
					error.WriteLine("pi: 内置扩展 llama.cpp 已在 settings.extensions 中停用。");
					return true;
				}

				var separator = rest.IndexOf(' ');
				var action = separator < 0 ? (rest.Length > 0 ? rest : "list") : rest[..separator];
				var argument = separator < 0 ? null : rest[(separator + 1)..].Trim();
				try
				{
					async Task RegisterAsync(IEnumerable<LlamaRouter.ModelInfo> models, bool select)
					{
						var catalog = models.ToList();
						foreach (var entry in LlamaRouter.Classify(catalog).Where(static entry => entry.IsLoaded))
						{
							// 已加载与 sleeping 的模型都能直接问模板；sleeping 的从缓存回答，不会叫醒。
							LlamaRouter.ServerProps? props = null;
							try
							{
								props = await LlamaRouter.PropsAsync(entry.Model.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
							}
							catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
							{
								// 旧服务端或单个模型读不到 props 时按不思考处理，不影响注册。
							}

							var llamaModel = LlamaRouter.ToModel(entry.Model, LlamaRouter.ThinkingFromProps(props), entry.Rank, entry.Label);
							environment.Registry.Add(llamaModel);
							if (select && argument is { Length: > 0 } &&
								(string.Equals(entry.Model.Id, argument, StringComparison.Ordinal) ||
								 entry.Model.Id.StartsWith(argument + ":", StringComparison.Ordinal)))
							{
								session.SetModel(llamaModel);
								error.WriteLine($"当前模型 → llama.cpp/{entry.Model.Id}");
							}
						}
					}

					switch (action)
					{
						case "list":
						case "refresh":
						{
							var models = await LlamaRouter.ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
							await RegisterAsync(models, select: false).ConfigureAwait(false);
							error.WriteLine($"llama.cpp router: {LlamaRouter.BaseUrl}（{models.Count} 个模型）");
							foreach (var entry in LlamaRouter.Classify(models))
							{
								var name = entry.Model.Name is { Length: > 0 } value ? $"  {value}" : string.Empty;
								var label = entry.Label is { Length: > 0 } tag ? $"  {tag}" : string.Empty;
								error.WriteLine($"  {entry.Model.Id}  [{entry.Model.Status}]{label}{name}");
							}

							error.WriteLine("用法：/llama load|unload|download <id>、/llama search <query>、/llama details <repo>、/llama list");
							break;
						}

						case "load":
						{
							if (argument is not { Length: > 0 })
							{
								error.WriteLine("用法：/llama load <id>");
								break;
							}

							await LlamaRouter.LoadAsync(argument, cancellationToken: cancellationToken).ConfigureAwait(false);
							var models = await LlamaRouter.ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
							await RegisterAsync(models, select: true).ConfigureAwait(false);
							error.WriteLine($"llama.cpp load: {argument}");
							break;
						}

						case "unload":
							if (argument is not { Length: > 0 })
							{
								error.WriteLine("用法：/llama unload <id>");
								break;
							}

							await LlamaRouter.UnloadAsync(argument, cancellationToken: cancellationToken).ConfigureAwait(false);
							environment.Registry.Remove("llama.cpp", argument);
							error.WriteLine($"llama.cpp unload: {argument}");
							break;

						case "search":
						{
							if (argument is not { Length: > 0 })
							{
								error.WriteLine("用法：/llama search <query>");
								break;
							}

							var results = await LlamaRouter.SearchHuggingFaceAsync(argument, cancellationToken: cancellationToken).ConfigureAwait(false);
							foreach (var item in results)
							{
								error.WriteLine($"  {item.Id}  ({item.Downloads:N0} downloads)");
							}

							break;
						}

						case "details":
						{
							if (argument is not { Length: > 0 })
							{
								error.WriteLine("用法：/llama details <owner/repo>");
								break;
							}

							var details = await LlamaRouter.HuggingFaceDetailsAsync(argument, cancellationToken: cancellationToken).ConfigureAwait(false);
							if (details is null)
							{
								error.WriteLine($"pi: 未找到 {argument}");
								break;
							}

							error.WriteLine($"{details.Id}  gated={details.Gated}");
							if (details.Quantizations.Count > 0)
							{
								error.WriteLine($"  量化：{string.Join(", ", details.Quantizations)}");
							}

							break;
						}

						case "download":
						{
							if (argument is not { Length: > 0 })
							{
								error.WriteLine("用法：/llama download <owner/repo[:quant]>");
								break;
							}

							var repository = argument;
							var quantization = string.Empty;
							var colon = argument.LastIndexOf(':');
							if (colon > 0 && !argument[(colon + 1)..].Contains('/'))
							{
								repository = argument[..colon];
								quantization = argument[(colon + 1)..];
							}

							if (quantization.Length == 0)
							{
								var details = await LlamaRouter.HuggingFaceDetailsAsync(repository, cancellationToken: cancellationToken).ConfigureAwait(false);
								if (details is { Gated: not "false" } && Environment.GetEnvironmentVariable("HF_TOKEN") is not { Length: > 0 })
								{
									error.WriteLine($"pi: {repository} 需要 Hugging Face 访问授权，且未设置 HF_TOKEN。");
									break;
								}

								quantization = details?.Quantizations.Contains("Q4_K_M") == true
									? "Q4_K_M"
									: details?.Quantizations.FirstOrDefault() ?? string.Empty;
							}

							var requested = quantization.Length > 0 ? $"{repository}:{quantization}" : repository;
							error.WriteLine($"开始下载 {requested} …");
							await LlamaRouter.DownloadAsync(requested, cancellationToken: cancellationToken).ConfigureAwait(false);

							var deadline = DateTimeOffset.UtcNow.AddMinutes(30);
							IReadOnlyList<LlamaRouter.ModelInfo> models = [];
							while (DateTimeOffset.UtcNow < deadline)
							{
								await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
								models = await LlamaRouter.ListAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
								var current = models.FirstOrDefault(model =>
									string.Equals(model.Id, repository, StringComparison.Ordinal) ||
									model.Id.StartsWith(repository + ":", StringComparison.Ordinal));
								if (current is { Status: "loaded" or "sleeping" })
								{
									break;
								}

								if (current is { Status: "failed" })
								{
									error.WriteLine($"pi: 下载失败：{current.Id}");
									break;
								}
							}

							await RegisterAsync(models, select: true).ConfigureAwait(false);
							if (models.Any(model => model.Status is "loaded" or "sleeping" && model.Id.StartsWith(repository, StringComparison.Ordinal)))
							{
								error.WriteLine($"已下载 {requested}");
							}

							break;
						}

						default:
							error.WriteLine("用法：/llama [list|refresh|load|unload|download|search|details]");
							break;
					}
				}
				catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or OperationCanceledException)
				{
					error.WriteLine($"pi: llama.cpp 不可用：{exception.Message}");
					error.WriteLine($"设置 {LlamaRouter.BaseUrlVariable}（默认 {LlamaRouter.DefaultBaseUrl}）并启动 router 模式。");
				}

				return true;
			}

			default:
				return false;
		}
	}

	private async Task ResumeInteractiveAsync(CodingAgentSession session, TextReader input, CancellationToken cancellationToken)
	{
		if (session.IsStreaming)
		{
			error.WriteLine("pi: 正在生成回复，稍后再试");
			return;
		}

		var sessions = SessionManager.ListSessions(session.Session.SessionDir, session.Cwd);
		if (sessions.Count == 0)
		{
			error.WriteLine("当前目录没有已保存的会话。");
			return;
		}

		for (var index = 0; index < sessions.Count; index++)
		{
			var info = sessions[index];
			var title = string.IsNullOrEmpty(info.Name) ? info.FirstMessage : info.Name;
			error.WriteLine($"{index + 1,3}. {FirstLine(title ?? string.Empty)}  [{info.Modified:yyyy-MM-dd HH:mm}]");
		}

		error.Write("输入序号选择会话（回车取消）: ");
		error.Flush();
		var picked = await input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
		if (!int.TryParse(picked?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var choice) ||
			choice < 1 || choice > sessions.Count)
		{
			return;
		}

		var opened = SessionManager.Open(sessions[choice - 1].Path, session.Session.SessionDir);
		session.SwitchSession(opened);
		error.WriteLine($"已切换到 {opened.SessionFile}");
	}

	private async Task ForkInteractiveAsync(CodingAgentSession session, TextReader input)
	{
		var candidates = session.Session.GetUserMessagesForForking();
		if (candidates.Count == 0)
		{
			error.WriteLine("当前分支没有用户消息可分叉。");
			return;
		}

		for (var index = 0; index < candidates.Count; index++)
		{
			error.WriteLine($"{index + 1,3}. {FirstLine(candidates[index].Text)}");
		}

		error.Write("输入序号，在该消息之前分叉（回车取消）: ");
		error.Flush();
		var picked = await input.ReadLineAsync(CancellationToken.None).ConfigureAwait(false);
		if (!int.TryParse(picked?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var choice) ||
			choice < 1 || choice > candidates.Count)
		{
			return;
		}

		var text = session.ForkAt(candidates[choice - 1].EntryId, "before");
		if (text is { Length: > 0 })
		{
			// 分叉自用户消息之前时，pi 会把那条消息放回输入框；行式 REPL 直接重发它。
			await RunAndPrintAsync(session, session.PrepareInput(text), CancellationToken.None).ConfigureAwait(false);
		}
		else
		{
			error.WriteLine($"已切到条目 {candidates[choice - 1].EntryId}。");
		}
	}

	private void PrintSessionTree(CodingAgentSession session)
	{
		foreach (var entry in session.Session.Entries)
		{
			var marker = entry.Id == session.Session.LeafId ? "*" : " ";
			var parent = entry.ParentId is { Length: > 0 } parentId ? parentId[..Math.Min(8, parentId.Length)] : "--------";
			var label = entry switch
			{
				SessionMessageEntry message => DescribeMessage(message.Message),
				CompactionEntry compaction => $"compaction（保留自 {compaction.FirstKeptEntryId[..Math.Min(8, compaction.FirstKeptEntryId.Length)]}）",
				BranchSummaryEntry summary => $"branch_summary {FirstLine(summary.Summary, 48)}",
				ModelChangeEntry model => $"model {model.Provider}/{model.ModelId}",
				ThinkingLevelChangeEntry thinking => $"thinking {thinking.ThinkingLevel}",
				SessionInfoEntry info => $"name {info.Name ?? ""}",
				ContextEditEntry => "context_edit",
				UsageEntry usage => $"usage {usage.Kind} {usage.Model}",
				CustomEntry custom => $"custom {custom.CustomType}",
				CustomMessageEntry customMessage => $"custom_message {customMessage.CustomType}",
				LabelEntry => "label",
				DeletedEntry deleted => $"deleted（{(deleted.Reason ?? "truncated")}）",
				_ => entry.Type,
			};

			error.WriteLine($"{marker} {entry.Id[..Math.Min(8, entry.Id.Length)]}  {parent}  {label}");
		}
	}

	private void PrintMcpServers()
	{
		var any = false;
		foreach (var group in _extraTools
			.Select(static tool => tool.Name.StartsWith("mcp__", StringComparison.Ordinal)
				? tool.Name["mcp__".Length..].Split("__")
				: null)
			.Where(static parts => parts is { Length: >= 2 })
			.GroupBy(static parts => parts![0], StringComparer.Ordinal)
			.OrderBy(static group => group.Key, StringComparer.Ordinal))
		{
			any = true;
			error.WriteLine($"{group.Key}: {group.Count()} 个工具");
		}

		if (!any)
		{
			error.WriteLine("没有已连接的 MCP 服务器（用 `pi mcp add` 添加，或 `pi mcp list` 查看）。");
		}
	}

	private static string FirstLine(string text, int max = 64)
	{
		var line = text.Split('\n')[0].Trim();
		return line.Length <= max ? line : $"{line[..max]}…";
	}

	private static string DescribeMessage(Message message) => message switch
	{
		UserMessage user => $"user {FirstLine(user.Content.Text ?? string.Empty, 48)}",
		AssistantMessage assistant => $"assistant {FirstLine(
			assistant.Content.OfType<TextContent>().FirstOrDefault()?.Text ?? string.Empty, 48)}",
		ToolResultMessage => "toolResult",
		SystemMessage => "system",
		CustomMessage custom => $"{custom.CustomRole} {FirstLine(custom.Content.Text ?? string.Empty, 40)}",
		_ => message.Role,
	};

	private void WriteRecord(string record)
	{
		lock (_outputGate)
		{
			output.Write(record);
			output.Write('\n');
			output.Flush();
		}
	}

	private static string SerializeMessage(Message message) => PiWeft.Ai.Json.PiJson.SerializeMessage(message);
}

using System.Runtime.InteropServices;
using PiWeft.Cli;
using PiWeft.CodingAgent;
using ZLogger;

// 入口。环境变量：PI_CODING_AGENT_DIR（agent 目录）与各 provider 的 API key。
// 控制台输出统一为 UTF-8，保证 JSONL 记录与中日韩文本在任何 locale 下都不出错。

Console.OutputEncoding = System.Text.Encoding.UTF8;

// --agent-dir 要在日志、设置、认证与子命令分发之前生效：它等价于 PI_CODING_AGENT_DIR，
// 但不改调用方的环境。先剥掉这个旗标，后面的通用解析就看不到它；缺值时留给解析器报错。
static string[] ExtractAgentDir(string[] input)
{
	var remaining = new List<string>(input.Length);
	const string flag = "--agent-dir";
	for (var index = 0; index < input.Length; index++)
	{
		var argument = input[index];
		// `--` 之后全是提示词，里面的同名文本不能被当成开关。
		if (argument == "--")
		{
			remaining.AddRange(input[index..]);
			break;
		}

		if (argument == flag)
		{
			if (index + 1 < input.Length)
			{
				Environment.SetEnvironmentVariable(PiWeft.CodingAgent.Session.SessionPaths.EnvAgentDir, input[++index]);
				continue;
			}
		}
		else if (argument.StartsWith(flag + "=", StringComparison.Ordinal))
		{
			Environment.SetEnvironmentVariable(PiWeft.CodingAgent.Session.SessionPaths.EnvAgentDir, argument[(flag.Length + 1)..]);
			continue;
		}

		remaining.Add(argument);
	}

	return [.. remaining];
}

args = ExtractAgentDir(args);

// 进程标记（与 pi 的 cli/rpc 入口一致）：子进程与扩展靠它识别「宿主是 pi」。
// SDK 嵌入时由宿主决定是否设置，这里只在缺值时补默认。
Environment.SetEnvironmentVariable("AI_AGENT", Environment.GetEnvironmentVariable("AI_AGENT") ?? "pi");
Environment.SetEnvironmentVariable("PI_CODING_AGENT", Environment.GetEnvironmentVariable("PI_CODING_AGENT") ?? "true");

using var logging = args is ["--version"] or ["-v"] or ["--help"] or ["-h"]
	? null
	: AppLog.Start("cli");

// 上次运行崩了要让用户知道：日志文件只有主动打开才看得到。
if (logging is not null && CrashLog.TakeUnnotified() is { } crash)
{
	Console.Error.WriteLine($"pi: 上次运行异常退出（{crash.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm}）。日志：{AppLog.DirectoryPath}");
}

// 代理与离线开关要在任何子命令分发（auth/mcp/import/package）之前生效：
// `pi update --models`、`pi mcp login` 都可能发起网络请求，晚一步设置就只对主对话生效。
if (args.Length == 0 || args[0] is not ("--version" or "-v" or "--help" or "-h"))
{
	PiWeft.CodingAgent.PiEnvironment.Configure();
	var proxyWarning = PiWeft.CodingAgent.PiEnvironment.ApplyHttpProxy(
		PiWeft.CodingAgent.Settings.CodingAgentSettings.GlobalHttpProxy(),
		PiWeft.CodingAgent.Settings.CodingAgentSettings.GlobalHttpProxyBypass());
	if (proxyWarning is not null)
	{
		Console.Error.WriteLine($"pi: {proxyWarning}");
	}
}

// 子命令（auth/mcp/package）可能跑网络请求或外部进程：未预期的异常转成
// 「pi: ...」加退出码 1，不把 .NET 栈回溯直接甩给用户。
async Task<int?> RunPreParseAsync(string label, Func<Task<int?>> command)
{
	try
	{
		return await command().ConfigureAwait(false);
	}
	catch (Exception exception) when (exception
		is HttpRequestException or System.Net.Sockets.SocketException
		or System.Text.Json.JsonException or InvalidDataException
		or IOException or UnauthorizedAccessException
		or InvalidOperationException or ArgumentException)
	{
		Console.Error.WriteLine($"pi: {label} 失败：{exception.Message}");
		return 1;
	}
}

// `--offline` 是全局开关：它可能出现在子命令之前（pi --offline update --models）。
// 子命令分发只认 args[0]，所以先把这个前缀剥掉；后面的通用解析仍会处理其它位置。
if (args.Length > 0 && args[0] == "--offline")
{
	PiWeft.CodingAgent.PiEnvironment.Configure(offlineArgument: true);
	args = args[1..];
}

// 凭据命令最先处理，不经过通用参数解析：它们有自己的开关
// （--json / --credentials / --no-refresh / --min-expiry），通用解析器会当成未知选项。
// 这与 pi 一致：官方在解析参数之前先看是不是 auth 命令。
if (args.Length > 0 && args[0] is "login" or "logout" or "auth")
{
	// pi 1.5 的 `pi auth login|logout` 与旧的 `pi login|logout` 共用同一套实现。
	var authCommand = args[0] == "auth" && args.Length > 1 && args[1] is "login" or "logout"
		? args[1]
		: args[0];
	var authRest = args[0] == "auth" && args.Length > 1 && args[1] is "login" or "logout"
		? args[2..]
		: args[1..];
	var authExit = await RunPreParseAsync("auth", () =>
		AuthCommands.RunAsync(
			authCommand,
			authRest,
			Console.Out,
			Console.Error,
			Console.In,
			CancellationToken.None));

	if (authExit is { } code)
	{
		return code;
	}
}

// MCP 子命令同样在解析前分发：自带 --local/--url/--command 等开关。
if (args.Length > 0 && args[0] == "mcp")
{
	IReadOnlyList<string> mcpRest = args.Length > 2 ? args[2..] : [];
	var mcpExit = await RunPreParseAsync("mcp", () =>
		McpCommands.RunAsync(
			args.Length > 1 ? args[1] : "list",
			mcpRest,
			Console.Out,
			Console.Error,
			Directory.GetCurrentDirectory(),
			CancellationToken.None));

	if (mcpExit is { } code)
	{
		return code;
	}
}

// 外部会话导入同样在解析前分发：自带 --from/--project/--cwd/--all 开关。
if (args.Length > 0 && args[0] == "import")
{
	return ImportCommands.Run(
		args.Length > 1 ? args[1..] : [],
		Console.Out,
		Console.Error,
		Directory.GetCurrentDirectory());
}

// 包命令同样在解析前分发：pi install/remove/update 自带 --local/-l/--json 开关。
if (args.Length > 0 && args[0] is "install" or "remove" or "uninstall" or "list" or "update" or "config")
{
	var packageExit = await RunPreParseAsync("package", () =>
		PackageCommands.RunAsync(
			args[0],
			args[1..],
			Console.Out,
			Console.Error,
			Directory.GetCurrentDirectory(),
			CancellationToken.None));

	if (packageExit is { } code)
	{
		return code;
	}
}

var (arguments, parseError) = CliArguments.Parse(args);
if (arguments is null)
{
	Console.Error.WriteLine($"pi: {parseError}");
	Console.Error.WriteLine("Run 'pi --help' for usage.");
	return 2;
}

if (arguments.ShowHelp)
{
	Console.WriteLine(CliArguments.HelpText);
	return 0;
}

if (arguments.ShowVersion)
{
	Console.WriteLine(CliRunner.VersionString);
	return 0;
}

var cwd = Environment.CurrentDirectory;

// 交互模式：默认策略为 ask 且存在受保护项目资源时，先询问是否信任（RPC/print 无法弹框，按不受信处理）。
var interactive = arguments.Mode == CliMode.Text && !arguments.Print &&
	arguments.Prompts.Count == 0 && arguments.FileArgs.Count == 0;
if (interactive && ProjectTrust.HasPendingDecision(cwd, trustOverride: arguments.ProjectTrustOverride))
{
	var trusted = await ProjectTrust
		.PromptAsync(cwd, new ConsoleUiHost(Console.In, Console.Error))
		.ConfigureAwait(false);
	arguments = arguments with { ProjectTrustOverride = trusted };
}

// 启动期迁移（pi 的 migrations.ts）：旧凭据、旧会话落点与 commands/ 目录先搬到当前格式。
// 放在信任询问之后：刚被信任的项目也能在同一次启动里迁移。
try
{
	var migration = PiWeft.CodingAgent.Migrations.AgentMigrations.Run(cwd, projectTrustOverride: arguments.ProjectTrustOverride);
	foreach (var warning in migration.Warnings)
	{
		AppLog.For<CliRunner>().ZLogWarning($"startup migration: {warning}");
	}
}
catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
{
	// 迁移失败不该阻止会话启动：旧格式仍按旧路径读取。
	AppLog.Warning(AppLog.For<CliRunner>(), "startup migrations failed", exception);
}

// pi 的 --offline 等价于 PI_OFFLINE=1；代理已在子命令分发前装好。
PiWeft.CodingAgent.PiEnvironment.Configure(arguments.Offline);

var (environment, error) = CliEnvironment.Create(arguments, cwd);
if (environment is null)
{
	if (arguments.ListModels)
	{
		// 列举不需要可用的模型，但要把自定义端点包含进来。
		foreach (var model in CliEnvironment.ListModels(cwd, arguments.ListModelsSearch, arguments.ProjectTrustOverride))
		{
			Console.WriteLine($"{model.Provider}/{model.Id}");
		}

		return 0;
	}

	AppLog.For<CliRunner>().ZLogWarning($"CLI environment assembly failed");
	Console.Error.WriteLine($"pi: {error}");
	return 1;
}

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
	eventArgs.Cancel = true;
	cancellation.Cancel();
};

// 进程管理器（systemd、PiDeck 的 sidecar）关 stdin 的同时常伴发 SIGTERM/SIGHUP。
// 第一次只走优雅关闭，清理期间再收到一次才按默认处置强退：
// 否则在途的 OAuth 刷新会被截断，供应商已轮换的 token 没写回 auth.json。
var shutdownSignals = 0;
void OnShutdownSignal(PosixSignalContext context)
{
	if (Interlocked.Increment(ref shutdownSignals) > 1)
	{
		// 重复信号是真的要进程立刻结束，不再阻拦。
		return;
	}

	context.Cancel = true;
	cancellation.Cancel();
}

using var sigterm = OperatingSystem.IsWindows()
	? null
	: PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnShutdownSignal);
using var sighup = OperatingSystem.IsWindows()
	? null
	: PosixSignalRegistration.Create(PosixSignal.SIGHUP, OnShutdownSignal);

var runner = new CliRunner(environment, Console.Out, Console.Error);
var exitCode = await runner.RunAsync(arguments, cwd, Console.In, cancellation.Token).ConfigureAwait(false);
// 刷新已发出但还没写着：等它写完再退。超时只放弃等待，不取消刷新。
await PiWeft.Ai.Auth.CredentialWrites.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
AppLog.For<CliRunner>().ZLogInformation($"CLI stopped: mode={arguments.Mode.ToString()}, exitCode={exitCode}");
return exitCode;

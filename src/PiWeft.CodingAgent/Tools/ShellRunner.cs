using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.Tools;

public sealed record ShellResult(string Output, int? ExitCode, bool Cancelled)
{
	/// 超长命令的完整输出（落到临时文件）。未超过内存窗口时为 <c>null</c>，Output 本身就是全文。
	public string? FullOutputPath { get; init; }

	/// 完整输出落盘失败的原因；成功或不需要落盘时为 <c>null</c>。
	public string? FullOutputError { get; init; }

	/// 整条命令实际输出的字节数与行数（含已滚出内存窗口的部分）。
	public long TotalBytes { get; init; }

	public int TotalLines { get; init; }

	/// Output 只是尾部窗口，完整内容见 FullOutputPath。命令输出可以任意大
	/// （`yes`、`find /`、`grep -r`），不能拿全量字符串赌内存。
	public bool OutputTruncated { get; init; }

	/// 命令因超时被终止。调用方应带着已捕获的输出报错。
	public bool TimedOut { get; init; }

	/// 超时发生时 shell 已先退出，后台进程仍占着管道。输出末尾属于后台进程，
	/// 状态行要同时报告 shell 的真实退出码。
	public bool ShellExitedBeforeTimeout { get; init; }

	public int? ShellExitCode { get; init; }

	/// shell 在超时前多久退出（秒，已按 0.1 秒取整）。
	public double? ShellExitSeconds { get; init; }
}

/// 执行中的输出快照。用于 tool_execution_update，不包含最终的状态行。
public sealed record ShellSnapshot(
	string Content,
	long TotalBytes,
	int TotalLines,
	bool OutputTruncated,
	string? FullOutputPath,
	string? FullOutputError = null);

/// shell 调用的附加配置：显式 shell 路径、命令前缀与注入的环境变量。
/// 对应 pi 的 <c>shellPath</c>、<c>shellCommandPrefix</c> 与 <c>exposeSessionEnvironment</c>。
public sealed record ShellInvocation
{
	public string? ShellPath { get; init; }

	public string? CommandPrefix { get; init; }

	/// 注入子进程的环境变量；值为 null 表示从继承的环境中删除该变量。
	public IReadOnlyDictionary<string, string?>? Environment { get; init; }

	public bool PowerShell { get; init; }

	/// <summary>
	/// 命令退出后收掉整个容器（cgroup / Job / 进程组）。默认关，与 pi 只杀超时与中断的 shell 一致：
	/// 背景进程可以活过工具调用。开启后每次调用都是干净的进程边界，`dotnet build` 留下的
	/// MSBuild 节点与 VBCSCompiler 不会活过这次调用。
	/// </summary>
	public bool KillContainerOnExit { get; init; }

	/// <summary>
	/// 用户 <c>!</c> 命令的输出按 pi 的 bash-executor 去掉 <c>\r</c>；bash 工具本身保留原始 CR。
	/// </summary>
	public bool StripCarriageReturns { get; init; }

	public string TempFilePrefix { get; init; } = "pi-bash";
}

/// <summary>命令如何传给 shell：附在参数后、从 stdin 写入，或放进 <c>PI_BASH_COMMAND</c> 环境变量。</summary>
public enum ShellCommandTransport
{
	/// <summary>附在参数表末尾（<c>bash -c &lt;command&gt;</c>）。</summary>
	Argument,

	/// <summary>写入标准输入（legacy WSL 的 <c>bash -s</c>）。</summary>
	Stdin,

	/// <summary>放进 <c>PI_BASH_COMMAND</c> 环境变量（Windows Git Bash 等 Cygwin 运行时）。</summary>
	Environment,
}

/// <summary>解析后的 shell 可执行文件、参数与命令传输方式。</summary>
public sealed record ShellCommandInfo(string FileName, string[] Arguments, bool CommandFromStdin)
{
	/// <summary>命令如何到达 shell；默认由 <c>CommandFromStdin</c> 决定。</summary>
	public ShellCommandTransport Transport { get; init; } =
		CommandFromStdin ? ShellCommandTransport.Stdin : ShellCommandTransport.Argument;
}

public static partial class ShellRunner
{
	/// pi 的 MAX_TIMEOUT_MS。超过这个值不再接受，避免 TimeSpan.CancelAfter 溢出。
	private const double MaxTimeoutSeconds = 2_147_483.647;

	public static readonly string[] SessionEnvironmentNames =
	[
		"PI_SESSION_ID",
		"PI_SESSION_FILE",
		"PI_PROVIDER",
		"PI_MODEL",
		"PI_REASONING_LEVEL",
	];

	/// PiDeck 的模型专用代理标记：置位时 agent shell 不继承模型请求的代理变量。
	private const string ProxyScopeVariable = PiEnvironment.ProxyScopeVariable;

	private static readonly string[] ProxyEnvironmentNames =
	[
		"HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY",
		"http_proxy", "https_proxy", "all_proxy",
		"NO_PROXY", "no_proxy",
		"NODE_USE_ENV_PROXY",
	];

	private const int UpdateThrottleMs = 100;

	private static readonly UTF8Encoding Utf8NoBom = new(false);

	/// <summary>Windows 上命令经环境变量整体传给 bash 时使用的变量名，与 pi 相同。</summary>
	internal const string CommandEnvironmentVariable = "PI_BASH_COMMAND";

	/// <summary>Windows PowerShell 5.1 会把重定向的原生命令 stderr 记成错误并使 <c>$?</c> 为假；补一段后缀恢复退出码语义（pi #8842）。</summary>
	internal const string WindowsPowerShellExitSuffix =
		"\n;\nif ($?) { exit 0 }\nif (($LASTEXITCODE -eq 0) -and (\"$($Error[0].FullyQualifiedErrorId)\" -like \"NativeCommandError*\")) { exit 0 }\nexit 1";

	internal const string Utf8OutputPrefix = "try { [Console]::OutputEncoding=[System.Text.Encoding]::UTF8 } catch {}\n";

	/// <summary>
	/// Git Bash / MSYS2 / Cygwin 的 Cygwin 运行时从 argv 取命令时会截断约 8 KB 后的引号参数，
	/// 还把未加引号参数里的换行拆开（#12340）。命令改走环境变量可以整体到达；runner 先在
	/// eval 前 unset，子进程就看不到它，缺失时给出明确错误。unset 与命令首行共用一次 eval，
	/// 让 <c>$LINENO</c> 与 <c>bash -c</c> 一致；<c>--</c> 避免以 <c>-</c> 开头的命令被当成选项。
	/// </summary>
	internal const string WindowsEnvCommandRunner =
		": \"${PI_BASH_COMMAND?pi: the command was not passed in PI_BASH_COMMAND}\"; eval -- \"unset PI_BASH_COMMAND; $PI_BASH_COMMAND\"";

	/// <summary>Windows shell 解析缓存：where.exe / git 查找每次 100-250ms，shell 仍在时复用。</summary>
	private static readonly Lock ShellCacheGate = new();
	private static readonly Dictionary<string, ShellCommandInfo> WindowsBashCache = new(StringComparer.OrdinalIgnoreCase);
	private static readonly Dictionary<string, ShellCommandInfo> WindowsPowerShellCache = new(StringComparer.OrdinalIgnoreCase);

	/// <summary>活动容器表：setsid 进程组与 systemd scope 都在这个闸下登记，退出时统一清理。</summary>
	private static readonly Lock GroupGate = new();
	private static readonly HashSet<int> ActiveGroups = [];
	private static readonly HashSet<string> ActiveScopes = [];
	private static bool _setsidResolved;
	private static string? _setsidPath;

	static ShellRunner()
	{
		// pi 在进程退出时用 killTrackedDetachedChildren 清理正在运行的 shell 组。
		AppDomain.CurrentDomain.ProcessExit += static (_, _) => KillActiveContainers();
	}

	/// 在 <paramref name="cwd"/> 执行 <paramref name="command"/>，按到达顺序合并 stdout 与 stderr。
	/// 取消与超时总是处置整容器：Linux 是 systemd scope（cgroup），Windows 是 Job，
	/// 其余 Unix 是 setsid 进程组。命令自己 setsid、被 reparent 的后代也在容器里。
	/// 命令正常结束后的处置由 <see cref="ShellInvocation.KillContainerOnExit"/> 决定，默认不杀。
	/// <paramref name="onOutput"/> 收到清洗后的文本块，不按行拆分。
	public static async Task<ShellResult> RunAsync(
		string command,
		string cwd,
		double? timeoutSeconds,
		Action<string>? onOutput,
		CancellationToken cancellationToken,
		ShellInvocation? invocation = null,
		Action<ShellSnapshot>? onSnapshot = null)
	{
		if (timeoutSeconds is { } seconds && (!double.IsFinite(seconds) || seconds <= 0))
		{
			throw new InvalidOperationException("Invalid timeout: must be a finite number of seconds");
		}

		if (timeoutSeconds is > MaxTimeoutSeconds)
		{
			throw new InvalidOperationException(
				$"Invalid timeout: maximum is {MaxTimeoutSeconds.ToString("0.###", CultureInfo.InvariantCulture)} seconds");
		}

		if (!Directory.Exists(cwd))
		{
			throw new InvalidOperationException(
				$"Working directory does not exist: {cwd}\nCannot execute {(invocation?.PowerShell == true ? "PowerShell" : "bash")} commands.");
		}

		var isPowerShell = invocation?.PowerShell == true;
		var shell = isPowerShell
			? PowerShellCommand()
			: ShellCommand(invocation?.ShellPath);

		var prefix = invocation?.CommandPrefix;
		if (prefix is { Length: > 0 })
		{
			// 与 pi 相同：前缀单独成行，用户的命令仍按原样执行。
			command = $"{prefix}\n{command}";
		}

		if (isPowerShell)
		{
			command = PreparePowerShellCommand(command, shell.FileName);
		}

		// 容器优先级：Linux 用 systemd scope（cgroup 里 setsid 也跑不掉），
		// 其余 Unix 用 setsid 建独立进程组。都没有时只能靠 .NET 的整树 kill，
		// shell 先退出时它找不到被 reparent 的后代。
		var scope = LinuxCommandScope.TryCreate();
		var setsid = ResolveSetsid();
		var fileName = shell.FileName;
		List<string> arguments = [with(capacity: shell.Arguments.Length + 1), .. shell.Arguments];
		if (shell.Transport == ShellCommandTransport.Argument)
		{
			arguments.Add(scope is null ? command : scope.EscapeCommand(command));
		}

		if (scope is not null)
		{
			// scope 收进程，setsid 收控制终端：两者都在时 sudo/ssh/编辑器
			// 不能到用户终端上要输入，否则会一直挂到 timeout。
			arguments = setsid is null
				? [.. scope.Arguments, shell.FileName, .. arguments]
				: [.. scope.Arguments, setsid, shell.FileName, .. arguments];
			fileName = scope.FileName;
		}
		else if (setsid is not null)
		{
			// 不用 `--`：BusyBox 的 setsid 不解析选项分隔符，会把 `--` 当成程序名。
			// shell 路径是绝对路径或 sh，不会以 `-` 开头被当成选项。
			arguments.Insert(0, shell.FileName);
			fileName = setsid;
		}

		var startInfo = new ProcessStartInfo
		{
			FileName = fileName,
			WorkingDirectory = cwd,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			RedirectStandardInput = true,
			StandardInputEncoding = Utf8NoBom,
			UseShellExecute = false,
			CreateNoWindow = true,
		};

		foreach (var argument in arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		foreach (var name in SessionEnvironmentNames)
		{
			startInfo.Environment.Remove(name);
		}

		if (invocation?.Environment is { Count: > 0 } environment)
		{
			foreach (var (name, value) in environment)
			{
				if (value is null)
				{
					startInfo.Environment.Remove(name);
				}
				else
				{
					startInfo.Environment[name] = value;
				}
			}
		}

		if (string.Equals(
			Environment.GetEnvironmentVariable(ProxyScopeVariable),
			PiEnvironment.ProxyScopeModelOnly,
			StringComparison.Ordinal))
		{
			foreach (var name in ProxyEnvironmentNames)
			{
				startInfo.Environment.Remove(name);
			}

			startInfo.Environment.Remove(ProxyScopeVariable);
		}

		AddAgentBinToPath(startInfo);

		if (shell.Transport == ShellCommandTransport.Environment)
		{
			// 覆盖任何继承或扩展传入的同名变量，命令以工具参数为准。
			startInfo.Environment[CommandEnvironmentVariable] = command;
		}

		if (isPowerShell)
		{
			AddPowerShellEnvironment(startInfo.Environment);
		}

		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

		using var capture = new OutputCapture(
			invocation?.TempFilePrefix ?? "pi-bash",
			invocation?.StripCarriageReturns == true);
		var suspended = false;
		if (OperatingSystem.IsWindows())
		{
			// Windows 上先挂起启动，进 Job 后再恢复：不挂着起，shell 在赋值前
			// 派生的子进程会漏出 Job，取消时收不干净。
			startInfo.StartSuspended = true;
			suspended = true;
		}

		using var process = new Process { StartInfo = startInfo };
		if (!process.Start())
		{
			throw new InvalidOperationException($"Failed to start {fileName}");
		}

		int? processGroupId = null;
		WindowsJobObject? job = null;
		var killOnExit = invocation?.KillContainerOnExit == true;
		var startedAt = Stopwatch.GetTimestamp();
		long? exitedAt = null;

		try
		{
			try
			{
				// scope 里的 pid 是 systemd-run 自己，不是进程组；进程组只在 setsid 路径下有效。
				processGroupId = scope is null && setsid is not null ? process.Id : null;
				if (processGroupId is { } groupId)
				{
					TrackProcessGroup(groupId);
				}

				if (scope is not null)
				{
					TrackScope(scope.Unit);
				}

				// Job 要尽早赋值：子进程在这之前派生的进程不会被算进 Job。
				// 关闭清理关掉时不设 KILL_ON_JOB_CLOSE，句柄关掉后残留进程继续活着。
				job = scope is null ? WindowsJobObject.TryAssign(process, killOnClose: killOnExit) : null;
			}
			finally
			{
				if (suspended && OperatingSystem.IsWindows())
				{
					ResumeSuspendedProcess(process);
				}
			}

			// Windows 到目前为止是挂起启动的：运行时长与超时从进程真正开始跑时算。
			startedAt = Stopwatch.GetTimestamp();
			if (timeoutSeconds is { } timeout)
			{
				cancellation.CancelAfter(TimeSpan.FromSeconds(timeout));
			}

			using var readCancellation = new CancellationTokenSource();
			var updateGate = new Lock();
			var stdout = PumpAsync(process.StandardOutput.BaseStream, OutputCapture.OutputChannel.Stdout, capture, onOutput, onSnapshot, updateGate, readCancellation.Token);
			var stderr = PumpAsync(process.StandardError.BaseStream, OutputCapture.OutputChannel.Stderr, capture, onOutput, onSnapshot, updateGate, readCancellation.Token);
			var pumps = Task.WhenAll(stdout, stderr);

			try
			{
				try
				{
					if (shell.Transport == ShellCommandTransport.Stdin)
					{
						await process.StandardInput.WriteAsync(command.AsMemory(), cancellation.Token).ConfigureAwait(false);
					}

					process.StandardInput.Close();
				}
				catch (Exception exception) when (exception is IOException or ObjectDisposedException)
				{
					// 命令可能已经退出，管道读端关了。与 pi 一样忽略 stdin 的写失败。
				}

				// WaitForExitAsync 只等 shell 自己退出，不等它留给后台进程的管道。
				await process.WaitForExitAsync(cancellation.Token).ConfigureAwait(false);
				exitedAt = Stopwatch.GetTimestamp();

				// shell 退出后仍可能有后代在写（`npm run dev &`）。像 pi 的 waitForChildProcess
				// 一样按管道空闲收尾，但整个收尾仍受 timeout/abort 约束：否则 shell 先退出时，
				// 超时会被 2 秒固定 drain 拖成「命令成功」，后台进程也会被留在原地。
				await DrainAfterExitAsync(pumps, capture, readCancellation, cancellation.Token, timeoutSeconds is not null)
					.ConfigureAwait(false);

				// shell 退出不等于命令收工：`npm run dev &` 会在 shell 退出后继续写输出。
				// 默认不杀，交给 setting 决定；开启后容器就是这次调用的边界。
				if (killOnExit)
				{
					KillLeftovers(scope, job, processGroupId);
				}

				return CompleteCapture(
					capture,
					exitCode: process.ExitCode,
					cancelled: false,
					timedOut: false,
					onSnapshot);
			}
			catch (OperationCanceledException)
			{
				var timedOut = !cancellationToken.IsCancellationRequested;
				var shellExit = DescribeShellExit(process, startedAt, exitedAt);
				TryKill(process, scope, job, processGroupId);
				await DrainAfterCancellationAsync(pumps, readCancellation).ConfigureAwait(false);

				var result = CompleteCapture(
					capture,
					exitCode: null,
					cancelled: !timedOut,
					timedOut: timedOut,
					onSnapshot);
				return shellExit is { } exit
					? result with
					{
						ShellExitedBeforeTimeout = true,
						ShellExitCode = exit.ExitCode,
						ShellExitSeconds = exit.Seconds,
					}
					: result;
			}
			catch
			{
				TryKill(process, scope, job, processGroupId);
				readCancellation.Cancel();
				throw;
			}
		}
		finally
		{
			if (processGroupId is { } group)
			{
				UntrackProcessGroup(group);
			}

			if (scope is not null)
			{
				UntrackScope(scope.Unit);
			}

			job?.Dispose();
		}
	}

	/// <summary>收尾并把最终快照推给 onUpdate（pi 的 finishOutput 也会发最后一次 update）。</summary>
	private static ShellResult CompleteCapture(
		OutputCapture capture,
		int? exitCode,
		bool cancelled,
		bool timedOut,
		Action<ShellSnapshot>? onSnapshot)
	{
		var result = capture.Complete(exitCode, cancelled, timedOut);
		onSnapshot?.Invoke(new ShellSnapshot(
			result.Output,
			result.TotalBytes,
			result.TotalLines,
			result.OutputTruncated,
			result.FullOutputPath,
			result.FullOutputError));
		return result;
	}

	/// <summary>恢复被 <see cref="ProcessStartInfo.StartSuspended"/> 挂起的进程；失败时先清理再抛出。</summary>
	[SupportedOSPlatform("windows")]
	private static void ResumeSuspendedProcess(Process process)
	{
		try
		{
			process.SafeHandle.Resume();
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or ObjectDisposedException)
		{
			KillProcessTree(process);
			throw;
		}
	}

	/// <summary>shell 退出后等待两个管道排空的时间参数。</summary>
	private const int ExitIdleGraceMs = 100;

	/// <summary>后台进程一直有输出时，不无限等待；到上限就停止读取并用已有内容收尾。</summary>
	private const int ExitHardCapMs = 2_000;

	private const int PumpShutdownGraceMs = 2_000;

	private static async Task DrainAfterExitAsync(
		Task pumps,
		OutputCapture capture,
		CancellationTokenSource readCancellation,
		CancellationToken cancellationToken,
		bool hasTimeout)
	{
		var startedAt = Stopwatch.GetTimestamp();
		// pi 的 waitForChildProcess 在 exit 时重新启动 100ms 空闲计时器：
		// 命令静默很久后退出、后台进程紧接着写第一段输出时，不能因为「最后活动在 5 秒前」就立刻收尾。
		var idleSince = Math.Max(capture.LastActivityTicks, startedAt);
		while (!pumps.IsCompleted)
		{
			if (Stopwatch.GetElapsedTime(idleSince).TotalMilliseconds >= ExitIdleGraceMs)
			{
				break;
			}

			// 没有 timeout 时不能让一个永远写输出的后台进程把会话挂死；有 timeout 时
			// 交给 cancellation 收尾；2 秒硬上限会在 timeout 之前把命令误报成成功。
			if (!hasTimeout && Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds >= ExitHardCapMs)
			{
				break;
			}

			// timeout/abort 必须能在后台进程仍写输出时打断收尾。
			await Task.WhenAny(pumps, Task.Delay(25, cancellationToken)).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			idleSince = Math.Max(idleSince, capture.LastActivityTicks);
		}

		readCancellation.Cancel();
		await AwaitPumpsAsync(pumps).ConfigureAwait(false);
	}

	private static async Task DrainAfterCancellationAsync(Task pumps, CancellationTokenSource readCancellation)
	{
		// 进程树刚被杀掉时，管道里可能还有最后一小段输出；只给很短的排空窗口，
		// 然后主动停止读取。被后台进程继承的管道不会因为 shell 退出而关闭，
		// 等它自然 EOF 会把 timeout 拖成 timeout+2s。
		await Task.WhenAny(pumps, Task.Delay(ExitIdleGraceMs)).ConfigureAwait(false);
		readCancellation.Cancel();
		await AwaitPumpsAsync(pumps).ConfigureAwait(false);
	}

	private static async Task AwaitPumpsAsync(Task pumps)
	{
		var completed = await Task.WhenAny(pumps, Task.Delay(PumpShutdownGraceMs)).ConfigureAwait(false);
		if (completed != pumps)
		{
			// 读端不响应取消时也不能把工具挂死；流最后由 using 作用域释放。
			_ = pumps.ContinueWith(
				static task => _ = task.Exception,
				TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
			return;
		}

		try
		{
			await pumps.ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or IOException)
		{
		}
	}

	/// <summary>取消发生时 shell 是否已经退出；超时状态行需要同时报告这个事实。</summary>
	private static (int ExitCode, double Seconds)? DescribeShellExit(Process process, long startedAt, long? exitedAt)
	{
		try
		{
			if (!process.HasExited)
			{
				return null;
			}

			var finishedAt = exitedAt ?? Stopwatch.GetTimestamp();
			return (process.ExitCode, Math.Round(Stopwatch.GetElapsedTime(startedAt, finishedAt).TotalSeconds * 10) / 10);
		}
		catch (InvalidOperationException)
		{
			return null;
		}
	}

	private static async Task PumpAsync(
		Stream stream,
		OutputCapture.OutputChannel channel,
		OutputCapture capture,
		Action<string>? onOutput,
		Action<ShellSnapshot>? onSnapshot,
		Lock updateGate,
		CancellationToken cancellationToken)
	{
		// 每个 pump 一块池化缓冲：小命令每次调用就要两条管道，8192 字节的新数组不值得干等着 GC。
		var buffer = ArrayPool<byte>.Shared.Rent(8192);
		var lastSnapshot = Stopwatch.GetTimestamp();
		try
		{
			while (!cancellationToken.IsCancellationRequested)
			{
				var read = await stream.ReadAsync(buffer.AsMemory(0, 8192), cancellationToken).ConfigureAwait(false);
				if (read <= 0)
				{
					break;
				}

				// onOutput 是行回调，必须在同一条锁里投递，否则 stdout/stderr 的行序会乱。
				lock (updateGate)
				{
					capture.Append(buffer, read, channel, onOutput);
					if (onSnapshot is not null &&
						Stopwatch.GetElapsedTime(lastSnapshot).TotalMilliseconds >= UpdateThrottleMs)
					{
						lastSnapshot = Stopwatch.GetTimestamp();
						onSnapshot(capture.Snapshot());
					}
				}
			}
		}
		catch (OperationCanceledException)
		{
			// 收尾阶段主动停止读取，或进程被杀后管道未关闭。
		}
		catch (ObjectDisposedException)
		{
		}
		catch (IOException)
		{
		}
		finally
		{
			// 不清零：同一块输出的文本还在 _tail 和 string 里，池内残留不会多泄露什么，
			// 每次 memset 8KB 只是白花 CPU。
			ArrayPool<byte>.Shared.Return(buffer);
		}
	}

	/// 读取完整输出文件的头尾窗口，供 codemode structuredContent 使用。
	public sealed record FullOutputRead(string Content, bool Truncated);

	public static FullOutputRead ReadFullOutput(string path, long maxBytes)
	{
		using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
		if (stream.Length <= maxBytes)
		{
			using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
			return new FullOutputRead(reader.ReadToEnd(), Truncated: false);
		}

		var headBytes = (int)Math.Min(int.MaxValue, Math.Max(0, maxBytes / 2));
		var tailBytes = (int)Math.Min(int.MaxValue, Math.Max(0, maxBytes - headBytes));
		var head = new byte[headBytes];
		var tail = new byte[tailBytes];
		stream.ReadExactly(head);
		stream.Seek(-tailBytes, SeekOrigin.End);
		stream.ReadExactly(tail);
		var headRead = head.Length;
		var tailRead = tail.Length;

		// 头部可能停在 UTF-8 多字节序列中间：不 flush 的 Decoder 会扣住未完成的码点，
		// 不像 GetString 那样留下一个替换字符。
		var headDecoder = Encoding.UTF8.GetDecoder();
		var headChars = new char[headDecoder.GetCharCount(head, 0, headRead)];
		headDecoder.GetChars(head, 0, headRead, headChars, 0);
		var headText = new string(headChars);

		// 尾部可能从 UTF-8 续字节中间开始；跳过它，避免产生一个替换字符。
		var tailStart = 0;
		while (tailStart < tailRead && (tail[tailStart] & 0xC0) == 0x80)
		{
			tailStart++;
		}

		var tailText = Encoding.UTF8.GetString(tail, tailStart, tailRead - tailStart);
		var omitted = stream.Length - headRead - (tailRead - tailStart);
		return new FullOutputRead(
			$"{headText}\n\n[... {omitted} bytes omitted ...]\n\n{tailText}",
			Truncated: true);
	}

	public static string WriteFullOutput(string output, string prefix = "pi-bash")
	{
		var path = Path.Combine(
			Path.GetTempPath(),
			$"{prefix}-{Guid.NewGuid().ToString("N")[..12]}.log");

		using var stream = CreatePrivateFile(path);
		var bytes = Encoding.UTF8.GetBytes(output);
		stream.Write(bytes, 0, bytes.Length);
		return path;
	}

	/// <summary>
	/// 完整输出可能包含命令打印的 token、路径或私密数据；Unix 上只给当前用户读写（pi 的 0600 语义）。
	/// </summary>
	internal static FileStream CreatePrivateFile(string path)
	{
		var options = new FileStreamOptions
		{
			Mode = FileMode.CreateNew,
			Access = FileAccess.Write,
			Share = FileShare.Read,
			// 大输出按块写盘时合并系统调用；关闭/释放时的延迟写错误由调用方兜底。
			BufferSize = 64 * 1024,
		};

		if (!OperatingSystem.IsWindows())
		{
			options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
		}

		return new FileStream(path, options);
	}

	public static ShellCommandInfo PowerShellCommand()
	{
		if (!OperatingSystem.IsWindows())
		{
			throw new InvalidOperationException("The powershell tool is only available on Windows.");
		}

		lock (ShellCacheGate)
		{
			if (WindowsPowerShellCache.TryGetValue(string.Empty, out var cached) && ShellPathExists(cached.FileName))
			{
				return cached;
			}

			var resolved = ResolvePowerShellCommand();
			WindowsPowerShellCache[string.Empty] = resolved;
			return resolved;
		}
	}

	private static ShellCommandInfo ResolvePowerShellCommand()
	{
		var shell = FindOnPath("pwsh.exe");
		if (shell is null &&
			Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } programFiles)
		{
			var pwsh7 = Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe");
			if (ShellPathExists(pwsh7))
			{
				shell = pwsh7;
			}
		}

		shell ??= FindOnPath("powershell.exe");
		if (shell is null &&
			Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } systemRoot)
		{
			var windowsPowerShell = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
			if (ShellPathExists(windowsPowerShell))
			{
				shell = windowsPowerShell;
			}
		}

		if (shell is null)
		{
			throw new InvalidOperationException(
				"No PowerShell executable found. Install PowerShell or add powershell.exe/pwsh.exe to PATH.");
		}

		return new ShellCommandInfo(
			shell,
			["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command"],
			CommandFromStdin: false);
	}

	public static ShellCommandInfo ShellCommand(string? shellPath = null)
	{
		var expandedShellPath = shellPath is { Length: > 0 } ? ToolPaths.Expand(shellPath) : null;
		if (OperatingSystem.IsWindows())
		{
			var cacheKey = expandedShellPath ?? string.Empty;
			lock (ShellCacheGate)
			{
				if (WindowsBashCache.TryGetValue(cacheKey, out var cached) && ShellPathExists(cached.FileName))
				{
					return cached;
				}

				var resolved = ResolveBashCommand(expandedShellPath);
				WindowsBashCache[cacheKey] = resolved;
				return resolved;
			}
		}

		if (expandedShellPath is not null)
		{
			if (!ShellPathExists(expandedShellPath))
			{
				throw new InvalidOperationException($"Custom shell path not found: {expandedShellPath}");
			}

			return new ShellCommandInfo(expandedShellPath, ["-c"], CommandFromStdin: false);
		}

		if (ShellPathExists("/bin/bash"))
		{
			return new ShellCommandInfo("/bin/bash", ["-c"], CommandFromStdin: false);
		}

		var bash = FindOnPath("bash");
		return bash is not null
			? new ShellCommandInfo(bash, ["-c"], CommandFromStdin: false)
			: new ShellCommandInfo("sh", ["-c"], CommandFromStdin: false);
	}

	private static ShellCommandInfo ResolveBashCommand(string? shellPath)
	{
		if (shellPath is { Length: > 0 })
		{
			if (!ShellPathExists(shellPath))
			{
				throw new InvalidOperationException($"Custom shell path not found: {shellPath}");
			}

			return BashCommandInfo(shellPath);
		}

		var candidates = new List<string>();
		if (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) is { Length: > 0 } programFiles)
		{
			candidates.Add(Path.Combine(programFiles, "Git", "bin", "bash.exe"));
		}

		if (Environment.GetEnvironmentVariable("ProgramFiles(x86)") is { Length: > 0 } programFilesX86)
		{
			candidates.Add(Path.Combine(programFilesX86, "Git", "bin", "bash.exe"));
		}

		foreach (var candidate in candidates)
		{
			if (ShellPathExists(candidate))
			{
				return BashCommandInfo(candidate);
			}
		}

		// Git 自己知道装在哪（git var GIT_SHELL_PATH，Git 2.47+），非标准目录也能找到；
		// 必须排在通用 bash.exe 查找前面，否则通常先撞上 System32 里的 WSL 启动器。
		var gitBash = FindGitBashOfGitOnPath();
		if (gitBash is not null)
		{
			return BashCommandInfo(gitBash);
		}

		var bashOnPath = FindOnPath("bash.exe");
		if (bashOnPath is not null)
		{
			return BashCommandInfo(bashOnPath);
		}

		throw new InvalidOperationException(
			$"No bash shell found. Options:\n" +
			$"  1. Install Git for Windows: https://git-scm.com/download/win\n" +
			$"  2. Add your bash to PATH (Cygwin, MSYS2, etc.)\n" +
			$"  3. Set shellPath in settings.json\n\n" +
			$"Searched Git Bash in:\n{string.Join("\n", candidates.Select(static path => $"  {path}"))}\n" +
			"  the Git for Windows installation of git.exe on PATH");
	}

	private const string GitForWindowsShellSuffix = @"usr\bin\sh.exe";

	/// <summary>Git for Windows 把 git.exe 放在任意目录时，通过 git 自身的 GIT_SHELL_PATH 找到同根目录的 bin\bash.exe。</summary>
	private static string? FindGitBashOfGitOnPath()
	{
		var git = FindOnPath("git.exe");
		if (git is null)
		{
			return null;
		}

		try
		{
			var startInfo = new ProcessStartInfo
			{
				FileName = git,
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			startInfo.ArgumentList.Add("var");
			startInfo.ArgumentList.Add("GIT_SHELL_PATH");

			// 超时与输出捕获都交给 RunAndCaptureText，避免 WaitForExit 超时后留下未完成的读取任务。
			var output = Process.RunAndCaptureText(startInfo, TimeSpan.FromMilliseconds(LookupTimeoutMs));
			if (output.ExitStatus.ExitCode != 0)
			{
				return null;
			}

			var gitShell = Path.GetFullPath(output.StandardOutput.Trim());
			if (!gitShell.EndsWith($"\\{GitForWindowsShellSuffix}", StringComparison.OrdinalIgnoreCase))
			{
				return null;
			}

			var root = gitShell[..^GitForWindowsShellSuffix.Length];
			var bash = Path.Combine(root, "bin", "bash.exe");
			return ShellPathExists(bash) ? bash : null;
		}
		catch (Exception exception) when (exception is TimeoutException or System.ComponentModel.Win32Exception or
			InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
			return null;
		}
	}

	/// <summary>
	/// 用属性查询判断文件是否存在。Store (MSIX) 的应用执行别名是 reparse point，
	/// <see cref="File.Exists(string)"/> 会对未落盘的链接返回 false。
	/// </summary>
	private static bool ShellPathExists(string path)
	{
		try
		{
			_ = File.GetAttributes(path);
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or
			NotSupportedException or System.Security.SecurityException)
		{
			return false;
		}
	}

	internal static bool IsWindowsBashPath(string path)
	{
		// Windows 上按 pi 的 win32.normalize 规范掉重复分隔符与 ..，避免路径变体绕过 WindowsApps 排除。
		var normalized = (OperatingSystem.IsWindows() ? Path.GetFullPath(path) : path)
			.Replace('/', '\\')
			.ToLowerInvariant();
		var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
		if (segments.Length == 0)
		{
			return false;
		}

		var name = segments[^1];
		return (name == "bash.exe" || name == "bash") &&
			!segments.Contains("windowsapps");
	}

	private static ShellCommandInfo BashCommandInfo(string shell)
	{
		// 旧版 WSL 的 System32\bash.exe 不把 -c 当命令参数，pi 通过 stdin 传脚本。
		var normalized = Path.GetFullPath(shell).ToLowerInvariant();
		var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
		var legacyWsl = systemRoot is { Length: > 0 }
			? IsLegacyWslPath(normalized, systemRoot)
			: normalized.EndsWith(@"\windows\system32\bash.exe", StringComparison.Ordinal) ||
				normalized.EndsWith(@"\windows\sysnative\bash.exe", StringComparison.Ordinal);

		if (legacyWsl)
		{
			return new ShellCommandInfo(shell, ["-s"], CommandFromStdin: true);
		}

		// Cygwin 运行时从 argv 取命令会截断约 8 KB 后的引号参数，还会在换行处拆开参数。
		// 命令整体放进环境变量传；WindowsApps 下的是 WSL 启动器，收不到 Windows 环境变量。
		if (OperatingSystem.IsWindows() && IsWindowsBashPath(shell))
		{
			return new ShellCommandInfo(shell, ["-c", WindowsEnvCommandRunner], CommandFromStdin: false)
			{
				Transport = ShellCommandTransport.Environment,
			};
		}

		return new ShellCommandInfo(shell, ["-c"], CommandFromStdin: false);
	}

	/// <summary>拼 PowerShell 命令：UTF-8 输出编码前缀 + 命令 + 条件退出码后缀。</summary>
	internal static string PreparePowerShellCommand(string command, string shellFileName)
	{
		// 末尾是反引号时命令会把后缀续行，保持原样。
		var normalized = shellFileName.Replace('/', '\\');
		var name = normalized[(normalized.LastIndexOf('\\') + 1)..];
		var suffix = string.Equals(name, "powershell.exe", StringComparison.OrdinalIgnoreCase) &&
			!command.EndsWith('`')
			? WindowsPowerShellExitSuffix
			: string.Empty;
		return $"{Utf8OutputPrefix}{command}{suffix}";
	}

	internal static void AddPowerShellEnvironment(IDictionary<string, string?> environment)
	{
		// pwsh 每次启动都花约 25ms 上报遥测；用户或扩展显式设置的值保留。
		foreach (var key in environment.Keys)
		{
			if (string.Equals(key, "POWERSHELL_TELEMETRY_OPTOUT", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}
		}

		environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
	}

	private static bool IsLegacyWslPath(string normalizedPath, string systemRoot)
	{
		if (!Path.IsPathFullyQualified(systemRoot))
		{
			return false;
		}

		return Path.GetFullPath(Path.Combine(systemRoot, "System32", "bash.exe")).ToLowerInvariant() == normalizedPath ||
			Path.GetFullPath(Path.Combine(systemRoot, "Sysnative", "bash.exe")).ToLowerInvariant() == normalizedPath;
	}

	private static void AddAgentBinToPath(ProcessStartInfo startInfo)
	{
		var binDir = Path.Combine(SessionPaths.GetAgentDir(), "bin");
		var pathKey = startInfo.Environment.Keys.FirstOrDefault(
			static key => string.Equals(key, "PATH", StringComparison.OrdinalIgnoreCase)) ?? "PATH";
		var current = startInfo.Environment.TryGetValue(pathKey, out var value) ? value ?? string.Empty : string.Empty;
		var entries = current.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
		if (entries.Any(entry => string.Equals(entry, binDir, StringComparison.OrdinalIgnoreCase)))
		{
			return;
		}

		startInfo.Environment[pathKey] = string.Join(Path.PathSeparator, [binDir, .. entries]);
	}

	private const int SigKill = 9;

	/// <summary>macOS 的 SIGSTOP 是 17，Linux 是 19（pi 在 macOS 上先 STOP 再 KILL，避免子进程唤醒 shell 继续执行）。</summary>
	private static int SigStop => OperatingSystem.IsMacOS() ? 17 : 19;

	[LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
	private static partial int SysKill(int pid, int signal);
	/// <summary>取消/超时：先整树杀（立即），scope 再收被 reparent 或自己 setsid 的后代。</summary>
	private static void TryKill(Process process, LinuxCommandScope? scope, WindowsJobObject? job, int? processGroupId)
	{
		if (job is not null && job.Terminate())
		{
			return;
		}

		if (processGroupId is { } group && TryKillProcessGroup(group))
		{
			return;
		}

		if (OperatingSystem.IsWindows() && TryTaskKill(process))
		{
			return;
		}

		KillProcessTree(process);

		if (scope is not null)
		{
			scope.Kill();
		}
	}

	private static void KillProcessTree(Process process)
	{
		try
		{
			if (!process.HasExited)
			{
				process.Kill(entireProcessTree: true);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or
			System.ComponentModel.Win32Exception or UnauthorizedAccessException or AggregateException)
		{
			// 进程刚好退出、没有权限杀某个后代，或平台不支持整树杀进程。
			// 清理是尽力而为：不能因为杀不掉后台进程把已经拿到的输出丢掉。
		}
	}

	/// <summary>命令正常结束后的收尾：只杀容器里剩下的成员，shell 自己已经退出。</summary>
	private static void KillLeftovers(LinuxCommandScope? scope, WindowsJobObject? job, int? processGroupId)
	{
		if (scope is not null)
		{
			scope.Kill();
			return;
		}

		if (job is not null)
		{
			// Terminate 对两种 Job 都管用：设了 KILL_ON_JOB_CLOSE 时与关句柄等价，
			// 没设时也只有它能收掉存量进程。句柄仍由 finally 的 Dispose 关。
			_ = job.Terminate();
			return;
		}

		if (processGroupId is { } group)
		{
			_ = TryKillProcessGroup(group);
		}
	}

	private static bool TryKillProcessGroup(int groupId)
	{
		if (OperatingSystem.IsWindows() || groupId <= 0)
		{
			return false;
		}

		try
		{
			if (OperatingSystem.IsMacOS())
			{
				_ = SysKill(-groupId, SigStop);
			}

			return SysKill(-groupId, SigKill) == 0;
		}
		catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
		{
			return false;
		}
	}

	/// <summary>Windows 上用 System32 的 taskkill /F /T，避免 PATH 里的同名程序（pi 的同款修复）。</summary>
	private static bool TryTaskKill(Process process)
	{
		if (!OperatingSystem.IsWindows())
		{
			return false;
		}

		var systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
		var executable = string.IsNullOrEmpty(systemRoot)
			? "taskkill.exe"
			: Path.Combine(systemRoot, "System32", "taskkill.exe");

		try
		{
			var startInfo = new ProcessStartInfo
			{
				FileName = executable,
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			startInfo.ArgumentList.Add("/F");
			startInfo.ArgumentList.Add("/T");
			startInfo.ArgumentList.Add("/PID");
			startInfo.ArgumentList.Add(process.Id.ToString(CultureInfo.InvariantCulture));

			var output = Process.RunAndCaptureText(startInfo, TimeSpan.FromMilliseconds(LookupTimeoutMs));
			return output.ExitStatus.ExitCode == 0;
		}
		catch (Exception exception) when (exception is TimeoutException or System.ComponentModel.Win32Exception or
			InvalidOperationException or IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static string? ResolveSetsid()
	{
		if (OperatingSystem.IsWindows())
		{
			return null;
		}

		lock (GroupGate)
		{
			if (_setsidResolved)
			{
				return _setsidPath;
			}

			_setsidResolved = true;
			foreach (var candidate in new[] { "/usr/bin/setsid", "/bin/setsid", "/usr/local/bin/setsid" })
			{
				if (IsExecutable(candidate))
				{
					_setsidPath = candidate;
					return _setsidPath;
				}
			}

			var onPath = FindOnPath("setsid");
			if (onPath is not null && IsExecutable(onPath))
			{
				_setsidPath = onPath;
			}

			return _setsidPath;
		}
	}

	private static bool IsExecutable(string path)
	{
		try
		{
			if (OperatingSystem.IsWindows())
			{
				return ShellPathExists(path);
			}

			// Unix 上 GetUnixFileMode 本身就要求文件存在；没有执行位的候选项直接跳过，
			// 只有带执行位的才再看是不是目录，省掉常见路径上的一次 stat。
			var mode = File.GetUnixFileMode(path);
			if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
			{
				return false;
			}

			return (File.GetAttributes(path) & FileAttributes.Directory) == 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
		{
			return false;
		}
	}

	private static void TrackProcessGroup(int groupId)
	{
		lock (GroupGate)
		{
			ActiveGroups.Add(groupId);
		}
	}

	private static void UntrackProcessGroup(int groupId)
	{
		lock (GroupGate)
		{
			ActiveGroups.Remove(groupId);
		}
	}

	private static void TrackScope(string unit)
	{
		lock (GroupGate)
		{
			ActiveScopes.Add(unit);
		}
	}

	private static void UntrackScope(string unit)
	{
		lock (GroupGate)
		{
			ActiveScopes.Remove(unit);
		}
	}

	private static void KillActiveContainers()
	{
		int[] groups;
		string[] scopes;
		lock (GroupGate)
		{
			groups = [.. ActiveGroups];
			scopes = [.. ActiveScopes];
			ActiveGroups.Clear();
			ActiveScopes.Clear();
		}

		foreach (var group in groups)
		{
			TryKillProcessGroup(group);
		}

		foreach (var unit in scopes)
		{
			LinuxCommandScope.KillUnit(unit, LinuxCommandScope.ShutdownTimeoutMs);
		}

		// Windows 的 Job 不进上面两张表：关掉关闭清理后句柄一关就脱手，正在跑的调用在这里补。
		WindowsJobObject.KillActive();
	}

	internal static string? FindOnPath(string executable)
	{
		// Windows 上不能只靠 File.Exists：Store 版 bash/pwsh 是 reparse point，
		// 而且安装目录不一定在 PATH 的普通目录项里。与 pi 一样问 where。
		if (OperatingSystem.IsWindows())
		{
			return FindOnWindowsPath(executable);
		}

		var path = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(path))
		{
			return null;
		}

		foreach (var directory in path.Split(Path.PathSeparator))
		{
			if (directory.Length == 0)
			{
				continue;
			}

			var candidate = Path.Combine(directory, executable);
			if (IsExecutable(candidate))
			{
				return candidate;
			}
		}

		return null;
	}

	private const int LookupTimeoutMs = 5_000;

	private static string? FindOnWindowsPath(string executable)
	{
		try
		{
			var startInfo = new ProcessStartInfo
			{
				FileName = "where.exe",
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
			};
			startInfo.ArgumentList.Add(executable);

			// .NET 11 的 RunAndCaptureText 带超时并等待读取完成；手写 WaitForExit 会
			// 在先同步 ReadToEnd 时被卡住的 where 永久阻塞。
			var output = Process.RunAndCaptureText(startInfo, TimeSpan.FromMilliseconds(LookupTimeoutMs));
			if (output.ExitStatus.ExitCode != 0)
			{
				return null;
			}

			foreach (var line in output.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				// where 只返回存在的可执行文件；不要再 stat，Store 版 bash/pwsh 的 reparse point
				// 会让 File.Exists 误判为不存在（pi 为避免 Node existsSync 的同一个坑）。
				if (line.Length > 0)
				{
					return line;
				}
			}
		}
		catch (Exception exception) when (exception is TimeoutException or System.ComponentModel.Win32Exception or
			InvalidOperationException or IOException or UnauthorizedAccessException)
		{
			// where 不可用或进程启动失败：继续按 PATH 的普通目录查找。
		}

		var path = Environment.GetEnvironmentVariable("PATH");
		if (string.IsNullOrEmpty(path))
		{
			return null;
		}

		foreach (var directory in path.Split(Path.PathSeparator))
		{
			if (directory.Length == 0)
			{
				continue;
			}

			var candidate = Path.Combine(directory, executable);
			if (ShellPathExists(candidate))
			{
				return candidate;
			}
		}

		return null;
	}

	/// 只保留尾部窗口的累计器。超过窗口时先确保此前的内容已经写进临时文件，
	/// 再按行边界裁掉前半段；之后的输出同时写文件与窗口。
	/// 所有进入累计器的文本都先经过 <see cref="ShellTextSanitizer"/>，
	/// 这样模型上下文、会话文件和 UI 都不会收到 NUL/ANSI 这类会破坏协议或渲染的内容。
	private sealed class OutputCapture : IDisposable
	{
		/// pi 的 OutputAccumulator 用 2 * maxBytes 作为滚动窗口；单行超长时保留尾部片段。
		private const long MaxBytes = Truncate.DefaultMaxBytes;
		private const int MaxLines = Truncate.DefaultMaxLines;
		private const long MaxRollingBytes = MaxBytes * 2;

		private readonly string _prefix;
		private readonly bool _stripCarriageReturns;
		private readonly Lock _gate = new();
		/// <summary>stdout / stderr 各用一条 decoder：半字符跨块时不能被另一条流的字节接上。</summary>
		public enum OutputChannel
		{
			Stdout,
			Stderr,
		}

		private readonly Decoder _stdoutDecoder = Encoding.UTF8.GetDecoder();
		private readonly Decoder _stderrDecoder = Encoding.UTF8.GetDecoder();
		// 分块保存尾部窗口：裁剪时从前整块丢弃，只对跨阈值的那块按 UTF-8 边界切。
		// 每块记录其 UTF-8 字节数，避免裁剪时把整个窗口重新编码/解码。
		private readonly List<TailChunk> _tail = [];
		private readonly List<byte[]> _pendingBytes = [];
		private FileStream? _file;
		private string? _path;
		private bool _fileUnavailable;
		private string? _fileError;
		private bool _closed;
		private bool _tailTruncated;
		private bool _tailStartsAtLineBoundary = true;
		private long _tailBytes;
		private long _totalTextBytes;
		private int _completedLines;
		private int _totalLines;
		private bool _hasOpenLine;
		private string _pendingAnsi = string.Empty;
		private long _lastActivityTicks = Stopwatch.GetTimestamp();
		private Action<string>? _onOutput;

		public OutputCapture(string prefix, bool stripCarriageReturns)
		{
			_prefix = prefix;
			_stripCarriageReturns = stripCarriageReturns;
		}

		/// <summary>最近一次收到管道数据的时间戳。shell 退出后用它判断后台进程是否还在写。</summary>
		public long LastActivityTicks => Interlocked.Read(ref _lastActivityTicks);

		public void Append(byte[] buffer, int length, OutputChannel channel, Action<string>? onOutput)
		{
			if (length == 0)
			{
				return;
			}

			lock (_gate)
			{
				if (_closed)
				{
					return;
				}

				if (onOutput is not null)
				{
					_onOutput = onOutput;
				}

				Interlocked.Exchange(ref _lastActivityTicks, Stopwatch.GetTimestamp());

				var text = DecodeAndSanitizeLocked(buffer, length, channel);
				if (text.Length > 0)
				{
					AppendTextLocked(text, onOutput);
				}

				if (ShouldUseTempFile())
				{
					EnsureFileLocked();
				}
			}
		}

		public ShellSnapshot Snapshot()
		{
			lock (_gate)
			{
				var content = SnapshotTextLocked();
				return new ShellSnapshot(
					content,
					_totalTextBytes,
					_totalLines,
					_tailTruncated,
					_file is not null && !_fileUnavailable ? _path : null,
					_fileError);
			}
		}

		public ShellResult Complete(int? exitCode, bool cancelled, bool timedOut)
		{
			lock (_gate)
			{
				if (!_closed)
				{
					FlushDecodersLocked();
					if (ShouldUseTempFile())
					{
						EnsureFileLocked();
					}
				}

				_closed = true;
				CloseFileLocked();

				return new ShellResult(SnapshotTextLocked(), exitCode, cancelled)
				{
					FullOutputPath = !_fileUnavailable ? _path : null,
					FullOutputError = _fileError,
					TotalBytes = _totalTextBytes,
					TotalLines = _totalLines,
					OutputTruncated = _tailTruncated,
					TimedOut = timedOut,
				};
			}
		}

		private readonly record struct TailChunk(string Text, long Bytes);

		private string SnapshotTextLocked()
		{
			string content;
			if (_tail.Count == 0)
			{
				content = string.Empty;
			}
			else if (_tail.Count == 1)
			{
				content = _tail[0].Text;
			}
			else
			{
				var totalChars = 0;
				foreach (var chunk in _tail)
				{
					totalChars += chunk.Text.Length;
				}

				content = string.Create(totalChars, _tail, static (chars, chunks) =>
				{
					var offset = 0;
					foreach (var chunk in chunks)
					{
						chunk.Text.AsSpan().CopyTo(chars[offset..]);
						offset += chunk.Text.Length;
					}
				});
			}

			if (!_tailStartsAtLineBoundary)
			{
				var newline = content.IndexOf('\n');
				if (newline >= 0)
				{
					content = content[(newline + 1)..];
				}
			}

			return content;
		}

		private string DecodeAndSanitizeLocked(byte[] buffer, int length, OutputChannel channel)
		{
			var decoder = channel == OutputChannel.Stdout ? _stdoutDecoder : _stderrDecoder;
			var charCount = decoder.GetCharCount(buffer.AsSpan(0, length), flush: false);
			if (charCount == 0)
			{
				// GetCharCount 不会把没走完的 UTF-8 序列存进 decoder；要再调一次 GetChars
				// （目标为空）才会把尾字节留到下一块，否则跨块的字符会变成 U+FFFD。
				_ = decoder.GetChars(buffer.AsSpan(0, length), Span<char>.Empty, flush: false);
				return string.Empty;
			}

			// 直接解到 string 的缓冲区：8KB 一块的 char[] 拷贝加上 ToArray，会把整段输出
			// 放大成两倍以上的垃圾。
			var text = string.Create(
				charCount,
				(Decoder: decoder, Buffer: buffer, Length: length),
				static (chars, state) => state.Decoder.GetChars(state.Buffer.AsSpan(0, state.Length), chars, flush: false));
			return SanitizeWithPendingAnsiLocked(text);
		}

		private string SanitizeWithPendingAnsiLocked(string text)
		{
			if (text.Length == 0 && _pendingAnsi.Length == 0)
			{
				return string.Empty;
			}

			var combined = _pendingAnsi.Length == 0 ? text : _pendingAnsi + text;
			var (complete, pending) = ShellTextSanitizer.SplitIncompleteAnsiSuffix(combined);
			_pendingAnsi = pending;
			var sanitized = ShellTextSanitizer.Sanitize(complete);
			return _stripCarriageReturns && sanitized.Contains('\r')
				? sanitized.Replace("\r", string.Empty)
				: sanitized;
		}

		private void FlushDecodersLocked()
		{
			FlushDecoderLocked(_stdoutDecoder);
			FlushDecoderLocked(_stderrDecoder);

			// 输出在半个转义序列里结束：ESC 本身会被控制字符清洗掉，余下可见字符保留。
			if (_pendingAnsi.Length > 0)
			{
				var rest = ShellTextSanitizer.Sanitize(_pendingAnsi);
				_pendingAnsi = string.Empty;
				if (_stripCarriageReturns && rest.Contains('\r'))
				{
					rest = rest.Replace("\r", string.Empty);
				}
				if (rest.Length > 0)
				{
					AppendTextLocked(rest, _onOutput);
				}
			}
		}

		private void FlushDecoderLocked(Decoder decoder)
		{
			Span<char> chars = stackalloc char[4];
			var count = decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, flush: true);
			var flushed = count > 0 ? new string(chars[..count]) : string.Empty;
			var text = SanitizeWithPendingAnsiLocked(flushed);
			if (text.Length > 0)
			{
				AppendTextLocked(text, _onOutput);
			}
		}

		private void AppendTextLocked(string text, Action<string>? onOutput)
		{
			if (text.Length == 0)
			{
				return;
			}

			long byteCount;
			if (_file is not null)
			{
				// 写盘时直接拿到编码后的字节数，不用再单独 GetByteCount 扫一遍。
				byteCount = WriteToFileLocked(text);
			}
			else if (!_fileUnavailable)
			{
				// 输出还没超过阈值，文件没建：先攒原始字节，EnsureFileLocked 时一次写进去。
				var pending = Encoding.UTF8.GetBytes(text);
				byteCount = pending.Length;
				_pendingBytes.Add(pending);
			}
			else
			{
				// 临时文件不可写：只维护字节数，不再攒内容（会把内存重新拖爆）。
				byteCount = Encoding.UTF8.GetByteCount(text);
			}

			_totalTextBytes += byteCount;

			_tail.Add(new TailChunk(text, byteCount));
			_tailBytes += byteCount;

			var span = text.AsSpan();
			// 构建日志这类大输出每块都要数换行；Count/LastIndexOf 走向量化路径，
			// 比逐字符分支快一个数量级。
			var newlines = span.Count('\n');
			var lastNewline = newlines > 0 ? span.LastIndexOf('\n') : -1;

			if (newlines == 0)
			{
				_hasOpenLine = true;
			}
			else
			{
				_completedLines += newlines;
				_hasOpenLine = lastNewline + 1 < text.Length;
			}

			_totalLines = _completedLines + (_hasOpenLine ? 1 : 0);

			if (_tailBytes > MaxRollingBytes * 2)
			{
				TrimTailLocked();
			}

			// 流式回调按清洗后的文本 chunk 投递（与 pi 的 onChunk/delta 语义一致）。
			// 仍在 _gate 内，保证 stdout/stderr 的 chunk 顺序。
			onOutput?.Invoke(text);
		}

		private void TrimTailLocked()
		{
			if (_tailBytes <= MaxRollingBytes || _tail.Count == 0)
			{
				return;
			}

			// 窗口每满 2× 才裁一次，大输出（grep -r、构建日志）会反复进来。
			// 从前面整块丢弃，只有跨阈值的那块才按 UTF-8 字符边界切。
			var remaining = _tailBytes;
			var dropCount = 0;
			bool? boundaryFromDropped = null;
			while (dropCount < _tail.Count - 1 && remaining - _tail[dropCount].Bytes >= MaxRollingBytes)
			{
				var dropped = _tail[dropCount];
				remaining -= dropped.Bytes;
				boundaryFromDropped = dropped.Text[^1] == '\n';
				dropCount++;
			}

			if (dropCount > 0)
			{
				_tail.RemoveRange(0, dropCount);
			}

			if (remaining > MaxRollingBytes)
			{
				var first = _tail[0];
				var excess = remaining - MaxRollingBytes;
				var span = first.Text.AsSpan();
				long droppedBytes = 0;
				var charIndex = 0;
				var previousWasNewline = boundaryFromDropped ?? _tailStartsAtLineBoundary;
				while (charIndex < span.Length && droppedBytes < excess)
				{
					var (byteCount, charCount) = Utf8CharLength(span, charIndex);
					droppedBytes += byteCount;
					previousWasNewline = span[charIndex + charCount - 1] == '\n';
					charIndex += charCount;
				}

				remaining -= droppedBytes;
				if (charIndex >= first.Text.Length)
				{
					_tail.RemoveAt(0);
				}
				else if (charIndex > 0)
				{
					_tail[0] = new TailChunk(first.Text[charIndex..], first.Bytes - droppedBytes);
				}

				_tailStartsAtLineBoundary = previousWasNewline;
			}
			else
			{
				_tailStartsAtLineBoundary = boundaryFromDropped ?? _tailStartsAtLineBoundary;
			}

			_tailBytes = remaining;
			_tailTruncated = true;
		}

		private static (int Bytes, int Chars) Utf8CharLength(ReadOnlySpan<char> span, int index)
		{
			var c = span[index];
			if (c < 0x80)
			{
				return (1, 1);
			}

			if (c < 0x800)
			{
				return (2, 1);
			}

			if (char.IsHighSurrogate(c) && index + 1 < span.Length && char.IsLowSurrogate(span[index + 1]))
			{
				return (4, 2);
			}

			// 未配对代理项被 UTF-8 编码器替换为 U+FFFD（3 字节）。
			return (3, 1);
		}

		private bool ShouldUseTempFile() => _totalTextBytes > MaxBytes || _totalLines > MaxLines;

		private void EnsureFileLocked()
		{
			if (_file is not null || _fileUnavailable)
			{
				return;
			}

			try
			{
				_path = Path.Combine(
					Path.GetTempPath(),
					$"{_prefix}-{Guid.NewGuid().ToString("N")[..12]}.log");
				_file = CreatePrivateFile(_path);
				foreach (var chunk in _pendingBytes)
				{
					_file.Write(chunk, 0, chunk.Length);
				}

				_pendingBytes.Clear();
				_file.Flush();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				// 临时目录不可写：退化成只有尾部窗口，不让 shell 因为落盘失败而失败。
				_pendingBytes.Clear();
				_fileUnavailable = true;
				_fileError = exception.Message;
				DiscardFileLocked();
			}
		}

		/// <summary>关闭文件并释放资源；关闭时的延迟写入失败同样按落盘失败处理（pi #12452）。</summary>
		private void CloseFileLocked()
		{
			var file = _file;
			_file = null;
			if (file is null)
			{
				return;
			}

			try
			{
				file.Dispose();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				_fileUnavailable = true;
				_fileError = exception.Message;
				DeletePartialFileLocked();
			}
		}

		/// <summary>丢弃失败的文件流与残留文件；清理本身不再抛异常。</summary>
		private void DiscardFileLocked()
		{
			var file = _file;
			_file = null;
			if (file is not null)
			{
				try
				{
					file.Dispose();
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
				}
			}

			DeletePartialFileLocked();
		}

		private void DeletePartialFileLocked()
		{
			if (_path is null)
			{
				return;
			}

			try
			{
				File.Delete(_path);
			}
			catch (Exception cleaned) when (cleaned is IOException or UnauthorizedAccessException)
			{
			}

			_path = null;
		}

		private int WriteToFileLocked(string text)
		{
			var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(text.Length));
			try
			{
				var written = Encoding.UTF8.GetBytes(text, buffer);
				try
				{
					_file!.Write(buffer.AsSpan(0, written));
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
					// 写到一半失败：完整输出已经不可信，删掉残留文件，之后只保留内存窗口。
					// 字节数照旧算：文本已经产生了，TotalBytes 不能因为落盘失败变小。
					_pendingBytes.Clear();
					_fileUnavailable = true;
					_fileError = exception.Message;
					DiscardFileLocked();
				}

				return written;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}

		public void Dispose()
		{
			lock (_gate)
			{
				_closed = true;
				try
				{
					CloseFileLocked();
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
				{
				}
			}
		}
	}

}

using System.Diagnostics;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.Ai;

namespace PiWeft.Mcp;

public sealed class McpProcess : IAsyncDisposable
{
	private readonly Process _process;

	// 宿主没走到 Dispose 就退出时（异常、强杀信号之外的退出路径），MCP 子进程会留在后台。
	// 进程表按 pid 记录，ProcessExit 里同步整树杀掉；Windows 的父子进程关系在父进程退出后就查不到了。
	private static readonly Lock LiveProcessGate = new();
	private static readonly HashSet<int> LiveProcesses = [];
	private static bool _exitHookInstalled;

	private static void TrackProcess(Process process)
	{
		try
		{
			lock (LiveProcessGate)
			{
				if (LiveProcesses.Add(process.Id) && !_exitHookInstalled)
				{
					_exitHookInstalled = true;
					AppDomain.CurrentDomain.ProcessExit += static (_, _) => KillLiveProcesses();
				}
			}
		}
		catch (InvalidOperationException)
		{
			// 进程在拿到 pid 前已经退出。
		}
	}

	private static void UntrackProcess(Process process)
	{
		try
		{
			lock (LiveProcessGate)
			{
				LiveProcesses.Remove(process.Id);
			}
		}
		catch (InvalidOperationException)
		{
			// 同上。
		}
	}

	private static void KillLiveProcesses()
	{
		int[] pids;
		lock (LiveProcessGate)
		{
			pids = [.. LiveProcesses];
			LiveProcesses.Clear();
		}

		foreach (var pid in pids)
		{
			// .NET 11：进程已退出时返回 false，不用异常做常规分支。
			if (!Process.TryGetProcessById(pid, out var process))
			{
				continue;
			}

			using (process)
			{
				try
				{
					if (!process.HasExited)
					{
						process.Kill(entireProcessTree: true);
					}
				}
				catch (Exception ex) when (ex is InvalidOperationException
					or NotSupportedException or System.ComponentModel.Win32Exception)
				{
					// 已经退出，或平台不支持整树杀进程。
				}
			}
		}
	}

	private McpProcess(Process process, McpClient client, McpServerConfig config)
	{
		_process = process;
		Client = client;
		Config = config;
	}

	public McpClient Client { get; }

	public McpServerConfig Config { get; }

	public static Task<McpProcess> StartAsync(McpServerConfig config, CancellationToken cancellationToken) =>
		StartAsync(config, config.Protocol, cancellationToken);

	/// <param name="protocol">连接用的协议：<c>auto</c> 先 initialize；<c>2026-07-28</c> 直接 server/discover。</param>
	public static async Task<McpProcess> StartAsync(
		McpServerConfig config,
		string? protocol,
		CancellationToken cancellationToken)
	{
		if (!config.IsStdio)
		{
			throw new InvalidOperationException($"MCP server '{config.Name}' has no command to start");
		}

		// 图形外壳启动时进程只继承最小 PATH：把登录 shell PATH 与常见目录补进来，并把命令
		// 解析成绝对路径，否则 `"command": "node"` 会以 ENOENT 失败（见 McpLaunchEnvironment）。
		var (fileName, path) = await McpLaunchEnvironment.PrepareAsync(config.Command!).ConfigureAwait(false);

		var startInfo = new ProcessStartInfo
		{
			FileName = fileName,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};

		foreach (var argument in config.Arguments)
		{
			startInfo.ArgumentList.Add(argument);
		}

		// 服务器自己也常要拉起 node/npx 子进程，PATH 必须传给子进程。
		startInfo.Environment["PATH"] = path;
		startInfo.Environment["MCP_CLIENT"] = "PiWeft";
		foreach (var (name, value) in config.Env ?? new Dictionary<string, string>())
		{
			startInfo.Environment[name] = value;
		}

		if (config.Cwd is { Length: > 0 } cwd)
		{
			startInfo.WorkingDirectory = Path.IsPathRooted(cwd) ? cwd : Path.GetFullPath(cwd);
		}

		var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };

		if (!process.Start())
		{
			throw new InvalidOperationException($"Failed to start MCP server '{config.Name}' ({config.Command})");
		}

		TrackProcess(process);

		// 持续读取 stderr，避免话多的服务器写满管道而阻塞；同时留一份有界摘要。
		// 进程异常退出时，挂起请求能带上退出码与最后几行 stderr，不只一句
		// "connection closed"（见 McpClient.ClosureDiagnostics）。
		var stderrTail = new StderrTail(capacity: 4000);
		var exitDetail = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		_ = Task.Run(async () =>
		{
			try
			{
				while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
				{
					stderrTail.Append(line);
				}
			}
			catch (Exception)
			{
				// 进程已退出。
			}

			try
			{
				using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
			}
			catch (Exception)
			{
				// 等不到退出码就用已知信息：进程退出（stderr 已关闭）这一事实本身仍然有用。
			}

			string detail;
			try
			{
				detail = process.HasExited
					? $"process exited with code {process.ExitCode}"
					: "process exited";
			}
			catch (Exception)
			{
				detail = "process exited";
			}

			var tail = stderrTail.ToString();
			exitDetail.TrySetResult(tail.Length > 0 ? $"{detail}: {tail}" : detail);
		});

		McpClient client;
		try
		{
			using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			handshake.CancelAfter(config.TimeoutSpan);
			try
			{
				client = await McpClient.ConnectAsync(
					process.StandardOutput.BaseStream,
					process.StandardInput.BaseStream,
					handshake.Token,
					protocol: protocol).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				throw new TimeoutException(
					$"MCP server '{config.Name}' did not finish the handshake within {config.TimeoutSpan.TotalSeconds:0.#}s");
			}
		}
		catch (Exception exception)
		{
			// 握手失败时尽量带上退出码与 stderr 摘要：正在崩溃的进程几乎都已退出，短等一拍即可；
			// 还活着的服务器按失败原因处理（超时/协议错误），杀掉后不猜退出码。
			var detail = await ExitDetailAsync(process, stderrTail, wait: TimeSpan.FromMilliseconds(500))
				.ConfigureAwait(false);

			// 握手失败要杀掉已拉起的进程，否则它一直挂着，占住内存与管道。
			try
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
			}
			catch (Exception killException) when (killException is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
			{
				// 进程已经退出，或平台不支持整树杀进程。
			}

			UntrackProcess(process);
			process.Dispose();

			if (detail.Length > 0 && exception is IOException closed)
			{
				throw new IOException($"{closed.Message} ({detail})", closed);
			}

			throw;
		}

		// 进程退出后把退出码与 stderr 摘要挂到客户端上：握手期间或会话中途崩溃的
		// 挂起请求都能带上原因。
		_ = exitDetail.Task.ContinueWith(
			static (task, state) => ((McpClient)state!).ClosureDiagnostics = task.Result,
			client,
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);

		client.ConfiguredServerName = config.Name;
		return new McpProcess(process, client, config);
	}

	/// 汇总服务器进程的退出诊断：退出码与 stderr 尾部。先给正在退出的进程一小段时间，
	/// 超时按仍存活处理；两者都拿不到就返回空串，调用方沿用原始错误。
	private static async Task<string> ExitDetailAsync(Process process, StderrTail stderrTail, TimeSpan wait)
	{
		try
		{
			using var timeout = new CancellationTokenSource(wait);
			await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// 没等到退出就按仍存活处理，不猜退出码。
		}

		string? code = null;
		try
		{
			if (process.HasExited)
			{
				code = $"process exited with code {process.ExitCode}";
			}
		}
		catch (Exception)
		{
			// 退出码拿不到就只报 stderr。
		}

		var tail = stderrTail.ToString();
		return (code, tail.Length) switch
		{
			(null, 0) => string.Empty,
			(null, _) => tail,
			(_, 0) => code!,
			(_, _) => $"{code}: {tail}",
		};
	}

	public async ValueTask DisposeAsync()
	{
		try
		{
			await Client.DisposeAsync().ConfigureAwait(false);
		}
		finally
		{
			try
			{
				if (!_process.HasExited)
				{
					_process.Kill(entireProcessTree: true);
				}
			}
			catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
			{
				// 进程已经退出，或平台不支持整树杀进程。
			}
			finally
			{
				UntrackProcess(_process);
				_process.Dispose();
			}
		}
	}

	private sealed class StderrTail(int capacity)
	{
		private const int MaxLineLength = 500;

		private readonly Lock _gate = new();
		private readonly Queue<string> _lines = new();
		private int _length;

		public void Append(string line)
		{
			if (line.Length > MaxLineLength)
			{
				line = string.Concat(line.AsSpan(0, MaxLineLength), "…");
			}

			lock (_gate)
			{
				_lines.Enqueue(line);
				_length += line.Length + 3;
				while (_length > capacity && _lines.Count > 1)
				{
					_length -= _lines.Dequeue().Length + 3;
				}
			}
		}

		public override string ToString()
		{
			lock (_gate)
			{
				return string.Join(" | ", _lines);
			}
		}
	}
}

public static class McpToolAdapter
{
	public static string ToolName(string server, string tool) =>
		$"mcp__{Sanitize(server)}__{Sanitize(tool)}";

	public static string NamespaceName(string server) => $"mcp__{Sanitize(server)}";

	public static string Sanitize(string value)
	{
		var buffer = new char[value.Length];
		for (var i = 0; i < value.Length; i++)
		{
			var c = value[i];
			buffer[i] = char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_';
		}

		return new string(buffer);
	}

	public static AgentTool Create(
		IMcpToolInvoker client,
		string server,
		McpTool tool,
		TimeSpan? timeout = null,
		string? exposure = null,
		string? namespaceDescription = null,
		string? namespaceInstructions = null)
	{
		var name = ToolName(server, tool.Name);
		var requestTimeout = timeout;
		var description = tool.Description.Length > 0
			? tool.Description
			: $"MCP tool '{tool.Name}' from server '{server}'";

		return new AgentTool
		{
			Name = name,
			Label = name,
			// 只读注解明确的 MCP 工具才进计划模式；其余默认拒绝。
			PlanAccess = tool.ReadOnlyHint ? ToolPlanAccess.Allowed : ToolPlanAccess.Denied,
			Description = description,
			Parameters = (JsonObject)tool.InputSchema.DeepClone(),
			OutputSchema = tool.OutputSchema is { } outputSchema ? (JsonObject)outputSchema.DeepClone() : null,
			Exposure = exposure ?? ToolExposure.Direct,
			// 与 pi 一致：命名空间是 mcp__<server>，服务器原名作为别名。
			Namespace = NamespaceName(server),
			NamespaceAliases = [server],
			NamespaceDescription = string.IsNullOrWhiteSpace(namespaceDescription) ? null : namespaceDescription,
			NamespaceInstructions = string.IsNullOrWhiteSpace(namespaceInstructions) ? null : namespaceInstructions,
			Execute = async invocation =>
			{
				using var timeoutSource = requestTimeout is not null
					? CancellationTokenSource.CreateLinkedTokenSource(invocation.CancellationToken)
					: null;

				if (requestTimeout is { } span)
				{
					timeoutSource?.CancelAfter(span);
				}
				var token = timeoutSource?.Token ?? invocation.CancellationToken;

				try
				{
					var result = await client
						.CallToolAsync(tool.Name, invocation.Arguments, token)
						.ConfigureAwait(false);

					// 工具失败时协议层仍算正常返回，但对模型来说是一次错误结果。
					// 没有 content 时回退到 structuredContent 的 JSON（pi 的 toLlmContent 行为）。
					var content = result.Content.Count > 0
						? result.Content
						: result.StructuredContent is { } structured
							? [new TextContent { Text = structured.ToJsonString() }]
							: [new TextContent { Text = result.IsError ? "MCP tool failed" : "(no output)" }];

					return new AgentToolResult
					{
						Content = content,
						IsError = result.IsError,
						StructuredContent = result.StructuredContent?.DeepClone(),
						Details = new JsonObject
						{
							["server"] = server,
							["tool"] = tool.Name,
							["result"] = result.Raw,
						},
					};
				}
				catch (McpException ex)
				{
					return AgentToolResult.Error($"MCP error from '{server}': {ex.Message}");
				}
				catch (OperationCanceledException) when (!invocation.CancellationToken.IsCancellationRequested)
				{
					return AgentToolResult.Error($"MCP tool '{name}' timed out");
				}
			},
		};
	}
}

public sealed record McpServerState(string Name, bool Connected, int ToolCount, string? Error);

/// 还没连上的 MCP 命名空间：codemode 脚本可以按名字等待它。
public sealed record McpPendingNamespace(string Name, IReadOnlyList<string> Aliases, string? Description);

/// 一台服务器连接的结果，后台连接时按配置顺序摊进 <see cref="McpConnection"/>。
internal sealed record ServerConnectResult(
	IReadOnlyList<IAsyncDisposable> Transports,
	McpConnection.ServerEntry? Entry,
	IReadOnlyList<AgentTool> Tools,
	IMcpResourceProvider? ResourceServer,
	McpServerState? State,
	string? Error);

public sealed class McpConnection : IAsyncDisposable
{
	private readonly List<IAsyncDisposable> _transports;
	private readonly List<ServerEntry> _servers;
	private readonly List<AgentTool> _tools;
	private readonly List<IMcpResourceProvider> _resourceServers;
	private readonly List<string> _errors;
	private readonly List<McpServerState> _states;
	private readonly IReadOnlyList<McpServerConfig> _configs;
	private readonly HashSet<int> _completed = [];
	private readonly SemaphoreSlim _refreshGate = new(1, 1);
	private readonly McpServerLog? _log;
	private readonly CancellationTokenSource _disposeCts = new();
	private int _disposed;

	internal CancellationToken DisposeToken => _disposeCts.Token;

	// 后台连接的进度：结果按配置下标就位，全部完成后按顺序摊进各列表。
	private readonly Lock _fillGate = new();
	private readonly Dictionary<int, ServerConnectResult?> _fillResults = [];
	private readonly List<int> _directPending = [];
	private readonly List<string> _pendingErrors = [];
	private TaskCompletionSource _directReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private TaskCompletionSource _fillComplete = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private Task? _fill;
	private bool _filling;
	private int _nextFillIndex;

	internal McpConnection(
		List<IAsyncDisposable> transports,
		List<ServerEntry> servers,
		List<AgentTool> tools,
		List<IMcpResourceProvider> resourceServers,
		List<string> errors,
		List<McpServerState> states,
		IReadOnlyList<McpServerConfig> configs,
		McpServerLog? log = null)
	{
		_transports = transports;
		_servers = servers;
		_tools = tools;
		_resourceServers = resourceServers;
		_errors = errors;
		_states = states;
		_configs = configs;
		_log = log;
	}

	internal sealed record ServerEntry(string Name, IMcpToolInvoker Client, TimeSpan Timeout, McpServerConfig Config, string? NamespaceInstructions);

	/// 所有已连接服务器的工具，已加命名空间。后台连接与 <c>tools/list_changed</c> 会在另一个线程上
	/// 改写这些列表，因此读到的是一份快照：直接返回内部列表会让调用方在枚举时撞上
	/// "Collection was modified"。
	public IReadOnlyList<AgentTool> Tools
	{
		get
		{
			lock (_fillGate)
			{
				return [.. _tools];
			}
		}
	}

	public IReadOnlyList<IMcpResourceProvider> ResourceServers
	{
		get
		{
			lock (_fillGate)
			{
				return [.. _resourceServers];
			}
		}
	}

	/// <summary>是否有已连接服务器提供 resources；只判断存在性时避免复制服务器列表。</summary>
	public bool HasResourceServers
	{
		get
		{
			lock (_fillGate)
			{
				return _resourceServers.Count > 0;
			}
		}
	}

	/// <summary>一次加锁复制当前工具；有资源服务器时并入传入的资源工具，避免二次拷贝。</summary>
	public IReadOnlyList<AgentTool> SnapshotTools(IReadOnlyList<AgentTool> resourceTools)
	{
		lock (_fillGate)
		{
			if (_resourceServers.Count == 0) return [.. _tools];
			List<AgentTool> combined = [with(capacity: _tools.Count + resourceTools.Count), .. _tools, .. resourceTools];
			return combined;
		}
	}

	public IReadOnlyList<McpServerState> Servers
	{
		get
		{
			lock (_fillGate)
			{
				return [.. _states];
			}
		}
	}

	/// 还在连接、且有脚本可见工具的服务器：codemode 脚本的 pending 命名空间。
	public IReadOnlyList<McpPendingNamespace> PendingNamespaces
	{
		get
		{
			lock (_fillGate)
			{
				var pending = new List<McpPendingNamespace>();
				for (var index = 0; index < _configs.Count; index++)
				{
					var config = _configs[index];
					if (_completed.Contains(index)
						|| !config.Enabled
						|| McpExposure.IsFullyHidden(config)
						|| !McpExposure.HasScriptTools(config))
					{
						continue;
					}

					pending.Add(new McpPendingNamespace(
						McpToolAdapter.NamespaceName(config.Name),
						[config.Name],
						config.Description));
				}

				return pending;
			}
		}
	}

	public IReadOnlyList<string> Errors
	{
		get
		{
			lock (_fillGate)
			{
				return [.. _errors];
			}
		}
	}

	public event Action<McpConnection>? ToolsChanged;

	public event Action<McpConnection, string>? ResourcesChanged;

	public event Action<McpConnection, string>? PromptsChanged;

	/// 后台连接是否还在进行。
	public bool IsConnecting
	{
		get
		{
			lock (_fillGate)
			{
				return _filling;
			}
		}
	}

	/// 是否还有 direct 工具在连接：首轮请求只在它为 true 时等待。
	public bool HasPendingDirectTools
	{
		get
		{
			lock (_fillGate)
			{
				return _directPending.Count > 0;
			}
		}
	}

	/// 等 direct 工具连上（pi 的首轮等待，默认 10 秒）。没有 direct 服务器时立刻返回。
	public async Task WaitForDirectToolsAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
	{
		Task ready;
		lock (_fillGate)
		{
			if (_directPending.Count == 0)
			{
				return;
			}

			ready = _directReady.Task;
		}

		try
		{
			await ready.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
			// 超时就用已经连上的工具：没连上的服务器按未声明处理。
		}
	}

	/// 等所有服务器连接结束（codemode 脚本、tool_search、资源工具需要全量工具时用）。
	public async Task WaitForAllAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
	{
		Task? fill;
		lock (_fillGate)
		{
			fill = _fill;
		}

		if (fill is null)
		{
			return;
		}

		try
		{
			await fill.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
		}
		catch (TimeoutException)
		{
		}
	}

	/// 记录需要为 direct 工具等待的服务器下标（后台连接启动前由 <see cref="McpServers"/> 设置）。
	internal void ExpectDirectTools(int index)
	{
		lock (_fillGate)
		{
			_directPending.Add(index);
		}
	}

	internal void TrackFill(Task fill)
	{
		lock (_fillGate)
		{
			_fill = fill;
			_filling = !fill.IsCompleted;
		}
	}

	/// 一台服务器连完：按配置顺序摊进各列表，并通知宿主刷新工具。
	internal async ValueTask MergeAsync(int index, ServerConnectResult? result)
	{
		List<McpServerState>? states;
		List<string>? errors;
		bool toolsChanged;
		IReadOnlyList<IAsyncDisposable>? orphanTransports = null;
		lock (_fillGate)
		{
			if (Volatile.Read(ref _disposed) != 0)
			{
				if (result is not null) orphanTransports = result.Transports;
				states = null;
				errors = null;
				toolsChanged = false;
			}
			else
			{
				_fillResults[index] = result;
				_directPending.Remove(index);
				if (_directPending.Count == 0)
				{
					_directReady.TrySetResult();
				}

				(states, errors, toolsChanged) = ApplyInOrder();
				if (states is { Count: > 0 })
				{
					_states.AddRange(states);
				}

				if (errors is { Count: > 0 })
				{
					_errors.AddRange(errors);
				}
			}
		}

		if (orphanTransports is not null)
		{
			foreach (var transport in orphanTransports)
			{
				await transport.DisposeAsync().ConfigureAwait(false);
			}
		}

		if (result is not null && toolsChanged)
		{
			ToolsChanged?.Invoke(this);
		}
	}

	internal void CompleteFill()
	{
		lock (_fillGate)
		{
			// 取消或异常会让结果停在不连续的下标上；收尾时按顺序补摊，否则它们的传输不会被释放。
			var (states, errors, _) = Volatile.Read(ref _disposed) == 0 ? ApplyInOrder() : (null, null, false);
			if (Volatile.Read(ref _disposed) == 0)
			{
			while (_fillResults.Count > 0)
			{
				_nextFillIndex = _fillResults.Keys.Min();
				var (moreStates, moreErrors, _) = ApplyInOrder();
				states ??= moreStates;
				errors ??= moreErrors;
				if (moreStates is { Count: > 0 })
				{
					(states ??= []).AddRange(moreStates);
				}

				if (moreErrors is { Count: > 0 })
				{
					(errors ??= []).AddRange(moreErrors);
				}
			}

			if (states is { Count: > 0 })
			{
				_states.AddRange(states);
			}

			if (errors is { Count: > 0 })
			{
				_errors.AddRange(errors);
			}
			}

			_filling = false;
			_directPending.Clear();
			_directReady.TrySetResult();
			_fillComplete.TrySetResult();
		}
	}

	/// 把已经就位的连续前缀摊进列表，保持与配置一致的顺序。
	/// 返回本次新增的状态、错误与是否新增了工具或资源服务器；调用方在锁外写入公开列表。
	private (List<McpServerState>? States, List<string>? Errors, bool ToolsChanged) ApplyInOrder()
	{
		List<McpServerState>? states = null;
		List<string>? errors = null;
		var toolsChanged = false;
		while (_fillResults.TryGetValue(_nextFillIndex, out var result))
		{
			_fillResults.Remove(_nextFillIndex);
			_nextFillIndex++;
			if (result is null)
			{
				continue;
			}

			_completed.Add(_nextFillIndex - 1);
			_transports.AddRange(result.Transports);
			if (result.Entry is { } entry)
			{
				_servers.Add(entry);
			}
			if (result.Tools.Count > 0)
			{
				_tools.AddRange(result.Tools);
				toolsChanged = true;
			}
			if (result.ResourceServer is { } resources)
			{
				_resourceServers.Add(resources);
				toolsChanged = true;
			}
			if (result.State is { } state)
			{
				(states ??= []).Add(state);
			}
			if (result.Error is { } error)
			{
				(errors ??= []).Add(error);
			}
		}

		return (states, errors, toolsChanged);
	}

	public async Task RefreshToolsAsync(CancellationToken cancellationToken = default)
	{
		await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		var changed = false;
		try
		{
			// 后台连接可能正在往 _servers 里追加：先取快照再逐个列举。
			ServerEntry[] servers;
			lock (_fillGate)
			{
				if (Volatile.Read(ref _disposed) != 0) return;
				servers = [.. _servers];
			}
			if (servers.Length == 0) return;

			var refreshed = new IReadOnlyList<AgentTool>?[servers.Length];
			List<string>? refreshErrors = null;
			await Parallel.ForEachAsync(
				Enumerable.Range(0, servers.Length),
				new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken },
				async (index, token) =>
				{
					var server = servers[index];
					using var timeout = server.Timeout > TimeSpan.Zero
						? CancellationTokenSource.CreateLinkedTokenSource(token)
						: null;
					timeout?.CancelAfter(server.Timeout);
					var serverToken = timeout?.Token ?? token;
					try
					{
						var listed = await server.Client.ListToolsAsync(serverToken).ConfigureAwait(false);
						refreshed[index] = McpServers.BuildExposedTools(server.Config, server.Client, server.NamespaceInstructions, listed);
					}
					catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
					{
						// 单台服务器超时：保留它原有工具，记录错误，不影响其它服务器刷新。
						lock (_fillGate)
						{
							(refreshErrors ??= []).Add($"{server.Name}: tools refresh timed out");
						}
					}
					catch (Exception ex) when (ex is not OperationCanceledException)
					{
						lock (_fillGate)
						{
							(refreshErrors ??= []).Add($"{server.Name}: tools refresh: {ex.Message}");
						}
					}
				}).ConfigureAwait(false);

			lock (_fillGate)
			{
				if (Volatile.Read(ref _disposed) != 0) return;
				var previous = _tools.ToArray();
				var next = new List<AgentTool>(previous.Length);
				for (var index = 0; index < servers.Length; index++)
				{
					if (refreshed[index] is { } tools)
					{
						next.AddRange(tools);
					}
					else
					{
						// 刷新失败保留该服务器原有工具，与 pi 的行为一致。
						var prefix = $"mcp__{McpToolAdapter.Sanitize(servers[index].Name)}__";
						foreach (var tool in previous)
						{
							if (tool.Name.StartsWith(prefix, StringComparison.Ordinal)) next.Add(tool);
						}
					}
				}

				if (!SameTools(previous, next)) changed = true;
				_tools.Clear();
				_tools.AddRange(next);
				if (refreshErrors is { Count: > 0 }) _errors.AddRange(refreshErrors);

				// 刷新工具数只统计可见工具，hidden 不计入。
				for (var index = 0; index < _states.Count; index++)
				{
					var state = _states[index];
					if (state.Connected)
					{
						var prefix = $"mcp__{McpToolAdapter.Sanitize(state.Name)}__";
						_states[index] = state with { ToolCount = next.Count(tool => tool.Name.StartsWith(prefix, StringComparison.Ordinal)) };
					}
				}
			}
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			// 调用方取消：保留原工具列表，不把取消记成刷新错误。
		}
		catch (Exception ex)
		{
			lock (_fillGate)
			{
				_errors.Add($"tools refresh: {ex.Message}");
			}
			return;
		}
		finally
		{
			_refreshGate.Release();
		}

		if (changed) ToolsChanged?.Invoke(this);
	}

	private static bool SameTools(IReadOnlyList<AgentTool> left, IReadOnlyList<AgentTool> right)
	{
		if (left.Count != right.Count) return false;
		for (var index = 0; index < left.Count; index++)
		{
			if (left[index].Name != right[index].Name || left[index].Description != right[index].Description ||
				left[index].Exposure != right[index].Exposure || left[index].Namespace != right[index].Namespace ||
				left[index].NamespaceInstructions != right[index].NamespaceInstructions ||
				!ReferenceEquals(left[index].Parameters, right[index].Parameters) && left[index].Parameters.ToJsonString() != right[index].Parameters.ToJsonString())
			{
				return false;
			}
		}
		return true;
	}

	internal void OnNotification(string server, string method, System.Text.Json.Nodes.JsonObject? parameters = null)
	{
		switch (method)
		{
			case "notifications/message":
				_log?.Write(server, parameters);
				break;

			case "notifications/tools/list_changed":
				_ = RefreshToolsAfterNotificationAsync();
				break;

			case "notifications/resources/list_changed":
				ResourcesChanged?.Invoke(this, server);
				break;

			case "notifications/prompts/list_changed":
				PromptsChanged?.Invoke(this, server);
				break;
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }

		// 后台连接可能还在跑：先取消并等它收尾（上限 5 秒），否则会漏掉刚连上的进程与连接。
		Task? fill;
		lock (_fillGate)
		{
			fill = _fill;
		}

		if (fill is { IsCompleted: false })
		{
			try
			{
				await fill.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
			}
			catch (Exception)
			{
				// 连接失败或超时：已经建立的传输仍然要释放。
			}
		}

		List<IAsyncDisposable> transports;
		lock (_fillGate)
		{
			transports = [.. _transports];
			_transports.Clear();
			// 还没摊进来的后台结果也在我们名下，释放前统一收走。
			foreach (var pending in _fillResults.Values)
			{
				if (pending is not null) transports.AddRange(pending.Transports);
			}
			_fillResults.Clear();
		}

		foreach (var transport in transports)
		{
			await transport.DisposeAsync().ConfigureAwait(false);
		}

		if (fill is null || fill.IsCompleted)
		{
			_disposeCts.Dispose();
		}
		else
		{
			_ = fill.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), _disposeCts,
				CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
		}
	}

	private async Task RefreshToolsAfterNotificationAsync()
	{
		try
		{
			await RefreshToolsAsync().ConfigureAwait(false);
		}
		catch (Exception ex)
		{
			// 通知触发的刷新不能变成未观察任务；失败原因留到诊断列表。
			lock (_fillGate)
			{
				_errors.Add($"tools refresh: {ex.Message}");
			}
		}
	}

	internal void AddServer(ServerEntry server) => _servers.Add(server);

	internal void AddState(McpServerState state) => _states.Add(state);

	internal void AddResourceServer(IMcpResourceProvider provider) => _resourceServers.Add(provider);
}

public static class McpServers
{
	/// 连接所有启用的服务器。单个服务器启动失败不会影响其它服务器，其失败原因会记录在
	/// <see cref="McpConnection.Errors"/> 中。
	public static Task<McpConnection> ConnectAllAsync(
		IReadOnlyList<McpServerConfig> servers,
		Action<string>? onError = null,
		CancellationToken cancellationToken = default,
		string? agentDir = null) =>
		ConnectAllAsync(servers, onError, cancellationToken, agentDir, background: false);

	/// <param name="background">为 <see langword="true"/> 时立刻返回连接对象，服务器在后台连上后
	/// 就地填充工具与状态，并通过 <see cref="McpConnection.ToolsChanged"/> 通知宿主。
	/// 首轮请求用 <see cref="McpConnection.WaitForDirectToolsAsync"/> 只为 direct 工具等连接。</param>
	public static async Task<McpConnection> ConnectAllAsync(
		IReadOnlyList<McpServerConfig> servers,
		Action<string>? onError,
		CancellationToken cancellationToken,
		string? agentDir,
		bool background)
	{
		var transports = new List<IAsyncDisposable>();
		var connected = new List<McpConnection.ServerEntry>();
		var tools = new List<AgentTool>();
		var resourceServers = new List<IMcpResourceProvider>();
		var errors = new List<string>();
		var states = new List<McpServerState>();
		var connection = new McpConnection(
			transports,
			connected,
			tools,
			resourceServers,
			errors,
			states,
			servers,
			new McpServerLog(agentDir));

		for (var index = 0; index < servers.Count; index++)
		{
			if (servers[index].Enabled && McpExposure.HasDirectTools(servers[index]))
			{
				connection.ExpectDirectTools(index);
			}
		}

		var fill = FillAsync(connection, servers, onError, agentDir, cancellationToken);
		connection.TrackFill(fill);
		if (background)
		{
			return connection;
		}

		await fill.ConfigureAwait(false);
		return connection;
	}

	/// 各服务器并行连接：stdio 要起进程、HTTP 要握手，串行时 N 台服务器的启动时间相加。
	/// 后台模式下每台连上就地合并并通知，宿主不必等全部完成。
	private static async Task FillAsync(
		McpConnection connection,
		IReadOnlyList<McpServerConfig> servers,
		Action<string>? onError,
		string? agentDir,
		CancellationToken cancellationToken)
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.DisposeToken);
		var fillToken = linked.Token;
		try
		{
			await Parallel.ForEachAsync(
				Enumerable.Range(0, servers.Count),
				new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = fillToken },
				async (index, token) =>
				{
					var config = servers[index];
					ServerConnectResult? result;
					try
					{
						result = await ConnectOneAsync(config, connection, agentDir, token).ConfigureAwait(false);
					}
					catch (OperationCanceledException) when (token.IsCancellationRequested)
					{
						throw;
					}
					catch (Exception exception)
					{
						result = new ServerConnectResult(
							[],
							null,
							[],
							null,
							new McpServerState(config.Name, Connected: false, 0, exception.Message),
							$"{config.Name}: {exception.Message}");
					}

					await connection.MergeAsync(index, result).ConfigureAwait(false);
					if (result?.Error is { } error)
					{
						onError?.Invoke(error);
					}
				}).ConfigureAwait(false);
		}
		finally
		{
			connection.CompleteFill();
		}
	}


	private static async Task<ServerConnectResult?> ConnectOneAsync(
		McpServerConfig config,
		McpConnection connection,
		string? agentDir,
		CancellationToken cancellationToken)
	{
		if (!config.Enabled)
		{
			return null;
		}

		if (!config.IsStdio && !config.IsHttp)
		{
			return new ServerConnectResult(
				[],
				null,
				[],
				null,
				new McpServerState(config.Name, Connected: false, 0, "entry has neither command nor url"),
				$"{config.Name}: entry has neither command nor url");
		}

		// 整台服务器都不可达时不连接，省下一个进程/连接。
		if (McpExposure.IsFullyHidden(config))
		{
			return new ServerConnectResult(
				[],
				null,
				[],
				null,
				new McpServerState(config.Name, Connected: false, 0, McpExposure.Hidden),
				null);
		}

		var transports = new List<IAsyncDisposable>(1);
		try
		{
			IMcpToolInvoker client;
			IMcpResourceProvider? resources;

			if (config.IsHttp)
			{
				// 声明 auth: oauth 的服务器用存储里的访问令牌（必要时自动刷新）；
				// 配置了 clientId+clientSecret 时可静默走客户端凭据授权。
				// 没写 auth、也没带静态 Authorization 头的 HTTP 服务器同样检查已存令牌：
				// 用户在配置页授权后，下一次连接就能带上令牌，不必再配 auth 字段。
				IMcpAccessTokenProvider? tokens = config.UsesOAuthOrStoredToken
					? new McpOAuthTokenProvider(config.Url!, agentDir, config: config, serverName: config.Name)
					: null;

				var http = await McpHttpClient
					.ConnectAsync(
						config.Url!,
						config.Headers,
						config.TimeoutSpan,
						cancellationToken: cancellationToken,
						tokens: tokens,
						protocol: config.Protocol == McpServerConfig.ProtocolAuto ? null : config.Protocol)
					.ConfigureAwait(false);

				http.ConfiguredServerName = config.Name;
				transports.Add(http);
				client = http;
				resources = http;

				// HTTP 走独立的 SSE 通知流；服务器拒绝（404/405）时客户端会静默降级，
				// 与 stdio 的通知路径共用同一套热刷新逻辑。
				var httpName = config.Name;
				http.NotificationReceived += (method, payload) => connection.OnNotification(httpName, method, payload);
			}
			else
			{
				// pi 的补充路径：只讲无状态修订的 stdio 服务器常在拒绝 initialize 后退出，
				// 换个进程直接 server/discover。只对协议拒绝/断流重试一次；超时、取消、启动失败原样上报。
				McpProcess process;
				try
				{
					process = await McpProcess.StartAsync(config, cancellationToken).ConfigureAwait(false);
				}
				catch (Exception ex) when (config.Protocol == McpServerConfig.ProtocolAuto &&
					!cancellationToken.IsCancellationRequested && ex is McpException or IOException)
				{
					process = await McpProcess.StartAsync(config, McpStateless.ProtocolVersion, cancellationToken)
						.ConfigureAwait(false);
				}

				transports.Add(process);
				client = process.Client;
				resources = process.Client;

				var serverName = config.Name;
				process.Client.NotificationReceived += (method, payload) => connection.OnNotification(serverName, method, payload);
			}

			// 服务器 initialize 的 instructions 进入命名空间说明（pi 的 describeNamespace 返回它）。
			var namespaceInstructions = client switch
			{
				McpClient stdio => stdio.Instructions,
				McpHttpClient http => http.Instructions,
				_ => null,
			};

			var tools = BuildExposedTools(config, client, namespaceInstructions, await client.ListToolsAsync(cancellationToken).ConfigureAwait(false));

			return new ServerConnectResult(
				transports,
				new McpConnection.ServerEntry(config.Name, client, config.TimeoutSpan, config, namespaceInstructions),
				tools,
				// 只有声明了该能力的服务器才会被资源工具指向。
				resources is not null && resources.Capabilities.HasResources ? resources : null,
				new McpServerState(config.Name, Connected: true, tools.Count, Error: null),
				null);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			foreach (var transport in transports)
			{
				await transport.DisposeAsync().ConfigureAwait(false);
			}

			throw; // 调用方中止了整个连接过程
		}
		catch (Exception ex)
		{
			foreach (var transport in transports)
			{
				await transport.DisposeAsync().ConfigureAwait(false);
			}

			// 单个服务器的失败（包括它自己的请求超时）只上报，不致命。
			return new ServerConnectResult(
				[],
				null,
				[],
				null,
				new McpServerState(config.Name, Connected: false, 0, ex.Message),
				$"{config.Name}: {ex.Message}");
		}
	}

	/// 按服务器配置过滤/降级工具并加上命名空间说明；初次连接和热刷新共用同一套规则。
	internal static List<AgentTool> BuildExposedTools(
		McpServerConfig config,
		IMcpToolInvoker client,
		string? namespaceInstructions,
		IReadOnlyList<McpTool> tools)
	{
		var visible = new List<AgentTool>(tools.Count);
		foreach (var tool in tools)
		{
			// hidden 的工具不可达；其余交给会话按 exposure 决定声明还是只给脚本。
			var exposure = McpExposure.Resolve(config, tool.Name);
			if (!McpExposure.IsVisible(exposure)) continue;

			// 参数名 provider 接不了（如 $vectorSearch）的工具不能直接声明：声明了每个请求都会 400。
			// 降到 codemode 后仍可被脚本调用，会话也会因此自动启用 codemode。
			if (exposure == McpExposure.Direct && !McpInputSchema.IsDeclarable(tool.InputSchema))
			{
				exposure = McpExposure.Codemode;
			}

			visible.Add(McpToolAdapter.Create(
				client,
				config.Name,
				tool,
				config.TimeoutSpan,
				exposure,
				config.Description,
				namespaceInstructions));
		}

		return visible;
	}

	public static Task<McpConnection> ConnectConfiguredAsync(
		string cwd,
		string? agentDir = null,
		Action<string>? onError = null,
		CancellationToken cancellationToken = default,
		bool includeProject = true) =>
		ConnectAllAsync(McpConfig.Load(cwd, agentDir, includeProject), onError, cancellationToken, agentDir);

	/// 启动后立刻返回，服务器在后台连接；首轮请求用 <see cref="McpConnection.WaitForDirectToolsAsync"/> 等 direct 工具。
	public static Task<McpConnection> ConnectConfiguredInBackgroundAsync(
		string cwd,
		string? agentDir = null,
		Action<string>? onError = null,
		CancellationToken cancellationToken = default,
		bool includeProject = true) =>
		ConnectAllAsync(McpConfig.Load(cwd, agentDir, includeProject), onError, cancellationToken, agentDir, background: true);
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;

using PiWeft.Ai.Json;
namespace PiWeft.Mcp;

public sealed record McpTool
{
	public required string Name { get; init; }

	public string Description { get; init; } = string.Empty;

	public required JsonObject InputSchema { get; init; }

	public JsonObject? OutputSchema { get; init; }

	/// MCP 工具注解里的 <c>readOnlyHint</c>：服务器声明它不修改数据。
	/// 只有明确的 true 才让计划模式使用；缺省按写工具处理。
	public bool ReadOnlyHint { get; init; }
}

public sealed record McpCallResult
{
	public IReadOnlyList<ContentBlock> Content { get; init; } = [];

	public bool IsError { get; init; }

	public JsonNode? StructuredContent { get; init; }

	public JsonNode? Raw { get; init; }
}

/// Model Context Protocol 客户端，在一对流上使用 JSON-RPC 2.0（stdio 或任意嵌入方式）。
/// 实现本端口需要的子集：<c>initialize</c>、<c>tools/list</c>、<c>tools/call</c>，以及资源、提示与通知。
public sealed class McpClient : IMcpToolInvoker, IMcpResourceProvider, IAsyncDisposable
{
	public const string ProtocolVersion = "2025-06-18";

	private readonly Stream _output;
	private readonly StreamReader _reader;
	private readonly StreamWriter _writer;
	private readonly Lock _gate = new();
	private readonly Dictionary<int, TaskCompletionSource<JsonObject>> _pending = [];
	private readonly SemaphoreSlim _writeGate = new(1, 1);
	private readonly Task _readLoop;
	private int _nextId;
	private bool _disposed;
	private readonly string _clientName;
	private readonly string _clientVersion;
	private bool _stateless;
	private CancellationTokenSource? _subscriptionCts;

	private McpClient(Stream input, Stream output, string clientName, string clientVersion)
	{
		_output = output;
		_reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
		_writer = new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
		_clientName = clientName;
		_clientVersion = clientVersion;
		_readLoop = Task.Run(ReadLoopAsync);
	}

	public string ServerName { get; private set; } = string.Empty;

	public string ServerVersion { get; private set; } = string.Empty;

	public string ConfiguredServerName { get; set; } = string.Empty;

	public string ConfiguredName => ConfiguredServerName.Length > 0 ? ConfiguredServerName : ServerName;

	public string? Instructions { get; private set; }

	public McpServerCapabilities Capabilities { get; private set; } = new();

	public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

	/// 服务器发来的每个通知都会触发，包括 <c>notifications/tools/list_changed</c> 与
	/// <c>notifications/message</c>。处理函数运行在读取循环上，因此不能阻塞。
	public event Action<string, JsonObject?>? NotificationReceived;

	/// 连接中断时传输层补充的诊断说明，例如 stdio 进程的退出码与 stderr 摘要。
	/// 读取循环失败时并进挂起请求的异常消息；否则用户只看到一句
	/// "connection closed"，不知道服务器为何退出。
	public volatile string? ClosureDiagnostics;

	public static async Task<McpClient> ConnectAsync(
		Stream input,
		Stream output,
		CancellationToken cancellationToken = default,
		string clientName = "PiWeft",
		string clientVersion = "0.1.0",
		string? protocol = null)
	{
		var client = new McpClient(input, output, clientName, clientVersion);
		try
		{
			if (protocol == McpStateless.ProtocolVersion)
			{
				await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);
			}
			else
			{
				try
				{
					await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
				}
				catch (McpException)
				{
					// 服务器拒绝了 initialize：可能是只讲 2026-07-28 的服务器。
					// 超时与断流不是回答，不在这里重试。
					await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);
				}
			}

			if (client._stateless)
			{
				client.StartSubscription();
			}

			return client;
		}
		catch
		{
			// 握手失败时释放已启动的读取循环与流，别让它残留到进程结束。
			await client.DisposeAsync().ConfigureAwait(false);
			throw;
		}
	}

	private async Task InitializeAsync(CancellationToken cancellationToken)
	{
		var parameters = new JsonObject
		{
			["protocolVersion"] = ProtocolVersion,
			["capabilities"] = new JsonObject(),
			["clientInfo"] = new JsonObject
			{
				["name"] = _clientName,
				["version"] = _clientVersion,
			},
		};

		var result = await RequestAsync("initialize", parameters, cancellationToken).ConfigureAwait(false);

		// pi 同样把这种回答当作无状态服务器：它没有握手。
		if (McpProtocol.StringOf(result, "protocolVersion") == McpStateless.ProtocolVersion)
		{
			throw new McpException(-32600, "MCP server answered initialize with the stateless protocol revision");
		}

		if (result["serverInfo"] is JsonObject info)
		{
			ServerName = info["name"]?.GetValue<string>() ?? string.Empty;
			ServerVersion = info["version"]?.GetValue<string>() ?? string.Empty;
		}

		Instructions = McpProtocol.StringOf(result, "instructions");
		Capabilities = McpServerCapabilities.From(result["capabilities"] as JsonObject);
		Notify("notifications/initialized", parameters: null);
	}

	/// 无状态修订没有握手：<c>server/discover</c> 告诉服务器提供什么。
	private async Task DiscoverAsync(CancellationToken cancellationToken)
	{
		_stateless = true;
		var result = await RequestAsync("server/discover", parameters: null, cancellationToken).ConfigureAwait(false);
		var (capabilities, instructions, name, version) = McpStateless.DecodeDiscover(result);
		Capabilities = capabilities;
		Instructions = instructions;
		ServerName = name ?? ServerName;
		ServerVersion = version ?? ServerVersion;
	}

	/// <summary>无状态服务器靠 <c>subscriptions/listen</c> 的长流推送工具/资源变化。</summary>
	private void StartSubscription()
	{
		var subscription = new CancellationTokenSource();
		_subscriptionCts = subscription;
		_ = Task.Run(() => RunSubscriptionAsync(subscription.Token), CancellationToken.None);
	}

	private async Task RunSubscriptionAsync(CancellationToken cancellationToken)
	{
		var failures = 0;
		while (!cancellationToken.IsCancellationRequested && failures < 5)
		{
			var parameters = new JsonObject
			{
				["notifications"] = new JsonObject
				{
					["toolsListChanged"] = true,
					["promptsListChanged"] = true,
					["resourcesListChanged"] = true,
				},
			};

			try
			{
				// 服务器在流结束时才回 result，之前一直推送通知。
				await RequestAsync("subscriptions/listen", parameters, cancellationToken).ConfigureAwait(false);
				failures = 0;
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (Exception exception) when (exception is McpException or IOException)
			{
				failures++;
			}

			try
			{
				await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return;
			}
		}
	}

	public async Task<JsonObject> RequestAsync(string method, JsonObject? parameters, CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		// 无状态修订：每个请求在 _meta 里声明协议版本与客户端身份。
		var effectiveParameters = _stateless
			? McpStateless.WithMeta(parameters, _clientName, _clientVersion)
			: parameters;

		int id;
		var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
		lock (_gate)
		{
			id = ++_nextId;
			_pending[id] = completion;
		}

		try
		{
			var record = new JsonObject
			{
				["jsonrpc"] = "2.0",
				["id"] = id,
				["method"] = method,
			};

			if (effectiveParameters is not null)
			{
				record["params"] = effectiveParameters;
			}

			await WriteAsync(record, cancellationToken).ConfigureAwait(false);
			var result = await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
			return _stateless ? McpStateless.ReadResult(method, result) : result;
		}
		catch
		{
			lock (_gate)
			{
				_pending.Remove(id);
			}

			throw;
		}
	}

	public void Notify(string method, JsonObject? parameters)
	{
		if (_disposed)
		{
			return;
		}

		var record = new JsonObject
		{
			["jsonrpc"] = "2.0",
			["method"] = method,
		};

		if (parameters is not null)
		{
			// 做一次克隆，便于调用方复用同一个对象发送多条消息。
			record["params"] = parameters.DeepClone();
		}

		_ = WriteAsync(record, CancellationToken.None);
	}

	public async Task<(IReadOnlyList<McpTool> Tools, string? NextCursor)> ListToolsPageAsync(
		string? cursor,
		CancellationToken cancellationToken)
	{
		var parameters = new JsonObject();
		if (cursor is { Length: > 0 })
		{
			parameters["cursor"] = cursor;
		}

		var result = await RequestAsync("tools/list", parameters, cancellationToken).ConfigureAwait(false);
		return (McpProtocol.DecodeTools(result), McpProtocol.StringOf(result, "nextCursor"));
	}

	public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken)
	{
		var tools = new List<McpTool>();
		string? cursor = null;

		do
		{
			var (page, next) = await ListToolsPageAsync(cursor, cancellationToken).ConfigureAwait(false);
			tools.AddRange(page);
			cursor = next;
		}
		while (cursor is { Length: > 0 });

		return tools;
	}

	public async Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken)
	{
		var resources = new List<McpResource>();
		string? cursor = null;

		do
		{
			var parameters = new JsonObject();
			if (cursor is { Length: > 0 })
			{
				parameters["cursor"] = cursor;
			}

			var result = await RequestAsync("resources/list", parameters, cancellationToken).ConfigureAwait(false);
			var (page, next) = McpProtocol.DecodeResources(result);
			resources.AddRange(page);
			cursor = next;
		}
		while (cursor is { Length: > 0 });

		return resources;
	}

	public async Task<IReadOnlyList<McpResourceTemplate>> ListResourceTemplatesAsync(CancellationToken cancellationToken)
	{
		var templates = new List<McpResourceTemplate>();
		string? cursor = null;

		do
		{
			var parameters = new JsonObject();
			if (cursor is { Length: > 0 })
			{
				parameters["cursor"] = cursor;
			}

			var result = await RequestAsync("resources/templates/list", parameters, cancellationToken).ConfigureAwait(false);
			var (page, next) = McpProtocol.DecodeResourceTemplates(result);
			templates.AddRange(page);
			cursor = next;
		}
		while (cursor is { Length: > 0 });

		return templates;
	}

	public async Task<IReadOnlyList<McpResourceContent>> ReadResourceAsync(string uri, CancellationToken cancellationToken)
	{
		var result = await RequestAsync("resources/read", new JsonObject { ["uri"] = uri }, cancellationToken)
			.ConfigureAwait(false);

		return McpProtocol.DecodeResourceContents(result);
	}

	public async Task<IReadOnlyList<McpPrompt>> ListPromptsAsync(CancellationToken cancellationToken)
	{
		var prompts = new List<McpPrompt>();
		string? cursor = null;

		do
		{
			var parameters = new JsonObject();
			if (cursor is { Length: > 0 })
			{
				parameters["cursor"] = cursor;
			}

			var result = await RequestAsync("prompts/list", parameters, cancellationToken).ConfigureAwait(false);
			var (page, next) = McpProtocol.DecodePrompts(result);
			prompts.AddRange(page);
			cursor = next;
		}
		while (cursor is { Length: > 0 });

		return prompts;
	}

	public async Task<McpPromptResult> GetPromptAsync(
		string name,
		JsonObject? arguments,
		CancellationToken cancellationToken)
	{
		var parameters = new JsonObject { ["name"] = name };
		if (arguments is { Count: > 0 })
		{
			parameters["arguments"] = arguments.DeepClone();
		}

		var result = await RequestAsync("prompts/get", parameters, cancellationToken).ConfigureAwait(false);
		return McpProtocol.DecodePromptResult(result);
	}

	public async Task<bool> SubscribeAsync(string uri, CancellationToken cancellationToken)
	{
		if (!Capabilities.ResourcesSubscribe)
		{
			return false;
		}

		await RequestAsync("resources/subscribe", new JsonObject { ["uri"] = uri }, cancellationToken)
			.ConfigureAwait(false);
		return true;
	}

	public async Task<McpCallResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
	{
		var parameters = new JsonObject
		{
			["name"] = name,
			["arguments"] = arguments,
		};

		var result = await RequestAsync("tools/call", parameters, cancellationToken).ConfigureAwait(false);
		return McpProtocol.DecodeCallResult(result);
	}

	public async ValueTask DisposeAsync()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;

		if (_subscriptionCts is { } subscription)
		{
			_subscriptionCts = null;
			try
			{
				await subscription.CancelAsync().ConfigureAwait(false);
			}
			catch (ObjectDisposedException)
			{
				// 已经释放过。
			}

			subscription.Dispose();
		}

		lock (_gate)
		{
			foreach (var pending in _pending.Values)
			{
				pending.TrySetException(new IOException("The MCP connection was closed"));
			}

			_pending.Clear();
		}

		try
		{
			await _writer.FlushAsync().ConfigureAwait(false);
		}
		catch (IOException)
		{
			// 对端已经消失。
		}

		_reader.Dispose();
		_writer.Dispose();
		_writeGate.Dispose();

		// 给读取循环一点时间发现流已关闭；调用方仍持有的流可能让它一直阻塞，
		// 释放操作不能因此被拖住。
		await Task.WhenAny(_readLoop, Task.Delay(TimeSpan.FromMilliseconds(150))).ConfigureAwait(false);
	}

	private async Task WriteAsync(JsonObject record, CancellationToken cancellationToken)
	{
		var line = record.ToJsonString(PiJson.NodeOptions);

		await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await _writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
			await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_writeGate.Release();
		}
	}

	private async Task ReadLoopAsync()
	{
		try
		{
			while (!_disposed)
			{
				var line = await _reader.ReadLineAsync().ConfigureAwait(false);
				if (line is null)
				{
					break;
				}

				if (line.Trim().Length == 0)
				{
					continue;
				}

				Dispatch(line);
			}
		}
		catch (IOException)
		{
			// 传输已关闭。
		}
		catch (ObjectDisposedException)
		{
			// 读取过程中被释放。
		}
		finally
		{
			var detail = await DescribeClosureAsync().ConfigureAwait(false);
			lock (_gate)
			{
				foreach (var pending in _pending.Values)
				{
					pending.TrySetException(new IOException(ClosedMessage(detail)));
				}

				_pending.Clear();
			}
		}
	}

	private static string ClosedMessage(string detail) =>
		detail.Length > 0
			? $"The MCP connection closed before a response arrived ({detail})"
			: "The MCP connection closed before a response arrived";

	/// stdout 关闭与传输层上报退出诊断（进程退出事件、stderr 读完）之间存在竞争：
	/// 还有挂起请求时给诊断一小段时间到达，再带着已知信息失败。没有挂起请求或已
	/// 主动释放时立即返回，不拖慢释放路径。
	private async Task<string> DescribeClosureAsync()
	{
		if (_disposed)
		{
			return ClosureDiagnostics ?? string.Empty;
		}

		lock (_gate)
		{
			if (_pending.Count == 0)
			{
				return ClosureDiagnostics ?? string.Empty;
			}
		}

		for (var attempt = 0; attempt < 20 && ClosureDiagnostics is null && !_disposed; attempt++)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
		}

		return ClosureDiagnostics ?? string.Empty;
	}

	private void Dispatch(string line)
	{
		JsonObject? record;
		try
		{
			record = JsonNode.Parse(line) as JsonObject;
		}
		catch (JsonException)
		{
			return; // 格式错误的帧直接忽略，其它 MCP 客户端也这么做
		}

		if (record is null)
		{
			return;
		}

		var idNode = record["id"];

		// 服务器发起的请求（例如 "ping"）会得到最简响应。
		if (idNode is not null && record["method"] is not null)
		{
			var method = record["method"]!.GetValue<string>();
			var reply = new JsonObject
			{
				["jsonrpc"] = "2.0",
				["id"] = idNode.DeepClone(),
			};

			if (method == "ping")
			{
				reply["result"] = new JsonObject();
			}
			else
			{
				reply["error"] = new JsonObject
				{
					["code"] = -32601,
					["message"] = $"Method not supported by this client: {method}",
				};
			}

			_ = WriteAsync(reply, CancellationToken.None);
			return;
		}

		if (idNode is null)
		{
			// 通知：交给订阅者（工具/资源列表变化、日志消息等）。
			if (McpProtocol.StringOf(record, "method") is { Length: > 0 } notification)
			{
				try
				{
					NotificationReceived?.Invoke(notification, record["params"] as JsonObject);
				}
				catch (Exception)
				{
					// 处理函数出问题也不能让读取循环挂掉。
				}
			}

			return;
		}

		if (idNode.GetValueKind() != JsonValueKind.Number)
		{
			return;
		}

		var id = idNode.GetValue<int>();
		TaskCompletionSource<JsonObject>? completion;
		lock (_gate)
		{
			if (!_pending.Remove(id, out completion))
			{
				return;
			}
		}

		try
		{
			completion.TrySetResult(McpProtocol.ResultOf(record));
		}
		catch (McpException ex)
		{
			completion.TrySetException(ex);
		}
	}
}

public sealed class McpException(int code, string message) : Exception(message)
{
	public int Code { get; } = code;

	/// 服务器正文里的 JSON-RPC 错误码；HTTP 状态类失败为 <see langword="null"/>。
	public int? JsonRpcCode { get; init; }
}

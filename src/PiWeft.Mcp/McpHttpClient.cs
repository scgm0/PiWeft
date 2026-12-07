using System.Net;
using System.Net.Http.Headers;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using PiWeft.Ai.Json;
namespace PiWeft.Mcp;

public interface IMcpAccessTokenProvider
{
	Task<string?> GetTokenAsync(CancellationToken cancellationToken);

	Task<string?> RefreshAsync(CancellationToken cancellationToken);
}

/// 基于 streamable HTTP 传输的 MCP 客户端：每条 JSON-RPC 消息都以 POST 发往同一端点，
/// 服务器回单个 JSON 对象，或用 SSE 流回传。本端不维护会话状态，
/// 服务器下发的会话 id 原样回传。
public sealed class McpHttpClient : IMcpToolInvoker, IMcpResourceProvider, IAsyncDisposable
{
	private readonly HttpClient _http;
	private readonly string _url;
	private readonly IReadOnlyDictionary<string, string> _headers;
	private readonly TimeSpan _timeout;
	private readonly bool _ownsHttpClient;
	private readonly IMcpAccessTokenProvider? _tokens;
	private readonly SemaphoreSlim _gate = new(1, 1);
	private readonly string _clientName;
	private readonly string _clientVersion;
	private int _nextId;
	private bool _stateless;
	private Dictionary<string, IReadOnlyList<McpHeaderBindings.Binding>> _toolHeaders = new(StringComparer.Ordinal);

	private CancellationTokenSource? _notificationCts;
	private Task? _notificationTask;

	private volatile bool _notificationStreamActive;

	/// 服务器通过独立流推送的通知（<c>params</c> 可能为 null），
	/// 例如 <c>notifications/tools/list_changed</c>。
	public event Action<string, JsonObject?>? NotificationReceived;

	public bool NotificationStreamActive => _notificationStreamActive;

	private McpHttpClient(
		HttpClient http,
		string url,
		IReadOnlyDictionary<string, string>? headers,
		TimeSpan timeout,
		bool ownsHttpClient,
		IMcpAccessTokenProvider? tokens,
		string clientName,
		string clientVersion)
	{
		_http = http;
		_url = url;
		_headers = headers ?? new Dictionary<string, string>();
		_timeout = timeout;
		_ownsHttpClient = ownsHttpClient;
		_tokens = tokens;
		_clientName = clientName;
		_clientVersion = clientVersion;
	}

	public string ServerName { get; private set; } = string.Empty;

	public string ServerVersion { get; private set; } = string.Empty;

	public string ConfiguredServerName { get; set; } = string.Empty;

	public string ConfiguredName => ConfiguredServerName.Length > 0 ? ConfiguredServerName : ServerName;

	public string? Instructions { get; private set; }

	public string? SessionId { get; private set; }

	public McpServerCapabilities Capabilities { get; private set; } = new();

	public TimeSpan Timeout => _timeout;

	public static async Task<McpHttpClient> ConnectAsync(
		string url,
		IReadOnlyDictionary<string, string>? headers,
		TimeSpan timeout,
		HttpClient? httpClient = null,
		CancellationToken cancellationToken = default,
		string clientName = "PiWeft",
		string clientVersion = "0.1.0",
		IMcpAccessTokenProvider? tokens = null,
		string? protocol = null)
	{
		var client = new McpHttpClient(
			httpClient ?? CreateDefaultClient(),
			url,
			headers,
			timeout,
			ownsHttpClient: httpClient is null,
			tokens,
			clientName,
			clientVersion);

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
			catch (McpException exception) when (exception.JsonRpcCode is not null)
			{
				// 服务器用 JSON-RPC 错误拒绝了 initialize：可能是 2026-07-28 的无状态服务器。
				await client.DiscoverAsync(cancellationToken).ConfigureAwait(false);
			}
		}

		if (!client._stateless)
		{
			// 客户端确认后握手才算完成；该通知不带参数。
			await client.SendAsync("notifications/initialized", parameters: null, expectResult: false, cancellationToken)
				.ConfigureAwait(false);

			// 打开独立 SSE 通知流：服务器在运行中宣告工具/资源变化时靠它热刷新。
			client.StartNotificationStream();
		}
		else
		{
			// 无状态服务器没有 GET 通知流；变化走 subscriptions/listen 的响应流。
			client.StartSubscription();
		}

		return client;
	}

	private async Task InitializeAsync(CancellationToken cancellationToken)
	{
		var parameters = new JsonObject
		{
			["protocolVersion"] = McpClient.ProtocolVersion,
			["capabilities"] = new JsonObject(),
			["clientInfo"] = new JsonObject
			{
				["name"] = _clientName,
				["version"] = _clientVersion,
			},
		};

		var response = await SendAsync("initialize", parameters, expectResult: true, cancellationToken)
			.ConfigureAwait(false);

		// pi 同样把这种回答当作无状态服务器：它没有握手。
		if (response.Result is not null &&
			McpProtocol.StringOf(response.Result, "protocolVersion") == McpStateless.ProtocolVersion)
		{
			throw new McpException(-32600, "MCP server answered initialize with the stateless protocol revision")
			{
				JsonRpcCode = -32600,
			};
		}

		if (response.Result?["serverInfo"] is JsonObject info)
		{
			ServerName = McpProtocol.StringOf(info, "name") ?? string.Empty;
			ServerVersion = McpProtocol.StringOf(info, "version") ?? string.Empty;
		}

		Instructions = response.Result is null ? null : McpProtocol.StringOf(response.Result, "instructions");
		Capabilities = McpServerCapabilities.From(response.Result?["capabilities"] as JsonObject);
	}

	private async Task DiscoverAsync(CancellationToken cancellationToken)
	{
		_stateless = true;
		// 无状态修订没有会话；服务器如果回过会话 id 也不再使用。
		SessionId = null;

		var response = await SendAsync("server/discover", parameters: null, expectResult: true, cancellationToken)
			.ConfigureAwait(false);
		var result = response.Result
			?? throw new McpException(-32600, "MCP server returned no result for server/discover");

		var (capabilities, instructions, name, version) = McpStateless.DecodeDiscover(result);
		Capabilities = capabilities;
		Instructions = instructions;
		ServerName = name ?? ServerName;
		ServerVersion = version ?? ServerVersion;
	}

	public async Task<IReadOnlyList<McpTool>> ListToolsAsync(CancellationToken cancellationToken)
	{
		var tools = await PageAsync(
			"tools/list",
			"tools",
			static result => (McpProtocol.DecodeTools(result), McpProtocol.StringOf(result, "nextCursor")),
			cancellationToken).ConfigureAwait(false);

		if (!_stateless)
		{
			return tools;
		}

		// 无状态修订把 x-mcp-header 参数放进 Mcp-Param-*；注解不合法的工具在 HTTP 上不可用。
		var kept = new List<McpTool>(tools.Count);
		var headers = new Dictionary<string, IReadOnlyList<McpHeaderBindings.Binding>>(StringComparer.Ordinal);
		foreach (var tool in tools)
		{
			var bindings = McpHeaderBindings.Read(tool.InputSchema);
			if (!bindings.IsValid)
			{
				continue;
			}

			if (bindings.Bindings.Count > 0)
			{
				headers[tool.Name] = bindings.Bindings;
			}

			kept.Add(tool);
		}

		_toolHeaders = headers;
		return kept;
	}

	public Task<IReadOnlyList<McpResource>> ListResourcesAsync(CancellationToken cancellationToken) =>
		PageAsync("resources/list", "resources", McpProtocol.DecodeResources, cancellationToken);

	public Task<IReadOnlyList<McpResourceTemplate>> ListResourceTemplatesAsync(CancellationToken cancellationToken) =>
		PageAsync("resources/templates/list", "templates", McpProtocol.DecodeResourceTemplates, cancellationToken);

	public async Task<IReadOnlyList<McpResourceContent>> ReadResourceAsync(string uri, CancellationToken cancellationToken)
	{
		var response = await SendAsync(
			"resources/read",
			new JsonObject { ["uri"] = uri },
			expectResult: true,
			cancellationToken).ConfigureAwait(false);

		return response.Result is null ? [] : McpProtocol.DecodeResourceContents(response.Result);
	}

	public Task<IReadOnlyList<McpPrompt>> ListPromptsAsync(CancellationToken cancellationToken) =>
		PageAsync("prompts/list", "prompts", McpProtocol.DecodePrompts, cancellationToken);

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

		var response = await SendAsync("prompts/get", parameters, expectResult: true, cancellationToken)
			.ConfigureAwait(false);

		return response.Result is null
			? new McpPromptResult()
			: McpProtocol.DecodePromptResult(response.Result);
	}

	private async Task<IReadOnlyList<T>> PageAsync<T>(
		string method,
		string pageKey,
		Func<JsonObject, (List<T> Items, string? NextCursor)> decode,
		CancellationToken cancellationToken)
	{
		_ = pageKey;
		var items = new List<T>();
		string? cursor = null;

		do
		{
			var parameters = new JsonObject();
			if (cursor is { Length: > 0 })
			{
				parameters["cursor"] = cursor;
			}

			var response = await SendAsync(method, parameters, expectResult: true, cancellationToken)
				.ConfigureAwait(false);

			if (response.Result is null)
			{
				break;
			}

			var (page, next) = decode(response.Result);
			items.AddRange(page);
			cursor = next;
		}
		while (cursor is { Length: > 0 });

		return items;
	}

	public async Task<McpCallResult> CallToolAsync(string name, JsonObject arguments, CancellationToken cancellationToken)
	{
		var parameters = new JsonObject
		{
			["name"] = name,
			["arguments"] = arguments,
		};

		async Task<McpCallResult> CallAsync()
		{
			var headers = _stateless && _toolHeaders.TryGetValue(name, out var bindings)
				? McpHeaderBindings.ParamHeaders(bindings, arguments)
				: null;
			var response = await SendAsync("tools/call", parameters, expectResult: true, cancellationToken, headers)
				.ConfigureAwait(false);

			return McpProtocol.DecodeCallResult(response.Result ?? new JsonObject());
		}

		try
		{
			return await CallAsync().ConfigureAwait(false);
		}
		catch (McpException exception)
			when (_stateless && (exception.JsonRpcCode == McpStateless.HeaderMismatchCode ||
				exception.Code == McpStateless.HeaderMismatchCode))
		{
			// 工具注解变了：重新列举一次，按新绑定再发一次。
			await ListToolsAsync(cancellationToken).ConfigureAwait(false);
			return await CallAsync().ConfigureAwait(false);
		}
	}

	public async ValueTask DisposeAsync()
	{
		if (_notificationCts is { } notifications)
		{
			try
			{
				await notifications.CancelAsync().ConfigureAwait(false);
			}
			catch (ObjectDisposedException)
			{
				// 已经释放过：忽略。
			}
		}

		if (_notificationTask is { } task)
		{
			try
			{
				await task.ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is OperationCanceledException or IOException or HttpRequestException or JsonException or ObjectDisposedException)
			{
				// 流被取消或连接断开：关闭时不需要上报。
			}
		}

		_notificationCts?.Dispose();
		_notificationCts = null;
		_notificationTask = null;

		_gate.Dispose();

		if (_ownsHttpClient)
		{
			_http.Dispose();
		}
	}

	/// 启动独立通知流。它与请求-响应共用端点，但要绕开 <c>_gate</c>：
	/// 长连接会一直占着锁，让所有请求饿死。
	private void StartNotificationStream()
	{
		var notifications = new CancellationTokenSource();
		_notificationCts = notifications;
		_notificationTask = Task.Run(() => RunNotificationStreamAsync(notifications.Token), CancellationToken.None);
	}

	/// 无状态服务器没有 GET 通知流：工具/资源变化走 <c>subscriptions/listen</c> 的响应流。
	/// 流结束时重开；连续失败达到上限就不再重试，避免对不支持订阅的服务器空转。
	private void StartSubscription()
	{
		var subscription = new CancellationTokenSource();
		_notificationCts = subscription;
		_notificationTask = Task.Run(() => RunSubscriptionStreamAsync(subscription.Token), CancellationToken.None);
	}

	private async Task RunSubscriptionStreamAsync(CancellationToken cancellationToken)
	{
		var failures = 0;
		while (!cancellationToken.IsCancellationRequested && failures < 5)
		{
			try
			{
				var record = new JsonObject
				{
					["jsonrpc"] = "2.0",
					["id"] = Interlocked.Increment(ref _nextId),
					["method"] = "subscriptions/listen",
					["params"] = McpStateless.WithMeta(
						new JsonObject
						{
							["notifications"] = new JsonObject
							{
								["toolsListChanged"] = true,
								["promptsListChanged"] = true,
								["resourcesListChanged"] = true,
							},
						},
						_clientName,
						_clientVersion),
				};
				var requestId = record["id"]!.GetValue<int>();

				// 不走 SendAsync：这条长流会一直占住请求锁。
				using var request = await CreateRequestAsync(record, cancellationToken).ConfigureAwait(false);
				using var response = await _http
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
					.ConfigureAwait(false);

				if (!response.IsSuccessStatusCode)
				{
					failures++;
				}
				else
				{
					_notificationStreamActive = true;
					await ReadSubscriptionStreamAsync(response, requestId, cancellationToken).ConfigureAwait(false);
					_notificationStreamActive = false;
					failures = 0;
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception) when (!cancellationToken.IsCancellationRequested)
			{
				// 订阅是后台增强：任何失败都只计入重试预算，不影响请求路径。
				_notificationStreamActive = false;
				failures++;
			}

			if (!await DelayAsync(Math.Max(1, failures), cancellationToken).ConfigureAwait(false))
			{
				return;
			}
		}
	}

	private async Task ReadSubscriptionStreamAsync(
		HttpResponseMessage response,
		int requestId,
		CancellationToken cancellationToken)
	{
		var mediaType = response.Content.Headers.ContentType?.MediaType;
		if (mediaType?.Contains("application/json", StringComparison.OrdinalIgnoreCase) == true)
		{
			// 服务器用一个普通 JSON 结果拒绝了订阅。
			var record = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false))
				as JsonObject;
			if (record?["error"] is not null)
			{
				throw McpProtocol.Error((JsonObject)record["error"]!);
			}

			return;
		}

		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		var parser = SseParser.Create<JsonDocument?>(stream, ParseFrame);

		await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
		{
			if (item.Data is null)
			{
				continue;
			}

			using var document = item.Data;
			if (document.RootElement.ValueKind != JsonValueKind.Object)
			{
				continue;
			}

			var record = JsonNode.Parse(document.RootElement.GetRawText()) as JsonObject;
			if (record is null)
			{
				continue;
			}

			// 订阅的 result/error 不带 method，id 与本请求相同：服务器结束了这条流。
			if (record["method"] is null &&
				record["id"] is JsonValue id &&
				id.TryGetValue<int>(out var number) &&
				number == requestId)
			{
				if (record["error"] is JsonObject error)
				{
					throw McpProtocol.Error(error);
				}

				return;
			}

			DispatchNotification(record);
		}
	}

	private async Task RunNotificationStreamAsync(CancellationToken cancellationToken)
	{
		var attempt = 0;
		while (!cancellationToken.IsCancellationRequested)
		{
			try
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, _url);
				request.Headers.TryAddWithoutValidation("accept", "text/event-stream");
				request.Headers.TryAddWithoutValidation("user-agent", "PiWeft/0.1.0");

				foreach (var (name, value) in _headers)
				{
					request.Headers.TryAddWithoutValidation(name, value);
				}

				if (SessionId is { Length: > 0 } session)
				{
					request.Headers.TryAddWithoutValidation("mcp-session-id", session);
				}

				await ApplyAuthorizationAsync(request, cancellationToken).ConfigureAwait(false);

				using var response = await _http
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
					.ConfigureAwait(false);

				if (IsUnsupported(response.StatusCode))
				{
					// 服务器不支持独立流（404/405/204 等）：静默降级到请求-响应模式。
					_notificationStreamActive = false;
					return;
				}

				if (response.StatusCode == HttpStatusCode.Unauthorized)
				{
					// 主动刷新一次令牌：应用空闲时没有 POST 请求触发刷新，
					// 这条流会一直拿过期令牌换 401，恢复不了。
					_notificationStreamActive = false;
					if (_tokens is not null)
					{
						await _tokens.RefreshAsync(cancellationToken).ConfigureAwait(false);
					}

					attempt++;
					if (!await DelayAsync(attempt, cancellationToken).ConfigureAwait(false))
					{
						return;
					}

					continue;
				}

				if (!response.IsSuccessStatusCode)
				{
					_notificationStreamActive = false;
					attempt++;
					if (!await DelayAsync(attempt, cancellationToken).ConfigureAwait(false))
					{
						return;
					}

					continue;
				}

				_notificationStreamActive = true;
				attempt = 0;

				await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
				var parser = SseParser.Create<JsonDocument?>(stream, ParseFrame);

				await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
				{
					if (item.Data is null)
					{
						continue;
					}

					using var document = item.Data;
					if (document.RootElement.ValueKind != JsonValueKind.Object)
					{
						continue;
					}

					if (JsonNode.Parse(document.RootElement.GetRawText()) is JsonObject record)
					{
						DispatchNotification(record);
					}
				}

				// 服务器正常关闭流（例如代理回 200 + 空正文后立刻断开）时也要退避，
				// 否则会零延迟无限重连。
				attempt++;
				if (!await DelayAsync(attempt, cancellationToken).ConfigureAwait(false))
				{
					return;
				}
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				return;
			}
			catch (Exception exception) when (exception is HttpRequestException or IOException or McpException or JsonException or ObjectDisposedException)
			{
				_notificationStreamActive = false;
				attempt++;
				if (!await DelayAsync(attempt, cancellationToken).ConfigureAwait(false))
				{
					return;
				}
			}
		}
	}

	private static async Task<bool> DelayAsync(int attempt, CancellationToken cancellationToken)
	{
		var milliseconds = Math.Min(30_000, 500 * Math.Pow(2, Math.Min(attempt, 6)));
		try
		{
			await Task.Delay(TimeSpan.FromMilliseconds(milliseconds), cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (OperationCanceledException)
		{
			return false;
		}
	}

	private static bool IsUnsupported(HttpStatusCode status) => status
		is HttpStatusCode.BadRequest
		or HttpStatusCode.NotFound
		or HttpStatusCode.MethodNotAllowed
		or HttpStatusCode.NotAcceptable
		or HttpStatusCode.NoContent;

	private void DispatchNotification(JsonObject record)
	{
		if (record["method"] is not JsonValue method || method.GetValueKind() != JsonValueKind.String)
		{
			return;
		}

		// 带 id 的是服务端请求（例如 ping）：按 JSON-RPC 语义回一条响应记录。
		if (record["id"] is { } id)
		{
			PostServerResponseAsync(id, method.GetValue<string>());
			return;
		}

		NotificationReceived?.Invoke(method.GetValue<string>(), record["params"] as JsonObject);
	}

	/// 对服务端请求反向应答：<c>ping</c> 返回空结果，其余方法返回 -32601。
	/// 不取 <c>_gate</c>（那把锁只保护客户端自己的请求-响应配对）；失败静默丢弃，
	/// 通知流的后台任务不能因为一次应答失败而中断。
	private void PostServerResponseAsync(JsonNode id, string method)
	{
		JsonObject response;
		if (string.Equals(method, "ping", StringComparison.Ordinal))
		{
			response = new JsonObject
			{
				["jsonrpc"] = "2.0",
				["id"] = id.DeepClone(),
				["result"] = new JsonObject(),
			};
		}
		else
		{
			response = new JsonObject
			{
				["jsonrpc"] = "2.0",
				["id"] = id.DeepClone(),
				["error"] = new JsonObject
				{
					["code"] = -32601,
					["message"] = $"Method not found: {method}",
				},
			};
		}

		_ = PostResponseAsync(response);
	}

	private async Task PostResponseAsync(JsonObject response)
	{
		try
		{
			using var request = await CreateRequestAsync(response, CancellationToken.None).ConfigureAwait(false);
			using var httpResponse = await _http.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is HttpRequestException or IOException or ObjectDisposedException or InvalidOperationException)
		{
			// 反向应答失败不影响通知流；服务器会在超时后自行重试。
		}
	}

	private static HttpClient CreateDefaultClient() => new(new SocketsHttpHandler
	{
		PooledConnectionLifetime = TimeSpan.FromMinutes(5),
		ConnectTimeout = TimeSpan.FromSeconds(30),
	})
	{
		Timeout = System.Threading.Timeout.InfiniteTimeSpan,
	};

	private async Task<(JsonObject? Result, string? SessionId)> SendAsync(
		string method,
		JsonObject? parameters,
		bool expectResult,
		CancellationToken cancellationToken,
		IReadOnlyDictionary<string, string>? requestHeaders = null)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(_timeout);

			var record = new JsonObject
			{
				["jsonrpc"] = "2.0",
				["method"] = method,
			};

			int? id = null;
			if (expectResult)
			{
				id = ++_nextId;
				record["id"] = id;
			}

			// 无状态修订：每个请求在 _meta 里声明协议版本与客户端身份。
			var effectiveParameters = _stateless
				? McpStateless.WithMeta(parameters, _clientName, _clientVersion)
				: parameters?.DeepClone() as JsonObject;
			if (effectiveParameters is not null)
			{
				// 做一次克隆，便于调用方复用同一个对象发起多次请求。
				record["params"] = effectiveParameters;
			}

			// 访问令牌可能在长时间运行后过期：401 时刷新一次并重放同一个请求。
			// 408/429/5xx 是瞬时故障，按 pi 的做法重试两次（服务器给出 Retry-After 时优先照办）。
			var retries = 0;
			for (var attempt = 0; ; attempt++)
			{
				using var request = await CreateRequestAsync(record, cancellationToken, requestHeaders).ConfigureAwait(false);
				using var response = await _http
					.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
					.ConfigureAwait(false);

				if (!_stateless)
				{
					SessionId ??= ReadSessionId(response);
				}

				if (response.StatusCode == HttpStatusCode.Unauthorized &&
					attempt == 0 &&
					_tokens is not null &&
					await _tokens.RefreshAsync(cancellationToken).ConfigureAwait(false) is not null)
				{
					continue;
				}

				if (IsTransient(response.StatusCode) && retries < MaxTransientRetries)
				{
					retries++;
					if (!await DelayForRetryAsync(response, retries, timeout.Token).ConfigureAwait(false))
					{
						return (null, SessionId);
					}

					continue;
				}

				if (!response.IsSuccessStatusCode)
				{
					var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
					// HTTP 错误体里也可能装着 JSON-RPC 错误（无状态服务器用 4xx 回 initialize），
					// 留下错误码供连接协商判定是不是无状态服务器。
					if (McpProtocol.Parse(body)?["error"] is JsonObject errorBody)
					{
						throw new McpException(
							(int)response.StatusCode,
							$"MCP server returned {(int)response.StatusCode}: {Truncate(body, 400)}")
						{
							JsonRpcCode = errorBody["code"]?.GetValue<int>() ?? -32000,
						};
					}

					throw new McpException(
						(int)response.StatusCode,
						$"MCP server returned {(int)response.StatusCode}: {Truncate(body, 400)}");
				}

				if (!expectResult)
				{
					// 通知以 202 确认，且不带响应体。
					return (null, SessionId);
				}

				// 读正文同样受 _timeout 约束：只给发送头阶段限时的话，
				// 服务器先回响应头再拖住正文就能让握手/列举无限挂起。
				var mediaType = response.Content.Headers.ContentType?.MediaType;
				var result = mediaType?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true
					? await ReadFromEventStreamAsync(response, id!.Value, timeout.Token).ConfigureAwait(false)
					: await ReadFromJsonAsync(response, timeout.Token).ConfigureAwait(false);

				if (_stateless && result is not null)
				{
					result = McpStateless.ReadResult(method, result);
				}

				return (result, SessionId);
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	private const int MaxTransientRetries = 2;

	/// 网关与代理常见的瞬时故障：请求超时、限流、上游不可用。
	private static bool IsTransient(HttpStatusCode status) =>
		status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway
			or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
		|| (int)status is >= 500 and < 600;

	/// Retry-After（秒或 HTTP 日期）优先，其次 0.5s/1s 指数退避；超过剩余超时预算就放弃。
	private async Task<bool> DelayForRetryAsync(
		HttpResponseMessage response,
		int retry,
		CancellationToken cancellationToken)
	{
		var delay = response.Headers.RetryAfter switch
		{
			{ Delta: { } delta } => delta,
			{ Date: { } date } => date - DateTimeOffset.UtcNow,
			_ => TimeSpan.FromMilliseconds(500 * Math.Pow(2, retry - 1)),
		};
		if (delay < TimeSpan.Zero)
		{
			delay = TimeSpan.Zero;
		}

		if (delay > TimeSpan.FromSeconds(30))
		{
			return false;
		}

		try
		{
			await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (OperationCanceledException)
		{
			return false;
		}
	}

	private async Task<HttpRequestMessage> CreateRequestAsync(
		JsonObject record,
		CancellationToken cancellationToken,
		IReadOnlyDictionary<string, string>? requestHeaders = null)
	{
		var request = new HttpRequestMessage(HttpMethod.Post, _url)
		{
			Content = new StringContent(record.ToJsonString(PiJson.NodeOptions), new UTF8Encoding(false), "application/json"),
		};

		request.Headers.TryAddWithoutValidation("accept", "application/json, text/event-stream");
		request.Headers.TryAddWithoutValidation("user-agent", "PiWeft/0.1.0");

		foreach (var (name, value) in _headers)
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}

		// 无状态修订没有会话，方法名与名字改从头里镜像。
		if (_stateless && McpProtocol.StringOf(record, "method") is { Length: > 0 } method &&
			record["id"] is not null)
		{
			var (methodName, name) = McpHeaderBindings.StandardRequestHeaders(
				method,
				record["params"] as JsonObject);
			request.Headers.TryAddWithoutValidation("Mcp-Method", methodName);
			if (name is not null)
			{
				request.Headers.TryAddWithoutValidation("Mcp-Name", name);
			}
		}

		if (_stateless)
		{
			request.Headers.Remove("mcp-session-id");
		}
		else if (SessionId is { Length: > 0 } session)
		{
			request.Headers.TryAddWithoutValidation("mcp-session-id", session);
		}

		foreach (var (name, value) in requestHeaders ?? new Dictionary<string, string>())
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}

		await ApplyAuthorizationAsync(request, cancellationToken).ConfigureAwait(false);
		return request;
	}

	private async Task ApplyAuthorizationAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (_tokens is null)
		{
			return;
		}

		if (await _tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false) is { Length: > 0 } token)
		{
			// 配置里可能已经带了静态 Authorization 头；OAuth 令牌优先，避免重复发两个头。
			request.Headers.Remove("authorization");
			request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token}");
		}
	}

	private static async Task<JsonObject?> ReadFromJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
	{
		var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		var record = McpProtocol.Parse(body)
			?? throw new McpException(-32700, "MCP server returned a body that is not a JSON-RPC record");

		return McpProtocol.ResultOf(record);
	}

	private static async Task<JsonObject?> ReadFromEventStreamAsync(
		HttpResponseMessage response,
		int requestId,
		CancellationToken cancellationToken)
	{
		await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		var parser = SseParser.Create<JsonDocument?>(stream, ParseFrame);

		await foreach (var item in parser.EnumerateAsync(cancellationToken).ConfigureAwait(false))
		{
			if (item.Data is null)
			{
				continue;
			}

			using var document = item.Data;
			if (document.RootElement.ValueKind != JsonValueKind.Object)
			{
				continue;
			}

			var record = JsonNode.Parse(document.RootElement.GetRawText()) as JsonObject;
			if (record is null)
			{
				continue;
			}

			// 服务器发起的通知没有 id，本客户端会忽略。
			if (record["id"]?.GetValueKind() != JsonValueKind.Number ||
				record["id"]!.GetValue<int>() != requestId)
			{
				continue;
			}

			return McpProtocol.ResultOf(record);
		}

		throw new McpException(-32000, "MCP event stream ended without a response");
	}

	private static string? ReadSessionId(HttpResponseMessage response)
	{
		foreach (var header in response.Headers)
		{
			if (string.Equals(header.Key, "Mcp-Session-Id", StringComparison.OrdinalIgnoreCase))
			{
				return header.Value.FirstOrDefault();
			}
		}

		return null;
	}

	/// 解析一帧 SSE 数据。坏帧（服务器发来非法 JSON）直接跳过，不抛出：
	/// 通知流的后台任务一旦 fault，连 <see cref="DisposeAsync"/> 都会被带着抛出。
	private static JsonDocument? ParseFrame(string eventName, ReadOnlySpan<byte> data)
	{
		_ = eventName;
		try
		{
			return JsonDocument.Parse(data.ToArray());
		}
		catch (JsonException)
		{
			return null;
		}
	}

	private static string Truncate(string value, int max) =>
		value.Length <= max ? value : string.Concat(value.AsSpan(0, max), "…");
}

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// Chrome DevTools Protocol 的最小客户端：一条 WebSocket、按 id 归还响应、按 method+sessionId 等事件。
/// 不用 Playwright/Puppeteer：两者都把 Node 驱动带进来，与 NativeAOT、无第三方依赖的约定冲突。
/// 快照、截图与输入注入都能靠这三十来个方法说清。
/// </summary>
internal sealed class CdpConnection : IAsyncDisposable
{
	private const int ReceiveChunk = 64 * 1024;
	private const int SendBufferSize = 4 * 1024;

	private readonly ClientWebSocket _socket;
	private readonly CancellationTokenSource _closed = new();
	private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _pending = new();
	// result 原始字节的等待者，见 SendRawAsync。
	private readonly ConcurrentDictionary<int, TaskCompletionSource<CdpPayload>> _rawPending = new();
	private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _events = new(StringComparer.Ordinal);
	private readonly Task _pump;
	// 多会话共享一条连接后会并发发命令：ClientWebSocket 不允许并发发送，发送缓冲也只有一份。
	private readonly SemaphoreSlim _sendGate = new(1, 1);
	private readonly ArrayBufferWriter<byte> _sendBuffer = new(SendBufferSize);
	private Utf8JsonWriter? _sendWriter;
	private int _nextId;
	private int _disposed;
	private int _broken;

	private CdpConnection(ClientWebSocket socket)
	{
		_socket = socket;
		_pump = Task.Run(PumpAsync);
	}

	public static async Task<CdpConnection> ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
	{
		var socket = new ClientWebSocket();
		try
		{
			await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException)
		{
			socket.Dispose();
			throw new BrowserException($"连接 Chrome 调试端口失败：{endpoint}（{exception.Message}）", exception);
		}

		return new CdpConnection(socket);
	}

	/// <summary>发一条 CDP 命令并等它的 result。error 一律转成 <see cref="BrowserException"/>。</summary>
	public async Task<JsonObject> SendAsync(
		string method,
		JsonObject? parameters = null,
		string? sessionId = null,
		CancellationToken cancellationToken = default)
	{
		var id = Interlocked.Increment(ref _nextId);
		var message = new JsonObject { ["id"] = id, ["method"] = method };
		if (parameters is not null)
		{
			message["params"] = parameters;
		}

		if (sessionId is not null)
		{
			message["sessionId"] = sessionId;
		}

		var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
		_pending[id] = completion;
		try
		{
			// 锁只包住发送：Encode 复用 _sendBuffer，SendAsync 也要等它读完才能释放。
			// 等响应在锁外，否则一条慢命令会把别的会话全堵住。
			await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				await _socket.SendAsync(Encode(message), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				_sendGate.Release();
			}

			return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			_pending.TryRemove(id, out _);
			throw;
		}
		catch (BrowserException)
		{
			_pending.TryRemove(id, out _);
			throw;
		}
		catch (Exception exception) when (exception is WebSocketException or InvalidOperationException or ObjectDisposedException)
		{
			_pending.TryRemove(id, out _);
			throw new BrowserException($"发送 CDP 命令失败：{method}（{exception.Message}）", exception);
		}
	}

	/// <summary>等一条事件。超时抛 <see cref="OperationCanceledException"/>，由调用方决定算不算失败。</summary>
	public async Task<JsonObject> WaitForEventAsync(
		string method,
		string? sessionId,
		TimeSpan timeout,
		CancellationToken cancellationToken)
	{
		var key = EventKey(method, sessionId);
		var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
		_events[key] = completion;
		try
		{
			using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeoutSource.CancelAfter(timeout);
			using var registration = timeoutSource.Token.Register(
				static state => ((TaskCompletionSource<JsonObject>)state!).TrySetCanceled(),
				completion);
			return await completion.Task.ConfigureAwait(false);
		}
		finally
		{
			// 只移除自己的 waiter：同键的新等待者可能已经覆盖了字典项，不能把它一起删掉。
			((ICollection<KeyValuePair<string, TaskCompletionSource<JsonObject>>>)_events)
				.Remove(new KeyValuePair<string, TaskCompletionSource<JsonObject>>(key, completion));
		}
	}

	[SuppressMessage(
		"Design",
		"CA1031:Do not catch general exception types",
		Justification = "收尾路径：关连接、等泵结束都可能抛任何异常，这里没有可做的补救，只需继续释放。")]
	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		await _closed.CancelAsync().ConfigureAwait(false);
		try
		{
			if (_socket.State == WebSocketState.Open)
			{
				using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
				await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", closeTimeout.Token).ConfigureAwait(false);
			}
		}
		catch (Exception)
		{
			// 关连接失败没有补救动作：下面的 Dispose 会把 socket 一起收掉。
		}

		_socket.Dispose();
		try
		{
			await _pump.ConfigureAwait(false);
		}
		catch (Exception)
		{
			// 泵的异常已经通过 FailAll 转成在途请求的失败。
		}

		FailAll(new BrowserException("CDP 连接已关闭。"));
		_sendWriter?.Dispose();
		_closed.Dispose();
	}

	/// <summary>
	/// 同步中断：应用退出路径不 await，只要在途请求立刻失败、socket 立刻断。
	/// 泵线程会在下一次 Receive 时报错结束，不需要等。
	/// </summary>
	/// <summary>连接已不可用：对端断开、收到中断或已释放。</summary>
	public bool IsBroken => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _broken) != 0;

	public void Abort()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		_closed.Cancel();
		_socket.Abort();
		_socket.Dispose();
		FailAll(new BrowserException("CDP 连接已中断。"));
	}

	/// <summary>
	/// 只要 result 的原始 UTF-8 字节，不建 JsonNode。
	/// AX 树一次三 MB 左右，DOM 化的对象图会吃掉十倍内存，而这里只需要把它流式读成节点。
	/// 缓冲从池里租，调用方用完要 Dispose。
	/// </summary>
	public async Task<CdpPayload> SendRawAsync(
		string method,
		JsonObject? parameters = null,
		string? sessionId = null,
		CancellationToken cancellationToken = default)
	{
		var id = Interlocked.Increment(ref _nextId);
		var message = new JsonObject { ["id"] = id, ["method"] = method };
		if (parameters is not null)
		{
			message["params"] = parameters;
		}

		if (sessionId is not null)
		{
			message["sessionId"] = sessionId;
		}

		var completion = new TaskCompletionSource<CdpPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
		_rawPending[id] = completion;
		try
		{
			await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				await _socket.SendAsync(Encode(message), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
			}
			finally
			{
				_sendGate.Release();
			}

			return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			DiscardPayload();
			throw;
		}
		catch (BrowserException)
		{
			DiscardPayload();
			throw;
		}
		catch (Exception exception) when (exception is WebSocketException or InvalidOperationException or ObjectDisposedException)
		{
			DiscardPayload();
			throw new BrowserException($"发送 CDP 命令失败：{method}（{exception.Message}）", exception);
		}

		// 取消时响应可能已经回来了：已经交给这个调用的租用块必须还回去，否则池会一直漏。
		void DiscardPayload()
		{
			_rawPending.TryRemove(id, out _);
			if (completion.Task.Status == TaskStatus.RanToCompletion)
			{
				completion.Task.Result.Dispose();
			}
		}
	}

	// 走 Utf8JsonWriter 而不用 JsonSerializer：后者对 JsonNode 会走反射序列化，AOT 下有 IL3050 警告，
	// 而且要先产出一条中间字符串。参数字节常到几十 KB，这两笔都省掉。
	private ReadOnlyMemory<byte> Encode(JsonObject message)
	{
		_sendBuffer.ResetWrittenCount();
		var writer = _sendWriter;
		if (writer is null)
		{
			writer = new Utf8JsonWriter(_sendBuffer);
			_sendWriter = writer;
		}
		else
		{
			writer.Reset(_sendBuffer);
		}

		message.WriteTo(writer);
		writer.Flush();
		return _sendBuffer.WrittenMemory;
	}

	private static string EventKey(string method, string? sessionId) => method + "\u0000" + (sessionId ?? string.Empty);

	[SuppressMessage(
		"Design",
		"CA1031:Do not catch general exception types",
		Justification = "泵的异常种类取决于对端与 socket 状态；在途请求统一在 FailAll 里失败。")]
	private async Task PumpAsync()
	{
		var buffer = new byte[ReceiveChunk];
		var message = new MemoryStream(ReceiveChunk);
		try
		{
			while (!_closed.IsCancellationRequested)
			{
				var result = await _socket.ReceiveAsync(buffer.AsMemory(), _closed.Token).ConfigureAwait(false);
				if (result.MessageType == WebSocketMessageType.Close)
				{
					break;
				}

				// 直接写 MemoryStream 的内部缓冲：Write 只是同步拷贝，走它多一层校验与扩容判断。
				var start = (int)message.Length;
				var needed = start + result.Count;
				// 倍增而不是每次加一个固定步长：三 MB 的 AX 响应按步长走要重分配二十次，每次都整段拷。
				if (needed > message.Capacity)
				{
					message.Capacity = Math.Max(needed + ReceiveChunk, message.Capacity * 2);
				}

				// 先扩长度再覆盖：SetLength 会把新增区间清零，先写后扩会把刚收到的字节抹掉。
				message.SetLength(needed);
				buffer.AsSpan(0, result.Count).CopyTo(message.GetBuffer().AsSpan(start));
				if (!result.EndOfMessage)
				{
					continue;
				}

				// 用内部缓冲直接解析，不 ToArray：快照响应是几百 KB，一次复制就落进大对象堆。
				Dispatch(message.GetBuffer().AsSpan(0, (int)message.Length));
				message.SetLength(0);
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (Exception)
		{
			// 连接被对端断开或 socket 已释放：在途请求在 finally 里统一失败。
		}
		finally
		{
			Interlocked.Exchange(ref _broken, 1);
			FailAll(new BrowserException("Chrome 调试连接已断开。"));
		}
	}

	private static BrowserException? DescribeError(ReadOnlySpan<byte> payload)
	{
		if (JsonNode.Parse(payload) is not JsonObject message || message["error"] is not JsonObject error)
		{
			return null;
		}

		var text = error["message"] is JsonValue value && value.TryGetValue<string>(out var detail)
			? detail
			: "unknown error";
		return new BrowserException($"CDP 调用失败：{text}");
	}

	// 只读顶层：拿到 id，以及 result 的原始切片。其余键一律跳过，不做任何对象分配。
	private static bool TryScan(ReadOnlySpan<byte> payload, out int id, out ReadOnlySpan<byte> result)
	{
		id = 0;
		result = default;
		var reader = new Utf8JsonReader(payload);
		if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
		{
			return false;
		}

		var foundId = false;
		while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
		{
			var isId = reader.ValueTextEquals("id"u8);
			var isResult = reader.ValueTextEquals("result"u8);
			if (!reader.Read())
			{
				break;
			}

			if (isId && reader.TokenType == JsonTokenType.Number)
			{
				foundId = reader.TryGetInt32(out id);
				continue;
			}

			if (isResult)
			{
				var start = (int)reader.TokenStartIndex;
				if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
				{
					reader.Skip();
				}

				result = payload[start..(int)reader.BytesConsumed];
				continue;
			}

			if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
			{
				reader.Skip();
			}
		}

		return foundId;
	}

	private void Dispatch(ReadOnlySpan<byte> payload)
	{
		// 先只扫顶层键。命中原始通道就不建 DOM；没命中再多扫一遍给 JsonNode。
		// 扫描本身不分配对象，比给三 MB 的 AX 树建 DOM 便宜两个数量级。
		if (TryScan(payload, out var scannedId, out var scannedResult) &&
			_rawPending.TryRemove(scannedId, out var raw))
		{
			// 没有 result 说明回来的是 error。原始通道不建 DOM，这里破例解析一次，
			// 否则调用方会拿到一个空结果，把失败当成「页面没有无障碍树」。
			if (scannedResult.IsEmpty)
			{
				raw.TrySetException(DescribeError(payload) ?? new BrowserException("CDP 返回了空结果。"));
				return;
			}

			raw.TrySetResult(CdpPayload.Rent(scannedResult));
			return;
		}

		JsonNode? parsed;
		try
		{
			parsed = JsonNode.Parse(payload);
		}
		catch (Exception exception) when (exception is System.Text.Json.JsonException or ArgumentException)
		{
			return;
		}

		if (parsed is not JsonObject message)
		{
			return;
		}

		if (message["id"] is JsonValue idValue && idValue.TryGetValue<int>(out var id))
		{
			if (!_pending.TryRemove(id, out var completion))
			{
				return;
			}

			if (message["error"] is JsonObject error)
			{
				var text = error["message"] is JsonValue messageValue && messageValue.TryGetValue<string>(out var detail)
					? detail
					: "unknown error";
				completion.TrySetException(new BrowserException($"CDP 调用失败：{text}"));
				return;
			}

			completion.TrySetResult(message["result"] as JsonObject ?? new JsonObject());
			return;
		}

		if (message["method"] is not JsonValue methodValue || !methodValue.TryGetValue<string>(out var method))
		{
			return;
		}

		var sessionId = message["sessionId"] is JsonValue sessionValue && sessionValue.TryGetValue<string>(out var session)
			? session
			: null;
		if (_events.TryRemove(EventKey(method, sessionId), out var waiter))
		{
			waiter.TrySetResult(message["params"] as JsonObject ?? new JsonObject());
		}
	}

	private void FailAll(Exception failure)
	{
		foreach (var id in _pending.Keys)
		{
			if (_pending.TryRemove(id, out var completion))
			{
				completion.TrySetException(failure);
			}
		}

		foreach (var id in _rawPending.Keys)
		{
			if (_rawPending.TryRemove(id, out var raw))
			{
				raw.TrySetException(failure);
			}
		}

		foreach (var key in _events.Keys)
		{
			if (_events.TryRemove(key, out var completion))
			{
				completion.TrySetException(failure);
			}
		}
	}
}

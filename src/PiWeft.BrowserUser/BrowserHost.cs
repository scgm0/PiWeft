using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// 进程内共享的 Chrome。一个 profile 目录一个宿主，会话各占一个标签页。
/// <para>
/// profile 是独占资源：Chrome 用 SingletonLock 拒绝第二个进程用同一目录。所以并发使用的前提是
/// 共享浏览器进程，把隔离放在标签页与 ref 表上，而不是再起一个 Chrome。
/// </para>
/// <para>
/// 引用计数归零时关掉自己启动的浏览器；连的是别的进程（桌面与 CLI 同时用 agent 目录）时不杀。
/// </para>
/// </summary>
internal sealed class BrowserHost
{
	private static readonly ConcurrentDictionary<string, BrowserHost> Hosts = new(StringComparer.Ordinal);

	private readonly SemaphoreSlim _gate = new(1, 1);
	private ChromeProcess? _chrome;
	private CdpConnection? _cdp;
	private int _generation;
	private int _leases;
	private int _closed;

	private BrowserHost(string key, BrowserOptions options)
	{
		Key = key;
		// 没配 profile 的会话用一次临时目录，但必须在建宿主时就定下来：
		// Options 里留着 null 的话，每次崩溃重连都会生成一个新目录，登录态就丢了。
		Options = string.IsNullOrWhiteSpace(options.UserDataDir)
			? options with { UserDataDir = Path.Combine(Path.GetTempPath(), "piweft-browser-" + Guid.NewGuid().ToString("N")[..8]) }
			: options;
	}

	public string Key { get; }

	public BrowserOptions Options { get; }

	/// <summary>浏览器重连后自增。会话拿它判断自己的标签页还在不在。</summary>
	public int Generation => Volatile.Read(ref _generation);

	public bool IsConnected => _cdp is { IsBroken: false };

	/// <summary>借一个共享宿主并占一个引用。没有 profile 目录的会话各用各的临时目录，不共享。</summary>
	public static BrowserHost Acquire(BrowserOptions options)
	{
		var key = ProfileKey(options);
		while (true)
		{
			var host = Hosts.GetOrAdd(key, static (name, value) => new BrowserHost(name, value), options);
			Interlocked.Increment(ref host._leases);
			if (Volatile.Read(ref host._closed) == 0)
			{
				return host;
			}

			// 刚好撞上最后一个会话释放：归还这次引用，重新取（下一次 GetOrAdd 会给新宿主）。
			Interlocked.Decrement(ref host._leases);
			Hosts.TryRemove(new KeyValuePair<string, BrowserHost>(key, host));
		}
	}

	/// <summary>连接（或重连）浏览器。崩溃后由这里重建，而不是每个会话各杀一次进程。</summary>
	public async Task<CdpConnection> EnsureConnectedAsync(CancellationToken cancellationToken)
	{
		// 正常路径：连接活着的会话每次都抢一次信号量没有意义。
		if (_cdp is { IsBroken: false } fast)
		{
			return fast;
		}

		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
			if (_cdp is { IsBroken: false } alive)
			{
				return alive;
			}

			// 连接断了：先把旧的收掉，再起一个新的，否则会指向已经死掉的端口。
			if (_cdp is { } dead)
			{
				_cdp = null;
				await dead.DisposeAsync().ConfigureAwait(false);
			}

			if (_chrome is { } deadChrome)
			{
				_chrome = null;
				await deadChrome.DisposeAsync().ConfigureAwait(false);
			}

			var (cdp, chrome) = await ChromeProcess.ConnectOrStartAsync(Options, cancellationToken).ConfigureAwait(false);
			if (Volatile.Read(ref _closed) != 0)
			{
				// 启动期间宿主被释放：谁也别留，直接收掉。
				await cdp.DisposeAsync().ConfigureAwait(false);
				if (chrome is not null)
				{
					await chrome.DisposeAsync().ConfigureAwait(false);
				}

				throw new ObjectDisposedException(nameof(BrowserHost));
			}

			_cdp = cdp;
			_chrome = chrome;
			Interlocked.Increment(ref _generation);
			return cdp;
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>新建一个标签页并附加。调用方负责 Page/Accessibility 的 enable 与视口设置。</summary>
	public async Task<(string TargetId, string SessionId)> OpenTabAsync(CancellationToken cancellationToken)
	{
		var cdp = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
		var created = await cdp.SendAsync(
			"Target.createTarget",
			new JsonObject { ["url"] = "about:blank" },
			null,
			cancellationToken).ConfigureAwait(false);
		var targetId = ReadString(created["targetId"]) ?? throw new BrowserException("新建标签页失败：没有返回 targetId。");

		try
		{
			var attach = await cdp.SendAsync(
				"Target.attachToTarget",
				new JsonObject { ["targetId"] = targetId, ["flatten"] = true },
				null,
				cancellationToken).ConfigureAwait(false);
			var sessionId = ReadString(attach["sessionId"])
				?? throw new BrowserException("附加到标签页失败：没有返回 sessionId。");
			return (targetId, sessionId);
		}
		catch
		{
			await CloseTabAsync(targetId, CancellationToken.None).ConfigureAwait(false);
			throw;
		}
	}

	/// <summary>关掉一个标签页。浏览器已经不在时静默成功：这本来就是收尾路径。</summary>
	public async Task CloseTabAsync(string targetId, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(targetId) || _cdp is not { IsBroken: false } cdp)
		{
			return;
		}

		try
		{
			await cdp.SendAsync(
				"Target.closeTarget",
				new JsonObject { ["targetId"] = targetId },
				null,
				cancellationToken).ConfigureAwait(false);
		}
		catch (BrowserException)
		{
			// 标签页已经被用户关掉，或浏览器正在退出。
		}
	}

	/// <summary>退出路径用：尽力关标签页，最多等 <paramref name="timeout"/>。</summary>
	public void TryCloseTab(string targetId, TimeSpan timeout)
	{
		if (string.IsNullOrEmpty(targetId) || _cdp is not { IsBroken: false } cdp)
		{
			return;
		}

		try
		{
			cdp.SendAsync("Target.closeTarget", new JsonObject { ["targetId"] = targetId }, null, CancellationToken.None)
				.Wait(timeout);
		}
		catch (Exception exception) when (exception is AggregateException or OperationCanceledException or BrowserException)
		{
			// 退出路径尽力而为：浏览器可能已经在关。
		}
	}

	/// <summary>
	/// 本会话的附加还在不在。用 session 级命令验证：标签页还在但 session 失效时，
	/// <c>Target.getTargetInfo</c> 会误判成健康，之后的动作全部失败。
	/// </summary>
	public async Task<bool> IsSessionAliveAsync(string sessionId, CancellationToken cancellationToken)
	{
		if (string.IsNullOrEmpty(sessionId) || _cdp is not { IsBroken: false } cdp)
		{
			return false;
		}

		try
		{
			// 不执行页面脚本，也不拉整棵树：只要一条命令能回来就说明 session 可用。
			await cdp.SendAsync("Page.getLayoutMetrics", null, sessionId, cancellationToken).ConfigureAwait(false);
			return true;
		}
		catch (BrowserException)
		{
			return false;
		}
	}

	/// <summary>异步让出引用：最后一个让出的关掉浏览器。</summary>
	public async ValueTask ReleaseAsync()
	{
		if (Interlocked.Decrement(ref _leases) > 0)
		{
			return;
		}

		if (Interlocked.Exchange(ref _closed, 1) != 0)
		{
			return;
		}

		var cdp = _cdp;
		_cdp = null;
		var chrome = _chrome;
		_chrome = null;
		if (cdp is not null)
		{
			await cdp.DisposeAsync().ConfigureAwait(false);
		}

		// Chrome 为 null 说明连的是另一个进程的浏览器，不能杀。
		if (chrome is not null)
		{
			await chrome.DisposeAsync().ConfigureAwait(false);
		}

		Hosts.TryRemove(new KeyValuePair<string, BrowserHost>(Key, this));
	}

	/// <summary>同步让出引用：应用退出路径不 await，杀掉进程树就够。</summary>
	public void Release()
	{
		if (Interlocked.Decrement(ref _leases) > 0)
		{
			return;
		}

		if (Interlocked.Exchange(ref _closed, 1) != 0)
		{
			return;
		}

		_cdp?.Abort();
		_cdp = null;
		_chrome?.Kill();
		_chrome = null;
		Hosts.TryRemove(new KeyValuePair<string, BrowserHost>(Key, this));
	}

	// profile 目录是共享单位。空目录不共享：两个无名会话共用临时目录只会撞锁。
	private static string ProfileKey(BrowserOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.UserDataDir))
		{
			return "temp:" + Guid.NewGuid().ToString("N");
		}

		try
		{
			return Path.GetFullPath(options.UserDataDir);
		}
		catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return options.UserDataDir;
		}
	}

	private static string? ReadString(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

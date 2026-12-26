using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// 一个会话的浏览器标签页。多个会话共享同一个宿主（一个 profile 一个 Chrome），
/// 各自持有标签页、ref 表与快照状态；动作在本会话内串行，跨会话可并行。
/// 生命周期跟着 CodingAgentSession 走，最后一个让出宿主的会话关掉浏览器。
/// </summary>
public sealed partial class BrowserSession : IAsyncDisposable
{
	private readonly BrowserOptions _options;
	private readonly BrowserHost _host;
	private readonly SemaphoreSlim _gate = new(1, 1);
	private string _targetId = string.Empty;
	private string _targetSessionId = string.Empty;
	// 附加时浏览器的 generation。宿主重连后标签页已经没了，ref 也必须重算。
	private int _hostGeneration;
	// 上一次确认标签页还在的时刻（TickCount64）。每次调用都验证要多付一个往返。
	private long _targetCheckedAt;
	private int _snapshotId;
	private int _disposed;
	private IReadOnlyDictionary<string, int> _refs = new Dictionary<string, int>(StringComparer.Ordinal);

	// 上一份快照的行与编号：连读同一页面时只回变化的行，ref 编号也跨读取保留。
	// 页面导航后整棵树换了身份，这里必须丢掉。
	private AxTreeState? _axState;
	// 上一次知道的页面地址。动作前后要比较它来判断有没有导航，缓存住就省一次 Page.getNavigationHistory
	// （那条响应带整段历史，最多五十项）。null 表示还没查过，冷启动那一次仍然真去问。
	private Uri? _url;

	public BrowserSession(BrowserOptions? options = null)
	{
		_options = options ?? BrowserOptions.FromEnvironment();
		_host = BrowserHost.Acquire(_options);
	}

	public BrowserOptions Options => _options;

	/// <summary>本会话的标签页还活着（第一次调用工具前为 false）。</summary>
	public bool IsRunning =>
		_targetSessionId.Length > 0 && _hostGeneration == _host.Generation && _host.IsConnected;

	/// <summary>当前快照的 ref 到 backendNodeId 映射；下一次快照或导航会换掉整张表。</summary>
	public IReadOnlyDictionary<string, int> Refs => _refs;

	[SuppressMessage(
		"Design",
		"CA1031:Do not catch general exception types",
		Justification = "导航本身失败后，等事件那一步等不等得到都无关紧要，原始异常用 throw 重抛。")]
	public async Task<BrowserSnapshot> NavigateAsync(string rawUrl, CancellationToken cancellationToken)
	{
		var url = BrowserUrl.Normalize(rawUrl);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var (cdp, sessionId) = await EnsureAsync(cancellationToken).ConfigureAwait(false);
			// 换页面之后旧快照的行与编号都不再指同一个元素。
			_axState = null;

			// 先挂事件再导航：load 可能在 navigate 的响应回来之前就触发。
			// 单独的 CTS 让失败/errorText 路径立即解除等待，不必拖到超时或残留 waiter。
			using var loadAbort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			var load = cdp.WaitForEventAsync(
				"Page.loadEventFired",
				sessionId,
				TimeSpan.FromMilliseconds(_options.NavigateTimeoutMs),
				loadAbort.Token);
			JsonObject result;
			try
			{
				result = await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = url }, sessionId, cancellationToken).ConfigureAwait(false);
			}
			catch
			{
				loadAbort.Cancel();
				try
				{
					await load.ConfigureAwait(false);
				}
				catch (Exception)
				{
					// 导航已经失败，事件等不等得到都无关紧要。
				}

				throw;
			}

			if (ReadString(result["errorText"]) is { Length: > 0 } errorText)
			{
				loadAbort.Cancel();
				try
				{
					await load.ConfigureAwait(false);
				}
				catch (Exception)
				{
					// 导航已报错，等待者必须立刻结束，避免挂着占住下一次导航的同名事件。
				}

				throw new BrowserException($"打开失败：{errorText}（{url}）");
			}

			try
			{
				await load.ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
			{
				// 单页应用可能一直不触发 load：超时照常快照，让模型看见当前状态。
			}

			return await CaptureSnapshotAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<BrowserSnapshot> SnapshotAsync(CancellationToken cancellationToken)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var (cdp, sessionId) = await EnsureAsync(cancellationToken).ConfigureAwait(false);
			return await CaptureSnapshotAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<BrowserScreenshot> ScreenshotAsync(bool fullPage, CancellationToken cancellationToken)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var (cdp, sessionId) = await EnsureAsync(cancellationToken).ConfigureAwait(false);

			// 先要 PNG：文本/UI 页上它和 JPEG q90 体积相当（实测 0.78–1.22 倍），
			// 但无损，小字与图标不会被 DCT 振铃糊掉。
			var png = await CaptureAsync("png", quality: null).ConfigureAwait(false);
			if (png.Length <= _options.ScreenshotMaxPngBytes)
			{
				return new BrowserScreenshot { Bytes = png, MimeType = "image/png" };
			}

			// 照片、视频帧、地图这类内容 PNG 会到 JPEG 的 6–7 倍（实测 1570K vs 235K），
			// 那就改用有损压缩。两张图都抓的成本只在图片密集页发生。
			var jpeg = await CaptureAsync("jpeg", _options.ScreenshotQuality).ConfigureAwait(false);
			return new BrowserScreenshot { Bytes = jpeg, MimeType = "image/jpeg" };

			async Task<byte[]> CaptureAsync(string format, int? quality)
			{
				var parameters = new JsonObject { ["format"] = format };
				if (quality is { } value)
				{
					parameters["quality"] = value;
				}

				if (fullPage)
				{
					parameters["captureBeyondViewport"] = true;
				}

				var payload = await cdp.SendRawAsync("Page.captureScreenshot", parameters, sessionId, cancellationToken)
					.ConfigureAwait(false);
				using (payload)
				{
					return ScreenshotPayload.Decode(payload.Span);
				}
			}
		}
		finally
		{
			_gate.Release();
		}
	}

	public async Task<IReadOnlyList<BrowserTab>> ListTabsAsync(CancellationToken cancellationToken)
	{
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var (cdp, _) = await EnsureAsync(cancellationToken).ConfigureAwait(false);
			var result = await cdp.SendAsync("Target.getTargets", null, null, cancellationToken).ConfigureAwait(false);
			var tabs = new List<BrowserTab>();
			if (result["targetInfos"] is JsonArray targets)
			{
				foreach (var target in targets)
				{
					if (target is not JsonObject item || ReadString(item["type"]) != "page")
					{
						continue;
					}

					var id = ReadString(item["targetId"]) ?? string.Empty;
					tabs.Add(new BrowserTab
					{
						TargetId = id,
						Url = ToUri(ReadString(item["url"]) ?? string.Empty),
						Title = ReadString(item["title"]) ?? string.Empty,
						Active = id == _targetId,
						Owned = id == _targetId,
					});
				}
			}

			return tabs;
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// 让出本会话的标签页并释放宿主引用。浏览器由最后一个会话关掉：
	/// 关一个会话不该把另一个会话正在看的页面一起带走。
	/// </summary>
	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		try
		{
			await CloseTabAsync().ConfigureAwait(false);
		}
		finally
		{
			await _host.ReleaseAsync().ConfigureAwait(false);
			// 之后再 WaitAsync 会拿到 ObjectDisposedException，与「会话已关闭」同义。
			_gate.Dispose();
		}
	}

	/// <summary>接受已解析的地址。仍然走一遍 <see cref="BrowserUrl.Normalize"/>，不放宽 scheme 限制。</summary>
	public Task<BrowserSnapshot> NavigateAsync(Uri url, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(url);
		return NavigateAsync(url.OriginalString, cancellationToken);
	}

	// about:blank 这类内部页面也要有 Uri。构造失败说明 Chrome 给了怪值，退回空白页而不是抛。
	private static Uri ToUri(string text) =>
		Uri.TryCreate(text, UriKind.Absolute, out var uri) ? uri : new Uri("about:blank");

	/// <summary>
	/// 关掉本会话的标签页，保留对象与宿主引用：下一次调用会新开一个标签页。
	/// 不是关浏览器：别的会话可能还在用同一个 Chrome。
	/// </summary>
	public async Task CloseAsync()
	{
		await _gate.WaitAsync().ConfigureAwait(false);
		try
		{
			await CloseTabAsync().ConfigureAwait(false);
		}
		finally
		{
			_gate.Release();
		}
	}

	// 不拿 _gate：Dispose 路径上不该和正在跑的动作抢锁，那个动作已经可以失败了。
	private async Task CloseTabAsync()
	{
		var targetId = _targetId;
		_targetId = string.Empty;
		_targetSessionId = string.Empty;
		_hostGeneration = 0;
		_targetCheckedAt = 0;
		_refs = new Dictionary<string, int>(StringComparer.Ordinal);
		_axState = null;
		_url = null;

		if (targetId.Length > 0)
		{
			await _host.CloseTabAsync(targetId, CancellationToken.None).ConfigureAwait(false);
		}
	}

	/// <summary>同步让出本会话的标签页与宿主引用；应用退出路径不 await。</summary>
	public void Kill()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		// 别的会话可能还在用同一个浏览器：退出前把自己这个标签页关掉，别留一个无人认领的页面。
		// 退出路径不 await，给 200ms 就够发一条本地命令。
		if (_targetId.Length > 0)
		{
			_host.TryCloseTab(_targetId, TimeSpan.FromMilliseconds(200));
		}

		_host.Release();
		_targetId = string.Empty;
		_targetSessionId = string.Empty;
		_hostGeneration = 0;
		_targetCheckedAt = 0;
		_refs = new Dictionary<string, int>(StringComparer.Ordinal);
		_axState = null;
		_url = null;
	}

	private async Task<(CdpConnection Cdp, string SessionId)> EnsureAsync(CancellationToken cancellationToken)
	{
		var cdp = await _host.EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
		if (_targetSessionId.Length > 0 && _hostGeneration == _host.Generation)
		{
			// 用户可能自己关掉了这个标签页。每秒最多验证一次：每次调用都多问一个往返不划算。
			if (Environment.TickCount64 - _targetCheckedAt < 1_000 ||
				await _host.IsSessionAliveAsync(_targetSessionId, cancellationToken).ConfigureAwait(false))
			{
				_targetCheckedAt = Environment.TickCount64;
				return (cdp, _targetSessionId);
			}
		}

		// 浏览器重连过，或者本会话的标签页被关掉：旧文档的 ref 与 diff 状态全部作废。
		// 标签页可能还在（只是 session 失效）：先关掉，别在共享浏览器里留一个孤儿页。
		if (_targetId.Length > 0 && _hostGeneration == _host.Generation)
		{
			await _host.CloseTabAsync(_targetId, CancellationToken.None).ConfigureAwait(false);
		}

		_targetId = string.Empty;
		_targetSessionId = string.Empty;
		_hostGeneration = 0;
		_refs = new Dictionary<string, int>(StringComparer.Ordinal);
		_axState = null;
		_url = null;

		var (targetId, sessionId) = await _host.OpenTabAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			await cdp.SendAsync("Page.enable", null, sessionId, cancellationToken).ConfigureAwait(false);
			await cdp.SendAsync("Accessibility.enable", null, sessionId, cancellationToken).ConfigureAwait(false);
			// headless 的默认视口是 800x600：按配置固定成截图与快照共用的那一份。
			// 视口是每标签页的设置，共享浏览器时不能被别的会话改掉。
			await cdp.SendAsync(
				"Emulation.setDeviceMetricsOverride",
				new JsonObject
				{
					["width"] = _options.ViewportWidth,
					["height"] = _options.ViewportHeight,
					["deviceScaleFactor"] = 1,
					["mobile"] = false,
				},
				sessionId,
				cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			await _host.CloseTabAsync(targetId, CancellationToken.None).ConfigureAwait(false);
			throw;
		}

		_targetId = targetId;
		_targetSessionId = sessionId;
		_hostGeneration = _host.Generation;
		_targetCheckedAt = Environment.TickCount64;
		return (cdp, sessionId);
	}

	private async Task<BrowserSnapshot> CaptureSnapshotAsync(CdpConnection cdp, string sessionId, CancellationToken cancellationToken)
	{
		// 视口、地址与跨源帧互不依赖：并发发出去，只等一个往返。
		// AX 树仍然等地址读完再发：页面可能在两次请求之间跳走，先快照会把旧树配到新地址上。
		var metricsTask = cdp.SendAsync("Page.getLayoutMetrics", null, sessionId, cancellationToken);
		var locationTask = ReadLocationAsync(cdp, sessionId, cancellationToken);
		var framesTask = ReadCrossOriginFramesAsync(cdp, cancellationToken);
		await Task.WhenAll(metricsTask, locationTask, framesTask).ConfigureAwait(false);

		var metrics = await metricsTask.ConfigureAwait(false);
		var viewport = metrics["cssLayoutViewport"] as JsonObject;
		var width = ReadInt(viewport?["clientWidth"]) ?? _options.ViewportWidth;
		var height = ReadInt(viewport?["clientHeight"]) ?? _options.ViewportHeight;

		// 位置先读再渲染：页面可能自己跳走（meta refresh、JS 重定向），那时上一份状态属于别的文档。
		var (url, title) = await locationTask.ConfigureAwait(false);
		var location = ToUri(url);
		if (_url != location)
		{
			_axState = null;
		}

		_url = location;

		// 走原始字节：这条响应动辄几 MB，建 JsonNode 会把内存吃掉十倍。缓冲从池里租，读完就还。
		using var tree = await cdp.SendRawAsync("Accessibility.getFullAXTree", null, sessionId, cancellationToken)
			.ConfigureAwait(false);
		var render = AxTree.Render(tree.Span, _options, _axState ??= new AxTreeState());
		var frames = await framesTask.ConfigureAwait(false);
		_snapshotId++;
		_refs = render.Refs;
		return new BrowserSnapshot
		{
			SnapshotId = _snapshotId,
			Url = location,
			Title = title,
			ViewportWidth = width,
			ViewportHeight = height,
			Text = render.Text,
			ElementCount = render.ElementCount,
			Truncated = render.Truncated,
			Changed = render.Changed,
			Unchanged = render.Unchanged,
			Removed = render.Removed,
			Diff = render.Diff,
			Refs = render.Refs,
			CrossOriginFrames = frames,
		};
	}

	/// <summary>
	/// 跨进程 iframe 在主帧的 AX 树里只是个空壳（实测 <c>childIds</c> 为空），
	/// 内容要单独 attach 才拿得到。阶段 1 只把地址报出来，让模型知道页面上还有东西：
	/// 否则登录框、嵌入式播放器、支付表单看上去像空白。
	/// </summary>
	private static async Task<IReadOnlyList<string>> ReadCrossOriginFramesAsync(
		CdpConnection cdp,
		CancellationToken cancellationToken)
	{
		var targets = await cdp.SendAsync("Target.getTargets", null, null, cancellationToken).ConfigureAwait(false);
		if (targets["targetInfos"] is not JsonArray infos)
		{
			return [];
		}

		var frames = new List<string>();
		foreach (var info in infos)
		{
			if (info is not JsonObject item || ReadString(item["type"]) != "iframe")
			{
				continue;
			}

			var frameUrl = ReadString(item["url"]);
			if (!string.IsNullOrEmpty(frameUrl) && !frames.Contains(frameUrl, StringComparer.Ordinal))
			{
				frames.Add(frameUrl);
			}
		}

		return frames;
	}

	/// 用导航历史取当前地址与标题：不执行页面脚本，也不多开一个域。
	private static async Task<(string Url, string Title)> ReadLocationAsync(
		CdpConnection cdp,
		string sessionId,
		CancellationToken cancellationToken)
	{
		var history = await cdp.SendAsync("Page.getNavigationHistory", null, sessionId, cancellationToken).ConfigureAwait(false);
		var index = ReadInt(history["currentIndex"]) ?? -1;
		if (history["entries"] is JsonArray entries && index >= 0 && index < entries.Count && entries[index] is JsonObject entry)
		{
			return (ReadString(entry["url"]) ?? string.Empty, ReadString(entry["title"]) ?? string.Empty);
		}

		return (string.Empty, string.Empty);
	}

	private static string? ReadString(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

	private static int? ReadInt(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
}

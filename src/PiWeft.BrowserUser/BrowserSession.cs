using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace PiWeft.BrowserUser;

/// <summary>
/// 一个会话的浏览器。首次使用时启动 Chrome 并连上 CDP，之后所有操作串行执行：
/// 同一页面上的动作不能并发，事件等待也没法多路复用。
/// 生命周期跟着 CodingAgentSession 走，它的 Dispose 会杀掉浏览器进程。
/// </summary>
public sealed partial class BrowserSession : IAsyncDisposable
{
	private readonly BrowserOptions _options;
	private readonly SemaphoreSlim _gate = new(1, 1);
	private ChromeProcess? _chrome;
	private CdpConnection? _cdp;
	private string _targetId = string.Empty;
	private string _targetSessionId = string.Empty;
	private int _snapshotId;
	private int _disposed;
	private IReadOnlyDictionary<string, int> _refs = new Dictionary<string, int>(StringComparer.Ordinal);

	// 上一份快照的行与编号：连读同一页面时只回变化的行，ref 编号也跨读取保留。
	// 页面导航后整棵树换了身份，这里必须丢掉。
	private AxTreeState? _axState;
	// 上一次知道的页面地址。动作前后要比较它来判断有没有导航，缓存住就省一次 Page.getNavigationHistory
	// （那条响应带整段历史，最多五十项）。null 表示还没查过，冷启动那一次仍然真去问。
	private Uri? _url;

	public BrowserSession(BrowserOptions? options = null) => _options = options ?? BrowserOptions.FromEnvironment();

	public BrowserOptions Options => _options;

	/// <summary>浏览器是否已经起来（第一次调用工具前为 false）。</summary>
	public bool IsRunning => _cdp is not null;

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
			var load = cdp.WaitForEventAsync(
				"Page.loadEventFired",
				sessionId,
				TimeSpan.FromMilliseconds(_options.NavigateTimeoutMs),
				cancellationToken);
			JsonObject result;
			try
			{
				result = await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = url }, sessionId, cancellationToken).ConfigureAwait(false);
			}
			catch
			{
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
				return ScreenshotPayload.Decode(payload);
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

	public async ValueTask DisposeAsync()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		try
		{
			await CloseAsync().ConfigureAwait(false);
		}
		finally
		{
			// CloseAsync 已经放开闸门：之后再 WaitAsync 会拿到 ObjectDisposedException，
			// 与「会话已关闭」同义。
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
	/// 关掉浏览器但保留会话对象：下一次调用会重新启动 Chrome。
	/// 与 <see cref="DisposeAsync"/> 的区别是这里不置 disposed，所以 <c>browser_read close</c> 后还能用。
	/// </summary>
	public async Task CloseAsync()
	{
		await _gate.WaitAsync().ConfigureAwait(false);
		try
		{
			if (_cdp is { } cdp)
			{
				_cdp = null;
				await cdp.DisposeAsync().ConfigureAwait(false);
			}

			if (_chrome is { } chrome)
			{
				_chrome = null;
				await chrome.DisposeAsync().ConfigureAwait(false);
			}

			_refs = new Dictionary<string, int>(StringComparer.Ordinal);
			_axState = null;
			_url = null;
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>同步收尾：会话 Dispose 路径不 await，只要进程被杀掉、连接被中断。</summary>
	public void Kill()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		_chrome?.Kill();
		_chrome = null;
		_cdp?.Abort();
		_cdp = null;
		_refs = new Dictionary<string, int>(StringComparer.Ordinal);
		_axState = null;
		_url = null;
	}

	private async Task<(CdpConnection Cdp, string SessionId)> EnsureAsync(CancellationToken cancellationToken)
	{
		if (_cdp is { } existing && _chrome is not null)
		{
			if (!existing.IsBroken)
			{
				return (existing, _targetSessionId);
			}

			// Chrome 崩了之后连接不会自己恢复。不重建的话，这个长驻会话的浏览器就永久报废：
			// 之后每次调用都报「连接已关闭」。
			_cdp = null;
			await existing.DisposeAsync().ConfigureAwait(false);
			if (_chrome is { } dead)
			{
				_chrome = null;
				await dead.DisposeAsync().ConfigureAwait(false);
			}

			_refs = new Dictionary<string, int>(StringComparer.Ordinal);
			_axState = null;
			_url = null;
		}

		var chrome = await ChromeProcess.StartAsync(_options, cancellationToken).ConfigureAwait(false);
		var cdp = await CdpConnection.ConnectAsync(chrome.BrowserWebSocketUri, cancellationToken).ConfigureAwait(false);
		try
		{
			_targetId = await FindOrCreatePageAsync(cdp, cancellationToken).ConfigureAwait(false);
			var attach = await cdp.SendAsync(
				"Target.attachToTarget",
				new JsonObject { ["targetId"] = _targetId, ["flatten"] = true },
				null,
				cancellationToken).ConfigureAwait(false);
			_targetSessionId = ReadString(attach["sessionId"])
				?? throw new BrowserException("附加到标签页失败：没有返回 sessionId。");
			_url = null;

			await cdp.SendAsync("Page.enable", null, _targetSessionId, cancellationToken).ConfigureAwait(false);
			await cdp.SendAsync("Accessibility.enable", null, _targetSessionId, cancellationToken).ConfigureAwait(false);
			// headless 的默认视口是 800x600：按配置固定成截图与快照共用的那一份。
			await cdp.SendAsync(
				"Emulation.setDeviceMetricsOverride",
				new JsonObject
				{
					["width"] = _options.ViewportWidth,
					["height"] = _options.ViewportHeight,
					["deviceScaleFactor"] = 1,
					["mobile"] = false,
				},
				_targetSessionId,
				cancellationToken).ConfigureAwait(false);
		}
		catch
		{
			await cdp.DisposeAsync().ConfigureAwait(false);
			await chrome.DisposeAsync().ConfigureAwait(false);
			throw;
		}

		_chrome = chrome;
		_cdp = cdp;
		return (cdp, _targetSessionId);
	}

	private static async Task<string> FindOrCreatePageAsync(CdpConnection cdp, CancellationToken cancellationToken)
	{
		var targets = await cdp.SendAsync("Target.getTargets", null, null, cancellationToken).ConfigureAwait(false);
		if (targets["targetInfos"] is JsonArray infos)
		{
			foreach (var info in infos)
			{
				if (info is JsonObject item && ReadString(item["type"]) == "page")
				{
					return ReadString(item["targetId"]) ?? string.Empty;
				}
			}
		}

		var created = await cdp.SendAsync(
			"Target.createTarget",
			new JsonObject { ["url"] = "about:blank" },
			null,
			cancellationToken).ConfigureAwait(false);
		return ReadString(created["targetId"]) ?? throw new BrowserException("新建标签页失败：没有返回 targetId。");
	}

	private async Task<BrowserSnapshot> CaptureSnapshotAsync(CdpConnection cdp, string sessionId, CancellationToken cancellationToken)
	{
		var metrics = await cdp.SendAsync("Page.getLayoutMetrics", null, sessionId, cancellationToken).ConfigureAwait(false);
		var viewport = metrics["cssLayoutViewport"] as JsonObject;
		var width = ReadInt(viewport?["clientWidth"]) ?? _options.ViewportWidth;
		var height = ReadInt(viewport?["clientHeight"]) ?? _options.ViewportHeight;

		// 位置先读再渲染：页面可能自己跳走（meta refresh、JS 重定向），那时上一份状态属于别的文档。
		var (url, title) = await ReadLocationAsync(cdp, sessionId, cancellationToken).ConfigureAwait(false);
		var location = ToUri(url);
		if (_url != location)
		{
			_axState = null;
		}

		_url = location;

		// 走原始字节：这条响应动辄几 MB，建 JsonNode 会把内存吃掉十倍。
		var tree = await cdp.SendRawAsync("Accessibility.getFullAXTree", null, sessionId, cancellationToken)
			.ConfigureAwait(false);
		var render = AxTree.Render(tree, _options, _axState ??= new AxTreeState());
		var frames = await ReadCrossOriginFramesAsync(cdp, cancellationToken).ConfigureAwait(false);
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

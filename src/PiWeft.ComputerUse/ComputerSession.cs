using System.Diagnostics;

namespace PiWeft.ComputerUse;

/// <summary>一个桌面后端：截图与输入注入。所有方法由 <see cref="ComputerSession"/> 串行调用。</summary>
internal interface IComputerBackend : IDisposable
{
	/// <summary>后端名，写进 <see cref="ComputerScreen.Backend"/> 与错误消息。</summary>
	string Name { get; }

	/// <summary>整屏截图。</summary>
	Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken);

	/// <summary>执行动作，返回动作后的光标位置（拿不到时返回动作落点）。</summary>
	Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken);

	/// <summary>
	/// 能不能把任意 Unicode 直接当键打进输入框。<c>/dev/uinput</c> 只能发键码，所以 Wayland 为 false：
	/// 那里非 ASCII 文本改走「写剪贴板 + Ctrl+V」。
	/// </summary>
	bool SupportsUnicodeText => true;

	/// <summary>把文字送进当前焦点控件。不支持的后端直接抛。</summary>
	Task PasteAsync(string text, CancellationToken cancellationToken) =>
		throw new ComputerException("这个后端不支持粘贴。");
}

/// <summary>后端返回的原始截屏：RGBA8888、无填充、物理像素。</summary>
internal readonly record struct ScreenImage(int Width, int Height, byte[] Rgba);

/// <summary>
/// 桌面会话。首次使用时挑一个平台后端，之后所有截图与动作串行执行：
/// 一次点击没落定就截下一张，模型看到的是半成品。
/// </summary>
public sealed class ComputerSession : IDisposable
{
	private readonly IComputerBackend _backend;
	private readonly ComputerOptions _options;
	private readonly SemaphoreSlim _gate = new(1, 1);

	/// <summary>上一次读到的树，用于只输出变化行、并让 ref 编号跨读取稳定。</summary>
	private Linux.AtSpiTreeState? _treeState;
	private int _snapshotId;
	private int _disposed;
	// 最近一张截图的原始尺寸（缩放前）与展示尺寸（缩放后，也就是模型看到的）。
	// 动作坐标按展示尺寸解释，交后端之前换算回原始像素：让模型自己乘比例，忘一次就点偏。
	// 越界只报错不夹取——夹回边界会静默点到旁边的控件。
	private int _screenWidth;
	private int _screenHeight;
	private int _shownWidth;
	private int _shownHeight;
	// 无障碍树只在 Linux 上有；ref 到节点的映射跟最近一次快照同生死。
	private readonly Dictionary<string, Linux.AtSpiNode> _refs = new(StringComparer.Ordinal);
	private readonly SemaphoreSlim _atspiInit = new(1, 1);
	private readonly Lock _atspiGate = new();
	private Linux.AtSpiClient? _atspi;
	private Task<Linux.AtSpiClient?>? _atspiTask;

	/// <summary>绑定一个具体后端。生产路径走 <see cref="Create"/>，测试直接指定后端。</summary>
	internal ComputerSession(IComputerBackend backend, ComputerOptions options)
	{
		_backend = backend;
		_options = options;
	}

	/// <summary>后端名：x11、wayland、win32、quartz。</summary>
	public string Backend => _backend.Name;

	/// <summary>当前平台没有可用的桌面后端时返回 null（无 DISPLAY、无会话等）。</summary>
	public static ComputerSession? Create(ComputerOptions? options = null) =>
		CreateForPlatform(options ?? new ComputerOptions());

	/// <summary>整屏截图。超过 <see cref="ComputerOptions.MaxLongEdge"/> 时等比缩小。</summary>
	public async Task<ComputerScreen> CaptureAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return Present(ComputerScaling.LimitLongEdge(await RawAsync(cancellationToken).ConfigureAwait(false), _options.MaxLongEdge));
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>PNG 的字节上限，超过就改发 JPEG。</summary>
	public int ScreenshotMaxPngBytes => _options.ScreenshotMaxPngBytes;

	/// <summary>回退到 JPEG 时的质量。</summary>
	public int ScreenshotQuality => _options.ScreenshotQuality;

	/// <summary>
	/// 工具层把图交给模型前还会按模型上限缩一次，缩完的尺寸要回写进来，
	/// 否则坐标仍按缩之前的尺寸换算，落点会偏。
	/// </summary>
	/// <param name="width">模型最终看到的宽。</param>
	/// <param name="height">模型最终看到的高。</param>
	public void AdjustViewSize(int width, int height)
	{
		if (width > 0 && height > 0 && _screenWidth > 0 && _screenHeight > 0)
		{
			_shownWidth = width;
			_shownHeight = height;
		}
	}

	/// <summary>
	/// 放大看一块屏幕：全屏截一张再裁到元素范围。坐标基准不变，还是全屏像素，
	/// 工具层会把这句写进结果里——否则模型会拿放大图里的相对坐标去点。
	/// </summary>
	/// <param name="element">要放大的元素，来自最近一次 <see cref="TreeAsync"/>。</param>
	/// <param name="cancellationToken">取消标记。</param>
	public Task<ComputerZoomedScreen> ZoomAsync(ComputerElement element, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(element);
		return ZoomAsync((element.X, element.Y, element.Width, element.Height), cancellationToken);
	}

	/// <summary>按快照里的 ref 放大：ref 到区域的映射跟最近一次快照同生死。</summary>
	/// <param name="reference">形如 <c>e12</c> 的元素编号。</param>
	/// <param name="cancellationToken">取消标记。</param>
	public async Task<ComputerZoomedScreen> ZoomAsync(string reference, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reference);
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (!_refs.TryGetValue(reference, out var node))
			{
				throw new ComputerException(
					$"{reference} 已经失效：它属于上一张快照。重新 computer_read 看一眼再挑编号。");
			}

			var bounds = node.Bounds;
			return await ZoomCoreAsync((bounds.X, bounds.Y, bounds.Width, bounds.Height), cancellationToken)
				.ConfigureAwait(false);
		}
		finally
		{
			_gate.Release();
		}
	}

	private async Task<ComputerZoomedScreen> ZoomAsync(
		(int X, int Y, int Width, int Height) region,
		CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			return await ZoomCoreAsync(region, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_gate.Release();
		}
	}

	private async Task<ComputerZoomedScreen> ZoomCoreAsync(
		(int X, int Y, int Width, int Height) region,
		CancellationToken cancellationToken)
	{
		var raw = await RawAsync(cancellationToken).ConfigureAwait(false);
		var (x, y, width, height) = ComputerCropping.Clamp(
			region.X, region.Y, region.Width, region.Height, raw.Width, raw.Height);
		var cropped = ComputerCropping.Crop(raw, x, y, width, height);
		return new ComputerZoomedScreen(
			Present(ComputerScaling.LimitLongEdge(cropped, _options.MaxLongEdge), trackView: false),
			x, y, width, height,
			raw.Width, raw.Height);
	}

	/// <summary>抓一张原始像素的整屏，顺手记下屏幕尺寸。</summary>
	private async Task<ScreenImage> RawAsync(CancellationToken cancellationToken)
	{
		var raw = await _backend.CaptureAsync(cancellationToken).ConfigureAwait(false);
		if (raw.Width <= 0 || raw.Height <= 0)
		{
			throw new ComputerException($"{_backend.Name} 后端返回了 {raw.Width}×{raw.Height} 的空截图。");
		}

		_screenWidth = raw.Width;
		_screenHeight = raw.Height;
		return raw;
	}

	// trackView=false：放大图只用来细看，坐标基准要留在整屏，不能让它把 _shownWidth 改成裁剪后的宽度。
	private ComputerScreen Present(ScreenImage image, bool trackView = true)
	{
		if (trackView)
		{
			_shownWidth = image.Width;
			_shownHeight = image.Height;
		}

		_snapshotId++;
		return new ComputerScreen
		{
			SnapshotId = _snapshotId,
			Width = image.Width,
			Height = image.Height,
			Rgba = image.Rgba,
			Backend = _backend.Name,
			// 放大图不判同色：白底输入框、空白画布本来就是一块纯色，判出来只会误报「屏幕可能锁了」。
			Uniform = trackView && ComputerAnalysis.IsUniform(image),
		};
	}

	/// <summary>
	/// type 走哪条路：后端能直接发任意字符就直接发，只能发键码（uinput）就改成剪贴板粘贴。
	/// 模型只写 text，不需要知道平台差异。
	/// </summary>
	private async Task<(int X, int Y)> ExecuteCoreAsync(ComputerAction action, CancellationToken cancellationToken)
	{
		if (action.Kind == ComputerActionKind.Type &&
			!((IComputerBackend)_backend).SupportsUnicodeText &&
			NeedsClipboard(action.Text))
		{
			await _backend.PasteAsync(action.Text!, cancellationToken).ConfigureAwait(false);
			return (_shownWidth / 2, _shownHeight / 2);
		}

		return await _backend.ExecuteAsync(ToScreen(action), cancellationToken).ConfigureAwait(false);
	}

	/// <summary>换行、制表与非 ASCII 都过不了键码映射，只能走剪贴板。</summary>
	private static bool NeedsClipboard(string? text)
	{
		if (string.IsNullOrEmpty(text))
		{
			return false;
		}

		foreach (var rune in text.EnumerateRunes())
		{
			if (rune.Value is < 0x20 or > 0x7E)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// 这台机器能不能给 ref。只有 Linux 有 AT-SPI 总线，另两个平台的 ref 一律不存在。
	/// 工具层据此把「ref 失效」和「这台机器没有元素树」分开报。
	/// </summary>
	public static bool SupportsReferences => OperatingSystem.IsLinux();

	/// <summary>
	/// 无障碍树快照：每行一个元素，能点的带 <c>[ref=eN]</c> 与屏幕坐标。
	/// 没有 accessibility 总线时返回 null，调用方退回截图。
	/// </summary>
	/// <param name="cancellationToken">取消标记。</param>
	public async Task<ComputerTree?> TreeAsync(CancellationToken cancellationToken)
	{
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var client = await EnsureAtSpiAsync(cancellationToken).ConfigureAwait(false);
		if (client is null)
		{
			return null;
		}

		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			var snapshot = await client.SnapshotAsync(
				new Linux.AtSpiLimits
				{
					MaxNodes = _options.TreeMaxNodes,
					MaxDepth = _options.TreeMaxDepth,
					PerAppNodes = _options.TreePerAppNodes,
					Budget = TimeSpan.FromMilliseconds(_options.TreeBudgetMs),
				},
				cancellationToken).ConfigureAwait(false);
			// 元素的屏幕坐标要换到模型看到的那张图上：截过图才知道两边差多少。
			var scale = _screenWidth > 0 && _shownWidth > 0
				? _shownWidth / (double)_screenWidth
				: 1d;
			// 交给上一次的状态：只输出变化的行，ref 编号跨读取保持稳定。
			_treeState ??= new Linux.AtSpiTreeState();
			var tree = Linux.AtSpiTree.Render(snapshot, _options.TreeMaxChars, scale, _treeState);
			// 只有树快照时也得有一套坐标基准，否则模型照树里的坐标点会被告知「还没截过图」。
			// 用树里最大的右下角当屏幕上界：树的坐标本来就是屏幕像素，够做越界检查。
			if (_screenWidth <= 0 || _shownWidth <= 0)
			{
				var right = 0;
				var bottom = 0;
				foreach (var node in snapshot.Nodes)
				{
					right = Math.Max(right, node.Bounds.X + node.Bounds.Width);
					bottom = Math.Max(bottom, node.Bounds.Y + node.Bounds.Height);
				}

				if (right > 0 && bottom > 0)
				{
					_screenWidth = right;
					_screenHeight = bottom;
				}
			}
			_refs.Clear();
			// 渲染可能截断，ref 只保留真的写进文本的那些。
			var actable = snapshot.Nodes.Where(static node => node.CanAct).ToArray();
			for (var index = 0; index < tree.Elements.Count && index < actable.Length; index++)
			{
				_refs[tree.Elements[index].Ref] = actable[index];
			}

			return tree;
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// 按快照里的 ref 操作元素：<paramref name="type"/> 走 EditableText 整段替换，否则走 Action 点击。
	/// ref 只对最近一次快照有效，页面一变就作废。
	/// </summary>
	/// <param name="reference">形如 <c>e12</c> 的元素编号。</param>
	/// <param name="type">写文字还是点一下。</param>
	/// <param name="text">要写进去的文字。</param>
	/// <param name="cancellationToken">取消标记。</param>
	public async Task<ComputerActionResult> ActOnElementAsync(
		string reference,
		bool type,
		string? text,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reference);
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var client = await EnsureAtSpiAsync(cancellationToken).ConfigureAwait(false)
			?? throw new ComputerException("这台机器上没有无障碍总线，只能按坐标操作。先用 computer_read 截图量坐标。");
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		var watch = Stopwatch.StartNew();
		try
		{
			if (!_refs.TryGetValue(reference, out var node))
			{
				throw new ComputerException(
					$"{reference} 已经失效：它属于上一张快照。重新 computer_read 看一眼再挑编号。");
			}

			var ok = type
				? await client.SetTextAsync(node, text ?? string.Empty, cancellationToken).ConfigureAwait(false)
				: await InvokeAsync(client, node, cancellationToken).ConfigureAwait(false);
			if (!ok)
			{
				throw new ComputerException(
					type
						? $"{reference} 是 {node.Role}，不接受直接写文字。先点进去再用 key 键入。"
						: $"{reference} 是 {node.Role}，它没有可执行的默认动作。用截图量坐标再点。");
			}

			if (_options.SettleMs > 0)
			{
				await Task.Delay(_options.SettleMs, cancellationToken).ConfigureAwait(false);
			}

			return new ComputerActionResult
			{
				Kind = type ? ComputerActionKind.Type : ComputerActionKind.Click,
				X = node.Bounds.X + (node.Bounds.Width / 2),
				Y = node.Bounds.Y + (node.Bounds.Height / 2),
				ElapsedMs = watch.Elapsed.TotalMilliseconds,
			};
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>按快照里的 ref 给滑块、微调框这类元素设值。</summary>
	/// <param name="reference">形如 <c>e12</c> 的元素编号。</param>
	/// <param name="value">目标值，落在元素自己的范围之外时由应用夹取。</param>
	/// <param name="cancellationToken">取消标记。</param>
	public async Task<ComputerActionResult> SetElementValueAsync(
		string reference,
		double value,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reference);
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var client = await EnsureAtSpiAsync(cancellationToken).ConfigureAwait(false)
			?? throw new ComputerException("这台机器上没有无障碍总线，只能按坐标操作。");
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		var watch = Stopwatch.StartNew();
		try
		{
			if (!_refs.TryGetValue(reference, out var node))
			{
				throw new ComputerException(
					$"{reference} 已经失效：它属于上一张快照。重新 computer_read 看一眼再挑编号。");
			}

			if (!await client.SetValueAsync(node, value, cancellationToken).ConfigureAwait(false))
			{
				throw new ComputerException($"{reference} 是 {node.Role}，不接受直接设值。");
			}

			if (_options.SettleMs > 0)
			{
				await Task.Delay(_options.SettleMs, cancellationToken).ConfigureAwait(false);
			}

			return new ComputerActionResult
			{
				Kind = ComputerActionKind.SetValue,
				X = node.Bounds.X + (node.Bounds.Width / 2),
				Y = node.Bounds.Y + (node.Bounds.Height / 2),
				ElapsedMs = watch.Elapsed.TotalMilliseconds,
			};
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>执行一个动作。返回后调用方自行截图确认结果。</summary>
	public async Task<ComputerActionResult> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(action);
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		var watch = Stopwatch.StartNew();
		try
		{
			Validate(action);
			using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			budget.CancelAfter(_options.ActionTimeoutMs);
			var (x, y) = await ExecuteCoreAsync(action, budget.Token).ConfigureAwait(false);
			if (_options.SettleMs > 0)
			{
				await Task.Delay(_options.SettleMs, cancellationToken).ConfigureAwait(false);
			}

			return new ComputerActionResult
			{
				Kind = action.Kind,
				X = x,
				Y = y,
				ElapsedMs = watch.Elapsed.TotalMilliseconds,
			};
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <inheritdoc />
	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		Linux.AtSpiClient? atspi;
		lock (_atspiGate)
		{
			atspi = _atspi;
			_atspi = null;
		}
		atspi?.Dispose();
		_backend.Dispose();
		// 信号量不释放：SemaphoreSlim 没有非托管资源，而在飞调用的 finally 还会 Release，
		// 先 Dispose 只会把一个正常结果盖成 ObjectDisposedException。
	}

	/// <summary>
	/// 坐标动作的前提是刚看过屏幕。没截过图就点，等于模型对着记忆里的布局猜，
	/// 猜错一次就会改掉用户的真实文档，所以这里直接拒绝。
	/// </summary>
	private async Task<bool> InvokeAsync(Linux.AtSpiClient client, Linux.AtSpiNode node, CancellationToken cancellationToken)
	{
		// 先直接调默认动作：多数控件不需要前台焦点，而抢焦点会把用户正在用的窗口切走。
		// 只有这一步失败时才去要焦点重试，这时多打断一次换来能把事做成。
		if (await TryInvokeAsync(client, node, cancellationToken).ConfigureAwait(false))
		{
			return true;
		}

		try
		{
			await client.GrabFocusAsync(node, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (
			exception is Tmds.DBus.Protocol.DBusErrorReplyException or
			Tmds.DBus.Protocol.DBusConnectionException or
			TimeoutException)
		{
			// 拿不到焦点也得继续点：DoAction 对多数控件不依赖焦点。
		}

		return await TryInvokeAsync(client, node, cancellationToken).ConfigureAwait(false);
	}

	private static async Task<bool> TryInvokeAsync(
		Linux.AtSpiClient client, Linux.AtSpiNode node, CancellationToken cancellationToken)
	{
		try
		{
			return await client.InvokeAsync(node, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (
			exception is Tmds.DBus.Protocol.DBusErrorReplyException or
			Tmds.DBus.Protocol.DBusConnectionException or
			TimeoutException)
		{
			// 这个控件没实现 Action 接口：按「没有默认动作」处理，别把 D-Bus 错误直接抛给模型。
			return false;
		}
	}

	private async Task<Linux.AtSpiClient?> EnsureAtSpiAsync(CancellationToken cancellationToken)
	{
		// 三个入口都在会话锁外面调它：首发的并发请求必须等同一个初始化结果，
		// 否则第二个调用者会看到「试过了、还没有」并谎报「这台机器没有无障碍总线」。
		if (Volatile.Read(ref _atspi) is { } ready) return ready;
		if (_atspiTask is { } started) return await WaitAtSpiAsync(started, cancellationToken).ConfigureAwait(false);

		await _atspiInit.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			if (Volatile.Read(ref _atspi) is { } readyAgain) return readyAgain;
			if (_atspiTask is { } raced) return await WaitAtSpiAsync(raced, cancellationToken).ConfigureAwait(false);
			var created = OperatingSystem.IsLinux()
				? Linux.AtSpiClient.TryCreateAsync(CancellationToken.None)
				: Task.FromResult<Linux.AtSpiClient?>(null);
			_atspiTask = created;
			var client = await WaitAtSpiAsync(created, cancellationToken).ConfigureAwait(false);
			return client;
		}
		finally
		{
			_atspiInit.Release();
		}
	}

	private async Task<Linux.AtSpiClient?> WaitAtSpiAsync(Task<Linux.AtSpiClient?> started, CancellationToken cancellationToken)
	{
		var client = await started.WaitAsync(cancellationToken).ConfigureAwait(false);
		if (client is null) return null;
		lock (_atspiGate)
		{
			if (Volatile.Read(ref _disposed) != 0)
			{
				client.Dispose();
				return null;
			}

			_atspi ??= client;
			if (!ReferenceEquals(_atspi, client))
			{
				// 另一个调用先发布了同一个任务的结果；避免重复持有同一连接。
				return _atspi;
			}
			return client;
		}
	}

	private void Validate(ComputerAction action)
	{
		if (action.Kind is not (ComputerActionKind.Click or ComputerActionKind.Move
			or ComputerActionKind.Drag or ComputerActionKind.Scroll))
		{
			return;
		}

		// 只有树快照、还没截过图时也算有基准：树的坐标就是屏幕像素，直通。
		if (_shownWidth <= 0 || _shownHeight <= 0)
		{
			if (_screenWidth > 0 && _screenHeight > 0)
			{
				Check(action.X, action.Y, _screenWidth, _screenHeight, "x/y");
				if (action.Kind == ComputerActionKind.Drag)
				{
					Check(action.ToX, action.ToY, _screenWidth, _screenHeight, "toX/toY");
				}

				return;
			}

			throw new ComputerException(
				"还没有截过图。先用 computer_read 看一眼屏幕，坐标得从那张图上量。");
		}

		Check(action.X, action.Y, _shownWidth, _shownHeight, "x/y");
		if (action.Kind == ComputerActionKind.Drag)
		{
			Check(action.ToX, action.ToY, _shownWidth, _shownHeight, "toX/toY");
		}
	}

	private static void Check(int x, int y, int width, int height, string which)
	{
		if (x < 0 || y < 0 || x >= width || y >= height)
		{
			throw new ComputerException(
				$"{which} 是 ({x}, {y})，超出范围 0–{width - 1}、0–{height - 1}。");
		}
	}

	/// <summary>展示坐标 → 屏幕像素。两端尺寸相同时原样返回，不做任何取整。</summary>
	private ComputerAction ToScreen(ComputerAction action)
	{
		if (action.Kind is not (ComputerActionKind.Click or ComputerActionKind.Move
			or ComputerActionKind.Drag or ComputerActionKind.Scroll))
		{
			return action;
		}

		// 没截过图（只有树）或两边尺寸相同：坐标已经是屏幕像素，直通。
		if (_shownWidth <= 0 || (_shownWidth == _screenWidth && _shownHeight == _screenHeight))
		{
			return action;
		}

		return action with
		{
			X = ToScreenX(action.X),
			Y = ToScreenY(action.Y),
			ToX = ToScreenX(action.ToX),
			ToY = ToScreenY(action.ToY),
		};
	}

	private int ToScreenX(int value) =>
		Math.Clamp((int)Math.Round(value * (double)_screenWidth / _shownWidth), 0, Math.Max(0, _screenWidth - 1));

	private int ToScreenY(int value) =>
		Math.Clamp((int)Math.Round(value * (double)_screenHeight / _shownHeight), 0, Math.Max(0, _screenHeight - 1));

	private static ComputerSession? CreateForPlatform(ComputerOptions options)
	{
		if (OperatingSystem.IsLinux())
		{
			// Wayland 会话下 X11 路径只能看到 XWayland 的窗口，先认 WAYLAND_DISPLAY。
			if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
			{
				return new ComputerSession(new Linux.WaylandBackend(options), options);
			}

			return string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
				? null
				: new ComputerSession(new Linux.X11Backend(options), options);
		}

		if (OperatingSystem.IsWindows())
		{
			return new ComputerSession(new Windows.Win32Backend(options), options);
		}

		if (OperatingSystem.IsMacOS())
		{
			return new ComputerSession(new Mac.QuartzBackend(options), options);
		}

		return null;
	}
}

using System.Diagnostics.CodeAnalysis;

namespace PiWeft.BrowserUser;

/// <summary>浏览器工具的可预期失败：找不到 Chrome、连不上调试端口、页面加载报错。
/// 消息直接回给模型，所以写成人能照着修的一句话。</summary>
public sealed class BrowserException : Exception
{
	/// <summary>创建一个没有消息的异常。</summary>
	public BrowserException()
	{
	}

	/// <summary>创建只带消息的异常。</summary>
	public BrowserException(string message)
		: base(message)
	{
	}

	/// <summary>创建带内层异常的异常。</summary>
	public BrowserException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>一次无障碍树快照。<see cref="Refs"/> 是 ref 到 backendNodeId 的映射，
/// 下一次动作按 ref 查它；导航或新快照会换掉整张表。</summary>
public sealed record BrowserSnapshot
{
	public required int SnapshotId { get; init; }

	/// <summary>页面地址。用 Uri 而不是字符串：比较「有没有导航」时它按规范化形式判定。</summary>
	public required Uri Url { get; init; }

	public required string Title { get; init; }

	public required int ViewportWidth { get; init; }

	public required int ViewportHeight { get; init; }

	/// <summary>给模型看的树，每个可操作节点带 <c>[ref=e12]</c>。</summary>
	public required string Text { get; init; }

	/// <summary>树里实际渲染出来的节点数（不含被截断的部分）。</summary>
	public required int ElementCount { get; init; }

	public bool Truncated { get; init; }

	/// <summary>这次出现（新增或变化）的行数。首次读取等于全部行。</summary>
	public int Changed { get; init; }

	/// <summary>与上一次读取相同、被省略的行数。</summary>
	public int Unchanged { get; init; }

	/// <summary>上一份快照里有、这次已经消失的元素数。</summary>
	public int Removed { get; init; }

	/// <summary>是否只返回了变化部分。</summary>
	public bool Diff { get; init; }

	/// <summary>跨进程 iframe（OOPIF）的地址。它们的无障碍树不在主帧的
	/// <c>Accessibility.getFullAXTree</c> 里，快照里只能看到一个空的 Iframe 节点。</summary>
	public IReadOnlyList<string> CrossOriginFrames { get; init; } = [];

	public IReadOnlyDictionary<string, int> Refs { get; init; } = new Dictionary<string, int>(StringComparer.Ordinal);
}

/// <summary>视口或整页截图。尺寸由图片管线在接收端算（<c>ImageProcessResult.Dimensions</c>），
/// 这里只带原始字节，不重复解析一遍。</summary>
public sealed record BrowserScreenshot
{
	[SuppressMessage(
		"Performance",
		"CA1819:Properties should not return arrays",
		Justification = "图片管线按 byte[] 接收；换只读视图会为几百 KB 的图多拷一次。")]
	public required byte[] Bytes { get; init; }

	public required string MimeType { get; init; }
}

/// <summary>一个打开的标签页。</summary>
public sealed record BrowserTab
{
	public required string TargetId { get; init; }

	/// <summary>标签页地址。</summary>
	public required Uri Url { get; init; }

	public required string Title { get; init; }

	public bool Active { get; init; }

	/// <summary>属于当前会话的标签页。共享浏览器里其它标签页是别的会话或用户手动开的。</summary>
	public bool Owned { get; init; }
}

/// <summary><c>browser_act</c> 支持的动作。分成读与写两套是为了计划模式只放行读。</summary>
public enum BrowserActionKind
{
	Click,
	Hover,
	Type,
	PressKey,
	Scroll,
	SelectOption,
	Wait,
}

/// <summary>一次动作请求。ref 指向最近一次快照发出的编号；<see cref="ClearFirst"/> 只对 type 有意义。</summary>
public sealed record BrowserActionRequest
{
	public required BrowserActionKind Kind { get; init; }

	public string? Ref { get; init; }

	public string? Text { get; init; }

	/// <summary>type 前先选中全部并删除，默认开：输入框里原来的值一般不是要保留的。</summary>
	public bool ClearFirst { get; init; } = true;

	/// <summary>press_key 的键名，如 <c>Enter</c>、<c>Tab</c>、<c>Control+A</c>。</summary>
	public string? Key { get; init; }

	/// <summary>wait 的 CSS 选择器。</summary>
	public string? Selector { get; init; }

	/// <summary>wait 的超时毫秒数；null 用 <see cref="BrowserOptions.ActionTimeoutMs"/>。</summary>
	public int? TimeoutMs { get; init; }

	public double DeltaX { get; init; }

	/// <summary>scroll 的像素数，正数向下。</summary>
	public double DeltaY { get; init; } = 600;
}

/// <summary>动作结果。动作不自动重拍快照：调用方要看完整体再自己 snapshot，
/// 否则每次点击都会把整棵树塞进上下文。</summary>
public sealed record BrowserActionResult
{
	public required BrowserActionKind Kind { get; init; }

	public string? Ref { get; init; }

	/// <summary>点下去或滚动位置的视口坐标；press_key 是 0。</summary>
	public double X { get; init; }

	public double Y { get; init; }

	/// <summary>动作之后所在的地址。</summary>
	public required Uri Url { get; init; }

	public required string Title { get; init; }

	/// <summary>动作是否让地址变了（点击链接、提交表单）。变了就等过一次 load。</summary>
	public bool Navigated { get; init; }

	/// <summary>type 之后读回的输入值，截断到 200 字符；select_option 是选中项的值。</summary>
	public string? Value { get; init; }

	/// <summary>select_option 选中项的可见文本。</summary>
	public string? Label { get; init; }

	/// <summary>scroll 之后的页面滚动位置。</summary>
	public double ScrollX { get; init; }

	public double ScrollY { get; init; }

	/// <summary>wait 等到了条件。</summary>
	public bool Settled { get; init; }

	/// <summary>动作耗时（毫秒），wait 上是等到的时刻。</summary>
	public double ElapsedMs { get; init; }
}

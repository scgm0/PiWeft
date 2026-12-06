namespace PiWeft.ComputerUse;

/// <summary>桌面操作的可预期失败：没有权限、后端不可用、坐标越界。消息直接回给模型。</summary>
public sealed class ComputerException : Exception
{
	/// <summary>创建一个没有消息的异常。</summary>
	public ComputerException()
	{
	}

	/// <summary>创建只带消息的异常。</summary>
	public ComputerException(string message)
		: base(message)
	{
	}

	/// <summary>创建带内层异常的异常。</summary>
	public ComputerException(string message, Exception? innerException)
		: base(message, innerException)
	{
	}
}

/// <summary>桌面动作。<see cref="Type"/> 之外的字段按动作取用，无关字段保持默认值。</summary>
public enum ComputerActionKind
{
	Click,
	Move,
	Drag,
	Type,
	Key,
	Scroll,
	SetValue,
}

/// <summary>一次整屏截图。RGBA 顺序、无行填充，坐标以物理像素计。</summary>
public sealed record ComputerScreen
{
	/// <summary>截图快照编号。每次截图自增，用来判断动作前后画面是否换过。</summary>
	public required int SnapshotId { get; init; }

	/// <summary>物理像素宽度。</summary>
	public required int Width { get; init; }

	/// <summary>物理像素高度。</summary>
	public required int Height { get; init; }

	/// <summary>RGBA8888 像素，长度等于 <see cref="Width"/> × <see cref="Height"/> × 4。</summary>
	public required byte[] Rgba { get; init; }

	/// <summary>实际出图的后端：x11、wayland-portal、win32、quartz。</summary>
	public required string Backend { get; init; }

	/// <summary>
	/// 整屏是同一种颜色。最小化、锁屏、缺少屏幕录制权限都会这样；
	/// 调用方据此提示「这张图可能是空的」，而不是让模型对着黑屏找按钮。
	/// </summary>
	public bool Uniform { get; init; }
}

/// <summary>一个桌面动作。坐标同时是截图坐标与输入坐标：两端都在物理像素下工作。</summary>
public sealed record ComputerAction
{
	/// <summary>动作类型。</summary>
	public required ComputerActionKind Kind { get; init; }

	/// <summary>落点横坐标，物理像素。</summary>
	public int X { get; init; }

	/// <summary>落点纵坐标，物理像素。</summary>
	public int Y { get; init; }

	/// <summary>拖拽终点横坐标。</summary>
	public int ToX { get; init; }

	/// <summary>拖拽终点纵坐标。</summary>
	public int ToY { get; init; }

	/// <summary>要键入的文字。</summary>
	public string? Text { get; init; }

	/// <summary>按键或组合键，例如 <c>Enter</c>、<c>Ctrl+Shift+A</c>。</summary>
	public string? Key { get; init; }

	/// <summary>鼠标按键：left、right、middle。</summary>
	public string Button { get; init; } = "left";

	/// <summary>滚动量，正数向下。</summary>
	public int DeltaY { get; init; }

	/// <summary>点击次数。</summary>
	public int Clicks { get; init; } = 1;
}

/// <summary>
/// 放大后的截图。屏幕是 <see cref="Screen"/>，区域是原始像素下夹回屏幕内的矩形，
/// 模型量坐标时要知道它只是屏幕的一部分。
/// </summary>
/// <param name="Screen">裁好并缩放过的图。</param>
/// <param name="X">区域左上角的屏幕 x。</param>
/// <param name="Y">区域左上角的屏幕 y。</param>
/// <param name="Width">区域宽。</param>
/// <param name="Height">区域高。</param>
/// <param name="ScreenWidth">整屏宽。</param>
/// <param name="ScreenHeight">整屏高。</param>
public sealed record ComputerZoomedScreen(
	ComputerScreen Screen,
	int X,
	int Y,
	int Width,
	int Height,
	int ScreenWidth,
	int ScreenHeight);

/// <summary>动作执行结果。光标位置在动作之后回读，用来确认动作落在预期位置。</summary>
public sealed record ComputerActionResult
{
	/// <summary>执行的动作类型。</summary>
	public required ComputerActionKind Kind { get; init; }

	/// <summary>动作之后光标所在的横坐标。</summary>
	public int X { get; init; }

	/// <summary>动作之后光标所在的纵坐标。</summary>
	public int Y { get; init; }

	/// <summary>动作耗时，含后端内部等待。</summary>
	public double ElapsedMs { get; init; }
}

/// <summary>无障碍树里的一个可操作元素。<see cref="Ref"/> 只在产出它的那次快照里有效。</summary>
public sealed record ComputerElement
{
	/// <summary>快照内的元素编号，形如 <c>e12</c>。</summary>
	public required string Ref { get; init; }

	/// <summary>角色名，例如 push button、entry、link。</summary>
	public required string Role { get; init; }

	/// <summary>元素自己的名字，可能是空串。</summary>
	public string Name { get; init; } = string.Empty;

	/// <summary>屏幕坐标里的左边界，物理像素。</summary>
	public int X { get; init; }

	/// <summary>屏幕坐标里的上边界，物理像素。</summary>
	public int Y { get; init; }

	/// <summary>宽度；0 表示拿不到边界。</summary>
	public int Width { get; init; }

	/// <summary>高度；0 表示拿不到边界。</summary>
	public int Height { get; init; }
}

/// <summary>一次无障碍树快照。<see cref="Text"/> 是给模型看的树，<see cref="Elements"/> 是 ref 到元素的映射。</summary>
public sealed record ComputerTree
{
	/// <summary>渲染好的树文本。</summary>
	public required string Text { get; init; }

	/// <summary>树里带 ref 的元素，按出现顺序。</summary>
	public required IReadOnlyList<ComputerElement> Elements { get; init; }

	/// <summary>注册到无障碍总线的应用数量。</summary>
	public int AppCount { get; init; }

	/// <summary>因为字符数或节点数上限而被截断。</summary>
	public bool Truncated { get; init; }

	/// <summary>这次出现（新增或变化）的行数。首次读取等于全部行。</summary>
	public int Changed { get; init; }

	/// <summary>与上一次读取相同、被省略的行数。</summary>
	public int Unchanged { get; init; }

	/// <summary>是否只返回了变化部分。</summary>
	public bool Diff { get; init; }

	/// <summary>上一次读取里有、这次已经消失的元素数。</summary>
	public int Removed { get; init; }
}

/// <summary>可配置项。默认值只写在这里，工具层的截图说明跟着它走。</summary>
public sealed record ComputerOptions
{
	/// <summary>截图长边上限，超过就等比缩小。图片按像素计费，整屏 4K 缩到 1600 以内省一半以上。</summary>
	public int MaxLongEdge { get; init; } = 1_600;

	/// <summary>点击后等待界面的毫秒数。</summary>
	public int SettleMs { get; init; } = 120;

	/// <summary>
	/// PNG 超过这个字节数就改发 JPEG。桌面里的照片、视频、游戏画面 PNG 能到 JPEG 的六七倍，
	/// 十几张截图叠进一次请求就会撑爆网关。
	/// </summary>
	public int ScreenshotMaxPngBytes { get; init; } = 512 * 1024;

	/// <summary>回退到 JPEG 时的质量。</summary>
	public int ScreenshotQuality { get; init; } = 90;

	/// <summary>一次动作的总预算。</summary>
	public int ActionTimeoutMs { get; init; } = 20_000;

	/// <summary>树里最多输出多少个节点。</summary>
	public int TreeMaxNodes { get; init; } = 800;

	/// <summary>树里相对应用根最多往下走几层。</summary>
	public int TreeMaxDepth { get; init; } = 12;

	/// <summary>单个应用最多输出多少节点：一个文件网格能吃掉整份预算。</summary>
	public int TreePerAppNodes { get; init; } = 200;

	/// <summary>树文本的字符上限，超了就截断。</summary>
	public int TreeMaxChars { get; init; } = 48_000;

	/// <summary>整棵树抓取的时间上限，超了就返回已经拿到的部分。</summary>
	public int TreeBudgetMs { get; init; } = 6_000;
}

using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// <summary>
/// 这些测试共用同一块 X 屏幕：一个用例移动指针、另一个回读光标位置，并行跑就会互相抢。
/// 串行化是唯一稳的做法，别指望用例之间不碰同一份全局状态。
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class X11DisplayCollection
{
	/// <summary>集合名。</summary>
	public const string Name = "x11-display";
}

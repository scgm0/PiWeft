using PiWeft.ComputerUse.Linux;
using Xunit;

namespace PiWeft.ComputerUse.Tests;

/// 树文本与元素列表必须一一对应：模型照着文本里的编号去点，错一位就点到别的控件。
public sealed class AtSpiTreeTests
{
	[Fact]
	public void ScalesCoordinatesToTheScreenshotWhenItWasShrunk()
	{
		var tree = AtSpiTree.Render(Snapshot(Node("push button", "OK", 300, 100, 80, 40)), 4_000, scale: 0.5);

		Assert.Contains("(150, 50 40x20)", tree.Text, StringComparison.Ordinal);
		Assert.Equal(150, tree.Elements[0].X);
		Assert.Equal(20, tree.Elements[0].Height);
	}

	[Fact]
	public void MarksTheActiveWindowEvenWhenItHasNoRef()
	{
		// 窗口角色本身不可动，但 {active} 是模型判断「这个窗口在前台」的唯一信号。
		var tree = AtSpiTree.Render(Snapshot(Node("frame", "piweft", 0, 0, 800, 600, canAct: false, active: true)), 4_000);

		Assert.Contains("{active}", tree.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("[ref=", tree.Text, StringComparison.Ordinal);
		Assert.Empty(tree.Elements);
	}

	[Fact]
	public void MarksFocusOnANonActableElement()
	{
		var tree = AtSpiTree.Render(Snapshot(Node("document", "readme", 0, 0, 800, 600, canAct: false, focused: true)), 4_000);

		Assert.Contains("{focused}", tree.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void KeepsElementsAndTextInStepWhenTheBudgetRunsOut()
	{
		var nodes = Enumerable.Range(0, 40)
			.Select(index => Node("push button", $"button {index}", index, 0, 10, 10))
			.ToArray();
		var unlimited = AtSpiTree.Render(Snapshot(nodes), 100_000);

		// 逐步收紧预算，每次 Elements 的数量都要和文本里出现过的 ref 数量一致。
		for (var limit = 1_000; limit <= unlimited.Text.Length + 200; limit += 37)
		{
			var tree = AtSpiTree.Render(Snapshot(nodes), limit);
			var refs = System.Text.RegularExpressions.Regex.Matches(tree.Text, @"\[ref=(e\d+)\]").Count;
			Assert.Equal(tree.Elements.Count, refs);
			Assert.Equal(refs, tree.Elements.Select(static element => element.Ref).Distinct().Count());
		}
	}

	[Fact]
	public void ClearsIndentWhenTheApplicationChanges()
	{
		var nodes = new[]
		{
			Node("frame", "first", 0, 0, 10, 10, app: "one"),
			Node("push button", "a", 0, 0, 10, 10, app: "one", depth: 2),
			Node("frame", "second", 0, 0, 10, 10, app: "two"),
			Node("push button", "b", 0, 0, 10, 10, app: "two", depth: 2),
		};

		var tree = AtSpiTree.Render(Snapshot(nodes), 4_000);
		// 第二个应用的按钮缩进不能继承上一个应用残留的深度栈。
		Assert.Contains("\n  - push button \"b\"", tree.Text, StringComparison.Ordinal);
	}

	private static AtSpiSnapshot Snapshot(params AtSpiNode[] nodes) => new(nodes, nodes.Select(static node => node.App).Distinct().Count(), false);

	private static AtSpiNode Node(
		string role,
		string name,
		int x,
		int y,
		int width,
		int height,
		string app = "app",
		int depth = 1,
		bool canAct = true,
		bool focused = false,
		bool active = false) =>
		new(":1.1", "/x", app, depth, role, name, new AtSpiRect(x, y, width, height), canAct, focused, active);
}

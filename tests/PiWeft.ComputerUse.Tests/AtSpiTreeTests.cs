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

	[Fact]
	public void SecondReadOfTheSameDesktopReturnsOnlyChanges()
	{
		var nodes = new[]
		{
			Node("frame", "win", 0, 0, 800, 600, path: "/w", canAct: false),
			Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok"),
			Node("push button", "Cancel", 100, 10, 80, 40, path: "/w/cancel"),
		};
		var state = new AtSpiTreeState();

		var first = AtSpiTree.Render(Snapshot(nodes), 4_000, 1, state);
		Assert.False(first.Diff);
		Assert.Equal(2, first.Elements.Count);
		Assert.Contains("push button \"OK\"", first.Text, StringComparison.Ordinal);

		var second = AtSpiTree.Render(Snapshot(nodes), 4_000, 1, state);
		Assert.True(second.Diff);
		Assert.Equal(0, second.Changed);
		Assert.Equal(3, second.Unchanged);
		Assert.Equal(string.Empty, second.Text);
		// 没变的控件仍留在元素列表里：模型手里还有上一份快照的 ref。
		Assert.Equal(first.Elements.Select(static element => element.Ref), second.Elements.Select(static element => element.Ref));
	}

	[Fact]
	public void OnlyTheChangedRowIsListedAndItsRefStaysTheSame()
	{
		var nodes = new[]
		{
			Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok"),
			Node("push button", "Cancel", 100, 10, 80, 40, path: "/w/cancel"),
		};
		var state = new AtSpiTreeState();
		var first = AtSpiTree.Render(Snapshot(nodes), 4_000, 1, state);

		var renamed = new[]
		{
			Node("push button", "Apply", 10, 10, 80, 40, path: "/w/ok"),
			Node("push button", "Cancel", 100, 10, 80, 40, path: "/w/cancel"),
		};
		var second = AtSpiTree.Render(Snapshot(renamed), 4_000, 1, state);

		Assert.Equal(1, second.Changed);
		Assert.Equal(1, second.Unchanged);
		Assert.Contains("Apply", second.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("Cancel", second.Text, StringComparison.Ordinal);
		Assert.Equal(first.Elements[0].Ref, second.Elements[0].Ref);
	}

	[Fact]
	public void ARefComesBackWhenItsNodeReappears()
	{
		var ok = Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok");
		var state = new AtSpiTreeState();
		var first = AtSpiTree.Render(Snapshot(ok), 4_000, 1, state);

		// 中间读一次别的窗口：这个按钮不在这次快照里，下次回来要按「新增」报出来。
		AtSpiTree.Render(Snapshot(Node("frame", "other", 0, 0, 10, 10, path: "/o", canAct: false)), 4_000, 1, state);
		var again = AtSpiTree.Render(Snapshot(ok), 4_000, 1, state);

		Assert.Equal(1, again.Changed);
		Assert.Equal(first.Elements[0].Ref, again.Elements[0].Ref);
	}

	[Fact]
	public void MovingAWindowShowsTheRowAgainWithFreshCoordinates()
	{
		var state = new AtSpiTreeState();
		AtSpiTree.Render(Snapshot(Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok")), 4_000, 1, state);

		// 坐标参与 diff：窗口被拖动后模型手里的旧坐标会点偏，这一行必须重新给出来。
		var moved = AtSpiTree.Render(
			Snapshot(Node("push button", "OK", 40, 60, 80, 40, path: "/w/ok")), 4_000, 1, state);

		Assert.Equal(1, moved.Changed);
		Assert.Contains("(40, 60 80x40)", moved.Text, StringComparison.Ordinal);
		Assert.Equal(40, moved.Elements[0].X);
	}

	[Fact]
	public void TheApplicationHeaderComesBackWithTheFirstChangedRow()
	{
		var state = new AtSpiTreeState();
		var nodes = new[]
		{
			Node("frame", "win", 0, 0, 800, 600, path: "/w", canAct: false),
			Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok"),
		};
		AtSpiTree.Render(Snapshot(nodes), 4_000, 1, state);

		// 窗口标题行没变、按钮变了：省略标题行之后控件不能失去它所属的应用。
		var changed = new[]
		{
			nodes[0],
			Node("push button", "Apply", 10, 10, 80, 40, path: "/w/ok"),
		};
		var second = AtSpiTree.Render(Snapshot(changed), 4_000, 1, state);

		Assert.Equal(1, second.Changed);
		Assert.StartsWith("# app", second.Text, StringComparison.Ordinal);
		Assert.Contains("Apply", second.Text, StringComparison.Ordinal);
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
		bool active = false,
		string path = "/x") =>
		new(":1.1", path, app, depth, role, name, new AtSpiRect(x, y, width, height), canAct, focused, active);

	[Fact]
	public void ANodeThatDisappearsIsCountedButKeepsItsNumber()
	{
		var ok = Node("push button", "OK", 10, 10, 80, 40, path: "/w/ok");
		var cancel = Node("push button", "Cancel", 100, 10, 80, 40, path: "/w/cancel");
		var state = new AtSpiTreeState();
		var first = AtSpiTree.Render(Snapshot(ok, cancel), 4_000, 1, state);
		var okRef = first.Elements[0].Ref;

		var second = AtSpiTree.Render(Snapshot(ok), 4_000, 1, state);

		Assert.Equal(1, second.Removed);
		Assert.Equal(0, second.Changed);
		Assert.Single(second.Elements);
		// 同一个控件回来还是同一个号：路径没变，模型手里的 ref 不该白扔。
		Assert.Equal(okRef, second.Elements[0].Ref);
	}
}

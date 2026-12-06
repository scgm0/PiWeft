using System.Text.Json.Nodes;
using Xunit;

namespace PiWeft.BrowserUser.Tests;

/// AX 树渲染：压掉包装层、按父名去重、给可操作节点发 ref、按预算截断。
/// 这些都是纯函数，不需要真的开浏览器。
public sealed class AxTreeTests
{
	private static JsonObject Node(
		string id,
		string role,
		string? name = null,
		int? backend = null,
		bool ignored = false,
		string? parent = null,
		params string[] children)
	{
		var node = new JsonObject
		{
			["nodeId"] = id,
			["ignored"] = ignored,
			["role"] = new JsonObject { ["type"] = "role", ["value"] = role },
		};
		if (name is not null)
		{
			node["name"] = new JsonObject { ["type"] = "computedString", ["value"] = name };
		}

		if (backend is not null)
		{
			node["backendDOMNodeId"] = backend.Value;
		}

		if (parent is not null)
		{
			node["parentId"] = parent;
		}

		if (children.Length > 0)
		{
			var array = new JsonArray();
			foreach (var child in children)
			{
				array.Add((JsonNode)child);
			}

			node["childIds"] = array;
		}

		return node;
	}

	[Fact]
	public void ReadingTheSameTreeTwiceWithAStateReturnsNoRows()
	{
		var tree = Tree(
			Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3"]),
			Node("2", "link", "Docs", backend: 5, parent: "1"),
			Node("3", "button", "Search", backend: 6, parent: "1"));
		var state = new AxTreeState();

		var first = AxTree.FromJsonArray(tree, new BrowserOptions(), state);
		Assert.False(first.Diff);
		Assert.Equal(3, first.Changed);

		var second = AxTree.FromJsonArray(tree, new BrowserOptions(), state);
		Assert.True(second.Diff);
		Assert.Equal(0, second.Changed);
		Assert.Equal(3, second.Unchanged);
		Assert.Equal(string.Empty, second.Text.TrimEnd('\n'));
		// 编号跨读取保留，模型手里的 e2 还是那个链接。
		Assert.Equal(5, second.Refs["e2"]);
	}

	[Fact]
	public void OnlyTheChangedNodeReappearsAndKeepsItsRef()
	{
		var state = new AxTreeState();
		AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3"]),
				Node("2", "link", "Docs", backend: 5, parent: "1"),
				Node("3", "button", "Search", backend: 6, parent: "1")),
			new BrowserOptions(),
			state);

		var second = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3"]),
				Node("2", "link", "Docs", backend: 5, parent: "1"),
				Node("3", "button", "Submit", backend: 6, parent: "1")),
			new BrowserOptions(),
			state);

		Assert.Equal(1, second.Changed);
		var line = Assert.Single(second.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries));
		Assert.Equal("  - button \"Submit\" [ref=e3]", line);
		Assert.Equal(6, second.Refs["e3"]);
	}

	private static JsonArray Tree(params JsonObject[] nodes)
	{
		var array = new JsonArray();
		foreach (var node in nodes)
		{
			array.Add((JsonNode)node);
		}

		return array;
	}

	[Fact]
	public void InteractiveNodesCarrySequentialRefs()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3"]),
				Node("2", "link", "Docs", backend: 5, parent: "1"),
				Node("3", "button", "Search", backend: 6, parent: "1")),
			new BrowserOptions());

		Assert.Contains("- RootWebArea \"Example\" [ref=e1]", render.Text, StringComparison.Ordinal);
		Assert.Contains("  - link \"Docs\" [ref=e2]", render.Text, StringComparison.Ordinal);
		Assert.Contains("  - button \"Search\" [ref=e3]", render.Text, StringComparison.Ordinal);
		Assert.Equal(5, render.Refs["e2"]);
		Assert.Equal(6, render.Refs["e3"]);
		Assert.Equal(3, render.ElementCount);
		Assert.False(render.Truncated);
	}

	[Fact]
	public void IgnoredWrappersDisappearButTheirChildrenStay()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "generic", ignored: true, parent: "1", children: ["3"]),
				Node("3", "link", "Docs", backend: 5, parent: "2")),
			new BrowserOptions());

		Assert.DoesNotContain("generic", render.Text, StringComparison.Ordinal);
		// 包装层被压掉后子节点顶替它的层级，不额外缩进。
		var line = render.Text.Split('\n').Single(l => l.Contains("link", StringComparison.Ordinal));
		Assert.Equal("  - link \"Docs\" [ref=e2]", line);
	}

	[Fact]
	public void NamelessContainersAreFlattened()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "main", parent: "1", children: ["3"]),
				Node("3", "button", "Go", backend: 7, parent: "2")),
			new BrowserOptions());

		Assert.DoesNotContain("main", render.Text, StringComparison.Ordinal);
		Assert.Contains("  - button \"Go\" [ref=e2]", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void StaticTextThatRepeatsTheParentNameIsDropped()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "button", "Search", backend: 5, parent: "1", children: ["3"]),
				Node("3", "StaticText", "Search", parent: "2")),
			new BrowserOptions());

		// 只剩 RootWebArea 与按钮两行：重复父名的 StaticText 不单独成行。
		Assert.Equal(2, render.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
		Assert.Contains("  - button \"Search\" [ref=e2]", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void DistinctStaticTextIsKept()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "paragraph", parent: "1", children: ["3"]),
				Node("3", "StaticText", "Hello world", parent: "2")),
			new BrowserOptions());

		Assert.Contains("- StaticText \"Hello world\"", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void NamesAreCollapsedAndTruncated()
	{
		var render = AxTree.FromJsonArray(
			Tree(Node("1", "button", "  many\n\tspaces   here  ", backend: 5)),
			new BrowserOptions { MaxNameChars = 12 });

		Assert.Contains("- button \"many spaces …\"", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void TheElementBudgetStopsTheTreeAndFlagsTruncation()
	{
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3", "4"]),
				Node("2", "button", "A", backend: 5, parent: "1"),
				Node("3", "button", "B", backend: 6, parent: "1"),
				Node("4", "button", "C", backend: 7, parent: "1")),
			new BrowserOptions { MaxSnapshotElements = 3 });

		Assert.True(render.Truncated);
		Assert.Equal(3, render.ElementCount);
		Assert.Contains("\"A\"", render.Text, StringComparison.Ordinal);
		Assert.Contains("\"B\"", render.Text, StringComparison.Ordinal);
		Assert.DoesNotContain("\"C\"", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void StatesAndValuesComeFromProperties()
	{
		var button = Node("2", "checkbox", "Remember me", backend: 5, parent: "1");
		var properties = new JsonArray
		{
			(JsonNode)new JsonObject
			{
				["name"] = "checked",
				["value"] = new JsonObject { ["type"] = "tristate", ["value"] = "true" },
			},
			(JsonNode)new JsonObject
			{
				["name"] = "disabled",
				["value"] = new JsonObject { ["type"] = "boolean", ["value"] = true },
			},
		};
		button["properties"] = properties;

		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				button),
			new BrowserOptions());

		Assert.Contains("{checked=true disabled=true}", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void CrossOriginIframeNodesStayVisible()
	{
		// CDP 给的是内部角色 Iframe（首字母大写），写成小写会让整块从快照里消失。
		var render = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "Iframe", backend: 8, parent: "1")),
			new BrowserOptions());

		Assert.Contains("  - Iframe [ref=e2]", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void NodesWithoutBackendIdsGetNoRef()
	{
		var render = AxTree.FromJsonArray(
			Tree(Node("1", "RootWebArea", "Example", children: ["2"]), Node("2", "button", "Go", parent: "1")),
			new BrowserOptions());

		Assert.Empty(render.Refs);
		Assert.DoesNotContain("[ref=", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void NumericValuesAreShown()
	{
		// 数字输入框与滑块的 value 是 number，不是字符串。
		var node = Node("1", "spinbutton", "Count", backend: 1);
		node["value"] = new JsonObject { ["type"] = "number", ["value"] = 42 };

		var render = AxTree.FromJsonArray(Tree(node), new BrowserOptions());

		Assert.Contains("= \"42\"", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void ASnapshotCharBudgetAtTheSettingsMinimumStillRenders()
	{
		// 设置允许的下限是 1000；容量预估的下限 1024 不能大过它。
		var render = AxTree.FromJsonArray(
			Tree(Node("1", "button", "Go", backend: 1)),
			new BrowserOptions { MaxSnapshotChars = 1_000 });

		Assert.Contains("- button \"Go\"", render.Text, StringComparison.Ordinal);
	}

	[Fact]
	public void TheRawCdpResponseShapeRendersLikeTheArrayShape()
	{
		var nodes = Tree(
			Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
			Node("2", "link", "Docs \"q\"\nnext", backend: 5, parent: "1"));
		var raw = System.Text.Encoding.UTF8.GetBytes(
			new JsonObject { ["nodes"] = nodes.DeepClone() }.ToJsonString());

		Assert.Equal(
			AxTree.FromJsonArray(nodes, new BrowserOptions()).Text,
			AxTree.Render(raw, new BrowserOptions()).Text);
	}

	[Fact]
	public void EmptyOrMissingTreesRenderNothing()
	{
		Assert.Equal(string.Empty, AxTree.FromJsonArray(null, new BrowserOptions()).Text);
		Assert.Equal(string.Empty, AxTree.FromJsonArray(new JsonArray(), new BrowserOptions()).Text);
	}

	[Fact]
	public void VanishedNodesAreCountedAndTheirRefsAreDropped()
	{
		var state = new AxTreeState();
		AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2", "3"]),
				Node("2", "link", "Docs", backend: 5, parent: "1"),
				Node("3", "button", "Search", backend: 6, parent: "1")),
			new BrowserOptions(),
			state);

		var second = AxTree.FromJsonArray(
			Tree(
				Node("1", "RootWebArea", "Example", backend: 1, children: ["2"]),
				Node("2", "link", "Docs", backend: 5, parent: "1")),
			new BrowserOptions(),
			state);

		Assert.Equal(1, second.Removed);
		Assert.Equal(0, second.Changed);
		// 按钮没了，它的号不能留在表里——同一个号回来时会指向别的元素。
		Assert.False(second.Refs.ContainsKey("e3"));
		Assert.Equal(2, second.Refs.Count);
	}

	[Fact]
	public void ATruncatedPageStaysTruncatedOnASubsequentUnchangedRead()
	{
		var nodes = new List<JsonObject>();
		for (var index = 0; index < 40; index++)
		{
			nodes.Add(Node((index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), "link",
				$"link number {index} with a long enough name", backend: index + 2));
		}

		var state = new AxTreeState();
		var options = new BrowserOptions { MaxSnapshotChars = 600 };
		var first = AxTree.FromJsonArray(Tree([.. nodes.Select(static node => (JsonObject)node.DeepClone())]), options, state);
		Assert.True(first.Truncated);

		var second = AxTree.FromJsonArray(Tree([.. nodes.Select(static node => (JsonObject)node.DeepClone())]), options, state);
		// 第二次正文是空的，但页面的大小没变，截断标记必须还在。
		Assert.Empty(second.Text);
		Assert.True(second.Truncated);
		Assert.Equal(first.ElementCount, second.ElementCount);
	}

	[Fact]
	public void MultipleRootsWithoutBackendIdsDoNotShareKeys()
	{
		var state = new AxTreeState();
		var tree = Tree(
			Node("1", "RootWebArea", "First", children: ["2"]),
			Node("2", "link", "Docs", parent: "1"),
			Node("3", "RootWebArea", "Second", children: ["4"]),
			Node("4", "link", "Mail", parent: "3"));

		var first = AxTree.FromJsonArray(tree, new BrowserOptions(), state);
		Assert.Equal(4, first.Changed);

		var second = AxTree.FromJsonArray(tree, new BrowserOptions(), state);
		Assert.Equal(0, second.Changed);
		Assert.Equal(4, second.Unchanged);
	}

	[Fact]
	public void AnEmptyTreeForgetsThePreviousOne()
	{
		var state = new AxTreeState();
		AxTree.FromJsonArray(
			Tree(Node("1", "button", "Go", backend: 1)),
			new BrowserOptions(),
			state);

		var empty = AxTree.FromJsonArray(null, new BrowserOptions(), state);
		Assert.True(empty.Diff);
		Assert.Empty(empty.Refs);

		// 文档回来时按新文档处理，不从旧行里认领「没变」。
		var again = AxTree.FromJsonArray(
			Tree(Node("1", "button", "Go", backend: 1)),
			new BrowserOptions(),
			state);
		Assert.Equal(1, again.Changed);
		Assert.Contains("Go", again.Text, StringComparison.Ordinal);
	}
}

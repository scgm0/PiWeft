using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

/// <summary>提交图 swimlane 算法：线性、分叉/合并、父 lane 去重与宽度上限。</summary>
public sealed class GitCommitGraphTests
{
	private static GitCommitEntry Commit(string hash, params string[] parents) => new(
		hash,
		"author",
		"author@example.com",
		DateTimeOffset.UnixEpoch,
		parents,
		[],
		hash);

	[Fact]
	public void LinearHistoryKeepsOneLane()
	{
		var rows = GitCommitGraph.Build([
			Commit("c", "b"),
			Commit("b", "a"),
			Commit("a"),
		]);

		Assert.All(rows, row => Assert.Equal(0, row.NodeIndex));
		Assert.Equal(["b"], rows[0].Output.Select(static node => node.Id));
		Assert.Equal(["a"], rows[1].Output.Select(static node => node.Id));
		Assert.Empty(rows[2].Output);
	}

	[Fact]
	public void MergeIntroducesASecondLaneAndClosesIt()
	{
		var rows = GitCommitGraph.Build([
			Commit("merge", "main-parent", "feature-parent"),
			Commit("main-parent", "base"),
			Commit("feature-parent", "base"),
			Commit("base"),
		]);

		Assert.Equal(2, rows[0].Output.Count);
		Assert.Contains(rows[0].Output, static node => node.Id == "main-parent");
		Assert.Contains(rows[0].Output, static node => node.Id == "feature-parent");
		Assert.NotEqual(rows[0].Output[0].Color, rows[0].Output[1].Color);
		Assert.Equal(["base", "feature-parent"], rows[1].Output.Select(static node => node.Id));
		// 父 base 在两条线汇合后只保留一条，不能重复占两个 lane。
		Assert.Equal(["base"], rows[2].Output.Select(static node => node.Id));
		Assert.Empty(rows[3].Output);
		Assert.All(rows, static row => Assert.Equal(row.Output.Count, row.Output.Select(static node => node.Id).Distinct().Count()));
	}

	[Fact]
	public void SideBranchParentIsPulledIntoMainLaneWhenTheyJoin()
	{
		var rows = GitCommitGraph.Build([
			Commit("main", "base"),
			Commit("side", "base"),
			Commit("base"),
		]);

		// main 与 side 是不同分支的顶端，base 只占一条 lane，且继承先到者 main 的颜色。
		Assert.Equal(["base"], rows[0].Output.Select(static node => node.Id));
		Assert.Equal(1, rows[1].NodeIndex);
		Assert.Equal(1, rows[1].NodeColor);
		Assert.Equal(["base"], rows[1].Output.Select(static node => node.Id));
		Assert.Equal(rows[0].Output[0].Color, rows[1].Output[0].Color);
		Assert.Equal(0, rows[2].NodeIndex);
		Assert.Equal(rows[0].Output[0].Color, rows[2].NodeColor);
	}

	[Fact]
	public void MergedMainBranchStaysStraightAndKeepsItsColor()
	{
		var rows = GitCommitGraph.Build([
			Commit("merge", "main", "side"),
			Commit("side", "base"),
			Commit("main", "base"),
			Commit("base"),
		]);

		// merge 节点在主分支 lane 0，侧分支从 lane 1 分叉；两条线各自保持颜色。
		Assert.Equal(0, rows[0].NodeIndex);
		Assert.Equal(0, rows[0].NodeColor);
		Assert.Equal(["main", "side"], rows[0].Output.Select(static node => node.Id));
		Assert.NotEqual(rows[0].Output[0].Color, rows[0].Output[1].Color);

		// side 的父 base 留在侧分支 lane 1。
		Assert.Equal(1, rows[1].NodeIndex);
		Assert.Equal(["main", "base"], rows[1].Output.Select(static node => node.Id));
		Assert.Equal(rows[0].Output[1].Color, rows[1].NodeColor);
		Assert.Equal(rows[0].Output[1].Color, rows[1].Output[1].Color);

		// main 的父 base 与侧分支的 base 汇合，回到主分支 lane 0 并继承主分支颜色。
		Assert.Equal(0, rows[2].NodeIndex);
		Assert.Equal(["base"], rows[2].Output.Select(static node => node.Id));
		Assert.Equal(rows[0].Output[0].Color, rows[2].NodeColor);
		Assert.Equal(rows[0].Output[0].Color, rows[2].Output[0].Color);
		Assert.Equal(0, rows[3].NodeIndex);
		Assert.Equal(rows[0].Output[0].Color, rows[3].NodeColor);
	}

	[Fact]
	public void ParentLaneOnTheRightIsMovedIntoCurrentLane()
	{
		var rows = GitCommitGraph.Build([
			Commit("merge", "c", "x", "p"),
			Commit("c", "p"),
			Commit("x", "base"),
			Commit("p", "base"),
			Commit("base"),
		]);

		Assert.Equal(["c", "x", "p"], rows[0].Output.Select(static node => node.Id));
		Assert.Equal(0, rows[1].NodeIndex);
		Assert.Equal("p", rows[1].Output[0].Id);
		Assert.Equal(rows[0].Output[0].Color, rows[1].Output[0].Color);
		Assert.Equal(["p", "x"], rows[1].Output.Select(static node => node.Id));
		Assert.All(rows, static row => Assert.Equal(row.Output.Count, row.Output.Select(static node => node.Id).Distinct().Count()));
	}

	[Fact]
	public void OctopusMergeAddsParentsOnceWithDistinctLanes()
	{
		var rows = GitCommitGraph.Build([
			Commit("merge", "a", "b", "c"),
			Commit("a", "base"),
			Commit("b", "base"),
			Commit("c", "base"),
			Commit("base"),
		]);

		Assert.Equal(["a", "b", "c"], rows[0].Output.Select(static node => node.Id));
		Assert.Equal(3, rows[0].Output.Select(static node => node.Color).Distinct().Count());
		Assert.Equal(["base"], rows[3].Output.Select(static node => node.Id));
		Assert.Empty(rows[4].Output);
	}

	[Fact]
	public void RandomTopologicalHistoriesKeepLaneInvariants()
	{
		var random = new Random(20261110);
		for (var run = 0; run < 200; run++)
		{
			var count = random.Next(1, 60);
			var hashes = Enumerable.Range(0, count).Select(static index => $"c{index}").ToArray();
			var commits = new List<GitCommitEntry>(count);
			for (var index = 0; index < count; index++)
			{
				var parents = new List<string>(2);
				for (var parentIndex = index + 1; parentIndex < count; parentIndex++)
				{
					if (random.NextDouble() < 0.15 || parentIndex == index + 1 && random.NextDouble() < 0.7)
					{
						parents.Add(hashes[parentIndex]);
					}
				}

				commits.Add(Commit(hashes[index], [.. parents]));
			}

			var rows = GitCommitGraph.Build(commits);
			foreach (var row in rows)
			{
				Assert.InRange(row.NodeColor, 0, GitCommitGraph.ColorCount - 1);
				Assert.Equal(row.Output.Count, row.Output.Select(static node => node.Id).Distinct().Count());
				Assert.Equal(row.Input.Count, row.Input.Select(static node => node.Id).Distinct().Count());
				Assert.DoesNotContain(row.Output, node => node.Id == row.Commit.Hash);
				Assert.All(row.Output, static node => Assert.InRange(node.Color, 0, GitCommitGraph.ColorCount - 1));
				var inputIndex = -1;
				var inputColor = -1;
				for (var index = 0; index < row.Input.Count; index++)
				{
					if (row.Input[index].Id == row.Commit.Hash)
					{
						inputIndex = index;
						inputColor = row.Input[index].Color;
						break;
					}
				}

				Assert.Equal(inputIndex < 0 ? row.Input.Count : inputIndex, row.NodeIndex);
				if (inputIndex >= 0)
				{
					Assert.Equal(inputColor, row.NodeColor);
				}

				foreach (var parent in row.Commit.Parents)
				{
					Assert.Contains(row.Output, node => node.Id == parent);
				}

				foreach (var node in row.Input)
				{
					if (node.Id != row.Commit.Hash)
					{
						Assert.Contains(row.Output, output => output.Id == node.Id);
					}
				}
			}
		}
	}

	[Fact]
	public void BranchTipColorAvoidsActiveLaneColors()
	{
		var commits = Enumerable.Range(0, 7)
			.Select(index => Commit($"tip{index}", "base"))
			.Append(Commit("base"))
			.ToArray();
		var rows = GitCommitGraph.Build(commits);

		var baseColor = rows[0].Output[0].Color;
		for (var index = 1; index < 7; index++)
		{
			Assert.NotEqual(baseColor, rows[index].NodeColor);
		}
	}

	[Fact]
	public void TruncatedHistoryLeavesPendingParentLaneOpen()
	{
		var rows = GitCommitGraph.Build([Commit("head", "parent-not-listed")]);

		var row = Assert.Single(rows);
		Assert.Equal(0, row.NodeIndex);
		Assert.Equal(["parent-not-listed"], row.Output.Select(static node => node.Id));
		Assert.Equal(2 * GitCommitGraph.LaneWidth, GitCommitGraph.Width(row));
	}

	[Fact]
	public void EmptyHistoryBuildsNoRows()
	{
		Assert.Empty(GitCommitGraph.Build([]));
	}

	[Fact]
	public void WidthIsCappedAtEightVisibleLanes()
	{
		var row = new GitGraphRow(
			Commit("head"),
			Enumerable.Range(0, 12).Select(index => new GitGraphNode($"lane-{index}", index)).ToArray(),
			Enumerable.Range(0, 12).Select(index => new GitGraphNode($"lane-{index}", index)).ToArray(),
			0);

		Assert.Equal((GitCommitGraph.MaxVisibleLanes + 1) * GitCommitGraph.LaneWidth, GitCommitGraph.Width(row));
	}

	[Fact]
	public void WidthCoversNodeLaneWhenParentsAlreadyExist()
	{
		var rows = GitCommitGraph.Build([
			Commit("a", "base"),
			Commit("b", "base"),
			Commit("base"),
		]);

		// b 不在输入 lane 中，节点落在末尾 lane 1，宽度必须把它算进去。
		Assert.Equal(1, rows[1].NodeIndex);
		Assert.Equal((rows[1].NodeIndex + 2) * GitCommitGraph.LaneWidth, GitCommitGraph.Width(rows[1]));
	}
}

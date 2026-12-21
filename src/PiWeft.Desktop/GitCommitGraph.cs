using System.Runtime.InteropServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;

namespace PiWeft.Desktop;

internal readonly record struct GitGraphNode(string Id, int Color);

internal sealed record GitGraphRow(
	GitCommitEntry Commit,
	IReadOnlyList<GitGraphNode> Input,
	IReadOnlyList<GitGraphNode> Output,
	int NodeIndex,
	int NodeColor = 0);

internal static class GitCommitGraph
{
	public const int LaneWidth = 14;
	public const int RowHeight = 28;
	public const int MaxVisibleLanes = 8;
	public const int ColorCount = 6;

	/// <summary>按提交顺序构建每行的泳道。</summary>
	public static IReadOnlyList<GitGraphRow> Build(IReadOnlyList<GitCommitEntry> commits)
	{
		List<GitGraphRow> rows = [with(capacity: commits.Count)];
		// 上一行的输出就是下一行的输入，构建时只读它，不再复制。
		List<GitGraphNode> input = [];
		var nextColorIndex = 0;

		int NextColor(ReadOnlySpan<GitGraphNode> lanes)
		{
			for (var offset = 0; offset < ColorCount; offset++)
			{
				var candidate = nextColorIndex + offset;
				if (candidate >= ColorCount)
				{
					candidate -= ColorCount;
				}

				if (!ColorInUse(lanes, candidate))
				{
					nextColorIndex = candidate + 1 == ColorCount ? 0 : candidate + 1;
					return candidate;
				}
			}

			var fallback = nextColorIndex;
			nextColorIndex = nextColorIndex + 1 == ColorCount ? 0 : nextColorIndex + 1;
			return fallback;
		}

		for (var commitIndex = 0; commitIndex < commits.Count; commitIndex++)
		{
			var commit = commits[commitIndex];
			var inputSpan = CollectionsMarshal.AsSpan(input);
			var inputIndex = IndexOf(inputSpan, commit.Hash);
			var nodeIndex = inputIndex < 0 ? input.Count : inputIndex;
			var nodeColor = inputIndex >= 0 ? inputSpan[inputIndex].Color
				: commit.Parents.Count > 0 ? NextColor(inputSpan) : 0;
			List<GitGraphNode> output = [with(capacity: input.Count + commit.Parents.Count)];

			for (var index = 0; index < inputSpan.Length; index++)
			{
				var node = inputSpan[index];
				if (!string.Equals(node.Id, commit.Hash, StringComparison.Ordinal))
				{
					output.Add(node);
				}
			}

			for (var parentIndex = 0; parentIndex < commit.Parents.Count; parentIndex++)
			{
				var parent = commit.Parents[parentIndex];
				var existingIndex = IndexOf(CollectionsMarshal.AsSpan(output), parent);
				if (existingIndex >= 0)
				{
					// 两条线在父处汇合，保留靠左那条；当前分支更靠左时把父拉回当前 lane 并继承颜色。
					if (parentIndex == 0)
					{
						if (existingIndex > nodeIndex)
						{
							output.RemoveAt(existingIndex);
							output.Insert(Math.Min(nodeIndex, output.Count), new GitGraphNode(parent, nodeColor));
						}
						else if (existingIndex == nodeIndex && output[existingIndex].Color != nodeColor)
						{
							output[existingIndex] = new GitGraphNode(parent, nodeColor);
						}
					}

					continue;
				}

				var parentColor = parentIndex == 0 ? nodeColor : NextColor(CollectionsMarshal.AsSpan(output));
				var insertAt = parentIndex == 0 && inputIndex >= 0
					? Math.Min(nodeIndex, output.Count)
					: output.Count;
				output.Insert(insertAt, new GitGraphNode(parent, parentColor));
			}

			rows.Add(new GitGraphRow(commit, input, output, nodeIndex, nodeColor));
			input = output;
		}

		return rows;
	}

	private static int IndexOf(ReadOnlySpan<GitGraphNode> lanes, string id)
	{
		for (var index = 0; index < lanes.Length; index++)
		{
			if (string.Equals(lanes[index].Id, id, StringComparison.Ordinal))
			{
				return index;
			}
		}

		return -1;
	}

	private static bool ColorInUse(ReadOnlySpan<GitGraphNode> lanes, int color)
	{
		for (var index = 0; index < lanes.Length; index++)
		{
			if (lanes[index].Color == color)
			{
				return true;
			}
		}

		return false;
	}

	public static int Width(GitGraphRow row)
	{
		var lanes = Math.Clamp(
			Math.Max(1, Math.Max(row.Input.Count, Math.Max(row.Output.Count, row.NodeIndex + 1))),
			1,
			MaxVisibleLanes);
		return (lanes + 1) * LaneWidth;
	}
}

/// 一行提交的 lane 绘制：输入 lane 到输出的连接、分叉/合并曲线与节点。
/// 只是数据可视化，不参与命中；点击交给外层提交行按钮。
internal sealed class CommitGraphLanes : FrameworkElement
{
	private GitGraphRow? _row;
	private bool _current;

	public CommitGraphLanes()
	{
		IsHitTestVisible = false;
		VerticalAlignment = VerticalAlignment.Center;
	}

	public void SetRow(GitGraphRow row, bool current)
	{
		_row = row;
		_current = current;
		InvalidateMeasure();
		InvalidateVisual();
	}

	protected override Size MeasureContent(Size availableSize) =>
		_row is null ? new Size(GitCommitGraph.LaneWidth, GitCommitGraph.RowHeight)
			: new Size(GitCommitGraph.Width(_row), GitCommitGraph.RowHeight);

	protected override void OnThemeChanged(Theme oldTheme, Theme newTheme) => InvalidateVisual();

	protected override void OnRender(IGraphicsContext context)
	{
		if (_row is not { } row)
		{
			return;
		}

		var palette = AppTheme.For(Theme);
		ReadOnlySpan<Color> laneColors =
		[
			palette.TextMuted,
			palette.Info,
			palette.Success,
			palette.Thinking,
			palette.Error,
			palette.TextSubtle,
		];
		var originX = Bounds.X;
		var originY = Bounds.Y;
		var height = Bounds.Height;
		var bottom = originY + height;
		var middle = originY + height / 2;
		var commit = row.Commit;
		var nodeVisible = row.NodeIndex < GitCommitGraph.MaxVisibleLanes;
		var nodeIndex = Math.Clamp(row.NodeIndex, 0, GitCommitGraph.MaxVisibleLanes - 1);
		var nodeX = X(nodeIndex);
		var nodeColorIndex = row.NodeColor;
		var nodeColor = LaneColor(laneColors, nodeColorIndex);
		var background = _current ? palette.CardBackgroundAlt : palette.SidebarBackground;

		double X(int lane) => originX + GitCommitGraph.LaneWidth * (lane + 1);

		// 输入 lane：同一 id 在输出里继续走；换道时画一条 S 曲线。超出的 lane 直接裁掉。
		var visibleInput = Math.Min(row.Input.Count, GitCommitGraph.MaxVisibleLanes);
		for (var index = 0; index < visibleInput; index++)
		{
			var node = row.Input[index];
			var from = index;
			if (string.Equals(node.Id, commit.Hash, StringComparison.Ordinal))
			{
				if (nodeVisible)
				{
					context.DrawLine(new Point(X(from), originY), new Point(X(from), middle),
						LaneColor(laneColors, node.Color), 1.5);
				}

				continue;
			}

			var to = OutputLane(row.Output, node.Id);
			if (to < 0)
			{
				context.DrawLine(new Point(X(from), originY), new Point(X(from), middle),
					LaneColor(laneColors, node.Color), 1.5);
				continue;
			}

			if (from == to)
			{
				context.DrawLine(new Point(X(from), originY), new Point(X(from), bottom),
					LaneColor(laneColors, node.Color), 1.5);
			}
			else
			{
				DrawCurve(context, X(from), originY, X(to), bottom, LaneColor(laneColors, node.Color));
			}
		}

		if (!nodeVisible)
		{
			return;
		}

		// 节点到父提交：第一父沿当前分支颜色；合并的额外父用新分支的颜色。
		for (var parentIndex = 0; parentIndex < commit.Parents.Count; parentIndex++)
		{
			var parent = commit.Parents[parentIndex];
			var duplicate = false;
			for (var earlier = 0; earlier < parentIndex; earlier++)
			{
				if (string.Equals(commit.Parents[earlier], parent, StringComparison.Ordinal))
				{
					duplicate = true;
					break;
				}
			}

			if (duplicate)
			{
				continue;
			}

			var parentLane = OutputLane(row.Output, parent);
			if (parentLane < 0)
			{
				continue;
			}

			var colorIndex = parentIndex == 0 ? nodeColorIndex : row.Output[parentLane].Color;
			var color = LaneColor(laneColors, colorIndex);
			if (parentIndex == 0 && parentLane == nodeIndex)
			{
				context.DrawLine(new Point(nodeX, middle), new Point(nodeX, bottom), color, 1.5);
			}
			else
			{
				DrawCurve(context, nodeX, middle, X(parentLane), bottom, color);
			}
		}

		if (commit.Parents.Count > 1)
		{
			context.DrawEllipse(new Rect(nodeX - 6, middle - 6, 12, 12), nodeColor, 1.5);
		}

		context.FillEllipse(new Rect(nodeX - 4.5, middle - 4.5, 9, 9), nodeColor);
		context.DrawEllipse(new Rect(nodeX - 4.5, middle - 4.5, 9, 9), background, 2);
		if (_current)
		{
			context.FillEllipse(new Rect(nodeX - 2, middle - 2, 4, 4), background);
		}
	}

	private static int OutputLane(IReadOnlyList<GitGraphNode> output, string id)
	{
		var count = Math.Min(output.Count, GitCommitGraph.MaxVisibleLanes);
		for (var index = 0; index < count; index++)
		{
			if (string.Equals(output[index].Id, id, StringComparison.Ordinal))
			{
				return index;
			}
		}

		return -1;
	}

	private static void DrawCurve(IGraphicsContext context, double x1, double y1, double x2, double y2, Color color)
	{
		var path = new PathGeometry();
		path.MoveTo(x1, y1);
		path.BezierTo(x1, (y1 + y2) / 2, x2, (y1 + y2) / 2, x2, y2);
		// 冻结后 retained 渲染直接保留引用，不再为每条曲线复制一份路径快照。
		path.Freeze();
		context.DrawPath(path, color, 1.5);
	}

	private static Color LaneColor(ReadOnlySpan<Color> palette, int index)
	{
		var normalized = index % GitCommitGraph.ColorCount;
		return palette[normalized < 0 ? normalized + GitCommitGraph.ColorCount : normalized];
	}
}

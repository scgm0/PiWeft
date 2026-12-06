using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>折叠视图：丢掉被块覆盖的消息，在锚点插入摘要。</summary>
public static class FoldPrune
{
	public const string SummaryHeader = "[Compressed conversation section]";

	private sealed record Anchor(FoldBlock Block, int InsertAt);

	/// <summary>剪掉被块覆盖的消息，在锚点插入摘要；开场用户消息钉住。</summary>
	public static List<FoldItem> BuildView(
		IReadOnlyList<FoldItem> items,
		FoldState state,
		FoldConfig config,
		List<string> warnings,
		IReadOnlySet<string>? covered = null,
		IReadOnlySet<string>? zoneRefs = null)
	{
		// 从没折叠过：无覆盖、无锚点、无孤儿，视图就是原样。
		// 已经折过（哪怕当前都停用）仍走完整流程，外部改写留下的孤儿工具结果要剔掉。
		if (state.Blocks.Count == 0)
		{
			covered ??= state.CoveredMessageIds();
			return FoldCcr.Apply(
				items as List<FoldItem> ?? [.. items],
				config,
				zoneRefs ?? FoldProtect.ComputeProtectedRefs(items, state, config, covered),
				out _);
		}

		covered ??= state.CoveredMessageIds();
		// 保护区的计算每轮一次就够：调用方（引擎）已经把推荐里的同一份结果传进来。
		zoneRefs ??= FoldProtect.ComputeProtectedRefs(items, state, config, covered);
		var firstUserIndex = -1;
		var lastUserIndex = -1;
		for (var index = 0; index < items.Count; index++)
		{
			// 开场钉住按 role 判断（机器注入的 user 消息也算），与内核一致：
			// 请求里一条 user 都没有时严格上游会拒。
			if (items[index].Message is not UserMessage)
			{
				continue;
			}

			firstUserIndex = firstUserIndex < 0 ? index : firstUserIndex;
			lastUserIndex = index;
		}

		var visibleCompressCalls = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in items)
		{
			if (!item.IsCompressTool)
			{
				continue;
			}

			foreach (var callId in item.ToolCallIds)
			{
				visibleCompressCalls.Add(callId);
			}

			if (item.ToolCallId is { Length: > 0 } resultCall)
			{
				visibleCompressCalls.Add(resultCall);
			}
		}

		// 摘要不能插到开头的系统消息之前：provider 只接受系统提示在首位。
		var minAnchor = 0;
		while (minAnchor < items.Count && items[minAnchor].Kind == FoldKind.System)
		{
			minAnchor++;
		}

		// 一次建好条目下标：每个块找锚点是 O(覆盖), 不是 O(消息数)。
		var indexById = new Dictionary<string, int>(items.Count, StringComparer.Ordinal);
		for (var index = 0; index < items.Count; index++)
		{
			indexById[items[index].Id] = index;
		}

		var anchors = new List<Anchor>();
		foreach (var block in state.ActiveBlocks)
		{
			// retired 摘要退出视图，但 covered 仍包含它，原文继续隐藏。
			if (block.Retired)
			{
				continue;
			}

			if (block.CompressCallId is { Length: > 0 } originating &&
				visibleCompressCalls.Contains(originating))
			{
				continue;
			}

			var anchorIds = block.DirectMessageIds.Count > 0 ? block.DirectMessageIds : block.EffectiveMessageIds;
			var earliest = int.MaxValue;
			foreach (var id in anchorIds)
			{
				if (indexById.TryGetValue(id, out var index) && index < earliest)
				{
					earliest = index;
				}
			}

			if (earliest == int.MaxValue)
			{
				earliest = -1;
			}

			// 锚点解析不到时停在最后一条用户消息之前：摘要落在用户当前问题之后，
			// 模型会接着答旧话题。
			if (earliest < 0)
			{
				earliest = lastUserIndex >= 0 ? lastUserIndex : items.Count;
			}

			// 摘要永远排在开场用户消息之后：它同时是 provider 的前缀缓存头。
			if (firstUserIndex >= 0 && earliest <= firstUserIndex)
			{
				earliest = firstUserIndex + 1;
			}

			earliest = Math.Max(earliest, minAnchor);

			anchors.Add(new Anchor(block, earliest));
		}

		anchors.Sort(static (left, right) => left.InsertAt.CompareTo(right.InsertAt));

		var view = new List<FoldItem>(items.Count + anchors.Count);
		var anchorIndex = 0;
		for (var index = 0; index < items.Count; index++)
		{
			while (anchorIndex < anchors.Count && anchors[anchorIndex].InsertAt == index)
			{
				view.Add(SummaryItem(anchors[anchorIndex].Block));
				anchorIndex++;
			}

			var item = items[index];
			// 开场用户消息钉住：即使被块覆盖也留在视图里，否则请求可能一条用户消息都没有。
			if (index == firstUserIndex)
			{
				view.Add(item);
				continue;
			}

			if (covered.Contains(item.Id))
			{
				continue;
			}

			view.Add(item);
		}

		while (anchorIndex < anchors.Count)
		{
			view.Add(SummaryItem(anchors[anchorIndex].Block));
			anchorIndex++;
		}

		// 前向剔除：调用被折掉的结果不能在视图里单独出现，严格上游会拒。
		var openCalls = new HashSet<string>(StringComparer.Ordinal);
		var stripped = new List<FoldItem>(view.Count);
		var droppedResults = 0;
		foreach (var item in view)
		{
			foreach (var callId in item.ToolCallIds)
			{
				openCalls.Add(callId);
			}

			if (item.Kind == FoldKind.ToolResult &&
				item.ToolCallId is { Length: > 0 } resultCall &&
				!openCalls.Contains(resultCall))
			{
				droppedResults++;
				continue;
			}

			stripped.Add(item);
		}

		if (droppedResults > 0)
		{
			warnings.Add($"{droppedResults} tool result(s) had no visible call after folding and were left out of the view.");
		}

		// CCR 在剪枝之后跑：大体积工具结果换成占位符，原文仍在条目上供回取。
		return FoldCcr.Apply(stripped, config, zoneRefs, out _);
	}

	/// <summary>渲染一条摘要消息（仅请求视图，不写会话文件）。</summary>
	public static FoldItem SummaryItem(FoldBlock block)
	{
		// 摘要内容不变时复用上一轮的条目：每轮重建要给每块重新估一次 token，
		// 块多时这段比折叠本身还贵。
		if (block.ViewItem is { } cached &&
			ReferenceEquals(block.ViewItemSummaryKey, block.Summary) &&
			ReferenceEquals(block.ViewItemTopicKey, block.Topic))
		{
			return cached;
		}

		var summary = block.Summary.Trim();
		var header = block.Topic is { Length: > 0 } topic ? $"{SummaryHeader} — {topic}" : SummaryHeader;
		var text = summary.Length == 0 ? header : header + "\n" + summary;
		var message = new UserMessage
		{
			Content = MessageContent.FromText(text),
			CustomType = "context-fold-summary",
			Display = false,
			Timestamp = block.CreatedAt,
		};
		var item = new FoldItem
		{
			Id = "acp_summary_" + block.BlockId,
			Message = message,
			Kind = FoldKind.Summary,
			Text = text,
			Tokens = Compaction.ContextTokens.EstimateTokens(message),
			SummaryOfBlockId = block.BlockId,
		};
		block.ViewItem = item;
		block.ViewItemSummaryKey = block.Summary;
		block.ViewItemTopicKey = block.Topic;
		return item;
	}
}

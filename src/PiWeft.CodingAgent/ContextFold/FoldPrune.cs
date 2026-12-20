using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;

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
			var list = items as List<FoldItem> ?? [.. items];
			if (state.HiddenMessageIds.Count > 0)
			{
				var earlyHiddenIds = new HashSet<string>(state.HiddenMessageIds, StringComparer.Ordinal);
				List<FoldItem> filtered = [with(capacity: list.Count)];
				foreach (var item in list)
				{
					if (!earlyHiddenIds.Contains(item.Id))
					{
						filtered.Add(item);
					}
					else
					{
						item.ClearTaggedCache();
					}
				}

				list = filtered;
			}

			var protectedRefs = zoneRefs ?? FoldProtect.ComputeProtectedRefs(items, state, config, covered);
			var repaired = WithObservations(RepairToolPairs(list, warnings), state);
			var earlyExposed = config.CcrEnabled || config.DeterministicFoldEnabled
				? WithCurrentStepToolResults(repaired, protectedRefs)
				: protectedRefs;
			var earlyDeterministic = FoldDeterministic.Apply(repaired, config, earlyExposed, out _);
			return FoldCcr.Apply(earlyDeterministic, config, earlyExposed, out _);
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

		HashSet<string>? visibleCompressCalls = null;
		foreach (var item in items)
		{
			if (!item.IsCompressTool)
			{
				continue;
			}

			visibleCompressCalls ??= new HashSet<string>(StringComparer.Ordinal);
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
				visibleCompressCalls?.Contains(originating) == true)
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

		List<FoldItem> view = [with(capacity: items.Count + anchors.Count)];
		HashSet<string>? hiddenIds = state.HiddenMessageIds.Count > 0
			? new HashSet<string>(state.HiddenMessageIds, StringComparer.Ordinal)
			: null;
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

			if (hiddenIds is not null && hiddenIds.Contains(item.Id))
			{
				item.ClearTaggedCache();
				continue;
			}

			if (covered.Contains(item.Id))
			{
				item.ClearTaggedCache();
				continue;
			}

			view.Add(item);
		}

		while (anchorIndex < anchors.Count)
		{
			view.Add(SummaryItem(anchors[anchorIndex].Block));
			anchorIndex++;
		}

		// 确定性折叠先跑，CCR 再处理剩下的；原文仍在条目上供回取。
		var stripped = WithObservations(RepairToolPairs(view, warnings), state);
		var exposed = config.CcrEnabled || config.DeterministicFoldEnabled
			? WithCurrentStepToolResults(stripped, zoneRefs)
			: zoneRefs;
		var deterministic = FoldDeterministic.Apply(stripped, config, exposed, out _);
		return FoldCcr.Apply(deterministic, config, exposed, out _);
	}

	/// <summary>
	/// 调用与结果必须成对：前向剔除无调用的结果；反向给无结果的调用补不可用占位，
	/// 避免分支改写、宿主投影或空折叠态留下孤立的 tool_use 被严格上游拒绝。
	/// </summary>
	private static List<FoldItem> RepairToolPairs(IReadOnlyList<FoldItem> view, List<string> warnings)
	{
		var resultCalls = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in view)
		{
			if (item.Kind == FoldKind.ToolResult && item.ToolCallId is { Length: > 0 } present)
			{
				resultCalls.Add(present);
			}
		}

		var openCalls = new HashSet<string>(StringComparer.Ordinal);
		List<FoldItem>? stripped = null;
		var droppedResults = 0;
		var missingResults = 0;
		for (var index = 0; index < view.Count; index++)
		{
			var item = view[index];
			foreach (var callId in item.ToolCallIds)
			{
				openCalls.Add(callId);
			}

			if (item.Kind == FoldKind.ToolResult &&
				item.ToolCallId is { Length: > 0 } resultCall &&
				!openCalls.Contains(resultCall))
			{
				droppedResults++;
				item.ClearTaggedCache();
				stripped ??= [.. view.Take(index)];
				continue;
			}

			if (item.Message is not AssistantMessage assistant)
			{
				stripped?.Add(item);
				continue;
			}

			List<ToolCall>? missing = null;
			foreach (var block in assistant.Content)
			{
				if (block is not ToolCall call || call.Id.Length == 0 || resultCalls.Contains(call.Id))
				{
					continue;
				}

				(missing ??= []).Add(call);
			}

			if (missing is null)
			{
				stripped?.Add(item);
				continue;
			}

			stripped ??= [.. view.Take(index)];
			stripped.Add(item);
			foreach (var call in missing)
			{
				resultCalls.Add(call.Id);
				missingResults++;
				stripped.Add(OrphanToolResult(item, call));
			}
		}

		if (droppedResults > 0)
		{
			warnings.Add($"{droppedResults} tool result(s) had no visible call after folding and were left out of the view.");
		}

		if (missingResults > 0)
		{
			warnings.Add($"{missingResults} tool call(s) had no visible result after folding; inserted unavailable placeholders.");
		}

		return stripped ?? (view as List<FoldItem> ?? [.. view]);
	}

	/// <summary>孤儿工具调用的占位结果；只进请求视图，不写会话文件。</summary>
	private static FoldItem OrphanToolResult(FoldItem assistantItem, ToolCall call)
	{
		var message = new ToolResultMessage
		{
			ToolCallId = call.Id,
			ToolName = call.Name,
			Content = [new TextContent { Text = "[tool result unavailable: removed from the folded context]" }],
			IsError = true,
			Timestamp = assistantItem.Message?.Timestamp ?? 0,
		};
		return new FoldItem
		{
			Id = "$fold-orphan-tool-result:" + call.Id,
			Message = message,
			Kind = FoldKind.ToolResult,
			ToolName = call.Name,
			ToolCallId = call.Id,
			Tokens = ContextTokens.EstimateTokens(message),
			Index = assistantItem.Index,
		};
	}

	/// <summary>
	/// 最新一条助手消息之后的工具结果属于当前步骤，刚产生的输出先留原文一轮，
	/// 下一轮再交给 CCR 换占位符；避免模型为读刚跑完的命令多付一次 acp_retrieve。
	/// </summary>
	private static IReadOnlySet<string> WithCurrentStepToolResults(
		IReadOnlyList<FoldItem> view,
		IReadOnlySet<string> protectedRefs)
	{
		var lastAssistant = -1;
		for (var index = view.Count - 1; index >= 0; index--)
		{
			if (view[index].Message is AssistantMessage)
			{
				lastAssistant = index;
				break;
			}
		}

		if (lastAssistant < 0)
		{
			return protectedRefs;
		}

		HashSet<string>? merged = null;
		for (var index = lastAssistant + 1; index < view.Count; index++)
		{
			var item = view[index];
			if (item.Kind != FoldKind.ToolResult || item.Ref is not { Length: > 0 } reference || protectedRefs.Contains(reference))
			{
				continue;
			}

			merged ??= new HashSet<string>(protectedRefs, StringComparer.Ordinal);
			merged.Add(reference);
		}

		return merged ?? protectedRefs;
	}

	private static List<FoldItem> WithObservations(List<FoldItem> view, FoldState state)
	{
		if (state.Observations.Count == 0)
		{
			return view;
		}

		var key = ObservationKey(state);
		var item = state.ObservationViewCache;
		if (item is null || state.ObservationViewCacheKey != key)
		{
			var builder = new System.Text.StringBuilder("OBSERVATIONS (engine-filled durable facts; preserve and re-check when distilling)\n");
			foreach (var observation in state.Observations)
			{
				builder.Append("- [").Append(observation.Id).Append("] ").Append(observation.Text);
				if (observation.Ref is { Length: > 0 } reference)
				{
					builder.Append(" (").Append(reference).Append(')');
				}

				builder.Append('\n');
			}

			var text = builder.ToString().TrimEnd();
			var message = new UserMessage
			{
				Content = MessageContent.FromText(text),
				CustomType = "context-fold-observations",
				Display = false,
				Timestamp = 0,
			};
			item = new FoldItem
			{
				Id = "acp_observations",
				Message = message,
				Kind = FoldKind.Summary,
				Text = text,
				Tokens = Compaction.ContextTokens.EstimateTokens(message),
			};
			state.ObservationViewCache = item;
			state.ObservationViewCacheKey = key;
		}

		// 不能改调用方传进来的 items：无块路径会直接复用同一份列表，插入会把合成观察混进原始投影。
		var result = new List<FoldItem>(view.Count + 1);
		result.AddRange(view);
		var insertAt = result.FindIndex(static entry => entry.Message is UserMessage);
		if (insertAt >= 0)
		{
			insertAt++;
		}
		else
		{
			insertAt = 0;
			while (insertAt < result.Count && result[insertAt].Kind == FoldKind.System)
			{
				insertAt++;
			}
		}

		result.Insert(Math.Clamp(insertAt, 0, result.Count), item);
		return result;
	}

	private static long ObservationKey(FoldState state)
	{
		var hash = unchecked((long)1469598103934665603UL);
		foreach (var observation in state.Observations)
		{
			hash = unchecked((hash ^ observation.Id.GetHashCode(StringComparison.Ordinal)) * 1099511628211L);
			hash = unchecked((hash ^ observation.Text.Length) * 1099511628211L);
			hash = unchecked((hash ^ observation.Text.GetHashCode(StringComparison.Ordinal)) * 1099511628211L);
			hash = unchecked((hash ^ (observation.Ref?.GetHashCode(StringComparison.Ordinal) ?? 0)) * 1099511628211L);
		}

		return unchecked((hash ^ state.Observations.Count) * 1099511628211L);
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

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 折叠完整性：工具调用与它的结果必须一起折或一起留。
/// PiWeft 的 assistant 消息把思考、正文与调用放在同一条消息里，
/// 所以只需要守调用/结果这一条跨消息配对。
/// </summary>
public static class FoldIntegrity
{
	/// <summary>折叠会切开工具调用/结果时，把整对从折叠集里撤回。</summary>
	public static HashSet<string> ComputeWithdrawals(
		IReadOnlyList<FoldItem> items,
		IReadOnlySet<string> foldedIds,
		IReadOnlySet<string> invisibleIds)
	{
		// 没有候选折叠时不可能切开任何配对；每轮都算推荐，先挡住这层扫描。
		if (foldedIds.Count == 0)
		{
			return [];
		}

		var callItemByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		var resultItemByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		// 条目表只在真的发生撤回时才需要：多数范围整段配对，一次都用不上。
		Dictionary<string, FoldItem>? itemById = null;
		foreach (var item in items)
		{
			foreach (var callId in item.ToolCallIds)
			{
				callItemByCallId.TryAdd(callId, item.Id);
			}

			if (item.ToolCallId is { Length: > 0 } resultCall)
			{
				resultItemByCallId.TryAdd(resultCall, item.Id);
			}
		}

		// 没有调用或没有结果时不可能切开配对，直接返回，省掉整轮集合构建。
		if (callItemByCallId.Count == 0 || resultItemByCallId.Count == 0)
		{
			return [];
		}

		var remaining = new HashSet<string>(foldedIds, StringComparer.Ordinal);
		var withdrawn = new HashSet<string>(StringComparer.Ordinal);

		// 队列只重查被移除条目关联的调用：原来每轮重扫全表，级联撤回时会退化成平方。
		// 条目自己的 ToolCallIds 就是关联表，不必再建一份 id → 调用列表的字典。
		var queue = new List<string>(callItemByCallId.Keys);
		var pending = new HashSet<string>(queue, StringComparer.Ordinal);
		for (var cursor = 0; cursor < queue.Count; cursor++)
		{
			var callId = queue[cursor];
			if (!pending.Remove(callId))
			{
				continue;
			}

			if (!callItemByCallId.TryGetValue(callId, out var callItemId) ||
				!resultItemByCallId.TryGetValue(callId, out var resultItemId))
			{
				continue;
			}

			if (invisibleIds.Contains(callItemId) || invisibleIds.Contains(resultItemId))
			{
				continue;
			}

			if (remaining.Contains(callItemId) == remaining.Contains(resultItemId))
			{
				continue;
			}

			// 切开一半的交换整对留下：严格的上游会拒绝孤立的调用或结果。
			remaining.Remove(callItemId);
			remaining.Remove(resultItemId);
			withdrawn.Add(callItemId);
			withdrawn.Add(resultItemId);
			EnqueueRelated(callItemId);
			EnqueueRelated(resultItemId);
		}

		return withdrawn;

		void EnqueueRelated(string itemId)
		{
			itemById ??= BuildItemIndex();
			if (!itemById.TryGetValue(itemId, out var item) || item.ToolCallIds.Count == 0)
			{
				return;
			}

			foreach (var relatedCallId in item.ToolCallIds)
			{
				if (callItemByCallId.ContainsKey(relatedCallId) && pending.Add(relatedCallId))
				{
					queue.Add(relatedCallId);
				}
			}
		}

		Dictionary<string, FoldItem> BuildItemIndex()
		{
			var index = new Dictionary<string, FoldItem>(items.Count, StringComparer.Ordinal);
			foreach (var item in items)
			{
				index[item.Id] = item;
			}

			return index;
		}
	}
}

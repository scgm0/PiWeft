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
		var remaining = new HashSet<string>(foldedIds, StringComparer.Ordinal);
		var withdrawn = new HashSet<string>(StringComparer.Ordinal);

		var callItemByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		var resultItemByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		var callIdsByItemId = new Dictionary<string, List<string>>(StringComparer.Ordinal);
		foreach (var item in items)
		{
			foreach (var callId in item.ToolCallIds)
			{
				callItemByCallId.TryAdd(callId, item.Id);
				Link(callIdsByItemId, item.Id, callId);
			}

			if (item.ToolCallId is { Length: > 0 } resultCall)
			{
				resultItemByCallId.TryAdd(resultCall, item.Id);
				Link(callIdsByItemId, item.Id, resultCall);
			}
		}

		// 队列只重查被移除条目关联的调用：原来每轮重扫全表，级联撤回时会退化成平方。
		var queue = new Queue<string>(callItemByCallId.Keys);
		var pending = new HashSet<string>(queue, StringComparer.Ordinal);
		while (queue.Count > 0)
		{
			var callId = queue.Dequeue();
			pending.Remove(callId);
			if (!callItemByCallId.TryGetValue(callId, out var callItemId) ||
				!resultItemByCallId.TryGetValue(callId, out var resultItemId))
			{
				continue;
			}

			if (invisibleIds.Contains(callItemId) || invisibleIds.Contains(resultItemId))
			{
				continue;
			}

			var callFolded = remaining.Contains(callItemId);
			var resultFolded = remaining.Contains(resultItemId);
			if (callFolded == resultFolded)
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

		void Link(Dictionary<string, List<string>> map, string itemId, string callId)
		{
			if (!map.TryGetValue(itemId, out var calls))
			{
				calls = [];
				map[itemId] = calls;
			}

			if (!calls.Contains(callId))
			{
				calls.Add(callId);
			}
		}

		void EnqueueRelated(string itemId)
		{
			if (!callIdsByItemId.TryGetValue(itemId, out var related))
			{
				return;
			}

			foreach (var relatedCallId in related)
			{
				if (callItemByCallId.ContainsKey(relatedCallId) && pending.Add(relatedCallId))
				{
					queue.Enqueue(relatedCallId);
				}
			}
		}
	}
}

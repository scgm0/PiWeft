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

		var changed = true;
		while (changed)
		{
			changed = false;
			foreach (var (callId, callItemId) in callItemByCallId)
			{
				if (!resultItemByCallId.TryGetValue(callId, out var resultItemId))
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
				changed = true;
			}
		}

		return withdrawn;
	}
}

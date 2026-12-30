namespace PiWeft.CodingAgent.ContextFold;

/// <summary>保护规则：哪些消息永远不进压缩范围。</summary>
public static class FoldProtect
{
	/// <summary>压缩交换只保护最新几次；更旧的与普通工具交换一样可折。</summary>
	public const int KeepRecentCompressExchanges = 3;

	public static readonly string[] AlwaysProtectedTools = [FoldItems.CompressToolName];

	/// <summary>不参与“最近区”保护的工具：它们本身就是大输出，应当可以立刻折。</summary>
	public static readonly string[] NeverPreserveRecentTools =
		[FoldItems.DecompressToolName, FoldItems.SearchToolName, "read", "bash", "powershell"];

	private static readonly string[] FailedCompressPrefixes =
		["[Compression FAILED", "[Compression refused", "[Compression no-op"];

	/// <summary>工具名匹配：精确名或尾部 <c>*</c> 前缀，大小写不敏感。</summary>
	public static bool MatchToolPattern(string toolName, string pattern)
	{
		if (pattern.Length == 0)
		{
			return false;
		}

		// 每个工具结果每轮都要过一遍保护表：不分配小写副本，直接 OrdinalIgnoreCase。
		return pattern[^1] == '*'
			? toolName.AsSpan().StartsWith(pattern.AsSpan(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase)
			: string.Equals(toolName, pattern, StringComparison.OrdinalIgnoreCase);
	}

	/// <summary>应用了零个区间的 compress 回执不是承重元数据，可以折。</summary>
	public static bool IsFailedCompressResult(FoldItem item)
	{
		if (item.Kind != FoldKind.ToolResult ||
			!string.Equals(item.ToolName, FoldItems.CompressToolName, StringComparison.OrdinalIgnoreCase))
		{
			return false;
		}

		var text = item.Text;
		foreach (var prefix in FailedCompressPrefixes)
		{
			if (text.StartsWith(prefix, StringComparison.Ordinal))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>旧到可以折叠的压缩交换（保留最新 N 次以便模型看到自己刚做了什么）。</summary>
	public static HashSet<string> CollectAgedCompressCallIds(
		IReadOnlyList<FoldItem> items,
		int keepRecent = KeepRecentCompressExchanges)
	{
		var order = new List<string>();
		foreach (var item in items)
		{
			// IsCompressTool 在建条目时就算好了：这段不必再看每条消息的内容。
			if (!item.IsCompressTool)
			{
				continue;
			}

			foreach (var callId in item.ToolCallIds)
			{
				// 一条 assistant 可能并行调用多个工具：只记 compress 的那几个。
				if (!IsCompressCall(item, callId))
				{
					continue;
				}

				order.Remove(callId);
				order.Add(callId);
			}
		}

		var keep = new HashSet<string>(order.TakeLast(Math.Max(0, keepRecent)), StringComparer.Ordinal);
		return new HashSet<string>(order.Where(id => !keep.Contains(id)), StringComparer.Ordinal);
	}

	private static bool MatchesProtected(string toolName, FoldConfig config)
	{
		foreach (var pattern in AlwaysProtectedTools)
		{
			if (MatchToolPattern(toolName, pattern))
			{
				return true;
			}
		}

		foreach (var pattern in config.ProtectedTools)
		{
			if (MatchToolPattern(toolName, pattern))
			{
				return true;
			}
		}

		return false;
	}

	public static HashSet<string> CollectFailedCompressCallIds(IReadOnlyList<FoldItem> items)
	{
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in items)
		{
			if (IsFailedCompressResult(item) && !string.IsNullOrEmpty(item.ToolCallId))
			{
				ids.Add(item.ToolCallId);
			}
		}

		return ids;
	}

	/// <summary>硬保护：系统/检查点、压缩交换、protectedTools 与受保护调用。</summary>
	public static bool IsMessageProtected(
		FoldItem item,
		FoldConfig config,
		HashSet<string> agedCompressCallIds,
		HashSet<string> failedCompressCallIds,
		IReadOnlyList<FoldItem> items,
		HashSet<string>? compressCallIds = null)
	{
		if (item.Kind == FoldKind.System || item.IsCheckpoint)
		{
			return true;
		}

		if (IsFailedCompressResult(item) ||
			(item.ToolCallId is { Length: > 0 } failedCall && failedCompressCallIds.Contains(failedCall)))
		{
			return false;
		}

		// 只有最新几次压缩交换是承重元数据；更旧的折掉不影响解压与检索。
		// 先按一次扫描建好的集合查 callId，不能对每个工具结果都重扫 items。
		if (item.IsCompressTool ||
			(item.ToolCallId is { Length: > 0 } callId &&
				(compressCallIds ?? CollectCompressCallIds(items)).Contains(callId)))
		{
			return !IsAgedCompressExchange(item, agedCompressCallIds);
		}

		if (item.ToolName is { Length: > 0 } name && MatchesProtected(name, config))
		{
			return true;
		}

		// assistant 消息的正文与工具调用捆在一起：任一调用受保护，整条消息都不能折。
		if (item.Message is Ai.AssistantMessage assistant)
		{
			var blocks = assistant.Content;
			for (var index = 0; index < blocks.Count; index++)
			{
				if (blocks[index] is Ai.ToolCall call && MatchesProtected(call.Name, config))
				{
					return true;
				}
			}
		}

		return false;
	}

	/// <summary>一次扫描收集 compress 交换的调用 id；结果侧按集合查，避免每个工具结果重扫全表。</summary>
	public static HashSet<string> CollectCompressCallIds(IReadOnlyList<FoldItem> items)
	{
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in items)
		{
			if (!item.IsCompressTool)
			{
				continue;
			}

			foreach (var id in item.ToolCallIds)
			{
				ids.Add(id);
			}
		}

		return ids;
	}

	private static bool IsAgedCompressExchange(FoldItem item, HashSet<string> aged)
	{
		if (item.ToolCallId is { Length: > 0 } resultCall)
		{
			return aged.Contains(resultCall);
		}

		return item.ToolCallIds.Count > 0 && item.ToolCallIds.All(aged.Contains);
	}

	/// <summary>受保护工具调用的 toolCallId 集合，用来把结果半边一起保护。</summary>
	public static HashSet<string> CollectProtectedCallIds(
		IReadOnlyList<FoldItem> items,
		FoldConfig config,
		HashSet<string> agedCompressCallIds,
		HashSet<string> failedCompressCallIds,
		HashSet<string>? compressCallIds = null)
	{
		compressCallIds ??= CollectCompressCallIds(items);
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var item in items)
		{
			if (item.ToolCallIds.Count == 0 ||
				!IsMessageProtected(item, config, agedCompressCallIds, failedCompressCallIds, items, compressCallIds))
			{
				continue;
			}

			foreach (var id in item.ToolCallIds)
			{
				ids.Add(id);
			}
		}

		return ids;
	}

	/// <summary>每个 protectedLatestTools 模式只保护最新一次调用。</summary>
	public static HashSet<string> CollectLatestProtectedCallIds(IReadOnlyList<FoldItem> items, FoldConfig config)
	{
		var ids = new HashSet<string>(StringComparer.Ordinal);
		foreach (var pattern in config.ProtectedLatestTools)
		{
			for (var index = items.Count - 1; index >= 0; index--)
			{
				var item = items[index];
				if (item.ToolCallIds.Count == 0)
				{
					continue;
				}

				if (!HasToolCallMatching(item, pattern))
				{
					continue;
				}

				foreach (var id in item.ToolCallIds)
				{
					ids.Add(id);
				}

				break;
			}
		}

		return ids;
	}

	private static bool IsCompressCall(FoldItem item, string callId)
	{
		if (item.Message is not Ai.AssistantMessage assistant)
		{
			return false;
		}

		var blocks = assistant.Content;
		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is Ai.ToolCall call && string.Equals(call.Id, callId, StringComparison.Ordinal))
			{
				return string.Equals(call.Name, FoldItems.CompressToolName, StringComparison.OrdinalIgnoreCase);
			}
		}

		return false;
	}

	private static bool HasToolCallMatching(FoldItem item, string pattern)
	{
		if (item.Message is not Ai.AssistantMessage assistant)
		{
			return false;
		}

		var blocks = assistant.Content;
		for (var index = 0; index < blocks.Count; index++)
		{
			if (blocks[index] is Ai.ToolCall call && MatchToolPattern(call.Name, pattern))
			{
				return true;
			}
		}

		return false;
	}

	public static bool IsPairProtected(FoldItem item, HashSet<string> protectedCallIds) =>
		item.ToolCallId is { Length: > 0 } callId && protectedCallIds.Contains(callId);

	public static bool IsLatestProtected(FoldItem item, HashSet<string> latestCallIds) =>
		item.ToolCallId is { Length: > 0 } callId && latestCallIds.Contains(callId);

	/// <summary>去掉 <see cref="FoldConfig.PreserveRecentTools"/> 之后真正生效的名单；每轮算一次。</summary>
	public static string[] EffectiveNeverPreserve(FoldConfig config)
	{
		var patterns = config.NeverPreserveRecentTools ?? NeverPreserveRecentTools;
		if (config.PreserveRecentTools.Count == 0)
		{
			return patterns as string[] ?? [.. patterns];
		}

		var effective = new List<string>(patterns.Count);
		foreach (var pattern in patterns)
		{
			var keep = false;
			foreach (var candidate in config.PreserveRecentTools)
			{
				if (MatchToolPattern(pattern, candidate))
				{
					keep = true;
					break;
				}
			}

			if (!keep)
			{
				effective.Add(pattern);
			}
		}

		return [.. effective];
	}

	/// <summary>大输出工具不占最近区保护名额。</summary>
	public static bool IsNeverPreserveRecent(FoldItem item, FoldConfig config) =>
		IsNeverPreserveRecent(item, EffectiveNeverPreserve(config));

	public static bool IsNeverPreserveRecent(FoldItem item, IReadOnlyList<string> patterns)
	{
		if (item.ToolName is not { Length: > 0 } name)
		{
			return false;
		}

		foreach (var pattern in patterns)
		{
			if (MatchToolPattern(name, pattern))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>最后一条用户手写的消息，作为软保护区的锚点。</summary>
	public static FoldItem? LastUserAnchor(IReadOnlyList<FoldItem> items, IReadOnlySet<string> covered)
	{
		for (var index = items.Count - 1; index >= 0; index--)
		{
			var item = items[index];
			if (!item.IsAuthoredUser || covered.Contains(item.Id))
			{
				continue;
			}

			return item;
		}

		return null;
	}

	/// <summary>软保护区：最近 N 条、最近 N token、最后一条用户消息，再补齐工具配对。</summary>
	public static HashSet<string> ComputeProtectedRefs(
		IReadOnlyList<FoldItem> items,
		FoldState state,
		FoldConfig config,
		IReadOnlySet<string>? covered = null,
		IReadOnlyList<string>? neverPreserve = null)
	{
		var result = new HashSet<string>(StringComparer.Ordinal);
		covered ??= state.CoveredMessageIds();
		if (state.PinnedMessageIds.Count > 0 || state.HiddenMessageIds.Count > 0)
		{
			var pinned = new HashSet<string>(state.PinnedMessageIds, StringComparer.Ordinal);
			var hidden = new HashSet<string>(state.HiddenMessageIds, StringComparer.Ordinal);
			foreach (var item in items)
			{
				if ((pinned.Contains(item.Id) || hidden.Contains(item.Id)) && item.Ref is { Length: > 0 } pinnedRef)
				{
					result.Add(pinnedRef);
				}
			}
		}

		var patterns = neverPreserve ?? EffectiveNeverPreserve(config);
		var visible = new List<FoldItem>();
		// 已覆盖条目不再进视图、也不参与配对闭包；后续只扫未覆盖的这一小段，
		// 长会话里被折叠块盖住的历史仍占投影条目的大头。
		List<FoldItem>? exposed = null;
		foreach (var item in items)
		{
			if (covered.Contains(item.Id))
			{
				continue;
			}

			if (string.IsNullOrEmpty(item.Ref) || item.Ref == FoldRefs.Blocked)
			{
				continue;
			}

			if (item.IsSynthetic || item.Kind == FoldKind.System || item.IsCheckpoint)
			{
				continue;
			}

			(exposed ??= new List<FoldItem>()).Add(item);
			if (IsNeverPreserveRecent(item, patterns))
			{
				continue;
			}

			visible.Add(item);
		}

		if (config.PreserveRecentMessages > 0)
		{
			// 倒序取末 N 条：TakeLast 会多分配一个迭代器，这段每轮都跑。
			var first = Math.Max(0, visible.Count - config.PreserveRecentMessages);
			for (var index = first; index < visible.Count; index++)
			{
				result.Add(visible[index].Ref!);
			}

			var anchor = LastUserAnchor(items, covered);
			if (anchor?.Ref is { Length: > 0 } anchorRef)
			{
				result.Add(anchorRef);
			}
		}

		if (config.PreserveRecentTokens > 0)
		{
			long accumulated = 0;
			for (var index = visible.Count - 1; index >= 0 && accumulated < config.PreserveRecentTokens; index--)
			{
				result.Add(visible[index].Ref!);
				accumulated += visible[index].Tokens;
			}
		}

		// 配对对称：调用或结果任一半被保护，两半都留，避免跨范围切开工具交换。
		// 先只扫结果与引用是否相交；没有交叉时连 toolItems 列表和三份字典都不建。
		var crossesPair = false;
		if (exposed is null)
		{
			return result;
		}

		foreach (var item in exposed)
		{
			if (item.ToolCallIds.Count == 0 && item.ToolCallId is not { Length: > 0 })
			{
				continue;
			}

			if (result.Contains(item.Ref!))
			{
				crossesPair = true;
				break;
			}
		}

		if (!crossesPair)
		{
			return result;
		}

		var toolItems = new List<FoldItem>();
		foreach (var item in exposed)
		{
			if (item.ToolCallIds.Count == 0 && item.ToolCallId is not { Length: > 0 })
			{
				continue;
			}

			toolItems.Add(item);
		}

		var itemByRef = new Dictionary<string, FoldItem>(toolItems.Count, StringComparer.Ordinal);
		foreach (var item in toolItems)
		{
			itemByRef[item.Ref!] = item;
		}

		var callRefByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		var resultRefByCallId = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var item in toolItems)
		{
			if (item.ToolCallId is { Length: > 0 } resultCall)
			{
				resultRefByCallId.TryAdd(resultCall, item.Ref!);
			}

			foreach (var call in item.ToolCallIds)
			{
				callRefByCallId[call] = item.Ref!;
			}
		}

		// 并行工具调用要把整组配对都保护起来：一个结果进了保护区，
		// 同一条 assistant 上的其它调用与结果也得跟着进来，不能只补一层。
		var pending = new Queue<string>(result);
		while (pending.Count > 0)
		{
			var reference = pending.Dequeue();
			if (!itemByRef.TryGetValue(reference, out var item))
			{
				continue;
			}

			if (item.ToolCallId is { Length: > 0 } resultCall &&
				callRefByCallId.TryGetValue(resultCall, out var callRef) && result.Add(callRef))
			{
				pending.Enqueue(callRef);
			}

			foreach (var call in item.ToolCallIds)
			{
				if (resultRefByCallId.TryGetValue(call, out var pairRef) && result.Add(pairRef))
				{
					pending.Enqueue(pairRef);
				}
			}
		}

		return result;
	}
}

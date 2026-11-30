namespace PiWeft.CodingAgent.ContextFold;

public enum FoldBoundaryKind
{
	Unknown,

	Consumed,
}

/// <summary>引用解析失败：未知引用，或引用指向的内容已被折叠且不在视图里。</summary>
public sealed class FoldBoundaryException(FoldBoundaryKind kind, string endpoint, string message) : Exception(message)
{
	public FoldBoundaryKind Kind { get; } = kind;

	public string Endpoint { get; } = endpoint;
}

/// <summary>区间解析与折叠投影。</summary>
public static class FoldBoundaries
{
	/// <summary>把 <c>mNNNNN</c> / <c>bN</c> 解析成消息数组下标。</summary>
	public static int ResolveIndex(
		IReadOnlyList<FoldItem> items,
		IReadOnlyList<FoldBlock> activeBlocks,
		string reference,
		string endpoint)
	{
		if (FoldRefs.TryParse(reference, out _))
		{
			var normalized = NormalizeMessageRef(reference);
			for (var index = 0; index < items.Count; index++)
			{
				if (string.Equals(items[index].Ref, normalized, StringComparison.Ordinal))
				{
					return index;
				}
			}

			throw new FoldBoundaryException(
				FoldBoundaryKind.Unknown,
				endpoint,
				$"{endpoint}Id=\"{reference}\" 在本会话中不存在：引用号按条目顺序发放，不会预先分配，也从不复用。先调用 acp_status 看当前可用的引用。");
		}

		if (FoldRefs.TryParseBlock(reference, out var blockNumber))
		{
			var blockId = "b" + blockNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
			var block = activeBlocks.FirstOrDefault(candidate =>
				candidate.Active && string.Equals(candidate.BlockId, blockId, StringComparison.Ordinal));
			if (block is null)
			{
				throw new FoldBoundaryException(
					FoldBoundaryKind.Unknown,
					endpoint,
					$"{endpoint}Id=\"{reference}\" 不存在：本会话没有这个块。运行 acp_status 查看块清单。");
			}

			var anchorIds = block.DirectMessageIds.Count > 0 ? block.DirectMessageIds : block.EffectiveMessageIds;
			var anchors = new HashSet<string>(anchorIds, StringComparer.Ordinal);
			var best = int.MaxValue;
			for (var index = 0; index < items.Count; index++)
			{
				if (anchors.Contains(items[index].Id) && index < best)
				{
					best = index;
				}
			}

			if (best != int.MaxValue)
			{
				return best;
			}

			throw new FoldBoundaryException(
				FoldBoundaryKind.Consumed,
				endpoint,
				$"{endpoint}Id=\"{reference}\" 的内容不在当前视图里（已被宿主的压缩或分支改写移除）。运行 acp_status 查看当前可用的引用。");
		}

		throw new FoldBoundaryException(
			FoldBoundaryKind.Unknown,
			endpoint,
			$"{endpoint}Id=\"{reference}\" 不是合法的引用：消息用 mNNNNN，块用 bN。");
	}

	/// <summary>块区间的末端：块覆盖的最后一条消息。</summary>
	public static int ResolveBlockEndIndex(
		IReadOnlyList<FoldItem> items,
		IReadOnlyList<FoldBlock> activeBlocks,
		string reference,
		string endpoint,
		List<string>? warnings = null)
	{
		if (!FoldRefs.TryParseBlock(reference, out var blockNumber))
		{
			// 模型偶尔把 endId 猜到最后一条已发号之上。钳到最高已发号比整批拒绝好：
			// 内容仍然只取真实存在的部分，回执里明确告诉它实际终点。
			if (FoldRefs.TryParse(reference, out var requested))
			{
				var maxIndex = -1;
				var maxNumber = -1;
				for (var index = 0; index < items.Count; index++)
				{
					if (FoldRefs.TryParse(items[index].Ref, out var number) && number > maxNumber)
					{
						maxNumber = number;
						maxIndex = index;
					}
				}

				if (maxIndex >= 0 && requested > maxNumber)
				{
					warnings?.Add($"endId {reference} is beyond the highest issued ref {items[maxIndex].Ref}; clamped to it.");
					return maxIndex;
				}
			}

			return ResolveIndex(items, activeBlocks, reference, endpoint);
		}

		var blockId = "b" + blockNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
		var block = activeBlocks.FirstOrDefault(candidate =>
			candidate.Active && string.Equals(candidate.BlockId, blockId, StringComparison.Ordinal));
		if (block is null)
		{
			throw new FoldBoundaryException(
				FoldBoundaryKind.Unknown,
				endpoint,
				$"{endpoint}Id=\"{reference}\" 不存在：本会话没有这个块。");
		}

		var anchorIds = block.DirectMessageIds.Count > 0 ? block.DirectMessageIds : block.EffectiveMessageIds;
		var anchors = new HashSet<string>(anchorIds, StringComparer.Ordinal);
		var best = -1;
		for (var index = 0; index < items.Count; index++)
		{
			if (anchors.Contains(items[index].Id) && index > best)
			{
				best = index;
			}
		}

		if (best >= 0)
		{
			return best;
		}

		throw new FoldBoundaryException(
			FoldBoundaryKind.Consumed,
			endpoint,
			$"{endpoint}Id=\"{reference}\" 的内容不在当前视图里。");
	}

	/// <summary>把 <c>M1</c> 这类写法规范成 <c>m00001</c>。</summary>
	public static string NormalizeMessageRef(string reference) =>
		FoldRefs.TryParse(reference, out var index) ? FoldRefs.IndexToRef(index) : reference.Trim();

	/// <summary>
	/// 解析并投影一个区间：先按配对补齐边界，再剔除已覆盖、受保护与结构性消息。
	/// </summary>
	public static FoldProjection? Project(
		IReadOnlyList<FoldItem> items,
		FoldState state,
		FoldConfig config,
		IReadOnlyList<FoldBlock> activeBlocks,
		string startRef,
		string endRef,
		HashSet<string> zoneRefs,
		List<string> warnings,
		IReadOnlySet<string>? covered = null)
	{
		var start = ResolveIndex(items, activeBlocks, startRef, "start");
		var end = ResolveBlockEndIndex(items, activeBlocks, endRef, "end", warnings);
		var isBlockBoundary = FoldRefs.TryParseBlock(startRef, out _) || FoldRefs.TryParseBlock(endRef, out _);
		if (start > end)
		{
			(start, end) = (end, start);
			warnings.Add($"note: refs were given reversed ({startRef}→{endRef}), normalized to {endRef}..{startRef}.");
		}

		WidenForToolPairs(items, ref start, ref end);

		var rangeIds = new List<string>();
		var inRange = new HashSet<string>(StringComparer.Ordinal);
		for (var index = start; index <= end; index++)
		{
			var item = items[index];
			if (item.IsSynthetic)
			{
				continue;
			}

			rangeIds.Add(item.Id);
			inRange.Add(item.Id);
		}

		covered ??= state.CoveredMessageIds();
		var aged = FoldProtect.CollectAgedCompressCallIds(items);
		var failed = FoldProtect.CollectFailedCompressCallIds(items);
		var compressCalls = FoldProtect.CollectCompressCallIds(items);
		var protectedCalls = FoldProtect.CollectProtectedCallIds(items, config, aged, failed, compressCalls);
		var latestCalls = FoldProtect.CollectLatestProtectedCallIds(items, config);

		var direct = new List<string>();
		foreach (var item in items)
		{
			if (!inRange.Contains(item.Id))
			{
				continue;
			}

			if (covered.Contains(item.Id) ||
				item.IsSynthetic ||
				item.Kind == FoldKind.System ||
				item.IsCheckpoint ||
				zoneRefs.Contains(item.Ref ?? string.Empty) ||
				FoldProtect.IsMessageProtected(item, config, aged, failed, items, compressCalls) ||
				FoldProtect.IsPairProtected(item, protectedCalls) ||
				FoldProtect.IsLatestProtected(item, latestCalls))
			{
				continue;
			}

			direct.Add(item.Id);
		}

		// 消费锚点落在区间里的活动块。已经属于更上层块的下级块不重复消费。
		var consumed = new List<FoldBlock>();
		var partial = new List<string>();
		foreach (var block in activeBlocks)
		{
			if (!block.Active)
			{
				continue;
			}

			if (block.Tier == FoldTier.Tier3 && block.DirectBlockIds.Count == 0)
			{
				continue;
			}

			var anchorIds = block.DirectMessageIds.Count > 0 ? block.DirectMessageIds : block.EffectiveMessageIds;
			if (!anchorIds.Any(inRange.Contains))
			{
				continue;
			}

			// 只消费“完全在区间内”的块：部分重叠会把没被总结的覆盖也带进新块。
			if (!block.EffectiveMessageIds.All(inRange.Contains))
			{
				partial.Add(block.BlockId);
				continue;
			}

			consumed.Add(block);
		}

		if (partial.Count > 0)
		{
			throw new FoldBoundaryException(
				FoldBoundaryKind.Consumed,
				"start",
				$"区间 {startRef}..{endRef} 只会消费块 {string.Join(", ", partial)} 的一部分（块的覆盖超出区间）。" +
				"用块 id 作端点（bN–bM）或把区间扩到覆盖整个块。");
		}

		var withdrawn = FoldIntegrity.ComputeWithdrawals(items, new HashSet<string>(direct, StringComparer.Ordinal), covered);
		if (withdrawn.Count > 0)
		{
			direct.RemoveAll(withdrawn.Contains);
		}

		if (direct.Count == 0 && consumed.Count == 0)
		{
			warnings.Add($"Range {startRef}..{endRef} folded nothing — 内容全部已压缩、受保护或落在最近区，保持可见。不要重发这个范围。");
			return null;
		}

		var effective = new List<string>(direct);
		var seen = new HashSet<string>(direct, StringComparer.Ordinal);
		var consumedIds = new List<string>();
		foreach (var block in consumed)
		{
			consumedIds.Add(block.BlockId);
			foreach (var id in block.EffectiveMessageIds)
			{
				if (seen.Add(id))
				{
					effective.Add(id);
				}
			}
		}

		var tier = FoldTier.Tier1;
		if (consumed.Count > 0)
		{
			tier = (FoldTier)Math.Min(3, consumed.Max(static block => (int)block.Tier) + 1);
		}

		return new FoldProjection(rangeIds, direct, effective, consumedIds, start, end, tier, isBlockBoundary);
	}

	/// <summary>边界落在调用与结果之间时整对纳入，避免把一次交换切成两半。</summary>
	private static void WidenForToolPairs(IReadOnlyList<FoldItem> items, ref int start, ref int end)
	{
		var callIndexByCallId = new Dictionary<string, int>(StringComparer.Ordinal);
		var resultIndexByCallId = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var index = 0; index < items.Count; index++)
		{
			foreach (var callId in items[index].ToolCallIds)
			{
				callIndexByCallId.TryAdd(callId, index);
			}

			if (items[index].ToolCallId is { Length: > 0 } resultCall)
			{
				resultIndexByCallId.TryAdd(resultCall, index);
			}
		}

		// 工具对可能首尾相接。先按区间合并成组件，再只让边界所在的组件扩一次：
		// 旧实现每次边界变化都重扫全部调用对，长工具链上是平方级。
		var intervals = new List<(int Low, int High)>();
		foreach (var (callId, callIndex) in callIndexByCallId)
		{
			if (resultIndexByCallId.TryGetValue(callId, out var resultIndex))
			{
				intervals.Add((Math.Min(callIndex, resultIndex), Math.Max(callIndex, resultIndex)));
			}
		}

		if (intervals.Count == 0)
		{
			return;
		}

		intervals.Sort(static (left, right) => left.Low != right.Low
			? left.Low.CompareTo(right.Low)
			: left.High.CompareTo(right.High));
		var components = new List<(int Low, int High)>();
		foreach (var interval in intervals)
		{
			if (components.Count == 0 || interval.Low > components[^1].High)
			{
				components.Add(interval);
				continue;
			}

			var last = components[^1];
			components[^1] = (last.Low, Math.Max(last.High, interval.High));
		}

		foreach (var component in components)
		{
			if (component.Low < start && start <= component.High)
			{
				start = component.Low;
			}

			if (component.Low <= end && end < component.High)
			{
				end = component.High;
			}
		}
	}

}

using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>一次推荐的结果：可压缩区间、受保护区间与保护区引用。</summary>
public sealed class FoldRecommendation
{
	public required List<FoldRange> Compressible { get; init; }

	public required List<FoldProtectedRange> Protected { get; init; }

	public required HashSet<string> ZoneRefs { get; init; }

	public required HashSet<string> ProtectedIds { get; init; }
}

/// <summary>可压缩区间与保护区计算。</summary>
public static class FoldRanges
{
	private sealed class Candidate
	{
		public required FoldItem Item { get; init; }

		public bool GapBefore { get; init; }

		public bool GapHard { get; init; }
	}

	/// <summary>计算可压缩区间、受保护区间与最近区引用。</summary>
	public static FoldRecommendation Build(
		IReadOnlyList<FoldItem> items,
		FoldState state,
		FoldConfig config,
		IReadOnlySet<string>? covered = null)
	{
		covered ??= state.CoveredMessageIds();
		var zoneRefs = FoldProtect.ComputeProtectedRefs(
			items,
			state,
			config,
			covered,
			FoldProtect.EffectiveNeverPreserve(config));
		// 被折叠块覆盖的条目在视图里不存在，不再参与保护/撤回判断；
		// 长会话里未覆盖条目通常只剩最近几十到几百条，收集与配对都只扫这一段。
		var visible = new List<FoldItem>(items.Count);
		foreach (var item in items)
		{
			if (item.IsSynthetic || item.Kind == FoldKind.System || item.IsCheckpoint ||
				string.IsNullOrEmpty(item.Ref) || item.Ref == FoldRefs.Blocked || covered.Contains(item.Id))
			{
				continue;
			}

			visible.Add(item);
		}

		var aged = FoldProtect.CollectAgedCompressCallIds(visible);
		var failed = FoldProtect.CollectFailedCompressCallIds(visible);
		var compressCalls = FoldProtect.CollectCompressCallIds(visible);
		var protectedCalls = FoldProtect.CollectProtectedCallIds(visible, config, aged, failed, compressCalls);
		var latestCalls = FoldProtect.CollectLatestProtectedCallIds(visible, config);

		var candidates = new List<Candidate>();
		var protectedItems = new List<(FoldItem Item, bool GapBefore)>();
		var protectedIds = new HashSet<string>(StringComparer.Ordinal);
		var skipCompressible = false;
		var skipProtected = false;
		var hardGap = false;

		foreach (var item in items)
		{
			if (item.IsSynthetic || item.Kind == FoldKind.System || item.IsCheckpoint)
			{
				skipCompressible = true;
				skipProtected = true;
				hardGap = true;
				continue;
			}

			if (string.IsNullOrEmpty(item.Ref) || item.Ref == FoldRefs.Blocked)
			{
				skipCompressible = true;
				skipProtected = true;
				hardGap = true;
				continue;
			}

			if (covered.Contains(item.Id))
			{
				skipCompressible = true;
				skipProtected = true;
				hardGap = true;
				continue;
			}

			var protectedTool =
				FoldProtect.IsMessageProtected(item, config, aged, failed, visible, compressCalls) ||
				FoldProtect.IsPairProtected(item, protectedCalls) ||
				FoldProtect.IsLatestProtected(item, latestCalls);
			if (protectedTool)
			{
				protectedItems.Add((item, skipProtected));
				protectedIds.Add(item.Ref);
				skipProtected = false;
				skipCompressible = true;
				continue;
			}

			if (zoneRefs.Contains(item.Ref))
			{
				skipCompressible = true;
				skipProtected = true;
				hardGap = true;
				continue;
			}

			candidates.Add(new Candidate
			{
				Item = item,
				GapBefore = skipCompressible,
				GapHard = hardGap,
			});
			skipCompressible = false;
			skipProtected = true;
			hardGap = false;
		}

		// 会被完整性规则撤回的消息不参与推荐：否则提示的范围一提交就被拒。
		if (candidates.Count > 0)
		{
			var folded = new HashSet<string>(candidates.Count, StringComparer.Ordinal);
			foreach (var candidate in candidates)
			{
				folded.Add(candidate.Item.Id);
			}

			var withdrawn = FoldIntegrity.ComputeWithdrawals(visible, folded, covered);
			if (withdrawn.Count > 0)
			{
				var kept = new List<Candidate>(candidates.Count);
				var gapPending = false;
				var pendingHard = false;
				foreach (var candidate in candidates)
				{
					if (withdrawn.Contains(candidate.Item.Id))
					{
						gapPending = true;
						pendingHard |= candidate.GapHard;
						continue;
					}

					kept.Add(gapPending
						? new Candidate
						{
							Item = candidate.Item,
							GapBefore = true,
							GapHard = pendingHard || candidate.GapHard,
						}
						: candidate);
					gapPending = false;
					pendingHard = false;
				}

				candidates = kept;
			}
		}

		var ranges = new List<FoldRange>();
		var group = new List<Candidate>();
		foreach (var candidate in candidates)
		{
			if (group.Count > 0 && (candidate.GapBefore || (candidate.Item.IsAuthoredUser && group.Count >= 3)))
			{
				ranges.Add(BuildRange(group));
				group = [];
			}

			group.Add(candidate);
		}

		if (group.Count > 0)
		{
			ranges.Add(BuildRange(group));
		}

		var merged = MergeToThreshold(ranges, config.MinCompressRangeChars);
		return new FoldRecommendation
		{
			Compressible = merged,
			Protected = BuildProtectedRanges(protectedItems),
			ZoneRefs = zoneRefs,
			ProtectedIds = protectedIds,
		};
	}

	private static FoldRange BuildRange(List<Candidate> group)
	{
		var first = group[0];
		var last = group[^1];
		long tokens = 0;
		long chars = 0;
		var toolCount = 0;
		var userCount = 0;
		foreach (var candidate in group)
		{
			tokens += candidate.Item.Tokens;
			chars += candidate.Item.TextLength;
			if (candidate.Item.IsTool)
			{
				toolCount++;
			}

			if (candidate.Item.IsAuthoredUser)
			{
				userCount++;
			}
		}

		var toolPercent = group.Count == 0 ? 0 : (int)Math.Round(toolCount * 100.0 / group.Count);
		return new FoldRange(
			first.Item.Ref!,
			last.Item.Ref!,
			group.Count,
			tokens,
			chars,
			toolPercent,
			userCount,
			first.Item.Index,
			last.Item.Index,
			NoMergeBefore: first.GapBefore && first.GapHard,
			BridgeableGapBefore: first.GapBefore && !first.GapHard);
	}

	private static FoldRange MergeBatch(List<FoldRange> batch)
	{
		var first = batch[0];
		var last = batch[^1];
		var count = batch.Sum(static range => range.Count);
		var tokens = batch.Sum(static range => range.Tokens);
		var chars = batch.Sum(static range => range.Chars);
		var toolPercent = count == 0
			? 0
			: (int)Math.Round(batch.Sum(range => range.ToolPercent * (double)range.Count) / count);
		return new FoldRange(
			first.StartRef,
			last.EndRef,
			count,
			tokens,
			chars,
			toolPercent,
			batch.Sum(static range => range.UserMessages),
			first.StartIndex,
			last.EndIndex,
			first.NoMergeBefore,
			first.BridgeableGapBefore);
	}

	/// <summary>
	/// 相邻区间拼到真实字符数越过下限为止。不足下限的尾巴并进前一批；
	/// 前面没有批次时整段丢弃，别把注定被拒的范围推给模型。
	/// </summary>
	public static List<FoldRange> MergeToThreshold(List<FoldRange> ranges, int minChars)
	{
		if (minChars <= 0 || ranges.Count == 0)
		{
			return ranges;
		}

		var result = new List<FoldRange>();
		var batch = new List<FoldRange>();
		long batchChars = 0;

		void Close()
		{
			if (batch.Count == 0)
			{
				return;
			}

			if (batchChars >= minChars)
			{
				result.Add(MergeBatch(batch));
			}

			batch = [];
			batchChars = 0;
		}

		foreach (var range in ranges)
		{
			if (range.NoMergeBefore)
			{
				Close();
			}

			var previous = batch.Count > 0 ? batch[^1] : null;
			if (previous is not null && range.StartIndex > previous.EndIndex + 1 && !range.BridgeableGapBefore)
			{
				Close();
			}

			batch.Add(range);
			batchChars += range.Chars;
			if (batchChars >= minChars)
			{
				Close();
			}
		}

		if (batch.Count > 0 && result.Count > 0)
		{
			var previous = result[^1];
			var contiguous = !batch[0].NoMergeBefore &&
				(batch[0].StartIndex <= previous.EndIndex + 1 || batch[0].BridgeableGapBefore);
			if (contiguous)
			{
				result[^1] = MergeBatch([previous, .. batch]);
			}
			else if (batchChars >= minChars)
			{
				result.Add(MergeBatch(batch));
			}
		}

		return result;
	}

	private static List<FoldProtectedRange> BuildProtectedRanges(List<(FoldItem Item, bool GapBefore)> protectedItems)
	{
		var ranges = new List<FoldProtectedRange>();
		List<FoldItem>? current = null;
		foreach (var (item, gapBefore) in protectedItems)
		{
			if (current is not null && gapBefore)
			{
				ranges.Add(BuildProtectedRange(current));
				current = null;
			}

			(current ??= []).Add(item);
		}

		if (current is not null)
		{
			ranges.Add(BuildProtectedRange(current));
		}

		return ranges;
	}

	private static FoldProtectedRange BuildProtectedRange(List<FoldItem> items)
	{
		var tools = new List<string>();
		foreach (var item in items)
		{
			if (item.ToolName is { Length: > 0 } name && !tools.Contains(name))
			{
				tools.Add(name);
			}

			if (item.Message is AssistantMessage assistant)
			{
				foreach (var block in assistant.Content)
				{
					if (block is ToolCall call && !tools.Contains(call.Name))
					{
						tools.Add(call.Name);
					}
				}
			}
		}

		return new FoldProtectedRange(
			items[0].Ref!,
			items[^1].Ref!,
			items.Count,
			items.Sum(static item => item.Tokens),
			tools,
			items[0].Index,
			items[^1].Index);
	}
}

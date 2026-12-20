using System.Text;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>一条待压缩区间，已经过宽容解析。</summary>
public sealed record FoldRangeSpec(string StartRef, string EndRef, string Summary, string? Topic, string? CallId);

/// <summary>应用压缩决策：建块、消费下级块、重置 nudge 基线。</summary>
public static class FoldApply
{
	private sealed record Classified(FoldRangeSpec Spec, FoldProjection Projection, int Start, int End);

	/// <summary>严缩小门的最小适用体积；低于它不判，微小折叠本来就省不下东西。</summary>
	private const long ShrinkGateFloor = 256;

	/// <summary>已通过全部门禁的区间：摘要成品、被替换体积、待消费的下级块。</summary>
	private sealed record Prepared(
		FoldRangeSpec Spec,
		FoldProjection Projection,
		HashSet<string> DirectIds,
		List<FoldItem> DirectItems,
		List<FoldBlock> ConsumedBlocks,
		long CompressedTokens,
		string Summary);

	/// <summary>应用一批压缩区间：建块、消费下级块、重置 nudge 基线。整批失败时零提交。</summary>
	public static FoldCompressResult Apply(
		IReadOnlyList<FoldItem> items,
		FoldState input,
		FoldConfig config,
		IReadOnlyList<FoldRangeSpec> ranges,
		long contextTokens)
	{
		var state = Clone(input);
		state.Nudge.TerminalStreak = 0;
		state.Nudge.TerminalEscapeFired = false;
		var errors = new List<string>();
		var warnings = new List<string>();
		ranges = [.. ranges.Select(static range => range with
		{
			Summary = FoldText.StripTags(FoldText.ScrubLoneSurrogates(range.Summary)),
		})];
		if (ranges.Count == 0)
		{
			return Result(state, 0, 0, [AddPrefix(errors, "[Compression FAILED: no ranges parsed from the compress call. " +
				"Shape required: content = ONE plain string, each block starting with its 'm00150–m00220 optional topic' header line followed by the summary.")], warnings, noop: false);
		}

		var activeBlocks = state.ActiveBlocks.ToList();
		var covered = state.CoveredMessageIds();
		var zoneRefs = FoldProtect.ComputeProtectedRefs(items, state, config, covered);

		var classified = new List<Classified>();
		var boundaryErrors = new List<string>();
		foreach (var spec in ranges)
		{
			try
			{
				var projection = FoldBoundaries.Project(
					items, state, config, activeBlocks, spec.StartRef, spec.EndRef, zoneRefs, warnings, covered);
				if (projection is null)
				{
					continue;
				}

				classified.Add(new Classified(spec, projection, projection.StartIndex, projection.EndIndex));
			}
			catch (FoldBoundaryException exception)
			{
				boundaryErrors.Add($"[{spec.StartRef}..{spec.EndRef}] {exception.Message}");
			}
		}

		if (boundaryErrors.Count > 0)
		{
			// 锚点解析失败按批拒绝：半批落地会多付一次折缝的缓存重写。
			errors.AddRange(boundaryErrors);
			return Result(state, 0, 0, errors, warnings, noop: false);
		}

		if (classified.Count == 0)
		{
			return Result(state, 0, 0, errors, warnings, noop: true);
		}

		// 同批重叠：靠前的区间优先，后面的跳过（与内核一致，不整批失败）。
		classified.Sort(static (left, right) => left.Start.CompareTo(right.Start));
		var accepted = new List<Classified>(classified.Count);
		var acceptedMax = -1;
		foreach (var entry in classified)
		{
			if (entry.Start <= acceptedMax)
			{
				warnings.Add($"Skipped range ({entry.Spec.StartRef}..{entry.Spec.EndRef}) — overlaps an earlier range in the batch; the earlier range takes precedence. Keep ranges disjoint.");
				continue;
			}

			accepted.Add(entry);
			acceptedMax = Math.Max(acceptedMax, entry.End);
		}

		// 尺寸门：按真实字符数算，多区间合并后仍需越过下限。
		var totalChars = 0L;
		var hasBlockBoundary = false;
		foreach (var entry in accepted)
		{
			if (entry.Projection.IsBlockBoundary)
			{
				hasBlockBoundary = true;
				continue;
			}

			// 与内核一致：按解析出的整段文本计尺寸，已覆盖的旧内容也算在内。
			var rangeIds = new HashSet<string>(entry.Projection.RangeMessageIds, StringComparer.Ordinal);
			foreach (var item in items)
			{
				if (rangeIds.Contains(item.Id))
				{
					totalChars += item.TextLength;
				}
			}
		}

		if (!hasBlockBoundary && config.MinCompressRangeChars > 0 && totalChars < config.MinCompressRangeChars)
		{
			errors.Add($"[Compression FAILED: total compressible content too small ({totalChars} chars across {accepted.Count} range(s), min {config.MinCompressRangeChars}). " +
				$"To repair, add at least {config.MinCompressRangeChars - totalChars} more chars: extend the range(s) or combine more messages into one compress call.]");
			return Result(state, 0, 0, errors, warnings, noop: false);
		}

		// 条目按 id 索引一次：一提交多区间时逐区间扫全表会退化成 O(区间×消息)。
		var itemsById = new Dictionary<string, FoldItem>(items.Count, StringComparer.Ordinal);
		foreach (var item in items)
		{
			itemsById[item.Id] = item;
		}

		// 逐区间先算完整摘要与体积，整批都过门才落地：半批提交会多付一次前缀重写。
		var prepared = new List<Prepared>(accepted.Count);
		var summaryErrors = new List<string>();
		var auditErrors = new List<string>();
		var combinedSummary = 0;
		foreach (var entry in accepted)
		{
			CheckSummary(entry.Spec, config, single: accepted.Count == 1, summaryErrors);
			combinedSummary += entry.Spec.Summary.Length;

			var direct = new HashSet<string>(entry.Projection.DirectMessageIds, StringComparer.Ordinal);
			var directItems = new List<FoldItem>(direct.Count);
			var compressedTokens = 0L;
			foreach (var id in entry.Projection.DirectMessageIds)
			{
				if (itemsById.TryGetValue(id, out var item))
				{
					directItems.Add(item);
					compressedTokens += item.Tokens;
				}
			}

			var consumedBlocks = new List<FoldBlock>();
			foreach (var blockId in entry.Projection.ConsumedBlockIds)
			{
				if (state.BlockById(blockId) is not { } consumedBlock || consumedBlocks.Contains(consumedBlock))
				{
					continue;
				}

				consumedBlocks.Add(consumedBlock);
				compressedTokens += consumedBlock.SummaryTokens;
			}

			var summary = entry.Spec.Summary.Trim();
			// 开放目标行在蒸馏时机械继承；模型漏抄的从被消费块补回来，并留一条 warning 让它知道。
			summary = FoldObjectives.Apply(summary, FoldObjectives.Collect(consumedBlocks), out var carriedObjectives);
			if (carriedObjectives > 0)
			{
				warnings.Add($"[{entry.Spec.StartRef}..{entry.Spec.EndRef}] engine carried forward {carriedObjectives} open objective(s) omitted from the summary.");
			}

			// 文件清单由宿主从工具调用机械收集；改过的文件不再列在 read 里。
			summary = FoldFiles.Apply(summary, FoldFiles.Collect(directItems, consumedBlocks));
			// 图片引用由宿主机械补齐，不依赖模型照抄；蒸馏时从被消费块的摘要里继承。
			summary = FoldMediaRefs.Apply(
				summary,
				FoldMediaRefs.Collect(directItems, consumedBlocks));
			// 用户原话同样机械追加：模型把一句约束转述错，任务目标就位移了。
			summary = FoldAnchors.Apply(summary, FoldAnchors.Collect(directItems, consumedBlocks, config, compressedTokens));

			if (config.AuditConstraints)
			{
				foreach (var conflict in FoldAudit.Conflicts(directItems, summary))
				{
					auditErrors.Add($"[{entry.Spec.StartRef}..{entry.Spec.EndRef}] {conflict}");
				}

				foreach (var unknown in FoldAudit.UnknownRefs(summary, items))
				{
					warnings.Add($"[{entry.Spec.StartRef}..{entry.Spec.EndRef}] summary cites {unknown} — no such message in the current view; fix the ref or drop it.");
				}
			}

			// 严缩小门：追加了锚点的摘要如果仍不比原文小，这次折叠反而在涨上下文。
			// 小于 ShrinkGateFloor 的区间不看这条：真实配置下字符门已经挡住这种微小折叠。
			var summaryTokens = Compaction.ContextTokens.EstimateTextTokens(summary);
			if (compressedTokens >= ShrinkGateFloor && summaryTokens >= compressedTokens)
			{
				summaryErrors.Add($"[{entry.Spec.StartRef}..{entry.Spec.EndRef}] summary would not shrink the range (~{summaryTokens} tokens vs ~{compressedTokens} replaced; needs ≤ ~{Math.Max(1, compressedTokens - 1)} tokens); " +
					$"to repair, shorten the summary by ~{Math.Max(1, summaryTokens - compressedTokens + 1)} tokens or fold a larger range.");
			}

			prepared.Add(new Prepared(entry.Spec, entry.Projection, direct, directItems, consumedBlocks, compressedTokens, summary));
		}

		if (config.MinSummaryChars > 0 && accepted.Count > 1 && combinedSummary < config.MinSummaryChars)
		{
			summaryErrors.Add($"Combined summaries too short ({combinedSummary} chars, min {config.MinSummaryChars}).");
		}

		if (summaryErrors.Count > 0 || auditErrors.Count > 0)
		{
			errors.AddRange(summaryErrors);
			errors.AddRange(auditErrors);
			errors.Add("[Compression FAILED: nothing was folded; no prefix was rewritten.]");
			return Result(state, 0, 0, errors, warnings, noop: false);
		}

		var created = new List<FoldBlock>();
		var consumed = new List<string>();
		long tokensCompressed = 0;

		foreach (var entry in prepared)
		{
			foreach (var consumedBlock in entry.ConsumedBlocks)
			{
				consumedBlock.Active = false;
				if (!consumed.Contains(consumedBlock.BlockId))
				{
					consumed.Add(consumedBlock.BlockId);
				}
			}

			var summary = entry.Summary;
			var direct = entry.DirectIds;
			var compressedTokens = entry.CompressedTokens;

			// 解压过的叶子块被同一段覆盖重新压回去时原地更新：块 id 不变，模型手里的引用继续有效。
			var refold = state.Blocks.FirstOrDefault(candidate =>
				!candidate.Active && candidate.Expanded &&
				candidate.DirectBlockIds.Count == 0 &&
				candidate.EffectiveMessageIds.Count == direct.Count &&
				candidate.EffectiveMessageIds.All(direct.Contains));
			if (refold is not null)
			{
				refold.Summary = summary;
				refold.Active = true;
				refold.Expanded = false;
				refold.Retired = false;
				refold.PreviousSummary = null;
				refold.RewrittenAt = 0;
				refold.SurvivedCount = 0;
				refold.OldGeneration = false;
				refold.CompressedTokens = compressedTokens;
				created.Add(refold);
				covered.UnionWith(refold.EffectiveMessageIds);
				if (!activeBlocks.Contains(refold))
				{
					activeBlocks.Add(refold);
				}

				tokensCompressed += compressedTokens;
				continue;
			}

			// 写回块边界时用解析后的真实端点：endId 被钳过、区间因工具配对拓宽或反向时，
			// 不能把模型猜的号原样留在账本里。
			var startRef = FoldRefs.TryParse(entry.Spec.StartRef, out _) &&
				entry.Projection.StartIndex >= 0 && entry.Projection.StartIndex < items.Count &&
				items[entry.Projection.StartIndex].Ref is { Length: > 0 } actualStart
				? actualStart
				: FoldBoundaries.NormalizeMessageRef(entry.Spec.StartRef);
			var endRef = FoldRefs.TryParse(entry.Spec.EndRef, out _) &&
				entry.Projection.EndIndex >= 0 && entry.Projection.EndIndex < items.Count &&
				items[entry.Projection.EndIndex].Ref is { Length: > 0 } actualEnd
				? actualEnd
				: FoldBoundaries.NormalizeMessageRef(entry.Spec.EndRef);
			var run = "r" + state.NextRunId.ToString(System.Globalization.CultureInfo.InvariantCulture);
			state.NextRunId++;
			var block = new FoldBlock
			{
				BlockId = "b" + state.NextBlockId.ToString(System.Globalization.CultureInfo.InvariantCulture),
				RunId = run,
				Tier = entry.Projection.TargetTier,
				Topic = entry.Spec.Topic,
				Summary = summary,
				DirectMessageIds = [.. entry.Projection.DirectMessageIds],
				EffectiveMessageIds = [.. entry.Projection.EffectiveMessageIds],
				DirectBlockIds = [.. entry.Projection.ConsumedBlockIds],
				CompressedTokens = compressedTokens,
				CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				StartRef = startRef,
				EndRef = endRef,
				CompressCallId = entry.Spec.CallId,
			};
			state.NextBlockId++;
			state.Blocks.Add(block);
			created.Add(block);
			covered.UnionWith(block.EffectiveMessageIds);
			activeBlocks.Add(block);
			tokensCompressed += compressedTokens;
		}

		// 上一次 T1 nudge 的收成：折回的 token 不到候选的一半，说明模型只折了零头；
		// 记下 stall，下一次仲裁优先让攒够量的 T2/T3 走，避免 T1 反复空转。
		if (state.Nudge.LastT1FirePending > 0)
		{
			state.Nudge.T1HarvestStall = tokensCompressed < state.Nudge.LastT1FirePending * 0.5;
			state.Nudge.LastT1FirePending = 0;
		}

		if (created.Any(static block => block.Tier >= FoldTier.Tier2))
		{
			state.Nudge.T1HarvestStall = false;
		}

		state.TokensCompressed += tokensCompressed;
		state.CompressionCount += created.Count;
		state.Nudge.BaselineTokens = contextTokens;
		state.Nudge.LastNudgeShownTokens = 0;
		state.Nudge.LastPerMessageNudgeTokens = 0;
		state.Nudge.LastShownByTier.Clear();

		return Result(state, created.Count, tokensCompressed, errors, warnings, noop: false, created, consumed);
	}

	/// <summary>工具回执：成功给块与节省量，失败给每条原因。</summary>
	public static string Receipt(FoldCompressResult result)
	{
		if (result.BlocksCreated == 0)
		{
			if (result.Noop)
			{
				// 前缀与内核的回执分类一致：零提交的成功类会像失败一样被后续折叠吃掉，不常驻保护。
				var note = result.Warnings.Count > 0 ? " " + string.Join(" ", result.Warnings) : string.Empty;
				return $"[Compression no-op: nothing was folded and nothing failed; do not resend these ranges.{note}]";
			}

			var failure = string.Join(" | ", result.Errors.Concat(result.Warnings));
			return failure.StartsWith("[Compression FAILED", StringComparison.Ordinal)
				? failure
				: $"[Compression FAILED: {failure}]";
		}

		var builder = new StringBuilder();
		var detail = result.Created.Count == 1
			? $"{result.Created[0].StartRef}–{result.Created[0].EndRef}"
			: $"{result.Created.Count} ranges";
		builder.Append("[Compressed ").Append(detail).Append(" → ")
			.Append(result.BlocksCreated).Append(" block(s), ~")
			.Append(result.TokensCompressed).Append(" tokens saved.");
		foreach (var warning in result.Warnings)
		{
			builder.Append(' ').Append(warning);
		}

		builder.Append(']');
		var id = result.Created.Count == 1
			? result.Created[0].BlockId
			: result.Created[0].BlockId + ".." + result.Created[^1].BlockId;
		builder.Append("\n\nCompressed blocks: ").Append(id)
			.Append(". Use decompress({ blockId }) if you need the originals; search_context finds them by keyword.");
		return builder.ToString();
	}

	private static void CheckSummary(FoldRangeSpec spec, FoldConfig config, bool single, List<string> errors)
	{
		var range = $"[{spec.StartRef}..{spec.EndRef}]";
		var summary = spec.Summary;
		if (string.IsNullOrWhiteSpace(summary))
		{
			errors.Add($"{range} summary is empty.");
			return;
		}

		if (config.MaxSummaryChars > 0 && summary.Length > config.MaxSummaryChars)
		{
			errors.Add($"{range} summary too long ({summary.Length} chars, max {config.MaxSummaryChars}); to repair, shorten it by at least {summary.Length - config.MaxSummaryChars} chars.");
		}

		if (config.MinSummaryChars > 0 && single && summary.Length < config.MinSummaryChars)
		{
			errors.Add($"{range} summary too short ({summary.Length} chars, min {config.MinSummaryChars}); to repair, add at least {config.MinSummaryChars - summary.Length} chars.");
		}
	}

	private static FoldState Clone(FoldState source)
	{
		var clone = new FoldState
		{
			NextBlockId = source.NextBlockId,
			NextRunId = source.NextRunId,
			TokensCompressed = source.TokensCompressed,
			CompressionCount = source.CompressionCount,
			PrefixRewriteTokens = source.PrefixRewriteTokens,
			LastCacheReadTokens = source.LastCacheReadTokens,
			LastCacheWriteTokens = source.LastCacheWriteTokens,
		};
		clone.Blocks.AddRange(source.Blocks.Select(static block => block.Clone()));
		clone.PinnedMessageIds.AddRange(source.PinnedMessageIds);
		clone.HiddenMessageIds.AddRange(source.HiddenMessageIds);
		clone.Observations.AddRange(source.Observations);
		clone.NextObservationId = source.NextObservationId;
		clone.Nudge.BaselineTokens = source.Nudge.BaselineTokens;
		clone.Nudge.LastNudgeShownTokens = source.Nudge.LastNudgeShownTokens;
		clone.Nudge.LastPerMessageNudgeTokens = source.Nudge.LastPerMessageNudgeTokens;
		clone.Nudge.EstimateHoldStreak = source.Nudge.EstimateHoldStreak;
		clone.Nudge.LastT1FirePending = source.Nudge.LastT1FirePending;
		clone.Nudge.T1HarvestStall = source.Nudge.T1HarvestStall;
		clone.Nudge.TerminalStreak = source.Nudge.TerminalStreak;
		clone.Nudge.TerminalEscapeFired = source.Nudge.TerminalEscapeFired;
		foreach (var (tier, value) in source.Nudge.LastShownByTier)
		{
			clone.Nudge.LastShownByTier[tier] = value;
		}

		return clone;
	}

	private static FoldCompressResult Result(
		FoldState state,
		int blocks,
		long tokens,
		IReadOnlyList<string> errors,
		IReadOnlyList<string> warnings,
		bool noop,
		IReadOnlyList<FoldBlock>? created = null,
		IReadOnlyList<string>? consumed = null) =>
		new(state, blocks, tokens, errors, warnings, noop, created ?? [], consumed ?? []);

	private static string AddPrefix(List<string> errors, string message)
	{
		errors.Add(message);
		return message;
	}
}

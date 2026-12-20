using System.Text;

using PiWeft.CodingAgent.Compaction;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>增速门控的 nudge：决定是否提示、提示哪一层，并渲染提示文本。</summary>
public static class FoldNudge
{
	public const string OneCallHint =
		"ONE call, ONE string — fold every range you keep into a single compress call: one plain string holding one block per range ('m00150–m00220 topic' header line, then the summary). Ranges you still need can wait — they reappear in later nudges; never split the batch across separate calls.";

	public const string Tier2Guidance =
		"Your tier-1 compression summaries have accumulated. Distill them into a single denser tier-2 summary. Use block IDs as boundaries (startId and endId as bN). Any raw (uncompressed) messages sitting between the boundary blocks are absorbed into the tier-2 block as well — apply HOW TO COMPRESS to those raw messages and the TIER 2 distillation rules to the existing summaries, so the whole span is covered and nothing is lost.";

	public const string Tier3Guidance =
		"Your tier-2 compression summaries have accumulated. Condense them further into a tier-3 ultra-condensed summary. Use block IDs as boundaries (startId and endId as bN). Any raw (uncompressed) messages sitting between the boundary blocks are absorbed into the tier-3 block as well — apply HOW TO COMPRESS to those raw messages and the TIER 3 condensation rules to the existing summaries, so the whole span is covered and nothing is lost.";

	/// <summary>按窗口占比与增长门判定是否注入 nudge、注入哪一层。</summary>
	public static FoldNudgeDecision Decide(
		FoldState state,
		FoldConfig config,
		IReadOnlyList<FoldItem> view,
		FoldRecommendation recommendation,
		long tokenCount)
	{
		var limit = config.ModelContextLimit;
		var usage = limit > 0 ? tokenCount / (double)limit : 0;
		var growthTokens = config.ResolveGrowthTokens();
		var growthFloor = config.ResolveGrowthFloor(growthTokens);
		var minBenefit = config.ResolveMinPressureBenefit();
		var emergency = usage >= config.EmergencyThresholdPct;
		var overLimit = usage >= config.MaxContextLimitPct;
		var pressure = overLimit || emergency;

		// 先读基线再降水位：首轮 baseline 为 0 是“首次见到大 backlog”的判据。
		var baseline = state.Nudge.LastPerMessageNudgeTokens;
		var growthReference = state.Nudge.LastNudgeShownTokens > 0
			? state.Nudge.LastNudgeShownTokens
			: baseline > 0
				? baseline
				: tokenCount;
		var growth = tokenCount - growthReference;
		UpdateLowWaterMarks(state, tokenCount);

		long t1 = 0;
		foreach (var range in recommendation.Compressible)
		{
			if (config.MinCompressRangeChars <= 0 || range.Chars >= config.MinCompressRangeChars)
			{
				t1 += range.Tokens;
			}
		}

		// 每轮都会走这段：只累计数量与体积，目标块列表到真要注入 T2/T3 提示时再收集。
		var tier1Count = 0;
		var tier2Count = 0;
		long t2 = 0;
		long t3 = 0;
		foreach (var block in state.Blocks)
		{
			if (!IsSummaryBlock(block))
			{
				continue;
			}

			var tokens = block.SummaryTokens;
			if (block.Tier == FoldTier.Tier1)
			{
				tier1Count++;
				t2 += tokens;
			}
			else if (block.Tier == FoldTier.Tier2)
			{
				tier2Count++;
				t3 += tokens;
			}
		}
		var maxPending = Math.Max(t1, Math.Max(t2, t3));

		var firstSightReady = state.Nudge.LastNudgeShownTokens == 0 &&
			baseline == 0 &&
			usage >= config.MinContextLimitPct &&
			maxPending >= growthTokens;
		// 增长门也受最低占比约束：没有这个与条件，8% 的窗口只要增长 50K
		// 就会触发压缩，和“45% 以后才提示”的契约不一致。
		var growthReady = firstSightReady ||
			(usage >= config.MinContextLimitPct && growth >= growthFloor);
		var tier2Threshold = (long)Math.Round(growthTokens * config.Tier2GrowthMultiplier);

		var tier2Ready = config.TiersEnabled && CadenceMet(state, FoldTier.Tier2, tokenCount, growthFloor) &&
			(tier1Count >= config.Tier2Trigger || (t2 >= tier2Threshold && t2 > t1));
		var tier3Ready = config.TiersEnabled && CadenceMet(state, FoldTier.Tier3, tokenCount, growthFloor) &&
			(tier2Count >= config.Tier3Trigger || (t3 >= tier2Threshold && t3 > t2 && t3 > t1));

		FoldTier? tier = null;
		var reason = string.Empty;
		if (pressure)
		{
			var bestTier = FoldTier.Tier1;
			var bestPending = t1;
			if (config.TiersEnabled)
			{
				if (t2 > bestPending)
				{
					bestTier = FoldTier.Tier2;
					bestPending = t2;
				}

				if (t3 > bestPending)
				{
					bestTier = FoldTier.Tier3;
					bestPending = t3;
				}
			}

			// T1 上次只收了一小截：让攒够量的 T2/T3 先走，别在同一个空转通道上继续提示。
			if (state.Nudge.T1HarvestStall && config.TiersEnabled)
			{
				var floor = Math.Max(minBenefit, growthTokens);
				FoldTier? distillTier = t2 >= floor ? FoldTier.Tier2 : null;
				var distillPending = t2 >= floor ? t2 : 0;
				if (t3 >= floor && t3 > distillPending)
				{
					distillTier = FoldTier.Tier3;
					distillPending = t3;
				}

				if (distillTier is { } chosen && distillPending > 0)
				{
					bestTier = chosen;
					bestPending = distillPending;
				}
			}

			if (bestPending >= minBenefit)
			{
				tier = bestTier;
				reason = (emergency ? "EMERGENCY" : "OVER-LIMIT") +
					$" T{(int)bestTier}: max pending {bestPending}, usage {Math.Round(usage * 100)}%";
			}
			else
			{
				reason = (emergency ? "EMERGENCY" : "OVER-LIMIT") +
					$": usage {Math.Round(usage * 100)}% but max pending {bestPending} < min benefit {minBenefit} tokens";
			}
		}
		else if (growthReady)
		{
			var preferDistill = state.Nudge.T1HarvestStall && (tier2Ready || tier3Ready);
			if (t1 >= growthTokens && !preferDistill)
			{
				tier = FoldTier.Tier1;
				reason = $"T1 effective {t1} >= {growthTokens}, growth {growth}, usage {Math.Round(usage * 100)}%";
			}
			else if (tier2Ready)
			{
				tier = FoldTier.Tier2;
				reason = $"T2 distill ready: {tier1Count} tier-1 blocks ({t2} tokens), usage {Math.Round(usage * 100)}%";
			}
			else if (tier3Ready)
			{
				tier = FoldTier.Tier3;
				reason = $"T3 condense ready: {tier2Count} tier-2 blocks ({t3} tokens), usage {Math.Round(usage * 100)}%";
			}
			else
			{
				var pendingShort = maxPending < growthTokens;
				reason = pendingShort
					? $"max compressible {maxPending} < threshold {growthTokens}"
					: $"growth {growth} < floor {growthFloor}";
			}
		}
		else
		{
			var pendingShort = maxPending < growthTokens;
			var growthShort = growth < growthFloor;
			reason = pendingShort
				? $"max compressible {maxPending} < threshold {growthTokens}"
				: growthShort
					? $"growth {growth} < floor {growthFloor}"
					: $"max compressible {maxPending}, growth {growth}";
		}

		// 压力下没有任何通道能过收益门槛：连续三轮就是地板太高，压缩无法把上下文降下来。
		var stuck = pressure && tier is null;
		if (!stuck)
		{
			state.Nudge.TerminalStreak = 0;
			state.Nudge.TerminalEscapeFired = false;
		}
		else
		{
			state.Nudge.TerminalStreak++;
		}

		var terminal = stuck && state.Nudge.TerminalStreak >= 3 && !state.Nudge.TerminalEscapeFired;
		if (terminal)
		{
			state.Nudge.TerminalEscapeFired = true;
		}

		if (tier is { } injected)
		{
			state.Nudge.LastNudgeShownTokens = tokenCount;
			state.Nudge.LastShownByTier[(int)injected] = tokenCount;
			if (injected == FoldTier.Tier1)
			{
				// 记下这次 T1 提示允许多大的一笔；下一次 apply 用它判断收成。
				state.Nudge.LastT1FirePending = t1;
			}
			else
			{
				// 蒸馏本身就是对停滞通道的绕过；下一次 T1 重新从干净状态开始。
				state.Nudge.T1HarvestStall = false;
			}
		}

		IReadOnlyList<FoldBlock> targets = tier switch
		{
			FoldTier.Tier2 => BlocksAtTier(state, FoldTier.Tier1),
			FoldTier.Tier3 => BlocksAtTier(state, FoldTier.Tier2),
			_ => [],
		};

		return new FoldNudgeDecision(
			tier is not null || terminal,
			tier,
			terminal ? "TERMINAL: no channel can reclaim the benefit floor" : reason,
			recommendation.Compressible,
			recommendation.Protected,
			targets,
			growth,
			growthReference,
			t1,
			t2,
			t3,
			terminal);
	}

	private static bool IsSummaryBlock(FoldBlock block) => block.Active && !string.IsNullOrEmpty(block.Summary);

	private static List<FoldBlock> BlocksAtTier(FoldState state, FoldTier tier)
	{
		var blocks = new List<FoldBlock>();
		foreach (var block in state.Blocks)
		{
			if (IsSummaryBlock(block) && block.Tier == tier)
			{
				blocks.Add(block);
			}
		}

		return blocks;
	}

	/// <summary>渲染 nudge 文本：哲学、构成、压缩规则、候选区间。</summary>
	public static string Render(
		FoldNudgeDecision nudge,
		FoldState state,
		FoldConfig config,
		IReadOnlyList<FoldItem> view,
		IReadOnlyList<FoldItem> items,
		long tokenCount)
	{
		if (!nudge.ShouldInject)
		{
			return string.Empty;
		}

		if (nudge.Terminal)
		{
			var terminalUsage = config.ModelContextLimit > 0 ? tokenCount / (double)config.ModelContextLimit : 0;
			return "⚠️ CONTEXT FLOOR — usage " + Math.Round(terminalUsage * 100) +
				"% with no compressible range above the benefit floor. Compression cannot reduce this context below the limit; start a new session, call acp_handoff for a structured handoff, or use native compaction. Do not keep calling compress on the same content.";
		}

		var breakdown = Breakdown(view, nudge.GrowthSinceReference);
		var howTo = config.LeanPrompts ? FoldPrompts.LeanHowToCompress : FoldPrompts.HowToCompressRules;
		var usage = config.ModelContextLimit > 0 ? tokenCount / (double)config.ModelContextLimit : 0;
		var isEmergency = usage >= config.EmergencyThresholdPct;
		var isHighPressure = usage >= config.MaxContextLimitPct;
		List<string> lines = [with(capacity: 12)];

		if (nudge.Tier is FoldTier.Tier2 or FoldTier.Tier3)
		{
			var tier = nudge.Tier.Value;
			var isT2 = tier == FoldTier.Tier2;
			lines.Add(isEmergency
				? "[EMERGENCY — TIER " + (isT2 ? "2 DISTILLATION" : "3 CONDENSATION") + "] Context limit reached — distill NOW into a denser summary to reclaim tokens."
				: isHighPressure
					? "[HIGH PRESSURE — TIER " + (isT2 ? "2 DISTILLATION" : "3 CONDENSATION") + "] Context usage is high — distill now to reclaim tokens."
					: "[TIER " + (isT2 ? "2 DISTILLATION" : "3 CONDENSATION") + " TRIGGER]");
			if (!isEmergency && !isHighPressure)
			{
				lines.Insert(0, "This is an efficiency nudge to compress early and keep context lean — not an overflow warning. A separate, stronger alert will appear if the context is actually full.");
				lines.Insert(1, string.Empty);
				if (!config.LeanPrompts)
				{
					lines.Insert(2, FoldPrompts.CompressPhilosophy);
					lines.Insert(3, string.Empty);
				}
			}

			if (breakdown.Length > 0)
			{
				lines.Add(breakdown);
				lines.Add(string.Empty);
			}

			lines.Add(isT2 ? Tier2Guidance : Tier3Guidance);
			lines.Add(FormatTierTargets(nudge.TierTargets));
			var first = nudge.TierTargets.Count > 0 ? nudge.TierTargets[0].BlockId : "b1";
			var last = nudge.TierTargets.Count > 0 ? nudge.TierTargets[^1].BlockId : "b5";
			lines.Add($"Example: compress({{ content: \"{first}–{last} optional topic\\nsummary markdown...\" }})");
			lines.Add(string.Empty);
			lines.Add(howTo);
			if (!config.LeanPrompts)
			{
				lines.Add(string.Empty);
				lines.Add(isT2 ? FoldPrompts.Tier2DistillRules : FoldPrompts.Tier3CondenseRules);
			}

			return string.Join("\n", lines);
		}

		if (isEmergency)
		{
			lines.Add("⚠️ Context limit reached — compress now. Prioritize consumed tool outputs.");
			if (!config.LeanPrompts)
			{
				lines.Add(string.Empty);
				lines.Add(FoldPrompts.CompressPhilosophy);
			}
		}
		else if (isHighPressure)
		{
			lines.Add("⚠️ Context pressure is high — compress now. Prioritize consumed tool outputs.");
			if (!config.LeanPrompts)
			{
				lines.Add(string.Empty);
				lines.Add(FoldPrompts.CompressPhilosophy);
			}
		}
		else
		{
			lines.Add("This is an efficiency nudge to compress early and keep context lean — not an overflow warning. A separate, stronger alert will appear if the context is actually full.");
			if (!config.LeanPrompts)
			{
				lines.Add(string.Empty);
				lines.Add(FoldPrompts.CompressPhilosophy);
			}
		}

		if (breakdown.Length > 0)
		{
			lines.Add(string.Empty);
			lines.Add(breakdown);
		}

		lines.Add(string.Empty);
		lines.Add(howTo);
		lines.Add(string.Empty);
		lines.Add(FormatRanges(nudge.Ranges, nudge.ProtectedRanges));
		var blockMap = FormatBlockMap(state, items);
		if (blockMap.Length > 0)
		{
			lines.Add(string.Empty);
			lines.Add(blockMap);
		}

		lines.Add(string.Empty);
		lines.Add("💡 If you compress, fold the ranges you keep in ONE call — ONE plain string holding every range, each block starting with its 'mNNNNN–mNNNNN topic' header line (a valid JSON string: \\\" and \\n). Ranges the task still needs can wait — they reappear in later nudges.");
		return string.Join("\n", lines);
	}

	/// <summary>候选与受保护区间合并成按时间排序的清单；重叠或相邻的段合成一行。</summary>
	public static string FormatRanges(
		IReadOnlyList<FoldRange> compressible,
		IReadOnlyList<FoldProtectedRange> protectedRanges)
	{
		if (compressible.Count == 0 && protectedRanges.Count == 0)
		{
			return "[No specific ranges detected — compress any consumed content.]";
		}

		var entries = new List<RangeLine>(compressible.Count + protectedRanges.Count);
		foreach (var range in compressible)
		{
			entries.Add(new RangeLine
			{
				StartIndex = range.StartIndex,
				EndIndex = range.EndIndex,
				StartRef = range.StartRef,
				EndRef = range.EndRef,
				Count = range.Count,
				Tokens = range.Tokens,
				CompressibleCount = range.Count,
				CompressibleTokens = range.Tokens,
				UserMessages = range.UserMessages,
				ToolPercent = range.ToolPercent,
				NoMergeBefore = range.NoMergeBefore,
			});
		}

		foreach (var range in protectedRanges)
		{
			entries.Add(new RangeLine
			{
				StartIndex = range.StartIndex,
				EndIndex = range.EndIndex,
				StartRef = range.StartRef,
				EndRef = range.EndRef,
				Count = range.Count,
				Tokens = range.Tokens,
				ProtectedCount = range.Count,
				ProtectedTokens = range.Tokens,
				ProtectedTools = [.. range.Tools],
			});
		}

		entries.Sort(static (left, right) => left.StartIndex.CompareTo(right.StartIndex));
		var merged = new List<RangeLine>();
		foreach (var entry in entries)
		{
			var last = merged.Count > 0 ? merged[^1] : null;
			// 相邻的保护段和可压段合成一行，模型才看得出「这段能压多少、哪里不能碰」。
			if (last is not null && !entry.NoMergeBefore && entry.StartIndex <= last.EndIndex + 1)
			{
				last.EndIndex = Math.Max(last.EndIndex, entry.EndIndex);
				last.EndRef = entry.EndRef;
				last.Count += entry.Count;
				last.Tokens += entry.Tokens;
				last.CompressibleCount += entry.CompressibleCount;
				last.CompressibleTokens += entry.CompressibleTokens;
				last.ProtectedCount += entry.ProtectedCount;
				last.ProtectedTokens += entry.ProtectedTokens;
				last.UserMessages += entry.UserMessages;
				foreach (var tool in entry.ProtectedTools)
				{
					if (!last.ProtectedTools.Contains(tool))
					{
						last.ProtectedTools.Add(tool);
					}
				}
			}
			else
			{
				merged.Add(entry);
			}
		}

		var lines = new List<string>(merged.Count);
		foreach (var entry in merged)
		{
			var (start, end) = FoldRefs.Ordered(entry.StartRef, entry.EndRef);
			var userNote = entry.UserMessages > 0
				? $" · {entry.UserMessages} user msg{(entry.UserMessages > 1 ? "s" : "")}"
				: string.Empty;
			var tools = string.Join(", ", entry.ProtectedTools);
			var state = entry.ProtectedTokens > 0
				? entry.CompressibleTokens > 0
					? $" [{FoldText.FormatK(entry.CompressibleTokens)} compressible | {FoldText.FormatK(entry.ProtectedTokens)} protected: {tools}]"
					: $" [PROTECTED: {tools} — not compressible]"
				: $" [tool {entry.ToolPercent}% | text {100 - entry.ToolPercent}%]";
			lines.Add($"  {start}–{end}  {entry.Count} msgs  {FoldText.FormatK(entry.Tokens)}{state}{userNote}");
		}

		return $"Compressible ranges ({lines.Count}, oldest first):\n{string.Join("\n", lines)}";
	}

	private sealed class RangeLine
	{
		public int StartIndex { get; init; }

		public int EndIndex { get; set; }

		public required string StartRef { get; init; }

		public required string EndRef { get; set; }

		public int Count { get; set; }

		public long Tokens { get; set; }

		public int CompressibleCount { get; set; }

		public long CompressibleTokens { get; set; }

		public int ProtectedCount { get; set; }

		public long ProtectedTokens { get; set; }

		public int UserMessages { get; set; }

		public int ToolPercent { get; init; }

		public List<string> ProtectedTools { get; init; } = [];

		public bool NoMergeBefore { get; init; }
	}

	private static string FormatTierTargets(IReadOnlyList<FoldBlock> blocks)
	{
		if (blocks.Count == 0)
		{
			return "Target blocks: (none — no tier blocks found)";
		}

		var builder = new StringBuilder();
		builder.Append("Target ").Append(blocks[0].Tier == FoldTier.Tier1 ? "tier-1" : "tier-2")
			.Append(" blocks to distill (").Append(blocks.Count).Append("):");
		foreach (var block in blocks)
		{
			var summaryTokens = block.SummaryTokens;
			builder.Append("\n  ").Append(block.BlockId).Append("  ")
				.Append(block.EffectiveMessageIds.Count).Append(" msgs  ")
				.Append(FoldText.FormatK(block.CompressedTokens)).Append('→')
				.Append(FoldText.FormatK(summaryTokens));
			if (block.Topic is { Length: > 0 } topic)
			{
				builder.Append("  \"").Append(topic).Append('"');
			}
		}

		return builder.ToString();
	}

	private static string FormatBlockMap(FoldState state, IReadOnlyList<FoldItem> items)
	{
		const int MaxShown = 8;
		var indexById = new Dictionary<string, int>(StringComparer.Ordinal);
		for (var index = 0; index < items.Count; index++)
		{
			if (items[index].Ref is { Length: > 0 })
			{
				indexById[items[index].Id] = index;
			}
		}

		var spans = new List<string>();
		foreach (var block in state.ActiveBlocks.Where(static block => !block.Retired))
		{
			var present = block.EffectiveMessageIds
				.Where(indexById.ContainsKey)
				.Select(id => indexById[id])
				.ToArray();
			if (present.Length == 0)
			{
				continue;
			}

			var start = items[present.Min()].Ref;
			var end = items[present.Max()].Ref;
			var tier = block.Tier > FoldTier.Tier1 ? $" t{(int)block.Tier}" : string.Empty;
			spans.Add($"{block.BlockId}={start}–{end}{tier}");
		}

		var retiredCount = state.ActiveBlocks.Count(static block => block.Retired);
		if (spans.Count == 0 && retiredCount == 0)
		{
			return string.Empty;
		}

		var hidden = Math.Max(0, spans.Count - MaxShown);
		var shown = hidden > 0 ? spans.TakeLast(MaxShown) : spans;
		var prefix = hidden > 0 ? $"…+{hidden} older · " : string.Empty;
		var resident = spans.Count == 0
			? "No resident blocks"
			: $"Active blocks ({spans.Count}): {prefix}{string.Join(" · ", shown)}";
		return retiredCount > 0 ? $"{resident} · {retiredCount} retired" : resident;
	}

	/// <summary>上下文构成：系统 / 工具 / 摘要 / 代码 / 正文。</summary>
	public static string Breakdown(IReadOnlyList<FoldItem> view, long growth)
	{
		long system = 0, tool = 0, summaries = 0, code = 0, text = 0;
		foreach (var item in view)
		{
			var tokens = item.Tokens;
			if (item.Kind == FoldKind.Summary)
			{
				summaries += tokens;
			}
			else if (item.Kind == FoldKind.ToolResult)
			{
				tool += tokens;
			}
			else if (item.Kind == FoldKind.System)
			{
				system += tokens;
			}
			else if (item.Message is { } message && FoldText.ContainsCodeFence(message))
			{
				code += tokens;
			}
			else
			{
				text += tokens;
			}
		}

		var parts = new List<string>();
		if (system > 0) parts.Add(FoldText.FormatK(system) + " system");
		if (tool > 0) parts.Add(FoldText.FormatK(tool) + " tool");
		if (summaries > 0) parts.Add(FoldText.FormatK(summaries) + " summaries");
		if (code > 0) parts.Add(FoldText.FormatK(code) + " code");
		if (text > 0) parts.Add(FoldText.FormatK(text) + " text");
		if (parts.Count == 0)
		{
			return string.Empty;
		}

		var growthNote = growth > 0 ? $"\n+{FoldText.FormatK(growth)} since last nudge" : string.Empty;
		return $"Context breakdown: {string.Join(" | ", parts)}{growthNote}";
	}

	private static bool CadenceMet(FoldState state, FoldTier tier, long tokenCount, long growthFloor) =>
		!state.Nudge.LastShownByTier.TryGetValue((int)tier, out var last) || last == 0 || tokenCount - last >= growthFloor;

	/// <summary>引用基线只随观测值下移，不跟着上移；否则压缩后残留的高读数会锁死增长门。</summary>
	private static void UpdateLowWaterMarks(FoldState state, long tokenCount)
	{
		if (state.Nudge.LastPerMessageNudgeTokens == 0 || tokenCount < state.Nudge.LastPerMessageNudgeTokens)
		{
			state.Nudge.LastPerMessageNudgeTokens = tokenCount;
		}

		if (state.Nudge.LastNudgeShownTokens > 0 && tokenCount < state.Nudge.LastNudgeShownTokens)
		{
			state.Nudge.LastNudgeShownTokens = tokenCount;
		}

		foreach (var tier in state.Nudge.LastShownByTier.Keys.ToArray())
		{
			if (state.Nudge.LastShownByTier[tier] > tokenCount)
			{
				state.Nudge.LastShownByTier[tier] = tokenCount;
			}
		}
	}
}

using System.Runtime.InteropServices;
using System.Text;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary><c>acp_status</c> 的文本报告。</summary>
public static class FoldReport
{
	/// <summary>生成 <c>acp_status</c> 文本；<paramref name="scope"/> 决定概览、块账本或未压缩清单。</summary>
	public static string Build(
		FoldState state,
		FoldConfig config,
		IReadOnlyList<FoldItem> view,
		IReadOnlyList<FoldItem> rawItems,
		FoldRecommendation recommendation,
		long contextTokens,
		string? scope,
		string? viewMode,
		string? toolFilter,
		string? sort,
		int limit,
		string? decisionReason = null)
	{
		if (string.Equals(scope, "compressed", StringComparison.OrdinalIgnoreCase))
		{
			var active = state.ActiveBlocks.OrderBy(static block => NumericPart(block.BlockId)).ToList();
			return CompressedDrilldown(active, state, sort, limit);
		}

		if (string.Equals(scope, "uncompressed", StringComparison.OrdinalIgnoreCase))
		{
			if (string.Equals(viewMode, "messages", StringComparison.OrdinalIgnoreCase))
			{
				return MessageDrilldown(rawItems, state, toolFilter, sort, limit);
			}

			return UncompressedRanges(view, state, sort, limit);
		}

		return Overview(state, config, view, recommendation, contextTokens, limit, decisionReason);
	}

	private static string Overview(
		FoldState state,
		FoldConfig config,
		IReadOnlyList<FoldItem> view,
		FoldRecommendation recommendation,
		long contextTokens,
		int limit,
		string? decisionReason = null)
	{
		var lines = new List<string>();
		var usage = config.ModelContextLimit > 0 ? contextTokens / (double)config.ModelContextLimit : 0;
		lines.Add($"CONTEXT — {FoldText.FormatK(contextTokens)} / {(config.ModelContextLimit > 0 ? FoldText.FormatK(config.ModelContextLimit) : "?")} ({Math.Round(usage * 100)}%)");
		if (!string.IsNullOrWhiteSpace(decisionReason))
		{
			lines.Add($"LAST NUDGE DECISION — {decisionReason}");
		}

		if (state.PrefixRewriteTokens > 0 || state.LastCacheReadTokens > 0 || state.LastCacheWriteTokens > 0)
		{
			lines.Add($"CACHE — last request read {FoldText.FormatK(state.LastCacheReadTokens)}, write {FoldText.FormatK(state.LastCacheWriteTokens)}; fold prefix rewrites {FoldText.FormatK(state.PrefixRewriteTokens)}");
		}

		lines.Add(string.Empty);

		var tally = Tally(view);
		var visibleTotal = tally.Tool + tally.Text + tally.Summaries;
		lines.Add("CONTEXT BREAKDOWN");
		lines.Add($"  {FoldText.FormatK(tally.Tool)} tool ({Percent(tally.Tool, visibleTotal)}%) | {FoldText.FormatK(tally.Text)} text ({Percent(tally.Text, visibleTotal)}%) | {FoldText.FormatK(tally.Summaries)} summaries ({Percent(tally.Summaries, visibleTotal)}%)");
		if (tally.TopTools.Count > 0)
		{
			lines.Add($"  Top tools: {string.Join(", ", tally.TopTools.Select(pair => $"{pair.Key} ({Percent(pair.Value, visibleTotal)}%)"))}");
		}

		if (view.Any(static item => item.IsCcrStored))
		{
			var stored = view.Count(static item => item.IsCcrStored);
			lines.Add($"  {stored} tool result(s) stored behind [acp-stored] placeholders — {FoldCcr.RetrieveToolName}(blockId: \"m00423\") returns one.");
		}

		if (view.Any(static item => item.IsDeterministicStored))
		{
			var stubbed = view.Count(static item => item.IsDeterministicStored);
			lines.Add($"  {stubbed} tool result(s) replaced by deterministic [acp-compact] stubs — {FoldCcr.RetrieveToolName}(blockId: \"m00423\") returns the original.");
		}

		if (view.Any(static item => item.IsMasked && !item.IsCcrStored && !item.IsDeterministicStored))
		{
			var truncated = view.Count(static item => item.IsMasked && !item.IsCcrStored && !item.IsDeterministicStored);
			lines.Add($"  {truncated} message(s) truncated for context space — {FoldCcr.RetrieveToolName}(blockId: \"m00423\") returns the original.");
		}

		if (state.HiddenMessageIds.Count > 0)
		{
			lines.Add($"HIDDEN — {state.HiddenMessageIds.Count} message(s) omitted from the view; search_context still finds them, acp_unhide restores one.");
		}

		if (state.Observations.Count > 0)
		{
			lines.Add($"OBSERVATIONS — {state.Observations.Count} durable fact(s), injected into every view; acp_unobserve removes one");
			foreach (var observation in state.Observations.Take(Math.Max(1, limit)))
			{
				var source = observation.Ref is { Length: > 0 } observationRef ? $" ({observationRef})" : string.Empty;
				lines.Add($"  [{observation.Id}] {observation.Text}{source}");
			}
		}

		var blocks = state.ActiveBlocks.OrderBy(static block => NumericPart(block.BlockId)).ToList();
		var retired = blocks.Where(static block => block.Retired).ToList();
		blocks = blocks.Where(static block => !block.Retired).ToList();
		lines.Add(string.Empty);
		if (blocks.Count == 0 && retired.Count == 0)
		{
			lines.Add("COMPRESSED BLOCKS");
			lines.Add("  No compressed blocks.");
		}
		else
		{
			var summaryTokens = blocks.Sum(static block => SummaryTokens(block)) + retired.Sum(static block => SummaryTokens(block));
			var originalTokens = blocks.Sum(static block => block.CompressedTokens) + retired.Sum(static block => block.CompressedTokens);
			var counts = retired.Count == 0
				? $"{blocks.Count} resident"
				: $"{blocks.Count} resident, {retired.Count} retired";
			lines.Add($"COMPRESSED BLOCKS — {counts} ({FoldText.FormatK(summaryTokens)} summary, {FoldText.FormatK(originalTokens)} original)");
			if (blocks.Count > 0)
			{
				var tier1 = blocks.Count(static block => block.Tier == FoldTier.Tier1);
				var tier2 = blocks.Count(static block => block.Tier == FoldTier.Tier2);
				var tier3 = blocks.Count(static block => block.Tier == FoldTier.Tier3);
				lines.Add($"  Tier usage: T1 {tier1} | T2 {tier2} | T3 {tier3}");
				lines.Add(string.Empty);
				foreach (var block in blocks.Take(limit))
				{
					lines.Add($"  {block.BlockId} (T{(int)block.Tier})  {FoldText.FormatK(block.CompressedTokens)}→{FoldText.FormatK(SummaryTokens(block))}  {block.EffectiveMessageIds.Count} msgs  \"{block.Topic ?? "(no topic)"}\"");
				}

				if (blocks.Count > limit)
				{
					lines.Add($"  ... and {blocks.Count - limit} more blocks not shown (scope:\"compressed\", limit:{blocks.Count} for full list)");
				}
			}

			if (retired.Count > 0)
			{
				var shown = string.Join(", ", retired.Take(limit).Select(
					static block => $"{block.BlockId} ({FoldText.FormatK(block.CompressedTokens)}→{FoldText.FormatK(SummaryTokens(block))})"));
				var more = retired.Count > limit ? $" ... and {retired.Count - limit} more" : string.Empty;
				lines.Add($"  Retired: {shown}{more}");
			}
		}

		lines.Add(string.Empty);
		lines.Add($"UNCOMPRESSED — {FoldText.FormatK(recommendation.Compressible.Sum(static range => range.Tokens))} in {recommendation.Compressible.Count} compressible range(s)");
		foreach (var range in recommendation.Compressible.Take(limit))
		{
			var (start, end) = FoldRefs.Ordered(range.StartRef, range.EndRef);
			lines.Add($"  {start}–{end}  {range.Count} msgs  {FoldText.FormatK(range.Tokens)} [tool {range.ToolPercent}% | text {100 - range.ToolPercent}%]");
		}

		lines.Add(string.Empty);
		if (retired.Count > 0)
		{
			lines.Add("Tip: acp_restore({ blockId }) makes a retired block resident again; decompress still works on retired blocks.");
		}

		lines.Add("Tip: call again with scope:\"uncompressed\" for the compressible-ranges listing (view:\"messages\" drills into individual refs)");
		return string.Join("\n", lines);
	}

	private static string UncompressedRanges(
		IReadOnlyList<FoldItem> view,
		FoldState state,
		string? sort,
		int limit)
	{
		var lines = new List<string>();
		var visible = view.Where(static item => !item.IsSynthetic && item.Kind != FoldKind.System).ToList();
		var total = visible.Sum(static item => item.Tokens);
		lines.Add($"UNCOMPRESSED — {FoldText.FormatK(total)} | {visible.Count} visible messages");
		lines.Add(string.Empty);
		lines.Add($"Sorted by {(string.Equals(sort, "time", StringComparison.OrdinalIgnoreCase) ? "time" : "size")}");
		lines.Add(string.Empty);

		// 与推荐表同一套分段：连续可见消息一组，用户消息在组内达到 3 条后另起一组。
		var groups = new List<List<FoldItem>>();
		var current = new List<FoldItem>();
		foreach (var item in view)
		{
			if (item.IsSynthetic || item.Kind == FoldKind.System)
			{
				if (current.Count > 0)
				{
					groups.Add(current);
					current = [];
				}

				continue;
			}

			if (current.Count >= 3 && item.IsAuthoredUser)
			{
				groups.Add(current);
				current = [];
			}

			current.Add(item);
		}

		if (current.Count > 0)
		{
			groups.Add(current);
		}

		var rows = groups.Select(BuildRow).ToList();
		if (!string.Equals(sort, "time", StringComparison.OrdinalIgnoreCase))
		{
			rows.Sort(static (left, right) => right.Tokens.CompareTo(left.Tokens));
		}

		if (rows.Count == 0)
		{
			lines.Add("  (no raw uncompressed messages)");
		}
		else
		{
			foreach (var row in rows.Take(limit))
			{
				var range = row.Count == 1 ? row.StartRef : row.StartRef + "–" + row.EndRef;
				var perMessage = row.Count > 1 ? $" ({row.Tokens / row.Count}/msg)" : string.Empty;
				lines.Add($"  {range}  ({row.Count} msgs, {FoldText.FormatK(row.Tokens)}{perMessage}) {row.Tool}");
			}

			if (rows.Count > limit)
			{
				lines.Add($"  ... and {rows.Count - limit} more ranges");
			}

			lines.Add(string.Empty);
			lines.Add("  To fold one of the ranges above: compress({ content: \"m00150–m00220 optional topic\\n<summary markdown>\" })");
		}

		var summaries = view.Where(static item => item.Kind == FoldKind.Summary).ToList();
		if (summaries.Count > 0)
		{
			lines.Add(string.Empty);
			lines.Add($"ALREADY-COMPRESSED SUMMARY NODES — {summaries.Count} node(s), {FoldText.FormatK(summaries.Sum(static item => item.Tokens))}");
			var nodeList = summaries.Take(limit).Select(item =>
			{
				var block = item.SummaryOfBlockId is { } blockId ? state.BlockById(blockId) : null;
				return block is null ? item.SummaryOfBlockId ?? "?" : $"{block.BlockId} (T{(int)block.Tier}) {FoldText.FormatK(item.Tokens)}";
			});
			lines.Add("  " + string.Join(" · ", nodeList));
			lines.Add("  These are block summaries already in the view — plain m-ref ranges do not fold them; only tier distillation (block-ID boundaries) does.");
		}

		return string.Join("\n", lines);
	}

	private sealed record UncompressedRow(string StartRef, string EndRef, int Count, long Tokens, string Tool);

	private static UncompressedRow BuildRow(List<FoldItem> group)
	{
		var toolTokens = new Dictionary<string, long>(StringComparer.Ordinal);
		long tokens = 0;
		foreach (var item in group)
		{
			tokens += item.Tokens;
			var tool = item.ToolName is { Length: > 0 } name
				? name
				: item.Kind == FoldKind.ToolResult ? "tool" : item.Kind == FoldKind.Reasoning ? "thinking" : "text";
			toolTokens[tool] = toolTokens.GetValueOrDefault(tool) + item.Tokens;
		}

		var dominant = toolTokens.Count == 0 ? "text" : toolTokens.MaxBy(static pair => pair.Value).Key;
		return new UncompressedRow(group[0].Ref ?? "(unrefed)", group[^1].Ref ?? "(unrefed)", group.Count, tokens, dominant);
	}

	private static string MessageDrilldown(
		IReadOnlyList<FoldItem> rawItems,
		FoldState state,
		string? toolFilter,
		string? sort,
		int limit)
	{
		var covered = state.CoveredMessageIds();
		var all = rawItems
			.Where(item => !item.IsSynthetic && item.Kind != FoldKind.System && !covered.Contains(item.Id))
			.ToList();
		var rows = string.IsNullOrEmpty(toolFilter)
			? all
			: all.Where(item => string.Equals(item.ToolName, toolFilter, StringComparison.OrdinalIgnoreCase)).ToList();

		var order = sort switch
		{
			"time" => rows.OrderBy(static item => item.Index).ToList(),
			"tool" => rows.OrderBy(static item => item.ToolName ?? "text", StringComparer.OrdinalIgnoreCase)
				.ThenByDescending(static item => item.Tokens).ToList(),
			_ => rows.OrderByDescending(static item => item.Tokens).ToList(),
		};

		var total = order.Sum(static item => item.Tokens);
		var allTotal = all.Sum(static item => item.Tokens);
		var header = string.IsNullOrEmpty(toolFilter)
			? $"UNCOMPRESSED — {FoldText.FormatK(total)} | {order.Count} msgs"
			: $"UNCOMPRESSED — {toolFilter}: {FoldText.FormatK(total)} | {order.Count} msgs | {Percent(total, allTotal)}% of visible";
		var lines = new List<string>
		{
			header,
			$"Sorted by {(string.IsNullOrEmpty(sort) ? "size" : sort)}",
			string.Empty,
		};
		foreach (var row in order.Take(limit))
		{
			var tool = row.ToolName is { Length: > 0 } name ? name : row.Kind == FoldKind.ToolResult ? "tool" : "text";
			lines.Add($"  {(string.IsNullOrEmpty(row.Ref) ? "(unrefed)" : row.Ref)}  {FoldText.FormatK(row.Tokens)}  {tool}");
		}

		if (order.Count > limit)
		{
			lines.Add(string.Empty);
			lines.Add($"{limit} of {order.Count} shown.");
		}

		return string.Join("\n", lines);
	}

	private static string CompressedDrilldown(
		IReadOnlyList<FoldBlock> blocks,
		FoldState state,
		string? sort,
		int limit)
	{
		var retiredCount = blocks.Count(static block => block.Retired);
		var residentCount = blocks.Count - retiredCount;
		var counts = retiredCount == 0 ? $"{residentCount} resident" : $"{residentCount} resident, {retiredCount} retired";
		var lines = new List<string>
		{
			$"COMPRESSED BLOCKS — {counts} ({FoldText.FormatK(state.TokensCompressed)} original folded, {state.CompressionCount} block(s) created)",
			string.Empty,
		};
		var ordered = string.Equals(sort, "time", StringComparison.OrdinalIgnoreCase)
			? blocks.OrderBy(static block => block.CreatedAt).ToList()
			: blocks.OrderByDescending(static block => block.CompressedTokens).ToList();
		foreach (var block in ordered.Take(limit))
		{
			var stateText = block.Retired ? "retired" : block.Active ? "active" : "consumed";
			lines.Add($"  {block.BlockId} (T{(int)block.Tier}, {stateText})  {block.StartRef}–{block.EndRef}  {FoldText.FormatK(block.CompressedTokens)}→{FoldText.FormatK(SummaryTokens(block))}  {block.EffectiveMessageIds.Count} msgs  \"{block.Topic ?? "(no topic)"}\"");
			if (block.DirectBlockIds.Count > 0)
			{
				lines.Add($"     consumed blocks: {string.Join(", ", block.DirectBlockIds)}");
			}
		}

		if (blocks.Count > limit)
		{
			lines.Add($"  ... and {blocks.Count - limit} more");
		}

		return string.Join("\n", lines);
	}

	private static (long Tool, long Text, long Summaries, long System, IReadOnlyList<KeyValuePair<string, long>> TopTools) Tally(
		IReadOnlyList<FoldItem> view)
	{
		long tool = 0, text = 0, summaries = 0, system = 0;
		var byTool = new Dictionary<string, long>(StringComparer.Ordinal);
		foreach (var item in view)
		{
			if (item.Kind == FoldKind.Summary)
			{
				summaries += item.Tokens;
			}
			else if (item.Kind == FoldKind.ToolResult)
			{
				tool += item.Tokens;
				var name = item.ToolName is { Length: > 0 } toolName ? toolName : "tool";
				CollectionsMarshal.GetValueRefOrAddDefault(byTool, name, out _) += item.Tokens;
			}
			else if (item.Kind == FoldKind.System)
			{
				system += item.Tokens;
			}
			else
			{
				text += item.Tokens;
			}
		}

		var top = byTool.OrderByDescending(static pair => pair.Value).Take(3).ToList();
		return (tool, text, summaries, system, top);
	}

	private static long Percent(long part, long total) => total <= 0 ? 0 : (long)Math.Round(part * 100.0 / total);

	public static long SummaryTokens(FoldBlock block) => block.SummaryTokens;

	private static int NumericPart(string blockId) =>
		blockId.Length > 1 && int.TryParse(blockId.AsSpan(1), out var value) ? value : 0;

	/// <summary>单行截断预览。</summary>
	public static string Preview(string text, int max)
	{
		var single = text.Replace('\n', ' ').Trim();
		if (single.Length <= max)
		{
			return single;
		}

		return single[..max] + "…";
	}

	/// <summary>保留换行的预览：摘要与解压内容按原文结构更好读。</summary>
	public static string PreviewMultiline(string text, int max)
	{
		var trimmed = text.Trim();
		return trimmed.Length <= max ? trimmed : trimmed[..max] + "…";
	}


}

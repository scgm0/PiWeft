using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>解压、检索与应急截断。</summary>
public static class FoldActions
{
	public const string TruncationMarker = "[truncated for context space]";

	public sealed record DecompressOutcome(string Text, bool Ok, FoldState? State);

	public sealed record BlockOpOutcome(string Text, bool Ok, FoldState? State);

	/// <summary>恢复一个块：默认只解一层，<paramref name="full"/> 解到原文，<paramref name="toFile"/> 写到文件。</summary>
	public static DecompressOutcome Decompress(
		FoldState input,
		IReadOnlyList<FoldItem> items,
		string blockId,
		bool full,
		bool inline,
		string? toFile,
		string? cwd)
	{
		var block = input.BlockById(blockId);
		if (block is null && FoldRefs.TryParse(blockId, out var messageIndex))
		{
			// 消息 ref 也接受：找到它所属的块再解压，省得先 acp_status 查 blockId。
			var reference = FoldRefs.IndexToRef(messageIndex);
			var item = items.FirstOrDefault(candidate =>
				string.Equals(candidate.Ref, reference, StringComparison.OrdinalIgnoreCase));
			if (item is not null)
			{
				block = input.Blocks.FirstOrDefault(candidate =>
						candidate.Active && candidate.EffectiveMessageIds.Contains(item.Id, StringComparer.Ordinal)) ??
					input.Blocks.FirstOrDefault(candidate =>
						candidate.EffectiveMessageIds.Contains(item.Id, StringComparer.Ordinal));
			}

			if (block is null)
			{
				return new DecompressOutcome(
					$"[decompress FAILED: {reference} is not covered by a compressed block — it is already visible or was never folded.]",
					false,
					null);
			}
		}

		if (block is null)
		{
			return new DecompressOutcome(
				$"[decompress FAILED: block {blockId} does not exist in this session — run acp_status for the current block ids.]",
				false,
				null);
		}

		var targetId = block.BlockId;
		var body = CollectContent(input, items, block, full);
		var header = $"[Block {targetId} content — {body.Count} item(s){(full ? ", full" : string.Empty)}]";
		if (!string.IsNullOrWhiteSpace(toFile))
		{
			var path = ResolvePath(toFile, cwd);
			try
			{
				var directory = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(directory))
				{
					Directory.CreateDirectory(directory);
				}

				File.WriteAllText(path, body.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
				return new DecompressOutcome(
					$"{header}\nContent ({body.Text.Length} chars) written to: {path}\nUse the read tool to access it.",
					true,
					null);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				return new DecompressOutcome($"[decompress FAILED: could not write {path}: {exception.Message}]", false, null);
			}
		}

		if (!inline)
		{
			return new DecompressOutcome($"{header}\n{body.Text}", true, null);
		}

		var state = Clone(input);
		var target = state.BlockById(targetId);
		if (target is null)
		{
			return new DecompressOutcome($"[decompress FAILED: block {targetId} disappeared while restoring.]", false, null);
		}

		// 被上级块消费的下级块直接解压时，先把覆盖它的祖先停用，否则内容仍被祖先遮住。
		// 祖先的其它下级块要重新激活：它们没有被解压，摘要应当继续留在视图里。
		var pathChild = target;
		var ancestor = state.Blocks.FirstOrDefault(block =>
			block.Active && block.DirectBlockIds.Contains(pathChild.BlockId, StringComparer.OrdinalIgnoreCase));
		while (ancestor is not null)
		{
			ancestor.Active = false;
			ancestor.Expanded = true;
			ancestor.Retired = false;
			foreach (var siblingId in ancestor.DirectBlockIds)
			{
				if (string.Equals(siblingId, pathChild.BlockId, StringComparison.OrdinalIgnoreCase))
				{
					continue;
				}

				if (state.BlockById(siblingId) is { } sibling)
				{
					sibling.Active = true;
					sibling.Expanded = false;
					sibling.Retired = false;
				}
			}

			pathChild = ancestor;
			ancestor = state.Blocks.FirstOrDefault(block =>
				block.Active && block.DirectBlockIds.Contains(pathChild.BlockId, StringComparer.OrdinalIgnoreCase));
		}

		target.Active = false;
		target.Expanded = true;
		target.Retired = false;
		if (!full && target.Tier > FoldTier.Tier1)
		{
			foreach (var childId in target.DirectBlockIds)
			{
				if (state.BlockById(childId) is { } child)
				{
					child.Active = true;
					child.Expanded = false;
					child.Retired = false;
				}
			}
		}

		var receipt = new StringBuilder();
		receipt.Append(header).Append('\n');
		receipt.Append(full
			? "Original messages restored to the view."
			: target.Tier > FoldTier.Tier1
				? $"Tier-{(int)target.Tier - 1} summaries of {string.Join(", ", target.DirectBlockIds)} restored to the view."
				: "Original messages restored to the view.");
		if (body.Text.Length > 0)
		{
			receipt.Append("\n\n").Append(FoldReport.PreviewMultiline(body.Text, 2000));
		}

		return new DecompressOutcome(receipt.ToString(), true, state);
	}

	private static (string Text, int Count) CollectContent(
		FoldState state,
		IReadOnlyList<FoldItem> items,
		FoldBlock block,
		bool full)
	{
		var builder = new StringBuilder();
		var count = 0;
		if (!full && block.Tier > FoldTier.Tier1 && block.DirectBlockIds.Count > 0)
		{
			foreach (var childId in block.DirectBlockIds)
			{
				if (state.BlockById(childId) is not { } child)
				{
					continue;
				}

				count++;
				builder.Append("\n\n[").Append(child.BlockId).Append(" (T").Append((int)child.Tier).Append(") ")
					.Append(child.Topic ?? "summary").Append("]\n").Append(child.Summary);
			}

			return (builder.ToString().TrimStart(), count);
		}

		var covered = new HashSet<string>(block.EffectiveMessageIds, StringComparer.Ordinal);
		foreach (var item in items)
		{
			if (!covered.Contains(item.Id))
			{
				continue;
			}

			var text = item.Message is null ? item.Text : FoldText.FullText(item.Message);
			if (string.IsNullOrWhiteSpace(text))
			{
				continue;
			}

			count++;
			builder.Append("\n\n[")
				.Append(item.Ref ?? item.Id)
				.Append(' ')
				.Append(item.ToolName is { Length: > 0 } tool ? "tool:" + tool : item.Kind == FoldKind.ToolResult ? "tool" : "text")
				.Append("]\n")
				.Append(text);
		}

		return (builder.ToString().TrimStart(), count);
	}

	/// <summary>在摘要块与被折叠原文里做关键词检索。</summary>
	public static string Search(
		FoldState state,
		IReadOnlyList<FoldItem> items,
		string query,
		int limit)
	{
		var terms = query.Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
		if (terms.Length == 0)
		{
			return "[search_context FAILED: query is empty]";
		}

		// 英文词干扩展：compressing 也要能找到 compression；只扩展查询侧，不碰原文。
		var scoringTerms = ExpandTerms(terms);
		var blockHits = new List<SearchHit<FoldBlock>>();
		foreach (var block in state.Blocks)
		{
			var text = (block.Topic ?? string.Empty) + "\n" + block.Summary;
			var features = Measure(text, scoringTerms);
			if (features.Lexical > 0)
			{
				blockHits.Add(new SearchHit<FoldBlock> { Value = block, Features = features });
			}
		}

		// 被折叠消息的归属块：模型拿到命中行后可以直接 decompress 对应的块，不用再猜。
		var owner = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var block in state.Blocks)
		{
			if (!block.Active)
			{
				continue;
			}

			foreach (var messageId in block.EffectiveMessageIds)
			{
				owner.TryAdd(messageId, block.BlockId);
			}
		}

		var messageHits = new List<SearchHit<FoldItem>>();
		var covered = state.CoveredMessageIds();
		foreach (var item in items)
		{
			if (!covered.Contains(item.Id))
			{
				continue;
			}

			var text = item.Message is null ? item.Text : FoldText.FullText(item.Message);
			var features = Measure(text, scoringTerms);
			if (features.Lexical > 0)
			{
				// 不把命中的大正文留在结果列表里：全篇命中时这会把整段会话的字符串
				// 一起钉到函数返回；输出阶段只对排在前面的 limit 条重新取一次。
				messageHits.Add(new SearchHit<FoldItem> { Value = item, Features = features });
			}
		}

		ApplyRanking(blockHits, messageHits, scoringTerms);
		blockHits.Sort(static (left, right) => right.Score.CompareTo(left.Score));
		messageHits.Sort(static (left, right) => right.Score.CompareTo(left.Score));

		if (blockHits.Count == 0 && messageHits.Count == 0)
		{
			return $"[No matches for \"{query}\" in compressed blocks or folded-away messages.]";
		}

		var builder = new StringBuilder();
		builder.Append("[Search results for \"").Append(query).Append("\" — ")
			.Append(blockHits.Count).Append(" block(s), ").Append(messageHits.Count).Append(" folded message(s)]");
		var shown = 0;
		foreach (var hit in blockHits)
		{
			if (shown++ >= limit)
			{
				break;
			}

			var block = hit.Value;
			builder.Append("\n\n").Append(block.BlockId).Append(" (T").Append((int)block.Tier)
				.Append(", ").Append(block.Retired ? "retired" : block.Active ? "active" : "consumed").Append(")  ")
				.Append(block.StartRef).Append('–').Append(block.EndRef)
				.Append("  score ").Append(hit.Score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
			if (block.Topic is { Length: > 0 } topic)
			{
				builder.Append("  \"").Append(topic).Append('"');
			}

			builder.Append("\n  ").Append(PreviewAround(block.Summary, scoringTerms, 600));
			builder.Append("\n  Use decompress({ blockId: \"").Append(block.BlockId).Append("\" }) for the full content.");
		}

		foreach (var hit in messageHits)
		{
			if (shown++ >= limit)
			{
				break;
			}

			var item = hit.Value;
			var text = item.Message is null ? item.Text : FoldText.FullText(item.Message);
			builder.Append("\n\n").Append(item.Ref ?? item.Id).Append("  ")
				.Append(item.ToolName is { Length: > 0 } tool ? "tool:" + tool : "text")
				.Append(owner.TryGetValue(item.Id, out var blockId) ? "  block " + blockId : string.Empty)
				.Append("  score ").Append(hit.Score.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture))
				.Append("\n  ").Append(PreviewAround(text, scoringTerms, 600));
		}

		return builder.ToString();
	}

	private sealed class SearchHit<T>
	{
		public required T Value { get; init; }

		public required SearchFeatures Features { get; init; }

		public double Bm25 { get; set; }

		public double Score { get; set; }
	}

	private sealed class SearchFeatures
	{
		public required double[] Occurrences { get; init; }

		public required double[] WholeWords { get; init; }

		public int Length { get; init; }

		public double Lexical { get; init; }
	}

	private static SearchFeatures Measure(string text, IReadOnlyList<string> terms)
	{
		var occurrences = new double[terms.Count];
		var wholeWords = new double[terms.Count];
		double hits = 0;
		for (var index = 0; index < terms.Count; index++)
		{
			var term = terms[index];
			var (count, whole) = CountTerm(text, term);
			occurrences[index] = count;
			wholeWords[index] = whole;
			// 拉丁词整词优先，但保留子串命中；CJK 没有词边界，按出现次数计。
			hits += HasAsciiWord(term)
				? whole + ((count - whole) * 0.35)
				: count;
		}

		var length = Math.Max(1, text.Length / 4);
		return new SearchFeatures
		{
			Occurrences = occurrences,
			WholeWords = wholeWords,
			Length = length,
			Lexical = hits == 0 ? 0 : hits / Math.Sqrt(1 + (text.Length / 400.0)),
		};
	}

	private static (int Occurrences, int WholeWords) CountTerm(string text, string term)
	{
		var occurrences = 0;
		var wholeWords = 0;
		var index = 0;
		while ((index = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase)) >= 0)
		{
			occurrences++;
			if (HasWordBoundaries(text, index, term.Length))
			{
				wholeWords++;
			}

			index += Math.Max(1, term.Length);
		}

		return (occurrences, wholeWords);
	}

	/// <summary>BM25 的 tf/idf/长度归一，再混一点子串分保留旧行为。</summary>
	private static void ApplyRanking(
		IReadOnlyList<SearchHit<FoldBlock>> blockHits,
		IReadOnlyList<SearchHit<FoldItem>> messageHits,
		IReadOnlyList<string> terms)
	{
		var total = blockHits.Count + messageHits.Count;
		if (total == 0)
		{
			return;
		}

		var documentFrequency = new int[terms.Count];
		long totalLength = 0;
		foreach (var hit in blockHits)
		{
			Accumulate(hit.Features);
		}

		foreach (var hit in messageHits)
		{
			Accumulate(hit.Features);
		}

		var averageLength = Math.Max(1.0, totalLength / (double)total);
		var idf = new double[terms.Count];
		for (var index = 0; index < terms.Count; index++)
		{
			var df = documentFrequency[index];
			idf[index] = Math.Log(1 + ((total - df + 0.5) / (df + 0.5)));
		}

		double maxBm25 = 0;
		double maxLexical = 0;
		foreach (var hit in blockHits)
		{
			hit.Bm25 = Bm25(hit.Features, terms, idf, averageLength);
			maxBm25 = Math.Max(maxBm25, hit.Bm25);
			maxLexical = Math.Max(maxLexical, hit.Features.Lexical);
		}

		foreach (var hit in messageHits)
		{
			hit.Bm25 = Bm25(hit.Features, terms, idf, averageLength);
			maxBm25 = Math.Max(maxBm25, hit.Bm25);
			maxLexical = Math.Max(maxLexical, hit.Features.Lexical);
		}

		if (maxLexical <= 0)
		{
			return;
		}

		foreach (var hit in blockHits)
		{
			hit.Score = Combine(hit, maxBm25, maxLexical);
		}

		foreach (var hit in messageHits)
		{
			hit.Score = Combine(hit, maxBm25, maxLexical) * RoleWeight(hit.Value.Message);
		}

		void Accumulate(SearchFeatures features)
		{
			totalLength += features.Length;
			for (var index = 0; index < terms.Count; index++)
			{
				if (features.Occurrences[index] > 0)
				{
					documentFrequency[index]++;
				}
			}
		}

		static double Combine<T>(SearchHit<T> hit, double maxBm25, double maxLexical) =>
			0.7 * (maxBm25 > 0 ? hit.Bm25 / maxBm25 : 0) +
			0.3 * (hit.Features.Lexical / maxLexical);

		static double Bm25(SearchFeatures features, IReadOnlyList<string> terms, IReadOnlyList<double> idf, double averageLength)
		{
			const double k1 = 1.2;
			const double b = 0.75;
			double score = 0;
			for (var index = 0; index < terms.Count; index++)
			{
				var frequency = features.Occurrences[index];
				if (frequency <= 0)
				{
					continue;
				}

				score += idf[index] * (frequency * (k1 + 1)) /
					(frequency + (k1 * (1 - b + (b * features.Length / averageLength))));
			}

			return score;
		}
	}

	private static string[] ExpandTerms(string[] terms)
	{
		var expanded = new List<string>(terms.Length * 2);
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var term in terms)
		{
			if (seen.Add(term))
			{
				expanded.Add(term);
			}

			var stem = Stem(term);
			if (stem.Length >= 2 && !string.Equals(stem, term, StringComparison.OrdinalIgnoreCase) && seen.Add(stem))
			{
				expanded.Add(stem);
			}
		}

		return [.. expanded];
	}

	/// <summary>轻量英文词干：只去常见后缀，够搜索用；不碰 CJK。</summary>
	private static string Stem(string word)
	{
		if (word.Length <= 3)
		{
			return word;
		}

		var stem = word;
		if (stem.EndsWith("ies", StringComparison.Ordinal))
		{
			stem = stem[..^3] + "y";
		}
		else if (stem.EndsWith("ses", StringComparison.Ordinal) ||
			stem.EndsWith("xes", StringComparison.Ordinal) ||
			stem.EndsWith("zes", StringComparison.Ordinal) ||
			stem.EndsWith("ches", StringComparison.Ordinal) ||
			stem.EndsWith("shes", StringComparison.Ordinal))
		{
			stem = stem[..^2];
		}
		else if (stem.EndsWith('s') && !stem.EndsWith("ss", StringComparison.Ordinal))
		{
			stem = stem[..^1];
		}

		if (stem.EndsWith("ing", StringComparison.Ordinal) && stem.Length > 5)
		{
			stem = stem[..^3];
		}

		if (stem.EndsWith("ed", StringComparison.Ordinal) && stem.Length > 4)
		{
			stem = stem[..^2];
		}

		if (stem.EndsWith("ation", StringComparison.Ordinal) && stem.Length > 6)
		{
			stem = stem[..^3];
		}
		else if (stem.EndsWith("tion", StringComparison.Ordinal) && stem.Length > 5)
		{
			stem = stem[..^4] + "t";
		}
		else if (stem.EndsWith("ion", StringComparison.Ordinal) && stem.Length > 4)
		{
			stem = stem[..^3];
		}

		if (stem.EndsWith("ment", StringComparison.Ordinal) && stem.Length > 6)
		{
			stem = stem[..^4];
		}

		if (stem.EndsWith("ness", StringComparison.Ordinal) && stem.Length > 6)
		{
			stem = stem[..^4];
		}

		if (stem.EndsWith("ly", StringComparison.Ordinal) && stem.Length > 4)
		{
			stem = stem[..^2];
		}

		return stem;
	}

	/// 上游默认权重：用户意图 1.5、助手 1.0、工具噪声 0.6、块 1.0。
	private static double RoleWeight(Message? message) => message switch
	{
		UserMessage => 1.5,
		AssistantMessage => 1.0,
		ToolResultMessage => 0.6,
		CustomMessage => 1.0,
		_ => 1.0,
	};

	/// 与上游 makePreview 同口径：截窗包住第一个命中词，找不到才退回前缀。
	private static string PreviewAround(string text, IReadOnlyList<string> terms, int max)
	{
		if (text.Length <= max)
		{
			return FoldReport.Preview(text, max);
		}

		var hit = -1;
		foreach (var term in terms)
		{
			var index = text.IndexOf(term, StringComparison.OrdinalIgnoreCase);
			if (index >= 0 && (hit < 0 || index < hit))
			{
				hit = index;
			}
		}

		if (hit < 0)
		{
			return FoldReport.Preview(text, max);
		}

		var half = Math.Max(0, (max / 2) - 10);
		var start = Math.Max(0, hit - half);
		var end = Math.Min(text.Length, start + max);
		start = Math.Max(0, end - max);
		var snippet = text[start..end].Replace('\n', ' ').Trim();
		return (start > 0 ? "…" : string.Empty) + snippet + (end < text.Length ? "…" : string.Empty);
	}

	private static bool HasAsciiWord(string term)
	{
		foreach (var character in term)
		{
			if (char.IsAsciiLetterOrDigit(character))
			{
				return true;
			}
		}

		return false;
	}

	private static bool HasWordBoundaries(string text, int index, int length)
	{
		var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
		var after = index + length >= text.Length || !char.IsLetterOrDigit(text[index + length]);
		return before && after;
	}

	/// <summary>是否到了应急截断线；不到线时调用方不必复制视图。</summary>
	public static bool ShouldTruncate(FoldConfig config, long tokenCount) =>
		config.ModelContextLimit > 0 && tokenCount >= config.TruncateThreshold * config.ModelContextLimit;

	/// <summary>应急截断：窗口到阈值后把最大的工具输出与正文裁成首尾两段。</summary>
	public static List<FoldItem> Truncate(
		IReadOnlyList<FoldItem> view,
		FoldConfig config,
		long tokenCount)
	{
		var limit = config.ModelContextLimit;
		if (limit <= 0 || tokenCount < config.TruncateThreshold * limit)
		{
			return view as List<FoldItem> ?? [.. view];
		}

		var protectRecent = config.PreserveRecentMessages;
		var protectedIndex = view.Count - protectRecent;
		var target = config.TruncateThreshold * limit * 0.9;
		var remaining = (double)tokenCount;
		var result = new List<FoldItem>(view.Count);
		for (var index = 0; index < view.Count; index++)
		{
			var item = view[index];
			result.Add(item);
		}

		var candidates = new List<(int Index, FoldItem Item, long Tokens)>();
		for (var index = 0; index < Math.Max(0, protectedIndex); index++)
		{
			var item = view[index];
			if (item.IsSynthetic || item.Kind is FoldKind.System or FoldKind.Reasoning)
			{
				continue;
			}

			if (item.Kind != FoldKind.ToolResult && item.Kind != FoldKind.Text)
			{
				continue;
			}

			var text = item.Text;
			if (text.Length <= 4000 || text.Contains(TruncationMarker, StringComparison.Ordinal))
			{
				continue;
			}

			candidates.Add((index, item, item.Tokens));
		}

		candidates.Sort(static (left, right) => right.Tokens.CompareTo(left.Tokens));
		foreach (var (index, item, tokens) in candidates)
		{
			if (remaining <= target)
			{
				break;
			}

			var text = item.Text;
			var marker = $"\n\n...{TruncationMarker} — original ~{tokens} tokens]...\n\n";
			var maxKeep = text.Length - marker.Length - 4;
			if (maxKeep < 64)
			{
				continue;
			}

			var keep = Math.Min(4000, maxKeep);
			var prefixEnd = keep / 2;
			var suffixStart = text.Length - (keep - prefixEnd);
			// 切点落在代理对中间会留下孤立代理项：JSON 序列化后的请求会被上游整条拒绝。
			if (prefixEnd > 0 && char.IsHighSurrogate(text[prefixEnd - 1]))
			{
				prefixEnd--;
			}

			if (suffixStart < text.Length && char.IsLowSurrogate(text[suffixStart]))
			{
				suffixStart++;
			}

			var clipped = text[..prefixEnd] + marker + text[suffixStart..];
			if (clipped.Length >= text.Length)
			{
				continue;
			}

			var replacement = ReplaceText(item, clipped);
			if (replacement is null)
			{
				continue;
			}

			result[index] = replacement;
			remaining -= tokens - replacement.Tokens;
		}

		return result;
	}

	private static FoldItem? ReplaceText(FoldItem item, string text)
	{
		if (item.Message is null)
		{
			return null;
		}

		Message? replaced = item.Message switch
		{
			ToolResultMessage result => result with { Content = ReplaceTextBlocks(result.Content, text) },
			UserMessage user => user with { Content = ReplaceTextContent(user.Content, text) },
			CustomMessage custom => custom with { Content = ReplaceTextContent(custom.Content, text) },
			AssistantMessage assistant => assistant with { Content = ReplaceTextBlocks(assistant.Content, text) },
			_ => null,
		};
		if (replaced is null)
		{
			return null;
		}

		return new FoldItem
		{
			Id = item.Id,
			Ref = item.Ref,
			Message = replaced,
			Kind = item.Kind,
			Text = text,
			ToolName = item.ToolName,
			ToolCallId = item.ToolCallId,
			ToolCallIds = item.ToolCallIds,
			Tokens = Compaction.ContextTokens.EstimateTokens(replaced),
			Index = item.Index,
			IsAuthoredUser = item.IsAuthoredUser,
			IsCompressTool = item.IsCompressTool,
			IsCheckpoint = item.IsCheckpoint,
			SummaryOfBlockId = item.SummaryOfBlockId,
		};
	}

	private static MessageContent ReplaceTextContent(MessageContent content, string text) =>
		content.IsText
			? MessageContent.FromText(text)
			: MessageContent.FromBlocks(ReplaceTextBlocks(content.Blocks ?? [], text));

	/// <summary>把全部文本块换成一段裁剪后的正文，图片与工具调用块原样保留。</summary>
	private static IReadOnlyList<ContentBlock> ReplaceTextBlocks(IReadOnlyList<ContentBlock> blocks, string text)
	{
		var replaced = new List<ContentBlock>(blocks.Count + 1);
		var done = false;
		foreach (var block in blocks)
		{
			if (block is TextContent)
			{
				if (!done)
				{
					replaced.Add(new TextContent { Text = text });
					done = true;
				}

				continue;
			}

			replaced.Add(block);
		}

		if (!done)
		{
			replaced.Insert(0, new TextContent { Text = text });
		}

		return replaced;
	}

	/// <summary>把 active 块的摘要移出请求视图；覆盖的消息继续隐藏。<paramref name="blockId"/> 重复 retire 是无操作。</summary>
	public static BlockOpOutcome Retire(FoldState input, string blockId)
	{
		if (input.BlockById(blockId) is not { } block)
		{
			return NotActive("retire", blockId, null);
		}

		if (!block.Active)
		{
			return NotActive("retire", blockId, block);
		}

		if (block.Retired)
		{
			return new BlockOpOutcome($"[block {blockId} is already retired — its summary is not in the view.]", true, null);
		}

		var state = Clone(input);
		if (state.BlockById(blockId) is not { } target)
		{
			return new BlockOpOutcome($"[retire FAILED: block {blockId} disappeared while retiring.]", false, null);
		}

		target.Retired = true;
		return new BlockOpOutcome(
			$"[block {blockId} retired — summary left the view; its {block.EffectiveMessageIds.Count} covered message(s) stay folded. Use acp_restore to put the summary back.]",
			true,
			state);
	}

	/// <summary>让 retired 摘要重新进入请求视图；覆盖的消息保持折叠。</summary>
	public static BlockOpOutcome Restore(FoldState input, string blockId)
	{
		if (input.BlockById(blockId) is not { } block)
		{
			return NotActive("restore", blockId, null);
		}

		if (!block.Active)
		{
			return NotActive("restore", blockId, block);
		}

		if (!block.Retired)
		{
			return new BlockOpOutcome($"[block {blockId} is already resident — its summary is in the view.]", true, null);
		}

		var state = Clone(input);
		if (state.BlockById(blockId) is not { } target)
		{
			return new BlockOpOutcome($"[restore FAILED: block {blockId} disappeared while restoring.]", false, null);
		}

		target.Retired = false;
		return new BlockOpOutcome(
			$"[block {blockId} restored — summary is back in the view; its covered messages stay folded.]",
			true,
			state);
	}

	/// <summary>替换 active 块的摘要，保留上一版与改写时间；摘要 token 不变。</summary>
	public static BlockOpOutcome Rewrite(FoldState input, string blockId, string summary, int maxSummaryChars)
	{
		if (string.IsNullOrWhiteSpace(summary))
		{
			return new BlockOpOutcome("[rewrite FAILED: summary is empty.]", false, null);
		}

		var rewritten = summary.Trim();
		if (rewritten.Length > maxSummaryChars)
		{
			return new BlockOpOutcome(
				$"[rewrite FAILED: summary is {rewritten.Length} chars; the limit is {maxSummaryChars}.]",
				false,
				null);
		}

		if (input.BlockById(blockId) is not { } block)
		{
			return NotActive("rewrite", blockId, null);
		}

		if (!block.Active)
		{
			return NotActive("rewrite", blockId, block);
		}

		if (string.Equals(block.Summary.Trim(), rewritten, StringComparison.Ordinal))
		{
			// 同文重写不产生新内容，按失败报回去，避免模型把「调用成功」当成已压缩。
			return new BlockOpOutcome(
				$"[rewrite FAILED: block {blockId} already has this summary; nothing changed.]",
				false,
				null);
		}

		var state = Clone(input);
		if (state.BlockById(blockId) is not { } target)
		{
			return new BlockOpOutcome($"[rewrite FAILED: block {blockId} disappeared while rewriting.]", false, null);
		}

		target.PreviousSummary = target.Summary;
		target.Summary = rewritten;
		target.RewrittenAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		return new BlockOpOutcome(
			$"[block {blockId} summary rewritten — {block.Summary.Length}→{rewritten.Length} chars; previous summary kept for one rollback.]",
			true,
			state);
	}

	private static BlockOpOutcome NotActive(string operation, string blockId, FoldBlock? block)
	{
		var reason = block is null
			? $"block {blockId} does not exist in this session"
			: $"block {blockId} is not active (distilled into a higher tier or consumed)";
		return new BlockOpOutcome(
			$"[{operation} FAILED: {reason} — only active blocks can be operated on. Run acp_status for current block ids.]",
			false,
			null);
	}

	private static string ResolvePath(string path, string? cwd)
	{
		var expanded = UserPath.ExpandTilde(path.Trim());
		return Path.IsPathRooted(expanded)
			? expanded
			: Path.GetFullPath(Path.Combine(cwd ?? Directory.GetCurrentDirectory(), expanded));
	}

	private static FoldState Clone(FoldState source)
	{
		var clone = new FoldState
		{
			NextBlockId = source.NextBlockId,
			NextRunId = source.NextRunId,
			TokensCompressed = source.TokensCompressed,
			CompressionCount = source.CompressionCount,
		};
		clone.Blocks.AddRange(source.Blocks.Select(static block => block.Clone()));
		clone.Nudge.BaselineTokens = source.Nudge.BaselineTokens;
		clone.Nudge.LastNudgeShownTokens = source.Nudge.LastNudgeShownTokens;
		clone.Nudge.LastPerMessageNudgeTokens = source.Nudge.LastPerMessageNudgeTokens;
		clone.Nudge.EstimateHoldStreak = source.Nudge.EstimateHoldStreak;
		clone.Nudge.LastT1FirePending = source.Nudge.LastT1FirePending;
		clone.Nudge.T1HarvestStall = source.Nudge.T1HarvestStall;
		foreach (var (tier, value) in source.Nudge.LastShownByTier)
		{
			clone.Nudge.LastShownByTier[tier] = value;
		}

		return clone;
	}
}

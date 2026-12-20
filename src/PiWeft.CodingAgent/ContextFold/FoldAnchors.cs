using System.Text;
using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 用户原话锚点。摘要由模型写，原话不由模型转述：一句「不要动并发上限」
/// 被改写成「性能可调」就是任务目标位移，提示词再强调也拦不住。这里由引擎
/// 按预算把区间内的用户原话逐字贴进摘要，蒸馏时从被消费块的同名段落继承。
/// </summary>
internal static class FoldAnchors
{
	public const string Marker = "VERBATIM USER QUOTES (engine-filled; preserve verbatim when distilling):";

	/// <summary>单条引文的字符上限；超出部分截断，保留原话开头。</summary>
	private const int MaxQuoteChars = 600;

	/// <summary>整段锚点的字符硬顶；token 预算之外的第二道闸。</summary>
	private const int MaxSectionChars = 6_000;

	/// <summary>低于这个 token 预算不贴锚点：段落头与一条引文本身就比省下来的空间贵。</summary>
	private const int MinAnchorBudget = 32;

	private sealed record Quote(int Index, string Ref, string Text, bool IsConstraint);

	public static string Apply(string summary, IReadOnlyList<string> quotes)
	{
		var baseText = Strip(summary).TrimEnd();
		if (quotes.Count == 0)
		{
			return baseText;
		}

		var section = new StringBuilder(Marker, MaxSectionChars);
		foreach (var quote in quotes)
		{
			// 先判再加：事后判会让最后一条把硬顶撑出几百字符。
			if (section.Length + quote.Length + 3 > MaxSectionChars)
			{
				break;
			}

			section.Append('\n').Append("- ").Append(quote);
		}

		return baseText.Length == 0 ? section.ToString() : baseText + "\n\n" + section.ToString();
	}

	/// <summary>选本区间要贴回摘要的用户原话，按时间顺序返回 <c>m00132: "…"</c> 行。</summary>
	/// <param name="rangeTokens">被替换区间的 token 数；锚点预算按它封顶，小折叠不应被引文侵占。</param>
	public static IReadOnlyList<string> Collect(
		IEnumerable<FoldItem> directItems,
		IEnumerable<FoldBlock> consumedBlocks,
		FoldConfig config,
		long rangeTokens)
	{
		if (config.PreserveAnchorMessages <= 0 || config.PreserveAnchorTokens <= 0)
		{
			return [];
		}

		// 引文预算是区间体积的一小部分：一段 300 token 的折叠不需要 4 条 900 token 的引文。
		// 蒸馏已有块时摘要体积很小，但已有引文必须按原预算继承，不能被 MinAnchorBudget 误删。
		var consumed = consumedBlocks as IReadOnlyCollection<FoldBlock> ?? consumedBlocks.ToList();
		var budget = Math.Min(config.PreserveAnchorTokens, rangeTokens / 5);
		if (consumed.Count > 0)
		{
			budget = config.PreserveAnchorTokens;
		}
		else if (budget < MinAnchorBudget)
		{
			return [];
		}

		var quotes = new Dictionary<string, Quote>(StringComparer.Ordinal);
		// 继承先入：被消费的旧块里的引文比本区间新折的内容更早，保留它们的序号。
		foreach (var block in consumedBlocks)
		{
			foreach (var (index, reference, text) in Parse(block.Summary))
			{
				quotes.TryAdd(reference, new Quote(index, reference, text, FoldAudit.HasConstraint(text)));
			}
		}

		foreach (var item in directItems)
		{
			if (!item.IsAuthoredUser || item.Message is not UserMessage || item.Ref is not { Length: > 0 } reference)
			{
				continue;
			}

			// 长粘贴只取开头：引文上限 600 字符，为此把整段正文解出来不值得。
			var source = FoldText.TextLength(item.Message) > MaxQuoteChars * 4
				? FoldText.StripTags(FoldText.Prefix(item.Message, MaxQuoteChars * 4))
				: FoldText.VisibleText(item.Message);
			var text = Normalize(source);
			if (text.Length == 0)
			{
				continue;
			}

			var index = FoldRefs.TryParse(reference, out var parsed) ? parsed : int.MaxValue;
			// 同一引用以本区间的原文为准：旧块里的引文可能已被截断过。
			quotes[reference] = new Quote(index, reference, text, FoldAudit.HasConstraint(text));
		}

		if (quotes.Count == 0)
		{
			return [];
		}

		var ordered = quotes.Values.OrderByDescending(static quote => quote.Index).ToList();
		var selected = new List<(Quote Quote, string Line)>(config.PreserveAnchorMessages);
		var used = 0L;
		// 两趟：带约束的原话先进预算，其余按新旧补位。预算吃紧时先淘汰最早的。
		foreach (var pass in (ReadOnlySpan<bool>)[true, false])
		{
			foreach (var quote in ordered)
			{
				if (quote.IsConstraint != pass || selected.Exists(picked => ReferenceEquals(picked.Quote, quote)))
				{
					continue;
				}

				// 行只拼一次：估算与最终输出共用同一份字符串。
				var line = quote.Ref + ": \"" + quote.Text + "\"";
				var cost = Compaction.ContextTokens.EstimateTextTokens(line);
				if (selected.Count >= config.PreserveAnchorMessages)
				{
					break;
				}

				if (used + cost > budget && selected.Count > 0)
				{
					continue;
				}

				selected.Add((quote, line));
				used += cost;
			}
		}

		selected.Sort(static (left, right) => left.Quote.Index.CompareTo(right.Quote.Index));
		return [.. selected.Select(static picked => picked.Line)];
	}

	/// <summary>解析摘要里的锚点段；没有该段时返回空。</summary>
	public static IReadOnlyList<(int Index, string Ref, string Text)> Parse(string summary)
	{
		var lines = summary.Split('\n');
		var start = Array.FindIndex(lines, static line => string.Equals(line.Trim(), Marker, StringComparison.Ordinal));
		if (start < 0)
		{
			return [];
		}

		var quotes = new List<(int, string, string)>();
		for (var lineIndex = start + 1; lineIndex < lines.Length; lineIndex++)
		{
			var line = lines[lineIndex];
			if (!line.StartsWith("- ", StringComparison.Ordinal))
			{
				break;
			}

			var body = line[2..].Trim();
			var colon = body.IndexOf(": \"", StringComparison.Ordinal);
			if (colon <= 0 || !body.EndsWith('"'))
			{
				continue;
			}

			var reference = body[..colon].Trim();
			var text = body[(colon + 3)..^1];
			if (reference.Length == 0 || text.Length == 0)
			{
				continue;
			}

			var refIndex = FoldRefs.TryParse(reference, out var parsed) ? parsed : int.MaxValue;
			quotes.Add((refIndex, reference, text));
		}

		return quotes;
	}

	/// <summary>去掉摘要里的锚点段；追加前先剥，避免层层叠加。</summary>
	public static string Strip(string summary)
	{
		var lines = summary.Split('\n');
		var start = Array.FindIndex(lines, static line => string.Equals(line.Trim(), Marker, StringComparison.Ordinal));
		if (start < 0)
		{
			return summary;
		}

		var end = start + 1;
		while (end < lines.Length && lines[end].StartsWith("- ", StringComparison.Ordinal))
		{
			end++;
		}

		return string.Join("\n", lines[..start].Concat(lines[end..])).TrimEnd();
	}

	/// <summary>引文压成单行并按上限截断，换行与缩进不进摘要。</summary>
	private static string Normalize(string text)
	{
		var builder = new StringBuilder(Math.Min(text.Length, MaxQuoteChars) + 1);
		var lastSpace = false;
		foreach (var character in text)
		{
			if (char.IsWhiteSpace(character))
			{
				if (!lastSpace && builder.Length > 0)
				{
					builder.Append(' ');
					lastSpace = true;
				}

				continue;
			}

			builder.Append(character);
			lastSpace = false;
			if (builder.Length >= MaxQuoteChars)
			{
				builder.Append('…');
				break;
			}
		}

		return builder.ToString().Trim();
	}
}

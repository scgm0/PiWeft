using System.Runtime.InteropServices;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>折叠检索的查询分词、BM25 + 字符 bigram fuzzy 与子串回退。</summary>
internal static class FoldSearch
{
	private const double Bm25Weight = 0.65;
	private const double FuzzyWeight = 0.3;
	private const double LexicalWeight = 0.05;
	private const int FuzzyMaxChars = 2_000_000;

	/// <summary>一个文档只针对当前查询保留的特征；不保存正文。</summary>
	public sealed class Features
	{
		public required int[] Frequencies { get; init; }

		public int Length { get; init; }

		public double Lexical { get; init; }

		public double Fuzzy { get; init; }

		public double Bm25 { get; set; }

		public double Score { get; set; }

		public bool HasSignal => Lexical > 0 || Fuzzy > 0 || Array.Exists(Frequencies, static value => value > 0);
	}

	/// <summary>查询侧词项：拉丁词 + 词干，CJK 二元组；文档只按这些词项计数。</summary>
	public static IReadOnlyList<string> QueryTokens(IReadOnlyList<string> terms)
	{
		var result = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		void Add(string token)
		{
			if (token.Length >= 2 && seen.Add(token))
			{
				result.Add(token);
			}
		}

		foreach (var term in terms)
		{
			var index = 0;
			while (index < term.Length)
			{
				if (IsCjk(term[index]))
				{
					var start = index;
					while (index < term.Length && IsCjk(term[index]))
					{
						index++;
					}

					var run = term.AsSpan(start, index - start);
					if (run.Length == 1)
					{
						Add(run.ToString());
					}
					else
					{
						for (var part = 0; part + 1 < run.Length; part++)
						{
							Add(run.Slice(part, 2).ToString());
						}
					}

					continue;
				}

				if (char.IsLetterOrDigit(term[index]))
				{
					var start = index;
					while (index < term.Length && char.IsLetterOrDigit(term[index]) && !IsCjk(term[index]))
					{
						index++;
					}

					var word = term[start..index].ToLowerInvariant();
					if (word.Length >= 2)
					{
						Add(word);
						var stem = Stem(word);
						if (!string.Equals(stem, word, StringComparison.Ordinal))
						{
							Add(stem);
						}
					}

					continue;
				}

				index++;
			}
		}

		return result;
	}

	/// <summary>fuzzy 通道的查询字符二元组；太短的拉丁词不参与，CJK 两字即可。</summary>
	public static IReadOnlyList<string> QueryBigrams(IReadOnlyList<string> terms)
	{
		var result = new List<string>();
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var term in terms)
		{
			var latin = HasAsciiWord(term);
			if ((latin && term.Length < 4) || (!latin && term.Length < 2))
			{
				continue;
			}

			for (var index = 0; index + 1 < term.Length; index++)
			{
				var pair = term.Substring(index, 2);
				if (pair.Trim().Length == pair.Length && seen.Add(pair))
				{
					result.Add(pair);
				}
			}
		}

		return result;
	}

	/// <summary>扫描一次正文，统计查询词项频率、长度、子串回退分与 bigram 重合。</summary>
	public static Features Build(
		string text,
		IReadOnlyList<string> queryTokens,
		IReadOnlyList<string> terms,
		IReadOnlyList<string> queryBigrams)
	{
		if (text.Length > CacheEntryChars)
		{
			// 大正文不建全量词表：只为当前查询计词项，避免把几十万 token 的字典
			// 常驻在缓存里，也避免一次搜索把整篇正文的 token 全部分配出来。
			return BuildQueryFeatures(text, queryTokens, terms, queryBigrams);
		}

		var index = GetIndex(text);
		var frequencies = new int[queryTokens.Count];
		for (var token = 0; token < queryTokens.Count; token++)
		{
			if (index.Frequencies.TryGetValue(queryTokens[token], out var frequency))
			{
				frequencies[token] = frequency;
			}
		}

		return new Features
		{
			Frequencies = frequencies,
			Length = index.Length,
			Lexical = LexicalScore(text, terms),
			Fuzzy = text.Length <= FuzzyMaxChars ? FuzzyScore(text, queryBigrams) : 0,
		};
	}

	private static Features BuildQueryFeatures(
		string text,
		IReadOnlyList<string> queryTokens,
		IReadOnlyList<string> terms,
		IReadOnlyList<string> queryBigrams)
	{
		var frequencies = new int[queryTokens.Count];
		var length = 0;
		void Count(ReadOnlySpan<char> token)
		{
			length++;
			for (var index = 0; index < queryTokens.Count; index++)
			{
				if (token.Equals(queryTokens[index], StringComparison.OrdinalIgnoreCase))
				{
					frequencies[index]++;
				}
			}
		}

		var position = 0;
		while (position < text.Length)
		{
			var current = text[position];
			if (IsCjk(current))
			{
				var start = position;
				while (position < text.Length && IsCjk(text[position]))
				{
					position++;
				}

				var run = text.AsSpan(start, position - start);
				if (run.Length == 1)
				{
					Count(run);
				}
				else
				{
					for (var part = 0; part < run.Length; part++)
					{
						Count(run.Slice(part, 1));
						if (part + 1 < run.Length)
						{
							Count(run.Slice(part, 2));
						}
					}
				}

				continue;
			}

			if (char.IsLetterOrDigit(current))
			{
				var start = position;
				while (position < text.Length &&
					char.IsLetterOrDigit(text[position]) &&
					!IsCjk(text[position]))
				{
					position++;
				}

				if (position - start >= 2)
				{
					Count(text.AsSpan(start, position - start));
				}

				continue;
			}

			position++;
		}

		return new Features
		{
			Frequencies = frequencies,
			Length = Math.Max(1, length),
			Lexical = LexicalScore(text, terms),
			Fuzzy = text.Length <= FuzzyMaxChars ? FuzzyScore(text, queryBigrams) : 0,
		};
	}

	private sealed class DocIndex
	{
		public required Dictionary<string, int> Frequencies { get; init; }

		public int Length { get; init; }
	}

	/// <summary>文档特征按正文内容缓存；重复 search 不再重新分词。</summary>
	private static readonly Dictionary<string, CachedDoc> Cache = new(StringComparer.Ordinal);
	private static readonly LinkedList<string> CacheOrder = new();
	private static readonly object CacheGate = new();
	private static long _cachedChars;
	private const int CacheSourceChars = 2 * 1024 * 1024;
	// 只给较小的正文建全量词表：2 MiB 缓存最多留十几份 128 KiB 文档，
	// 更大的正文建表往往还没命中就被淘汰，按查询扫一遍反而更省。
	private const int CacheEntryChars = 128 * 1024;
	private const int CacheEntries = 256;

	private static DocIndex GetIndex(string text)
	{
		lock (CacheGate)
		{
			if (Cache.TryGetValue(text, out var hit))
			{
				CacheOrder.Remove(hit.Node);
				CacheOrder.AddLast(hit.Node);
				return hit.Index;
			}
		}

		var index = BuildIndex(text);
		if (text.Length == 0 || text.Length > CacheEntryChars)
		{
			return index;
		}

		lock (CacheGate)
		{
			if (Cache.TryGetValue(text, out var existing))
			{
				CacheOrder.Remove(existing.Node);
				CacheOrder.AddLast(existing.Node);
				return existing.Index;
			}

			while (Cache.Count > 0 &&
				(_cachedChars + text.Length > CacheSourceChars || Cache.Count >= CacheEntries))
			{
				var oldest = CacheOrder.First!;
				CacheOrder.RemoveFirst();
				_cachedChars -= oldest.Value.Length;
				Cache.Remove(oldest.Value);
			}

			var node = CacheOrder.AddLast(text);
			Cache[text] = new CachedDoc(index, node);
			_cachedChars += text.Length;
			return index;
		}
	}

	private sealed class CachedDoc(DocIndex index, LinkedListNode<string> node)
	{
		public DocIndex Index { get; } = index;

		public LinkedListNode<string> Node { get; } = node;
	}

	/// <summary>清空文档特征缓存；测试与会话释放用。</summary>
	internal static void ClearCache()
	{
		lock (CacheGate)
		{
			Cache.Clear();
			CacheOrder.Clear();
			_cachedChars = 0;
		}
	}

	private static DocIndex BuildIndex(string text)
	{
		// 按正文长度估一个初始容量，减少中等正文反复扩容；上限防止异常长的
		// 单条正文提前占掉大块数组。
		var capacity = Math.Clamp(text.Length / 8, 16, 64 * 1024);
		var frequencies = new Dictionary<string, int>(capacity, StringComparer.Ordinal);
		var length = 0;
		void Count(ReadOnlySpan<char> token)
		{
			length++;
			var key = Stem(token.ToString().ToLowerInvariant());
			ref var count = ref CollectionsMarshal.GetValueRefOrAddDefault(frequencies, key, out _);
			count++;
		}

		var position = 0;
		while (position < text.Length)
		{
			var current = text[position];
			if (IsCjk(current))
			{
				var start = position;
				while (position < text.Length && IsCjk(text[position]))
				{
					position++;
				}

				var run = text.AsSpan(start, position - start);
				if (run.Length == 1)
				{
					Count(run);
				}
				else
				{
					for (var part = 0; part < run.Length; part++)
					{
						Count(run.Slice(part, 1));
						if (part + 1 < run.Length)
						{
							Count(run.Slice(part, 2));
						}
					}
				}

				continue;
			}

			if (char.IsLetterOrDigit(current))
			{
				var start = position;
				while (position < text.Length &&
					char.IsLetterOrDigit(text[position]) &&
					!IsCjk(text[position]))
				{
					position++;
				}

				if (position - start >= 2)
				{
					Count(text.AsSpan(start, position - start));
				}

				continue;
			}

			position++;
		}

		return new DocIndex
		{
			Frequencies = frequencies,
			Length = Math.Max(1, length),
		};
	}

	/// <summary>把 BM25、fuzzy、子串回退归一后合成最终分。</summary>
	public static void Rank(IReadOnlyList<Features> documents)
	{
		if (documents.Count == 0)
		{
			return;
		}

		var tokenCount = documents[0].Frequencies.Length;
		var documentFrequency = new int[tokenCount];
		long totalLength = 0;
		var maxLexical = 0.0;
		var maxFuzzy = 0.0;
		foreach (var document in documents)
		{
			totalLength += document.Length;
			maxLexical = Math.Max(maxLexical, document.Lexical);
			maxFuzzy = Math.Max(maxFuzzy, document.Fuzzy);
			for (var index = 0; index < tokenCount; index++)
			{
				if (document.Frequencies[index] > 0)
				{
					documentFrequency[index]++;
				}
			}
		}

		var count = documents.Count;
		var averageLength = Math.Max(1.0, totalLength / (double)count);
		var idf = new double[tokenCount];
		for (var index = 0; index < tokenCount; index++)
		{
			var df = documentFrequency[index];
			idf[index] = Math.Log(1 + ((count - df + 0.5) / (df + 0.5)));
		}

		var maxBm25 = 0.0;
		foreach (var document in documents)
		{
			document.Bm25 = Score(document, idf, averageLength);
			maxBm25 = Math.Max(maxBm25, document.Bm25);
		}

		foreach (var document in documents)
		{
			document.Score =
				(Bm25Weight * (maxBm25 > 0 ? document.Bm25 / maxBm25 : 0)) +
				(FuzzyWeight * (maxFuzzy > 0 ? document.Fuzzy / maxFuzzy : 0)) +
				(LexicalWeight * (maxLexical > 0 ? document.Lexical / maxLexical : 0));
		}
	}

	private static double Score(Features document, IReadOnlyList<double> idf, double averageLength)
	{
		const double k1 = 1.2;
		const double b = 0.75;
		double score = 0;
		for (var index = 0; index < document.Frequencies.Length; index++)
		{
			var frequency = document.Frequencies[index];
			if (frequency <= 0)
			{
				continue;
			}

			score += idf[index] * (frequency * (k1 + 1)) /
				(frequency + (k1 * (1 - b + (b * document.Length / averageLength))));
		}

		return score;
	}

	private static double FuzzyScore(string text, IReadOnlyList<string> bigrams)
	{
		if (bigrams.Count == 0)
		{
			return 0;
		}

		var hits = 0;
		foreach (var bigram in bigrams)
		{
			if (text.Contains(bigram, StringComparison.OrdinalIgnoreCase))
			{
				hits++;
			}
		}

		return hits / (double)bigrams.Count;
	}

	private static double LexicalScore(string text, IReadOnlyList<string> terms)
	{
		double hits = 0;
		foreach (var term in terms)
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

			hits += HasAsciiWord(term)
				? wholeWords + ((occurrences - wholeWords) * 0.35)
				: occurrences;
		}

		return hits == 0 ? 0 : hits / Math.Sqrt(1 + (text.Length / 400.0));
	}

	private static bool HasWordBoundaries(string text, int index, int length)
	{
		var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
		var after = index + length >= text.Length || !char.IsLetterOrDigit(text[index + length]);
		return before && after;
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

	private static bool IsCjk(char character) =>
		character is (>= '\u3400' and <= '\u4DBF') or
			(>= '\u4E00' and <= '\u9FFF') or
			(>= '\uF900' and <= '\uFAFF') or
			(>= '\u3040' and <= '\u30FF') or
			(>= '\uAC00' and <= '\uD7AF');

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
}

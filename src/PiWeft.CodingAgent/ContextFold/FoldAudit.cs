using System.Text.RegularExpressions;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 窄语法约束审计。刻意只认机器能判定的形状：<c>key=true|false</c> 开关的
/// 极性翻转，以及摘要里指向不存在消息的引用。散文正则误杀多于收益，
/// 上游 billion-context 的 audit 层与 weave 的 A1 都收敛到了这一档。
/// </summary>
internal static partial class FoldAudit
{
	private sealed record Switch(string Key, bool Value);

	public static IReadOnlyList<string> Conflicts(
		IEnumerable<FoldItem> directItems,
		string summary)
	{
		var source = new Dictionary<string, HashSet<bool>>(StringComparer.OrdinalIgnoreCase);
		foreach (var item in directItems)
		{
			if (!item.IsAuthoredUser)
			{
				continue;
			}

			foreach (var entry in ExtractSwitches(item.Message is null ? item.Text : FoldText.FullText(item.Message)))
			{
				if (!source.TryGetValue(entry.Key, out var values))
				{
					values = [];
					source[entry.Key] = values;
				}

				values.Add(entry.Value);
			}
		}

		if (source.Count == 0)
		{
			return [];
		}

		var conflicts = new List<string>();
		foreach (var entry in ExtractSwitches(summary))
		{
			if (!source.TryGetValue(entry.Key, out var values))
			{
				continue;
			}

			// 原文两种取值都出现过（改前改后都写在区间里）时不算翻转。
			if (values.Count == 1 && !values.Contains(entry.Value))
			{
				var original = values.Contains(true) ? "true" : "false";
				conflicts.Add(
					$"constraint polarity flipped: `{entry.Key}` is `{original}` in the user's messages but the summary says `{entry.Value.ToString().ToLowerInvariant()}` — keep the user's value or drop the claim.");
			}
		}

		return conflicts;
	}

	/// <summary>摘要里引用了不存在于当前视图的消息号：多半是重写摘要时编的。</summary>
	public static IReadOnlyList<string> UnknownRefs(string summary, IReadOnlyList<FoldItem> items)
	{
		var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var item in items)
		{
			if (item.Ref is { Length: > 0 } reference)
			{
				known.Add(reference);
			}
		}

		var unknown = new List<string>();
		foreach (Match match in MessageRef().Matches(summary))
		{
			var reference = "m" + match.Groups[1].Value.TrimStart('0');
			if (reference == "m")
			{
				continue;
			}

			// 视图里的编号是补零形态；用解析后的序号比较，避免 m12 与 m00012 误判。
			var parsed = FoldRefs.TryParse(reference, out var index);
			var found = parsed && items.Any(item => item.Ref is { } itemRef && FoldRefs.TryParse(itemRef, out var itemIndex) && itemIndex == index);
			if (!found && !unknown.Contains(reference, StringComparer.OrdinalIgnoreCase))
			{
				unknown.Add(reference);
			}
		}

		return unknown;
	}

	/// <summary>一句话是否带硬约束语法（开关、禁止词、上限/必须），供锚点挑选优先级。</summary>
	public static bool HasConstraint(string text)
	{
		if (text.Length == 0)
		{
			return false;
		}

		return ConstraintMarker().IsMatch(text) || ExtractSwitches(text).Count > 0 || NegatedFlag().IsMatch(text);
	}

	private static List<Switch> ExtractSwitches(string text)
	{
		var switches = new List<Switch>();
		if (text.Length == 0 || !text.Contains("true", StringComparison.OrdinalIgnoreCase) &&
			!text.Contains("false", StringComparison.OrdinalIgnoreCase))
		{
			return switches;
		}

		foreach (Match match in BooleanSwitch().Matches(text))
		{
			var key = match.Groups["key"].Value;
			// 前缀写过「原先/旧值/不是」的句子记的是历史值，不参与比对。
			var before = text[Math.Max(0, match.Index - 24)..match.Index];
			if (HistoricalValue().IsMatch(before))
			{
				continue;
			}

			var value = string.Equals(match.Groups["value"].Value, "true", StringComparison.OrdinalIgnoreCase);
			switches.Add(new Switch(key, value));
		}

		return switches;
	}

	[GeneratedRegex(@"(?<![A-Za-z0-9_.-])(?:--)?(?<key>[A-Za-z_][A-Za-z0-9_.-]{1,63})\s*(?:=|:|：)\s*(?<value>true|false)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex BooleanSwitch();

	[GeneratedRegex(@"(?:previously|formerly|originally|was|were|原为|曾为|旧值|不是|并非|而非)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex HistoricalValue();

	[GeneratedRegex(@"(?:不要|禁止|严禁|不得|切勿|不许|必须|需要|保持|保留|上限|下限|至少|最多|不超过|never|must not|must|do not|don't|keep|preserve|require|at most|at least)\s*[^。！？.!?\n]{0,40}?(?<![A-Za-z0-9_-])--[A-Za-z]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex NegatedFlag();

	[GeneratedRegex(@"不要|禁止|严禁|不得|切勿|不许|必须|务必|上限|下限|不能改成|保持不变|never\b|must not|must\b|do not|don't\b|keep\b|preserve\b|required\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex ConstraintMarker();

	[GeneratedRegex(@"(?<![A-Za-z0-9])m(\d{1,7})(?![0-9])", RegexOptions.CultureInvariant)]
	private static partial Regex MessageRef();
}

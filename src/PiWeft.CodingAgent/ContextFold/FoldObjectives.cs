namespace PiWeft.CodingAgent.ContextFold;

/// <summary>开放目标锚点：蒸馏时引擎机械继承 <c>Open objectives:</c> 行，模型漏写也不会丢。</summary>
internal static class FoldObjectives
{
	public const string Prefix = "Open objectives:";

	/// <summary>合并摘要自带的与下级块继承来的开放目标行；返回追加了漏写目标后的摘要。</summary>
	public static string Apply(string summary, IReadOnlyList<string> inherited, out int carried)
	{
		carried = 0;
		var merged = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var line in Parse(summary))
		{
			if (seen.Add(Normalize(line)))
			{
				merged.Add(line);
			}
		}

		foreach (var line in inherited)
		{
			var trimmed = line.Trim();
			if (!StartsWithPrefix(trimmed))
			{
				continue;
			}

			if (seen.Add(Normalize(trimmed)))
			{
				merged.Add(trimmed);
				carried++;
			}
		}

		var body = Strip(summary).TrimEnd();
		if (merged.Count == 0)
		{
			return body;
		}

		var block = string.Join("\n", merged);
		return body.Length == 0 ? block : body + "\n\n" + block;
	}

	/// <summary>从下级块摘要里收集开放目标行；顺序按块顺序保留。</summary>
	public static IReadOnlyList<string> Collect(IEnumerable<FoldBlock> blocks)
	{
		var result = new List<string>();
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var block in blocks)
		{
			foreach (var line in Parse(block.Summary))
			{
				if (seen.Add(Normalize(line)))
				{
					result.Add(line);
				}
			}
		}

		return result;
	}

	/// <summary>解析摘要里的开放目标行。</summary>
	public static IReadOnlyList<string> Parse(string summary)
	{
		var result = new List<string>();
		foreach (var raw in summary.Split('\n'))
		{
			var line = raw.Trim();
			if (StartsWithPrefix(line))
			{
				result.Add(line);
			}
		}

		return result;
	}

	/// <summary>去掉摘要里的开放目标行，追加前先剥，避免层层叠加。</summary>
	public static string Strip(string summary)
	{
		var lines = summary.Split('\n');
		var kept = new List<string>(lines.Length);
		foreach (var line in lines)
		{
			if (!StartsWithPrefix(line.Trim()))
			{
				kept.Add(line);
			}
		}

		return string.Join("\n", kept).TrimEnd();
	}

	private static bool StartsWithPrefix(string line) =>
		line.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

	private static string Normalize(string line) =>
		line.Trim().Replace('\r', ' ').Trim();
}

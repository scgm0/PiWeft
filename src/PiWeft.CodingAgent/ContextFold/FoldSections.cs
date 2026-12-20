namespace PiWeft.CodingAgent.ContextFold;

/// <summary>摘要里引擎维护的段格式：按段头找连续的 <c>- </c> 条目，剥离时只动这一段。</summary>
internal static class FoldSections
{
	/// <summary>返回段头之后连续的 <c>- </c> 行正文；遇到非条目行即停止。</summary>
	public static IReadOnlyList<string> BulletBodies(string summary, string marker)
	{
		var lines = summary.Split('\n');
		var start = FindMarker(lines, marker);
		if (start < 0)
		{
			return [];
		}

		var bodies = new List<string>();
		for (var index = start + 1; index < lines.Length; index++)
		{
			var line = lines[index];
			if (!line.StartsWith("- ", StringComparison.Ordinal))
			{
				break;
			}

			var body = line[2..].Trim();
			if (body.Length > 0)
			{
				bodies.Add(body);
			}
		}

		return bodies;
	}

	/// <summary>去掉段头及紧随的 <c>- </c> 行；没有该段时原样返回。</summary>
	public static string Strip(string summary, string marker)
	{
		var lines = summary.Split('\n');
		var start = FindMarker(lines, marker);
		if (start < 0)
		{
			return summary;
		}

		var end = start + 1;
		while (end < lines.Length && lines[end].StartsWith("- ", StringComparison.Ordinal))
		{
			end++;
		}

		var kept = new List<string>(lines.Length - (end - start));
		for (var index = 0; index < start; index++)
		{
			kept.Add(lines[index]);
		}

		for (var index = end; index < lines.Length; index++)
		{
			kept.Add(lines[index]);
		}

		return string.Join("\n", kept).TrimEnd();
	}

	private static int FindMarker(string[] lines, string marker)
	{
		for (var index = 0; index < lines.Length; index++)
		{
			if (string.Equals(lines[index].Trim(), marker, StringComparison.Ordinal))
			{
				return index;
			}
		}

		return -1;
	}
}

using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>文件清单锚点：从工具调用机械收集读/改文件，折叠与蒸馏后仍然可查。</summary>
internal static class FoldFiles
{
	public const string Marker = "FILES (engine-filled from tool calls; preserve when distilling):";

	/// <summary>解析下级块或摘要里的文件清单行，返回 <c>- read: path</c> / <c>- modified: path</c> 原行。</summary>
	public static IReadOnlyList<string> Parse(string summary)
	{
		var lines = summary.Split('\n');
		var start = Array.FindIndex(lines, static line => string.Equals(line.Trim(), Marker, StringComparison.Ordinal));
		if (start < 0)
		{
			return [];
		}

		var result = new List<string>();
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
				result.Add(line.Trim());
			}
		}

		return result;
	}

	/// <summary>收集直接条目与下级块的文件操作，返回规范化的清单行（改过的文件不再列在 read 里）。</summary>
	public static IReadOnlyList<string> Collect(IEnumerable<FoldItem> directItems, IEnumerable<FoldBlock> consumedBlocks)
	{
		var messages = new List<Message>();
		foreach (var item in directItems)
		{
			if (item.Message is { } message)
			{
				messages.Add(message);
			}
		}

		var operations = ConversationSerializer.CollectFileOperations(messages);
		foreach (var block in consumedBlocks)
		{
			foreach (var line in Parse(block.Summary))
			{
				if (line.StartsWith("- read: ", StringComparison.Ordinal))
				{
					operations.ReadFiles.Add(line["- read: ".Length..].Trim());
				}
				else if (line.StartsWith("- modified: ", StringComparison.Ordinal))
				{
					operations.ModifiedFiles.Add(line["- modified: ".Length..].Trim());
				}
			}
		}

		var (readFiles, modifiedFiles) = ConversationSerializer.ComputeFileLists(operations);
		var result = new List<string>(readFiles.Count + modifiedFiles.Count);
		result.AddRange(readFiles.Select(static path => "- read: " + path));
		result.AddRange(modifiedFiles.Select(static path => "- modified: " + path));
		return result;
	}

	/// <summary>把文件清单段追加到摘要；没有文件操作时只去掉旧段。</summary>
	public static string Apply(string summary, IReadOnlyList<string> entries)
	{
		var body = Strip(summary).TrimEnd();
		if (entries.Count == 0)
		{
			return body;
		}

		var section = Marker + "\n" + string.Join("\n", entries);
		return body.Length == 0 ? section : body + "\n\n" + section;
	}

	/// <summary>去掉摘要里的文件清单段。</summary>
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
}

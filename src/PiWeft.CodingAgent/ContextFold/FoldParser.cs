using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// <c>compress</c> 参数的宽容解析。广告形态是一种纯字符串：每个块一行
/// <c>m00150–m00220 topic</c> 头 + 摘要正文；同时接受历史形态（对象、数组、
/// 单区间对象、JSON 字符串化的数组），别让一次形状漂移把整轮工作卡死。
/// </summary>
public static partial class FoldParser
{
	/// <summary>解析 <c>content</c>：行形态、JSON 数组/对象、字符串化数组都接受。</summary>
	public static List<FoldRangeSpec> Parse(string? content, string? callId = null)
	{
		var ranges = new List<FoldRangeSpec>();
		if (string.IsNullOrWhiteSpace(content))
		{
			return ranges;
		}

		var text = StripFence(content.Trim());
		if (TryParseJson(text, out var node))
		{
			ParseNode(node, callId, ranges);
			if (ranges.Count > 0)
			{
				return ranges;
			}
		}

		ParseLines(StripJsonWrapperResidue(text), callId, ranges);
		return ranges;
	}

	/// <summary>从工具参数对象取 content，兼容扁平单区间写法。</summary>
	public static List<FoldRangeSpec> ParseArguments(JsonObject arguments, string? callId = null)
	{
		if (arguments["content"] is JsonNode content)
		{
			List<FoldRangeSpec> ranges;
			if (content.GetValueKind() == JsonValueKind.String)
			{
				ranges = Parse(content.GetValue<string>(), callId);
			}
			else
			{
				ranges = new List<FoldRangeSpec>();
				ParseNode(content, callId, ranges);
			}

			if (ranges.Count > 0)
			{
				return ranges;
			}

			// 单区间漂移：content 里只有摘要正文，引用放在顶层。
			if (content.GetValueKind() == JsonValueKind.String &&
				ParseObject(arguments, callId, summaryOverride: content.GetValue<string>()) is { } flat)
			{
				return [flat];
			}

			return ranges;
		}

		var single = ParseObject(arguments, callId);
		return single is null ? [] : [single];
	}

	private static void ParseNode(JsonNode? node, string? callId, List<FoldRangeSpec> ranges)
	{
		switch (node)
		{
			case null:
				return;
			case JsonValue value when value.GetValueKind() == JsonValueKind.String:
				ranges.AddRange(Parse(value.GetValue<string>(), callId));
				return;
			case JsonArray array:
				foreach (var item in array)
				{
					if (item is JsonObject entry)
					{
						if (ParseObject(entry, callId) is { } range)
						{
							ranges.Add(range);
						}
					}
					else if (item is JsonValue element && element.GetValueKind() == JsonValueKind.String)
					{
						ParseLines(element.GetValue<string>(), callId, ranges);
					}
				}

				return;
			case JsonObject obj:
				if (obj["content"] is { } nested)
				{
					ParseNode(nested, callId, ranges);
					return;
				}

				if (ParseObject(obj, callId) is { } single)
				{
					ranges.Add(single);
				}

				return;
		}
	}

	private static FoldRangeSpec? ParseObject(JsonObject obj, string? callId, string? summaryOverride = null)
	{
		var start = Str(obj, "startId") ?? Str(obj, "startRef") ?? Str(obj, "messageId");
		var end = Str(obj, "endId") ?? Str(obj, "endRef") ?? Str(obj, "messageId");
		var summary = Str(obj, "summary") ?? summaryOverride;
		if (start is null || end is null || summary is null)
		{
			return null;
		}

		return new FoldRangeSpec(
			NormalizeRef(start),
			NormalizeRef(end),
			summary,
			Str(obj, "topic") is { Length: > 0 } topic ? topic : DeriveTopic(summary),
			callId);
	}

	private static void ParseLines(string text, string? callId, List<FoldRangeSpec> ranges)
	{
		var chunks = SplitLineEntries(text);
		foreach (var chunk in chunks)
		{
			var newline = chunk.IndexOf('\n');
			var header = (newline < 0 ? chunk : chunk[..newline]).Trim();
			var summary = (newline < 0 ? string.Empty : chunk[(newline + 1)..]).Trim();
			var pair = RefPairInLine().Match(header);
			string start;
			string end;
			var afterRefs = 0;
			if (pair.Success)
			{
				start = NormalizeRef(pair.Groups[1].Value);
				end = NormalizeRef(pair.Groups[2].Value);
				afterRefs = pair.Index + pair.Length;
			}
			else
			{
				var single = SingleRefInLine().Match(header);
				if (!single.Success)
				{
					continue;
				}

				start = NormalizeRef(single.Groups[1].Value);
				end = start;
				afterRefs = single.Index + single.Length;
			}

			if (summary.Length == 0)
			{
				continue;
			}

			var topic = header[afterRefs..].Trim();
			ranges.Add(new FoldRangeSpec(
				start,
				end,
				summary,
				topic.Length > 0 ? topic : DeriveTopic(summary),
				callId));
		}
	}

	/// <summary>只在“行首是引用头”的位置切块：摘要正文里的破折号不会被误判。</summary>
	private static List<string> SplitLineEntries(string content)
	{
		var starts = new List<int>();
		var offset = 0;
		foreach (var line in content.Split('\n'))
		{
			if (StartsLineEntry(line))
			{
				starts.Add(offset);
			}

			offset += line.Length + 1;
		}

		var chunks = new List<string>();
		for (var index = 0; index < starts.Count; index++)
		{
			var begin = starts[index];
			var end = index + 1 < starts.Count ? starts[index + 1] : content.Length;
			var chunk = content[begin..end].Trim().Trim('"', '\'', ',', '[', ']');
			if (chunk.Length > 0)
			{
				chunks.Add(chunk);
			}
		}

		return chunks;
	}

	/// <summary>只有“引用对”头的行开始新块：摘要正文里单提一个 mNNNNN 不会被误切。</summary>
	private static bool StartsLineEntry(string line)
	{
		var text = line.TrimStart().TrimStart('"', '\'', ',');
		return RefPairInLine().IsMatch(text);
	}

	/// <summary>没有显式主题时取摘要的标题或首行，截到 60 字。</summary>
	public static string? DeriveTopic(string summary)
	{
		var heading = Heading().Match(summary);
		var text = heading.Success
			? heading.Groups[1].Value
			: summary.Split('\n').FirstOrDefault(static line => line.Trim().Length > 0) ?? string.Empty;
		text = text.Trim().TrimStart('•', '-', '*').Trim();
		if (text.Length == 0)
		{
			return null;
		}

		return text.Length > 60 ? text[..60].TrimEnd() : text;
	}

	private static string NormalizeRef(string value) =>
		FoldRefs.TryParse(value, out var index) ? FoldRefs.IndexToRef(index) : value.Trim();

	private static string? Str(JsonObject obj, string name) =>
		obj[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

	private static bool TryParseJson(string text, out JsonNode? node)
	{
		node = null;
		try
		{
			node = JsonNode.Parse(text);
			return node is not null;
		}
		catch (JsonException)
		{
			return false;
		}
	}

	private static string StripFence(string text)
	{
		if (!text.StartsWith("```", StringComparison.Ordinal))
		{
			return text;
		}

		var firstNewline = text.IndexOf('\n');
		var lastFence = text.LastIndexOf("```", StringComparison.Ordinal);
		return firstNewline > 0 && lastFence > firstNewline
			? text[(firstNewline + 1)..lastFence].Trim()
			: text;
	}

	/// <summary>宽松清理被字符串化坏的数组外壳：前导 [ 与引号、尾部 ] 与引号。</summary>
	private static string StripJsonWrapperResidue(string text)
	{
		var value = text.Trim();
		while (value.StartsWith('[', StringComparison.Ordinal))
		{
			value = value[1..].TrimStart();
		}

		value = value.TrimStart('"');
		if (value.EndsWith(']'))
		{
			var end = value.Length;
			while (end > 0 && value[end - 1] == ']')
			{
				end--;
			}

			value = value[..end].TrimEnd();
		}

		return value.TrimEnd('"').Trim();
	}

	[GeneratedRegex(@"^([mb]\d{1,7})\s*(?:[-\u2013\u2014\u2026~\u2212\uFF0D]|\.{2,3}|to)\s*([mb]\d{1,7})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex RefPairInLine();

	[GeneratedRegex(@"^([mb]\d{1,7})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
	private static partial Regex SingleRefInLine();

	[GeneratedRegex(@"^#{1,6}\s+(.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
	private static partial Regex Heading();
}

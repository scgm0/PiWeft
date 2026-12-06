using System.Globalization;
using System.Text;
using PiWeft.Ai;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// CCR：大体积工具结果在进入视图时换成可回取占位符。原文不搬家——仍在会话
/// 文件里，<c>acp_retrieve</c>、<c>search_context</c>、<c>decompress</c> 都能找回。
/// 占位符只由消息内容决定，同一消息每轮渲染出同一串字节，前缀缓存不因它抖动。
/// </summary>
internal static class FoldCcr
{
	/// <summary>占位符首行标记。整行由本引擎生成，出现即说明已被折叠过一次。</summary>
	public const string Marker = "📦 [acp-stored";

	public const string RetrieveToolName = "acp_retrieve";

	private static readonly HashSet<string> AcpTools = new(StringComparer.OrdinalIgnoreCase)
	{
		"acp_retire",
		"acp_restore",
		"acp_rewrite",
		RetrieveToolName,
	};

	private static readonly Dictionary<string, string> KindByTool = new(StringComparer.OrdinalIgnoreCase)
	{
		["bash"] = "shell output",
		["shell"] = "shell output",
		["exec"] = "shell output",
		["terminal"] = "shell output",
		["run"] = "shell output",
		["read"] = "file read",
		["cat"] = "file read",
		["grep"] = "search output",
		["rg"] = "search output",
		["search"] = "search output",
		["glob"] = "search output",
		["find"] = "search output",
		["webfetch"] = "web fetch",
		["fetch"] = "web fetch",
		["curl"] = "web fetch",
	};

	/// <summary>工具名到人类可读类别的映射；未知工具统一叫 tool result。</summary>
	public static string KindLabel(string? toolName) =>
		toolName is { Length: > 0 } name && KindByTool.TryGetValue(name, out var mapped) ? mapped : "tool result";

	/// <summary>把过大的工具结果换成占位符；返回新列表，未命中的条目原样复用。</summary>
	public static List<FoldItem> Apply(
		IReadOnlyList<FoldItem> items,
		FoldConfig config,
		IReadOnlySet<string> protectedRefs,
		out int placeholderCount)
	{
		placeholderCount = 0;
		if (!config.CcrEnabled)
		{
			return items as List<FoldItem> ?? [.. items];
		}

		List<FoldItem>? output = null;
		for (var index = 0; index < items.Count; index++)
		{
			var item = items[index];
			if (item.IsSynthetic || item.Kind != FoldKind.ToolResult || item.Message is not ToolResultMessage toolResult)
			{
				continue;
			}

			// 报错结果照原样留着：判错要看原文，省这点 token 不值。
			if (toolResult.IsError)
			{
				continue;
			}

			if (item.Ref is { Length: > 0 } protectedReference && protectedRefs.Contains(protectedReference))
			{
				continue;
			}

			if (item.IsCompressTool || (toolResult.ToolName is { Length: > 0 } toolName && AcpTools.Contains(toolName)))
			{
				continue;
			}

			var text = item.Text;
			if (text.Length == 0 || IsPlaceholder(text))
			{
				continue;
			}

			if (item.Tokens < config.CcrMinToolTokens)
			{
				continue;
			}

			var reference = item.Ref ?? item.Id;
			output ??= [.. items];
			var placeholder = BuildPlaceholder(reference, toolResult.ToolName, item.Tokens, text, config.CcrMaxHeadChars);
			output[index] = new FoldItem
			{
				Id = item.Id,
				Ref = item.Ref,
				Message = item.Message,
				Kind = item.Kind,
				ToolName = item.ToolName,
				ToolCallId = item.ToolCallId,
				ToolCallIds = item.ToolCallIds,
				Text = placeholder,
				MaskedText = placeholder,
				Tokens = Compaction.ContextTokens.EstimateTextTokens(placeholder),
				Index = item.Index,
				IsAuthoredUser = false,
				IsCompressTool = false,
				IsCheckpoint = false,
			};
			placeholderCount++;
		}

		return output ?? (items as List<FoldItem> ?? [.. items]);
	}

	/// <summary>占位符原文：两行，稳定的字节，不含时间戳与随机量。</summary>
	public static string BuildPlaceholder(string reference, string? toolName, long tokens, string text, int maxHeadChars)
	{
		var kind = KindLabel(toolName);
		var head = NormalizeHead(text, maxHeadChars);
		var builder = new StringBuilder();
		builder.Append(Marker).Append(' ').Append(reference).Append(" · ").Append(kind).Append(" · ")
			.Append(tokens.ToString("N0", CultureInfo.InvariantCulture)).Append(" tok]");
		if (head.Length > 0)
		{
			builder.Append(" `").Append(head).Append('`');
		}

		builder.Append("\n   → ").Append(RetrieveToolName).Append("(\"").Append(reference)
			.Append("\") returns the full text; search_context finds it by keyword");
		return builder.ToString();
	}

	public static bool IsPlaceholder(string text) => text.StartsWith(Marker, StringComparison.Ordinal);

	/// <summary>占位符只改视图里渲染的正文，消息本体仍是原文（检索与回取都靠它）。</summary>
	public static Message? ViewMessage(FoldItem item)
	{
		if (item.MaskedText is not { } text || item.Message is not ToolResultMessage original)
		{
			return item.Message;
		}

		return original with { Content = [new TextContent { Text = text }] };
	}

	/// <summary>把一段原文压成一行预览：折叠空白并按上限截断。</summary>
	private static string NormalizeHead(string text, int maxHeadChars)
	{
		var limit = Math.Max(0, maxHeadChars);
		if (limit == 0)
		{
			return string.Empty;
		}

		var builder = new StringBuilder(limit + 1);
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
			if (builder.Length >= limit)
			{
				builder.Append('…');
				break;
			}
		}

		return builder.ToString().Trim();
	}
}

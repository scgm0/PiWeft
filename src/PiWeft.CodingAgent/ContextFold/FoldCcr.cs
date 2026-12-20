using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.Tools;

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

	// 静态查找表用 Frozen：每个工具结果每轮都要查一次，构建一次换更快的读取。
	private static readonly FrozenSet<string> AcpTools = new[]
	{
		ContextFoldTools.Compress,
		ContextFoldTools.Decompress,
		ContextFoldTools.SearchContext,
		ContextFoldTools.Status,
		ContextFoldTools.Handoff,
		ContextFoldTools.RetireBlock,
		ContextFoldTools.RestoreBlock,
		ContextFoldTools.RewriteBlock,
		ContextFoldTools.PinMessage,
		ContextFoldTools.UnpinMessage,
		ContextFoldTools.Observe,
		ContextFoldTools.Unobserve,
		ContextFoldTools.Hide,
		ContextFoldTools.Unhide,
		ContextFoldTools.Retrieve,
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

	private static readonly FrozenDictionary<string, string> KindByTool = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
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
	}.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

	/// <summary>是否是引擎自身的工具，结果不再折叠。</summary>
	public static bool IsAcpTool(string? toolName) =>
		toolName is { Length: > 0 } name && AcpTools.Contains(name);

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
			if (item.IsSynthetic || item.IsMasked || item.Kind != FoldKind.ToolResult || item.Message is not ToolResultMessage toolResult)
			{
				continue;
			}

			// 报错结果照原样留着：判错要看原文，省这点 token 不值。
			if (toolResult.IsError)
			{
				continue;
			}

			// 体积先判：读大正文是这段代码最贵的动作，条件不成立就别碰它。
			if (item.Tokens < config.CcrMinToolTokens)
			{
				continue;
			}

			// 没有可解析的引用就没法回取，这时换占位符等于把内容丢掉。
			if (item.Ref is not { Length: > 0 } reference || !FoldRefs.TryParse(reference, out _) ||
				protectedRefs.Contains(reference))
			{
				continue;
			}

			if (item.IsCompressTool || IsAcpTool(toolResult.ToolName))
			{
				continue;
			}

			// 只解码开头一小段：整段正文在这里没有用处。
			if (FoldText.StartsWithText(item.Message, Marker))
			{
				continue;
			}

			output ??= [.. items];
			// 占位符由正文与前缀上限共同决定；上限没变就复用上一轮造好的副本，
			// 连同它的标签缓存一起复用，避免每轮为每条大输出重新分配。
			if (item.MaskedView is not { } masked || item.MaskedViewHeadChars != config.CcrMaxHeadChars)
			{
				masked = BuildMasked(item, reference, toolResult.ToolName, config);
				item.MaskedView = masked;
				item.MaskedViewHeadChars = config.CcrMaxHeadChars;
			}

			output[index] = masked;
			placeholderCount++;
		}

		return output ?? (items as List<FoldItem> ?? [.. items]);
	}

	private static FoldItem BuildMasked(FoldItem item, string reference, string? toolName, FoldConfig config)
	{
		var limit = Math.Max(config.CcrMaxHeadChars, 0);
		// 折叠空白会缩短预览，多取几倍字符才够填满一行。
		var head = NormalizeHead(FoldText.Prefix(item.Message!, (limit * 4) + 8), limit);
		var placeholder = BuildPlaceholder(reference, toolName, item.Tokens, head);
		return new FoldItem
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
	}

	/// <summary>占位符原文：两行，稳定的字节，不含时间戳与随机量。</summary>
	public static string BuildPlaceholder(string reference, string? toolName, long tokens, string head)
	{
		var kind = KindLabel(toolName);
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

	/// <summary>占位符只改视图里渲染的正文，消息本体仍是原文（检索与回取都靠它）。</summary>
	public static Message? ViewMessage(FoldItem item)
	{
		if (item.MaskedText is not { } text || item.Message is null)
		{
			return item.Message;
		}

		// 截断条目的 Message 已是裁好的渲染视图（保留非文本块），原文在 OriginalMessage。
		if (item.MaskedPreserveBlocks)
		{
			return item.Message;
		}

		return item.Message is ToolResultMessage original
			? original with { Content = [new TextContent { Text = text }] }
			: item.Message;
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

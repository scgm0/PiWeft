using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.Compaction;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 零模型确定性折叠：已消费的大工具结果不经过模型，直接换成稳定 stub。
/// 原文仍在会话消息里，<c>acp_retrieve</c> 与 <c>search_context</c> 照常可用。
/// </summary>
internal static class FoldDeterministic
{
	/// <summary>确定性 stub 首行标记。</summary>
	public const string Marker = "[acp-compact";

	/// <summary>把合条件的大工具结果换成确定性 stub；未命中的条目原样复用。</summary>
	public static List<FoldItem> Apply(
		IReadOnlyList<FoldItem> items,
		FoldConfig config,
		IReadOnlySet<string> protectedRefs,
		out int stubCount)
	{
		stubCount = 0;
		if (!config.DeterministicFoldEnabled)
		{
			return items as List<FoldItem> ?? [.. items];
		}

		List<FoldItem>? output = null;
		for (var index = 0; index < items.Count; index++)
		{
			var item = items[index];
			if (item.IsSynthetic || item.Kind != FoldKind.ToolResult || item.Message is not ToolResultMessage result)
			{
				continue;
			}

			// 报错结果保留原文，判错要看完整信息。
			if (result.IsError)
			{
				continue;
			}

			if (item.IsMasked || item.Tokens < config.DeterministicFoldMinToolTokens)
			{
				continue;
			}

			// 没有可解析引用就没法回取，换 stub 等于丢内容。
			if (item.Ref is not { Length: > 0 } reference || !FoldRefs.TryParse(reference, out _) ||
				protectedRefs.Contains(reference))
			{
				continue;
			}

			if (item.IsCompressTool || FoldCcr.IsAcpTool(result.ToolName))
			{
				continue;
			}

			if (FoldText.StartsWithText(item.Message, Marker) || FoldText.StartsWithText(item.Message, FoldCcr.Marker))
			{
				continue;
			}

			output ??= [.. items];
			if (item.DeterministicView is not { } stub)
			{
				stub = BuildStub(item, reference, result.ToolName);
				item.DeterministicView = stub;
			}

			output[index] = stub;
			stubCount++;
		}

		return output ?? (items as List<FoldItem> ?? [.. items]);
	}

	private static FoldItem BuildStub(FoldItem item, string reference, string? toolName)
	{
		var builder = new StringBuilder();
		builder.Append(Marker).Append(' ').Append(reference).Append(" · ")
			.Append(FoldCcr.KindLabel(toolName)).Append(" · ")
			.Append(item.Tokens.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)).Append(" tok]");
		if (toolName is { Length: > 0 } name)
		{
			builder.Append("\n tool: ").Append(name);
		}

		var preview = Preview(item.Message!, 3);
		if (preview.Length > 0)
		{
			builder.Append("\n head: ").Append(preview);
		}

		builder.Append("\n → ").Append(FoldCcr.RetrieveToolName).Append("(\"").Append(reference)
			.Append("\") returns the full text; search_context finds it by keyword");
		var stubText = builder.ToString();
		return new FoldItem
		{
			Id = item.Id,
			Ref = item.Ref,
			Message = item.Message,
			Kind = item.Kind,
			ToolName = item.ToolName,
			ToolCallId = item.ToolCallId,
			ToolCallIds = item.ToolCallIds,
			Text = stubText,
			MaskedText = stubText,
			MaskedDeterministic = true,
			Tokens = ContextTokens.EstimateTextTokens(stubText),
			Index = item.Index,
			IsAuthoredUser = false,
			IsCompressTool = false,
			IsCheckpoint = false,
		};
	}

	// 只解码开头一段，按行取前几条非空内容；预览与原文大小无关，保证同样的输入得到同样的字节。
	private static string Preview(Message message, int lineCount)
	{
		var text = FoldText.Prefix(message, 4_000);
		if (text.Length == 0)
		{
			return string.Empty;
		}

		var lines = new List<string>(lineCount);
		foreach (var raw in text.Split('\n'))
		{
			var line = raw.Trim();
			if (line.Length == 0)
			{
				continue;
			}

			lines.Add(line.Length > 140 ? line[..140] + "…" : line);
			if (lines.Count >= lineCount)
			{
				break;
			}
		}

		return string.Join(" | ", lines);
	}
}

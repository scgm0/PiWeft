using System.Globalization;
using System.Text;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>交接简报：只读当前折叠状态，给新会话一份可接手的结构化快照。</summary>
internal static class FoldHandoff
{
	/// <summary>生成交接文本；不写文件、不发请求。</summary>
	public static string Build(FoldState state, FoldConfig config, string? extras = null)
	{
		var builder = new StringBuilder(2048);
		builder.Append("# Handoff brief (context fold)\n");
		if (!string.IsNullOrWhiteSpace(extras))
		{
			builder.Append('\n').Append(extras.Trim()).Append('\n');
		}

		var blocks = state.ActiveBlocks.Where(static block => !block.Retired).ToList();
		var objectives = FoldObjectives.Collect(blocks);
		builder.Append("\n## Open objectives\n");
		if (objectives.Count == 0)
		{
			builder.Append("- none recorded\n");
		}
		else
		{
			foreach (var objective in objectives)
			{
				builder.Append("- ").Append(SingleLine(objective, 400)).Append('\n');
			}
		}

		var files = FoldFiles.Collect([], blocks);
		if (files.Count > 0)
		{
			builder.Append("\n## Files touched\n");
			foreach (var file in files)
			{
				builder.Append("- ").Append(file).Append('\n');
			}
		}

		if (state.Observations.Count > 0)
		{
			builder.Append("\n## Observations\n");
			foreach (var observation in state.Observations)
			{
				builder.Append("- [").Append(observation.Id).Append("] ")
					.Append(SingleLine(observation.Text, 500));
				if (observation.Ref is { Length: > 0 } reference)
				{
					builder.Append(" (").Append(reference).Append(')');
				}

				builder.Append('\n');
			}
		}

		if (state.PinnedMessageIds.Count > 0)
		{
			builder.Append("\n## Pinned messages\n");
			foreach (var id in state.PinnedMessageIds)
			{
				builder.Append("- ").Append(id).Append('\n');
			}
		}

		builder.Append("\n## Folded blocks\n");
		if (blocks.Count == 0)
		{
			builder.Append("- none\n");
		}
		else
		{
			foreach (var block in blocks)
			{
				builder.Append("- ").Append(block.BlockId).Append(" (T")
					.Append(((int)block.Tier).ToString(CultureInfo.InvariantCulture)).Append(") ")
					.Append(block.StartRef).Append('–').Append(block.EndRef)
					.Append(" \"").Append(SingleLine(block.Topic ?? "(no topic)", 120)).Append("\" — ")
					.Append(SingleLine(block.Summary, 240)).Append('\n');
			}
		}

		builder.Append("\n## How to continue\n");
		builder.Append("- Start a fresh session in the same working directory and paste this brief as the first user message.\n");
		builder.Append("- Use the original session file to decompress a block or retrieve exact text if a detail is missing.\n");
		builder.Append("- Fold settings: deterministic=").Append(config.DeterministicFoldEnabled ? "on" : "off")
			.Append(", ccr=").Append(config.CcrEnabled ? "on" : "off").Append('\n');
		return builder.ToString();
	}

	private static string SingleLine(string text, int maxChars)
	{
		var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
		return collapsed.Length > maxChars ? collapsed[..maxChars] + "…" : collapsed;
	}
}

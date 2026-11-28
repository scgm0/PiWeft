using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 折叠状态的持久化：每次变更写一条完整快照到 <c>custom</c> 会话条目。
/// 快照而不是增量：解压要把下级块重新激活，增量记录的顺序一旦写错就会得到
/// 与工具回执不一致的视图；块数量级最多几百，快照的代价可以接受。
/// </summary>
public static class FoldStore
{
	public const string EntryType = "piweft-context-fold";

	/// <summary>分支上最后一份快照的条目 id；没有快照时为 <see langword="null"/>。</summary>
	public static string? LatestSnapshotId(IReadOnlyList<SessionEntry> branch, int start = 0)
	{
		// 正向遍历：分支是 ImmutableList，逆序索引是 O(log n)；只要最后一个命中。
		string? marker = null;
		for (var index = start; index < branch.Count; index++)
		{
			if (TrySnapshot(branch[index], out var candidate, out _, out _))
			{
				marker = candidate;
			}
		}

		return marker;
	}

	/// <summary>加载最后一份快照，同时返回它的条目 id（引擎用它判断状态是否过期）。</summary>
	public static (FoldState State, string? Marker) LoadWithMarker(IReadOnlyList<SessionEntry> branch)
	{
		string? marker = null;
		JsonObject? latest = null;
		JsonArray? latestBlocks = null;
		foreach (var entry in branch)
		{
			if (TrySnapshot(entry, out var candidate, out var data, out var blocks))
			{
				marker = candidate;
				latest = data;
				latestBlocks = blocks;
			}
		}

		return latest is null ? (new FoldState(), null) : (ReadState(latest, latestBlocks!), marker);
	}

	public static FoldState Load(IReadOnlyList<SessionEntry> branch) => LoadWithMarker(branch).State;

	/// <summary>把完整状态写成一条 <c>custom</c> 条目。</summary>
	public static string Save(SessionManager session, FoldState state)
	{
		var blocks = new JsonArray();
		foreach (var block in state.Blocks)
		{
			blocks.Add((JsonNode)WriteBlock(block));
		}

		var nudge = new JsonObject();
		foreach (var (tier, value) in state.Nudge.LastShownByTier)
		{
			nudge[tier.ToString(System.Globalization.CultureInfo.InvariantCulture)] = value;
		}

		return session.AppendCustom(EntryType, new JsonObject
		{
			["kind"] = "state",
			["blocks"] = blocks,
			["nextBlockId"] = state.NextBlockId,
			["nextRunId"] = state.NextRunId,
			["tokensCompressed"] = state.TokensCompressed,
			["compressionCount"] = state.CompressionCount,
			["nudge"] = new JsonObject
			{
				["baselineTokens"] = state.Nudge.BaselineTokens,
				["lastNudgeShownTokens"] = state.Nudge.LastNudgeShownTokens,
				["lastPerMessageNudgeTokens"] = state.Nudge.LastPerMessageNudgeTokens,
				["estimateHoldStreak"] = state.Nudge.EstimateHoldStreak,
				["lastShownByTier"] = nudge,
			},
		});
	}

	private static bool TrySnapshot(
		SessionEntry entry,
		out string? marker,
		out JsonObject? data,
		out JsonArray? blocks)
	{
		if (entry is CustomEntry custom &&
			string.Equals(custom.CustomType, EntryType, StringComparison.Ordinal) &&
			custom.Data is JsonObject payload &&
			string.Equals(Text(payload, "kind"), "state", StringComparison.Ordinal) &&
			payload["blocks"] is JsonArray array)
		{
			marker = custom.Id;
			data = payload;
			blocks = array;
			return true;
		}

		marker = null;
		data = null;
		blocks = null;
		return false;
	}

	private static FoldState ReadState(JsonObject data, JsonArray blocks)
	{
		var state = new FoldState
		{
			NextBlockId = (int)Number(data, "nextBlockId", 1),
			NextRunId = (int)Number(data, "nextRunId", 1),
			TokensCompressed = Number(data, "tokensCompressed", 0),
			CompressionCount = (int)Number(data, "compressionCount", 0),
		};
		foreach (var node in blocks)
		{
			if (node is JsonObject block)
			{
				state.Blocks.Add(ReadBlock(block));
			}
		}

		if (data["nudge"] is JsonObject nudge)
		{
			state.Nudge.BaselineTokens = Number(nudge, "baselineTokens", 0);
			state.Nudge.LastNudgeShownTokens = Number(nudge, "lastNudgeShownTokens", 0);
			state.Nudge.LastPerMessageNudgeTokens = Number(nudge, "lastPerMessageNudgeTokens", 0);
			state.Nudge.EstimateHoldStreak = (int)Number(nudge, "estimateHoldStreak", 0);
			if (nudge["lastShownByTier"] is JsonObject tiers)
			{
				foreach (var (key, value) in tiers)
				{
					if (int.TryParse(key, out var tier) && value is JsonValue stamp)
					{
						state.Nudge.LastShownByTier[tier] = stamp.TryGetValue<long>(out var wide)
							? wide
							: stamp.TryGetValue<int>(out var narrow) ? narrow : 0;
					}
				}
			}
		}

		return state;
	}

	private static JsonObject WriteBlock(FoldBlock block) => new()
	{
		["blockId"] = block.BlockId,
		["runId"] = block.RunId,
		["tier"] = (int)block.Tier,
		["topic"] = block.Topic,
		["summary"] = block.Summary,
		["directMessageIds"] = ToArray(block.DirectMessageIds),
		["effectiveMessageIds"] = ToArray(block.EffectiveMessageIds),
		["directBlockIds"] = ToArray(block.DirectBlockIds),
		["compressedTokens"] = block.CompressedTokens,
		["createdAt"] = block.CreatedAt,
		["survivedCount"] = block.SurvivedCount,
		["generation"] = block.OldGeneration ? "old" : "young",
		["active"] = block.Active,
		["expanded"] = block.Expanded,
		["startRef"] = block.StartRef,
		["endRef"] = block.EndRef,
		["compressCallId"] = block.CompressCallId,
	};

	private static FoldBlock ReadBlock(JsonObject json) => new()
	{
		BlockId = Text(json, "blockId") ?? "b0",
		RunId = Text(json, "runId") ?? "r0",
		Tier = (FoldTier)Math.Clamp(Number(json, "tier", 1), 1, 3),
		Topic = Text(json, "topic"),
		Summary = Text(json, "summary") ?? string.Empty,
		DirectMessageIds = ReadArray(json, "directMessageIds"),
		EffectiveMessageIds = ReadArray(json, "effectiveMessageIds"),
		DirectBlockIds = ReadArray(json, "directBlockIds"),
		CompressedTokens = Number(json, "compressedTokens", 0),
		CreatedAt = Number(json, "createdAt", 0),
		SurvivedCount = (int)Number(json, "survivedCount", 0),
		OldGeneration = string.Equals(Text(json, "generation"), "old", StringComparison.Ordinal),
		Active = json["active"]?.GetValueKind() != System.Text.Json.JsonValueKind.False,
		Expanded = Bool(json, "expanded"),
		StartRef = Text(json, "startRef"),
		EndRef = Text(json, "endRef"),
		CompressCallId = Text(json, "compressCallId"),
	};

	private static JsonArray ToArray(IEnumerable<string> values) =>
		new([.. values.Select(static value => (JsonNode?)JsonValue.Create(value))]);

	private static List<string> ReadArray(JsonObject json, string name)
	{
		var result = new List<string>();
		if (json[name] is not JsonArray array)
		{
			return result;
		}

		foreach (var node in array)
		{
			if (node?.GetValueKind() == System.Text.Json.JsonValueKind.String)
			{
				result.Add(node.GetValue<string>());
			}
		}

		return result;
	}

	private static string? Text(JsonObject json, string name) =>
		json[name]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? json[name]!.GetValue<string>() : null;

	private static long Number(JsonObject json, string name, long fallback)
	{
		if (json[name] is not JsonValue value || value.GetValueKind() != System.Text.Json.JsonValueKind.Number)
		{
			return fallback;
		}

		if (value.TryGetValue<long>(out var wide))
		{
			return wide;
		}

		if (value.TryGetValue<int>(out var narrow))
		{
			return narrow;
		}

		return value.TryGetValue<double>(out var real) ? (long)real : fallback;
	}

	private static bool Bool(JsonObject json, string name) =>
		json[name]?.GetValueKind() == System.Text.Json.JsonValueKind.True;
}

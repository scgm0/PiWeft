using System.Buffers;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>
/// 折叠状态的持久化：每次变更写一条完整快照到 <c>custom</c> 会话条目。
/// 快照而不是增量：解压要把下级块重新激活，增量记录的顺序一旦写错就会得到
/// 与工具回执不一致的视图；块数量级最多几百，快照的代价可以接受。
/// 块摘要随折叠次数增长，一份状态可达数百 KB；快照正文用 Brotli + base64 存放，
/// 旧的快照只保留压缩串，分支切换时才解压最后一份。
/// </summary>
public static class FoldStore
{
	public const string EntryType = SessionFormat.ContextFoldEntryType;

	/// <summary>轻量提示状态条目；与快照分开存，nudge 触发时只追加这一小段，不重写整份状态。</summary>
	public const string MetaEntryType = "piweft-context-fold-meta";

	private static readonly JsonWriterOptions PayloadJson = new()
	{
		Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
		Indented = false,
	};

	/// <summary>分支上最后一份快照的条目 id；没有快照时为 <see langword="null"/>。</summary>
	public static string? LatestSnapshotId(IReadOnlyList<SessionEntry> branch, int start = 0)
	{
		// 正向遍历：分支是 ImmutableList，逆序索引是 O(log n)；只要最后一个命中。
		string? marker = null;
		for (var index = start; index < branch.Count; index++)
		{
			if (TrySnapshot(branch[index], out var candidate, readPayload: false))
			{
				marker = candidate.Marker;
			}
		}

		return marker;
	}

	/// <summary>加载最后一份能读出的快照，同时返回它的条目 id（引擎用它判断状态是否过期）。</summary>
	public static (FoldState State, string? Marker) LoadWithMarker(IReadOnlyList<SessionEntry> branch)
	{
		// 从后往前找：最后一份可能写到一半或被外部改坏，回退到上一份比整段折叠状态清零更安全。
		for (var index = branch.Count - 1; index >= 0; index--)
		{
			if (!TrySnapshot(branch[index], out var snapshot) || !TryReadState(snapshot, out var state))
			{
				continue;
			}

			ApplyMeta(branch, index, state);
			Compact(branch, snapshot.Marker);
			return (state, snapshot.Marker);
		}

		var empty = new FoldState();
		ApplyMeta(branch, -1, empty);
		return (empty, null);
	}

	/// <summary>把 nudge 节流与块存活状态追加成一条小 meta 条目；与上一份相同则跳过。</summary>
	public static string SaveMeta(SessionManager session, FoldState state)
	{
		var data = BuildMeta(state);
		var branch = session.GetBranch();
		// 只和「最新快照之后」的上一份 meta 去重；更早的 meta 会被新快照盖掉，不能复用它的 id。
		for (var index = branch.Count - 1; index >= 0; index--)
		{
			if (branch[index] is not CustomEntry custom)
			{
				continue;
			}

			if (string.Equals(custom.CustomType, EntryType, StringComparison.Ordinal))
			{
				break;
			}

			if (!string.Equals(custom.CustomType, MetaEntryType, StringComparison.Ordinal))
			{
				continue;
			}

			if (custom.Data is JsonObject previous &&
				string.Equals(previous.ToJsonString(), data.ToJsonString(), StringComparison.Ordinal))
			{
				return custom.Id;
			}

			break;
		}

		return session.AppendCustom(MetaEntryType, data);
	}

	private static JsonObject BuildMeta(FoldState state)
	{
		var nudge = new JsonObject
		{
			["baselineTokens"] = state.Nudge.BaselineTokens,
			["lastNudgeShownTokens"] = state.Nudge.LastNudgeShownTokens,
			["lastPerMessageNudgeTokens"] = state.Nudge.LastPerMessageNudgeTokens,
			["estimateHoldStreak"] = state.Nudge.EstimateHoldStreak,
			["lastT1FirePending"] = state.Nudge.LastT1FirePending,
			["t1HarvestStall"] = state.Nudge.T1HarvestStall,
			["terminalStreak"] = state.Nudge.TerminalStreak,
			["terminalEscapeFired"] = state.Nudge.TerminalEscapeFired,
		};
		var tiers = new JsonObject();
		foreach (var (tier, value) in state.Nudge.LastShownByTier)
		{
			tiers[tier.ToString(System.Globalization.CultureInfo.InvariantCulture)] = value;
		}

		nudge["lastShownByTier"] = tiers;
		var survival = new JsonObject();
		foreach (var block in state.Blocks)
		{
			if (!block.Active && block.SurvivedCount == 0 && !block.OldGeneration)
			{
				continue;
			}

			survival[block.BlockId] = new JsonObject
			{
				["survivedCount"] = block.SurvivedCount,
				["oldGeneration"] = block.OldGeneration,
			};
		}

		return new JsonObject
		{
			["kind"] = "meta",
			["nudge"] = nudge,
			["survival"] = survival,
		};
	}

	private static void ApplyMeta(IReadOnlyList<SessionEntry> branch, int snapshotIndex, FoldState state)
	{
		for (var index = branch.Count - 1; index > snapshotIndex; index--)
		{
			if (!TryMeta(branch[index], out var data))
			{
				continue;
			}

			if (data["nudge"] is JsonObject nudge)
			{
				ReadNudge(nudge, state.Nudge);
			}

			if (data["survival"] is JsonObject survival)
			{
				foreach (var (blockId, value) in survival)
				{
					if (value is JsonObject block && state.BlockById(blockId) is { } target)
					{
						target.SurvivedCount = (int)Number(block, "survivedCount", target.SurvivedCount);
						target.OldGeneration = Bool(block, "oldGeneration");
					}
				}
			}

			return;
		}
	}

	private static bool TryMeta(SessionEntry entry, out JsonObject data)
	{
		data = null!;
		if (entry is not CustomEntry custom ||
			!string.Equals(custom.CustomType, MetaEntryType, StringComparison.Ordinal) ||
			custom.Data is not JsonObject payload ||
			!string.Equals(Text(payload, "kind"), "meta", StringComparison.Ordinal))
		{
			return false;
		}

		data = payload;
		return true;
	}

	private static bool TryReadState(SnapshotRef snapshot, out FoldState state)
	{
		state = new FoldState();
		try
		{
			state = snapshot.Compressed
				? ReadState(Decompress(snapshot.Payload!, snapshot.Encoding))
				: ReadState(snapshot.LegacyData!, snapshot.LegacyBlocks!);
			return true;
		}
		catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException or IOException)
		{
			return false;
		}
	}

	public static FoldState Load(IReadOnlyList<SessionEntry> branch) => LoadWithMarker(branch).State;

	/// <summary>把完整状态写成一条 <c>custom</c> 条目。</summary>
	public static string Save(SessionManager session, FoldState state)
	{
		// 直接写 UTF-8 字节，省掉 JsonObject 树和中间字符串；快照可达数百 KB，
		// 每次工具提交都走这里，峰值分配会直接反映在大会话的驻留上。
		var raw = new ArrayBufferWriter<byte>(16 * 1024);
		using (var json = new Utf8JsonWriter(raw, PayloadJson))
		{
			WriteState(json, state);
		}

		var payload = Compress(raw.WrittenSpan);
		SessionEntry? latest = null;
		foreach (var entry in session.GetBranch())
		{
			if (TrySnapshot(entry, out _, readPayload: false))
			{
				latest = entry;
			}
		}

		// 重复提交同一状态（例如工具重试）不必再写一份完整快照：payload 相同，
		// 旧快照已经能在当前分支加载出同一状态，返回旧 marker 即可。
		if (latest is not null &&
			TrySnapshot(latest, out var previous, readPayload: true) &&
			string.Equals(previous.Payload, payload, StringComparison.Ordinal))
		{
			Compact(session.GetBranch(), previous.Marker);
			return previous.Marker;
		}

		var marker = session.AppendCustom(EntryType, new JsonObject
		{
			["kind"] = "state",
			["encoding"] = "br",
			["payload"] = payload,
		});
		Compact(session.Entries, marker);
		return marker;
	}

	private static void WriteState(Utf8JsonWriter json, FoldState state)
	{
		json.WriteStartObject();
		json.WriteStartArray("blocks");
		foreach (var block in state.Blocks)
		{
			WriteBlock(json, block);
		}

		json.WriteEndArray();
		WriteArray(json, "pinnedMessageIds", state.PinnedMessageIds);
		WriteArray(json, "hiddenMessageIds", state.HiddenMessageIds);
		json.WriteNumber("nextBlockId", state.NextBlockId);
		json.WriteNumber("nextObservationId", state.NextObservationId);
		json.WriteStartArray("observations");
		foreach (var observation in state.Observations)
		{
			json.WriteStartObject();
			json.WriteString("id", observation.Id);
			json.WriteString("text", observation.Text);
			if (observation.Ref is { Length: > 0 } observationRef)
			{
				json.WriteString("ref", observationRef);
			}

			json.WriteEndObject();
		}

		json.WriteEndArray();
		json.WriteNumber("nextRunId", state.NextRunId);
		json.WriteNumber("tokensCompressed", state.TokensCompressed);
		json.WriteNumber("compressionCount", state.CompressionCount);
		json.WriteNumber("prefixRewriteTokens", state.PrefixRewriteTokens);
		json.WriteNumber("lastCacheReadTokens", state.LastCacheReadTokens);
		json.WriteNumber("lastCacheWriteTokens", state.LastCacheWriteTokens);
		json.WriteStartObject("nudge");
		json.WriteNumber("baselineTokens", state.Nudge.BaselineTokens);
		json.WriteNumber("lastNudgeShownTokens", state.Nudge.LastNudgeShownTokens);
		json.WriteNumber("lastPerMessageNudgeTokens", state.Nudge.LastPerMessageNudgeTokens);
		json.WriteNumber("estimateHoldStreak", state.Nudge.EstimateHoldStreak);
		json.WriteNumber("lastT1FirePending", state.Nudge.LastT1FirePending);
		json.WriteBoolean("t1HarvestStall", state.Nudge.T1HarvestStall);
		json.WriteNumber("terminalStreak", state.Nudge.TerminalStreak);
		json.WriteBoolean("terminalEscapeFired", state.Nudge.TerminalEscapeFired);
		json.WriteStartObject("lastShownByTier");
		foreach (var (tier, value) in state.Nudge.LastShownByTier)
		{
			json.WriteNumber(tier.ToString(System.Globalization.CultureInfo.InvariantCulture), value);
		}

		json.WriteEndObject();
		json.WriteEndObject();
		json.WriteEndObject();
		json.Flush();
	}

	private static void WriteBlock(Utf8JsonWriter json, FoldBlock block)
	{
		json.WriteStartObject();
		json.WriteString("blockId", block.BlockId);
		json.WriteString("runId", block.RunId);
		json.WriteNumber("tier", (int)block.Tier);
		json.WriteString("topic", block.Topic);
		json.WriteString("summary", block.Summary);
		WriteArray(json, "directMessageIds", block.DirectMessageIds);
		WriteArray(json, "effectiveMessageIds", block.EffectiveMessageIds);
		WriteArray(json, "directBlockIds", block.DirectBlockIds);
		json.WriteNumber("compressedTokens", block.CompressedTokens);
		json.WriteNumber("createdAt", block.CreatedAt);
		json.WriteNumber("survivedCount", block.SurvivedCount);
		json.WriteString("generation", block.OldGeneration ? "old" : "young");
		json.WriteBoolean("active", block.Active);
		json.WriteBoolean("expanded", block.Expanded);
		json.WriteBoolean("retired", block.Retired);
		json.WriteString("previousSummary", block.PreviousSummary);
		json.WriteNumber("rewrittenAt", block.RewrittenAt);
		json.WriteString("startRef", block.StartRef);
		json.WriteString("endRef", block.EndRef);
		json.WriteString("compressCallId", block.CompressCallId);
		json.WriteEndObject();
	}

	private static void WriteArray(Utf8JsonWriter json, string name, IEnumerable<string> values)
	{
		json.WriteStartArray(name);
		foreach (var value in values)
		{
			json.WriteStringValue(value);
		}

		json.WriteEndArray();
	}

	private static string Compress(ReadOnlySpan<byte> raw)
	{
		using var output = new MemoryStream();
		using (var brotli = new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true))
		{
			brotli.Write(raw);
		}

		return Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
	}

	private static JsonObject Decompress(string payload, string encoding)
	{
		using var input = new MemoryStream(Convert.FromBase64String(payload));
		using Stream decompressor = string.Equals(encoding, "gzip", StringComparison.Ordinal)
			? new GZipStream(input, CompressionMode.Decompress)
			: new BrotliStream(input, CompressionMode.Decompress);
		using var output = new MemoryStream();
		decompressor.CopyTo(output);
		return JsonNode.Parse(output.GetBuffer().AsSpan(0, (int)output.Length)) as JsonObject
			?? throw new InvalidDataException("Context fold snapshot is not a JSON object.");
	}

	private static bool TrySnapshot(SessionEntry entry, out SnapshotRef snapshot, bool readPayload = true)
	{
		snapshot = default;
		if (entry is not CustomEntry custom ||
			!string.Equals(custom.CustomType, EntryType, StringComparison.Ordinal) ||
			custom.Data is not JsonObject data ||
			!string.Equals(Text(data, "kind"), "state", StringComparison.Ordinal))
		{
			return false;
		}

		if (IsMarker(data))
		{
			if (!readPayload)
			{
				snapshot = new SnapshotRef(custom.Id, null, null, null, string.Empty);
				return true;
			}

			if (custom.LoadData() is not JsonObject loaded)
			{
				return false;
			}

			// 刚读过就留在条目上：下一次提交换快照要比对 payload，不必反复回读同一行。
			custom.AttachData(loaded);
			data = loaded;
		}

		var encoding = Text(data, "encoding");
		if ((encoding is "br" or "gzip") &&
			data["payload"] is JsonValue encoded &&
			encoded.GetValueKind() == JsonValueKind.String)
		{
			snapshot = new SnapshotRef(
				custom.Id,
				null,
				null,
				readPayload ? encoded.GetValue<string>() : null,
				readPayload ? encoding! : string.Empty);
			return true;
		}

		if (data["blocks"] is JsonArray blocks)
		{
			snapshot = new SnapshotRef(custom.Id, data, blocks, null, string.Empty);
			return true;
		}

		return false;
	}

	private static bool IsMarker(JsonObject data) =>
		data["lazy"] is JsonValue lazy && lazy.TryGetValue<bool>(out var value) && value;

	/// <summary>把旧快照的正文换成文件标记。只动 Data，分支列表仍指向同一个条目。</summary>
	private static void Compact(IReadOnlyList<SessionEntry> entries, string? keepId)
	{
		foreach (var entry in entries)
		{
			if (entry is not CustomEntry custom ||
				!string.Equals(custom.CustomType, EntryType, StringComparison.Ordinal) ||
				string.Equals(custom.Id, keepId, StringComparison.Ordinal) ||
				custom.Origin is not { IsValid: true } ||
				custom.Data is not JsonObject data ||
				IsMarker(data) ||
				data["payload"] is not JsonValue encoded ||
				encoded.GetValueKind() != JsonValueKind.String)
			{
				continue;
			}

			custom.AttachData(new JsonObject
			{
				["kind"] = "state",
				["encoding"] = Text(data, "encoding") ?? "br",
				["lazy"] = true,
			});
		}
	}

	private readonly record struct SnapshotRef(
		string Marker,
		JsonObject? LegacyData,
		JsonArray? LegacyBlocks,
		string? Payload,
		string Encoding)
	{
		public bool Compressed => Payload is not null;
	}

	private static FoldState ReadState(JsonObject data)
	{
		if (data["blocks"] is not JsonArray blocks)
		{
			throw new InvalidDataException("Context fold snapshot has no blocks array.");
		}

		return ReadState(data, blocks);
	}

	private static FoldState ReadState(JsonObject data, JsonArray blocks)
	{
		var state = new FoldState
		{
			NextBlockId = (int)Number(data, "nextBlockId", 1),
			NextRunId = (int)Number(data, "nextRunId", 1),
			TokensCompressed = Number(data, "tokensCompressed", 0),
			CompressionCount = (int)Number(data, "compressionCount", 0),
			PrefixRewriteTokens = Number(data, "prefixRewriteTokens", 0),
			LastCacheReadTokens = Number(data, "lastCacheReadTokens", 0),
			LastCacheWriteTokens = Number(data, "lastCacheWriteTokens", 0),
		};
		foreach (var node in blocks)
		{
			if (node is JsonObject block)
			{
				state.Blocks.Add(ReadBlock(block));
			}
		}

		state.PinnedMessageIds.AddRange(ReadArray(data, "pinnedMessageIds"));
		state.HiddenMessageIds.AddRange(ReadArray(data, "hiddenMessageIds"));
		state.NextObservationId = (int)Number(data, "nextObservationId", 1);
		if (data["observations"] is JsonArray observations)
		{
			foreach (var node in observations)
			{
				if (node is JsonObject observation && Text(observation, "id") is { Length: > 0 } id)
				{
					state.Observations.Add(new FoldObservation(id, Text(observation, "text") ?? string.Empty, Text(observation, "ref")));
				}
			}
		}

		if (data["nudge"] is JsonObject nudge)
		{
			ReadNudge(nudge, state.Nudge);
		}

		return state;
	}

	private static void ReadNudge(JsonObject nudge, FoldNudgeState target)
	{
		target.BaselineTokens = Number(nudge, "baselineTokens", 0);
		target.LastNudgeShownTokens = Number(nudge, "lastNudgeShownTokens", 0);
		target.LastPerMessageNudgeTokens = Number(nudge, "lastPerMessageNudgeTokens", 0);
		target.EstimateHoldStreak = (int)Number(nudge, "estimateHoldStreak", 0);
		target.LastT1FirePending = Number(nudge, "lastT1FirePending", 0);
		target.T1HarvestStall = Bool(nudge, "t1HarvestStall");
		target.TerminalStreak = (int)Number(nudge, "terminalStreak", 0);
		target.TerminalEscapeFired = Bool(nudge, "terminalEscapeFired");
		target.LastShownByTier.Clear();
		if (nudge["lastShownByTier"] is JsonObject tiers)
		{
			foreach (var (key, value) in tiers)
			{
				if (int.TryParse(key, out var tier) && value is JsonValue stamp)
				{
					target.LastShownByTier[tier] = stamp.TryGetValue<long>(out var wide)
						? wide
						: stamp.TryGetValue<int>(out var narrow) ? narrow : 0;
				}
			}
		}
	}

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
		Retired = Bool(json, "retired"),
		PreviousSummary = Text(json, "previousSummary"),
		RewrittenAt = Number(json, "rewrittenAt", 0),
		StartRef = Text(json, "startRef"),
		EndRef = Text(json, "endRef"),
		CompressCallId = Text(json, "compressCallId"),
	};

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

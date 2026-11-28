using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.CodingAgent.ContextFold;

namespace PiWeft.CodingAgent.Tools;

/// <summary>上下文折叠的四个工具：compress / decompress / search_context / acp_status。</summary>
public static class ContextFoldTools
{
	public const string Compress = FoldItems.CompressToolName;

	public const string Decompress = FoldItems.DecompressToolName;

	public const string SearchContext = FoldItems.SearchToolName;

	public const string Status = FoldItems.StatusToolName;

	public static IReadOnlyList<BuiltinTool> Create(Func<FoldEngine?> fold, Func<string> cwd, Func<bool>? planMode = null) =>
	[
		new BuiltinTool(
			new AgentTool
			{
				Name = Compress,
				Label = "Compress context",
				PlanAccess = ToolPlanAccess.Allowed,
				Description = FoldPrompts.CompressToolDescription,
				Parameters = CompressParameters(),
				Execute = invocation => Task.FromResult(Compress_Execute(fold(), invocation)),
			},
			"Replace consumed conversation ranges with self-contained summaries (refs mNNNNN / bN)",
			[
				"Call compress only when content is genuinely consumed; the summary you write becomes the only record of that range.",
				"Put every range in ONE compress call: content is one plain string, each block starting with its 'm00150–m00220 optional topic' header line followed by the summary.",
			]),
		new BuiltinTool(
			new AgentTool
			{
				Name = Decompress,
				Label = "Decompress context",
				PlanAccess = ToolPlanAccess.Allowed,
				Description = FoldPrompts.DecompressToolDescription,
				Parameters = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["blockId"] = new JsonObject { ["type"] = "string", ["description"] = "Block ID to decompress (e.g. b5)" },
						["toFile"] = new JsonObject { ["type"] = "string", ["description"] = "Optional: write content to file instead of context" },
						["full"] = new JsonObject { ["type"] = "boolean", ["description"] = "Restore all the way to original messages" },
					},
					["required"] = new JsonArray("blockId"),
				},
				Execute = invocation => Task.FromResult(Decompress_Execute(fold(), invocation, cwd(), planMode?.Invoke() ?? false)),
			},
			"Restore a compressed block's content (optionally to a file or all the way to originals)",
			["Use decompress only when you need exact details lost in compression; check search_context first to find the right block."]),
		new BuiltinTool(
			new AgentTool
			{
				Name = SearchContext,
				Label = "Search compressed context",
				PlanAccess = ToolPlanAccess.Allowed,
				Description = FoldPrompts.SearchToolDescription,
				Parameters = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["query"] = new JsonObject { ["type"] = "string", ["description"] = "Search query" },
						["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Max results (default 5)" },
					},
					["required"] = new JsonArray("query"),
				},
				Execute = invocation => Task.FromResult(Search_Execute(fold(), invocation)),
			},
			"Search compressed summaries and folded-away originals by keyword",
			[]),
		new BuiltinTool(
			new AgentTool
			{
				Name = Status,
				Label = "Context status",
				PlanAccess = ToolPlanAccess.Allowed,
				Description = FoldPrompts.StatusToolDescription,
				Parameters = new JsonObject
				{
					["type"] = "object",
					["properties"] = new JsonObject
					{
						["scope"] = new JsonObject { ["type"] = "string", ["description"] = "\"uncompressed\": history outside active blocks; \"compressed\": block ledger; omit = default overview" },
						["view"] = new JsonObject { ["type"] = "string", ["description"] = "\"ranges\" (default) for the compressible-ranges listing; \"messages\" for a per-message drill-down" },
						["tool"] = new JsonObject { ["type"] = "string", ["description"] = "With view:\"messages\": only list results of this tool name" },
						["sort"] = new JsonObject { ["type"] = "string", ["description"] = "With view:\"messages\": order by \"size\", \"time\", \"tool\", or \"age\"" },
						["limit"] = new JsonObject { ["type"] = "number", ["description"] = "Max entries to list" },
					},
				},
				Execute = invocation => Task.FromResult(Status_Execute(fold(), invocation)),
			},
			"Show context usage, active blocks and compressible ranges",
			["Run acp_status before compressing when a ref is unknown or stale; it lists the current refs and block ids."]),
	];

	private static JsonObject CompressParameters() => new()
	{
		["type"] = "object",
		["properties"] = new JsonObject
		{
			["content"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "ONE plain string holding ALL ranges to compress — each block starts with its 'm00150–m00220 optional topic' header line followed by that block's summary markdown. Batch multiple ranges into ONE call — do not split into one call per range.",
			},
		},
	};

	private static AgentToolResult Compress_Execute(FoldEngine? fold, AgentToolInvocation invocation)
	{
		if (fold is null)
		{
			return AgentToolResult.Error("No active session for the compress tool.");
		}

		FoldCompressResult result;
		lock (fold.SyncRoot)
		{
			var turn = fold.Snapshot();
			var config = fold.CurrentConfig;
			var ranges = FoldParser.ParseArguments(invocation.Arguments, invocation.ToolCallId);
			result = FoldApply.Apply(turn.Items, turn.State, config, ranges, turn.RawTokens);
			if (result.BlocksCreated > 0)
			{
				fold.Commit(result.State);
			}
		}

		var receipt = FoldApply.Receipt(result);
		var details = new JsonObject
		{
			["blocksCreated"] = result.BlocksCreated,
			["tokensCompressed"] = result.TokensCompressed,
			["outcome"] = result.BlocksCreated > 0 ? "applied" : "refused",
			["noop"] = result.Noop,
		};
		return result.BlocksCreated > 0 || result.Noop
			? AgentToolResult.Text(receipt, details)
			: AgentToolResult.Error(receipt, details);
	}

	private static AgentToolResult Decompress_Execute(FoldEngine? fold, AgentToolInvocation invocation, string cwd, bool planMode)
	{
		if (fold is null)
		{
			return AgentToolResult.Error("No active session for the decompress tool.");
		}

		var blockId = Text(invocation.Arguments, "blockId");
		if (string.IsNullOrWhiteSpace(blockId))
		{
			return AgentToolResult.Error("[decompress FAILED: blockId is required]");
		}

		var toFile = Text(invocation.Arguments, "toFile");
		if (planMode && !string.IsNullOrWhiteSpace(toFile))
		{
			return AgentToolResult.Error("[decompress FAILED: plan mode is read-only — omit toFile and restore into the conversation instead.]");
		}

		var full = Bool(invocation.Arguments, "full");
		FoldActions.DecompressOutcome outcome;
		lock (fold.SyncRoot)
		{
			var turn = fold.Snapshot();
			outcome = FoldActions.Decompress(
				turn.State,
				turn.Items,
				blockId.Trim(),
				full,
				inline: string.IsNullOrWhiteSpace(toFile),
				toFile,
				cwd);
			if (outcome.State is { } state)
			{
				fold.Commit(state);
			}
		}

		return outcome.Ok ? AgentToolResult.Text(outcome.Text) : AgentToolResult.Error(outcome.Text);
	}

	private static AgentToolResult Search_Execute(FoldEngine? fold, AgentToolInvocation invocation)
	{
		if (fold is null)
		{
			return AgentToolResult.Error("No active session for the search_context tool.");
		}

		var query = Text(invocation.Arguments, "query");
		if (string.IsNullOrWhiteSpace(query))
		{
			return AgentToolResult.Error("[search_context FAILED: query is required]");
		}

		var limit = Number(invocation.Arguments, "limit", 5);
		var turn = fold.Snapshot();
		return AgentToolResult.Text(FoldActions.Search(turn.State, turn.Items, query.Trim(), Math.Clamp(limit, 1, 50)));
	}

	private static AgentToolResult Status_Execute(FoldEngine? fold, AgentToolInvocation invocation)
	{
		if (fold is null)
		{
			return AgentToolResult.Error("No active session for the acp_status tool.");
		}

		var turn = fold.Snapshot();
		var text = FoldReport.Build(
			turn.State,
			fold.CurrentConfig,
			turn.View,
			turn.Items,
			turn.Recommendation,
			turn.RawTokens,
			Text(invocation.Arguments, "scope"),
			Text(invocation.Arguments, "view"),
			Text(invocation.Arguments, "tool"),
			Text(invocation.Arguments, "sort"),
			Math.Clamp(Number(invocation.Arguments, "limit", 30), 1, 500));
		return AgentToolResult.Text(text);
	}

	private static string? Text(JsonObject arguments, string name) =>
		arguments[name] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String
			? value.GetValue<string>()
			: null;

	private static bool Bool(JsonObject arguments, string name) =>
		arguments[name] is JsonValue value &&
		(value.GetValueKind() == System.Text.Json.JsonValueKind.True ||
			(value.GetValueKind() == System.Text.Json.JsonValueKind.String &&
				string.Equals(value.GetValue<string>(), "true", StringComparison.OrdinalIgnoreCase)));

	private static int Number(JsonObject arguments, string name, int fallback) =>
		arguments[name] is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number
			? (int)value.GetValue<double>()
			: fallback;
}

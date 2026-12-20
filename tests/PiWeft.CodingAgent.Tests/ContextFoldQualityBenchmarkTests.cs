using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// <summary>离线质量基准：用确定性脚本会话测量锚点存活、目标/文件继承、幽灵引用与压缩比。</summary>
public sealed class ContextFoldQualityBenchmarkTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-foldbench-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldQualityBenchmarkTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		try
		{
			Directory.Delete(_root, recursive: true);
		}
		catch (IOException)
		{
		}
	}

	private static UserMessage User(string text) =>
		new() { Content = MessageContent.FromText(text), Timestamp = 1 };

	private static AssistantMessage Assistant(string text) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content = [new TextContent { Text = text }],
		StopReason = StopReason.Stop,
		Timestamp = 2,
		Usage = new Usage(),
	};

	private static AssistantMessage Call(string id, string name, string path) => new()
	{
		Api = "test",
		Provider = "test",
		Model = "m",
		Content =
		[
			new TextContent { Text = "reading" },
			new ToolCall { Id = id, Name = name, Arguments = new JsonObject { ["path"] = path } },
		],
		StopReason = StopReason.ToolUse,
		Timestamp = 2,
	};

	private static ToolResultMessage Result(string callId, string name, string text) => new()
	{
		ToolCallId = callId,
		ToolName = name,
		Content = [new TextContent { Text = text }],
		Timestamp = 3,
	};

	[Fact]
	public void Benchmark_EngineCarriesObjectivesFilesQuotesAndObservationsThroughDistillation()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening task: benchmark context folding"));
		session.AppendMessage(Assistant("step one completed with enough text"));
		session.AppendMessage(Call("r1", "read", "src/A.cs"));
		session.AppendMessage(Result("r1", "read", new string('r', 6_000) + " READ_RESULT_NEEDLE"));
		session.AppendMessage(User("hard constraint: never add third-party dependencies"));
		session.AppendMessage(Assistant("step two completed with enough text"));
		session.AppendMessage(User("current question"));

		var config = new FoldConfig
		{
			ModelContextLimit = 100_000,
			MinCompressRangeChars = 10,
			MinSummaryChars = 1,
			MaxSummaryChars = 20_000,
			PreserveRecentMessages = 1,
			PreserveRecentTokens = 1,
			PreserveAnchorMessages = 2,
			PreserveAnchorTokens = 1_000,
			AuditConstraints = false,
			GrowthFloor = 10_000,
			GrowthCap = 10_000,
			MinGrowthFloor = 1_000,
			MinGrowthRatio = 0.1,
			MinContextLimitPct = 0.1,
		};
		var engine = new FoldEngine(() => session, () => config);
		var snapshot = engine.Snapshot();
		var observed = FoldActions.Observe(snapshot.State, snapshot.Items, "Keep no third-party dependencies", "m00005");
		Assert.True(observed.Ok, observed.Text);
		var state = observed.State!;

		var first = FoldApply.Apply(
			snapshot.Items,
			state,
			config,
			FoldParser.Parse("m00002–m00005 First range\nOpen objectives: Finish context fold benchmark (m00001)\nFirst summary omits details."),
			snapshot.RawTokens);
		Assert.Equal(1, first.BlocksCreated);
		Assert.True(first.Errors.Count == 0, string.Join(" | ", first.Errors));
		var firstBlock = Assert.Single(first.Created);
		Assert.Contains("Open objectives: Finish context fold benchmark (m00001)", firstBlock.Summary, StringComparison.Ordinal);
		Assert.Contains("src/A.cs", firstBlock.Summary, StringComparison.Ordinal);
		Assert.Contains(FoldAnchors.Marker, firstBlock.Summary, StringComparison.Ordinal);
		Assert.Contains("never add third-party dependencies", firstBlock.Summary, StringComparison.Ordinal);
		state = first.State;

		var second = FoldApply.Apply(
			snapshot.Items,
			state,
			config,
			FoldParser.Parse("m00006–m00006 Second range\nSecond summary omits details."),
			snapshot.RawTokens);
		Assert.Equal(1, second.BlocksCreated);
		Assert.True(second.Errors.Count == 0, string.Join(" | ", second.Errors));
		state = second.State;

		var distilled = FoldApply.Apply(
			snapshot.Items,
			state,
			config,
			FoldParser.Parse("b1–b2 Distilled\nDistilled summary omits inherited sections."),
			snapshot.RawTokens);
		Assert.Equal(1, distilled.BlocksCreated);
		Assert.True(distilled.Errors.Count == 0, string.Join(" | ", distilled.Errors));
		Assert.Equal(2, distilled.Consumed.Count);
		var tier2 = Assert.Single(distilled.Created);
		Assert.Equal(FoldTier.Tier2, tier2.Tier);
		Assert.Contains("Open objectives:", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains("Finish context fold benchmark (m00001)", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains("src/A.cs", tier2.Summary, StringComparison.Ordinal);
		Assert.Contains(FoldAnchors.Marker, tier2.Summary, StringComparison.Ordinal);
		Assert.Contains("never add third-party dependencies", tier2.Summary, StringComparison.Ordinal);

		var unknownRefs = FoldAudit.UnknownRefs(tier2.Summary, snapshot.Items);
		Assert.Empty(unknownRefs);
		var observation = Assert.Single(distilled.State.Observations);
		Assert.Equal("Keep no third-party dependencies", observation.Text);
		var distilledView = FoldPrune.BuildView(snapshot.Items, distilled.State, config, []);
		var observationItem = distilledView.Single(static item => item.Id == "acp_observations");
		Assert.Contains("Keep no third-party dependencies", FoldText.FullText(observationItem.Message!), StringComparison.Ordinal);
		var summaryTokens = FoldReport.SummaryTokens(tier2);
		var firstSummaryTokens = FoldReport.SummaryTokens(firstBlock);
		var leafTokens = firstBlock.CompressedTokens + Assert.Single(second.Created).CompressedTokens;
		Assert.True(firstBlock.CompressedTokens >= firstSummaryTokens * 15,
			$"leaf block summary ~{firstSummaryTokens} tokens vs ~{firstBlock.CompressedTokens} original tokens; expected at least 15x shrink");
		Assert.True(summaryTokens < tier2.CompressedTokens,
			$"distilled summary ~{summaryTokens} tokens must stay below replaced summaries ~{tier2.CompressedTokens}");
		Assert.True(leafTokens >= summaryTokens * 15,
			$"distilled summary ~{summaryTokens} tokens vs ~{leafTokens} leaf original tokens; expected at least 15x shrink");
		Assert.InRange(tier2.Summary.Length, 1, 512);
		Assert.Equal("- read: src/A.cs", Assert.Single(FoldFiles.Parse(tier2.Summary)));
		Assert.Equal("Open objectives: Finish context fold benchmark (m00001)", Assert.Single(FoldObjectives.Parse(tier2.Summary)));
		Assert.Single(FoldAnchors.Parse(tier2.Summary));
	}
}

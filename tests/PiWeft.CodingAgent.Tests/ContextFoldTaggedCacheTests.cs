using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent.ContextFold;
using PiWeft.CodingAgent.Session;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// ACP 标签缓存：小消息复用，大消息不常驻，覆盖/隐藏/截断后释放副本。
public sealed class ContextFoldTaggedCacheTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-tagcache-" + Guid.NewGuid().ToString("N")[..8]);

	public ContextFoldTaggedCacheTests() => Directory.CreateDirectory(_root);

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

	private static FoldConfig Config() => new()
	{
		ModelContextLimit = 100_000,
		MinCompressRangeChars = 10,
		MinSummaryChars = 1,
		MaxSummaryChars = 20_000,
		PreserveRecentMessages = 1,
		PreserveRecentTokens = 1,
		GrowthFloor = 10_000,
		GrowthCap = 10_000,
		MinGrowthFloor = 10_000,
		MinGrowthRatio = 0.5,
		MinContextLimitPct = 0.9,
	};

	private static FoldEngine Engine(SessionManager session, FoldConfig config) =>
		new(() => session, () => config);

	private static (IReadOnlyList<Message> Messages, IReadOnlyList<string?> Ids) Projection(SessionManager session) =>
		(session.BuildProjectedMessages(), session.BuildProjectedMessageIds());

	private static int IndexOf(IReadOnlyList<FoldItem> view, FoldItem item)
	{
		for (var index = 0; index < view.Count; index++)
		{
			if (ReferenceEquals(view[index], item))
			{
				return index;
			}
		}

		throw new InvalidOperationException("item not in view");
	}

	private static string RenderedText(Message message) => message switch
	{
		UserMessage user => user.Content.Text ?? string.Empty,
		AssistantMessage assistant => assistant.Content.OfType<TextContent>().First().Text,
		_ => string.Empty,
	};

	[Fact]
	public void SmallMessagesReuseTaggedCopyAndLargeMessagesDoNotRetainIt()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant("small answer"));
		var largeUser = new string('u', FoldItem.TaggedCacheMaxChars + 1);
		var largeAssistant = new string('a', FoldItem.TaggedCacheMaxChars + 1);
		session.AppendMessage(User(largeUser));
		session.AppendMessage(Assistant(largeAssistant));
		var engine = Engine(session, Config());
		var (messages, ids) = Projection(session);

		var first = engine.Transform(messages, ids, out _);
		var turn = engine.LastTurn!;
		var small = turn.Items.Single(static item =>
			item.Message is AssistantMessage && item.TextLength == "small answer".Length);
		var bigUser = turn.Items.Single(item => item.Message is UserMessage && item.TextLength == largeUser.Length);
		var bigAssistant = turn.Items.Single(item => item.Message is AssistantMessage && item.TextLength == largeAssistant.Length);

		Assert.True(small.HasTaggedCache);
		Assert.False(bigUser.HasTaggedCache);
		Assert.False(bigAssistant.HasTaggedCache);
		Assert.Equal(turn.View.Count, first.Count);
		Assert.StartsWith(FoldText.Tag(bigUser.Ref!, bigUser.Tokens, FoldText.TypeName(bigUser)), RenderedText(first[IndexOf(turn.View, bigUser)]));

		var second = engine.Transform(messages, ids, out _);
		var view = engine.LastTurn!.View;
		var smallIndex = IndexOf(view, small);
		var bigUserIndex = IndexOf(view, bigUser);
		var bigAssistantIndex = IndexOf(view, bigAssistant);
		Assert.Same(first[smallIndex], second[smallIndex]);
		Assert.NotSame(first[bigUserIndex], second[bigUserIndex]);
		Assert.NotSame(first[bigAssistantIndex], second[bigAssistantIndex]);
		Assert.StartsWith(FoldText.Tag(bigAssistant.Ref!, bigAssistant.Tokens, FoldText.TypeName(bigAssistant)), RenderedText(second[bigAssistantIndex]));
		Assert.Contains(largeAssistant, RenderedText(second[bigAssistantIndex]));
	}

	[Fact]
	public void LargeDeferredTextStaysDeferredAndUncached()
	{
		var body = new string('d', 9_000);
		var deferred = TextContent.FromUtf8(Encoding.UTF8.GetBytes(body), body.Length);
		var assistant = Assistant(string.Empty) with { Content = [deferred] };
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(assistant);
		var engine = Engine(session, Config());
		var (messages, ids) = Projection(session);

		var rendered = engine.Transform(messages, ids, out _);
		var item = engine.LastTurn!.Items.Single(static candidate => candidate.Kind == FoldKind.Text && candidate.TextLength == 9_000);
		var stored = Assert.IsType<AssistantMessage>(item.Message);
		Assert.True(Assert.IsType<TextContent>(stored.Content[0]).IsTextDeferred);
		Assert.False(item.HasTaggedCache);

		var output = rendered.Single(message => RenderedText(message).Contains(body, StringComparison.Ordinal));
		Assert.StartsWith(FoldText.Tag(item.Ref!, item.Tokens, FoldText.TypeName(item)), RenderedText(output));
	}

	[Fact]
	public void HiddenMessageReleasesTaggedCacheAndUnhideRestoresIt()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		session.AppendMessage(Assistant("hidden answer"));
		var engine = Engine(session, Config());
		var (messages, ids) = Projection(session);

		_ = engine.Transform(messages, ids, out _);
		var turn = engine.LastTurn!;
		var item = turn.Items.Single(static candidate => candidate.Message is AssistantMessage);
		Assert.True(item.HasTaggedCache);

		var hidden = FoldActions.Hide(turn.State, turn.Items, item.Ref!);
		Assert.True(hidden.Ok, hidden.Text);
		engine.Commit(hidden.State!);
		var afterHide = engine.Transform(messages, ids, out _);
		Assert.False(item.HasTaggedCache);
		Assert.DoesNotContain(afterHide, message => RenderedText(message).Contains("hidden answer", StringComparison.Ordinal));

		var unhidden = FoldActions.Unhide(engine.LastTurn!.State, engine.LastTurn.Items, item.Ref!);
		Assert.True(unhidden.Ok, unhidden.Text);
		engine.Commit(unhidden.State!);
		var afterUnhide = engine.Transform(messages, ids, out _);
		Assert.True(item.HasTaggedCache);
		Assert.Contains(afterUnhide, message => RenderedText(message).Contains("hidden answer", StringComparison.Ordinal));
	}

	[Fact]
	public void CoveredMessageReleasesTaggedCacheAndUncoverRestoresIt()
	{
		var session = SessionManager.InMemory(_root);
		session.AppendMessage(User("opening"));
		var assistantId = session.AppendMessage(Assistant("covered answer"));
		session.AppendMessage(User("question"));
		var engine = Engine(session, Config());
		var (messages, ids) = Projection(session);

		_ = engine.Transform(messages, ids, out _);
		var turn = engine.LastTurn!;
		var item = turn.Items.Single(static candidate => candidate.Message is AssistantMessage);
		Assert.True(item.HasTaggedCache);

		var block = new FoldBlock
		{
			BlockId = "b1",
			RunId = "r1",
			Tier = FoldTier.Tier1,
			Summary = "summary",
			DirectMessageIds = [assistantId],
			EffectiveMessageIds = [assistantId],
			StartRef = item.Ref,
			EndRef = item.Ref,
		};
		turn.State.Blocks.Add(block);
		_ = engine.Transform(messages, ids, out _);
		Assert.False(item.HasTaggedCache);
		Assert.DoesNotContain(engine.LastTurn!.View, candidate => ReferenceEquals(candidate, item));

		turn.State.Blocks.Remove(block);
		var afterUncover = engine.Transform(messages, ids, out _);
		Assert.True(item.HasTaggedCache);
		Assert.Contains(engine.LastTurn!.View, candidate => ReferenceEquals(candidate, item));
		Assert.Contains(afterUncover, message => RenderedText(message).Contains("covered answer", StringComparison.Ordinal));
	}

	[Fact]
	public void TruncatedOriginalReleasesTaggedCache()
	{
		var text = new string('t', 4_050);
		var item = new FoldItem
		{
			Id = "e1",
			Ref = "m00001",
			Message = Assistant(text),
			Kind = FoldKind.Text,
			Tokens = 2_000,
			Index = 0,
		};
		_ = item.Tagged(item.Ref!, item.Tokens, FoldText.TypeName(item));
		Assert.True(item.HasTaggedCache);
		var config = Config() with { ModelContextLimit = 2_000, TruncateThreshold = 0.5, PreserveRecentMessages = 0 };

		var truncated = FoldActions.Truncate([item], config, tokenCount: 1_500, new HashSet<string>());

		Assert.NotSame(item, truncated[0]);
		Assert.False(item.HasTaggedCache);
		Assert.Contains(FoldActions.TruncationMarker, truncated[0].Text, StringComparison.Ordinal);
	}
}

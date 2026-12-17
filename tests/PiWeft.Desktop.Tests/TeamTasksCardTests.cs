using Aprillz.MewUI.Controls;
using PiWeft.Agent;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Subagents;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

/// 输入区上方的团队任务条：任务标题、状态与 owner。
[Collection("mewui-controls")]
public sealed class TeamTasksCardTests : IDisposable
{
	private readonly string _root = Path.Combine(
		Path.GetTempPath(),
		"piweft-team-card-" + Guid.NewGuid().ToString("N")[..8]);

	public TeamTasksCardTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Fact]
	public void CardListsTasksWithStatusAndOwner()
	{
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "结论。"),
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});

		var board = new TeamBoard(session, static name => name is "lead" or "worker-1");
		Assert.True(board.Create("lead", "写登录流程", "改 Auth.cs 并跑测试。", null, ["src/Auth.cs"]).Ok);
		var task = Assert.Single(board.Tasks);
		Assert.True(board.Update("worker-1", task.Id, task.Revision, "claim").Ok);
		Assert.True(board.Create("lead", "补回归测试", "加一个失败用例。", null, null).Ok);

		var card = new TeamTasksCard();
		card.Render(board);
		ConversationPerformanceTests.Layout(card.View, 800, 600);

		try
		{
			Assert.True(card.IsShown);
			var blocks = Find<TextBlock>(card.View).ToArray();
			Assert.Contains(blocks, block => block.Text == "写登录流程");
			Assert.Contains(blocks, block => block.Text == "补回归测试");
			Assert.Contains(blocks, block => block.Text.Contains("进行中 · worker-1", StringComparison.Ordinal));
			Assert.Contains(blocks, block => block.Text.Contains("待领取 · 待领取", StringComparison.Ordinal));

			card.ToggleForTests("task-1");
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			var expanded = Find<TextBlock>(card.View).ToArray();
			Assert.Contains(expanded, block => block.Text.Contains("改 Auth.cs", StringComparison.Ordinal));
			Assert.Contains(expanded, block => block.Text.Contains(Strings.TeamTaskRevision(2), StringComparison.Ordinal));
			Assert.Contains(expanded, block => block.Text.Contains(Strings.TeamTaskWriteScopes("src/Auth.cs"), StringComparison.Ordinal));
			Assert.Contains(expanded, block => block.Text == Strings.TeamTaskCopy);

			card.FilterOwnerForTests("worker-1");
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			var filtered = Find<TextBlock>(card.View).ToArray();
			Assert.Contains(filtered, block => block.Text == "写登录流程");
			Assert.DoesNotContain(filtered, block => block.Text == "补回归测试");

			card.FilterOwnerForTests("nobody");
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			Assert.Contains(
				Find<TextBlock>(card.View),
				block => block.Text == Strings.TeamTasksOwnerEmpty("nobody"));

			card.FilterOwnerForTests(null);
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			Assert.Contains(Find<TextBlock>(card.View), block => block.Text == "补回归测试");
		}
		finally
		{
			UiLifetime.Release(card.View);
		}
	}

	[Fact]
	public void CardHidesWithoutABoardAndShowsAHintForAnEmptyOne()
	{
		var card = new TeamTasksCard();
		card.Render(null);
		Assert.False(card.IsShown);

		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "结论。"),
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});
		// 开了 Team 但还没建任务：露一句话，否则用户看不出这一节存在。
		card.Render(new TeamBoard(session, static _ => true));
		Assert.True(card.IsShown);
		Assert.Contains(Find<TextBlock>(card.View), block => block.Text == Strings.TeamTasksEmpty);
	}

	[Fact]
	public void CardOffersTheSwitchWhenTheBoardIsOff()
	{
		var card = new TeamTasksCard();
		var toggled = new List<bool>();
		card.Render(null, toggle: toggled.Add);
		ConversationPerformanceTests.Layout(card.View, 800, 600);
		try
		{
			Assert.True(card.IsShown);
			Assert.Contains(Find<TextBlock>(card.View), block => block.Text == Strings.TeamTasksDisabled);
			var toggleSwitch = Assert.Single(Find<ToggleSwitch>(card.View));
			Assert.False(toggleSwitch.IsChecked);
			toggleSwitch.IsChecked = true;
			Assert.Equal([true], toggled);
		}
		finally
		{
			UiLifetime.Release(card.View);
		}
	}

	[Fact]
	public void CardShowsTheSwitchAsCheckedWhenTheBoardIsOn()
	{
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "结论。"),
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});

		var board = new TeamBoard(session, static name => name is "lead" or "worker-1");
		Assert.True(board.Create("lead", "写登录流程", "改 Auth.cs 并跑测试。", null, null).Ok);
		var card = new TeamTasksCard();
		card.Render(board, toggle: static _ => { });
		ConversationPerformanceTests.Layout(card.View, 800, 600);
		try
		{
			Assert.True(card.IsShown);
			Assert.True(Assert.Single(Find<ToggleSwitch>(card.View)).IsChecked);

			// 展开任务会内部重绘，开关回调不能在这一步丢掉。
			card.ToggleForTests("task-1");
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			Assert.True(Assert.Single(Find<ToggleSwitch>(card.View)).IsChecked);
		}
		finally
		{
			UiLifetime.Release(card.View);
		}
	}

	[Fact]
	public void CardShowsWriteScopeOverlapOfARunningTask()
	{
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "结论。"),
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
		});

		var board = new TeamBoard(session, static name => name is "lead" or "worker-1");
		Assert.True(board.Create("lead", "改 Auth.cs", "改 Auth.cs。", null, ["src/Auth"]).Ok);
		var running = board.Tasks[0];
		Assert.True(board.Update("worker-1", running.Id, running.Revision, "claim").Ok);
		Assert.True(board.Create("lead", "补测试", "加用例。", null, ["src/Auth/Login"]).Ok);

		var card = new TeamTasksCard();
		card.Render(board);
		ConversationPerformanceTests.Layout(card.View, 800, 600);
		try
		{
			card.ToggleForTests("task-2");
			ConversationPerformanceTests.Layout(card.View, 800, 600);
			Assert.Contains(
				Find<TextBlock>(card.View),
				block => block.Text.Contains(Strings.TeamTaskOverlaps("task-1"), StringComparison.Ordinal));
		}
		finally
		{
			UiLifetime.Release(card.View);
		}
	}
}

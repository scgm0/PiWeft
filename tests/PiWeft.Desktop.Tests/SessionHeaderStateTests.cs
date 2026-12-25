using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.Agent;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Settings;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class SessionHeaderStateTests
{
	private const double Width = 960;
	private const double Height = 720;

	[Fact]
	public void ChatAndBranchToggleShowsTheActiveView()
	{
		using var session = ConversationPerformanceTests.CreateSession(1);
		using var tab = new SessionTab(session, [session.Model], "history");
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		var chat = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.ViewChat);
		var branch = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.ViewBranches);

		Assert.Equal(AppStyles.SelectedButton, chat.StyleName);
		Assert.Equal(AppStyles.GhostButton, branch.StyleName);

		ImagePreviewTests.Click(branch);
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		Assert.Equal(AppStyles.GhostButton, chat.StyleName);
		Assert.Equal(AppStyles.SelectedButton, branch.StyleName);
	}

	[Fact]
	public async Task LongMultilineErrorStaysOneLineInTheHeaderStatus()
	{
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		var html = "<!DOCTYPE html>\n<html lang=\"en-US\">\n<head>\n<title>open-design.ai | 524: A timeout occurred</title>\n" +
			string.Concat(Enumerable.Repeat("<div class=\"cf-error-details\"><span class=\"code-label\">Error code 524</span></div>\n", 40));
		var error = "Responses request failed (524): " + html[..2000];
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			Settings = new CodingAgentSettings { Retry = new RetryPolicy(MaxRetries: 1, BaseDelayMs: 1) },
			StreamFn = (streamModel, _, _) => FakeStreams.Error(streamModel, error),
		});
		using var tab = new SessionTab(session, [model], "error-status");
		tab.SetExtensionText("hi");
		tab.SendFromShortcut();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
		for (var attempt = 0; attempt < 200 && tab.Chat.Error is null; attempt++) await Task.Delay(10);
		tab.RenderForTests();
		ConversationPerformanceTests.Layout(tab.View, Width, Height);

		Assert.NotNull(tab.Chat.Error);
		var status = Find<TextBlock>(tab.View).Single(block =>
			block.Text is { } text && text.StartsWith($"{model.Provider} / {model.Id}", StringComparison.Ordinal));
		Assert.Contains(Strings.RoleError, status.Text, StringComparison.Ordinal);
		Assert.DoesNotContain('\n', status.Text);
		Assert.True(status.Text.Length <= 260, $"status text kept {status.Text.Length} chars");
		Assert.True(HoverHints.Text(status) is { } hint && !hint.Contains('\n', StringComparison.Ordinal) && hint.Length <= 260,
			"hover hint must not carry the full error body");
		Assert.True(status.DesiredSize.Height < 40, $"status line took {status.DesiredSize.Height:0.#} DIP");
		Assert.True(tab.TimelineFromTests.Scroll.Bounds.Height > 300,
			$"timeline viewport collapsed to {tab.TimelineFromTests.Scroll.Bounds.Height:0.#} DIP");
		// 标题行被撑高时，右侧动作簇会被拉成贯穿整行的竖排；它们必须留在顶部单行里。
		var retry = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.Retry);
		Assert.True(retry.Bounds.Height < 60, $"retry button stretched to {retry.Bounds.Height:0.#} DIP");
		Assert.True(retry.Bounds.Y < 100, $"retry button drifted to y={retry.Bounds.Y:0.#}");
	}

	[Fact]
	public void NarrowChatShortensTheModelNameplateInsteadOfWrappingTheToolbar()
	{
		using var session = ConversationPerformanceTests.CreateSession(1);
		using var tab = new SessionTab(session, [session.Model], "history");
		var label = Assert.IsType<TextBlock>(tab.ModelButtonForTests.Content);

		ConversationPerformanceTests.Layout(tab.View, 520, Height);
		Assert.Equal(session.Model.Name, label.Text);

		ConversationPerformanceTests.Layout(tab.View, Width, Height);
		Assert.Equal($"{session.Model.Provider}/{session.Model.Name}", label.Text);
	}
}

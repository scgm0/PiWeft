using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ComposerQueueTests
{
	[Fact]
	public async Task RunningComposerExposesSendMenuAndQueuesTheDraft()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "final", gate.Task),
		});
		using var tab = new SessionTab(session, [model], "queue");
		tab.SetExtensionText("first");
		tab.SendFromShortcut();
		ConversationPerformanceTests.Layout(tab.View);
		var sendMenu = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.SendOptions);
		Assert.True(sendMenu.IsVisible);
		await WaitForAsync(() => tab.ChatStreaming);

		tab.SetExtensionText("调整一下方向");
		tab.QueueDraft(steer: true);
		var (steering, followUp) = session.PendingQueues();
		Assert.Single(steering);
		Assert.Empty(followUp);

		gate.SetResult();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
	}

	[Fact]
	public async Task AbortFromSendButtonStopsTheRunAndAllowsTheNextMessage()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		var calls = 0;
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => Interlocked.Increment(ref calls) == 1
				? FakeStreams.Text(streamModel, "first", gate.Task)
				: FakeStreams.Text(streamModel, "second"),
		});
		using var tab = new SessionTab(session, [model], "abort");

		tab.SetExtensionText("first");
		tab.SendFromShortcut();
		await WaitForAsync(() => tab.ChatStreaming && Volatile.Read(ref calls) > 0);

		// 运行中同一个发送键变成中断；按一次必须把界面收回可发送状态。
		tab.SendFromShortcut();
		await WaitForAsync(() => !tab.IsStreaming);
		gate.SetResult();

		tab.SetExtensionText("second");
		tab.SendFromShortcut();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.False(tab.IsStreaming);
		Assert.Equal("second", tab.Session.Session.LastAssistantText());

		// 中断的那次也要以 aborted 条目落盘，不能只停在内存里的半截流。
		Assert.Contains(tab.Session.Session.Entries, entry =>
			entry is SessionMessageEntry { Message: AssistantMessage { StopReason: StopReason.Aborted } });
	}

	[Fact]
	public async Task QueueRowCanSwitchDeliveryAndPromoteToFront()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "final", gate.Task),
		});
		using var tab = new SessionTab(session, [model], "queue-actions");
		tab.SetExtensionText("start");
		tab.SendFromShortcut();
		await WaitForAsync(() => tab.ChatStreaming && session.IsRunning);

		tab.SetExtensionText("甲");
		tab.QueueDraft(steer: false);
		tab.SetExtensionText("乙");
		tab.QueueDraft(steer: false);
		var queued = tab.Chat.QueuedMessages();
		Assert.Equal(["甲", "乙"], queued.Select(item => item.Text));
		tab.RefreshQueueForTests(queued);
		ConversationPerformanceTests.Layout(tab.View);

		var toSteer = Find<Button>(tab.View)
			.Where(button => HoverHints.Text(button) == Strings.QueuedSwitchToSteer).ToArray();
		Assert.Equal(2, toSteer.Length);
		ImagePreviewTests.Click(toSteer[0]);
		var afterSwitch = session.PendingQueues();
		Assert.Equal(["甲"], afterSwitch.Steering.Select(message => TextOf(message)));
		Assert.Equal(["乙"], afterSwitch.FollowUp.Select(message => TextOf(message)));

		tab.SetExtensionText("丙");
		tab.QueueDraft(steer: true);
		var rows = tab.Chat.QueuedMessages().Where(item => item.IsUserAuthored).ToArray();
		Assert.Equal(["甲", "丙", "乙"], rows.Select(item => item.Text));
		tab.RefreshQueueForTests(rows);
		ConversationPerformanceTests.Layout(tab.View);

		var sendNow = Find<Button>(tab.View)
			.Where(button => (HoverHints.Text(button) ?? string.Empty).StartsWith(Strings.QueuedSendNow, StringComparison.Ordinal)).ToArray();
		Assert.Equal(3, sendNow.Length);
		ImagePreviewTests.Click(sendNow[1]);
		var afterPromote = session.PendingQueues();
		Assert.Equal(["丙", "甲"], afterPromote.Steering.Select(message => TextOf(message)));
		Assert.Equal(["乙"], afterPromote.FollowUp.Select(message => TextOf(message)));

		gate.SetResult();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
	}

	[Fact]
	public async Task ImmediateSendOnIdleQueuePromptsTheQueuedMessage()
	{
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "reply"),
		});
		using var tab = new SessionTab(session, [model], "queue-idle");
		session.FollowUp(session.PrepareInput("排队的一条"));
		await WaitForAsync(() => tab.Chat.QueuedMessages().Count == 1);
		var queued = tab.Chat.QueuedMessages();
		tab.RefreshQueueForTests(queued);
		ConversationPerformanceTests.Layout(tab.View, 960, 720);

		var sendNow = Find<Button>(tab.View).Single(button =>
			(HoverHints.Text(button) ?? string.Empty).StartsWith(Strings.QueuedSendNow, StringComparison.Ordinal));
		ImagePreviewTests.Click(sendNow);
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.Empty(session.PendingQueues().Steering);
		Assert.Empty(session.PendingQueues().FollowUp);
		Assert.Equal("reply", session.Session.LastAssistantText());
	}


	[Fact]
	public async Task BusySendKeyQueuesDraftAndCtrlEnterSteersWhilePrimaryStaysSend()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "final", gate.Task),
		});
		using var tab = new SessionTab(session, [model], "busy-send");
		tab.SetExtensionText("first");
		tab.SendFromShortcut();
		await WaitForAsync(() => tab.ChatStreaming && session.IsRunning);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

		tab.SetExtensionText("下一轮的问题");
		tab.RenderForTests();
		Assert.Equal(Strings.Send, tab.PrimaryLabelForTests);
		Assert.Single(Find<Button>(tab.View), button => HoverHints.Text(button) == Strings.Abort);
		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));
		Assert.Equal(string.Empty, composer.Text);
		Assert.True(tab.IsStreaming);
		var queued = session.PendingQueues();
		Assert.Empty(queued.Steering);
		Assert.Equal("下一轮的问题", TextOf(Assert.Single(queued.FollowUp)));

		tab.SetExtensionText("改成当前回合");
		tab.RenderForTests();
		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.Control));
		Assert.Equal(string.Empty, composer.Text);
		Assert.True(tab.IsStreaming);
		queued = session.PendingQueues();
		Assert.Equal("改成当前回合", TextOf(Assert.Single(queued.Steering)));
		Assert.Equal("下一轮的问题", TextOf(Assert.Single(queued.FollowUp)));

		tab.SetExtensionText("主按钮也可以发送");
		tab.RenderForTests();
		Assert.Equal(Strings.Send, tab.PrimaryLabelForTests);
		ImagePreviewTests.Click(tab.SendButtonForTests);
		Assert.Equal(string.Empty, composer.Text);
		Assert.Equal(2, session.PendingQueues().FollowUp.Count);
		tab.RenderForTests();
		Assert.Equal(Strings.Abort, tab.PrimaryLabelForTests);

		gate.SetResult();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
	}

	[Fact]
	public async Task StopButtonAbortsOnlyTheRunAndKeepsTheDraft()
	{
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var manager = SessionManager.InMemory(Environment.CurrentDirectory);
		var model = FakeStreams.Model();
		using var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = manager.Cwd, Session = manager, Model = model, Tools = [], Skills = [], PromptTemplates = [], Persist = false,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "final", gate.Task),
		});
		using var tab = new SessionTab(session, [model], "busy-stop");
		tab.SetExtensionText("first");
		tab.SendFromShortcut();
		await WaitForAsync(() => tab.ChatStreaming && session.IsRunning);
		var composer = Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

		tab.SetExtensionText("先停一下");
		tab.RenderForTests();
		var stop = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.Abort);
		ImagePreviewTests.Click(stop);
		await WaitForAsync(() => !tab.IsStreaming);
		gate.SetResult();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));

		Assert.Equal("先停一下", composer.Text);
		Assert.Empty(session.PendingQueues().Steering);
		Assert.Empty(session.PendingQueues().FollowUp);
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);

	private static string TextOf(Message message) =>
		message is UserMessage { Content: { } content }
			? content.Blocks is { Count: > 0 } blocks
				? string.Concat(blocks.OfType<TextContent>().Select(block => block.Text))
				: content.Text ?? string.Empty
			: string.Empty;

	private static async Task WaitForAsync(Func<bool> condition)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		while (!condition()) await Task.Delay(20, timeout.Token);
	}
}

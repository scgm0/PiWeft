using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ComposerDraftTests : IDisposable
{
	private static readonly byte[] OnePixelPng = Convert.FromBase64String(
		"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-composer-draft-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");

	public ComposerDraftTests()
	{
		Directory.CreateDirectory(_root);
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", Path.Combine(_root, "agent"));
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private SessionTab Tab(bool vision = true)
	{
		var model = FakeStreams.Model() with { Input = vision ? ["text", "image"] : ["text"] };
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "ok"),
		});
		return new SessionTab(session, [model], "draft");
	}

	private static MultiLineTextBox Composer(SessionTab tab) => Find<MultiLineTextBox>(tab.View).Single();

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);

	private string WriteImage()
	{
		var path = Path.Combine(_root, "photo.png");
		File.WriteAllBytes(path, OnePixelPng);
		return path;
	}

	private static int RemoveAttachmentCount(SessionTab tab) =>
		Find<Button>(tab.View).Count(button => HoverHints.Text(button) == Strings.RemoveAttachment);

	private static async Task WaitForAsync(Func<bool> condition)
	{
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
		while (!condition())
		{
			await Task.Delay(20, timeout.Token);
		}
	}

	[Fact]
	public async Task EnterSendsTheDraft()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		tab.SetComposerTextForTests("hello");

		var enter = new KeyEventArgs(Key.Enter, 0);
		Press(composer, enter);
		Assert.True(enter.Handled);
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Single(tab.Session.Session.BuildProjectedMessages().OfType<UserMessage>());
	}

	[Fact]
	public void ModifiedEnterDoesNotSendTheDraft()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		tab.SetComposerTextForTests("hello");

		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.Alt));
		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.Shift));

		Assert.Empty(tab.Session.Session.BuildSessionContext().Messages);
		Assert.False(tab.IsStreaming);
	}

	[Fact]
	public async Task ConfiguredSendShortcutAppliesToComposerAndWelcomeSurface()
	{
		var original = ShortcutMap.Shared;
		try
		{
			ShortcutMap.Shared = new ShortcutMap(new Dictionary<string, string>
			{
				[ShortcutActions.Send] = "Ctrl+Enter",
			});

			using var tab = Tab();
			var composer = Composer(tab);
			tab.SetComposerTextForTests("改成控制键");

			Press(composer, new KeyEventArgs(Key.Enter, 0));
			Assert.Empty(tab.Session.Session.BuildSessionContext().Messages);
			Assert.False(tab.IsStreaming);

			var ctrl = new KeyEventArgs(Key.Enter, 0, ModifierKeys.Control);
			Press(composer, ctrl);
			Assert.True(ctrl.Handled);
			await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));

			var surface = new WelcomeSurface();
			var submitted = new List<string>();
			surface.Submitted += submitted.Add;
			surface.Input.Text = "欢迎草稿";

			Press(surface.Input, new KeyEventArgs(Key.Enter, 0));
			Assert.Empty(submitted);

			surface.Input.Text = "欢迎草稿";
			var welcomeCtrl = new KeyEventArgs(Key.Enter, 0, ModifierKeys.Control);
			Press(surface.Input, welcomeCtrl);
			Assert.True(welcomeCtrl.Handled);
			Assert.Equal(new[] { "欢迎草稿" }, submitted);
		}
		finally
		{
			ShortcutMap.Shared = original;
		}
	}

	[Fact]
	public void EnterIsIgnoredWhileTheInputMethodIsComposing()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		tab.SetComposerTextForTests("ni");
		var client = Assert.IsAssignableFrom<ITextCompositionClient>(composer);
		client.HandleTextCompositionStart(new TextCompositionEventArgs("ni"));

		Press(composer, new KeyEventArgs(Key.Enter, 0));

		Assert.Empty(tab.Session.Session.BuildSessionContext().Messages);
		client.HandleTextCompositionEnd(new TextCompositionEventArgs("你"));
	}

	[Fact]
	public void WelcomeEnterIsIgnoredWhileComposing()
	{
		var surface = new WelcomeSurface();
		var submitted = new List<string>();
		surface.Submitted += submitted.Add;
		surface.Input.Text = "ni";
		var client = Assert.IsAssignableFrom<ITextCompositionClient>(surface.Input);
		client.HandleTextCompositionStart(new TextCompositionEventArgs("ni"));

		Press(surface.Input, new KeyEventArgs(Key.Enter, 0));

		Assert.Empty(submitted);
		client.HandleTextCompositionEnd(new TextCompositionEventArgs("你"));
	}

	[Fact]
	public async Task CancellingEditRestoresTheDraftAndAttachmentsFromBeforeTheEdit()
	{
		using var tab = Tab();
		tab.SetExtensionText("first question");
		tab.SendFromShortcut();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
		tab.RenderForTests();
		ConversationPerformanceTests.Layout(tab);

		var edit = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.EditAndResend);
		await tab.AddFilesAsync([WriteImage()]);
		tab.SetComposerTextForTests("未发送的草稿");
		Assert.Equal(1, RemoveAttachmentCount(tab));

		ImagePreviewTests.Click(edit);
		Assert.Equal("first question", tab.ComposerText);
		Assert.Equal(0, RemoveAttachmentCount(tab));

		var cancel = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.CancelEdit);
		ImagePreviewTests.Click(cancel);

		Assert.Equal("未发送的草稿", tab.ComposerText);
		Assert.Equal(1, RemoveAttachmentCount(tab));
	}

	[Fact]
	public async Task InterruptBeforeTheSessionAcceptsRestoresTheSentDraftAndAttachments()
	{
		using var tab = Tab();
		await tab.AddFilesAsync([WriteImage()]);
		tab.SetComposerTextForTests("还没发出去");
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		tab.AwaitDirectMcpTools = async cancellationToken =>
		{
			entered.TrySetResult();
			await Task.Delay(Timeout.Infinite, cancellationToken);
		};

		tab.SendFromShortcut();
		await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Equal(string.Empty, tab.ComposerText);
		Assert.Equal(0, RemoveAttachmentCount(tab));

		// 本轮还停在发送前检查点：同一个发送键在这里是中断，草稿还没交给会话。
		tab.SendFromShortcut();
		await WaitForAsync(() => !tab.IsStreaming && tab.ComposerText == "还没发出去");
		await WaitForAsync(() => RemoveAttachmentCount(tab) == 1);

		Assert.Equal(1, RemoveAttachmentCount(tab));
		Assert.Empty(tab.Session.Session.BuildSessionContext().Messages.OfType<UserMessage>());
	}

	[Fact]
	public async Task FailureBeforeAgentStartPutsTheDraftBackFromChatViewModel()
	{
		var model = FakeStreams.Model();
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "ok"),
		});
		using var tab = new SessionTab(session, [model], "draft");
		tab.SetComposerTextForTests("失败后回来");
		session.Dispose();

		tab.SendFromShortcut();
		await tab.PendingSend.WaitAsync(TimeSpan.FromSeconds(5));
		await WaitForAsync(() => tab.ComposerText == "失败后回来");

		Assert.Equal("失败后回来", tab.ComposerText);
		Assert.Contains(Toasts.Recent, item => item.Message.StartsWith(Strings.SendFailed(string.Empty), StringComparison.Ordinal));
	}

	[Fact]
	public async Task DraftTypedDuringSendIsKeptAfterTheOriginalDraftIsRestoredInFront()
	{
		using var tab = Tab();
		tab.SetComposerTextForTests("原稿");
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		tab.AwaitDirectMcpTools = async cancellationToken =>
		{
			entered.TrySetResult();
			await Task.Delay(Timeout.Infinite, cancellationToken);
		};

		tab.SendFromShortcut();
		await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
		tab.SetComposerTextForTests("发送期间新写的");
		tab.RenderForTests();
		// 有新草稿时发送键改投递，中断走独立停止键；停止同样要把原稿放回新草稿前面。
		var stop = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.Abort);
		ImagePreviewTests.Click(stop);
		await WaitForAsync(() => !tab.IsStreaming && tab.ComposerText.StartsWith("原稿", StringComparison.Ordinal));

		Assert.Equal("原稿\n\n发送期间新写的", tab.ComposerText);
	}

	[Fact]
	public async Task FailedWelcomeMessageFallsBackIntoTheSessionComposer()
	{
		var model = FakeStreams.Model();
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root,
			Model = model,
			Session = SessionManager.InMemory(_root),
			Persist = false,
			Skills = [],
			PromptTemplates = [],
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "ok"),
		});
		using var tab = new SessionTab(session, [model], "welcome");
		session.Dispose();

		await tab.SendWelcomeAsync("首条消息");
		await WaitForAsync(() => tab.ComposerText == "首条消息");

		Assert.Equal("首条消息", tab.ComposerText);
	}

	[Fact]
	public void DisposedTabReadsNoDraftState()
	{
		var tab = Tab();
		tab.SetComposerTextForTests("草稿");
		var state = tab.ReadDraftState();
		Assert.NotNull(state);
		Assert.Equal(("草稿".Length > 0 ? tab.DraftKey : string.Empty, "草稿"), state.Value);

		tab.Dispose();

		Assert.Null(tab.ReadDraftState());
	}

	[Fact]
	public void DraftChangedFiresOnEditsAndStaysQuietForRestoredDraft()
	{
		using var tab = Tab();
		var changes = 0;
		tab.DraftChanged += () => changes++;
		tab.SetComposerTextForTests("draft");
		Assert.Equal(1, changes);
		Assert.False(string.IsNullOrEmpty(tab.DraftKey));

		tab.SetComposerTextForTests(string.Empty);
		changes = 0;
		tab.RestorePersistedDraft("from disk");
		Assert.Equal("from disk", tab.ComposerText);
		Assert.Equal(0, changes);

		tab.RestorePersistedDraft("should not overwrite");
		Assert.Equal("from disk", tab.ComposerText);
	}

	[Fact]
	public void WelcomeDraftChangedFiresOnEditsAndStaysQuietForRestoredDraft()
	{
		var surface = new WelcomeSurface();
		var changes = 0;
		surface.DraftChanged += () => changes++;
		surface.Input.Text = "welcome draft";
		Assert.Equal(1, changes);

		surface.ClearDraft();
		Assert.Equal(2, changes);
		Assert.Equal(string.Empty, surface.DraftText);
		changes = 0;
		surface.RestorePersistedDraft("from disk");
		Assert.Equal("from disk", surface.DraftText);
		Assert.Equal(0, changes);

		surface.RestorePersistedDraft("should not overwrite");
		Assert.Equal("from disk", surface.DraftText);
	}

	[Fact]
	public void DraftStoreRoundTripsAndDropsEmptyOversizedAndCorruptEntries()
	{
		var agentDir = Path.Combine(_root, "agent-drafts");
		var store = ComposerDraftStore.Load(agentDir);
		store.Save("a", "hello\nworld");
		store.Save("b", " ");
		Assert.True(File.Exists(ComposerDraftStore.FilePath(agentDir)));
		Assert.False(File.Exists(ComposerDraftStore.FilePath(agentDir) + ".tmp"));

		var loaded = ComposerDraftStore.Load(agentDir);
		Assert.True(loaded.TryGet("a", out var a));
		Assert.Equal("hello\nworld", a);
		Assert.True(loaded.TryGet("b", out var b));
		Assert.Equal(" ", b);

		loaded.Save("a", string.Empty);
		Assert.False(loaded.TryGet("a", out _));
		Assert.True(ComposerDraftStore.Load(agentDir).TryGet("b", out _));

		loaded.Save("big", new string('x', ComposerDraftStore.MaxDraftChars + 1));
		Assert.False(loaded.TryGet("big", out _));
		Assert.False(ComposerDraftStore.Load(agentDir).TryGet("big", out _));

		File.WriteAllText(ComposerDraftStore.FilePath(agentDir), "{broken");
		var corrupt = ComposerDraftStore.Load(agentDir);
		Assert.False(corrupt.TryGet("b", out _));
	}

	[Fact]
	public void DraftStoreSavesABatchAndDeletesOversizedEntries()
	{
		var agentDir = Path.Combine(_root, "agent-batch");
		var store = ComposerDraftStore.Load(agentDir);
		store.Save("old", "keep");
		store.SaveBatch(new Dictionary<string, string>
		{
			["a"] = "one",
			["b"] = "two",
			["old"] = string.Empty,
			["oversized"] = new string('x', ComposerDraftStore.MaxDraftChars + 1),
		});

		Assert.False(File.Exists(ComposerDraftStore.FilePath(agentDir) + ".tmp"));
		var loaded = ComposerDraftStore.Load(agentDir);
		Assert.True(loaded.TryGet("a", out var a));
		Assert.Equal("one", a);
		Assert.True(loaded.TryGet("b", out var b));
		Assert.Equal("two", b);
		Assert.False(loaded.TryGet("old", out _));
		Assert.False(loaded.TryGet("oversized", out _));
	}
}

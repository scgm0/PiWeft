using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ComposerSuggestionTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-suggest-" + Guid.NewGuid().ToString("N"));

	public ComposerSuggestionTests()
	{
		Directory.CreateDirectory(Path.Combine(_root, "src", "Sub"));
		File.WriteAllText(Path.Combine(_root, "README.md"), string.Empty);
		File.WriteAllText(Path.Combine(_root, "src", "Program.cs"), string.Empty);
	}

	public void Dispose()
	{
		try { Directory.Delete(_root, recursive: true); }
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}

	private SessionTab Tab()
	{
		var manager = SessionManager.InMemory(_root);
		var model = FakeStreams.Model();
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root, Session = manager, Model = model,
			StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "ok"),
			Tools = [], Skills = [], PromptTemplates = [], Persist = false,
		});
		return new SessionTab(session, [model], "suggest");
	}

	private static MultiLineTextBox Composer(SessionTab tab) =>
		Find<MultiLineTextBox>(tab.View).Single(text => !text.IsReadOnly);

	private static void Type(MultiLineTextBox composer, string text)
	{
		composer.Text = text;
		composer.Select(text.Length, 0);
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);

	[Fact]
	public void SlashSuggestionsMoveWithArrowKeysAndAcceptWithEnterOrTab()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "/");
		Assert.True(tab.SuggestionPanelOpen);
		Assert.Equal("/plan", tab.SuggestionItemsForTests[0].Title);
		Assert.Equal("/goal", tab.SuggestionItemsForTests[1].Title);

		Press(composer, new KeyEventArgs(Key.Down, 0, ModifierKeys.None));
		Assert.Equal(1, tab.SuggestionSelectedIndexForTests);
		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));
		Assert.Equal("/goal ", composer.Text);
		Assert.False(tab.SuggestionPanelOpen);

		Type(composer, "/p");
		Assert.True(tab.SuggestionPanelOpen);
		Assert.Equal("/plan", tab.SuggestionItemsForTests[0].Title);
		Press(composer, new KeyEventArgs(Key.Tab, 0, ModifierKeys.None));
		Assert.Equal("/plan ", composer.Text);
		Assert.False(tab.SuggestionPanelOpen);
	}

	[Fact]
	public void ExactSlashCommandStillExecutesOnEnter()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "/plan");
		Assert.True(tab.SuggestionPanelOpen);

		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));

		Assert.Equal(string.Empty, composer.Text);
		Assert.True(tab.Session.PlanModeEnabled);
		Assert.False(tab.SuggestionPanelOpen);
	}

	[Fact]
	public void AtFileSuggestionsDrillIntoDirectoriesAndInsertRelativePaths()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "@sr");
		Assert.True(tab.SuggestionPanelOpen);
		Assert.Contains(tab.SuggestionItemsForTests, item => item.Title == "src/");
		Press(composer, new KeyEventArgs(Key.Tab, 0, ModifierKeys.None));
		Assert.Equal("@src/", composer.Text);
		Assert.True(tab.SuggestionPanelOpen);

		Type(composer, "@src/");
		Assert.True(tab.SuggestionPanelOpen);
		Assert.Equal(["src/Sub/", "src/Program.cs"], tab.SuggestionItemsForTests.Select(item => item.Title));
		Press(composer, new KeyEventArgs(Key.Down, 0, ModifierKeys.None));
		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));
		Assert.Equal("@src/Program.cs ", composer.Text);
		Assert.False(tab.SuggestionPanelOpen);
	}

	[Fact]
	public void ClickingAFileSuggestionInsertsItAndKeepsComposerFocused()
	{
		using var tab = Tab();
		var window = new Window().Content(tab.View);
		var composer = Composer(tab);
		Type(composer, "@src/Pro");
		ConversationPerformanceTests.Layout(tab.View);

		var row = Find<Button>(tab.View).Single(button =>
			(HoverHints.Text(button) ?? string.Empty).StartsWith("src/Program.cs", StringComparison.Ordinal));
		ImagePreviewTests.Click(row);

		Assert.Equal("@src/Program.cs ", composer.Text);
		Assert.False(tab.SuggestionPanelOpen);
		Assert.True(composer.IsFocused);
	}

	[Fact]
	public void AtInsideEmailOrUrlDoesNotOpenSuggestions()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "foo@bar");
		Assert.False(tab.SuggestionPanelOpen);

		Type(composer, "https://example.com/pla");
		Assert.False(tab.SuggestionPanelOpen);

		Type(composer, "看，@src/Pro");
		Assert.True(tab.SuggestionPanelOpen);
		Assert.Equal("src/Program.cs", Assert.Single(tab.SuggestionItemsForTests).Title);
	}

	[Fact]
	public void EscapeClosesSuggestionsAndEmptyQueryDeletesTheTrigger()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "/go");
		Assert.True(tab.SuggestionPanelOpen);
		Press(composer, new KeyEventArgs(Key.Escape, 0, ModifierKeys.None));
		Assert.False(tab.SuggestionPanelOpen);
		Assert.Equal("/go", composer.Text);

		Type(composer, "/goal");
		Assert.True(tab.SuggestionPanelOpen);

		Type(composer, "/");
		Assert.True(tab.SuggestionPanelOpen);
		Press(composer, new KeyEventArgs(Key.Escape, 0, ModifierKeys.None));
		Assert.Equal(string.Empty, composer.Text);
		Assert.False(tab.SuggestionPanelOpen);
	}

	[Fact]
	public void EnterOnEmptyQueryAcceptsTheFirstSuggestionInsteadOfSending()
	{
		using var tab = Tab();
		var composer = Composer(tab);
		Type(composer, "/");
		Assert.True(tab.SuggestionPanelOpen);

		Press(composer, new KeyEventArgs(Key.Enter, 0, ModifierKeys.None));

		Assert.Equal("/plan ", composer.Text);
		Assert.False(tab.Session.PlanModeEnabled);
	}
}

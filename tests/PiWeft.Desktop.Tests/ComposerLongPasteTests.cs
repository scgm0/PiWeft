using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Platform;
using Aprillz.MewUI.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ComposerLongPasteTests : IDisposable
{
	private const string EnvAgentDir = "PI_CODING_AGENT_DIR";
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-long-paste-" + Guid.NewGuid().ToString("N"));
	private readonly string _agentDir;
	private readonly string? _previousAgentDir;
	private readonly IClipboardImages? _previousImages = ClipboardImages.Service;

	public ComposerLongPasteTests()
	{
		_agentDir = Path.Combine(_root, "agent");
		Directory.CreateDirectory(_root);
		Directory.CreateDirectory(_agentDir);
		_previousAgentDir = Environment.GetEnvironmentVariable(EnvAgentDir);
		Environment.SetEnvironmentVariable(EnvAgentDir, _agentDir);
	}

	private SessionTab Tab()
	{
		var model = FakeStreams.Model() with { Input = ["text", "image"] };
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root, Model = model, StreamFn = (streamModel, _, _) => FakeStreams.Text(streamModel, "ok"),
			Session = SessionManager.InMemory(_root), Persist = false, Skills = [],
		});
		return new SessionTab(session, [model], "long-paste");
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [args]);

	[Fact]
	public async Task LongClipboardTextIsSavedAsAFileAndReferencedInTheSessionComposer()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		var longText = "第一行\n" + new string('x', ComposerPasteFiles.MaxInlineChars + 10);
		composer.ClipboardService = new FakeTextClipboard(longText);
		ClipboardImages.Service = new FakeClipboardImages();

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.True(key.Handled);
		await tab.PendingPaste;

		var reference = Assert.Single(UserFileReferences.Parse(composer.Text));
		Assert.StartsWith(Path.Combine(_agentDir, "paste-files"), reference.Path);
		Assert.Equal(longText, File.ReadAllText(reference.Path));
		Assert.True(File.Exists(reference.Path));
	}

	[Fact]
	public async Task ShortClipboardTextStillUsesTheNormalPaste()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "prefix ";
		composer.Select(composer.Text.Length, 0);
		composer.ClipboardService = new FakeTextClipboard("hello");
		ClipboardImages.Service = new FakeClipboardImages();

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		await tab.PendingPaste;

		Assert.Equal("prefix hello", composer.Text);
	}

	[Fact]
	public async Task LongClipboardTextBecomesAReferenceOnTheStartSurface()
	{
		var surface = new WelcomeSurface();
		_ = new Window().Content(surface.View);
		var longText = new string('y', ComposerPasteFiles.MaxInlineChars + 10);
		surface.Input.ClipboardService = new FakeTextClipboard(longText);

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(surface.Input, key);
		Assert.True(key.Handled);
		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (!surface.Input.Text.Contains("pasted-", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
		{
			await Task.Delay(20);
		}

		var reference = Assert.Single(UserFileReferences.Parse(surface.Input.Text));
		Assert.StartsWith(Path.Combine(_agentDir, "paste-files"), reference.Path);
		Assert.Equal(longText, File.ReadAllText(reference.Path));
	}

	[Fact]
	public async Task ShortPasteThatPartiallyCoversAChipReplacesTheWholeChip()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "看 @docs/a.cs 完";
		var at = composer.Text.IndexOf("@docs/a.cs", StringComparison.Ordinal);
		composer.Select(at + 3, 2);
		composer.ClipboardService = new FakeTextClipboard("X");
		ClipboardImages.Service = new FakeClipboardImages();

		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;

		Assert.Equal("看 X 完", composer.Text);
		Assert.Empty(UserFileReferences.Parse(composer.Text));
	}

	[Fact]
	public async Task PasteAcrossTwoChipsReplacesBothWholeChips()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "看 @docs/a.cs 和 @docs/b.cs 完";
		var first = composer.Text.IndexOf("@docs/a.cs", StringComparison.Ordinal);
		var second = composer.Text.IndexOf("@docs/b.cs", StringComparison.Ordinal);
		composer.Select(first + 3, second - (first + 3) + 3);
		composer.ClipboardService = new FakeTextClipboard("X");
		ClipboardImages.Service = new FakeClipboardImages();

		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;

		Assert.Equal("看 X 完", composer.Text);
		Assert.Empty(UserFileReferences.Parse(composer.Text));
	}

	[Fact]
	public async Task LongPasteThatPartiallyCoversAChipReplacesTheWholeChip()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "看 @docs/a.cs 完";
		var at = composer.Text.IndexOf("@docs/a.cs", StringComparison.Ordinal);
		composer.Select(at + 3, 2);
		var longText = new string('z', ComposerPasteFiles.MaxInlineChars + 10);
		composer.ClipboardService = new FakeTextClipboard(longText);
		ClipboardImages.Service = new FakeClipboardImages();

		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;

		Assert.DoesNotContain("docs/a.cs", composer.Text, StringComparison.Ordinal);
		Assert.Single(UserFileReferences.Parse(composer.Text));
		Assert.True(File.Exists(UserFileReferences.Parse(composer.Text)[0].Path));
	}

	[Fact]
	public async Task PastingOverAChipOnTheStartSurfaceReplacesTheWholeChip()
	{
		var surface = new WelcomeSurface();
		_ = new Window().Content(surface.View);
		surface.Input.Text = "看 @docs/a.cs 完";
		var at = surface.Input.Text.IndexOf("@docs/a.cs", StringComparison.Ordinal);
		surface.Input.Select(at + 3, 2);
		surface.Input.ClipboardService = new FakeTextClipboard("X");

		Press(surface.Input, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		var deadline = DateTime.UtcNow.AddSeconds(5);
		while (surface.Input.Text.Contains("docs/a.cs", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
		{
			await Task.Delay(20);
		}

		Assert.Equal("看 X 完", surface.Input.Text);
		Assert.Empty(UserFileReferences.Parse(surface.Input.Text));
	}

	[Fact]
	public void FileChipHitTestUsesScrollOffsets()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		var lines = string.Join("\n", Enumerable.Range(0, 60).Select(index => $"line {index}")) + "\n看 @docs/a.cs 完";
		composer.Text = lines;
		ConversationPerformanceTests.Layout(tab.View);
		var at = lines.IndexOf("@docs/a.cs", StringComparison.Ordinal);
		var restore = typeof(MultiLineTextBox).GetMethod("RestoreScrollOffset", BindingFlags.Instance | BindingFlags.NonPublic)!;
		restore.Invoke(composer, [new Point(0, Math.Max(0, composer.ExtentHeight - composer.TextViewportBounds.Height))]);
		ConversationPerformanceTests.Layout(tab.View);

		var line = composer.VisibleTextLines.Single(row =>
			row.LogicalLine.Offset <= at && at < row.LogicalLine.Offset + row.LogicalLine.Length);
		var reference = UserFileReferences.Parse("@docs/a.cs")[0];
		var start = line.MapSourceOffsetToProjected(reference.Start);
		var end = line.MapSourceOffsetToProjected(reference.End);
		var bounds = new List<Rect>();
		line.GetRangeBounds(new TextRange(start, end - start), bounds);
		Assert.NotEmpty(bounds);

		var content = composer.TextViewportBounds;
		var origin = new Point(content.X - composer.Bounds.X, content.Y - composer.Bounds.Y);
		var scroll = composer.ScrollOffset;
		Assert.True(scroll.Y > 0, $"composer scroll should not be zero: {scroll.Y}");
		var point = new Point(
			origin.X + line.DocumentX + bounds[0].X + bounds[0].Width / 2 - scroll.X,
			origin.Y + line.DocumentY + bounds[0].Y + bounds[0].Height / 2 - scroll.Y);
		var hit = UserReferenceRichText.ReferenceAtPoint(composer, point);
		Assert.NotNull(hit);
		Assert.Equal("docs/a.cs", hit.Value);
	}

	public void Dispose()
	{
		ClipboardImages.Service = _previousImages;
		Environment.SetEnvironmentVariable(EnvAgentDir, _previousAgentDir);
		TempDirectory.Delete(_root);
	}

	private sealed class FakeTextClipboard(string text) : IClipboardService
	{
		public bool TrySetText(string text) => true;

		public bool TryGetText(out string text)
		{
			text = string.Empty;
			return false;
		}

		public ValueTask<string?> GetTextAsync(CancellationToken cancellationToken = default) => new(text);
	}

	private sealed class FakeClipboardImages : IClipboardImages
	{
		public bool HasImage() => false;

		public Task<IReadOnlyList<ClipboardAttachment>> ReadAsync() =>
			Task.FromResult<IReadOnlyList<ClipboardAttachment>>([]);

		public Task<bool> TrySetImageAsync(string mimeType, byte[] data) => Task.FromResult(false);

		public void Dispose() { }
	}
}

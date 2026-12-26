using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Text;
using PiWeft.Markdown;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class SearchHighlightTests
{
	private static readonly Color Highlight = Color.FromArgb(0x55, 0xFA, 0xCA, 0x4A);

	private static void Pump(UIElement view, double width = 520, double height = 400)
	{
		view.Measure(new Size(width, height));
		view.Arrange(new Rect(0, 0, width, height));
	}

	[Fact]
	public void MatchSpansFindCaseInsensitiveOccurrences()
	{
		var spans = SearchHighlight.MatchSpans("Alpha beta alpha", "ALPHA", Highlight);

		Assert.Equal(2, spans.Count);
		Assert.Equal(new TextRange(0, 5), spans[0].Range);
		Assert.Equal(new TextRange(11, 5), spans[1].Range);
		Assert.All(spans, span => Assert.Equal(Highlight, span.Background));
		Assert.Empty(SearchHighlight.MatchSpans("Alpha", "zzz", Highlight));
		Assert.Empty(SearchHighlight.MatchSpans("Alpha", string.Empty, Highlight));
	}

	[Fact]
	public void ApplyToAttachesOneClassifierAndRemovesItWhenQueryClears()
	{
		using var text = new MultiLineTextBox().Text("Alpha beta alpha");

		SearchHighlight.ApplyTo(text, "alpha");
		var classifier = Assert.Single(text.Extensions.Classifiers.OfType<SearchHighlightClassifier>());
		SearchHighlight.ApplyTo(text, "beta");
		Assert.Single(text.Extensions.Classifiers.OfType<SearchHighlightClassifier>());
		Assert.Equal("beta", classifier.Query);

		SearchHighlight.ApplyTo(text, string.Empty);
		Assert.Empty(text.Extensions.Classifiers);
	}

	[Fact]
	public void MarkdownParagraphPaintsSearchMatchesAndDropsThemAfterQueryChanges()
	{
		var theme = new MarkdownTheme { SearchHighlightBackgroundSelector = _ => Highlight };
		var view = new MarkdownView { FontSize = 14, MarkdownTheme = theme, Source = "hello world hello" };
		Pump(view);
		view.SearchQuery = "hello";
		var paragraph = Assert.IsType<MarkdownParagraphView>(view.GetBlockElement(0));
		var paints = paragraph.PaintsForChunkForTest(0);
		Assert.Contains(paints, span => span.Background == Highlight && span.Range == new TextRange(0, 5));
		Assert.Contains(paints, span => span.Background == Highlight && span.Range == new TextRange(12, 5));

		view.SearchQuery = "world";
		paints = paragraph.PaintsForChunkForTest(0);
		Assert.Contains(paints, span => span.Background == Highlight && span.Range == new TextRange(6, 5));
		Assert.DoesNotContain(paints, span => span.Background == Highlight && span.Range.Start == 0);

		view.SearchQuery = string.Empty;
		Assert.DoesNotContain(paragraph.PaintsForChunkForTest(0), span => span.Background == Highlight);
	}

	[Fact]
	public void MarkdownParagraphSearchQueryBumpsPaintVersionForCacheInvalidation()
	{
		var view = new MarkdownView { FontSize = 14, MarkdownTheme = new MarkdownTheme(), Source = "hello" };
		Pump(view);
		var paragraph = Assert.IsType<MarkdownParagraphView>(view.GetBlockElement(0));
		var version = paragraph.PaintsVersionForTest;
		view.SearchQuery = "hello";
		Assert.True(paragraph.PaintsVersionForTest > version);
		var bumped = paragraph.PaintsVersionForTest;
		view.SearchQuery = "hello";
		Assert.Equal(bumped, paragraph.PaintsVersionForTest);
		view.SearchQuery = string.Empty;
		Assert.True(paragraph.PaintsVersionForTest > bumped);
	}

	[Fact]
	public void MarkdownCodeBlocksFollowTheViewQueryWithAClassifier()
	{
		var theme = new MarkdownTheme { SearchHighlightBackgroundSelector = _ => Highlight };
		var view = new MarkdownView { FontSize = 14, MarkdownTheme = theme, Source = "intro\n\n```csharp\nvar greeting = 1;\n```" };
		Pump(view);
		var code = Assert.IsType<MarkdownCodeBlockView>(view.GetBlockElement(1));
		Assert.Empty(code.TextView.Extensions.Classifiers);

		view.SearchQuery = "greeting";
		Assert.Single(code.TextView.Extensions.Classifiers);
		view.SearchQuery = "";
		Assert.Empty(code.TextView.Extensions.Classifiers);
	}

	[Fact]
	public void SessionSearchHighlightsBodiesAndStepsThroughRows()
	{
		using var session = ConversationPerformanceTests.CreateSession(2);
		using var tab = new SessionTab(session, [session.Model], "search-highlight");
		tab.ToggleSearchFromSmoke();
		tab.SetFilterFromTests("question");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);

		Assert.True(tab.SearchNavigationEnabledForTests);
		var userTexts = Find<MultiLineTextBox>(tab.View)
			.Where(text => text.IsReadOnly && text.Text.Contains("question", StringComparison.OrdinalIgnoreCase))
			.ToArray();
		Assert.NotEmpty(userTexts);
		Assert.All(userTexts, text => Assert.Contains(text.Extensions.Classifiers, classifier => classifier is SearchHighlightClassifier));

		var next = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.SearchNextMatch);
		var prev = Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.SearchPreviousMatch);
		ImagePreviewTests.Click(next);
		Assert.Equal(1, tab.SearchMatchIndexForTests);
		ImagePreviewTests.Click(next);
		Assert.Equal(0, tab.SearchMatchIndexForTests);
		ImagePreviewTests.Click(prev);
		Assert.Equal(1, tab.SearchMatchIndexForTests);

		var query = Find<TextBox>(tab.View).Single();
		Press(query, Key.Enter);
		Assert.Equal(0, tab.SearchMatchIndexForTests);
		Press(query, Key.Enter, ModifierKeys.Shift);
		Assert.Equal(1, tab.SearchMatchIndexForTests);

		tab.SetFilterFromTests("answer");
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		var markdown = Find<MarkdownView>(tab.View).First(markdown => markdown.Source.Contains("answer", StringComparison.Ordinal));
		Assert.Equal("answer", markdown.SearchQuery);
		var paragraph = Find<MarkdownParagraphView>(markdown).First(p => p.Text.Contains("answer", StringComparison.Ordinal));
		Assert.Contains(paragraph.PaintsForChunkForTest(0),
			span => span.Background == SearchHighlight.Background);

		tab.SetFilterFromTests(string.Empty);
		ConversationPerformanceTests.Layout(tab.View, 960, 720);
		Assert.False(tab.SearchNavigationEnabledForTests);
		Assert.All(Find<MultiLineTextBox>(tab.View), text =>
			Assert.DoesNotContain(text.Extensions.Classifiers, classifier => classifier is SearchHighlightClassifier));
	}

	private static void Press(UIElement element, Key key, ModifierKeys modifiers = ModifierKeys.None) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!
			.Invoke(element, [new KeyEventArgs(key, 0, modifiers)]);
}

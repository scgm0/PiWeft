using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Text;
using PiWeft.Markdown;

namespace PiWeft.Desktop;

/// 会话内搜索的命中高亮：给普通文本挂按行匹配的分类器，Markdown 交给控件库按块绘制。
internal static class SearchHighlight
{
	private const byte HighlightAlpha = 0x55;
	private static readonly ConditionalWeakTable<MultiLineTextBox, Attachment> Attached = [];

	internal static Color Background => AppTheme.Warning.WithAlpha(HighlightAlpha);

	/// 遍历可见行内的文本控件并同步查询。空查询会摘掉分类器，避免非搜索状态下的逐行回调开销。
	public static void ApplyToTree(Element? root, string query)
	{
		if (root is null) return;
		if (root is MultiLineTextBox text)
		{
			ApplyTo(text, query);
			return;
		}
		if (root is MarkdownView markdown)
		{
			markdown.SearchQuery = query;
			return;
		}
		if (root is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				ApplyToTree(child, query);
				return true;
			});
		}
	}

	internal static void ApplyTo(MultiLineTextBox text, string query)
	{
		query ??= string.Empty;
		if (query.Length == 0)
		{
			if (Attached.TryGetValue(text, out Attachment? existing))
			{
				existing.Detach();
				Attached.Remove(text);
				text.InvalidateTextView();
			}
			return;
		}

		Attachment attachment;
		if (Attached.TryGetValue(text, out Attachment? found))
		{
			attachment = found;
		}
		else
		{
			attachment = new Attachment(text);
			Attached.Add(text, attachment);
		}

		bool attached = attachment.EnsureAttached();
		bool changed = attachment.Set(query);
		if (attached || changed)
		{
			text.InvalidateTextView();
		}
	}

	internal static List<TextPaintSpan> MatchSpans(ReadOnlySpan<char> text, string query, Color background)
	{
		List<TextPaintSpan> spans = [];
		if (query.Length == 0 || text.IsEmpty || query.Length > text.Length) return spans;
		int start = 0;
		while (start < text.Length)
		{
			int found = text[start..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
			if (found < 0) break;
			int index = start + found;
			spans.Add(new TextPaintSpan(new TextRange(index, query.Length), Background: background));
			start = index + query.Length;
		}
		return spans;
	}

	private sealed class Attachment(MultiLineTextBox text)
	{
		private readonly SearchHighlightClassifier _classifier = new();
		private bool _attached;

		public bool EnsureAttached()
		{
			if (_attached) return false;
			text.Extensions.Classifiers.Add(_classifier);
			_attached = true;
			return true;
		}

		public bool Set(string query)
		{
			bool changed = !string.Equals(_classifier.Query, query, StringComparison.Ordinal);
			_classifier.Query = query;
			return changed;
		}

		public void Detach()
		{
			if (!_attached) return;
			text.Extensions.Classifiers.Remove(_classifier);
			_attached = false;
		}
	}
}

internal sealed class SearchHighlightClassifier : ITextClassifier
{
	public string Query { get; set; } = string.Empty;

	public void Classify(in TextClassificationContext context, IList<TextPaintSpan> output)
	{
		string query = Query;
		ReadOnlySpan<char> text = context.Text.Span;
		if (query.Length == 0 || text.IsEmpty || query.Length > text.Length) return;
		Color background = SearchHighlight.Background;
		int start = 0;
		while (start < text.Length)
		{
			int found = text[start..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
			if (found < 0) break;
			int index = start + found;
			output.Add(new TextPaintSpan(new TextRange(index, query.Length), Background: background));
			start = index + query.Length;
		}
	}
}

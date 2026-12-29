using System.Globalization;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Text;

namespace PiWeft.Markdown;

/// Fenced-code line-number gutter. Each number is its own cached single-line layout in the code
/// view's exact style, drawn at that code line's own top, so a line made taller by a fallback font
/// (CJK, emoji) shifts every number below it by the same amount the code shifts. The gutter is a
/// sibling column of the text view, not part of it: numbers stay put while the code scrolls
/// horizontally. Coordinates are absolute window space, the space every MewUI render draws in.
internal sealed class MarkdownCodeGutter : FrameworkElement
{
	private readonly MultiLineTextBox _code;
	private readonly Func<Theme, Color> _codeBackground;
	private readonly Dictionary<string, ITextLayout> _layouts = [];
	private const double Leading = 10;
	private const double GapToCode = 8;

	public MarkdownCodeGutter(MultiLineTextBox code, Func<Theme, Color> codeBackground)
	{
		_code = code;
		_codeBackground = codeBackground;
		IsHitTestVisible = false;
		VerticalAlignment = VerticalAlignment.Stretch;

		code.DocumentChanged += OnCodeChanged;
		code.LinesChanged += OnCodeChanged;
		code.ScrollOffsetChanged += OnCodeScrolled;
	}

	private void OnCodeChanged(ITextViewHost host)
	{
		// 行数跨过位数边界时列宽要跟着变，其余情况重画即可。
		InvalidateMeasure();
		InvalidateVisual();
	}

	private void OnCodeScrolled(ITextViewHost host) => InvalidateVisual();

	protected override Size MeasureContent(Size availableSize)
	{
		int lines = _code.Document.LineCount;
		if (lines <= 0)
		{
			return default;
		}
		double digits = GetLayout(lines.ToString(CultureInfo.InvariantCulture)).MeasuredSize.Width;
		return new Size(Leading + digits + GapToCode, 0);
	}

	protected override void OnRender(IGraphicsContext context)
	{
		int lines = _code.Document.LineCount;
		if (lines <= 0)
		{
			return;
		}

		Color color = Theme.Palette.WindowText.Lerp(_codeBackground(Theme), 0.55);
		var render = context.Text;
		double scrollY = _code.ScrollOffset.Y;
		var viewport = _code.TextViewportBounds;
		double textTop = viewport.Y;
		double offset = textTop - scrollY;
		double numberRight = Bounds.Right - GapToCode;
		int first = 0;
		// 只画视口附近的行：长代码块滚到中段时不用为整篇每行建布局、发绘制命令。
		// GetLineY 单调递增，二分到第一行顶部进入视口，再退一行覆盖跨视口的超高行。
		var clipped = viewport.Height > 0;
		if (clipped)
		{
			int low = 0;
			int high = lines;
			while (low < high)
			{
				int mid = low + ((high - low) / 2);
				if (offset + _code.GetLineY(mid) < viewport.Y) low = mid + 1;
				else high = mid;
			}
			first = Math.Max(0, low - 1);
		}

		for (int line = first; line < lines; line++)
		{
			double y = offset + _code.GetLineY(line);
			if (clipped && y > viewport.Bottom) break;
			ITextLayout layout = GetLayout((line + 1).ToString(CultureInfo.InvariantCulture));
			render.Draw(layout, new Point(numberRight - layout.MeasuredSize.Width, y),
				new TextDrawOptions(color, Owner: this));
		}
	}

	internal ITextLayout GetLayout(string number)
	{
		if (_layouts.TryGetValue(number, out ITextLayout? layout))
		{
			return layout;
		}

		layout = GetGraphicsFactory().TextEngine.GetOrCreateLayout(new TextLayoutRequest
		{
			Text = number.AsMemory(),
			Dpi = GetDpi(),
			DefaultStyle = new TextRunStyle(_code.FontFamily, _code.FontSize),
		}, TextLayoutCachePolicy.Owner, this);
		_layouts[number] = layout;
		return layout;
	}

	protected override void OnDpiChanged(uint oldDpi, uint newDpi) => _layouts.Clear();

	protected override void OnThemeChanged(Theme oldTheme, Theme newTheme) => InvalidateVisual();

	protected override void OnDispose()
	{
		_code.DocumentChanged -= OnCodeChanged;
		_code.LinesChanged -= OnCodeChanged;
		_code.ScrollOffsetChanged -= OnCodeScrolled;
		_layouts.Clear();
		GetGraphicsFactory().TextEngine.ManagedCache.ReleaseOwner(this);
		base.OnDispose();
	}
}

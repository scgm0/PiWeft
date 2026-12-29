using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 输入区上方的补全候选。标题是采纳后插入的文本/路径，Detail 是一行说明。
internal sealed record ComposerSuggestion(
	string Icon,
	string Title,
	string Detail,
	string Insert,
	string Search,
	bool IsDirectory = false);

/// 输入框上方的候选列表：键盘上下选中、Tab/Enter 采纳，鼠标点行同效。
/// 复用一组行按钮，列表没变就只改选中样式，不重建控件树。
internal sealed class ComposerSuggestionPanel
{
	private const double RowHeight = 32;
	private const double RowSpacing = 1;

	private readonly StackPanel _rows = new();
	private readonly ScrollViewer _scroll;
	private readonly Border _view;
	private readonly List<Button> _buttons = [];
	private IReadOnlyList<ComposerSuggestion> _items = [];
	private Action<ComposerSuggestion>? _pick;
	private int _selected;
	private int _styled = -1;

	public ComposerSuggestionPanel()
	{
		_rows.Spacing(RowSpacing);
		_scroll = new ScrollViewer()
			.Content(_rows)
			.AutoVerticalScroll()
			.NoHorizontalScroll()
			.MaxHeight(232)
			.IsVisible(false);
		var hint = new TextBlock()
			.Text(Strings.ComposerSuggestHint)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.Margin(new Thickness(8, 2, 8, 2));
		_view = new Border()
			.CornerRadius(AppTheme.RadiusSm)
			.BorderThickness(1)
			.Padding(new Thickness(4, 4, 4, 2))
			.Margin(new Thickness(0, 0, 0, 4))
			.Child(new StackPanel().Spacing(0).Children(_scroll, hint))
			.IsVisible(false)
			.WithTheme((theme, border) =>
			{
				var palette = AppTheme.For(theme);
				border.Background = palette.CardBackgroundAlt;
				border.BorderBrush = palette.BorderSubtle;
			});
	}

	public UIElement View => _view;

	public bool IsOpen => _view.IsVisible;

	public IReadOnlyList<ComposerSuggestion> Items => _items;

	public int SelectedIndex => _items.Count == 0 ? -1 : _selected;

	public ComposerSuggestion? Selected =>
		_items.Count == 0 ? null : _items[Math.Clamp(_selected, 0, _items.Count - 1)];

	public void Show(IReadOnlyList<ComposerSuggestion> items, Action<ComposerSuggestion> pick)
	{
		_pick = pick;
		if (items.Count == 0)
		{
			Hide();
			return;
		}

		if (!Same(items))
		{
			_buttons.Clear();
			_rows.Clear();
			foreach (var item in items)
			{
				var row = Row(item);
				_buttons.Add(row);
				_rows.Children(row);
			}

			_selected = 0;
			_styled = -1;
			_scroll.SetScrollOffsets(0, 0);
			_scroll.IsVisible(true);
		}

		_items = items;
		_view.IsVisible(true);
		Select(Math.Min(_selected, _items.Count - 1));
	}

	public void Hide()
	{
		if (!_view.IsVisible && _items.Count == 0) return;
		_view.IsVisible(false);
		_items = [];
		_pick = null;
		_buttons.Clear();
		_rows.Clear();
		_styled = -1;
		_selected = 0;
	}

	public void Select(int index)
	{
		if (_items.Count == 0) return;
		var next = Math.Clamp(index, 0, _items.Count - 1);
		if (next != _styled)
		{
			if (_styled >= 0 && _styled < _buttons.Count)
			{
				_buttons[_styled].StyleName(AppStyles.GhostButton);
			}

			_buttons[next].StyleName(AppStyles.SelectedButton);
			_styled = next;
		}

		_selected = next;
		if (_scroll.ViewportHeight <= 0) return;
		var top = next * (RowHeight + RowSpacing);
		if (top < _scroll.VerticalOffset)
		{
			_scroll.SetScrollOffsets(0, top);
		}
		else if (top + RowHeight > _scroll.VerticalOffset + _scroll.ViewportHeight)
		{
			_scroll.SetScrollOffsets(0, top + RowHeight - _scroll.ViewportHeight);
		}
	}

	public void Move(int delta)
	{
		if (_items.Count == 0) return;
		var next = ((_selected + delta) % _items.Count + _items.Count) % _items.Count;
		Select(next);
	}

	public void Choose(ComposerSuggestion item) => _pick?.Invoke(item);

	private bool Same(IReadOnlyList<ComposerSuggestion> items)
	{
		if (_items.Count != items.Count) return false;
		for (var index = 0; index < items.Count; index++)
		{
			var left = _items[index];
			var right = items[index];
			if (!string.Equals(left.Icon, right.Icon, StringComparison.Ordinal) ||
				!string.Equals(left.Title, right.Title, StringComparison.Ordinal) ||
				!string.Equals(left.Detail, right.Detail, StringComparison.Ordinal) ||
				!string.Equals(left.Insert, right.Insert, StringComparison.Ordinal))
			{
				return false;
			}
		}

		return true;
	}

	private Button Row(ComposerSuggestion item)
	{
		var icon = AppIcons.Icon(item.Icon, AppStyles.RoleSubtle, 14)
			.VerticalAlignment(VerticalAlignment.Center)
			.HorizontalAlignment(HorizontalAlignment.Left);
		var title = new TextBlock()
			.Text(item.Title)
			.FontSize(AppTheme.FontSizeCaption)
			.PrimaryText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center);
		var detail = new TextBlock()
			.Text(item.Detail)
			.FontSize(AppTheme.FontSizeMicro)
			.MutedText()
			.TextTrimming(TextTrimming.CharacterEllipsis)
			.VerticalAlignment(VerticalAlignment.Center)
			.Margin(new Thickness(AppTheme.Space3, 0, 0, 0));
		detail.IsVisible(item.Detail.Length > 0);

		return new Button()
			.Ghost()
			.Height(RowHeight)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0))
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.HoverTip(item.Detail.Length > 0 ? $"{item.Title}\n{item.Detail}" : item.Title)
			.Content(new Grid()
				.Columns(GridLength.Pixels(22), GridLength.Stars(1), GridLength.Auto)
				.Children(icon.Column(0), title.Column(1), detail.Column(2)))
			.OnClick(() => Choose(item));
	}
}

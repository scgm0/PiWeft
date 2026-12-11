using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

public sealed record PaletteCommand(string Title, string Detail, Action Run);

public sealed class CommandPalette
{
	private const double ScrollMaxHeight = 360;
	// 顶/底外边距、内边距、标题与搜索行占掉的高度；小窗里从结果区扣，保住脚注。
	private const double ChromeHeight = 240;

	private const double RowHeight = 54;
	private readonly Func<IReadOnlyList<PaletteCommand>> _commands;
	private readonly TextBox _query;
	private readonly TextBlock _hint = new();
	private readonly StackPanel _results = new();
	private readonly ScrollViewer _scroll;
	private readonly List<Button> _rows = [];
	private readonly TextBlock _count = new();
	private readonly Func<int, int, string>? _countText;
	private readonly string _emptyText;
	private IReadOnlyList<PaletteCommand> _all = [];
	private IReadOnlyList<PaletteCommand> _matches = [];
	private int _selectedIndex;
	private Window? _window;
	private readonly OverlayFade _fade;

	public event Action? Closed;

	public CommandPalette(Func<IReadOnlyList<PaletteCommand>> commands, string? title = null,
		string? placeholder = null, string? emptyText = null, Func<int, int, string>? countText = null)
	{
		_commands = commands;
		_countText = countText;
		_emptyText = emptyText ?? Strings.PaletteNoMatch;
		var prompt = placeholder ?? Strings.PalettePlaceholder;
		// 框架的 Placeholder 聚焦即隐藏，而命令面板打开就聚焦输入框：提示自己画。
		_query = new TextBox().PrimarySelection()
			.StyleName(AppStyles.TextInputLine)
			.CornerRadius(AppTheme.RadiusMd)
			.Height(AppTheme.ControlHeightMd)
			.FontSize(AppTheme.FontSizeCaption)
			.Padding(new Thickness(AppTheme.Space2, 0, AppTheme.Space2, 0))
			.OnTextChanged(value =>
			{
				_hint.IsVisible(value.Length == 0);
				Refresh();
			})
			// 输入法组合串画在输入框里；提示叠在上面会盖住组合文字。
			.OnTextCompositionStart(_ => _hint.IsVisible(false))
			.OnTextCompositionUpdate(_ => _hint.IsVisible(false))
			.OnTextCompositionEnd(_ => _hint.IsVisible(_query!.Text is not { Length: > 0 }))
			.OnKeyDown(key =>
			{
				switch (key.Key)
				{
					case Key.Escape:
						key.Handled = true;
						Hide();
						break;
					case Key.Enter:
						key.Handled = true;
						if (_matches.Count > 0)
						{
							Run(_matches[_selectedIndex]);
						}
						break;
					case Key.Down:
					case Key.Up:
						key.Handled = true;
						Select(_selectedIndex + (key.Key == Key.Down ? 1 : -1));
						break;
				}
			});

		_hint.Text(prompt).FontSize(AppTheme.FontSizeCaption).SubtleText()
			.VerticalAlignment(VerticalAlignment.Center).IsHitTestVisible(false)
			.Margin(new Thickness(AppTheme.Space2 + 2, 0, 0, 0));
		var queryHost = new Grid().Children(_query, _hint);

		_results.Spacing(2);
		_scroll = new ScrollViewer().SmoothScrolling().Content(_results).AutoVerticalScroll().NoHorizontalScroll()
			.AutoHideScrollBars(true).MaxHeight(ScrollMaxHeight);
		// DockPanel 让结果区吃掉剩余高度，矮窗口里脚注与计数行不会被顶出卡片。
		var content = new DockPanel().LastChildFill();
		if (title is not null)
		{
			content.Children(new DockPanel().LastChildFill().Children(
				AppIcons.Button("x", Strings.Cancel, Hide).DockRight(),
				new TextBlock().Text(title).FontSize(AppTheme.FontSizeControl).FontWeight(FontWeight.Bold).PrimaryText())
				.DockTop().Margin(new Thickness(0, 0, 0, AppTheme.Space2)));
		}

		var footer = new StackPanel().Spacing(2).Children(
			new TextBlock().Text(Strings.PaletteHelp).FontSize(AppTheme.FontSizeMicro).SubtleText());
		if (countText is not null)
		{
			footer.Children(_count.FontSize(AppTheme.FontSizeMicro).SubtleText());
		}

		content.Children(queryHost.DockTop().Margin(new Thickness(0, 0, 0, AppTheme.Space2)),
			footer.DockBottom().Margin(new Thickness(0, AppTheme.Space2, 0, 0)),
			_scroll);

		var panel = new Border()
			.StyleName(AppStyles.Card)
			.CornerRadius(AppTheme.RadiusMd)
			.Padding(new Thickness(AppTheme.Space3))
			.Child(content);
		var surface = new PaletteSurface()
			.MaxWidth(560)
			.HorizontalAlignment(HorizontalAlignment.Center)
			.VerticalAlignment(VerticalAlignment.Top)
			.Margin(new Thickness(AppTheme.Space6, 60, AppTheme.Space6, AppTheme.Space6))
			.Content(panel);

		// 单独的遮罩按钮负责空白处关闭，避免 Border 的空白命中穿透到会话内容。
		View = new Grid().IsVisible(false).Children(
			OverlayScrim.Create(Hide),
			surface).OnKeyDown(key =>
			{
				if (key.Key == Key.Escape)
				{
					key.Handled = true;
					Hide();
				}
			});
		_fade = new OverlayFade((FrameworkElement)View);
	}

	public UIElement View { get; }
	public bool IsOpen => View.IsVisible;

	public void Show(UIElement owner)
	{
		if (owner.FindVisualRoot() is not Window window) return;
		if (IsOpen)
		{
			if (_fade.IsClosing) _fade.Reopen();
			_query.Focus();
			return;
		}

		// 结果区跟着窗口高度收缩：小窗里别把脚注和计数行顶出屏幕。
		_scroll.MaxHeight(Math.Clamp(window.ClientSize.Height - ChromeHeight, RowHeight, ScrollMaxHeight));
		// 一次打开只取一次快照，输入每个字符无需重新发现技能或构造命令闭包。
		_all = _commands();
		_query.Text = string.Empty;
		_hint.IsVisible(true);
		Refresh();

		_window = window;
		TransientOverlay.Open(window, View, Hide);
		AppStyles.ApplyTextColors(View);
		View.IsVisible(true);
		_fade.Open();
		_query.Focus();
	}

	public void Hide()
	{
		if (!IsOpen || _fade.IsClosing)
		{
			return;
		}

		_fade.Close(CloseNow);
	}

	private void CloseNow()
	{
		View.IsVisible(false);
		if (_window is { } window)
		{
			TransientOverlay.Remove(window, View);
			_window = null;
		}
		_all = [];
		_matches = [];
		_rows.Clear();
		_results.Clear();
		Closed?.Invoke();
	}

	public void Toggle(UIElement owner)
	{
		if (IsOpen)
		{
			Hide();
		}
		else
		{
			Show(owner);
		}
	}

	private void Run(PaletteCommand command)
	{
		// 淡出这 120ms 里视图还在：回车连按两次不能把命令跑两遍。
		if (_fade.IsClosing) return;
		Hide();
		command.Run();
	}

	public static IReadOnlyList<PaletteCommand> Search(IReadOnlyList<PaletteCommand> commands, string? query)
	{
		var text = query?.Trim() ?? string.Empty;
		if (text.Length == 0)
		{
			return [.. commands.Take(12)];
		}

		var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
		return [.. commands
			.Where(command => words.All(word => command.Title.Contains(word, StringComparison.OrdinalIgnoreCase) ||
				command.Detail.Contains(word, StringComparison.OrdinalIgnoreCase)))
			.OrderByDescending(command => command.Title.StartsWith(text, StringComparison.OrdinalIgnoreCase))
			.ThenBy(static command => command.Title.Length)
			.Take(12)];
	}

	private void Refresh()
	{
		_matches = Search(_all, _query.Text);
		_count.Text(_countText?.Invoke(_matches.Count, _all.Count) ?? string.Empty);
		_selectedIndex = 0;
		_results.Clear();
		_rows.Clear();
		_scroll.SetScrollOffsets(0, 0);
		if (_matches.Count == 0)
		{
			_results.Children(new TextBlock().Text(_emptyText)
				.FontSize(AppTheme.FontSizeCaption).MutedText());
			return;
		}

		foreach (var command in _matches)
		{
			var row = new Button()
				.Height(RowHeight)
				.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
				.HoverTip($"{command.Title}\n{command.Detail}")
				.Content(new StackPanel().Spacing(2).Children(
					new TextBlock().Text(command.Title).FontSize(AppTheme.FontSizeControl).PrimaryText(),
					new TextBlock().Text(command.Detail).FontSize(AppTheme.FontSizeMicro).SubtleText()))
				.OnClick(() => Run(command));
			_rows.Add(row);
			_results.Children(row);
		}

		Select(0);
	}

	private sealed class PaletteSurface : ContentControl
	{
		protected override Size MeasureContent(Size availableSize)
		{
			var width = Math.Min(560, availableSize.Width);
			var measured = base.MeasureContent(new Size(width, availableSize.Height));
			return new Size(width, measured.Height);
		}
	}

	private void Select(int index)
	{
		if (_matches.Count == 0)
		{
			return;
		}

		_selectedIndex = Math.Clamp(index, 0, _matches.Count - 1);
		for (var position = 0; position < _rows.Count; position++)
		{
			_rows[position].StyleName(position == _selectedIndex ? AppStyles.SelectedButton : AppStyles.GhostButton);
		}

		var top = _selectedIndex * (RowHeight + 2);
		if (top < _scroll.VerticalOffset)
		{
			_scroll.SetScrollOffsets(0, top);
		}
		else if (top + RowHeight > _scroll.VerticalOffset + _scroll.ViewportHeight)
		{
			_scroll.SetScrollOffsets(0, top + RowHeight - _scroll.ViewportHeight);
		}
	}
}

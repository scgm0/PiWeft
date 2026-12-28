using System.Globalization;
using System.Text.RegularExpressions;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// D-05：右侧面板的「检查点」分段。列出 <c>refs/pi-checkpoints</c> 下的工作区快照，
/// 每个快照可以展开成相对当前工作区的统一 diff，或回写工作区（不动分支与索引）。
/// 与 PiDeck 的 rewind 面板同一件事，范围收窄到文件：会话跳转仍走分支树 / fork，
/// 不把两种回退混在一个按钮里。恢复前先自动打一个 <c>before-restore</c> 快照，
/// 手滑一次还能退回来。
public sealed class CheckpointsView
{
	private readonly Func<string> _cwd;
	private readonly StackPanel _rows = new();
	private readonly List<CheckpointRow> _rowState = [];

	/// 截图脚本可能在异步列表落地前就请求展开第一条。
	private bool _expandFirstAfterLoad;
	private readonly PanelEmptyState _empty = new("git-branch");
	private readonly TextBlock _count = new();
	private readonly ScrollViewer _scroll;

	private int _generation;
	private bool _disposed;

	private bool _restoring;
	private bool _creating;

	public CheckpointsView(Func<string> cwd)
	{
		_cwd = cwd;
		_rows.Spacing(AppTheme.Space2);

		_count.FontSize(AppTheme.FontSizeMicro).SubtleText().VerticalAlignment(VerticalAlignment.Center);

		var toolbar = new DockPanel()
			.LastChildFill()
			.Children(
				new StackPanel()
					.Orientation(Orientation.Horizontal)
					.Spacing(2)
					.Children(
						AppIcons.Button("plus", Strings.CreateCheckpoint, () => _ = CreateAsync()),
						AppIcons.Button("refresh-cw", Strings.CheckpointRefresh, Refresh))
					.DockRight(),
				new StackPanel()
					.Orientation(Orientation.Horizontal)
					.Spacing(AppTheme.Space2)
					.VerticalAlignment(VerticalAlignment.Center)
					.Children(
						new TextBlock().Text(Strings.Checkpoints).FontSize(AppTheme.FontSizeControl)
							.FontWeight(FontWeight.SemiBold).PrimaryText(),
						_count));

		_scroll = new ScrollViewer()
			.SmoothScrolling()
			.Content(new StackPanel()
				.Spacing(AppTheme.Space2)
				.Padding(new Thickness(AppTheme.Space3, 0, AppTheme.Space3, AppTheme.Space3))
				.Children(_empty.View, _rows))
			.AutoVerticalScroll()
			.NoHorizontalScroll();

		// 提示条、工具栏与列表是同一列的三段：原来的写法把提示塞进一个临时 Border，
		// 再次调用 Child(_scroll) 时被整个替换掉，Hint 从来没有显示过。
		var hint = new Border()
			.Margin(new Thickness(AppTheme.Space3, 0, AppTheme.Space3, AppTheme.Space2))
			.Child(new TextBlock()
				.Text(Strings.CheckpointHint)
				.FontSize(AppTheme.FontSizeMicro)
				.MutedText()
				.TextWrapping(TextWrapping.Wrap))
			.DockTop();

		View = new Border()
			.Child(new DockPanel()
				.LastChildFill()
				.Children(
					new Border()
						.Margin(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
						.Child(toolbar)
						.DockTop(),
					hint,
					_scroll));

		Refresh();
	}

	public UIElement View { get; }

	/// 恢复/创建快照期间不能释放视图，否则操作结果和后续刷新会落到已释放控件上。
	internal bool HasPendingWork => _restoring || _creating;

	/// 面板释放视图后让在途刷新与摘要结果失效。
	internal void Dispose()
	{
		_disposed = true;
		_generation++;
	}

	public void Refresh()
	{
		if (_disposed)
		{
			return;
		}

		var generation = ++_generation;
		_rows.Clear();
		_count.Text(string.Empty);

		var cwd = _cwd();
		if (!Directory.Exists(cwd))
		{
			SetEmpty(Strings.NoSuchDirectory(cwd));
			return;
		}

		// `git status` + `for-each-ref` are external processes and can be slow on large
		// repositories. Never run them while the panel is being opened on the UI thread.
		if (!Application.IsRunning || Application.Current.Dispatcher is not { } dispatcher)
		{
			ApplyRefresh(cwd, generation, LoadRefresh(cwd));
			return;
		}

		_ = RefreshAsync(cwd, generation, dispatcher);
	}

	private sealed record RefreshData(GitStatus Status, IReadOnlyList<Checkpoint>? Checkpoints);

	private static RefreshData LoadRefresh(string cwd)
	{
		var status = GitStatusReader.Read(cwd, TimeSpan.FromSeconds(5));
		return new RefreshData(status, status.IsRepository ? Checkpoints.List(cwd) : null);
	}

	private async Task RefreshAsync(string cwd, int generation, IDispatcher dispatcher)
	{
		var data = await Task.Run(() => LoadRefresh(cwd)).ConfigureAwait(false);
		void Complete()
		{
			if (_disposed || _generation != generation)
			{
				return;
			}

			ApplyRefresh(cwd, generation, data);
		}

		if (dispatcher.IsOnUIThread) Complete();
		else dispatcher.BeginInvoke(Complete);
	}

	private void ApplyRefresh(string cwd, int generation, RefreshData data)
	{
		if (_disposed)
		{
			return;
		}

		if (!data.Status.IsRepository)
		{
			SetEmpty(string.Equals(data.Status.Error, Strings.GitUnavailable, StringComparison.Ordinal)
				? Strings.GitUnavailable
				: Strings.CheckpointNotRepository);
			return;
		}

		var checkpoints = data.Checkpoints ?? [];
		if (checkpoints.Count == 0)
		{
			SetEmpty(Strings.CheckpointEmpty);
			return;
		}

		_empty.Hide();
		_count.Text(Strings.CheckpointCount(checkpoints.Count));

		_rowState.Clear();
		foreach (var checkpoint in checkpoints)
		{
			var row = CreateRow(checkpoint);
			_rowState.Add(row);
			_rows.Children(row.Root);
		}

		// 列表是异步建的：截图脚本请求展开时行可能还不存在，这里补上那一次。
		if (_expandFirstAfterLoad)
		{
			_expandFirstAfterLoad = false;
			_ = ToggleDiffAsync(_rowState[0]);
		}

		_ = LoadSummariesAsync(cwd, _rowState, generation);
	}

	public void ApplyTheme() => AppStyles.ApplyTextColors((Element)View);

	public void ReportForSmoke()
	{
		var labels = _rows.Children.Count;
		var first = _rowState.FirstOrDefault();
		Console.WriteLine(
			$"PiWeft: checkpoints rows={labels} count=\"{_count.Text}\" " +
			$"first-summary=\"{first?.Summary.Text ?? string.Empty}\" " +
			$"diff-visible={(first?.DiffHost.IsVisible == true)} diff-lines={first?.DiffLines ?? 0}");
	}

	public void ExpandFirstDiffForSmoke()
	{
		if (_rowState.FirstOrDefault() is { } first)
		{
			_ = ToggleDiffAsync(first);
			return;
		}

		_expandFirstAfterLoad = true;
	}

	private void SetEmpty(string message)
	{
		_empty.Show(message);
		_count.Text(string.Empty);
	}

	private CheckpointRow CreateRow(Checkpoint checkpoint)
	{
		var title = new TextBlock()
			.Text(DescribeLabel(checkpoint.Label))
			.FontSize(AppTheme.FontSizeCaption)
			.TextWrapping(TextWrapping.NoWrap)
			.TextTrimming(TextTrimming.CharacterEllipsis);
		if (checkpoint.Label.Length > 0)
		{
			title.PrimaryText();
		}
		else
		{
			title.MutedText();
		}

		var time = new TextBlock()
			.Text(GitHistoryReader.RelativeTime(checkpoint.Created, DateTimeOffset.Now))
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.VerticalAlignment(VerticalAlignment.Center)
			.HoverTip(checkpoint.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));

		var summary = new TextBlock()
			.Text(Strings.CheckpointLoading)
			.FontSize(AppTheme.FontSizeMicro)
			.SubtleText()
			.TextWrapping(TextWrapping.NoWrap)
			.TextTrimming(TextTrimming.CharacterEllipsis);

		var diffHost = new Border()
			.Margin(new Thickness(0, AppTheme.Space2, 0, 0))
			.IsVisible(false);

		var row = new CheckpointRow(checkpoint, summary, diffHost);

		// 差异按需加载：一个几十行的补丁不值得在打开面板时就为每个快照各跑一次 git。
		var diffButton = AppIcons.Button("file-diff", Strings.CheckpointDiff, () => _ = ToggleDiffAsync(row));
		var restoreButton = AppIcons.Button("rotate-ccw", Strings.RestoreCheckpoint, () => _ = RestoreAsync(row));

		var header = new DockPanel()
			.LastChildFill()
			.Children(
				new StackPanel()
					.Orientation(Orientation.Horizontal)
					.Spacing(2)
					.Children(restoreButton, diffButton)
					.DockRight(),
				new StackPanel()
					.Spacing(1)
					.Children(
						new StackPanel()
							.Orientation(Orientation.Horizontal)
							.Spacing(AppTheme.Space2)
							.Children(title, time),
						summary));

		var body = new StackPanel()
			.Spacing(0)
			.Children(header, diffHost);

		row.Root = new Border()
			.StyleName(AppStyles.Panel)
			.WithTheme((theme, border) => border.BorderBrush = AppTheme.For(theme).Border)
			.BorderThickness(1)
			.CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space2, AppTheme.Space2, AppTheme.Space2, AppTheme.Space2))
			.Child(body);

		return row;
	}

	private async Task LoadSummariesAsync(string cwd, List<CheckpointRow> rows, int generation)
	{
		await Task.Run(() =>
		{
			foreach (var row in rows)
			{
				if (Volatile.Read(ref _generation) != generation)
				{
					return;
				}

				var (summary, error) = Checkpoints.ShortStat(cwd, row.Checkpoint.Sha);
				Dispatch(() =>
				{
					if (_disposed || Volatile.Read(ref _generation) != generation)
					{
						return;
					}

					row.Summary.Text(error is { Length: > 0 }
						? Strings.CheckpointStatFailed
						: summary.Length == 0
							? Strings.CheckpointUnchanged
							: DescribeStat(summary));
				});
			}
		}).ConfigureAwait(false);
	}

	private async Task ToggleDiffAsync(CheckpointRow row)
	{
		if (_disposed)
		{
			return;
		}

		if (row.DiffHost.IsVisible)
		{
			row.DiffHost.IsVisible(false).Child(null);
			row.DiffLoaded = false;
			return;
		}

		if (row.DiffLoaded)
		{
			row.DiffHost.IsVisible(true);
			return;
		}

		var generation = _generation;
		row.DiffHost.IsVisible(true).Child(new TextBlock()
			.Text(Strings.CheckpointLoading)
			.FontSize(AppTheme.FontSizeMicro).MutedText());

		var cwd = _cwd();
		var (stat, error) = await Task.Run(() => Checkpoints.Stat(cwd, row.Checkpoint.Sha)).ConfigureAwait(false);
		Dispatch(() =>
		{
			if (_disposed || generation != _generation)
			{
				return;
			}

			if (error is { Length: > 0 })
			{
				row.DiffHost.Child(new TextBlock()
					.Text(Strings.CheckpointDiffFailed(error))
					.FontSize(AppTheme.FontSizeMicro).MutedText().TextWrapping(TextWrapping.Wrap));
				return;
			}

			if (stat.Length == 0)
			{
				row.DiffHost.Child(new TextBlock()
					.Text(Strings.CheckpointUnchanged)
					.FontSize(AppTheme.FontSizeMicro).MutedText());
				row.DiffLoaded = true;
				return;
			}

			row.DiffHost.Child(BuildStatPreview(row, stat));
			row.DiffLines = stat.Length == 0 ? 0 : stat.Split('\n').Length;
			row.DiffLoaded = true;
		});
	}

	/// 变更概览：固定 180 DIP 的虚拟化行列表（内部滚动由 ItemsControl 自己持有），
	/// 不把整份 stat 撑进回滚列表。这里不用手写的 ScrollViewer：MewUI 的嵌套平滑滚动
	/// 会把滚轮判给外层，表现为「有滚动条但滚不动」；ItemsControl 的滚动路径与文件列表一致，
	/// 是已经验证可用的。
	private UIElement BuildStatPreview(CheckpointRow row, string stat)
	{
		var lines = stat.Split('\n');
		var list = new ItemsControl()
			.ItemsLayout(new RowsLayout { ItemHeight = 16 })
			.Height(180)
			.ItemsSource(ItemsView.Create(lines, static _ => string.Empty))
			.ItemPadding(Thickness.Zero)
			.BorderThickness(0)
			.Background(AppTheme.Transparent)
			.Padding(Thickness.Zero)
			.SmoothScrolling();
		list.ItemTemplate = new DelegateTemplate<string>(
			_ => new TextBlock()
				.FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeMicro)
				.MutedText()
				.TextWrapping(TextWrapping.NoWrap)
				.TextTrimming(TextTrimming.CharacterEllipsis),
			(view, line, _, _) => ((TextBlock)view).Text(line));

		return new StackPanel()
			.Spacing(AppTheme.Space1)
			.Children(
				AppIcons.TextButton("external-link", Strings.CheckpointOpenPatch, () => _ = OpenPatchAsync(row)),
				new TextBlock()
					.Text(Strings.CheckpointPatchHint)
					.FontSize(AppTheme.FontSizeMicro)
					.FaintText()
					.TextWrapping(TextWrapping.Wrap),
				list);
	}

	private async Task OpenPatchAsync(CheckpointRow row)
	{
		var cwd = _cwd();
		var (patch, error) = await Task.Run(() => Checkpoints.Patch(cwd, row.Checkpoint.Sha)).ConfigureAwait(false);
		if (error is { Length: > 0 })
		{
			Dispatch(() => Toasts.Error(View, Strings.CheckpointPatchFailed(error)));
			return;
		}

		var fileName = $"piweft-checkpoint-{row.Checkpoint.Id}.patch";
		foreach (var invalid in Path.GetInvalidFileNameChars())
		{
			fileName = fileName.Replace(invalid, '-');
		}

		var path = Path.Combine(Path.GetTempPath(), fileName);
		try
		{
			await File.WriteAllTextAsync(path, patch).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			Dispatch(() => Toasts.Error(View, Strings.CheckpointPatchFailed(exception.Message)));
			return;
		}

		Dispatch(() =>
		{
			if (Shell.OpenInEditor(path))
			{
				Toasts.Success(View, Strings.OpenedInEditor(path));
			}
			else
			{
				Toasts.Error(View, Strings.OpenFailed(path));
			}
		});
	}

	private async Task RestoreAsync(CheckpointRow row)
	{
		if (_disposed || _restoring)
		{
			return;
		}

		_restoring = true;
		bool confirmed;
		try
		{
			confirmed = await MessageBox.ConfirmAsync(
				Strings.CheckpointRestoreConfirm(DescribeLabel(row.Checkpoint.Label)));
		}
		catch
		{
			_restoring = false;
			throw;
		}

		if (!confirmed)
		{
			_restoring = false;
			return;
		}

		var cwd = _cwd();
		try
		{
			var failure = await Task.Run(() =>
			{
				// 先给自己留退路：恢复到一半发现选错了，至少还能退回恢复前的工作区。
				Checkpoints.Create(cwd, "before-restore");
				return Checkpoints.Restore(cwd, row.Checkpoint.Sha);
			}).ConfigureAwait(false);

			Dispatch(() =>
			{
				_restoring = false;
				if (_disposed)
				{
					return;
				}

				if (failure is { Length: > 0 })
				{
					Toasts.Error(View, failure);
				}
				else
				{
					Toasts.Success(View, Strings.CheckpointRestored);
				}

				Refresh();
			});
		}
		catch
		{
			Dispatch(() => _restoring = false);
			throw;
		}
	}

	private async Task CreateAsync()
	{
		if (_disposed || _creating)
		{
			return;
		}

		_creating = true;
		var cwd = _cwd();
		try
		{
			var checkpoint = await Task.Run(() => Checkpoints.Create(cwd, "manual")).ConfigureAwait(false);
			if (checkpoint is null)
			{
				Dispatch(() => Toasts.Error(View, Strings.CheckpointCreateFailed));
				return;
			}

			await Task.Run(() => Checkpoints.Prune(cwd)).ConfigureAwait(false);
			Dispatch(() =>
			{
				if (_disposed)
				{
					return;
				}

				Toasts.Success(View, Strings.CheckpointCreated);
				Refresh();
			});
		}
		finally
		{
			_creating = false;
		}
	}

	private static string DescribeLabel(string label) => label switch
	{
		"" => Strings.CheckpointManual,
		"auto" => Strings.CheckpointAuto,
		"manual" => Strings.CheckpointManual,
		"before-restore" => Strings.CheckpointBeforeRestore,
		_ => label,
	};

	private static string DescribeStat(string shortStat)
	{
		var files = Match(shortStat, @"(\d+) files? changed");
		var insertions = Match(shortStat, @"(\d+) insertions?\(\+\)");
		var deletions = Match(shortStat, @"(\d+) deletions?\(-\)");
		return Strings.CheckpointStat(files, insertions, deletions);
	}

	private static int Match(string text, string pattern)
	{
		var match = Regex.Match(text, pattern);
		return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
			? value
			: 0;
	}

	private void Dispatch(Action action)
	{
		if (_disposed)
		{
			return;
		}

		var dispatcher = Application.IsRunning ? Application.Current.Dispatcher : null;
		if (dispatcher is null || dispatcher.IsOnUIThread)
		{
			action();
			return;
		}

		dispatcher.BeginInvoke(() =>
		{
			if (!_disposed)
			{
				action();
			}
		});
	}

	private sealed class CheckpointRow(Checkpoint checkpoint, TextBlock summary, Border diffHost)
	{
		public Checkpoint Checkpoint { get; } = checkpoint;

		public TextBlock Summary { get; } = summary;

		public Border DiffHost { get; } = diffHost;

		public bool DiffLoaded { get; set; }

		public int DiffLines { get; set; }

		public Border Root { get; set; } = null!;
	}
}

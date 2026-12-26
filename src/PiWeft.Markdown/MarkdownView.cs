using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Text;
using Aprillz.MewUI.Text.Editing;

namespace PiWeft.Markdown;

public sealed class MarkdownLinkRequestedEventArgs(
	string url,
	Uri? resolvedUri,
	string? title,
	int sourceStart,
	int sourceLength) : EventArgs
{
	public string Url { get; } = url;
	public Uri? ResolvedUri { get; } = resolvedUri;
	public string? Title { get; } = title;
	public int SourceStart { get; } = sourceStart;
	public int SourceLength { get; } = sourceLength;
}

public sealed class MarkdownCopyingEventArgs(string text) : EventArgs
{
	public string Text { get; set; } = text;
	public bool Cancel { get; set; }
}

/// Incremental Markdown control. It reparses cheaply, diffs top-level blocks by model hash, reuses
/// unchanged elements and text layouts, and keeps only the blocks near the outer viewport realized.
public sealed partial class MarkdownView : Control, ISubtreeInvalidationHost, ILogicalTreeHost
{
	private const double FallbackEstimate = 48;

	public static readonly MewProperty<string> SourceProperty = MewProperty<string>.Register<MarkdownView>(
		nameof(Source), string.Empty, MewPropertyOptions.AffectsLayout,
		static (self, _, _) => self.InvalidateSource());

	public static readonly MewProperty<bool> IsStreamingProperty = MewProperty<bool>.Register<MarkdownView>(
		nameof(IsStreaming), false, MewPropertyOptions.AffectsRender,
		static (self, _, _) => self.OnStreamingChanged());

	public static readonly MewProperty<MarkdownOptions> OptionsProperty = MewProperty<MarkdownOptions>.Register<MarkdownView>(
		nameof(Options), new MarkdownOptions(), MewPropertyOptions.AffectsLayout,
		static (self, _, _) => self.InvalidateSource(forceRebuild: true));

	public static readonly MewProperty<MarkdownTheme> MarkdownThemeProperty = MewProperty<MarkdownTheme>.Register<MarkdownView>(
		nameof(MarkdownTheme), new MarkdownTheme(), MewPropertyOptions.AffectsLayout,
		static (self, _, value) => self.OnMarkdownThemeChanged(value));

	public static readonly MewProperty<MarkdownRenderers?> RenderersProperty = MewProperty<MarkdownRenderers?>.Register<MarkdownView>(
		nameof(Renderers), null, MewPropertyOptions.AffectsLayout,
		static (self, _, _) => self.InvalidateSource(forceRebuild: true));

	private List<BlockSlot> _slots = [];
	private List<BlockSlot> _slotsScratch = [];
	private readonly List<Rect> _rangeBounds = [];
	private MarkdownDocument? _document;
	private MarkdownTheme _theme = new();
	private string _searchQuery = string.Empty;
	private StringBuilder? _streamSource;
	private string? _streamMaterialized;
	private double[] _prefix = [];
	private bool _prefixValid;
	private bool _sourceDirty;
	private bool _forceRebuild;
	private double _measureWidth = double.NaN;
	private MeasureKey _measureKey;
	private ScrollViewer? _scroll;
	// 设备像素比，测量时记一次；绘制阶段（GetChildClip）与留白取整都要用。
	private double _pixelScale = 1;
	private int _visibleFirst = -1;
	private int _visibleLast = -1;
	// 已经实现的最后一块。测量晚一帧时它会按旧高度长出去，绘制靠 GetChildClip 裁在本视图内；
	// 字段本身给测试/诊断用，渲染路径不再区分它。
	private FrameworkElement? _tailElement;
	private int _slotGeneration;
	private bool _disposed;

	private (int Unit, int Offset)? _selectionAnchor;
	private (int Unit, int Offset)? _selectionFocus;
	private bool _dragSelecting;
	private bool _selectionEnabled = true;
	private ContextMenu? _defaultContextMenu;
	private string _selectedText = string.Empty;
	private bool _hasSelection;

	public MarkdownView()
	{
		Focusable = true;
		Cursor = CursorType.IBeam;
		Commands.Register(StandardCommands.Copy, this,
			static view => view.CopySelection(),
			static view => view.IsSelectionEnabled && view.HasSelection);
		Commands.Register(StandardCommands.SelectAll, this,
			static view => view.SelectAll(),
			static view => view.IsSelectionEnabled && view._document?.TextUnits.Count > 0);
	}

	public string Source
	{
		get
		{
			if (_streamSource is null)
			{
				return GetValue(SourceProperty);
			}
			return _streamMaterialized ??= _streamSource.ToString();
		}
		set
		{
			_streamSource = null;
			_streamMaterialized = null;
			SetValue(SourceProperty, value ?? string.Empty);
		}
	}

	/// <summary>会话内搜索关键字；非空时在正文、标题、表格与代码块中绘制命中背景。</summary>
	public string SearchQuery
	{
		get => _searchQuery;
		set
		{
			value ??= string.Empty;
			if (string.Equals(_searchQuery, value, StringComparison.Ordinal)) return;
			_searchQuery = value;
			ApplySearchQuery();
		}
	}

	private void ApplySearchQuery()
	{
		foreach (BlockSlot slot in _slots)
		{
			ApplySearchQueryTo(slot.Element);
		}
		InvalidateVisual();
	}

	private void ApplySearchQueryTo(Element? element)
	{
		if (element is null) return;
		if (element is MarkdownParagraphView paragraph)
		{
			paragraph.SetSearchQuery(_searchQuery);
			return;
		}
		if (element is MarkdownCodeBlockView code)
		{
			code.SetSearchQuery(_searchQuery);
			return;
		}
		if (element is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				ApplySearchQueryTo(child);
				return true;
			});
		}
	}

	/// Appends a streamed delta to the source. Equivalent to setting Source to the concatenation,
	/// but each frame materializes only the parsed tail: the accumulated source stays in one
	/// builder, the document model is never handed the full string, and the previous frame's
	/// text is not re-scanned or re-copied. Repair of an unfinished tail follows
	/// <see cref="IsStreaming"/>.
	public void Append(string delta)
	{
		ArgumentNullException.ThrowIfNull(delta);
		if (delta.Length == 0 || _disposed)
		{
			return;
		}
		_streamSource ??= new StringBuilder(GetValue(SourceProperty));
		_streamSource.Append(delta);
		_streamMaterialized = null;
		InvalidateSource();
	}

	public bool IsStreaming
	{
		get => GetValue(IsStreamingProperty);
		set => SetValue(IsStreamingProperty, value);
	}

	public MarkdownOptions Options
	{
		get => GetValue(OptionsProperty);
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			SetValue(OptionsProperty, value);
		}
	}

	public MarkdownTheme MarkdownTheme
	{
		get => GetValue(MarkdownThemeProperty);
		set
		{
			ArgumentNullException.ThrowIfNull(value);
			SetValue(MarkdownThemeProperty, value);
		}
	}

	public MarkdownRenderers? Renderers
	{
		get => GetValue(RenderersProperty);
		set => SetValue(RenderersProperty, value);
	}

	public Uri? BaseUri { get; set; }
	public Func<string, string?, FrameworkElement?>? CodeBlockFactory { get; set; }
	public Action<MultiLineTextBox, string?>? CodeTextCreated { get; set; }

	/// Host-controlled image loading. Without it, images render their alt text and nothing is
	/// fetched from disk or network. Changing it rebuilds the document.
	public IMarkdownImageResolver? ImageResolver
	{
		get => _imageResolver;
		set
		{
			if (ReferenceEquals(_imageResolver, value))
			{
				return;
			}
			_imageResolver = value;
			InvalidateSource(forceRebuild: true);
		}
	}
	private IMarkdownImageResolver? _imageResolver;

	/// Called when a paragraph or heading is created. Hosts use this to attach focus guards to
	/// focusable link text; a click can otherwise ask the enclosing scroll viewport to scroll the
	/// whole element into view.
	public Action<FrameworkElement>? FocusableElementCreated { get; set; }

	public event Action<MarkdownLinkRequestedEventArgs>? LinkRequested;

	public event Action<MarkdownImageRequestedEventArgs>? ImageRequested;

	/// Raised when a layout pass found nothing to realize although the document is non-empty:
	/// the surface is about to paint empty. Hosts count/log it to capture the geometry of a blank row.
	public event Action<string>? NothingRealized;
	public event Action? SelectionChanged;
	public event Action<MarkdownCopyingEventArgs>? Copying;
	public event Action<Exception>? ParseFailed;

	public bool IsSelectionEnabled
	{
		get => _selectionEnabled;
		set
		{
			_selectionEnabled = value;
			Focusable = value;
			Cursor = value ? CursorType.IBeam : null;
			if (!value)
			{
				ClearSelection();
			}
		}
	}

	public bool HasSelection => _hasSelection;
	public string SelectedText => _selectedText;

	public int RealizedBlockCount
	{
		get
		{
			int count = 0;
			foreach (BlockSlot slot in _slots)
			{
				if (slot.Attached)
				{
					count++;
				}
			}
			return count;
		}
	}

	public int BlockCount => _slots.Count;

	internal FrameworkElement? GetBlockElement(int index)
		=> index >= 0 && index < _slots.Count ? _slots[index].Element : null;

	internal double GetBlockHeight(int index)
		=> index >= 0 && index < _slots.Count ? _slots[index].Height : double.NaN;

	internal double GetBlockTopForTest(int index)
		=> index >= 0 && index < _slots.Count ? _slots[index].Top : double.NaN;

	internal bool IsBlockAttachedForTest(int index)
		=> index >= 0 && index < _slots.Count && _slots[index].Attached && _slots[index].Element is not null;

	internal (int First, int Last, double BoundsY) RealizeStateForTest
		=> (_visibleFirst, _visibleLast, Bounds.Y);

	internal string DescribeBlocksForTest()
	{
		var builder = new System.Text.StringBuilder();
		for (var index = 0; index < _slots.Count; index++)
		{
			MarkdownBlock block = _slots[index].Block;
			var preview = block.Text.Length > 14 ? block.Text[..14].Replace("\n", "|") : block.Text.Replace("\n", "|");
			builder.Append(index).Append(':').Append(block.Kind);
			if (block.Alert is not null) builder.Append('(').Append(block.Alert).Append(')');
			builder.Append(" '").Append(preview).Append("' h=").Append(double.IsNaN(_slots[index].Height) ? "NaN" : _slots[index].Height.ToString("F0")).Append(' ');
		}
		return builder.ToString();
	}

	public double TotalHeight
	{
		get
		{
			EnsurePrefix();
			return _slots.Count == 0 ? 0 : _prefix[_slots.Count] - Math.Max(0, _theme.BlockSpacing);
		}
	}

	/// 顶部的选区底色溢出（半个行距）落在自己的留白里，不越到视图外。
	/// 取整到设备像素：内容起点带小数会让整块文本按半像素绘制，字边发虚。
	private double ContentInsetTop => _slots.Count > 0 ? CeilToPixel(_slots[0].Inflate) : 0;

	/// 底部同理：末块最后一行选中时下沿不被视图边界切掉。
	private double ContentInsetBottom => _slots.Count > 0 ? CeilToPixel(_slots[^1].Inflate) : 0;

	/// 块间留白的上限：相邻块各扩这么多仍然不压到对方的字（块间距盖半行距）。
	/// 下限 3 是历史值，主题把块间距配得很小时也不反过来卡紧。
	private double PaintInflationLimit => Math.Max(3, _theme.BlockSpacing);

	private double CeilToPixel(double value)
	{
		if (!(value > 0))
		{
			return 0;
		}
		double scale = _pixelScale;
		return scale > 0 ? Math.Ceiling(value * scale) / scale : value;
	}

	private static bool ShouldPreserveSelection(string oldSource, string newSource)
	{
		if (oldSource.Length == 0 || newSource.Length == 0)
		{
			return false;
		}
		int common = 0;
		int limit = Math.Min(oldSource.Length, newSource.Length);
		while (common < limit && oldSource[common] == newSource[common])
		{
			common++;
		}
		int shorter = Math.Min(oldSource.Length, newSource.Length);
		return common >= Math.Min(32, shorter) ||
			oldSource.Length == newSource.Length ||
			common >= shorter / 2;
	}

	private void OnMarkdownThemeChanged(MarkdownTheme value)
	{
		_theme = value;
		InvalidateSource(forceRebuild: true);
	}

	private void InvalidateSource(bool forceRebuild = false)
	{
		_sourceDirty = true;
		_forceRebuild |= forceRebuild;
		// Keep the measure key on a plain source change: the next measure still needs to detect a
		// simultaneous font/DPI change, and a reset would hide it.
		if (forceRebuild)
		{
			_measureKey = default;
		}
		InvalidateMeasure();
		InvalidateVisual();
	}

	private void OnStreamingChanged()
	{
		if (!IsStreaming && _document?.TailRepaired == true)
		{
			// The streaming tail carries provisional closers; re-parse it once without repair
			// so the final model is exact. The incremental path does this in O(tail).
			_sourceDirty = true;
			InvalidateMeasure();
		}

		// Finalizing does not rebuild: the tail is already laid out. It only stops treating the
		// open paragraph chunk as transient, so static content can use the backend text caches.
		// Detached elements are included: they may be re-attached after the stream ends.
		foreach (BlockSlot slot in _slots)
		{
			if (slot.Element is not null)
			{
				SetStreamingState(slot.Element);
			}
		}
		InvalidateVisual();
	}

	private void SetStreamingState(Element element)
	{
		if (element is MarkdownParagraphView paragraph)
		{
			paragraph.IsStreaming = IsStreaming;
			paragraph.InvalidateVisual();
		}
		if (element is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				SetStreamingState(child);
				return true;
			});
		}
	}

	private void EnsureDocument()
	{
		if (_theme != MarkdownTheme)
		{
			_theme = MarkdownTheme;
			_forceRebuild = true;
			_sourceDirty = true;
		}
		if (!_sourceDirty)
		{
			return;
		}
		_sourceDirty = false;
		MarkdownDocument? previous = _document;
		try
		{
			MarkdownDocument document;
			bool preserveSelection;
			if (_streamSource is { } builder)
			{
				// Builder identity proves the source only grew by appends, so the selection can
				// be preserved without comparing or materializing any text.
				bool appended = previous is not null && ReferenceEquals(previous.SourceBuilder, builder);
				preserveSelection = appended || (previous is not null &&
					ShouldPreserveSelection(previous.Source, builder.ToString()));
				document = MarkdownParser.Parse(builder, Options, previous, IsStreaming);
			}
			else
			{
				string source = Source ?? string.Empty;
				bool appended = previous is not null && source.Length >= previous.SourceLength &&
					source.StartsWith(previous.Source, StringComparison.Ordinal);
				preserveSelection = previous is not null &&
					(appended || ShouldPreserveSelection(previous.Source, source));
				document = MarkdownParser.Parse(source, Options, previous, IsStreaming);
			}
			ApplyDocument(document, preserveSelection, _forceRebuild);
			_forceRebuild = false;
		}
		catch (Exception error)
		{
			_forceRebuild = false;
			ParseFailed?.Invoke(error);
		}
	}

	private void ApplyDocument(MarkdownDocument document, bool preserveSelection, bool forceRebuild)
	{
		_document = document;
		if (forceRebuild)
		{
			foreach (BlockSlot slot in _slots)
			{
				DisposeSlot(slot);
			}
			_slots.Clear();
		}

		IReadOnlyList<MarkdownBlock> newBlocks = document.Blocks;
		int oldCount = _slots.Count;
		int newCount = newBlocks.Count;

		// Incremental appends already know which blocks are the previous revision's prefix;
		// skip re-hashing the whole history on every streamed frame.
		int prefix = Math.Min(document.ReusedBlockCount, Math.Min(oldCount, newCount));
		while (prefix < oldCount && prefix < newCount && _slots[prefix].Block.Hash == newBlocks[prefix].Hash)
		{
			prefix++;
		}
		int suffix = 0;
		while (suffix < oldCount - prefix && suffix < newCount - prefix &&
			_slots[oldCount - 1 - suffix].Block.Hash == newBlocks[newCount - 1 - suffix].Hash)
		{
			suffix++;
		}

		int generation = ++_slotGeneration;
		// Reuse the previous slot list's capacity; the old list remains live until the disposal
		// pass below and then becomes next frame's scratch. This avoids a List allocation plus
		// AddRange copy for every streamed frame.
		List<BlockSlot> slots = _slotsScratch;
		slots.Clear();
		for (int index = 0; index < prefix; index++)
		{
			BlockSlot slot = _slots[index];
			slot.Block = newBlocks[index];
			slot.Generation = generation;
			slots.Add(slot);
		}

		int newMiddleEnd = newCount - suffix;
		int oldMiddleEnd = oldCount - suffix;

		// Changed blocks keep their element when the new block can be presented by it: a streamed
		// tail, a rewritten sentence, or a toggled task. Replacing elements on every change is
		// what made the content flash.
		for (int index = prefix; index < newMiddleEnd; index++)
		{
			BlockSlot? existing = index < oldMiddleEnd ? _slots[index] : null;
			if (existing?.Element is FrameworkElement element &&
				TryUpdateElement(element, existing.Block, newBlocks[index]))
			{
				existing.Block = newBlocks[index];
				existing.Height = double.NaN;
				existing.Generation = generation;
				slots.Add(existing);
				continue;
			}
			slots.Add(new BlockSlot { Block = newBlocks[index], Generation = generation });
		}

		for (int index = 0; index < suffix; index++)
		{
			BlockSlot slot = _slots[oldCount - suffix + index];
			slot.Block = newBlocks[newMiddleEnd + index];
			slot.Generation = generation;
			slots.Add(slot);
		}

		// A generation stamp replaces the per-frame HashSet allocation used to find slots that
		// were not carried over. Slots are only touched here, on the UI thread.
		foreach (BlockSlot slot in _slots)
		{
			if (slot.Generation != generation)
			{
				DisposeSlot(slot);
			}
		}

		_slotsScratch = _slots;
		_slots = slots;
		// 块数是流式期最常变的量：一个参数一个大小会每新增一块就重新分配一次前缀和数组，
		// 按几何增长摊掉这笔分配，旧值在 EnsurePrefix 里会整段重写。
		if (_prefix.Length < newCount + 1)
		{
			_prefix = new double[Math.Max(newCount + 1, _prefix.Length * 2)];
		}
		_prefixValid = false;
		_visibleFirst = -1;
		_visibleLast = -1;

		// Incremental appends keep all prefix blocks by reference, so their element text units
		// and models are already current. Re-walking every historical paragraph on every stream
		// frame was the remaining O(document) part of the tail path.
		int assignStart = document.ReusedBlockCount > 0 ? Math.Min(prefix, document.ReusedBlockCount) : 0;
		for (int index = assignStart; index < _slots.Count; index++)
		{
			BlockSlot slot = _slots[index];
			int unit = document.GetTextUnit(slot.Block);
			slot.TextUnit = unit;
			if (slot.Element is not null)
			{
				// Nested paragraphs inside lists, tables and quotes carry their own unit indices;
				// a reused container must refresh them or its text silently stops participating
				// in selection and hit testing.
				AssignTextUnits(slot.Element, slot.Block);
			}
		}

		if (preserveSelection)
		{
			ApplySelectionToRealized();
			RefreshSelectedText();
		}
		else
		{
			ClearSelection();
		}
	}

	private void AssignTextUnits(Element? element, MarkdownBlock block)
	{
		if (element is null)
		{
			return;
		}
		switch (block.Kind)
		{
			case MarkdownBlockKind.Paragraph:
			case MarkdownBlockKind.Heading:
				if (element is MarkdownParagraphView paragraph)
				{
					paragraph.RefreshBlock(block);
					paragraph.TextUnit = _document?.GetTextUnit(block) ?? -1;
					ApplySelectionTo(paragraph);
				}
				return;

			case MarkdownBlockKind.Quote:
				if (element is Border { Child: StackPanel quote })
				{
					AssignStackTextUnits(quote, block.Children, block.Alert is null ? 0 : 1);
				}
				return;

			case MarkdownBlockKind.Group:
				if (element is StackPanel group)
				{
					AssignStackTextUnits(group, block.Children);
				}
				return;

			case MarkdownBlockKind.List:
				if (element is MarkdownListPanel list)
				{
					for (int item = 0; item < block.Children.Count; item++)
					{
						if (list.ContentAt(item) is StackPanel content)
						{
							AssignStackTextUnits(content, block.Children[item].Children);
						}
					}
				}
				return;

			case MarkdownBlockKind.Table:
				if (element is Border { Child: Grid table })
				{
					int cell = 0;
					foreach (MarkdownBlock row in block.Children)
					{
						foreach (MarkdownBlock tableCell in row.Children)
						{
							if (cell >= table.Children.Count)
							{
								return;
							}
							if (table.Children[cell] is Border { Child: StackPanel content })
							{
								AssignStackTextUnits(content, tableCell.Children);
							}
							cell++;
						}
					}
				}
				return;
		}
	}

	private void AssignStackTextUnits(StackPanel panel, IReadOnlyList<MarkdownBlock> children, int elementStart = 0)
	{
		// elementStart skips decorative rows (the alert label) that are not block children.
		int count = Math.Min(panel.Children.Count - elementStart, children.Count);
		for (int index = 0; index < count; index++)
		{
			AssignTextUnits(panel.Children[elementStart + index], children[index]);
		}
	}

	private bool TryUpdateElement(FrameworkElement element, MarkdownBlock oldBlock, MarkdownBlock newBlock)
	{
		if (oldBlock.Kind != newBlock.Kind)
		{
			return false;
		}
		switch (oldBlock.Kind)
		{
			case MarkdownBlockKind.Paragraph:
			case MarkdownBlockKind.Heading:
				if (element is not MarkdownParagraphView paragraph)
				{
					return false;
				}
				paragraph.SetBlock(
					newBlock,
					_theme,
					ActivateLink,
					BaseUri,
					plainCode: false,
					wrap: true,
					FontScale(newBlock));
				paragraph.IsStreaming = IsStreaming;
				return true;

			case MarkdownBlockKind.Code:
				if (element is not IMarkdownCodeView code ||
					!string.Equals(oldBlock.CodeLanguage, newBlock.CodeLanguage, StringComparison.Ordinal))
				{
					return false;
				}
				// SetCode appends when possible and replaces the document otherwise; the view does
				// not need to be recreated for an edit or a shrinking code block.
				code.SetCode(newBlock.Text, newBlock.CodeLanguage);
				return true;

			case MarkdownBlockKind.Rule:
				return true;

			case MarkdownBlockKind.Quote:
				// A gained/changed/lost alert marker changes the label row: rebuild instead of
				// patching a panel whose decorative header no longer matches.
				if (!string.Equals(oldBlock.Alert, newBlock.Alert, StringComparison.Ordinal))
				{
					return false;
				}
				return element is Border { Child: StackPanel quote } &&
					TryUpdateStack(quote, oldBlock.Children, newBlock.Children, oldBlock.Alert is null ? 0 : 1);

			case MarkdownBlockKind.Group:
				return element is StackPanel group &&
					TryUpdateStack(group, oldBlock.Children, newBlock.Children);

			case MarkdownBlockKind.List:
				return element is MarkdownListPanel list && TryUpdateList(list, oldBlock, newBlock);

			case MarkdownBlockKind.Table:
				return element is Border { Child: Grid table } && TryUpdateTable(table, oldBlock, newBlock);

			case MarkdownBlockKind.Custom:
				// Custom elements opt into in-place updates; otherwise the block rebuilds so the
				// host renderer sees the new model.
				return element is IMarkdownCustomView custom && custom.TryUpdate(newBlock);

			default:
				return false;
		}
	}

	private bool TryUpdateStack(
		StackPanel panel,
		IReadOnlyList<MarkdownBlock> oldChildren,
		IReadOnlyList<MarkdownBlock> newChildren,
		int elementStart = 0)
	{
		// elementStart skips decorative rows (the alert label): panel.Children[elementStart + i]
		// presents oldChildren[i]. Appended rows are added after the existing block rows, which
		// keeps the label at the top.
		if (newChildren.Count < oldChildren.Count || panel.Children.Count - elementStart != oldChildren.Count)
		{
			return false;
		}

		for (int index = 0; index < oldChildren.Count; index++)
		{
			if (oldChildren[index].Hash == newChildren[index].Hash)
			{
				continue;
			}
			if (panel.Children[elementStart + index] is not FrameworkElement child ||
				!TryUpdateElement(child, oldChildren[index], newChildren[index]))
			{
				return false;
			}
		}

		for (int index = oldChildren.Count; index < newChildren.Count; index++)
		{
			panel.Add(CreateBlockElement(newChildren[index]));
		}
		return true;
	}

	private bool TryUpdateList(MarkdownListPanel list, MarkdownBlock oldList, MarkdownBlock newList)
	{
		int oldCount = oldList.Children.Count;
		int newCount = newList.Children.Count;
		if (newCount < oldCount || list.RowCount != oldCount)
		{
			return false;
		}
		if (oldList.Loose != newList.Loose ||
			oldList.Level != newList.Level ||
			!string.Equals(oldList.Marker, newList.Marker, StringComparison.Ordinal))
		{
			return false;
		}

		// Every existing item is updated in place; a task toggle or a changed bullet only swaps
		// the marker, not the whole list.
		for (int index = 0; index < oldCount; index++)
		{
			MarkdownBlock oldItem = oldList.Children[index];
			MarkdownBlock newItem = newList.Children[index];
			if (oldItem.Hash == newItem.Hash)
			{
				continue;
			}
			if (!TryUpdateListItem(list, index, oldItem, newItem))
			{
				return false;
			}
		}

		for (int index = oldCount; index < newCount; index++)
		{
			AppendListRow(list, newList.Children[index], newList.Loose);
		}
		return true;
	}

	private void AppendListRow(MarkdownListPanel list, MarkdownBlock item, bool loose)
	{
		(FrameworkElement marker, FrameworkElement content) = CreateListRow(item, loose);
		list.AddRow(marker, content, ListItemLeading());
	}

	private bool TryUpdateListItem(MarkdownListPanel list, int index, MarkdownBlock oldItem, MarkdownBlock newItem)
	{
		if (!TryUpdateListItemMarker(list, index, oldItem, newItem))
		{
			return false;
		}
		return list.ContentAt(index) is StackPanel content &&
			TryUpdateStack(content, oldItem.Children, newItem.Children);
	}

	private bool TryUpdateListItemMarker(MarkdownListPanel list, int index, MarkdownBlock oldItem, MarkdownBlock newItem)
	{
		bool? oldTask = TaskState(oldItem);
		bool? newTask = TaskState(newItem);
		if (oldTask.HasValue != newTask.HasValue)
		{
			// A plain item turned into a task item (or back): the marker kind changes.
			return false;
		}

		FrameworkElement? marker = list.MarkerAt(index);
		if (oldTask.HasValue)
		{
			if (marker is not CheckBox box)
			{
				return false;
			}
			if (oldTask != newTask)
			{
				box.IsChecked = newTask;
			}
			return true;
		}

		string oldMarker = MarkdownDocument.GetListMarkerText(oldItem);
		string newMarker = MarkdownDocument.GetListMarkerText(newItem);
		if (string.Equals(oldMarker, newMarker, StringComparison.Ordinal))
		{
			return true;
		}
		if (marker is not TextBlock text)
		{
			return false;
		}
		// Ordered numbering or a changed bullet: only the marker text changes.
		text.Text = newMarker;
		return true;
	}

	private bool TryUpdateTable(Grid grid, MarkdownBlock oldTable, MarkdownBlock newTable)
	{
		int oldRows = oldTable.Children.Count;
		int newRows = newTable.Children.Count;
		if (newRows < oldRows || oldRows == 0 || grid.RowDefinitions.Count != oldRows)
		{
			return false;
		}
		int oldColumns = grid.ColumnDefinitions.Count;
		int newColumns = newTable.Children.Count == 0 ? 0 : newTable.Children.Max(static row => row.Children.Count);
		if (oldColumns != newColumns)
		{
			return false;
		}

		int cell = 0;
		for (int rowIndex = 0; rowIndex < oldRows; rowIndex++)
		{
			MarkdownBlock oldRow = oldTable.Children[rowIndex];
			MarkdownBlock newRow = newTable.Children[rowIndex];
			if (oldRow.Children.Count != newRow.Children.Count || oldRow.Header != newRow.Header)
			{
				return false;
			}
			for (int cellIndex = 0; cellIndex < oldRow.Children.Count; cellIndex++)
			{
				MarkdownBlock oldCell = oldRow.Children[cellIndex];
				MarkdownBlock newCell = newRow.Children[cellIndex];
				if (oldCell.Alignment != newCell.Alignment)
				{
					return false;
				}
				if (oldCell.Hash != newCell.Hash)
				{
					if (cell >= grid.Children.Count ||
						grid.Children[cell] is not Border { Child: StackPanel content } ||
						!TryUpdateStack(content, oldCell.Children, newCell.Children))
					{
						return false;
					}
					// 单元格是流式长出来的：先有行、后有段落。新加进来的段落不会再走
					// CreateTableCellBorder，必须在这里补回表格字号，否则它按正文 16px 排版，
					// 行高比表头高一档，表格在流式期间会自己长高。
					SetFontSize(content, TableCellFontSize);
				}
				cell++;
			}
		}

		for (int rowIndex = oldRows; rowIndex < newRows; rowIndex++)
		{
			MarkdownBlock row = newTable.Children[rowIndex];
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			for (int cellIndex = 0; cellIndex < row.Children.Count; cellIndex++)
			{
				Border border = CreateTableCellBorder(
					row.Children[cellIndex], row.Header, rowIndex, rowIndex == newRows - 1);
				Grid.SetRow(border, rowIndex);
				Grid.SetColumn(border, cellIndex);
				grid.Add(border);
			}
		}
		if (newRows > oldRows)
		{
			UpdateTableRowBorders(grid, newTable);
		}
		UpdateTableColumnWidths(grid, newTable);

		return true;
	}

	private static void UpdateTableRowBorders(Grid grid, MarkdownBlock table)
	{
		int cell = 0;
		for (int rowIndex = 0; rowIndex < table.Children.Count; rowIndex++)
		{
			bool last = rowIndex == table.Children.Count - 1;
			for (int column = 0; column < table.Children[rowIndex].Children.Count && cell < grid.Children.Count; column++)
			{
				if (grid.Children[cell] is Border border)
				{
					border.NonUniformBorderThickness = new Thickness(0, 0, 0, last ? 0 : 1);
				}
				cell++;
			}
		}
	}

	private static bool? TaskState(MarkdownBlock item)
		=> MarkdownDocument.FindTaskChecked(item);

	private void DisposeSlot(BlockSlot slot)
	{
		DetachSlot(slot, dispose: true);
		slot.Element = null;
	}

	private void EnsureElement(BlockSlot slot)
	{
		if (slot.Element is not null)
		{
			return;
		}
		slot.Element = CreateBlockElement(slot.Block);
		// A re-created element has to be measured again even when its cached height is known.
		slot.Height = double.NaN;
		_prefixValid = false;
		slot.TextUnit = _document?.GetTextUnit(slot.Block) ?? -1;
		if (slot.Element is ISelectableText selectable)
		{
			selectable.TextUnit = slot.TextUnit;
			ApplySelectionTo(selectable);
		}
	}

	private FrameworkElement CreateBlockElement(MarkdownBlock block)
	{
		switch (block.Kind)
		{
			case MarkdownBlockKind.Paragraph:
			case MarkdownBlockKind.Heading:
			{
				MarkdownParagraphView paragraph = new();
				// Images must be wired before SetBlock: resolution starts inside it.
				ConfigureParagraphImages(paragraph);
				paragraph.SetBlock(
					block,
					_theme,
					ActivateLink,
					BaseUri,
					plainCode: false,
					wrap: true,
					FontScale(block));
				paragraph.SetSearchQuery(_searchQuery);
				if (block.Kind == MarkdownBlockKind.Heading)
				{
					paragraph.FontWeight = FontWeight.Bold;
				}
				paragraph.IsStreaming = IsStreaming;
				paragraph.TextUnit = _document?.GetTextUnit(block) ?? -1;
				ApplySelectionTo(paragraph);
				FocusableElementCreated?.Invoke(paragraph);
				return paragraph;
			}

			case MarkdownBlockKind.Code:
			{
				FrameworkElement? custom = CodeBlockFactory?.Invoke(block.Text, block.CodeLanguage);
				if (custom is not null)
				{
					if (custom is IMarkdownCodeView codeView)
					{
						codeView.SetCode(block.Text, block.CodeLanguage);
					}
					return custom;
				}

				Func<Theme, Color> background = _theme.CodeBackgroundSelector
					?? (_theme.CodeBackground is { } fixedColor
						? _ => fixedColor
						: static theme => theme.Palette.ControlBackground);
				MarkdownCodeBlockView code = new(
					_theme,
					FontSize,
					Foreground,
					background(Theme),
					background);
				CodeTextCreated?.Invoke(code.TextView, block.CodeLanguage);
				code.SetCode(block.Text, block.CodeLanguage);
				code.SetSearchQuery(_searchQuery);
				return code;
			}

			case MarkdownBlockKind.Rule:
				return new Border { Height = 1 }
					.WithTheme(static (theme, border) => border.Background = theme.Palette.ControlBorder);

			case MarkdownBlockKind.Quote:
			{
				StackPanel content = new() { Spacing = Math.Max(0, _theme.BlockSpacing) };
				string? alert = block.Alert;
				if (alert is not null)
				{
					// GitHub alert look: colored left border, a faint tint of the same color, and a
					// bold label row. The label is decorative and stays out of the text units.
					content.Add(new TextBlock
					{
						Text = _theme.AlertLabel?.Invoke(alert) ?? TitleCase(alert),
						FontWeight = FontWeight.Medium,
						Margin = new Thickness(0, 2, 0, 2),
					}.WithTheme((theme, label) => label.Foreground = AlertColor(alert)));
				}
				foreach (MarkdownBlock child in block.Children)
				{
					content.Add(CreateBlockElement(child));
				}
				return new Border
				{
					Padding = new Thickness(12, 4),
					NonUniformBorderThickness = new Thickness(4, 0, 0, 0),
					Child = content
				}.WithTheme((theme, border) =>
				{
					// The tint must be recomputed inside the theme callback: a captured value goes
					// stale when the application theme switches without rebuilding the document.
					if (alert is null)
					{
						border.BorderBrush = theme.Palette.ControlBorder;
						border.Background = theme.Palette.ButtonFace;
					}
					else
					{
						Color alertColor = AlertColor(alert);
						border.BorderBrush = alertColor;
						border.Background = alertColor.WithAlpha(20);
					}
				});
			}

			case MarkdownBlockKind.List:
				return CreateList(block);

			case MarkdownBlockKind.Table:
				return CreateTable(block);

			case MarkdownBlockKind.Custom:
			{
				if (GetValue(RenderersProperty) is MarkdownRenderers renderers &&
					block.CustomKind is { } kind &&
					renderers.TryGetBlock(kind, out Func<MarkdownBlock, MarkdownRenderContext, FrameworkElement?>? factory))
				{
					FrameworkElement? custom = factory(block, new MarkdownRenderContext(this, _theme, block));
					if (custom is not null)
					{
						return custom;
					}
				}
				// No registration (or it declined): literal text, and children keep rendering.
				if (block.Children.Count > 0)
				{
					return CreateChildStack(block.Children, _theme.BlockSpacing);
				}
				MarkdownParagraphView paragraph = new();
				ConfigureParagraphImages(paragraph);
				paragraph.SetBlock(
					block,
					_theme,
					ActivateLink,
					BaseUri,
					plainCode: false,
					wrap: true,
					fontScale: 1);
				paragraph.SetSearchQuery(_searchQuery);
				paragraph.TextUnit = _document?.GetTextUnit(block) ?? -1;
				ApplySelectionTo(paragraph);
				FocusableElementCreated?.Invoke(paragraph);
				return paragraph;
			}

			default:
				return CreateChildStack(block.Children, _theme.BlockSpacing);
		}
	}

	private FrameworkElement CreateChildStack(IReadOnlyList<MarkdownBlock> children, double spacing)
	{
		StackPanel panel = new() { Spacing = Math.Max(0, spacing) };
		foreach (MarkdownBlock child in children)
		{
			panel.Add(CreateBlockElement(child));
		}
		return panel;
	}

	internal FrameworkElement? RenderChildrenInternal(MarkdownBlock block)
		=> block.Children.Count == 0 ? null : CreateChildStack(block.Children, _theme.BlockSpacing);

	private void ConfigureParagraphImages(MarkdownParagraphView paragraph)
	{
		if (_imageResolver is not { } resolver)
		{
			return;
		}
		paragraph.ConfigureImages(
			(request, cancellation) => resolver.ResolveAsync(request, cancellation),
			InvalidateSlotOfElement,
			ActivateImage);
	}

	private void ActivateImage(MarkdownRun run, ImageSource? image)
	{
		string url = run.Url ?? string.Empty;
		ImageRequested?.Invoke(new MarkdownImageRequestedEventArgs(url, ResolveUri(url, BaseUri), run.Title, image));
	}

	private Color AlertColor(string kind)
		=> _theme.AlertColorSelector?.Invoke(Theme, kind)
			?? _theme.AlertColor?.Invoke(kind)
			?? Theme.Palette.Accent;

	private static string TitleCase(string kind)
		=> kind.Length == 0 ? kind : char.ToUpperInvariant(kind[0]) + kind[1..].ToLowerInvariant();

	/// An image arrived (or its paragraph re-measured): the owning top-level slot must re-measure
	/// even though its cached height predates the image. Nested paragraphs walk up to their slot.
	private void InvalidateSlotOfElement(FrameworkElement element)
	{
		for (Element? current = element; current is not null; current = current.Parent)
		{
			for (int index = 0; index < _slots.Count; index++)
			{
				if (ReferenceEquals(_slots[index].Element, current))
				{
					_slots[index].Height = double.NaN;
					InvalidateMeasure();
					return;
				}
			}
		}
	}

	private FrameworkElement CreateList(MarkdownBlock block)
	{
		MarkdownListPanel panel = new(_theme.ListIndent);
		double leading = ListItemLeading();
		foreach (MarkdownBlock item in block.Children)
		{
			(FrameworkElement marker, FrameworkElement content) = CreateListRow(item, block.Loose);
			panel.AddRow(marker, content, leading);
		}
		return panel;
	}

	/// 列表条目要补的那份行间距，口径与正文段落相同（字号 × 倍率 − 字体自然行高）。
	/// 段落内部的行距由 <see cref="MarkdownParagraphView"/> 加在行间；单行条目没有「行间」，
	/// 不补就会比正文矮：16 px 字号下正文 25.6 DIP，条目只有 19 DIP。嵌套列表的条目再走一次这里。
	private double ListItemLeading()
	{
		TextRunStyle style = new(FontFamily, FontSize, FontWeight, FontStyle == FontStyle.Italic);
		return MarkdownMetrics.LineSpacing(GetGraphicsFactory().TextEngine, style, GetDpi(), _theme.EffectiveLineHeightScale);
	}

	private (FrameworkElement Marker, FrameworkElement Content) CreateListRow(MarkdownBlock item, bool loose)
	{
		bool? taskChecked = MarkdownDocument.FindTaskChecked(item);
		FrameworkElement marker;
		if (taskChecked.HasValue)
		{
			marker = new CheckBox
			{
				IsChecked = taskChecked,
				IsEnabled = false,
				IsHitTestVisible = false,
				Width = 14,
				Height = 14,
				MinWidth = 14,
				MinHeight = 14,
				Padding = Thickness.Zero,
				Margin = new Thickness(0, 0, 8, 0),
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Top
			};
		}
		else
		{
			marker = new TextBlock
			{
				Text = MarkdownDocument.GetListMarkerText(item),
				FontSize = FontSize,
				Foreground = Foreground,
				Margin = new Thickness(0, 0, 8, 0),
				HorizontalAlignment = HorizontalAlignment.Right,
				VerticalAlignment = VerticalAlignment.Top,
				VerticalTextAlignment = TextAlignment.Top
			};
		}
		FrameworkElement content = CreateChildStack(item.Children, loose ? _theme.BlockSpacing : 0);
		content.Margin = new Thickness(0, 0, 0, loose ? 4 : 0);
		return (marker, content);
	}

	private FrameworkElement CreateTable(MarkdownBlock block)
	{
		Grid grid = new();
		int columns = block.Children.Count == 0 ? 0 : block.Children.Max(static row => row.Children.Count);
		for (int column = 0; column < columns; column++)
		{
			grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Star });
		}
		for (int rowIndex = 0; rowIndex < block.Children.Count; rowIndex++)
		{
			MarkdownBlock row = block.Children[rowIndex];
			grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			for (int column = 0; column < row.Children.Count; column++)
			{
				Border border = CreateTableCellBorder(
					row.Children[column], row.Header, rowIndex, rowIndex == block.Children.Count - 1);
				Grid.SetRow(border, rowIndex);
				Grid.SetColumn(border, column);
				grid.Add(border);
			}
		}
		UpdateTableRowBorders(grid, block);
		UpdateTableColumnWidths(grid, block);
		return new Border
		{
			Child = grid,
			Padding = Thickness.Zero,
			BorderThickness = 1,
			CornerRadius = _theme.CardCornerRadius,
			ClipToBounds = true,
		}.WithTheme(static (theme, element) =>
		{
			element.Background = theme.Palette.ControlBackground;
			element.BorderBrush = theme.Palette.ControlBorder;
		});
	}

	private Border CreateTableCellBorder(MarkdownBlock cell, bool header, int rowIndex, bool lastRow)
	{
		FrameworkElement content = CreateChildStack(cell.Children, 0);
		SetFontSize(content, TableCellFontSize);
		if (header)
		{
			SetBold(content);
		}
		bool alternate = !header && rowIndex > 0 && rowIndex % 2 == 0;
		return new Border
		{
			Padding = new Thickness(10, 7, 10, 7),
			CornerRadius = 0,
			NonUniformBorderThickness = new Thickness(0, 0, 0, lastRow ? 0 : 1),
			Child = content
		}.WithTheme((theme, element) =>
		{
			element.BorderBrush = theme.Palette.ControlBorder;
			element.Background = header
				? TableHeaderBackground(theme)
				: alternate
					? TableAlternateBackground(theme)
					: Color.Transparent;
		});
	}

	private static void UpdateTableColumnWidths(Grid grid, MarkdownBlock table)
	{
		int columns = grid.ColumnDefinitions.Count;
		if (columns == 0)
		{
			return;
		}
		double[] weights = new double[columns];
		foreach (MarkdownBlock row in table.Children)
		{
			for (int column = 0; column < row.Children.Count && column < columns; column++)
			{
				// Long prose in one column should get more room than a short numeric column,
				// but the square root keeps one huge cell from starving the rest of the table.
				double width = Math.Min(48, CellTextLength(row.Children[column]));
				weights[column] = Math.Max(weights[column], width);
			}
		}
		double total = 0;
		for (int column = 0; column < columns; column++)
		{
			weights[column] = Math.Sqrt(Math.Max(4, weights[column]));
			total += weights[column];
		}
		if (total <= 0)
		{
			return;
		}
		for (int column = 0; column < columns; column++)
		{
			grid.ColumnDefinitions[column].Width = GridLength.Stars(weights[column]);
		}
	}

	private static int CellTextLength(MarkdownBlock block)
	{
		int length = block.Text.Length;
		foreach (MarkdownBlock child in block.Children)
		{
			length += CellTextLength(child);
		}
		return length;
	}

	/// 表格正文的字号：比消息正文小一档，但下限 11 DIP。
	private double TableCellFontSize => Math.Max(11, FontSize * _theme.TableFontSizeScale);

	private static Color TableHeaderBackground(Theme theme)
		=> theme.Palette.ControlBackground.Lerp(theme.Palette.ButtonFace, 0.7);

	private static Color TableAlternateBackground(Theme theme)
		=> theme.Palette.ControlBackground.Lerp(theme.Palette.ButtonFace, 0.5);

	private static void SetFontSize(FrameworkElement element, double size)
	{
		if (element is TextElement text)
		{
			text.FontSize = size;
			return;
		}
		if (element is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				if (child is FrameworkElement framework)
				{
					SetFontSize(framework, size);
				}
				return true;
			});
		}
	}

	private static void SetBold(FrameworkElement element)
	{
		if (element is TextElement text)
		{
			text.FontWeight = FontWeight.Bold;
			return;
		}
		if (element is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				if (child is FrameworkElement framework)
				{
					SetBold(framework);
				}
				return true;
			});
		}
	}

	private static double FontScale(MarkdownBlock block)
		=> block.Kind == MarkdownBlockKind.Heading
			? Math.Max(1.05, 2.0 - (block.Level - 1) * 0.18)
			: 1;

	private static double TryCachedHeight(MarkdownBlock block, in HeightKey key, out double inflate)
	{
		inflate = 0;
		if (block.HasImage || !HeightCache.TryGet(key, out double height, out inflate))
		{
			return double.NaN;
		}
		return height;
	}

	/// Cross-instance block heights. Re-entering a large historical message re-measures every
	/// block from scratch; keyed by model hash + font/theme/DPI + exact width, a cached height is
	/// exactly what a fresh measure would produce, so elements are only built for realized
	/// blocks. Bounded LRU; image-bearing blocks never enter it (async height).
	private static class HeightCache
	{
		private const int Capacity = 4096;

		private static readonly Lock Gate = new();
		// 节点随值一起保存：LinkedList.Remove(key) 是 O(n)，跨实例复用时每个块都要扫一遍 LRU；
		// 保存节点后重排与淘汰都是 O(1)。
		private static readonly Dictionary<HeightKey, (double Height, double Inflate, LinkedListNode<HeightKey> Node)> Heights = [];
		private static readonly LinkedList<HeightKey> Lru = [];

		public static bool TryGet(in HeightKey key, out double height, out double inflate)
		{
			lock (Gate)
			{
				if (Heights.TryGetValue(key, out var entry))
				{
					Lru.Remove(entry.Node);
					Lru.AddLast(entry.Node);
					height = entry.Height;
					inflate = entry.Inflate;
					return true;
				}
				height = 0;
				inflate = 0;
				return false;
			}
		}

		public static void Store(in HeightKey key, double height, double inflate)
		{
			lock (Gate)
			{
				if (Heights.TryGetValue(key, out var existing))
				{
					Lru.Remove(existing.Node);
					Lru.AddLast(existing.Node);
					Heights[key] = (height, inflate, existing.Node);
				}
				else
				{
					var node = Lru.AddLast(key);
					Heights[key] = (height, inflate, node);
				}

				while (Lru.Count > Capacity && Lru.First is { } oldest)
				{
					Heights.Remove(oldest.Value);
					Lru.RemoveFirst();
				}
			}
		}

		internal static void ClearForTest()
		{
			lock (Gate)
			{
				Heights.Clear();
				Lru.Clear();
			}
		}

		internal static int EntryCountForTest
		{
			get
			{
				lock (Gate)
				{
					return Heights.Count;
				}
			}
		}
	}

	internal static void ClearHeightCacheForTest() => HeightCache.ClearForTest();

	internal static int HeightCacheEntryCountForTest => HeightCache.EntryCountForTest;

	private MeasureKey BuildMeasureKey() => new(
		FontFamily,
		FontSize,
		FontWeight,
		FontStyle,
		GetDpi(),
		_theme.EffectiveLineHeightScale,
		_theme.HeadingLineHeightScale,
		_theme,
		Options);

	private readonly record struct HeightKey(ulong Hash, MeasureKey Key, double Width);

	protected override Size MeasureContent(Size availableSize)
	{
		EnsureDocument();
		EnsureScrollSubscription();

		double width = double.IsFinite(availableSize.Width) ? Math.Max(1, availableSize.Width) : 1_000_000;
		var measureKey = BuildMeasureKey();
		bool fontChanged = _measureKey != default && (
			!string.Equals(_measureKey.FontFamily, measureKey.FontFamily, StringComparison.Ordinal) ||
			_measureKey.FontSize != measureKey.FontSize ||
			_measureKey.Weight != measureKey.Weight ||
			_measureKey.Style != measureKey.Style ||
			_measureKey.Dpi != measureKey.Dpi);
		if (fontChanged)
		{
			// Code blocks and list markers bake the font into their child elements; rebuild the
			// whole document instead of trying to patch every nested view.
			_forceRebuild = true;
			_sourceDirty = true;
			EnsureDocument();
			measureKey = BuildMeasureKey();
		}
		if (_measureKey != measureKey || Math.Abs(_measureWidth - width) > 0.01)
		{
			if (_slots.Count > 0 && (_measureKey != default || Math.Abs(_measureWidth - width) > 0.01))
			{
				// Font, DPI, theme metrics or wrap width changed: every cached height is stale.
				foreach (BlockSlot slot in _slots)
				{
					slot.Height = double.NaN;
				}
			}
			_measureKey = measureKey;
			_measureWidth = width;
		}

		double dpiScale = GetDpi() / 96.0;
		// 记下来给绘制阶段的像素对齐用：每帧每个块都取一次 DPI 没必要。
		_pixelScale = dpiScale;
		for (int index = 0; index < _slots.Count; index++)
		{
			BlockSlot slot = _slots[index];
			if (!double.IsNaN(slot.Height))
			{
				continue;
			}
			// Re-entering a historical message pays the full measure again; the cross-instance
			// cache keyed by model hash + font/theme/DPI + width turns that into O(1) per block.
			// Image-bearing blocks are excluded: their height depends on async resolution, which
			// the model hash does not cover.
			var heightKey = new HeightKey(slot.Block.Hash, measureKey, width);
			// 已附着的元素可能还留着旧宽度的版面。缓存高度只给跨实例复用，
			// 已建出来的元素必须真测一遍，否则行高与画出来的文本行数不一致，相邻块会错位、文字叠在一起。
			if (slot.Element is null)
			{
				slot.Height = TryCachedHeight(slot.Block, heightKey, out double cachedInflate);
				if (!double.IsNaN(slot.Height))
				{
					// 高度缓存一并带回绘制余量：首末块的视图留白要靠它，缺了会让视图高度随 realize 跳。
					slot.Inflate = cachedInflate;
					_prefixValid = false;
					continue;
				}
			}
			EnsureElement(slot);
			// Attach before measuring so inherited font/foreground/theme resolve from this view.
			if (!slot.Attached)
			{
				AttachChild(slot.Element!);
				slot.Attached = true;
			}
			slot.Element!.Measure(new Size(width, double.PositiveInfinity));
			slot.Height = LayoutRounding.RoundToPixel(Math.Max(0, slot.Element.DesiredSize.Height), dpiScale);
			slot.Inflate = slot.Element is MarkdownParagraphView paragraph ? paragraph.PaintInflation : 0;
			// 流式帧不入缓存：尾块每帧都是新哈希（修补后缀在变），会把历史条目挤出 LRU；
			// 非尾块的高度本来就在槽位上，无需预热。
			if (!IsStreaming && !slot.Block.HasImage)
			{
				HeightCache.Store(heightKey, slot.Height, slot.Inflate);
			}
			_prefixValid = false;
		}

		EnsurePrefix();
		(double visibleTop, double visibleBottom) = GetVisibleRange();
		RealizeRange(visibleTop, visibleBottom, width, dpiScale);
		EnsurePrefix();

		return new Size(width, TotalHeight + ContentInsetTop + ContentInsetBottom);
	}

	private void RealizeRange(double visibleTop, double visibleBottom, double width, double dpiScale)
	{
		if (_slots.Count == 0)
		{
			_visibleFirst = _visibleLast = -1;
			return;
		}

		int first = Math.Max(0, FindIndexByY(visibleTop));
		int last = Math.Min(_slots.Count - 1, FindIndexByY(visibleBottom));
		bool attachedAny = false;
		// 新窗口与上一次完全不相交 = 几何跳变（外层已滚走而本控件还没重新 arrange，或反过来）。
		// 这一帧把上一次的窗口也留在附着集合里，避免中间出现一个谁都不覆盖的空档。
		bool geometryJumped = _visibleLast >= _visibleFirst && (last < _visibleFirst || first > _visibleLast);
		int holdFirst = geometryJumped ? Math.Max(0, _visibleFirst - 2) : -1;
		int holdLast = geometryJumped ? Math.Min(_slots.Count - 1, _visibleLast + 2) : -1;

		// Keep a couple of blocks attached beyond the viewport so a sub-pixel/one-block
		// oscillation at the boundary does not detach and re-attach the same element every
		// frame (which readers see as flashing).
		int attachFirst = Math.Max(0, first - 2);
		int attachLast = Math.Min(_slots.Count - 1, last + 2);
		for (int index = attachFirst; index <= attachLast; index++)
		{
			BlockSlot slot = _slots[index];
			EnsureElement(slot);
			if (!slot.Attached)
			{
				AttachChild(slot.Element!);
				slot.Attached = true;
			}
			attachedAny = true;
			if (double.IsNaN(slot.Height))
			{
				slot.Element!.Measure(new Size(width, double.PositiveInfinity));
				slot.Height = LayoutRounding.RoundToPixel(Math.Max(0, slot.Element.DesiredSize.Height), dpiScale);
				_prefixValid = false;
			}
		}

		// Keep a larger detached cache around the viewport; the streaming tail is always kept so
		// its frozen chunks survive while the reader is scrolled up. Short documents keep every
		// measured element: disposing and re-creating them costs a full text layout each, and the
		// document was already measured in one pass anyway.
		int keepFirst = Math.Max(0, first - 12);
		int keepLast = Math.Min(_slots.Count - 1, last + 12);
		bool keepAll = _slots.Count <= 256;
		for (int index = 0; index < _slots.Count; index++)
		{
			BlockSlot slot = _slots[index];
			if (slot.Element is null || (index >= attachFirst && index <= attachLast))
			{
				continue;
			}
			if (slot.Attached && IsFocusedSubtree(slot.Element))
			{
				continue;
			}
			bool keep = keepAll ||
				index >= keepFirst && index <= keepLast ||
				index >= holdFirst && index <= holdLast ||
				(IsStreaming && index == _slots.Count - 1);
			if (slot.Attached)
			{
				DetachSlot(slot, dispose: !keep);
			}
			else if (!keep)
			{
				DetachSlot(slot, dispose: true);
			}
		}

		_visibleFirst = first;
		_visibleLast = last;
		_tailElement = attachLast >= 0 && _slots[attachLast].Attached ? _slots[attachLast].Element : null;
		if (!attachedAny)
		{
			// 只在「文档非空但一个块都没附着」时上报：这是正常回收永远不走的分支，
			// 成本是一次字符串拼接，发生在即将出现空白的罕见帧上。
			NothingRealized?.Invoke(
				$"blocks={_slots.Count} window=({visibleTop:0},{visibleBottom:0}) " +
				$"bounds={Bounds} scroll=({_scroll?.VerticalOffset:0},{_scroll?.ViewportHeight:0}) " +
				$"height={TotalHeight:0}");
		}
	}

	private void EnsurePrefix()
	{
		if (_prefixValid)
		{
			return;
		}
		if (_prefix.Length < _slots.Count + 1)
		{
			_prefix = new double[Math.Max(_slots.Count + 1, _prefix.Length * 2)];
		}
		double spacing = Math.Max(0, _theme.BlockSpacing);
		double sum = 0;
		_prefix[0] = 0;
		// 逐帧对全部块重算前缀和：span 化后内层循环只剩一次数组边界检查。
		Span<BlockSlot> slots = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_slots);
		Span<double> prefix = _prefix;
		for (int index = 0; index < slots.Length; index++)
		{
			double height = double.IsNaN(slots[index].Height) ? FallbackEstimate : slots[index].Height;
			slots[index].Top = sum;
			sum += height + spacing;
			prefix[index + 1] = sum;
		}
		_prefixValid = true;
	}

	private int FindIndexByY(double offset)
	{
		int count = _slots.Count;
		if (count == 0)
		{
			return 0;
		}
		if (double.IsPositiveInfinity(offset))
		{
			return count - 1;
		}
		offset = Math.Clamp(offset, 0, _prefix[count]);
		int low = 0;
		int high = count - 1;
		while (low < high)
		{
			int middle = low + (high - low + 1) / 2;
			if (_prefix[middle] <= offset)
			{
				low = middle;
			}
			else
			{
				high = middle - 1;
			}
		}
		return low;
	}

	private (double Top, double Bottom) GetVisibleRange()
	{
		double top;
		double bottom;
		if (_scroll is not null && _scroll.ViewportHeight > 0)
		{
			top = _scroll.Bounds.Y + _scroll.Padding.Top - Bounds.Y - ContentInsetTop;
			bottom = top + _scroll.ViewportHeight;
		}
		else if (Bounds.Height > 0)
		{
			top = 0;
			bottom = Math.Max(1, Bounds.Height - ContentInsetTop - ContentInsetBottom);
		}
		else
		{
			top = 0;
			bottom = 400;
		}
		double height = Math.Max(1, bottom - top);
		double overscan = Math.Max(height, 600);
		top -= overscan;
		bottom += overscan;

		// 布局中间态保护：外层视口或本控件的位置只有一边是新的（滚动已生效、本控件还没重新
		// arrange，或反过来），于是算出的窗口会整体落在文档之外。照那种窗口 realize 会把
		// 可见块换成文档一端的少数块，正文瞬间空白。这里沿用上一次的窗口；本轮 arrange 拿到
		// 最终几何后，ArrangeContent 会按真实窗口就地补齐（见 ArrangeContent 的注释）。
		double total = _prefixValid && _slots.Count > 0 ? _prefix[_slots.Count] : 0;
		if (total > 0 && _visibleFirst >= 0 && (bottom < 0 || top > total))
		{
			return (_slots[_visibleFirst].Top,
				_slots[_visibleLast].Top + _slots[_visibleLast].Height);
		}

		return (top, bottom);
	}

	protected override void ArrangeContent(Rect bounds)
	{
		// 段落按绘制时的裁剪框做视口裁剪，录下的内容只包含录制当时的可见 chunk。
		// 视口相对内容移动（滚动、行搬家、窗口变高）后旧录制会缺块，得让段落重录一次。
		InvalidateParagraphsForViewportChange(bounds);
		double beforeHeight = TotalHeight;
		int previousFirst = _visibleFirst;
		int previousLast = _visibleLast;
		double measureWidth = double.IsFinite(_measureWidth) && _measureWidth > 0 ? _measureWidth : bounds.Width;
		bool unmeasured = ArrangeAttachedContent(bounds, measureWidth);

		if (_slots.Count == 0)
		{
			return;
		}

		(double top, double bottom) = GetVisibleRange();
		int first = Math.Max(0, FindIndexByY(top));
		int last = Math.Min(_slots.Count - 1, FindIndexByY(bottom));
		if (first == _visibleFirst && last == _visibleLast)
		{
			if (unmeasured)
			{
				InvalidateMeasure();
			}
			return;
		}

		// 没有真实外层视口时（单测里直接 Pump 的孤立刻，或控件还没挂进 ScrollViewer），
		// GetVisibleRange 会退化到“整个控件当视口”，就地补齐会变成全部 realize。
		// 须回退到原有语义：标脏等下一轮 measure。
		if (_scroll is not { ViewportHeight: > 0 })
		{
			InvalidateMeasure();
			return;
		}

		// 就地补齐，不等下一轮 measure。
		// RealizeRange 在 measure 阶段跑，那时本控件的 Bounds 还是上一轮 arrange 的位置；跳滚叠加
		// 外层变高虚拟化呈现修正行高后，算出的窗口会整体偏离视口一个步长，把视口上方的块 detach 掉，
		// 本帧就呈现为成段空白（分析见 docs/issues/scroll-up-blank-realize-window-lag.md）。
		// 到 arrange 这一步 bounds 已经是本轮的最终值（框架先写 Bounds 再进 ArrangeCore），所以在这里
		// 按真实窗口把块补回来并直接就位，呈现前正文就是完整的。
		// 这里不改成「只 InvalidateMeasure 等下一轮」：实测在「变高呈现 → 条目容器 → 本控件」这条链上，
		// 标脏确实传到了 Window、循环也多跑了一轮，但那一轮没有重新走进本控件（外层按相同约束短路），
		// 帧仍然带着旧窗口呈现出去。简化场景下框架会补测，跨虚拟化祖先时不成立，所以补齐必须就地做完。
		// 宽度沿用 measure 用的那个（_measureWidth），避免拿 arrange 宽与 wrap 宽不一致反复改高。
		double realizeWidth = double.IsFinite(_measureWidth) && _measureWidth > 0 ? _measureWidth : bounds.Width;
		RealizeRange(top, bottom, realizeWidth, GetDpi() / 96.0);
		EnsurePrefix();
		unmeasured |= ArrangeAttachedContent(bounds, realizeWidth);

		// 新补回来的块可能报出与估算不同的真实高度：高度、可见窗口或未测块变化时才让外层
		// extent 走正常路径更新。无条件标脏会在「变高虚拟化呈现于 arrange 中测量行」的路径上
		// 每轮重新安排，布局永不收敛（窗口卡在加载提示、CPU 100%）。
		if (unmeasured || previousFirst != _visibleFirst || previousLast != _visibleLast ||
			Math.Abs(TotalHeight - beforeHeight) > 0.01)
		{
			InvalidateMeasure();
		}
	}

	private bool ArrangeAttachedContent(Rect bounds, double contentWidth)
	{
		bool unmeasured = false;
		// 内容整体让出 ContentInsetTop：顶部的选区底色溢出落在自己的留白里，不压上面的视图。
		double originY = bounds.Y + ContentInsetTop;
		foreach (BlockSlot slot in _slots)
		{
			if (!slot.Attached || slot.Element is null)
			{
				continue;
			}
			if (double.IsNaN(slot.Height))
			{
				// 还没测过的高度不能拿去做排布矩形：NaN 会把 Bounds 写成 NaN，
				// 随后一帧要么不画、要么沿用旧位置画（旧文本叠在新内容上）。留给下一轮测量。
				unmeasured = true;
				continue;
			}
			slot.Element.Arrange(new Rect(bounds.X, originY + slot.Top, contentWidth, slot.Height));
		}
		return unmeasured;
	}

	/// <summary>把每个块纵向裁到它排布到的矩形与本视图之内，块长高后压不到下一块或下一行上。</summary>
	protected override ChildClip? GetChildClip(UIElement child)
	{
		// 视图还没被安排（宽高为 0 或 NaN）时什么都不画：块元素可能已有内容与上一轮版面，
		// 放出去就整块浮在别的视图上。等这一轮 arrange 落到它自己的矩形里。
		if (!(Bounds.Width > 0) || !(Bounds.Height > 0))
		{
			return new ChildClip(Rect.Empty);
		}
		// 尾块也裁：视图下面可能还有别的视图（思考视图的下方就是正文），测量晚一帧时
		// 越界绘制会直接压在它们身上。代价是那一帧尾块只露旧高度以内的内容。
		// 纵向余量给选区底色（半行距）与行内代码底色，跟着块自己的行距走，上限一个块间距；
		// 横向 8 DIP 给列表标记与行内 chip。余量不越出视图上下边。
		double margin = CeilToPixel(Math.Min(PaintInflationLimit,
			Math.Max(3, child is MarkdownParagraphView paragraph ? paragraph.PaintInflation : 0)));
		double top = Math.Max(Bounds.Top, child.Bounds.Top - margin);
		double bottom = Math.Min(Bounds.Bottom, child.Bounds.Bottom + margin);
		if (!(bottom > top))
		{
			return new ChildClip(Rect.Empty);
		}
		return new ChildClip(new Rect(Bounds.X - 8, top, Bounds.Width + 16, bottom - top));
	}

	internal ChildClip? ChildClipForTest(UIElement child) => GetChildClip(child);

	/// <summary>流式期最后一块：元素可以照画，但绘制被裁在本视图之内。</summary>
	internal FrameworkElement? TailElementForTest => _tailElement;

	protected override void OnRender(IGraphicsContext context)
	{
		base.OnRender(context);
		if (PaintProbeEnabled)
		{
			Console.WriteLine(
				$"paint {System.Diagnostics.Stopwatch.GetTimestamp()} boundsY={Bounds.Y:F0} attached={RealizedBlockCount}/{_slots.Count}");
		}
	}

	internal static bool PaintProbeEnabled;

	bool IVisualTreeHost.VisitChildren(Func<Element, bool> visitor)
	{
		foreach (BlockSlot slot in _slots)
		{
			if (slot.Attached && slot.Element is not null && !visitor(slot.Element))
			{
				return false;
			}
		}
		return true;
	}

	bool ILogicalTreeHost.VisitLogicalChildren(Func<Element, bool> visitor) => ((IVisualTreeHost)this).VisitChildren(visitor);

	private void EnsureScrollSubscription()
	{
		ScrollViewer? scroll = FindScrollViewer();
		if (ReferenceEquals(scroll, _scroll))
		{
			return;
		}
		if (_scroll is not null)
		{
			_scroll.ScrollChanged -= OnScrollChanged;
		}
		_scroll = scroll;
		if (_scroll is not null)
		{
			_scroll.ScrollChanged += OnScrollChanged;
		}
	}

	private ScrollViewer? FindScrollViewer()
	{
		for (Element? current = Parent; current is not null; current = current.Parent)
		{
			if (current is ScrollViewer scroll)
			{
				return scroll;
			}
		}
		return null;
	}

	private double _paintViewportX = double.NaN;
	private double _paintViewportY = double.NaN;
	private double _paintViewportHeight = double.NaN;
	private uint _paintViewportDpi;

	/// 视口矩形（窗口坐标）与内容位置的关系变了，就重录已挂载的段落：
	/// 像素级滚动与祖先搬家都会改 Bounds 的 X/Y，视口高变化改 ScrollViewer.ViewportHeight。
	private void InvalidateParagraphsForViewportChange(Rect bounds)
	{
		double height = _scroll?.ViewportHeight ?? double.NaN;
		uint dpi = GetDpi();
		if (bounds.X == _paintViewportX && bounds.Y == _paintViewportY && height == _paintViewportHeight && dpi == _paintViewportDpi)
		{
			return;
		}
		_paintViewportX = bounds.X;
		_paintViewportY = bounds.Y;
		_paintViewportHeight = height;
		_paintViewportDpi = dpi;
		InvalidatePaintedParagraphs();
	}

	private void InvalidatePaintedParagraphs()
	{
		foreach (BlockSlot slot in _slots)
		{
			if (slot.Attached && slot.Element is not null)
			{
				InvalidateParagraphPaint(slot.Element);
			}
		}
	}

	private static void InvalidateParagraphPaint(Element element)
	{
		// 录制内容只含录制时与裁剪框相交的 chunk；段落被完全裁掉时录的是空内容，
		// 所以所有段落都标脏，不能只挑多 chunk 的。记录只写命令，重建成本很低。
		if (element is MarkdownParagraphView paragraph)
		{
			paragraph.InvalidateVisual();
			return;
		}
		if (element is IVisualTreeHost host)
		{
			host.VisitChildren(child =>
			{
				InvalidateParagraphPaint(child);
				return true;
			});
		}
	}

	private void OnScrollChanged()
	{
		if (_disposed)
		{
			return;
		}

		InvalidateMeasure();
	}

	private bool IsFocusedSubtree(FrameworkElement element)
	{
		return FindVisualRoot() is Window window &&
			window.FocusManager.FocusedElement is UIElement focused &&
			VisualTree.IsInSubtreeOf(focused, element);
	}

	private void DetachSlot(BlockSlot slot, bool dispose)
	{
		if (slot.Attached && slot.Element is not null)
		{
			DetachChild(slot.Element);
			slot.Attached = false;
		}
		if (dispose && slot.Element is not null)
		{
			DisposeTree(slot.Element);
			slot.Element = null;
		}
	}

	internal static void DisposeTree(Element element)
	{
		if (element is IVisualTreeHost host)
		{
			List<Element> children = [];
			host.VisitChildren(child =>
			{
				children.Add(child);
				return true;
			});
			foreach (Element child in children)
			{
				DisposeTree(child);
			}
		}
		(element as IDisposable)?.Dispose();
	}

	protected override void OnParentChanged()
	{
		base.OnParentChanged();
		RestoreAfterReattach(Parent is not null);
	}

	protected override void OnVisualRootChanged(Element? oldRoot, Element? newRoot)
	{
		base.OnVisualRootChanged(oldRoot, newRoot);
		RestoreAfterReattach(newRoot is not null);
	}

	private void RestoreAfterReattach(bool attached)
	{
		if (!attached || _disposed || _slots.Count == 0)
		{
			return;
		}
		// A virtualized row may be detached and reattached with the view intact. While it was
		// offscreen RealizeRange may have detached its visible blocks; a cached measure would
		// skip the realize pass and paint an empty Markdown surface until the next scroll.
		InvalidateMeasure();
		InvalidateVisual();
		InvalidatePaintedParagraphs();
	}

	protected override void OnDispose()
	{
		_disposed = true;
		if (_scroll is not null)
		{
			_scroll.ScrollChanged -= OnScrollChanged;
			_scroll = null;
		}
		foreach (BlockSlot slot in _slots)
		{
			DisposeSlot(slot);
		}
		_slots.Clear();
		_slotsScratch.Clear();
		_document = null;
		_streamSource = null;
		_streamMaterialized = null;
		_pendingLinkFocus = null;
		_defaultContextMenu?.Dispose();
		_defaultContextMenu = null;
		FocusableElementCreated = null;
		CodeTextCreated = null;
		CodeBlockFactory = null;
		_imageResolver = null;
		LinkRequested = null;
		ImageRequested = null;
		SelectionChanged = null;
		Copying = null;
		ParseFailed = null;
		base.OnDispose();
	}

	private sealed class BlockSlot
	{
		public MarkdownBlock Block = null!;
		public double Height = double.NaN;
		public double Top;
		// 块自己报告的可绘制溢出（选区底色超出自身矩形多少），视图用它留裁剪余量与首末留白。
		public double Inflate;
		public FrameworkElement? Element;
		public bool Attached;
		public int TextUnit = -1;
		public int Generation;
	}

	private readonly record struct MeasureKey(
		string FontFamily,
		double FontSize,
		FontWeight Weight,
		FontStyle Style,
		uint Dpi,
		// 实际行距进键：主题实例与 provider 委托都可以不变，设置里一改行距数值就变了。
		// 不进键的话旧行高的缓存条目会被当成命中，块高与版面打架（叠字）。
		double LineHeightScale,
		double HeadingLineHeightScale,
		MarkdownTheme Theme,
		MarkdownOptions Options);
}

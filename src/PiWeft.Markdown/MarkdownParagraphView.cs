using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Resources;
using Aprillz.MewUI.Text;

namespace PiWeft.Markdown;

internal interface ISelectableText
{
	int TextUnit { get; set; }
	int TextLength { get; }
	Rect Bounds { get; }
	int OffsetAt(Point windowPoint);
	(int Start, int End) WordAt(int offset);
	void SetSelection(int start, int end);
}

/// A paragraph laid out in stable chunks. Only the last chunk (the open line) is re-laid out when
/// text is appended; chunks ending on a closed line are frozen and their text layouts are reused.
/// Image runs render as scaled images stacked below the text; each is loaded through the host
/// resolver and re-measures the enclosing block when it arrives.
internal sealed class MarkdownParagraphView : TextElement, ISelectableText, IVisualTreeHost
{
	// The open chunk stays small enough that one append costs a few milliseconds at most.
	private const int MaxOpenChars = 2048;
	private const int MaxOpenLines = 64;
	private const double UnwrappedWidth = 1_000_000;

	private readonly List<Chunk> _chunks = [];
	private readonly List<Rect> _rangeBounds = [];
	private readonly List<Rect> _selectionRects = [];
	private readonly List<ImageSlot> _images = [];
	private readonly Dictionary<string, ImageSource?> _resolvedImages = [];
	private readonly HashSet<string> _pendingImages = [];
	private CancellationTokenSource? _imageCancellation;
	private MarkdownBlock _block = null!;
	private string _text = string.Empty;
	private MarkdownRun[] _runs = [];
	private int[] _runStarts = [];
	private LinkRun[] _links = [];
	private MarkdownTheme _theme = new();
	private Action<MarkdownRun>? _activate;
	private Func<MarkdownImageRequest, CancellationToken, ValueTask<ImageSource?>>? _resolveImage;
	private Action<MarkdownParagraphView>? _imageLayoutChanged;
	private Action<MarkdownRun, ImageSource?>? _activateImage;
	private Uri? _baseUri;
	private double _width = double.NaN;
	private uint _dpi;
	private double _lineSpacing;
	// 半个行距：版面重建时算一次，绘制/排块阶段只读字段。
	private double _paintInflation;
	private TextRunStyle _style;
	private ITextEngine? _engine;
	private int _selectionStart;
	private int _selectionEnd;
	private int _focusedLink;
	private int _pressedLink = -1;
	private int _pressedImage = -1;
	private bool _plainCode;
	private bool _wrap = true;
	private double _fontScale = 1;

	internal MarkdownParagraphView()
	{
		Focusable = false;
	}

	public int TextUnit { get; set; } = -1;
	public int TextLength => _text.Length;
	internal string Text => _text;
	internal int LinkCount => _links.Length;
	internal int FocusedLink => _focusedLink;
	internal int ChunkCount => _chunks.Count;
	internal MarkdownBlock Block => _block;
	internal void RefreshBlock(MarkdownBlock block)
	{
		if (ReferenceEquals(_block, block))
		{
			return;
		}
		// The model hash matched, so the presentation is identical. Only source offsets may have
		// moved (a block was inserted before this one); shift the existing runs instead of
		// rebuilding metadata and allocating new arrays for every unchanged block each frame.
		int delta = block.SourceStart - _block.SourceStart;
		if (CanShiftSourceOffsets(_block, block, delta))
		{
			_block = block;
			if (delta == 0)
			{
				return;
			}
			for (int index = 0; index < _runs.Length; index++)
			{
				MarkdownRun run = _runs[index];
				if (run.SourceStart >= 0)
				{
					_runs[index] = run with { SourceStart = run.SourceStart + delta };
				}
			}
			for (int index = 0; index < _links.Length; index++)
			{
				LinkRun link = _links[index];
				if (link.Run.SourceStart >= 0)
				{
					_links[index] = link with { Run = link.Run with { SourceStart = link.Run.SourceStart + delta } };
				}
			}
			return;
		}

		_block = block;
		RebuildRuns(block);
	}

	private static bool CanShiftSourceOffsets(MarkdownBlock oldBlock, MarkdownBlock newBlock, int delta)
	{
		if (oldBlock.Runs.Count != newBlock.Runs.Count)
		{
			return false;
		}
		for (int index = 0; index < oldBlock.Runs.Count; index++)
		{
			MarkdownRun oldRun = oldBlock.Runs[index];
			MarkdownRun newRun = newBlock.Runs[index];
			if (oldRun.SourceLength != newRun.SourceLength)
			{
				return false;
			}
			if (oldRun.SourceStart >= 0 && newRun.SourceStart != oldRun.SourceStart + delta)
			{
				return false;
			}
			if (oldRun.SourceStart < 0 && newRun.SourceStart >= 0)
			{
				return false;
			}
		}
		return true;
	}
	internal (int Start, int End) SelectionRange => (_selectionStart, _selectionEnd);
	/// Layout width assigned by EnsureLayout; NaN until the paragraph was measured, so a
	/// NaN here on a realized element means it would render blank.
	internal double LayoutWidthForTest => _width;

	/// <summary>排出来的文本是否装得进父级给的高度；装不下时由 <see cref="ShouldDraw"/> 决定这一帧画不画。</summary>
	internal bool FitsArrangedHeight => Bounds.Height <= 0.5 || TextHeight() <= Bounds.Height + 0.5;

	/// 选区底色上下各扩半个行距（见 <see cref="DrawSelection"/>），会越出本块矩形。
	/// 祖先排块与裁剪按它留余量：少了就把行首、行尾的选区底色切掉一条。
	/// 版面重建时预存：绘制阶段每个块每帧读一次，不再现算除法。
	internal double PaintInflation => _paintInflation;

	/// <summary>
	/// 这一帧要不要画。测量晚一帧时版面已经比排布矩形高：定稿后不画，等下一次测量补行高；
	/// 流式期照画，超出排布矩形的部分由 <see cref="MarkdownView"/> 裁掉。不画的话这一段熬空一帧，
	/// 流式内容每帧都在长，读者看到的是正文闪。
	/// </summary>
	internal bool ShouldDraw => IsStreaming || FitsArrangedHeight;
	internal bool IsStreaming { get; set; }
	internal IReadOnlyList<MarkdownRun> Runs => _runs;
	internal void SetBlock(
		MarkdownBlock block,
		MarkdownTheme theme,
		Action<MarkdownRun>? activate,
		Uri? baseUri,
		bool plainCode,
		bool wrap,
		double fontScale)
	{
		_block = block;
		_theme = theme;
		_activate = activate;
		_baseUri = baseUri;
		_plainCode = plainCode;
		_wrap = wrap;
		_fontScale = fontScale;

		string text = block.Text;
		string oldText = _text;
		MarkdownRun[] oldRuns = _runs;
		int[] oldRunStarts = _runStarts;
		_text = text;
		RebuildRuns(block);

		if (_chunks.Count == 0)
		{
			_chunks.Add(new Chunk(0, _text.Length));
		}
		else
		{
			// Keep every frozen chunk that lies entirely before the first changed offset. The
			// changed tail (new text, a closing delimiter, a restyled run, or a rewrite) is
			// re-laid out from the chunk that contains it, so streaming and edits stay
			// proportional to one chunk instead of the whole paragraph.
			int commonText = CommonPrefixLength(oldText, _text);
			int firstChanged = Math.Min(
				commonText,
				FirstChangedOffset(oldRuns, oldRunStarts, _runs, oldText.Length));
			if (firstChanged <= 0)
			{
				ReleaseChunks();
				_chunks.Clear();
				_chunks.Add(new Chunk(0, _text.Length));
			}
			else
			{
				int keep = 0;
				while (keep < _chunks.Count && _chunks[keep].End <= firstChanged)
				{
					keep++;
				}
				if (keep == _chunks.Count)
				{
					// Pure append (or a run change exactly at the end): extend the open chunk
					// instead of starting a new one at the old end, which would split its last
					// line and add a fake line break.
					Chunk last = _chunks[^1];
					last.End = _text.Length;
					last.Text = null;
					last.Layout = null;
				}
				else
				{
					ReleaseChunksFrom(keep);
					_chunks.RemoveRange(keep, _chunks.Count - keep);
					int start = _chunks.Count == 0 ? 0 : _chunks[^1].End;
					if (start > _text.Length)
					{
						start = 0;
					}
					_chunks.Add(new Chunk(start, _text.Length));
				}
			}
		}
		InvalidateMeasure();
		InvalidateVisual();
	}

	private static int CommonPrefixLength(string oldText, string newText)
	{
		int limit = Math.Min(oldText.Length, newText.Length);
		int index = 0;
		while (index < limit && oldText[index] == newText[index])
		{
			index++;
		}
		return index;
	}

	private void ReleaseChunksFrom(int index)
	{
		if (_engine is null)
		{
			return;
		}
		for (int chunkIndex = index; chunkIndex < _chunks.Count; chunkIndex++)
		{
			_engine.ManagedCache.ReleaseOwner(_chunks[chunkIndex]);
		}
	}

	private static int FirstChangedOffset(
		MarkdownRun[] oldRuns,
		int[] oldStarts,
		MarkdownRun[] newRuns,
		int oldLength)
	{
		if (oldRuns.Length == 0)
		{
			return 0;
		}
		int common = 0;
		while (common < oldRuns.Length && common < newRuns.Length && SamePresentation(oldRuns[common], newRuns[common]))
		{
			common++;
		}
		if (common == oldRuns.Length)
		{
			// All old runs are unchanged; only the tail after them can be new.
			return oldLength;
		}
		return common < oldStarts.Length ? oldStarts[common] : oldLength;
	}

	private static bool SamePresentation(MarkdownRun left, MarkdownRun right)
		=> string.Equals(left.Text, right.Text, StringComparison.Ordinal) &&
			left.Style == right.Style &&
			string.Equals(left.Url, right.Url, StringComparison.Ordinal) &&
			string.Equals(left.Title, right.Title, StringComparison.Ordinal) &&
			left.Image == right.Image &&
			left.TaskChecked == right.TaskChecked;

	private void RebuildRuns(MarkdownBlock block)
	{
		_paintsVersion++;
		_runs = block.Runs.Count == 0 ? [] : block.Runs.ToArray();
		_runStarts = new int[_runs.Length];
		// Most streamed paragraphs have neither links nor images. Allocating two empty Lists (and
		// RebuildImages' dictionary/list) for every such frame was pure GC pressure.
		List<LinkRun>? links = null;
		List<ImageSlot>? images = null;
		int offset = 0;
		for (int index = 0; index < _runs.Length; index++)
		{
			_runStarts[index] = offset;
			MarkdownRun run = _runs[index];
			int length = VisualText(run).Length;
			if (length > 0 && run.Url is not null)
			{
				(links ??= []).Add(new LinkRun(offset, length, run));
			}
			if (run.Image && run.Url is not null && length > 0)
			{
				(images ??= []).Add(new ImageSlot(run));
			}
			offset += length;
		}
		_links = links is null ? [] : links.ToArray();
		if (images is not null) RebuildImages(images);
		else if (_images.Count > 0) RebuildImages([]);
		_focusedLink = _links.Length == 0 ? 0 : Math.Clamp(_focusedLink, 0, _links.Length - 1);
		_pressedLink = -1;
		_pressedImage = -1;
		Focusable = _links.Length > 0;
		BeginImageResolution();
	}

	private void AttachImageElement(ImageSlot slot)
	{
		Image image = new()
		{
			StretchMode = Stretch.Uniform,
			IsVisible = false,
		};
		slot.Element = image;
		AttachChild(image);
		if (_resolvedImages.TryGetValue(slot.Run.Url!, out ImageSource? source))
		{
			ApplyImageSource(slot, source);
		}
	}

	private void ApplyImageSource(ImageSlot slot, ImageSource? source)
	{
		slot.Source = source;
		if (slot.Element is { } image)
		{
			image.Source = source;
			image.IsVisible = source is not null;
		}
	}

	private void ReleaseImages()
	{
		foreach (ImageSlot slot in _images)
		{
			if (slot.Element is { } image)
			{
				slot.Element = null;
				DetachChild(image);
				DisposeTreeOf(image);
			}
		}
		_images.Clear();
	}

	private void DisposeTreeOf(Element element)
	{
		(element as IDisposable)?.Dispose();
	}

	/// Rebuilds the image slots after a run remap. Elements for URLs that persist across
	/// revisions are reused — a streaming tail re-maps the paragraph's runs every frame, and the
	/// image element plus its decoded source must survive that.
	private void RebuildImages(List<ImageSlot> next)
	{
		if (next.Count == 0 && _images.Count == 0) return;
		Dictionary<string, ImageSlot> reusable = new(StringComparer.Ordinal);
		foreach (ImageSlot slot in _images)
		{
			if (slot.Run.Url is { } url)
			{
				reusable[url] = slot;
			}
		}
		List<ImageSlot> stale = [.. _images];
		_images.Clear();
		foreach (ImageSlot slot in next)
		{
			if (slot.Run.Url is { } url && reusable.TryGetValue(url, out ImageSlot? existing))
			{
				slot.Element = existing.Element;
				slot.Source = existing.Source;
				stale.Remove(existing);
			}
			_images.Add(slot);
		}
		foreach (ImageSlot slot in stale)
		{
			if (slot.Element is { } image)
			{
				slot.Element = null;
				DetachChild(image);
				DisposeTreeOf(image);
			}
		}
		foreach (ImageSlot slot in _images)
		{
			if (slot.Element is null)
			{
				AttachImageElement(slot);
			}
		}
	}

	private void BeginImageResolution()
	{
		if (_resolveImage is null || _images.Count == 0)
		{
			return;
		}
		_imageCancellation ??= new CancellationTokenSource();
		foreach (ImageSlot slot in _images)
		{
			string url = slot.Run.Url!;
			if (slot.Source is not null || _resolvedImages.ContainsKey(url) || !_pendingImages.Add(url))
			{
				continue;
			}
			_ = ResolveImageSlotAsync(slot);
		}
	}

	private async Task ResolveImageSlotAsync(ImageSlot slot)
	{
		string url = slot.Run.Url!;
		CancellationToken cancellation = _imageCancellation?.Token ?? default;
		try
		{
			var request = new MarkdownImageRequest(url, ResolveImageUri(url, _baseUri), _width);
			ImageSource? source = await _resolveImage!(request, cancellation);
			if (cancellation.IsCancellationRequested)
			{
				return;
			}
			_pendingImages.Remove(url);
			_resolvedImages[url] = source;
			bool changed = false;
			foreach (ImageSlot current in _images)
			{
				if (string.Equals(current.Run.Url, url, StringComparison.Ordinal))
				{
					changed |= !ReferenceEquals(current.Source, source);
					ApplyImageSource(current, source);
				}
			}
			if (changed)
			{
				InvalidateMeasure();
				InvalidateVisual();
				_imageLayoutChanged?.Invoke(this);
			}
		}
		catch (OperationCanceledException)
		{
			_pendingImages.Remove(url);
		}
		catch (Exception)
		{
			// Remember the failure so a broken URL is not re-requested on every streaming frame.
			_pendingImages.Remove(url);
			_resolvedImages[url] = null;
		}
	}

	private static Uri? ResolveImageUri(string url, Uri? baseUri)
	{
		if (Uri.TryCreate(url, UriKind.Absolute, out Uri? absolute))
		{
			return absolute;
		}
		return baseUri?.IsAbsoluteUri == true && Uri.TryCreate(baseUri, url, out Uri? resolved) ? resolved : null;
	}

	private int HitImage(Point position)
	{
		if (!Bounds.Contains(position))
		{
			return -1;
		}
		for (int index = 0; index < _images.Count; index++)
		{
			ImageSlot slot = _images[index];
			if (slot.Source is not null && slot.Bounds.Contains(position))
			{
				return index;
			}
		}
		return -1;
	}

	private static string VisualText(MarkdownRun run) => run.Image && run.Text.Length == 0 ? "\uFFFC" : run.Text;

	private void ReleaseChunks()
	{
		if (_engine is not null)
		{
			foreach (Chunk chunk in _chunks)
			{
				_engine.ManagedCache.ReleaseOwner(chunk);
			}
		}
	}

	internal void FocusLink(int index)
	{
		if (_links.Length == 0)
		{
			return;
		}
		_focusedLink = Math.Clamp(index, 0, _links.Length - 1);
		Focus();
		InvalidateVisual();
	}

	/// Wires image loading. Called once when the view creates the element; the delegates survive
	/// every block refresh.
	internal void ConfigureImages(
		Func<MarkdownImageRequest, CancellationToken, ValueTask<ImageSource?>>? resolveImage,
		Action<MarkdownParagraphView>? imageLayoutChanged,
		Action<MarkdownRun, ImageSource?>? activateImage)
	{
		_resolveImage = resolveImage;
		_imageLayoutChanged = imageLayoutChanged;
		_activateImage = activateImage;
	}

	bool IVisualTreeHost.VisitChildren(Func<Element, bool> visitor)
	{
		foreach (ImageSlot slot in _images)
		{
			if (slot.Element is { } image && !visitor(image))
			{
				return false;
			}
		}
		return true;
	}

	public int OffsetAt(Point windowPoint)
	{
		if (_chunks.Count == 0)
		{
			return 0;
		}
		double localY = windowPoint.Y - Bounds.Y;
		if (localY <= 0)
		{
			return 0;
		}
		for (int index = 0; index < _chunks.Count; index++)
		{
			Chunk chunk = _chunks[index];
			ITextLayout layout = chunk.Layout!;
			if (localY < chunk.Top + layout.ContentHeight || index == _chunks.Count - 1)
			{
				double within = Math.Clamp(localY - chunk.Top, 0, Math.Max(0, layout.ContentHeight - 0.01));
				CharacterHit hit = layout.HitTestPoint(new Point(windowPoint.X - Bounds.X, within));
				return Math.Clamp(chunk.Start + hit.InsertionIndex, chunk.Start, chunk.End);
			}
		}
		return _text.Length;
	}

	public (int Start, int End) WordAt(int offset)
	{
		offset = Math.Clamp(offset, 0, _text.Length);
		if (_text.Length == 0)
		{
			return (0, 0);
		}
		int probe = Math.Min(offset, _text.Length - 1);
		if (!IsWordCharacter(_text[probe]))
		{
			int end = probe + 1;
			if (end < _text.Length && char.IsSurrogatePair(_text[probe], _text[end]))
			{
				end++;
			}
			return (probe, end);
		}
		int start = probe;
		while (start > 0 && IsWordCharacter(_text[start - 1]))
		{
			start--;
		}
		int finish = probe + 1;
		while (finish < _text.Length && IsWordCharacter(_text[finish]))
		{
			finish++;
		}
		return (start, finish);
	}

	private static bool IsWordCharacter(char value) => char.IsLetterOrDigit(value) || value == '_';

	public void SetSelection(int start, int end)
	{
		start = Math.Clamp(start, 0, _text.Length);
		end = Math.Clamp(end, 0, _text.Length);
		if (end <= start)
		{
			start = 0;
			end = 0;
		}
		if (start == _selectionStart && end == _selectionEnd)
		{
			return;
		}
		_selectionStart = start;
		_selectionEnd = end;
		InvalidateVisual();
	}

	private void EnsureLayout(double width)
	{
		double targetWidth = _wrap && double.IsFinite(width) ? Math.Max(1, width) : UnwrappedWidth;
		var engine = GetGraphicsFactory().TextEngine;
		// FontWeight is the inherited property: headings and table headers set it on the element,
		// so a header cell actually renders bold instead of silently using Normal.
		var style = new TextRunStyle(
			FontFamily,
			FontSize * _fontScale,
			FontWeight,
			FontStyle == FontStyle.Italic);
		uint dpi = GetDpi();
		// Every chunk of this paragraph shares one leading value: it is a property of the block's
		// font size, not of the text, so it is resolved once per layout pass.
		var lineSpacing = ResolveLineSpacing(engine, style, dpi);

		if (_engine is not null && !ReferenceEquals(_engine, engine))
		{
			foreach (Chunk chunk in _chunks)
			{
				_engine.ManagedCache.ReleaseOwner(chunk);
			}
		}
		// 行距也是布局输入：只改行距（字号、宽度不变）时也要重建 chunk，
		// 否则缓存的 TextLayout 会继续用旧 leading。
		if (_width != targetWidth || _dpi != dpi || _style != style || _lineSpacing != lineSpacing ||
			!ReferenceEquals(_engine, engine))
		{
			_width = targetWidth;
			_dpi = dpi;
			_style = style;
			_lineSpacing = lineSpacing;
			_paintInflation = lineSpacing > 0 ? lineSpacing / 2 : 0;
			_engine = engine;
			foreach (Chunk chunk in _chunks)
			{
				engine.ManagedCache.ReleaseOwner(chunk);
				chunk.Layout = null;
			}
		}
		_engine = engine;

		if (_chunks.Count == 0)
		{
			_chunks.Add(new Chunk(0, _text.Length));
		}

		for (int index = 0; index < _chunks.Count; index++)
		{
			Chunk chunk = _chunks[index];
			if (chunk.Layout is not null)
			{
				continue;
			}
			// 一次性载入的超长段落（或一次大块追加）先按真实行起点切成预算内的 chunk，再逐个建版面。
			// 直接给整段建版面在样式 run 多时是平方级（文本引擎逐字线性查样式），而且会留下一个
			// 无法被视口裁剪跳过的巨型块。
			if (chunk.End - chunk.Start > MaxOpenChars)
			{
				List<Chunk>? pieces = SplitOversizedChunk(chunk, engine, style, dpi, targetWidth);
				if (pieces is not null)
				{
					_chunks.RemoveAt(index);
					_chunks.InsertRange(index, pieces);
					continue;
				}
			}
			chunk.Text ??= _text.Substring(chunk.Start, chunk.End - chunk.Start);
			chunk.Layout = CreateLayout(chunk, engine, style, dpi, targetWidth);
		}

		// Freeze closed lines when the open chunk grows past the budget. Splitting at the last
		// line's start keeps the open chunk to exactly the line that can still change.
		while (TrySplitOpenChunk(engine, style, dpi, targetWidth))
		{
		}

		double top = 0;
		for (int index = 0; index < _chunks.Count; index++)
		{
			Chunk chunk = _chunks[index];
			chunk.Top = top;
			top += chunk.Layout!.ContentHeight;
			// A chunk boundary is a line boundary, and the engine only puts leading *between* the
			// lines it knows about: without this the frozen chunk swallows the gap that a single
			// pass would have produced, and a streamed paragraph ends up shorter than the same
			// text laid out at once.
			if (index < _chunks.Count - 1)
			{
				top += _lineSpacing;
			}
		}
	}

	private ITextLayout CreateLayout(Chunk chunk, ITextEngine engine, TextRunStyle style, uint dpi, double width, bool cache = true)
	{
		var request = new TextLayoutRequest
		{
			Text = chunk.Text.AsMemory(),
			DefaultStyle = style,
			Dpi = dpi,
			Runs = (IReadOnlyList<GeometryStyleRun>?)BuildStyleRuns(chunk, style) ?? Array.Empty<GeometryStyleRun>(),
			Paragraph = new TextParagraphStyle
			{
				MaxWidth = width,
				Wrapping = _wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
				Alignment = _block.Alignment,
				LineSpacing = _lineSpacing
			}
		};
		return cache
			? engine.GetOrCreateLayout(request, TextLayoutCachePolicy.Owner, chunk)
			: engine.CreateLayout(request);
	}

	/// 只保留与默认样式不同的连续区段。纯文本段落因此一个 span 都不用给：文本引擎按整段同款排，
	/// 逐字的样式查找也从「对每个 run 线性扫一遍」降到零；相邻同款的 style run 合并成一个。
	private List<GeometryStyleRun>? BuildStyleRuns(Chunk chunk, TextRunStyle style)
	{
		List<GeometryStyleRun>? runs = null;
		(int firstRun, int lastRun) = RunsInChunk(chunk);
		for (int index = firstRun; index < lastRun; index++)
		{
			int runStart = _runStarts[index];
			int runEnd = RunEnd(index);
			int from = Math.Max(runStart, chunk.Start);
			int to = Math.Min(runEnd, chunk.End);
			if (to <= from)
			{
				continue;
			}
			TextRunStyle resolved = ResolveStyle(style, _runs[index]);
			if (resolved == style)
			{
				continue;
			}
			int start = from - chunk.Start;
			int length = to - from;
			if (runs is { Count: > 0 })
			{
				GeometryStyleRun previous = runs[^1];
				if (previous.Style == resolved && previous.Start + previous.Length == start)
				{
					runs[^1] = new GeometryStyleRun(previous.Start, previous.Length + length, resolved);
					continue;
				}
			}
			(runs ??= []).Add(new GeometryStyleRun(start, length, resolved));
		}
		return runs;
	}

	/// 这个 chunk 覆盖的 run 下标区间 [First, Last)，按起始偏移二分；避免每块扫全段所有 run。
	private (int First, int Last) RunsInChunk(Chunk chunk)
	{
		int count = _runs.Length;
		if (count == 0 || chunk.End <= chunk.Start)
		{
			return (0, 0);
		}
		int low = 0;
		int high = count;
		while (low < high)
		{
			int middle = (low + high) >> 1;
			if (RunEnd(middle) <= chunk.Start)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		int first = low;
		low = first;
		high = count;
		while (low < high)
		{
			int middle = (low + high) >> 1;
			if (_runStarts[middle] < chunk.End)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		return (first, low);
	}

	private int RunEnd(int index)
		=> index + 1 < _runStarts.Length ? _runStarts[index + 1] : _text.Length;

	/// 把超出开放块预算的 chunk 按行起点切成多个有版面的块；最后一块仍是开放块。
	/// 先给 2 K 的切片建一份非缓存版面找出安全行起点，切下的冻结块再各自建缓存版面。
	private List<Chunk>? SplitOversizedChunk(Chunk chunk, ITextEngine engine, TextRunStyle style, uint dpi, double width)
	{
		int start = chunk.Start;
		int end = chunk.End;
		List<Chunk>? pieces = null;
		while (start < end)
		{
			bool remainingFits = end - start <= MaxOpenChars;
			Chunk probe;
			ITextLayout layout;
			if (remainingFits)
			{
				probe = new Chunk(start, end);
				probe.Text = _text.Substring(start, end - start);
				layout = CreateLayout(probe, engine, style, dpi, width, cache: false);
				if (layout.Lines.Count <= MaxOpenLines)
				{
					probe.Layout = CreateLayout(probe, engine, style, dpi, width);
					(pieces ??= []).Add(probe);
					start = end;
					break;
				}
			}
			else
			{
				int sliceEnd = Math.Min(end, start + MaxOpenChars);
				probe = new Chunk(start, sliceEnd);
				probe.Text = _text.Substring(start, sliceEnd - start);
				layout = CreateLayout(probe, engine, style, dpi, width, cache: false);
				if (layout.Lines.Count <= 1)
				{
					// 一行都没折（极宽宽度）：切不动，剩下的留给普通路径。
					break;
				}
			}

			int splitLineIndex = Math.Min(MaxOpenLines, layout.Lines.Count - 1);
			if (splitLineIndex < 1)
			{
				break;
			}
			TextLayoutLineMetrics splitLine = layout.Lines[splitLineIndex];
			int frozenEnd;
			int openStart;
			if (splitLine.TextLength == 0)
			{
				TextLayoutLineMetrics previous = layout.Lines[splitLineIndex - 1];
				frozenEnd = start + previous.TextEnd;
				openStart = frozenEnd + previous.NewLineLength;
			}
			else
			{
				frozenEnd = start + splitLine.TextStart;
				openStart = frozenEnd;
			}
			if (frozenEnd <= start || openStart >= end)
			{
				break;
			}
			Chunk frozen = new(start, frozenEnd);
			frozen.Text = _text.Substring(start, frozenEnd - start);
			frozen.Layout = CreateLayout(frozen, engine, style, dpi, width);
			(pieces ??= []).Add(frozen);
			start = openStart;
		}
		if (pieces is null)
		{
			return null;
		}
		if (start < end)
		{
			// 切分在中途保护性退出：剩余部分照常建一个版面，避免外层再进来死循环。
			Chunk rest = new(start, end);
			rest.Text = _text.Substring(start, end - start);
			rest.Layout = CreateLayout(rest, engine, style, dpi, width);
			pieces.Add(rest);
		}
		return pieces;
	}

	/// Extra leading between the lines of this block, in DIPs, from <see cref="MarkdownMetrics"/>:
	/// the theme's line-height multiplier applied to the rendered font size, minus the height the
	/// font already reserves. Never negative, because a multiplier below the font's natural height
	/// would make lines overlap - CJK fonts ask for more room than Latin ones, so "tighten" stays a
	/// no-op there instead of cutting glyphs. The gap sits between lines only, so a block's top and
	/// bottom edges stay flush with the text and <see cref="MarkdownTheme.BlockSpacing"/> keeps
	/// describing the real distance between blocks.
	private double ResolveLineSpacing(ITextEngine engine, TextRunStyle style, uint dpi)
		=> MarkdownMetrics.LineSpacing(
			engine,
			style,
			dpi,
			_block.Kind == MarkdownBlockKind.Heading ? _theme.HeadingLineHeightScale : _theme.EffectiveLineHeightScale);

	private bool TrySplitOpenChunk(ITextEngine engine, TextRunStyle style, uint dpi, double width)
	{
		if (_chunks.Count == 0)
		{
			return false;
		}
		Chunk last = _chunks[^1];
		ITextLayout layout = last.Layout!;
		bool tooManyChars = last.End - last.Start > MaxOpenChars;
		bool tooManyLines = layout.Lines.Count > MaxOpenLines;
		if (!tooManyChars && !tooManyLines)
		{
			return false;
		}
		if (layout.Lines.Count <= 1)
		{
			return false;
		}
		// 超字符预算时只切最后一行之前（开放块保持一行可改写）；超行预算时一次冻
		// MaxOpenLines 行，剩下的继续留在开放块里由循环再切，别冻出几百行的高块。
		int splitLineIndex = tooManyLines && layout.Lines.Count - 1 > MaxOpenLines
			? MaxOpenLines
			: layout.Lines.Count - 1;
		TextLayoutLineMetrics lastLine = layout.Lines[splitLineIndex];
		int frozenEnd;
		int openStart;
		if (lastLine.TextLength == 0 && splitLineIndex >= 1)
		{
			// The open chunk is the empty line after a trailing newline. Freeze the previous
			// line without its newline, and start the open chunk after it, so neither chunk
			// grows a synthetic empty line.
			TextLayoutLineMetrics previous = layout.Lines[splitLineIndex - 1];
			frozenEnd = last.Start + previous.TextEnd;
			openStart = frozenEnd + previous.NewLineLength;
		}
		else
		{
			frozenEnd = last.Start + lastLine.TextStart;
			openStart = frozenEnd;
		}
		if (frozenEnd <= last.Start || openStart >= last.End)
		{
			return false;
		}

		Chunk frozen = new(last.Start, frozenEnd);
		frozen.Text = _text.Substring(frozen.Start, frozen.End - frozen.Start);
		frozen.Layout = CreateLayout(frozen, engine, style, dpi, width);
		Chunk open = new(openStart, last.End);
		open.Text = _text.Substring(open.Start, open.End - open.Start);
		open.Layout = CreateLayout(open, engine, style, dpi, width);
		engine.ManagedCache.ReleaseOwner(last);
		_chunks[^1] = frozen;
		_chunks.Add(open);
		return true;
	}

	private TextRunStyle ResolveStyle(TextRunStyle style, MarkdownRun run)
	{
		bool code = (run.Style & MarkdownRunStyle.Code) != 0;
		bool script = (run.Style & MarkdownRunStyle.Script) != 0;
		double fontSize = style.FontSize;
		if (code)
		{
			fontSize *= _theme.InlineCodeFontScale;
		}
		if (script)
		{
			// Sub/sup from the inline HTML whitelist: the text engine has no baseline shift, so
			// scripts render one step smaller on the shared baseline.
			fontSize *= 0.75;
		}
		return style with
		{
			FontFamily = code ? _theme.CodeFontFamily : style.FontFamily,
			FontSize = fontSize,
			Weight = (run.Style & MarkdownRunStyle.Bold) != 0 ? FontWeight.Bold : style.Weight,
			Italic = (run.Style & MarkdownRunStyle.Italic) != 0 || style.Italic,
			Decoration = ((run.Style & MarkdownRunStyle.Strike) != 0 ? TextDecoration.Strikethrough : TextDecoration.None) |
				((run.Style & MarkdownRunStyle.Inserted) != 0 || (run.Style & MarkdownRunStyle.Underline) != 0
					? TextDecoration.Underline
					: TextDecoration.None)
		};
	}

	protected override Size MeasureContent(Size availableSize)
	{
		EnsureLayout(availableSize.Width);
		double width = 0;
		double height = 0;
		foreach (Chunk chunk in _chunks)
		{
			width = Math.Max(width, chunk.Layout!.MeasuredSize.Width);
			height = chunk.Top + chunk.Layout.ContentHeight;
		}
		double scale = GetDpi() / 96.0;
		double imageSpacing = Math.Max(0, _theme.ImageSpacing);
		double availableWidth = double.IsFinite(availableSize.Width) ? Math.Max(1, availableSize.Width) : width;
		foreach (ImageSlot slot in _images)
		{
			if (slot.Source is not { } source)
			{
				continue;
			}
			double naturalWidth = Math.Max(1, source.PixelWidth) / scale;
			double naturalHeight = Math.Max(1, source.PixelHeight) / scale;
			double imageWidth = Math.Min(naturalWidth, availableWidth);
			double imageHeight = imageWidth * naturalHeight / naturalWidth;
			if (slot.Element is { } image)
			{
				image.Width = imageWidth;
				image.Height = imageHeight;
				image.Measure(new Size(imageWidth, double.PositiveInfinity));
			}
			slot.ImageTop = height + (height > 0 ? imageSpacing : 0);
			slot.Bounds = new Rect(Bounds.X, Bounds.Y + slot.ImageTop, imageWidth, imageHeight);
			height = slot.ImageTop + imageHeight;
			width = Math.Max(width, imageWidth);
		}
		double measuredWidth = scale > 0 ? Math.Ceiling(width * scale) / scale + 1 / scale : width;
		return new Size(measuredWidth, height);
	}

	protected override void ArrangeContent(Rect bounds)
	{
		// 开了布局取整的父级（表格的 Grid）在 arrange 阶段把轨道按设备像素对齐，measure 的约束仍是
		// 非整数宽度；再加上文本块测量时给自己留的一像素余量，同一段文字「测宽 215 / 排宽 216」是正常的。
		// 以前这里按 0.01 DIP 判等，表格里每轮 arrange 都重新标脏 measure，
		// 形成 measure → arrange → InvalidateMeasure → measure 的死循环，整个窗口 100% CPU 卡死。
		// 只有可排宽度比已排版宽度窄出两设备像素以上时才可能需要重排；宽出来只是多了余量。
		if (_wrap && double.IsFinite(bounds.Width) && double.IsFinite(_width))
		{
			double scale = GetDpi() / 96.0;
			double tolerance = scale > 0 ? 2 / scale : 0;
			if (bounds.Width < _width - tolerance)
			{
				InvalidateMeasure();
			}
		}
		foreach (ImageSlot slot in _images)
		{
			if (slot.Source is not null && slot.Element is { } image)
			{
				slot.Bounds = new Rect(bounds.X, bounds.Y + slot.ImageTop, image.Width, image.Height);
				image.Arrange(slot.Bounds);
			}
		}
	}

	private bool MissingLayout()
	{
		foreach (Chunk chunk in _chunks)
		{
			if (chunk.Layout is null) return true;
		}
		return false;
	}

	private bool LayoutWidthMatches(double width)
	{
		double target = _wrap && double.IsFinite(width) ? Math.Max(1, width) : UnwrappedWidth;
		return !double.IsNaN(_width) && Math.Abs(_width - target) <= 0.01;
	}

	private double TextHeight()
	{
		double height = 0;
		foreach (Chunk chunk in _chunks)
		{
			if (chunk.Layout is null) return height;
			height = chunk.Top + chunk.Layout.ContentHeight;
		}
		return height;
	}

	protected override void OnRender(IGraphicsContext context)
	{
		if (_chunks.Count == 0)
		{
			return;
		}

		// 流式追加只把尾块版面置空再 InvalidateVisual；动画脉冲驱动的渲染可能先于测量到来，
		// 拿到 null 版面，一个异常会让整帧绘制作废，表现为丢帧。
		// 这里按当前 arrange 宽度补一次版面：EnsureLayout 幂等，随后的测量只会命中缓存。
		// 宽度不可用时不补，补出来的版面会被测量推翻，留给下一帧。
		if (MissingLayout())
		{
			if (Bounds.Width <= 1) return;
			// 只有渲染宽度等于测量宽度，补出来的版面才与该轮测量等价；在其他宽度上重排，
			// chunk 的 Top 与总高会与父级行高不一致，后面的块会叠到下一块上。宽度变了就留给下一轮测量。
			if (!LayoutWidthMatches(Bounds.Width)) return;
			EnsureLayout(Bounds.Width);
		}

		// 版面比父级给的高度更高：定稿后这一帧先不画，下一次测量会把行高补齐。
		// 这一判断不只管「补版面」那条路：外层漏测（虚拟化行在 arrange 里长高、滚动中
		// 补实现新块）时版面是现成的，Bounds 却是旧的。
		// 流式期例外于这个跳过（见 ShouldDraw）；越出排布矩形的部分由 MarkdownView 裁掉。
		if (!ShouldDraw)
		{
			return;
		}

		// 按当前裁剪框只画与视口相交的 chunk。保留渲染会重放录下的 DrawText 命令，而文本引擎
		// 每次重放都会遍历整份 layout 的每一行、每个 run：长段落整段录进去就是每帧上万次 run 绘制。
		// 裁剪框在录制时由外层 composition clip 设到上下文上，与 Bounds 同一坐标系。
		int firstChunk = 0;
		int lastChunk = _chunks.Count - 1;
		if (context.GetClipBoundsLocal() is Rect clip)
		{
			double localTop = clip.Top - Bounds.Y;
			double localBottom = clip.Bottom - Bounds.Y;
			double totalHeight = TextHeight();
			if (localBottom < 0 || localTop > totalHeight)
			{
				return;
			}
			(firstChunk, lastChunk) = ChunkWindow(localTop, localBottom);
		}
		for (int index = firstChunk; index <= lastChunk; index++)
		{
			Chunk chunk = _chunks[index];
			ITextLayout layout = chunk.Layout!;
			DrawInlineCodeChips(context, chunk);
			DrawSelection(context, chunk);

			// 每帧重建 paint span 列表与数组：流式期逐帧重绘可见块时，这些数组是纯掩码，
			// 内容只随 run/主题/块边界变。按它们做键缓存，没变就不分配。
			Color linkColor = _theme.LinkForeground ?? Theme.Palette.Accent;
			Color markedBackground = _theme.MarkedBackground ?? Theme.Palette.Accent.WithAlpha(64);
			TextPaintSpan[]? paints = chunk.Paints;
			if (paints is null ||
				chunk.PaintsVersion != _paintsVersion ||
				chunk.PaintsStart != chunk.Start ||
				chunk.PaintsEnd != chunk.End ||
				chunk.PaintsLink != linkColor ||
				chunk.PaintsMarked != markedBackground)
			{
				paints = BuildPaints(chunk, linkColor, markedBackground);
				chunk.Paints = paints;
				chunk.PaintsVersion = _paintsVersion;
				chunk.PaintsStart = chunk.Start;
				chunk.PaintsEnd = chunk.End;
				chunk.PaintsLink = linkColor;
				chunk.PaintsMarked = markedBackground;
			}

			// Transient: false 是**必需的**，不是保守选择。流式尾块每帧都换文本，配合 Transient: true
			// 会走 MewVG 的「临时文本贴图」：那条路径只在窗口帧的 EndFrame 里回收（
			// `MewVGTextCache.ReleasePendingDeletes`），而保留帧/透明度组用的**离屏**帧会话
			// （`X11OffscreenFrameSession.EndFrame`）没有调用它，每帧新建一张不释放的贴图，
			// 实测 60fps 下 `text=` 以 ~20 MiB/s 无上限增长，对话越久工作集越大（GB 级）。
			// 走普通缓存路径后文本位图受 16 MiB LRU 约束（滚动/定稿都会淘汰），实测 100 秒流式后
			// 工作集稳定在 ~310 MiB。上游修复：离屏帧会话也应在 EndFrame 里调用
			// `TextCache.ReleasePendingDeletes()`，届时可以重新评估临时路径。
			var options = new TextDrawOptions(
				Foreground,
				paints,
				Owner: chunk);
			context.Text.Draw(layout, new Point(Bounds.X, Bounds.Y + chunk.Top), in options);
		}

		if (IsFocused && _links.Length > 0)
		{
			DrawFocusedLink(context);
		}

		foreach (ImageSlot slot in _images)
		{
			slot.Element?.Render(context);
		}
	}

	/// 行框外的字形墨迹与选区底色会略微越出，边界块多给一字一行余量。
	private (int First, int Last) ChunkWindow(double localTop, double localBottom)
	{
		if (_chunks.Count == 0)
		{
			return (0, -1);
		}
		double margin = Math.Max(_lineSpacing, FontSize * _fontScale) + _paintInflation + 2;
		return (FirstChunkAtOrAfter(localTop - margin), LastChunkAtOrBefore(localBottom + margin));
	}

	/// 选区底色按「行框」铺，不按「字形带」铺：MewUI 的行范围矩形只有一行的自然高度，
	/// 加了行间距后逐行选区会变成一条条横纹（浏览器/PiDeck 把半行距也涂进去，选区是连续的）。
	/// 上下各扩半个行间距后，行与行之间正好接上；块与块之间只会伸进 BlockSpacing 一半，
	/// 不会盖到相邻块的文字（BlockSpacing 8 ≥ 半行间距 ≤ 3.3 @16px）。
	private void DrawSelection(IGraphicsContext context, Chunk chunk)
	{
		Color selection = Theme.Palette.SelectionBackground;
		if (selection.A == 0)
		{
			return;
		}
		_selectionRects.Clear();
		CollectSelectionRects(chunk, _selectionRects);
		foreach (Rect rect in _selectionRects)
		{
			context.FillRectangle(
				new Rect(Bounds.X + rect.X, Bounds.Y + rect.Y, rect.Width, rect.Height),
				selection);
		}
	}

	internal IReadOnlyList<Rect> SelectionRectsForTest()
	{
		_selectionRects.Clear();
		foreach (Chunk chunk in _chunks)
		{
			CollectSelectionRects(chunk, _selectionRects);
		}
		return _selectionRects;
	}

	private void CollectSelectionRects(Chunk chunk, List<Rect> into)
	{
		int from = Math.Max(_selectionStart, chunk.Start);
		int to = Math.Min(_selectionEnd, chunk.End);
		if (to <= from || chunk.Layout is null)
		{
			return;
		}
		double inflate = _lineSpacing / 2;
		_rangeBounds.Clear();
		chunk.Layout.GetRangeBounds(from - chunk.Start, to - from, _rangeBounds);
		foreach (Rect rectangle in _rangeBounds)
		{
			if (rectangle.Width <= 0 || rectangle.Height <= 0)
			{
				continue;
			}
			Rect box = InflateLine(rectangle, inflate);
			into.Add(new Rect(box.X, chunk.Top + box.Y, box.Width, box.Height));
		}
	}

	internal static Rect InflateLine(Rect line, double inflate)
		=> inflate <= 0
			? line
			: new Rect(line.X, line.Y - inflate, line.Width, line.Height + inflate * 2);

	private int FirstChunkAtOrAfter(double localTop)
	{
		int low = 0;
		int high = _chunks.Count;
		while (low < high)
		{
			int middle = (low + high) >> 1;
			Chunk chunk = _chunks[middle];
			if (chunk.Top + chunk.Layout!.ContentHeight < localTop)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		return low;
	}

	private int LastChunkAtOrBefore(double localBottom)
	{
		int low = 0;
		int high = _chunks.Count;
		while (low < high)
		{
			int middle = (low + high) >> 1;
			if (_chunks[middle].Top <= localBottom)
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		return Math.Max(-1, low - 1);
	}

	private void DrawInlineCodeChips(IGraphicsContext context, Chunk chunk)
	{
		if (_runs.Length == 0)
		{
			return;
		}
		Color background = default;
		Color border = default;
		var colorsReady = false;
		double padX = Math.Max(0, _theme.InlineCodePadding);
		double padY = Math.Max(0, _theme.InlineCodeVerticalPadding);
		double radius = Math.Max(0, _theme.InlineCodeCornerRadius);
		double thickness = LayoutRounding.SnapThicknessToPixels(1, context.DpiScale, 1);
		(int firstRun, int lastRun) = RunsInChunk(chunk);
		for (int runIndex = firstRun; runIndex < lastRun; runIndex++)
		{
			MarkdownRun run = _runs[runIndex];
			if ((run.Style & MarkdownRunStyle.Code) == 0)
			{
				continue;
			}
			int runStart = _runStarts[runIndex];
			int runLength = VisualText(run).Length;
			int from = Math.Max(runStart, chunk.Start);
			int to = Math.Min(runStart + runLength, chunk.End);
			if (to <= from)
			{
				continue;
			}
			if (!colorsReady)
			{
				background = _theme.InlineCodeBackgroundSelector?.Invoke(Theme)
					?? _theme.InlineCodeBackground
					?? _theme.CodeBackground
					?? Theme.Palette.ButtonFace;
				border = _theme.InlineCodeBorderSelector?.Invoke(Theme)
					?? _theme.InlineCodeBorder
					?? Theme.Palette.ControlBorder;
				colorsReady = true;
			}
			_rangeBounds.Clear();
			chunk.Layout!.GetRangeBounds(from - chunk.Start, to - from, _rangeBounds);
			foreach (Rect rectangle in _rangeBounds)
			{
				if (rectangle.Width <= 0 || rectangle.Height <= 0)
				{
					continue;
				}
				Rect chip = new(
					Bounds.X + rectangle.X - padX,
					Bounds.Y + chunk.Top + rectangle.Y - padY,
					rectangle.Width + padX * 2,
					rectangle.Height + padY * 2);
				double chipRadius = Math.Min(radius, Math.Min(chip.Width, chip.Height) / 2);
				if (background.A > 0)
				{
					context.FillRoundedRectangle(chip, chipRadius, chipRadius, background);
				}
				if (border.A > 0)
				{
					context.DrawRoundedRectangle(chip, chipRadius, chipRadius, border, thickness, strokeInset: true);
				}
			}
		}
	}

	private void DrawFocusedLink(IGraphicsContext context)
	{
		LinkRun link = _links[Math.Clamp(_focusedLink, 0, _links.Length - 1)];
		double thickness = LayoutRounding.SnapThicknessToPixels(1, context.DpiScale, 1);
		foreach (Chunk chunk in _chunks)
		{
			int from = Math.Max(link.Start, chunk.Start);
			int to = Math.Min(link.Start + link.Length, chunk.End);
			if (to <= from)
			{
				continue;
			}
			_rangeBounds.Clear();
			chunk.Layout!.GetRangeBounds(from - chunk.Start, to - from, _rangeBounds);
			foreach (Rect rectangle in _rangeBounds)
			{
				Rect focus = LayoutRounding.SnapBoundsRectToPixels(
					new Rect(Bounds.X + rectangle.X, Bounds.Y + chunk.Top + rectangle.Y, rectangle.Width, rectangle.Height),
					context.DpiScale);
				context.DrawRectangle(focus, Theme.Palette.Focus, thickness, strokeInset: true);
			}
		}
	}

	internal int HitLink(Point position)
	{
		if (!Bounds.Contains(position))
		{
			return -1;
		}
		var local = new Point(position.X - Bounds.X, position.Y - Bounds.Y);
		for (int linkIndex = 0; linkIndex < _links.Length; linkIndex++)
		{
			LinkRun link = _links[linkIndex];
			foreach (Chunk chunk in _chunks)
			{
				int from = Math.Max(link.Start, chunk.Start);
				int to = Math.Min(link.Start + link.Length, chunk.End);
				if (to <= from)
				{
					continue;
				}
				_rangeBounds.Clear();
				chunk.Layout!.GetRangeBounds(from - chunk.Start, to - from, _rangeBounds);
				foreach (Rect rectangle in _rangeBounds)
				{
					if (new Rect(rectangle.X, rectangle.Y + chunk.Top, rectangle.Width, rectangle.Height).Contains(local))
					{
						return linkIndex;
					}
				}
			}
		}
		return -1;
	}

	protected override void OnMouseMove(MouseEventArgs args)
	{
		base.OnMouseMove(args);
		Cursor = IsEffectivelyEnabled && (HitLink(WindowPosition(args)) >= 0 || HitImage(WindowPosition(args)) >= 0)
			? CursorType.Hand
			: null;
	}

	protected override void OnMouseDown(MouseEventArgs args)
	{
		base.OnMouseDown(args);
		if (args.Handled || !IsEffectivelyEnabled || args.Button != MouseButton.Left)
		{
			return;
		}
		_pressedLink = HitLink(WindowPosition(args));
		if (_pressedLink >= 0)
		{
			_focusedLink = _pressedLink;
			Focus();
			InvalidateVisual();
			args.Handled = true;
			return;
		}
		_pressedImage = HitImage(WindowPosition(args));
		if (_pressedImage >= 0)
		{
			args.Handled = true;
		}
	}

	protected override void OnMouseUp(MouseEventArgs args)
	{
		base.OnMouseUp(args);
		Point position = WindowPosition(args);
		int pressed = _pressedLink;
		_pressedLink = -1;
		if (!args.Handled && IsEffectivelyEnabled && args.Button == MouseButton.Left &&
			pressed >= 0 && pressed < _links.Length && HitLink(position) == pressed)
		{
			args.Handled = true;
			_activate?.Invoke(_links[pressed].Run);
			return;
		}
		int pressedImage = _pressedImage;
		_pressedImage = -1;
		if (!args.Handled && IsEffectivelyEnabled && args.Button == MouseButton.Left &&
			pressedImage >= 0 && pressedImage < _images.Count && HitImage(position) == pressedImage)
		{
			args.Handled = true;
			ImageSlot image = _images[pressedImage];
			_activateImage?.Invoke(image.Run, image.Source);
		}
	}

	protected override void OnMouseLeave(MouseEventArgs args)
	{
		base.OnMouseLeave(args);
		_pressedLink = -1;
		_pressedImage = -1;
		Cursor = null;
	}

	private Point WindowPosition(MouseEventArgs args)
	{
		var local = args.GetPosition(this);
		return new Point(Bounds.X + local.X, Bounds.Y + local.Y);
	}

	protected override void OnKeyDown(KeyEventArgs args)
	{
		base.OnKeyDown(args);
		if (args.Handled || !IsEffectivelyEnabled || _links.Length == 0)
		{
			return;
		}
		if (args.Key == Key.Enter || args.Key == Key.Space)
		{
			args.Handled = true;
			if (!args.IsRepeat)
			{
				_activate?.Invoke(_links[_focusedLink].Run);
			}
		}
		else if (args.Key == Key.Tab)
		{
			int next = _focusedLink + (args.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1);
			if (next >= 0 && next < _links.Length)
			{
				_focusedLink = next;
				args.Handled = true;
				InvalidateVisual();
			}
		}
	}

	protected override void OnLostFocus()
	{
		base.OnLostFocus();
		_focusedLink = 0;
		_pressedLink = -1;
	}

	protected override void OnDispose()
	{
		_imageCancellation?.Cancel();
		_imageCancellation?.Dispose();
		_imageCancellation = null;
		ReleaseImages();
		_pendingImages.Clear();
		_resolvedImages.Clear();
		ReleaseChunks();
		_chunks.Clear();
		_engine = null;
		base.OnDispose();
	}

	private sealed class Chunk(int start, int end)
	{
		public int Start { get; } = start;
		public int End { get; set; } = end;
		public string? Text { get; set; }
		public ITextLayout? Layout { get; set; }
		public double Top { get; set; }

		// 逐帧复用的 paint span 缓存，键为 run 版本 + 块边界 + 链接/标记色。
		public TextPaintSpan[]? Paints;
		public int PaintsVersion = -1;
		public int PaintsStart;
		public int PaintsEnd;
		public Color PaintsLink;
		public Color PaintsMarked;
	}

	private sealed class ImageSlot(MarkdownRun run)
	{
		public MarkdownRun Run { get; } = run;
		public ImageSource? Source;
		public Image? Element;
		public double ImageTop;
		public Rect Bounds;
	}

	private readonly record struct LinkRun(int Start, int Length, MarkdownRun Run);

	private int _paintsVersion;

	internal int MaxChunkLengthForTest
	{
		get
		{
			int max = 0;
			foreach (Chunk chunk in _chunks)
			{
				max = Math.Max(max, chunk.End - chunk.Start);
			}
			return max;
		}
	}

	internal double ChunkTopForTest(int index)
		=> index >= 0 && index < _chunks.Count ? _chunks[index].Top : -1;

	internal double ChunkHeightForTest(int index)
		=> index >= 0 && index < _chunks.Count && _chunks[index].Layout is { } layout ? layout.ContentHeight : -1;

	internal (int First, int Last) VisibleChunksForWindowForTest(double localTop, double localBottom)
		=> ChunkWindow(localTop, localBottom);

	internal int StyleRunCountForChunkForTest(int index)
		=> index >= 0 && index < _chunks.Count ? BuildStyleRuns(_chunks[index], _style)?.Count ?? 0 : -1;

	internal TextPaintSpan[] PaintsForChunkForTest(int index)
		=> index >= 0 && index < _chunks.Count ? BuildPaints(_chunks[index], default, default) : [];

	internal double FullLayoutHeightForTest()
	{
		if (_engine is null)
		{
			return -1;
		}
		Chunk whole = new(0, _text.Length);
		whole.Text = _text;
		return CreateLayout(whole, _engine, _style, _dpi, _width, cache: false).ContentHeight;
	}

	private TextPaintSpan[] BuildPaints(Chunk chunk, Color linkColor, Color markedBackground)
	{
		List<TextPaintSpan>? paints = null;
		(int firstRun, int lastRun) = RunsInChunk(chunk);
		for (int runIndex = firstRun; runIndex < lastRun; runIndex++)
		{
			MarkdownRun run = _runs[runIndex];
			int runStart = _runStarts[runIndex];
			int runEnd = RunEnd(runIndex);
			int from = Math.Max(runStart, chunk.Start);
			int to = Math.Min(runEnd, chunk.End);
			if (to <= from)
			{
				continue;
			}

			bool link = run.Url is not null && !run.Image;
			// Inline code gets a padded, rounded chip drawn behind the text instead of a
			// per-glyph rectangular background.
			Color? background = (run.Style & MarkdownRunStyle.Marked) != 0 ? markedBackground : null;
			Color? foreground = link ? linkColor : null;
			TextDecoration decoration = link ? TextDecoration.Underline : TextDecoration.None;
			// 没有前景/底色/下划线的纯文本 run 不生成 span：以前每个 run 都塞一个空 span，
			// 文本引擎逐字扫描整张 span 表来决定颜色，长段落里变成平方级开销。
			if (foreground is null && background is null && decoration == TextDecoration.None)
			{
				continue;
			}
			int start = from - chunk.Start;
			int length = to - from;
			if (paints is { Count: > 0 })
			{
				TextPaintSpan previous = paints[^1];
				if (previous.Foreground == foreground && previous.Background == background &&
					previous.Decoration == decoration && previous.Range.Start + previous.Range.Length == start)
				{
					paints[^1] = new TextPaintSpan(
						new TextRange(previous.Range.Start, previous.Range.Length + length), foreground, background, decoration);
					continue;
				}
			}
			(paints ??= new List<TextPaintSpan>(4)).Add(new TextPaintSpan(
				new TextRange(start, length), foreground, background, decoration));
		}

		return paints is null ? [] : paints.ToArray();
	}
}

using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using Aprillz.MewUI.Rendering;
using Aprillz.MewUI.Resources;
using Aprillz.MewUI.Text;
using Aprillz.MewUI.Text.Editing;

namespace PiWeft.Desktop;

/// 让 <see cref="MultiLineTextBox"/> 把 <c>@"path"</c> / <c>@path</c> 画成真正的行内 chip。
/// 原始文档仍是完整路径（发送、复制、撤销都不改），投影层把引用压成一个占位字符，
/// 元素生成器在这个占位区间上放 <see cref="IInlineTextObject"/>；编辑时再把整枚 chip 当作原子。
internal static class UserReferenceRichText
{
	private const char Placeholder = '\uFFFC';

	private const char Filler = '\u200B';

	private const double ChipHeight = 20;
	private const double IconSize = 12;
	private const double LabelMaxWidth = 220;
	private const double PaddingLeft = 6;
	private const double PaddingRight = 7;
	private const double IconGap = 4;

	private static readonly ConditionalWeakTable<MultiLineTextBox, Attachment> Attached = [];

	private sealed record Attachment(Func<IReadOnlySet<string>>? CommandNames);

	/// <param name="cwdProvider">目标目录可能随会话/起始页切换；悬停提示按调用时的值解析相对路径。</param>
	public static void Attach(MultiLineTextBox box, bool editable, Action<string>? onOpen = null, string? cwd = null,
		Func<string, string?>? skillLocation = null, Func<string?>? cwdProvider = null,
		Func<IReadOnlySet<string>>? commandNames = null)
	{
		if (Attached.TryGetValue(box, out _)) return;
		Func<string?> currentCwd = cwdProvider ?? (() => cwd);
		Attached.Add(box, new Attachment(commandNames));
		var projection = new ReferenceProjection(commandNames);
		var generator = new ReferenceElementGenerator(commandNames, currentCwd);
		box.Extensions.Projections.Add(projection);
		box.Extensions.ElementGenerators.Add(generator);
		box.Extensions.Revision++;
		if (editable)
		{
			box.EditableRegions = new ReferenceEditableRegions(box);
			// 组合输入（中文/日文 IME）前先把光标挪出 chip 内部：组合文本必须落在引用之外。
			// 投影在组合期间保持挂载，chip 不会退回原始路径。等长投影让 MewUI 按源文偏移
			// 绘制的组合下划线、选区仍落在文本内，见 <see cref="ReferenceProjection"/>。
			box.TextCompositionStart += _ => NormalizeCaret(box);
		}
		IUserChip? hint = null;
		box.MouseMove += args =>
		{
			if (args.LeftButton) return;
			var hit = ChipAtPoint(box, args.GetPosition(box));
			// 只有文件 chip 能点击打开；技能 chip 只是行内标记，保持文本光标。
			box.Cursor = hit is { Chip.Kind: UserChipKind.File } ? CursorType.Hand : CursorType.IBeam;
			var chip = hit?.Chip;
			if (Equals(chip, hint)) return;
			hint = chip;
			// 悬浮在 chip 上时把完整路径 / 技能位置交给 HoverHints，锚点就用这枚 chip 的矩形，
			// 长消息里浮层也贴着鼠标；主题与边界翻转仍由现有 Popup 负责。
			// 命中路径只解析文本；只有提示真正换成另一枚文件 chip 时才查一次磁盘。
			var display = chip;
			var cwd = currentCwd();
			if (chip is UserFileReference file && cwd is { Length: > 0 } && !file.Missing &&
				!UserFileReferences.Exists(file.Value, cwd))
			{
				display = file with { Missing = true };
			}
			HoverHints.Set(box, display is null ? null : HintFor(display, cwd, skillLocation), hit?.Bounds);
		};
		box.MouseLeave += _ =>
		{
			box.Cursor = CursorType.IBeam;
			if (hint is null) return;
			hint = null;
			HoverHints.Set(box, null);
		};
		if (onOpen is not null)
		{
			box.MouseUp += args =>
			{
				if (args.Button != MouseButton.Left || box.SelectionLength > 0) return;
				if (ReferenceAtPoint(box, args.GetPosition(box)) is not { } reference) return;
				args.Handled = true;
				onOpen(reference.Path);
			};
		}
	}

	internal static string HintFor(IUserChip chip, string? cwd, Func<string, string?>? skillLocation)
	{
		if (chip is UserCommandReference command) return command.Command;
		if (chip is UserSkillReference skill)
		{
			if (skillLocation?.Invoke(skill.Name) is { Length: > 0 } location) return location;
			return skill.Command;
		}
		if (chip is UserFileReference { Missing: true })
		{
			return FullPath(chip.Value, cwd) + "\n" + Strings.FileReferenceMissing;
		}

		return FullPath(chip.Value, cwd);
	}

	internal static string FullPath(string path, string? cwd)
	{
		if (string.IsNullOrEmpty(cwd) || Path.IsPathRooted(path)) return path;
		return MessageLinkTarget.Resolve(path, cwd)?.Target ?? path;
	}

	public static int Count(string text) => UserChips.Parse(text).Count;

	internal static int Count(MultiLineTextBox box) => UserChips.Parse(box.Text, CommandsFor(box)).Count;

	private static IReadOnlySet<string>? CommandsFor(MultiLineTextBox box) =>
		Attached.TryGetValue(box, out var attachment) ? attachment.CommandNames?.Invoke() : null;


	/// 测试用：确认某个输入框已经挂上引用投影（chip 渲染与原子编辑依赖它）。
	internal static bool IsAttached(MultiLineTextBox box) => Attached.TryGetValue(box, out _);

	public static TextRange? ExpandSelection(MultiLineTextBox box)
	{
		if (box.SelectionLength == 0) return null;
		var references = UserChips.Parse(box.Text, CommandsFor(box));
		if (references.Count == 0) return null;
		var start = box.SelectionStart;
		var end = start + box.SelectionLength;
		var expandedStart = start;
		var expandedEnd = end;
		foreach (var reference in references)
		{
			if (reference.End <= start || reference.Start >= end) continue;
			expandedStart = Math.Min(expandedStart, reference.Start);
			expandedEnd = Math.Max(expandedEnd, reference.End);
		}
		return expandedStart == start && expandedEnd == end ? null : new TextRange(expandedStart, expandedEnd - expandedStart);
	}

	public static void NormalizeForEdit(MultiLineTextBox box)
	{
		if (ExpandSelection(box) is { } expanded)
		{
			box.Select(expanded.Start, expanded.Length);
			box.MoveCaret(expanded.Start + expanded.Length, extendSelection: true);
			return;
		}
		if (box.SelectionLength == 0) NormalizeCaret(box);
	}

	/// 命中测试：<paramref name="point"/> 是文本框内（<c>MouseEventArgs.GetPosition(box)</c>）的相对坐标，
	/// 落在一枚已投影的文件 chip 上时返回它（技能 chip 不可点击，只走 <see cref="ChipAtPoint"/>）。
	internal static UserFileReference? ReferenceAtPoint(MultiLineTextBox box, Point point)
		=> ChipAtPoint(box, point)?.Chip as UserFileReference;

	private static ChipHit? ChipAtPoint(MultiLineTextBox box, Point point)
	{
		// Bounds / TextViewportBounds 都是窗口坐标，而文档坐标以内容视口左上角为原点；
		// 先把窗口坐标的视口原点换算到文本框局部坐标，再和文档坐标相减。
		var content = box.TextViewportBounds;
		var origin = new Point(content.X - box.Bounds.X, content.Y - box.Bounds.Y);
		// 先把控件局部坐标换算成文档坐标（加滚动量），命中完再减回去得到 chip 的窗口矩形。
		var scrollX = box.HorizontalOffset;
		var scrollY = box.VerticalOffset;
		var local = new Point(point.X - origin.X + scrollX, point.Y - origin.Y + scrollY);
		foreach (var line in box.VisibleTextLines)
		{
			if (!line.VisualLines.Any(visual => visual.Bounds.Contains(local))) continue;
			var lineText = box.Text.Substring(line.LogicalLine.Offset, line.LogicalLine.Length);
			foreach (var chip in UserChips.Parse(lineText, CommandsFor(box)))
			{
				var start = line.MapSourceOffsetToProjected(chip.Start);
				var end = line.MapSourceOffsetToProjected(chip.End);
				if (end <= start) continue;
				var rects = new List<Rect>();
				line.GetRangeBounds(new TextRange(start, end - start), rects);
				foreach (var rect in rects)
				{
					var document = new Rect(line.DocumentX + rect.X, line.DocumentY + rect.Y, rect.Width, rect.Height);
					if (!document.Contains(local)) continue;
					// chip 的窗口矩形：悬浮提示锚在它下面，不用整个文本框。
					return new ChipHit(chip, new Rect(
						content.X + document.X - scrollX, content.Y + document.Y - scrollY,
						document.Width, document.Height));
				}
			}
		}
		return null;
	}

	private readonly record struct ChipHit(IUserChip Chip, Rect Bounds);

	private static void NormalizeCaret(MultiLineTextBox box)
	{
		var references = UserChips.Parse(box.Text, CommandsFor(box));
		var caret = box.CaretPosition;
		foreach (var reference in references)
		{
			if (caret <= reference.Start || caret >= reference.End) continue;
			// 光标落在 chip 内部时贴到最近的边；真实编辑仍以整枚 chip 为单位。
			box.MoveCaret(caret - reference.Start <= reference.End - caret ? reference.Start : reference.End, false);
			return;
		}
	}

	public static bool TryHandleKey(MultiLineTextBox box, KeyEventArgs key)
	{
		if (box.IsReadOnly) return false;
		// 只有移动与删除需要知道 chip 边界；普通字符键每按一次都扫全文解析是白付的成本。
		if (key.Key is not (Key.Left or Key.Right or Key.Backspace or Key.Delete)) return false;
		var references = UserChips.Parse(box.Text, CommandsFor(box));
		if (references.Count == 0) return false;

		if (key.Key is Key.Left or Key.Right && (key.ShiftKey || box.SelectionLength == 0))
		{
			var caret = box.CaretPosition;
			var reference = key.Key == Key.Right
				? references.FirstOrDefault(item => caret >= item.Start && caret < item.End)
				: references.LastOrDefault(item => caret > item.Start && caret <= item.End);
			if (reference is not null)
			{
				box.MoveCaret(key.Key == Key.Right ? reference.End : reference.Start, key.ShiftKey);
				key.Handled = true;
				return true;
			}
		}

		if (key.Key is not (Key.Backspace or Key.Delete) || key.AltKey) return false;
		if (box.SelectionLength > 0)
		{
			if (ExpandSelection(box) is not { } expanded) return false;
			box.ReplaceRange(expanded.Start, expanded.Length, null);
			box.MoveCaret(expanded.Start, false);
			key.Handled = true;
			return true;
		}

		var position = box.CaretPosition;
		var target = key.Key == Key.Backspace
			? references.LastOrDefault(item => position > item.Start && position <= item.End)
			: references.FirstOrDefault(item => position >= item.Start && position < item.End);
		if (target is null) return false;
		box.ReplaceRange(target.Start, target.End - target.Start, null);
		box.MoveCaret(target.Start, false);
		key.Handled = true;
		return true;
	}

	public static bool TryHandleTextInput(MultiLineTextBox box, TextInputEventArgs input)
	{
		if (box.IsReadOnly || string.IsNullOrEmpty(input.Text)) return false;
		var references = UserChips.Parse(box.Text, CommandsFor(box));
		if (references.Count == 0) return false;

		if (box.SelectionLength > 0)
		{
			var expanded = ExpandSelection(box);
			if (expanded is null) return false;
			box.EnterText(expanded.Value.Start, expanded.Value.Length, input.Text);
			input.Handled = true;
			return true;
		}

		var caret = box.CaretPosition;
		var inside = references.FirstOrDefault(item => caret > item.Start && caret < item.End);
		if (inside is null) return false;
		box.EnterText(inside.End, 0, input.Text);
		input.Handled = true;
		return true;
	}

	private sealed class ReferenceProjection(Func<IReadOnlySet<string>>? commandNames) : ITextProjection
	{
		public ProjectedText Project(in TextProjectionContext context)
		{
			var source = context.SourceText.ToString();
			if (!source.Contains('@') && !source.Contains("/skill:", StringComparison.Ordinal) &&
				(commandNames is null || !source.Contains('/')))
			{
				return new(source.AsMemory(), IdentityTextOffsetMap.Instance);
			}
			var references = UserChips.Parse(source, commandNames?.Invoke());
			if (references.Count == 0) return new(source.AsMemory(), IdentityTextOffsetMap.Instance);

			// 投影与原文逐字符等长：每枚引用占位成 1 个 U+FFFC + (n-1) 个零宽空格，
			// 元素生成器再把整段画成一枚 chip（VisualLength = n）。
			// 长度不变很关键：MewUI 源码 的 IME 组合下划线（以及选区/组合 span）仍按
			// 源文偏移在投影文本上绘制。压缩别名会让这些范围落到投影文本之外，
			// GetRangeBounds 抛 ArgumentOutOfRange；此前的规避是组合期间撤掉投影，
			// 代价是输入中文时 chip 退回原始路径。等长投影既保住 chip，又让所有
			// 按源文偏移的绘制保持正确。
			// 偏移映射只记引用区间，不再为整篇正文分配两份 int[]：草稿带一枚引用时
			// 过去每个键都要按正文长度分配并填满数组，长草稿下是明显的 GC 来源。
			var map = new ReferenceOffsetMap(source.Length, references);
			var projected = string.Create(source.Length, (Source: source, References: references), static (span, state) =>
			{
				state.Source.AsSpan().CopyTo(span);
				foreach (var reference in state.References)
				{
					var length = reference.End - reference.Start;
					span[reference.Start] = Placeholder;
					if (length > 1)
					{
						span.Slice(reference.Start + 1, length - 1).Fill(Filler);
					}
				}
			});
			return new ProjectedText(projected.AsMemory(), map);
		}
	}

	private sealed class ReferenceOffsetMap(int length, IReadOnlyList<IUserChip> references) : ITextOffsetMap
	{
		public int MapToSource(int projectedOffset) => Map(projectedOffset);

		public int MapFromSource(int sourceOffset) => Map(sourceOffset);

		// 引用内部贴向最近的边：点击/命中不会把光标放进 chip 的隐藏原文，两端保持原偏移。
		// 引用按 Start 升序排列，通常只有几枚，线性扫比维护两张全长表更省。
		private int Map(int offset)
		{
			offset = Math.Clamp(offset, 0, length);
			foreach (var reference in references)
			{
				if (offset <= reference.Start) break;
				if (offset >= reference.End) continue;
				var relative = offset - reference.Start;
				return relative * 2 <= reference.End - reference.Start ? reference.Start : reference.End;
			}
			return offset;
		}
	}

	private sealed class ReferenceElementGenerator(Func<IReadOnlySet<string>>? commandNames, Func<string?> cwd) : ITextElementGenerator
	{
		public int GetFirstInterestedOffset(in TextElementScanContext context, int startOffset)
		{
			if (context.Document.TextLength == 0) return -1;
			var line = context.Document.GetLineByOffset(Math.Clamp(startOffset, 0, context.Document.TextLength));
			var lineText = context.Document.GetText(line.Offset, line.Length);
			if (!MayContainChip(lineText)) return -1;
			foreach (var chip in UserChips.Parse(lineText, commandNames?.Invoke()))
			{
				var start = line.Offset + chip.Start;
				if (start >= startOffset) return start;
			}
			return -1;
		}

		public GeneratedTextElement? ConstructElement(in TextElementScanContext context, int offset)
		{
			var line = context.Document.GetLineByOffset(Math.Clamp(offset, 0, context.Document.TextLength));
			var lineText = context.Document.GetText(line.Offset, line.Length);
			if (!MayContainChip(lineText)) return null;
			foreach (var parsed in UserChips.Parse(lineText, commandNames?.Invoke()))
			{
				if (line.Offset + parsed.Start != offset) continue;
				// 只在真正生成元素时核对文件存在性：投影与命中扫描不碰磁盘。
				var chip = parsed;
				if (chip is UserFileReference file && cwd() is { Length: > 0 } current &&
					!UserFileReferences.Exists(file.Value, current))
				{
					chip = file with { Missing = true };
				}
				// 投影按源文等长占位，整段都要被行内对象吞掉；只给 1 列会让剩余零宽字符
				// 继续参与布局，chip 后面凭空多出一个插入点。
				var length = chip.End - chip.Start;
				return new GeneratedTextElement(
					length,
					length,
					new InlineChip(chip),
					BreaksLine: true);
			}
			return null;
		}

		private bool MayContainChip(string text)
			=> text.Contains('@') || text.Contains("/skill:", StringComparison.Ordinal) ||
			   (commandNames is not null && text.Contains('/'));
	}

	private sealed class ReferenceEditableRegions(MultiLineTextBox box) : IEditableRegionProvider
	{
		public bool CanInsert(int offset)
		{
			var references = UserChips.Parse(box.Text, CommandsFor(box));
			foreach (var reference in references)
			{
				if (offset > reference.Start && offset < reference.End) return false;
			}
			return true;
		}

		public void GetDeletableRanges(TextRange range, IList<TextRange> output)
		{
			// 选区删除/剪切仍由 key/text 处理器扩成整枚 chip；这里允许一次连续替换。
			output.Add(range);
		}
	}

	private sealed class InlineChip(IUserChip chip) : IInlineTextObject
	{
		private ITextLayout? _labelLayout;
		private ITextEngine? _labelEngine;

		private bool Missing => chip is UserFileReference { Missing: true };

		private Color Accent => Missing
			? AppTheme.TextSubtle
			: chip.Kind switch
			{
				UserChipKind.Skill => AppTheme.Thinking,
				UserChipKind.Command => AppTheme.TextPrimary,
				_ => AppTheme.Info,
			};

		public InlineMetrics Measure()
		{
			var width = LabelWidth();
			return new InlineMetrics(PaddingLeft + IconSize + IconGap + width + PaddingRight, ChipHeight, 15);
		}

		public void Draw(ITextRenderContext context, Point origin)
		{
			var accent = Accent;
			var width = Measure().Width;
			context.Graphics.FillRoundedRectangle(
				new Rect(origin.X, origin.Y, width, ChipHeight), AppTheme.RadiusXs, AppTheme.RadiusXs,
				accent.WithAlpha((byte)(Missing ? 0x12 : 0x1f)));

			// 图标取自内嵌 Lucide SVG（sparkles / file-text / folder-open）：自己画的四角星与
			// 文件/文件夹轮廓和全应用其它图标笔触不一致，也跟不上 Lucide 的形状。
			var icon = chip.Kind switch
			{
				UserChipKind.Skill => "sparkles",
				UserChipKind.Command => "file-text",
				_ => chip.IsDirectory ? "folder-open" : "file-text",
			};
			DrawChipIcon(context.Graphics, icon,
				new Point(origin.X + PaddingLeft, origin.Y + (ChipHeight - IconSize) / 2), accent);

			if (EnsureLabelLayout() is not { } layout) return;
			var textOrigin = new Point(
				origin.X + PaddingLeft + IconSize + IconGap,
				origin.Y + (ChipHeight - layout.MeasuredSize.Height) / 2);
			context.Draw(layout, textOrigin, new TextDrawOptions(accent));
		}

		private double LabelWidth() => EnsureLabelLayout()?.MeasuredSize.Width ?? Math.Min(chip.Display.Length * 7.2, LabelMaxWidth);

		private ITextLayout? EnsureLabelLayout()
		{
			if (!Application.IsRunning) return _labelLayout;
			var engine = Application.Current.GraphicsFactory.TextEngine;
			if (_labelLayout is not null && ReferenceEquals(engine, _labelEngine)) return _labelLayout;
			_labelEngine = engine;
			_labelLayout = engine.CreateLayout(new TextLayoutRequest
			{
				Text = chip.Display.AsMemory(),
				DefaultStyle = new TextRunStyle(AppFonts.DefaultUi, AppTheme.FontSizeMicro, FontWeight.Medium),
				Paragraph = new TextParagraphStyle
				{
					MaxWidth = LabelMaxWidth,
					Wrapping = TextWrapping.NoWrap,
					Trimming = TextTrimming.CharacterEllipsis,
				},
			});
			return _labelLayout;
		}

		private static void DrawChipIcon(IGraphicsContext graphics, string icon, Point origin, Color color)
		{
			if (AppIcons.Get(icon, color) is not IVectorImageSource vector)
			{
				return;
			}

			vector.Render(graphics, new Rect(origin.X, origin.Y, IconSize, IconSize));
		}
	}
}

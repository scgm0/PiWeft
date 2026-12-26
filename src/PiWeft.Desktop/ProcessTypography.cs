using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 过程层与展开文本字号跟随阅读偏好：过程和细节统一为 max(14, 正文 - 2)。
/// 现有行视图不重建，靠弱引用登记在阅读偏好变化时原地改字号；虚拟化回收后弱引用自动失效。
internal static class ProcessTypography
{
	private enum Level
	{
		Row,
		Detail,
		Body,
	}

	private static readonly ConditionalWeakTable<TextElement, Entry> Tracked = new();
	private static readonly List<WeakReference<TextElement>> Live = [];
	private static int _trackedSinceSweep;

	static ProcessTypography()
	{
		ReadingPreferences.Changed += RefreshAll;
	}

	public static T ProcessRowText<T>(this T element) where T : TextElement => Track(element, Level.Row);

	public static T ProcessDetailText<T>(this T element) where T : TextElement => Track(element, Level.Detail);

	/// <summary>正文文本跟随阅读字号，偏好变化后由 Markdown/文本控件按新字号重排。</summary>
	public static T BodyText<T>(this T element) where T : TextElement => Track(element, Level.Body);

	private static T Track<T>(T element, Level level) where T : TextElement
	{
		if (Tracked.TryGetValue(element, out var entry))
		{
			entry.Level = level;
			Apply(element, level);
			return element;
		}

		Tracked.Add(element, new Entry(level));
		Apply(element, level);
		Live.Add(new WeakReference<TextElement>(element));
		if (++_trackedSinceSweep >= 128)
		{
			_trackedSinceSweep = 0;
			Live.RemoveAll(static item => !item.TryGetTarget(out _));
		}

		return element;
	}

	private static void Apply(TextElement element, Level level) =>
		element.FontSize = level switch
		{
			Level.Body => AppTheme.FontSizeChat,
			Level.Row => AppTheme.FontSizeChatRow,
			_ => AppTheme.FontSizeChatDetail,
		};

	private static void RefreshAll()
	{
		for (var index = Live.Count - 1; index >= 0; index--)
		{
			if (!Live[index].TryGetTarget(out var element))
			{
				Live.RemoveAt(index);
				continue;
			}

			if (Tracked.TryGetValue(element, out var entry))
			{
				Apply(element, entry.Level);
			}
			else
			{
				Live.RemoveAt(index);
			}
		}
	}

	private sealed class Entry(Level level)
	{
		public Level Level { get; set; } = level;
	}
}

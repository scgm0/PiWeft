using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 过程层字号跟随会话正文：主行比正文小两档，细节小四档，并设下限防止小字号时糊成一片。
/// 现有行视图不重建，靠弱引用登记在阅读偏好变化时原地改字号；虚拟化回收后弱引用自动失效。
internal static class ProcessTypography
{
	private enum Level
	{
		Row,
		Detail,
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
		element.FontSize = level == Level.Row ? AppTheme.FontSizeChatRow : AppTheme.FontSizeChatDetail;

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

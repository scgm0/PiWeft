using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.ContextFold;

/// <summary>引用号映射：条目 id ↔ <c>mNNNNN</c>。</summary>
public sealed class FoldRefMap
{
	public Dictionary<string, string> ByEntryId { get; } = new(StringComparer.Ordinal);

	public Dictionary<string, string> ByRef { get; } = new(StringComparer.Ordinal);

	/// <summary>下一个可发的引用号。</summary>
	public int NextIndex { get; set; } = 1;

	public string? RefOf(string? entryId) =>
		entryId is not null && ByEntryId.TryGetValue(entryId, out var value) ? value : null;
}

/// <summary>
/// 引用号：按会话文件的追加顺序发号，每个贡献消息的条目占一个号。
/// 分支切换与编辑重发只影响可见性，不复用已发出的号。
/// </summary>
public static class FoldRefs
{
	public const int Width = 5;

	public const int MaxIndex = 9_999_999;

	public const string Blocked = "BLOCKED";

	/// <summary>序号转 <c>mNNNNN</c>。</summary>
	public static string IndexToRef(int index)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(index, 1);
		ArgumentOutOfRangeException.ThrowIfGreaterThan(index, MaxIndex);
		return "m" + index.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(Width, '0');
	}

	/// <summary>解析消息引用；<c>m1</c> 与 <c>m00001</c> 等价。</summary>
	public static bool TryParse(string? reference, out int index)
	{
		index = 0;
		if (string.IsNullOrWhiteSpace(reference))
		{
			return false;
		}

		var text = reference.Trim();
		if (text.Length < 2 || text[0] is not ('m' or 'M'))
		{
			return false;
		}

		var digits = text.AsSpan(1);
		if (digits.Length > 1 && digits[0] == '0')
		{
			// 只接受连续的零填充；m00001 与 m1 等价。
			var nonZero = digits.TrimStart('0');
			if (nonZero.Length == 0)
			{
				return false;
			}

			digits = nonZero;
		}

		if (digits.Length > 7)
		{
			return false;
		}

		foreach (var character in digits)
		{
			if (character is < '0' or > '9')
			{
				return false;
			}
		}

		index = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
		return index is >= 1 and <= MaxIndex;
	}

	/// <summary>解析块引用 <c>bN</c>。</summary>
	public static bool TryParseBlock(string? reference, out int index)
	{
		index = 0;
		if (string.IsNullOrWhiteSpace(reference))
		{
			return false;
		}

		var text = reference.Trim();
		if (text.Length < 2 || text[0] is not ('b' or 'B'))
		{
			return false;
		}

		var digits = text.AsSpan(1);
		if (digits.Length > 9)
		{
			return false;
		}

		foreach (var character in digits)
		{
			if (character is < '0' or > '9')
			{
				return false;
			}
		}

		index = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
		return index >= 1;
	}

	/// <summary>展示用的升序端点：区间方向只是记法，倒着写也不会选到另一个范围。</summary>
	/// <summary>展示用的升序端点。</summary>
	public static (string Start, string End) Ordered(string startRef, string endRef)
	{
		if (TryParse(startRef, out var start) && TryParse(endRef, out var end) && end < start)
		{
			return (endRef, startRef);
		}

		return (startRef, endRef);
	}

	/// <summary>
	/// 按会话文件的追加顺序给条目发号。墓碑也占号：它占据了原条目的位置，
	/// 漏掉它会让之后所有引用号整体前移，模型手里的旧引用会指向别的消息。
	/// </summary>
	public static FoldRefMap Build(IReadOnlyList<SessionEntry> entries)
	{
		var map = new FoldRefMap();
		Extend(entries, map);
		return map;
	}

	/// <summary>
	/// 给已有映射补齐新条目。已有引用号不变：编辑重发只在内存里删条目时，
	/// 号也不回收，模型手里的旧引用不会指向替换后的消息。
	/// </summary>
	public static void Extend(IReadOnlyList<SessionEntry> entries, FoldRefMap map, int start = 0)
	{
		map.ByEntryId.EnsureCapacity(entries.Count);
		map.ByRef.EnsureCapacity(entries.Count);
		for (var index = start; index < entries.Count; index++)
		{
			var entry = entries[index];
			if (!ConsumesRef(entry) || map.ByEntryId.ContainsKey(entry.Id))
			{
				continue;
			}

			var assigned = IndexToRef(map.NextIndex++);
			map.ByEntryId[entry.Id] = assigned;
			map.ByRef[assigned] = entry.Id;
		}
	}

	private static bool ConsumesRef(SessionEntry entry) => entry switch
	{
		SessionMessageEntry => true,
		CompactionEntry => true,
		BranchSummaryEntry => true,
		CustomMessageEntry => true,
		DeletedEntry => true,
		_ => false,
	};
}

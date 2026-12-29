namespace PiWeft.Desktop;

internal enum UserChipKind
{
	File,
	Skill,
	Command,
}

/// 正文里可以画成行内 chip 的一段原文（文件引用或技能调用）。
/// 投影层只关心字符区间，渲染层再按 <see cref="Kind"/> 决定图标、配色与悬浮提示。
internal interface IUserChip
{
	UserChipKind Kind { get; }

	string Value { get; }

	string Display { get; }

	bool IsDirectory { get; }

	int Start { get; }

	int End { get; }
}

/// 用户消息 / 草稿里的技能调用：pi 的 wire token 是 <c>/skill:名称</c>。
/// 和文件引用一样只做展示层识别，发送给模型的原文不变。
internal sealed record UserSkillReference(string Name, int Start, int End) : IUserChip
{
	public UserChipKind Kind => UserChipKind.Skill;

	public string Value => Name;

	public string Display => Name;

	public bool IsDirectory => false;

	public string Command => "/skill:" + Name;
}

internal static class UserChips
{
	public static IReadOnlyList<IUserChip> Parse(string text, IReadOnlySet<string>? commandNames = null, string? cwd = null)
	{
		if (text.Length == 0) return [];
		var hasFiles = text.Contains('@');
		var hasSkills = text.Contains("/skill:", StringComparison.Ordinal);
		var hasCommands = commandNames is { Count: > 0 } && text.Contains('/');
		if (!hasFiles && !hasSkills && !hasCommands) return [];

		// 三个解析器共用一次 URL/代码块保护区扫描：草稿带 @ 时每键会走多遍投影与元素生成，
		// 各扫一次全文正则和逐行 fence 在长草稿上是实打实的浪费。
		var protectedSpans = UserFileReferences.ProtectedSpans(text);
		var files = hasFiles ? UserFileReferences.Parse(text, cwd, protectedSpans) : [];
		var skills = hasSkills ? UserSkillReferences.Parse(text, protectedSpans) : [];
		var commands = hasCommands ? UserCommandReferences.Parse(text, commandNames, protectedSpans) : [];
		var count = files.Count + skills.Count + commands.Count;
		if (count == 0) return [];

		var chips = new List<IUserChip>(count);
		chips.AddRange(files);
		chips.AddRange(skills);
		chips.AddRange(commands);
		chips.Sort(static (left, right) => left.Start.CompareTo(right.Start));
		var merged = new List<IUserChip>(chips.Count);
		var coverEnd = -1;
		foreach (var chip in chips)
		{
			// 文件路径可能把后面的 /skill:名称 一起吞进 token，先出现者胜出。
			if (chip.Start < coverEnd) continue;
			merged.Add(chip);
			coverEnd = chip.End;
		}
		return merged;
	}
}

/// 草稿与用户消息里的提示词/斜杠命令调用：<c>/review</c>、<c>/plan</c>。
/// 命令名走白名单（当前会话或起始页目标目录的模板 + 系统命令）；未知斜杠文本保持纯文本。
internal sealed record UserCommandReference(string Name, int Start, int End) : IUserChip
{
	public UserChipKind Kind => UserChipKind.Command;

	public string Value => Name;

	public string Display => Name;

	public bool IsDirectory => false;

	public string Command => "/" + Name;
}

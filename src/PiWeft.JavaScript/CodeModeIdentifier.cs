namespace PiWeft.JavaScript;

public static class CodeModeIdentifier
{
	/// 脚本使用的标识符：不能出现在 JavaScript 标识符里的字符换成 <c>_</c>。
	/// <c>mcp__docs__search</c> 原样保留，<c>my-tool</c> 变成 <c>my_tool</c>。
	public static string ToIdentifier(string name)
	{
		ArgumentNullException.ThrowIfNull(name);
		// 绝大多数工具名已经是合法 ASCII 标识符：直接返回原串，省掉逐 rune 扫描与 builder。
		if (IsAsciiIdentifier(name)) return name;

		var identifier = new System.Text.StringBuilder(name.Length);
		foreach (var rune in name.EnumerateRunes())
		{
			var valid = identifier.Length == 0
				? IsIdentifierStart(rune)
				: IsIdentifierPart(rune);
			identifier.Append(valid ? rune.ToString() : "_");
		}

		return identifier.Length == 0 ? "_" : identifier.ToString();
	}

	private static bool IsAsciiIdentifier(string name)
	{
		if (name.Length == 0) return false;
		for (var index = 0; index < name.Length; index++)
		{
			var c = name[index];
			var valid = index == 0
				? char.IsAsciiLetter(c) || c == '_' || c == '$'
				: char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$';
			if (!valid) return false;
		}

		return true;
	}

	private static bool IsIdentifierStart(System.Text.Rune rune) =>
		rune.Value is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') || rune.Value == '_' || rune.Value == '$';

	private static bool IsIdentifierPart(System.Text.Rune rune) =>
		IsIdentifierStart(rune) || rune.Value is >= '0' and <= '9';
}

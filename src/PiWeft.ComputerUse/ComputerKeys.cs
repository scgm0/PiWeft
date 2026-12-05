using System.Globalization;

namespace PiWeft.ComputerUse;

/// <summary>解析后的组合键：左边若干修饰键，右边一个主键。</summary>
internal readonly record struct KeyChord(IReadOnlyList<string> Modifiers, string Key);

/// <summary>跨平台的按键名映射。模型说 <c>Ctrl+Shift+A</c>，各后端自己换成平台键码。</summary>
internal static class ComputerKeys
{
	private static readonly Dictionary<string, string[]> X11NamesByKey = new(StringComparer.OrdinalIgnoreCase)
	{
		["enter"] = ["Return"],
		["return"] = ["Return"],
		["tab"] = ["Tab"],
		["escape"] = ["Escape"],
		["esc"] = ["Escape"],
		["backspace"] = ["BackSpace"],
		["delete"] = ["Delete"],
		["left"] = ["Left"],
		["right"] = ["Right"],
		["up"] = ["Up"],
		["down"] = ["Down"],
		["home"] = ["Home"],
		["end"] = ["End"],
		["pageup"] = ["Prior"],
		["pagedown"] = ["Next"],
		["space"] = ["space"],
		["f1"] = ["F1"],
		["f2"] = ["F2"],
		["f3"] = ["F3"],
		["f4"] = ["F4"],
		["f5"] = ["F5"],
		["f6"] = ["F6"],
		["f7"] = ["F7"],
		["f8"] = ["F8"],
		["f9"] = ["F9"],
		["f10"] = ["F10"],
		["f11"] = ["F11"],
		["f12"] = ["F12"],
	};

	private static readonly Dictionary<string, ushort> WindowsVirtualKeys = new(StringComparer.OrdinalIgnoreCase)
	{
		["enter"] = 0x0D,
		["return"] = 0x0D,
		["tab"] = 0x09,
		["escape"] = 0x1B,
		["esc"] = 0x1B,
		["backspace"] = 0x08,
		["delete"] = 0x2E,
		["left"] = 0x25,
		["right"] = 0x27,
		["up"] = 0x26,
		["down"] = 0x28,
		["home"] = 0x24,
		["end"] = 0x23,
		["pageup"] = 0x21,
		["pagedown"] = 0x22,
		["space"] = 0x20,
		["f1"] = 0x70,
		["f2"] = 0x71,
		["f3"] = 0x72,
		["f4"] = 0x73,
		["f5"] = 0x74,
		["f6"] = 0x75,
		["f7"] = 0x76,
		["f8"] = 0x77,
		["f9"] = 0x78,
		["f10"] = 0x79,
		["f11"] = 0x7A,
		["f12"] = 0x7B,
	};

	private static readonly Dictionary<string, ushort> MacKeycodes = new(StringComparer.OrdinalIgnoreCase)
	{
		["enter"] = 0x24,
		["return"] = 0x24,
		["tab"] = 0x30,
		["escape"] = 0x35,
		["esc"] = 0x35,
		["backspace"] = 0x33,
		["delete"] = 0x75,
		["left"] = 0x7B,
		["right"] = 0x7C,
		["up"] = 0x7E,
		["down"] = 0x7D,
		["home"] = 0x73,
		["end"] = 0x77,
		["pageup"] = 0x74,
		["pagedown"] = 0x79,
		["space"] = 0x31,
		["f1"] = 0x7A,
		["f2"] = 0x78,
		["f3"] = 0x63,
		["f4"] = 0x76,
		["f5"] = 0x60,
		["f6"] = 0x61,
		["f7"] = 0x62,
		["f8"] = 0x64,
		["f9"] = 0x65,
		["f10"] = 0x6D,
		["f11"] = 0x67,
		["f12"] = 0x6F,
	};

	/// <summary>把 <c>Ctrl+Shift+A</c> 拆成修饰键与主键。主键是最后一段。</summary>
	public static KeyChord Parse(string text)
	{
		var value = (text ?? string.Empty).Trim();
		if (value.Length == 0)
		{
			throw new ComputerException("按键是空的。");
		}

		// "+" 自己也能当主键（Ctrl++）：先把它从尾巴上摘掉，剩下的才按 + 拆。
		var key = string.Empty;
		if (value.EndsWith("++", StringComparison.Ordinal) || value == "+")
		{
			key = "+";
			value = value.Length == 1 ? string.Empty : value[..^2].Trim();
		}

		var parts = value.Length == 0
			? []
			: value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		if (parts.Length == 0 && key.Length == 0)
		{
			throw new ComputerException($"看不懂这个按键：{text}。");
		}

		var modifiers = key.Length > 0 ? parts : parts[..^1];
		var main = key.Length > 0 ? key : parts[^1];
		foreach (var modifier in modifiers)
		{
			// 拼错的修饰键在解析期就报，别拖到后端才说「不认识这个键」。
			if (!IsModifier(modifier))
			{
				throw new ComputerException(
					$"不认识的修饰键：{modifier}。可用 Ctrl、Alt、Shift、Meta，用 + 连起来再接主键。");
			}
		}

		if (IsModifier(main))
		{
			throw new ComputerException($"{main} 是修饰键，还缺一个主键，例如 {main}+A。");
		}

		return new KeyChord(modifiers, main);
	}

	/// <summary>这个字是不是修饰键的名字。</summary>
	public static bool IsModifier(string name) => name.ToLowerInvariant() switch
	{
		"ctrl" or "control" or "shift" or "alt" or "option" or "super" or "meta" or "win" or "cmd" or "command" => true,
		_ => false,
	};

	/// <summary>X11 的 keysym 名。同一主键可能有多个可用名字。</summary>
	public static string[] X11Names(string key) =>
		X11NamesByKey.TryGetValue(key, out var names) ? names : [key];

	/// <summary>Windows 虚拟键码。单字符按大写字母/数字处理。</summary>
	public static ushort WindowsVirtualKey(string key)
	{
		if (WindowsVirtualKeys.TryGetValue(key, out var code))
		{
			return code;
		}

		if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0]))
		{
			return char.ToUpperInvariant(key[0]);
		}

		throw new ComputerException($"不认识的按键：{key}。");
	}

	/// <summary>macOS 虚拟键码。</summary>
	public static ushort MacKeycode(string key)
	{
		if (MacKeycodes.TryGetValue(key, out var code))
		{
			return code;
		}

		if (key.Length == 1 && MacLetterKeycodes.TryGetValue(char.ToLowerInvariant(key[0]), out var letter))
		{
			return letter;
		}

		throw new ComputerException($"不认识的按键：{key}。");
	}

	// ANSI 布局的字母与数字键码，与键盘布局无关的物理位置。
	private static readonly Dictionary<char, ushort> MacLetterKeycodes = new()
	{
		['a'] = 0x00, ['s'] = 0x01, ['d'] = 0x02, ['f'] = 0x03, ['h'] = 0x04, ['g'] = 0x05,
		['z'] = 0x06, ['x'] = 0x07, ['c'] = 0x08, ['v'] = 0x09, ['b'] = 0x0B, ['q'] = 0x0C,
		['w'] = 0x0D, ['e'] = 0x0E, ['r'] = 0x0F, ['y'] = 0x10, ['t'] = 0x11, ['1'] = 0x12,
		['2'] = 0x13, ['3'] = 0x14, ['4'] = 0x15, ['6'] = 0x16, ['5'] = 0x17, ['9'] = 0x19,
		['7'] = 0x1A, ['8'] = 0x1C, ['0'] = 0x1D, ['o'] = 0x1F, ['u'] = 0x20, ['i'] = 0x22,
		['p'] = 0x23, ['l'] = 0x25, ['j'] = 0x26, ['k'] = 0x28, ['n'] = 0x2D, ['m'] = 0x2E,
	};

	/// <summary>修饰键在 macOS 上的 flags 位。</summary>
	public static ulong MacFlags(string modifier) => modifier.ToLowerInvariant() switch
	{
		"ctrl" or "control" => 1UL << 18,
		"shift" => 1UL << 17,
		"alt" or "option" => 1UL << 19,
		"super" or "meta" or "win" or "cmd" or "command" => 1UL << 20,
		_ => throw new ComputerException($"不认识的修饰键：{modifier}。"),
	};

	/// <summary>项目里统一打印坐标，避免各后端用不同区域格式。</summary>
	public static string Describe(int x, int y) =>
		string.Create(CultureInfo.InvariantCulture, $"({x}, {y})");
}

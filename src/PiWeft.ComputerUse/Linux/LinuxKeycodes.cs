namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// US 键盘布局的 ASCII 映射。<c>/dev/uinput</c> 只能发键码，发不了字符，
/// 所以中文这类非键盘字符在 uinput 路径上打不出来，需要走剪贴板。
/// </summary>
internal static class LinuxKeycodes
{
	private static readonly Dictionary<char, ushort> Plain = new()
	{
		['1'] = 2, ['2'] = 3, ['3'] = 4, ['4'] = 5, ['5'] = 6, ['6'] = 7, ['7'] = 8, ['8'] = 9, ['9'] = 10, ['0'] = 11,
		['-'] = 12, ['='] = 13, ['['] = 26, [']'] = 27, [';'] = 39, ['\''] = 40, ['`'] = 41, ['\\'] = 43,
		[','] = 51, ['.'] = 52, ['/'] = 53, [' '] = 57,
		['q'] = 16, ['w'] = 17, ['e'] = 18, ['r'] = 19, ['t'] = 20, ['y'] = 21, ['u'] = 22, ['i'] = 23, ['o'] = 24, ['p'] = 25,
		['a'] = 30, ['s'] = 31, ['d'] = 32, ['f'] = 33, ['g'] = 34, ['h'] = 35, ['j'] = 36, ['k'] = 37, ['l'] = 38,
		['z'] = 44, ['x'] = 45, ['c'] = 46, ['v'] = 47, ['b'] = 48, ['n'] = 49, ['m'] = 50,
	};

	private static readonly Dictionary<char, ushort> Shifted = new()
	{
		['!'] = 2, ['@'] = 3, ['#'] = 4, ['$'] = 5, ['%'] = 6, ['^'] = 7, ['&'] = 8, ['*'] = 9, ['('] = 10, [')'] = 11,
		['_'] = 12, ['+'] = 13, ['{'] = 26, ['}'] = 27, [':'] = 39, ['"'] = 40, ['~'] = 41, ['|'] = 43,
		['<'] = 51, ['>'] = 52, ['?'] = 53,
	};

	public static bool TryMap(int codePoint, out ushort keycode, out bool shift)
	{
		shift = false;
		if (codePoint is < 0x20 or > 0x7E)
		{
			keycode = 0;
			return false;
		}

		var character = (char)codePoint;
		if (char.IsAsciiLetterUpper(character))
		{
			shift = true;
			return Plain.TryGetValue(char.ToLowerInvariant(character), out keycode);
		}

		if (Plain.TryGetValue(character, out keycode))
		{
			return true;
		}

		if (Shifted.TryGetValue(character, out keycode))
		{
			shift = true;
			return true;
		}

		return false;
	}
}

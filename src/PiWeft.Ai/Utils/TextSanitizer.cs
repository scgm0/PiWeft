using System.Buffers;
using System.Text;

namespace PiWeft.Ai.Utils;

public static class TextSanitizer
{
	/// 丢弃落单的 UTF-16 代理项。含孤立代理项的请求会被 provider 拒绝或破坏，而这类字符正是
	/// 流在码点中间被截断时产生的。
	// 代理项全在一个连续区间里：一次向量化查找就能判掉绝大多数请求（提示词是几十 KB）。
	private static readonly SearchValues<char> Surrogates = CreateSurrogates();

	private static SearchValues<char> CreateSurrogates()
	{
		var chars = new char[0xE000 - 0xD800];
		for (var i = 0; i < chars.Length; i++)
		{
			chars[i] = (char)(0xD800 + i);
		}

		return SearchValues.Create(chars);
	}

	/// <summary>文本里是否含有任何 UTF-16 代理项字符（含成对代理项）。</summary>
	internal static bool HasSurrogates(ReadOnlySpan<char> value) => value.IndexOfAny(Surrogates) >= 0;

	public static string SanitizeSurrogates(string value)
	{
		if (!HasSurrogates(value))
		{
			return value;
		}

		var needsWork = false;
		for (var i = 0; i < value.Length; i++)
		{
			var c = value[i];
			if (char.IsHighSurrogate(c))
			{
				if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
				{
					needsWork = true;
					break;
				}

				i++;
			}
			else if (char.IsLowSurrogate(c))
			{
				needsWork = true;
				break;
			}
		}

		if (!needsWork)
		{
			return value;
		}

		var builder = new StringBuilder(value.Length);
		for (var i = 0; i < value.Length; i++)
		{
			var c = value[i];
			if (char.IsHighSurrogate(c))
			{
				if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
				{
					builder.Append(c).Append(value[i + 1]);
					i++;
				}

				continue;
			}

			if (char.IsLowSurrogate(c))
			{
				continue;
			}

			builder.Append(c);
		}

		return builder.ToString();
	}
}

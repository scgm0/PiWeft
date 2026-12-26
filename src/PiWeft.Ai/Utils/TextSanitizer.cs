using System.Text;
using System.Text.Unicode;

namespace PiWeft.Ai.Utils;

public static class TextSanitizer
{
	/// 丢弃落单的 UTF-16 代理项。含孤立代理项的请求会被 provider 拒绝或破坏，而这类字符正是
	/// 流在码点中间被截断时产生的。
	public static string SanitizeSurrogates(string value)
	{
		// UTF-16 校验用向量化实现覆盖整串，正常提示词直接早退。
		if (Utf16.IsValid(value))
		{
			return value;
		}

		var builder = new StringBuilder(value.Length);
		var index = 0;
		while (true)
		{
			var relative = Utf16.IndexOfInvalidSubsequence(value.AsSpan(index));
			if (relative < 0)
			{
				builder.Append(value, index, value.Length - index);
				break;
			}

			if (relative > 0)
			{
				builder.Append(value, index, relative);
			}

			index += relative + 1;
		}

		return builder.ToString();
	}
}

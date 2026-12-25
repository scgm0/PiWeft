using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace PiWeft.CodingAgent.Tools;

/// <summary>
/// 把 shell 输出整理成可以安全放进模型上下文、会话 JSONL 和 UI 的文本。
/// 对应 pi 的 <c>stripAnsi</c> + <c>sanitizeBinaryOutput</c>：
/// 命令可能打印二进制文件、PNG、进度条或彩色日志，NUL/ESC 进入上下文后，
/// 轻则污染渲染，重则被 provider 以 400 拒绝，整段会话再也发不出去。
/// <c>\r</c> 有意保留（pi 的 bash 工具同样保留原始输出，显示层再处理）。
/// </summary>
internal static partial class ShellTextSanitizer
{
	// 与 pi 的 utils/ansi.ts 保持同一套模式（ansi-regex 的移植）。
	private const string St = @"(?:\u0007|\u001B\u005C|\u009C)";
	private const string OscStart = @"\u001B\]";
	private const string CsiStart = @"(?:(?:\u001B\[|\u009B)[<=>]|[\u001B\u009B][[\]()#;?]*)(?:\d{1,4}(?:[;:]\d{0,4})*)?";
	private const string CsiFinal = @"[\dA-PR-TZcf-nq-uy=><~]";

	/// <summary>流式输出里最多扣住这么长的未完成转义序列，避免无界等待。</summary>
	private const int MaxPendingAnsiLength = 256;

	// 每块输出都要先扫一遍 ANSI 起始符与控制字符；SearchValues 让这两次预检走向量化路径。
	private static readonly SearchValues<char> AnsiStarts = SearchValues.Create("\u001B\u009B");

	private static readonly SearchValues<char> RemovedControlChars = SearchValues.Create(
		"\u0000\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u000B\u000C\u000E\u000F" +
		"\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F" +
		"\uFFF9\uFFFA\uFFFB");

	// 延迟正文只存 UTF-8：先扫候选字节，命中 C2/EF 还要确认才需要解码。
	private static readonly SearchValues<byte> SanitizeCandidates = SearchValues.Create(BuildSanitizeCandidates());

	private static byte[] BuildSanitizeCandidates()
	{
		var values = new List<byte>(31);
		for (var value = 0; value < 0x20; value++)
		{
			if (value is not (0x09 or 0x0A or 0x0D))
			{
				values.Add((byte)value);
			}
		}

		values.Add(0xC2);
		values.Add(0xEF);
		return values.ToArray();
	}

	/// <summary>UTF-8 正文是否可能被 <see cref="Sanitize"/> 改动；无候选字节时可直接跳过解码。</summary>
	public static bool MayNeedSanitize(ReadOnlySpan<byte> utf8)
	{
		var index = 0;
		while (index < utf8.Length)
		{
			var relative = utf8[index..].IndexOfAny(SanitizeCandidates);
			if (relative < 0)
			{
				return false;
			}

			var position = index + relative;
			var value = utf8[position];
			if (value < 0x20)
			{
				return true;
			}

			if (value == 0xC2 && position + 1 < utf8.Length && utf8[position + 1] == 0x9B)
			{
				return true;
			}

			if (value == 0xEF && position + 2 < utf8.Length && utf8[position + 1] == 0xBF &&
				utf8[position + 2] is >= 0xB9 and <= 0xBB)
			{
				return true;
			}

			index = position + 1;
		}

		return false;
	}

	[GeneratedRegex("(?:" + OscStart + @"[\s\S]*?" + St + ")|" + CsiStart + CsiFinal, RegexOptions.CultureInvariant)]
	private static partial Regex AnsiRegex();

	[GeneratedRegex(
		"(?:" + OscStart + @"(?:[^\u0007\u009C\u001B]|\u001B(?!\\))*|" + CsiStart + ")$",
		RegexOptions.CultureInvariant)]
	private static partial Regex UnfinishedAnsiSuffixRegex();

	/// <summary>
	/// 把流式文本拆成「现在可以安全清洗的前缀」和「末尾尚未收完的 ANSI 序列」。
	/// 序列被拆在两个 chunk 里时（<c>ESC[</c> + <c>31m</c>），直接逐块 strip 会漏掉前半段。
	/// </summary>
	public static (string Complete, string Pending) SplitIncompleteAnsiSuffix(string value)
	{
		if (value.AsSpan().IndexOfAny(AnsiStarts) < 0)
		{
			return (value, string.Empty);
		}

		var windowStart = Math.Max(0, value.Length - MaxPendingAnsiLength);
		var window = windowStart == 0 ? value : value[windowStart..];
		var match = UnfinishedAnsiSuffixRegex().Match(window);
		if (!match.Success)
		{
			return (value, string.Empty);
		}

		var splitAt = windowStart + match.Index;
		return (value[..splitAt], value[splitAt..]);
	}

	public static string StripAnsi(string value)
	{
		if (value.AsSpan().IndexOfAny(AnsiStarts) < 0)
		{
			return value;
		}

		return AnsiRegex().Replace(value, string.Empty);
	}

	/// <summary>
	/// 去掉 ANSI 转义与 NUL/控制字符。保留 tab、CR、LF 与所有可见 Unicode。
	/// </summary>
	public static string Sanitize(string value)
	{
		if (value.Length == 0)
		{
			return value;
		}

		var stripped = StripAnsi(value);
		if (stripped.AsSpan().IndexOfAny(RemovedControlChars) < 0)
		{
			return stripped;
		}

		var builder = new StringBuilder(stripped.Length);
		foreach (var ch in stripped)
		{
			if (IsRemovedControl(ch))
			{
				continue;
			}

			builder.Append(ch);
		}

		return builder.ToString();
	}

	/// <summary>与 pi 的 sanitizeBinaryOutput 相同：保留 tab、LF、CR。</summary>
	private static bool IsRemovedControl(char ch) =>
		ch <= '\u0008' ||
		ch == '\u000B' ||
		ch == '\u000C' ||
		(ch >= '\u000E' && ch <= '\u001F') ||
		(ch >= '\uFFF9' && ch <= '\uFFFB');
}

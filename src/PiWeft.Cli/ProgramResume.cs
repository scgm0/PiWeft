using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PiWeft.Cli;

/// <summary>
/// Program Resume Protocol（OSC 7577）：程序告诉终端重启后用什么命令把它带回来。
/// 终端把 token 放进环境变量，报告用 <c>sha256(body:token)</c> 签名，只经过终端转发的内容（cat、日志、ssh）伪造不了。
/// 规格：https://www.superlogical.com/rex/docs/build/program-resume
/// </summary>
internal static class ProgramResume
{
	/// <summary>终端把 token 交给第一个进程用的环境变量名。</summary>
	public const string TokenEnvVar = "OSC7577_TOKEN";

	// 终端普遍接受的上下限：超出可能被忽略，留下的是旧命令，所以宁可发 clear。
	private const int MaxSequenceBytes = 2048;
	private const int MaxArgvElements = 64;

	/// <summary>取走 token 并从环境里删掉：子进程拿到它就能替换父进程的命令。</summary>
	public static string? TakeToken()
	{
		var token = Environment.GetEnvironmentVariable(TokenEnvVar);
		Environment.SetEnvironmentVariable(TokenEnvVar, null);
		return string.IsNullOrEmpty(token) ? null : token;
	}

	/// <summary>编码一条恢复命令；协议载不动（控制字符、相对路径、超长）时返回 clear 序列。</summary>
	public static string Report(string token, IReadOnlyList<string> argv, string? cwd)
	{
		if (Encode(argv, cwd) is { } pairs && Build(token, pairs) is { } sequence && Encoding.UTF8.GetByteCount(sequence) <= MaxSequenceBytes)
		{
			return sequence;
		}

		return Clear(token);
	}

	/// <summary>去掉本进程登记的命令：用户退出后终端不该再恢复它。</summary>
	public static string Clear(string token) => Build(token, ["clear=1"]);

	/// <summary>给用户抄的 shell 命令；参数含特殊字符时加单引号。</summary>
	public static string FormatCommand(IReadOnlyList<string> argv) => string.Join(" ", argv.Select(Quote));

	private static List<string>? Encode(IReadOnlyList<string> argv, string? cwd)
	{
		if (argv.Count == 0 || argv.Count > MaxArgvElements || !IsReportableProgram(argv[0]))
		{
			return null;
		}

		if (!argv.All(IsReportableText))
		{
			return null;
		}

		var pairs = new List<string> { "argv=" + string.Join(",", argv.Select(EncodeText)) };
		if (cwd is not null)
		{
			if (!Path.IsPathRooted(cwd) || !IsReportableText(cwd))
			{
				return null;
			}

			pairs.Add("cwd=" + EncodeText(cwd));
		}

		return pairs;
	}

	private static string Build(string token, List<string> pairs)
	{
		var body = string.Join(":", [
			$"pid={Environment.ProcessId.ToString(CultureInfo.InvariantCulture)}",
			$"time={DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}",
			.. pairs,
		]);
		var mac = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{body}:{token}")));
		return $"\u001b]7577;{body}:mac={mac}\u001b\\";
	}

	private static bool IsReportableProgram(string program)
	{
		if (program.Length == 0 || program.StartsWith('-'))
		{
			return false;
		}

		var bare = !program.Contains('/') && !program.Contains('\\');
		return bare || Path.IsPathRooted(program);
	}

	// 控制字符会被终端截断；孤立代理项没有 UTF-8 编码，转码会静默改掉参数。
	private static bool IsReportableText(string text) =>
		!text.Any(static c => char.IsControl(c) || c is >= '\u007f' and <= '\u009f' || char.IsSurrogate(c));

	private static string EncodeText(string text) =>
		Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

	private static string Quote(string value) =>
		value.Length > 0 && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '/' or '~' or '@' or ':')
			? value
			: "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}

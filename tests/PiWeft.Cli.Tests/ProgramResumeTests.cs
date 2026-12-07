using System.Text;
using Xunit;

namespace PiWeft.Cli.Tests;

public class ProgramResumeTests
{
	private static string Decode(string sequence, string field)
	{
		var body = sequence.TrimStart()[..];
		Assert.StartsWith("\u001b]7577;", body, StringComparison.Ordinal);
		Assert.EndsWith("\u001b\\", body, StringComparison.Ordinal);
		var inner = body["\u001b]7577;".Length..^2];
		foreach (var pair in inner.Split(':'))
		{
			if (pair.StartsWith(field + "=", StringComparison.Ordinal))
			{
				return pair[(field.Length + 1)..];
			}
		}

		throw new Xunit.Sdk.XunitException($"missing field {field} in {sequence}");
	}

	private static string DecodeText(string sequence, string field) =>
		Encoding.UTF8.GetString(Convert.FromBase64String(Decode(sequence, field)));

	[Fact]
	public void ReportCarriesArgvCwdAndMac()
	{
		var sequence = ProgramResume.Report("secret", ["pi", "--session", "abc"], "/work/project");

		Assert.Contains(":mac=", sequence);
		var argv = Decode(sequence, "argv").Split(',');
		Assert.Equal(["pi", "--session", "abc"], [.. argv.Select(static value => Encoding.UTF8.GetString(Convert.FromBase64String(value)))]);
		Assert.Equal("/work/project", DecodeText(sequence, "cwd"));
	}

	[Fact]
	public void ReportClearsWhenTheProtocolCannotCarryTheCommand()
	{
		// 换行会截断序列：宁可清掉，也别让终端保留一条旧命令。
		Assert.Contains("clear=1", ProgramResume.Report("secret", ["pi", "--session", "a\nb"], null));
		// 相对程序名与相对 cwd 协议载不了。
		Assert.Contains("clear=1", ProgramResume.Report("secret", ["./pi"], null));
		Assert.Contains("clear=1", ProgramResume.Report("secret", ["pi"], "work"));
		// 太多参数会被终端忽略。
		Assert.Contains("clear=1", ProgramResume.Report("secret", [.. Enumerable.Repeat("arg", 65)], null));
		// 超长序列。
		Assert.Contains("clear=1", ProgramResume.Report("secret", ["pi", new string('x', 2000)], null));
	}

	[Fact]
	public void ClearMarksTheCommandAsRemoved()
	{
		Assert.Contains("clear=1", ProgramResume.Clear("secret"));
	}

	[Fact]
	public void TakeTokenRemovesTheEnvironmentVariable()
	{
		Environment.SetEnvironmentVariable(ProgramResume.TokenEnvVar, "token-1");
		try
		{
			Assert.Equal("token-1", ProgramResume.TakeToken());
			// 第二个进程不该再看到它。
			Assert.Null(ProgramResume.TakeToken());
		}
		finally
		{
			Environment.SetEnvironmentVariable(ProgramResume.TokenEnvVar, null);
		}
	}

	[Fact]
	public void FormatCommandQuotesOnlyWhenNeeded()
	{
		Assert.Equal("pi --session abc", ProgramResume.FormatCommand(["pi", "--session", "abc"]));
		Assert.Equal("pi --session 'a b'", ProgramResume.FormatCommand(["pi", "--session", "a b"]));
		Assert.Equal(@"'it''s'", ProgramResume.FormatCommand(["it's"]).Replace("'\\''", "''", StringComparison.Ordinal));
	}
}

using System.Text.Json.Nodes;
using PiWeft.CodingAgent.Tools;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

/// 对照 pi 的 Windows shell 解析：命令传输方式、PowerShell 退出码后缀、shellPath 展开、输出 schema。
[Collection("shell-process")]
public sealed class ShellCommandConfigTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-shellcfg-" + Guid.NewGuid().ToString("N")[..8]);

	public ShellCommandConfigTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	[Theory]
	[InlineData(@"C:\Program Files\Git\bin\bash.exe", true)]
	[InlineData(@"C:\msys64\usr\bin\bash", true)]
	[InlineData(@"C:\Program Files\Git\bin\bash.EXE", true)]
	[InlineData(@"C:\Users\me\AppData\Local\Microsoft\WindowsApps\bash.exe", false)]
	[InlineData(@"C:\Users\me\AppData\Local\Microsoft\WindowsApps\CanonicalGroupLimited.Ubuntu\bash.exe", false)]
	[InlineData(@"C:\Program Files\Git\usr\bin\dash.exe", false)]
	[InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe", false)]
	public void IsWindowsBashPathMatchesPi(string path, bool expected) =>
		Assert.Equal(expected, ShellRunner.IsWindowsBashPath(path));

	[Fact]
	public void PowerShellCommandAddsExitSuffixOnlyForWindowsPowerShell()
	{
		var command = ShellRunner.PreparePowerShellCommand("git push 2>&1", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe");

		Assert.StartsWith(ShellRunner.Utf8OutputPrefix, command);
		Assert.EndsWith(ShellRunner.WindowsPowerShellExitSuffix, command);
		Assert.Contains("git push 2>&1", command);
	}

	[Fact]
	public void PowerShellCommandSkipsSuffixForPowerShell7()
	{
		var command = ShellRunner.PreparePowerShellCommand("git push 2>&1", @"C:\Program Files\PowerShell\7\pwsh.exe");

		Assert.StartsWith(ShellRunner.Utf8OutputPrefix, command);
		Assert.Equal($"{ShellRunner.Utf8OutputPrefix}git push 2>&1", command);
	}

	[Fact]
	public void PowerShellCommandSkipsSuffixWhenCommandEndsWithBacktick()
	{
		var command = ShellRunner.PreparePowerShellCommand("Get-ChildItem `", @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe");

		Assert.Equal($"{ShellRunner.Utf8OutputPrefix}Get-ChildItem `", command);
	}

	[Fact]
	public void PowerShellTelemetryOptOutKeepsUserValue()
	{
		var inherited = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
		{
			["POWERSHELL_TELEMETRY_OPTOUT"] = "0",
		};
		ShellRunner.AddPowerShellEnvironment(inherited);
		Assert.Equal("0", inherited["POWERSHELL_TELEMETRY_OPTOUT"]);

		var absent = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
		ShellRunner.AddPowerShellEnvironment(absent);
		Assert.Equal("1", absent["POWERSHELL_TELEMETRY_OPTOUT"]);

		// 进程继承表用忽略大小写的键，显式参数表用 Ordinal；两种表都不能覆盖已有设置。
		var mixedCase = new Dictionary<string, string?>(StringComparer.Ordinal)
		{
			["powershell_telemetry_optout"] = "0",
		};
		ShellRunner.AddPowerShellEnvironment(mixedCase);
		Assert.Equal("0", mixedCase["powershell_telemetry_optout"]);
	}

	[Fact]
	public void ShellPathExpandsHomeAndFileUrls()
	{
		// 不存在的路径报错里应带展开后的绝对路径。
		var expandedHome = Path.Combine(ToolPaths.HomeDirectory, "piweft-no-such-shell");
		var error = Assert.Throws<InvalidOperationException>(() => ShellRunner.ShellCommand("~/piweft-no-such-shell"));
		Assert.Equal($"Custom shell path not found: {expandedHome}", error.Message);

		var shellFile = Path.Combine(_root, "custom-shell");
		File.WriteAllText(shellFile, string.Empty);
		var fromUrl = ShellRunner.ShellCommand(new Uri(shellFile).AbsoluteUri);
		Assert.Equal(shellFile, fromUrl.FileName);
	}

	[Fact]
	public void ShellOutputSchemaDeclaresFullOutputError()
	{
		var schema = ShellToolFormatter.ShellOutputSchema();
		var properties = Assert.IsType<JsonObject>(schema["properties"]);
		var fullOutputError = Assert.IsType<JsonObject>(properties["full_output_error"]);
		Assert.Equal("string", fullOutputError["type"]!.GetValue<string>());
		Assert.Contains("could not be saved", fullOutputError["description"]!.GetValue<string>());

		var required = Assert.IsType<JsonArray>(schema["required"]).Select(static node => node!.GetValue<string>()).ToArray();
		Assert.DoesNotContain("full_output_error", required);
		Assert.DoesNotContain("full_output_path", required);
	}

	[Fact]
	public async Task EnvCommandRunnerRunsLongCommandsInFull()
	{
		if (OperatingSystem.IsWindows())
		{
			return; // 用外层 bash 验证 runner 脚本语义
		}

		var inner = $"printf 'START\\n'; # {string.Concat(Enumerable.Repeat("a ", 10_000))}\nprintf 'DONE\\n'";
		var result = await RunThroughRunnerAsync(inner);

		Assert.Equal(0, result.ExitCode);
		Assert.Equal("START\nDONE\n", result.Output);
	}

	[Fact]
	public async Task EnvCommandRunnerSplitsNewlineCommandsCorrectly()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		// 若被按换行拆成 argv，`bash -c true` 后 `false` 会成为 $0 并退出 0。
		var result = await RunThroughRunnerAsync("true\nfalse");

		Assert.Equal(1, result.ExitCode);
	}

	[Fact]
	public async Task EnvCommandRunnerRunsDashLeadingCommands()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var result = await RunThroughRunnerAsync("--");

		Assert.Equal(127, result.ExitCode);
		Assert.Contains("--", result.Output);
	}

	[Fact]
	public async Task EnvCommandRunnerKeepsStatusStdinAndExitCode()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var result = await RunThroughRunnerAsync("printf 'status=%s\\n' \"$?\"; exit 7");

		Assert.Equal(7, result.ExitCode);
		Assert.Equal("status=0\n", result.Output);
	}

	[Fact]
	public async Task EnvCommandRunnerHidesCommandVariableFromChildren()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var result = await RunThroughRunnerAsync(
			$"printf '%s\\n' \"${{{ShellRunner.CommandEnvironmentVariable}:-unset}}\"; env | grep -c \"^{ShellRunner.CommandEnvironmentVariable}=\"");

		Assert.Equal(1, result.ExitCode);
		Assert.Equal("unset\n0\n", result.Output);
	}

	[Fact]
	public async Task EnvCommandRunnerFailsWhenVariableIsMissing()
	{
		if (OperatingSystem.IsWindows())
		{
			return;
		}

		var invocation = new ShellInvocation
		{
			Environment = new Dictionary<string, string?>
			{
				["TEST_ENV_RUNNER"] = ShellRunner.WindowsEnvCommandRunner,
				[ShellRunner.CommandEnvironmentVariable] = null,
			},
		};
		var result = await ShellRunner.RunAsync(
			"eval \"$TEST_ENV_RUNNER\"",
			_root,
			30,
			onOutput: null,
			CancellationToken.None,
			invocation);

		Assert.NotEqual(0, result.ExitCode);
		Assert.Contains("the command was not passed in PI_BASH_COMMAND", result.Output);
	}

	private Task<ShellResult> RunThroughRunnerAsync(string inner) => ShellRunner.RunAsync(
		"eval \"$TEST_ENV_RUNNER\"",
		_root,
		30,
		onOutput: null,
		CancellationToken.None,
		new ShellInvocation
		{
			Environment = new Dictionary<string, string?>
			{
				["TEST_ENV_RUNNER"] = ShellRunner.WindowsEnvCommandRunner,
				[ShellRunner.CommandEnvironmentVariable] = inner,
			},
		});
}

using System.Diagnostics;
using PiWeft.CodingAgent.Resources;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public sealed class GitProcessEnvironmentTests
{
	[Fact]
	public void ApplyDisablesTerminalPromptsAndEnablesSshBatchModeByDefault()
	{
		var info = new ProcessStartInfo("git");
		info.Environment.Remove("GIT_TERMINAL_PROMPT");
		info.Environment.Remove("GIT_SSH_COMMAND");
		info.Environment.Remove("GIT_SSH");

		GitProcessEnvironment.Apply(info);

		Assert.Equal("0", info.Environment["GIT_TERMINAL_PROMPT"]);
		Assert.Equal("ssh -o BatchMode=yes", info.Environment["GIT_SSH_COMMAND"]);
	}

	[Fact]
	public void ApplyPreservesCustomGitSshWithoutSettingSshCommand()
	{
		var info = new ProcessStartInfo("git");
		info.Environment.Remove("GIT_SSH_COMMAND");
		info.Environment["GIT_SSH"] = "C:\\Tools\\plink.exe";

		GitProcessEnvironment.Apply(info);

		Assert.False(info.Environment.ContainsKey("GIT_SSH_COMMAND"));
		Assert.Equal("C:\\Tools\\plink.exe", info.Environment["GIT_SSH"]);
	}

	[Fact]
	public void ApplyPreservesAnExplicitSshCommandAndReplacesBlankValue()
	{
		var custom = new ProcessStartInfo("git");
		custom.Environment["GIT_SSH_COMMAND"] = "ssh -i ~/.ssh/work-key";
		GitProcessEnvironment.Apply(custom);
		Assert.Equal("ssh -i ~/.ssh/work-key", custom.Environment["GIT_SSH_COMMAND"]);

		var blank = new ProcessStartInfo("git");
		blank.Environment["GIT_SSH_COMMAND"] = "   ";
		blank.Environment.Remove("GIT_SSH");
		GitProcessEnvironment.Apply(blank);
		Assert.Equal("ssh -o BatchMode=yes", blank.Environment["GIT_SSH_COMMAND"]);
	}
}

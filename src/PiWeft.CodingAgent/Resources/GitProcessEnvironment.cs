using System.Diagnostics;

namespace PiWeft.CodingAgent.Resources;

/// 让读取输出的 git 命令失败而不是挂起等终端输入；SSH 缺省强制 BatchMode，
/// 用户显式给的 GIT_SSH_COMMAND 或 GIT_SSH 保留。
internal static class GitProcessEnvironment
{
	public static bool IsGit(string fileName)
	{
		var name = Path.GetFileNameWithoutExtension(fileName);
		return string.Equals(name, "git", StringComparison.OrdinalIgnoreCase);
	}

	public static void Apply(ProcessStartInfo startInfo)
	{
		startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
		var hasCommand = startInfo.Environment.TryGetValue("GIT_SSH_COMMAND", out var command) &&
			!string.IsNullOrWhiteSpace(command);
		var hasSsh = startInfo.Environment.TryGetValue("GIT_SSH", out var ssh) &&
			!string.IsNullOrWhiteSpace(ssh);
		if (!hasCommand && !hasSsh)
		{
			startInfo.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
		}
	}
}

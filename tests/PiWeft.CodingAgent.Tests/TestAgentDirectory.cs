using System.Runtime.CompilerServices;
using PiWeft.CodingAgent.Session;

namespace PiWeft.CodingAgent.Tests;

/// 测试进程一律把 agent 目录指到临时目录。
/// 少了这一层，任何一次忘记给 <c>SessionManager.Create</c> 传会话目录的调用都会把会话写进用户真实的
/// <c>~/.pi/agent/sessions</c>，侧栏随后把每个临时 cwd 当成一个项目分组，还带着测试会话。
internal static class TestAgentDirectory
{
	[ModuleInitializer]
	internal static void Initialize()
	{
		var root = Path.Combine(Path.GetTempPath(), "piweft-test-agent-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(root);
		Environment.SetEnvironmentVariable(SessionPaths.EnvAgentDir, root);
	}
}

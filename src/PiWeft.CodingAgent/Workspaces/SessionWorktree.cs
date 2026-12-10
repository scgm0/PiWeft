namespace PiWeft.CodingAgent.Workspaces;

/// <summary>会话当前进入的隔离副本；路径、分支与基线都随会话文件保存。</summary>
public sealed record SessionWorktreeLocation(
	string Path,
	string Branch,
	string BaseCommit,
	string RepositoryRoot,
	bool Created);

/// <summary>宿主创建或进入隔离副本的结果；失败时 <see cref="Text"/> 是给模型看的原因。</summary>
public sealed record SessionWorktreeOutcome(
	bool Ok,
	string Text,
	SessionWorktreeLocation? Location = null,
	string Code = "")
{
	/// <summary>构造一条失败结果。</summary>
	public static SessionWorktreeOutcome Fail(string text, string code) => new(false, text, null, code);
}

/// <summary>
/// 宿主提供的会话级隔离副本能力。桌面端用 git worktree 实现；没有宿主时
/// <c>enter_worktree</c> / <c>exit_worktree</c> 不注册，CLI 与测试不会为这个功能付成本。
/// </summary>
public interface ISessionWorktreeHost
{
	/// <summary>
	/// 从 <paramref name="cwd"/> 创建或进入一个隔离副本。<paramref name="name"/> 为空时由宿主生成；
	/// 有同名分支且目录还在时进入已有的副本，否则新建。
	/// </summary>
	Task<SessionWorktreeOutcome> EnterAsync(
		string cwd,
		string? sessionFile,
		string? name,
		string? from,
		CancellationToken cancellationToken);
}
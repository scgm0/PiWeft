using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.CodingAgent.Workspaces;

namespace PiWeft.CodingAgent.Tools;

/// <summary>
/// 会话级隔离副本的两个工具：进入/创建副本与退出副本。只在宿主提供
/// <see cref="ISessionWorktreeHost"/> 时注册；子代理会话没有这个入口。
/// </summary>
public static class WorktreeTools
{
	/// <summary>进入或创建副本的工具名。</summary>
	public const string EnterName = "enter_worktree";

	/// <summary>退出副本的工具名。</summary>
	public const string ExitName = "exit_worktree";

	/// <summary>两个工具名，按注册顺序。</summary>
	public static IReadOnlyList<string> Names { get; } = [EnterName, ExitName];

	/// <summary>名字是否是副本工具。</summary>
	public static bool IsName(string name) => name is EnterName or ExitName;

	/// <summary>为会话建两个副本工具；会话持有宿主与当前目录。</summary>
	public static IReadOnlyList<BuiltinTool> Create(CodingAgentSession session) =>
	[
		CreateEnter(session),
		CreateExit(session),
	];

	private static BuiltinTool CreateEnter(CodingAgentSession session) => new(
		new AgentTool
		{
			Name = EnterName,
			Label = "Enter Worktree",
			// 建副本会写 git 元数据与磁盘目录，计划模式不提供。
			PlanAccess = ToolPlanAccess.Denied,
			// 切换目录会重建工具集：整批工具必须串行，后面的调用才会解析到新目录的工具。
			ExecutionMode = ToolExecutionMode.Sequential,
			Description =
				"Create or enter an isolated Git worktree for this session. Use it when another session or teammate " +
				"may write in the same checkout, or when the task must not touch the main working tree. " +
				"The worktree has its own branch; file, shell and search tools run there, and the original checkout " +
				"is untouched. If name matches an existing worktree on that branch, that worktree is entered; otherwise a new " +
				"branch and worktree are created. Uncommitted changes in the current checkout are not copied. Call exit_worktree to return.",
			Parameters = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject
				{
					["name"] = new JsonObject
					{
						["type"] = "string",
						["description"] = "Short name for the worktree and its branch. Omit to let the host generate one.",
					},
					["from"] = new JsonObject
					{
						["type"] = "string",
						["description"] = "Base ref for a new worktree; defaults to HEAD. Ignored when entering an existing worktree.",
					},
				},
			},
			Execute = async invocation =>
			{
				var outcome = await session.EnterWorktreeAsync(
					JsonArgs.String(invocation.Arguments["name"]),
					JsonArgs.String(invocation.Arguments["from"]),
					invocation.CancellationToken).ConfigureAwait(false);
				return outcome.Ok
					? AgentToolResult.Text(outcome.Text, Details(outcome))
					: AgentToolResult.Error(outcome.Text, Details(outcome));
			},
		},
		"Create or enter an isolated Git worktree for this session",
		["Use it when another session may write in the same checkout; exit_worktree returns to the previous directory."]);

	private static BuiltinTool CreateExit(CodingAgentSession session) => new(
		new AgentTool
		{
			Name = ExitName,
			Label = "Exit Worktree",
			PlanAccess = ToolPlanAccess.Allowed,
			ExecutionMode = ToolExecutionMode.Sequential,
			Description =
				"Leave the current worktree and return to the checkout this session entered from. " +
				"The worktree and its branch stay in place; merge or delete them separately.",
			Parameters = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject(),
			},
			Execute = async invocation =>
			{
				var outcome = await session.ExitWorktreeAsync(invocation.CancellationToken).ConfigureAwait(false);
				return outcome.Ok
					? AgentToolResult.Text(outcome.Text, Details(outcome))
					: AgentToolResult.Error(outcome.Text, Details(outcome));
			},
		},
		"Leave the current worktree",
		["Changes stay in the worktree and its branch; exit only changes this session's working directory."]);

	private static JsonObject Details(SessionWorktreeOutcome outcome)
	{
		var details = new JsonObject { ["code"] = outcome.Code };
		if (outcome.Location is { } location)
		{
			details["path"] = location.Path;
			details["branch"] = location.Branch;
			details["baseCommit"] = location.BaseCommit;
			details["created"] = location.Created;
		}

		return details;
	}
}
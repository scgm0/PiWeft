using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Providers.Anthropic;

/// <summary>
/// Claude 订阅（OAuth）下模仿 Claude Code 的工具名：请求里发 <c>Read</c>/<c>Bash</c> 这类首字母大写名，
/// 回复里的工具调用再按本次请求的工具表映射回来。默认开启，<c>compat.claudeCodeToolNames: false</c> 关闭。
/// </summary>
internal static class ClaudeCodeNames
{
	private static readonly string[] Names =
	[
		"Read", "Write", "Edit", "Bash", "Grep", "Glob", "AskUserQuestion", "EnterPlanMode", "ExitPlanMode",
		"KillShell", "NotebookEdit", "Skill", "Task", "TaskOutput", "TodoWrite", "WebFetch", "WebSearch",
	];

	private static readonly Dictionary<string, string> Lookup = Names.ToDictionary(
		static name => name, static name => name, StringComparer.OrdinalIgnoreCase);

	public static bool Enabled(Model model, StreamOptions options, bool isOAuth) =>
		isOAuth && (options.ClaudeCodeToolNames ?? ModelCompat.FlagOr(model, "claudeCodeToolNames", true));

	public static string ToClaudeCodeName(string name) =>
		Lookup.TryGetValue(name, out var mapped) ? mapped : name;

	public static string FromClaudeCodeName(string name, IReadOnlyList<Tool>? tools)
	{
		foreach (var tool in tools ?? [])
		{
			if (string.Equals(tool.Name, name, StringComparison.OrdinalIgnoreCase))
			{
				return tool.Name;
			}
		}

		return name;
	}
}

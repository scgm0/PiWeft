using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.CodingAgent.Session;
using PiWeft.CodingAgent.Subagents;

namespace PiWeft.CodingAgent;

/// 共享任务板的会话级开关：`/team on|off` 与输入区卡片上的开关都落到这里。
/// 全局设置 `subagents.team` 只给默认值，按会话的覆盖写进 `piweft-team-mode` 条目，重开按最后一条恢复。
public sealed partial class CodingAgentSession
{
	/// <summary>任务板开关的条目类型。</summary>
	public const string TeamEntryType = "piweft-team-mode";

	/// <summary>本会话是否拿到任务板。子会话没有委派宿主，恒为 false。</summary>
	public bool TeamModeEnabled => Subagents?.Team is not null;

	/// <summary>打开或关闭任务板，并落盘这次开关。</summary>
	/// <returns>给用户看的一句话。</returns>
	public string SetTeamMode(bool enabled)
	{
		if (Subagents is null)
		{
			return "这个会话没有子代理宿主，任务板无从共享。";
		}

		if (TeamModeEnabled == enabled)
		{
			return enabled ? "任务板已经开着。" : "任务板已经关着。";
		}

		// 运行中换工具面会让这一轮后半段看到另一套声明：与 /team 一样等收尾。
		if (IsStreaming || IsCompacting)
		{
			return "Wait for the current response to finish before switching the task board.";
		}

		ApplyTeamMode(enabled, persist: true);
		return enabled
			? "任务板已打开：父会话与之后开出的子代理都有 team_task_*；已经开着的子代理保持原来的工具集。"
			: "任务板已关闭：team_task_* 收起，已建的任务留在会话文件里，再打开还在。";
	}

	private void ApplyTeamMode(bool enabled, bool persist)
	{
		Subagents?.SetTeamEnabled(enabled);
		SyncTeamTools();
		// 工具集变了，工具声明与 agent_team 章节一起重建。
		ApplyTools();
		if (persist)
		{
			PersistTeamMode();
		}
	}

	/// 从分支恢复开关：最后一条 `piweft-team-mode` 说了算，没有就沿用全局设置。
	private void RestoreTeamMode()
	{
		if (Subagents is null)
		{
			return;
		}

		bool? persisted = null;
		foreach (var entry in Session.GetBranch())
		{
			// 手改过的会话文件不能把会话打开搞崩：类型不对就当没写。
			if (entry is CustomEntry { CustomType: TeamEntryType } custom &&
				custom.Data is JsonObject data &&
				data["enabled"] is JsonValue enabledValue &&
				enabledValue.TryGetValue(out bool enabled))
			{
				persisted = enabled;
			}
		}

		if (persisted is { } value && value != TeamModeEnabled)
		{
			ApplyTeamMode(value, persist: false);
		}
	}

	private void PersistTeamMode() =>
		Session.AppendCustom(TeamEntryType, new JsonObject { ["enabled"] = TeamModeEnabled });

	/// 任务工具跟板子共存：板子没了摘掉四个工具，否则模型会对着不存在的流程建任务。
	private void SyncTeamTools()
	{
		var tools = _fullTools
			.Where(static tool => !TeamTools.Names.Contains(tool.Tool.Name, StringComparer.Ordinal))
			.ToList();
		if (Subagents?.Team is { } team)
		{
			tools.AddRange(TeamTools.Create(team, "lead", () => Session.SessionId));
		}

		_fullTools = tools;
	}
}

using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Agent;
using PiWeft.CodingAgent.Tools;

namespace PiWeft.CodingAgent.Subagents;

/// <summary>树里的一个成员：名字、状态与一句描述。父会话的名字固定是 <c>lead</c>。</summary>
/// <param name="Name">名字；父会话是 <c>lead</c>。</param>
/// <param name="Status">running / idle / starting / failed / stopped 之一。</param>
/// <param name="Description">子代理的启动标签；父会话是 <c>root agent</c>。</param>
public sealed record SubagentPeer(string Name, string Status, string Description);

/// <summary>
/// 子代理所在的那棵树的只读句柄。父会话用 <c>send_to_subagent</c> 管自己的子代理；
/// 子代理用这个句柄给父会话或同伴发消息，不必绕回父会话转发。
/// </summary>
public interface ISubagentPeer
{
	/// <summary>本子代理在树里的名字。</summary>
	string Name { get; }

	/// <summary>整棵树的成员快照，父会话在最前。</summary>
	IReadOnlyList<SubagentPeer> Members();

	/// <summary>给父会话（<c>lead</c>）或同伴发一条消息；不等待回复。</summary>
	Task<SubagentOutcome> SendAsync(string target, string message, string? mode, CancellationToken cancellationToken);
}

/// <summary>
/// 子代理的两个工具：<c>send_to_agent</c> 按名字发消息，<c>list_agents</c> 看树里还有谁。
/// 名字与父会话的 <c>send_to_subagent</c> / <c>list_subagents</c> 区分开：这里没有启动权。
/// </summary>
public static class SubagentPeerTools
{
	/// <summary>给树里另一个成员发消息。</summary>
	public const string SendName = "send_to_agent";

	/// <summary>列出树里的成员。</summary>
	public const string ListName = "list_agents";

	/// <summary>两个工具名，按注册顺序。</summary>
	public static IReadOnlyList<string> Names { get; } = [SendName, ListName];

	/// <summary>两个工具，绑定到本子代理的树句柄。</summary>
	public static IReadOnlyList<BuiltinTool> Create(ISubagentPeer peer)
	{
		ArgumentNullException.ThrowIfNull(peer);
		return
		[
			new BuiltinTool(
				new AgentTool
				{
					Name = SendName,
					Label = "Send To Agent",
					PlanAccess = ToolPlanAccess.Allowed,
					Description =
						"Send a message to another agent in this tree: \"lead\" for the parent session, or a peer name " +
						"from list_agents. A running target receives it as steering before its next request; an idle " +
						"target starts a new turn. The call returns delivery status and does not wait for a reply.",
					Parameters = SendParameters(),
					Execute = invocation => ExecuteSendAsync(peer, invocation),
				},
				"Send a message to the parent session or a peer agent",
				[
					"Use it when a finding changes what another agent should do next; send straight away instead of waiting for your turn to end.",
					"The parent receives your final reply anyway: message it early only when it must act before you finish.",
					"Sending a message does not end your turn, and it does not transfer the work: finish what you were asked to do.",
				]),
			new BuiltinTool(
				new AgentTool
				{
					Name = ListName,
					Label = "List Agents",
					PlanAccess = ToolPlanAccess.Allowed,
					Description =
						"List the agents in this tree: \"lead\" (the parent session) plus every subagent, " +
						"with its name, state and startup description. Names from here address send_to_agent.",
					Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
					Execute = _ => Task.FromResult(ExecuteList(peer)),
				},
				"List the parent session and every agent in this tree",
				["Task changes do not wake anyone: send a message when another agent should act."]),
		];
	}

	private static JsonObject SendParameters() => new()
	{
		["type"] = "object",
		["properties"] = new JsonObject
		{
			["agent"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "Target name: \"lead\" for the parent session, or a peer name from list_agents.",
			},
			["message"] = new JsonObject
			{
				["type"] = "string",
				["description"] = "Self-contained message: what you found, what it changes, what the target should do.",
			},
			["mode"] = new JsonObject
			{
				["type"] = "string",
				["enum"] = new JsonArray("auto", "steer", "follow_up"),
				["description"] = "auto (default) steers a running target and queues a new turn for an idle one.",
			},
		},
		["required"] = new JsonArray("agent", "message"),
	};

	private static async Task<AgentToolResult> ExecuteSendAsync(ISubagentPeer peer, AgentToolInvocation invocation)
	{
		var target = JsonArgs.String(invocation.Arguments["agent"])?.Trim();
		var message = JsonArgs.String(invocation.Arguments["message"]);
		var mode = JsonArgs.String(invocation.Arguments["mode"])?.Trim().ToLowerInvariant();

		if (string.IsNullOrEmpty(target))
		{
			return AgentToolResult.Error("agent is required");
		}

		if (mode is { Length: > 0 } && mode is not ("auto" or "steer" or "follow_up"))
		{
			return AgentToolResult.Error("mode must be auto, steer or follow_up");
		}

		try
		{
			var outcome = await peer.SendAsync(target, message ?? string.Empty, mode, invocation.CancellationToken)
				.ConfigureAwait(false);
			return outcome.Ok
				? AgentToolResult.Text(outcome.Text, outcome.Details)
				: AgentToolResult.Error(outcome.Text, outcome.Details);
		}
		catch (OperationCanceledException)
		{
			// 取消照旧传上去：上层（工具批次）据此收尾，不当成一次发送失败。
			throw;
		}
	}

	private static AgentToolResult ExecuteList(ISubagentPeer peer)
	{
		var members = peer.Members();
		var text = new StringBuilder(64 + members.Count * 48);
		text.Append("agents: ").Append(members.Count - 1).Append(" besides you");
		var rows = new JsonArray();
		foreach (var member in members)
		{
			text.Append('\n').Append("- ").Append(member.Name).Append(" [").Append(member.Status).Append(']');
			if (member.Description.Length > 0)
			{
				text.Append(" · ").Append(member.Description);
			}

			rows.Add((JsonNode)new JsonObject
			{
				["name"] = member.Name,
				["status"] = member.Status,
				["description"] = member.Description.Length > 0 ? member.Description : null,
			});
		}

		return AgentToolResult.Text(text.ToString(), new JsonObject { ["agents"] = rows });
	}
}

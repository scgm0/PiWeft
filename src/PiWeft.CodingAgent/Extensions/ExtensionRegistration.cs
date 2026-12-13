using System.Collections.Frozen;
using PiWeft.Agent;

namespace PiWeft.CodingAgent.Extensions;

public sealed record ExtensionCommand(
	string Name,
	string Description,
	Action<string> Invoke,
	string? SourcePath = null);

/// 扩展注册的工具与提示词元数据。pi 的 <c>promptSnippet</c>/<c>promptGuidelines</c>
/// 决定工具是否出现在 Available tools 与 Guidelines 章节，不能只靠 label 兜底。
internal sealed record ExtensionToolRegistration(
	AgentTool Tool,
	string? PromptSnippet,
	IReadOnlyList<string> PromptGuidelines);

/// 扩展声明的、工具可能稍后才到的命名空间（pi 的 <c>pi.registerPendingNamespace</c>）。
public sealed record ExtensionPendingNamespace(
	string Name,
	IReadOnlyList<string> Aliases,
	string? Description,
	string? Instructions);

/// 一个已加载扩展注册出来的东西。宿主读它来拼工具集、命令表与钩子，
/// 单独抽出来是因为「注册表」要在扩展线程之外被读（代理构建工具声明时）。
internal sealed class ExtensionRegistration
{
	public static readonly FrozenSet<string> SupportedEvents = FrozenSet.ToFrozenSet(
		[
			"session_start",
			"session_info_changed",
			"session_shutdown",
			"tool_call",
			"tool_result",
			"before_agent_start",
			"before_provider_request",
			"after_provider_response",
			"provider_stream_event",
			"agent_start",
			"agent_end",
			"turn_start",
			"turn_end",
			"message_start",
			"message_end",
			"tool_execution_start",
			"tool_execution_end",
			"model_select",
			"thinking_level_select",
		],
		StringComparer.Ordinal);

	private readonly HashSet<string> _listeners = new(StringComparer.Ordinal);
	private readonly List<string> _unsupported = [];
	private readonly List<ExtensionToolRegistration> _tools = [];
	private readonly List<ExtensionCommand> _commands = [];
	private readonly List<ExtensionFlag> _flags = [];
	private readonly List<ExtensionPendingNamespace> _pendingNamespaces = [];

	public IReadOnlyList<AgentTool> Tools => [.. _tools.Select(static tool => tool.Tool)];

	public IReadOnlyList<ExtensionToolRegistration> ToolRegistrations => _tools;

	public IReadOnlyList<ExtensionCommand> Commands => _commands;

	public IReadOnlyList<ExtensionFlag> Flags => _flags;

	public IReadOnlyList<ExtensionPendingNamespace> PendingNamespaces => _pendingNamespaces;

	public IReadOnlyList<string> UnsupportedEvents => _unsupported;

	public void AddTool(ExtensionToolRegistration tool) => _tools.Add(tool);

	public void AddCommand(ExtensionCommand command) => _commands.Add(command);

	public void AddFlag(ExtensionFlag flag) => _flags.Add(flag);

	public void AddPendingNamespace(ExtensionPendingNamespace pending) => _pendingNamespaces.Add(pending);

	public bool NoteListener(string @event)
	{
		var supported = SupportedEvents.Contains(@event);
		if (!supported)
		{
			// 记下来供界面汇总：悄悄收下却永不触发，比注册时就报错难查。
			_unsupported.Add(@event);
			return false;
		}

		_listeners.Add(@event);
		return true;
	}

	public bool Supported(string @event) => SupportedEvents.Contains(@event);

	/// 有没有人监听这个事件。实际派发由 <see cref="ExtensionHost"/> 走 JS 侧注册表完成，
	/// 这里只回答「要不要为它构造 payload」。
	public bool HasHandlers(string @event) => _listeners.Contains(@event);
}

/// <summary>扩展通过 <c>pi.appendUsage()</c> 记录的用量；<c>kind</c> 标明来源，<c>note</c> 补充说明。</summary>
public sealed record ExtensionUsageRecord(
	string Kind,
	string Provider,
	string Model,
	PiWeft.Ai.Usage Usage,
	string? Note);

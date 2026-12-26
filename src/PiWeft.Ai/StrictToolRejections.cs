using System.Text.Json.Nodes;

namespace PiWeft.Ai;

/// 严格工具被拒的原因与会话记录：Anthropic 与 Bedrock 跑同一套 Claude 检查，共享一份降级表。
internal static class StrictToolRejections
{
	private const int MaxSessions = 10_000;

	private static readonly object Gate = new();
	private static readonly Dictionary<string, LinkedListNode<string>> Sessions = new(StringComparer.Ordinal);
	private static readonly LinkedList<string> Order = new();

	public static string? Reason(string? message)
	{
		if (message is not { Length: > 0 } text)
		{
			return null;
		}

		if (ConstrainedSampling.IsStrictToolLimitError(text))
		{
			return text.Contains("is not supported, because it is not a JSON Schema keyword", StringComparison.Ordinal)
				? "strict_tool_schema_unsupported"
				: "strict_tool_limits_exceeded";
		}

		return null;
	}

	public static bool HaveRejected(string? sessionId)
	{
		if (sessionId is not { Length: > 0 } id)
		{
			return false;
		}

		lock (Gate)
		{
			return Sessions.ContainsKey(id);
		}
	}

	public static void Mark(string? sessionId)
	{
		if (sessionId is not { Length: > 0 } id)
		{
			return;
		}

		lock (Gate)
		{
			if (Sessions.ContainsKey(id))
			{
				return;
			}

			var node = Order.AddLast(id);
			Sessions[id] = node;
			while (Sessions.Count > MaxSessions && Order.First is { } oldest)
			{
				Order.RemoveFirst();
				Sessions.Remove(oldest.Value);
			}
		}
	}

	public static void Reset(string sessionId)
	{
		lock (Gate)
		{
			if (Sessions.Remove(sessionId, out var node))
			{
				Order.Remove(node);
			}
		}
	}

	public static AssistantDiagnostic Diagnostic(string type, string reason, string? errorMessage = null) => new()
	{
		Type = type,
		Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
		Error = errorMessage is { Length: > 0 }
			? new JsonObject { ["message"] = errorMessage }
			: null,
		Details = new JsonObject { ["reason"] = reason },
	};
}

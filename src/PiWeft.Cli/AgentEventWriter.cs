using System.Buffers;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Json;
using PiWeft.Agent;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Compaction;

namespace PiWeft.Cli;

/// 写出代理事件的 JSON/RPC 线格式，与 pi 的 <c>docs/json.md</c> 一致：更新只发增量，
/// 因此省略累积消息与 <c>assistantMessageEvent.partial</c> 快照，流体积保持线性。
public static class AgentEventWriter
{
	private static readonly JsonWriterOptions WriterOptions = new()
	{
		Indented = false,
		SkipValidation = true,
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	// 每条流式事件都要序列化一次：缓冲与 writer 按线程复用，省掉每事件一次
	// MemoryStream + Utf8JsonWriter 的构造（长回复几千个事件）。
	[ThreadStatic] private static ArrayBufferWriter<byte>? _buffer;
	[ThreadStatic] private static Utf8JsonWriter? _writer;
	// 大事件（整段 agent_end）过后线程会长期持有那块数组；超过这个容量就换回小缓冲。
	private const int MaxRetainedBufferBytes = 64 * 1024;

	public static string Write(AgentEvent @event)
	{
		var buffer = _buffer ??= new ArrayBufferWriter<byte>(512);
		buffer.Clear();
		var writer = _writer ??= new Utf8JsonWriter(buffer, WriterOptions);
		writer.Reset(buffer);
		Write(writer, @event);
		writer.Flush();
		var json = System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
		if (buffer.Capacity > MaxRetainedBufferBytes)
		{
			var replacement = new ArrayBufferWriter<byte>(512);
			_buffer = replacement;
			writer.Reset(replacement);
		}

		return json;
	}

	public static void Write(Utf8JsonWriter writer, AgentEvent @event)
	{
		writer.WriteStartObject();
		switch (@event)
		{
			case AutoRetryStartEvent retry:
				writer.WriteString("type", "auto_retry_start");
				writer.WriteNumber("attempt", retry.Attempt);
				writer.WriteNumber("maxAttempts", retry.MaxAttempts);
				writer.WriteNumber("delayMs", retry.DelayMs);
				writer.WriteString("errorMessage", retry.ErrorMessage);
				break;

			case AutoRetryEndEvent retry:
				writer.WriteString("type", "auto_retry_end");
				writer.WriteBoolean("success", retry.Success);
				writer.WriteNumber("attempt", retry.Attempt);
				if (retry.FinalError is not null)
				{
					writer.WriteString("finalError", retry.FinalError);
				}

				break;

			case AgentStartEvent:
				writer.WriteString("type", "agent_start");
				break;

			case AgentEndEvent end:
				writer.WriteString("type", "agent_end");
				writer.WritePropertyName("messages");
				WriteMessages(writer, end.Messages);
				writer.WriteBoolean("willRetry", end.WillRetry);
				break;

			case TurnStartEvent:
				writer.WriteString("type", "turn_start");
				break;

			case TurnEndEvent turnEnd:
				writer.WriteString("type", "turn_end");
				writer.WritePropertyName("message");
				MessageJsonConverter.WriteMessage(writer, turnEnd.Message);
				writer.WritePropertyName("toolResults");
				WriteMessages(writer, turnEnd.ToolResults);
				break;

			case MessageStartEvent start:
				writer.WriteString("type", "message_start");
				writer.WritePropertyName("message");
				MessageJsonConverter.WriteMessage(writer, start.Message);
				break;

			case MessageUpdateEvent update:
				writer.WriteString("type", "message_update");
				writer.WritePropertyName("usage");
				PiJsonValue.WriteUsage(writer, update.AssistantMessageEvent.Partial.Usage);
				writer.WritePropertyName("assistantMessageEvent");
				WriteAssistantMessageEvent(writer, update.AssistantMessageEvent);
				break;

			case MessageEndEvent end:
				writer.WriteString("type", "message_end");
				writer.WritePropertyName("message");
				MessageJsonConverter.WriteMessage(writer, end.Message);
				break;

			case ToolExecutionStartEvent toolStart:
				writer.WriteString("type", "tool_execution_start");
				writer.WriteString("toolCallId", toolStart.ToolCallId);
				writer.WriteString("toolName", toolStart.ToolName);
				writer.WritePropertyName("args");
				toolStart.Arguments.WriteTo(writer);
				break;

			case ToolExecutionUpdateEvent toolUpdate:
				writer.WriteString("type", "tool_execution_update");
				writer.WriteString("toolCallId", toolUpdate.ToolCallId);
				writer.WriteString("toolName", toolUpdate.ToolName);
				writer.WritePropertyName("args");
				toolUpdate.Arguments.WriteTo(writer);
				writer.WritePropertyName("partialResult");
				WriteToolResult(writer, toolUpdate.PartialResult);
				break;

			case ToolExecutionEndEvent toolEnd:
				writer.WriteString("type", "tool_execution_end");
				writer.WriteString("toolCallId", toolEnd.ToolCallId);
				writer.WriteString("toolName", toolEnd.ToolName);
				writer.WritePropertyName("result");
				WriteToolResult(writer, toolEnd.Result);
				writer.WriteBoolean("isError", toolEnd.IsError);
				if (toolEnd.DurationMs is { } duration)
				{
					writer.WriteNumber("durationMs", duration);
				}

				break;

			case QueueUpdateEvent queue:
				writer.WriteString("type", "queue_update");
				writer.WritePropertyName("steering");
				WriteMessages(writer, queue.Steering);
				writer.WritePropertyName("followUp");
				WriteMessages(writer, queue.FollowUp);
				break;

			case ExtensionErrorEvent extensionError:
				writer.WriteString("type", "extension_error");
				writer.WriteString("extensionPath", extensionError.ExtensionPath);
				if (extensionError.Event is { Length: > 0 } handlerEvent)
				{
					writer.WriteString("event", handlerEvent);
				}

				writer.WriteString("error", extensionError.Error);
				break;

			case SessionInfoChangedEvent info:
				writer.WriteString("type", "session_info_changed");
				if (info.Name is { Length: > 0 } name)
				{
					writer.WriteString("name", name);
				}

				break;

			case ThinkingLevelChangedEvent thinking:
				writer.WriteString("type", "thinking_level_changed");
				writer.WriteString("level", thinking.Level);
				break;

			case EntryAppendedEvent appended:
				writer.WriteString("type", "entry_appended");
				writer.WritePropertyName("entry");
				appended.Entry.WriteTo(writer);
				break;

			case SummarizationRetryScheduledEvent retry:
				writer.WriteString("type", "summarization_retry_scheduled");
				writer.WriteNumber("attempt", retry.Attempt);
				writer.WriteNumber("maxAttempts", retry.MaxAttempts);
				writer.WriteNumber("delayMs", retry.DelayMs);
				writer.WriteString("errorMessage", retry.ErrorMessage);
				break;

			case SummarizationRetryAttemptStartEvent retryStart:
				writer.WriteString("type", "summarization_retry_attempt_start");
				writer.WriteString("source", retryStart.Source);
				if (retryStart.Reason is { Length: > 0 } retryReason)
				{
					writer.WriteString("reason", retryReason);
				}

				break;

			case SummarizationRetryFinishedEvent:
				writer.WriteString("type", "summarization_retry_finished");
				break;

			case CompactionStartEvent compactionStart:
				writer.WriteString("type", "compaction_start");
				writer.WriteString("reason", compactionStart.Reason);
				break;

			case CompactionEndEvent compactionEnd:
				writer.WriteString("type", "compaction_end");
				writer.WriteString("reason", compactionEnd.Reason);
				if (compactionEnd.Result is { } result)
				{
					writer.WritePropertyName("result");
					WriteCompactionResult(writer, result, compactionEnd.EstimatedTokensAfter);
				}

				writer.WriteBoolean("aborted", compactionEnd.Aborted);
				writer.WriteBoolean("willRetry", compactionEnd.WillRetry);
				if (compactionEnd.ErrorMessage is { Length: > 0 } compactionError)
				{
					writer.WriteString("errorMessage", compactionError);
				}

				break;
		}

		writer.WriteEndObject();
	}

	public static void WriteAssistantMessageEvent(Utf8JsonWriter writer, AssistantMessageEvent @event)
	{
		writer.WriteStartObject();
		switch (@event)
		{
			case StartEvent:
				writer.WriteString("type", "start");
				break;

			case TextStartEvent start:
				writer.WriteString("type", "text_start");
				writer.WriteNumber("contentIndex", start.ContentIndex);
				break;

			case TextDeltaEvent delta:
				writer.WriteString("type", "text_delta");
				writer.WriteNumber("contentIndex", delta.ContentIndex);
				writer.WriteString("delta", delta.Delta);
				break;

			case TextEndEvent end:
				writer.WriteString("type", "text_end");
				writer.WriteNumber("contentIndex", end.ContentIndex);
				writer.WriteString("content", end.Content);
				break;

			case ThinkingStartEvent start:
				writer.WriteString("type", "thinking_start");
				writer.WriteNumber("contentIndex", start.ContentIndex);
				break;

			case ThinkingDeltaEvent delta:
				writer.WriteString("type", "thinking_delta");
				writer.WriteNumber("contentIndex", delta.ContentIndex);
				writer.WriteString("delta", delta.Delta);
				break;

			case ThinkingEndEvent end:
				writer.WriteString("type", "thinking_end");
				writer.WriteNumber("contentIndex", end.ContentIndex);
				writer.WriteString("content", end.Content);
				break;

			case ToolCallStartEvent start:
				writer.WriteString("type", "toolcall_start");
				writer.WriteNumber("contentIndex", start.ContentIndex);
				if (start.ContentIndex >= 0 && start.ContentIndex < start.Partial.Content.Count &&
					start.Partial.Content[start.ContentIndex] is ToolCall call)
				{
					if (call.Id.Length > 0) writer.WriteString("id", call.Id);
					if (call.Name.Length > 0) writer.WriteString("toolName", call.Name);
				}

				break;

			case ToolCallDeltaEvent delta:
				writer.WriteString("type", "toolcall_delta");
				writer.WriteNumber("contentIndex", delta.ContentIndex);
				writer.WriteString("delta", delta.Delta);
				break;

			case ToolCallEndEvent end:
				writer.WriteString("type", "toolcall_end");
				writer.WriteNumber("contentIndex", end.ContentIndex);
				writer.WritePropertyName("toolCall");
				PiJsonValue.WriteBlock(writer, end.ToolCall);
				break;

			case DoneEvent done:
				writer.WriteString("type", "done");
				writer.WriteString("reason", done.Reason.ToWire());
				break;

			case ErrorEvent error:
				writer.WriteString("type", "error");
				writer.WriteString("reason", error.Reason.ToWire());
				break;
		}

		writer.WriteEndObject();
	}

	/// 会话级运行的终态记录，对应 pi 的 <c>agent_settled</c>：此后不会再自动重试、压缩恢复或
	/// 投递排队消息。<c>aborted</c> 为 true 表示这次运行是被中止结束的。
	public static string AgentSettled(bool aborted)
	{
		using var buffer = new MemoryStream(64);
		using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
		{
			writer.WriteStartObject();
			writer.WriteString("type", "agent_settled");
			writer.WriteBoolean("aborted", aborted);
			writer.WriteEndObject();
		}

		return System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
	}

	private static void WriteToolResult(Utf8JsonWriter writer, AgentToolResult result)
	{
		writer.WriteStartObject();
		writer.WritePropertyName("content");
		PiJsonValue.WriteBlocks(writer, result.Content);
		if (result.Details is not null)
		{
			writer.WritePropertyName("details");
			result.Details.WriteTo(writer);
		}

		writer.WriteEndObject();
	}

	private static void WriteCompactionResult(Utf8JsonWriter writer, CompactionResult result, long? estimatedTokensAfter)
	{
		writer.WriteStartObject();
		writer.WriteString("summary", result.Summary);
		writer.WriteString("firstKeptEntryId", result.FirstKeptEntryId);
		writer.WriteNumber("tokensBefore", result.TokensBefore);
		if (estimatedTokensAfter is { } after)
		{
			writer.WriteNumber("estimatedTokensAfter", after);
		}

		writer.WritePropertyName("usage");
		UsageRecord(result.Usage).WriteTo(writer);
		writer.WritePropertyName("details");
		(result.Details ?? new JsonObject()).WriteTo(writer);
		writer.WriteEndObject();
	}

	private static void WriteMessages(Utf8JsonWriter writer, IReadOnlyList<Message> messages)
	{
		writer.WriteStartArray();
		foreach (var message in messages)
		{
			MessageJsonConverter.WriteMessage(writer, message);
		}

		writer.WriteEndArray();
	}

	internal static JsonObject UsageRecord(Usage usage) => new()
	{
		["input"] = usage.Input,
		["output"] = usage.Output,
		["cacheRead"] = usage.CacheRead,
		["cacheWrite"] = usage.CacheWrite,
		["totalTokens"] = usage.TotalTokens,
		["cost"] = new JsonObject
		{
			["input"] = usage.Cost.Input,
			["output"] = usage.Cost.Output,
			["cacheRead"] = usage.Cost.CacheRead,
			["cacheWrite"] = usage.Cost.CacheWrite,
			["total"] = usage.Cost.Total,
		},
	};
}

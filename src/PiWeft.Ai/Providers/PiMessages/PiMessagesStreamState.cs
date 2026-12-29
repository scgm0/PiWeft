using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Providers.PiMessages;

/// 根据 pi-messages 事件流重建助手消息。该协议发送的是事件而非部分快照，
/// 因此这里的状态机自行维护内容列表，并在每个事件后重新生成快照。
internal sealed class PiMessagesStreamState
{
	private readonly Model _model;
	private readonly AssistantMessageEventStream _stream;
	private readonly List<ContentBlock> _content = [];
	// 每个块的流式缓冲：逐个 delta 拼字符串是 O(n²)，块数只有几个，字典开销可忽略。
	private readonly Dictionary<int, StringBuilder> _textBuffers = [];
	private readonly Dictionary<int, StringBuilder> _thinkingBuffers = [];

	private AssistantMessage _partial;
	private Usage _usage = new();
	private string? _responseId;
	private string? _providerThinkingLevel;
	private string? _rawStopReason;
	private string? _errorMessage;
	private bool _started;
	private bool _finished;

	public PiMessagesStreamState(Model model, AssistantMessageEventStream stream, long startedAt)
	{
		_model = model;
		_stream = stream;
		_partial = new AssistantMessage
		{
			Api = PiMessagesProvider.ApiId,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = startedAt,
			StopReason = StopReason.Pending,
		};
	}

	public void Handle(JsonElement root)
	{
		if (_finished)
		{
			return;
		}

		switch (GetString(root, "type"))
		{
			case "start":
				EnsureStarted();
				break;

			case "text_start":
			{
				var index = EnsureBlock(root, static () => new TextContent { Text = string.Empty });
				var buffer = new StringBuilder();
				_textBuffers[index] = buffer;
				_content[index] = TextContent.FromStreaming(buffer);
				Push(new TextStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;
			}

			case "text_delta":
			{
				var index = EnsureBlock(root, static () => new TextContent { Text = string.Empty });
				var delta = GetString(root, "delta") ?? string.Empty;
				if (_content[index] is TextContent text)
				{
					if (!_textBuffers.TryGetValue(index, out var buffer))
					{
						// 没见过 text_start（或 start 与 delta 之间被截断）：懒建缓冲，别退回字符串拼接。
						buffer = new StringBuilder(text.Text);
						_textBuffers[index] = buffer;
					}

					buffer.Append(delta);
					_content[index] = TextContent.FromStreaming(buffer);

					Push(new TextDeltaEvent { ContentIndex = index, Delta = delta, Partial = Snapshot() });
				}

				break;
			}

			case "text_end":
			{
				var index = EnsureBlock(root, static () => new TextContent { Text = string.Empty });
				_textBuffers.Remove(index);
				var content = GetString(root, "content") ?? string.Empty;
				_content[index] = new TextContent
				{
					Text = content,
					TextSignature = GetString(root, "contentSignature") ?? (_content[index] as TextContent)?.TextSignature,
				};
				Push(new TextEndEvent { ContentIndex = index, Content = content, Partial = Snapshot() });
				break;
			}

			case "thinking_start":
			{
				var index = EnsureBlock(root, static () => new ThinkingContent { Thinking = string.Empty });
				var buffer = new StringBuilder();
				_thinkingBuffers[index] = buffer;
				_content[index] = ThinkingContent.FromStreaming(buffer);
				Push(new ThinkingStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;
			}

			case "thinking_delta":
			{
				var index = EnsureBlock(root, static () => new ThinkingContent { Thinking = string.Empty });
				var delta = GetString(root, "delta") ?? string.Empty;
				if (_content[index] is ThinkingContent thinking)
				{
					if (!_thinkingBuffers.TryGetValue(index, out var buffer))
					{
						buffer = new StringBuilder(thinking.Thinking);
						_thinkingBuffers[index] = buffer;
					}

					buffer.Append(delta);
					_content[index] = ThinkingContent.FromStreaming(buffer, thinking.ThinkingSignature);

					Push(new ThinkingDeltaEvent { ContentIndex = index, Delta = delta, Partial = Snapshot() });
				}

				break;
			}

			case "thinking_end":
			{
				var index = EnsureBlock(root, static () => new ThinkingContent { Thinking = string.Empty });
				_thinkingBuffers.Remove(index);
				var previous = _content[index] as ThinkingContent;
				var content = GetString(root, "content") ?? previous?.Thinking ?? string.Empty;
				_content[index] = new ThinkingContent
				{
					Thinking = content,
					ThinkingSignature = GetString(root, "contentSignature") ?? previous?.ThinkingSignature,
					Redacted = GetBool(root, "redacted") ?? previous?.Redacted,
				};
				Push(new ThinkingEndEvent { ContentIndex = index, Content = content, Partial = Snapshot() });
				break;
			}

			case "toolcall_start":
			{
				var index = EnsureBlock(root, static () => new ToolCall { Id = string.Empty, Name = string.Empty });
				if (_content[index] is ToolCall call)
				{
					_content[index] = call with
					{
						Id = GetString(root, "id") ?? string.Empty,
						Name = GetString(root, "toolName") ?? string.Empty,
					};
				}

				Push(new ToolCallStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;
			}

			case "toolcall_delta":
			{
				var index = EnsureBlock(root, static () => new ToolCall { Id = string.Empty, Name = string.Empty });
				Push(new ToolCallDeltaEvent
				{
					ContentIndex = index,
					Delta = GetString(root, "delta") ?? string.Empty,
					Partial = Snapshot(),
				});
				break;
			}

			case "toolcall_end":
			{
				var index = EnsureBlock(root, static () => new ToolCall { Id = string.Empty, Name = string.Empty });
				var call = ReadToolCall(root)
					?? (_content[index] as ToolCall)
					?? new ToolCall { Id = string.Empty, Name = string.Empty };
				_content[index] = call;
				Push(new ToolCallEndEvent { ContentIndex = index, ToolCall = call, Partial = Snapshot() });
				break;
			}

			case "done":
				ReadUsage(root);
				_rawStopReason = GetString(root, "reason");
				_responseId ??= GetString(root, "responseId");
				_providerThinkingLevel ??= GetString(root, "providerThinkingLevel");
				Finish();
				break;

			case "error":
				ReadUsage(root);
				_responseId ??= GetString(root, "responseId");
				_providerThinkingLevel ??= GetString(root, "providerThinkingLevel");
				_rawStopReason = GetString(root, "reason") ?? "error";
				_errorMessage = GetString(root, "errorMessage") ?? "pi-messages backend error";
				Finish();
				break;
		}
	}

	/// 收束最终消息。没有终止事件就结束的流会按错误处理，因为无法确认响应完整。
	public void Finish()
	{
		if (_finished)
		{
			return;
		}

		EnsureStarted();
		_finished = true;

		var reason = _rawStopReason switch
		{
			null => StopReason.Error,
			_ => ParseStopReason(_rawStopReason),
		};

		if (_rawStopReason is null)
		{
			_errorMessage ??= "pi-messages backend ended without a terminal event";
		}

		_partial = _partial with
		{
			Content = ContentBlocks.Materialize(_content),
			Usage = _usage,
			StopReason = reason,
			RawStopReason = _rawStopReason,
			ResponseId = _responseId,
			ProviderThinkingLevel = _providerThinkingLevel,
			ErrorMessage = _errorMessage,
		};

		if (reason is StopReason.Error or StopReason.Aborted)
		{
			_stream.Push(new ErrorEvent { Reason = reason, Partial = _partial });
			return;
		}

		_stream.Push(new DoneEvent { Reason = reason, Partial = _partial });
	}

	private static StopReason ParseStopReason(string reason) => reason switch
	{
		"stop" => StopReason.Stop,
		"length" => StopReason.Length,
		"toolUse" => StopReason.ToolUse,
		"aborted" => StopReason.Aborted,
		"deferred" => StopReason.Deferred,
		_ => StopReason.Error,
	};

	private int EnsureBlock(JsonElement root, Func<ContentBlock> factory)
	{
		EnsureStarted();

		var index = GetInt(root, "contentIndex") ?? _content.Count;

		// 后端会给出它想要的索引，因此把它可能留下的空档补齐。
		while (_content.Count <= index)
		{
			_content.Add(factory());
		}

		return index;
	}

	private void ReadUsage(JsonElement root)
	{
		if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("usage", out var usage) ||
			usage.ValueKind != JsonValueKind.Object)
		{
			return;
		}

		_usage = CostCalculator.Calculate(_model, new Usage
		{
			Input = GetLong(usage, "input") ?? 0,
			Output = GetLong(usage, "output") ?? 0,
			CacheRead = GetLong(usage, "cacheRead") ?? 0,
			CacheWrite = GetLong(usage, "cacheWrite") ?? 0,
			CacheWrite1h = GetLong(usage, "cacheWrite1h"),
			Reasoning = GetLong(usage, "reasoning"),
			TotalTokens = GetLong(usage, "totalTokens") ?? 0,
		});
	}

	private static ToolCall? ReadToolCall(JsonElement root)
	{
		if (!root.TryGetProperty("toolCall", out var node) || node.ValueKind != JsonValueKind.Object)
		{
			return null;
		}

		var (arguments, argumentsError) = (new JsonObject(), (string?)null);
		if (node.TryGetProperty("arguments", out var rawArguments))
		{
			if (rawArguments.ValueKind == JsonValueKind.Object)
			{
				arguments = JsonNode.Parse(rawArguments.GetRawText()) as JsonObject ?? new JsonObject();
			}
			else if (rawArguments.ValueKind == JsonValueKind.String)
			{
				(arguments, argumentsError) = JsonRepair.ParseObject(rawArguments.GetString());
			}
		}

		return new ToolCall
		{
			Id = node.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? string.Empty : string.Empty,
			Name = node.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty,
			Arguments = arguments ?? new JsonObject(),
			ArgumentsError = argumentsError,
			ThoughtSignature = node.TryGetProperty("thoughtSignature", out var signature) && signature.ValueKind == JsonValueKind.String
				? signature.GetString()
				: null,
		};
	}

	private void EnsureStarted()
	{
		if (_started)
		{
			return;
		}

		_started = true;
		Push(new StartEvent { Partial = _partial });
	}

	private AssistantMessage Snapshot() => _partial = _partial with
	{
		Content = [.. _content],
		ResponseId = _responseId,
	};

	private void Push(AssistantMessageEvent @event) => _stream.Push(@event);

	private static string? GetString(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private static int? GetInt(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.Number
			? value.GetInt32()
			: null;

	private static long? GetLong(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.Number
			? value.GetInt64()
			: null;

	private static bool? GetBool(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind is JsonValueKind.True or JsonValueKind.False
			? value.GetBoolean()
			: null;
}

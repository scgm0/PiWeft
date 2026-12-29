using System.Text;
using System.Text.Json;
using PiWeft.Ai.Utils;
using System.Text.Json.Nodes;

namespace PiWeft.Ai.Providers.Mistral;

/// 把 Mistral 的对话补充分片折叠进一个 <see cref="AssistantMessageEventStream"/>。Mistral 可能把
/// <c>delta.content</c> 发成字符串或分片列表（文本与思考），两种形状都要处理。
internal sealed class MistralStreamState
{
	private readonly Model _model;
	private readonly AssistantMessageEventStream _stream;
	private readonly List<ContentBlock> _content = [];
	private readonly Dictionary<int, (int ContentIndex, StringBuilder Arguments)> _toolCalls = [];

	private AssistantMessage _partial;
	private Usage _usage = new();
	private StopReason _stopReason = StopReason.Pending;
	private string? _rawStopReason;
	private string? _errorMessage;
	private string? _responseId;
	private string? _responseModel;
	private int _textIndex = -1;
	private int _thinkingIndex = -1;
	// 逐 delta 拼接字符串是 O(n²)：流式期间共享 StringBuilder，块收尾再物化。
	private StringBuilder? _textBuffer;
	private StringBuilder? _thinkingBuffer;
	private bool _started;
	private bool _finished;

	public MistralStreamState(Model model, AssistantMessageEventStream stream, long startedAt)
	{
		_model = model;
		_stream = stream;
		_partial = new AssistantMessage
		{
			Api = MistralConversationsProvider.ApiId,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = startedAt,
			StopReason = StopReason.Pending,
		};
	}

	public void Handle(JsonElement root)
	{
		if (_finished || root.ValueKind != JsonValueKind.Object)
		{
			return;
		}

		if (GetString(root, "id") is { Length: > 0 } id)
		{
			_responseId ??= id;
		}

		if (GetString(root, "model") is { Length: > 0 } modelName &&
			!string.Equals(modelName, _model.Id, StringComparison.Ordinal))
		{
			_responseModel ??= modelName;
		}

		if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
		{
			ReadUsage(usage);
		}

		if (!root.TryGetProperty("choices", out var choices) ||
			choices.ValueKind != JsonValueKind.Array ||
			choices.GetArrayLength() == 0)
		{
			return;
		}

		var choice = choices[0];

		if (GetString(choice, "finish_reason") is { Length: > 0 } finishReason)
		{
			_rawStopReason = finishReason;
			(_stopReason, _errorMessage) = MapStopReason(finishReason);
		}

		if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
		{
			return;
		}

		HandleContent(delta);
		HandleToolCalls(delta);
	}

	/// <summary>流在未收到终止事件/终止原因时结束：按可重试错误收尾，不把截断回答当成功。</summary>
	public void FinishAtEof()
	{
		if (_finished) return;
		if (_stopReason == StopReason.Pending)
		{
			_errorMessage ??= "Stream ended before a terminal response event";
			_stopReason = StopReason.Error;
		}
		Finish();
	}

	public void Finish()
	{
		if (_finished)
		{
			return;
		}

		EnsureStarted();

		if (_textIndex >= 0 && _textIndex < _content.Count)
		{
			Push(new TextEndEvent
			{
				ContentIndex = _textIndex,
				Content = _textBuffer?.ToString() ?? string.Empty,
				Partial = Snapshot(),
			});
		}

		if (_thinkingIndex >= 0 && _thinkingIndex < _content.Count)
		{
			Push(new ThinkingEndEvent
			{
				ContentIndex = _thinkingIndex,
				Content = _thinkingBuffer?.ToString() ?? string.Empty,
				Partial = Snapshot(),
			});
		}

		// 按 streamIndex 排序工具调用但不走 LINQ OrderBy：数组 + Span.Sort 避免枚举器与闭包分配。
		var toolEntries = _toolCalls.ToArray();
		Array.Sort(toolEntries, static (left, right) => left.Key.CompareTo(right.Key));
		foreach (var (streamIndex, entry) in toolEntries)
		{
			if (_content[entry.ContentIndex] is not ToolCall call)
			{
				continue;
			}

			var (arguments, argumentsError) = JsonRepair.ParseObject(entry.Arguments.ToString());
			call = call with { Arguments = arguments ?? new(), ArgumentsError = argumentsError };
			_content[entry.ContentIndex] = call;
			Push(new ToolCallEndEvent { ContentIndex = entry.ContentIndex, ToolCall = call, Partial = Snapshot() });
		}

		var reason = _stopReason;
		if (reason == StopReason.Pending)
		{
			reason = _content.Any(static block => block is ToolCall) ? StopReason.ToolUse : StopReason.Stop;
		}

		if (_errorMessage is not null)
		{
			_partial = _partial with { ErrorMessage = _errorMessage };
		}

		_finished = true;
		_partial = _partial with
		{
			Content = ContentBlocks.Materialize(_content),
			Usage = _usage,
			StopReason = reason,
			RawStopReason = _rawStopReason,
			ResponseId = _responseId,
			ResponseModel = _responseModel,
		};

		if (reason is StopReason.Error or StopReason.Aborted)
		{
			_stream.Push(new ErrorEvent { Reason = reason, Partial = _partial });
			return;
		}

		_stream.Push(new DoneEvent { Reason = reason, Partial = _partial });
	}

	private void HandleContent(JsonElement delta)
	{
		if (!delta.TryGetProperty("content", out var content) || content.ValueKind == JsonValueKind.Null)
		{
			return;
		}

		if (content.ValueKind == JsonValueKind.String)
		{
			AppendText(content.GetString());
			return;
		}

		if (content.ValueKind != JsonValueKind.Array)
		{
			return;
		}

		foreach (var item in content.EnumerateArray())
		{
			switch (item.ValueKind)
			{
				case JsonValueKind.String:
					AppendText(item.GetString());
					break;

				case JsonValueKind.Object when GetString(item, "type") == "text":
					AppendText(GetString(item, "text"));
					break;

				case JsonValueKind.Object when GetString(item, "type") == "thinking":
					AppendThinking(item);
					break;
			}
		}
	}

	private void AppendText(string? delta)
	{
		if (string.IsNullOrEmpty(delta))
		{
			return;
		}

		EnsureStarted();

		if (_textIndex < 0)
		{
			_textIndex = _content.Count;
			_textBuffer = new StringBuilder();
			_content.Add(TextContent.FromStreaming(_textBuffer));
			Push(new TextStartEvent { ContentIndex = _textIndex, Partial = Snapshot() });
		}

		_textBuffer!.Append(delta);
		_content[_textIndex] = TextContent.FromStreaming(_textBuffer);
		Push(new TextDeltaEvent { ContentIndex = _textIndex, Delta = delta, Partial = Snapshot() });
	}

	private void AppendThinking(JsonElement item)
	{
		var text = string.Empty;
		if (item.TryGetProperty("thinking", out var thinking))
		{
			text = thinking.ValueKind switch
			{
				JsonValueKind.Array => string.Concat(thinking.EnumerateArray()
					.Select(part => part.ValueKind == JsonValueKind.Object ? GetString(part, "text") : part.GetString())),
				JsonValueKind.String => thinking.GetString(),
				_ => string.Empty,
			};
		}

		if (string.IsNullOrEmpty(text))
		{
			return;
		}

		EnsureStarted();

		if (_thinkingIndex < 0)
		{
			_thinkingIndex = _content.Count;
			_thinkingBuffer = new StringBuilder();
			_content.Add(ThinkingContent.FromStreaming(_thinkingBuffer));
			Push(new ThinkingStartEvent { ContentIndex = _thinkingIndex, Partial = Snapshot() });
		}

		_thinkingBuffer!.Append(text);
		_content[_thinkingIndex] = ThinkingContent.FromStreaming(_thinkingBuffer);
		Push(new ThinkingDeltaEvent { ContentIndex = _thinkingIndex, Delta = text, Partial = Snapshot() });
	}

	private void HandleToolCalls(JsonElement delta)
	{
		if (!delta.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
		{
			return;
		}

		foreach (var toolCall in calls.EnumerateArray())
		{
			var streamIndex = toolCall.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number
				? index.GetInt32()
				: 0;

			if (!_toolCalls.TryGetValue(streamIndex, out var entry))
			{
				EnsureStarted();

				var contentIndex = _content.Count;
				_content.Add(new ToolCall
				{
					Id = GetString(toolCall, "id") ?? string.Empty,
					Name = GetString(toolCall, "function", "name") ?? string.Empty,
					Arguments = new JsonObject(),
				});

				entry = (contentIndex, new StringBuilder());
				_toolCalls[streamIndex] = entry;
				Push(new ToolCallStartEvent { ContentIndex = contentIndex, Partial = Snapshot() });
			}

			if (_content[entry.ContentIndex] is ToolCall current)
			{
				var id = GetString(toolCall, "id");
				var name = GetString(toolCall, "function", "name");
				if (!string.IsNullOrEmpty(id) || !string.IsNullOrEmpty(name))
				{
					_content[entry.ContentIndex] = current with
					{
						Id = string.IsNullOrEmpty(id) ? current.Id : id,
						Name = string.IsNullOrEmpty(name) ? current.Name : name,
					};
				}
			}

			if (GetString(toolCall, "function", "arguments") is { Length: > 0 } arguments)
			{
				entry.Arguments.Append(arguments);
				Push(new ToolCallDeltaEvent
				{
					ContentIndex = entry.ContentIndex,
					Delta = arguments,
					Partial = Snapshot(),
				});
			}
		}
	}

	private void ReadUsage(JsonElement usage)
	{
		var prompt = GetLong(usage, "prompt_tokens") ?? 0;
		var completion = GetLong(usage, "completion_tokens") ?? 0;

		_usage = CostCalculator.Calculate(_model, new Usage
		{
			Input = prompt,
			Output = completion,
			CacheRead = 0,
			CacheWrite = 0,
			TotalTokens = prompt + completion,
		});
	}

	private static (StopReason Reason, string? Error) MapStopReason(string reason) => reason switch
	{
		"stop" => (StopReason.Stop, null),
		"length" or "model_length" => (StopReason.Length, null),
		"tool_calls" => (StopReason.ToolUse, null),
		// Mistral 用这种方式上报服务端临时故障。
		"error" => (StopReason.Error, "Provider stopped with: error (server error)"),
		_ => (StopReason.Error, $"Provider stopped with: {reason}"),
	};

	private void EnsureStarted()
	{
		if (_started)
		{
			return;
		}

		_started = true;
		_partial = _partial with { ResponseId = _responseId, ResponseModel = _responseModel };
		Push(new StartEvent { Partial = _partial });
	}

	private AssistantMessage Snapshot() => _partial = _partial with
	{
		Content = [.. _content],
		ResponseId = _responseId,
		ResponseModel = _responseModel,
	};

	private void Push(AssistantMessageEvent @event) => _stream.Push(@event);


	private static string? GetString(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private static string? GetString(JsonElement element, string name, string nested)
	{
		if (element.ValueKind != JsonValueKind.Object ||
			!element.TryGetProperty(name, out var middle) ||
			middle.ValueKind != JsonValueKind.Object)
		{
			return null;
		}

		return GetString(middle, nested);
	}

	private static long? GetLong(JsonElement element, string name) =>
		element.ValueKind == JsonValueKind.Object &&
		element.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.Number
			? value.GetInt64()
			: null;
}

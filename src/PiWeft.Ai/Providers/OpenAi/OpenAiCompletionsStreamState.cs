using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Providers.OpenAi;

/// 把 OpenAI 兼容的 <c>chat.completion.chunk</c> 事件折叠进一个 <see cref="AssistantMessageEventStream"/>。
/// 一条流最多包含一个文本块与一个思考块；工具调用按流式索引区分。
internal sealed class OpenAiCompletionsStreamState
{
	private readonly Model _model;
	private readonly AssistantMessageEventStream _stream;
	private readonly List<ContentBlock> _content = [];
	private readonly Dictionary<int, int> _toolContentIndex = [];
	private readonly Dictionary<int, StringBuilder> _toolArguments = [];
	private readonly StringBuilder _text = new();
	private readonly StringBuilder _thinking = new();
	// Copilot 的 reasoning_opaque 与 OpenRouter 的 reasoning_details 只在流结束时写进思考块签名。
	private string? _reasoningOpaque;
	private JsonArray? _reasoningDetails;
	private readonly CompletionsReasoningReplay.DetailAccumulator _reasoningDetailAccumulator = new();
	/// 签名待重编码：details/opaque 变了但还没到出请求或收尾的时刻。
	private bool _thinkingSignatureDirty;

	private AssistantMessage _partial;
	private int _textIndex = -1;
	private int _thinkingIndex = -1;
	private string _thinkingSignature = string.Empty;
	// 思考正文来自哪个字段；签名可能被 opaque/details 覆盖，所以字段名要另存。
	private string _thinkingField = string.Empty;
	private Usage _usage = new();
	private StopReason _stopReason = StopReason.Pending;
	private string? _rawStopReason;
	private string? _nativeFinishReason;
	private string? _errorMessage;
	private string? _responseId;
	private string? _responseModel;
	private bool _started;
	private bool _finished;

	public OpenAiCompletionsStreamState(Model model, AssistantMessageEventStream stream, long startedAt)
	{
		_model = model;
		_stream = stream;
		_partial = new AssistantMessage
		{
			Api = OpenAiCompletionsProvider.ApiId,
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

		if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
		{
			_responseId ??= id.GetString();
		}

		if (root.TryGetProperty("model", out var chunkModel) &&
			chunkModel.ValueKind == JsonValueKind.String &&
			chunkModel.GetString() is { Length: > 0 } modelName &&
			!string.Equals(modelName, _model.Id, StringComparison.Ordinal))
		{
			_responseModel ??= modelName;
		}

		var hasChunkUsage = false;
		if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
		{
			_usage = ParseUsage(usage);
			hasChunkUsage = true;
		}

		if (!root.TryGetProperty("choices", out var choices) ||
			choices.ValueKind != JsonValueKind.Array ||
			choices.GetArrayLength() == 0)
		{
			return;
		}

		var choice = choices[0];

		// 有些 provider（如 Moonshot）把用量放在 choice 上，不在 chunk 上。
		if (!hasChunkUsage &&
			choice.TryGetProperty("usage", out var choiceUsage) &&
			choiceUsage.ValueKind == JsonValueKind.Object)
		{
			_usage = ParseUsage(choiceUsage);
		}

		if (choice.TryGetProperty("native_finish_reason", out var nativeFinish) &&
			nativeFinish.ValueKind == JsonValueKind.String &&
			nativeFinish.GetString() is { Length: > 0 } nativeReason)
		{
			_nativeFinishReason = nativeReason;
		}

		if (choice.TryGetProperty("finish_reason", out var finish) && finish.ValueKind == JsonValueKind.String)
		{
			_rawStopReason = finish.GetString();
			(_stopReason, _errorMessage) = MapStopReason(_rawStopReason);
			if (_nativeFinishReason is { } native)
			{
				ApplyNativeFinishReason(_rawStopReason, native);
			}
		}

		if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
		{
			return;
		}

		// reasoning 先于 content：有些代理把思考与答案放进同一个 delta，思考块必须排在文本块前。
		HandleThinkingDelta(delta);
		HandleReasoningMetadata(delta);
		HandleTextDelta(delta);
		HandleToolCallDeltas(delta);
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
		FlushThinkingSignature();

		if (_textIndex >= 0 && _textIndex < _content.Count)
		{
			Push(new TextEndEvent { ContentIndex = _textIndex, Content = _text.ToString(), Partial = Snapshot() });
		}

		if (_thinkingIndex >= 0 && _thinkingIndex < _content.Count)
		{
			Push(new ThinkingEndEvent
			{
				ContentIndex = _thinkingIndex,
				Content = _thinking.ToString(),
				Partial = Snapshot(),
			});
		}

		var toolEntries = _toolContentIndex.ToArray();
		Array.Sort(toolEntries, static (left, right) => left.Key.CompareTo(right.Key));
		foreach (var (streamIndex, contentIndex) in toolEntries)
		{
			if (_content[contentIndex] is not ToolCall call)
			{
				continue;
			}

			var (arguments, argumentsError) = JsonRepair.ParseObject(
				_toolArguments.TryGetValue(streamIndex, out var buffer) ? buffer.ToString() : null);
			call = call with { Arguments = arguments ?? new(), ArgumentsError = argumentsError };
			_content[contentIndex] = call;
			Push(new ToolCallEndEvent { ContentIndex = contentIndex, ToolCall = call, Partial = Snapshot() });
		}

		var reason = _stopReason;
		if (reason == StopReason.Pending)
		{
			reason = _content.Any(static b => b is ToolCall) ? StopReason.ToolUse : StopReason.Stop;
		}

		// OpenRouter 把 Gemini 的瞬态 MALFORMED_RESPONSE 报成 finish_reason=stop，
		// 只剩 native_finish_reason。思考流已经输出时它会静默结束，变成一个空轮次，
		// 所以没有可见输出时改成可重试的错误。
		if (_stopReason == StopReason.Stop &&
			string.Equals(_nativeFinishReason, "malformed_response", StringComparison.OrdinalIgnoreCase) &&
			!HasVisibleOutput())
		{
			reason = StopReason.Error;
			_errorMessage = $"OpenRouter returned an empty response (native_finish_reason: {_nativeFinishReason})";
		}

		if (_errorMessage is not null)
		{
			_partial = _partial with { ErrorMessage = _errorMessage };
		}

		_finished = true;
		var message = FinalMessage(reason);

		if (reason is StopReason.Error or StopReason.Aborted)
		{
			_stream.Push(new ErrorEvent { Reason = reason, Partial = message });
			return;
		}

		_stream.Push(new DoneEvent { Reason = reason, Partial = message });
	}

	public void Fail(string message, StopReason reason = StopReason.Error)
	{
		if (_finished)
		{
			return;
		}

		_partial = _partial with { ErrorMessage = message };
		_stopReason = reason;
		Finish();
	}

	private void HandleTextDelta(JsonElement delta)
	{
		if (!delta.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
		{
			return;
		}

		var text = content.GetString();
		if (string.IsNullOrEmpty(text))
		{
			return;
		}

		if (_textIndex < 0)
		{
			EnsureStarted();
			_textIndex = _content.Count;
			_content.Add(new TextContent { Text = string.Empty });
			Push(new TextStartEvent { ContentIndex = _textIndex, Partial = Snapshot() });
		}

		_text.Append(text);
		// 共享缓冲：每个 delta 一次 ToString() 会让长回复的分配变成 O(n²)。
		_content[_textIndex] = TextContent.FromStreaming(_text);
		Push(new TextDeltaEvent { ContentIndex = _textIndex, Delta = text, Partial = Snapshot() });
	}

	private void HandleThinkingDelta(JsonElement delta)
	{
		// llama.cpp 用 reasoning_content，其它兼容端点用 reasoning 或 reasoning_text。
		// 取第一个非空字段，避免同时下发两个相同字段的 provider 产生重复输出。
		foreach (var rawField in CompletionsReasoningReplay.Fields)
		{
			// 读的是线上字段名；签名与存储用归一化后的名字。
			var field = CompletionsReasoningReplay.FieldFor(_model, rawField);
			if (!delta.TryGetProperty(rawField, out var value) ||
				value.ValueKind != JsonValueKind.String ||
				value.GetString() is not { Length: > 0 } text)
			{
				continue;
			}

			if (_thinkingIndex < 0)
			{
				EnsureStarted();
				_thinkingField = field;
				_thinkingSignature = field;
				_thinkingIndex = _content.Count;
				_content.Add(new ThinkingContent { Thinking = string.Empty, ThinkingSignature = _thinkingSignature });
				Push(new ThinkingStartEvent { ContentIndex = _thinkingIndex, Partial = Snapshot() });
			}

			_thinking.Append(text);
			UpdateThinkingSignature();
			Push(new ThinkingDeltaEvent { ContentIndex = _thinkingIndex, Delta = text, Partial = Snapshot() });
			return;
		}
	}

	/// Copilot 的 <c>reasoning_opaque</c> 与 OpenRouter 的 <c>reasoning_details</c> 不是可见的流增量：
	/// 只在思考块上记下回放元数据，让下一轮请求能原样带回。
	private void HandleReasoningMetadata(JsonElement delta)
	{
		if (delta.TryGetProperty("reasoning_opaque", out var opaque) &&
			opaque.ValueKind == JsonValueKind.String &&
			opaque.GetString() is { Length: > 0 } opaqueValue)
		{
			EnsureThinkingBlock();
			_reasoningOpaque = opaqueValue;
			UpdateThinkingSignature();
		}

		if (delta.TryGetProperty("reasoning_details", out var details) && details.ValueKind == JsonValueKind.Array)
		{
			foreach (var item in details.EnumerateArray())
			{
				if (CompletionsReasoningReplay.ParseDetail(item) is not { } detail)
				{
					continue;
				}

				EnsureThinkingBlock();
				_reasoningDetails ??= [];
				_reasoningDetailAccumulator.Append(_reasoningDetails, detail);
				UpdateThinkingSignature();
			}
		}
	}

	private void EnsureThinkingBlock()
	{
		if (_thinkingIndex >= 0)
		{
			return;
		}

		EnsureStarted();
		_thinkingIndex = _content.Count;
		_content.Add(new ThinkingContent { Thinking = string.Empty });
		Push(new ThinkingStartEvent { ContentIndex = _thinkingIndex, Partial = Snapshot() });
	}

	/// 每来一个 reasoning 事件就把块刷成最新正文；签名只在 <see cref="Finish"/> 前编码一次。
	/// 编码是整份 details 的序列化，逐 delta 做会让长思考的分配变成 O(n²)。
	private void UpdateThinkingSignature()
	{
		if (_thinkingIndex < 0)
		{
			return;
		}

		_thinkingSignatureDirty = true;
		_content[_thinkingIndex] = ThinkingContent.FromStreaming(_thinking, _thinkingSignature);
	}

	/// details 比 opaque 更完整，两者都有时只回放 details；opaque 与正文共用块，按块记录字段名。
	private void FlushThinkingSignature()
	{
		if (!_thinkingSignatureDirty || _thinkingIndex < 0 || _thinkingIndex >= _content.Count)
		{
			return;
		}

		_thinkingSignatureDirty = false;
		if (_reasoningDetails is { } pendingDetails)
		{
			// 最后一段 detail 还在累积器里，先并入数组再判有没有内容。
			_reasoningDetailAccumulator.Flush(pendingDetails);
		}

		_thinkingSignature = _reasoningDetails is { Count: > 0 } details
			? CompletionsReasoningReplay.Encode(new CompletionsReasoningReplay(CompletionsReasoningKind.Details, Details: details))
			: _reasoningOpaque is { Length: > 0 } opaque
				? CompletionsReasoningReplay.Encode(new CompletionsReasoningReplay(
					CompletionsReasoningKind.Opaque,
					Field: _thinkingField.Length == 0 ? null : _thinkingField,
					Opaque: opaque))
				: _thinkingSignature;
		_content[_thinkingIndex] = ThinkingContent.FromStreaming(_thinking, _thinkingSignature);
	}

	private void HandleToolCallDeltas(JsonElement delta)
	{
		if (!delta.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind != JsonValueKind.Array)
		{
			return;
		}

		foreach (var toolCall in toolCalls.EnumerateArray())
		{
			var streamIndex = toolCall.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number
				? index.GetInt32()
				: 0;

			if (!_toolContentIndex.TryGetValue(streamIndex, out var contentIndex))
			{
				EnsureStarted();
				contentIndex = _content.Count;
				_toolContentIndex[streamIndex] = contentIndex;
				_toolArguments[streamIndex] = new StringBuilder();
				_content.Add(new ToolCall
				{
					Id = GetString(toolCall, "id") ?? string.Empty,
					Name = GetString(toolCall, "function", "name") ?? string.Empty,
				});
				Push(new ToolCallStartEvent { ContentIndex = contentIndex, Partial = Snapshot() });
			}

			if (_content[contentIndex] is ToolCall current)
			{
				var id = GetString(toolCall, "id");
				var name = GetString(toolCall, "function", "name");
				if (!string.IsNullOrEmpty(id) || !string.IsNullOrEmpty(name))
				{
					current = current with
					{
						Id = string.IsNullOrEmpty(id) ? current.Id : id,
						Name = string.IsNullOrEmpty(name) ? current.Name : name,
					};
					_content[contentIndex] = current;
				}
			}

			var arguments = GetString(toolCall, "function", "arguments");
			if (string.IsNullOrEmpty(arguments))
			{
				continue;
			}

			var buffer = _toolArguments[streamIndex];
			buffer.Append(arguments);
			Push(new ToolCallDeltaEvent { ContentIndex = contentIndex, Delta = arguments, Partial = Snapshot() });
		}
	}

	private Usage ParseUsage(JsonElement usage)
	{
		var prompt = GetLong(usage, "prompt_tokens") ?? 0;
		var completion = GetLong(usage, "completion_tokens") ?? 0;

		long cacheRead = 0;
		long cacheWrite = 0;
		if (usage.TryGetProperty("prompt_tokens_details", out var promptDetails) &&
			promptDetails.ValueKind == JsonValueKind.Object)
		{
			cacheRead = GetLong(promptDetails, "cached_tokens") ?? 0;
			cacheWrite = GetLong(promptDetails, "cache_write_tokens") ?? 0;
		}

		cacheRead = cacheRead != 0
			? cacheRead
			: GetLong(usage, "prompt_cache_hit_tokens") ?? GetLong(usage, "cached_tokens") ?? 0;

		long? reasoning = null;
		if (usage.TryGetProperty("completion_tokens_details", out var completionDetails) &&
			completionDetails.ValueKind == JsonValueKind.Object)
		{
			reasoning = GetLong(completionDetails, "reasoning_tokens");
		}

		var input = Math.Max(0, prompt - cacheRead - cacheWrite);
		var parsed = new Usage
		{
			Input = input,
			Output = completion,
			CacheRead = cacheRead,
			CacheWrite = cacheWrite,
			Reasoning = reasoning,
			TotalTokens = input + completion + cacheRead + cacheWrite,
		};

		return CostCalculator.Calculate(_model, parsed);
	}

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
		// 每个 delta 都会调 Snapshot：别在这里 Materialize，text/thinking 仍是共享 StringBuilder 的流式块。
		Content = [.. _content],
		ResponseId = _responseId,
		ResponseModel = _responseModel,
	};

	/// <summary>
	/// 记录与 <c>finish_reason</c> 不同的上游原因：rawStopReason 变成 <c>stop.MALFORMED_RESPONSE</c>，
	/// 已映射为错误时把原因追加到错误文本，保留 finish_reason 的前缀供重试匹配。
	/// </summary>
	private void ApplyNativeFinishReason(string? finishReason, string nativeReason)
	{
		if (finishReason is null || string.Equals(nativeReason, finishReason, StringComparison.Ordinal))
		{
			return;
		}

		_rawStopReason = $"{finishReason}.{nativeReason}";
		if (_stopReason == StopReason.Error && _errorMessage is not null)
		{
			_errorMessage += $" (native_finish_reason: {nativeReason})";
		}
	}

	/// <summary>可见输出：文本或工具调用。只有思考块的轮次算空轮次。</summary>
	private bool HasVisibleOutput() =>
		_content.Any(static block => block switch
		{
			ToolCall => true,
			TextContent text => text.HasNonWhitespace(),
			_ => false,
		});

	private AssistantMessage FinalMessage(StopReason reason)
	{
		_partial = _partial with
		{
			Content = ContentBlocks.Materialize(_content),
			Usage = _usage,
			StopReason = reason,
			RawStopReason = _rawStopReason,
			ResponseId = _responseId,
			ResponseModel = _responseModel,
		};

		return _partial;
	}

	private void Push(AssistantMessageEvent @event) => _stream.Push(@event);


	private static (StopReason Reason, string? Error) MapStopReason(string? value) => value switch
	{
		null => (StopReason.Pending, null),
		"stop" or "end" => (StopReason.Stop, null),
		"length" => (StopReason.Length, null),
		"function_call" or "tool_calls" => (StopReason.ToolUse, null),
		"content_filter" => (StopReason.Error, "Provider finish_reason: content_filter"),
		"network_error" => (StopReason.Error, "Provider finish_reason: network_error"),
		_ => (StopReason.Error, $"Provider finish_reason: {value}"),
	};

	private static string? GetString(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private static string? GetString(JsonElement element, string name, string nested)
	{
		if (!element.TryGetProperty(name, out var middle) || middle.ValueKind != JsonValueKind.Object)
		{
			return null;
		}

		return GetString(middle, nested);
	}

	private static long? GetLong(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
			? value.GetInt64()
			: null;

}

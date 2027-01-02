using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai.Utils;

namespace PiWeft.Ai.Providers.Anthropic;

/// 把 Anthropic 的 SSE 事件折叠进一个 <see cref="AssistantMessageEventStream"/>。内容块按 content index 跟踪，
/// 每次变化后都会重新生成实时的 <see cref="AssistantMessageEvent.Partial"/> 快照。
internal sealed class AnthropicStreamState
{
	// 一个在途内容块的状态。DeepSeek 的并行工具调用会交错发送多个块的 start/delta/stop，
	// 每块必须拥有独立缓冲，否则前一个块的参数会被后一个块的 start 清掉。
	private sealed class Block
	{
		public required int ContentIndex { get; init; }

		public required string Kind { get; init; }

		// text 存正文，thinking 存思考正文，tool 存 input_json_delta 拼出的参数。
		public StringBuilder Buffer { get; } = new();

		// thinking 的回放签名。
		public StringBuilder? Signature { get; init; }
	}

	private readonly Model _model;
	private readonly AssistantMessageEventStream _stream;
	private readonly IReadOnlyList<Tool>? _tools;
	private readonly bool _claudeCodeToolNames;
	private readonly List<ContentBlock> _content = [];
	private readonly Dictionary<int, Block> _blocks = [];

	private AssistantMessage _partial;
	private int _lastWireIndex = -1;
	private long _input;
	private long _output;
	private long _cacheRead;
	private long _cacheWrite;
	private StopReason _stopReason = StopReason.Pending;
	private string? _rawStopReason;

	/// 服务给出的原始 stop_reason；提供方用它识别 <c>schema_enforcement_failed</c> 等特殊错误。
	internal string? RawStopReason => _rawStopReason;
	private string? _responseId;
	private string? _responseModel;
	private JsonArray? _inputTransformations;
	private readonly List<AssistantDiagnostic> _diagnostics = [];

	// 每次收尾都要读的三个键；静态数组避免每条诊断重分配。
	private static readonly string[] TransformationKeys = ["type", "path", "reason"];
	private bool _started;
	private bool _finished;
	private bool _messageStarted;
	private bool _messageStopped;

	public AnthropicStreamState(
		Model model,
		AssistantMessageEventStream stream,
		long startedAt,
		IReadOnlyList<Tool>? tools = null,
		bool claudeCodeToolNames = false)
	{
		_model = model;
		_stream = stream;
		_tools = tools;
		_claudeCodeToolNames = claudeCodeToolNames;
		_partial = new AssistantMessage
		{
			Api = AnthropicProvider.ApiId,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = startedAt,
			StopReason = StopReason.Pending,
		};
	}

	internal void AddDiagnostic(AssistantDiagnostic diagnostic) => _diagnostics.Add(diagnostic);

	public void Handle(string? eventType, JsonElement root)
	{
		if (_finished)
		{
			return;
		}

		var type = GetString(root, "type");
		if (string.IsNullOrEmpty(type) &&
			!string.IsNullOrEmpty(eventType) &&
			!string.Equals(eventType, "message", StringComparison.Ordinal))
		{
			type = eventType;
		}

		if (string.IsNullOrEmpty(type))
		{
			// DeepSeek 等待生成开始超时时会发没有事件名、没有顶层 type 的 error 帧；
			// SseParser 把无名事件名报成默认的 "message"，所以这里靠 error 字段识别。
			if (root.TryGetProperty("error", out _))
			{
				OnError(root);
			}

			return;
		}

		switch (type)
		{
			case "message_start":
				_messageStarted = true;
				OnMessageStart(root);
				break;
			case "content_block_start":
				OnContentBlockStart(root);
				break;
			case "content_block_delta":
				OnContentBlockDelta(root);
				break;
			case "content_block_stop":
				OnContentBlockStop(root);
				break;
			case "message_delta":
				OnMessageDelta(root);
				break;
			case "message_stop":
				_messageStopped = true;
				Finish();
				break;
			case "error":
				OnError(root);
				break;
			case "ping":
				break;
		}
	}

	/// 流在 message_stop 之前 EOF 视为截断：保留半截内容，但报告可重试的错误。
	public void FinishStream()
	{
		if (!_finished && _messageStarted && !_messageStopped && _stopReason is not (StopReason.Error or StopReason.Aborted))
		{
			_stopReason = StopReason.Error;
			_partial = _partial with { ErrorMessage = "Anthropic stream ended before message_stop" };
		}

		Finish();
	}

	/// 上游流在收尾前中断（取消、空闲超时、网络异常）：保留已收到的内容与用量，生成错误事件的 partial。
	internal AssistantMessage FailureMessage(string message, StopReason reason)
	{
		CloseAllBlocks(emitEndEvents: false);
		_stopReason = reason;
		_partial = _partial with { ErrorMessage = message };
		_finished = true;
		return FinalMessage();
	}

	private void CloseAllBlocks(bool emitEndEvents)
	{
		if (_blocks.Count == 0)
		{
			return;
		}

		var pending = new List<Block>(_blocks.Values);
		pending.Sort(static (left, right) => left.ContentIndex.CompareTo(right.ContentIndex));
		_blocks.Clear();
		foreach (var block in pending)
		{
			MaterializeBlock(block, emitEndEvents);
		}
	}

	public void Finish()
	{
		if (_finished)
		{
			return;
		}

		EnsureStarted();

		// 服务端若在 content_block_stop 之前就结束（代理截断 / TCP 干净关闭），
		// 在途的工具参数还没解析成 ToolCallEndEvent，会丢参数；这里补齐所有在途块的收尾。
		CloseAllBlocks(emitEndEvents: true);

		if (_stopReason is StopReason.Error or StopReason.Aborted)
		{
			_finished = true;
			// DeepSeek 的 refusal 是整段流被上游拦截：已流式显示的文字不能留在历史里，
			// 与 deepseek-harness 一致，清掉内容只保留错误文案与用量。
			if (DeepSeekCompat.IsDeepSeek(_model) && string.Equals(_rawStopReason, "refusal", StringComparison.Ordinal))
			{
				_content.Clear();
			}

			var failed = FinalMessage();
			_stream.Push(new ErrorEvent { Reason = _stopReason, Partial = failed });
			return;
		}

		var reason = _stopReason == StopReason.Pending ? StopReason.Stop : _stopReason;
		// DeepSeek Messages 正常收尾却没有任何内容块时，上游已经计费但回答为空；
		// 报可重试的错误让 Agent loop 重试，与 deepseek-harness 的 EMPTY_RESPONSE 一致。
		if (DeepSeekCompat.IsDeepSeek(_model) && _rawStopReason is not null && _content.Count == 0 && reason == StopReason.Stop)
		{
			_stopReason = StopReason.Error;
			_partial = _partial with { ErrorMessage = "Anthropic returned an empty response" };
			_finished = true;
			var empty = FinalMessage();
			_stream.Push(new ErrorEvent { Reason = StopReason.Error, Partial = empty });
			return;
		}

		_finished = true;
		var message = FinalMessage(reason);
		_stream.Push(new DoneEvent { Reason = reason, Partial = message });
	}

	private void OnMessageStart(JsonElement root)
	{
		if (root.TryGetProperty("message", out var message))
		{
			_responseId = GetString(message, "id");
			_responseModel = GetString(message, "model");
			ReadUsage(message);
			ReadInputTransformations(message);
		}

		EnsureStarted();
	}

	private void OnContentBlockStart(JsonElement root)
	{
		EnsureStarted();
		var wireIndex = GetInt(root, "index") ?? _content.Count;
		_lastWireIndex = wireIndex;

		if (!root.TryGetProperty("content_block", out var native))
		{
			return;
		}

		var index = _content.Count;
		Block block;
		switch (GetString(native, "type"))
		{
			case "text":
				block = new Block { ContentIndex = index, Kind = "text" };
				// 保留起始块里的正文，后续 delta 不能把它覆盖掉。
				block.Buffer.Append(GetString(native, "text") ?? string.Empty);
				_content.Add(TextContent.FromStreaming(block.Buffer));
				Push(new TextStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;

			case "thinking":
				block = new Block
				{
					ContentIndex = index,
					Kind = "thinking",
					Signature = new StringBuilder(GetString(native, "signature") ?? string.Empty),
				};
				block.Buffer.Append(GetString(native, "thinking") ?? string.Empty);
				_content.Add(ThinkingContent.FromStreaming(block.Buffer, block.Signature));
				Push(new ThinkingStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;

			case "redacted_thinking":
				block = new Block { ContentIndex = index, Kind = "redacted" };
				_content.Add(new ThinkingContent
				{
					Thinking = string.Empty,
					ThinkingSignature = GetString(native, "data") ?? string.Empty,
					Redacted = true,
				});
				Push(new ThinkingStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;

			case "tool_use":
				block = new Block { ContentIndex = index, Kind = "tool" };
				_content.Add(new ToolCall
				{
					Id = GetString(native, "id") ?? string.Empty,
					Name = _claudeCodeToolNames
						? ClaudeCodeNames.FromClaudeCodeName(GetString(native, "name") ?? string.Empty, _tools)
						: GetString(native, "name") ?? string.Empty,
					Arguments = ReadObject(native, "input"),
				});
				Push(new ToolCallStartEvent { ContentIndex = index, Partial = Snapshot() });
				break;

			default:
				return;
		}

		_blocks[wireIndex] = block;
	}

	private void OnContentBlockDelta(JsonElement root)
	{
		if (!TryResolveBlock(root, out var block) || !root.TryGetProperty("delta", out var delta))
		{
			return;
		}

		switch (GetString(delta, "type"))
		{
			case "text_delta":
			{
				var text = GetString(delta, "text");
				if (string.IsNullOrEmpty(text) || block.Kind != "text")
				{
					return;
				}

				block.Buffer.Append(text);
				// 每块独立缓冲：每个 delta 一次 ToString() 会让长回复的分配变成 O(n²)。
				_content[block.ContentIndex] = TextContent.FromStreaming(block.Buffer);
				Push(new TextDeltaEvent { ContentIndex = block.ContentIndex, Delta = text, Partial = Snapshot() });
				break;
			}

			case "thinking_delta":
			{
				var text = GetString(delta, "thinking");
				if (string.IsNullOrEmpty(text) || block.Kind != "thinking")
				{
					return;
				}

				block.Buffer.Append(text);
				_content[block.ContentIndex] = ThinkingContent.FromStreaming(block.Buffer, block.Signature!);
				Push(new ThinkingDeltaEvent { ContentIndex = block.ContentIndex, Delta = text, Partial = Snapshot() });
				break;
			}

			case "signature_delta":
			{
				var signature = GetString(delta, "signature");
				if (string.IsNullOrEmpty(signature) || block.Kind != "thinking")
				{
					return;
				}

				block.Signature!.Append(signature);
				_content[block.ContentIndex] = ThinkingContent.FromStreaming(block.Buffer, block.Signature);
				break;
			}

			case "input_json_delta":
			{
				var partial = GetString(delta, "partial_json");
				if (string.IsNullOrEmpty(partial) || block.Kind != "tool")
				{
					return;
				}

				block.Buffer.Append(partial);
				Push(new ToolCallDeltaEvent { ContentIndex = block.ContentIndex, Delta = partial, Partial = Snapshot() });
				break;
			}
		}
	}

	private void OnContentBlockStop(JsonElement root)
	{
		var wireIndex = ResolveWireIndex(root);
		if (!_blocks.Remove(wireIndex, out var block))
		{
			return;
		}

		CloseBlock(block);
	}

	/// 并行调用时 delta/stop 的 index 决定落到哪一块；缺失 index 的网关事件回退到最近/唯一在途块。
	private bool TryResolveBlock(JsonElement root, out Block block)
	{
		var wireIndex = ResolveWireIndex(root);
		if (_blocks.TryGetValue(wireIndex, out block!))
		{
			if (GetInt(root, "index") is { } explicitIndex)
			{
				_lastWireIndex = explicitIndex;
			}

			return true;
		}

		block = null!;
		return false;
	}

	private int ResolveWireIndex(JsonElement root)
	{
		if (GetInt(root, "index") is { } index)
		{
			return index;
		}

		if (_blocks.Count == 1)
		{
			foreach (var only in _blocks.Keys)
			{
				return only;
			}
		}

		return _lastWireIndex;
	}

	private void CloseBlock(Block block) => MaterializeBlock(block, emitEndEvent: true);

	/// 把在途块物化成最终内容；失败路径不需要把结束事件推给界面。
	private void MaterializeBlock(Block block, bool emitEndEvent)
	{
		var index = block.ContentIndex;
		if (index < 0 || index >= _content.Count)
		{
			return;
		}

		switch (block.Kind)
		{
			case "text":
			{
				var text = block.Buffer.ToString();
				_content[index] = new TextContent { Text = text };
				if (emitEndEvent)
				{
					Push(new TextEndEvent { ContentIndex = index, Content = text, Partial = Snapshot() });
				}

				break;
			}

			case "thinking":
			{
				var thinking = block.Buffer.ToString();
				var signature = block.Signature!.ToString();
				_content[index] = new ThinkingContent { Thinking = thinking, ThinkingSignature = signature };
				if (emitEndEvent)
				{
					Push(new ThinkingEndEvent { ContentIndex = index, Content = thinking, Partial = Snapshot() });
				}

				break;
			}

			case "redacted":
				if (emitEndEvent)
				{
					Push(new ThinkingEndEvent { ContentIndex = index, Content = string.Empty, Partial = Snapshot() });
				}

				break;

			case "tool":
			{
				if (_content[index] is not ToolCall call)
				{
					break;
				}

				if (block.Buffer.Length > 0)
				{
					var (arguments, argumentsError) = JsonRepair.ParseObject(block.Buffer.ToString());
					call = call with { Arguments = arguments ?? new(), ArgumentsError = argumentsError };
					_content[index] = call;
				}

				if (emitEndEvent)
				{
					// 没有 input_json_delta 时保留 content_block_start 里的初始 input（DeepSeek 可能直接给完整参数）。
					Push(new ToolCallEndEvent { ContentIndex = index, ToolCall = call, Partial = Snapshot() });
				}

				break;
			}
		}
	}

	private void OnMessageDelta(JsonElement root)
	{
		ReadInputTransformations(root);

		if (root.TryGetProperty("usage", out _))
		{
			ReadUsage(root);
		}

		if (root.TryGetProperty("delta", out var delta))
		{
			if (GetString(delta, "stop_reason") is { } stopReason)
			{
				_rawStopReason = stopReason;
				ApplyStopReason(stopReason, delta);
			}
		}
	}

	private void OnError(JsonElement root)
	{
		var message = root.TryGetProperty("error", out var error)
			? error.ValueKind == JsonValueKind.String
				? error.GetString()
				: GetString(error, "message")
			: null;

		_stopReason = StopReason.Error;
		_partial = _partial with { ErrorMessage = message ?? "Anthropic stream error" };
		Finish();
	}

	private void ReadUsage(JsonElement element)
	{
		if (!element.TryGetProperty("usage", out var usage))
		{
			return;
		}

		// message_delta.usage 是累计值而不是增量：DeepSeek 文档明确要求以它为准，
		// Anthropic 也同样是覆盖语义；只有字段缺失时才保留 message_start 的值。
		if (GetLong(usage, "input_tokens") is { } input)
		{
			_input = input;
		}

		if (GetLong(usage, "cache_read_input_tokens") is { } cacheRead)
		{
			_cacheRead = cacheRead;
		}

		if (GetLong(usage, "cache_creation_input_tokens") is { } cacheWrite)
		{
			_cacheWrite = cacheWrite;
		}

		if (GetLong(usage, "output_tokens") is { } output)
		{
			_output = output;
		}
	}

	private void EnsureStarted()
	{
		if (_started)
		{
			return;
		}

		_started = true;
		_partial = _partial with
		{
			ResponseId = _responseId,
			ResponseModel = _responseModel,
		};
		Push(new StartEvent { Partial = _partial });
	}

	private AssistantMessage Snapshot() => _partial = _partial with { Content = [.. _content] };

	/// 服务端报告了从请求里剔掉的思考块。只存 type/path/reason，界面靠 type 判断是否值得提一句。
	private void ReadInputTransformations(JsonElement source)
	{
		if (!source.TryGetProperty("input_transformations", out var array) ||
			array.ValueKind != JsonValueKind.Array)
		{
			return;
		}

		var kept = new JsonArray();
		foreach (var item in array.EnumerateArray())
		{
			if (item.ValueKind != JsonValueKind.Object)
			{
				continue;
			}

			var entry = new JsonObject();
			foreach (var key in TransformationKeys)
			{
				if (GetString(item, key) is { Length: > 0 } value)
				{
					entry[key] = value;
				}
			}

			if (entry.Count > 0)
			{
				kept.Add((JsonNode?)entry);
			}
		}

		// 空数组也覆盖：服务端这次不再报变换，就不该再带上次的诊断。
		_inputTransformations = kept;
	}

	private AssistantMessage FinalMessage(StopReason? reason = null)
	{
		var usage = new Usage
		{
			Input = _input,
			Output = _output,
			CacheRead = _cacheRead,
			CacheWrite = _cacheWrite,
			TotalTokens = _input + _output + _cacheRead + _cacheWrite,
		};

		usage = CostCalculator.Calculate(_model, usage);

		List<AssistantDiagnostic>? diagnostics = _diagnostics.Count > 0 ? [.. _diagnostics] : null;
		if (_inputTransformations is { Count: > 0 } transformations)
		{
			(diagnostics ??= []).Add(new AssistantDiagnostic
			{
				Type = "anthropic_input_transformations",
				Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				Details = new JsonObject { ["transformations"] = transformations.DeepClone() },
			});
		}

		_partial = _partial with
		{
			Content = ContentBlocks.Materialize(_content),
			Usage = usage,
			StopReason = reason ?? _stopReason,
			RawStopReason = _rawStopReason,
			ResponseId = _responseId,
			ResponseModel = _responseModel,
			Diagnostics = diagnostics,
		};

		return _partial;
	}

	private void Push(AssistantMessageEvent @event)
	{
		_stream.Push(@event);
	}

	private void ApplyStopReason(string stopReason, JsonElement delta)
	{
		switch (stopReason)
		{
			case "end_turn":
			case "stop_sequence":
			case "pause_turn":
				_stopReason = StopReason.Stop;
				break;
			case "max_tokens":
				_stopReason = StopReason.Length;
				break;
			case "tool_use":
				_stopReason = StopReason.ToolUse;
				break;
			case "refusal":
				_stopReason = StopReason.Error;
				_partial = _partial with { ErrorMessage = RefusalMessage(delta) };
				break;
			case "sensitive":
				_stopReason = StopReason.Error;
				_partial = _partial with { ErrorMessage = "Provider stopped with: sensitive" };
				break;
			case "schema_enforcement_failed":
				// Claude 5.6+ 的输出匹配不上严格 schema；回复不可用，重发即可。
				_stopReason = StopReason.Error;
				_partial = _partial with
				{
					ErrorMessage = "Claude's output did not match a strict schema (schema_enforcement_failed); the request can be sent again",
				};
				break;
			default:
				// 未知 stop_reason 说明响应线格式变了，不能当正常结束静默吞掉：
				// 与 pi 的 Unhandled stop reason 一致报错，避免把截断回答当完整回复。
				_stopReason = StopReason.Error;
				_partial = _partial with { ErrorMessage = $"Unhandled stop reason: {stopReason}" };
				break;
		}
	}

	private static string RefusalMessage(JsonElement delta)
	{
		var explanation = delta.TryGetProperty("stop_details", out var details) &&
			details.ValueKind == JsonValueKind.Object
				? GetString(details, "explanation")
				: null;
		return string.IsNullOrWhiteSpace(explanation)
			? "The model refused to complete the request"
			: $"The model refused to complete the request: {explanation}";
	}

	private static string? GetString(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;

	private static int? GetInt(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
			? value.GetInt32()
			: null;

	private static long? GetLong(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
			? value.GetInt64()
			: null;

	private static System.Text.Json.Nodes.JsonObject ReadObject(JsonElement element, string name) =>
		element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
			? System.Text.Json.Nodes.JsonNode.Parse(value.GetRawText())!.AsObject()
			: new System.Text.Json.Nodes.JsonObject();

}

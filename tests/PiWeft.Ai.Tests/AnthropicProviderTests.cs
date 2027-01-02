using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Anthropic;
using Xunit;

namespace PiWeft.Ai.Tests;

internal sealed class FakeHttpHandler : HttpMessageHandler
{
	public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

	public HttpRequestMessage? LastRequest { get; private set; }

	public string? LastBody { get; private set; }

	/// 每次请求的请求体，按发送顺序；重试类用例要看「降级后的那一次」发了什么。
	public List<string> Bodies { get; } = [];

	protected override async Task<HttpResponseMessage> SendAsync(
		HttpRequestMessage request,
		CancellationToken cancellationToken)
	{
		LastRequest = request;
		LastBody = request.Content is null
			? null
			: await request.Content.ReadAsStringAsync(cancellationToken);
		if (LastBody is not null)
		{
			Bodies.Add(LastBody);
		}
		return Responder?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK);
	}
}

public class AnthropicProviderTests
{
	private static Model Sonnet() => new()
	{
		Id = "claude-sonnet-4-5",
		Provider = "anthropic",
		Api = AnthropicProvider.ApiId,
		BaseUrl = "https://api.anthropic.com",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 8192,
		Cost = new ModelCost { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 },
	};

	private static Model DeepSeekFlash() => Sonnet() with
	{
		Id = "deepseek-v4.1-flash-1214",
		Provider = "OpenDesign",
		BaseUrl = "https://amr-link.open-design.ai/v1",
		ContextWindow = 1_048_000,
		MaxTokens = 32000,
		ThinkingLevelMap = new Dictionary<string, string?>
		{
			["minimal"] = null,
			["low"] = "low",
			["medium"] = null,
			["high"] = "high",
			["xhigh"] = null,
			["max"] = "max",
		},
	};

	private static HttpResponseMessage Sse(string body)
	{
		// SSE 事件以空行结束；原始字符串字面量会吃掉末尾换行，这里补回来，
		// 否则最后一个 message_stop 帧不会被 SseParser 派发。
		var terminated = body.EndsWith("\n\n", StringComparison.Ordinal)
			? body
			: body.TrimEnd('\n') + "\n\n";
		return new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent(terminated, Encoding.UTF8, "text/event-stream"),
		};
	}

	private const string StreamBody = """
		event: message_start
		data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","usage":{"input_tokens":10,"cache_read_input_tokens":2,"cache_creation_input_tokens":3}}}

		event: content_block_start
		data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

		event: content_block_delta
		data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello"}}

		event: content_block_delta
		data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":" world"}}

		event: content_block_stop
		data: {"type":"content_block_stop","index":0}

		event: content_block_start
		data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"toolu_1","name":"read","input":{}}}

		event: content_block_delta
		data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}

		event: content_block_delta
		data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"a.txt\"}"}}

		event: content_block_stop
		data: {"type":"content_block_stop","index":1}

		event: message_delta
		data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":7}}

		event: message_stop
		data: {"type":"message_stop"}

		""";

	[Fact]
	public async Task RecordsDroppedThinkingBlocks()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_t","model":"claude-sonnet-4-5","usage":{"input_tokens":4,"output_tokens":0},"input_transformations":[{"type":"thinking_dropped","path":"messages.2.content.0","reason":"prefix_binding_mismatch"}]}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":0}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var stream = provider.Stream(
			Sonnet(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
			new StreamOptions { ApiKey = "k" });

		await foreach (var _ in stream)
		{
		}

		var message = await stream.Result;
		var diagnostic = Assert.Single(message.Diagnostics!);
		Assert.Equal("anthropic_input_transformations", diagnostic.Type);
		var entry = Assert.Single(diagnostic.Details!["transformations"]!.AsArray())!.AsObject();
		Assert.Equal("thinking_dropped", entry["type"]!.GetValue<string>());
		Assert.Equal("messages.2.content.0", entry["path"]!.GetValue<string>());
	}

	[Fact]
	public async Task StreamsTextAndToolCall()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var context = new Context
		{
			SystemPrompt = "be terse",
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			Tools =
			[
				new Tool
				{
					Name = "read",
					Description = "read a file",
					Parameters = new System.Text.Json.Nodes.JsonObject
					{
						["type"] = "object",
						["properties"] = new System.Text.Json.Nodes.JsonObject
						{
							["path"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" },
						},
					},
				},
			],
		};

		var stream = provider.Stream(Sonnet(), context, new StreamOptions { ApiKey = "test-key" });

		var events = new List<string>();
		await foreach (var @event in stream)
		{
			events.Add(@event switch
			{
				StartEvent => "start",
				TextStartEvent => "text_start",
				TextDeltaEvent delta => $"text_delta:{delta.Delta}",
				TextEndEvent end => $"text_end:{end.Content}",
				ToolCallStartEvent => "toolcall_start",
				ToolCallDeltaEvent delta => $"toolcall_delta:{delta.Delta}",
				ToolCallEndEvent end => $"toolcall_end:{end.ToolCall.Name}",
				DoneEvent done => $"done:{done.Reason}",
				ErrorEvent error => $"error:{error.Error.ErrorMessage}",
				_ => "other",
			});
		}

		Assert.Equal("start", events[0]);
		Assert.Contains("text_start", events);
		Assert.Contains("text_delta:Hello", events);
		Assert.Contains("text_delta: world", events);
		Assert.Contains("text_end:Hello world", events);
		Assert.Contains("toolcall_start", events);
		Assert.Contains("toolcall_end:read", events);
		Assert.Equal("done:ToolUse", events[^1]);

		var message = await stream.Result;
		Assert.Equal(2, message.Content.Count);
		Assert.Equal("Hello world", Assert.IsType<TextContent>(message.Content[0]).Text);
		var call = Assert.IsType<ToolCall>(message.Content[1]);
		Assert.Equal("a.txt", call.Arguments["path"]!.GetValue<string>());
		Assert.Equal("msg_1", message.ResponseId);
		Assert.Equal(StopReason.ToolUse, message.StopReason);
		Assert.Equal(10, message.Usage.Input);
		Assert.Equal(7, message.Usage.Output);
		Assert.Equal(2, message.Usage.CacheRead);
		Assert.Equal(3, message.Usage.CacheWrite);
		Assert.Equal(22, message.Usage.TotalTokens);
		Assert.True(message.Usage.Cost.Total > 0);
		Assert.NotNull(message.DurationMs);
	}

	[Fact]
	public async Task AnthropicOAuthCarriesClaudeCodeHeadersAndIdentityPrompt()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var stream = provider.Stream(
			Sonnet(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "sk-ant-oat-test" });
		await foreach (var _ in stream)
		{
		}

		var request = handler.LastRequest!;
		Assert.Equal("Bearer sk-ant-oat-test", request.Headers.Authorization!.ToString());
		Assert.Equal(AnthropicProvider.ClaudeCliUserAgent, request.Headers.UserAgent.ToString());
		Assert.Equal("cli", request.Headers.GetValues("x-app").Single());
		Assert.Equal("true", request.Headers.GetValues("anthropic-dangerous-direct-browser-access").Single());
		Assert.Contains("claude-code-20250219", request.Headers.GetValues("anthropic-beta").Single());

		using var body = JsonDocument.Parse(handler.LastBody!);
		var system = body.RootElement.GetProperty("system");
		Assert.Equal(1, system.GetArrayLength());
		Assert.Equal("You are Claude Code, Anthropic's official CLI for Claude.", system[0].GetProperty("text").GetString());
	}

	[Fact]
	public async Task CopilotAnthropicRequestsCarryDynamicAndConfiguredAuthHeaders()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Sonnet() with
		{
			Provider = "github-copilot",
			BaseUrl = "https://api.individual.githubcopilot.com",
			AuthHeader = true,
		};

		var stream = provider.Stream(
			model,
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "copilot-token" });
		await foreach (var _ in stream)
		{
		}

		var request = handler.LastRequest!;
		Assert.Equal("user", request.Headers.GetValues("X-Initiator").Single());
		Assert.Equal("conversation-edits", request.Headers.GetValues("Openai-Intent").Single());
		Assert.Equal("Bearer copilot-token", request.Headers.Authorization!.ToString());
		Assert.False(request.Headers.Contains("x-api-key"));
		Assert.Equal("true", request.Headers.GetValues("anthropic-dangerous-direct-browser-access").Single());
	}

	[Fact]
	public async Task OpenCodeRouteCarriesSessionHeader()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Sonnet() with { Provider = "opencode", BaseUrl = "https://opencode.ai/zen" };

		var stream = provider.Stream(
			model,
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", SessionId = "session-42" });
		await foreach (var _ in stream)
		{
		}

		Assert.Equal("session-42", handler.LastRequest!.Headers.GetValues("x-opencode-session").Single());
		Assert.Equal("piweft", handler.LastRequest.Headers.GetValues("x-opencode-client").Single());
	}

	[Fact]
	public async Task SendsExpectedRequest()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var context = new Context
		{
			SystemPrompt = "be terse",
			Messages =
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				new AssistantMessage
				{
					Content = [new ToolCall { Id = "toolu_9", Name = "read", Arguments = new() { ["path"] = "x" } }],
					Timestamp = 2,
				},
				new ToolResultMessage
				{
					ToolCallId = "toolu_9",
					ToolName = "read",
					Content = [new TextContent { Text = "contents" }],
					Timestamp = 3,
				},
			],
		};

		var stream = provider.Stream(Sonnet(), context, new StreamOptions { ApiKey = "test-key", MaxTokens = 512 });
		await foreach (var _ in stream)
		{
		}

		var request = handler.LastRequest!;
		Assert.Equal("https://api.anthropic.com/v1/messages", request.RequestUri!.ToString());
		Assert.Equal("POST", request.Method.Method);
		Assert.Equal("test-key", request.Headers.GetValues("x-api-key").Single());
		Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		Assert.Equal("claude-sonnet-4-5", root.GetProperty("model").GetString());
		Assert.True(root.GetProperty("stream").GetBoolean());

		// Thinking is on by default for a reasoning model, so max_tokens is lifted past the budget.
		var thinking = root.GetProperty("thinking");
		Assert.Equal("enabled", thinking.GetProperty("type").GetString());
		var budget = thinking.GetProperty("budget_tokens").GetInt32();
		Assert.True(budget > 0);
		Assert.True(root.GetProperty("max_tokens").GetInt32() > budget);

		var system = root.GetProperty("system");
		Assert.Equal("be terse", system[0].GetProperty("text").GetString());
		Assert.Equal("ephemeral", system[0].GetProperty("cache_control").GetProperty("type").GetString());

		var messages = root.GetProperty("messages");
		Assert.Equal(3, messages.GetArrayLength());
		Assert.Equal("user", messages[0].GetProperty("role").GetString());
		Assert.Equal("hi", messages[0].GetProperty("content").GetString());
		Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
		Assert.Equal("tool_use", messages[1].GetProperty("content")[0].GetProperty("type").GetString());
		Assert.Equal("user", messages[2].GetProperty("role").GetString());
		Assert.Equal("tool_result", messages[2].GetProperty("content")[0].GetProperty("type").GetString());
		Assert.Equal("toolu_9", messages[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
	}

	private static Model AdaptiveClaude() => Sonnet() with
	{
		Id = "claude-opus-5-5",
		MaxTokens = 128_000,
		Compat = new JsonObject
		{
			["forceAdaptiveThinking"] = true,
			["supportsMidConvoEffort"] = true,
			["supportsTemperature"] = false,
			["supportsStrictTools"] = true,
			["allowedFallbackModels"] = new JsonArray(new JsonObject
			{
				["provider"] = "anthropic",
				["model"] = "claude-opus-5",
			}),
		},
		ThinkingLevelMap = new Dictionary<string, string?>
		{
			["off"] = null,
			["minimal"] = null,
			["low"] = "low",
			["medium"] = "medium",
			["high"] = "high",
			["xhigh"] = "xhigh",
			["max"] = "max",
		},
	};

	[Fact]
	public async Task AdaptiveThinkingUsesEffortAndFallbacks()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var stream = provider.Stream(
			AdaptiveClaude(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", Temperature = 0.4, ThinkingLevel = ThinkingLevels.High, MaxTokens = 512 });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		var thinking = root.GetProperty("thinking");
		Assert.Equal("adaptive", thinking.GetProperty("type").GetString());
		Assert.Equal("summarized", thinking.GetProperty("display").GetString());
		Assert.Equal("drop_block", thinking.GetProperty("block_binding").GetProperty("prefix_mismatch_behavior").GetString());
		Assert.Equal("high", root.GetProperty("output_config").GetProperty("effort").GetString());
		Assert.False(root.TryGetProperty("temperature", out _));
		Assert.Equal(512, root.GetProperty("max_tokens").GetInt32());
		Assert.Equal("claude-opus-5", root.GetProperty("fallbacks")[0].GetProperty("model").GetString());
		var beta = handler.LastRequest!.Headers.GetValues("anthropic-beta").Single();
		Assert.Contains("mid-conversation-output-config-2026-07-01", beta);
		Assert.Contains("thinking-binding-controls-2026-08-01", beta);
		Assert.Contains("server-side-fallback-2026-07-01", beta);
	}

	[Fact]
	public async Task ErrorToolResultImagesMoveAfterAllToolResults()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var context = new Context
		{
			Messages =
			[
				new UserMessage { Content = MessageContent.FromText("read it"), Timestamp = 1 },
				new AssistantMessage
				{
					Content = [new ToolCall { Id = "toolu_1", Name = "read", Arguments = new JsonObject { ["path"] = "x" } }],
					Timestamp = 2,
				},
				new ToolResultMessage
				{
					ToolCallId = "toolu_1",
					ToolName = "read",
					IsError = true,
					Content =
					[
						new TextContent { Text = "failed" },
						ImageContent.FromBytes("hello"u8.ToArray(), "image/png"),
					],
					Timestamp = 3,
				},
			],
		};

		var stream = provider.Stream(Sonnet() with { Input = ["text", "image"] }, context, new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var messages = document.RootElement.GetProperty("messages");
		var user = messages[messages.GetArrayLength() - 1];
		var content = user.GetProperty("content");
		var result = content[0];
		Assert.Equal("tool_result", result.GetProperty("type").GetString());
		Assert.DoesNotContain(result.GetProperty("content").EnumerateArray(), block =>
			block.GetProperty("type").GetString() == "image");
		Assert.Equal("(image attached after the tool results)", result.GetProperty("content")[1].GetProperty("text").GetString());
		Assert.Equal("text", content[1].GetProperty("type").GetString());
		Assert.Equal("image", content[2].GetProperty("type").GetString());
		Assert.Equal("aGVsbG8=", content[2].GetProperty("source").GetProperty("data").GetString());
	}

	[Fact]
	public async Task StrictToolLimitIsRememberedPerSession()
	{
		var reject = true;
		var handler = new FakeHttpHandler
		{
			Responder = _ =>
			{
				if (reject)
				{
					reject = false;
					return new HttpResponseMessage(HttpStatusCode.BadRequest)
					{
						Content = new StringContent(
							"{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"The compiled grammar is too large\"}}",
							Encoding.UTF8,
							"application/json"),
					};
				}

				return Sse(StreamBody);
			},
		};
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Sonnet() with { Compat = new JsonObject { ["supportsStrictTools"] = true } };
		var tool = new Tool
		{
			Name = "read",
			Description = "read a file",
			Parameters = new JsonObject
			{
				["type"] = "object",
				["properties"] = new JsonObject { ["path"] = new JsonObject { ["type"] = "string" } },
			},
			ConstrainedSampling = ConstrainedSampling.JsonSchema(),
		};
		var sessionId = "strict-" + Guid.NewGuid().ToString("N");
		var context = new Context
		{
			Messages =
			[
				new SystemMessage { Content = MessageContent.FromText("system"), ToolsAdded = [tool], Timestamp = 1 },
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
			],
		};

		var first = provider.Stream(model, context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in first)
		{
		}

		Assert.Equal(2, handler.Bodies.Count);
		Assert.Contains("\"strict\":true", handler.Bodies[0]);
		Assert.DoesNotContain("\"strict\":true", handler.Bodies[1]);

		handler.Bodies.Clear();
		var second = provider.Stream(model, context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in second)
		{
		}

		Assert.Single(handler.Bodies);
		Assert.DoesNotContain("\"strict\":true", handler.Bodies[0]);
	}

	[Fact]
	public async Task SchemaEnforcementFailedIsRetryableAndDisablesPreferredStrictToolsForSession()
	{
		const string failedBody = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","usage":{"input_tokens":10}}}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"schema_enforcement_failed"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		const string okBody = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_2","model":"claude-sonnet-4-5","usage":{"input_tokens":10}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":0}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";

		var attempts = 0;
		var handler = new FakeHttpHandler
		{
			Responder = _ => Sse(++attempts == 1 ? failedBody : okBody),
		};
		var provider = new AnthropicProvider(new HttpClient(handler));
		var sessionId = "schema-" + Guid.NewGuid().ToString("N");
		var context = new Context
		{
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			Tools = [StrictReadTool()],
		};

		var first = provider.Stream(StrictSonnet(), context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId });
		AssistantMessageEvent? last = null;
		await foreach (var @event in first)
		{
			last = @event;
		}

		var error = Assert.IsType<ErrorEvent>(last);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.True(RetryClassifier.IsRetryable(error.Error));
		Assert.Contains("strict", handler.Bodies[0]);

		var second = provider.Stream(StrictSonnet(), context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId });
		await foreach (var _ in second)
		{
		}

		Assert.Equal(2, attempts);
		Assert.DoesNotContain("\"strict\":true", handler.Bodies[1]);
	}

	[Fact]
	public async Task ThreadDecisionOnlyContinuesOnceUnderConcurrency()
	{
		var sessionId = "probe-concurrent-" + Guid.NewGuid().ToString("N");
		JsonObject First() => new()
		{
			["model"] = "claude-sonnet-4-5",
			["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "be terse" }),
			["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
		};

		AnthropicThreads.Record(sessionId, First(), new JsonArray(new JsonObject
		{
			["role"] = "assistant",
			["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hello world" }),
		}), "msg_1");

		const int workers = 8;
		using var barrier = new Barrier(workers);
		var tasks = Enumerable.Range(0, workers).Select(_ => Task.Run(() =>
		{
			var second = First();
			second["messages"]!.AsArray().Add((JsonNode)new JsonObject
			{
				["role"] = "assistant",
				["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hello world" }),
			});
			second["messages"]!.AsArray().Add((JsonNode)new JsonObject { ["role"] = "user", ["content"] = "again" });
			barrier.SignalAndWait();
			var kind = AnthropicThreads.Decide(sessionId, second, out var ignoredPrefix, out var ignoredReply);
			return kind;
		})).ToArray();

		var kinds = await Task.WhenAll(tasks);
		Assert.Equal(1, kinds.Count(static kind => kind == AnthropicThreads.RequestKind.Continue));
		Assert.Equal(workers - 1, kinds.Count(static kind => kind == AnthropicThreads.RequestKind.Create));
		AnthropicThreads.Reset(sessionId);
	}

	[Fact]
	public void ThreadStateContinuesWhenOnlyNewMessagesWereAdded()
	{
		var sessionId = "probe-" + Guid.NewGuid().ToString("N");
		var first = new JsonObject
		{
			["model"] = "claude-sonnet-4-5",
			["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "be terse" }),
			["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi" }),
		};

		AnthropicThreads.Record(sessionId, first, new JsonArray(new JsonObject
		{
			["role"] = "assistant",
			["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hello world" }),
		}), "msg_1");

		var second = new JsonObject
		{
			["model"] = "claude-sonnet-4-5",
			["system"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "be terse" }),
			["messages"] = new JsonArray(
				new JsonObject { ["role"] = "user", ["content"] = "hi" },
				new JsonObject
				{
					["role"] = "assistant",
					["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Hello world" }),
				},
				new JsonObject { ["role"] = "user", ["content"] = "again" }),
		};

		var kind = AnthropicThreads.Decide(sessionId, second, out var prefixCount, out var replyId);
		Assert.Equal(AnthropicThreads.RequestKind.Continue, kind);
		Assert.Equal(2, prefixCount);
		Assert.Equal("msg_1", replyId);

		var bytes = AnthropicThreads.WriteBody(second, kind, prefixCount, replyId);
		var prepared = System.Text.Json.Nodes.JsonNode.Parse(bytes.Span)!.AsObject();
		Assert.Equal("continue", prepared["thread"]!["type"]!.GetValue<string>());
		Assert.Equal("again", prepared["messages"]![0]!["content"]!.GetValue<string>());
	}

	private const string TextOnlyStreamBody = """
		event: message_start
		data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","usage":{"input_tokens":10}}}

		event: content_block_start
		data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

		event: content_block_delta
		data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hello world"}}

		event: content_block_stop
		data: {"type":"content_block_stop","index":0}

		event: message_delta
		data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

		event: message_stop
		data: {"type":"message_stop"}

		""";

	[Fact]
	public async Task MessageThreadsSendOnlyNewMessagesOnTheSecondRequest()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(TextOnlyStreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var sessionId = "thread-" + Guid.NewGuid().ToString("N");
		var first = new Context
		{
			SystemPrompt = "be terse",
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
		};

		var firstStream = provider.Stream(Sonnet(), first, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in firstStream)
		{
		}

		using (var document = JsonDocument.Parse(handler.Bodies[0]))
		{
			Assert.Equal("create", document.RootElement.GetProperty("thread").GetProperty("type").GetString());
		}

		// 第二次请求带上了上一次的助手回复，thread 只发新增的那条用户消息。
		var second = new Context
		{
			SystemPrompt = "be terse",
			Messages =
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				new AssistantMessage
				{
					Api = AnthropicProvider.ApiId,
					Provider = "anthropic",
					Model = "claude-sonnet-4-5",
					Content = [new TextContent { Text = "Hello world" }],
					StopReason = StopReason.Stop,
					Timestamp = 2,
				},
				new UserMessage { Content = MessageContent.FromText("again"), Timestamp = 3 },
			],
		};

		var secondStream = provider.Stream(Sonnet(), second, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in secondStream)
		{
		}

		using var secondBody = JsonDocument.Parse(handler.Bodies[1]);
		var root = secondBody.RootElement;
		Assert.Equal("continue", root.GetProperty("thread").GetProperty("type").GetString());
		Assert.Equal("msg_1", root.GetProperty("thread").GetProperty("previous_message_id").GetString());
		Assert.Single(root.GetProperty("messages").EnumerateArray());
		// 缓存断点落在最后一条 user 消息上，字符串 content 因此变成块数组。
		var lastContent = root.GetProperty("messages")[0].GetProperty("content");
		Assert.Equal("again", lastContent[0].GetProperty("text").GetString());
		Assert.Equal("ephemeral", lastContent[0].GetProperty("cache_control").GetProperty("type").GetString());
		Assert.False(root.TryGetProperty("system", out _));
		Assert.False(root.TryGetProperty("tools", out _));
	}

	[Fact]
	public async Task PlacesCacheBreakpointsOnToolsAndTheLastUserTurn()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var context = new Context
		{
			SystemPrompt = "be terse",
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			Tools =
			[
				new Tool { Name = "bash", Description = "run", Parameters = new() { ["type"] = "object" } },
				new Tool { Name = "read", Description = "read", Parameters = new() { ["type"] = "object" } },
			],
		};

		var stream = provider.Stream(
			Sonnet(),
			context,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;

		// 工具定义的断点在最后一个工具上，会话历史的断点在最后一条 user 消息的最后一个块上。
		var tools = root.GetProperty("tools");
		Assert.False(tools[0].TryGetProperty("cache_control", out _));
		Assert.Equal("ephemeral", tools[1].GetProperty("cache_control").GetProperty("type").GetString());

		var messages = root.GetProperty("messages");
		var lastBlock = messages[messages.GetArrayLength() - 1].GetProperty("content")[0];
		Assert.Equal("hi", lastBlock.GetProperty("text").GetString());
		Assert.Equal("ephemeral", lastBlock.GetProperty("cache_control").GetProperty("type").GetString());
	}

	[Fact]
	public async Task ThreadRejectionFallsBackToAFullRequest()
	{
		var rejections = 0;
		var handler = new FakeHttpHandler
		{
			Responder = request =>
			{
				if (rejections == 0 && request.Content is not null &&
					request.Content.ReadAsStringAsync().GetAwaiter().GetResult().Contains("\"thread\"", StringComparison.Ordinal))
				{
					rejections++;
					return new HttpResponseMessage(HttpStatusCode.BadRequest)
					{
						Content = new StringContent(
							"""{"error":{"details":{"error_code":"thread_unsupported_request"}}}""",
							Encoding.UTF8,
							"application/json"),
					};
				}

				return Sse(StreamBody);
			},
		};
		var provider = new AnthropicProvider(new HttpClient(handler));
		var sessionId = "thread-off-" + Guid.NewGuid().ToString("N");
		var context = new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] };

		var stream = provider.Stream(Sonnet(), context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in stream)
		{
		}

		Assert.Equal(2, handler.Bodies.Count);
		using (var rejected = JsonDocument.Parse(handler.Bodies[0]))
			Assert.True(rejected.RootElement.TryGetProperty("thread", out _));
		using (var resent = JsonDocument.Parse(handler.Bodies[1]))
			Assert.False(resent.RootElement.TryGetProperty("thread", out _));

		// 之后同一会话不再带 thread。
		handler.Bodies.Clear();
		var next = provider.Stream(Sonnet(), context, new StreamOptions { ApiKey = "test-key", SessionId = sessionId, ThinkingLevel = ThinkingLevels.Off });
		await foreach (var _ in next)
		{
		}

		using var plain = JsonDocument.Parse(handler.Bodies[0]);
		Assert.False(plain.RootElement.TryGetProperty("thread", out _));
	}

	[Fact]
	public async Task HttpErrorBecomesErrorEvent()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
			{
				Content = new StringContent("{\"error\":{\"message\":\"bad key\"}}", Encoding.UTF8, "application/json"),
			},
		};

		var provider = new AnthropicProvider(new HttpClient(handler));
		var stream = provider.Stream(
			Sonnet(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
			new StreamOptions { ApiKey = "nope" });

		var events = new List<AssistantMessageEvent>();
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(Assert.Single(events));
		Assert.Contains("401", error.Error.ErrorMessage);
		Assert.Equal(StopReason.Error, error.Reason);
	}

	[Fact]
	public async Task MissingApiKeyFailsFast()
	{
		var handler = new FakeHttpHandler();
		var provider = new AnthropicProvider(new HttpClient(handler));

		var original = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
		Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
		try
		{
			var stream = provider.Stream(
				Sonnet(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<AssistantMessageEvent>();
			await foreach (var @event in stream)
			{
				events.Add(@event);
			}

			Assert.Null(handler.LastRequest);
			var error = Assert.IsType<ErrorEvent>(Assert.Single(events));
			Assert.Contains("API key", error.Error.ErrorMessage);
		}
		finally
		{
			Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", original);
		}
	}

	/// 只实现 Memory 版 ReadAsync，与真实网络流一样没有可用的同步读。
	internal sealed class PartialThenStalledStream : Stream
	{
		private readonly byte[] _prefix;
		private int _delivered;

		public Action? OnStalled { get; set; }

		public PartialThenStalledStream(byte[] prefix) => _prefix = prefix;

		public override bool CanRead => true;
		public override bool CanSeek => false;
		public override bool CanWrite => false;
		public override long Length => throw new NotSupportedException();
		public override long Position { get => 0; set => throw new NotSupportedException(); }
		public override void Flush() { }
		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
		public override void SetLength(long value) => throw new NotSupportedException();
		public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
		{
			if (_delivered < _prefix.Length)
			{
				var count = Math.Min(buffer.Length, _prefix.Length - _delivered);
				_prefix.AsSpan(_delivered, count).CopyTo(buffer.Span);
				_delivered += count;
				return count;
			}

			// 之后不再有数据，也不会关闭连接：只能靠取消结束。
			OnStalled?.Invoke();
			await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
			return 0;
		}
	}

	/// 流被中断时的两种语义必须分开：用户中止是 aborted（不重试），
	/// 供应商挂住连接是空闲超时的 error（要重试）。两者曾经共用一条取消路径，
	/// 判错方向就会「中止被当成超时」或「停滞被当成中止」。
	public class AnthropicProviderAbortionTests
	{
		private const string FirstEvent = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","usage":{"input_tokens":10}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"half"}}



			""";

		private static Model Sonnet() => new()
		{
			Id = "claude-sonnet-4-5",
			Provider = "anthropic",
			Api = AnthropicProvider.ApiId,
			BaseUrl = "https://api.anthropic.com",
			ContextWindow = 200_000,
			MaxTokens = 8192,
			Cost = new ModelCost { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 },
		};

		private static AnthropicProvider StalledProvider(Action? onStalled = null) =>
			new(new HttpClient(new FakeHttpHandler
			{
				Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StreamContent(new PartialThenStalledStream(Encoding.UTF8.GetBytes(FirstEvent))
					{
						OnStalled = onStalled,
					}),
				},
			}));

		[Fact]
		public async Task UserAbortMidStreamIsReportedAsAborted()
		{
			using var source = new CancellationTokenSource();

			// 中止的时刻钉在「首批字节已交给解析器」那一刻，不用 sleep：
			// 并行跑测试时按时间取消会飘到请求前或请求后，断言不稳定。
			var provider = StalledProvider(source.Cancel);
			var stream = provider.Stream(
				Sonnet(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
				new StreamOptions { ApiKey = "test-key", CancellationToken = source.Token });

			await foreach (var _ in stream)
			{
			}

			var message = await stream.Result;
			Assert.Equal(StopReason.Aborted, message.StopReason);
			Assert.Contains("abort", message.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
			Assert.False(RetryClassifier.IsRetryable(message));
			// 与 pi 对齐：中止时保留已经流式收到的部分内容与用量。
			Assert.Equal("half", Assert.IsType<TextContent>(Assert.Single(message.Content)).Text);
			Assert.Equal(10, message.Usage.Input);
			Assert.Equal("msg_1", message.ResponseId);
		}

		[Fact]
		public async Task StalledStreamHitsTheIdleTimeoutAndStaysRetryable()
		{
			using var source = new CancellationTokenSource();
			var provider = StalledProvider();
			var stream = provider.Stream(
				Sonnet(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
				new StreamOptions { ApiKey = "test-key", CancellationToken = source.Token, IdleTimeoutMs = 500 });

			await foreach (var _ in stream)
			{
			}

			var message = await stream.Result;
			Assert.Equal(StopReason.Error, message.StopReason);
			Assert.Contains("idle timeout", message.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
			Assert.True(RetryClassifier.IsRetryable(message));
			Assert.Equal("half", Assert.IsType<TextContent>(Assert.Single(message.Content)).Text);
			Assert.Equal(10, message.Usage.Input);
		}

		[Fact]
		public async Task ProviderActivityFiresWhenHeadersArriveAndStreamIsRead()
		{
			// 界面靠这个回调判断「上游还活着」：发请求、收到响应头、流内每段字节都要刷新。
			var notifications = 0;
			using var source = new CancellationTokenSource();
			var provider = StalledProvider(source.Cancel);
			var stream = provider.Stream(
				Sonnet(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
				new StreamOptions
				{
					ApiKey = "test-key",
					CancellationToken = source.Token,
					OnProviderActivity = () => Interlocked.Increment(ref notifications),
				});

			await foreach (var _ in stream)
			{
			}

			// 发请求 1 次 + 响应头 1 次 + 读到首批字节至少 1 次。
			Assert.True(Volatile.Read(ref notifications) >= 3, $"notifications={notifications}");
		}
	}
	[Fact]
	public async Task CloudflareGatewayUsesGatewayAuthorizationHeader()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Sonnet() with
		{
			Provider = "cloudflare-ai-gateway",
			BaseUrl = "https://gateway.ai.cloudflare.com/v1/account/gateway/anthropic",
		};
		var stream = provider.Stream(model,
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "gateway-key", MaxTokens = 128 });
		await foreach (var _ in stream)
		{
		}

		var request = handler.LastRequest!;
		Assert.Equal("Bearer gateway-key", request.Headers.GetValues("cf-aig-authorization").Single());
		Assert.False(request.Headers.Contains("x-api-key"));
		Assert.Null(request.Headers.Authorization);
	}

	/// 与目录同口径的严格工具模型：compat.supportsStrictTools 为 true 才会发 strict。
	private static Model StrictSonnet() => Sonnet() with
	{
		Compat = new System.Text.Json.Nodes.JsonObject { ["supportsStrictTools"] = true },
	};

	private static Tool StrictReadTool() => new()
	{
		Name = "read",
		Description = "read a file",
		Parameters = new System.Text.Json.Nodes.JsonObject
		{
			["type"] = "object",
			["properties"] = new System.Text.Json.Nodes.JsonObject
			{
				["path"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" },
				["offset"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "number" },
			},
			["required"] = new System.Text.Json.Nodes.JsonArray("path"),
		},
		ConstrainedSampling = new System.Text.Json.Nodes.JsonObject
		{
			["type"] = "json_schema",
			["strict"] = "prefer",
		},
	};

	[Fact]
	public async Task StrictToolsAreOnlySentToModelsThatDeclareThem()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			Tools = [StrictReadTool()],
		};

		var strictStream = provider.Stream(StrictSonnet(), context, new StreamOptions { ApiKey = "test-key" });
		await foreach (var _ in strictStream)
		{
		}

		using (var body = JsonDocument.Parse(handler.LastBody!))
		{
			var tool = body.RootElement.GetProperty("tools")[0];
			Assert.True(tool.GetProperty("strict").GetBoolean());
			var schema = tool.GetProperty("input_schema");
			Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
			// 严格 schema 里可选属性补成 anyOf[..., null-flavoured] 并全部进 required。
			Assert.Equal(2, schema.GetProperty("required").GetArrayLength());
			Assert.True(schema.GetProperty("properties").GetProperty("offset").TryGetProperty("anyOf", out _));
		}

		// 没有声明 supportsStrictTools 的模型：不发 strict，也不把根 schema 换成严格版。
		var plainStream = provider.Stream(Sonnet(), context, new StreamOptions { ApiKey = "test-key" });
		await foreach (var _ in plainStream)
		{
		}

		using (var body = JsonDocument.Parse(handler.LastBody!))
		{
			var tool = body.RootElement.GetProperty("tools")[0];
			Assert.False(tool.TryGetProperty("strict", out _));
			var schema = tool.GetProperty("input_schema");
			Assert.False(schema.TryGetProperty("additionalProperties", out _));
			Assert.Equal(1, schema.GetProperty("required").GetArrayLength());
			Assert.False(schema.GetProperty("properties").GetProperty("offset").TryGetProperty("anyOf", out _));
		}
	}

	[Fact]
	public async Task NonStrictSchemasKeepRootAdditionalProperties()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var tool = StrictReadTool() with
		{
			ConstrainedSampling = null,
			Parameters = new System.Text.Json.Nodes.JsonObject
			{
				["type"] = "object",
				["properties"] = new System.Text.Json.Nodes.JsonObject
				{
					["path"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "string" },
				},
				["required"] = new System.Text.Json.Nodes.JsonArray("path"),
				["additionalProperties"] = false,
			},
		};

		var stream = provider.Stream(
			Sonnet(),
			new Context
			{
				Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
				Tools = [tool],
			},
			new StreamOptions { ApiKey = "test-key" });
		await foreach (var _ in stream)
		{
		}

		using var body = JsonDocument.Parse(handler.LastBody!);
		var schema = body.RootElement.GetProperty("tools")[0].GetProperty("input_schema");
		Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
	}

	[Fact]
	public async Task StrictToolLimitRejectionIsRetriedWithoutPreferredStrictTools()
	{
		var attempts = 0;
		var handler = new FakeHttpHandler
		{
			Responder = _ =>
			{
				attempts++;
				return attempts == 1
					? new HttpResponseMessage(HttpStatusCode.BadRequest)
					{
						Content = new StringContent(
							"{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"Too many strict tools (20)\"}}",
							Encoding.UTF8,
							"application/json"),
					}
					: Sse(StreamBody);
			},
		};

		var provider = new AnthropicProvider(new HttpClient(handler));
		var stream = provider.Stream(
			StrictSonnet(),
			new Context
			{
				Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
				Tools = [StrictReadTool()],
			},
			new StreamOptions { ApiKey = "test-key" });

		await foreach (var _ in stream)
		{
		}

		Assert.Equal(2, attempts);
		using var first = JsonDocument.Parse(handler.Bodies[0]);
		using var second = JsonDocument.Parse(handler.Bodies[1]);
		Assert.True(first.RootElement.GetProperty("tools")[0].GetProperty("strict").GetBoolean());
		Assert.False(second.RootElement.GetProperty("tools")[0].TryGetProperty("strict", out _));
		Assert.False(second.RootElement.GetProperty("tools")[0]
			.GetProperty("input_schema").TryGetProperty("additionalProperties", out _));
	}

	[Fact]
	public async Task StrictSchemaKeywordRejectionIsRetriedAndDiagnosed()
	{
		var attempts = 0;
		var handler = new FakeHttpHandler
		{
			Responder = _ =>
			{
				attempts++;
				return attempts == 1
					? new HttpResponseMessage(HttpStatusCode.BadRequest)
					{
						Content = new StringContent(
							"{\"error\":{\"type\":\"invalid_request_error\",\"message\":\"tools.read.input_schema: property 'nullable' at '#/properties/path' is not supported, because it is not a JSON Schema keyword. Remove it.\"}}",
							Encoding.UTF8,
							"application/json"),
					}
					: Sse(StreamBody);
			},
		};
		var provider = new AnthropicProvider(new HttpClient(handler));
		var sessionId = "strict-schema-" + Guid.NewGuid().ToString("N");
		var stream = provider.Stream(
			StrictSonnet(),
			new Context
			{
				Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
				Tools = [StrictReadTool()],
			},
			new StreamOptions { ApiKey = "test-key", SessionId = sessionId });

		AssistantMessage? done = null;
		await foreach (var @event in stream)
		{
			if (@event is DoneEvent ok) done = ok.Partial;
		}

		Assert.Equal(2, attempts);
		var diagnostic = Assert.Single(done!.Diagnostics!);
		Assert.Equal("anthropic_strict_tools_fallback", diagnostic.Type);
		Assert.Equal("strict_tool_schema_unsupported", diagnostic.Details?["reason"]?.GetValue<string>());
		Assert.Contains("not a JSON Schema keyword", diagnostic.Error?["message"]?.GetValue<string>());
	}

	[Fact]
	public async Task DeepSeekMessagesUsesEnabledEffortAndOmitsAnthropicOnlyFields()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			SystemPrompt = "be terse",
			Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			Tools = [StrictReadTool()],
		};

		var stream = provider.Stream(
			DeepSeekFlash(),
			context,
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Max, Temperature = 0.4 });
		await foreach (var _ in stream)
		{
		}

		var request = handler.LastRequest!;
		// OpenDesign 的 provider baseUrl 带 /v1，Anthropic 适配器不能再拼出一段 /v1。
		Assert.Equal("https://amr-link.open-design.ai/v1/messages", request.RequestUri!.ToString());
		Assert.True(request.Headers.Contains("x-api-key"));
		Assert.False(request.Headers.Contains("anthropic-beta"));

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		Assert.Equal(32000, root.GetProperty("max_tokens").GetInt32());
		var thinking = root.GetProperty("thinking");
		Assert.Equal("enabled", thinking.GetProperty("type").GetString());
		Assert.False(thinking.TryGetProperty("budget_tokens", out _));
		Assert.False(thinking.TryGetProperty("display", out _));
		Assert.Equal("max", root.GetProperty("output_config").GetProperty("effort").GetString());
		Assert.False(root.TryGetProperty("temperature", out _));
		Assert.False(root.GetProperty("system")[0].TryGetProperty("cache_control", out _));
		Assert.False(root.GetProperty("messages")[0].TryGetProperty("content", out var content) &&
			content.ValueKind == JsonValueKind.Array && content[0].TryGetProperty("cache_control", out _));
		var tool = root.GetProperty("tools")[0];
		Assert.False(tool.TryGetProperty("eager_input_streaming", out _));
		Assert.False(tool.TryGetProperty("strict", out _));
		Assert.False(tool.TryGetProperty("cache_control", out _));
		Assert.False(tool.TryGetProperty("type", out _));
	}

	[Theory]
	[InlineData(ThinkingLevels.Off, "Disabled", null)]
	[InlineData(ThinkingLevels.Minimal, "EnabledEffort", "low")]
	[InlineData(ThinkingLevels.Low, "EnabledEffort", "low")]
	[InlineData(ThinkingLevels.Medium, "EnabledEffort", "high")]
	[InlineData(ThinkingLevels.High, "EnabledEffort", "high")]
	[InlineData(ThinkingLevels.XHigh, "EnabledEffort", "max")]
	[InlineData(ThinkingLevels.Max, "EnabledEffort", "max")]
	public void DeepSeekThinkingMapsToEnabledEffort(string level, string mode, string? effort)
	{
		var thinking = AnthropicProvider.ResolveThinking(
			DeepSeekFlash(),
			new StreamOptions { ThinkingLevel = level });

		Assert.Equal(mode, thinking.Mode.ToString());
		Assert.Equal(effort, thinking.Effort);
		Assert.Equal(0, thinking.BudgetTokens);
	}

	[Fact]
	public async Task DeepSeekThinkingFormatCompatOptsCustomModelIntoEffortMode()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = Sonnet() with
		{
			Id = "custom-model",
			Provider = "custom",
			Compat = new JsonObject { ["thinkingFormat"] = "deepseek" },
		};

		var stream = provider.Stream(
			model,
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Low });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		Assert.Equal("enabled", root.GetProperty("thinking").GetProperty("type").GetString());
		Assert.Equal("low", root.GetProperty("output_config").GetProperty("effort").GetString());
	}

	[Fact]
	public async Task DeepSeekReplaysUnsignedThinkingWithoutSignatureAndSkipsRedacted()
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = DeepSeekFlash();
		var context = new Context
		{
			Messages =
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				new AssistantMessage
				{
					Provider = model.Provider,
					Api = model.Api,
					Model = model.Id,
					Content =
					[
						new ThinkingContent { Thinking = "reason", ThinkingSignature = "" },
						new ThinkingContent { ThinkingSignature = "opaque", Redacted = true },
						new TextContent { Text = "answer" },
					],
					Timestamp = 2,
				},
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 3 },
			],
		};

		var stream = provider.Stream(model, context, new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var blocks = document.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToList();
		Assert.Equal(2, blocks.Count);
		Assert.Equal("thinking", blocks[0].GetProperty("type").GetString());
		Assert.Equal("reason", blocks[0].GetProperty("thinking").GetString());
		Assert.False(blocks[0].TryGetProperty("signature", out _));
		Assert.Equal("text", blocks[1].GetProperty("type").GetString());
		Assert.Equal("answer", blocks[1].GetProperty("text").GetString());
	}

	[Fact]
	public async Task DeepSeekToolUseKeepsInitialInputAndNonContiguousWireIndexes()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: content_block_start
			data: {"type":"content_block_start","index":4,"content_block":{"type":"tool_use","id":"call_1","name":"read","input":{"path":"a.txt"}}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":4}

			event: content_block_start
			data: {"type":"content_block_start","index":9,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":9,"delta":{"type":"text_delta","text":"done"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":9}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":5}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));

		var events = new List<string>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var @event in stream)
		{
			events.Add(@event switch
			{
				ToolCallStartEvent start => $"tool_start:{start.ContentIndex}",
				ToolCallEndEvent end => $"tool_end:{end.ContentIndex}:{end.ToolCall.Name}",
				TextStartEvent start => $"text_start:{start.ContentIndex}",
				TextDeltaEvent delta => $"text_delta:{delta.ContentIndex}:{delta.Delta}",
				_ => string.Empty,
			});
		}

		var message = await stream.Result;
		Assert.Equal(StopReason.ToolUse, message.StopReason);
		Assert.Collection(
			message.Content,
			block =>
			{
				var call = Assert.IsType<ToolCall>(block);
				Assert.Equal("call_1", call.Id);
				Assert.Null(call.ArgumentsError);
				Assert.Equal("a.txt", call.Arguments["path"]!.GetValue<string>());
			},
			block => Assert.Equal("done", Assert.IsType<TextContent>(block).Text));
		Assert.Contains("tool_start:0", events);
		Assert.Contains("tool_end:0:read", events);
		Assert.Contains("text_start:1", events);
		Assert.Contains("text_delta:1:done", events);
	}

	[Fact]
	public async Task DeepSeekInterleavedParallelToolCallsKeepEachArgumentsBuffer()
	{
		// DeepSeek 会在前一个 tool_use 尚未 stop 时启动下一个块；每块必须有自己的参数缓冲，
		// 按事件 index 收尾。否则前 N-1 个调用会以空参数结束。
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"plan"}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"sig"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":0}

			event: content_block_start
			data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call_1","name":"read","input":{}}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":"}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"\"a.txt\"}"}}

			event: content_block_start
			data: {"type":"content_block_start","index":2,"content_block":{"type":"tool_use","id":"call_2","name":"edit","input":{}}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":2,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"b.txt\",\"edits\":[]}"}}

			event: content_block_start
			data: {"type":"content_block_start","index":3,"content_block":{"type":"tool_use","id":"call_3","name":"bash","input":{}}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":3,"delta":{"type":"input_json_delta","partial_json":"{\"command\":\"echo ok\"}"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":1}

			event: content_block_stop
			data: {"type":"content_block_stop","index":2}

			event: content_block_stop
			data: {"type":"content_block_stop","index":3}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"tool_use"},"usage":{"output_tokens":5}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Max });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var message = await stream.Result;
		Assert.Equal(StopReason.ToolUse, message.StopReason);
		Assert.Collection(
			message.Content,
			block =>
			{
				var thinking = Assert.IsType<ThinkingContent>(block);
				Assert.Equal("plan", thinking.Thinking);
				Assert.Equal("sig", thinking.ThinkingSignature);
			},
			block =>
			{
				var call = Assert.IsType<ToolCall>(block);
				Assert.Equal("call_1", call.Id);
				Assert.Null(call.ArgumentsError);
				Assert.Equal("a.txt", call.Arguments["path"]!.GetValue<string>());
			},
			block =>
			{
				var call = Assert.IsType<ToolCall>(block);
				Assert.Equal("call_2", call.Id);
				Assert.Null(call.ArgumentsError);
				Assert.Equal("b.txt", call.Arguments["path"]!.GetValue<string>());
			},
			block =>
			{
				var call = Assert.IsType<ToolCall>(block);
				Assert.Equal("call_3", call.Id);
				Assert.Null(call.ArgumentsError);
				Assert.Equal("echo ok", call.Arguments["command"]!.GetValue<string>());
			});

		var ends = events.OfType<ToolCallEndEvent>().Select(static end => end.ContentIndex).ToArray();
		Assert.Equal([1, 2, 3], ends);
	}

	[Fact]
	public async Task DeepSeekInterleavedToolCallsFinishArgumentsWhenStreamEndsWithoutBlockStops()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"call_1","name":"read","input":{}}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"a.txt\"}"}}

			event: content_block_start
			data: {"type":"content_block_start","index":1,"content_block":{"type":"tool_use","id":"call_2","name":"read","input":{}}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"path\":\"b.txt\"}"}}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.Max });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal("Anthropic stream ended before message_stop", error.Error.ErrorMessage);
		Assert.Collection(
			error.Error.Content,
			block => Assert.Equal("a.txt", Assert.IsType<ToolCall>(block).Arguments["path"]!.GetValue<string>()),
			block => Assert.Equal("b.txt", Assert.IsType<ToolCall>(block).Arguments["path"]!.GetValue<string>()));
		Assert.Equal([0, 1], events.OfType<ToolCallEndEvent>().Select(static end => end.ContentIndex).ToArray());
	}

	[Fact]
	public async Task DeepSeekUsageUsesFinalMessageDeltaAndPreservesOmittedFields()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12,"output_tokens":1,"cache_read_input_tokens":30,"cache_creation_input_tokens":7}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"ok"}}

			event: content_block_stop
			data: {"type":"content_block_stop","index":0}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var _ in stream)
		{
		}

		var message = await stream.Result;
		Assert.Equal(12, message.Usage.Input);
		Assert.Equal(5, message.Usage.Output);
		Assert.Equal(30, message.Usage.CacheRead);
		Assert.Equal(7, message.Usage.CacheWrite);
		Assert.Equal(54, message.Usage.TotalTokens);
	}

	[Fact]
	public async Task DeepSeekRefusalBecomesErrorWithExplanation()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"refusal","stop_details":{"type":"refusal","explanation":"blocked: messages.1.content.0"}},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.Contains("blocked: messages.1.content.0", error.Error.ErrorMessage);
		Assert.Equal(StopReason.Error, (await stream.Result).StopReason);
	}

	[Fact]
	public async Task DeepSeekRefusalDropsStreamedTextFromTheErrorPartial()
	{
		// refusal 表示上游把整条回答拦下；即便前面已流式出了正文，也不能把半截内容留在历史里。
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial answer"}}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"refusal"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var _ in stream)
		{
		}

		var result = await stream.Result;
		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Equal("The model refused to complete the request", result.ErrorMessage);
		Assert.Empty(result.Content);
		Assert.Equal(1, result.Usage.Output);
	}

	[Fact]
	public async Task DeepSeekEmptyResponseBecomesRetryableError()
	{
		// DeepSeek Messages 正常收尾却没有任何内容块：上游计费但为空，要能重试。
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.Equal("Anthropic returned an empty response", error.Error.ErrorMessage);
		Assert.True(RetryClassifier.IsRetryable(error.Error));
		Assert.Equal(1, error.Error.Usage.Output);
	}

	[Fact]
	public async Task DeepSeekUnknownStopReasonBecomesError()
	{
		// 未知 stop_reason 说明响应线格式变了；不能当正常结束静默吞掉。
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"deepseek-v4.1-flash-1214","usage":{"input_tokens":12}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}

			event: message_delta
			data: {"type":"message_delta","delta":{"stop_reason":"pause_turn_unknown"},"usage":{"output_tokens":1}}

			event: message_stop
			data: {"type":"message_stop"}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.Equal("Unhandled stop reason: pause_turn_unknown", error.Error.ErrorMessage);
	}

	[Fact]
	public async Task DeepSeekUnnamedErrorFrameBecomesErrorEvent()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => Sse("data: {\"error\":{\"message\":\"generation start timed out\"}}\n\n"),
		};
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			DeepSeekFlash(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.Equal("generation start timed out", error.Error.ErrorMessage);
	}

	[Fact]
	public async Task AnthropicStreamEndingBeforeStopReasonReportsRetryableError()
	{
		const string body = """
			event: message_start
			data: {"type":"message_start","message":{"id":"msg_1","model":"claude-sonnet-4-5","usage":{"input_tokens":10}}}

			event: content_block_start
			data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

			event: content_block_delta
			data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"partial"}}

			""";
		var handler = new FakeHttpHandler { Responder = _ => Sse(body) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var events = new List<AssistantMessageEvent>();
		var stream = provider.Stream(
			Sonnet(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key" });
		await foreach (var @event in stream)
		{
			events.Add(@event);
		}

		var error = Assert.IsType<ErrorEvent>(events[^1]);
		Assert.Equal(StopReason.Error, error.Reason);
		Assert.Equal("Anthropic stream ended before message_stop", error.Error.ErrorMessage);
		Assert.Equal("partial", Assert.IsType<TextContent>(Assert.Single(error.Error.Content)).Text);
	}

	[Fact]
	public async Task StreamingSignatureDeltasMaterializeOnceAndMatchConcat()
	{
		var signature = new string('s', 700);
		var chunks = new[] { signature[..250], signature[250..500], signature[500..] };
		var body = new StringBuilder();
		body.Append("event: message_start\ndata: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_1\",\"model\":\"claude-sonnet-4-5\",\"usage\":{\"input_tokens\":1}}}\n\n");
		body.Append("event: content_block_start\ndata: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n");
		body.Append("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"think\"}}\n\n");
		foreach (var chunk in chunks)
		{
			body.Append("event: content_block_delta\ndata: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"")
				.Append(chunk).Append("\"}}\n\n");
		}

		body.Append("event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n");
		body.Append("event: message_delta\ndata: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":1}}\n\n");
		body.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");

		var handler = new FakeHttpHandler { Responder = _ => Sse(body.ToString()) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var stream = provider.Stream(
			Sonnet(),
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var _ in stream)
		{
		}

		var message = await stream.Result;
		var thinking = Assert.IsType<ThinkingContent>(Assert.Single(message.Content));
		Assert.Equal("think", thinking.Thinking);
		Assert.Equal(signature, thinking.ThinkingSignature);
		Assert.True(thinking.TryGetSignatureUtf8(out var utf8));
		Assert.Equal(signature, Encoding.UTF8.GetString(utf8));
	}

	[Fact]
	public async Task ReplaysLargeDeferredSignatureAndRedactedData()
	{
		var model = Sonnet();
		var signature = new string('S', 700);
		var redacted = new string('R', 700);
		var handler = new FakeHttpHandler { Responder = _ => Sse(StreamBody) };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var context = new Context
		{
			Messages =
			[
				new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 },
				new AssistantMessage
				{
					Api = model.Api,
					Provider = model.Provider,
					Model = model.Id,
					Content =
					[
						new ThinkingContent { Thinking = "reason", ThinkingSignature = signature },
						new ThinkingContent { ThinkingSignature = redacted, Redacted = true },
					],
					Timestamp = 2,
				},
				new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 3 },
			],
		};

		var stream = provider.Stream(model, context, new StreamOptions { ApiKey = "test-key", ThinkingLevel = ThinkingLevels.High });
		await foreach (var _ in stream)
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		var blocks = document.RootElement.GetProperty("messages")[1].GetProperty("content").EnumerateArray().ToList();
		Assert.Equal(2, blocks.Count);
		Assert.Equal(signature, blocks[0].GetProperty("signature").GetString());
		Assert.Equal(redacted, blocks[1].GetProperty("data").GetString());
	}

	[Theory]
	[InlineData("https://api.anthropic.com", "https://api.anthropic.com/v1/messages")]
	[InlineData("https://api.anthropic.com/v1", "https://api.anthropic.com/v1/messages")]
	[InlineData("https://amr-link.open-design.ai/v1/", "https://amr-link.open-design.ai/v1/messages")]
	[InlineData("https://api.deepseek.com/anthropic", "https://api.deepseek.com/anthropic/v1/messages")]
	[InlineData("https://api.deepseek.com/anthropic/v1", "https://api.deepseek.com/anthropic/v1/messages")]
	public void AnthropicEndpointReusesTrailingV1(string baseUrl, string expected) =>
		Assert.Equal(expected, AnthropicProvider.MessagesEndpoint(baseUrl));
}

[Collection("process-environment")]
public sealed class AnthropicProviderProviderKeyTests : IDisposable
{
	private readonly string _agentDir = Path.Combine(Path.GetTempPath(), "piweft-anthropic-key-" + Guid.NewGuid().ToString("N")[..8]);
	private readonly string? _previousAgentDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
	private readonly string? _previousOpenRouter = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
	private readonly string? _previousAnthropic = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");

	public AnthropicProviderProviderKeyTests()
	{
		Directory.CreateDirectory(_agentDir);
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _agentDir);
		Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", "openrouter-key");
		Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable("PI_CODING_AGENT_DIR", _previousAgentDir);
		Environment.SetEnvironmentVariable("OPENROUTER_API_KEY", _previousOpenRouter);
		Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", _previousAnthropic);
		Directory.Delete(_agentDir, recursive: true);
	}

	[Fact]
	public async Task AnthropicCompatibleProviderResolvesItsOwnStoredKey()
	{
		var handler = new FakeHttpHandler { Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent("""
				event: message_start
				data: {"type":"message_start","message":{"id":"msg_1","model":"anthropic/claude","usage":{"input_tokens":1,"output_tokens":0}}}
				event: message_stop
				data: {"type":"message_stop"}
				""", Encoding.UTF8, "text/event-stream"),
		} };
		var provider = new AnthropicProvider(new HttpClient(handler));
		var model = new Model
		{
			Id = "anthropic/claude",
			Provider = "openrouter",
			Api = AnthropicProvider.ApiId,
			BaseUrl = "https://openrouter.ai/api",
		};

		var stream = provider.Stream(
			model,
			new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
			new StreamOptions());
		await foreach (var _ in stream)
		{
		}

		Assert.Equal("openrouter-key", handler.LastRequest!.Headers.GetValues("x-api-key").Single());
	}
}

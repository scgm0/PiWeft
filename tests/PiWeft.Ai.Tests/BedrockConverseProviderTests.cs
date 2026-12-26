using System.Net;
using System.Text;
using System.Text.Json;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Bedrock;
using Xunit;

namespace PiWeft.Ai.Tests;

[Collection("process-environment")]
public class BedrockConverseProviderTests
{
	private static Model Model(string id = "anthropic.claude-sonnet-4-5-v1:0") => new()
	{
		Id = id,
		Provider = "amazon-bedrock",
		Api = BedrockConverseProvider.ApiId,
		BaseUrl = "https://bedrock-runtime.us-east-1.amazonaws.com",
		Reasoning = true,
		ContextWindow = 200_000,
		MaxTokens = 8192,
		Cost = new ModelCost { Input = 3, Output = 15, CacheRead = 0.3, CacheWrite = 3.75 },
	};

	private static byte[] Event(string eventType, string payload) =>
		AwsEventStream.Encode(
			new Dictionary<string, string> { [":event-type"] = eventType, [":message-type"] = "event" },
			Encoding.UTF8.GetBytes(payload));

	private static byte[] Exception(string code, string message) =>
		AwsEventStream.Encode(
			new Dictionary<string, string>
			{
				[":message-type"] = "exception",
				[":exception-type"] = code,
				[":error-code"] = code,
				[":error-message"] = message,
				[":content-type"] = "application/json",
			},
			Encoding.UTF8.GetBytes($"{{\"message\":\"{message}\"}}"));

	private static HttpResponseMessage BinaryStream(byte[] frame) => new(HttpStatusCode.OK)
	{
		Content = new ByteArrayContent(frame),
	};

	private static readonly byte[] StreamFrame = Combine(
		Event("messageStart", """{"role":"assistant"}"""),
		Event("contentBlockStart", """{"contentBlockIndex":0,"start":{}}"""),
		Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":"Hello"}}"""),
		Event("contentBlockDelta", """{"contentBlockIndex":0,"delta":{"text":" world"}}"""),
		Event("contentBlockStop", """{"contentBlockIndex":0}"""),
		Event("contentBlockStart", """{"contentBlockIndex":1,"start":{"toolUse":{"toolUseId":"toolu_1","name":"read"}}}"""),
		Event("contentBlockDelta", """{"contentBlockIndex":1,"delta":{"toolUse":{"input":"{\"path\":"}}}"""),
		Event("contentBlockDelta", """{"contentBlockIndex":1,"delta":{"toolUse":{"input":"\"a.txt\"}"}}}"""),
		Event("contentBlockStop", """{"contentBlockIndex":1}"""),
		Event("messageStop", """{"stopReason":"tool_use"}"""),
		Event(
			"metadata",
			"""{"usage":{"inputTokens":12,"outputTokens":7,"cacheReadInputTokens":4,"cacheWriteInputTokens":2}}"""));

	private static byte[] Combine(params byte[][] parts) => [.. parts.SelectMany(static part => part)];

	private static void WithCredentials(Action body)
	{
		var previousId = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
		var previousSecret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
		Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "AKIA_TEST");
		Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "secret");
		try
		{
			body();
		}
		finally
		{
			Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", previousId);
			Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", previousSecret);
		}
	}

	[Fact]
	public void UrlAndRegionComeFromTheModel()
	{
		var model = Model();

		Assert.Equal(
			"https://bedrock-runtime.us-east-1.amazonaws.com/model/anthropic.claude-sonnet-4-5-v1%3A0/converse-stream",
			BedrockConverseProvider.BuildUrl(model));
		Assert.Equal("us-east-1", BedrockConverseProvider.ResolveRegion(model));

		var european = model with { BaseUrl = "https://bedrock-runtime.eu-central-1.amazonaws.com" };
		Assert.Equal("eu-central-1", BedrockConverseProvider.ResolveRegion(european));
	}

	[Fact]
	public async Task StreamsTextAndToolCallFromTheBinaryEventStream()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<string>();
			await foreach (var @event in stream)
			{
				events.Add(@event switch
				{
					StartEvent => "start",
					TextStartEvent => "text_start",
					TextDeltaEvent d => $"text_delta:{d.Delta}",
					TextEndEvent e => $"text_end:{e.Content}",
					ToolCallStartEvent => "toolcall_start",
					ToolCallDeltaEvent d => $"toolcall_delta:{d.Delta}",
					ToolCallEndEvent e => $"toolcall_end:{e.ToolCall.Name}",
					DoneEvent d => $"done:{d.Reason}",
					ErrorEvent e => $"error:{e.Error.ErrorMessage}",
					_ => "other",
				});
			}

			Assert.Equal("start", events[0]);
			Assert.Contains("text_delta:Hello", events);
			Assert.Contains("text_end:Hello world", events);
			Assert.Contains("toolcall_end:read", events);
			Assert.Equal("done:ToolUse", events[^1]);

			var message = await stream.Result;
			Assert.Equal("anthropic.claude-sonnet-4-5-v1:0", message.Model);
			Assert.Equal(StopReason.ToolUse, message.StopReason);
			Assert.Equal("tool_use", message.RawStopReason);

			var call = Assert.IsType<ToolCall>(message.Content[1]);
			Assert.Equal("toolu_1", call.Id);
			Assert.Equal("a.txt", call.Arguments["path"]!.GetValue<string>());

			Assert.Equal(12, message.Usage.Input);
			Assert.Equal(7, message.Usage.Output);
			Assert.Equal(4, message.Usage.CacheRead);
			Assert.Equal(2, message.Usage.CacheWrite);
			Assert.Equal(25, message.Usage.TotalTokens);
			Assert.True(message.Usage.Cost.Total > 0);
		});
	}

	[Fact]
	public async Task MergesAReminderIntoThePrecedingToolResultMessage()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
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
					// 不支持中段 system 的模型把章节折成提醒消息，Converse 里它必须并进同一条 user。
					new SystemMessage
					{
						Sections = new Dictionary<string, string?> { ["plan_mode"] = "PLAN" },
						Timestamp = 4,
					},
				],
			};

			var stream = provider.Stream(Model(), context, new StreamOptions { MaxTokens = 512 });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var messages = document.RootElement.GetProperty("messages");
			// user/assistant 严格交替：提醒没有新开一条 user。
			Assert.Equal(3, messages.GetArrayLength());
			Assert.Equal("user", messages[0].GetProperty("role").GetString());
			Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
			Assert.Equal("user", messages[2].GetProperty("role").GetString());
			var blocks = messages[2].GetProperty("content");
			Assert.Equal("toolu_9", blocks[0].GetProperty("toolResult").GetProperty("toolUseId").GetString());
			// 提醒跟在工具结果后面，与它共处一条 user 消息。
			var reminder = Assert.Single(
				blocks.EnumerateArray(),
				static block => block.TryGetProperty("text", out _));
			Assert.StartsWith("<system-reminder>", reminder.GetProperty("text").GetString(), StringComparison.Ordinal);
			Assert.Contains("PLAN", reminder.GetProperty("text").GetString(), StringComparison.Ordinal);
		});
	}

	[Fact]
	public async Task SignsTheRequestWithSigV4()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			await foreach (var _ in stream)
			{
			}

			var request = handler.LastRequest!;
			var authorization = request.Headers.GetValues("authorization").Single();

			Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIA_TEST/", authorization);
			Assert.Contains("/us-east-1/bedrock/aws4_request", authorization);
			Assert.Contains("SignedHeaders=", authorization);
			Assert.Contains("Signature=", authorization);
			Assert.Equal("application/vnd.amazon.eventstream", request.Headers.GetValues("accept").Single());
			Assert.NotNull(request.Headers.GetValues("x-amz-date").Single());
			Assert.Equal(
				AwsSignatureV4.Hex(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(handler.LastBody!))),
				request.Headers.GetValues("x-amz-content-sha256").Single());
		});
	}

	[Fact]
	public async Task SendsTheConverseRequestShape()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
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
				Tools = [new Tool { Name = "read", Description = "read a file", Parameters = new() { ["type"] = "object" } }],
			};

			var stream = provider.Stream(Model(), context, new StreamOptions { MaxTokens = 512, ThinkingLevel = ThinkingLevels.High });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var root = document.RootElement;

			Assert.Equal("be terse", root.GetProperty("system")[0].GetProperty("text").GetString());
			Assert.Equal(512, root.GetProperty("inferenceConfig").GetProperty("maxTokens").GetInt32());

			var messages = root.GetProperty("messages");
			Assert.Equal(3, messages.GetArrayLength());
			Assert.Equal("user", messages[0].GetProperty("role").GetString());
			Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
			Assert.Equal("toolu_9", messages[1].GetProperty("content")[0].GetProperty("toolUse").GetProperty("toolUseId").GetString());

			var toolResult = messages[2].GetProperty("content")[0].GetProperty("toolResult");
			Assert.Equal("toolu_9", toolResult.GetProperty("toolUseId").GetString());
			Assert.Equal("success", toolResult.GetProperty("status").GetString());
			Assert.Equal("contents", toolResult.GetProperty("content")[0].GetProperty("text").GetString());

			var tool = root.GetProperty("toolConfig").GetProperty("tools")[0].GetProperty("toolSpec");
			Assert.Equal("read", tool.GetProperty("name").GetString());
			Assert.True(tool.GetProperty("inputSchema").TryGetProperty("json", out _));

			// Anthropic models on Bedrock take thinking through the model-specific extension fields.
			Assert.Equal(
				16384,
				root.GetProperty("additionalModelRequestFields").GetProperty("thinking").GetProperty("budget_tokens").GetInt32());
		});
	}

	[Fact]
	public async Task UnknownStopReasonBecomesRetryableError()
	{
		// pi 1.8：Bedrock 的未知停止原因不能当正常结束。
		var handler = new FakeHttpHandler
		{
			Responder = _ => BinaryStream(Combine(
				Event("messageStart", """{"role":"assistant"}"""),
				Event("messageStop", """{"stopReason":"some_new_reason"}"""))),
		};
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<AssistantMessageEvent>();
			await foreach (var @event in stream)
			{
				events.Add(@event);
			}

			var error = Assert.IsType<ErrorEvent>(events[^1]);
			Assert.Equal(StopReason.Error, error.Reason);
			Assert.Contains("Provider stopped with: some_new_reason", error.Error.ErrorMessage);
		});
	}

	[Fact]
	public async Task ModelContextWindowExceededBecomesLength()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => BinaryStream(Combine(
				Event("messageStart", """{"role":"assistant"}"""),
				Event("messageStop", """{"stopReason":"model_context_window_exceeded"}"""))),
		};
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<AssistantMessageEvent>();
			await foreach (var @event in stream)
			{
				events.Add(@event);
			}

			var done = Assert.IsType<DoneEvent>(events[^1]);
			Assert.Equal(StopReason.Length, done.Reason);
		});
	}

	[Fact]
	public async Task StrictToolValidationRejectionIsRetriedAndDiagnosed()
	{
		var attempts = 0;
		var handler = new FakeHttpHandler
		{
			Responder = _ =>
			{
				attempts++;
				if (attempts == 1)
				{
					var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
					{
						Content = new StringContent(
							"{\"message\":\"Too many strict tools (20)\"}",
							Encoding.UTF8,
							"application/json"),
					};
					response.Headers.TryAddWithoutValidation("x-amzn-errortype", "ValidationException");
					return response;
				}

				return BinaryStream(StreamFrame);
			},
		};
		var provider = new BedrockConverseProvider(new HttpClient(handler));
		var model = Model() with { Compat = new System.Text.Json.Nodes.JsonObject { ["supportsStrictMode"] = true } };
		var tool = new Tool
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
			ConstrainedSampling = ConstrainedSampling.JsonSchema(),
		};
		var sessionId = "bedrock-strict-" + Guid.NewGuid().ToString("N");

		AssistantMessage? done = null;
		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				model,
				new Context
				{
					Messages = [new UserMessage { Content = MessageContent.FromText("hi") }],
					Tools = [tool],
				},
				new StreamOptions { SessionId = sessionId });

			await foreach (var @event in stream)
			{
				if (@event is DoneEvent ok) done = ok.Partial;
			}
		});

		Assert.Equal(2, attempts);
		using var first = JsonDocument.Parse(handler.Bodies[0]);
		using var second = JsonDocument.Parse(handler.Bodies[1]);
		Assert.True(first.RootElement.GetProperty("toolConfig").GetProperty("tools")[0]
			.GetProperty("toolSpec").GetProperty("strict").GetBoolean());
		Assert.False(second.RootElement.GetProperty("toolConfig").GetProperty("tools")[0]
			.GetProperty("toolSpec").TryGetProperty("strict", out _));
		var diagnostic = Assert.Single(done!.Diagnostics!);
		Assert.Equal("bedrock_strict_tools_fallback", diagnostic.Type);
		Assert.Equal("strict_tool_limits_exceeded", diagnostic.Details?["reason"]?.GetValue<string>());
		Assert.Equal("Too many strict tools (20)", diagnostic.Error?["message"]?.GetValue<string>());
	}

	[Fact]
	public async Task ServiceExceptionsBecomeErrorEvents()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(Combine(
			Event("messageStart", """{"role":"assistant"}"""),
			Exception("ValidationException", "bad request"))) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<AssistantMessageEvent>();
			await foreach (var @event in stream)
			{
				events.Add(@event);
			}

			var error = Assert.IsType<ErrorEvent>(events[^1]);
			Assert.Equal(StopReason.Error, error.Reason);
			Assert.Contains("bad request", error.Error.ErrorMessage);
		});
	}

	[Fact]
	public async Task MissingCredentialsFailBeforeAnyRequest()
	{
		var handler = new FakeHttpHandler();
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		var previousId = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
		var previousSecret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
		Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", null);
		Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
		try
		{
			var stream = provider.Stream(
				Model(),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi") }] },
				new StreamOptions());

			var events = new List<AssistantMessageEvent>();
			await foreach (var @event in stream)
			{
				events.Add(@event);
			}

			var error = Assert.IsType<ErrorEvent>(events[^1]);
			Assert.Contains("AWS_ACCESS_KEY_ID", error.Error.ErrorMessage);
			Assert.Null(handler.LastRequest);
		}
		finally
		{
			Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", previousId);
			Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", previousSecret);
		}
	}

	[Fact]
	public void ThinkingBudgetOnlyAppliesToAnthropicModels()
	{
		Assert.Equal(16384, BedrockConverseProvider.ResolveThinkingBudget(Model(), new StreamOptions { ThinkingLevel = ThinkingLevels.High }));
		Assert.Null(BedrockConverseProvider.ResolveThinkingBudget(Model(), new StreamOptions { ThinkingLevel = ThinkingLevels.Off }));
		Assert.Null(BedrockConverseProvider.ResolveThinkingBudget(
			Model("amazon.nova-2-lite-v1:0"),
			new StreamOptions { ThinkingLevel = ThinkingLevels.High }));
	}

	[Fact]
	public async Task WritesToolResultImagesInsideOneToolResultBlock()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var context = new Context
			{
				Messages =
				[
					new UserMessage { Content = MessageContent.FromText("读图"), Timestamp = 1 },
					new AssistantMessage
					{
						Content = [new ToolCall { Id = "toolu_1", Name = "read", Arguments = new() { ["path"] = "a.png" } }],
						Timestamp = 2,
					},
					new ToolResultMessage
					{
						ToolCallId = "toolu_1",
						ToolName = "read",
						Content =
						[
							new TextContent { Text = "Read image file [image/png]" },
							new ImageContent { Data = "AAAA", MimeType = "image/png" },
						],
						Timestamp = 3,
					},
				],
			};

			var stream = provider.Stream(
				Model() with { Input = ["text", "image"] },
				context,
				new StreamOptions { MaxTokens = 512, CacheRetention = CacheRetentions.None });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var blocks = document.RootElement.GetProperty("messages")[2].GetProperty("content");
			// 一个 toolUseId 只能对应一个 toolResult 块，文本与图片在它的 content 数组里。
			Assert.Equal(1, blocks.GetArrayLength());
			var content = blocks[0].GetProperty("toolResult").GetProperty("content");
			Assert.Equal(2, content.GetArrayLength());
			Assert.Equal("Read image file [image/png]", content[0].GetProperty("text").GetString());
			var image = content[1].GetProperty("image");
			Assert.Equal("png", image.GetProperty("format").GetString());
			Assert.Equal("AAAA", image.GetProperty("source").GetProperty("bytes").GetString());
		});
	}

	[Fact]
	public async Task MovesErrorToolResultImagesAfterTheToolResultsForClaude()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var context = new Context
			{
				Messages =
				[
					new UserMessage { Content = MessageContent.FromText("读图"), Timestamp = 1 },
					new AssistantMessage
					{
						Content = [new ToolCall { Id = "toolu_1", Name = "read", Arguments = new() { ["path"] = "a.png" } }],
						Timestamp = 2,
					},
					new ToolResultMessage
					{
						ToolCallId = "toolu_1",
						ToolName = "read",
						IsError = true,
						Content =
						[
							new TextContent { Text = "decode failed" },
							new ImageContent { Data = "AAAA", MimeType = "image/png" },
						],
						Timestamp = 3,
					},
				],
			};

			var stream = provider.Stream(
				Model() with { Input = ["text", "image"] },
				context,
				new StreamOptions { MaxTokens = 512, CacheRetention = CacheRetentions.None });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var blocks = document.RootElement.GetProperty("messages")[2].GetProperty("content");
			Assert.Equal(3, blocks.GetArrayLength());
			var toolResult = blocks[0].GetProperty("toolResult");
			Assert.Equal("error", toolResult.GetProperty("status").GetString());
			Assert.Equal(
				"(image attached after the tool results)",
				toolResult.GetProperty("content")[1].GetProperty("text").GetString());
			Assert.StartsWith("Images from the error result of tool call toolu_1", blocks[1].GetProperty("text").GetString());
			Assert.Equal("AAAA", blocks[2].GetProperty("image").GetProperty("source").GetProperty("bytes").GetString());
		});
	}

	[Fact]
	public async Task AddsCachePointToTheLastUserTurnForCacheableClaude()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var context = new Context
			{
				Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }],
			};

			var stream = provider.Stream(
				Model(),
				context,
				new StreamOptions { MaxTokens = 512, CacheRetention = CacheRetentions.Long });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var content = document.RootElement.GetProperty("messages")[0].GetProperty("content");
			var cachePoint = content[content.GetArrayLength() - 1].GetProperty("cachePoint");
			Assert.Equal("default", cachePoint.GetProperty("type").GetString());
			Assert.Equal("1h", cachePoint.GetProperty("ttl").GetString());
		});
	}

	[Fact]
	public async Task OmitsCachePointForModelsWithoutPromptCaching()
	{
		var handler = new FakeHttpHandler { Responder = _ => BinaryStream(StreamFrame) };
		var provider = new BedrockConverseProvider(new HttpClient(handler));

		await WithCredentialsAsync(async () =>
		{
			var stream = provider.Stream(
				Model("meta.llama-4-70b-v1:0"),
				new Context { Messages = [new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 1 }] },
				new StreamOptions { MaxTokens = 512 });
			await foreach (var _ in stream)
			{
			}

			using var document = JsonDocument.Parse(handler.LastBody!);
			var content = document.RootElement.GetProperty("messages")[0].GetProperty("content");
			Assert.Equal(1, content.GetArrayLength());
		});
	}

	private static async Task WithCredentialsAsync(Func<Task> body)
	{
		var previousId = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
		var previousSecret = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
		Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "AKIA_TEST");
		Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "secret");
		try
		{
			await body();
		}
		finally
		{
			Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", previousId);
			Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", previousSecret);
		}
	}
}

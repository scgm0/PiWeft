using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 只支持 tool search 的 Responses 端点：工具声明写成一对已完成的
/// tool_search_call / tool_search_output 输入项，请求级列表放折叠后的集合。
public class ResponsesToolSearchTests
{
	private const string Body = """
		event: response.created
		data: {"type":"response.created","response":{"id":"resp_1","model":"gpt-5","status":"in_progress"}}

		event: response.output_text.delta
		data: {"type":"response.output_text.delta","output_index":0,"content_index":0,"delta":"ok"}

		event: response.completed
		data: {"type":"response.completed","response":{"id":"resp_1","model":"gpt-5","status":"completed","usage":{"input_tokens":10,"output_tokens":1}}}


		""";

	private static HttpResponseMessage Sse() => new(HttpStatusCode.OK)
	{
		Content = new StringContent(Body, Encoding.UTF8, "text/event-stream"),
	};

	private static Model Gpt() => new()
	{
		Id = "gpt-5",
		Provider = "openai",
		Api = OpenAiResponsesProvider.ApiId,
		BaseUrl = "https://api.openai.com/v1",
		Reasoning = true,
		ContextWindow = 400_000,
		MaxTokens = 128_000,
		Compat = new JsonObject
		{
			["supportsMidConvoSystemMessages"] = true,
			["supportsToolSearch"] = true,
		},
	};

	private static Tool Tool(string name) => new()
	{
		Name = name,
		Description = $"Use {name}.",
		Parameters = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
	};

	private static Context Context() => new()
	{
		Tools = [Tool("read"), Tool("write")],
		Messages =
		[
			new SystemMessage { Content = MessageContent.FromText("BASE"), ToolsAdded = [Tool("read")], Timestamp = 1 },
			new UserMessage { Content = MessageContent.FromText("hi"), Timestamp = 2 },
			new SystemMessage { Content = MessageContent.Empty, ToolsAdded = [Tool("write")], Timestamp = 3 },
			new UserMessage { Content = MessageContent.FromText("next"), Timestamp = 4 },
		],
	};

	private static async Task<JsonElement> RunAsync(Model model, Context context)
	{
		var handler = new FakeHttpHandler { Responder = _ => Sse() };
		var provider = new OpenAiResponsesProvider(new HttpClient(handler));
		await foreach (var _ in provider.Stream(model, context, new StreamOptions { ApiKey = "test-key" }))
		{
		}

		using var document = JsonDocument.Parse(handler.LastBody!);
		return document.RootElement.Clone();
	}

	[Fact]
	public async Task DeclaresToolsAsSyntheticToolSearches()
	{
		var root = await RunAsync(Gpt(), Context());

		// 请求级列表只留折叠范围内（首条 system）的工具：后面靠 tool_search 项追加。
		var requestTools = root.GetProperty("tools").EnumerateArray()
			.Select(static tool => tool.GetProperty("name").GetString())
			.ToList();
		Assert.Equal(["read"], requestTools);

		var calls = root.GetProperty("input").EnumerateArray()
			.Where(static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "tool_search_call")
			.ToList();
		Assert.Equal(2, calls.Count);
		Assert.All(calls, static item =>
		{
			Assert.Equal("client", item.GetProperty("execution").GetString());
			Assert.Equal("completed", item.GetProperty("status").GetString());
			Assert.StartsWith("pi_tool_load_", item.GetProperty("call_id").GetString(), StringComparison.Ordinal);
		});

		// 第一对声明 read（limit 1），第二对声明 write；call_id 成对，声明里带 defer_loading。
		var first = calls[0];
		Assert.Equal("read", first.GetProperty("arguments").GetProperty("query").GetString());
		Assert.Equal(1, first.GetProperty("arguments").GetProperty("limit").GetInt32());
		Assert.Equal("write", calls[1].GetProperty("arguments").GetProperty("query").GetString());

		var outputs = root.GetProperty("input").EnumerateArray()
			.Where(static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "tool_search_output")
			.ToList();
		Assert.Equal(2, outputs.Count);
		Assert.Equal(first.GetProperty("call_id").GetString(), outputs[0].GetProperty("call_id").GetString());
		Assert.Equal(calls[1].GetProperty("call_id").GetString(), outputs[1].GetProperty("call_id").GetString());
		Assert.Equal("read", outputs[0].GetProperty("tools")[0].GetProperty("name").GetString());
		Assert.True(outputs[0].GetProperty("tools")[0].GetProperty("defer_loading").GetBoolean());
		Assert.Equal("write", outputs[1].GetProperty("tools")[0].GetProperty("name").GetString());
	}

	[Fact]
	public async Task SameSystemIndexProducesTheSameCallId()
	{
		var first = await RunAsync(Gpt(), Context());
		var second = await RunAsync(Gpt(), Context());

		static List<string?> CallIds(JsonElement root) => root.GetProperty("input").EnumerateArray()
			.Where(static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "tool_search_call")
			.Select(static item => item.GetProperty("call_id").GetString())
			.ToList();

		// call_id 进请求前缀：同一条历史重发必须得到同一个值，否则缓存每轮失效。
		Assert.Equal(CallIds(first), CallIds(second));
	}

	[Fact]
	public async Task AdditionalToolsTakesPrecedenceOverToolSearch()
	{
		var model = Gpt() with
		{
			Compat = new JsonObject
			{
				["supportsMidConvoSystemMessages"] = true,
				["supportsToolSearch"] = true,
				["supportsAdditionalTools"] = true,
			},
		};

		var root = await RunAsync(model, Context());

		Assert.DoesNotContain(
			root.GetProperty("input").EnumerateArray(),
			static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) &&
				type.GetString() is "tool_search_call" or "tool_search_output");
		Assert.Contains(
			root.GetProperty("input").EnumerateArray(),
			static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "additional_tools");
	}
}

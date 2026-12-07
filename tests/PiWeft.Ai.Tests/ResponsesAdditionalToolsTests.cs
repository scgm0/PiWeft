using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

/// 支持 additional_tools 的 Responses 端点：工具声明全部放进 input，
/// 请求级列表留空，工具增删只追加输入项。首条 system 与历史前缀都不动。
public class ResponsesAdditionalToolsTests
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
			["supportsAdditionalTools"] = true,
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
	public async Task DeclaresEveryToolAsAnAdditionalToolsItem()
	{
		var root = await RunAsync(Gpt(), Context());

		// 请求级工具列表留空，工具全在 input 里声明。
		Assert.False(root.TryGetProperty("tools", out _));
		Assert.Equal("BASE", root.GetProperty("instructions").GetString());

		var declared = root.GetProperty("input").EnumerateArray()
			.Where(static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "additional_tools")
			.Select(static item => item.GetProperty("tools")[0].GetProperty("name").GetString())
			.ToList();
		Assert.Equal(["read", "write"], declared);
	}

	[Fact]
	public async Task KeepsTheRequestLevelListWithoutAdditionalTools()
	{
		var model = Gpt() with
		{
			Compat = new JsonObject { ["supportsMidConvoSystemMessages"] = true },
		};
		var root = await RunAsync(model, Context());

		// 没有 supportsAdditionalTools：工具照旧发在请求级列表里，input 不写 additional_tools。
		Assert.Equal(
			["read", "write"],
			root.GetProperty("tools").EnumerateArray().Select(static tool => tool.GetProperty("name").GetString()!).ToList());
		Assert.DoesNotContain(
			root.GetProperty("input").EnumerateArray(),
			static item => item.ValueKind == JsonValueKind.Object &&
				item.TryGetProperty("type", out var type) && type.GetString() == "additional_tools");
	}
}

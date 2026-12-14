using System.Net;
using System.Text;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class RemoteModelCatalogTests
{
	private sealed class StubHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses) : HttpMessageHandler
	{
		private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new(responses);

		public List<HttpRequestMessage> Requests { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Requests.Add(request);
			if (_responses.Count == 0) throw new InvalidOperationException($"unexpected request: {request.RequestUri}");
			return Task.FromResult(_responses.Dequeue()(request));
		}
	}

	private static Func<HttpRequestMessage, HttpResponseMessage> Json(HttpStatusCode status, string body) => _ =>
		new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

	private static Func<HttpRequestMessage, HttpResponseMessage> Html(string body) => _ =>
		new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/html") };

	private static Func<HttpRequestMessage, HttpResponseMessage> Oversized() => _ =>
	{
		var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
		response.Content.Headers.ContentLength = RemoteModelCatalog.MaxResponseBytes + 1;
		return response;
	};

	[Fact]
	public async Task OpenAiAddsVersionPathAndSuggestsIt()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-5"},{"id":"o4-mini"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com", "sk-test", handler);

		Assert.True(result.Ok);
		Assert.Equal(["gpt-5", "o4-mini"], result.Models.Select(static model => model.Id));
		Assert.Equal("https://api.example.com/v1/models", Assert.Single(handler.Requests).RequestUri!.ToString());
		Assert.Equal("https://api.example.com/v1", result.SuggestedBaseUrl);
		Assert.Equal("Bearer sk-test", handler.Requests[0].Headers.GetValues("authorization").Single());
	}

	[Fact]
	public async Task OpenAiKeepsVersionedBaseUrlAndFallsBackToBareModels()
	{
		var handler = new StubHandler(
			Json(HttpStatusCode.NotFound, """{"error":"not found"}"""),
			Json(HttpStatusCode.OK, """{"data":[{"id":"local"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://gateway.test/proxy", "sk-test", handler);

		Assert.True(result.Ok);
		Assert.Equal(
			["https://gateway.test/proxy/v1/models", "https://gateway.test/proxy/models"],
			handler.Requests.Select(static request => request.RequestUri!.ToString()));
		Assert.Null(result.SuggestedBaseUrl);
	}

	[Fact]
	public async Task OpenAiDoesNotTryTheSameUrlTwice()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"gpt-5"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com/v1", "sk-test", handler);

		Assert.True(result.Ok);
		Assert.Equal("https://api.example.com/v1/models", Assert.Single(handler.Requests).RequestUri!.ToString());
		Assert.Null(result.SuggestedBaseUrl);
	}

	[Fact]
	public async Task AnthropicDoesNotDoubleVersionPath()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"claude-sonnet-4-5"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic", "https://api.anthropic.com/v1", "sk-ant-abc", handler);

		Assert.True(result.Ok);
		Assert.Equal(["claude-sonnet-4-5"], result.Models.Select(static model => model.Id));
		Assert.Equal("https://api.anthropic.com/v1/models?limit=1000", Assert.Single(handler.Requests).RequestUri!.ToString());
		Assert.Equal("sk-ant-abc", handler.Requests[0].Headers.GetValues("x-api-key").Single());
		Assert.Equal("2023-06-01", handler.Requests[0].Headers.GetValues("anthropic-version").Single());
		Assert.Null(result.SuggestedBaseUrl);
	}

	[Fact]
	public async Task AnthropicFallsBackToBareModelsPath()
	{
		var handler = new StubHandler(
			Json(HttpStatusCode.NotFound, "{}"),
			Json(HttpStatusCode.OK, """{"data":[{"id":"claude-opus-5-5"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic-messages", "https://proxy.test", "sk-ant-oat-token", handler);

		Assert.True(result.Ok);
		Assert.Equal(
			["https://proxy.test/v1/models?limit=1000", "https://proxy.test/models"],
			handler.Requests.Select(static request => request.RequestUri!.ToString()));
		Assert.Equal("Bearer sk-ant-oat-token", handler.Requests[0].Headers.GetValues("authorization").Single());
		Assert.Equal("cli", handler.Requests[0].Headers.GetValues("x-app").Single());
		Assert.Contains("oauth-2025-04-20", handler.Requests[0].Headers.GetValues("anthropic-beta").Single());
	}

	[Fact]
	public async Task GoogleUsesVersionedModelsPathAndReportsMetadata()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK,
			"""{"models":[{"name":"models/gemini-3-pro","displayName":"Gemini 3 Pro","inputTokenLimit":1048576,"outputTokenLimit":65536,"reasoning":true,"input":["text","image"]}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("google-generative-ai", "https://generativelanguage.googleapis.com", "key", handler);

		Assert.True(result.Ok);
		var model = Assert.Single(result.Models);
		Assert.Equal("gemini-3-pro", model.Id);
		Assert.Equal("Gemini 3 Pro", model.Name);
		Assert.Equal(1048576, model.ContextWindow);
		Assert.Equal(65536, model.MaxTokens);
		Assert.True(model.Reasoning);
		Assert.Equal(["text", "image"], model.Input);
		Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000", Assert.Single(handler.Requests).RequestUri!.ToString());
		Assert.Equal("https://generativelanguage.googleapis.com/v1beta", result.SuggestedBaseUrl);
		Assert.Equal("key", handler.Requests[0].Headers.GetValues("x-goog-api-key").Single());
	}

	[Fact]
	public async Task GoogleFollowsNextPageToken()
	{
		var handler = new StubHandler(
			Json(HttpStatusCode.OK,
				"""{"models":[{"name":"models/gemini-a","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"page-2"}"""),
			Json(HttpStatusCode.OK,
				"""{"models":[{"name":"models/gemini-b","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"page-3"}"""),
			Json(HttpStatusCode.OK,
				"""{"models":[{"name":"models/gemini-c","supportedGenerationMethods":["generateContent"]}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("google-generative-ai", "https://g.test", "key", handler);

		Assert.True(result.Ok);
		Assert.Equal(["gemini-a", "gemini-b", "gemini-c"], result.Models.Select(static model => model.Id));
		Assert.Equal(
			[
				"https://g.test/v1beta/models?pageSize=1000",
				"https://g.test/v1beta/models?pageSize=1000&pageToken=page-2",
				"https://g.test/v1beta/models?pageSize=1000&pageToken=page-3",
			],
			handler.Requests.Select(static request => request.RequestUri!.ToString()));
		Assert.Equal("https://g.test/v1beta", result.SuggestedBaseUrl);
	}

	[Fact]
	public async Task AnthropicFollowsAfterIdCursor()
	{
		var handler = new StubHandler(
			Json(HttpStatusCode.OK, """{"data":[{"id":"claude-a"}],"has_more":true,"last_id":"claude-a"}"""),
			Json(HttpStatusCode.OK, """{"data":[{"id":"claude-b"}],"has_more":true,"last_id":"claude-b"}"""),
			Json(HttpStatusCode.OK, """{"data":[{"id":"claude-c"}],"has_more":false}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic-messages", "https://api.anthropic.com", "key", handler);

		Assert.True(result.Ok);
		Assert.Equal(["claude-a", "claude-b", "claude-c"], result.Models.Select(static model => model.Id));
		Assert.Equal(
			[
				"https://api.anthropic.com/v1/models?limit=1000",
				"https://api.anthropic.com/v1/models?limit=1000&after_id=claude-a",
				"https://api.anthropic.com/v1/models?limit=1000&after_id=claude-b",
			],
			handler.Requests.Select(static request => request.RequestUri!.ToString()));
	}

	[Fact]
	public async Task PagingStopsAtPageLimit()
	{
		var responses = new List<Func<HttpRequestMessage, HttpResponseMessage>>();
		for (var page = 0; page < RemoteModelCatalog.MaxPages; page++)
		{
			responses.Add(Json(HttpStatusCode.OK,
				$$"""{"models":[{"name":"m{{page}}","supportedGenerationMethods":["generateContent"]}],"nextPageToken":"c{{page}}"}"""));
		}

		var handler = new StubHandler([.. responses]);
		var result = await RemoteModelCatalog.FetchAsync("google-generative-ai", "https://g.test", "key", handler);

		Assert.False(result.Ok);
		Assert.Contains($"{RemoteModelCatalog.MaxPages} 页上限", result.Error);
		Assert.Empty(result.Models);
		Assert.Equal(RemoteModelCatalog.MaxPages, handler.Requests.Count);
	}

	[Fact]
	public async Task MalformedPagingMarkerFailsInsteadOfLooping()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[],"has_more":"yes"}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic-messages", "https://api.anthropic.com", "key", handler);

		Assert.False(result.Ok);
		Assert.Contains("分页标记无效", result.Error);
		Assert.Single(handler.Requests);
	}

	[Fact]
	public async Task RepeatedPageCursorFailsWithoutPartialList()
	{
		var handler = new StubHandler(
			Json(HttpStatusCode.OK, """{"data":[{"id":"a"}],"has_more":true,"last_id":"a"}"""),
			Json(HttpStatusCode.OK, """{"data":[{"id":"b"}],"has_more":true,"last_id":"a"}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic-messages", "https://api.anthropic.com", "key", handler);

		Assert.False(result.Ok);
		Assert.Contains("游标", result.Error);
		Assert.Empty(result.Models);
		Assert.Equal(2, handler.Requests.Count);
	}

	[Fact]
	public async Task AnthropicAuthHeaderAddsBearerAlongsideApiKey()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"claude"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync(
			"anthropic-messages", "https://proxy.test/v1", "key", handler, authHeader: true);

		Assert.True(result.Ok);
		Assert.Equal("Bearer key", handler.Requests[0].Headers.GetValues("authorization").Single());
		Assert.Equal("key", handler.Requests[0].Headers.GetValues("x-api-key").Single());
	}

	[Fact]
	public async Task MistralAddsVersionPathAndSuggestsIt()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"mistral-large"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("mistral-conversations", "https://api.mistral.ai", "key", handler);

		Assert.True(result.Ok);
		Assert.Equal("https://api.mistral.ai/v1/models", Assert.Single(handler.Requests).RequestUri!.ToString());
		Assert.Equal("https://api.mistral.ai/v1", result.SuggestedBaseUrl);
	}

	[Fact]
	public async Task AnthropicSendsVersionHeaderWithoutKey()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"claude"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("anthropic-messages", "https://proxy.test/v1", null, handler);

		Assert.True(result.Ok);
		Assert.Equal("2023-06-01", handler.Requests[0].Headers.GetValues("anthropic-version").Single());
	}

	[Fact]
	public async Task GoogleDropsModelsWithoutGenerateContent()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK,
			"""{"models":[{"name":"models/gemini-3-pro","supportedGenerationMethods":["generateContent"]},{"name":"models/embedding-001","supportedGenerationMethods":["embedContent"]},{"name":"models/no-methods"}]}"""));

		var result = await RemoteModelCatalog.FetchAsync("google-generative-ai", "https://generativelanguage.googleapis.com/v1beta", "key", handler);

		Assert.True(result.Ok);
		Assert.Equal(["gemini-3-pro", "no-methods"], result.Models.Select(static model => model.Id));
	}

	[Fact]
	public async Task ProviderHeadersOverrideDefaults()
	{
		var handler = new StubHandler(Json(HttpStatusCode.OK, """{"data":[{"id":"m"}]}"""));
		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["user-agent"] = "gateway/1.0",
			["x-gateway-token"] = "abc",
		};

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com/v1", "sk-test", handler, headers);

		Assert.True(result.Ok);
		var request = Assert.Single(handler.Requests);
		Assert.Equal("gateway/1.0", request.Headers.GetValues("user-agent").Single());
		Assert.Equal("abc", request.Headers.GetValues("x-gateway-token").Single());
		Assert.Equal("Bearer sk-test", request.Headers.GetValues("authorization").Single());
	}

	[Fact]
	public void ParseKeepsReportedMetadataAndDropsImplausibleValues()
	{
		const string body = """
			{"data":[
				{"id":"b","context_window":200000,"max_output_tokens":32763840008,"reasoning":true,
				 "input":["text","image","audio"],"thinkingLevelMap":{"low":"low","medium":null,"bogus":"x"}},
				{"id":"a","context_length":"128000","max_tokens":4096},
				{"id":"b","context_window":1},
				{"display_name":"No Id"}
			]}
			""";

		var models = RemoteModelCatalog.Parse(body, "openai-completions");

		Assert.Equal(["a", "b"], models.Select(static model => model.Id));
		var a = models[0];
		Assert.Null(a.ContextWindow);
		Assert.Equal(4096, a.MaxTokens);
		var b = models[1];
		Assert.Equal(200000, b.ContextWindow);
		Assert.Null(b.MaxTokens);
		Assert.True(b.Reasoning);
		Assert.Equal(["text", "image"], b.Input);
		Assert.Equal("low", b.ThinkingLevelMap!["low"]);
		Assert.Null(b.ThinkingLevelMap["medium"]);
		Assert.False(b.ThinkingLevelMap.ContainsKey("bogus"));
	}

	[Fact]
	public void ParseReadsModelsMapAndCapacityAliases()
	{
		const string body = """
			{"models":{
				"alias":{"id":"canonical","name":"Alias","limit":{"context":200000,"output":16000}},
				"meta":"not a model",
				"second":{"max_completion_tokens":8192,"contextWindow":100000},
				"precedence":{"context_window":100000,"max_output_tokens":8192,"max_completion_tokens":16384,
					"max_tokens":32768,"limit":{"output":65536},"top_provider":{"max_completion_tokens":131072}}
			}}
			""";

		var models = RemoteModelCatalog.Parse(body, "openai-completions");

		var byId = models.ToDictionary(static model => model.Id);
		Assert.Equal(3, byId.Count);
		Assert.Equal(200000, byId["alias"].ContextWindow);
		Assert.Equal(16000, byId["alias"].MaxTokens);
		Assert.Equal(100000, byId["second"].ContextWindow);
		Assert.Equal(8192, byId["second"].MaxTokens);
		// 同一份响应里几个别名都有值时，按固定顺序取第一个，不随网关拼写漂移。
		Assert.Equal(8192, byId["precedence"].MaxTokens);
	}

	[Fact]
	public void ParseRecognizesImageModelsFromArchitectureModalities()
	{
		const string body = """
			{"data":[
				{"id":"test-image-model","architecture":{"input_modalities":["text","image","file"],"output_modalities":["image"]}},
				{"id":"text-model","architecture":{"input_modalities":["text"],"output_modalities":["text"]}},
				{"id":"declared-image","type":"image","input":["text"]}
			]}
			""";

		var models = RemoteModelCatalog.Parse(body, "openai-responses");

		var image = models.Single(static model => model.Id == "test-image-model");
		Assert.Equal(ModelType.Image, image.Type);
		Assert.Equal(["text", "image"], image.Input);
		Assert.Null(models.Single(static model => model.Id == "text-model").Type);
		Assert.Equal(ModelType.Image, models.Single(static model => model.Id == "declared-image").Type);
	}

	[Fact]
	public void SupportsImageProviderApisForListing()
	{
		Assert.True(RemoteModelCatalog.Supports("opendesign-images"));
		Assert.True(RemoteModelCatalog.Supports("openai-completions"));
	}

	[Fact]
	public void ParseKeepsPerModelApiDeclaration()
	{
		var models = RemoteModelCatalog.Parse(
			"""{"data":[{"id":"custom-image","api":"custom-image-api"},{"id":"plain"},{"id":"legacy","apiType":"custom-chat-api"}]}""",
			"openai-completions");

		Assert.Equal("custom-image-api", models.Single(static model => model.Id == "custom-image").Api);
		Assert.Null(models.Single(static model => model.Id == "plain").Api);
		// apiType 可能是人类可读标签，不能直接当 wire api 写入配置。
		Assert.Null(models.Single(static model => model.Id == "legacy").Api);
	}

	[Fact]
	public void ParseDropsMaxTokensLargerThanContext()
	{
		var models = RemoteModelCatalog.Parse("""{"data":[{"id":"m","contextWindow":4096,"maxTokens":8192}]}""", "openai-completions");

		Assert.Equal(4096, Assert.Single(models).ContextWindow);
		Assert.Null(models[0].MaxTokens);
	}

	[Fact]
	public void ParseReadsAnthropicCapabilitiesAndLimits()
	{
		var models = RemoteModelCatalog.Parse("""
			{"data":[{"id":"claude-x","display_name":"Claude X","type":"model",
			"max_input_tokens":1000000,"max_tokens":128000,
			"capabilities":{"image_input":{"supported":true},"thinking":{"supported":true}}}]}
			""", "anthropic-messages");

		var model = Assert.Single(models);
		Assert.Equal(1_000_000, model.ContextWindow);
		Assert.Equal(128_000, model.MaxTokens);
		Assert.Equal(["text", "image"], model.Input);
		Assert.True(model.Reasoning);
	}

	[Fact]
	public void ParseReadsMistralCapabilitiesAndSkipsNonChatModels()
	{
		var models = RemoteModelCatalog.Parse("""
			{"data":[
			{"id":"pixtral-large-latest","capabilities":{"completion_chat":true,"vision":true,"reasoning":true},"max_context_length":128000},
			{"id":"mistral-embed","capabilities":{"completion_chat":false,"embedding":true}},
			{"id":"mistral-moderation-latest","capabilities":{"completion_chat":false,"classification":true}}
			]}
			""", "mistral-conversations");

		Assert.Equal(2, models.Count);
		var chat = Assert.Single(models, model => model.Id == "pixtral-large-latest");
		Assert.Equal(128_000, chat.ContextWindow);
		Assert.Equal(["text", "image"], chat.Input);
		Assert.True(chat.Reasoning);
		var classifier = Assert.Single(models, model => model.Id == "mistral-moderation-latest");
		Assert.Equal(ModelType.Classifier, classifier.Type);
	}

	[Fact]
	public void ParseKeepsGoogleImageModelsAndDropsEmbeddings()
	{
		var models = RemoteModelCatalog.Parse("""
			{"models":[
			{"name":"models/imagen-4.0-generate-001","displayName":"Imagen 4","supportedGenerationMethods":["predict"],"inputTokenLimit":8192,"outputTokenLimit":8192},
			{"name":"models/gemini-embedding-001","supportedGenerationMethods":["embedContent"]},
			{"name":"models/gemini-3-pro-image-preview","displayName":"Gemini 3 Pro Image","supportedGenerationMethods":["generateContent"],"inputTokenLimit":1048576,"outputTokenLimit":65536}
			]}
			""", "google-generative-ai");

		Assert.Equal(2, models.Count);
		var image = Assert.Single(models, model => model.Id == "imagen-4.0-generate-001");
		Assert.Equal(ModelType.Image, image.Type);
		Assert.Equal(8192, image.ContextWindow);
		Assert.Equal(8192, image.MaxTokens);
		Assert.Single(models, model => model.Id == "gemini-3-pro-image-preview");
	}

	[Fact]
	public void ParseIgnoresGarbageAndDeduplicates()
	{
		Assert.Empty(RemoteModelCatalog.Parse("not json", "openai-completions"));
		Assert.Empty(RemoteModelCatalog.Parse("[]", "openai-completions"));
		Assert.Equal(
			["a", "b"],
			RemoteModelCatalog.Parse("""{"data":[{"id":"a"},{"id":"a"},{"id":"b"},{"noid":1}]}""", "openai-completions")
				.Select(static model => model.Id));
	}

	[Fact]
	public async Task HtmlPageIsReportedAsGatewayBlock()
	{
		var handler = new StubHandler(Html("<html>challenge</html>"));

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com/v1", "sk-test", handler);

		Assert.False(result.Ok);
		Assert.Contains("HTML", result.Error);
	}

	[Fact]
	public async Task NonJsonBodyIsReportedAsGatewayBlock()
	{
		var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent("blocked by waf", Encoding.UTF8, "text/plain"),
		});

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com/v1", "sk-test", handler);

		Assert.False(result.Ok);
		Assert.Contains("JSON", result.Error);
	}

	[Fact]
	public async Task AuthErrorStopsBeforeFallbackAndRedactsKey()
	{
		var handler = new StubHandler(Json(HttpStatusCode.Unauthorized, """{"error":"bad key sk-secret"}"""));

		var result = await RemoteModelCatalog.FetchAsync("openai-completions", "https://api.example.com", "sk-secret", handler);

		Assert.False(result.Ok);
		Assert.Contains("401", result.Error);
		Assert.DoesNotContain("sk-secret", result.Error);
		Assert.Single(handler.Requests);
	}

	[Fact]
	public async Task EmptyAndOversizedResponsesAreRejected()
	{
		var empty = new StubHandler(Json(HttpStatusCode.OK, """{"data":[]}"""));
		var emptyResult = await RemoteModelCatalog.FetchAsync("openai-completions", "https://gateway.test/v1", "k", empty);
		Assert.False(emptyResult.Ok);
		Assert.Contains("可识别", emptyResult.Error);

		var oversized = new StubHandler(Oversized());
		var oversizedResult = await RemoteModelCatalog.FetchAsync("openai-completions", "https://gateway.test/v1", "k", oversized);
		Assert.False(oversizedResult.Ok);
		Assert.Contains("上限", oversizedResult.Error);
	}

	[Fact]
	public async Task UnsupportedApiAndInvalidUrlReportFailure()
	{
		var unsupported = await RemoteModelCatalog.FetchAsync("bedrock-converse-stream", "https://example.com", "k");
		Assert.False(unsupported.Ok);
		Assert.Contains("不支持", unsupported.Error);

		var invalid = await RemoteModelCatalog.FetchAsync("openai-completions", "not a url", "k");
		Assert.False(invalid.Ok);
		Assert.Contains("Base URL", invalid.Error);

		Assert.False(RemoteModelCatalog.Supports("bedrock-converse-stream"));
		Assert.True(RemoteModelCatalog.Supports("anthropic"));
		Assert.True(RemoteModelCatalog.Supports(string.Empty));
	}
}
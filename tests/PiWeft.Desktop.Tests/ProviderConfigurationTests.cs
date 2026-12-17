using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Auth;
using PiWeft.Desktop;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class ProviderConfigurationTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-provider-config-" + Guid.NewGuid().ToString("N"));
	private string AgentDir => Path.Combine(_root, "agent");

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, true);
	}

	private const string SseBody = """
		data: {"id":"chatcmpl-1","model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":"pong"},"finish_reason":null}]}

		data: {"id":"chatcmpl-1","choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":7,"completion_tokens":2,"total_tokens":9}}

		data: [DONE]

		""";

	[Fact]
	public void ModelListOperationsMoveDuplicateAndRemoveWithOverrides()
	{
		var root = JsonNode.Parse("""
			{"providers":{"p":{"baseUrl":"https://example.com/v1","api":"openai-completions",
			"models":[{"id":"a","name":"a"},{"id":"b","name":"B"}],
			"modelOverrides":{"a":{"headers":{"User-Agent":"UA-A"}}}}}}
			""")!.AsObject();

		Assert.Same(root, ConfigurationModels.MoveModel(root, "p", 0, -1));
		Assert.Same(root, ConfigurationModels.MoveModel(root, "p", 1, 1));
		var moved = ConfigurationModels.MoveModel(root, "p", 1, -1);
		Assert.Equal(["b", "a"], ModelIds(moved, "p"));

		var duplicated = ConfigurationModels.DuplicateModel(moved, "p", 1);
		Assert.Equal(["b", "a", "a-copy"], ModelIds(duplicated, "p"));
		var clone = duplicated["providers"]!["p"]!["models"]![2]!.AsObject();
		Assert.Equal("a-copy", clone["name"]!.GetValue<string>());
		Assert.Equal("UA-A", duplicated["providers"]!["p"]!["modelOverrides"]!["a-copy"]!["headers"]!["User-Agent"]!.GetValue<string>());

		var again = ConfigurationModels.DuplicateModel(duplicated, "p", 1);
		Assert.Equal(["b", "a", "a-copy-2", "a-copy"], ModelIds(again, "p"));

		var removed = ConfigurationModels.RemoveModels(again, "p", [0, 1, 2]);
		Assert.Equal(["a-copy"], ModelIds(removed, "p"));
		Assert.Equal(["a-copy"], removed["providers"]!["p"]!["modelOverrides"]!.AsObject().Select(pair => pair.Key).ToArray());
		var cleared = ConfigurationModels.RemoveModels(removed, "p", [0]);
		Assert.False(cleared["providers"]!["p"]!.AsObject().ContainsKey("modelOverrides"));
	}

	[Fact]
	public void CompatFlagsRoundTripAndPreserveUnknownKeys()
	{
		var provider = JsonNode.Parse("""{"compat":{"supportsStore":true,"supportsDeveloperRole":false,"customFlag":"x"}}""")!.AsObject();
		var read = ConfigurationModels.ReadCompat(provider);
		Assert.True(read["supportsStore"]);
		Assert.False(read["supportsDeveloperRole"]);
		Assert.Null(read["supportsStrictMode"]);

		read["supportsStore"] = null;
		read["supportsStrictMode"] = true;
		ConfigurationModels.ApplyCompat(provider, read);
		var compat = provider["compat"]!.AsObject();
		Assert.False(compat.ContainsKey("supportsStore"));
		Assert.True(compat["supportsStrictMode"]!.GetValue<bool>());
		Assert.Equal("x", compat["customFlag"]!.GetValue<string>());
	}

	[Fact]
	public void SetHeaderReplacesCaseInsensitivelyAndPrunesEmpty()
	{
		var provider = new JsonObject
		{
			["headers"] = new JsonObject { ["user-agent"] = "old", ["X-Other"] = "keep" },
		};
		ConfigurationModels.SetHeader(provider, "User-Agent", "New UA");
		var headers = provider["headers"]!.AsObject();
		Assert.False(headers.ContainsKey("user-agent"));
		Assert.Equal("New UA", headers["User-Agent"]!.GetValue<string>());
		Assert.Equal("keep", headers["X-Other"]!.GetValue<string>());

		ConfigurationModels.SetHeader(provider, "User-Agent", "");
		Assert.False(provider["headers"]!.AsObject().ContainsKey("User-Agent"));
		ConfigurationModels.SetHeader(provider, "X-Other", "");
		Assert.False(provider.ContainsKey("headers"));
	}

	[Fact]
	public async Task ProviderConnectionTesterReportsImageProtocolsAsUnsupported()
	{
		var provider = JsonNode.Parse("""{"baseUrl":"http://127.0.0.1:9","api":"opendesign-images","models":[{"id":"m"}]}""")!.AsObject();
		var result = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir);
		Assert.False(result.Ok);
		Assert.Equal(Strings.ConfigTestApiUnsupported, result.Error);
	}

	[Fact]
	public void UpsertProviderRenamesWithoutLosingFields()
	{
		var source = JsonNode.Parse("""{"providers":{"old":{"baseUrl":"https://a/v1","api":"openai-completions","apiKey":"k","headers":{"X":"y"},"models":[{"id":"m"}],"modelOverrides":{"m":{"headers":{"User-Agent":"UA"}}}}}}""")!.AsObject();
		var next = ConfigurationModels.UpsertProvider(source, "old", "new", "https://b/v1", "openai-completions", null);
		Assert.False(next["providers"]!.AsObject().ContainsKey("old"));
		var provider = next["providers"]!["new"]!;
		Assert.Equal("k", provider["apiKey"]!.GetValue<string>());
		Assert.Equal("y", provider["headers"]!["X"]!.GetValue<string>());
		Assert.Equal("UA", provider["modelOverrides"]!["m"]!["headers"]!["User-Agent"]!.GetValue<string>());
		Assert.NotNull(source["providers"]!["old"]);
	}

	[Fact]
	public void RemoveModelsReturnsSameObjectWhenNoIndexMatches()
	{
		var source = JsonNode.Parse("""{"providers":{"p":{"models":[{"id":"a"}],"modelOverrides":{"a":{"headers":{"X":"y"}}}}}}""")!.AsObject();
		var same = ConfigurationModels.RemoveModels(source, "p", [5, -1]);
		Assert.Same(source, same);
		var cleared = ConfigurationModels.RemoveModels(source, "p", [90]);
		Assert.Same(source, cleared);
	}

	[Fact]
	public async Task ProviderConnectionTesterSendsDraftFieldsAndMergesModelOverride()
	{
		var captured = default(HttpRequestMessage);
		var body = string.Empty;
		var handler = new StubHandler(async request =>
		{
			captured = request;
			body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync();
			return new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(SseBody, Encoding.UTF8, "text/event-stream"),
			};
		});
		var provider = JsonNode.Parse("""
			{"baseUrl":"http://127.0.0.1:9/v1","api":"openai-completions","apiKey":"sk-draft",
			"headers":{"User-Agent":"ProviderUA/1.0"},
			"modelOverrides":{"m":{"headers":{"User-Agent":"ModelUA/2.0"}}},
			"models":[{"id":"m","input":["text"]}]}
			""")!.AsObject();

		var result = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir, handler: handler);

		Assert.True(result.Ok, result.Error);
		Assert.Equal("pong", result.Text);
		Assert.Equal(7, result.Usage!.Input);
		Assert.Equal(2, result.Usage.Output);
		Assert.NotNull(captured);
		Assert.Equal("http://127.0.0.1:9/v1/chat/completions", captured!.RequestUri!.ToString());
		Assert.Equal("Bearer", captured.Headers.Authorization!.Scheme);
		Assert.Equal("sk-draft", captured.Headers.Authorization.Parameter);
		Assert.Equal(["ModelUA/2.0"], captured.Headers.GetValues("User-Agent").ToArray());
		Assert.Contains("\"model\":\"m\"", body);
	}

	[Fact]
	public async Task ProviderConnectionTesterReportsProviderError()
	{
		var handler = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
		{
			Content = new StringContent("{\"error\":{\"message\":\"bad key\"}}", Encoding.UTF8, "application/json"),
		}));
		var provider = JsonNode.Parse("""
			{"baseUrl":"http://127.0.0.1:9/v1","api":"openai-completions","apiKey":"sk","models":[{"id":"m"}]}
			""")!.AsObject();

		var result = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir, handler: handler);

		Assert.False(result.Ok);
		Assert.False(string.IsNullOrWhiteSpace(result.Error));
	}

	[Fact]
	public async Task ProviderConnectionTesterValidatesDraft()
	{
		var provider = new JsonObject { ["baseUrl"] = "not-a-url", ["api"] = "openai-completions" };
		Assert.Equal(Strings.ConfigTestNoModel, (await ProviderConnectionTester.TestAsync(provider, "draft", " ", AgentDir)).Error);
		Assert.Equal(Strings.ConfigUrlRequired, (await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir)).Error);

		provider["baseUrl"] = "http://127.0.0.1:9/v1";
		provider["api"] = "no-such-api";
		Assert.Equal(Strings.ConfigUnsupportedApi, (await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir)).Error);
	}

	[Fact]
	public void AuthKeyHintsDescribePlainKeyAndSkipCommand()
	{
		var plain = new AuthStore.StoredApiKey("sk-123456", new Dictionary<string, string>(), true);
		var hint = ConfigurationModels.AuthKeyHint(plain);
		Assert.NotNull(hint);
		Assert.Equal(9, hint.Value.Length);
		Assert.Equal("3456", hint.Value.Tail);

		var command = new AuthStore.StoredApiKey("!pass show x", new Dictionary<string, string>(), true);
		Assert.Null(ConfigurationModels.AuthKeyHint(command));
		Assert.True(ConfigurationModels.HasStoredKey(command));
		Assert.True(ConfigurationModels.HasStoredKey(new AuthStore.StoredApiKey(null, new Dictionary<string, string> { ["TOKEN"] = "x" }, false)));
		Assert.False(ConfigurationModels.HasStoredKey(null));
	}

	[Fact]
	public void UpsertModelFollowsIdRenameForOverrides()
	{
		var root = JsonNode.Parse("""
			{"providers":{"p":{"baseUrl":"https://example.com/v1","api":"openai-completions",
			"models":[{"id":"old","contextWindow":100,"maxTokens":10}],
			"modelOverrides":{"old":{"headers":{"User-Agent":"UA"},"compat":{"supportsStore":false}}}}}}
			""")!.AsObject();
		var oldModel = root["providers"]!["p"]!["models"]![0];
		var next = ConfigurationModels.UpsertModel(root, "p", 0, "new", "New", 100, 10, false, false,
			userAgent: "UA", compat: ConfigurationModels.ReadCompat(oldModel));

		var provider = next["providers"]!["p"]!.AsObject();
		Assert.False(provider["modelOverrides"]!.AsObject().ContainsKey("old"));
		Assert.Equal("UA", provider["modelOverrides"]!["new"]!["headers"]!["User-Agent"]!.GetValue<string>());
		Assert.False(provider["modelOverrides"]!["new"]!["compat"]!["supportsStore"]!.GetValue<bool>());
		Assert.Throws<ArgumentException>(() => ConfigurationModels.UpsertProvider(
			new JsonObject(), null, "p", "https://example.com", "openai-completions", null, "Bad\nUA"));
	}

	[Fact]
	public void UpsertModelRejectsDuplicateAfterTrim()
	{
		var root = JsonNode.Parse("""{"providers":{"p":{"baseUrl":"https://example.com/v1","api":"openai-completions","models":[{"id":"a","contextWindow":100,"maxTokens":10}]}}}""")!.AsObject();
		Assert.Throws<ArgumentException>(() => ConfigurationModels.UpsertModel(root, "p", null, " a ", "A", 100, 10, false, false));
		var added = ConfigurationModels.UpsertModel(root, "p", null, " b ", "B", 100, 10, false, false);
		Assert.Equal(["a", "b"], ModelIds(added, "p"));
	}

	[Fact]
	public async Task ProviderConnectionTesterUsesOverrideEndpointAndOnlyResolvesProviderHeaders()
	{
		const string variable = "PIWEFT_TEST_HEADER_RESOLVE";
		Environment.SetEnvironmentVariable(variable, "resolved");
		try
		{
			var literal = "${" + variable + "}";
			var captured = default(HttpRequestMessage);
			var handler = new StubHandler(request =>
			{
				captured = request;
				return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
				{
					Content = new StringContent(SseBody, Encoding.UTF8, "text/event-stream"),
				});
			});
			var provider = JsonNode.Parse("""
				{"baseUrl":"http://127.0.0.1:9/wrong","api":"openai-completions","apiKey":"sk",
				"headers":{"X-Provider":"__LITERAL__"},
				"models":[{"id":"m","baseUrl":"http://127.0.0.1:9/entry","headers":{"X-Model":"__LITERAL__"}}],
				"modelOverrides":{"m":{"baseUrl":"http://127.0.0.1:9/override","headers":{"X-Override":"__LITERAL__"}}}}
				""".Replace("__LITERAL__", literal))!.AsObject();

			var result = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir, handler: handler);

			Assert.True(result.Ok, result.Error);
			Assert.Equal("http://127.0.0.1:9/override/chat/completions", captured!.RequestUri!.ToString());
			Assert.Equal(["resolved"], captured.Headers.GetValues("X-Provider").ToArray());
			Assert.Equal([literal], captured.Headers.GetValues("X-Model").ToArray());
			Assert.Equal([literal], captured.Headers.GetValues("X-Override").ToArray());

			// 模型覆盖里的 api 优先于供应商级；改成未知协议后应报不支持。
			provider["modelOverrides"]!["m"]!["api"] = "no-such-api";
			var invalid = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir, handler: handler);
			Assert.Equal(Strings.ConfigUnsupportedApi, invalid.Error);
		}
		finally
		{
			Environment.SetEnvironmentVariable(variable, null);
		}
	}

	[Fact]
	public async Task ProviderConnectionTesterAppliesRootLevelModelOverrideWhenProviderHasNone()
	{
		var captured = default(HttpRequestMessage);
		var handler = new StubHandler(request =>
		{
			captured = request;
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(SseBody, Encoding.UTF8, "text/event-stream"),
			});
		});
		var provider = JsonNode.Parse("""{"baseUrl":"http://127.0.0.1:9/base","api":"openai-completions","apiKey":"sk","models":[{"id":"m"}]}""")!.AsObject();
		var globalOverrides = JsonNode.Parse("""{"m":{"baseUrl":"http://127.0.0.1:9/global","headers":{"X-Root":"yes"}}}""")!.AsObject();

		var result = await ProviderConnectionTester.TestAsync(provider, "draft", "m", AgentDir, handler: handler, globalOverrides: globalOverrides);

		Assert.True(result.Ok, result.Error);
		Assert.Equal("http://127.0.0.1:9/global/chat/completions", captured!.RequestUri!.ToString());
		Assert.Equal(["yes"], captured.Headers.GetValues("X-Root").ToArray());
	}

	private static string[] ModelIds(JsonObject root, string provider) =>
		[.. root["providers"]![provider]!["models"]!.AsArray().Select(model => ConfigurationModels.Text(model, "id"))];

	private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			responder(request);
	}
}

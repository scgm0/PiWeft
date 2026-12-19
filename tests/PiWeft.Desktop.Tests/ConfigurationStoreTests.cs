using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using Xunit;

namespace PiWeft.Desktop.Tests;

public sealed class ConfigurationStoreTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-config-" + Guid.NewGuid().ToString("N"));
	private ConfigurationStore Store => new(Path.Combine(_root, "agent"), Path.Combine(_root, "project"));

	[Fact]
	public void SavingParsedObjectMatchesWhatReadReturns()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Settings);
		var root = file.Parse();
		root["unknown"] = 1;
		var saved = store.Save(file, root);
		Assert.Null(saved.Error);
		var reread = store.Read(ConfigFile.Settings);
		Assert.Equal(reread.Raw, saved.Raw);
		Assert.Equal(reread.Revision, saved.Revision);
		Assert.Equal(1, saved.Parse()["unknown"]!.GetValue<int>());
		Assert.Equal(1, root["unknown"]!.GetValue<int>());
	}

	[Fact]
	public void EmptyConfigFileIsTreatedAsEmptyObject()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Usage);
		Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
		File.WriteAllText(file.Path, string.Empty);
		var reread = store.Read(ConfigFile.Usage);
		Assert.Null(reread.Error);
		Assert.Empty(reread.Parse());
	}

	[Fact]
	public void ProviderEditPreservesUnknownFieldsAndExistingKey()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Models);
		file = store.Save(file, """{"extra":true,"providers":{"local":{"apiKey":"secret","compat":{"custom":true},"headers":{"X-Test":"yes"},"models":[{"id":"old","extra":42}]}}}""");
		var next = ConfigurationModels.UpsertProvider(file.Parse(), "local", "local", "https://example.com/v1", "openai-completions", null);
		var saved = store.Save(file, next.ToJsonString());
		Assert.True(saved.Parse()["extra"]!.GetValue<bool>());
		Assert.Equal("secret", saved.Parse()["providers"]!["local"]!["apiKey"]!.GetValue<string>());
		Assert.Equal(42, saved.Parse()["providers"]!["local"]!["models"]![0]!["extra"]!.GetValue<int>());
		Assert.True(saved.Parse()["providers"]!["local"]!["compat"]!["custom"]!.GetValue<bool>());
	}

	[Fact]
	public void ExternalChangeIsRejectedWithoutOverwriting()
	{
		var store = Store;
		var file = store.Save(store.Read(ConfigFile.Settings), "{\"unknown\":1}");
		File.WriteAllText(file.Path, "{\"unknown\":2}");
		Assert.Throws<ConfigurationConflictException>(() => store.Save(file, "{}"));
		Assert.Equal("{\"unknown\":2}", File.ReadAllText(file.Path));
	}

	[Fact]
	public void MissingToExistingIsAConflict()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Models);
		Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
		File.WriteAllText(file.Path, "{}");
		Assert.Throws<ConfigurationConflictException>(() => store.Save(file, "{}"));
	}

	[Theory]
	[InlineData("[]")]
	[InlineData("{broken")]
	[InlineData("{\"providers\":[]}")]
	[InlineData("{\"providers\":{\"local\":{\"models\":[{}]}}}")]
	[InlineData("{\"providers\":{\"local\":{\"models\":[{\"id\":\"x\"},{\"id\":\"x\"}]}}}")]
	[InlineData("{\"providers\":{\"local\":{\"modelOverrides\":[]}}}")]
	[InlineData("{\"providers\":{\"local\":{\"compat\":\"x\"}}}")]
	[InlineData("{\"providers\":{\"local\":{\"authHeader\":\"yes\"}}}")]
	[InlineData("{\"modelOverrides\":{\"m\":\"bad\"}}")]
	[InlineData("{\"providers\":{\"local\":{\"modelOverrides\":{\"m\":{\"contextWindow\":\"x\"}}}}}")]
	public void InvalidModelsNeverTouchDisk(string raw)
	{
		var store = Store;
		var file = store.Read(ConfigFile.Models);
		Assert.ThrowsAny<ArgumentException>(() => store.Save(file, raw));
		Assert.False(File.Exists(file.Path));
	}

	[Fact]
	public void ValidModelOverridesPayloadSaves()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Models);
		var saved = store.Save(file,
			"""{"providers":{"local":{"api":"openai-completions","modelOverrides":{"m":{"contextWindow":1000,"headers":{"X":"y"},"compat":{"supportsStore":true}}}}}}""");
		Assert.Null(saved.Error);
		var modelOverrides = saved.Parse()["providers"]!["local"]!["modelOverrides"]!;
		Assert.Equal(1000, modelOverrides["m"]!["contextWindow"]!.GetValue<int>());
		Assert.Equal("y", modelOverrides["m"]!["headers"]!["X"]!.GetValue<string>());
	}

	[Fact]
	public void ProjectScopeAndCredentialScopeAreSeparated()
	{
		var store = Store;
		Assert.Contains(Path.Combine("project", ".pi", "models.json"), store.Read(ConfigFile.Models, project: true).Path);
		Assert.Throws<ArgumentException>(() => store.Read(ConfigFile.Auth, project: true));
	}

	[Fact]
	public void RedactedExportDoesNotLeakNestedCredentials()
	{
		var store = Store;
		var file = store.Save(store.Read(ConfigFile.Models), """{"providers":{"local":{"apiKey":"secret","headers":{"Authorization":"Bearer hidden","X-Api-Key":"hidden","User-Agent":"test"},"models":[]}}}""");
		var exported = ConfigurationModels.Export(file.Parse());
		Assert.DoesNotContain("secret", exported);
		Assert.DoesNotContain("hidden", exported);
		Assert.DoesNotContain("User-Agent", exported);
		Assert.DoesNotContain("headers", exported);
	}

	[Fact]
	public void ModelPatchPreservesAdvancedProperties()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"old","headers":{"X":"y"},"cost":{"input":1,"output":2,"cacheRead":3,"cacheWrite":4},"compat":{"extra":true}}]}}}""")!.AsObject();
		var next = ConfigurationModels.UpsertModel(root, "local", 0, "new", "New", 32768, 4096, true, true);
		Assert.Equal("y", next["providers"]!["local"]!["models"]![0]!["headers"]!["X"]!.GetValue<string>());
		Assert.Equal(3, next["providers"]!["local"]!["models"]![0]!["cost"]!["cacheRead"]!.GetValue<int>());
	}

	[Fact]
	public void ModelThinkingLevelsRoundTripThroughFormRules()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"m","reasoning":true,"thinkingLevelMap":{"minimal":null,"high":"max_tokens","bogus":"x"}}]}}}""")!.AsObject();

		var map = ConfigurationModels.ThinkingLevelMap(root["providers"]!["local"]!["models"]![0]);
		Assert.NotNull(map);
		Assert.Equal(new[] { "minimal", "high" }, map!.Keys);
		Assert.True(map.ContainsKey("minimal"));
		Assert.Null(map["minimal"]);
		Assert.Equal("max_tokens", map["high"]);

		var next = ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, true, false, thinkingLevelMap: map);
		var saved = next["providers"]!["local"]!["models"]![0]!["thinkingLevelMap"]!.AsObject();
		Assert.True(saved.ContainsKey("minimal"));
		Assert.Null(saved["minimal"]);
		Assert.Equal("max_tokens", saved["high"]!.GetValue<string>());
		// 表单不认识的键不能被保存流程抹掉。
		Assert.Equal("x", saved["bogus"]!.GetValue<string>());

		// null 与 cost 同义：表单没提供映射，保留已有值。
		var kept = ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, true, false, thinkingLevelMap: null);
		var keptMap = kept["providers"]!["local"]!["models"]![0]!["thinkingLevelMap"]!.AsObject();
		Assert.Equal("max_tokens", keptMap["high"]!.GetValue<string>());

		// 传空映射清掉已知档位，未知键仍留在原处。
		var cleared = ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, true, false,
			thinkingLevelMap: new Dictionary<string, string?>());
		var clearedMap = cleared["providers"]!["local"]!["models"]![0]!["thinkingLevelMap"]!.AsObject();
		Assert.False(clearedMap.ContainsKey("minimal"));
		Assert.False(clearedMap.ContainsKey("high"));
		Assert.Equal("x", clearedMap["bogus"]!.GetValue<string>());
	}

	[Fact]
	public void ThinkingLevelSummaryCollapsesContiguousRanges()
	{
		Assert.Equal("off → high", ConfigurationModels.ThinkingLevelsSummary(["off", "minimal", "low", "medium", "high"]));
		Assert.Equal("off…max", ConfigurationModels.ThinkingLevelsSummary(["off", "max"]));
		Assert.Equal("high", ConfigurationModels.ThinkingLevelsSummary(["high"]));
		Assert.Equal(string.Empty, ConfigurationModels.ThinkingLevelsSummary([]));
	}

	[Fact]
	public void ManualModelUnderImageProviderGetsImageType()
	{
		var root = JsonNode.Parse("""{"providers":{"images":{"api":"opendesign-images","models":[]}}}""")!.AsObject();

		var next = ConfigurationModels.UpsertModel(
			root, "images", null, "test-image", "Test Image", 128000, 8192, false, false);

		var model = next["providers"]!["images"]!["models"]![0]!;
		Assert.Equal("image", model["type"]!.GetValue<string>());
	}

	[Fact]
	public void ProviderFormKeepsAnUnchangedLegacyApi()
	{
		var root = JsonNode.Parse("""{"providers":{"legacy":{"api":"legacy-api","models":[]}}}""")!.AsObject();

		var next = ConfigurationModels.UpsertProvider(
			root, "legacy", "legacy", "https://example.com/v1", "legacy-api", null);

		Assert.Equal("legacy-api", next["providers"]!["legacy"]!["api"]!.GetValue<string>());
	}

	[Fact]
	public void ProviderFormAcceptsImageProviderApi()
	{
		var root = JsonNode.Parse("""{"providers":{}}""")!.AsObject();

		var next = ConfigurationModels.UpsertProvider(
			root, null, "images", "https://example.com/api/v1", "opendesign-images", null);

		Assert.Equal("opendesign-images", next["providers"]!["images"]!["api"]!.GetValue<string>());
	}

	[Fact]
	public void ModelCostIsWrittenOnlyWhenProvided()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"m","cost":{"input":1,"output":2,"cacheRead":3,"cacheWrite":4,"tiers":[{"inputTokensAbove":128000,"input":2,"output":4}]},"headers":{"X":"y"}}]}}}""")!.AsObject();

		// 不带 cost：保留原有价格与未建模字段。
		var preserved = ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, false, false);
		var kept = preserved["providers"]!["local"]!["models"]![0]!;
		Assert.Equal(4, ConfigurationModels.Decimal(kept["cost"], "cacheWrite"));
		Assert.Equal("y", kept["headers"]!["X"]!.GetValue<string>());

		// 带 cost：四个字段被写入。
		var replaced = ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, false, false, new ModelCostValues(10, 20, 30, 40));
		var cost = replaced["providers"]!["local"]!["models"]![0]!["cost"]!;
		Assert.Equal(10, ConfigurationModels.Decimal(cost, "input"));
		Assert.Equal(40, ConfigurationModels.Decimal(cost, "cacheWrite"));
		// tiers 等未建模字段不能在保存时丢。
		Assert.Single(cost["tiers"]!.AsArray());
		Assert.Equal(128000, cost["tiers"]![0]!["inputTokensAbove"]!.GetValue<int>());

		// 负价格或非有限值被拒绝。
		Assert.Throws<ArgumentException>(() => ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, false, false, new ModelCostValues(-1, 0, 0, 0)));
		Assert.Throws<ArgumentException>(() => ConfigurationModels.UpsertModel(root, "local", 0, "m", "M", 1000, 100, false, false, new ModelCostValues(double.NaN, 0, 0, 0)));
	}

	[Fact]
	public void ModelApiIsWrittenAndCanBeClearedToInheritProvider()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"m"}]}}}""")!.AsObject();

		var withApi = ConfigurationModels.UpsertModel(
			root, "local", 0, "m", "M", 1000, 100, false, false, api: "custom-image-api");
		Assert.Equal("custom-image-api", withApi["providers"]!["local"]!["models"]![0]!["api"]!.GetValue<string>());

		// 清空输入框 = 删键，回到继承供应商协议。
		var cleared = ConfigurationModels.UpsertModel(
			withApi, "local", 0, "m", "M", 1000, 100, false, false, api: "");
		Assert.Null(cleared["providers"]!["local"]!["models"]![0]!["api"]);
	}

	[Fact]
	public void AddMissingModelsKeepsExistingEntriesAndUsesReportedMetadata()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"keep","headers":{"X":"y"}}]}}}""")!.AsObject();

		var (next, added) = ConfigurationModels.AddMissingModels(root, "local",
		[
			new RemoteModelInfo { Id = "keep" },
			new RemoteModelInfo
			{
				Id = "fresh",
				Name = "Fresh Model",
				ContextWindow = 200000,
				MaxTokens = 32768,
				Reasoning = true,
				Input = ["text", "image"],
				ThinkingLevelMap = new Dictionary<string, string?> { ["low"] = "low", ["medium"] = null },
			},
			new RemoteModelInfo { Id = "fresh" },
			new RemoteModelInfo { Id = "plain", ContextWindow = 4096, MaxTokens = 8192 },
			new RemoteModelInfo { Id = "image", Type = ModelType.Image, Input = ["text", "image"], Api = "custom-image-api" },
		]);

		Assert.Equal(3, added);
		var models = next["providers"]!["local"]!["models"]!.AsArray();
		Assert.Equal(4, models.Count);
		// 已存在的条目保留未建模字段。
		Assert.Equal("y", models[0]!["headers"]!["X"]!.GetValue<string>());

		var fresh = models[1]!;
		Assert.Equal("fresh", fresh["id"]!.GetValue<string>());
		Assert.Equal("Fresh Model", fresh["name"]!.GetValue<string>());
		Assert.Equal(200000, fresh["contextWindow"]!.GetValue<int>());
		Assert.Equal(32768, fresh["maxTokens"]!.GetValue<int>());
		Assert.True(fresh["reasoning"]!.GetValue<bool>());
		Assert.Equal("image", fresh["input"]![1]!.GetValue<string>());
		Assert.Equal("low", fresh["thinkingLevelMap"]!["low"]!.GetValue<string>());
		Assert.Null(fresh["thinkingLevelMap"]!["medium"]);

		// 端点没给容量时用默认值；maxTokens 不能超过上下文。
		var plain = models[2]!;
		Assert.Equal("plain", plain["name"]!.GetValue<string>());
		Assert.Equal(4096, plain["contextWindow"]!.GetValue<int>());
		Assert.Equal(4096, plain["maxTokens"]!.GetValue<int>());
		Assert.False(plain["reasoning"]!.GetValue<bool>());
		Assert.Equal("text", plain["input"]![0]!.GetValue<string>());
		Assert.Null(plain["type"]);

		var image = models[3]!;
		Assert.Equal("image", image["type"]!.GetValue<string>());
		Assert.Equal("image", image["input"]![1]!.GetValue<string>());
		Assert.Equal("custom-image-api", image["api"]!.GetValue<string>());

		// 原对象不被修改。
		Assert.Single(root["providers"]!["local"]!["models"]!.AsArray());
	}

	[Fact]
	public void RepairFetchedImageModelsAppliesPatchWhenOnlyExplicitImageNeedsMetadata()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"legacy-image","type":"image","input":["text"]}]}}}""")!.AsObject();

		var (next, repaired) = ConfigurationModels.RepairFetchedImageModels(root, "local",
		[
			new RemoteModelInfo { Id = "legacy-image", Type = ModelType.Image, Api = "custom-image-api", Input = ["text", "image"] },
		]);

		Assert.Equal(1, repaired);
		Assert.Equal("custom-image-api", next["providers"]!["local"]!["models"]![0]!["api"]!.GetValue<string>());
		Assert.Equal(["text", "image"], next["providers"]!["local"]!["models"]![0]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
	}

	[Fact]
	public void AddMissingModelsMarksOpenDesignModelsAsImage()
	{
		var root = JsonNode.Parse("""{"providers":{"images":{"api":"opendesign-images"}}}""")!.AsObject();

		var (next, added) = ConfigurationModels.AddMissingModels(root, "images",
		[new RemoteModelInfo { Id = "img-1", Type = ModelType.Chat }]);

		Assert.Equal(1, added);
		Assert.Equal("image", next["providers"]!["images"]!["models"]![0]!["type"]!.GetValue<string>());
		Assert.False(root["providers"]!["images"]!.AsObject().ContainsKey("models"));
	}

	[Fact]
	public void AddMissingModelsReturnsSameObjectWhenNothingIsNew()
	{
		var root = JsonNode.Parse("""{"providers":{"local":{"models":[{"id":"keep"}]}}}""")!.AsObject();

		var (next, added) = ConfigurationModels.AddMissingModels(root, "local", [new RemoteModelInfo { Id = "keep" }]);

		Assert.Equal(0, added);
		Assert.Same(root, next);
	}

	[Fact]
	public void RepairFetchedImageModelsOnlyFixesLegacyEntriesWithoutType()
	{
		var root = JsonNode.Parse("""
			{"providers":{"local":{"models":[
				{"id":"nano","input":["text"]},
				{"id":"custom","type":"chat"},
				{"id":"done","type":"image"},
				{"id":"legacy-image","type":"image","input":["text"]}
			]}}}
			""")!.AsObject();

		var (next, repaired) = ConfigurationModels.RepairFetchedImageModels(root, "local",
		[
			new RemoteModelInfo { Id = "nano", Type = ModelType.Image, Input = ["text", "image"], Api = "custom-image-api" },
			new RemoteModelInfo { Id = "custom", Type = ModelType.Image, Input = ["text", "image"] },
			new RemoteModelInfo { Id = "done", Type = ModelType.Image },
			new RemoteModelInfo { Id = "legacy-image", Type = ModelType.Image, Api = "custom-image-api", Input = ["text", "image"] },
		]);

		Assert.Equal(2, repaired);
		var models = next["providers"]!["local"]!["models"]!.AsArray();
		Assert.Equal("image", models[0]!["type"]!.GetValue<string>());
		Assert.Equal("custom-image-api", models[0]!["api"]!.GetValue<string>());
		Assert.Equal(["text", "image"], models[0]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Equal("chat", models[1]!["type"]!.GetValue<string>());
		Assert.Equal("image", models[2]!["type"]!.GetValue<string>());
		// 显式 type:image 的上一版条目也要补 api/input。
		Assert.Equal("custom-image-api", models[3]!["api"]!.GetValue<string>());
		Assert.Equal(["text", "image"], models[3]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Null(root["providers"]!["local"]!["models"]![0]!["type"]);
	}

	[Fact]
	public void EnrichRemoteModelsMatchesDeepSeekFamilyNames()
	{
		// 中转站把官方模型写成 huggingface 风格或带 latest/num 后缀，精确 id 不中时按家族键匹配。
		var known = new[]
		{
			new Model
			{
				Provider = "deepseek",
				Id = "deepseek-v4.1-flash",
				Input = ["text", "image"],
				Reasoning = true,
				ContextWindow = 1_000_000,
				MaxTokens = 384_000,
				ThinkingLevelMap = new Dictionary<string, string?> { ["low"] = "low", ["high"] = "high" },
			},
			new Model
			{
				Provider = "deepseek",
				Id = "deepseek-flash",
				Input = ["text", "image"],
				ContextWindow = 1_000_000,
			},
		};

		var enriched = ConfigurationModels.EnrichRemoteModels(known, "relay",
		[
			new RemoteModelInfo { Id = "deepseek-ai/DeepSeek-V4.1-Flash" },
			new RemoteModelInfo { Id = "~deepseek/deepseek-flash-latest" },
			new RemoteModelInfo { Id = "deepseek-v4.1-pro" },
		]);

		Assert.Equal(1_000_000, enriched[0].ContextWindow);
		Assert.Equal(384_000, enriched[0].MaxTokens);
		Assert.True(enriched[0].Reasoning);
		Assert.Equal(["text", "image"], enriched[0].Input);
		Assert.Equal("low", enriched[0].ThinkingLevelMap!["low"]);

		// ~deepseek/deepseek-flash-latest 归一到 deepseek-flash。
		Assert.Equal(1_000_000, enriched[1].ContextWindow);
		// 家族键不相等时不能误配到别的 deepseek 模型。
		Assert.Null(enriched[2].ContextWindow);
	}

	[Fact]
	public void UpsertProviderFillsDeepSeekRelayCompatDefaults()
	{
		var root = JsonNode.Parse("{\"providers\":{}}")!.AsObject();

		var next = ConfigurationModels.UpsertProvider(
			root, null, "deepseek-relay", "https://relay.example.test/v1", "openai-completions", "k");

		var compat = next["providers"]!["deepseek-relay"]!["compat"]!.AsObject();
		Assert.True(compat["requiresReasoningContentOnAssistantMessages"]!.GetValue<bool>());
		Assert.False(compat["supportsDeveloperRole"]!.GetValue<bool>());
		// 非官方中转不写 thinking 开关，保留端点自己的协议。
		Assert.False(compat.ContainsKey("thinkingFormat"));
	}

	[Fact]
	public void UpsertProviderRespectsExplicitDeepSeekCompatAndDetectsByModelId()
	{
		var root = JsonNode.Parse("{\"providers\":{\"relay\":{\"baseUrl\":\"https://relay.example.test/v1\",\"api\":\"openai-completions\",\"models\":[]}}}")!.AsObject();
		var withModel = ConfigurationModels.UpsertModel(
			root, "relay", null, "deepseek-v4.1-flash", "Flash", 1000, 100, true, false);
		// 自定义域名中转只补两个安全默认（开发角色与 reasoning_content 回放），
		// 不猜 thinkingFormat，免得把 OpenRouter 一类的原生 reasoning 协议改成 DeepSeek 开关。
		var relayCompat = withModel["providers"]!["relay"]!["models"]![0]!["compat"]!.AsObject();
		Assert.True(relayCompat["requiresReasoningContentOnAssistantMessages"]!.GetValue<bool>());
		Assert.False(relayCompat["supportsDeveloperRole"]!.GetValue<bool>());
		Assert.False(relayCompat.ContainsKey("thinkingFormat"));

		var explicitRoot = JsonNode.Parse("{\"providers\":{}}")!.AsObject();
		var next = ConfigurationModels.UpsertProvider(
			explicitRoot, null, "deepseek", "https://api.deepseek.com/v1", "openai-completions", "k",
			compat: new Dictionary<string, bool?>
			{
				["requiresReasoningContentOnAssistantMessages"] = false,
				["supportsDeveloperRole"] = true,
			});
		var compat = next["providers"]!["deepseek"]!["compat"]!.AsObject();
		Assert.False(compat["requiresReasoningContentOnAssistantMessages"]!.GetValue<bool>());
		Assert.True(compat["supportsDeveloperRole"]!.GetValue<bool>());
		Assert.Equal("deepseek", compat["thinkingFormat"]!.GetValue<string>());
	}

	[Fact]
	public void EnrichRemoteModelsFillsOnlyMissingEndpointFields()
	{
		var known = new[]
		{
			new Model
			{
				Provider = "openai",
				Id = "gpt-5",
				Input = ["text", "image"],
				Reasoning = true,
				ContextWindow = 400000,
				MaxTokens = 128000,
				ThinkingLevelMap = new Dictionary<string, string?> { ["xhigh"] = "xhigh" },
			},
			new Model { Provider = "openrouter", Id = "openai/gpt-image-2", Type = ModelType.Image, Input = ["text", "image"] },
		};

		var enriched = ConfigurationModels.EnrichRemoteModels(known, "custom",
		[
			new RemoteModelInfo { Id = "gpt-5", Name = "GPT-5" },
			new RemoteModelInfo { Id = "openai/gpt-image-2" },
			new RemoteModelInfo { Id = "mystery" },
			new RemoteModelInfo { Id = "gpt-5", Type = ModelType.Chat, Input = ["text"], Reasoning = false, ContextWindow = 1000 },
		]);

		var gpt = enriched[0];
		Assert.Equal(["text", "image"], gpt.Input);
		Assert.True(gpt.Reasoning);
		Assert.Equal(400000, gpt.ContextWindow);
		Assert.Equal(128000, gpt.MaxTokens);
		Assert.Equal("xhigh", gpt.ThinkingLevelMap!["xhigh"]);

		// 不同 provider 下 id 完全一致时也能补图像类型。
		Assert.Equal(ModelType.Image, enriched[1].Type);
		Assert.Equal(["text", "image"], enriched[1].Input);

		Assert.Null(enriched[2].Type);
		Assert.Null(enriched[2].ContextWindow);

		// 端点实报值优先，目录只补空。
		Assert.Equal(ModelType.Chat, enriched[3].Type);
		Assert.Equal(["text"], enriched[3].Input);
		Assert.False(enriched[3].Reasoning);
		Assert.Equal(1000, enriched[3].ContextWindow);
		Assert.Equal(1000, enriched[3].MaxTokens);
	}

	[Fact]
	public void InputSuggestionsOnlyCoverModelsMissingImageInput()
	{
		var root = JsonNode.Parse("""
			{"providers":{"gateway":{"models":[
				{"id":"text-only","input":["text"]},
				{"id":"already-image","input":["text","image"]},
				{"id":"no-input"},
				{"id":"custom-chat","input":["text"]},
				{"id":"endpoint-vision","input":["text"]}
			]}}}
			""")!.AsObject();
		var known = new[]
		{
			new Model { Provider = "upstream", Id = "text-only", Input = ["text", "image"] },
			new Model { Provider = "upstream", Id = "already-image", Input = ["text", "image"] },
			new Model { Provider = "upstream", Id = "no-input", Input = ["text", "image"] },
			new Model { Provider = "upstream", Id = "fresh-vision", Input = ["text", "image"] },
		};

		var suggestions = ConfigurationModels.InputSuggestions(root, "gateway", known,
		[
			new RemoteModelInfo { Id = "text-only", Input = ["text"] },
			new RemoteModelInfo { Id = "already-image", Input = ["text", "image"] },
			new RemoteModelInfo { Id = "no-input", Input = ["text"] },
			// 目录没有这个 id，无从建议。
			new RemoteModelInfo { Id = "custom-chat", Input = ["text"] },
			// 端点自己报了图片：已配置的补一下，未配置的按端点写就行。
			new RemoteModelInfo { Id = "endpoint-vision", Input = ["text", "image"] },
			new RemoteModelInfo { Id = "fresh-vision", Input = ["text"] },
			new RemoteModelInfo { Id = "painter", Type = ModelType.Image },
		]);

		var byId = suggestions.ToDictionary(static item => item.Id);
		Assert.Equal(4, suggestions.Count);
		Assert.Equal(RemoteInputSuggestionSource.Catalog, byId["text-only"].Source);
		Assert.Equal(RemoteInputSuggestionSource.Catalog, byId["no-input"].Source);
		Assert.Equal(RemoteInputSuggestionSource.Catalog, byId["fresh-vision"].Source);
		Assert.Equal(RemoteInputSuggestionSource.Endpoint, byId["endpoint-vision"].Source);

		// 已有图片、图像生成模型、目录不认识的 id 都不出建议。
		Assert.False(byId.ContainsKey("already-image"));
		Assert.False(byId.ContainsKey("painter"));
		Assert.False(byId.ContainsKey("custom-chat"));
	}

	[Fact]
	public void InputSuggestionsIgnoreTheProvidersOwnMirrorEntry()
	{
		// 真实形状：模型目录把 models.json 的条目也烘进来了，同 provider 同名条目是待修的那份配置。
		var root = JsonNode.Parse("""
			{"providers":{"gateway":{"models":[{"id":"minimax-m4","input":["text"]}]}}}
			""")!.AsObject();
		var known = new[]
		{
			new Model { Provider = "gateway", Id = "minimax-m4", Input = ["text"] },
			new Model { Provider = "opencode-go", Id = "minimax-m4", Input = ["text", "image"] },
		};

		var suggestion = Assert.Single(ConfigurationModels.InputSuggestions(root, "gateway", known,
			[new RemoteModelInfo { Id = "minimax-m4", Input = ["text"] }]));

		Assert.Equal(RemoteInputSuggestionSource.Catalog, suggestion.Source);
	}

	[Fact]
	public void InputSuggestionsCompareAgainstConfiguredEntriesOnly()
	{
		var root = JsonNode.Parse("""{"providers":{"gateway":{"models":[]}}}""")!.AsObject();
		var known = new[] { new Model { Provider = "upstream", Id = "minimax-m4", Input = ["text", "image"] } };

		// 配置里还没这条、端点也只报文本：勾选时按建议新建。
		var suggestions = ConfigurationModels.InputSuggestions(root, "gateway", known,
			[new RemoteModelInfo { Id = "minimax-m4", Input = ["text"] }]);

		var suggestion = Assert.Single(suggestions);
		Assert.Equal("minimax-m4", suggestion.Name);
	}

	[Fact]
	public void AddImageInputOnlyWidensCheckedModels()
	{
		var root = JsonNode.Parse("""
			{"providers":{"gateway":{"models":[
				{"id":"a","input":["text"]},
				{"id":"b","input":["text","image"]},
				{"id":"c","input":["text"]},
				{"id":"d"}
			]}}}
			""")!.AsObject();

		var (next, updated) = ConfigurationModels.AddImageInput(root, "gateway",
			new HashSet<string>(["a", "b", "d", "missing"], StringComparer.Ordinal));

		Assert.Equal(2, updated);
		var models = next["providers"]!["gateway"]!["models"]!.AsArray();
		Assert.Equal(["text", "image"], models[0]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Equal(["text", "image"], models[1]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		// 没勾选的保持文本。
		Assert.Equal(["text"], models[2]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Equal(["text", "image"], models[3]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Equal(["text"], root["providers"]!["gateway"]!["models"]![0]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));

		// 没有可改的条目时返回原对象，不用克隆。
		var (same, none) = ConfigurationModels.AddImageInput(root, "gateway", new HashSet<string>(["zzz"], StringComparer.Ordinal));
		Assert.Equal(0, none);
		Assert.Same(root, same);
	}

	[Fact]
	public void AddMissingModelsWritesImageInputForApprovedIds()
	{
		var root = JsonNode.Parse("""{"providers":{"gateway":{"models":[]}}}""")!.AsObject();

		var (next, added) = ConfigurationModels.AddMissingModels(root, "gateway",
			[
				new RemoteModelInfo { Id = "minimax-m4", Input = ["text"] },
				new RemoteModelInfo { Id = "plain", Input = ["text"] },
			],
			imageInput: new HashSet<string>(["minimax-m4"], StringComparer.Ordinal));

		Assert.Equal(2, added);
		var models = next["providers"]!["gateway"]!["models"]!.AsArray();
		Assert.Equal(["text", "image"], models[0]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
		Assert.Equal(["text"], models[1]!["input"]!.AsArray().Select(static item => item!.GetValue<string>()));
	}

	[Fact]
	public void EnrichRemoteModelsFillsApiOnlyFromTheSameProvider()
	{
		var known = new[]
		{
			new Model { Provider = "custom", Id = "custom-image", Api = "custom-image-api", Type = ModelType.Image },
			new Model { Provider = "other", Id = "shared", Api = "other-api" },
		};

		var enriched = ConfigurationModels.EnrichRemoteModels(known, "custom",
		[
			new RemoteModelInfo { Id = "custom-image" },
			new RemoteModelInfo { Id = "shared" },
			new RemoteModelInfo { Id = "custom-image", Api = "endpoint-api" },
		]);

		Assert.Equal("custom-image-api", enriched[0].Api);
		// 跨 provider 的同名 id 不抄协议。
		Assert.Null(enriched[1].Api);
		// 端点实报优先。
		Assert.Equal("endpoint-api", enriched[2].Api);
	}

	[Fact]
	public void ProviderHeadersResolveTemplatesAndSkipInvalidValues()
	{
		var name = "PIWEFT_TEST_HEADER_" + Guid.NewGuid().ToString("N");
		Environment.SetEnvironmentVariable(name, "resolved");
		try
		{
			var provider = JsonNode.Parse("{\"headers\":{\"X-Token\":\"${" + name + "}\",\"Y\":42,\" \":\"ignored\"}}")!.AsObject();

			var headers = ConfigurationModels.ProviderHeaders(provider);

			Assert.NotNull(headers);
			Assert.Equal("resolved", headers["X-Token"]);
			Assert.False(headers.ContainsKey("Y"));
			Assert.False(headers.ContainsKey(" "));
		}
		finally
		{
			Environment.SetEnvironmentVariable(name, null);
		}
	}

	[Fact]
	public async Task ProviderApiKeyPrefersInlineThenCredentialChain()
	{
		var agentDir = Path.Combine(_root, "agent");
		var scoped = "PIWEFT_TEST_SCOPED_" + Guid.NewGuid().ToString("N");
		Directory.CreateDirectory(agentDir);
		File.WriteAllText(Path.Combine(agentDir, "auth.json"), new JsonObject
		{
			["local"] = new JsonObject { ["type"] = "api_key", ["key"] = "stored-key" },
			["scoped"] = new JsonObject
			{
				["type"] = "api_key",
				["key"] = $"${{{scoped}}}",
				["env"] = new JsonObject { [scoped] = "scoped-key" },
			},
		}.ToJsonString());

		var inline = JsonNode.Parse("""{"apiKey":"inline-key"}""")!.AsObject();
		Assert.Equal("inline-key", await ConfigurationModels.ProviderApiKeyAsync(inline, "local", agentDir));

		var fallback = JsonNode.Parse("{}")!.AsObject();
		Assert.Equal("stored-key", await ConfigurationModels.ProviderApiKeyAsync(fallback, "local", agentDir));
		Assert.Null(await ConfigurationModels.ProviderApiKeyAsync(fallback, "missing", agentDir));
		// auth.json 的 credential env 优先于进程环境，与真实会话的凭据链一致。
		Assert.Equal("scoped-key", await ConfigurationModels.ProviderApiKeyAsync(fallback, "scoped", agentDir));

		// 模板展开为空时与真实会话一致：回落到 auth.json。
		var unset = JsonNode.Parse("""{"apiKey":"${PIWEFT_TEST_UNSET_KEY}"}""")!.AsObject();
		Assert.Equal("stored-key", await ConfigurationModels.ProviderApiKeyAsync(unset, "local", agentDir));

		var name = "PIWEFT_TEST_KEY_" + Guid.NewGuid().ToString("N");
		Environment.SetEnvironmentVariable(name, "from-env");
		try
		{
			var templated = JsonNode.Parse("{\"apiKey\":\"${" + name + "}\"}")!.AsObject();
			Assert.Equal("from-env", await ConfigurationModels.ProviderApiKeyAsync(templated, "other", agentDir));
		}
		finally
		{
			Environment.SetEnvironmentVariable(name, null);
		}
	}

	[Fact]
	public void CredentialChangePreservesOtherProvidersAndRejectsOAuthReplacement()
	{
		var root = JsonNode.Parse("""{"other":{"type":"oauth","access":"hidden"},"local":{"type":"api_key","key":"old","env":{"X":"y"}}}""")!.AsObject();
		var next = ConfigurationModels.SetApiKey(root, "local", "new");
		Assert.Equal("hidden", next["other"]!["access"]!.GetValue<string>());
		Assert.Equal("y", next["local"]!["env"]!["X"]!.GetValue<string>());
		Assert.Throws<ArgumentException>(() => ConfigurationModels.SetApiKey(root, "other", "replacement"));
	}

	[Fact]
	public void BadFileCanBeRepairedButNotSilentlyReplacedByAForm()
	{
		var store = Store;
		var file = store.Read(ConfigFile.Settings);
		Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
		File.WriteAllText(file.Path, "bad");
		file = store.Read(ConfigFile.Settings);
		Assert.NotNull(file.Error);
		Assert.Throws<ArgumentException>(() => file.Parse());
		Assert.Null(store.Save(file, "{}").Error);
	}

	public void Dispose()
	{
		if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
	}
}

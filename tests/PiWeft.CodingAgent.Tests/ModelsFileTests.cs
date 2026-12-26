using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Utils;
using PiWeft.CodingAgent.Models;
using PiWeft.CodingAgent.Settings;
using Xunit;

namespace PiWeft.CodingAgent.Tests;

public class ModelsFileTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "piweft-models-" + Guid.NewGuid().ToString("N")[..8]);

	public ModelsFileTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}

		GC.SuppressFinalize(this);
	}

	private string AgentDir => Path.Combine(_root, "agent");

	private string ProjectCwd => Path.Combine(_root, "project");

	private void WriteUser(string json)
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "models.json"), json);
	}

	private void WriteProject(string json)
	{
		Directory.CreateDirectory(Path.Combine(ProjectCwd, ".pi"));
		File.WriteAllText(Path.Combine(ProjectCwd, ".pi", "models.json"), json);
	}

	[Fact]
	public void Load_ParsesVirtualModelRoutes()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "router": {
			      "models": [
			        {
			          "id": "auto",
			          "name": "Auto",
			          "contextWindow": 64000,
			          "virtual": {
			            "model": "ollama/qwen2.5-coder:7b",
			            "thinkingLevel": "high",
			            "thinkingLevels": ["off", "high"],
			            "input": ["text"]
			          }
			        }
			      ]
			    }
			  }
			}
			""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);

		Assert.Empty(applied.Models);
		var definition = Assert.Single(applied.VirtualModels);
		Assert.Equal("router", definition.Provider);
		Assert.Equal("auto", definition.Id);
		Assert.Equal("Auto", definition.Name);
		Assert.Equal(64000, definition.ContextWindow);
		Assert.Equal(["off", "high"], definition.ThinkingLevels);
		Assert.Equal(["text"], definition.Input);
	}

	[Fact]
	public void Load_ReportsInvalidModelsJson()
	{
		// 类型写错时以前只会表现成「模型找不到」，现在要直接说清是哪个文件、哪一项。
		WriteUser("""{"providers":{"demo":{"models":[{"id":"x","contextWindow":"32000"}]}}}""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);

		Assert.Empty(applied.Models);
		var diagnostic = Assert.Single(applied.Diagnostics);
		Assert.Contains("models.json", diagnostic);
		Assert.Contains("contextWindow", diagnostic);
	}

	[Fact]
	public async Task Load_ParsesDynamicVirtualRoute()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "router": {
			      "models": [
			        {
			          "id": "auto",
			          "name": "Auto",
			          "virtual": {
			            "thinkingLevels": ["off", "high"],
			            "route": "return { model: ctx.modelRegistry.find('p', request.thinkingLevel === 'high' ? 'b' : 'a'), thinkingLevel: 'off', state: { seen: request.reason } };"
			          }
			        }
			      ]
			    }
			  }
			}
			""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);
		var definition = Assert.Single(applied.VirtualModels);
		var registry = new ModelRegistry();
		registry.Add(ScriptedSessions.Model("a") with { Provider = "p", Id = "a" });
		registry.Add(ScriptedSessions.Model("b") with { Provider = "p", Id = "b" });
		registry.AddVirtual(definition);

		var route = await definition.Route(new VirtualModelRequest
		{
			Model = registry.Get("router", "auto")!,
			ThinkingLevel = "high",
			Reason = VirtualRouteReason.User,
			Messages = [],
			Registry = registry,
		}, CancellationToken.None);

		Assert.Equal("p", route.Model.Provider);
		Assert.Equal("b", route.Model.Id);
		Assert.Equal("off", route.ThinkingLevel);
		Assert.Equal("user", route.State!["seen"]!.GetValue<string>());
	}

	[Fact]
	public void Load_AddsACompatibleEndpoint()
	{
		WriteUser(
			"""
			{
			  "$schema": "https://pi.dev/schemas/models.schema.json",
			  "providers": {
			    "ollama": {
			      "baseUrl": "http://localhost:11434/v1",
			      "api": "openai-completions",
			      "apiKey": "ollama",
			      "models": [
			        { "id": "qwen2.5-coder:7b", "name": "Qwen 2.5 Coder", "reasoning": false, "contextWindow": 32768, "maxTokens": 8192 }
			      ]
			    }
			  }
			}
			""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);

		var model = Assert.Single(applied.Models);
		Assert.Equal("ollama", model.Provider);
		Assert.Equal("qwen2.5-coder:7b", model.Id);
		Assert.Equal("Qwen 2.5 Coder", model.Name);
		Assert.Equal("openai-completions", model.Api);
		Assert.Equal("http://localhost:11434/v1", model.BaseUrl);
		Assert.Equal(32768, model.ContextWindow);
		Assert.Equal(8192, model.MaxTokens);
		Assert.Equal("ollama", applied.ApiKeys["ollama"]);
	}

	[Fact]
	public void Load_ProviderApiAndBaseUrlAreDefaultsForTheModels()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "local": {
			      "baseUrl": "http://localhost:8080/v1",
			      "api": "openai-completions",
			      "headers": { "X-Proxy": "yes" },
			      "models": [
			        { "id": "a" },
			        { "id": "b", "api": "anthropic-messages", "baseUrl": "http://localhost:8081" }
			      ]
			    }
			  }
			}
			""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);

		var a = applied.Models.Single(static m => m.Id == "a");
		Assert.Equal("openai-completions", a.Api);
		Assert.Equal("http://localhost:8080/v1", a.BaseUrl);
		Assert.Equal("yes", a.Headers!["X-Proxy"]);
		// A model without a name falls back to its id.
		Assert.Equal("a", a.Name);

		// A model may override the provider defaults.
		var b = applied.Models.Single(static m => m.Id == "b");
		Assert.Equal("anthropic-messages", b.Api);
		Assert.Equal("http://localhost:8081", b.BaseUrl);
	}

	[Fact]
	public void Load_InterpolatesEnvironmentVariablesInKeysAndHeaders()
	{
		Environment.SetEnvironmentVariable("MODELS_TEST_KEY", "secret-key");
		try
		{
			WriteUser(
				"""
				{
				  "providers": {
				    "proxy": {
				      "baseUrl": "https://proxy.example.test/v1",
				      "api": "openai-completions",
				      "apiKey": "${MODELS_TEST_KEY}",
				      "models": [ { "id": "gpt-x" } ]
				    }
				  }
				}
				""");

			var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);
			Assert.Equal("secret-key", applied.ApiKeys["proxy"]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("MODELS_TEST_KEY", null);
		}
	}

	[Fact]
	public void Load_ProjectProvidersReplaceUserProviders()
	{
		WriteUser("""{"providers":{"shared":{"baseUrl":"https://user.example/v1","api":"openai-completions","models":[{"id":"user-model"}]}}}""");
		WriteProject("""{"providers":{"shared":{"baseUrl":"https://project.example/v1","api":"openai-completions","models":[{"id":"project-model"}]}}}""");

		var applied = ModelsFileLoader.Load(ProjectCwd, AgentDir);

		var model = Assert.Single(applied.Models);
		Assert.Equal("project-model", model.Id);
		Assert.Equal("https://project.example/v1", model.BaseUrl);
	}

	[Fact]
	public void Load_WithoutFiles_ReturnsNothing()
	{
		var applied = ModelsFileLoader.Load(ProjectCwd, Path.Combine(_root, "missing"));

		Assert.Empty(applied.Models);
		Assert.Empty(applied.ApiKeys);
	}

	[Fact]
	public void Load_ModelOverrideChangesMetadataOfACatalogModel()
	{
		WriteUser(
			"""
			{
			  "modelOverrides": {
			    "claude-sonnet-5": { "name": "Sonnet (proxied)", "maxTokens": 1234 }
			  }
			}
			""");

		var registry = ModelRegistry.LoadDefault();
		var before = registry.Resolve("anthropic", "claude-sonnet-5");
		Assert.NotNull(before);

		var applied = ModelsFileLoader.ApplyOverrides(
			registry,
			ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir)),
			ModelsFileLoader.Read(ModelsFileLoader.ProjectPath(ProjectCwd)));

		// The id may exist on several providers; each match is overridden.
		Assert.True(applied >= 1);

		var after = registry.Resolve("anthropic", "claude-sonnet-5")!;
		Assert.Equal("Sonnet (proxied)", after.Name);
		Assert.Equal(1234, after.MaxTokens);
		// Fields the override does not mention are untouched.
		Assert.Equal(before!.ContextWindow, after.ContextWindow);
		Assert.Equal(before.Api, after.Api);
	}

	[Fact]
	public void ModelOverrideCanChangeApiBaseUrlAndType()
	{
		WriteUser(
			"""
			{
			  "modelOverrides": {
			    "claude-sonnet-5": {
			      "api": "custom-api",
			      "baseUrl": "https://proxy.example.test/v1",
			      "type": "image"
			    }
			  }
			}
			""");

		var registry = ModelRegistry.LoadDefault();
		var applied = ModelsFileLoader.ApplyOverrides(
			registry,
			ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir)),
			ModelsFileLoader.Read(ModelsFileLoader.ProjectPath(ProjectCwd)));

		Assert.True(applied >= 1);
		var model = registry.Resolve("anthropic", "claude-sonnet-5")!;
		Assert.Equal("custom-api", model.Api);
		Assert.Equal("https://proxy.example.test/v1", model.BaseUrl);
		Assert.Equal(ModelType.Image, model.Type);
		Assert.Equal(["image"], model.Output);
	}

	[Fact]
	public void ModelOverrideConvertingImageToChatClearsOldImageOutput()
	{
		var registry = new ModelRegistry();
		registry.Add(new Model
		{
			Provider = "p",
			Id = "img",
			Type = ModelType.Image,
			Api = "openrouter-images",
			Output = ["image"],
		});
		WriteUser("""
			{
			  "providers": {
			    "p": {
			      "api": "openai-completions",
			      "baseUrl": "https://p.example.test/v1",
			      "imageModelOverrides": { "img": { "type": "chat" } }
			    }
			  }
			}
			""");

		var applied = ModelsFileLoader.ApplyOverrides(
			registry,
			ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir)),
			null);

		Assert.Equal(1, applied);
		var chat = registry.Get("p", "img", ModelType.Chat)!;
		Assert.Null(chat.Output);
		Assert.Null(registry.Get("p", "img", ModelType.Image));
	}

	[Fact]
	public void ApplyOverrides_IgnoresUnknownIds()
	{
		var registry = ModelRegistry.LoadDefault();
		var file = new ModelsFile
		{
			ModelOverrides = new Dictionary<string, ModelsOverrideEntry>
			{
				["not-a-real-model"] = new() { Name = "x" },
			},
		};

		Assert.Equal(0, ModelsFileLoader.ApplyOverrides(registry, file, null));
	}


	[Fact]
	public void ProviderLevelModelOverridesApplyToCatalogModels()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "anthropic": {
			      "modelOverrides": {
			        "claude-sonnet-5": { "name": "Provider override", "maxTokens": 777 }
			      }
			    }
			  }
			}
			""");

		var registry = ModelRegistry.LoadDefault();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));

		Assert.True(ModelsFileLoader.ApplyOverrides(registry, file, null) >= 1);
		var model = registry.Resolve("anthropic", "claude-sonnet-5")!;
		Assert.Equal("Provider override", model.Name);
		Assert.Equal(777, model.MaxTokens);
	}

	[Fact]
	public void ProviderLevelModelOverridesDoNotLeakAcrossProviders()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "p1": {
			      "models": [{ "id": "shared", "name": "P1" }],
			      "modelOverrides": { "shared": { "name": "P1 override" } }
			    },
			    "p2": {
			      "models": [{ "id": "shared", "name": "P2" }]
			    }
			  }
			}
			""");

		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir))!;
		var registry = ModelRegistry.LoadDefault();
		foreach (var model in ModelsFileLoader.Load(file, null).Models) registry.Add(model);

		Assert.Equal(1, ModelsFileLoader.ApplyOverrides(registry, file, null));
		Assert.Equal("P1 override", registry.Resolve("p1", "shared")!.Name);
		Assert.Equal("P2", registry.Resolve("p2", "shared")!.Name);
	}

	[Fact]
	public void ProviderLevelModelOverridesAreAppliedWithoutRootOverrides()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "p1": {
			      "models": [{ "id": "shared", "name": "P1" }],
			      "modelOverrides": { "shared": { "name": "P1 override" } }
			    }
			  }
			}
			""");

		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir))!;
		var registry = ModelRegistry.LoadDefault();
		var applied = ModelsFileLoader.Load(file, null);
		Assert.True(applied.OverrideCount > 0);
		foreach (var model in applied.Models) registry.Add(model);

		Assert.Equal(1, ModelsFileLoader.ApplyOverrides(registry, file, null));
		Assert.Equal("P1 override", registry.Resolve("p1", "shared")!.Name);
	}

	[Fact]
	public void ProviderBaseUrlAppliesToBuiltInModels()
	{
		WriteUser("""{"providers":{"anthropic":{"baseUrl":"https://proxy.example.test/v1"}}}""");

		var registry = ModelRegistry.LoadDefault();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));
		Assert.True(ModelsFileLoader.ApplyProviderSettings(registry, file, null) > 0);

		Assert.Equal("https://proxy.example.test/v1", registry.Resolve("anthropic", "claude-sonnet-5")!.BaseUrl);
	}

	[Fact]
	public void ProviderHeadersApplyToBuiltInModelsWithoutOverridingModelHeaders()
	{
		WriteUser("""{"providers":{"anthropic":{"headers":{"X-App-URL":"https://piweft.example/","X-Provider":"yes"}}}}""");

		var registry = ModelRegistry.LoadDefault();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));
		Assert.True(ModelsFileLoader.ApplyProviderSettings(registry, file, null) > 0);

		var model = registry.Resolve("anthropic", "claude-sonnet-5")!;
		Assert.Equal("https://piweft.example/", model.Headers!["X-App-URL"]);
		Assert.Equal("yes", model.Headers["X-Provider"]);
	}

	[Fact]
	public void ProviderAuthHeaderAppliesToBuiltInAndCustomModels()
	{
		WriteUser("""{"providers":{"anthropic":{"authHeader":true,"models":[{"id":"custom-with-auth","api":"anthropic-messages"}]}}}""");

		var registry = ModelRegistry.LoadDefault();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));
		Assert.True(ModelsFileLoader.ApplyProviderSettings(registry, file, null) > 0);
		Assert.True(registry.Resolve("anthropic", "claude-sonnet-5")!.AuthHeader);

		var custom = ModelsFileLoader.Load(AgentDir, AgentDir).Models.Single(model => model.Id == "custom-with-auth");
		Assert.True(custom.AuthHeader);
	}

	[Fact]
	public void ProviderHeadersApplyToCachedCatalogModels()
	{
		Directory.CreateDirectory(AgentDir);
		File.WriteAllText(Path.Combine(AgentDir, "models-store.json"), """
			{"providers":{"anthropic":{"lastModified":4102444800000,"models":[{"id":"cached-catalog-model","name":"Cached","api":"anthropic-messages","provider":"anthropic","baseUrl":"https://api.anthropic.com","headers":{"X-Existing":"model"}}]}}}
			""");
		var registry = ModelRegistry.LoadDefault();
		ModelCatalogStore.LoadCached(registry, AgentDir);
		var file = new ModelsFile
		{
			Providers = new Dictionary<string, ModelsProviderEntry>
			{
				["anthropic"] = new()
				{
					Headers = new Dictionary<string, string> { ["X-Provider"] = "yes" },
				},
			},
		};

		ModelsFileLoader.ApplyProviderSettings(registry, file, null);
		var model = registry.Resolve("anthropic", "cached-catalog-model")!;
		Assert.Equal("yes", model.Headers!["X-Provider"]);
		Assert.Equal("model", model.Headers["X-Existing"]);
	}

	[Fact]
	public void PartialCostOverrideKeepsUnmentionedRates()
	{
		var registry = ModelRegistry.LoadDefault();
		var before = registry.Resolve("anthropic", "claude-sonnet-5")!;
		var file = new ModelsFile
		{
			Providers = new Dictionary<string, ModelsProviderEntry>
			{
				["anthropic"] = new()
				{
					ModelOverrides = new Dictionary<string, ModelsOverrideEntry>
					{
						["claude-sonnet-5"] = new() { Cost = new ModelCostPatch { Input = 99 } },
					},
				},
			},
		};

		ModelsFileLoader.ApplyOverrides(registry, file, null);
		var after = registry.Resolve("anthropic", "claude-sonnet-5")!;

		Assert.Equal(99, after.Cost.Input);
		Assert.Equal(before.Cost.Output, after.Cost.Output);
		Assert.Equal(before.Cost.CacheRead, after.Cost.CacheRead);
	}

	[Fact]
	public void Load_DeepSeekRelayGetsCompatDefaults()
	{
		// 自定义域名中转站常不转发 DeepSeek 的开发角色与 reasoning_content 回放要求；
		// 按供应商/BaseUrl/模型名识别后自动补默认，否则会 400。
		WriteUser(
			"""
			{
			  "providers": {
			    "relay": {
			      "baseUrl": "https://relay.example.test/v1",
			      "api": "openai-completions",
			      "models": [ { "id": "deepseek-v4.1-flash", "reasoning": true } ]
			    }
			  }
			}
			""");

		var model = ModelsFileLoader.Load(ProjectCwd, AgentDir).Models.Single();
		Assert.True(ModelCompat.FlagOr(model, "requiresReasoningContentOnAssistantMessages", false));
		Assert.False(ModelCompat.FlagOr(model, "supportsDeveloperRole", true));
	}

	[Fact]
	public void Load_DeepSeekRelayKeepsExplicitCompatFlags()
	{
		// 用户显式写的 false 是「我知道不需要」的表态，不能被自动补全覆盖。
		WriteUser(
			"""
			{
			  "providers": {
			    "relay": {
			      "baseUrl": "https://deepseek-relay.example.test/v1",
			      "api": "openai-completions",
			      "compat": { "requiresReasoningContentOnAssistantMessages": false, "supportsDeveloperRole": true },
			      "models": [ { "id": "deepseek-v4-pro", "reasoning": true } ]
			    }
			  }
			}
			""");

		var model = ModelsFileLoader.Load(ProjectCwd, AgentDir).Models.Single();
		Assert.False(ModelCompat.FlagOr(model, "requiresReasoningContentOnAssistantMessages", true));
		Assert.True(ModelCompat.FlagOr(model, "supportsDeveloperRole", false));
	}

	[Fact]
	public void Load_OfficialDeepSeekGetsThinkingSwitchDefaults()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "deepseek": {
			      "baseUrl": "https://api.deepseek.com",
			      "api": "openai-completions",
			      "models": [ { "id": "deepseek-v4-pro", "reasoning": true } ]
			    }
			  }
			}
			""");

		var model = ModelsFileLoader.Load(ProjectCwd, AgentDir).Models.Single();
		Assert.Equal("deepseek", ModelCompat.Text(model, "thinkingFormat"));
		Assert.Equal("max_tokens", ModelCompat.Text(model, "maxTokensField"));
		Assert.False(ModelCompat.FlagOr(model, "supportsStore", true));
	}

	[Fact]
	public void Load_QwenFormatRelayIsNotTouchedByDeepSeekDefaults()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "qwen-token-plan": {
			      "baseUrl": "https://dashscope.example.test/v1",
			      "api": "openai-completions",
			      "models": [ { "id": "deepseek-v4.1-flash", "reasoning": true, "compat": { "thinkingFormat": "qwen" } } ]
			    }
			  }
			}
			""");

		var model = ModelsFileLoader.Load(ProjectCwd, AgentDir).Models.Single();
		Assert.Equal("qwen", ModelCompat.Text(model, "thinkingFormat"));
		Assert.Null(ModelCompat.Flag(model, "requiresReasoningContentOnAssistantMessages"));
	}

	[Fact]
	public void Load_CustomModelsJoinTheRegistryAlongsideTheCatalog()
	{
		WriteUser("""{"providers":{"local":{"baseUrl":"http://localhost:1234/v1","api":"openai-completions","models":[{"id":"my-local"}]}}}""");

		var registry = ModelRegistry.LoadDefault();
		var catalogCount = registry.Count;

		foreach (var model in ModelsFileLoader.Load(ProjectCwd, AgentDir).Models)
		{
			registry.Add(model);
		}

		Assert.Equal(catalogCount + 1, registry.Count);
		Assert.Equal("my-local", registry.Resolve("local", "my-local")!.Id);
		Assert.Equal("http://localhost:1234/v1", registry.Resolve("local/my-local")!.BaseUrl);
		Assert.Equal("my-local", registry.Resolve("local/my-local")!.Id);
	}

	[Fact]
	public void Load_AModelWithoutPricingStillPricesAtZero()
	{
		// A models.json entry normally omits cost; pricing must not throw for it.
		WriteUser("""{"providers":{"local":{"baseUrl":"http://localhost:1234/v1","api":"openai-completions","models":[{"id":"unpriced"}]}}}""");

		var model = ModelsFileLoader.Load(ProjectCwd, AgentDir).Models.Single();

		Assert.NotNull(model.Cost);
		Assert.NotNull(model.Input);
		Assert.Contains("text", model.Input);

		var usage = CostCalculator.Calculate(model, new Usage { Input = 1000, Output = 1000 });
		Assert.Equal(0, usage.Cost.Total);
	}

	[Fact]
	public void ProviderOverrideMapsOnlyTouchTheirOwnModelType()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "openrouter": {
			      "modelOverrides": { "google/gemini-3-pro-image": { "name": "Chat Name" } },
			      "imageModelOverrides": { "google/gemini-3-pro-image": { "name": "Image Name" } }
			    },
			    "openai": {
			      "modelOverrides": { "gpt-6-luna": { "name": "Luna Chat" } },
			      "classifierModelOverrides": { "gpt-6-luna": { "name": "Luna Decision" } }
			    }
			  }
			}
			""");

		var registry = ModelRegistry.LoadDefault();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));
		Assert.True(ModelsFileLoader.ApplyOverrides(registry, file, null) >= 4);

		var chat = registry.Get("openrouter", "google/gemini-3-pro-image")!;
		var image = registry.Get("openrouter", "google/gemini-3-pro-image", ModelType.Image)!;
		Assert.Equal(ModelType.Chat, chat.Type);
		Assert.Equal("Chat Name", chat.Name);
		Assert.Equal("Image Name", image.Name);

		var lunaChat = registry.Get("openai", "gpt-6-luna", ModelType.Chat)!;
		var lunaClassifier = registry.Get("openai", "gpt-6-luna", ModelType.Classifier)!;
		Assert.Equal("Luna Chat", lunaChat.Name);
		Assert.Equal("Luna Decision", lunaClassifier.Name);
	}

	[Fact]
	public void ModelOverrideMergesObjectFieldsAndPreservesOutputAndImageCost()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "p": {
			      "api": "openai-completions",
			      "baseUrl": "https://p.example.test/v1",
			      "models": [
			        { "id": "m", "thinkingLevelMap": { "low": "L", "medium": null } },
			        { "id": "img", "type": "image", "api": "openrouter-images", "output": ["image"] }
			      ],
			      "modelOverrides": {
			        "m": {
			          "thinkingLevelMap": { "high": "H" },
			          "inputLimits": { "images": { "maxPerRequest": 8, "resize": { "maxHeight": 2000 } } },
			          "samplingParams": { "top_p": 0.5 },
			          "promptCache": { "retention": 2 },
			          "cost": { "output": 3, "imageOutput": 9 }
			        }
			      },
			      "imageModelOverrides": {
			        "img": { "output": ["image", "text"], "cost": { "imageOutput": 12 } }
			      }
			    }
			  }
			}
			""");

		var registry = new ModelRegistry();
		registry.Add(new Model
		{
			Provider = "p",
			Id = "m",
			Api = "openai-completions",
			ContextWindow = 1000,
			MaxTokens = 100,
			ThinkingLevelMap = new Dictionary<string, string?> { ["low"] = "L" },
			InputLimits = new JsonObject
			{
				["images"] = new JsonObject
				{
					["maxPerRequest"] = 4,
					["resize"] = new JsonObject { ["maxWidth"] = 1000 },
				},
			},
			SamplingParams = new JsonObject { ["temperature"] = 1 },
			PromptCache = new Dictionary<string, int> { ["a"] = 1 },
			Cost = new ModelCost { Input = 1, Output = 2 },
		});
		registry.Add(new Model
		{
			Provider = "p",
			Id = "img",
			Type = ModelType.Image,
			Api = "openrouter-images",
			Output = ["image"],
		});

		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir));
		Assert.Equal(2, ModelsFileLoader.ApplyOverrides(registry, file, null));

		var m = registry.Get("p", "m")!;
		Assert.Equal("L", m.ThinkingLevelMap!["low"]);
		Assert.Equal("H", m.ThinkingLevelMap!["high"]);
		Assert.Equal(8, m.InputLimits!["images"]!["maxPerRequest"]!.GetValue<int>());
		Assert.Equal(1000, m.InputLimits["images"]!["resize"]!["maxWidth"]!.GetValue<int>());
		Assert.Equal(2000, m.InputLimits["images"]!["resize"]!["maxHeight"]!.GetValue<int>());
		Assert.Equal(1, m.SamplingParams!["temperature"]!.GetValue<int>());
		Assert.Equal(0.5, m.SamplingParams["top_p"]!.GetValue<double>());
		Assert.Equal(1, m.PromptCache!["a"]);
		Assert.Equal(2, m.PromptCache["retention"]);
		Assert.Equal(3, m.Cost.Output);
		Assert.Equal(9, m.Cost.ImageOutput);

		var image = registry.Get("p", "img", ModelType.Image)!;
		Assert.Equal(["image", "text"], image.Output);
		Assert.Equal(12, image.Cost.ImageOutput);
	}

	[Fact]
	public void NonChatModelRequiresItsOwnApi()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "p": {
			      "api": "openai-completions",
			      "baseUrl": "https://p.example.test/v1",
			      "models": [ { "id": "c", "type": "classifier", "contextWindow": 1000 } ]
			    }
			  }
			}
			""");

		var diagnostics = new List<string>();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir), diagnostics);
		var applied = ModelsFileLoader.Load(file, null, diagnostics);

		Assert.Empty(applied.Models);
		Assert.Contains(diagnostics, item => item.Contains("no \"api\" specified"));
	}

	[Fact]
	public void NonChatApiTypeMustMatchAndBuiltinReplacementInheritsApi()
	{
		WriteUser(
			"""
			{
			  "providers": {
			    "openrouter": {
			      "baseUrl": "https://openrouter.ai/api/v1",
			      "models": [
			        { "id": "google/gemini-3-pro-image", "type": "image" },
			        { "id": "bad", "type": "classifier", "api": "openai-completions", "contextWindow": 1000 }
			      ]
			    }
			  }
			}
			""");

		var diagnostics = new List<string>();
		var file = ModelsFileLoader.Read(ModelsFileLoader.UserPath(AgentDir), diagnostics);
		var applied = ModelsFileLoader.Load(file, null, diagnostics);

		var replaced = Assert.Single(applied.Models);
		Assert.Equal("google/gemini-3-pro-image", replaced.Id);
		Assert.Equal(ModelType.Image, replaced.Type);
		Assert.Equal("openrouter-chat-images", replaced.Api);
		Assert.Equal(["image"], replaced.Output);
		Assert.Contains(diagnostics, item => item.Contains("is a chat API. Remove \"type\" or set it to \"chat\"."));
	}

	[Fact]
	public void Interpolate_LeavesPlainValuesAlone()
	{
		Assert.Equal("literal", ModelsFileLoader.Interpolate("literal"));
		Assert.Null(ModelsFileLoader.Interpolate(null));
	}
}

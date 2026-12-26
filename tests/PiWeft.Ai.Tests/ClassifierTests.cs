using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Classifiers;
using PiWeft.Ai.Providers.OpenAi;
using Xunit;

namespace PiWeft.Ai.Tests;

public class ClassifierTests
{
	private const string ResponseBody = """
		{
		  "answers": [
		    {
		      "name": "sentiment",
		      "type": "choice",
		      "choice": "positive",
		      "probabilities": [
		        { "value": "positive", "probability": 0.9 },
		        { "value": "negative", "probability": 0.1 }
		      ],
		      "confidence": 0.8
		    },
		    { "name": "quality", "type": "score", "score": 4, "confidence": 0.75 },
		    { "name": "spam", "type": "predicate", "probability": 0.05 }
		  ],
		  "usage": { "input_tokens": 100, "output_tokens": 10 }
		}
		""";

	private static Model Model() => new()
	{
		Id = "gpt-5-decisions",
		Provider = "openai",
		Api = OpenAiDecisionsProvider.ApiId,
		Type = ModelType.Classifier,
		BaseUrl = "https://api.openai.example/v1",
		Input = ["text", "image"],
		Cost = new ModelCost { Input = 1, Output = 2 },
	};

	[Fact]
	public async Task DecisionsParsesAllQuestionTypes()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(ResponseBody, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new OpenAiDecisionsProvider(new HttpClient(handler));
		var context = new ClassifierContext
		{
			State = new JsonObject { ["text"] = "great product" },
			Images = [new ImageContent { Data = "aW1n", MimeType = "image/png" }],
			Questions = new Dictionary<string, ClassifierQuestion>
			{
				["sentiment"] = new ClassifierChoiceQuestion
				{
					Instructions = "Classify sentiment",
					Criteria = new Dictionary<string, string> { ["positive"] = "happy", ["negative"] = "unhappy" },
				},
				["quality"] = new ClassifierScoreQuestion
				{
					Instructions = "Rate quality",
					Criteria = ["bad", "ok", "good", "great", "best"],
				},
				["spam"] = new ClassifierBoolQuestion
				{
					Instructions = "Is it spam?",
					TrueMeaning = "unsolicited",
					FalseMeaning = "wanted",
				},
			},
		};

		var result = await provider.ClassifyAsync(
			Model(),
			context,
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		var choice = Assert.IsType<ClassifierChoiceAnswer>(result.Answers["sentiment"]);
		Assert.Equal("positive", choice.Choice);
		Assert.Equal(0.9, choice.Probabilities["positive"]);
		Assert.Equal(0.8, choice.Confidence);
		Assert.Equal(4, Assert.IsType<ClassifierScoreAnswer>(result.Answers["quality"]).Score);
		Assert.Equal(0.05, Assert.IsType<ClassifierBoolAnswer>(result.Answers["spam"]).Probability);
		Assert.Equal(100, result.Usage!.Input);
		Assert.Equal(10, result.Usage.Output);

		using var document = JsonDocument.Parse(handler.LastBody!);
		var root = document.RootElement;
		Assert.Equal("gpt-5-decisions", root.GetProperty("model").GetString());
		Assert.Equal("predicate", root.GetProperty("questions")[2].GetProperty("type").GetString());
		Assert.Contains("unsolicited", root.GetProperty("questions")[2].GetProperty("instructions").GetString());
		Assert.Equal("input_image", root.GetProperty("input")[0].GetProperty("content")[1].GetProperty("type").GetString());
	}

	[Fact]
	public async Task DecisionsSplitsCacheTokensOutOfInput()
	{
		const string body = """
			{
			  "answers": [ { "name": "spam", "type": "predicate", "probability": 0.5 } ],
			  "usage": {
			    "input_tokens": 100,
			    "output_tokens": 10,
			    "input_tokens_details": { "cached_tokens": 40, "cache_write_tokens": 10 }
			  }
			}
			""";
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new OpenAiDecisionsProvider(new HttpClient(handler));
		var context = new ClassifierContext
		{
			State = new JsonObject { ["text"] = "hi" },
			Questions = new Dictionary<string, ClassifierQuestion>
			{
				["spam"] = new ClassifierBoolQuestion { Instructions = "Is it spam?" },
			},
		};

		var result = await provider.ClassifyAsync(Model(), context, new ProviderRequestOptions { ApiKey = "key" });

		// Responses 同款：缓存读写已经含在 input_tokens 里，拆出来单独计价，不再重复算进输入。
		Assert.Equal(50, result.Usage!.Input);
		Assert.Equal(40, result.Usage.CacheRead);
		Assert.Equal(10, result.Usage.CacheWrite);
		Assert.Equal(110, result.Usage.TotalTokens);
	}

	[Fact]
	public async Task DecisionsClampsCacheTokensToInput()
	{
		// 坏数据：缓存读比总输入还大。夹取后 input 不能为负，缓存写也不能再占预算。
		const string body = """
			{
			  "answers": [ { "name": "spam", "type": "predicate", "probability": 0.5 } ],
			  "usage": {
			    "input_tokens": 40,
			    "output_tokens": 1,
			    "input_tokens_details": { "cached_tokens": 100, "cache_write_tokens": 10 }
			  }
			}
			""";
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new OpenAiDecisionsProvider(new HttpClient(handler));
		var context = new ClassifierContext
		{
			State = new JsonObject { ["text"] = "hi" },
			Questions = new Dictionary<string, ClassifierQuestion>
			{
				["spam"] = new ClassifierBoolQuestion { Instructions = "Is it spam?" },
			},
		};

		var result = await provider.ClassifyAsync(Model(), context, new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(0, result.Usage!.Input);
		Assert.Equal(40, result.Usage.CacheRead);
		Assert.Equal(0, result.Usage.CacheWrite);
		Assert.Equal(41, result.Usage.TotalTokens);
	}

	private const string SystemOneResponse = """
		{
		  "answers": {
		    "sentiment": { "type": "choice", "choice": "positive", "probabilities": { "positive": 0.9, "negative": 0.1 }, "confidence": 0.8 },
		    "quality": { "type": "score", "score": 4, "confidence": 0.75 },
		    "spam": { "type": "noul", "noul": 0.05 }
		  },
		  "usage": { "input_tokens": 100, "output_tokens": 10 }
		}
		""";

	private static Model SystemOneModel(string provider, ModelType type = ModelType.Classifier) => new()
	{
		Id = "jev-1.13",
		Provider = provider,
		Api = SystemOneClassifierProvider.TypesafeApiId,
		Type = type,
		BaseUrl = "https://api.typesafe.example/v1",
		Input = ["text", "image"],
		Cost = new ModelCost { Input = 1, Output = 2 },
	};

	private static ClassifierContext SystemOneContext() => new()
	{
		State = new JsonObject { ["text"] = "great product" },
		Images = [new ImageContent { Data = "aW1n", MimeType = "image/png" }],
		Questions = new Dictionary<string, ClassifierQuestion>
		{
			["sentiment"] = new ClassifierChoiceQuestion
			{
				Instructions = "Classify sentiment",
				Criteria = new Dictionary<string, string> { ["positive"] = "happy", ["negative"] = "unhappy" },
			},
			["quality"] = new ClassifierScoreQuestion { Instructions = "Rate quality", Criteria = ["bad", "ok", "good", "great", "best"] },
			["spam"] = new ClassifierBoolQuestion { Instructions = "Is it spam?", TrueMeaning = "unsolicited", FalseMeaning = "wanted" },
		},
	};

	[Fact]
	public async Task PiDecisionPostsContextAndParsesCanonicalAnswersAndUsage()
	{
		const string body = """
			{
			  "answers": {
			    "sentiment": { "type": "choice", "choice": "positive", "probabilities": { "positive": 0.9, "negative": 0.1 }, "confidence": 0.8 },
			    "quality": { "type": "score", "score": 4, "confidence": 0.75 },
			    "spam": { "type": "bool", "probability": 0.05 }
			  },
			  "usage": { "input": 100, "output": 20, "totalTokens": 140, "cost": { "input": 1, "output": 2, "cacheRead": 3, "cacheWrite": 4, "total": 60 } }
			}
			""";
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new PiDecisionClassifierProvider(new HttpClient(handler));
		var model = SystemOneModel("radius") with
		{
			Id = "judge",
			Api = PiDecisionClassifierProvider.ApiId,
			BaseUrl = "https://gateway.example/v1",
		};

		var result = await provider.ClassifyAsync(
			model,
			SystemOneContext(),
			new ProviderRequestOptions { ApiKey = "key", SessionId = "session-1" });

		Assert.True(result.StopReason == StopReason.Stop, result.ErrorMessage);
		Assert.Equal("positive", Assert.IsType<ClassifierChoiceAnswer>(result.Answers["sentiment"]).Choice);
		Assert.Equal(4, Assert.IsType<ClassifierScoreAnswer>(result.Answers["quality"]).Score);
		Assert.Equal(0.05, Assert.IsType<ClassifierBoolAnswer>(result.Answers["spam"]).Probability);
		Assert.Equal(60, result.Usage!.Cost.Total);
		Assert.Equal(140, result.Usage.TotalTokens);
		Assert.EndsWith("/decision", handler.LastRequest!.RequestUri!.ToString());
		using var request = JsonDocument.Parse(handler.LastBody!);
		Assert.Equal("judge", request.RootElement.GetProperty("model").GetString());
		Assert.Equal("session-1", request.RootElement.GetProperty("options").GetProperty("sessionId").GetString());
		var spam = request.RootElement.GetProperty("context").GetProperty("questions").GetProperty("spam");
		Assert.Equal("unsolicited", spam.GetProperty("criteria").GetProperty("true").GetString());
		Assert.Equal("wanted", spam.GetProperty("criteria").GetProperty("false").GetString());
		Assert.Equal("aW1n", request.RootElement.GetProperty("context").GetProperty("images")[0]
			.GetProperty("data").GetString());
	}

	[Fact]
	public async Task SystemOneParsesAnswersAndUsesOptInImageAssets()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(SystemOneResponse, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new SystemOneClassifierProvider(cloudflare: false, new HttpClient(handler));

		var result = await provider.ClassifyAsync(SystemOneModel("typesafe"), SystemOneContext(), new ProviderRequestOptions { ApiKey = "key" });

		Assert.True(result.StopReason == StopReason.Stop, result.ErrorMessage);
		Assert.Equal("positive", Assert.IsType<ClassifierChoiceAnswer>(result.Answers["sentiment"]).Choice);
		Assert.Equal(4, Assert.IsType<ClassifierScoreAnswer>(result.Answers["quality"]).Score);
		Assert.Equal(0.05, Assert.IsType<ClassifierBoolAnswer>(result.Answers["spam"]).Probability);
		Assert.Equal(100, result.Usage!.Input);
		Assert.Equal("/v1/systemone", handler.LastRequest!.RequestUri!.AbsolutePath);
		Assert.Equal("true", handler.LastRequest.Headers.GetValues("TypeSafe-Danger-Zone-Images").Single());
		using var document = JsonDocument.Parse(handler.LastBody!);
		Assert.Equal("noul", document.RootElement.GetProperty("questions").GetProperty("spam").GetProperty("type").GetString());
		Assert.Equal("image", document.RootElement.GetProperty("assets").GetProperty("<image-1>").GetProperty("type").GetString());
		Assert.Equal("<image-1>", document.RootElement.GetProperty("state")[0].GetString());
	}

	[Fact]
	public async Task SystemOneUsesModelImageLimitAndNamesTheModelInErrors()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(SystemOneResponse, Encoding.UTF8, "application/json"),
			},
		};
		var provider = new SystemOneClassifierProvider(cloudflare: false, new HttpClient(handler));
		var model = SystemOneModel("typesafe") with
		{
			Id = "clef-2",
			InputLimits = new JsonObject { ["images"] = new JsonObject { ["maxPerRequest"] = 2 } },
		};
		var images = Enumerable.Range(0, 3)
			.Select(static index => new ImageContent { Data = $"aW1n{index}", MimeType = "image/png" })
			.ToList();

		var result = await provider.ClassifyAsync(
			model,
			SystemOneContext() with { Images = images },
			new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("accepts at most 2 images for clef-2, got 3", result.ErrorMessage);
		Assert.Empty(handler.Bodies);

		var allowed = model with
		{
			InputLimits = new JsonObject { ["images"] = new JsonObject { ["maxPerRequest"] = 3 } },
		};
		var ok = await provider.ClassifyAsync(
			allowed,
			SystemOneContext() with { Images = images },
			new ProviderRequestOptions { ApiKey = "key" });
		Assert.Equal(StopReason.Stop, ok.StopReason);
		using var body = JsonDocument.Parse(handler.LastBody!);
		Assert.Equal(3, body.RootElement.GetProperty("assets").EnumerateObject().Count());
		Assert.Single(handler.Bodies);
	}

	[Fact]
	public async Task CloudflareSystemOneUnwrapsRunEnvelope()
	{
		var handler = new FakeHttpHandler
		{
			Responder = _ => new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(
					"{\"success\":true,\"result\":{\"state\":\"Completed\",\"result\":" + SystemOneResponse + "}}",
					Encoding.UTF8,
					"application/json"),
			},
		};
		var model = SystemOneModel("cloudflare-workers-ai") with
		{
			Api = SystemOneClassifierProvider.CloudflareApiId,
			Id = "@cf/cloudflare/clef",
			BaseUrl = "https://api.cloudflare.example/ai",
		};
		var provider = new SystemOneClassifierProvider(cloudflare: true, new HttpClient(handler));

		var result = await provider.ClassifyAsync(model, SystemOneContext(), new ProviderRequestOptions { ApiKey = "key" });

		Assert.Equal(StopReason.Stop, result.StopReason);
		Assert.Equal("positive", Assert.IsType<ClassifierChoiceAnswer>(result.Answers["sentiment"]).Choice);
		Assert.Equal("/ai/run", handler.LastRequest!.RequestUri!.AbsolutePath);
		using var document = JsonDocument.Parse(handler.LastBody!);
		Assert.Equal("@cf/cloudflare/clef", document.RootElement.GetProperty("model").GetString());
		Assert.Equal("great product", document.RootElement.GetProperty("input").GetProperty("state").GetProperty("text").GetString());
	}

	[Fact]
	public async Task GatewayReportsMissingKey()
	{
		var gateway = new ClassifiersGateway();
		gateway.Register(new OpenAiDecisionsProvider(new HttpClient(new FakeHttpHandler())));
		var result = await gateway.ClassifyAsync(Model(), new ClassifierContext(), new ProviderRequestOptions());

		Assert.Equal(StopReason.Error, result.StopReason);
		Assert.Contains("No API key", result.ErrorMessage);
	}
}

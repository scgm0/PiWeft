using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using PiWeft.Ai.Json;

namespace PiWeft.Ai.Providers.Classifiers;

/// pi 自己的分类协议：<c>POST &lt;baseUrl&gt;/decision</c> 发 <c>{ model, context, options? }</c>，
/// 返回 <c>{ answers, usage?, responseId? }</c>；Radius 的 decision 模型走它。
public sealed class PiDecisionClassifierProvider : IClassifierApiProvider
{
	public const string ApiId = "pi-decision";

	private readonly HttpClient _http;

	public PiDecisionClassifierProvider(HttpClient? httpClient = null) => _http = httpClient ?? SharedHttpClient.Instance;

	public string Api => ApiId;

	public async Task<ClassifierResult> ClassifyAsync(
		Model model,
		ClassifierContext context,
		ProviderRequestOptions options,
		CancellationToken cancellationToken = default)
	{
		var result = new ClassifierResult
		{
			Api = model.Api,
			Provider = model.Provider,
			Model = model.Id,
			Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
		};

		try
		{
			var images = context.Images ?? [];
			if (images.Count > 0 && !model.Input.Contains("image", StringComparer.Ordinal))
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"Pi Decision model {model.Id} does not support image input",
				};
			}

			var apiKey = await ProviderEnvironment.ResolveApiKeyAsync(model.Provider, new StreamOptions
			{
				ApiKey = options.ApiKey,
				Headers = options.Headers,
				SessionId = options.SessionId,
			}, cancellationToken).ConfigureAwait(false);
			if (string.IsNullOrWhiteSpace(apiKey))
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"No API key for provider: {model.Provider}",
				};
			}

			var requestContext = new JsonObject
			{
				["state"] = context.State.DeepClone(),
			};
			if (images.Count > 0)
			{
				requestContext["images"] = new JsonArray([.. images.Select(static image => (JsonNode?)new JsonObject
				{
					["data"] = image.Data,
					["mimeType"] = image.MimeType,
				})]);
			}

			var questions = new JsonObject();
			foreach (var (id, question) in context.Questions)
			{
				questions[id] = BuildQuestion(question);
			}

			requestContext["questions"] = questions;
			var body = new JsonObject
			{
				["model"] = model.Id,
				["context"] = requestContext,
			};
			if (!string.IsNullOrEmpty(options.SessionId))
			{
				body["options"] = new JsonObject { ["sessionId"] = options.SessionId };
			}

			if (options.OnPayload?.Invoke(body, model) is { } replaced)
			{
				body = (JsonObject)replaced;
			}

			var baseUrl = ProviderEnvironment.ExpandBaseUrl(model.Provider, model.BaseUrl).TrimEnd('/');
			using var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/decision")
			{
				Content = JsonPayload.NodeContent(body),
			};
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
			request.Headers.TryAddWithoutValidation("accept", "application/json");
			request.Headers.TryAddWithoutValidation("user-agent", SharedHttpClient.UserAgent);
			ProviderHttp.ApplyHeaders(request, model.Headers);
			ProviderHttp.ApplyNullableHeaders(request, options.Headers);

			using var timeout = options.TimeoutMs is > 0
				? new CancellationTokenSource(TimeSpan.FromMilliseconds(options.TimeoutMs.Value))
				: null;
			using var linked = timeout is null
				? null
				: CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
			using var response = await _http.SendAsync(
				request,
				HttpCompletionOption.ResponseContentRead,
				linked?.Token ?? cancellationToken).ConfigureAwait(false);
			options.OnResponse?.Invoke(ProviderHttp.FromResponse(response), model);

			var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode)
			{
				return result with
				{
					StopReason = StopReason.Error,
					ErrorMessage = $"Pi Decision failed ({(int)response.StatusCode}): {payload}",
				};
			}

			var root = JsonNode.Parse(payload) as JsonObject
				?? throw new InvalidOperationException("Pi Decision returned an unexpected response");
			return result with
			{
				Answers = ParseAnswers(root["answers"], context.Questions),
				Usage = ParseUsage(root["usage"], model),
			};
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
		{
			return result with { StopReason = StopReason.Aborted, ErrorMessage = "Request aborted" };
		}
		catch (OperationCanceledException)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = "Request timed out" };
		}
		catch (Exception exception)
		{
			return result with { StopReason = StopReason.Error, ErrorMessage = exception.Message };
		}
	}

	private static JsonObject BuildQuestion(ClassifierQuestion question) => question switch
	{
		ClassifierChoiceQuestion choice => new JsonObject
		{
			["type"] = "choice",
			["instructions"] = choice.Instructions,
			["criteria"] = new JsonObject(choice.Criteria.Select(static pair =>
				new KeyValuePair<string, JsonNode?>(pair.Key, JsonValue.Create(pair.Value)))),
		},
		ClassifierScoreQuestion score => new JsonObject
		{
			["type"] = "score",
			["instructions"] = score.Instructions,
			["criteria"] = new JsonArray([.. score.Criteria.Select(static label => (JsonNode?)JsonValue.Create(label))]),
		},
		ClassifierBoolQuestion boolean => new JsonObject
		{
			["type"] = "bool",
			["instructions"] = boolean.Instructions,
			["criteria"] = new JsonObject
			{
				["true"] = boolean.TrueMeaning,
				["false"] = boolean.FalseMeaning,
			},
		},
		_ => throw new InvalidOperationException($"Unsupported classifier question type: {question.Type}"),
	};

	private static IReadOnlyDictionary<string, ClassifierAnswer> ParseAnswers(
		JsonNode? raw,
		IReadOnlyDictionary<string, ClassifierQuestion> questions)
	{
		if (raw is not JsonObject answers)
		{
			throw new InvalidOperationException("Pi Decision returned an unexpected response");
		}

		var result = new Dictionary<string, ClassifierAnswer>(StringComparer.Ordinal);
		foreach (var (id, question) in questions)
		{
			if (answers[id] is not JsonObject answer)
			{
				throw new InvalidOperationException($"Pi Decision did not return an answer for {id}");
			}

			switch (question)
			{
				case ClassifierChoiceQuestion choice:
					if (!IsType(answer, "choice") ||
						answer["choice"] is not JsonValue choiceValue ||
						!choiceValue.TryGetValue<string>(out var selected) ||
						!choice.Criteria.ContainsKey(selected))
					{
						throw new InvalidOperationException($"Pi Decision did not return a choice answer for {id}");
					}

					result[id] = new ClassifierChoiceAnswer
					{
						Choice = selected,
						Probabilities = ParseProbabilities(answer["probabilities"], id, choice.Criteria),
						Confidence = UnitInterval(answer["confidence"], $"confidence for {id}"),
					};
					break;

				case ClassifierScoreQuestion score:
					if (!IsType(answer, "score"))
					{
						throw new InvalidOperationException($"Pi Decision did not return a score answer for {id}");
					}

					var value = RequiredNumber(answer["score"], $"score for {id}");
					var maxScore = Math.Max(0, score.Criteria.Count - 1);
					if (value < 0 || value > maxScore)
					{
						throw new InvalidOperationException($"Pi Decision returned out-of-range score for {id}: {value}");
					}

					result[id] = new ClassifierScoreAnswer
					{
						Score = value,
						Confidence = UnitInterval(answer["confidence"], $"confidence for {id}"),
					};
					break;

				case ClassifierBoolQuestion:
					if (!IsType(answer, "bool"))
					{
						throw new InvalidOperationException($"Pi Decision did not return a bool answer for {id}");
					}

					result[id] = new ClassifierBoolAnswer
					{
						Probability = UnitInterval(answer["probability"], $"probability for {id}"),
					};
					break;
			}
		}

		return result;
	}

	private static bool IsType(JsonObject answer, string expected) =>
		answer["type"] is JsonValue type &&
		type.TryGetValue<string>(out var actual) &&
		string.Equals(actual, expected, StringComparison.Ordinal);

	private static Dictionary<string, double> ParseProbabilities(
		JsonNode? raw,
		string id,
		IReadOnlyDictionary<string, string> criteria)
	{
		if (raw is not JsonObject probabilities)
		{
			throw new InvalidOperationException($"Pi Decision returned invalid probabilities for {id}");
		}

		var result = new Dictionary<string, double>(StringComparer.Ordinal);
		foreach (var (choice, node) in probabilities)
		{
			if (!criteria.ContainsKey(choice))
			{
				throw new InvalidOperationException($"Pi Decision returned unknown choice \"{choice}\" in probabilities for {id}");
			}

			result[choice] = UnitInterval(node, $"probability for {id}.{choice}");
		}

		return result;
	}

	private static double RequiredNumber(JsonNode? node, string field) =>
		node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
			? number
			: throw new InvalidOperationException($"Pi Decision returned an invalid {field}");

	private static double UnitInterval(JsonNode? node, string field)
	{
		var number = RequiredNumber(node, field);
		if (number < 0 || number > 1)
		{
			throw new InvalidOperationException($"Pi Decision returned out-of-range {field}: {number}");
		}

		return number;
	}

	private static Usage? ParseUsage(JsonNode? raw, Model model)
	{
		if (raw is not JsonObject usage)
		{
			return null;
		}

		var hasTokens = IsNumber(usage["input"]) || IsNumber(usage["output"]);
		var rawCost = usage["cost"] as JsonObject;
		var hasProviderCost = rawCost is not null && IsNumber(rawCost["total"]);
		if (!hasTokens && !hasProviderCost)
		{
			return null;
		}

		var input = NonNegative(usage["input"]);
		var output = NonNegative(usage["output"]);
		var cacheRead = NonNegative(usage["cacheRead"]);
		var cacheWrite = NonNegative(usage["cacheWrite"]);
		var totalTokens = IsNumber(usage["totalTokens"])
			? (long)NonNegative(usage["totalTokens"])
			: (long)(input + output + cacheRead + cacheWrite);
		var parsed = new Usage
		{
			Input = (long)input,
			Output = (long)output,
			CacheRead = (long)cacheRead,
			CacheWrite = (long)cacheWrite,
			TotalTokens = totalTokens,
		};

		if (hasProviderCost)
		{
			var extra = rawCost!["totalFromProvider"] is JsonValue flag && flag.TryGetValue<bool>(out var fromProvider)
				? new JsonObject { ["totalFromProvider"] = fromProvider }
				: null;
			return parsed with
			{
				Cost = new UsageCost
				{
					Input = NonNegative(rawCost!["input"]),
					Output = NonNegative(rawCost!["output"]),
					CacheRead = NonNegative(rawCost!["cacheRead"]),
					CacheWrite = NonNegative(rawCost!["cacheWrite"]),
					Total = NonNegative(rawCost!["total"]),
					Extra = extra,
				},
			};
		}

		return CostCalculator.Calculate(model, parsed);
	}

	private static bool IsNumber(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number);

	private static double NonNegative(JsonNode? node) =>
		IsNumber(node) && node is JsonValue value && value.TryGetValue<double>(out var number) && number > 0
			? number
			: 0;
}

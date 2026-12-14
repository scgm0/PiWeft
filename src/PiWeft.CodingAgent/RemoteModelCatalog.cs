using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PiWeft.Ai;
using PiWeft.Ai.Providers.Anthropic;

namespace PiWeft.CodingAgent;

/// 从供应商 <c>/models</c> 端点读到的一条模型。只保留端点实报的字段，缺失不猜默认值。
public sealed record RemoteModelInfo
{
	/// 模型 id，合并进 models.json 时用它去重。
	public required string Id { get; init; }

	/// 展示名；端点没给时为 <see langword="null"/>。
	public string? Name { get; init; }

	/// 端点声明的 API 协议；没给时为 <see langword="null"/>，合并时继承供应商。
	public string? Api { get; init; }

	/// 上下文窗口。
	public int? ContextWindow { get; init; }

	/// 单次输出上限。
	public int? MaxTokens { get; init; }

	/// 是否声明推理能力。
	public bool? Reasoning { get; init; }

	/// 输入模态，只保留 <c>text</c> 与 <c>image</c>。
	public IReadOnlyList<string>? Input { get; init; }

	/// 端点声明的模型类型；输出模态含 <c>image</c> 时按图像生成模型处理。
	public ModelType? Type { get; init; }

	/// 思考档位到 wire 值的映射。
	public IReadOnlyDictionary<string, string?>? ThinkingLevelMap { get; init; }
}

/// 拉取结果。成功时 <see cref="Models"/> 已按展示名排序；失败时 <see cref="Error"/> 是给界面看的原因。
/// <see cref="SuggestedBaseUrl"/> 只在探测走了配置里缺的版本段时出现。
public sealed record RemoteModelCatalogResult(
	bool Ok,
	IReadOnlyList<RemoteModelInfo> Models,
	string? Error,
	string? SuggestedBaseUrl = null);

/// 按 API 从供应商端点拉取模型目录（PiDeck 的「拉取远程模型」）。
/// 只覆盖能安全探测的协议：OpenAI 兼容家族与 Anthropic 的 <c>/models</c>、Google Generative AI 的
/// <c>/v1beta/models</c>；Azure/Vertex/Bedrock/Codex/pi-messages 需要各自的鉴权或专用端点，明确报告不支持。
/// Google / Anthropic 按官方游标翻页；分页共享同一个字节预算与总时限，不返回半份目录。
/// 请求形状与真实会话保持一致：同样的 provider headers 与 key 解析结果，UA 用本进程自己的值，
/// 避免出现「探测通过、会话 403」的假阳性。
public static class RemoteModelCatalog
{
	/// 成功响应的字节上限。模型清单可能很大，但不能无界读进内存；分页共享这一个预算。
	public const int MaxResponseBytes = 4 * 1024 * 1024;

	/// 每个候选 URL 的超时。OpenAI 兼容协议最多尝试两个路径。
	public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

	/// 一次拉取的总时限（含所有候选与分页），防止分页把探测拖成几分钟。
	public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(30);

	/// 单次拉取的页数上限；超过说明游标契约异常，不再追问。
	public const int MaxPages = 20;

	/// 端点偶尔回报荒唐容量（实测 max_output_tokens=32763840008），超过这个值当作没给。
	private const int MaxPlausibleCapacity = 100_000_000;

	// 与 PiWeft.Ai 的 ProviderEnvironment.UserAgent 保持一致；真实会话用那个常量发请求。
	private const string UserAgent = "PiWeft/0.1.0";

	private static readonly string[] ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max"];

	private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
	{
		PooledConnectionLifetime = TimeSpan.FromMinutes(5),
		AutomaticDecompression = DecompressionMethods.All,
		ConnectTimeout = TimeSpan.FromSeconds(30),
	})
	{
		Timeout = Timeout.InfiniteTimeSpan,
	};

	/// api 能否从供应商端点拉取目录；空值按会话默认的 openai-completions 处理，也接受 pi 的历史别名。
	public static bool Supports(string api) => NormalizeApi(api) is not null;

	/// 拉取一次目录。失败不抛异常，原因放进 <see cref="RemoteModelCatalogResult.Error"/>。
	public static async Task<RemoteModelCatalogResult> FetchAsync(
		string api,
		string baseUrl,
		string? apiKey,
		HttpMessageHandler? handler = null,
		IReadOnlyDictionary<string, string>? headers = null,
		CancellationToken cancellationToken = default,
		bool authHeader = false)
	{
		var normalized = NormalizeApi(api);
		if (normalized is null)
		{
			return Failed($"远程模型目录不支持 api '{api}'");
		}

		var configured = baseUrl.Trim().TrimEnd('/');
		if (configured.Length == 0)
		{
			return Failed("缺少 Base URL");
		}

		if (!Uri.TryCreate(configured, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
		{
			return Failed($"Base URL 无效：{baseUrl}");
		}

		using var client = handler is null ? null : new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
		var http = client ?? SharedClient;
		var lastError = "拉取失败";
		var started = Stopwatch.GetTimestamp();
		// 分页共享一份字节预算，换候选也不重置：两个端点各读满 4 MiB 会把探测的内存和时间翻倍。
		var totalBytes = 0;
		foreach (var candidate in BuildUrls(normalized, configured))
		{
			var collected = new Dictionary<string, RemoteModelInfo>(StringComparer.Ordinal);
			var seenCursors = new HashSet<string>(StringComparer.Ordinal);
			var pageUrl = candidate;
			var skipped = false;
			for (var page = 0; ; page++)
			{
				if (page >= MaxPages)
				{
					lastError = $"模型目录超过 {MaxPages} 页上限";
					skipped = true;
					break;
				}

				var remaining = TotalTimeout - Stopwatch.GetElapsedTime(started);
				if (remaining <= TimeSpan.Zero)
				{
					lastError = "拉取模型目录超时";
					skipped = true;
					break;
				}

				using var request = new HttpRequestMessage(HttpMethod.Get, pageUrl);
				try
				{
					ApplyHeaders(request, normalized, apiKey, headers, authHeader);
				}
				catch (FormatException)
				{
					// 同一组 headers 对每个候选都一样坏，不用换路径重试。
					return Failed("供应商 headers 里有非法请求头");
				}

				using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				cancellation.CancelAfter(remaining < DefaultTimeout ? remaining : DefaultTimeout);
				try
				{
					using var response = await http
						.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token)
						.ConfigureAwait(false);

					if (!response.IsSuccessStatusCode)
					{
						var detail = await ReadPreviewAsync(response.Content, apiKey, cancellation.Token).ConfigureAwait(false);
						lastError = detail.Length == 0
							? $"HTTP {(int)response.StatusCode}（{HostOf(pageUrl)}）"
							: $"HTTP {(int)response.StatusCode}（{HostOf(pageUrl)}）：{detail}";
						// 鉴权、限流与服务端错误说明路径本身是通的，换候选没有意义。
						if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests ||
							(int)response.StatusCode >= 500)
						{
							return Failed(lastError);
						}

						skipped = true;
						break;
					}

					// 分页共享同一个字节预算：一页读完就少一页的余量，不能让多页合起来无界。
					var room = MaxResponseBytes - totalBytes;
					if (room <= 0)
					{
						lastError = $"响应超过 {MaxResponseBytes} 字节上限";
						skipped = true;
						break;
					}

					var (body, bytes, truncated) = await ReadBoundedAsync(response.Content, room, cancellation.Token).ConfigureAwait(false);
					if (truncated)
					{
						lastError = $"响应超过 {MaxResponseBytes} 字节上限";
						skipped = true;
						break;
					}

					totalBytes += bytes;
					if (LooksLikeHtml(response, body))
					{
						lastError = "响应是 HTML 页面，可能被网关拦截";
						skipped = true;
						break;
					}

					JsonNode? root;
					try
					{
						root = JsonNode.Parse(body.TrimStart('\uFEFF'));
					}
					catch (JsonException)
					{
						lastError = "响应不是 JSON，可能被网关拦截";
						skipped = true;
						break;
					}

					foreach (var model in Parse(root, normalized))
					{
						collected.TryAdd(model.Id, model);
					}

					var cursor = PageCursor(root, normalized);
					if (cursor.Error is { Length: > 0 } error)
					{
						// 游标契约坏了意味着这组端点给不出完整目录，换路径也大概率同样坏；
						// 直接收手，不让「连上就行」的半份列表遮盖问题。
						return Failed(error);
					}

					if (cursor.Value is not { Length: > 0 } next)
					{
						break;
					}

					// 游标原地打转是协议错误，不是「下一页能好」；不返回半份目录。
					if (!seenCursors.Add(next))
					{
						return Failed("模型目录分页游标重复");
					}

					// 每页都从候选 URL 重新拼：在上一页 URL 上追加会叠出第二个同名游标。
					pageUrl = NextPageUrl(candidate, normalized, next);
				}
				catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
				{
					lastError = $"请求超时：{HostOf(pageUrl)}";
					skipped = true;
					break;
				}
				catch (OperationCanceledException)
				{
					return Failed("已取消");
				}
				catch (HttpRequestException ex)
				{
					lastError = $"网络错误（{HostOf(pageUrl)}）：{ex.Message}";
					skipped = true;
					break;
				}
				catch (IOException ex)
				{
					lastError = $"读取模型目录失败（{HostOf(pageUrl)}）：{ex.Message}";
					skipped = true;
					break;
				}
			}

			if (skipped)
			{
				continue;
			}

			if (collected.Count == 0)
			{
				lastError = "端点没有返回可识别的模型";
				continue;
			}

			return new RemoteModelCatalogResult(
				true, Sorted(collected.Values), null, SuggestBaseUrl(normalized, configured, new Uri(candidate)));
		}

		return Failed(lastError);
	}

	private static string? NormalizeApi(string api) => api.Trim() switch
	{
		// models.json 没写 api 时会话按 openai-completions 处理，探测也跟着走同一形状。
		"" => "openai-completions",
		"anthropic" => "anthropic-messages",
		"openai-chat-completions" => "openai-completions",
		// OpenDesign 的图像网关仍提供 OpenAI 形状的 /v1/models；拉取列表只是探测，不改变模型条目的 api。
		"opendesign-images" => "openai-completions",
		var value when value is
			"openai-completions" or "openai-responses" or "mistral-conversations" or
			"anthropic-messages" or "google-generative-ai" => value,
		_ => null,
	};

	private static IReadOnlyList<string> BuildUrls(string api, string baseUrl) => api switch
	{
		// 两个端点都有分页参数；取单页允许的最大值，减少一次拉取只拿到前 20/50 条的情况。
		"google-generative-ai" => [$"{EnsureVersion(baseUrl, "v1beta")}/models?pageSize=1000"],
		"anthropic-messages" => AnthropicUrls(baseUrl),
		_ => OpenAiUrls(baseUrl),
	};

	private static IReadOnlyList<string> OpenAiUrls(string baseUrl)
	{
		var primary = $"{EnsureVersion(baseUrl, "v1")}/models";
		var fallback = $"{baseUrl}/models";
		return primary == fallback ? [primary] : [primary, fallback];
	}

	private static IReadOnlyList<string> AnthropicUrls(string baseUrl)
	{
		// 会话端的 Anthropic SDK 自己拼 /v1/messages；baseUrl 已带 /v1 时探测不能再叠一段。
		var root = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl[..^3].TrimEnd('/') : baseUrl;
		return [$"{root}/v1/models?limit=1000", $"{root}/models"];
	}

	private static string EnsureVersion(string baseUrl, string version) =>
		HasVersionPath(baseUrl) ? baseUrl : $"{baseUrl}/{version}";

	private static bool HasVersionPath(string url)
	{
		var path = new Uri(url).AbsolutePath.TrimEnd('/');
		var segment = path[(path.LastIndexOf('/') + 1)..];
		return segment.Equals("api", StringComparison.OrdinalIgnoreCase) ||
			(segment.Length > 1 && (segment[0] is 'v' or 'V') && char.IsAsciiDigit(segment[1]));
	}

	/// 探测实际走了补出来的版本段时给出一条建议：会话端不会自己补，配置必须显式带上。
	/// 只对会话端吃版本段的协议给建议；Anthropic / Mistral 自己拼版本，改写反而会让会话 404。
	private static string? SuggestBaseUrl(string api, string configured, Uri request)
	{
		var version = api switch
		{
			"openai-completions" or "openai-responses" or "mistral-conversations" => "/v1",
			"google-generative-ai" => "/v1beta",
			_ => null,
		};
		if (version is null || HasVersionPath(configured))
		{
			return null;
		}

		var configuredPath = new Uri(configured).AbsolutePath.TrimEnd('/');
		return string.Equals(request.AbsolutePath.TrimEnd('/'), $"{configuredPath}{version}/models", StringComparison.OrdinalIgnoreCase)
			? configured + version
			: null;
	}

	private static void ApplyHeaders(
		HttpRequestMessage request,
		string api,
		string? apiKey,
		IReadOnlyDictionary<string, string>? headers,
		bool authHeader)
	{
		var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
		{
			["accept"] = "application/json",
			["user-agent"] = UserAgent,
		};

		if (api == "anthropic-messages")
		{
			values["anthropic-version"] = "2023-06-01";
		}

		if (apiKey is { Length: > 0 })
		{
			switch (api)
			{
				case "anthropic-messages":
					if (apiKey.StartsWith("sk-ant-oat", StringComparison.Ordinal))
					{
						values["authorization"] = $"Bearer {apiKey}";
						// OAuth 订阅凭据要和真实会话一样带上 Claude Code 元数据；少了
						// beta 头，/models 可能直接 401/403，看起来像 key 失效。
						values["user-agent"] = AnthropicProvider.ClaudeCliUserAgent;
						values["x-app"] = "cli";
						values["anthropic-dangerous-direct-browser-access"] = "true";
						values["anthropic-beta"] = AnthropicProvider.OAuthBeta;
					}
					else
					{
						values["x-api-key"] = apiKey;
					}

					break;

				case "google-generative-ai":
					values["x-goog-api-key"] = apiKey;
					break;

				default:
					values["authorization"] = $"Bearer {apiKey}";
					break;
			}
		}

		// provider 配置的 headers 最后覆盖默认值，与真实会话的优先级一致。
		if (headers is not null)
		{
			foreach (var (name, value) in headers)
			{
				if (!string.IsNullOrWhiteSpace(name))
				{
					values[name.Trim()] = value;
				}
			}
		}

		if (authHeader && apiKey is { Length: > 0 })
		{
			// pi 的 authHeader 是显式配置：在默认鉴权头与供应商 headers 之后覆盖 Authorization。
			values["authorization"] = $"Bearer {apiKey}";
		}

		foreach (var (name, value) in values)
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}
	}

	internal static IReadOnlyList<RemoteModelInfo> Parse(string body, string api)
	{
		try
		{
			return Parse(JsonNode.Parse(body.TrimStart('\uFEFF')), api);
		}
		catch (JsonException)
		{
			return [];
		}
	}

	private static IReadOnlyList<RemoteModelInfo> Parse(JsonNode? root, string api)
	{
		var items = ListingItems(root);
		if (items is null)
		{
			return [];
		}

		var byId = new Dictionary<string, RemoteModelInfo>(StringComparer.Ordinal);
		foreach (var (key, item) in items)
		{
			// 按 id 键控的网关里，属性名才是请求要用的 id；嵌套 id 可能只是展示名，只在键为空时后备。
			var rawId = key is { Length: > 0 } ? key : Text(item["id"]) ?? Text(item["name"]);
			if (string.IsNullOrEmpty(rawId))
			{
				continue;
			}

			// Google 的目录混着 embedding/AQA 等非对话模型；只有 generateContent 与
			// Imagen 的 predict 能写进配置，其余条目写进去只会报错。
			if (api == "google-generative-ai" &&
				item["supportedGenerationMethods"] is JsonArray methods &&
				!methods.Any(static method => Text(method) is "generateContent" or "predict"))
			{
				continue;
			}

			// Mistral 的 /v1/models 同时返回 embedding、音频、OCR 等条目；只保留
			// 真正能走对话或分类的模型。没有 capabilities 的兼容网关保持原样。
			if (api == "mistral-conversations" && item["capabilities"] is JsonObject mistral)
			{
				var chat = Bool(mistral["completion_chat"]);
				var classify = Bool(mistral["classification"]);
				var other = Bool(mistral["embedding"]) == true || Bool(mistral["audio"]) == true ||
					Bool(mistral["audio_transcription"]) == true || Bool(mistral["audio_speech"]) == true ||
					Bool(mistral["ocr"]) == true || Bool(mistral["moderation"]) == true;
				if (chat != true && classify != true && other)
				{
					continue;
				}
			}

			var id = api == "google-generative-ai" && rawId.StartsWith("models/", StringComparison.Ordinal)
				? rawId["models/".Length..]
				: rawId;
			if (id.Length == 0 || byId.ContainsKey(id))
			{
				continue;
			}

			var limit = item["limit"] as JsonObject;
			var topProvider = item["top_provider"] as JsonObject;
			var name = Text(item["displayName"]) ?? Text(item["display_name"]) ?? StripModelsPrefix(Text(item["name"]), api);
			var context = Capacity(item["context_window"], item["context_length"], item["inputTokenLimit"],
				item["input_token_limit"], item["max_input_tokens"], item["max_context_length"], item["contextWindow"],
				limit?["context"]);
			var max = Capacity(item["max_output_tokens"], item["max_completion_tokens"], item["maxCompletionTokens"],
				item["max_tokens"], item["outputTokenLimit"], item["output_token_limit"], item["maxOutputTokens"],
				item["maxTokens"], limit?["output"], topProvider?["max_completion_tokens"]);
			if (max is { } output && context is { } window && output > window)
			{
				max = null;
			}

			var architecture = item["architecture"] as JsonObject;
			var capabilities = item["capabilities"] as JsonObject;
			var input = Inputs(item["input"]) ?? Inputs(architecture?["input_modalities"]) ?? Inputs(architecture?["input"]);
			if (input is null)
			{
				// Anthropic / Mistral 把视觉能力放在 capabilities 里，不在顶层 input。
				if (api == "anthropic-messages" && Capability(capabilities, "image_input") == true ||
					api == "mistral-conversations" && Capability(capabilities, "vision") == true)
				{
					input = ["text", "image"];
				}
			}

			var reasoning = Bool(item["reasoning"]);
			if (reasoning is null)
			{
				reasoning = api switch
				{
					"anthropic-messages" => Capability(capabilities, "thinking"),
					"mistral-conversations" => Capability(capabilities, "reasoning"),
					_ => null,
				};
			}

			var declaredApi = Text(item["api"]);
			byId[id] = new RemoteModelInfo
			{
				Id = id,
				Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim(),
				Api = string.IsNullOrWhiteSpace(declaredApi) ? null : declaredApi.Trim(),
				ContextWindow = context,
				MaxTokens = max,
				Reasoning = reasoning,
				Input = input,
				Type = ModelTypeOf(item, architecture, api, capabilities),
				ThinkingLevelMap = ThinkingMap(item["thinkingLevelMap"]),
			};
		}

		return Sorted(byId.Values);
	}

	/// <summary>按展示名（缺省时用 id）排序，名字相同的再按 id 稳定排序。</summary>
	private static IReadOnlyList<RemoteModelInfo> Sorted(IEnumerable<RemoteModelInfo> models)
	{
		var list = new List<RemoteModelInfo>(models);
		list.Sort(static (left, right) =>
		{
			var order = StringComparer.OrdinalIgnoreCase.Compare(left.Name ?? left.Id, right.Name ?? right.Id);
			return order != 0 ? order : StringComparer.Ordinal.Compare(left.Id, right.Id);
		});
		return list;
	}

	/// <summary>
	/// 取出模型条目：<c>data</c> 数组优先，其次 <c>models</c> 数组；<c>models</c> 是对象时
	/// 按属性名当成端点认的 id（部分网关用它包一层映射，嵌套 <c>id</c> 只是后备）。
	/// </summary>
	private static List<(string? Key, JsonObject Item)>? ListingItems(JsonNode? root)
	{
		switch (root)
		{
			case JsonArray array:
				return Objects(array);
			case JsonObject obj when obj["data"] is JsonArray data:
				return Objects(data);
			case JsonObject obj when obj["models"] is JsonArray models:
				return Objects(models);
			case JsonObject obj when obj["models"] is JsonObject map:
			{
				var entries = new List<(string?, JsonObject)>(map.Count);
				foreach (var (key, value) in map)
				{
					if (value is JsonObject item)
					{
						entries.Add((key, item));
					}
				}

				return entries;
			}
			default:
				return null;
		}
	}

	private static List<(string? Key, JsonObject Item)> Objects(JsonArray array)
	{
		var entries = new List<(string?, JsonObject)>(array.Count);
		foreach (var node in array)
		{
			if (node is JsonObject item)
			{
				entries.Add((null, item));
			}
		}

		return entries;
	}

	/// <summary>一页响应里的下一页游标；官方只认 Google 的 <c>nextPageToken</c> 与 Anthropic 的 <c>last_id</c>。</summary>
	private static (string? Value, string? Error) PageCursor(JsonNode? root, string api)
	{
		if (root is not JsonObject body)
		{
			return default;
		}

		if (api == "google-generative-ai" && body.TryGetPropertyValue("nextPageToken", out var token))
		{
			if (token is null)
			{
				return default;
			}

			return token is JsonValue value && value.TryGetValue<string>(out var text)
				? (text.Length > 0 ? (text, null) : default)
				: (null, "Google 模型目录分页游标无效");
		}

		if (api == "anthropic-messages" && body.TryGetPropertyValue("has_more", out var more))
		{
			if (more is not JsonValue flag || !flag.TryGetValue<bool>(out var hasMore))
			{
				return (null, "Anthropic 模型目录分页标记无效");
			}

			if (!hasMore)
			{
				return default;
			}

			return body["last_id"] is JsonValue last && last.TryGetValue<string>(out var id) && id.Length > 0
				? (id, null)
				: (null, "Anthropic 模型目录分页缺少 last_id");
		}

		return default;
	}

	private static string NextPageUrl(string url, string api, string cursor)
	{
		var separator = url.Contains('?') ? '&' : '?';
		var name = api == "google-generative-ai" ? "pageToken" : "after_id";
		return $"{url}{separator}{name}={Uri.EscapeDataString(cursor)}";
	}

	private static ModelType? ModelTypeOf(JsonObject item, JsonObject? architecture, string api, JsonObject? capabilities)
	{
		var declared = Text(item["type"]);
		if (declared == "image") return ModelType.Image;
		if (declared == "classifier") return ModelType.Classifier;
		if (declared == "chat") return ModelType.Chat;

		// OpenAI 兼容网关（OpenDesign、OpenRouter）在 architecture.output_modalities 里声明输出，
		// 不在顶层 input/type。图像生成模型必须保留成 image，否则会被当成聊天模型。
		if (DeclaresImageOutput(architecture) || DeclaresImageOutput(item))
		{
			return ModelType.Image;
		}

		// Google 的 Imagen 只声明 predict，没有 output_modalities；按图像生成模型保留。
		if (api == "google-generative-ai" && HasMethod(item, "predict") && !HasMethod(item, "generateContent"))
		{
			return ModelType.Image;
		}

		// Mistral 的 classification 模型没有 completion_chat，走分类而不是对话。
		if (api == "mistral-conversations" && Capability(capabilities, "classification") == true &&
			Capability(capabilities, "completion_chat") != true)
		{
			return ModelType.Classifier;
		}

		return null;
	}

	private static bool HasMethod(JsonObject item, string method) =>
		item["supportedGenerationMethods"] is JsonArray methods &&
		methods.Any(node => Text(node) == method);

	/// 读取 <c>capabilities.&lt;name&gt;.supported</c>；兼容直接给布尔值的网关。
	private static bool? Capability(JsonObject? capabilities, string name) =>
		capabilities?[name] switch
		{
			JsonObject detail => Bool(detail["supported"]),
			JsonValue => Bool(capabilities[name]),
			_ => null,
		};

	private static bool DeclaresImageOutput(JsonObject? node) =>
		node is not null &&
		(HasModality(node["output_modalities"], "image") ||
		 HasModality(node["output"], "image") ||
		 ModalityOutputsImage(Text(node["modality"])));

	private static bool HasModality(JsonNode? node, string value) =>
		node is JsonArray array && array.Any(item => Text(item) == value);

	private static bool ModalityOutputsImage(string? modality)
	{
		if (modality is null) return false;
		var arrow = modality.LastIndexOf("->", StringComparison.Ordinal);
		return arrow >= 0 &&
			modality[(arrow + 2)..].Split(['+', ',', ' '], StringSplitOptions.RemoveEmptyEntries)
				.Any(static part => part == "image");
	}

	private static string? StripModelsPrefix(string? value, string api) =>
		api == "google-generative-ai" && value is not null && value.StartsWith("models/", StringComparison.Ordinal)
			? value["models/".Length..]
			: value;

	private static string? Text(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

	private static bool? Bool(JsonNode? node) =>
		node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

	private static int? Capacity(params ReadOnlySpan<JsonNode?> candidates)
	{
		foreach (var node in candidates)
		{
			if (node is JsonValue value && value.TryGetValue<double>(out var number) &&
				number > 0 && number <= MaxPlausibleCapacity && Math.Floor(number) == number)
			{
				return (int)number;
			}
		}

		return null;
	}

	private static IReadOnlyList<string>? Inputs(JsonNode? node)
	{
		if (node is not JsonArray array)
		{
			return null;
		}

		var input = new List<string>(2);
		foreach (var item in array)
		{
			var value = Text(item);
			if (value is not ("text" or "image") || input.Contains(value))
			{
				continue;
			}

			input.Add(value);
		}

		return input.Count > 0 ? input : null;
	}

	private static IReadOnlyDictionary<string, string?>? ThinkingMap(JsonNode? node)
	{
		if (node is not JsonObject values)
		{
			return null;
		}

		var map = new Dictionary<string, string?>(StringComparer.Ordinal);
		foreach (var level in ThinkingLevels)
		{
			if (!values.TryGetPropertyValue(level, out var wire))
			{
				continue;
			}

			if (wire is null)
			{
				map[level] = null;
			}
			else if (Text(wire) is { } text)
			{
				map[level] = text;
			}
		}

		return map.Count > 0 ? map : null;
	}

	private static bool LooksLikeHtml(HttpResponseMessage response, string body)
	{
		if (response.Content.Headers.ContentType?.MediaType is { } mediaType &&
			mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var start = body.AsSpan().TrimStart();
		return start.Length > 0 && start[0] == '<';
	}

	private static async Task<(string Body, int Bytes, bool Truncated)> ReadBoundedAsync(
		HttpContent content,
		int maxBytes,
		CancellationToken cancellationToken)
	{
		var truncated = content.Headers.ContentLength is { } length && length > maxBytes;
		var capacity = content.Headers.ContentLength is { } size && size > 0 ? (int)Math.Min(size, maxBytes) : 0;
		await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		using var buffer = capacity > 0 ? new MemoryStream(capacity) : new MemoryStream();
		var chunk = new byte[16 * 1024];
		while (true)
		{
			var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
			if (read == 0)
			{
				break;
			}

			var room = maxBytes - (int)buffer.Length;
			if (read > room)
			{
				buffer.Write(chunk, 0, room);
				truncated = true;
				break;
			}

			buffer.Write(chunk, 0, read);
		}

		return (Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), (int)buffer.Length, truncated);
	}

	private static async Task<string> ReadPreviewAsync(HttpContent content, string? apiKey, CancellationToken cancellationToken)
	{
		var (body, _, truncated) = await ReadBoundedAsync(content, 2048, cancellationToken).ConfigureAwait(false);
		var text = body.Trim();
		if (apiKey is { Length: > 0 })
		{
			text = text.Replace(apiKey, "***", StringComparison.Ordinal);
		}

		if (truncated)
		{
			text += "…";
		}

		return text.Length <= 200 ? text : text[..200] + "…";
	}

	private static string HostOf(string url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;

	private static RemoteModelCatalogResult Failed(string error) => new(false, [], error);
}
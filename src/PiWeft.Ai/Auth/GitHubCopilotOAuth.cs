using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PiWeft.Ai.Auth;

public static partial class GitHubCopilotOAuth
{
	public const string ProviderKey = "github-copilot";
	private const string ClientId = "Iv1.b507a08c87ecfe98";
	private const string CopilotUserAgent = "GitHubCopilotChat/0.35.0";

	public static async Task<OAuthCredential> LoginAsync(
		TextReader input,
		TextWriter output,
		string? agentDir = null,
		CancellationToken cancellationToken = default)
	{
		output.Write("GitHub Enterprise URL/domain（直接回车使用 github.com）：");
		output.Flush();
		var enterprise = (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim();
		var domain = NormalizeDomain(enterprise) ?? "github.com";

		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
		using var start = await http.PostAsync(
			$"https://{domain}/login/device/code",
			new FormUrlEncodedContent(new Dictionary<string, string>
			{
				["client_id"] = ClientId,
				["scope"] = "read:user",
			}),
			cancellationToken).ConfigureAwait(false);
		var startBody = await start.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!start.IsSuccessStatusCode)
		{
			throw new CodexAuthException($"GitHub 设备码请求失败（HTTP {(int)start.StatusCode}）：{startBody}");
		}

		var device = JsonNode.Parse(startBody) as JsonObject
			?? throw new CodexAuthException("GitHub 设备码响应不是对象");
		var deviceCode = device["device_code"]?.GetValue<string>();
		var userCode = device["user_code"]?.GetValue<string>();
		var verification = device["verification_uri"]?.GetValue<string>();
		var interval = device["interval"]?.GetValue<int>() ?? 5;
		var expiresIn = device["expires_in"]?.GetValue<int>() ?? 900;
		if (deviceCode is not { Length: > 0 } || userCode is not { Length: > 0 } || verification is not { Length: > 0 })
		{
			throw new CodexAuthException("GitHub 设备码响应缺少字段");
		}

		output.WriteLine($"在 {verification} 输入代码 {userCode}");
		var githubToken = await PollAccessTokenAsync(http, domain, deviceCode, interval, expiresIn, cancellationToken)
			.ConfigureAwait(false);
		var credential = await CompleteLoginAsync(http, domain, githubToken, agentDir, cancellationToken).ConfigureAwait(false);
		output.WriteLine("GitHub Copilot 登录成功，凭据已写入 auth.json。");
		return credential;
	}

	internal static async Task<OAuthCredential> CompleteLoginAsync(
		HttpClient http,
		string domain,
		string githubToken,
		string? agentDir,
		CancellationToken cancellationToken)
	{
		var credentials = await ExchangeCopilotTokenAsync(http, githubToken, domain, cancellationToken).ConfigureAwait(false);
		CopilotModelCatalog? catalog = null;
		try
		{
			catalog = await FetchCatalogAsync(http, credentials, retryRateLimits: true, cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is CodexAuthException or HttpRequestException ||
			(exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
		{
			// 目录只是账号模型清单，拿不到时仍保存已换到的令牌，不阻断首次登录。
		}

		List<string>? available = null;
		List<string>? classifiers = null;
		if (catalog is not null)
		{
			var enabled = await EnablePolicyModelsAsync(http, credentials, catalog.PolicyModelIds, cancellationToken)
				.ConfigureAwait(false);
			available = new List<string>(catalog.AvailableModelIds);
			foreach (var id in enabled)
			{
				if (!available.Contains(id, StringComparer.Ordinal)) available.Add(id);
			}

			classifiers = catalog.ClassifierModelIds;
		}

		var credential = credentials with
		{
			AvailableModelIds = available,
			AvailableClassifierModelIds = classifiers,
		};
		OAuthStore.Save(ProviderKey, credential, agentDir);
		return credential;
	}

	public static async Task<OAuthCredential?> RefreshAsync(
		OAuthCredential credential,
		string? agentDir = null,
		CancellationToken cancellationToken = default)
	{
		if (credential.Refresh.Length == 0)
		{
			return null;
		}

		using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
		try
		{
			var refreshed = await RefreshCoreAsync(http, credential, cancellationToken).ConfigureAwait(false);
			OAuthStore.Save(ProviderKey, refreshed, agentDir);
			return refreshed;
		}
		catch (Exception exception) when (exception is CodexAuthException or HttpRequestException ||
			(exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
		{
			return null;
		}
	}

	internal static async Task<OAuthCredential> RefreshCoreAsync(
		HttpClient http,
		OAuthCredential credential,
		CancellationToken cancellationToken)
	{
		var domain = credential.EnterpriseUrl is { Length: > 0 } enterprise
			? NormalizeDomain(enterprise) ?? "github.com"
			: "github.com";
		var refreshed = await ExchangeCopilotTokenAsync(http, credential.Refresh, domain, cancellationToken)
			.ConfigureAwait(false);
		try
		{
			var catalog = await FetchCatalogAsync(http, refreshed, retryRateLimits: false, cancellationToken)
				.ConfigureAwait(false);
			return refreshed with
			{
				AvailableModelIds = catalog.AvailableModelIds,
				AvailableClassifierModelIds = catalog.ClassifierModelIds,
			};
		}
		catch (Exception exception) when (exception is CodexAuthException or HttpRequestException ||
			(exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
		{
			// 令牌已刷新成功：目录请求失败时保留旧账号列表，仍把新令牌保存下去。
			return refreshed with
			{
				AvailableModelIds = credential.AvailableModelIds,
				AvailableClassifierModelIds = credential.AvailableClassifierModelIds,
			};
		}
	}

	internal sealed record CopilotModelCatalog(
		List<string> AvailableModelIds,
		List<string> ClassifierModelIds,
		List<string> PolicyModelIds);

	private static async Task<CopilotModelCatalog> FetchCatalogAsync(
		HttpClient http,
		OAuthCredential credential,
		bool retryRateLimits,
		CancellationToken cancellationToken)
	{
		var baseUrl = credential.BaseUrl ?? "https://api.individual.githubcopilot.com";
		var allowPolicyFallback = string.Equals(baseUrl, "https://api.individual.githubcopilot.com", StringComparison.Ordinal);
		using var response = await SendCopilotRequestAsync(
			http,
			() =>
			{
				var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/models");
				AddCopilotHeaders(request, credential.Access, json: false);
				request.Headers.TryAddWithoutValidation("accept", "application/json");
				request.Headers.TryAddWithoutValidation("x-github-api-version", "2026-06-01");
				return request;
			},
			retryRateLimits ? 2 : 0,
			retryRateLimits ? 5000 : 0,
			cancellationToken).ConfigureAwait(false);
		var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new CodexAuthException($"Copilot 目录请求失败（HTTP {(int)response.StatusCode}）：{body}");
		}

		return ParseCatalog(body, allowPolicyFallback);
	}

	internal static CopilotModelCatalog ParseCatalog(string body, bool allowPolicyFallback)
	{
		JsonNode? parsed;
		try
		{
			parsed = JsonNode.Parse(body);
		}
		catch (System.Text.Json.JsonException exception)
		{
			throw new CodexAuthException($"Copilot 目录响应无法解析：{exception.Message}");
		}

		if (parsed is not JsonObject root || root["data"] is not JsonArray data)
		{
			throw new CodexAuthException("Copilot 目录响应缺少 data 数组");
		}

		var known = ModelRegistry.LoadDefault().List("github-copilot")
			.Where(static model => model.Type == ModelType.Chat)
			.Select(static model => model.Id)
			.ToHashSet(StringComparer.Ordinal);
		var entries = new List<(string Id, string? Type, bool Picker, string? Policy)>();
		foreach (var item in data)
		{
			if (item is not JsonObject entry || Text(entry, "id") is not { Length: > 0 } id) continue;
			var capabilities = entry["capabilities"] as JsonObject;
			var supports = capabilities?["supports"] as JsonObject;
			if (supports?["tool_calls"] is JsonValue toolCalls && toolCalls.TryGetValue<bool>(out var supportsTools) && !supportsTools)
			{
				continue;
			}

			var picker = entry["model_picker_enabled"] is JsonValue pickerValue &&
				pickerValue.TryGetValue<bool>(out var pickerEnabled) && pickerEnabled;
			entries.Add((id, Text(capabilities, "type"), picker, Text(entry["policy"] as JsonObject, "state")));
		}

		var classifierIds = entries
			.Where(static item => item.Type == "decisions" && item.Policy != "disabled")
			.Select(static item => item.Id)
			.ToList();
		var pickerIds = entries
			.Where(static item => item.Picker && item.Policy != "disabled")
			.Select(static item => item.Id)
			.ToList();
		var usePolicyFallback = allowPolicyFallback && pickerIds.Count == 0;
		var availableIds = pickerIds.Count > 0 || !allowPolicyFallback
			? pickerIds
			: entries.Where(static item => item.Policy == "enabled").Select(static item => item.Id).ToList();
		var policyIds = entries
			.Where(item => item.Policy == "unconfigured" && known.Contains(item.Id) && (item.Picker || usePolicyFallback))
			.Select(static item => item.Id)
			.ToList();
		return new CopilotModelCatalog(availableIds, classifierIds, policyIds);
	}

	private static async Task<List<string>> EnablePolicyModelsAsync(
		HttpClient http,
		OAuthCredential credential,
		IReadOnlyList<string> modelIds,
		CancellationToken cancellationToken)
	{
		var enabled = new List<string>();
		var baseUrl = credential.BaseUrl ?? "https://api.individual.githubcopilot.com";
		foreach (var modelId in modelIds)
		{
			try
			{
				if (await EnablePolicyModelAsync(http, baseUrl, credential.Access, modelId, cancellationToken)
					.ConfigureAwait(false))
				{
					enabled.Add(modelId);
				}
			}
			catch (CopilotRateLimitedException)
			{
				break;
			}
			catch (HttpRequestException)
			{
				// 策略启用是尽力而为：网络失败跳过当前模型，其它模型仍可尝试。
			}
		}

		return enabled;
	}

	private static async Task<bool> EnablePolicyModelAsync(
		HttpClient http,
		string baseUrl,
		string token,
		string modelId,
		CancellationToken cancellationToken)
	{
		var started = Environment.TickCount64;
		for (var attempt = 0; ; attempt++)
		{
			using var request = new HttpRequestMessage(HttpMethod.Post,
				$"{baseUrl}/models/{Uri.EscapeDataString(modelId)}/policy");
			request.Content = new StringContent("{\"state\":\"enabled\"}", Encoding.UTF8, "application/json");
			AddCopilotHeaders(request, token, json: true);
			request.Headers.TryAddWithoutValidation("openai-intent", "chat-policy");
			request.Headers.TryAddWithoutValidation("x-interaction-type", "chat-policy");
			using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
			if (response.StatusCode != HttpStatusCode.TooManyRequests) return response.IsSuccessStatusCode;
			if (attempt >= 2 || Environment.TickCount64 - started > 5000)
			{
				throw new CopilotRateLimitedException();
			}

			var delay = RetryDelay(response.Headers.RetryAfter, attempt);
			if (Environment.TickCount64 - started + (long)delay.TotalMilliseconds > 5000)
			{
				throw new CopilotRateLimitedException();
			}

			await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
		}
	}

	private static async Task<HttpResponseMessage> SendCopilotRequestAsync(
		HttpClient http,
		Func<HttpRequestMessage> createRequest,
		int maxRetries,
		int maxElapsedMs,
		CancellationToken cancellationToken)
	{
		var started = Environment.TickCount64;
		for (var attempt = 0; ; attempt++)
		{
			using var request = createRequest();
			var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
				.ConfigureAwait(false);
			if (response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= maxRetries)
			{
				return response;
			}

			var delay = RetryDelay(response.Headers.RetryAfter, attempt);
			if (Environment.TickCount64 - started + (long)delay.TotalMilliseconds > maxElapsedMs)
			{
				return response;
			}

			response.Dispose();
			await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
		}
	}

	private static TimeSpan RetryDelay(RetryConditionHeaderValue? retryAfter, int attempt)
	{
		if (retryAfter?.Delta is { } delta)
		{
			return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
		}
		if (retryAfter?.Date is { } date)
		{
			var remaining = date - DateTimeOffset.UtcNow;
			return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
		}
		return TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt));
	}

	private static void AddCopilotHeaders(HttpRequestMessage request, string token, bool json)
	{
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {token}");
		request.Headers.TryAddWithoutValidation("user-agent", CopilotUserAgent);
		request.Headers.TryAddWithoutValidation("editor-version", "vscode/1.107.0");
		request.Headers.TryAddWithoutValidation("editor-plugin-version", "copilot-chat/0.35.0");
		request.Headers.TryAddWithoutValidation("copilot-integration-id", "vscode-chat");
		if (json)
		{
			request.Content?.Headers.ContentType = new MediaTypeHeaderValue("application/json");
		}
	}

	private static string? Text(JsonObject? entry, string key) =>
		entry?[key] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

	private sealed class CopilotRateLimitedException : Exception;


	private static async Task<string> PollAccessTokenAsync(
		HttpClient http,
		string domain,
		string deviceCode,
		int interval,
		int expiresIn,
		CancellationToken cancellationToken)
	{
		var deadline = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
		while (DateTimeOffset.UtcNow < deadline)
		{
			await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, interval)), cancellationToken).ConfigureAwait(false);
			using var poll = await http.PostAsync(
				$"https://{domain}/login/oauth/access_token",
				new FormUrlEncodedContent(new Dictionary<string, string>
				{
					["client_id"] = ClientId,
					["device_code"] = deviceCode,
					["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
				}),
				cancellationToken).ConfigureAwait(false);
			var body = await poll.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
			var json = JsonNode.Parse(body) as JsonObject;
			if (json?["access_token"]?.GetValue<string>() is { Length: > 0 } token)
			{
				return token;
			}

			var error = json?["error"]?.GetValue<string>();
			if (error == "authorization_pending")
			{
				continue;
			}

			if (error == "slow_down")
			{
				interval += 5;
				continue;
			}

			throw new CodexAuthException($"GitHub 设备授权失败：{error ?? body}");
		}

		throw new CodexAuthException("GitHub 设备授权超时");
	}

	private static async Task<OAuthCredential> ExchangeCopilotTokenAsync(
		HttpClient http,
		string githubToken,
		string domain,
		CancellationToken cancellationToken)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.{domain}/copilot_internal/v2/token");
		request.Headers.TryAddWithoutValidation("accept", "application/json");
		request.Headers.TryAddWithoutValidation("authorization", $"Bearer {githubToken}");
		request.Headers.TryAddWithoutValidation("user-agent", CopilotUserAgent);
		request.Headers.TryAddWithoutValidation("editor-version", "vscode/1.107.0");
		request.Headers.TryAddWithoutValidation("editor-plugin-version", "copilot-chat/0.35.0");
		request.Headers.TryAddWithoutValidation("copilot-integration-id", "vscode-chat");
		using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
		var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new CodexAuthException($"Copilot 令牌交换失败（HTTP {(int)response.StatusCode}）：{body}");
		}

		var json = JsonNode.Parse(body) as JsonObject
			?? throw new CodexAuthException("Copilot 令牌响应不是对象");
		var token = json["token"]?.GetValue<string>();
		var expiresAt = json["expires_at"]?.GetValue<double>() ?? 0;
		if (token is not { Length: > 0 } || expiresAt <= 0)
		{
			throw new CodexAuthException("Copilot 令牌响应缺少字段");
		}

		return new OAuthCredential
		{
			Access = token,
			Refresh = githubToken,
			Expires = (long)expiresAt - 300,
			EnterpriseUrl = domain == "github.com" ? null : domain,
			BaseUrl = BaseUrlFromToken(token) ?? (domain == "github.com" ? "https://api.individual.githubcopilot.com" : $"https://copilot-api.{domain}"),
		};
	}

	private static string? BaseUrlFromToken(string token)
	{
		var match = ProxyEndpoint().Match(token);
		if (!match.Success)
		{
			return null;
		}

		var host = match.Groups[1].Value.Replace("proxy.", "api.", StringComparison.Ordinal);
		return $"https://{host}";
	}

	private static string? NormalizeDomain(string? input)
	{
		if (string.IsNullOrWhiteSpace(input))
		{
			return null;
		}

		var value = input.Trim();
		try
		{
			var uri = value.Contains("://", StringComparison.Ordinal) ? new Uri(value) : new Uri($"https://{value}");
			return uri.Host;
		}
		catch (UriFormatException)
		{
			return null;
		}
	}

	[GeneratedRegex("proxy-ep=([^;]+)")]
	private static partial Regex ProxyEndpoint();
}

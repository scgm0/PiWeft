using System.Collections.Frozen;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.Ai.Providers.PiMessages;

namespace PiWeft.CodingAgent;

public sealed partial class CodingAgentSession
{
	private const string RadiusCreditsUsedWarning =
		"Your Radius membership credits have been used up. This model is now using pay-as-you-go credits.";

	// pi 的 provider auth.oauth.isSubscription：这些供应商用 OAuth 凭据时走订阅额度。
	// kimi-coding 另有硬编码标签，下面单独处理。
	private static readonly FrozenSet<string> SubscriptionOAuthProviders = new[]
	{
		"anthropic",
		"openai",
		"openai-codex",
		"github-copilot",
		"xai",
		"kimi-coding",
		"meta",
	}.ToFrozenSet(StringComparer.Ordinal);

	private readonly object _billingGate = new();
	private string? _radiusPoolProvider;
	private string? _radiusPoolModelId;
	private string? _radiusPool;
	private string? _publishedBillingLabel;

	/// 当前会话显示在模型旁的计费标签，与 pi footer 的 `(sub)`/`(payg)` 一致。
	public string? BillingLabel => ComputeBillingLabel(_agent.Model, MatchingRadiusPool(_agent.Model));

	/// 标签变化时触发；轮询或切换模型时宿主也可以直接读取 <see cref="BillingLabel"/>。
	public event Action<string?>? BillingChanged;

	/// 每个 2xx 响应更新最近一次 Radius 信用池；只有同一 provider/model 从 plan 变 payg 时警告一次。
	private void UpdateBillingFromResponse(ProviderResponse response, Model model)
	{
		if (response.Status is < 200 or >= 300)
		{
			return;
		}

		string? warning = null;
		lock (_billingGate)
		{
			var header = ReadHeader(response, "x-radius-credit-pool");
			var pool = string.Equals(model.Api, PiMessagesProvider.ApiId, StringComparison.Ordinal) &&
				header is "plan" or "payg"
					? header
					: null;
			// 其它 provider 或无效头会清掉上一次记录，与 pi 的 lastPool.delete 一致。
			if (pool is null)
			{
				_radiusPoolProvider = null;
				_radiusPoolModelId = null;
				_radiusPool = null;
			}
			else
			{
				var previous = MatchingPoolLocked(model);
				_radiusPoolProvider = model.Provider;
				_radiusPoolModelId = model.Id;
				_radiusPool = pool;
				if (previous == "plan" && pool == "payg")
				{
					warning = RadiusCreditsUsedWarning;
				}
			}
		}

		if (warning is not null)
		{
			UiHost?.Notify(new UiNotifyRequest(warning, "warning"));
		}

		PublishBillingChanged();
	}

	private string? MatchingRadiusPool(Model model)
	{
		lock (_billingGate)
		{
			return MatchingPoolLocked(model);
		}
	}

	private string? MatchingPoolLocked(Model model)
	{
		if (!string.Equals(model.Api, PiMessagesProvider.ApiId, StringComparison.Ordinal))
		{
			return null;
		}

		return string.Equals(_radiusPoolProvider, model.Provider, StringComparison.Ordinal) &&
			string.Equals(_radiusPoolModelId, model.Id, StringComparison.Ordinal)
				? _radiusPool
				: null;
	}

	private string? ComputeBillingLabel(Model model, string? pool)
	{
		if (pool == "plan")
		{
			return "(sub)";
		}

		if (pool == "payg")
		{
			return "(payg)";
		}

		// Kimi Coding 即使走 API Key 也按订阅额度计费。
		if (string.Equals(model.Provider, "kimi-coding", StringComparison.Ordinal))
		{
			return "(sub)";
		}

		return IsUsingSubscription(model.Provider) ? "(sub)" : null;
	}

	/// 与 pi 的 isUsingSubscription 对齐：只有 OAuth 凭据且供应商 OAuth 声明为订阅时才算，
	/// 显式 API Key 覆盖会压过 OAuth 凭据。
	private bool IsUsingSubscription(string provider)
	{
		if (!SubscriptionOAuthProviders.Contains(provider))
		{
			return false;
		}

		if (!string.IsNullOrEmpty(_streamOptions.ApiKey) ||
			_apiKeyForProvider?.Invoke(provider) is { Length: > 0 })
		{
			return false;
		}

		return OAuthStore.HasCredential(provider);
	}

	private void PublishBillingChanged()
	{
		var model = _agent.Model;
		var label = ComputeBillingLabel(model, MatchingRadiusPool(model));
		var changed = false;
		lock (_billingGate)
		{
			if (!string.Equals(_publishedBillingLabel, label, StringComparison.Ordinal))
			{
				_publishedBillingLabel = label;
				changed = true;
			}
		}

		if (changed)
		{
			BillingChanged?.Invoke(label);
		}
	}

	private static string? ReadHeader(ProviderResponse response, string name)
	{
		if (response.Headers.TryGetValue(name, out var direct))
		{
			return direct;
		}

		foreach (var (key, value) in response.Headers)
		{
			if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
			{
				return value;
			}
		}

		return null;
	}
}

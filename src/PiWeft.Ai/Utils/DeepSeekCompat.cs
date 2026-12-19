using System.Text.Json.Nodes;

namespace PiWeft.Ai.Utils;

/// DeepSeek 的兼容口径：Anthropic Messages 上思考只用 enabled/disabled 加
/// <c>output_config.effort</c>，历史 thinking 不带签名，工具定义不认 Anthropic 的
/// <c>eager_input_streaming</c> / <c>strict</c>；OpenAI 兼容层默认开启思考，
/// 并要求每条助手消息回放 <c>reasoning_content</c>。
public static class DeepSeekCompat
{
	/// 模型名、供应商名或 BaseUrl 带 DeepSeek，或目录显式声明 <c>thinkingFormat=deepseek</c>。
	public static bool IsDeepSeek(Model model) =>
		ContainsDeepSeek(model.Id) ||
		ContainsDeepSeek(model.Provider) ||
		ContainsDeepSeek(model.BaseUrl) ||
		string.Equals(ModelCompat.Text(model, "thinkingFormat"), "deepseek", StringComparison.Ordinal);

	/// 供应商名、BaseUrl 或模型名带 DeepSeek 即视为 DeepSeek 系端点，覆盖自定义域名中转站。
	public static bool LooksDeepSeek(string? provider, string? baseUrl, string? modelId) =>
		ContainsDeepSeek(provider) || ContainsDeepSeek(baseUrl) || ContainsDeepSeek(modelId);

	/// 官方 DeepSeek 端点（供应商名或域名为 deepseek），才补 thinking 开关等全套探测结论。
	public static bool IsOfficialEndpoint(string? provider, string? baseUrl) =>
		string.Equals(provider, "deepseek", StringComparison.OrdinalIgnoreCase) ||
		(baseUrl?.Contains("deepseek.com", StringComparison.OrdinalIgnoreCase) == true);

	/// 文本里是否带 DeepSeek 标记（大小写不敏感）。
	public static bool ContainsDeepSeek(string? value) =>
		value?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) == true;

	/// DeepSeek 中转站的 compat 兜底：只补缺失的键，显式写入的值（含 false）优先；
	/// 已声明 <c>thinkingFormat=qwen</c> 的网关保持原样。
	/// 中转站常不转发 DeepSeek 的开发角色与 reasoning_content 回放要求，缺键会报
	/// unknown variant 'developer' 或 reasoning_content must be passed back 的 400。
	/// 官方端点额外补 thinking 开关与 max_tokens 字段，与 pi 的 detectCompat 一致。
	public static JsonObject? ApplyDefaults(
		JsonObject? compat,
		string? provider,
		string? baseUrl,
		string? modelId,
		string? api)
	{
		if (!string.Equals(api, "openai-completions", StringComparison.Ordinal) ||
			!LooksDeepSeek(provider, baseUrl, modelId))
		{
			return compat;
		}

		if (compat?["thinkingFormat"] is JsonValue format &&
			format.TryGetValue<string>(out var thinkingFormat) &&
			string.Equals(thinkingFormat, "qwen", StringComparison.Ordinal))
		{
			return compat;
		}

		var official = IsOfficialEndpoint(provider, baseUrl);
		if (Has(compat, "requiresReasoningContentOnAssistantMessages") &&
			Has(compat, "supportsDeveloperRole") &&
			(!official || (Has(compat, "thinkingFormat") && Has(compat, "maxTokensField") && Has(compat, "supportsStore"))))
		{
			return compat;
		}

		var merged = compat is null ? new JsonObject() : (JsonObject)compat.DeepClone();
		if (!Has(merged, "requiresReasoningContentOnAssistantMessages")) merged["requiresReasoningContentOnAssistantMessages"] = true;
		if (!Has(merged, "supportsDeveloperRole")) merged["supportsDeveloperRole"] = false;
		if (official)
		{
			if (!Has(merged, "thinkingFormat")) merged["thinkingFormat"] = "deepseek";
			if (!Has(merged, "maxTokensField")) merged["maxTokensField"] = "max_tokens";
			if (!Has(merged, "supportsStore")) merged["supportsStore"] = false;
		}

		return merged;
	}

	private static bool Has(JsonObject? node, string key) => node?[key] is not null;

	/// 把 Pi 的思考档位收敛到 DeepSeek 支持的 low / high / max。
	public static string EffortFor(Model model, string level)
	{
		var mapped = model.ThinkingLevelMap?.TryGetValue(level, out var value) == true && value is not null
			? value
			: level;
		return mapped switch
		{
			"low" => "low",
			"medium" or "high" => "high",
			"xhigh" or "max" => "max",
			"minimal" => "low",
			_ => "high",
		};
	}
}

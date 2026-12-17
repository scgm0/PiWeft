namespace PiWeft.Ai.Utils;

/// DeepSeek 在 Anthropic Messages 协议上的兼容口径：思考只用 enabled/disabled 加
/// <c>output_config.effort</c>，历史 thinking 不带签名，工具定义不认 Anthropic 的
/// <c>eager_input_streaming</c> / <c>strict</c>，缓存与工具变化也由服务端自动处理。
internal static class DeepSeekCompat
{
	/// 模型名或供应商名带 DeepSeek，或目录显式声明 <c>thinkingFormat=deepseek</c>。
	public static bool IsDeepSeek(Model model) =>
		ContainsDeepSeek(model.Id) ||
		ContainsDeepSeek(model.Provider) ||
		string.Equals(ModelCompat.Text(model, "thinkingFormat"), "deepseek", StringComparison.Ordinal);

	public static bool ContainsDeepSeek(string? value) =>
		value?.Contains("deepseek", StringComparison.OrdinalIgnoreCase) == true;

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

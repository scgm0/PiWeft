using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// 思考强度的解析规则，起始页、会话输入框与配置保存共用一套：
/// 每模型表优先于全局默认，切换模型时再退回当前档位，与 pi 的 <c>_getThinkingLevelForModelSwitch</c> 一致。
internal static class ThinkingDefaults
{
	/// 起始页与会话启动时使用的默认档位：每模型表 → 全局默认 → Medium。
	public static string Resolve(Model model, CodingAgentSettings settings)
	{
		var level = settings.ModelThinkingLevels.GetValueOrDefault($"{model.Provider}/{model.Id}")
			?? settings.DefaultThinkingLevel
			?? ThinkingLevels.Medium;
		return ThinkingLevelResolver.Clamp(model, level);
	}

	/// 切换模型时选择的档位：每模型表 → 全局默认 → 当前档位。
	public static string OnModelSwitch(Model target, CodingAgentSettings settings, string? current)
	{
		var level = settings.ModelThinkingLevels.GetValueOrDefault($"{target.Provider}/{target.Id}")
			?? settings.DefaultThinkingLevel
			?? (string.IsNullOrEmpty(current) ? ThinkingLevels.Medium : current);
		return ThinkingLevelResolver.Clamp(target, level);
	}
}

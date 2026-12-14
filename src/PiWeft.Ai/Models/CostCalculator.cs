namespace PiWeft.Ai;

/// 对应 pi 的 <c>calculateCost</c>：先套用命中输入阈值中最高的整请求价格档位，
/// 再对 Anthropic 的 1 小时缓存写入按基础输入价的 2 倍计费。会就地写入并返回 <paramref name="usage"/> 的费用。
public static class CostCalculator
{
	public static Usage Calculate(Model model, Usage usage)
	{
		var inputTokens = usage.Input + usage.CacheRead + usage.CacheWrite;

		var cost = model.Cost;
		ModelCostRates rates = cost;
		var matchedThreshold = double.NegativeInfinity;
		foreach (var tier in cost.Tiers ?? [])
		{
			if (inputTokens > tier.InputTokensAbove && tier.InputTokensAbove > matchedThreshold)
			{
				rates = tier;
				matchedThreshold = tier.InputTokensAbove;
			}
		}

		var longWrite = usage.CacheWrite1h ?? 0;
		var shortWrite = usage.CacheWrite - longWrite;

		var input = rates.Input / 1_000_000.0 * usage.Input;
		var output = rates.Output / 1_000_000.0 * usage.Output;
		var cacheRead = rates.CacheRead / 1_000_000.0 * usage.CacheRead;
		var cacheWrite = (rates.CacheWrite * shortWrite + rates.Input * 2 * longWrite) / 1_000_000.0;

		return usage with
		{
			Cost = new UsageCost
			{
				Input = input,
				Output = output,
				CacheRead = cacheRead,
				CacheWrite = cacheWrite,
				Total = input + output + cacheRead + cacheWrite,
			},
		};
	}
}

public static class ThinkingLevelResolver
{
	/// <summary>按模型的推理开关与档位映射列出可用思考档位。</summary>
	public static IReadOnlyList<string> GetSupported(Model model) =>
		GetSupported(model.Reasoning, model.ThinkingLevelMap);

	/// <summary>按推理开关与档位映射列出可用思考档位；配置页在模型入库前用它预演勾选态。</summary>
	public static IReadOnlyList<string> GetSupported(bool reasoning, IReadOnlyDictionary<string, string?>? map)
	{
		if (!reasoning)
		{
			return [ThinkingLevels.Off];
		}

		var supported = new List<string>();
		foreach (var level in ThinkingLevels.Model)
		{
			string? mapped = null;
			var hasMapping = map?.TryGetValue(level, out mapped) == true;

			if (hasMapping && mapped is null)
			{
				continue;
			}

			// xhigh/max 需要显式开启：必须有映射值才会启用。
			if ((level == ThinkingLevels.XHigh || level == ThinkingLevels.Max) && !hasMapping)
			{
				continue;
			}

			supported.Add(level);
		}

		return supported;
	}

	/// <summary>勾选或取消一个档位后的新映射；返回 <see langword="null"/> 表示不必写 <c>thinkingLevelMap</c>。</summary>
	/// <param name="map">当前映射。</param>
	/// <param name="level">要改的档位。</param>
	/// <param name="enabled">勾选为可用，取消为不可用。</param>
	/// <param name="restoreWire">重新勾选时恢复的 wire 值；取消写 <c>null</c> 后原值就丢了，界面靠它把值带回来。</param>
	/// <remarks>
	/// 与 pi 的判定配套：off..high 缺条目即恒等映射，取消时写 <c>null</c>；xhigh/max 缺条目等于不存在，
	/// 勾选时写同名值、取消时删条目。已有的非恒等 wire 值原样保留。
	/// </remarks>
	public static IReadOnlyDictionary<string, string?>? WithLevel(
		IReadOnlyDictionary<string, string?>? map,
		string level,
		bool enabled,
		string? restoreWire = null)
	{
		var next = map is null
			? new Dictionary<string, string?>(StringComparer.Ordinal)
			: new Dictionary<string, string?>(map, StringComparer.Ordinal);
		var explicitMapping = level is ThinkingLevels.XHigh or ThinkingLevels.Max;
		if (enabled)
		{
			if (next.TryGetValue(level, out var existing) && existing is not null)
			{
				return next;
			}

			if (restoreWire is { Length: > 0 })
			{
				next[level] = restoreWire;
			}
			else if (explicitMapping)
			{
				next[level] = level;
			}
			else
			{
				next.Remove(level);
			}
		}
		else if (explicitMapping)
		{
			next.Remove(level);
		}
		else
		{
			next[level] = null;
		}

		return next.Count > 0 ? next : null;
	}

	/// <summary>把请求的档位收敛到模型支持的范围：先升后降找最近的可用档位。</summary>
	public static string Clamp(Model model, string level)
	{
		var available = GetSupported(model);
		if (available.Contains(level, StringComparer.Ordinal))
		{
			return level;
		}

		var requestedIndex = Array.IndexOf(ThinkingLevels.Model, level);
		if (requestedIndex == -1)
		{
			return available.Count > 0 ? available[0] : ThinkingLevels.Off;
		}

		for (var i = requestedIndex; i < ThinkingLevels.Model.Length; i++)
		{
			if (available.Contains(ThinkingLevels.Model[i], StringComparer.Ordinal))
			{
				return ThinkingLevels.Model[i];
			}
		}

		for (var i = requestedIndex - 1; i >= 0; i--)
		{
			if (available.Contains(ThinkingLevels.Model[i], StringComparer.Ordinal))
			{
				return ThinkingLevels.Model[i];
			}
		}

		return available.Count > 0 ? available[0] : ThinkingLevels.Off;
	}
}

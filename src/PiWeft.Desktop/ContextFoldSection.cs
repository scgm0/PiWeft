using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.Ai;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// <summary>设置 → 运行时 → 上下文折叠。所有改动即时写入全局 settings.json。</summary>
internal sealed class ContextFoldSection
{
	private static readonly Dictionary<string, PropertyInfo> OverrideProperties = typeof(ContextFoldModelOverride)
		.GetProperties(BindingFlags.Public | BindingFlags.Instance)
		.ToDictionary(static property => JsonNamingPolicy.CamelCase.ConvertName(property.Name), StringComparer.Ordinal);

	private readonly Func<string> _agentDir;
	private readonly Action _saved;
	private readonly Action<string, ToastKind> _toast;
	private readonly Func<Model?>? _currentModel;
	private readonly StackPanel _body = new();
	private readonly TextBlock _status = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText();
	private ContextFoldSettings _settings = new();

	public ContextFoldSection(Func<string> agentDir, Action saved, Action<string, ToastKind> toast, Func<Model?>? currentModel = null)
	{
		_agentDir = agentDir;
		_saved = saved;
		_toast = toast;
		_currentModel = currentModel;
		_body.Spacing(AppTheme.Space3);
		Reload();
	}

	public UIElement View => _body;

	private void Reload()
	{
		_settings = ContextFoldSettingsWriter.Load(_agentDir());
		_status.Text(string.Empty);
		_body.Clear();
		_body.Children(
			SettingsUi.Group(
				"package",
				Strings.SettingsContextFold,
				SettingsUi.Rows(
				[
					Switch(Strings.SettingsContextFoldTiers, Strings.SettingsContextFoldTiersHint, _settings.TiersEnabled, "tiersEnabled"),
					Switch(Strings.SettingsContextFoldLean, Strings.SettingsContextFoldLeanHint, _settings.LeanPrompts, "leanPrompts"),
					Switch(Strings.SettingsContextFoldBlockOps, Strings.SettingsContextFoldBlockOpsHint, _settings.BlockOpsEnabled, "blockOpsEnabled"),
				]),
				Strings.SettingsContextFoldHint),
			SettingsUi.Group(
				"panel-left",
				Strings.SettingsContextFoldWindow,
				SettingsUi.Rows(
				[
					Int(Strings.SettingsContextFoldRecentMessages, Strings.SettingsContextFoldRecentMessagesHint, _settings.PreserveRecentMessages, 0, 100, "preserveRecentMessages"),
					Int(Strings.SettingsContextFoldRecentTokens, Strings.SettingsContextFoldRecentTokensHint, _settings.PreserveRecentTokens, 0, 1_000_000, "preserveRecentTokens"),
					Int(Strings.SettingsContextFoldMinRange, Strings.SettingsContextFoldMinRangeHint, _settings.MinCompressRange, 0, 1_000_000, "minCompressRange"),
				])),
			SettingsUi.Group(
				"list-checks",
				Strings.SettingsContextFoldLimits,
				SettingsUi.Rows(
				[
					Int(Strings.SettingsContextFoldMaxSummary, Strings.SettingsContextFoldMaxSummaryHint, _settings.MaxSummaryLength, 1, 1_000_000, "maxSummaryLength"),
					Int(Strings.SettingsContextFoldMinSummary, Strings.SettingsContextFoldMinSummaryHint, _settings.MinSummaryLength, 0, 1_000_000, "minSummaryLength"),
					Int(Strings.SettingsContextFoldTier2, Strings.SettingsContextFoldTier2Hint, _settings.Tier2Trigger, 1, 100_000, "tier2Trigger"),
					Int(Strings.SettingsContextFoldTier3, Strings.SettingsContextFoldTier3Hint, _settings.Tier3Trigger, 1, 100_000, "tier3Trigger"),
					Number(Strings.SettingsContextFoldTier2Growth, Strings.SettingsContextFoldTier2GrowthHint, _settings.Tier2GrowthMultiplier, 0.1, 10, "tier2GrowthMultiplier"),
					Int(Strings.SettingsContextFoldGrowthFloor, Strings.SettingsContextFoldGrowthFloorHint, _settings.GrowthFloor, 1, 10_000_000, "growthFloor"),
					Int(Strings.SettingsContextFoldGrowthCap, Strings.SettingsContextFoldGrowthCapHint, _settings.GrowthCap, 1, 10_000_000, "growthCap"),
					Int(Strings.SettingsContextFoldMinGrowthFloor, Strings.SettingsContextFoldMinGrowthFloorHint, _settings.MinGrowthFloor, 1, 10_000_000, "minGrowthFloor"),
					Percent(Strings.SettingsContextFoldGrowthRatio, Strings.SettingsContextFoldGrowthRatioHint, _settings.GrowthRatio, "growthRatio"),
					Percent(Strings.SettingsContextFoldMinGrowthRatio, Strings.SettingsContextFoldMinGrowthRatioHint, _settings.MinGrowthRatio, "minGrowthRatio"),
				])),
			SettingsUi.Group(
				"chart-column",
				Strings.SettingsContextFoldThresholds,
				SettingsUi.Rows(
				[
					Percent(Strings.SettingsContextFoldMinContext, Strings.SettingsContextFoldMinContextHint, _settings.MinContextLimitPct, "minContextLimitPct"),
					Percent(Strings.SettingsContextFoldMaxContext, Strings.SettingsContextFoldMaxContextHint, _settings.MaxContextLimitPct, "maxContextLimitPct"),
					Percent(Strings.SettingsContextFoldEmergency, Strings.SettingsContextFoldEmergencyHint, _settings.EmergencyThresholdPct, "emergencyThresholdPct"),
					Percent(Strings.SettingsContextFoldTruncate, Strings.SettingsContextFoldTruncateHint, _settings.TruncateThreshold, "truncateThreshold"),
					Int(Strings.SettingsContextFoldPromotion, Strings.SettingsContextFoldPromotionHint, _settings.PromotionThreshold, 1, 10_000, "promotionThreshold"),
				]),
				Strings.SettingsContextFoldPercentHint),
			SettingsUi.Group(
				"shield",
				Strings.SettingsContextFoldProtection,
				SettingsUi.Rows(
				[
					List(Strings.SettingsContextFoldProtectedTools, Strings.SettingsContextFoldProtectedToolsHint, _settings.ProtectedTools, "protectedTools"),
					List(Strings.SettingsContextFoldProtectedLatest, Strings.SettingsContextFoldProtectedLatestHint, _settings.ProtectedLatestTools, "protectedLatestTools"),
					List(Strings.SettingsContextFoldNeverPreserveRecent, Strings.SettingsContextFoldNeverPreserveRecentHint, _settings.NeverPreserveRecentTools ?? ContextFoldSettings.DefaultNeverPreserveRecentTools, "neverPreserveRecentTools"),
					List(Strings.SettingsContextFoldPreserveRecentTools, Strings.SettingsContextFoldPreserveRecentToolsHint, _settings.PreserveRecentTools, "preserveRecentTools"),
				])),
			SettingsUi.Group(
				"list-checks",
				Strings.SettingsContextFoldAudit,
				SettingsUi.Rows(
				[
					Switch(Strings.SettingsContextFoldAuditSwitch, Strings.SettingsContextFoldAuditSwitchHint, _settings.AuditConstraints, "auditConstraints"),
					Int(Strings.SettingsContextFoldAnchors, Strings.SettingsContextFoldAnchorsHint, _settings.PreserveAnchorMessages, 0, 50, "preserveAnchorMessages"),
					Int(Strings.SettingsContextFoldAnchorTokens, Strings.SettingsContextFoldAnchorTokensHint, _settings.PreserveAnchorTokens, 0, 100_000, "preserveAnchorTokens"),
					Switch(Strings.SettingsContextFoldCcr, Strings.SettingsContextFoldCcrHint, _settings.CcrEnabled, "ccrEnabled"),
					Int(Strings.SettingsContextFoldCcrMin, Strings.SettingsContextFoldCcrMinHint, _settings.CcrMinToolTokens, 1, 1_000_000, "ccrMinToolTokens"),
					Int(Strings.SettingsContextFoldCcrHead, Strings.SettingsContextFoldCcrHeadHint, _settings.CcrMaxHeadChars, 0, 2_000, "ccrMaxHeadChars"),
					Switch(Strings.SettingsContextFoldDeterministic, Strings.SettingsContextFoldDeterministicHint, _settings.DeterministicFoldEnabled, "deterministicFoldEnabled"),
					Int(Strings.SettingsContextFoldDeterministicMin, Strings.SettingsContextFoldDeterministicMinHint, _settings.DeterministicFoldMinToolTokens, 1, 1_000_000, "deterministicFoldMinToolTokens"),
				])),
			ModelOverridesGroup(),
			new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2).Children(
				AppIcons.TextButton("rotate-ccw", Strings.SettingsContextFoldReset, Reset),
				new TextBlock().Text(Strings.SettingsContextFoldResetHint).FontSize(AppTheme.FontSizeMicro).SubtleText()
					.VerticalAlignment(VerticalAlignment.Center)),
			_status,
			new TextBlock().Text(Strings.SettingsContextFoldConfigHint).FontSize(AppTheme.FontSizeMicro).SubtleText()
				.TextWrapping(TextWrapping.Wrap));
	}

	private UIElement Switch(string title, string description, bool value, string key)
	{
		ToggleSwitch toggle = null!;
		var reverting = false;
		return SettingsUi.SwitchRow(title, description, value, isChecked =>
		{
			if (reverting)
			{
				return;
			}

			if (Save(key, JsonValue.Create(isChecked)))
			{
				return;
			}

			reverting = true;
			toggle.IsChecked(value);
			reverting = false;
		}, out toggle);
	}

	private UIElement Int(string title, string description, long value, long min, long max, string key)
	{
		var box = Input(value.ToString(CultureInfo.InvariantCulture));
		void Commit()
		{
			if (!long.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
			    parsed < min || parsed > max)
			{
				_toast(Strings.SettingsContextFoldInvalid, ToastKind.Error);
				box.Text(value.ToString(CultureInfo.InvariantCulture));
				return;
			}

			if (ValidateNumericChange(_settings, key, parsed) is { } validation)
			{
				_toast(Strings.SettingsContextFoldValidation + validation, ToastKind.Error);
				box.Text(value.ToString(CultureInfo.InvariantCulture));
				return;
			}

			if (!Save(key, JsonValue.Create(parsed)))
			{
				box.Text(value.ToString(CultureInfo.InvariantCulture));
				return;
			}

			value = parsed;
		}

		box.OnLostFocus(Commit);
		box.OnKeyDown(keyEvent =>
		{
			if (keyEvent.Key == Key.Enter)
			{
				Commit();
			}
		});
		return SettingsUi.Row(title, description, box);
	}

	private UIElement Percent(string title, string description, double value, string key)
	{
		var box = Input(FormatPercent(value));
		void Commit()
		{
			if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
			    !double.IsFinite(parsed) || parsed is < 0 or > 100)
			{
				_toast(Strings.SettingsContextFoldInvalid, ToastKind.Error);
				box.Text(FormatPercent(value));
				return;
			}

			var ratio = Math.Round(parsed / 100, 4);
			if (ValidateNumericChange(_settings, key, ratio) is { } validation)
			{
				_toast(Strings.SettingsContextFoldValidation + validation, ToastKind.Error);
				box.Text(FormatPercent(value));
				return;
			}

			if (!Save(key, JsonValue.Create(ratio)))
			{
				box.Text(FormatPercent(value));
				return;
			}

			value = ratio;
		}

		box.OnLostFocus(Commit);
		box.OnKeyDown(keyEvent =>
		{
			if (keyEvent.Key == Key.Enter)
			{
				Commit();
			}
		});
		return SettingsUi.Row(title, description, box);
	}

	private UIElement Number(string title, string description, double value, double min, double max, string key)
	{
		var box = Input(value.ToString("0.###", CultureInfo.InvariantCulture));
		void Commit()
		{
			if (!double.TryParse(box.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
			    !double.IsFinite(parsed) || parsed < min || parsed > max)
			{
				_toast(Strings.SettingsContextFoldInvalid, ToastKind.Error);
				box.Text(value.ToString("0.###", CultureInfo.InvariantCulture));
				return;
			}

			if (ValidateNumericChange(_settings, key, parsed) is { } validation)
			{
				_toast(Strings.SettingsContextFoldValidation + validation, ToastKind.Error);
				box.Text(value.ToString("0.###", CultureInfo.InvariantCulture));
				return;
			}

			if (!Save(key, JsonValue.Create(parsed)))
			{
				box.Text(value.ToString("0.###", CultureInfo.InvariantCulture));
				return;
			}

			value = parsed;
		}

		box.OnLostFocus(Commit);
		box.OnKeyDown(keyEvent =>
		{
			if (keyEvent.Key == Key.Enter)
			{
				Commit();
			}
		});
		return SettingsUi.Row(title, description, box);
	}

	private UIElement List(string title, string description, IReadOnlyList<string> values, string key)
	{
		var baseline = values.ToArray();
		var box = Input(string.Join(", ", baseline)).Width(240).MinWidth(0);
		void Commit()
		{
			var items = box.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Distinct(StringComparer.Ordinal)
				.ToArray();
			if (items.SequenceEqual(baseline, StringComparer.Ordinal))
			{
				box.Text(string.Join(", ", baseline));
				return;
			}

			var nodes = new JsonArray();
			foreach (var item in items)
			{
				nodes.Add((JsonNode)JsonValue.Create(item)!);
			}

			if (!Save(key, nodes))
			{
				box.Text(string.Join(", ", baseline));
				return;
			}

			baseline = items;
			box.Text(string.Join(", ", items));
		}

		box.OnLostFocus(Commit);
		box.OnKeyDown(keyEvent =>
		{
			if (keyEvent.Key == Key.Enter)
			{
				Commit();
			}
		});
		return SettingsUi.Row(title, description, box, stacked: true);
	}

	private UIElement ModelOverridesGroup()
	{
		var summary = new TextBlock().FontSize(AppTheme.FontSizeCaption).PrimaryText()
			.TextWrapping(TextWrapping.Wrap).Text(CurrentModelOverrideSummary());
		var box = new MultiLineTextBox().PrimarySelection(smoothScroll: false)
			.Height(140).StyleName(AppStyles.TextInput)
			.Text(SerializeModelOverrides())
			.Placeholder(Strings.SettingsContextFoldModelOverridesPlaceholder);
		void Apply()
		{
			var parsed = ParseModelOverridesJson(box.Text, out var error);
			if (parsed is null)
			{
				_status.Text(Strings.SettingsContextFoldValidation + error);
				_toast(Strings.SettingsContextFoldValidation + error, ToastKind.Error);
				return;
			}

			if (!Save("modelOverrides", parsed))
			{
				return;
			}

			box.Text(SerializeModelOverrides());
			summary.Text(CurrentModelOverrideSummary());
		}

		var apply = AppIcons.TextButton("check", Strings.SettingsContextFoldModelOverridesApply, Apply)
			.HorizontalAlignment(HorizontalAlignment.Left);
		return SettingsUi.Group(
			"settings",
			Strings.SettingsContextFoldModelOverrides,
			new StackPanel().Spacing(AppTheme.Space2).Children(summary, box, apply),
			Strings.SettingsContextFoldModelOverridesHint);
	}

	private string SerializeModelOverrides()
	{
		var result = new JsonObject();
		foreach (var (key, value) in _settings.ModelOverrides.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
		{
			result[key] = OverrideToJson(value);
		}

		return result.ToJsonString();
	}

	private string CurrentModelOverrideSummary()
	{
		var model = _currentModel?.Invoke();
		if (model is null)
		{
			return Strings.SettingsContextFoldModelOverridesNone;
		}

		var key = $"{model.Provider}/{model.Id}";
		return _settings.ModelOverrides.TryGetValue(key, out var value)
			? $"{Strings.SettingsContextFoldModelOverridesCurrent}：{key}；{OverrideToJson(value).ToJsonString()}"
			: $"{Strings.SettingsContextFoldModelOverridesCurrent}：{key}；无覆盖项";
	}

	private static JsonObject OverrideToJson(ContextFoldModelOverride value)
	{
		var result = new JsonObject();
		foreach (var (name, property) in OverrideProperties)
		{
			var raw = property.GetValue(value);
			if (raw is null)
			{
				continue;
			}

			result[name] = raw switch
			{
				bool boolean => JsonValue.Create(boolean),
				int number => JsonValue.Create(number),
				long wide => JsonValue.Create(wide),
				double real => JsonValue.Create(real),
				IEnumerable<string> list => new JsonArray([.. list.Select(static item => (JsonNode)JsonValue.Create(item)!)]),
				_ => null,
			};
		}

		return result;
	}

	private static JsonObject? ParseModelOverridesJson(string text, out string error)
	{
		error = string.Empty;
		if (string.IsNullOrWhiteSpace(text))
		{
			return [];
		}

		JsonNode? node;
		try
		{
			node = JsonNode.Parse(text);
		}
		catch (JsonException exception)
		{
			error = Strings.SettingsContextFoldModelOverridesInvalid + exception.Message;
			return null;
		}

		if (node is not JsonObject source)
		{
			error = Strings.SettingsContextFoldModelOverridesInvalid;
			return null;
		}

		var result = new JsonObject();
		foreach (var (rawKey, rawValue) in source)
		{
			var key = rawKey.Trim();
			if (key.Length == 0 || !key.Contains('/', StringComparison.Ordinal))
			{
				error = Strings.SettingsContextFoldModelOverridesInvalid;
				return null;
			}

			if (rawValue is not JsonObject value)
			{
				error = Strings.SettingsContextFoldModelOverridesInvalid;
				return null;
			}

			foreach (var (propertyName, propertyValue) in value)
			{
				if (!OverrideProperties.TryGetValue(propertyName, out var property) ||
					!MatchesOverrideValue(property.PropertyType, propertyValue))
				{
					error = Strings.SettingsContextFoldModelOverridesInvalid + $" ({key}.{propertyName})";
					return null;
				}
			}

			result[key] = value.DeepClone();
		}

		return result;
	}

	private static bool MatchesOverrideValue(Type type, JsonNode? value)
	{
		if (value is null)
		{
			return true;
		}

		var underlying = Nullable.GetUnderlyingType(type) ?? type;
		if (underlying == typeof(bool))
		{
			return value is JsonValue boolean && boolean.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False;
		}

		if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(double))
		{
			return value is JsonValue number && number.GetValueKind() == System.Text.Json.JsonValueKind.Number;
		}

		if (typeof(IReadOnlyList<string>).IsAssignableFrom(underlying))
		{
			return value is JsonArray array && array.All(static entry =>
				entry is JsonValue text && text.GetValueKind() == System.Text.Json.JsonValueKind.String);
		}

		return false;
	}

	/// <summary>校验一次数值修改后的跨字段约束；通过返回 null，否则返回给用户的原因。</summary>
	internal static string? ValidateNumericChange(ContextFoldSettings settings, string key, double newValue)
	{
		if (!double.IsFinite(newValue) || newValue < 0)
		{
			return Strings.SettingsContextFoldInvalidRange;
		}

		double Get(string name) => string.Equals(name, key, StringComparison.Ordinal) ? newValue : name switch
		{
			"maxSummaryLength" => settings.MaxSummaryLength,
			"minSummaryLength" => settings.MinSummaryLength,
			"minContextLimitPct" => settings.MinContextLimitPct,
			"maxContextLimitPct" => settings.MaxContextLimitPct,
			"emergencyThresholdPct" => settings.EmergencyThresholdPct,
			"truncateThreshold" => settings.TruncateThreshold,
			"growthFloor" => settings.GrowthFloor,
			"growthCap" => settings.GrowthCap,
			"minGrowthFloor" => settings.MinGrowthFloor,
			"tier2Trigger" => settings.Tier2Trigger,
			"tier3Trigger" => settings.Tier3Trigger,
			_ => newValue,
		};

		if (Get("minSummaryLength") > Get("maxSummaryLength"))
		{
			return Strings.SettingsContextFoldInvalidRange;
		}

		if (Get("minContextLimitPct") > Get("maxContextLimitPct"))
		{
			return Strings.SettingsContextFoldInvalidThreshold;
		}

		if (Get("maxContextLimitPct") > Get("emergencyThresholdPct"))
		{
			return Strings.SettingsContextFoldInvalidEmergency;
		}

		if (Get("emergencyThresholdPct") > Get("truncateThreshold"))
		{
			return Strings.SettingsContextFoldInvalidTruncate;
		}

		if (Get("growthFloor") > Get("growthCap"))
		{
			return Strings.SettingsContextFoldInvalidGrowth;
		}

		if (Get("minGrowthFloor") > Get("growthCap"))
		{
			return Strings.SettingsContextFoldInvalidMinGrowth;
		}

		if (Get("tier2Trigger") > Get("tier3Trigger"))
		{
			return Strings.SettingsContextFoldInvalidTiers;
		}

		return null;
	}

	private TextBox Input(string text) =>
		new TextBox().Text(text).Width(120).Height(AppTheme.ControlHeightSm);

	private bool Save(string key, JsonNode? value)
	{
		if (!ContextFoldSettingsWriter.TrySet(_agentDir(), key, value, out var error))
		{
			_status.Text(Strings.SettingsContextFoldSaveFailed + error);
			_toast(Strings.SettingsContextFoldSaveFailed + error, ToastKind.Error);
			return false;
		}

		_settings = ContextFoldSettingsWriter.Load(_agentDir());
		_saved();
		_status.Text(Strings.SettingsContextFoldSaved);
		return true;
	}

	private void Reset()
	{
		if (!ContextFoldSettingsWriter.TryReset(_agentDir(), out var error))
		{
			_status.Text(Strings.SettingsContextFoldSaveFailed + error);
			_toast(Strings.SettingsContextFoldSaveFailed + error, ToastKind.Error);
			return;
		}

		_saved();
		Reload();
		_toast(Strings.SettingsContextFoldResetDone, ToastKind.Success);
	}

	private static string FormatPercent(double value) =>
		(value * 100).ToString("0.##", CultureInfo.InvariantCulture);
}

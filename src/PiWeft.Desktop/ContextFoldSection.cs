using System.Globalization;
using System.Text.Json.Nodes;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.CodingAgent.Settings;

namespace PiWeft.Desktop;

/// <summary>设置 → 运行时 → 上下文折叠。所有改动即时写入全局 settings.json。</summary>
internal sealed class ContextFoldSection
{
	private readonly Func<string> _agentDir;
	private readonly Action _saved;
	private readonly Action<string, ToastKind> _toast;
	private readonly StackPanel _body = new();
	private readonly TextBlock _status = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText();
	private ContextFoldSettings _settings = new();

	public ContextFoldSection(Func<string> agentDir, Action saved, Action<string, ToastKind> toast)
	{
		_agentDir = agentDir;
		_saved = saved;
		_toast = toast;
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
					Int(Strings.SettingsContextFoldGrowthFloor, Strings.SettingsContextFoldGrowthFloorHint, _settings.GrowthFloor, 0, 10_000_000, "growthFloor"),
					Int(Strings.SettingsContextFoldGrowthCap, Strings.SettingsContextFoldGrowthCapHint, _settings.GrowthCap, 0, 10_000_000, "growthCap"),
					Int(Strings.SettingsContextFoldMinGrowthFloor, Strings.SettingsContextFoldMinGrowthFloorHint, _settings.MinGrowthFloor, 0, 10_000_000, "minGrowthFloor"),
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
					Int(Strings.SettingsContextFoldPromotion, Strings.SettingsContextFoldPromotionHint, _settings.PromotionThreshold, 0, 10_000, "promotionThreshold"),
				]),
				Strings.SettingsContextFoldPercentHint),
			SettingsUi.Group(
				"shield",
				Strings.SettingsContextFoldProtection,
				SettingsUi.Rows(
				[
					List(Strings.SettingsContextFoldProtectedTools, Strings.SettingsContextFoldProtectedToolsHint, _settings.ProtectedTools, "protectedTools"),
					List(Strings.SettingsContextFoldProtectedLatest, Strings.SettingsContextFoldProtectedLatestHint, _settings.ProtectedLatestTools, "protectedLatestTools"),
					List(Strings.SettingsContextFoldNeverPreserveRecent, Strings.SettingsContextFoldNeverPreserveRecentHint, _settings.NeverPreserveRecentTools ?? [], "neverPreserveRecentTools"),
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
					Int(Strings.SettingsContextFoldCcrMin, Strings.SettingsContextFoldCcrMinHint, _settings.CcrMinToolTokens, 100, 1_000_000, "ccrMinToolTokens"),
					Int(Strings.SettingsContextFoldCcrHead, Strings.SettingsContextFoldCcrHeadHint, _settings.CcrMaxHeadChars, 0, 2_000, "ccrMaxHeadChars"),
					Switch(Strings.SettingsContextFoldDeterministic, Strings.SettingsContextFoldDeterministicHint, _settings.DeterministicFoldEnabled, "deterministicFoldEnabled"),
					Int(Strings.SettingsContextFoldDeterministicMin, Strings.SettingsContextFoldDeterministicMinHint, _settings.DeterministicFoldMinToolTokens, 100, 1_000_000, "deterministicFoldMinToolTokens"),
				])),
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

			if (!Save(key, JsonValue.Create(parsed)))
			{
				box.Text(value.ToString(CultureInfo.InvariantCulture));
			}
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
			    parsed is < 0 or > 100)
			{
				_toast(Strings.SettingsContextFoldInvalid, ToastKind.Error);
				box.Text(FormatPercent(value));
				return;
			}

			var ratio = Math.Round(parsed / 100, 4);
			if (!Save(key, JsonValue.Create(ratio)))
			{
				box.Text(FormatPercent(value));
			}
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
		var box = Input(string.Join(", ", values)).Width(240).MinWidth(0);
		void Commit()
		{
			var items = box.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Distinct(StringComparer.Ordinal)
				.ToArray();
			var nodes = new JsonArray();
			foreach (var item in items)
			{
				nodes.Add((JsonNode)JsonValue.Create(item)!);
			}

			if (!Save(key, nodes))
			{
				box.Text(string.Join(", ", values));
				return;
			}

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

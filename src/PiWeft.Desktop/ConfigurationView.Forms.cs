using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.Ai.Auth;
using PiWeft.Ai.Providers;
using PiWeft.Cli;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Settings;
using System.Globalization;
using System.Text.Json.Nodes;

namespace PiWeft.Desktop;

internal sealed partial class ConfigurationView
{
	private void BuildProviders(ScrollAnchor? anchor = null, bool captureAnchor = true)
	{
		_scrollRestoreGeneration++;
		_pendingScrollRestore = null;
		if (captureAnchor) anchor ??= CaptureScrollAnchor();
		EndForm();
		_body.Clear();
		_providerAnchors.Clear();
		_saveForm = () => Save(_root);
		var providers = _root["providers"] as JsonObject ?? new JsonObject();
		if (_batchProvider is not null && !providers.ContainsKey(_batchProvider)) _batchProvider = null;

		var add = AppIcons.PrimaryButton("plus", Strings.ConfigAddProvider, () => EditProvider(null));
		var import = AppIcons.TextButton("folder-open", Strings.ConfigImport, () => _ = ImportAsync(), strong: false);
		var export = AppIcons.TextButton("copy", Strings.ConfigExport, () => _ = ExportAsync(), strong: false);
		if (providers.Count == 0)
		{
			// 空态也要能导入现成配置，不能只留一个新建按钮。
			var emptyActions = new StackPanel().Orientation(Orientation.Horizontal)
				.Spacing(AppTheme.Space2).Children(add, import);
			_body.Children(SettingsUi.Empty("package", Strings.ConfigNoProviders,
				Strings.ConfigNoProvidersHint, emptyActions));
			return;
		}

		var toolbar = new DockPanel().LastChildFill().Children(
			new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(import, export, add)
				.DockRight(),
			new TextBlock().Text(Strings.ConfigProviderCount(providers.Count))
				.FontSize(AppTheme.FontSizeCaption).MutedText().VerticalAlignment(VerticalAlignment.Center));
		_body.Children(toolbar);

		var storedKeys = AuthStore.ReadAllStoredApiKeys(_store.AgentDir);
		foreach (var (name, value) in providers)
		{
			if (value is not JsonObject provider) continue;
			var card = ProviderCard(name, provider, storedKeys);
			_providerAnchors[name] = card;
			_body.Children(card);
		}
		RestoreScrollAnchor(anchor);
	}

	private UIElement ProviderCard(string name, JsonObject provider, IReadOnlyDictionary<string, AuthStore.StoredApiKey> storedKeys)
	{
		var models = provider["models"] as JsonArray ?? new JsonArray();
		var api = ConfigurationModels.Text(provider, "api");
		var url = SafeUrl(ConfigurationModels.Text(provider, "baseUrl"));
		var inlineKey = ConfigurationModels.HasInlineKey(provider);
		storedKeys.TryGetValue(name, out var storedKey);
		var hasStoredKey = !inlineKey && ConfigurationModels.HasStoredKey(storedKey);
		// 只有检测到密钥才挂状态：缺失时保持卡片标题安静，具体提示放在编辑表单里。
		UIElement? keyStatus = inlineKey || hasStoredKey
			? SettingsUi.Status(inlineKey ? Strings.ConfigKeyInline : Strings.ConfigKeyFromAuthShort, AppStyles.RoleSuccess)
			: null;

		var actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				SettingsUi.IconAction("pencil", Strings.ConfigEditProvider, () => EditProvider(name)),
				SettingsUi.IconAction("copy", Strings.ConfigDuplicate, () => Guard(() => DuplicateProvider(name))),
				SettingsUi.IconAction("trash", Strings.Delete, () => _ = DeleteAsync(name, () =>
				{
					_root["providers"]!.AsObject().Remove(name);
					_remoteModelFetches.Remove(name);
					_collapsedProviders.Remove(name);
					if (string.Equals(_batchProvider, name, StringComparison.Ordinal))
					{
						_batchProvider = null;
						_batchSelected.Clear();
					}
					SetDirty(true);
					BuildProviders();
				})));

		var content = new StackPanel().Spacing(AppTheme.Space2);
		if (_remoteModelFetches.TryGetValue(name, out var fetch)) content.Children(RemoteModelPicker(name, fetch));
		content.Children(ModelListExpander(name, models));

		return SettingsUi.Group("package", name, content,
			description: url.Length == 0 ? api : $"{api} · {url}",
			action: actions,
			meta: Strings.ConfigModelCount(models.Count),
			extra: keyStatus);
	}

	private UIElement ModelListExpander(string provider, JsonArray models)
	{
		var isBatch = string.Equals(_batchProvider, provider, StringComparison.Ordinal);
		if (isBatch) _batchSelected.RemoveWhere(index => index < 0 || index >= models.Count);

		var toolbarLeft = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center);
		var toolbarRight = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center);
		Action? refreshBatch = null;

		Button LabelButton(string icon, TextBlock label, Action onClick) =>
			new Button().Ghost()
				.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
					.VerticalAlignment(VerticalAlignment.Center)
					.Children(AppIcons.Icon(icon, AppStyles.RoleSubtle, 14), label))
				.OnClick(onClick);

		if (isBatch)
		{
			var countText = new TextBlock().FontSize(AppTheme.FontSizeMicro).AccentText()
				.VerticalAlignment(VerticalAlignment.Center)
				.Text(Strings.ConfigBatchSelected(_batchSelected.Count, models.Count));
			var selectAllLabel = new TextBlock().FontSize(AppTheme.FontSizeControl).PrimaryText()
				.VerticalAlignment(VerticalAlignment.Center)
				.Text(models.Count > 0 && _batchSelected.Count >= models.Count
					? Strings.ConfigBatchSelectNone : Strings.ConfigBatchSelectAll);
			var deleteSelectedLabel = new TextBlock().FontSize(AppTheme.FontSizeControl).PrimaryText()
				.VerticalAlignment(VerticalAlignment.Center)
				.Text(Strings.ConfigBatchDeleteSelected(_batchSelected.Count));
			var selectAll = LabelButton("list-checks", selectAllLabel, () =>
			{
				if (_batchSelected.Count >= models.Count && models.Count > 0) _batchSelected.Clear();
				else for (var index = 0; index < models.Count; index++) _batchSelected.Add(index);
				BuildProviders();
			});
			var cancel = LabelButton("x", new TextBlock().FontSize(AppTheme.FontSizeControl).PrimaryText()
				.VerticalAlignment(VerticalAlignment.Center).Text(Strings.ConfigBatchCancel), () =>
			{
				_batchProvider = null;
				_batchSelected.Clear();
				BuildProviders();
			});
			var deleteSelected = LabelButton("trash", deleteSelectedLabel, () => _ = DeleteSelectedModelsAsync(provider));
			deleteSelected.IsEnabled(_batchSelected.Count > 0);
			Aprillz.MewUI.Automation.AutomationProperties.SetName(selectAll, selectAllLabel.Text);
			Aprillz.MewUI.Automation.AutomationProperties.SetName(cancel, Strings.ConfigBatchCancel);
			Aprillz.MewUI.Automation.AutomationProperties.SetName(deleteSelected, deleteSelectedLabel.Text);
			toolbarLeft.Children(countText);
			toolbarRight.Children(selectAll, cancel, deleteSelected);
			refreshBatch = () =>
			{
				var selected = _batchSelected.Count;
				countText.Text = Strings.ConfigBatchSelected(selected, models.Count);
				selectAllLabel.Text = models.Count > 0 && selected >= models.Count
					? Strings.ConfigBatchSelectNone : Strings.ConfigBatchSelectAll;
				deleteSelectedLabel.Text = Strings.ConfigBatchDeleteSelected(selected);
				deleteSelected.IsEnabled(selected > 0);
				Aprillz.MewUI.Automation.AutomationProperties.SetName(selectAll, selectAllLabel.Text);
				Aprillz.MewUI.Automation.AutomationProperties.SetName(deleteSelected, deleteSelectedLabel.Text);
			};
		}
		else
		{
			var fetch = AppIcons.TextButton("download", Strings.ConfigFetchModels, () => _ = FetchRemoteModelsAsync(provider));
			Aprillz.MewUI.Automation.AutomationProperties.SetName(fetch, Strings.ConfigFetchModels);
			var addModel = AppIcons.TextButton("plus", Strings.ConfigAddModel, () => EditModel(provider, null));
			Aprillz.MewUI.Automation.AutomationProperties.SetName(addModel, Strings.ConfigAddModel);
			var batch = AppIcons.TextButton("trash", Strings.ConfigBatchDelete, () =>
			{
				_batchProvider = provider;
				_batchSelected.Clear();
				BuildProviders();
			});
			Aprillz.MewUI.Automation.AutomationProperties.SetName(batch, Strings.ConfigBatchDelete);
			toolbarRight.Children(fetch, addModel, batch);
		}

		List<UIElement> rows = [with(capacity: models.Count)];
		for (var index = 0; index < models.Count; index++)
		{
			rows.Add(ModelRow(provider, models[index], index, models.Count, isBatch, refreshBatch));
		}

		var toolbar = new Grid().Columns("*,auto").Spacing(AppTheme.Space2)
			.Children(toolbarLeft.Column(0), toolbarRight.Column(1));
		UIElement list = rows.Count == 0 ? SettingsUi.Hint(Strings.ConfigNoModelsHint) : SettingsUi.Rows(rows);
		var content = new StackPanel().Spacing(AppTheme.Space2).Children(toolbar, list);

		var header = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(
				new TextBlock().Text(Strings.ConfigModels).FontSize(AppTheme.FontSizeCaption).PrimaryText()
					.VerticalAlignment(VerticalAlignment.Center),
				SettingsUi.Badge(models.Count.ToString(CultureInfo.InvariantCulture)));
		var expander = new Expander().Header(header).IsExpanded(!_collapsedProviders.Contains(provider)).Content(content);
		// 点标题或模型行文字会把焦点交给整张 Expander。展开后的卡片常高过视口，
		// 焦点滚入会把视口推到卡片顶端或底端，表现成第一次点击就跳滚动。
		_focusGuard.TrackFocus(expander);
		expander.ExpandedChanged += expanded =>
		{
			if (expanded) _collapsedProviders.Remove(provider);
			else _collapsedProviders.Add(provider);
		};
		return expander;
	}

	private UIElement ModelRow(string provider, JsonNode? model, int index, int count, bool isBatch, Action? refreshBatch)
	{
		var id = ConfigurationModels.Text(model, "id");
		var displayName = ConfigurationModels.Text(model, "name");
		var heading = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(new TextBlock().Text(id).FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeCaption).PrimaryText());
		if (ConfigurationModels.Text(model, "type") == "image") heading.Children(SettingsUi.Badge(Strings.ConfigImageModel));
		if (ConfigurationModels.Flag(model, "reasoning")) heading.Children(SettingsUi.Badge(Strings.ConfigReasoning));
		if (ConfigurationModels.HasImageInput(model?["input"]))
		{
			heading.Children(SettingsUi.Badge(Strings.ConfigVision));
		}

		List<string> metaParts = [with(capacity: 3)];
		if (displayName.Length > 0 && !string.Equals(displayName, id, StringComparison.Ordinal)) metaParts.Add(displayName);
		metaParts.Add(Strings.ConfigModelMeta(
			ConfigurationModels.Number(model, "contextWindow", 0),
			ConfigurationModels.Number(model, "maxTokens", 0)));
		if (ConfigurationModels.Flag(model, "reasoning"))
		{
			metaParts.Add(Strings.ConfigThinkingSummary(ConfigurationModels.ThinkingLevelsSummary(
				ThinkingLevelResolver.GetSupported(true, ConfigurationModels.ThinkingLevelMap(model)))));
		}
		var meta = new TextBlock().Text(string.Join(" · ", metaParts))
			.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeMicro).FaintText();
		var body = new StackPanel().Spacing(2).Children(heading, meta);
		var ops = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center);
		if (!isBatch)
		{
			var up = SettingsUi.IconAction("arrow-up", Strings.ConfigMoveUp, () => MoveModel(provider, index, -1));
			up.IsEnabled(index > 0);
			var down = SettingsUi.IconAction("arrow-down", Strings.ConfigMoveDown, () => MoveModel(provider, index, 1));
			down.IsEnabled(index < count - 1);
			ops.Children(
				up,
				down,
				SettingsUi.IconAction("copy", Strings.ConfigDuplicateModel, () => DuplicateModel(provider, index)),
				SettingsUi.IconAction("pencil", Strings.ConfigEditModel, () => EditModel(provider, index)),
				SettingsUi.IconAction("trash", Strings.Delete, () => _ = DeleteAsync(id, () => DeleteModel(provider, index))));
		}
		if (!isBatch)
		{
			return new Grid().Columns("*,auto").Spacing(AppTheme.Space3)
				.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
				.Children(body.Column(0), ops.Column(1));
		}

		// 批量模式把勾选框放成独立列：模型标题与元信息一起右移，不会让元信息落在勾选框下方。
		var check = new CheckBox().IsChecked(_batchSelected.Contains(index));
		Aprillz.MewUI.Automation.AutomationProperties.SetName(check, $"{Strings.ConfigBatchSelect} {id}");
		check.CheckedChanged += on =>
		{
			if (on == true) _batchSelected.Add(index);
			else _batchSelected.Remove(index);
			refreshBatch?.Invoke();
		};
		return new Grid().Columns("auto,*").Spacing(AppTheme.Space3)
			.Padding(new Thickness(0, AppTheme.Space2, 0, AppTheme.Space2))
			.Children(check.Column(0).VerticalAlignment(VerticalAlignment.Center), body.Column(1));
	}

	private void DeleteModel(string provider, int index)
	{
		_root = ConfigurationModels.RemoveModels(_root, provider, [index]);
		_batchSelected.Clear();
		SetDirty(true);
		BuildProviders();
	}

	private void MoveModel(string provider, int index, int delta)
	{
		Guard(() =>
		{
			_root = ConfigurationModels.MoveModel(_root, provider, index, delta);
			_batchSelected.Clear();
			SetDirty(true);
			BuildProviders();
		});
	}

	private void DuplicateModel(string provider, int index)
	{
		Guard(() =>
		{
			_root = ConfigurationModels.DuplicateModel(_root, provider, index);
			_batchSelected.Clear();
			SetDirty(true);
			BuildProviders();
		});
	}

	private async Task DeleteSelectedModelsAsync(string provider)
	{
		if (_batchSelected.Count == 0) return;
		var indexes = _batchSelected.Order().ToArray();
		if (!await MessageBox.ConfirmAsync(Strings.ConfigDeleteModels(indexes.Length))) return;
		Guard(() =>
		{
			_root = ConfigurationModels.RemoveModels(_root, provider, indexes);
			_batchProvider = null;
			_batchSelected.Clear();
			SetDirty(true);
			BuildProviders();
		});
	}

	internal void EditProvider(string? oldName)
	{
		BeginForm(oldName is null ? Strings.ConfigAddProvider : Strings.ConfigEditProvider);
		CancelProbe();
		var provider = oldName is not null ? _root["providers"]?[oldName] as JsonObject : null;
		var name = Input(oldName ?? "").IsReadOnly(oldName is not null).Width(360)
			.Placeholder(Strings.ConfigProviderNamePlaceholder);
		name.TextChanged += _ => ClearProbeResult();
		var url = Input(ConfigurationModels.Text(provider, "baseUrl")).Width(360)
			.Placeholder(Strings.ConfigBaseUrlPlaceholder);
		url.TextChanged += _ => ClearProbeResult();
		// 旧配置里的 api 可能不在当前列表（例如更早的 pi-image 条目）；把它追加进去，
		// 否则下拉会落到第一项，用户只改别的字段也会把 api 静默改掉。
		var currentApi = ConfigurationModels.Text(provider, "api");
		var apiOptions = currentApi is { Length: > 0 } && !CliEnvironment.ProviderApis.Contains(currentApi, StringComparer.Ordinal)
			? [.. CliEnvironment.ProviderApis, currentApi]
			: CliEnvironment.ProviderApis;
		var api = new ComboBox().ItemsSource(ItemsView.Create(apiOptions)).Width(360);
		var selected = Array.IndexOf(apiOptions, currentApi);
		api.SelectedIndex = Math.Max(0, selected);
		api.SelectionChanged += _ =>
		{
			SetDirty(true);
			ClearProbeResult();
		};

		var (keyField, readKey, clearKey) = SecretInput(() =>
		{
			SetDirty(true);
			ClearProbeResult();
		}, ConfigurationModels.Text(provider, "apiKey"));
		var keyHint = Strings.ConfigNewKeyHint;
		if (oldName is not null)
		{
			var storedKey = AuthStore.ReadStoredApiKey(oldName, _store.AgentDir);
			keyHint = ConfigurationModels.HasInlineKey(provider) ? Strings.ConfigKeyInlineSaved
				: ConfigurationModels.AuthKeyHint(storedKey) is { } auth ? Strings.ConfigKeyFromAuth(auth.Tail, auth.Length)
				: ConfigurationModels.HasStoredKey(storedKey) ? Strings.ConfigKeyFromAuthOpaque
				: Strings.ConfigKeyEmptyHint;
		}

		var userAgent = Input(ConfigurationModels.ProviderUserAgent(provider)).Width(360)
			.Placeholder(Strings.ConfigUserAgentPlaceholder);
		userAgent.TextChanged += _ => ClearProbeResult();
		Aprillz.MewUI.Automation.AutomationProperties.SetName(userAgent, Strings.ConfigUserAgent);

		var compat = ConfigurationModels.ReadCompat(provider);
		List<(string Key, Func<bool?> Read)> compatSelects = [with(capacity: CompatFieldDefs.Length)];
		List<UIElement> compatRows = [with(capacity: CompatFieldDefs.Length)];
		foreach (var (key, title, hint) in CompatFieldDefs)
		{
			var (combo, read) = CompatSelect(title, Strings.ConfigCompatFollow, compat[key], () =>
			{
				SetDirty(true);
				ClearProbeResult();
			});
			compatSelects.Add((key, read));
			compatRows.Add(SettingsUi.Row(title, hint, combo));
		}
		Dictionary<string, bool?> CompatValues()
		{
			Dictionary<string, bool?> values = [with(CompatFieldDefs.Length, StringComparer.Ordinal)];
			foreach (var (key, read) in compatSelects) values[key] = read();
			return values;
		}

		var models = provider?["models"] as JsonArray;
		List<string> testModelIds = [with(capacity: models?.Count ?? 0)];
		HashSet<string> testModelSet = [with(StringComparer.Ordinal)];
		if (models is not null)
		{
			foreach (var entry in models)
			{
				if (entry is not JsonObject modelEntry) continue;
				var modelId = ConfigurationModels.Text(modelEntry, "id");
				if (!string.IsNullOrWhiteSpace(modelId) && testModelSet.Add(modelId))
				{
					testModelIds.Add(modelId);
				}
			}
		}
		UIElement testModel;
		Func<string> readTestModel;
		if (testModelIds.Count > 0)
		{
			// 有已配置模型时用下拉选择，默认选第一个，免得把模型 ID 写错才发现。
			var picker = new ComboBox().ItemsSource(ItemsView.Create(testModelIds)).Width(220);
			picker.SelectedIndex = 0;
			picker.SelectionChanged += _ => ClearProbeResult();
			Aprillz.MewUI.Automation.AutomationProperties.SetName(picker, Strings.ConfigTestModel);
			testModel = picker;
			readTestModel = () =>
			{
				var index = picker.SelectedIndex;
				return index >= 0 && index < testModelIds.Count ? testModelIds[index] : string.Empty;
			};
		}
		else
		{
			// 新供应商或还没配模型时没有可选项，保留手输模型 ID 的入口。
			var input = Input("").Width(220).Placeholder(Strings.ConfigTestModelPlaceholder);
			input.TextChanged += _ => ClearProbeResult();
			Aprillz.MewUI.Automation.AutomationProperties.SetName(input, Strings.ConfigTestModel);
			testModel = input;
			readTestModel = () => input.Text.Trim();
		}
		var testLabel = new TextBlock().Text(Strings.ConfigTestButton)
			.FontSize(AppTheme.FontSizeCaption).VerticalAlignment(VerticalAlignment.Center);
		var testButton = new Button().StyleName(AppStyles.PrimaryButton)
			.Padding(new Thickness(12, 4, 12, 4)).MinHeight(AppTheme.ControlHeightSm)
			.Content(testLabel);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(testButton, Strings.ConfigTestButton);
		var testRow = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(testModel, testButton);
		_probeHost = new StackPanel().Spacing(AppTheme.Space2).IsVisible(false);
		_probeResetUi = () =>
		{
			testButton.IsEnabled(true);
			testLabel.Text(Strings.ConfigTestButton);
		};

		List<string> preserved = [];
		if (provider is not null)
		{
			foreach (var (key, _) in provider)
			{
				if (key is "baseUrl" or "api" or "apiKey" or "headers" or "models" or "compat" or
					"modelOverrides" or "imageModelOverrides" or "classifierModelOverrides") continue;
				preserved.Add(key);
			}
			if (provider["headers"] is JsonObject headers &&
				headers.Any(pair => !string.Equals(pair.Key, "User-Agent", StringComparison.OrdinalIgnoreCase))) preserved.Add("headers");
			if (provider["modelOverrides"] is JsonObject overrides && overrides.Count > 0) preserved.Add("modelOverrides");
			if (provider["imageModelOverrides"] is JsonObject imageOverrides && imageOverrides.Count > 0) preserved.Add("imageModelOverrides");
			if (provider["classifierModelOverrides"] is JsonObject classifierOverrides && classifierOverrides.Count > 0) preserved.Add("classifierModelOverrides");
		}

		Aprillz.MewUI.Automation.AutomationProperties.SetName(name, Strings.ConfigName);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(url, Strings.ConfigBaseUrl);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(api, Strings.ConfigApi);

		JsonObject BuildDraft()
		{
			var draft = provider?.DeepClone().AsObject() ?? new JsonObject();
			draft["baseUrl"] = url.Text.Trim();
			draft["api"] = apiOptions[Math.Max(0, api.SelectedIndex)];
			var typedKey = readKey();
			if (typedKey.Length > 0) draft["apiKey"] = typedKey;
			ConfigurationModels.SetHeader(draft, "User-Agent", userAgent.Text);
			ConfigurationModels.ApplyCompat(draft, CompatValues());
			return draft;
		}

		async Task RunProbeAsync()
		{
			if (_probeRunning) return;
			var modelId = readTestModel();
			if (modelId.Length == 0)
			{
				Toasts.Error(View, Strings.ConfigTestNoModel);
				return;
			}
			if (_project && !_projectTrusted)
			{
				Toasts.Error(View, Strings.ConfigTestProjectUntrusted);
				return;
			}
			var providerName = name.Text.Trim();
			if (providerName.Length == 0) providerName = oldName ?? string.Empty;
			var draft = BuildDraft();
			var generation = ++_probeGeneration;
			_probeCts?.Cancel();
			_probeCts?.Dispose();
			var cts = new CancellationTokenSource();
			_probeCts = cts;
			_probeRunning = true;
			_probeResult = null;
			_probeModel = modelId;
			testButton.IsEnabled(false);
			testLabel.Text(Strings.ConfigTesting);
			RenderProbe();
			ProviderTestResult result;
			try
			{
				result = await ProviderConnectionTester.TestAsync(draft, providerName, modelId, _store.AgentDir, cts.Token,
					globalOverrides: _root["modelOverrides"] as JsonObject).ConfigureAwait(true);
			}
			catch (Exception ex)
			{
				result = new ProviderTestResult(false, 0, null, null, ex.Message);
			}
			if (generation != _probeGeneration) return;
			_probeRunning = false;
			_probeCts?.Dispose();
			_probeCts = null;
			testButton.IsEnabled(true);
			testLabel.Text(Strings.ConfigTestButton);
			_probeResult = result;
			RenderProbe();
			RevealProbeResult();
		}

		testButton.OnClick(() => _ = RunProbeAsync());

		_body.Clear();
		var infoRows = SettingsUi.Rows([
			SettingsUi.Row(Strings.ConfigName, null, name),
			SettingsUi.Row(Strings.ConfigBaseUrl, Strings.ConfigBaseUrlHint, url),
			SettingsUi.Row(Strings.ConfigApi, null, api),
			SettingsUi.Row(Strings.ConfigKey, keyHint, keyField),
			SettingsUi.Row(Strings.ConfigUserAgent, Strings.ConfigUserAgentHint, userAgent),
			SettingsUi.Row(Strings.ConfigTestModel, null, testRow),
		]);
		List<UIElement> body =
		[
			SettingsUi.Group("package", Strings.ConfigProviderInfo,
				new StackPanel().Spacing(AppTheme.Space2).Children(infoRows, _probeHost),
				description: oldName is null ? Strings.ConfigAddProvider : Strings.ConfigEditProvider),
		];
		if (preserved.Count > 0)
		{
			body.Add(SettingsUi.Alert($"{Strings.ConfigAdvancedPreserved} {string.Join(", ", preserved)}", AppStyles.RoleInfo));
		}
		body.Add(SettingsUi.Group("sliders-horizontal", Strings.ConfigCompat, SettingsUi.Rows(compatRows),
			description: Strings.ConfigCompatHint));
		_body.Children(body.ToArray());

		_saveForm = () =>
		{
			var next = ConfigurationModels.UpsertProvider(_root, oldName, name.Text.Trim(), url.Text,
				apiOptions[Math.Max(0, api.SelectedIndex)], readKey(), userAgent.Text, CompatValues());
			Save(next);
			clearKey();
		};
	}

	/// <summary>兼容性三态开关的定义顺序，与 <see cref="ConfigurationModels.CompatKeys"/> 对齐。</summary>
	private static readonly (string Key, string Title, string Hint)[] CompatFieldDefs =
	[
		("forceAdaptiveThinking", Strings.ConfigCompatAdaptiveThinking, Strings.ConfigCompatAdaptiveThinkingHint),
		("supportsTemperature", Strings.ConfigCompatTemperature, Strings.ConfigCompatTemperatureHint),
		("supportsReasoningEffort", Strings.ConfigCompatReasoningEffort, Strings.ConfigCompatReasoningEffortHint),
		("supportsDeveloperRole", Strings.ConfigCompatDeveloperRole, Strings.ConfigCompatDeveloperRoleHint),
		("requiresReasoningContentOnAssistantMessages", Strings.ConfigCompatReasoningContent, Strings.ConfigCompatReasoningContentHint),
		("supportsStrictMode", Strings.ConfigCompatStrictMode, Strings.ConfigCompatStrictModeHint),
		("supportsStore", Strings.ConfigCompatStore, Strings.ConfigCompatStoreHint),
	];

	// 兼容性下拉：第一项「跟随」= 不写这个键，后两项显式写 true / false。
	private static (ComboBox Combo, Func<bool?> Read) CompatSelect(string title, string followLabel, bool? value, Action onChanged)
	{
		var combo = new ComboBox()
			.ItemsSource(ItemsView.Create(new[] { followLabel, Strings.ConfigCompatOn, Strings.ConfigCompatOff }))
			.Width(150)
			.SelectedIndex(value is null ? 0 : value.Value ? 1 : 2);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(combo, title);
		combo.SelectionChanged += _ => onChanged();
		bool? Read() => combo.SelectedIndex switch { 1 => true, 2 => false, _ => null };
		return (combo, Read);
	}

	/// <summary>密钥输入：掩码框与明文框叠在同一格，旁边带显隐与复制；值改动时通知调用方。</summary>
	private (UIElement Field, Func<string> Read, Action Clear) SecretInput(Action onChanged, string initialValue = "")
	{
		var syncing = false;
		var visible = false;
		var password = new PasswordBox().Width(320).Placeholder(Strings.ConfigKeyPlaceholder);
		var plain = new TextBox().Width(320).Placeholder(Strings.ConfigKeyPlaceholder).IsVisible(false);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(password, Strings.ConfigKey);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(plain, Strings.ConfigKey);

		void Assign(string value)
		{
			password.Password = value;
			plain.Text = value;
		}

		// 编辑已有供应商时带上已存的内联密钥，显隐与复制才有内容可用；留空仍沿用旧值。
		Assign(initialValue);

		void Sync()
		{
			if (syncing) return;
			syncing = true;
			try
			{
				Assign(visible ? plain.Text : password.Password);
			}
			finally
			{
				syncing = false;
			}
			onChanged();
		}

		password.PasswordChanged += Sync;
		plain.TextChanged += _ => Sync();

		Button? toggle = null;
		toggle = AppIcons.Button("eye", Strings.ConfigKeyShow, () =>
		{
			visible = !visible;
			password.IsVisible(!visible);
			plain.IsVisible(visible);
			syncing = true;
			try
			{
				Assign(visible ? password.Password : plain.Text);
			}
			finally
			{
				syncing = false;
			}
			if (toggle is not null)
			{
				AppIcons.SetIcon((Image)toggle.Content!, visible ? "eye-off" : "eye");
				toggle.HoverTip(visible ? Strings.ConfigKeyHide : Strings.ConfigKeyShow);
			}
		});

		string Read() => visible ? plain.Text : password.Password;

		var copy = CopyFeedback.Button(Strings.ConfigKeyCopy, () =>
		{
			var value = Read();
			if (value.Length == 0)
			{
				Toasts.Show(View, Strings.ConfigKeyMissing);
				return null;
			}
			return CopyFeedback.TryCopy(value);
		}, size: 12)
			.MinWidth(AppTheme.Space6).MinHeight(AppTheme.Space6).Padding(Thickness.Zero)
			.CornerRadius(AppTheme.RadiusXs);

		void Clear()
		{
			syncing = true;
			try
			{
				Assign(string.Empty);
			}
			finally
			{
				syncing = false;
			}
		}

		var field = new Grid().Columns("auto").Rows("auto")
			.Children(password.Column(0).Row(0), plain.Column(0).Row(0));
		var box = new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(field, toggle!, copy);
		return (box, Read, Clear);
	}

	/// <summary>离开或重建供应商表单时作废仍在进行的连接测试。</summary>
	private void CancelProbe()
	{
		_probeGeneration++;
		_probeCts?.Cancel();
		_probeCts?.Dispose();
		_probeCts = null;
		_probeRunning = false;
		_probeResult = null;
		_probeModel = null;
		_probeHost = null;
		_probeResetUi = null;
	}

	/// <summary>任一表单字段变动时清掉旧测试结果，避免用户对着已经改过的配置看上次的结论。</summary>
	private void ClearProbeResult()
	{
		if (_probeResult is null && !_probeRunning && _probeCts is null) return;
		_probeGeneration++;
		_probeCts?.Cancel();
		_probeCts?.Dispose();
		_probeCts = null;
		_probeRunning = false;
		_probeResult = null;
		_probeModel = null;
		_probeResetUi?.Invoke();
		RenderProbe();
	}

	/// <summary>把最近一次测试结果画进表单里的结果区。</summary>
	private void RenderProbe()
	{
		if (_probeHost is not { } host) return;
		host.Clear();
		if (_probeResult is not { } result)
		{
			host.IsVisible(false);
			return;
		}

		var ok = result.Ok;
		var header = new DockPanel().LastChildFill().Children(
			SettingsUi.IconAction("x", Strings.ConfigTestClear, () =>
			{
				_probeResult = null;
				RenderProbe();
			}).DockRight(),
			SettingsUi.Status(ok ? Strings.ConfigTestConnectionOk : Strings.ConfigTestConnectionFailed,
				ok ? AppStyles.RoleSuccess : AppStyles.RoleError));
		List<UIElement> rows = [with(capacity: 5), header];
		if (ok)
		{
			if (_probeModel is { Length: > 0 } model) rows.Add(ProbeRow(Strings.ConfigTestModelField, model, mono: true));
			if (!string.IsNullOrWhiteSpace(result.Text))
			{
				rows.Add(ProbeRow(Strings.ConfigTestResponseField, result.Text.Trim(), mono: false));
			}
			if (result.Usage is { } usage)
			{
				rows.Add(ProbeRow(Strings.ConfigTestTokensField,
					$"{Strings.ConfigTestInputTokens(usage.Input)} · {Strings.ConfigTestOutputTokens(usage.Output)}", mono: true));
			}
			rows.Add(ProbeRow(Strings.ConfigTestLatencyField, FormatElapsed(result.LatencyMs), mono: true));
		}
		else
		{
			rows.Add(ProbeRow(Strings.ConfigTestReasonField, result.Error ?? Strings.ConfigTestConnectionFailed,
				mono: false, error: true));
			if (result.LatencyMs > 0)
			{
				rows.Add(ProbeRow(Strings.ConfigTestElapsedField, FormatElapsed(result.LatencyMs), mono: true));
			}
		}

		host.Children(new Border().StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.Child(SettingsUi.Rows(rows)));
		host.IsVisible(true);
	}

	private static UIElement ProbeRow(string label, string value, bool mono, bool error = false)
	{
		var valueText = new TextBlock().Text(value).FontSize(AppTheme.FontSizeCaption)
			.TextWrapping(TextWrapping.Wrap).VerticalAlignment(VerticalAlignment.Top);
		if (mono) valueText.FontFamily(AppTheme.MonoFont);
		if (error) valueText.ErrorText();
		else valueText.PrimaryText();
		return new Grid().Columns("auto,*").Spacing(AppTheme.Space3)
			.Children(
				new TextBlock().Text(label).Width(48).FontSize(AppTheme.FontSizeMicro)
					.SubtleText().VerticalAlignment(VerticalAlignment.Top).Column(0),
				valueText.Column(1));
	}

	/// <summary>测试结果落在视口下方时，等布局完成后把结果卡滚进可见范围。</summary>
	private void RevealProbeResult()
	{
		if (!Application.IsRunning || Application.Current.Dispatcher is not { } dispatcher) return;
		dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
		{
			if (_probeHost is not { IsVisible: true } host) return;
			var viewport = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : _scroll.Bounds.Height;
			if (viewport <= 0) return;
			// Bounds 是窗口坐标：视口下缘取滚动区窗口顶 + 视口高，和宿主底边直接相减。
			var viewportBottom = _scroll.Bounds.Y + viewport;
			var overflow = host.Bounds.Y + host.Bounds.Height - viewportBottom;
			if (overflow <= 0) return;
			var target = Math.Clamp(_scroll.VerticalOffset + overflow + AppTheme.Space3, 0, VerticalMaximum());
			_scroll.SetScrollOffsets(0, target);
		});
	}

	private static string FormatElapsed(long ms) =>
		ms < 1000 ? $"{ms} ms" : string.Create(CultureInfo.InvariantCulture, $"{ms / 1000.0:F1} s");

	/// <summary>进入二级表单：顶部换成返回栏，文件条暂隐；返回/保存后由 <see cref="EndForm"/> 还原。</summary>
	private void BeginForm(string title)
	{
		_formOpen = true;
		_formTitle.Text(title);
		_fileBar.IsVisible(false);
		_formBar.IsVisible(true);
		_scroll.SetScrollOffsets(0, 0);
	}

	private void EndForm()
	{
		_formOpen = false;
		_formBar.IsVisible(false);
		_fileBar.IsVisible(true);
	}

	private async Task CancelFormAsync()
	{
		if (await CanDiscardAsync()) Load();
	}

	internal void EditModel(string providerName, int? index)
	{
		BeginForm(index is null ? Strings.ConfigAddModel : Strings.ConfigEditModel);
		CancelProbe();
		var providerEntry = _root["providers"]?[providerName] as JsonObject;
		var model = index is { } at ? _root["providers"]?[providerName]?["models"]?[at] : null;
		var previousId = ConfigurationModels.Text(model, "id");
		var id = Input(ConfigurationModels.Text(model, "id")).Width(360).Placeholder(Strings.ConfigModelIdPlaceholder);
		var name = Input(ConfigurationModels.Text(model, "name")).Width(360).Placeholder(Strings.ConfigModelNamePlaceholder);
		var currentApi = ConfigurationModels.Text(model, "api");
		string[] apiOptions = currentApi is { Length: > 0 } && !CliEnvironment.ModelApis.Contains(currentApi, StringComparer.Ordinal)
			? [Strings.ConfigModelApiInherit, .. CliEnvironment.ModelApis, currentApi]
			: [Strings.ConfigModelApiInherit, .. CliEnvironment.ModelApis];
		var api = new ComboBox().ItemsSource(ItemsView.Create(apiOptions)).Width(360);
		api.SelectedIndex = currentApi is { Length: > 0 } ? Math.Max(0, Array.IndexOf(apiOptions, currentApi)) : 0;
		api.SelectionChanged += _ => SetDirty(true);
		var context = Input(ConfigurationModels.Number(model, "contextWindow", 128000).ToString(CultureInfo.InvariantCulture)).Width(180);
		var max = Input(ConfigurationModels.Number(model, "maxTokens", 8192).ToString(CultureInfo.InvariantCulture)).Width(180);
		var userAgent = Input(ConfigurationModels.ModelUserAgent(providerEntry, previousId)).Width(360)
			.Placeholder(Strings.ConfigModelUserAgentPlaceholder);
		var compat = ConfigurationModels.ReadCompat(model);
		List<(string Key, Func<bool?> Read)> compatSelects = [with(capacity: CompatFieldDefs.Length)];
		List<UIElement> compatRows = [with(capacity: CompatFieldDefs.Length)];
		foreach (var (key, title, hint) in CompatFieldDefs)
		{
			var (combo, read) = CompatSelect(title, Strings.ConfigModelCompatFollow, compat[key], () => SetDirty(true));
			compatSelects.Add((key, read));
			compatRows.Add(SettingsUi.Row(title, hint, combo));
		}
		Dictionary<string, bool?> CompatValues()
		{
			Dictionary<string, bool?> values = [with(CompatFieldDefs.Length, StringComparer.Ordinal)];
			foreach (var (key, read) in compatSelects) values[key] = read();
			return values;
		}
		List<string> preservedModel = [];
		if (model is JsonObject modelObject)
		{
			foreach (var (key, _) in modelObject)
			{
				if (key is "id" or "name" or "api" or "reasoning" or "input" or "contextWindow" or "maxTokens" or "thinkingLevelMap" or "cost" or "compat") continue;
				preservedModel.Add(key);
			}
		}
		// 开关组要能整组跟着「推理」开关层叠启用/复原，程序化改动不能反过来改写映射。
		var syncing = false;
		var reasoningOn = ConfigurationModels.Flag(model, "reasoning");
		var thinking = ConfigurationModels.ThinkingLevelMap(model);
		var supported = ThinkingLevelResolver.GetSupported(reasoningOn, thinking);
		var thinkingToggles = new List<(string Level, ToggleSwitch Toggle)>(ThinkingLevels.Model.Length);
		var thinkingRows = new List<UIElement>(ThinkingLevels.Model.Length);
		foreach (var level in ThinkingLevels.Model)
		{
			var restoreWire = thinking is not null && thinking.TryGetValue(level, out var mapped) ? mapped : null;
			var description = restoreWire is { Length: > 0 } && !string.Equals(restoreWire, level, StringComparison.Ordinal)
				? Strings.ConfigThinkingSend(restoreWire)
				: null;
			thinkingRows.Add(SettingsUi.SwitchRow(
				$"{Strings.ThinkingLevelName(level)} · {level}",
				description,
				supported.Contains(level, StringComparer.Ordinal),
				enabled =>
				{
					if (syncing) return;
					thinking = ThinkingLevelResolver.WithLevel(thinking, level, enabled, restoreWire);
					SetDirty(true);
				},
				out var toggle,
				// 未勾选的档位也要能点开（xhigh / max 靠勾选才存在），所以可点性只看「推理」。
				enabled: reasoningOn));
			thinkingToggles.Add((level, toggle));
		}

		void SyncThinking(bool on)
		{
			// 推理关掉时档位只剩 off；映射本身保留，重新打开时按已存的映射复原。
			syncing = true;
			try
			{
				var levels = ThinkingLevelResolver.GetSupported(on, thinking);
				foreach (var (level, toggle) in thinkingToggles)
				{
					toggle.IsEnabled(on);
					toggle.IsChecked = levels.Contains(level, StringComparer.Ordinal);
				}
			}
			finally
			{
				syncing = false;
			}
		}

		var reasoning = SettingsUi.SwitchRow(Strings.ConfigReasoning, Strings.ConfigReasoningHint,
			reasoningOn,
			on =>
			{
				SyncThinking(on);
				SetDirty(true);
			}, out var reasoningToggle);
		var vision = SettingsUi.SwitchRow(Strings.ConfigVision, Strings.ConfigVisionHint,
			ConfigurationModels.HasImageInput(model?["input"]),
			_ => SetDirty(true), out var visionToggle);
		var cost = model?["cost"] as JsonObject;
		var costInput = Input(ConfigurationModels.Decimal(cost, "input").ToString(CultureInfo.InvariantCulture)).Width(180);
		var costOutput = Input(ConfigurationModels.Decimal(cost, "output").ToString(CultureInfo.InvariantCulture)).Width(180);
		var costRead = Input(ConfigurationModels.Decimal(cost, "cacheRead").ToString(CultureInfo.InvariantCulture)).Width(180);
		var costWrite = Input(ConfigurationModels.Decimal(cost, "cacheWrite").ToString(CultureInfo.InvariantCulture)).Width(180);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(id, Strings.ConfigModelId);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(name, Strings.ConfigName);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(api, Strings.ConfigModelApi);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(context, Strings.ConfigContext);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(max, Strings.ConfigMaxTokens);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(userAgent, Strings.ConfigUserAgent);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(costInput, Strings.ConfigCostInput);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(costOutput, Strings.ConfigCostOutput);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(costRead, Strings.ConfigCostCacheRead);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(costWrite, Strings.ConfigCostCacheWrite);
		_body.Clear();
		List<UIElement> groups =
		[
			SettingsUi.Group("wrench", Strings.ConfigModelInfo, SettingsUi.Rows([
				SettingsUi.Row(Strings.ConfigModelId, Strings.ConfigModelInfoHint, id),
				SettingsUi.Row(Strings.ConfigName, Strings.ConfigModelNameHint, name),
				SettingsUi.Row(Strings.ConfigModelApi, Strings.ConfigModelApiHint, api),
				SettingsUi.Row(Strings.ConfigContext, Strings.ConfigContextHint, context),
				SettingsUi.Row(Strings.ConfigMaxTokens, Strings.ConfigMaxTokensHint, max),
				SettingsUi.Row(Strings.ConfigUserAgent, Strings.ConfigModelUserAgentHint, userAgent),
				reasoning,
				vision,
			]), description: $"{providerName} · {(index is null ? Strings.ConfigAddModel : Strings.ConfigEditModel)}"),
			SettingsUi.Group("sparkles", Strings.ConfigThinkingLevels, SettingsUi.Rows(thinkingRows),
				description: Strings.ConfigThinkingLevelsHint),
			SettingsUi.Group("sliders-horizontal", Strings.ConfigCompat, SettingsUi.Rows(compatRows),
				description: Strings.ConfigModelCompatHint),
			SettingsUi.Group("chart-column", Strings.ConfigPricing, SettingsUi.Rows([
				SettingsUi.Row(Strings.ConfigCostInput, null, costInput),
				SettingsUi.Row(Strings.ConfigCostOutput, null, costOutput),
				SettingsUi.Row(Strings.ConfigCostCacheRead, null, costRead),
				SettingsUi.Row(Strings.ConfigCostCacheWrite, null, costWrite),
			]), description: Strings.ConfigPricingHint),
		];
		if (preservedModel.Count > 0)
		{
			groups.Insert(1, SettingsUi.Alert($"{Strings.ConfigAdvancedPreserved} {string.Join(", ", preservedModel)}", AppStyles.RoleInfo));
		}
		_body.Children(groups.ToArray());
		_saveForm = () =>
		{
			if (!int.TryParse(context.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var contextNumber) ||
				!int.TryParse(max.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var maxNumber)) throw new ArgumentException(Strings.ConfigPositiveNumber);
			if (!TryCost(costInput.Text, out var costIn) || !TryCost(costOutput.Text, out var costOut) ||
				!TryCost(costRead.Text, out var costCacheRead) || !TryCost(costWrite.Text, out var costCacheWrite)) throw new ArgumentException(Strings.ConfigCostInvalid);
			var next = ConfigurationModels.UpsertModel(_root, providerName, index, id.Text, name.Text, contextNumber, maxNumber,
				reasoningToggle.IsChecked == true, visionToggle.IsChecked == true,
				new ModelCostValues(costIn, costOut, costCacheRead, costCacheWrite),
				api.SelectedIndex <= 0 ? null : apiOptions[api.SelectedIndex],
				thinkingLevelMap: thinking,
				userAgent: userAgent.Text,
				compat: CompatValues());
			Save(next);
		};
	}

	private static bool TryCost(string? text, out double value)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			value = 0;
			return true;
		}

		return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value >= 0 && double.IsFinite(value);
	}

	private async Task FetchRemoteModelsAsync(string provider)
	{
		if (_root["providers"]?[provider] is not JsonObject entry)
		{
			return;
		}

		// 项目配置里的凭据命令与请求头不能因为点一次「拉取」就执行。
		if (_project && !_projectTrusted)
		{
			Toasts.Error(View, Strings.ConfigFetchProjectUntrusted);
			return;
		}

		var api = ProviderApi(provider);
		if (!RemoteModelCatalog.Supports(api))
		{
			Toasts.Error(View, Strings.ConfigFetchUnsupported(api));
			return;
		}

		var baseUrl = ProviderBaseUrl(provider);
		var projectAtStart = _project;
		var resolved = ResolvedModel(provider);
		var knownAuthHeader = resolved?.AuthHeader == true || ConfigurationModels.Flag(entry, "authHeader");
		Toasts.Show(View, Strings.ConfigFetchingModels);
		try
		{
			// 命令型凭据最长 10 秒：解析与请求都放到线程池，不卡设置页。
			var result = await Task.Run(async () =>
			{
				var requestUrl = ProviderEnvironment.ExpandBaseUrl(provider, baseUrl, _store.AgentDir);
				var apiKey = await ConfigurationModels.ProviderApiKeyAsync(entry, provider, _store.AgentDir).ConfigureAwait(false);
				// 会话加载后的模型头已是生效结果（供应商 → 模型 → 覆盖）；没有已加载模型时才退回供应商级头。
				var headers = resolved?.Headers ?? ConfigurationModels.ProviderHeaders(entry);

				return await RemoteModelCatalog.FetchAsync(
					api, requestUrl, apiKey, headers: headers, authHeader: knownAuthHeader).ConfigureAwait(false);
			}).ConfigureAwait(true);

			if (!result.Ok)
			{
				Toasts.Error(View, Strings.ConfigFetchFailed(result.Error ?? string.Empty));
				return;
			}

			// 请求在路上时用户可能切页、改端点/协议或打开表单；结果只回填到仍属于同一配置的供应商。
			if (_file != ConfigFile.Models ||
				_project != projectAtStart ||
				_root["providers"]?[provider] is not JsonObject ||
				!string.Equals(ProviderBaseUrl(provider), baseUrl, StringComparison.Ordinal) ||
				!string.Equals(ProviderApi(provider), api, StringComparison.Ordinal))
			{
				return;
			}

			// 端点没声明的能力用内置目录补；只填空字段，实报值优先。
			var fetchedModels = ConfigurationModels.EnrichRemoteModels(KnownCatalog(), provider, result.Models);
			_remoteModelFetches[provider] = new RemoteModelFetch(
				fetchedModels, baseUrl, api, projectAtStart, result.SuggestedBaseUrl?.TrimEnd('/'));
			// 旧版本把输出图像模型写成了聊天模型；端点现在有 architecture 声明，顺手补回 type。
			var (repairedRoot, repaired) = ConfigurationModels.RepairFetchedImageModels(_root, provider, fetchedModels);
			if (repaired > 0)
			{
				_root = repairedRoot;
				SetDirty(true);
			}
			// 表单打开时不要顶掉用户正在编辑的内容；结果先存着，回到列表再显示。
			if (!_source && !_formOpen) BuildProviders();
			Toasts.Show(View, Strings.ConfigFetchFetched(fetchedModels.Count));
			if (repaired > 0) Toasts.Show(View, Strings.ConfigFetchRepaired(repaired));
		}
		catch (Exception ex)
		{
			Toasts.Error(View, Strings.ConfigFetchFailed(ex.Message));
		}
	}

	/// 拉取结果的选择面板：搜索、全选、逐条勾选与「保存所选模型」，对应 PiDeck 的模型列表。
	private UIElement RemoteModelPicker(string provider, RemoteModelFetch fetch)
	{
		// 端点的模型列表可以到几百条：首屏先挂一页 chip，免得一次把设置页卡住。
		const int PageSize = 80;
		var chips = new WrapPanel().Spacing(6);
		var summary = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText();
		var limit = PageSize;
		var configured = ConfiguredModelIds(provider);
		// 端点报的模态和实际能力对不上时，把差异摆出来让用户逐条确认，不自动改配置。
		var suggestions = ConfigurationModels.InputSuggestions(_root, provider, KnownCatalog(), fetch.Models);
		var suggested = suggestions.ToDictionary(static item => item.Id, StringComparer.Ordinal);
		var matching = new List<RemoteModelInfo>();
		// 每个已挂到界面上的 chip 都能原地换选中态：点一下不必重建整页 chip。
		var rendered = new Dictionary<string, Action<bool>>(StringComparer.Ordinal);
		var save = AppIcons.PrimaryButton("check", Strings.ConfigFetchSaveSelected, () => Guard(SaveSelection));
		Aprillz.MewUI.Automation.AutomationProperties.SetName(save, Strings.ConfigFetchSaveSelected);
		var selectAllLabel = new TextBlock().FontSize(AppTheme.FontSizeControl).PrimaryText()
			.VerticalAlignment(VerticalAlignment.Center);
		var selectAll = new Button().Ghost()
			.Content(new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(AppIcons.Icon("list-checks", AppStyles.RoleSubtle, 14), selectAllLabel))
			.OnClick(ToggleVisibleSelection);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(selectAll, Strings.ConfigFetchSelectAll);
		var search = new TextBox().StyleName(AppStyles.TextInputLine)
			.Height(AppTheme.ControlHeightSm).FontSize(AppTheme.FontSizeCaption)
			.Placeholder(Strings.ConfigFetchSearch).MinWidth(220).Text(fetch.Filter);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(search, Strings.ConfigFetchSearch);
		var chipHost = new ScrollViewer().SmoothScrolling().AutoVerticalScroll().NoHorizontalScroll().MaxHeight(190).Content(chips);
		search.OnTextChanged(_ =>
		{
			fetch.Filter = search.Text;
			limit = PageSize;
			RecomputeMatching();
			RenderChips();
			RefreshChrome();
		});

		void SaveSelection()
		{
			var approved = fetch.Approved;
			var selected = fetch.Models.Where(model => fetch.Selected.Contains(model.Id)).ToList();
			if (selected.Count == 0 && approved.Count == 0)
			{
				return;
			}

			// 探测补出来的版本段是会话不会自己补的：写回配置，交互请求才走同一个路径。
			var source = _root;
			var normalized = false;
			var currentUrl = ConfigurationModels.Text(_root["providers"]?[provider], "baseUrl").TrimEnd('/');
			if (fetch.SuggestedBaseUrl is { Length: > 0 } suggestedUrl &&
				!string.Equals(suggestedUrl, currentUrl, StringComparison.Ordinal) &&
				_root["providers"]?[provider] is JsonObject)
			{
				source = _root.DeepClone().AsObject();
				source["providers"]![provider]!["baseUrl"] = suggestedUrl;
				normalized = true;
			}

			// 勾了能力建议但没勾 chip 的条目也入库：勾建议就表示要这条能读图。
			var adding = fetch.Models
				.Where(model => fetch.Selected.Contains(model.Id) || approved.Contains(model.Id))
				.ToList();
			var (withModels, added) = ConfigurationModels.AddMissingModels(source, provider, adding, imageInput: approved);
			// 已配置的条目不能被重新新增，只补 input；只增不减，手开的图片开关不会被顶回文本。
			var (next, patched) = ConfigurationModels.AddImageInput(withModels, provider, approved);
			if (added == 0 && patched == 0 && !normalized)
			{
				Toasts.Show(View, Strings.ConfigFetchNoNew);
				return;
			}

			fetch.Approved.Clear();
			Save(next, notify: false);
			if (added > 0)
			{
				Toasts.Success(View, Strings.ConfigFetchDone(added, adding.Count));
			}

			if (patched > 0)
			{
				Toasts.Success(View, Strings.ConfigFetchSuggestionApplied(patched));
			}
			else if (added == 0)
			{
				Toasts.Show(View, Strings.ConfigFetchNoNew);
			}

			if (normalized)
			{
				Toasts.Show(View, Strings.ConfigFetchBaseUrlUpdated(fetch.SuggestedBaseUrl!));
			}
		}

		void ToggleVisibleSelection()
		{
			var selectable = new List<string>();
			foreach (var model in matching)
			{
				if (!configured.Contains(model.Id)) selectable.Add(model.Id);
			}

			var allSelected = selectable.Count > 0 && selectable.TrueForAll(fetch.Selected.Contains);
			if (allSelected)
			{
				fetch.Selected.RemoveWhere(selectable.Contains);
			}
			else
			{
				fetch.Selected.UnionWith(selectable);
			}

			ApplyRendered();
			RefreshChrome();
		}

		void RecomputeMatching()
		{
			matching.Clear();
			var filter = fetch.Filter.Trim();
			foreach (var model in fetch.Models)
			{
				if (filter.Length == 0 ||
					model.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
					(model.Name?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false))
				{
					matching.Add(model);
				}
			}
		}

		void RenderChips()
		{
			chips.Clear();
			rendered.Clear();
			var shown = Math.Min(limit, matching.Count);
			for (var i = 0; i < shown; i++)
			{
				var model = matching[i];
				var (chip, apply) = RemoteModelChip(
					model, fetch.Selected.Contains(model.Id), configured.Contains(model.Id),
					suggested.GetValueOrDefault(model.Id),
					() => Toggle(model.Id));
				rendered[model.Id] = apply;
				chips.Children(chip);
			}

			if (matching.Count > shown)
			{
				chips.Children(AppIcons.TextButton("arrow-down", Strings.ConfigFetchShowAll(matching.Count),
					() =>
					{
						limit = matching.Count;
						RenderChips();
						RefreshChrome();
					}));
			}
			else if (matching.Count == 0)
			{
				chips.Children(Hint(Strings.ConfigFetchNoMatch));
			}
		}

		void Toggle(string id)
		{
			var selected = !fetch.Selected.Contains(id);
			if (selected)
			{
				fetch.Selected.Add(id);
			}
			else
			{
				fetch.Selected.Remove(id);
			}

			if (rendered.TryGetValue(id, out var apply)) apply(selected);
			RefreshChrome();
		}

		void ApplyRendered()
		{
			foreach (var (id, apply) in rendered)
			{
				apply(fetch.Selected.Contains(id));
			}
		}

		void RefreshChrome()
		{
			var selectable = 0;
			var selected = 0;
			foreach (var model in matching)
			{
				if (configured.Contains(model.Id)) continue;
				selectable++;
				if (fetch.Selected.Contains(model.Id)) selected++;
			}

			selectAllLabel.Text(selectable > 0 && selected == selectable
				? Strings.ConfigFetchSelectNone
				: Strings.ConfigFetchSelectAll);
			summary.Text(fetch.Approved.Count > 0
				? $"{Strings.ConfigFetchSelectionSummary(fetch.Selected.Count, fetch.Models.Count)} · {Strings.ConfigFetchSuggestionPending(fetch.Approved.Count)}"
				: Strings.ConfigFetchSelectionSummary(fetch.Selected.Count, fetch.Models.Count));
			save.IsEnabled(fetch.Selected.Count > 0 || fetch.Approved.Count > 0);
		}

		foreach (var id in configured) fetch.Selected.Remove(id);
		RecomputeMatching();
		RenderChips();
		RefreshChrome();
		var body = new StackPanel().Spacing(AppTheme.Space2).Children(
			new Grid().Columns("*,Auto").Spacing(AppTheme.Space2).Children(search.Column(0), selectAll.Column(1)),
			summary,
			chipHost);
		if (suggestions.Count > 0)
		{
			body.Children(CapabilitySuggestions(fetch, suggestions, RefreshChrome), new Grid().Columns("*,Auto").Children(save.Column(1)));
		}
		else
		{
			body.Children(new Grid().Columns("*,Auto").Children(save.Column(1)));
		}

		return new Border().StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space3))
			.Child(body);
	}

	/// 拉取结果里「端点声明与内置目录对不上」的条目：一条一行开关，勾选后随保存写回配置。
	private UIElement CapabilitySuggestions(
		RemoteModelFetch fetch, IReadOnlyList<RemoteInputSuggestion> suggestions, Action refresh)
	{
		var rows = new List<UIElement>();
		foreach (var suggestion in suggestions)
		{
			// 行内只留一句短理由，完整解释放 hover：几十条建议时限高滚动已经不够看。
			var row = new Grid().Columns("*,Auto").Spacing(AppTheme.Space2)
				.HoverTip(InputSuggestionReason(suggestion.Source));
			var label = new TextBlock().Text(suggestion.Name)
				.FontSize(AppTheme.FontSizeControl).PrimaryText()
				.MaxWidth(220).TextTrimming(TextTrimming.CharacterEllipsis)
				.VerticalAlignment(VerticalAlignment.Center);
			var reason = new TextBlock().Text(InputSuggestionShortReason(suggestion.Source))
				.FontSize(AppTheme.FontSizeMicro).SubtleText()
				.VerticalAlignment(VerticalAlignment.Center);
			var toggle = new ToggleSwitch()
				.IsChecked(fetch.Approved.Contains(suggestion.Id))
				.VerticalAlignment(VerticalAlignment.Center);
			Aprillz.MewUI.Automation.AutomationProperties.SetName(toggle, suggestion.Id);
			toggle.OnCheckedChanged(on =>
			{
				if (on) fetch.Approved.Add(suggestion.Id);
				else fetch.Approved.Remove(suggestion.Id);
				refresh();
			});
			row.Children(
				new StackPanel().Orientation(Orientation.Horizontal).Spacing(6)
					.VerticalAlignment(VerticalAlignment.Center).Children(label, reason).Column(0),
				toggle.Column(1));
			rows.Add(row);
		}

		return new Border().StyleName(AppStyles.Card).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space2))
			.Child(new StackPanel().Spacing(AppTheme.Space2).Children(
				[
					new TextBlock().Text(Strings.ConfigFetchSuggestionTitle(suggestions.Count))
						.FontSize(AppTheme.FontSizeMicro).AccentText(),
					// 建议条数可能跟模型数一个量级，限高滚动，别把保存按钮挤出可视区。
					new ScrollViewer().SmoothScrolling().AutoVerticalScroll().NoHorizontalScroll()
						.MaxHeight(150)
						.Content(new StackPanel().Spacing(AppTheme.Space2).Children([.. rows])),
				]));
	}

	private static string InputSuggestionShortReason(RemoteInputSuggestionSource source) =>
		source == RemoteInputSuggestionSource.Endpoint
			? Strings.ConfigFetchSuggestionEndpointShort
			: Strings.ConfigFetchSuggestionCatalogShort;

	private static string InputSuggestionBadge(RemoteInputSuggestionSource source) =>
		source == RemoteInputSuggestionSource.Endpoint
			? Strings.ConfigFetchChipEndpointImage
			: Strings.ConfigFetchChipCatalogImage;

	private static string InputSuggestionReason(RemoteInputSuggestionSource source) =>
		source == RemoteInputSuggestionSource.Endpoint
			? Strings.ConfigFetchSuggestionEndpoint
			: Strings.ConfigFetchSuggestionCatalog;

	private static (Button Chip, Action<bool> Apply) RemoteModelChip(
		RemoteModelInfo model, bool selected, bool configured, RemoteInputSuggestion? suggestion, Action onClick)
	{
		var name = new TextBlock().Text(model.Name ?? model.Id)
			.FontSize(AppTheme.FontSizeMicro).FontWeight(FontWeight.Medium)
			.MaxWidth(220).TextTrimming(TextTrimming.CharacterEllipsis)
			.Role(selected ? AppStyles.RoleAccent : AppStyles.RolePrimary);
		var label = new StackPanel().Orientation(Orientation.Horizontal).Spacing(4)
			.VerticalAlignment(VerticalAlignment.Center);
		label.Children(name);
		if (model.Name is { Length: > 0 } display && !string.Equals(display, model.Id, StringComparison.Ordinal))
		{
			label.Children(new TextBlock().Text(model.Id).FontSize(AppTheme.FontSizeMicro)
				.MaxWidth(180).TextTrimming(TextTrimming.CharacterEllipsis).SubtleText());
		}
		if (model.Type == ModelType.Image)
		{
			label.Children(SettingsUi.Badge(Strings.ConfigImageModel));
		}

		// 端点没报图片但目录说这条能读图（或反之）：角标只提示，真正写入要看建议区的开关。
		if (suggestion is { } hint)
		{
			label.Children(SettingsUi.Badge(InputSuggestionBadge(hint.Source)).HoverTip(InputSuggestionReason(hint.Source)));
		}

		var check = AppIcons.Icon("check", AppStyles.RoleAccent, 12);
		check.IsVisible = selected;
		label.Children(check);
		if (configured)
		{
			label.Children(SettingsUi.Badge(Strings.ConfigFetchedConfigured));
		}

		var chip = new Button()
			.StyleName(selected ? AppStyles.SelectedButton : AppStyles.ChangedFileChip)
			.Padding(new Thickness(8, 3, 8, 3))
			.MinHeight(28)
			.HoverTip(model.Id)
			.Content(label)
			.OnClick(onClick);
		Aprillz.MewUI.Automation.AutomationProperties.SetName(chip, model.Id);
		chip.IsEnabled(!configured);

		void Apply(bool nowSelected)
		{
			chip.StyleName(nowSelected ? AppStyles.SelectedButton : AppStyles.ChangedFileChip);
			name.Role(nowSelected ? AppStyles.RoleAccent : AppStyles.RolePrimary);
			check.IsVisible = nowSelected;
		}

		return (chip, Apply);
	}

	private HashSet<string> ConfiguredModelIds(string provider)
	{
		var ids = new HashSet<string>(StringComparer.Ordinal);
		if (_models?.Invoke() is { } known)
		{
			foreach (var model in known)
			{
				if (string.Equals(model.Provider, provider, StringComparison.Ordinal) && model.Id.Length > 0)
				{
					ids.Add(model.Id);
				}
			}
		}

		if (_root["providers"]?[provider]?["models"] is JsonArray models)
		{
			foreach (var model in models)
			{
				if (ConfigurationModels.Text(model, "id") is { Length: > 0 } id)
				{
					ids.Add(id);
				}
			}
		}

		return ids;
	}

	private void DuplicateProvider(string name)
	{
		var providers = _root["providers"]!.AsObject();
		var next = name + "-copy";
		for (var suffix = 2; providers.ContainsKey(next); suffix++) next = name + "-copy-" + suffix;
		providers[next] = providers[name]!.DeepClone();
		SetDirty(true);
		BuildProviders();
	}

	private string _authQuery = string.Empty;
	private IReadOnlyList<ProviderAuthStatus> _authStatuses = [];
	private StackPanel? _authList;
	private TextBlock? _authCount;
	private UIElement? _authHeader;
	private TextBlock? _authEmpty;
	private readonly List<AuthRowEntry> _authRows = [];

	private sealed record AuthRowEntry(UIElement Row, UIElement Separator, string SearchText);

	private void BuildAuth()
	{
		// 认证页直接写 auth.json，不走「草稿 + 顶部保存」；顶部的保存仍留给源文件编辑。
		// RefreshAuthAsync 会直接调用本方法，必须自己清空，不能在旧列表下面再叠一份。
		_body.Clear();
		_saveForm = null;
		_authStatuses = ProviderAuthService.Statuses(_store.AgentDir, _store.Cwd);
		_authList = new StackPanel().Spacing(0);
		_authCount = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText();

		var search = new TextBox().StyleName(AppStyles.TextInputLine)
			.Height(AppTheme.ControlHeightSm).FontSize(AppTheme.FontSizeCaption)
			.Placeholder(Strings.AuthKeySearch).MinWidth(220).Text(_authQuery);
		search.OnTextChanged(_ =>
		{
			_authQuery = search.Text;
			FillAuthList();
		});
		var content = new StackPanel().Spacing(AppTheme.Space2).Children(
			search,
			_authCount,
			_authList);
		_body.Children(SettingsUi.Group("key-round", Strings.AuthSubscriptionTitle, content,
			description: Strings.AuthSubscriptionHint,
			action: AppIcons.Button("refresh-cw", Strings.ConfigReload, () => Load())));

		// 行只建一次；搜索只切换可见性。42 行 × 每键重建整棵树是认证页最明显的性能雷点。
		_authRows.Clear();
		_authHeader = AuthHeader();
		_authList.Children(_authHeader);
		foreach (var status in _authStatuses)
		{
			var row = AuthRow(status);
			var separator = new Border().Height(1).WithTheme((theme, border) => border.Background = AppTheme.For(theme).Border);
			_authList.Children(row, separator);
			_authRows.Add(new AuthRowEntry(row, separator, AuthSearchText(status)));
		}

		_authEmpty = Hint(string.Empty);
		_authEmpty.IsVisible(false);
		_authList.Children(_authEmpty);
		FillAuthList();
	}

	private void FillAuthList()
	{
		if (_authList is null || _authCount is null) return;
		var query = _authQuery.Trim();
		var visible = 0;
		foreach (var entry in _authRows)
		{
			var match = query.Length == 0 || entry.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);
			if (entry.Row.IsVisible != match) entry.Row.IsVisible(match);
			if (entry.Separator.IsVisible != match) entry.Separator.IsVisible(match);
			if (match) visible++;
		}

		var countText = Strings.AuthKeyCount(visible);
		if (_authCount.Text != countText) _authCount.Text(countText);
		if (_authHeader is { } header && header.IsVisible != (visible > 0)) header.IsVisible(visible > 0);
		if (_authEmpty is not null)
		{
			var emptyText = query.Length == 0 ? Strings.AuthKeyCountNone : Strings.AuthKeyNoMatch;
			if (_authEmpty.Text != emptyText) _authEmpty.Text(emptyText);
			if (_authEmpty.IsVisible != (visible == 0)) _authEmpty.IsVisible(visible == 0);
		}
	}

	private static string AuthSearchText(ProviderAuthStatus status) => string.Join(' ',
		new[]
		{
			status.Id,
			status.Name,
			status.OAuth?.Description,
			status.OAuth is null ? null : "OAuth",
			status.Key?.Label,
			status.Key is null ? null : Strings.AuthKeyMethod,
			status.OAuthStateText,
			status.KeyStateText,
		}.Concat(status.Key?.EnvironmentNames ?? [])
		 .Concat(status.Key?.Options.SelectMany(static option =>
			new[] { option.Label, option.Description }.Concat(option.Fields.SelectMany(static field => new[] { field.Label, field.Name }))) ?? []));

	private static UIElement AuthHeader() => new Border().Padding(new Thickness(0, 0, 0, 4)).Child(
		new Grid().Columns("240,*,Auto").Children(
			Micro(Strings.ConfigProvider).Column(0),
			Micro(Strings.AuthColumnMethod).Column(1),
			Micro(Strings.AuthColumnActions).Column(2).HorizontalAlignment(HorizontalAlignment.Right)));

	private UIElement AuthRow(ProviderAuthStatus status)
	{
		var identity = new StackPanel().Spacing(2).Children(
			Label(status.Name).FontWeight(FontWeight.Bold),
			new TextBlock().Text(status.BuiltIn ? status.Id : status.Id + " · " + Strings.AuthKeyCustomProvider)
				.FontFamily(AppTheme.MonoFont).FontSize(AppTheme.FontSizeMicro).SubtleText()
				.TextWrapping(TextWrapping.Wrap));

		var methods = new StackPanel().Spacing(3);
		if (status.OAuth is not null || status.OAuthConfigured)
		{
			methods.Children(MethodState(Strings.AuthOAuthMethod, status.OAuthStateText, status.OAuthConfigured, status.OAuthExpired));
		}
		if (status.Key is not null || status.KeyConfigured)
		{
			methods.Children(MethodState(Strings.AuthKeyMethod, status.KeyStateText, status.KeyConfigured, error: status.KeyError));
		}
		if (status.AccountId is { Length: > 0 } account) methods.Children(Micro(Strings.AuthAccount(account)));
		if (status.EnterpriseUrl is { Length: > 0 } enterprise) methods.Children(Micro(Strings.AuthEnterprise(enterprise)));
		if (status.BaseUrl is { Length: > 0 } baseUrl) methods.Children(Micro(Strings.AuthBaseUrl(baseUrl)));

		var actions = new WrapPanel().Spacing(2).VerticalAlignment(VerticalAlignment.Center);
		if (status.CanLoginOAuth)
		{
			var login = AppIcons.TextButton("key-round",
				status.OAuthConfigured ? Strings.AuthRelogin : Strings.AuthLogin,
				() => StartAuthLogin(status.OAuth!));
			login.IsEnabled = !_authBusy;
			actions.Children(login);
		}
		if (status.CanSetKey)
		{
			var hasMainKey = status.StoredKey is { HasKey: true } && status.Key?.DefaultOption.HasMainKey == true;
			var key = AppIcons.TextButton("key-round",
				hasMainKey ? Strings.AuthKeyChange
					: status.KeyStored ? Strings.AuthKeyEdit
					: Strings.AuthKeySet,
				() => OpenKeyPanel(status));
			key.IsEnabled = !_authBusy;
			actions.Children(key);
		}
		if (status.CanRefresh)
		{
			var refresh = AppIcons.Button("refresh-cw", Strings.AuthRefresh, () => _ = RefreshAuthAsync(status.OAuth!));
			refresh.IsEnabled = !_authBusy;
			actions.Children(refresh);
		}
		if (status.CanForget)
		{
			var forget = AppIcons.Button("trash",
				status.OAuthConfigured ? Strings.AuthLogout : Strings.AuthKeyClear,
				() => _ = ForgetAsync(status));
			forget.IsEnabled = !_authBusy;
			actions.Children(forget);
		}
		if (status.DocsUrl.Length > 0)
		{
			actions.Children(AppIcons.Button("external-link", Strings.AuthDocs, () => Shell.OpenUrl(status.DocsUrl)));
		}

		return new Border().Padding(new Thickness(0, AppTheme.Space2)).Child(
			new Grid().Columns("240,*,Auto").Children(
				identity.Column(0).VerticalAlignment(VerticalAlignment.Top),
				methods.Column(1).VerticalAlignment(VerticalAlignment.Top),
				actions.Column(2).HorizontalAlignment(HorizontalAlignment.Right)));
	}

	private static TextBlock MethodState(string label, string state, bool configured, bool error)
	{
		var block = new TextBlock().Text(label + " · " + state).FontSize(AppTheme.FontSizeMicro)
			.TextWrapping(TextWrapping.Wrap);
		return block.Role(error
			? AppStyles.RoleError
			: configured ? AppStyles.RoleSuccess : AppStyles.RoleSubtle);
	}

	private static TextBlock Micro(string text) => new TextBlock().Text(text)
		.FontSize(AppTheme.FontSizeMicro).SubtleText().TextWrapping(TextWrapping.Wrap);

	private void OpenKeyPanel(ProviderAuthStatus status)
	{
		if (!EnsureAuthEditable() || status.Key is null) return;
		var panel = new ProviderKeyPanel(status, _store.AgentDir, (_, forgotten) =>
		{
			Load();
			AuthChanged?.Invoke();
			Toasts.Success(View, forgotten ? Strings.AuthKeyCleared(status.Name) : Strings.AuthKeySaved(status.Name));
		});
		panel.Show(View);
	}

	private bool EnsureAuthEditable()
	{
		if (!_dirty) return true;
		Toasts.Error(View, Strings.AuthSaveFirst);
		return false;
	}

	internal void StartAuthLoginForSmoke(string providerId)
	{
		if (ProviderAuth.Find(providerId) is { } provider) StartAuthLogin(provider);
	}

	private void StartAuthLogin(AuthProvider provider) => _ = StartAuthLoginAsync(provider);

	private async Task StartAuthLoginAsync(AuthProvider provider)
	{
		if (!EnsureAuthEditable()) return;
		if (ProviderAuthService.HasStoredKey(provider.Id, _store.AgentDir) &&
			!await MessageBox.ConfirmAsync(Strings.AuthLoginOverwriteKey(provider.Name))) return;
		var panel = new ProviderLoginPanel(provider, _store.AgentDir);
		var completedLogin = false;
		panel.Completed += completed =>
		{
			if (_dirty) return;
			completedLogin = true;
			Load();
			AuthChanged?.Invoke();
			Toasts.Success(View, Strings.AuthLoginDone(completed.Name));
		};
		// 失败/取消也可能已经写了半个凭据：关闭面板时重读 auth.json，让后续保存不会撞 revision。
		// 成功时 Completed 已经重读过，这里不再重复构建整页。
		panel.Closed += () =>
		{
			if (!completedLogin && !_dirty) Load();
		};
		panel.Show(View);
	}

	private async Task ForgetAsync(ProviderAuthStatus status)
	{
		var confirmation = status.OAuthConfigured
			? Strings.AuthLogoutConfirm(status.Name)
			: Strings.AuthKeyClearConfirm(status.Name);
		if (!await MessageBox.ConfirmAsync(confirmation)) return;
		try
		{
			if (!ProviderAuthService.Logout(status.Id, _store.AgentDir))
			{
				Toasts.Error(View, Strings.AuthLogoutFailed);
				return;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or CodexAuthException)
		{
			Toasts.Error(View, Strings.ConfigFailed);
			return;
		}

		Load();
		AuthChanged?.Invoke();
		Toasts.Success(View, status.OAuthConfigured ? Strings.AuthLogoutDone : Strings.AuthKeyCleared(status.Name));
	}

	private async Task RefreshAuthAsync(AuthProvider provider)
	{
		if (!EnsureAuthEditable()) return;
		_authBusy = true;
		BuildAuth();
		try
		{
			var refreshed = await ProviderAuthService.RefreshAsync(provider, _store.AgentDir, CancellationToken.None);
			Toasts.Show(View, refreshed ? Strings.AuthRefreshDone : Strings.AuthRefreshFailed,
				refreshed ? ToastKind.Success : ToastKind.Error);
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			Toasts.Error(View, Strings.AuthRefreshFailed);
		}
		finally
		{
			_authBusy = false;
			Load();
			AuthChanged?.Invoke();
		}
	}

	private void BuildAgentSettings()
	{
		var provider = Input(ConfigurationModels.Text(_root, "defaultProvider"));
		var model = Input(ConfigurationModels.Text(_root, "defaultModel"));
		var levels = new[] { "", "off", "minimal", "low", "medium", "high", "xhigh", "max" };
		var thinkingLabels = levels.Select(level => level.Length == 0 ? Strings.ConfigInherit : Strings.ThinkingLevelName(level)).ToArray();
		var thinking = new ComboBox().ItemsSource(ItemsView.Create(thinkingLabels)).Width(180);
		thinking.SelectedIndex = Math.Max(0, Array.IndexOf(levels, ConfigurationModels.Text(_root, "defaultThinkingLevel")));
		var thinkingChanged = false;
		thinking.SelectionChanged += _ => { thinkingChanged = true; SetDirty(true); };
		var defaults = _project ? _store.Read(ConfigFile.Settings) : null;
		var global = defaults is { Error: null } ? defaults.Parse() : new JsonObject();
		var compact = SettingsUi.SwitchRow(Strings.ConfigAutoCompaction, null,
			ReadEnabled(_root, "compaction", ReadEnabled(global, "compaction", true)),
			_ => SetDirty(true), out var compactSwitch);
		var retry = SettingsUi.SwitchRow(Strings.ConfigAutoRetry, null,
			ReadEnabled(_root, "retry", ReadEnabled(global, "retry", true)),
			_ => SetDirty(true), out var retrySwitch);
		var noticesChanged = false;
		var noticeMisses = SettingsUi.SwitchRow(Strings.ConfigNoticeCacheMisses, Strings.ConfigNoticeCacheMissesHint,
			ReadNotice(_root, global, "cacheMisses"),
			_ => { noticesChanged = true; SetDirty(true); }, out var noticeMissesSwitch);
		var noticeDrops = SettingsUi.SwitchRow(Strings.ConfigNoticeReasoningDrops, Strings.ConfigNoticeReasoningDropsHint,
			ReadNotice(_root, global, "reasoningDrops"),
			_ => { noticesChanged = true; SetDirty(true); }, out var noticeDropsSwitch);
		// 另两类提示本端口还没渲染，但保存时要把它们的值原样写回，不能因为界面上没有就丢掉。
		var noticeWarming = ReadNotice(_root, global, "cacheWarming");
		var noticeCompaction = ReadNotice(_root, global, "compactionCosts");
		var retryMaxInput = Input(ReadInt(_root, "retry", "maxRetries", ReadInt(global, "retry", "maxRetries", 3))
			.ToString(CultureInfo.InvariantCulture)).Width(160);
		var retryDelayInput = Input(ReadInt(_root, "retry", "baseDelayMs", ReadInt(global, "retry", "baseDelayMs", 2000))
			.ToString(CultureInfo.InvariantCulture)).Width(180);
		var compactChanged = false;
		var retryChanged = false;
		var retryMaxChanged = false;
		var retryDelayChanged = false;
		compactSwitch.OnCheckedChanged(_ => compactChanged = true);
		var retryEnabled = retrySwitch.IsChecked == true;
		retryMaxInput.IsEnabled(retryEnabled);
		retryDelayInput.IsEnabled(retryEnabled);
		retrySwitch.OnCheckedChanged(_ =>
		{
			retryChanged = true;
			retryMaxInput.IsEnabled(retrySwitch.IsChecked == true);
			retryDelayInput.IsEnabled(retrySwitch.IsChecked == true);
		});
		retryMaxInput.OnTextChanged(_ => retryMaxChanged = true);
		retryDelayInput.OnTextChanged(_ => retryDelayChanged = true);

		// 被 settings.extensions 关掉的内置扩展也进目录，菜单里压暗并说明原因（会话构造时仍会剔除它们）。
		var globalSettings = _store.Read(ConfigFile.Settings);
		var projectSettings = _store.Read(ConfigFile.Settings, project: true);
		var rules = new PiWeft.CodingAgent.Extensions.ExtensionRules(
			globalSettings.Error is null ? ExtensionSettings.ReadEntries(globalSettings.Parse()) : [],
			projectSettings.Error is null ? ExtensionSettings.ReadEntries(projectSettings.Parse()) : []);

		// 工具与 Codemode：项目层以全局原始条目为基线回验，chips 显示的集合就是保存后运行时解析出的集合。
		var baseEntries = _project ? ConfigurationTools.ReadEntries(global) : null;
		var initialEntries = ConfigurationTools.ReadEntries(_root);
		IReadOnlyList<string>? entries = initialEntries;
		var chips = new WrapPanel().Spacing(6);
		var toolsStatus = new TextBlock().FontSize(AppTheme.FontSizeMicro).SubtleText()
			.VerticalAlignment(VerticalAlignment.Center);
		var disabledWarning = Hint(Strings.ConfigToolsAllDisabled).IsVisible(false)
			.WithTheme((theme, block) => block.Foreground = AppTheme.For(theme).Error);
		var blockedNote = Hint(string.Empty).IsVisible(false);
		Button addTool = null!;
		addTool = AppIcons.TextButton("plus", Strings.ConfigToolAdd, () => ShowToolMenu());
		var resetTools = AppIcons.TextButton("rotate-ccw",
			_project ? Strings.ConfigInheritGlobal : Strings.ConfigToolsReset, () =>
			{
				entries = null;
				SetDirty(true);
				RefreshTools();
			});
		var disableTools = AppIcons.TextButton("x", Strings.ConfigToolsDisableAll, () =>
		{
			entries = [];
			SetDirty(true);
			RefreshTools();
		});

		// codemode 子设置：只回写真正改过的键，未知嵌套字段保持原样。
		var codemode = _root["codemode"] as JsonObject;
		var modeText = ConfigurationModels.Text(codemode, "mode");
		var budget = codemode?["inlineBudget"] is JsonValue budgetNode && budgetNode.TryGetValue<int>(out var budgetNumber)
			? budgetNumber : (int?)null;
		var mode = new ComboBox().ItemsSource(ItemsView.Create(new[] { Strings.ConfigInherit, "on", "only" })).Width(180);
		mode.SelectedIndex = modeText switch { "on" => 1, "only" => 2, _ => 0 };
		var modeChanged = false;
		mode.SelectionChanged += _ => { modeChanged = true; SetDirty(true); };
		var budgetInput = Input(budget?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
		var budgetChanged = false;
		budgetInput.OnTextChanged(_ => { budgetChanged = true; SetDirty(true); });

		// 命令容器：默认不杀，命令退出后留下的后台进程随它们去（与 pi 只杀超时与中断的 shell 一致）。
		var shellKillContainerChanged = false;
		var shellKillContainer = SettingsUi.SwitchRow(Strings.ConfigShellKillContainer, Strings.ConfigShellKillContainerHint,
			ReadFlag(_root, "shellKillContainerOnExit", ReadFlag(global, "shellKillContainerOnExit", false)),
			_ => { shellKillContainerChanged = true; SetDirty(true); }, out var shellKillContainerSwitch);

		// 子代理配额：只回写真正改过的键，subagents 里未建模的字段保持原样。
		var activeInput = Input(ReadInt(_root, "subagents", "maxActive", ReadInt(global, "subagents", "maxActive", 4))
			.ToString(CultureInfo.InvariantCulture));
		var spawnsInput = Input(ReadInt(_root, "subagents", "maxSpawns", ReadInt(global, "subagents", "maxSpawns", 32))
			.ToString(CultureInfo.InvariantCulture));
		var writersInput = Input(ReadInt(_root, "subagents", "maxWriters", ReadInt(global, "subagents", "maxWriters", 0))
			.ToString(CultureInfo.InvariantCulture));
		var runTimeoutInput = Input(ReadInt(_root, "subagents", "runTimeoutMinutes", ReadInt(global, "subagents", "runTimeoutMinutes", 30))
			.ToString(CultureInfo.InvariantCulture));
		var maxTokensInput = Input(ReadInt(_root, "subagents", "maxTokens", ReadInt(global, "subagents", "maxTokens", 0))
			.ToString(CultureInfo.InvariantCulture));
		var verifyTimeoutInput = Input(ReadInt(_root, "subagents", "verifyTimeoutSeconds",
			ReadInt(global, "subagents", "verifyTimeoutSeconds", 600)).ToString(CultureInfo.InvariantCulture));
		var goalRoundsInput = Input(ReadInt(_root, "goal", "maxRounds",
			ReadInt(global, "goal", "maxRounds", GoalMode.DefaultMaxRounds)).ToString(CultureInfo.InvariantCulture));
		var goalTokensInput = Input(ReadInt(_root, "goal", "maxTokens",
			ReadInt(global, "goal", "maxTokens", 0)).ToString(CultureInfo.InvariantCulture));
		var openTabsChanged = false;
		var openTabs = SettingsUi.SwitchRow(Strings.ConfigSubagentsOpenTabs, Strings.ConfigSubagentsOpenTabsHint,
			ReadBool(_root, "subagents", "openTabs", ReadBool(global, "subagents", "openTabs", false)),
			_ => { openTabsChanged = true; SetDirty(true); }, out var openTabsSwitch);
		var teamChanged = false;
		var team = SettingsUi.SwitchRow(Strings.ConfigSubagentsTeam, Strings.ConfigSubagentsTeamHint,
			ReadBool(_root, "subagents", "team", ReadBool(global, "subagents", "team", false)),
			_ => { teamChanged = true; SetDirty(true); }, out var teamSwitch);
		var activeChanged = false;
		var spawnsChanged = false;
		var writersChanged = false;
		var runTimeoutChanged = false;
		var maxTokensChanged = false;
		var verifyTimeoutChanged = false;
		var goalRoundsChanged = false;
		var goalTokensChanged = false;
		activeInput.OnTextChanged(_ => { activeChanged = true; SetDirty(true); });
		spawnsInput.OnTextChanged(_ => { spawnsChanged = true; SetDirty(true); });
		writersInput.OnTextChanged(_ => { writersChanged = true; SetDirty(true); });
		runTimeoutInput.OnTextChanged(_ => { runTimeoutChanged = true; SetDirty(true); });
		maxTokensInput.OnTextChanged(_ => { maxTokensChanged = true; SetDirty(true); });
		verifyTimeoutInput.OnTextChanged(_ => { verifyTimeoutChanged = true; SetDirty(true); });
		goalRoundsInput.OnTextChanged(_ => { goalRoundsChanged = true; SetDirty(true); });
		goalTokensInput.OnTextChanged(_ => { goalTokensChanged = true; SetDirty(true); });

		// 浏览器参数：逐键回写，没动的键不碰。清空表示回到默认，值等于默认时把键删掉。
		var browserChanged = new HashSet<string>(StringComparer.Ordinal);
		int BrowserValue(string key, int fallback) =>
			ReadInt(_root, "browser", key, ReadInt(global, "browser", key, fallback));
		string BrowserText(string key) =>
			(_root["browser"] as JsonObject)?[key] is JsonValue own && own.TryGetValue<string>(out var text) ? text
			: (global["browser"] as JsonObject)?[key] is JsonValue inherited && inherited.TryGetValue<string>(out var fromGlobal) ? fromGlobal
			: string.Empty;
		TextBox BrowserNumber(string key, int value)
		{
			var box = new TextBox()
				.Text(value.ToString(CultureInfo.InvariantCulture)).MinWidth(160);
			box.OnTextChanged(_ => { browserChanged.Add(key); SetDirty(true); });
			return box;
		}

		// 空输入框用占位符显示自动探测结果：留空就是用它，用户要能看见最终会启动哪个浏览器。
		var detectedBrowser = PiWeft.BrowserUser.ChromeLocator.Find();
		var browserExecutableInput = new TextBox()
			.Text(BrowserText("executablePath"))
			.Placeholder(detectedBrowser ?? Strings.SettingsBrowserExecutableMissing).MinWidth(340);
		browserExecutableInput.OnTextChanged(_ => { browserChanged.Add("executablePath"); SetDirty(true); });
		var browserProfileInput = new TextBox()
			.Text(BrowserText("userDataDir"))
			.Placeholder(Strings.SettingsBrowserProfilePlaceholder).MinWidth(340);
		browserProfileInput.OnTextChanged(_ => { browserChanged.Add("userDataDir"); SetDirty(true); });
		var browserHeadless = SettingsUi.SwitchRow(Strings.SettingsBrowserHeadless, Strings.SettingsBrowserHeadlessHint,
			ReadBool(_root, "browser", "headless", ReadBool(global, "browser", "headless", true)),
			_ => { browserChanged.Add("headless"); SetDirty(true); }, out var browserHeadlessSwitch);
		var browserIsolated = SettingsUi.SwitchRow(Strings.SettingsBrowserIsolated, Strings.SettingsBrowserIsolatedHint,
			ReadBool(_root, "browser", "isolatedSessions", ReadBool(global, "browser", "isolatedSessions", false)),
			_ => { browserChanged.Add("isolatedSessions"); SetDirty(true); }, out var browserIsolatedSwitch);

		var browserViewportWidthInput = BrowserNumber("viewportWidth",
			BrowserValue("viewportWidth", BrowserSettings.DefaultViewportWidth));
		var browserViewportHeightInput = BrowserNumber("viewportHeight",
			BrowserValue("viewportHeight", BrowserSettings.DefaultViewportHeight));
		var browserMaxElementsInput = BrowserNumber("maxSnapshotElements",
			BrowserValue("maxSnapshotElements", BrowserSettings.DefaultMaxSnapshotElements));
		var browserMaxCharsInput = BrowserNumber("maxSnapshotChars",
			BrowserValue("maxSnapshotChars", BrowserSettings.DefaultMaxSnapshotChars));
		var browserMaxNameInput = BrowserNumber("maxNameChars",
			BrowserValue("maxNameChars", BrowserSettings.DefaultMaxNameChars));
		var browserQualityInput = BrowserNumber("screenshotQuality",
			BrowserValue("screenshotQuality", BrowserSettings.DefaultScreenshotQuality));
		var browserPngKbInput = BrowserNumber("screenshotMaxPngBytes",
			Math.Max(1, BrowserValue("screenshotMaxPngBytes", BrowserSettings.DefaultScreenshotMaxPngBytes) / 1024));
		var browserNavigateSecondsInput = BrowserNumber("navigateTimeoutMs",
			Math.Max(1, BrowserValue("navigateTimeoutMs", BrowserSettings.DefaultNavigateTimeoutMs) / 1000));
		var browserActionSecondsInput = BrowserNumber("actionTimeoutMs",
			Math.Max(1, BrowserValue("actionTimeoutMs", BrowserSettings.DefaultActionTimeoutMs) / 1000));
		var browserLaunchSecondsInput = BrowserNumber("launchTimeoutMs",
			Math.Max(1, BrowserValue("launchTimeoutMs", BrowserSettings.DefaultLaunchTimeoutMs) / 1000));

		// 桌面操作参数：同样逐键回写。界面按秒与毫秒输入，落盘统一是毫秒。
		var computerChanged = new HashSet<string>(StringComparer.Ordinal);
		int ComputerValue(string key, int fallback) =>
			ReadInt(_root, "computer", key, ReadInt(global, "computer", key, fallback));
		TextBox ComputerNumber(string key, int value)
		{
			var box = new TextBox()
				.Text(value.ToString(CultureInfo.InvariantCulture)).MinWidth(160);
			box.OnTextChanged(_ => { computerChanged.Add(key); SetDirty(true); });
			return box;
		}

		var computerLongEdgeInput = ComputerNumber("maxLongEdge",
			ComputerValue("maxLongEdge", ComputerSettings.DefaultMaxLongEdge));
		var computerSettleInput = ComputerNumber("settleMs",
			ComputerValue("settleMs", ComputerSettings.DefaultSettleMs));
		var computerPngKbInput = ComputerNumber("screenshotMaxPngBytes",
			Math.Max(1, ComputerValue("screenshotMaxPngBytes", ComputerSettings.DefaultScreenshotMaxPngBytes) / 1024));
		var computerQualityInput = ComputerNumber("screenshotQuality",
			ComputerValue("screenshotQuality", ComputerSettings.DefaultScreenshotQuality));
		var computerActionSecondsInput = ComputerNumber("actionTimeoutMs",
			Math.Max(1, ComputerValue("actionTimeoutMs", ComputerSettings.DefaultActionTimeoutMs) / 1000));
		var computerTreeNodesInput = ComputerNumber("treeMaxNodes",
			ComputerValue("treeMaxNodes", ComputerSettings.DefaultTreeMaxNodes));
		var computerTreePerAppInput = ComputerNumber("treePerAppNodes",
			ComputerValue("treePerAppNodes", ComputerSettings.DefaultTreePerAppNodes));
		var computerTreeDepthInput = ComputerNumber("treeMaxDepth",
			ComputerValue("treeMaxDepth", ComputerSettings.DefaultTreeMaxDepth));
		var computerTreeCharsInput = ComputerNumber("treeMaxChars",
			ComputerValue("treeMaxChars", ComputerSettings.DefaultTreeMaxChars));
		var computerTreeBudgetSecondsInput = ComputerNumber("treeBudgetMs",
			Math.Max(1, ComputerValue("treeBudgetMs", ComputerSettings.DefaultTreeBudgetMs) / 1000));

		provider.Width(320);
		model.Width(320);
		budgetInput.Width(180);
		activeInput.Width(160);
		spawnsInput.Width(160);
		writersInput.Width(160);
		runTimeoutInput.Width(160);
		maxTokensInput.Width(180);
		verifyTimeoutInput.Width(160);
		goalRoundsInput.Width(160);
		goalTokensInput.Width(180);
		var defaultFields = new List<UIElement>
		{
			Fields(Field(Strings.ConfigProvider, provider, 320), Field(Strings.ConfigModelId, model, 320)),
		};

		// 模型快捷选择用普通 ComboBox：它是原生弹层，不会占用窗口的 TransientOverlay 槽位。
		var chatModels = _models?.Invoke().Where(static item => item.Type == ModelType.Chat).ToList() ?? [];
		var modelOptions = new List<Model?> { null };
		modelOptions.AddRange(chatModels);
		var currentProvider = provider.Text.Trim();
		var currentModel = model.Text.Trim();
		if (currentProvider.Length > 0 && currentModel.Length > 0 &&
			!chatModels.Any(item => string.Equals(item.Provider, currentProvider, StringComparison.Ordinal) &&
				string.Equals(item.Id, currentModel, StringComparison.Ordinal)))
		{
			modelOptions.Add(new Model { Provider = currentProvider, Id = currentModel });
		}

		if (modelOptions.Count > 1)
		{
			var labels = modelOptions.Select(item => item is null
				? Strings.ConfigAutoSelect
				: item.Provider + "/" + item.Id).ToArray();
			var picker = new ComboBox().ItemsSource(ItemsView.Create(labels)).Width(420);
			var syncing = false;
			picker.SelectionChanged += _ =>
			{
				if (syncing) return;
				var selected = modelOptions[Math.Clamp(picker.SelectedIndex, 0, modelOptions.Count - 1)];
				syncing = true;
				provider.Text = selected?.Provider ?? string.Empty;
				model.Text = selected?.Id ?? string.Empty;
				syncing = false;
			};
			void SyncPicker()
			{
				if (syncing) return;
				var providerId = provider.Text.Trim();
				var modelId = model.Text.Trim();
				var index = modelOptions.FindIndex(item => item is null
					? providerId.Length == 0 && modelId.Length == 0
					: string.Equals(item.Provider, providerId, StringComparison.Ordinal) &&
						string.Equals(item.Id, modelId, StringComparison.Ordinal));
				if (picker.SelectedIndex == index) return;
				syncing = true;
				picker.SelectedIndex = index;
				syncing = false;
			}
			provider.OnTextChanged(_ => SyncPicker());
			model.OnTextChanged(_ => SyncPicker());
			SyncPicker();
			defaultFields.Clear();
			defaultFields.Add(SettingsUi.Field(Strings.ConfigPickModel, picker));
			defaultFields.Add(Fields(
				Field(Strings.ConfigProvider, provider, 320),
				Field(Strings.ConfigModelId, model, 320)));
		}

		var browserCard = FormCard("external-link", Strings.SettingsBrowserGroup, Strings.SettingsBrowserGroupHint,
			SubLabel(Strings.SettingsBrowserLaunch),
			Field(Strings.SettingsBrowserExecutable, browserExecutableInput),
			Hint(Strings.SettingsBrowserExecutableHint),
			Field(Strings.SettingsBrowserProfile, browserProfileInput),
			browserHeadless,
			browserIsolated,
			SubLabel(Strings.SettingsBrowserViewport),
			Fields(
				Field(Strings.SettingsBrowserViewportWidth, browserViewportWidthInput, 180),
				Field(Strings.SettingsBrowserViewportHeight, browserViewportHeightInput, 180)),
			SubLabel(Strings.SettingsBrowserSnapshot),
			Fields(
				Field(Strings.SettingsBrowserMaxElements, browserMaxElementsInput, 180),
				Field(Strings.SettingsBrowserMaxChars, browserMaxCharsInput, 180),
				Field(Strings.SettingsBrowserMaxName, browserMaxNameInput, 180)),
			SubLabel(Strings.SettingsBrowserScreenshot),
			Fields(
				Field(Strings.SettingsBrowserQuality, browserQualityInput, 180),
				Field(Strings.SettingsBrowserPngKb, browserPngKbInput, 180)),
			SubLabel(Strings.SettingsBrowserTimeouts),
			Fields(
				Field(Strings.SettingsBrowserNavigateSeconds, browserNavigateSecondsInput, 180),
				Field(Strings.SettingsBrowserActionSeconds, browserActionSecondsInput, 180),
				Field(Strings.SettingsBrowserLaunchSeconds, browserLaunchSecondsInput, 180)),
			Hint(Strings.SettingsBrowserRanges));

		// 图片预算：逐键回写，边界与落盘单位（KB）在这里换算。
		var imageChanged = new HashSet<string>(StringComparer.Ordinal);
		var imagesAutoResize = SettingsUi.SwitchRow(Strings.SettingsImagesAutoResize, Strings.SettingsImagesAutoResizeHint,
			ReadBool(_root, "images", "autoResize", ReadBool(global, "images", "autoResize", true)),
			_ => { imageChanged.Add("autoResize"); SetDirty(true); }, out var imagesAutoResizeSwitch);
		var imagesBlock = SettingsUi.SwitchRow(Strings.SettingsImagesBlock, Strings.SettingsImagesBlockHint,
			ReadBool(_root, "images", "blockImages", ReadBool(global, "images", "blockImages", false)),
			_ => { imageChanged.Add("blockImages"); SetDirty(true); }, out var imagesBlockSwitch);
		var imagesMaxRequestKbInput = new TextBox()
			.Text((ReadInt(_root, "images", "maxRequestBytes",
				ReadInt(global, "images", "maxRequestBytes", ImagesSettings.DefaultMaxRequestBytes)) / 1024)
				.ToString(CultureInfo.InvariantCulture)).MinWidth(180);
		imagesMaxRequestKbInput.OnTextChanged(_ => { imageChanged.Add("maxRequestBytes"); SetDirty(true); });

		var imagesCard = FormCard("file-image", Strings.SettingsImagesGroup, Strings.SettingsImagesGroupHint,
			imagesAutoResize,
			imagesBlock,
			Field(Strings.SettingsImagesMaxRequestKb, imagesMaxRequestKbInput, 220),
			Hint(Strings.SettingsImagesRanges));

		var computerCard = FormCard("target", Strings.SettingsComputerGroup, Strings.SettingsComputerGroupHint,
			SubLabel(Strings.SettingsComputerCapture),
			Fields(
				Field(Strings.SettingsComputerMaxLongEdge, computerLongEdgeInput, 180),
				Field(Strings.SettingsComputerSettleMs, computerSettleInput, 180),
				Field(Strings.SettingsComputerActionSeconds, computerActionSecondsInput, 180)),
			Fields(
				Field(Strings.SettingsComputerPngKb, computerPngKbInput, 200),
				Field(Strings.SettingsComputerQuality, computerQualityInput, 180)),
			SubLabel(Strings.SettingsComputerTree),
			Fields(
				Field(Strings.SettingsComputerTreeMaxNodes, computerTreeNodesInput, 180),
				Field(Strings.SettingsComputerTreePerAppNodes, computerTreePerAppInput, 180),
				Field(Strings.SettingsComputerTreeMaxDepth, computerTreeDepthInput, 180)),
			Fields(
				Field(Strings.SettingsComputerTreeMaxChars, computerTreeCharsInput, 180),
				Field(Strings.SettingsComputerTreeBudgetSeconds, computerTreeBudgetSecondsInput, 180)),
			Hint(Strings.SettingsComputerRanges));

		var defaultsCard = FormCard("settings", Strings.ConfigDefaults, Strings.ConfigDefaultsHint, [.. defaultFields]);
		_body.Children(
			defaultsCard,
			FormCard("activity", Strings.ConfigBehavior, Strings.ConfigBehaviorHint,
				SubLabel(Strings.ConfigBehaviorModel),
				Field(Strings.Thinking, thinking),
				SubLabel(Strings.ConfigBehaviorAutomation),
				compact, retry,
				Fields(Field(Strings.ConfigRetryMaxRetries, retryMaxInput, 180),
					Field(Strings.ConfigRetryBaseDelay, retryDelayInput, 200)),
				Hint(Strings.ConfigRetryHint),
				SubLabel(Strings.ConfigBehaviorNotices),
				noticeMisses, noticeDrops),
			FormCard("wrench", Strings.ConfigToolsTitle, Strings.ConfigToolsHint,
				SubLabel(Strings.ConfigToolsDefaults),
				Hint(Strings.ConfigDefaultToolsHint),
				chips,
				new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
					.VerticalAlignment(VerticalAlignment.Center).Children(addTool, resetTools, disableTools, toolsStatus),
				disabledWarning,
				blockedNote,
				SubLabel(Strings.ConfigToolsCodemode),
				Fields(Field(Strings.ConfigCodemodeMode, mode, 180),
					Field(Strings.ConfigCodemodeBudget, budgetInput, 180)),
				Hint(Strings.ConfigCodemodeModeHint),
				Hint(Strings.ConfigCodemodeBudgetHint),
				SubLabel(Strings.ConfigShellTitle),
				shellKillContainer,
				Hint(Strings.ConfigShellKillContainerDetail)),
			FormCard("sparkles", Strings.ConfigSubagentsTitle, Strings.ConfigSubagentsHint,
				SubLabel(Strings.ConfigSubagentsConcurrency),
				Fields(Field(Strings.ConfigSubagentsMaxActive, activeInput, 180),
					Field(Strings.ConfigSubagentsMaxSpawns, spawnsInput, 180),
					Field(Strings.ConfigSubagentsMaxWriters, writersInput, 180)),
				Hint(Strings.ConfigSubagentsConcurrencyHint),
				SubLabel(Strings.ConfigSubagentsRuntime),
				Fields(Field(Strings.ConfigSubagentsRunTimeout, runTimeoutInput, 220),
					Field(Strings.ConfigSubagentsMaxTokens, maxTokensInput, 220),
					Field(Strings.ConfigSubagentsVerifyTimeout, verifyTimeoutInput, 220)),
				Hint(Strings.ConfigSubagentsRuntimeHint),
				SubLabel(Strings.ConfigSubagentsUi),
				openTabs,
				team),
			FormCard("target", Strings.ConfigGoalTitle, Strings.ConfigGoalHint,
				SubLabel(Strings.ConfigGoalBudget),
				Fields(
					Field(Strings.ConfigGoalMaxRounds, goalRoundsInput, 180),
					Field(Strings.ConfigGoalMaxTokens, goalTokensInput, 220)),
				Hint(Strings.ConfigGoalMaxRoundsHint),
				Hint(Strings.ConfigGoalMaxTokensHint)),
			browserCard,
			computerCard,
			imagesCard);
		RefreshTools();
		_saveForm = () =>
		{
			var next = _root.DeepClone().AsObject();
			SetOptional(next, "defaultProvider", provider.Text.Trim());
			SetOptional(next, "defaultModel", model.Text.Trim());
			if (thinkingChanged) SetOptional(next, "defaultThinkingLevel", levels[Math.Max(0, thinking.SelectedIndex)]);
			if (noticesChanged)
			{
				var section = next["notices"] as JsonObject ?? new JsonObject();
				section["cacheMisses"] = noticeMissesSwitch.IsChecked == true;
				section["cacheWarming"] = noticeWarming;
				section["compactionCosts"] = noticeCompaction;
				section["reasoningDrops"] = noticeDropsSwitch.IsChecked == true;
				next["notices"] = section;
				next.Remove("showCacheMissNotices");
			}
			if (compactChanged) SetEnabled(next, "compaction", compactSwitch.IsChecked == true);
			var retryOn = retrySwitch.IsChecked == true;
			// 自动重试关闭时，次数/延迟不参与保存与校验；否则先输错再取消勾选会卡在禁用输入上。
			if (retryChanged || (retryOn && (retryMaxChanged || retryDelayChanged)))
			{
				int? maxRetries = null;
				int? baseDelayMs = null;
				if (retryOn && retryMaxChanged)
				{
					if (!int.TryParse(retryMaxInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 20)
						throw new ArgumentException(Strings.ConfigRetryMaxRetriesInvalid);
					maxRetries = value;
				}
				if (retryOn && retryDelayChanged)
				{
					if (!int.TryParse(retryDelayInput.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value is < 0 or > 600_000)
						throw new ArgumentException(Strings.ConfigRetryBaseDelayInvalid);
					baseDelayMs = value;
				}
				// retry 里未建模的子键（例如上游的 retry.provider）必须保留。
				var section = next["retry"] as JsonObject ?? new JsonObject();
				if (retryChanged) section["enabled"] = retrySwitch.IsChecked == true;
				if (maxRetries is { } max) section["maxRetries"] = max;
				if (baseDelayMs is { } delay) section["baseDelayMs"] = delay;
				next["retry"] = section;
			}
			if (!ConfigurationTools.Same(initialEntries, entries))
			{
				if (entries is null) next.Remove("defaultTools");
				else
				{
					// 用数组构造器，不用 JsonArray.Add<T>：泛型 Add 在裁剪/AOT 下会触发 IL2026/IL3050。
					var nodes = new JsonNode?[entries.Count];
					for (var index = 0; index < entries.Count; index++) nodes[index] = JsonValue.Create(entries[index]);
					next["defaultTools"] = new JsonArray(nodes);
				}
			}
			if (modeChanged || budgetChanged)
			{
				int? parsedBudget = null;
				if (budgetChanged)
				{
					var raw = budgetInput.Text.Trim();
					if (raw.Length > 0)
					{
						if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
							throw new ArgumentException(Strings.ConfigCodemodeBudgetInvalid);
						parsedBudget = value;
					}
				}
				var patched = ConfigurationTools.PatchCodemode(_root["codemode"],
					modeChanged ? mode.SelectedIndex switch { 1 => "on", 2 => "only", _ => null } : null,
					parsedBudget, modeChanged, budgetChanged);
				if (patched is null) next.Remove("codemode"); else next["codemode"] = patched;
			}
			if (goalRoundsChanged || goalTokensChanged)
			{
				var section = next["goal"] as JsonObject ?? new JsonObject();
				if (goalRoundsChanged)
				{
					section["maxRounds"] = ParseLimit(goalRoundsInput, 1, 512, Strings.ConfigGoalMaxRoundsInvalid);
				}

				if (goalTokensChanged)
				{
					section["maxTokens"] = ParseLimit(goalTokensInput, 0, 10_000_000, Strings.ConfigGoalMaxTokensInvalid);
				}

				next["goal"] = section;
			}
			if (activeChanged || spawnsChanged || writersChanged || runTimeoutChanged || maxTokensChanged || verifyTimeoutChanged || openTabsChanged || teamChanged)
			{
				var section = next["subagents"] as JsonObject ?? new JsonObject();
				if (activeChanged) section["maxActive"] = ParseSubagentLimit(activeInput, 1, 32, Strings.ConfigSubagentsMaxActive);
				if (spawnsChanged) section["maxSpawns"] = ParseSubagentLimit(spawnsInput, 1, 512, Strings.ConfigSubagentsMaxSpawns);
				if (writersChanged) section["maxWriters"] = ParseSubagentLimit(writersInput, 0, 16, Strings.ConfigSubagentsMaxWriters);
				if (runTimeoutChanged) section["runTimeoutMinutes"] = ParseSubagentLimit(runTimeoutInput, 1, 1440, Strings.ConfigSubagentsRunTimeout);
				if (maxTokensChanged) section["maxTokens"] = ParseSubagentLimit(maxTokensInput, 0, 10_000_000, Strings.ConfigSubagentsMaxTokens);
				if (verifyTimeoutChanged) section["verifyTimeoutSeconds"] = ParseSubagentLimit(verifyTimeoutInput, 1, 86_400, Strings.ConfigSubagentsVerifyTimeout);
				if (openTabsChanged) section["openTabs"] = openTabsSwitch.IsChecked == true;
				if (teamChanged) section["team"] = teamSwitch.IsChecked == true;
				next["subagents"] = section;
			}
			if (shellKillContainerChanged)
			{
				var enabled = shellKillContainerSwitch.IsChecked == true;
				// 全局层关掉等于删键；项目层删键会回落到全局，用户刚关掉的开关重开后又会自己弹回来，
				// 所以项目层写明确值。
				if (_project || enabled)
				{
					next["shellKillContainerOnExit"] = enabled;
				}
				else
				{
					next.Remove("shellKillContainerOnExit");
				}
			}
			if (browserChanged.Count > 0)
			{
				var section = next["browser"] as JsonObject ?? new JsonObject();
				if (browserChanged.Contains("executablePath")) PatchText(section, "executablePath", browserExecutableInput.Text);
				if (browserChanged.Contains("userDataDir")) PatchText(section, "userDataDir", browserProfileInput.Text);
				if (browserChanged.Contains("headless"))
				{
					PatchFlag(section, "headless", browserHeadlessSwitch.IsChecked == true, fallback: true);
				}
				if (browserChanged.Contains("isolatedSessions"))
				{
					PatchFlag(section, "isolatedSessions", browserIsolatedSwitch.IsChecked == true, fallback: false);
				}
				if (browserChanged.Contains("viewportWidth"))
				{
					PatchNumber(section, "viewportWidth", browserViewportWidthInput,
						BrowserSettings.MinViewportWidth, BrowserSettings.MaxViewportWidth, 1,
						BrowserSettings.DefaultViewportWidth, Strings.SettingsBrowserViewportWidth);
				}
				if (browserChanged.Contains("viewportHeight"))
				{
					PatchNumber(section, "viewportHeight", browserViewportHeightInput,
						BrowserSettings.MinViewportHeight, BrowserSettings.MaxViewportHeight, 1,
						BrowserSettings.DefaultViewportHeight, Strings.SettingsBrowserViewportHeight);
				}
				if (browserChanged.Contains("maxSnapshotElements"))
				{
					PatchNumber(section, "maxSnapshotElements", browserMaxElementsInput,
						BrowserSettings.MinMaxSnapshotElements, BrowserSettings.MaxMaxSnapshotElements, 1,
						BrowserSettings.DefaultMaxSnapshotElements, Strings.SettingsBrowserMaxElements);
				}
				if (browserChanged.Contains("maxSnapshotChars"))
				{
					PatchNumber(section, "maxSnapshotChars", browserMaxCharsInput,
						BrowserSettings.MinMaxSnapshotChars, BrowserSettings.MaxMaxSnapshotChars, 1,
						BrowserSettings.DefaultMaxSnapshotChars, Strings.SettingsBrowserMaxChars);
				}
				if (browserChanged.Contains("maxNameChars"))
				{
					PatchNumber(section, "maxNameChars", browserMaxNameInput,
						BrowserSettings.MinMaxNameChars, BrowserSettings.MaxMaxNameChars, 1,
						BrowserSettings.DefaultMaxNameChars, Strings.SettingsBrowserMaxName);
				}
				if (browserChanged.Contains("screenshotQuality"))
				{
					PatchNumber(section, "screenshotQuality", browserQualityInput,
						BrowserSettings.MinScreenshotQuality, BrowserSettings.MaxScreenshotQuality, 1,
						BrowserSettings.DefaultScreenshotQuality, Strings.SettingsBrowserQuality);
				}
				// 界面上按 KB 与秒输入，落盘换成字节与毫秒。
				if (browserChanged.Contains("screenshotMaxPngBytes"))
				{
					PatchNumber(section, "screenshotMaxPngBytes", browserPngKbInput,
						BrowserSettings.MinScreenshotMaxPngBytes / 1024, BrowserSettings.MaxScreenshotMaxPngBytes / 1024, 1024,
						BrowserSettings.DefaultScreenshotMaxPngBytes, Strings.SettingsBrowserPngKb);
				}
				if (browserChanged.Contains("navigateTimeoutMs"))
				{
					PatchNumber(section, "navigateTimeoutMs", browserNavigateSecondsInput,
						BrowserSettings.MinNavigateTimeoutMs / 1000, BrowserSettings.MaxNavigateTimeoutMs / 1000, 1000,
						BrowserSettings.DefaultNavigateTimeoutMs, Strings.SettingsBrowserNavigateSeconds);
				}
				if (browserChanged.Contains("actionTimeoutMs"))
				{
					PatchNumber(section, "actionTimeoutMs", browserActionSecondsInput,
						1, BrowserSettings.MaxActionTimeoutMs / 1000, 1000,
						BrowserSettings.DefaultActionTimeoutMs, Strings.SettingsBrowserActionSeconds);
				}
				if (browserChanged.Contains("launchTimeoutMs"))
				{
					PatchNumber(section, "launchTimeoutMs", browserLaunchSecondsInput,
						BrowserSettings.MinLaunchTimeoutMs / 1000, BrowserSettings.MaxLaunchTimeoutMs / 1000, 1000,
						BrowserSettings.DefaultLaunchTimeoutMs, Strings.SettingsBrowserLaunchSeconds);
				}

				if (section.Count == 0) next.Remove("browser"); else next["browser"] = section;
			}
			if (imageChanged.Count > 0)
			{
				var section = next["images"] as JsonObject ?? new JsonObject();
				if (imageChanged.Contains("autoResize"))
				{
					PatchFlag(section, "autoResize", imagesAutoResizeSwitch.IsChecked == true, fallback: true);
				}
				if (imageChanged.Contains("blockImages"))
				{
					PatchFlag(section, "blockImages", imagesBlockSwitch.IsChecked == true, fallback: false);
				}
				if (imageChanged.Contains("maxRequestBytes"))
				{
					PatchNumber(section, "maxRequestBytes", imagesMaxRequestKbInput,
						ImagesSettings.MinMaxRequestBytes / 1024, ImagesSettings.MaxMaxRequestBytes / 1024, 1024,
						ImagesSettings.DefaultMaxRequestBytes, Strings.SettingsImagesMaxRequestKb);
				}
				next["images"] = section;
			}
			if (computerChanged.Count > 0)
			{
				var section = next["computer"] as JsonObject ?? new JsonObject();
				if (computerChanged.Contains("maxLongEdge"))
				{
					PatchNumber(section, "maxLongEdge", computerLongEdgeInput,
						ComputerSettings.MinMaxLongEdge, ComputerSettings.MaxMaxLongEdge, 1,
						ComputerSettings.DefaultMaxLongEdge, Strings.SettingsComputerMaxLongEdge);
				}
				if (computerChanged.Contains("settleMs"))
				{
					PatchNumber(section, "settleMs", computerSettleInput,
						ComputerSettings.MinSettleMs, ComputerSettings.MaxSettleMs, 1,
						ComputerSettings.DefaultSettleMs, Strings.SettingsComputerSettleMs);
				}
				// 界面上按 KB 输入，落盘换成字节。
				if (computerChanged.Contains("screenshotMaxPngBytes"))
				{
					PatchNumber(section, "screenshotMaxPngBytes", computerPngKbInput,
						ComputerSettings.MinScreenshotMaxPngBytes / 1024, ComputerSettings.MaxScreenshotMaxPngBytes / 1024, 1024,
						ComputerSettings.DefaultScreenshotMaxPngBytes, Strings.SettingsComputerPngKb);
				}
				if (computerChanged.Contains("screenshotQuality"))
				{
					PatchNumber(section, "screenshotQuality", computerQualityInput,
						ComputerSettings.MinScreenshotQuality, ComputerSettings.MaxScreenshotQuality, 1,
						ComputerSettings.DefaultScreenshotQuality, Strings.SettingsComputerQuality);
				}

				// 动作超时与抓取预算界面上按秒输入，落盘换成毫秒。
				if (computerChanged.Contains("actionTimeoutMs"))
				{
					PatchNumber(section, "actionTimeoutMs", computerActionSecondsInput,
						1, ComputerSettings.MaxActionTimeoutMs / 1000, 1000,
						ComputerSettings.DefaultActionTimeoutMs, Strings.SettingsComputerActionSeconds);
				}
				if (computerChanged.Contains("treeMaxNodes"))
				{
					PatchNumber(section, "treeMaxNodes", computerTreeNodesInput,
						ComputerSettings.MinTreeMaxNodes, ComputerSettings.MaxTreeMaxNodes, 1,
						ComputerSettings.DefaultTreeMaxNodes, Strings.SettingsComputerTreeMaxNodes);
				}
				if (computerChanged.Contains("treePerAppNodes"))
				{
					PatchNumber(section, "treePerAppNodes", computerTreePerAppInput,
						ComputerSettings.MinTreePerAppNodes, ComputerSettings.MaxTreePerAppNodes, 1,
						ComputerSettings.DefaultTreePerAppNodes, Strings.SettingsComputerTreePerAppNodes);
				}
				if (computerChanged.Contains("treeMaxDepth"))
				{
					PatchNumber(section, "treeMaxDepth", computerTreeDepthInput,
						ComputerSettings.MinTreeMaxDepth, ComputerSettings.MaxTreeMaxDepth, 1,
						ComputerSettings.DefaultTreeMaxDepth, Strings.SettingsComputerTreeMaxDepth);
				}
				if (computerChanged.Contains("treeMaxChars"))
				{
					PatchNumber(section, "treeMaxChars", computerTreeCharsInput,
						ComputerSettings.MinTreeMaxChars, ComputerSettings.MaxTreeMaxChars, 1,
						ComputerSettings.DefaultTreeMaxChars, Strings.SettingsComputerTreeMaxChars);
				}
				if (computerChanged.Contains("treeBudgetMs"))
				{
					PatchNumber(section, "treeBudgetMs", computerTreeBudgetSecondsInput,
						ComputerSettings.MinTreeBudgetMs / 1000, ComputerSettings.MaxTreeBudgetMs / 1000, 1000,
						ComputerSettings.DefaultTreeBudgetMs, Strings.SettingsComputerTreeBudgetSeconds);
				}

				if (section.Count == 0) next.Remove("computer"); else next["computer"] = section;
			}
			Save(next);
		};

		// 生效集合与运行时同一套解析：默认集、纯名字、+/- 增量、显式空选择。
		void RefreshTools()
		{
			chips.Clear();
			var effective = ConfigurationTools.ResolveInLayer(baseEntries, entries);
			var blocked = ConfigurationTools.Unavailable(rules);
			foreach (var name in effective)
			{
				var tool = name;
				chips.Children(ToolChip(tool, () =>
				{
					entries = ConfigurationTools.SetEnabled(baseEntries, entries, tool, false);
					SetDirty(true);
					RefreshTools();
				}, disabled: blocked.Contains(tool)));
			}

			// 计数只算真会加载的工具；被扩展开关挡下的单独写一行原因，
			// 否则「已启用」列表里出现一个运行时不存在的工具，开关看起来像坏了。
			var active = effective.Count(name => !blocked.Contains(name));
			toolsStatus.Text(entries is not null
				? Strings.ConfigToolsEnabledCount(active)
				: _project ? Strings.ConfigInheritGlobal : Strings.ConfigToolsUsingDefault);
			var blockedNames = effective.Where(blocked.Contains).ToArray();
			blockedNote.Text(blockedNames.Length == 0 ? string.Empty : Strings.ConfigToolsBlockedNote(string.Join("、", blockedNames)));
			blockedNote.IsVisible(blockedNames.Length > 0);
			disabledWarning.IsVisible(ConfigurationTools.DisablesAll(entries));
		}

		void ShowToolMenu()
		{
			HoverHints.Cancel(addTool);
			_toolMenu ??= new ToolPickerMenu();
			_toolMenu.Show(addTool, new ToolPickerMenu.Options(
				ConfigurationTools.Catalog,
				ConfigurationTools.Unavailable(rules),
				name => ConfigurationTools.IsEnabled(baseEntries, entries, name),
				name => entries?.Contains("-" + name, StringComparer.Ordinal) == true,
				name =>
				{
					var enabled = ConfigurationTools.IsEnabled(baseEntries, entries, name);
					entries = ConfigurationTools.SetEnabled(baseEntries, entries, name, !enabled);
					SetDirty(true);
					RefreshTools();
				}));
		}

		_showToolMenu = ShowToolMenu;
	}

	/// 仅供 <c>--ui-smoke config-tools</c>：先把工具卡滚进视口，下一帧再摆出「添加工具」下拉。
	/// 刚建出来的控件没有 Bounds，直接开会按 (0,0) 摆放，截图只能看到弹层挂在窗口外。
	internal void OpenToolMenuForSmoke()
	{
		var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250));
		var step = 0;
		timer.Tick += () =>
		{
			step++;
			if (step == 1)
			{
				_scroll.SetScrollOffsets(0, double.MaxValue);
				return;
			}

			timer.Stop();
			timer.Dispose();
			_showToolMenu?.Invoke();
			Console.WriteLine("PiWeft: ui smoke 已打开工具下拉");
		};
		timer.Start();
	}

	private static bool ReadEnabled(JsonObject root, string key, bool fallback) =>
		root[key] is JsonObject obj && obj["enabled"] is JsonValue value && value.TryGetValue<bool>(out var enabled) ? enabled : fallback;

	private static bool ReadFlag(JsonObject root, string key, bool fallback) =>
		root[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : fallback;

	private static bool ReadBool(JsonObject root, string sectionKey, string key, bool fallback) =>
		root[sectionKey] is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : fallback;

	private static bool ReadNotice(JsonObject root, JsonObject global, string key) =>
		TryReadNotice(root, key, out var value) ? value :
		TryReadNotice(global, key, out value) ? value : false;

	private static bool TryReadNotice(JsonObject source, string key, out bool value)
	{
		if (source["notices"] is JsonObject notices &&
			notices[key] is JsonValue notice &&
			notice.TryGetValue<bool>(out value))
		{
			return true;
		}

		if (source["showCacheMissNotices"] is JsonValue legacy &&
			legacy.TryGetValue<bool>(out value))
		{
			return true;
		}

		value = false;
		return false;
	}

	private static int ReadInt(JsonObject root, string sectionKey, string key, int fallback) =>
		root[sectionKey] is JsonObject obj && obj[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : fallback;

	private static void SetEnabled(JsonObject root, string key, bool enabled)
	{
		var section = root[key] as JsonObject ?? new JsonObject();
		if (root[key] is null) root[key] = section;
		section["enabled"] = enabled;
	}

	private static void SetOptional(JsonObject root, string key, string value)
	{
		if (value.Length == 0) root.Remove(key); else root[key] = value;
	}

	/// 解析子代理配额：超范围直接报错，不悄悄改成边界值；报错带上字段名。
	/// 浏览器字段的空值等于回默认：删键，不写空串或 0。
	private static void PatchText(JsonObject section, string key, string? text)
	{
		var value = text?.Trim() ?? string.Empty;
		if (value.Length == 0) section.Remove(key);
		else section[key] = value;
	}

	private static void PatchFlag(JsonObject section, string key, bool value, bool fallback)
	{
		if (value == fallback) section.Remove(key);
		else section[key] = value;
	}

	/// 数字按界面上显示的单位校验，乘 <paramref name="scale"/> 换成落盘单位；等于默认值就不写。
	private static void PatchNumber(
		JsonObject section, string key, TextBox input, int min, int max, int scale, int fallback, string label)
	{
		var text = input.Text.Trim();
		if (text.Length == 0)
		{
			section.Remove(key);
			return;
		}

		if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
			value < min || value > max)
		{
			throw new ArgumentException(Strings.SettingsBrowserRangeError(label));
		}

		var raw = value * scale;
		if (raw == fallback) section.Remove(key);
		else section[key] = raw;
	}

	private static int ParseSubagentLimit(TextBox input, int min, int max, string field) =>
		ParseLimit(input, min, max, Strings.ConfigSubagentsInvalid(field));

	private static int ParseLimit(TextBox input, int min, int max, string error)
	{
		if (!int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
			value < min || value > max)
		{
			throw new ArgumentException(error);
		}

		return value;
	}

	private static string SafeUrl(string raw) => Uri.TryCreate(raw, UriKind.Absolute, out var uri)
		? new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.GetLeftPart(UriPartial.Path) : string.Empty;
}

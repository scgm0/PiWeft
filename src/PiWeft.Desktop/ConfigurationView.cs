using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using System.Text.Json.Nodes;

namespace PiWeft.Desktop;

internal sealed partial class ConfigurationView
{
	private readonly ConfigurationStore _store;
	private readonly Action<ConfigFile> _saved;
	private readonly Func<IReadOnlyList<Model>>? _models;
	private readonly Func<IReadOnlyList<Model>>? _catalog;
	private readonly Func<Task>? _reconnectMcp;
	private readonly bool _projectTrusted;
	private readonly StackPanel _body = new();
	private readonly ScrollViewer _scroll = new();
	private readonly TextFocusScrollGuard _focusGuard;
	private readonly TextBlock _notice = new();
	private readonly TextBlock _path = new();
	private readonly TextBlock _dirtyLabel = new TextBlock();
	private readonly ComboBox _scope = new();
	private readonly Border _fileBar = new();
	private readonly Border _formBar = new();
	private readonly TextBlock _formTitle = new();
	private ConfigurationDocument? _document;
	private JsonObject _root = new();
	private ConfigFile _file = ConfigFile.Models;
	private bool _project;
	private bool _source;
	private bool _dirty;
	private bool _syncing;
	private bool _revealed;
	private bool _authBusy;
	/// 当前页是否停在某个编辑表单上；异步拉取回来时据此决定要不要重建列表。
	private bool _formOpen;
	private Action? _saveForm;
	private ToggleSwitch? _sourceReveal;
	/// 下拉实例在页面级别复用：换页或重读时跟着释放，免得留下一个还挂在窗口上的原生弹层。
	private ToolPickerMenu? _toolMenu;
	/// 仅供 <c>--ui-smoke config-tools</c>：把「添加工具」下拉摆出来供截图；离开 Agent 页后在 Build 里清掉。
	private Action? _showToolMenu;
	/// 每个供应商最近一次拉取的模型列表。只活在设置页里：勾选、保存所选，重读或保存其它端点后作废。
	private readonly Dictionary<string, RemoteModelFetch> _remoteModelFetches = new(StringComparer.Ordinal);
	/// 折叠状态按供应商名保存：拉取、保存模型会重建整张列表，不能把用户收起的模型区重新展开。
	private readonly HashSet<string> _collapsedProviders = new(StringComparer.Ordinal);
	/// 重建列表时用来找回原锚点：按供应商名记录卡片控件。
	private readonly Dictionary<string, UIElement> _providerAnchors = new(StringComparer.Ordinal);
	/// 最近一次待应用的锚点恢复；无窗口测试布局完成后由 <see cref="RestoreScrollAfterLayoutForSmoke"/> 重放。
	private Action? _pendingScrollRestore;
	private int _scrollRestoreGeneration;
	/// 处于模型批量删除模式的供应商名；切换页面或重读时清空。
	private string? _batchProvider;
	/// 批量模式下勾选的模型索引；勾选只改计数不重建列表，增删排序或离开页面时清空。
	private readonly HashSet<int> _batchSelected = new();
	/// 供应商表单里连接测试的取消源与代次；表单重建或离开时作废迟到的结果。
	private CancellationTokenSource? _probeCts;
	private int _probeGeneration;
	private bool _probeRunning;
	private ProviderTestResult? _probeResult;
	private string? _probeModel;
	/// 测试结果区域；表单重建后指向新的宿主，离页时置空。
	private StackPanel? _probeHost;
	/// 清掉在途测试时恢复按钮与标签的动作；表单离开时置空。
	private Action? _probeResetUi;

	/// 重建前的视口锚点：记录顶部可见供应商卡片及其视口位置，重建后把同一张卡片放回原处。
	private readonly record struct ScrollAnchor(string Provider, double ViewportY, double Offset);

	/// 一次「拉取远程模型」的结果与勾选状态。保存后不丢列表，已入库的条目在列表里标「已配置」。
	private sealed class RemoteModelFetch(
		IReadOnlyList<RemoteModelInfo> models, string baseUrl, string api, bool project, string? suggestedBaseUrl)
	{
		public IReadOnlyList<RemoteModelInfo> Models { get; } = models;

		/// 拉取时配置里的地址，用来判定列表有没有因改端点而作废。
		public string BaseUrl { get; } = baseUrl;

		/// 拉取时的协议与范围；协议改了，列表也不能再拿来合并。
		public string Api { get; } = api;

		public bool Project { get; } = project;

		/// 探测补出来的版本段；保存所选时写回配置。
		public string? SuggestedBaseUrl { get; set; } = suggestedBaseUrl;

		public string Filter { get; set; } = string.Empty;

		public HashSet<string> Selected { get; } = new(StringComparer.Ordinal);

		/// 已勾选的图片输入建议 id；保存时随所选模型一同应用。
		public HashSet<string> Approved { get; } = new(StringComparer.Ordinal);
	}

	public ConfigurationView(string agentDir, string cwd, Action<ConfigFile> saved,
		Func<IReadOnlyList<Model>>? models = null, bool projectTrusted = true,
		Func<IReadOnlyList<Model>>? catalog = null, Func<Task>? reconnectMcp = null)
	{
		_store = new(agentDir, cwd);
		_focusGuard = new TextFocusScrollGuard(_scroll);
		_saved = saved;
		_models = models;
		_catalog = catalog;
		_reconnectMcp = reconnectMcp;
		_projectTrusted = projectTrusted;
		_scope.ItemsSource(ItemsView.Create(new[] { Strings.ConfigGlobal, Strings.ConfigProject })).Width(150).SelectedIndex(0);
		_scope.SelectionChanged += _ =>
		{
			if (_syncing) return;
			var requested = _scope.SelectedIndex == 1;
			SyncScope();
			_ = SwitchScopeAsync(requested);
		};
		var copyButton = CopyFeedback.Button(Strings.SettingsCopyValue, () => CopyPath());
		// 文件条：路径是这一页的主信息，范围与重读/打开靠右；未保存状态由标题栏和这里的小点共同提示，
		// 不再用「修改后点击保存」这种教程句子常驻在顶部。
		_dirtyLabel.FontSize(AppTheme.FontSizeMicro).AccentText().IsVisible(false);
		var pathLabel = new TextBlock().Text(Strings.ConfigPath).FontSize(AppTheme.FontSizeMicro)
			.SubtleText().VerticalAlignment(VerticalAlignment.Center);
		_path.FontSize(AppTheme.FontSizeMicro).SubtleText().TextWrapping(TextWrapping.NoWrap)
			.TextTrimming(TextTrimming.CharacterEllipsis).VerticalAlignment(VerticalAlignment.Center);
		var pathRow = new DockPanel().LastChildFill().Children(
			AppIcons.Icon("file-code", AppStyles.RoleSubtle, 13).DockLeft().Margin(new Thickness(0, 0, AppTheme.Space2, 0)),
			_path);
		var scopeLabel = new TextBlock().Text(Strings.ConfigScope).FontSize(AppTheme.FontSizeMicro)
			.SubtleText().VerticalAlignment(VerticalAlignment.Center);
		var scopeBar = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.VerticalAlignment(VerticalAlignment.Center)
			.Children(scopeLabel, _scope,
				AppIcons.Button("refresh-cw", Strings.ConfigReload, () => _ = ReloadAsync()),
				AppIcons.Button("folder-open", Strings.ConfigOpenFile, OpenFile),
				// 复制的是路径，但动作与刷新/打开同属一行工具：贴在路径行右侧会与右列工具错开半行，
				// 挤在「保存到」左边像悬空图标。统一进右列工具排，垂直中心与其余按钮一致。
				copyButton);
		var fileBar = _fileBar.StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space3, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.Child(new DockPanel().LastChildFill()
				.Children(scopeBar.DockRight(),
					new StackPanel().Spacing(2).Children(
						new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
							.VerticalAlignment(VerticalAlignment.Center).Children(pathLabel, _dirtyLabel),
						pathRow)));

		// 二级表单的顶部导航：返回键原先生在最下方，长表单得滚到底才够得着；
		// 打开表单时替换文件条，固定在滚动区外面。
		_formTitle.FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.SemiBold)
			.PrimaryText().VerticalAlignment(VerticalAlignment.Center);
		var back = AppIcons.TextButton("arrow-left", Strings.ConfigBack, () => _ = CancelFormAsync());
		Aprillz.MewUI.Automation.AutomationProperties.SetName(back, Strings.ConfigBack);
		var formBar = _formBar.StyleName(AppStyles.CardMuted).CornerRadius(AppTheme.RadiusSm)
			.Padding(new Thickness(AppTheme.Space2, AppTheme.Space2, AppTheme.Space3, AppTheme.Space2))
			.Child(new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(back, _formTitle));
		formBar.IsVisible(false);

		var header = new StackPanel().Spacing(AppTheme.Space2)
			.Padding(new Thickness(0, 0, AppTheme.Space4, 0))
			.Margin(new Thickness(0, 0, 0, AppTheme.Space3))
			.Children(formBar, fileBar, _notice);
		_notice.FontSize(AppTheme.FontSizeMicro).ErrorText().TextWrapping(TextWrapping.Wrap).IsVisible(false);

		View = new DockPanel().LastChildFill().Children(
			header.DockTop(),
			// 与设置页内容区一致：右内边距放在滚动内容侧，滚动条贴弹窗右缘，
			// 行尾按钮不压在滚动条下面。
			_scroll.SmoothScrolling().Content(_body.Spacing(AppTheme.Space3))
				.Padding(new Thickness(0, 0, AppTheme.Space4, 0))
				.AutoVerticalScroll().NoHorizontalScroll());
		Load();
	}

	public UIElement View { get; }
	public bool IsDirty => _dirty;
	public bool CanSave => _saveForm is not null;
	public event Action? StateChanged;
	public event Action? AuthChanged;
	internal void SaveDraft() => Guard(() => _saveForm?.Invoke());

	/// <summary>收起挂在窗口浮层上的模型选择器等临时面板；表单重建或设置弹窗关闭时调用。</summary>
	internal void CloseTransientPanels()
	{
		_toolMenu?.CloseInstantly();
	}

	/// <summary>仅用于 <c>--ui-smoke config-form:&lt;kind&gt;</c>：摆出新增/编辑表单供截图。</summary>
	internal void OpenFormForSmoke(string kind)
	{
		switch (kind)
		{
			case "provider": EditProvider(null); break;
			case "model": AddModelForSmoke(); break;
			case "model-edit": EditExistingModelForSmoke(); break;
			case "mcp": EditMcp(null); break;
		}
	}

	private void AddModelForSmoke()
	{
		if (_root["providers"] is not JsonObject providers || providers.Count == 0)
		{
			EditProvider(null);
			return;
		}

		EditModel(providers.First().Key, null);
	}

	// 优先挑带推理的模型：截图要看档位开关的真实状态，而不是一律关闭的新增表单。
	private void EditExistingModelForSmoke()
	{
		if (_root["providers"] is JsonObject providers)
		{
			(string Name, int Index)? first = null;
			foreach (var (name, entry) in providers)
			{
				if (entry?["models"] is not JsonArray models)
				{
					continue;
				}

				for (var index = 0; index < models.Count; index++)
				{
					if (ConfigurationModels.Flag(models[index], "reasoning"))
					{
						EditModel(name, index);
						return;
					}

					first ??= (name, index);
				}
			}

			if (first is { } pick)
			{
				EditModel(pick.Name, pick.Index);
				return;
			}

			foreach (var (name, _) in providers)
			{
				EditModel(name, null);
				return;
			}
		}

		EditProvider(null);
	}

	/// <summary>仅用于 <c>--ui-smoke config-dirty</c>：只标脏，不写盘。</summary>
	internal void MarkDirtyForSmoke() => SetDirty(true);

	/// <summary>仅用于测试：直接摆出一次拉取结果，不经过网络。</summary>
	internal void ShowRemoteModelsForSmoke(string provider, IReadOnlyList<RemoteModelInfo> models, string? suggestedBaseUrl = null)
	{
		_remoteModelFetches[provider] = new RemoteModelFetch(
			models, ProviderBaseUrl(provider), ProviderApi(provider), _project, suggestedBaseUrl?.TrimEnd('/'));
		BuildProviders();
	}

	/// <summary>仅供 <c>--ui-smoke config-fetch</c>：把配置里的模型当成端点返回值摆出来，
	/// 聊天模型一律按 <c>["text"]</c> 报模态，重现「端点漏报图片输入」的界面。</summary>
	internal bool ShowRemoteFetchForSmoke()
	{
		if (_root["providers"] is not JsonObject providers)
		{
			return false;
		}

		foreach (var (name, entry) in providers)
		{
			var models = new List<RemoteModelInfo>();
			foreach (var node in entry?["models"] is JsonArray configured ? configured.OfType<JsonObject>() : [])
			{
				if (ConfigurationModels.Text(node, "id") is not { Length: > 0 } id)
				{
					continue;
				}

				var image = ConfigurationModels.Text(node, "type") == "image";
				models.Add(new RemoteModelInfo
				{
					Id = id,
					Name = ConfigurationModels.Text(node, "name") is { Length: > 0 } display ? display : null,
					Type = image ? ModelType.Image : null,
					Input = image ? ["text", "image"] : ["text"],
				});
			}

			if (models.Count == 0)
			{
				continue;
			}

			ShowRemoteModelsForSmoke(name, models);
			return true;
		}

		return false;
	}
	public void Discard() => Load();

	/// <summary>弹窗重开时重读磁盘；有未保存草稿时保持现状。</summary>
	internal void ReloadFromDisk()
	{
		if (_dirty) return;
		Load();
	}
	public void ApplyTheme() => AppStyles.ApplyTextColors((Element)View);

	public async Task<bool> OpenAsync(ConfigFile file, bool source = false)
	{
		if (_file == file && _source == source) return true;
		if (!await CanDiscardAsync()) return false;
		if (_file != file) _collapsedProviders.Clear();
		_file = file;
		_source = source;
		if (file == ConfigFile.Auth) _project = false;
		Load();
		return true;
	}

	public Task<bool> CanDiscardAsync() => _dirty
		? MessageBox.ConfirmAsync(Strings.ConfigDiscardNamed(
			SettingsSections.Title(SettingsSections.SectionOf(_file))))
		: Task.FromResult(true);

	private async Task SwitchScopeAsync(bool project)
	{
		if (!await CanDiscardAsync()) return;
		_collapsedProviders.Clear();
		_project = project && _file != ConfigFile.Auth;
		Load();
	}

	private async Task ReloadAsync()
	{
		if (await CanDiscardAsync()) Load();
	}

	private void SyncScope()
	{
		_syncing = true;
		_scope.SelectedIndex = _project ? 1 : 0;
		_scope.IsEnabled(_file != ConfigFile.Auth);
		_syncing = false;
	}

	private void Load()
	{
		Guard(() =>
		{
			_document = _store.Read(_file, _project);
			_root = _document.Error is null ? _document.Parse() : new JsonObject();
			_remoteModelFetches.Clear();
			_revealed = false;
			_path.Text(_document.Path);
			_path.HoverTip(_document.Path);
			_notice.Text(_document.Error ?? string.Empty);
			_notice.IsVisible(_document.Error is not null);
			SetDirty(false);
			SyncScope();
			Build(preserveScroll: false);
		});
	}

	private void Build(bool preserveScroll = true)
	{
		EndForm();
		// 新一次重建会让旧锚点失效，先取消尚未执行的恢复。
		_scrollRestoreGeneration++;
		_pendingScrollRestore = null;
		// 换文件/换范围要回到顶部；同页重建才保留阅读位置。
		var anchor = preserveScroll ? CaptureScrollAnchor() : null;
		CloseTransientPanels();
		CancelProbe();
		_batchProvider = null;
		_batchSelected.Clear();
		_sourceReveal = null;
		_saveForm = null;
		_showToolMenu = null;
		_toolMenu?.Dispose();
		_toolMenu = null;
		_body.Clear();
		if (!preserveScroll) _scroll.SetScrollOffsets(0, 0);
		// 切走认证页后释放整棵 42 行控件树与凭据快照，避免旧页面控件被 _authRows 长期持有。
		_authRows.Clear();
		_authStatuses = [];
		_authList = null;
		_authCount = null;
		_authHeader = null;
		_authEmpty = null;
		if (_source || _document?.Error is not null) { BuildSource(); return; }
		switch (_file)
		{
			case ConfigFile.Models: BuildProviders(anchor, captureAnchor: false); break;
			case ConfigFile.Auth: BuildAuth(); break;
			case ConfigFile.Settings: BuildAgentSettings(); break;
			case ConfigFile.Mcp: BuildMcp(); break;
		}
		StateChanged?.Invoke();
	}

	/// 记录视口顶部的稳定锚点：优先锚住顶部还在视口里的供应商卡片，
	/// 让拉取面板插入、列表增高时当前阅读位置不被推走。
	private ScrollAnchor? CaptureScrollAnchor()
	{
		if (_file != ConfigFile.Models || _providerAnchors.Count == 0) return null;
		var viewport = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : _scroll.Bounds.Height;
		if (viewport <= 0) return null;
		var offset = _scroll.VerticalOffset;
		var ordered = _providerAnchors
			.OrderBy(static item => item.Value.Bounds.Y)
			.ToArray();
		// 优先锚住第一个顶部还在视口里的卡片；上一张卡片只露出底边时，它不能代表用户在看什么。
		foreach (var pair in ordered)
		{
			var top = pair.Value.Bounds.Y;
			if (top >= -0.5 && top < viewport) return new ScrollAnchor(pair.Key, top, offset);
		}
		foreach (var pair in ordered)
		{
			var top = pair.Value.Bounds.Y;
			if (top + pair.Value.Bounds.Height > 0.5 && top < viewport) return new ScrollAnchor(pair.Key, top, offset);
		}
		// 视口里没有一张完整卡片顶部时，至少保留绝对偏移，不要跳回顶部。
		return new ScrollAnchor(string.Empty, 0, offset);
	}

	private void RestoreScrollAnchor(ScrollAnchor? anchor)
	{
		if (anchor is not { } value) return;

		void Apply()
		{
			SmoothScroll.For(_scroll).Stop();
			if (!_providerAnchors.TryGetValue(value.Provider, out var card))
			{
				// 供应商被删掉时没有卡片可锚，退回原来的绝对偏移，至少不要跳回顶部。
				_scroll.SetScrollOffsets(0, Math.Clamp(value.Offset, 0, VerticalMaximum()));
				return;
			}
			var viewportTop = card.Bounds.Y;
			// Bounds 是相对视口的，加上当前偏移换算成内容坐标，再减回锚点原来的视口位置。
			var contentTop = viewportTop + _scroll.VerticalOffset;
			var target = Math.Clamp(contentTop - value.ViewportY, 0, VerticalMaximum());
			_scroll.SetScrollOffsets(0, target);
		}

		if (Application.IsRunning && Application.Current.Dispatcher is { } dispatcher)
		{
			// 等布局完成再读新位置，否则拿到的是旧坐标。连续重建时只让最后一次恢复生效。
			var generation = ++_scrollRestoreGeneration;
			_pendingScrollRestore = Apply;
			dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
			{
				if (generation != _scrollRestoreGeneration) return;
				Apply();
				_pendingScrollRestore = null;
			});
			return;
		}

		_pendingScrollRestore = Apply;
		// 无窗口测试没有渲染循环：手动排版一次再写偏移。
		var width = _scroll.ViewportWidth > 0 ? _scroll.ViewportWidth : _scroll.Bounds.Width;
		if (width > 0)
		{
			_body.Measure(new Size(width, double.PositiveInfinity));
			_body.Arrange(new Rect(0, 0, width, Math.Max(_body.DesiredSize.Height, _scroll.ViewportHeight)));
		}
		Apply();
	}

	/// <summary>无窗口测试布局完成后重新应用待恢复的滚动锚点。</summary>
	internal void RestoreScrollAfterLayoutForSmoke() => _pendingScrollRestore?.Invoke();

	/// <summary>测试读取供应商卡片相对视口的位置。</summary>
	internal double ProviderTopForSmoke(string provider) =>
		_providerAnchors.TryGetValue(provider, out var card) ? card.Bounds.Y : double.NaN;

	private double VerticalMaximum()
	{
		// 应用内以滚动条范围为准；无窗口测试里滚动条还没量过，只能读内容高度。
		if (Application.IsRunning) return SmoothScroll.For(_scroll).MaxVerticalOffset;
		var viewport = _scroll.ViewportHeight > 0 ? _scroll.ViewportHeight : _scroll.Bounds.Height;
		return Math.Max(0, _body.DesiredSize.Height - viewport);
	}

	private void Save(JsonObject next, bool notify = true)
	{
		if (_document is null) return;
		_document = _store.Save(_document, next);
		_root = next;
		PruneRemoteModelFetches();
		SetDirty(false);
		Build();
		if (notify) Toasts.Success(View, Strings.ConfigSaved);
		_saved(_file);
	}

	/// 端点、协议或范围变了，上一份拉取结果就不能再拿来保存。
	private void PruneRemoteModelFetches()
	{
		foreach (var (name, fetch) in _remoteModelFetches.ToList())
		{
			if (_root["providers"]?[name] is not JsonObject)
			{
				_remoteModelFetches.Remove(name);
				continue;
			}

			var current = ProviderBaseUrl(name);
			if (fetch.Project != _project ||
				!string.Equals(fetch.Api, ProviderApi(name), StringComparison.Ordinal) ||
				!(string.Equals(current, fetch.BaseUrl, StringComparison.Ordinal) ||
					string.Equals(current, (fetch.SuggestedBaseUrl ?? fetch.BaseUrl).TrimEnd('/'), StringComparison.Ordinal)))
			{
				_remoteModelFetches.Remove(name);
			}
		}
	}

	/// 配置里省略的 api / baseUrl 按目录补全；优先使用未按凭据过滤的完整目录。
	private IReadOnlyList<Model> KnownCatalog() =>
		_catalog?.Invoke() is { Count: > 0 } catalog ? catalog : _models?.Invoke() ?? [];

	private Model? ResolvedModel(string provider)
	{
		foreach (var model in KnownCatalog())
		{
			if (string.Equals(model.Provider, provider, StringComparison.Ordinal)) return model;
		}

		return null;
	}

	private string ProviderApi(string provider)
	{
		var api = ConfigurationModels.Text(_root["providers"]?[provider], "api");
		return api.Length > 0 ? api : ResolvedModel(provider)?.Api ?? string.Empty;
	}

	private string ProviderBaseUrl(string provider)
	{
		var url = ConfigurationModels.Text(_root["providers"]?[provider], "baseUrl");
		if (url.Length == 0) url = ResolvedModel(provider)?.BaseUrl ?? string.Empty;
		return url.TrimEnd('/');
	}

	private void SetDirty(bool value)
	{
		// 表单每次键入都会调 SetDirty(true)：已经脏时不必再刷一次标题栏/导航点。
		if (_dirty == value) return;
		_dirty = value;
		_dirtyLabel.IsVisible(value);
		_dirtyLabel.Text(value ? Strings.ConfigDirty : string.Empty);
		// 源文件有草稿时不能收起来：开关直接禁用，用户不用先试一下再看到「不能隐藏」。
		if (_sourceReveal is { } reveal) reveal.IsEnabled(!value);
		StateChanged?.Invoke();
	}

	private bool CopyPath() => CopyFeedback.TryCopy(_document?.Path ?? _path.Text);

	private void Guard(Action action)
	{
		try { action(); }
		catch (ConfigurationConflictException) { Toasts.Error(View, Strings.ConfigConflict); }
		catch (ArgumentException ex) { Toasts.Error(View, ex.Message); }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			// Do not emit exceptions from JSON/credential operations: their messages can contain secrets.
			Toasts.Error(View, Strings.ConfigFailed);
		}
	}

	private void OpenFile() => Guard(() =>
	{
		if (_document is not null && File.Exists(_document.Path) && !Shell.OpenInEditor(_document.Path)) Toasts.Error(View, Strings.ConfigFailed);
	});

	private void BuildSource()
	{
		EndForm();
		_saveForm = null;
		var files = new[] { ConfigFile.Models, ConfigFile.Auth, ConfigFile.Settings, ConfigFile.Mcp, ConfigFile.Usage };
		var selector = new ComboBox().ItemsSource(ItemsView.Create(new[] { "models.json", "auth.json", "settings.json", "mcp.json", "usage-probes.json" }))
			.Width(200).SelectedIndex(Array.IndexOf(files, _file));
		var selecting = false;
		selector.SelectionChanged += _ =>
		{
			if (selecting) return;
			var selected = selector.SelectedIndex;
			selecting = true;
			selector.SelectedIndex = Array.IndexOf(files, _file);
			selecting = false;
			if (selected >= 0) _ = OpenAsync(files[selected], source: true);
		};

		var revealSwitch = new ToggleSwitch().IsChecked(_revealed)
			.HorizontalAlignment(HorizontalAlignment.Right)
			.VerticalAlignment(VerticalAlignment.Center)
			.IsEnabled(!_dirty)
			.HoverTip(Strings.ConfigShowSourceLockedHint);
		_sourceReveal = revealSwitch;
		Aprillz.MewUI.Automation.AutomationProperties.SetName(revealSwitch, Strings.ConfigShowSource);
		revealSwitch.OnCheckedChanged(value =>
		{
			// 有未保存草稿时只能保持显示：勾掉会把编辑内容一起藏起来，开关本身也要退回原位。
			if (_dirty)
			{
				revealSwitch.IsChecked = _revealed;
				return;
			}

			_revealed = value;
			_body.Clear();
			BuildSource();
		});
		var reveal = SettingsUi.Row(Strings.ConfigShowSource, Strings.ConfigShowSourceHint, revealSwitch);
		var header = SettingsUi.Rows([
			SettingsUi.Row(Strings.ConfigSourceFile, null, selector),
			reveal,
		]);

		UIElement content;
		if (!_revealed)
		{
			content = SettingsUi.Empty("lock", Strings.ConfigSourceHiddenTitle, Strings.ConfigSourceHiddenHint);
		}
		else
		{
			// JSON 编辑框嵌在平滑滚动的内容区里，又自带高 420 的上限：
			// 文本框再装平滑控制器会在嵌套里吞掉滚轮，用内建处理直接写偏移。
			var editor = new MultiLineTextBox().StyleName(AppStyles.TextInput).FontFamily(AppTheme.MonoFont)
				.FontSize(AppTheme.FontSizeCaption).Height(420).Text(_document?.Raw is { Length: > 0 } raw ? raw : "{}")
				.OnTextChanged(_ => SetDirty(true));
			content = new StackPanel().Spacing(AppTheme.Space2).Children(
				SettingsUi.Hint(Strings.ConfigSourceEditorHint),
				editor);
			_saveForm = () => Save(ConfigurationStore.ParseObject(editor.Text));
		}

		_body.Children(SettingsUi.Group("file-code", Strings.ConfigSourceContent,
			new StackPanel().Spacing(AppTheme.Space3).Children(header, content),
			description: Strings.ConfigSourceDescription));
		StateChanged?.Invoke();
	}

	private TextBox Input(string value = "") => new TextBox().Text(value).MinWidth(160).OnTextChanged(_ => SetDirty(true));
	private static TextBlock Label(string text) => new TextBlock().Text(text).FontSize(AppTheme.FontSizeCaption).PrimaryText();
	private static StackPanel Field(string title, UIElement input, double labelMaxWidth = 0) =>
		new StackPanel().Spacing(4).Children(SettingsUi.Field(title, input, labelMaxWidth));

	private static WrapPanel Fields(params UIElement[] fields) =>
		new WrapPanel().Spacing(AppTheme.Space4).Children(fields);
	private static TextBlock Hint(string text) => new TextBlock().Text(text)
		.FontSize(AppTheme.FontSizeMicro).MutedText().TextWrapping(TextWrapping.Wrap);

	/// 卡片内的分组小标题：同一张卡里把并发、运行预算和界面开关分开读。
	private static TextBlock SubLabel(string text) => new TextBlock().Text(text)
		.FontSize(AppTheme.FontSizeCaption).FontWeight(FontWeight.Medium).PrimaryText();
	/// 一枚工具 chip；<paramref name="disabled"/> 表示它被「扩展」里的内置开关挡下，
	/// 名字压暗并给出原因，× 仍可用（把已经失效的条目清掉）。
	private static UIElement ToolChip(string name, Action remove, bool disabled = false)
	{
		var label = new TextBlock().Text(name).FontSize(AppTheme.FontSizeMicro).FontFamily(AppTheme.MonoFont)
			.VerticalAlignment(VerticalAlignment.Center);
		if (disabled) label.FaintText(); else label.PrimaryText();

		var chip = new Border()
			.CornerRadius(AppTheme.RadiusSm).BorderThickness(1)
			.Padding(new Thickness(8, 1, 2, 1))
			.WithTheme((theme, border) =>
			{
				var palette = AppTheme.For(theme);
				border.Background = palette.CardBackgroundAlt;
				border.BorderBrush = disabled ? palette.Warning : palette.BorderSubtle;
			})
			.Child(new StackPanel().Orientation(Orientation.Horizontal).Spacing(2)
				.VerticalAlignment(VerticalAlignment.Center).Children(
					label,
					AppIcons.Button("x", Strings.ConfigRemoveTool(name), remove, size: 10)));
		return chip;
	}


	private static Element FormCard(string title, string hint, params UIElement[] fields) =>
		FormCard(null, title, hint, fields);

	/// 带图标的表单卡：设置页的每张卡先给一个可扫的图标，标题与说明再往下读。
	private static Element FormCard(string? icon, string title, string hint, params UIElement[] fields)
	{
		return SettingsUi.Group(icon ?? "settings", title,
			new StackPanel().Spacing(AppTheme.Space3).Children(fields),
			description: hint);
	}

	private async Task DeleteAsync(string title, Action mutation)
	{
		if (await MessageBox.ConfirmAsync(Strings.ConfigDelete(title))) Guard(mutation);
	}

	private async Task ExportAsync()
	{
		try
		{
			var path = await FileDialog.SaveFileAsync(new SaveFileDialogOptions { Title = Strings.ConfigExport, FileName = "models.json", DefaultExtension = "json" });
			if (path is not null) File.WriteAllText(path, ConfigurationModels.Export(_root));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Toasts.Error(View, Strings.ConfigFailed); }
	}

	private async Task ImportAsync()
	{
		try
		{
			if (!await CanDiscardAsync()) return;
			var document = _document;
			var path = await FileDialog.OpenFileAsync(new OpenFileDialogOptions { Title = Strings.ConfigImport, Filters = [new FileFilter("JSON", "*.json")] });
			if (path is null || document is null || !ReferenceEquals(document, _document)) return;
			if (new FileInfo(path).Length > ConfigurationStore.MaxBytes) { Toasts.Error(View, Strings.ConfigTooLarge); return; }
			var imported = ConfigurationStore.ParseObject(File.ReadAllText(path));
			if (imported["providers"] is not JsonObject additions) throw new ArgumentException(Strings.ConfigProvidersRequired);
			var next = _root.DeepClone().AsObject();
			var providers = next["providers"] as JsonObject ?? new JsonObject();
			if (next["providers"] is null) next["providers"] = providers;
			// A transfer is an unsaved draft. Existing names must be resolved explicitly, never overwritten.
			foreach (var (name, provider) in additions)
			{
				if (providers.ContainsKey(name)) throw new ArgumentException(Strings.ConfigNameExists);
				providers[name] = provider?.DeepClone();
			}
			_root = next;
			SetDirty(true);
			BuildProviders();
		}
		catch (ArgumentException ex) { Toasts.Error(View, ex.Message); }
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { Toasts.Error(View, Strings.ConfigFailed); }
	}
}

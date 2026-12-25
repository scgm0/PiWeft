using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.Ai;
using PiWeft.CodingAgent;

namespace PiWeft.Desktop;

/// <summary>设置 → 运行 → 网络代理。三态策略写入全局 settings.json，保存后立即应用到后续 HTTP 请求。</summary>
internal sealed class NetworkSection
{
	/// <summary>代理模式：跟随系统 / 自定义 / 强制直连，顺序与下拉项一致。</summary>
	internal enum NetworkProxyMode
	{
		System = 0,
		Custom = 1,
		Direct = 2,
	}

	private readonly Func<string> _agentDir;
	private readonly Action _saved;
	private readonly Action<string, ToastKind> _toast;
	private readonly Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>> _probe;
	private readonly Func<string?, string?, bool, string?> _applyProxy;
	private readonly StackPanel _body = new();
	private readonly ComboBox _modePicker;
	private readonly TextBox _proxyInput;
	private readonly TextBox _bypassInput;
	private readonly TextBlock _status;
	private readonly Button _saveButton;
	private readonly Button _testButton;
	private readonly Button _clearButton;
	private CancellationTokenSource? _probeCts;
	private int _probeGeneration;
	private NetworkProxyMode _mode;
	private Task _work = Task.CompletedTask;

	public NetworkSection(
		Func<string> agentDir,
		Action saved,
		Action<string, ToastKind> toast,
		Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>>? probe = null,
		Func<string?, string?, bool, string?>? applyProxy = null)
	{
		_agentDir = agentDir;
		_saved = saved;
		_toast = toast;
		_probe = probe ?? (static (url, bypass, token) => HttpProxyProbe.TestAsync(url, bypass, cancellationToken: token));
		_applyProxy = applyProxy ?? (static (url, bypass, direct) => PiEnvironment.ApplyHttpProxy(url, bypass, direct));

		_modePicker = new ComboBox()
			.ItemsSource(ItemsView.Create(new[]
			{
				Strings.SettingsNetworkProxyModeSystem,
				Strings.SettingsNetworkProxyModeCustom,
				Strings.SettingsNetworkProxyModeDirect,
			}))
			.Width(SettingsUi.ControlWidth);
		AutomationProperties.SetName(_modePicker, Strings.SettingsNetworkProxyMode);
		_modePicker.SelectionChanged += _ => OnModeChanged();

		_proxyInput = new TextBox().PrimarySelection()
			.StyleName(AppStyles.TextInputLine)
			.Height(AppTheme.ControlHeightMd)
			.Placeholder(Strings.SettingsNetworkProxyUrlPlaceholder)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.OnKeyDown(OnInputKeyDown);
		AutomationProperties.SetName(_proxyInput, Strings.SettingsNetworkProxyUrl);

		_bypassInput = new TextBox().PrimarySelection()
			.StyleName(AppStyles.TextInputLine)
			.Height(AppTheme.ControlHeightMd)
			.Placeholder(Strings.SettingsNetworkProxyBypassPlaceholder)
			.HorizontalAlignment(HorizontalAlignment.Stretch)
			.OnKeyDown(OnInputKeyDown);
		AutomationProperties.SetName(_bypassInput, Strings.SettingsNetworkProxyBypass);

		_status = new TextBlock().FontSize(AppTheme.FontSizeCaption)
			.TextWrapping(TextWrapping.Wrap).IsVisible(false);

		_saveButton = AppIcons.PrimaryButton("check", Strings.SettingsNetworkProxySave, Save);
		AutomationProperties.SetName(_saveButton, Strings.SettingsNetworkProxySave);
		_testButton = AppIcons.TextButton("activity", Strings.SettingsNetworkProxyTest, () => _ = RunProbeAsync());
		AutomationProperties.SetName(_testButton, Strings.SettingsNetworkProxyTest);
		_clearButton = AppIcons.TextButton("trash", Strings.SettingsNetworkProxyClear, Clear);
		AutomationProperties.SetName(_clearButton, Strings.SettingsNetworkProxyClear);

		var actions = new StackPanel().Orientation(Orientation.Horizontal)
			.Spacing(AppTheme.Space2).VerticalAlignment(VerticalAlignment.Center)
			.Children(_saveButton, _testButton, _clearButton);

		_body.Spacing(AppTheme.Space3);
		_body.Children(
			SettingsUi.Group(
				"globe",
				Strings.SettingsNetworkProxyGroup,
				new StackPanel().Spacing(AppTheme.Space2).Children(
					SettingsUi.Rows(
					[
						SettingsUi.Row(Strings.SettingsNetworkProxyMode, Strings.SettingsNetworkProxyModeHint, _modePicker),
						SettingsUi.Row(Strings.SettingsNetworkProxyUrl, Strings.SettingsNetworkProxyUrlHint, _proxyInput, stacked: true),
						SettingsUi.Row(Strings.SettingsNetworkProxyBypass, Strings.SettingsNetworkProxyBypassHint, _bypassInput, stacked: true),
					]),
					_status,
					actions),
				Strings.SettingsNetworkProxyHint),
			new TextBlock().Text(Strings.SettingsNetworkProxyGlobalOnly)
				.FontSize(AppTheme.FontSizeMicro).FaintText().TextWrapping(TextWrapping.Wrap));
		Reload();
	}

	public UIElement View => _body;

	/// <summary>搜索锚点：代理模式选择器。</summary>
	internal FrameworkElement ModeAnchor => _modePicker;

	/// <summary>搜索锚点：代理地址输入框。</summary>
	internal FrameworkElement ProxyAnchor => _proxyInput;

	/// <summary>搜索锚点：绕过地址输入框。</summary>
	internal FrameworkElement BypassAnchor => _bypassInput;

	/// <summary>测试用：当前进行中的工作（测试连接）。</summary>
	internal Task WorkForTest => _work;

	/// <summary>测试用：当前界面呈现的代理模式。</summary>
	internal NetworkProxyMode ModeForTest => _mode;

	/// <summary>重读全局设置，清掉上一次的测试状态。</summary>
	public void Reload()
	{
		CancelProbe();
		var (proxy, bypass, direct) = NetworkProxySettingsWriter.Load(_agentDir());
		_mode = direct
			? NetworkProxyMode.Direct
			: !string.IsNullOrWhiteSpace(proxy)
				? NetworkProxyMode.Custom
				: NetworkProxyMode.System;
		var modeIndex = (int)_mode;
		if (_modePicker.SelectedIndex != modeIndex)
		{
			_modePicker.SelectedIndex = modeIndex;
		}

		_proxyInput.Text = proxy ?? string.Empty;
		_bypassInput.Text = _mode == NetworkProxyMode.System ? string.Empty : bypass ?? string.Empty;
		Status(string.Empty, null);
		UpdateControlStates();
	}

	private void OnInputKeyDown(KeyEventArgs key)
	{
		if (key.Key != Key.Enter)
		{
			return;
		}

		key.Handled = true;
		Save();
	}

	private void OnModeChanged()
	{
		var index = _modePicker.SelectedIndex;
		if (index < 0)
		{
			return;
		}

		var mode = (NetworkProxyMode)Math.Min(index, (int)NetworkProxyMode.Direct);
		if (mode == _mode)
		{
			return;
		}

		_mode = mode;
		CancelProbe();
		Status(string.Empty, null);
		UpdateControlStates();
	}

	private void UpdateControlStates()
	{
		var custom = _mode == NetworkProxyMode.Custom;
		_proxyInput.IsEnabled(custom);
		_bypassInput.IsEnabled(custom);
		_testButton.IsEnabled(custom && _probeCts is null);
	}

	private void Save()
	{
		CancelProbe();
		var rawProxy = _proxyInput.Text?.Trim() ?? string.Empty;
		var rawBypass = _bypassInput.Text?.Trim() ?? string.Empty;
		string? proxy = null;
		string? bypass = null;
		var direct = false;
		switch (_mode)
		{
			case NetworkProxyMode.System:
				break;
			case NetworkProxyMode.Direct:
				direct = true;
				// 保留合法地址，切回自定义时不用重填；非法草稿不落盘，避免日后切回自定义时再被拦截。
				proxy = rawProxy.Length > 0 && HttpProxyRules.TryParse(rawProxy, out var directEndpoint, out _)
					? directEndpoint!.CanonicalUrl
					: null;
				bypass = HttpProxyRules.NormalizeBypass(rawBypass);
				break;
			case NetworkProxyMode.Custom:
				if (rawProxy.Length == 0)
				{
					var missing = Strings.SettingsNetworkProxyUrlRequired;
					Status(missing, AppStyles.RoleError);
					_toast(missing, ToastKind.Error);
					return;
				}

				if (!HttpProxyRules.TryParse(rawProxy, out var endpoint, out var parseError))
				{
					var message = Strings.SettingsNetworkProxyParseMessage(parseError);
					Status(message, AppStyles.RoleError);
					_toast(message, ToastKind.Error);
					return;
				}

				proxy = endpoint!.CanonicalUrl;
				bypass = HttpProxyRules.NormalizeBypass(rawBypass);
				break;
		}

		if (!NetworkProxySettingsWriter.TrySave(_agentDir(), proxy, bypass, direct, out var error))
		{
			var message = Strings.SettingsNetworkProxySaveFailed + error;
			Status(message, AppStyles.RoleError);
			_toast(message, ToastKind.Error);
			return;
		}

		if (_mode == NetworkProxyMode.System)
		{
			_proxyInput.Text = string.Empty;
			_bypassInput.Text = string.Empty;
		}
		else
		{
			_proxyInput.Text = proxy ?? string.Empty;
			_bypassInput.Text = bypass ?? string.Empty;
		}

		// 强制直连时地址与绕过列表不参与路由，统一以空值应用策略。
		var warning = _applyProxy(direct ? null : proxy, direct ? null : bypass, direct);
		if (warning is not null)
		{
			Status(warning, AppStyles.RoleError);
			_toast(warning, ToastKind.Error);
		}
		else
		{
			var message = _mode switch
			{
				NetworkProxyMode.Direct => Strings.SettingsNetworkProxyDirectSaved,
				NetworkProxyMode.System => Strings.SettingsNetworkProxySystemSaved,
				_ => Strings.SettingsNetworkProxySaved,
			};
			Status(message, AppStyles.RoleSuccess);
			_toast(message, ToastKind.Success);
		}

		_saved();
	}

	private void Clear()
	{
		CancelProbe();
		if (!NetworkProxySettingsWriter.TryClear(_agentDir(), out var error))
		{
			var message = Strings.SettingsNetworkProxySaveFailed + error;
			Status(message, AppStyles.RoleError);
			_toast(message, ToastKind.Error);
			return;
		}

		_mode = NetworkProxyMode.System;
		if (_modePicker.SelectedIndex != (int)NetworkProxyMode.System)
		{
			_modePicker.SelectedIndex = (int)NetworkProxyMode.System;
		}

		_proxyInput.Text = string.Empty;
		_bypassInput.Text = string.Empty;
		UpdateControlStates();
		var warning = _applyProxy(null, null, false);
		if (warning is not null)
		{
			Status(warning, AppStyles.RoleError);
			_toast(warning, ToastKind.Error);
		}
		else
		{
			Status(Strings.SettingsNetworkProxyCleared, AppStyles.RoleSuccess);
			_toast(Strings.SettingsNetworkProxyCleared, ToastKind.Success);
		}

		_saved();
	}

	private Task RunProbeAsync()
	{
		if (_mode != NetworkProxyMode.Custom)
		{
			return _work;
		}

		var generation = ++_probeGeneration;
		CancelProbeOnly();
		var cts = new CancellationTokenSource();
		_probeCts = cts;
		UpdateControlStates();
		Status(Strings.SettingsNetworkProxyTesting, AppStyles.RoleMuted);
		var proxy = _proxyInput.Text;
		var bypass = _bypassInput.Text;
		_work = RunProbeCoreAsync(generation, cts, proxy, bypass);
		return _work;
	}

	private async Task RunProbeCoreAsync(int generation, CancellationTokenSource cts, string? proxy, string? bypass)
	{
		HttpProxyProbeResult result;
		try
		{
			result = await _probe(proxy, bypass, cts.Token).ConfigureAwait(true);
		}
		catch (OperationCanceledException) when (cts.IsCancellationRequested)
		{
			return;
		}
		catch (Exception)
		{
			result = new HttpProxyProbeResult(false, false, null, TimeSpan.Zero, HttpProxyProbeFailure.RequestFailed);
		}
		finally
		{
			// CTS 只在探针任务完全结束后释放，避免取消回调仍在使用 token 时被提前 Dispose。
			cts.Dispose();
		}

		if (generation != _probeGeneration || !ReferenceEquals(_probeCts, cts))
		{
			return;
		}

		_probeCts = null;
		UpdateControlStates();
		var message = Strings.SettingsNetworkProxyProbeMessage(result);
		Status(message, result.Success ? AppStyles.RoleSuccess : AppStyles.RoleError);
	}

	private void CancelProbe()
	{
		_probeGeneration++;
		CancelProbeOnly();
		UpdateControlStates();
	}

	private void CancelProbeOnly()
	{
		var cts = _probeCts;
		_probeCts = null;
		cts?.Cancel();
	}

	private void Status(string message, string? role)
	{
		_status.Text(message);
		_status.IsVisible(message.Length > 0);
		if (message.Length > 0)
		{
			_status.Role(role ?? AppStyles.RoleMuted);
		}
	}
}

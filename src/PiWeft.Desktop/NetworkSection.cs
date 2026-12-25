using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Input;
using PiWeft.Ai;
using PiWeft.CodingAgent;

namespace PiWeft.Desktop;

/// <summary>设置 → 运行 → 网络代理。改动写入全局 settings.json，保存后立即应用到后续 HTTP 请求。</summary>
internal sealed class NetworkSection
{
	private readonly Func<string> _agentDir;
	private readonly Action _saved;
	private readonly Action<string, ToastKind> _toast;
	private readonly Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>> _probe;
	private readonly Func<string?, string?, string?> _applyProxy;
	private readonly StackPanel _body = new();
	private readonly TextBox _proxyInput;
	private readonly TextBox _bypassInput;
	private readonly TextBlock _status;
	private readonly Button _saveButton;
	private readonly Button _testButton;
	private readonly Button _clearButton;
	private CancellationTokenSource? _probeCts;
	private int _probeGeneration;
	private Task _work = Task.CompletedTask;

	public NetworkSection(
		Func<string> agentDir,
		Action saved,
		Action<string, ToastKind> toast,
		Func<string?, string?, CancellationToken, Task<HttpProxyProbeResult>>? probe = null,
		Func<string?, string?, string?>? applyProxy = null)
	{
		_agentDir = agentDir;
		_saved = saved;
		_toast = toast;
		_probe = probe ?? (static (url, bypass, token) => HttpProxyProbe.TestAsync(url, bypass, cancellationToken: token));
		_applyProxy = applyProxy ?? PiEnvironment.ApplyHttpProxy;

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

	/// <summary>搜索锚点：代理地址输入框。</summary>
	internal FrameworkElement ProxyAnchor => _proxyInput;

	/// <summary>搜索锚点：绕过地址输入框。</summary>
	internal FrameworkElement BypassAnchor => _bypassInput;

	/// <summary>测试用：当前进行中的工作（测试连接）。</summary>
	internal Task WorkForTest => _work;

	/// <summary>重读全局设置，清掉上一次的测试状态。</summary>
	public void Reload()
	{
		CancelProbe();
		var (proxy, bypass) = NetworkProxySettingsWriter.Load(_agentDir());
		_proxyInput.Text = proxy ?? string.Empty;
		_bypassInput.Text = bypass ?? string.Empty;
		Status(string.Empty, null);
		_testButton.IsEnabled(true);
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

	private void Save()
	{
		var rawProxy = _proxyInput.Text?.Trim() ?? string.Empty;
		var rawBypass = _bypassInput.Text?.Trim() ?? string.Empty;
		string? proxy = null;
		if (rawProxy.Length > 0)
		{
			if (!HttpProxyRules.TryParse(rawProxy, out var endpoint, out var parseError))
			{
				var message = Strings.SettingsNetworkProxyParseMessage(parseError);
				Status(message, AppStyles.RoleError);
				_toast(message, ToastKind.Error);
				return;
			}

			proxy = endpoint!.CanonicalUrl;
		}

		var bypass = HttpProxyRules.NormalizeBypass(rawBypass);
		if (!NetworkProxySettingsWriter.TrySave(_agentDir(), proxy, bypass, out var error))
		{
			var message = Strings.SettingsNetworkProxySaveFailed + error;
			Status(message, AppStyles.RoleError);
			_toast(message, ToastKind.Error);
			return;
		}

		CancelProbe();
		_proxyInput.Text = proxy ?? string.Empty;
		_bypassInput.Text = bypass ?? string.Empty;
		var warning = _applyProxy(proxy, bypass);
		if (warning is not null)
		{
			Status(warning, AppStyles.RoleError);
			_toast(warning, ToastKind.Error);
		}
		else
		{
			Status(Strings.SettingsNetworkProxySaved, AppStyles.RoleSuccess);
			_toast(Strings.SettingsNetworkProxySaved, ToastKind.Success);
		}

		_saved();
	}

	private void Clear()
	{
		if (!NetworkProxySettingsWriter.TryClear(_agentDir(), out var error))
		{
			var message = Strings.SettingsNetworkProxySaveFailed + error;
			Status(message, AppStyles.RoleError);
			_toast(message, ToastKind.Error);
			return;
		}

		CancelProbe();
		_proxyInput.Text = string.Empty;
		_bypassInput.Text = string.Empty;
		var warning = _applyProxy(null, null);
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
		var generation = ++_probeGeneration;
		CancelProbeOnly();
		var cts = new CancellationTokenSource();
		_probeCts = cts;
		_testButton.IsEnabled(false);
		Status(Strings.SettingsNetworkProxyTesting, AppStyles.RoleMuted);
		var proxy = _proxyInput.Text;
		var bypass = _bypassInput.Text;
		_work = RunProbeCoreAsync(generation, proxy, bypass, cts.Token);
		return _work;
	}

	private async Task RunProbeCoreAsync(int generation, string? proxy, string? bypass, CancellationToken cancellationToken)
	{
		HttpProxyProbeResult result;
		try
		{
			result = await _probe(proxy, bypass, cancellationToken).ConfigureAwait(true);
		}
		catch (OperationCanceledException)
		{
			return;
		}
		catch (Exception)
		{
			result = new HttpProxyProbeResult(false, false, null, TimeSpan.Zero, HttpProxyProbeFailure.RequestFailed);
		}

		if (generation != _probeGeneration)
		{
			return;
		}

		_probeCts?.Dispose();
		_probeCts = null;
		_testButton.IsEnabled(true);
		var message = Strings.SettingsNetworkProxyProbeMessage(result);
		Status(message, result.Success ? AppStyles.RoleSuccess : AppStyles.RoleError);
	}

	private void CancelProbe()
	{
		_probeGeneration++;
		CancelProbeOnly();
		_testButton.IsEnabled(true);
	}

	private void CancelProbeOnly()
	{
		_probeCts?.Cancel();
		_probeCts?.Dispose();
		_probeCts = null;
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

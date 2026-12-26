using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Automation;
using Aprillz.MewUI.Controls;

namespace PiWeft.Desktop;

/// 复制按钮的原地反馈：成功把图标换成对勾并保持 1.6 秒，不弹成功提示；
/// 剪贴板不可用仍走错误提示。图标槽尺寸不变，按钮不抖动。
internal static class CopyFeedback
{
	private const int HoldMs = 1600;
	private static readonly ConditionalWeakTable<Button, State> States = new();
	internal static Func<string, bool>? CopyOverrideForTest { get; set; }

	public static bool TryCopy(string text)
	{
		if (CopyOverrideForTest is { } copy) return copy(text);
		var clipboard = Application.IsRunning ? Application.Current.PlatformServices.Clipboard : null;
		return clipboard?.TrySetText(text) == true;
	}

	/// 图标复制按钮。copy 返回 true 成功、false 失败、null 表示本次无需反馈。
	public static Button Button(string tooltip, Func<bool?> copy, double size = AppIcons.Size, Color? tint = null)
	{
		Button? button = null;
		button = AppIcons.Button("copy", tooltip, () => Trigger(button!, tooltip, "copy", role: null, copy), tint: tint, size: size);
		return button;
	}

	/// 图标加文字复制按钮，保持 AppIcons.TextButton 的字形与间距。
	public static Button TextButton(string text, Func<bool?> copy)
	{
		var image = AppIcons.Icon("copy", AppStyles.RoleSubtle, 14);
		Button? button = null;
		button = new Button().Ghost()
			.Content(new StackPanel().Orientation(Orientation.Horizontal)
				.VerticalAlignment(VerticalAlignment.Center).Spacing(6)
				.Children(image, new TextBlock().Text(text).FontSize(AppTheme.FontSizeControl).PrimaryText()
					.VerticalAlignment(VerticalAlignment.Center)))
			.OnClick(() => Trigger(button!, text, "copy", AppStyles.RoleSubtle, copy, image));
		AutomationProperties.SetName(button, text);
		return button;
	}

	internal static bool ShowsCopied(Button button) =>
		States.TryGetValue(button, out var state) && state.Copied;

	/// 测试用：无应用循环时定时器不会触发，需要手动复位。
	internal static void ResetForTest(Button button)
	{
		if (States.TryGetValue(button, out var state))
		{
			state.Timer?.Stop();
			state.Restore();
		}
	}

	private static void Trigger(Button button, string tooltip, string icon, string? role, Func<bool?> copy, Image? imageOverride = null)
	{
		var result = copy();
		if (result is null) return;
		if (result == false)
		{
			Toasts.Error(button, Strings.ClipboardUnavailable);
			return;
		}

		var image = imageOverride ?? button.Content as Image;
		if (image is null) return;
		if (!States.TryGetValue(button, out var state))
		{
			state = new State(button);
			States.Add(button, state);
		}

		state.Image = image;
		state.Icon = icon;
		state.Role = role;
		state.Tooltip = tooltip;
		state.Copied = true;
		AppIcons.SetIcon(image, "check", AppStyles.RoleSuccess);
		AutomationProperties.SetName(button, Strings.Copied);
		if (Application.IsRunning)
		{
			state.Timer ??= CreateTimer(state);
			state.Timer.Stop();
			state.Timer.Start();
		}
	}

	private static DispatcherTimer CreateTimer(State state)
	{
		var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(HoldMs));
		timer.Tick += () =>
		{
			timer.Stop();
			state.Restore();
		};
		return timer;
	}

	private sealed class State
	{
		private readonly Button _owner;
		public Image? Image;
		public string Icon = "copy";
		public string? Role;
		public string Tooltip = string.Empty;
		public bool Copied;
		public DispatcherTimer? Timer;

		public State(Button owner)
		{
			_owner = owner;
			// 行回收/窗口关闭把按钮从视觉树摘下时停表并复位，别到点再改已释放控件。
			_owner.VisualRootChanged += OnVisualRootChanged;
		}

		private void OnVisualRootChanged(Element? oldRoot, Element? newRoot)
		{
			if (newRoot is not null) return;
			Timer?.Stop();
			if (Copied) Restore();
		}

		public void Restore()
		{
			Copied = false;
			if (Image is { } image) AppIcons.SetIcon(image, Icon, Role, preserveRole: false);
			AutomationProperties.SetName(_owner, Tooltip);
		}
	}
}

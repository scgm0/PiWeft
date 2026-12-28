using Aprillz.MewUI;
using Aprillz.MewUI.Platform;

namespace PiWeft.Desktop;

/// Markdown 正文与终端屏幕不是 MewUI 文本框，选中不经过框架的 PRIMARY 发布；这里把它们接到平台服务。
/// TextBox / MultiLineTextBox 的选中发布与中键粘贴由 MewUI 自己处理。
internal static class PrimarySelectionText
{
	// 旧 Linux 实现的上限：巨型选区不整段复制进 X11 selection owner。
	internal const int MaxCharacters = 4 * 1024 * 1024;

	// 测试可替换；生产为 null，走平台服务。
	internal static IClipboardService? Service { get; set; }

	private static IClipboardService? Source =>
		Service ?? (Application.IsRunning ? Application.Current.PlatformServices.PrimarySelection : null);

	internal static void Publish(string? text)
	{
		if (string.IsNullOrEmpty(text) || text.Length > MaxCharacters)
		{
			return;
		}

		Source?.TrySetText(text);
	}

	internal static async Task<string?> ReadAsync(CancellationToken cancellationToken = default)
	{
		if (Source is not { } source)
		{
			return null;
		}

		try
		{
			return await source.GetTextAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			return null;
		}
	}
}

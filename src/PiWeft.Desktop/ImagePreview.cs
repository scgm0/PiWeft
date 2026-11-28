using System.Runtime.CompilerServices;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;

namespace PiWeft.Desktop;

internal sealed record PreviewPayload(ChatImage Image);

internal static class ChatImages
{
	private sealed class CachedSource
	{
		private WeakReference<ImageSource>? _source;
		private bool _failed;

		/// 解不了的数据也记下来：反复重试只会让同一份坏图在渲染路径上每帧抛一次。
		public ImageSource? Get(string data)
		{
			if (_source?.TryGetTarget(out var source) == true) return source;
			if (_failed) return null;

			try
			{
				return Load(Convert.FromBase64String(data));
			}
			catch (FormatException)
			{
				_failed = true;
				return null;
			}
		}

		public ImageSource? Get(byte[] data) => _source?.TryGetTarget(out var cached) == true ? cached : Load(data);

		/// 字节来源走字节，字符串来源按原文解码；解不开时标记失败，不再每帧重试。
		public ImageSource? Get(ImageContent image) =>
			image.TryGetByteArray(out var bytes) ? Get(bytes) : Get(image.Data);

		private ImageSource? Load(byte[] data)
		{
			if (_source?.TryGetTarget(out var source) == true) return source;
			if (_failed) return null;

			try
			{
				if (!PngCompat.TryPrepare(data, out var prepared))
				{
					_failed = true;
					return null;
				}

				source = ImageSource.FromBytes(prepared);
				_source = new WeakReference<ImageSource>(source);
				return source;
			}
			catch (ArgumentException)
			{
				_failed = true;
				return null;
			}
		}
	}

	// 键是会话块（跨投影稳定），值只持弱引用：行回收后位图跟着回收。
	private static readonly ConditionalWeakTable<ImageContent, CachedSource> ContentSources = new();
	private static readonly ConditionalWeakTable<ChatImage, CachedSource> Sources = new();
	private static readonly ConditionalWeakTable<string, CachedSource> StringSources = new();

	private static readonly ConditionalWeakTable<ImageSource, PreviewPayload> Payloads = new();

	internal static ImageSource? Source(string data) => StringSources.GetOrCreateValue(data).Get(data);

	internal static ImageSource? Source(ChatImage image)
	{
		var source = image.Origin is { } origin
			? ContentSources.GetOrCreateValue(origin).Get(origin)
			: image.Bytes is { } bytes
				? Sources.GetOrCreateValue(image).Get(bytes)
				: StringSources.GetOrCreateValue(image.Data).Get(image.Data);
		if (source is null) return null;
		Payloads.AddOrUpdate(source, new PreviewPayload(image));
		return source;
	}

	internal static PreviewPayload? PayloadOf(ImageSource source) =>
		Payloads.TryGetValue(source, out var payload) ? payload : null;

	public static UIElement Create(ChatImage image, Action<ImageSource>? preview = null)
	{
		if (Source(image) is not { } source) return Broken();

		var thumbnail = new Image().Source(source).MaxWidth(AppTheme.MessageMaxWidth).MaxHeight(360);
		return preview is null ? thumbnail : new Button().Ghost().Padding(0).Cursor(CursorType.Hand)
			.HorizontalAlignment(HorizontalAlignment.Left).MaxWidth(AppTheme.MessageMaxWidth)
			.Content(thumbnail).HoverTip(Strings.ImagePreviewOpen).OnClick(() => preview(source));
	}

	/// 用户消息的紧凑缩略图（PiDeck 同款 64–88 DIP 方块）：历史里的大图不再把整条气泡撑满，
	/// 点击仍打开全尺寸预览。图片按 UniformToFill 居中裁切，透明底用内嵌表面托住。
	public static UIElement CreateThumbnail(ChatImage image, Action<ImageSource>? preview = null, double size = 88)
	{
		if (Source(image) is not { } source) return Broken();

		var frame = new Border()
			.Width(size).Height(size)
			.CornerRadius(AppTheme.RadiusSm)
			.ClipToBounds(true)
			.WithTheme((theme, border) => border.Background = AppTheme.For(theme).CardBackgroundAlt)
			.Child(new Image().Source(source).StretchMode(Stretch.UniformToFill));

		return preview is null ? frame : new Button().Ghost().Padding(0).CornerRadius(AppTheme.RadiusSm)
			.Cursor(CursorType.Hand).Content(frame).HoverTip(Strings.ImagePreviewOpen)
			.OnClick(() => preview(source));
	}

	private static TextBlock Broken() =>
		new TextBlock().Text(Strings.BrokenImage).FontSize(AppTheme.FontSizeCaption).Foreground(AppTheme.Error);
}

internal sealed class ImagePreview
{
	private readonly Image _image = new();
	private readonly Border _frame;
	private readonly Button _close;
	private readonly Button _copy;
	private readonly StackPanel _actions;
	private Window? _window;
	private UIElement? _returnFocus;
	private PreviewPayload? _payload;
	private readonly OverlayFade _fade;

	public ImagePreview()
	{
		// 预览遮罩始终是深色：按钮用代码表面的浅色前景与低透明度白色悬停，
		// 不能用浅色主题的 Ghost 前景/底色，否则按钮会消失在遮罩里。
		// 遮罩永远是深色，所以这里取深色配色的前景，不跟着浅色主题变暗。
		_close = AppIcons.Button("x", Strings.ImagePreviewClose, Hide, tint: AppPalette.Dark.CodeText)
			.StyleName(AppStyles.CodeButton).Padding(Thickness.Zero);
		_copy = AppIcons.Button("copy", Strings.CopyImage, CopyImage, tint: AppPalette.Dark.CodeText)
			.StyleName(AppStyles.CodeButton).Padding(Thickness.Zero);
		_actions = new StackPanel().Orientation(Orientation.Horizontal).Spacing(AppTheme.Space2)
			.HorizontalAlignment(HorizontalAlignment.Right).VerticalAlignment(VerticalAlignment.Top)
			.Margin(new Thickness(AppTheme.Space3)).Children(_copy, _close);
		// 图片边缘与遮罩同为深色时看不出边界，透明 PNG 也分不清图片到哪为止，所以给图片本身一圈细线。
		// 线色跟按钮一样取深色配色的浅色前景：遮罩始终是 0xE0 黑，不随主题换色。
		_frame = new Border().BorderThickness(1).BorderBrush(AppPalette.Dark.CodeText.WithAlpha(0x40))
			.Margin(new Thickness(48)).HorizontalAlignment(HorizontalAlignment.Center)
			.VerticalAlignment(VerticalAlignment.Center)
			.Child(_image.OnMouseDown(args => args.Handled = true));
		View = new Grid().IsVisible(false).Children(
			OverlayScrim.Create(Hide, ScrimStrength.Heavy),
			_frame,
			_actions)
			.OnKeyDown(key => { if (key.Key == Key.Escape) { key.Handled = true; Hide(); } });
		_fade = new OverlayFade((FrameworkElement)View);
	}

	public UIElement View { get; }
	public bool IsOpen => View.IsVisible;

	public Action<string, bool>? Status { get; set; }

	public void Show(UIElement owner, ImageSource source)
	{
		if (owner.FindVisualRoot() is not Window window) return;
		if (_window is not null && !ReferenceEquals(_window, window)) { _fade.Cancel(); CloseNow(); }
		if (IsOpen)
		{
			if (_fade.IsClosing) _fade.Reopen();
			_image.Source(source);
			_payload = ChatImages.PayloadOf(source);
			_copy.IsVisible(_payload is not null);
			_close.Focus();
			return;
		}

		_window = window;
		_image.Source(source);
		_payload = ChatImages.PayloadOf(source);
		// 没有原始编码数据（例如外部传入的图片源）时不给一个注定失败的按钮。
		_copy.IsVisible(_payload is not null);
		TransientOverlay.Open(window, View, Hide);
		if (!IsOpen) _returnFocus = window.FocusManager.FocusedElement;
		View.IsVisible(true);
		_fade.Open();
		_close.Focus();
	}

	public void Hide()
	{
		if (!IsOpen || _fade.IsClosing) return;
		_fade.Close(CloseNow);
	}

	private void CloseNow()
	{
		View.IsVisible(false);
		if (_window is { } window) TransientOverlay.Remove(window, View);
		_window = null;
		_image.Source = null;
		_payload = null;
		_returnFocus?.Focus();
		_returnFocus = null;
	}

	private void CopyImage()
	{
		if (_payload is not { } payload) return;
		if (ClipboardImages.Service is not { } service)
		{
			Status?.Invoke(Strings.ClipboardUnavailable, false);
			return;
		}

		_ = CopyImageAsync(service, payload);
	}

	private async Task CopyImageAsync(IClipboardImages service, PreviewPayload payload)
	{
		bool copied;
		if (!payload.Image.TryGetBytes(out var bytes))
		{
			copied = false;
		}
		else
		{
			try
			{
				copied = await service.TrySetImageAsync(payload.Image.MimeType, bytes).ConfigureAwait(true);
			}
			catch (FormatException)
			{
				copied = false;
			}
		}

		if (!IsOpen) return;
		Status?.Invoke(copied ? Strings.Copied : Strings.ClipboardUnavailable, copied);
	}
}

using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using PiWeft.Ai;

namespace PiWeft.Desktop;

/// 输入区附件条的统一样式：会话页与起始页共用缩略图、文件名、预览与移除。
internal static class ComposerAttachmentChips
{
	private const double ThumbnailSize = 24;

	/// 已读入的图片附件：缩略图能解开就显示，解不开退化成文件图标；整枚可点开预览。
	public static UIElement Attachment(
		string displayName,
		ImageContent content,
		Action<ImageContent> preview,
		Action remove)
	{
		UIElement visual = ChatImages.Source(ChatImage.From(content)) is { } source
			? new Border()
				.Width(ThumbnailSize).Height(ThumbnailSize)
				.CornerRadius(AppTheme.RadiusXs)
				.ClipToBounds(true)
				.WithTheme((theme, border) => border.Background = AppTheme.For(theme).CardBackgroundAlt)
				.Child(new Image().Source(source).StretchMode(Stretch.UniformToFill))
			: AppIcons.Icon("file-text", AppStyles.RoleSubtle, 14);

		var previewButton = new Button().Ghost()
			.Padding(new Thickness(2, 1, 4, 1))
			.Content(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(4)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					visual,
					new TextBlock().Text(displayName)
						.FontSize(AppTheme.FontSizeMicro).MutedText()
						.VerticalAlignment(VerticalAlignment.Center)))
			.HoverTip(Strings.ImagePreviewOpen)
			.OnClick(() => preview(content));

		return new Border()
			.CornerRadius(AppTheme.RadiusXs)
			.Padding(new Thickness(2, 2, 2, 2))
			.WithTheme((theme, border) => border.Background = AppTheme.For(theme).CardBackgroundAlt)
			.Child(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(2)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(previewButton, AppIcons.Button("x", Strings.RemoveAttachment, remove, size: 12)));
	}

	/// 正在读取的图片占位：先让用户看到文件名，读取完成后再换成可预览的附件。
	public static UIElement Loading(string path)
	{
		var name = Path.GetFileName(path);
		return new Border()
			.CornerRadius(AppTheme.RadiusXs)
			.Padding(new Thickness(6, 2, 6, 2))
			.WithTheme((theme, border) => border.Background = AppTheme.For(theme).CardBackgroundAlt)
			.Child(new StackPanel()
				.Orientation(Orientation.Horizontal)
				.Spacing(4)
				.VerticalAlignment(VerticalAlignment.Center)
				.Children(
					AppIcons.Icon("file-text", AppStyles.RoleSubtle, 14),
					new TextBlock().Text($"{name} · {Strings.AttachmentReading}")
						.FontSize(AppTheme.FontSizeMicro).MutedText()
						.VerticalAlignment(VerticalAlignment.Center)))
			.HoverTip(path);
	}
}

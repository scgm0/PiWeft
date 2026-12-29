using PiWeft.Ai;

namespace PiWeft.Desktop;

internal readonly record struct ClipboardAttachment(string Name, ImageContent Content, string? Path = null);

/// 系统剪贴板的图片读写端口。MewUI 的 <c>IClipboardService</c> 只覆盖文本，图片必须走各平台原生实现；
/// 与 PRIMARY 选区一样通过可替换的服务定位器接进界面，测试注入假实现即可覆盖交互。
internal interface IClipboardImages : IDisposable
{
	/// 同步确认是否有图片；需要等外部进程的实现只读缓存，不阻塞调用线程。
	bool HasImage();

	/// 异步确认是否有图片。
	Task<bool> HasImageAsync() => Task.FromResult(HasImage());

	Task<IReadOnlyList<ClipboardAttachment>> ReadAsync();

	Task<bool> TrySetImageAsync(string mimeType, byte[] data);

	/// 剪贴板里是否有文件/目录路径列表（文件管理器复制）；同 HasImage，不得阻塞调用线程。
	bool HasFiles() => false;

	/// 异步确认是否有文件/目录路径列表。
	Task<bool> HasFilesAsync() => Task.FromResult(HasFiles());

	/// 读取剪贴板里的文件/目录路径列表；没有文件时返回空列表。
	Task<IReadOnlyList<string>> ReadFilesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
}

internal static class ClipboardImages
{
	internal const int MaxBytes = ComposerDrop.MaxImageBytes;

	internal static readonly string[] Mimes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

	private static readonly string[] Extensions = [".png", ".jpg", ".webp", ".gif"];

	internal static IClipboardImages? Service { get; set; }

	/// 平台原生实现的构造点，按**构建期**目标平台选择，与 <c>Program.RegisterPlatform</c> 的约定一致。
	/// 返回 null 表示该平台没有图片剪贴板实现，界面按「不可用」处理并保留原有文本粘贴。
	internal static IClipboardImages? Create()
	{
#if MEWUI_WIN32
		return Win32ClipboardImages.Create();
#elif MEWUI_MACOS
		return MacClipboardImages.Create();
#elif MEWUI_X11
		return X11ClipboardImages.Create();
#else
		return null;
#endif
	}

	internal static string Extension(string mimeType)
	{
		var index = Array.FindIndex(Mimes, mime => string.Equals(mime, mimeType, StringComparison.OrdinalIgnoreCase));
		return index < 0 ? ".png" : Extensions[index];
	}

	internal static string PastedName(string mimeType) => "pasted-" + Guid.NewGuid().ToString("N")[..8] + Extension(mimeType);

	/// 声明的 MIME 与其字节内容是否相符。剪贴板 owner 常常只是「声明」了某个类型，
	/// 读回来才发现是空数据或别的东西；签名校验让这些情况退回文本粘贴，不粘坏图。
	internal static bool LooksLike(string mimeType, ReadOnlySpan<byte> data)
	{
		if (data.Length < 4) return false;
		if (string.Equals(mimeType, "image/png", StringComparison.OrdinalIgnoreCase))
			return PngCodec.IsPng(data);
		if (string.Equals(mimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
			return data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
		if (string.Equals(mimeType, "image/gif", StringComparison.OrdinalIgnoreCase))
			return data[..3].SequenceEqual("GIF"u8);
		if (string.Equals(mimeType, "image/webp", StringComparison.OrdinalIgnoreCase))
			return data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8);
		return false;
	}
}

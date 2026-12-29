using System.Reflection;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;
using Aprillz.MewUI.Platform;
using Aprillz.MewUI.Resources;
using PiWeft.Ai;
using PiWeft.CodingAgent;
using PiWeft.CodingAgent.Session;
using Xunit;
using static PiWeft.Desktop.Tests.VisualTree;

namespace PiWeft.Desktop.Tests;

[Collection("mewui-controls")]
public sealed class ClipboardImageTests : IDisposable
{
	private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j7XcAAAAASUVORK5CYII=";

	private readonly string _root = Path.Combine(Path.GetTempPath(), "pi-clipboard-" + Guid.NewGuid().ToString("N"));
	private readonly IClipboardImages? _previous = ClipboardImages.Service;

	public ClipboardImageTests() => Directory.CreateDirectory(_root);

	private SessionTab Tab()
	{
		var model = FakeStreams.Model() with { Input = ["text", "image"] };
		var session = new CodingAgentSession(new CodingAgentSessionOptions
		{
			Cwd = _root, Model = model, StreamFn = (model, _, _) => FakeStreams.Text(model, "ok"),
			Session = SessionManager.InMemory(_root), Persist = false, Skills = [],
		});
		return new SessionTab(session, [model], "test");
	}

	[Fact]
	public async Task PastingAnImageAttachesItAndLeavesTheDraftAlone()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "看看这张图";
		ClipboardImages.Service = new FakeClipboardImages { Image = true };

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.True(key.Handled);
		await tab.PendingPaste;

		Assert.Equal("看看这张图", composer.Text);
		Assert.Contains(Find<Button>(tab.View), button => HoverHints.Text(button) == Strings.RemoveAttachment);
	}

	[Fact]
	public async Task ContextMenuPasteCommandAttachesClipboardImages()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		_ = new Window().Content(tab.View);
		ClipboardImages.Service = new FakeClipboardImages { Image = true };

		// The default text menu carries StandardCommands.Paste; its CanExecute/Execute
		// must see the composer's image-aware replacement just like a menu click does.
		var target = CommandTarget.From(composer);
		var window = (Window)composer.FindVisualRoot()!;
		Assert.True(window.CommandRouter.CanExecute(StandardCommands.Paste, target));
		Assert.True(await window.CommandRouter.ExecuteAsync(StandardCommands.Paste, target));
		await tab.PendingPaste;

		Assert.Contains(Find<Button>(tab.View), button => HoverHints.Text(button) == Strings.RemoveAttachment);
	}

	[Fact]
	public async Task ContextMenuPasteCommandStillPastesText()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		_ = new Window().Content(tab.View);
		composer.Text = "prefix ";
		composer.Select(composer.Text.Length, 0);
		composer.ClipboardService = new FakeTextClipboard("hello");
		ClipboardImages.Service = new FakeClipboardImages { Image = false };

		var target = CommandTarget.From(composer);
		var window = (Window)composer.FindVisualRoot()!;
		Assert.True(window.CommandRouter.CanExecute(StandardCommands.Paste, target));
		Assert.True(await window.CommandRouter.ExecuteAsync(StandardCommands.Paste, target));

		Assert.Equal("prefix hello", composer.Text);
	}

	[Fact]
	public async Task ContextMenuPasteCommandWaitsForClipboardReadWithoutBlocking()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		var window = new Window().Content(tab.View);
		var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
		composer.ClipboardService = new PendingTextClipboard(pending);
		ClipboardImages.Service = new FakeClipboardImages { Image = false };
		composer.Text = "draft";
		composer.Select(composer.Text.Length, 0);

		var target = CommandTarget.From(composer);
		var execute = window.CommandRouter.ExecuteAsync(StandardCommands.Paste, target).AsTask();
		Assert.False(execute.IsCompleted);
		pending.SetResult(" hello");
		Assert.True(await execute);

		Assert.Equal("draft hello", composer.Text);
	}

	[Fact]
	public void ClipboardWithoutImagesKeepsTheDefaultTextPastePath()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		ClipboardImages.Service = new FakeClipboardImages { Image = false };

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.False(key.Handled);

		// 没有平台实现时同样不能吞掉按键，否则文本粘贴会一起失效。
		ClipboardImages.Service = null;
		key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.False(key.Handled);
		Assert.Same(Task.CompletedTask, tab.PendingPaste);
	}

	[Fact]
	public async Task FailedReadReportsInsteadOfSwallowingThePaste()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		ClipboardImages.Service = new FakeClipboardImages { Image = true, Result = [] };

		Toasts.ClearRecent();
		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;

		Assert.Contains(Toasts.Recent, item =>
			item.Message == Strings.ClipboardImageUnavailable && item.Kind == ToastKind.Error);
	}

	[Fact]
	public async Task ImageReadWithNoDataFallsBackToClipboardText()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.ClipboardService = new FakeTextClipboard("fallback");
		ClipboardImages.Service = new FakeClipboardImages { Image = true, Result = [] };
		Toasts.ClearRecent();

		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;

		Assert.Equal("fallback", composer.Text);
		Assert.DoesNotContain(Toasts.Recent, item => item.Message == Strings.ClipboardImageUnavailable);
	}

	[Fact]
	public async Task PastingCopiedFilesInsertsReferencesAndAttachesImages()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		composer.Text = "看看这几个文件 ";
		composer.Select(composer.Text.Length, 0);
		var text = Path.Combine(_root, "notes.txt");
		File.WriteAllText(text, "hello");
		var photo = Path.Combine(_root, "photo.png");
		File.WriteAllBytes(photo, Convert.FromBase64String(Png));
		ClipboardImages.Service = new FakeClipboardImages { Image = true, Files = [text, photo] };

		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.True(key.Handled);
		await tab.PendingPaste;

		Assert.Contains(ComposerDrop.Reference(text), composer.Text);
		Assert.Contains("看看这几个文件", composer.Text);
		Assert.Contains(Find<Button>(tab.View), button => HoverHints.Text(button) == Strings.RemoveAttachment);
	}

	[Fact]
	public async Task ContextMenuPasteCommandPastesCopiedFiles()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		var window = new Window().Content(tab.View);
		var text = Path.Combine(_root, "notes.txt");
		File.WriteAllText(text, "hello");
		ClipboardImages.Service = new FakeClipboardImages { Image = false, Files = [text] };

		var target = CommandTarget.From(composer);
		Assert.True(window.CommandRouter.CanExecute(StandardCommands.Paste, target));
		Assert.True(await window.CommandRouter.ExecuteAsync(StandardCommands.Paste, target));
		await tab.PendingPaste;

		Assert.Contains(ComposerDrop.Reference(text), composer.Text);
	}

	[Fact]
	public async Task ClipboardFilesThatDisappearedOrFailToReadReportAnError()
	{
		using var tab = Tab();
		var composer = Find<MultiLineTextBox>(tab.View).Single();
		ClipboardImages.Service = new FakeClipboardImages
		{
			Image = false,
			Files = [Path.Combine(_root, "gone.txt")],
		};

		Toasts.ClearRecent();
		Press(composer, new KeyEventArgs(Key.V, 0, ModifierKeys.Control));
		await tab.PendingPaste;
		Assert.Contains(Toasts.Recent, item =>
			item.Message == Strings.ClipboardFileUnavailable && item.Kind == ToastKind.Error);

		Toasts.ClearRecent();
		ClipboardImages.Service = new FakeClipboardImages
		{
			Image = false,
			Files = [Path.Combine(_root, "x.txt")],
			FilesError = new IOException("boom"),
		};
		var key = new KeyEventArgs(Key.V, 0, ModifierKeys.Control);
		Press(composer, key);
		Assert.True(key.Handled);
		await tab.PendingPaste;
		Assert.Contains(Toasts.Recent, item =>
			item.Message == Strings.ClipboardFileUnavailable && item.Kind == ToastKind.Error);
	}

	[Fact]
	public void FileListParserSkipsCommentsMarkersAndMissingPaths()
	{
		var first = Path.Combine(_root, "a.txt");
		var second = Path.Combine(_root, "b.txt");
		File.WriteAllText(first, "a");
		File.WriteAllText(second, "b");
		var uriList = $"# comment\r\n{new Uri(first).AbsoluteUri}\r\n{second}\r\n{Path.Combine(_root, "missing.txt")}\r\n{new Uri(first).AbsoluteUri}\r\n";

		Assert.Equal([first, second], ComposerDrop.ParseFileList(uriList));
		Assert.Equal([first], ComposerDrop.ParseFileList($"copy\n{new Uri(first).AbsoluteUri}\n", skipMarker: true));
	}

	[Fact]
	public async Task CopyingAPreviewedImageWritesTheOriginalBytesToTheClipboard()
	{
		using var tab = Tab();
		var window = new Window().Content(tab.View);
		var service = new FakeClipboardImages();
		ClipboardImages.Service = service;
		var path = Path.Combine(_root, "shot.png");
		var png = Convert.FromBase64String(Png);
		File.WriteAllBytes(path, png);
		await tab.AddFilesAsync([path]);

		ImagePreviewTests.Click(Find<Button>(tab.View).Single(button => HoverHints.Text(button) == Strings.ImagePreviewOpen));
		Assert.True(tab.ImagePreview.IsOpen);
		Assert.True(window.OverlayLayer.Contains(tab.ImagePreview.View));
		Toasts.ClearRecent();
		ImagePreviewTests.Click(Find<Button>(tab.ImagePreview.View).Single(button => HoverHints.Text(button) == Strings.CopyImage));

		var written = Assert.Single(service.Written);
		Assert.Equal("image/png", written.MimeType);
		Assert.Equal(png, written.Data);
		Assert.Contains(Toasts.Recent, item => item.Message == Strings.Copied && item.Kind == ToastKind.Success);
	}

	[Fact]
	public void ImagePreviewWithoutRecordedBytesOffersNoCopyAction()
	{
		var window = new Window();
		var preview = new ImagePreview();
		// 直接构造图片源，绕过登记原始数据的入口：没有可写回剪贴板的字节时不该出现注定失败的按钮。
		var source = ImageSource.FromBytes(PngCodec.Encode(PixelImage.Create(2, 2)));
		preview.Show(window, source);
		Assert.DoesNotContain(Find<Button>(preview.View),
			button => button.IsVisible && HoverHints.Text(button) == Strings.CopyImage);
		preview.Hide();
	}

	[Fact]
	public async Task LinuxBackendRoundTripsImageBytesThroughTheRealClipboard()
	{
		if (ClipboardImages.Create() is not { } service) return;
		using var owner = service;
		var png = Convert.FromBase64String(Png);
		Assert.True(await service.TrySetImageAsync("image/png", png));

		IReadOnlyList<ClipboardAttachment> attachments = [];
		for (var attempt = 0; attempt < 40; attempt++)
		{
			if (await service.HasImageAsync()) attachments = await service.ReadAsync();
			if (attachments.Count > 0) break;
			await Task.Delay(25);
		}

		var attachment = Assert.Single(attachments);
		Assert.Equal("image/png", attachment.Content.MimeType);
		Assert.Equal(png, Convert.FromBase64String(attachment.Content.Data));
		Assert.EndsWith(".png", attachment.Name);
	}

	[Fact]
	public async Task LinuxSynchronousProbeNeverStartsXclip()
	{
		if (!OperatingSystem.IsLinux()) return;
		var fakeDir = Path.Combine(_root, "fake-bin");
		Directory.CreateDirectory(fakeDir);
		var marker = Path.Combine(_root, "xclip-started");
		var executable = Path.Combine(fakeDir, "xclip");
		File.WriteAllText(executable, $"#!/bin/sh\necho started > '{marker}'\nsleep 5\n");
		File.SetUnixFileMode(executable,
			UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

		var previousPath = Environment.GetEnvironmentVariable("PATH");
		var previousDisplay = Environment.GetEnvironmentVariable("DISPLAY");
		try
		{
			Environment.SetEnvironmentVariable("PATH", fakeDir + Path.PathSeparator + previousPath);
			Environment.SetEnvironmentVariable("DISPLAY", ":99");
			if (ClipboardImages.Create() is not { } service) return;
			using (service)
			{
				// 右键菜单的 CanExecute 在 UI 线程同步调查询：缓存未命中只能返回 false，不能等子进程。
				var watch = System.Diagnostics.Stopwatch.StartNew();
				Assert.False(service.HasFiles());
				Assert.False(service.HasImage());
				Assert.True(watch.ElapsedMilliseconds < 500, $"同步探测耗时 {watch.ElapsedMilliseconds} ms");
				Assert.False(File.Exists(marker));

				// 异步探测才允许启动 xclip；脚本不响应时按超时返回空结果。
				Assert.False(await service.HasImageAsync());
				Assert.True(File.Exists(marker));
			}
		}
		finally
		{
			Environment.SetEnvironmentVariable("PATH", previousPath);
			Environment.SetEnvironmentVariable("DISPLAY", previousDisplay);
		}
	}

	private static void Press(UIElement element, KeyEventArgs args) =>
		typeof(UIElement).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(element, [args]);

	public void Dispose()
	{
		ClipboardImages.Service = _previous;
		Directory.Delete(_root, recursive: true);
	}

	private sealed class FakeTextClipboard(string text) : IClipboardService
	{
		public string Text { get; private set; } = text;

		public bool TrySetText(string text) { Text = text; return true; }

		public bool TryGetText(out string text) { text = Text; return true; }
	}

	private sealed class PendingTextClipboard(TaskCompletionSource<string?> pending) : IClipboardService
	{
		public bool TrySetText(string text) => false;

		public bool TryGetText(out string text)
		{
			text = string.Empty;
			return true;
		}

		public bool HasText() => true;

		public ValueTask<string?> GetTextAsync(CancellationToken cancellationToken = default) => new(pending.Task);
	}

	private sealed class FakeClipboardImages : IClipboardImages
	{
		public bool Image { get; init; }

		public IReadOnlyList<ClipboardAttachment>? Result { get; init; }

		public IReadOnlyList<string>? Files { get; init; }

		public Exception? FilesError { get; init; }

		public bool HasFiles() => Files is { Count: > 0 };

		public Task<IReadOnlyList<string>> ReadFilesAsync() =>
			FilesError is { } error
				? Task.FromException<IReadOnlyList<string>>(error)
				: Task.FromResult(Files ?? (IReadOnlyList<string>)[]);

		public List<(string MimeType, byte[] Data)> Written { get; } = [];

		public bool HasImage() => Image;

		public Task<IReadOnlyList<ClipboardAttachment>> ReadAsync() => Task.FromResult(Result ?? Default());

		public Task<bool> TrySetImageAsync(string mimeType, byte[] data)
		{
			Written.Add((mimeType, data));
			return Task.FromResult(true);
		}

		public void Dispose() { }

		private static IReadOnlyList<ClipboardAttachment> Default() =>
			[new ClipboardAttachment("pasted-00000000.png", new ImageContent { Data = Png, MimeType = "image/png" })];
	}
}

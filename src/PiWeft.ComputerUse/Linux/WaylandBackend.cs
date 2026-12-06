using System.Runtime.Versioning;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// Wayland 后端：截图经 xdg-desktop-portal（权限由合成器把关），输入经 <c>/dev/uinput</c>。
/// 坐标以最近一次截图为准：uinput 的绝对坐标归一化到整个屏幕，与截图尺寸按比例对齐。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class WaylandBackend : IComputerBackend
{
	private readonly PortalScreenshot _screenshot = new();
	private readonly UinputInput? _input;
	private readonly string _inputError;
	private ClipboardWriter? _clipboard;
	private bool _clipboardTried;
	private int _width = 1_920;
	private int _height = 1_080;

	public WaylandBackend(ComputerOptions options)
	{
		_ = options;
		try
		{
			_input = new UinputInput();
			_inputError = string.Empty;
		}
		catch (ComputerException exception)
		{
			// 打不开 /dev/uinput 只是不能动鼠标键盘，看屏幕仍然要能用：
			// 想看不能动的组合有诊断价值，整块报「后端不可用」就什么也做不了。
			_input = null;
			_inputError = exception.Message;
		}
	}

	public string Name => "wayland";

	/// <summary>uinput 只能发键码：任意 Unicode 文本改走剪贴板粘贴。</summary>
	public bool SupportsUnicodeText => false;

	public async Task PasteAsync(string text, CancellationToken cancellationToken)
	{
		var input = _input ?? throw new ComputerException(_inputError);
		var clipboard = await EnsureClipboardAsync(cancellationToken).ConfigureAwait(false);
		// 借了用户的剪贴板就得还：先记下原来的文本，粘完写回去。
		// 原来放的是图片之类非文本内容时读回来是空串，这时不还原，免得把图片顶掉。
		var previous = await clipboard.ReadAsync(cancellationToken).ConfigureAwait(false);
		if (!await clipboard.WriteAsync(text, cancellationToken).ConfigureAwait(false))
		{
			throw new ComputerException("剪贴板写入失败：klipper 拒绝了请求。");
		}

		// 剪贴板写入是异步落地的，紧接着发 Ctrl+V 可能读到旧内容。
		await Task.Delay(60, cancellationToken).ConfigureAwait(false);
		input.PressChord("ctrl+v");

		if (previous is not { Length: > 0 } restored || string.Equals(restored, text, StringComparison.Ordinal))
		{
			return;
		}

		// 等目标应用把数据取走再还原；应用读剪贴板是同步的，200ms 足够。
		await Task.Delay(200, cancellationToken).ConfigureAwait(false);
		await clipboard.WriteAsync(restored, cancellationToken).ConfigureAwait(false);
	}

	public async Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken)
	{
		var image = await _screenshot.CaptureAsync(cancellationToken).ConfigureAwait(false);
		_width = image.Width;
		_height = image.Height;
		_input?.SetScreenSize(image.Width, image.Height);
		return image;
	}

	public Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken) =>
		Task.Run(
			() =>
			{
				cancellationToken.ThrowIfCancellationRequested();
				var input = _input ?? throw new ComputerException(_inputError);
				switch (action.Kind)
				{
					case ComputerActionKind.Move:
						input.MoveTo(action.X, action.Y);
						return (action.X, action.Y);
					case ComputerActionKind.Click:
						_input.MoveTo(action.X, action.Y);
						input.Click(action.Button, action.Clicks);
						return (action.X, action.Y);
					case ComputerActionKind.Drag:
						input.Drag(action.Button, action.X, action.Y, action.ToX, action.ToY);
						return (action.ToX, action.ToY);
					case ComputerActionKind.Type:
						input.TypeText(action.Text ?? string.Empty);
						return (_width / 2, _height / 2);
					case ComputerActionKind.Key:
						input.PressChord(action.Key ?? string.Empty);
						return (_width / 2, _height / 2);
					case ComputerActionKind.Scroll:
						input.Scroll(action.DeltaY);
						return (_width / 2, _height / 2);
					default:
						throw new ComputerException($"Wayland 后端不认识动作 {action.Kind}。");
				}
			},
			cancellationToken);

	private async Task<ClipboardWriter> EnsureClipboardAsync(CancellationToken cancellationToken)
	{
		if (!_clipboardTried)
		{
			// 先拿到结果再置 _clipboardTried：这次被取消就还能重试，
			// 否则一次超时会让这个后端在剩下的会话里永远打不进中文。
			var clipboard = await ClipboardWriter.TryCreateAsync(cancellationToken).ConfigureAwait(false);
			_clipboard = clipboard;
			_clipboardTried = true;
		}

		return _clipboard ?? throw new ComputerException(
			"Wayland 下打非 ASCII 字符要经过剪贴板，但没找到可用的剪贴板通道（KDE 的 klipper）。" +
			"装 wl-clipboard 后重开应用，或改用只含 ASCII 的文本。");
	}

	public void Dispose()
	{
		_clipboard?.Dispose();
		_input?.Dispose();
		_screenshot.Dispose();
	}
}

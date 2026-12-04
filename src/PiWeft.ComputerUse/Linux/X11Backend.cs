using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// X11 后端：root 窗口 <c>XGetImage</c> 截图，<c>XTEST</c> 注入指针与键盘。
/// Wayland 会话里只有 XWayland 的窗口出现在 root 上，原生 Wayland 应用截不到，所以会话层优先选 Wayland 后端。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class X11Backend : IComputerBackend
{
	private const string LibX11 = "libX11.so.6";
	private const string LibXtst = "libXtst.so.6";
	private const int ZPixmap = 2;
	private const uint AllPlanes = 0xFFFFFFFF;
	private const int LSBFirst = 0;
	private const int ShiftKeysym = 0xFFE1;
	private const int ControlKeysym = 0xFFE3;
	private const int AltKeysym = 0xFFE9;
	private const int SuperKeysym = 0xFFEB;
	private const int WheelUpButton = 4;
	private const int WheelDownButton = 5;
	private const int WheelStepPixels = 100;
	private readonly Lock _gate = new();
	private readonly nint _display;
	private readonly int _screen;
	private readonly nint _root;
	private int _disposed;

	public X11Backend(ComputerOptions options)
	{
		_ = options;
		_display = XOpenDisplay(0);
		if (_display == 0)
		{
			throw new ComputerException("连不上 X11 显示（DISPLAY）。");
		}

		_screen = XDefaultScreen(_display);
		_root = XRootWindow(_display, _screen);
	}

	public string Name => "x11";

	public Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken) =>
		Task.Run(() => Capture(), cancellationToken);

	public Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken) =>
		Task.Run(() => Execute(action, cancellationToken), cancellationToken);

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			lock (_gate)
			{
				XCloseDisplay(_display);
			}
		}
	}

	private ScreenImage Capture()
	{
		lock (_gate)
		{
			var width = XDisplayWidth(_display, _screen);
			var height = XDisplayHeight(_display, _screen);
			if (width <= 0 || height <= 0)
			{
				throw new ComputerException("X11 根窗口尺寸为零，没有可截的屏。");
			}

			var image = XGetImage(_display, _root, 0, 0, (uint)width, (uint)height, AllPlanes, ZPixmap);
			if (image == 0)
			{
				throw new ComputerException("XGetImage 失败，取不到屏幕内容。");
			}

			try
			{
				var header = Marshal.PtrToStructure<XImageHeader>(image);
				return new ScreenImage(header.Width, header.Height, ToRgba(header));
			}
			finally
			{
				// XGetImage 用 Xmalloc 分配 XImage 与它的像素缓冲，两处都得用 XFree 还回去。
				var header = Marshal.PtrToStructure<XImageHeader>(image);
				XFree(header.Data);
				XFree(image);
			}
		}
	}

	private (int X, int Y) Execute(ComputerAction action, CancellationToken cancellationToken)
	{
		lock (_gate)
		{
			switch (action.Kind)
			{
				case ComputerActionKind.Move:
					MoveTo(action.X, action.Y);
					break;
				case ComputerActionKind.Click:
					Click(action);
					break;
				case ComputerActionKind.Drag:
					Drag(action);
					break;
				case ComputerActionKind.Type:
					TypeText(action.Text ?? string.Empty);
					break;
				case ComputerActionKind.Key:
					PressChord(action.Key ?? string.Empty);
					break;
				case ComputerActionKind.Scroll:
					Scroll(action.DeltaY);
					break;
				default:
					throw new ComputerException($"X11 后端不认识动作 {action.Kind}。");
			}

			XFlush(_display);
			XSync(_display, 0);
			cancellationToken.ThrowIfCancellationRequested();
			return Cursor();
		}
	}

	private void Click(ComputerAction action)
	{
		var button = Button(action.Button);
		MoveTo(action.X, action.Y);
		var clicks = Math.Clamp(action.Clicks, 1, 3);
		for (var i = 0; i < clicks; i++)
		{
			XTestFakeButtonEvent(_display, button, 1, 0);
			XTestFakeButtonEvent(_display, button, 0, 0);
			XFlush(_display);
			if (i + 1 < clicks)
			{
				Thread.Sleep(40);
			}
		}
	}

	private void Drag(ComputerAction action)
	{
		var button = Button(action.Button);
		MoveTo(action.X, action.Y);
		XTestFakeButtonEvent(_display, button, 1, 0);
		XFlush(_display);
		// 一步跳到终点很多应用认不出拖拽，按 10 步插值。
		const int steps = 10;
		for (var i = 1; i <= steps; i++)
		{
			var x = action.X + ((action.ToX - action.X) * i / steps);
			var y = action.Y + ((action.ToY - action.Y) * i / steps);
			XTestFakeMotionEvent(_display, _screen, x, y, 0);
			XFlush(_display);
			Thread.Sleep(16);
		}

		XTestFakeButtonEvent(_display, button, 0, 0);
	}

	private void Scroll(int deltaY)
	{
		if (deltaY == 0)
		{
			return;
		}

		var button = deltaY > 0 ? WheelDownButton : WheelUpButton;
		var steps = Math.Clamp(Math.Abs(deltaY) / WheelStepPixels, 1, 20);
		for (var i = 0; i < steps; i++)
		{
			XTestFakeButtonEvent(_display, button, 1, 0);
			XTestFakeButtonEvent(_display, button, 0, 0);
			XFlush(_display);
			Thread.Sleep(16);
		}
	}

	private void MoveTo(int x, int y)
	{
		var (width, height) = (XDisplayWidth(_display, _screen), XDisplayHeight(_display, _screen));
		var clampedX = Math.Clamp(x, 0, Math.Max(0, width - 1));
		var clampedY = Math.Clamp(y, 0, Math.Max(0, height - 1));
		XTestFakeMotionEvent(_display, _screen, clampedX, clampedY, 0);
	}

	private void TypeText(string text)
	{
		foreach (var rune in text.EnumerateRunes())
		{
			if (rune.Value is < 0x20 or > 0x7E)
			{
				TypeUnicode((uint)rune.Value);
				continue;
			}

			// X11 的 keysym 在 0x20–0x7E 段就等于 ASCII 码点，直接查现成的键位。
			var keysym = (nuint)rune.Value;
			var keycode = XKeysymToKeycode(_display, keysym);
			if (keycode == 0)
			{
				throw new ComputerException($"键盘布局里没有对应的键：'{(char)rune.Value}'。");
			}

			var needsShift = XkbKeycodeToKeysym(_display, keycode, 0, 0) != keysym;
			var shift = needsShift ? XKeysymToKeycode(_display, ShiftKeysym) : 0;
			if (shift != 0)
			{
				XTestFakeKeyEvent(_display, shift, 1, 0);
			}

			XTestFakeKeyEvent(_display, keycode, 1, 0);
			XTestFakeKeyEvent(_display, keycode, 0, 0);
			if (shift != 0)
			{
				XTestFakeKeyEvent(_display, shift, 0, 0);
			}
		}

		XFlush(_display);
	}

	/// <summary>
	/// 非 ASCII 字符：临时把一个空闲键位映射成 Unicode keysym，发一次键，再恢复。
	/// X11 的 Unicode keysym 是 <c>0x01000000 | 码点</c>，GTK/Qt 收到后会转成对应字符。
	/// 改 keymap 会广播 <c>MappingNotify</c>；恢复在同一把锁里做完，别的应用只会多刷新一次键表。
	/// </summary>
	private unsafe void TypeUnicode(uint codepoint)
	{
		var keycode = FreeKeycode();
		if (keycode == 0)
		{
			throw new ComputerException("键盘上找不到空闲键位，打不出这个字符。");
		}

		nuint* keysyms = stackalloc nuint[1];
		keysyms[0] = 0x0100_0000u | codepoint;
		try
		{
			_ = XChangeKeyboardMapping(_display, keycode, 1, keysyms, 1);
			XSync(_display, 0);
			Thread.Sleep(10);
			XTestFakeKeyEvent(_display, keycode, 1, 0);
			XTestFakeKeyEvent(_display, keycode, 0, 0);
			XSync(_display, 0);
		}
		finally
		{
			keysyms[0] = 0;
			_ = XChangeKeyboardMapping(_display, keycode, 1, keysyms, 1);
			XSync(_display, 0);
		}
	}

	/// <summary>找 level 0 与 level 1 都没有符号的键位：只有这种键改了不影响现有布局。</summary>
	private int FreeKeycode()
	{
		for (var keycode = 8; keycode < 256; keycode++)
		{
			if (XkbKeycodeToKeysym(_display, (byte)keycode, 0, 0) == 0 &&
				XkbKeycodeToKeysym(_display, (byte)keycode, 0, 1) == 0)
			{
				return keycode;
			}
		}

		return 0;
	}

	private void PressChord(string text)
	{
		var chord = ComputerKeys.Parse(text);
		var held = new List<byte>();
		try
		{
			foreach (var modifier in chord.Modifiers)
			{
				var keycode = ModifierKeycode(modifier);
				held.Add(keycode);
				XTestFakeKeyEvent(_display, keycode, 1, 0);
			}

			XFlush(_display);
			Thread.Sleep(10);

			var main = KeycodeFor(chord.Key);
			XTestFakeKeyEvent(_display, main, 1, 0);
			XTestFakeKeyEvent(_display, main, 0, 0);
		}
		finally
		{
			for (var i = held.Count - 1; i >= 0; i--)
			{
				XTestFakeKeyEvent(_display, held[i], 0, 0);
			}

			XFlush(_display);
		}
	}

	private byte ModifierKeycode(string modifier) => modifier.ToLowerInvariant() switch
	{
		"ctrl" or "control" => XKeysymToKeycode(_display, ControlKeysym),
		"shift" => XKeysymToKeycode(_display, ShiftKeysym),
		"alt" or "option" => XKeysymToKeycode(_display, AltKeysym),
		"super" or "meta" or "win" or "cmd" => XKeysymToKeycode(_display, SuperKeysym),
		_ => throw new ComputerException($"不认识的修饰键：{modifier}。"),
	};

	private byte KeycodeFor(string key)
	{
		if (key.Length == 1)
		{
			var keysym = (nuint)key[0];
			var keycode = XKeysymToKeycode(_display, keysym);
			if (keycode != 0)
			{
				return keycode;
			}
		}

		foreach (var name in ComputerKeys.X11Names(key))
		{
			var keysym = XStringToKeysym(name);
			if (keysym == 0)
			{
				continue;
			}

			var keycode = XKeysymToKeycode(_display, keysym);
			if (keycode != 0)
			{
				return keycode;
			}
		}

		throw new ComputerException($"键盘布局里没有这个键：{key}。");
	}

	private (int X, int Y) Cursor()
	{
		if (XQueryPointer(_display, _root, out _, out _, out var rootX, out var rootY, out _, out _, out _) == 0)
		{
			return (0, 0);
		}

		return (rootX, rootY);
	}

	private static int Button(string name) => name.ToLowerInvariant() switch
	{
		"left" => 1,
		"middle" => 2,
		"right" => 3,
		_ => throw new ComputerException($"不认识的鼠标键：{name}。可用 left、middle、right。"),
	};

	private static byte[] ToRgba(in XImageHeader header)
	{
		var bytesPerPixel = header.BitsPerPixel / 8;
		if (bytesPerPixel is < 1 or > 4 || header.BytesPerLine <= 0)
		{
			throw new ComputerException($"不支持的 X11 像素格式：{header.BitsPerPixel} bpp。");
		}

		var target = new byte[(long)header.Width * header.Height * 4];
		var source = new ReadOnlySpan<byte>((void*)header.Data, header.BytesPerLine * header.Height);
		var littleEndian = header.ByteOrder == LSBFirst;
		var redMask = (uint)header.RedMask;
		var greenMask = (uint)header.GreenMask;
		var blueMask = (uint)header.BlueMask;
		var write = 0;
		for (var y = 0; y < header.Height; y++)
		{
			var row = source.Slice(y * header.BytesPerLine, header.BytesPerLine);
			for (var x = 0; x < header.Width; x++)
			{
				var pixel = ReadPixel(row.Slice(x * bytesPerPixel, bytesPerPixel), littleEndian);
				target[write++] = Channel(pixel, redMask);
				target[write++] = Channel(pixel, greenMask);
				target[write++] = Channel(pixel, blueMask);
				target[write++] = 255;
			}
		}

		return target;
	}

	private static uint ReadPixel(ReadOnlySpan<byte> bytes, bool littleEndian)
	{
		uint value = 0;
		for (var i = 0; i < bytes.Length; i++)
		{
			var shift = littleEndian ? i * 8 : (bytes.Length - 1 - i) * 8;
			value |= (uint)bytes[i] << shift;
		}

		return value;
	}

	private static byte Channel(uint pixel, uint mask)
	{
		if (mask == 0)
		{
			return 0;
		}

		var shift = System.Numerics.BitOperations.TrailingZeroCount(mask);
		var max = mask >> shift;
		return (byte)(((pixel & mask) >> shift) * 255u / max);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct XImageHeader
	{
		public int Width;
		public int Height;
		public int XOffset;
		public int Format;
		public nint Data;
		public int ByteOrder;
		public int BitmapUnit;
		public int BitmapBitOrder;
		public int BitmapPad;
		public int Depth;
		public int BytesPerLine;
		public int BitsPerPixel;
		public nuint RedMask;
		public nuint GreenMask;
		public nuint BlueMask;
	}

	[LibraryImport(LibX11)]
	private static partial nint XOpenDisplay(nint name);

	[LibraryImport(LibX11)]
	private static partial int XCloseDisplay(nint display);

	[LibraryImport(LibX11)]
	private static partial int XDefaultScreen(nint display);

	[LibraryImport(LibX11)]
	private static partial nint XRootWindow(nint display, int screen);

	[LibraryImport(LibX11)]
	private static partial int XDisplayWidth(nint display, int screen);

	[LibraryImport(LibX11)]
	private static partial int XDisplayHeight(nint display, int screen);

	[LibraryImport(LibX11)]
	private static partial nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, uint planeMask, int format);

	[LibraryImport(LibX11)]
	private static partial int XFree(nint data);

	[LibraryImport(LibX11)]
	private static partial int XFlush(nint display);

	[LibraryImport(LibX11)]
	private static partial int XSync(nint display, int discard);

	[LibraryImport(LibX11)]
	private static partial int XQueryPointer(
		nint display,
		nint window,
		out nint rootReturn,
		out nint childReturn,
		out int rootX,
		out int rootY,
		out int winX,
		out int winY,
		out uint maskReturn);

	[LibraryImport(LibX11, StringMarshalling = StringMarshalling.Utf8)]
	private static partial nuint XStringToKeysym(string name);

	[LibraryImport(LibX11)]
	private static partial byte XKeysymToKeycode(nint display, nuint keysym);

	[LibraryImport(LibX11)]
	private static partial nuint XkbKeycodeToKeysym(nint display, byte keycode, int group, int level);

	[LibraryImport(LibX11)]
	private static unsafe partial int XChangeKeyboardMapping(nint display, int firstKeycode, int keysymsPerKeycode, nuint* keysyms, int keysymsCount);

	[LibraryImport(LibXtst)]
	private static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);

	[LibraryImport(LibXtst)]
	private static partial int XTestFakeButtonEvent(nint display, int button, int isPress, nuint delay);

	[LibraryImport(LibXtst)]
	private static partial int XTestFakeKeyEvent(nint display, int keycode, int isPress, nuint delay);
}

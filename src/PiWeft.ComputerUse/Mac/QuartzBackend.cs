using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PiWeft.ComputerUse.Mac;

/// <summary>
/// Quartz 后端：<c>CGWindowListCreateImage</c> 抓所有显示器拼成的整块桌面，<c>CGEvent</c> 注入指针与键盘。
/// 需要用户在「隐私与安全」里给屏幕录制与辅助功能授权，否则截图是黑的、事件被丢弃。
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed partial class QuartzBackend : IComputerBackend
{
	private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
	private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
	private const uint EventMouseMoved = 5;
	private const uint EventLeftMouseDown = 1;
	private const uint EventLeftMouseUp = 2;
	private const uint EventRightMouseDown = 3;
	private const uint EventRightMouseUp = 4;
	private const uint EventOtherMouseDown = 25;
	private const uint EventOtherMouseUp = 26;
	private const uint EventLeftMouseDragged = 6;
	private const uint EventRightMouseDragged = 7;
	private const uint EventOtherMouseDragged = 27;
	private const uint HidEventTap = 0;
	private const int MouseButtonLeft = 0;
	private const int MouseButtonRight = 1;
	private const int MouseButtonCenter = 2;
	private const uint ScrollUnitPixel = 0;
	private const uint BitmapAlphaPremultipliedLast = 1;
	private const uint BitmapByteOrder32Big = 4 << 12;
	// kCGWindowListOptionOnScreenOnly / kCGWindowImageBestResolution / kCGNullWindowID。
	private const uint WindowListOnScreenOnly = 1;
	private const uint WindowImageBestResolution = 1 << 3;
	// CGRectInfinite：让 Core Graphics 自己按所有显示器拼出整块桌面，副屏在主屏左边时原点会是负的。
	private static readonly CGRect Infinite = new(
		double.NegativeInfinity, double.NegativeInfinity, double.PositiveInfinity, double.PositiveInfinity);
	private readonly Lock _gate = new();
	private int _disposed;

	public QuartzBackend(ComputerOptions options) => _ = options;

	public string Name => "quartz";

	public Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken) =>
		Task.Run(Capture, cancellationToken);

	public Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken) =>
		Task.Run(() => Execute(action), cancellationToken);

	public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

	private ScreenImage Capture()
	{
		lock (_gate)
		{
			if (!CGPreflightScreenCaptureAccess())
			{
				throw new ComputerException(
					"没有屏幕录制权限。到「系统设置 → 隐私与安全 → 屏幕录制」给 PiWeft 打开，然后重启应用。");
			}

			var image = CGWindowListCreateImage(Infinite, WindowListOnScreenOnly, 0, WindowImageBestResolution);
			if (image == 0)
			{
				throw new ComputerException("CGWindowListCreateImage 失败：拿不到任何显示器画面。");
			}

			var width = (int)CGImageGetWidth(image);
			var height = (int)CGImageGetHeight(image);
			var pointer = Marshal.AllocHGlobal(width * height * 4);
			var colorSpace = CGColorSpaceCreateDeviceRGB();
			nint context = 0;
			try
			{
				// 自己画进 RGBA 上下文，比猜 CGImage 的原始布局稳：截图源的字节序与 alpha 顺序不固定。
				context = CGBitmapContextCreate(
					pointer,
					(nuint)width,
					(nuint)height,
					8,
					(nuint)(width * 4),
					colorSpace,
					BitmapAlphaPremultipliedLast | BitmapByteOrder32Big);
				if (context == 0)
				{
					throw new ComputerException("CGBitmapContextCreate 失败。");
				}

				CGContextDrawImage(context, new CGRect(0, 0, width, height), image);
				var pixels = new byte[width * height * 4];
				Marshal.Copy(pointer, pixels, 0, pixels.Length);
				return new ScreenImage(width, height, pixels);
			}
			finally
			{
				if (context != 0)
				{
					CGContextRelease(context);
				}

				CGColorSpaceRelease(colorSpace);
				CGImageRelease(image);
				Marshal.FreeHGlobal(pointer);
			}
		}
	}

	private (int X, int Y) Execute(ComputerAction action)
	{
		lock (_gate)
		{
			switch (action.Kind)
			{
				case ComputerActionKind.Move:
					PostMouse(EventMouseMoved, action.X, action.Y, MouseButtonLeft);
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
					throw new ComputerException($"Quartz 后端不认识动作 {action.Kind}。");
			}

			return Cursor();
		}
	}

	private void Click(ComputerAction action)
	{
		var (down, up, button) = ButtonEvents(action.Button);
		PostMouse(EventMouseMoved, action.X, action.Y, button);
		var clicks = Math.Clamp(action.Clicks, 1, 3);
		for (var i = 0; i < clicks; i++)
		{
			PostMouse(down, action.X, action.Y, button);
			PostMouse(up, action.X, action.Y, button);
			if (i + 1 < clicks)
			{
				Thread.Sleep(40);
			}
		}
	}

	private void Drag(ComputerAction action)
	{
		var (_, _, button) = ButtonEvents(action.Button);
		var dragged = action.Button.ToLowerInvariant() switch
		{
			"right" => EventRightMouseDragged,
			"middle" => EventOtherMouseDragged,
			_ => EventLeftMouseDragged,
		};
		PostMouse(EventMouseMoved, action.X, action.Y, button);
		PostMouse(dragged, action.X, action.Y, button);
		const int steps = 10;
		for (var i = 1; i <= steps; i++)
		{
			PostMouse(
				dragged,
				action.X + ((action.ToX - action.X) * i / steps),
				action.Y + ((action.ToY - action.Y) * i / steps),
				button);
			Thread.Sleep(16);
		}

		PostMouse(
			action.Button.ToLowerInvariant() switch
			{
				"right" => EventRightMouseUp,
				"middle" => EventOtherMouseUp,
				_ => EventLeftMouseUp,
			},
			action.ToX,
			action.ToY,
			button);
	}

	private static void Scroll(int deltaY)
	{
		if (deltaY == 0)
		{
			return;
		}

		var scroll = CGEventCreateScrollWheelEvent(0, ScrollUnitPixel, 1, -deltaY);
		if (scroll == 0)
		{
			return;
		}

		try
		{
			CGEventPost(HidEventTap, scroll);
		}
		finally
		{
			CFRelease(scroll);
		}
	}

	private static void TypeText(string text)
	{
		// 一次 Unicode 串写进一个事件，中文与 emoji 都能进，也不用查键码。
		Span<char> units = stackalloc char[2];
		foreach (var rune in text.EnumerateRunes())
		{
			TypeUnits(units[..rune.EncodeToUtf16(units)]);
		}
	}

	private static void TypeUnits(ReadOnlySpan<char> units)
	{
		foreach (var unit in units)
		{
			PostUnicode(unit, keyDown: true);
			PostUnicode(unit, keyDown: false);
		}
	}

	private static void PostUnicode(char unit, bool keyDown)
	{
		var keyboard = CGEventCreateKeyboardEvent(0, 0, keyDown);
		if (keyboard == 0)
		{
			throw new ComputerException("CGEventCreateKeyboardEvent 失败，可能没有辅助功能权限。");
		}

		try
		{
			SetUnicode(keyboard, unit);
			CGEventPost(HidEventTap, keyboard);
		}
		finally
		{
			CFRelease(keyboard);
		}
	}

	private static unsafe void SetUnicode(nint keyboard, char unit)
	{
		// CGEventKeyboardSetUnicodeString 不复制指针内容，只借这一次调用。
		CGEventKeyboardSetUnicodeString(keyboard, 1, &unit);
	}

	private static void PressChord(string text)
	{
		var chord = ComputerKeys.Parse(text);
		var flags = 0UL;
		foreach (var modifier in chord.Modifiers)
		{
			flags |= ComputerKeys.MacFlags(modifier);
		}

		var keycode = ComputerKeys.MacKeycode(chord.Key);
		var down = CGEventCreateKeyboardEvent(0, keycode, true);
		var up = CGEventCreateKeyboardEvent(0, keycode, false);
		if (down == 0 || up == 0)
		{
			CFRelease(down);
			CFRelease(up);
			throw new ComputerException("CGEventCreateKeyboardEvent 失败，可能没有辅助功能权限。");
		}

		try
		{
			if (flags != 0)
			{
				CGEventSetFlags(down, flags);
				CGEventSetFlags(up, flags);
			}

			CGEventPost(HidEventTap, down);
			CGEventPost(HidEventTap, up);
		}
		finally
		{
			CFRelease(down);
			CFRelease(up);
		}
	}

	private static void PostMouse(uint type, int x, int y, int button)
	{
		var mouse = CGEventCreateMouseEvent(0, type, new CGPoint(x, y), button);
		if (mouse == 0)
		{
			throw new ComputerException("CGEventCreateMouseEvent 失败，可能没有辅助功能权限。");
		}

		try
		{
			CGEventPost(HidEventTap, mouse);
		}
		finally
		{
			CFRelease(mouse);
		}
	}

	private static (uint Down, uint Up, int Button) ButtonEvents(string name) => name.ToLowerInvariant() switch
	{
		"left" => (EventLeftMouseDown, EventLeftMouseUp, MouseButtonLeft),
		"right" => (EventRightMouseDown, EventRightMouseUp, MouseButtonRight),
		"middle" => (EventOtherMouseDown, EventOtherMouseUp, MouseButtonCenter),
		_ => throw new ComputerException($"不认识的鼠标键：{name}。可用 left、middle、right。"),
	};

	private static (int X, int Y) Cursor()
	{
		var probe = CGEventCreate(0);
		if (probe == 0)
		{
			return (0, 0);
		}

		try
		{
			var point = CGEventGetLocation(probe);
			return ((int)Math.Round(point.X), (int)Math.Round(point.Y));
		}
		finally
		{
			CFRelease(probe);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CGPoint(double x, double y)
	{
		public double X = x;
		public double Y = y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct CGRect(double x, double y, double width, double height)
	{
		public double X = x;
		public double Y = y;
		public double Width = width;
		public double Height = height;
	}

	[LibraryImport(CoreGraphics)]
	private static partial nint CGWindowListCreateImage(CGRect screenBounds, uint listOption, uint windowID, uint imageOption);

	[LibraryImport(CoreGraphics)]
	private static partial nuint CGImageGetWidth(nint image);

	[LibraryImport(CoreGraphics)]
	private static partial nuint CGImageGetHeight(nint image);

	[LibraryImport(CoreGraphics)]
	private static partial void CGImageRelease(nint image);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGColorSpaceCreateDeviceRGB();

	[LibraryImport(CoreGraphics)]
	private static partial void CGColorSpaceRelease(nint colorSpace);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGBitmapContextCreate(nint data, nuint width, nuint height, nuint bitsPerComponent, nuint bytesPerRow, nint colorSpace, uint bitmapInfo);

	[LibraryImport(CoreGraphics)]
	private static partial void CGContextDrawImage(nint context, CGRect rect, nint image);

	[LibraryImport(CoreGraphics)]
	private static partial void CGContextRelease(nint context);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGEventCreate(nint source);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGEventCreateMouseEvent(nint source, uint type, CGPoint point, int button);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGEventCreateKeyboardEvent(nint source, ushort virtualKey, [MarshalAs(UnmanagedType.U1)] bool keyDown);

	[LibraryImport(CoreGraphics)]
	private static partial nint CGEventCreateScrollWheelEvent(nint source, uint units, uint wheelCount, int wheel1);

	[LibraryImport(CoreGraphics)]
	private static unsafe partial void CGEventKeyboardSetUnicodeString(nint keyboard, nuint length, char* text);

	[LibraryImport(CoreGraphics)]
	private static partial void CGEventSetFlags(nint keyboard, ulong flags);

	[LibraryImport(CoreGraphics)]
	private static partial void CGEventPost(uint tap, nint keyboard);

	[LibraryImport(CoreGraphics)]
	private static partial CGPoint CGEventGetLocation(nint keyboard);

	[LibraryImport(CoreGraphics)]
	[return: MarshalAs(UnmanagedType.U1)]
	private static partial bool CGPreflightScreenCaptureAccess();

	[LibraryImport(CoreFoundation)]
	private static partial void CFRelease(nint reference);
}

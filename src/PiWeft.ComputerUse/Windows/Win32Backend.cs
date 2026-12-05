using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PiWeft.ComputerUse.Windows;

/// <summary>
/// Win32 后端：<c>BitBlt</c> 抓虚拟桌面，<c>SendInput</c> 注入指针与键盘。
/// 坐标一律按物理像素：绝对移动走 <c>MOUSEEVENTF_VIRTUALDESK</c>，不受进程 DPI 感知设置影响。
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class Win32Backend : IComputerBackend
{
	private const int SmXVirtualScreen = 76;
	private const int SmYVirtualScreen = 77;
	private const int SmCxVirtualScreen = 78;
	private const int SmCyVirtualScreen = 79;
	private const uint SrcCopy = 0x00CC0020;
	private const uint CaptureBlt = 0x40000000;
	private const uint DibRgbColors = 0;
	private const uint InputMouse = 0;
	private const uint InputKeyboard = 1;
	private const uint MouseeventfMove = 0x0001;
	private const uint MouseeventfLeftDown = 0x0002;
	private const uint MouseeventfLeftUp = 0x0004;
	private const uint MouseeventfRightDown = 0x0008;
	private const uint MouseeventfRightUp = 0x0010;
	private const uint MouseeventfMiddleDown = 0x0020;
	private const uint MouseeventfMiddleUp = 0x0040;
	private const uint MouseeventfWheel = 0x0800;
	private const uint MouseeventfVirtualDesk = 0x4000;
	private const uint MouseeventfAbsolute = 0x8000;
	private const uint KeyeventfKeyUp = 0x0002;
	private const uint KeyeventfUnicode = 0x0004;
	private const int WheelDelta = 120;
	private const ushort VkControl = 0x11;
	private const ushort VkShift = 0x10;
	private const ushort VkMenu = 0x12;
	private const ushort VkLWin = 0x5B;
	// x64 上 INPUT 是 40 字节（4 + 4 填充 + 32 的联合），x86 上是 28。
	private static readonly int InputSize = Marshal.SizeOf<Input>();
	private static readonly Input[] _inputBuffer = new Input[1];
	private readonly Lock _gate = new();
	private int _disposed;

	public Win32Backend(ComputerOptions options)
	{
		_ = options;
		// 进程不是 DPI 感知时 GetSystemMetrics 报逻辑尺寸，BitBlt 抓的是物理像素：
		// 4K 屏上 150% 缩放下截图只盖住左上角，而且输入坐标也会差 1.5 倍。
		// 已经声明过就返回 false，不算错误。
		_ = SetProcessDpiAwarenessContext(-4);
	}

	public string Name => "win32";

	public Task<ScreenImage> CaptureAsync(CancellationToken cancellationToken) =>
		Task.Run(Capture, cancellationToken);

	public Task<(int X, int Y)> ExecuteAsync(ComputerAction action, CancellationToken cancellationToken) =>
		Task.Run(() => Execute(action), cancellationToken);

	public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

	private ScreenImage Capture()
	{
		lock (_gate)
		{
			var x = GetSystemMetrics(SmXVirtualScreen);
			var y = GetSystemMetrics(SmYVirtualScreen);
			var width = GetSystemMetrics(SmCxVirtualScreen);
			var height = GetSystemMetrics(SmCyVirtualScreen);
			if (width <= 0 || height <= 0)
			{
				throw new ComputerException("取不到桌面尺寸，可能没有可交互的会话。");
			}

			var screen = GetDC(0);
			if (screen == 0)
			{
				throw new ComputerException("GetDC 失败。");
			}

			var memory = CreateCompatibleDC(screen);
			var bitmap = CreateCompatibleBitmap(screen, width, height);
			var previous = SelectObject(memory, bitmap);
			try
			{
				if (BitBlt(memory, 0, 0, width, height, screen, x, y, SrcCopy | CaptureBlt) == 0)
				{
					throw new ComputerException("BitBlt 失败，抓不到桌面。");
				}

				var info = new BitmapInfo
				{
					Header = new BitmapInfoHeader
					{
						Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
						Width = width,
						// 负高度表示自上而下，省一次行序翻转。
						Height = -height,
						Planes = 1,
						BitCount = 32,
						Compression = 0,
					},
				};
				// GetDIBits 要求这张位图不在任何 DC 里：先放回原对象再取像素。
				SelectObject(memory, previous);
				var pixels = new byte[width * height * 4];
				if (GetDIBits(screen, bitmap, 0, (uint)height, pixels, ref info, DibRgbColors) == 0)
				{
					throw new ComputerException("GetDIBits 失败。");
				}

				// DIB 是 BGRA，模型要 RGBA。
				for (var i = 0; i + 3 < pixels.Length; i += 4)
				{
					(pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
					pixels[i + 3] = 255;
				}

				return new ScreenImage(width, height, pixels);
			}
			finally
			{
				SelectObject(memory, previous);
				DeleteObject(bitmap);
				DeleteDC(memory);
				ReleaseDC(0, screen);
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
					throw new ComputerException($"Win32 后端不认识动作 {action.Kind}。");
			}

			// 读不到光标就把落点当结果，别报 (0,0) 误导模型。
			return Cursor(action.X, action.Y);
		}
	}

	private void Click(ComputerAction action)
	{
		var (down, up) = ButtonFlags(action.Button);
		MoveTo(action.X, action.Y);
		var clicks = Math.Clamp(action.Clicks, 1, 3);
		for (var i = 0; i < clicks; i++)
		{
			SendMouse(down, 0);
			SendMouse(up, 0);
			if (i + 1 < clicks)
			{
				Thread.Sleep(40);
			}
		}
	}

	private void Drag(ComputerAction action)
	{
		var (down, up) = ButtonFlags(action.Button);
		MoveTo(action.X, action.Y);
		SendMouse(down, 0);
		const int steps = 10;
		for (var i = 1; i <= steps; i++)
		{
			MoveTo(action.X + ((action.ToX - action.X) * i / steps), action.Y + ((action.ToY - action.Y) * i / steps));
			Thread.Sleep(16);
		}

		SendMouse(up, 0);
	}

	private void Scroll(int deltaY)
	{
		if (deltaY == 0)
		{
			return;
		}

		var steps = Math.Clamp(Math.Abs(deltaY) / 100, 1, 20);
		// mouseData 为正表示向前滚（内容上移），契约里正数是向下，所以取反。
		var amount = unchecked((uint)(-Math.Sign(deltaY) * WheelDelta * steps));
		SendMouse(MouseeventfWheel, amount);
	}

	private void MoveTo(int x, int y)
	{
		var originX = GetSystemMetrics(SmXVirtualScreen);
		var originY = GetSystemMetrics(SmYVirtualScreen);
		var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
		var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
		var normalizedX = (long)(Math.Clamp(x - originX, 0, width - 1) * 65535L / Math.Max(1, width - 1));
		var normalizedY = (long)(Math.Clamp(y - originY, 0, height - 1) * 65535L / Math.Max(1, height - 1));
		var input = new Input
		{
			Type = InputMouse,
			Union = new InputUnion
			{
				Mouse = new MouseInput
				{
					Dx = (int)normalizedX,
					Dy = (int)normalizedY,
					Flags = MouseeventfMove | MouseeventfAbsolute | MouseeventfVirtualDesk,
				},
			},
		};
		Send(input);
	}

	private void TypeText(string text)
	{
		// KEYEVENTF_UNICODE 直接送 UTF-16 码元，中文与 emoji 都能进，不依赖键盘布局。
		foreach (var unit in text)
		{
			Send(new Input
			{
				Type = InputKeyboard,
				Union = new InputUnion { Keyboard = new KeyboardInput { Scan = unit, Flags = KeyeventfUnicode } },
			});
			Send(new Input
			{
				Type = InputKeyboard,
				Union = new InputUnion
				{
					Keyboard = new KeyboardInput { Scan = unit, Flags = KeyeventfUnicode | KeyeventfKeyUp },
				},
			});
		}
	}

	private void PressChord(string text)
	{
		var chord = ComputerKeys.Parse(text);
		var held = new List<ushort>();
		try
		{
			foreach (var modifier in chord.Modifiers)
			{
				var code = ModifierVirtualKey(modifier);
				held.Add(code);
				SendKey(code, 0);
			}

			var main = ComputerKeys.WindowsVirtualKey(chord.Key);
			SendKey(main, 0);
			SendKey(main, KeyeventfKeyUp);
		}
		finally
		{
			for (var i = held.Count - 1; i >= 0; i--)
			{
				SendKey(held[i], KeyeventfKeyUp);
			}
		}
	}

	private static ushort ModifierVirtualKey(string modifier) => modifier.ToLowerInvariant() switch
	{
		"ctrl" or "control" => VkControl,
		"shift" => VkShift,
		"alt" or "option" => VkMenu,
		"super" or "meta" or "win" or "cmd" => VkLWin,
		_ => throw new ComputerException($"不认识的修饰键：{modifier}。"),
	};

	private static (uint Down, uint Up) ButtonFlags(string name) => name.ToLowerInvariant() switch
	{
		"left" => (MouseeventfLeftDown, MouseeventfLeftUp),
		"right" => (MouseeventfRightDown, MouseeventfRightUp),
		"middle" => (MouseeventfMiddleDown, MouseeventfMiddleUp),
		_ => throw new ComputerException($"不认识的鼠标键：{name}。可用 left、middle、right。"),
	};

	private static void SendKey(ushort virtualKey, uint flags) =>
		Send(new Input
		{
			Type = InputKeyboard,
			Union = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = virtualKey, Flags = flags } },
		});

	private static void SendMouse(uint flags, uint data) =>
		Send(new Input
		{
			Type = InputMouse,
			Union = new InputUnion { Mouse = new MouseInput { Flags = flags, Data = data } },
		});

	private static void Send(Input input)
	{
		// 每次打一个字符要发两个事件，缓存结构大小并复用同一个数组，别每事件都分配 + 反射。
		_inputBuffer[0] = input;
		if (SendInput(1, _inputBuffer, InputSize) == 0)
		{
			throw new ComputerException(
				$"SendInput 失败（错误码 {Marshal.GetLastPInvokeError()}），可能被 UIPI 拦住了（目标窗口权限更高）。");
		}
	}

	private static (int X, int Y) Cursor(int fallbackX, int fallbackY) =>
		GetCursorPos(out var point) == 0 ? (fallbackX, fallbackY) : (point.X, point.Y);

	[StructLayout(LayoutKind.Sequential)]
	private struct Point
	{
		public int X;
		public int Y;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Input
	{
		public uint Type;
		public InputUnion Union;
	}

	[StructLayout(LayoutKind.Explicit)]
	private struct InputUnion
	{
		[FieldOffset(0)]
		public MouseInput Mouse;

		[FieldOffset(0)]
		public KeyboardInput Keyboard;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct MouseInput
	{
		public int Dx;
		public int Dy;
		public uint Data;
		public uint Flags;
		public uint Time;
		public nint ExtraInfo;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct KeyboardInput
	{
		public ushort VirtualKey;
		public ushort Scan;
		public uint Flags;
		public uint Time;
		public nint ExtraInfo;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfoHeader
	{
		public uint Size;
		public int Width;
		public int Height;
		public ushort Planes;
		public ushort BitCount;
		public uint Compression;
		public uint SizeImage;
		public int XPelsPerMeter;
		public int YPelsPerMeter;
		public uint ClrUsed;
		public uint ClrImportant;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct BitmapInfo
	{
		public BitmapInfoHeader Header;
		public uint Colors;
	}

	[LibraryImport("user32.dll")]
	private static partial int GetSystemMetrics(int index);

	[LibraryImport("user32.dll")]
	private static partial int SetProcessDpiAwarenessContext(nint value);

	[LibraryImport("user32.dll")]
	private static partial nint GetDC(nint window);

	[LibraryImport("user32.dll")]
	private static partial int ReleaseDC(nint window, nint dc);

	[LibraryImport("user32.dll")]
	private static partial uint SendInput(uint count, [In] Input[] inputs, int size);

	[LibraryImport("user32.dll")]
	private static partial int GetCursorPos(out Point point);

	[LibraryImport("gdi32.dll")]
	private static partial nint CreateCompatibleDC(nint dc);

	[LibraryImport("gdi32.dll")]
	private static partial nint CreateCompatibleBitmap(nint dc, int width, int height);

	[LibraryImport("gdi32.dll")]
	private static partial nint SelectObject(nint dc, nint obj);

	[LibraryImport("gdi32.dll")]
	private static partial int DeleteObject(nint obj);

	[LibraryImport("gdi32.dll")]
	private static partial int DeleteDC(nint dc);

	[LibraryImport("gdi32.dll")]
	private static partial int BitBlt(nint dest, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint rop);

	[LibraryImport("gdi32.dll")]
	private static partial int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);
}

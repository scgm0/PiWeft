using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PiWeft.ComputerUse.Linux;

/// <summary>
/// 走 <c>/dev/uinput</c> 的虚拟输入设备：一个复合设备带键盘、三个鼠标键、滚轮与绝对定位。
/// Wayland 下没有 XTEST 这类进程内注入接口；uinput 是内核层的，合成器一视同仁，
/// 代价是需要 <c>/dev/uinput</c> 的写权限（通常属于 input 组）。
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class UinputInput : IDisposable
{
	private const string LibC = "libc";
	private const int OpenWriteOnly = 1;
	private const int OpenNonBlock = 0x800;
	private const int ClockMonotonic = 1;
	private const int CloseOnExec = 0x80000;
	private const ulong UiDevSetup = 0x405C5503;
	private const ulong UiDevCreate = 0x5501;
	private const ulong UiDevDestroy = 0x5502;
	private const ulong UiSetEvBit = 0x40045564;
	private const ulong UiSetKeyBit = 0x40045565;
	private const ulong UiSetRelBit = 0x40045566;
	private const ulong UiSetAbsBit = 0x40045567;
	private const ulong UiAbsSetup = 0x401C5504;
	private const ushort EvSyn = 0;
	private const ushort EvKey = 1;
	private const ushort EvRel = 2;
	private const ushort EvAbs = 3;
	private const ushort SynReport = 0;
	private const ushort RelWheel = 8;
	private const ushort RelHWheel = 6;
	private const ushort RelX = 0;
	private const ushort RelY = 1;
	private const ushort AbsX = 0;
	private const ushort AbsY = 1;
	private const int AbsRange = 32_767;
	private const ushort ButtonLeft = 272;
	private const ushort ButtonRight = 273;
	private const ushort ButtonMiddle = 274;
	private const ushort KeyEnter = 28;
	private const ushort KeyTab = 15;
	private const ushort KeyEscape = 1;
	private const ushort KeyBackspace = 14;
	private const ushort KeyDelete = 111;
	private const ushort KeyLeft = 105;
	private const ushort KeyRight = 106;
	private const ushort KeyUp = 103;
	private const ushort KeyDown = 108;
	private const ushort KeyHome = 102;
	private const ushort KeyEnd = 107;
	private const ushort KeyPageUp = 104;
	private const ushort KeyPageDown = 109;
	private const ushort KeySpace = 57;
	private const ushort KeyLeftShift = 42;
	private const ushort KeyLeftControl = 29;
	private const ushort KeyLeftAlt = 56;
	private const ushort KeyLeftMeta = 125;
	private readonly Lock _gate = new();
	private int _fd;
	private int _disposed;
	private int _screenWidth = 1_920;
	private int _screenHeight = 1_080;

	public unsafe UinputInput()
	{
		_fd = open("/dev/uinput", OpenWriteOnly | OpenNonBlock | CloseOnExec);
		if (_fd < 0)
		{
			throw new ComputerException(
				"打不开 /dev/uinput，注入不了键盘鼠标。把当前用户加进 input 组，或改 /dev/uinput 的权限后重开应用。");
		}

		try
		{
			Set(EvKey);
			Set(EvRel);
			Set(EvAbs);
			Set(EvSyn);
			for (var code = 0; code <= 255; code++)
			{
				Io(UiSetKeyBit, code);
			}

			Io(UiSetRelBit, RelX);
			Io(UiSetRelBit, RelY);
			Io(UiSetRelBit, RelWheel);
			Io(UiSetRelBit, RelHWheel);
			Io(UiSetAbsBit, AbsX);
			Io(UiSetAbsBit, AbsY);

			var absX = new UinputAbsSetup
			{
				Code = AbsX,
				Info = new InputAbsInfo { Maximum = AbsRange },
			};
			if (ioctlAbs(_fd, UiAbsSetup, ref absX) < 0)
			{
				throw new ComputerException("UI_ABS_SETUP 失败。");
			}

			var absY = absX;
			absY.Code = AbsY;
			if (ioctlAbs(_fd, UiAbsSetup, ref absY) < 0)
			{
				throw new ComputerException("UI_ABS_SETUP 失败。");
			}

			var setup = new UinputSetup();
			var name = "PiWeft Virtual Input"u8;
			for (var i = 0; i < name.Length && i < 79; i++)
			{
				setup.Name[i] = name[i];
			}

			if (ioctlSetup(_fd, UiDevSetup, ref setup) < 0)
			{
				throw new ComputerException("UI_DEV_SETUP 失败。");
			}

			if (ioctlValue(_fd, UiDevCreate, 0) < 0)
			{
				throw new ComputerException("UI_DEV_CREATE 失败。");
			}

			// 设备节点要等 udev 认领，紧接着发的第一批事件会丢。
			Thread.Sleep(150);
		}
		catch
		{
			close(_fd);
			_fd = -1;
			throw;
		}
	}

	public void SetScreenSize(int width, int height)
	{
		if (width > 0 && height > 0)
		{
			_screenWidth = width;
			_screenHeight = height;
		}
	}

	public void MoveTo(int x, int y)
	{
		lock (_gate)
		{
			Emit(EvAbs, AbsX, Normalize(x, _screenWidth));
			Emit(EvAbs, AbsY, Normalize(y, _screenHeight));
			Sync();
		}
	}

	public void Click(string button, int clicks)
	{
		var code = ButtonCode(button);
		lock (_gate)
		{
			var count = Math.Clamp(clicks, 1, 3);
			for (var i = 0; i < count; i++)
			{
				Emit(EvKey, code, 1);
				Sync();
				Emit(EvKey, code, 0);
				Sync();
				if (i + 1 < count)
				{
					Thread.Sleep(40);
				}
			}
		}
	}

	public void Drag(string button, int fromX, int fromY, int toX, int toY)
	{
		var code = ButtonCode(button);
		lock (_gate)
		{
			Emit(EvAbs, AbsX, Normalize(fromX, _screenWidth));
			Emit(EvAbs, AbsY, Normalize(fromY, _screenHeight));
			Sync();
			Emit(EvKey, code, 1);
			Sync();
			const int steps = 10;
			for (var i = 1; i <= steps; i++)
			{
				Emit(EvAbs, AbsX, Normalize(fromX + ((toX - fromX) * i / steps), _screenWidth));
				Emit(EvAbs, AbsY, Normalize(fromY + ((toY - fromY) * i / steps), _screenHeight));
				Sync();
				Thread.Sleep(16);
			}

			Emit(EvKey, code, 0);
			Sync();
		}
	}

	public void Scroll(int deltaY)
	{
		if (deltaY == 0)
		{
			return;
		}

		lock (_gate)
		{
			// uinput 的滚轮按格算，一格约 100 像素。
			var steps = Math.Clamp(Math.Abs(deltaY) / 100, 1, 20);
			Emit(EvRel, RelWheel, Math.Sign(deltaY) * steps);
			Sync();
		}
	}

	public void TypeText(string text)
	{
		lock (_gate)
		{
			foreach (var rune in text.EnumerateRunes())
			{
				if (!LinuxKeycodes.TryMap(rune.Value, out var keycode, out var shift))
				{
					throw new ComputerException(
						$"uinput 只能键入 US 键盘布局上的 ASCII 字符，遇到 U+{rune.Value:X4} 停下。中文请用剪贴板粘贴。");
				}

				if (shift)
				{
					Emit(EvKey, KeyLeftShift, 1);
				}

				Emit(EvKey, keycode, 1);
				Sync();
				Emit(EvKey, keycode, 0);
				if (shift)
				{
					Emit(EvKey, KeyLeftShift, 0);
				}

				Sync();
			}
		}
	}

	public void PressChord(string text)
	{
		var chord = ComputerKeys.Parse(text);
		lock (_gate)
		{
			var held = new List<ushort>();
			try
			{
				foreach (var modifier in chord.Modifiers)
				{
					var code = ModifierKeycode(modifier);
					held.Add(code);
					Emit(EvKey, code, 1);
				}

				Sync();
				Thread.Sleep(10);
				var main = KeycodeFor(chord.Key);
				Emit(EvKey, main, 1);
				Sync();
				Emit(EvKey, main, 0);
			}
			finally
			{
				for (var i = held.Count - 1; i >= 0; i--)
				{
					Emit(EvKey, held[i], 0);
				}

				Sync();
			}
		}
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		lock (_gate)
		{
			if (_fd < 0)
			{
				return;
			}

			_ = ioctlValue(_fd, UiDevDestroy, 0);
			close(_fd);
			_fd = -1;
		}
	}

	private static int Normalize(int value, int extent) =>
		(int)(Math.Clamp(value, 0, Math.Max(0, extent - 1)) * (long)AbsRange / Math.Max(1, extent - 1));

	private static ushort ButtonCode(string name) => name.ToLowerInvariant() switch
	{
		"left" => ButtonLeft,
		"right" => ButtonRight,
		"middle" => ButtonMiddle,
		_ => throw new ComputerException($"不认识的鼠标键：{name}。可用 left、middle、right。"),
	};

	private static ushort ModifierKeycode(string modifier) => modifier.ToLowerInvariant() switch
	{
		"ctrl" or "control" => KeyLeftControl,
		"shift" => KeyLeftShift,
		"alt" or "option" => KeyLeftAlt,
		"super" or "meta" or "win" or "cmd" => KeyLeftMeta,
		_ => throw new ComputerException($"不认识的修饰键：{modifier}。"),
	};

	private static ushort KeycodeFor(string key) => key.ToLowerInvariant() switch
	{
		"enter" or "return" => KeyEnter,
		"tab" => KeyTab,
		"escape" or "esc" => KeyEscape,
		"backspace" => KeyBackspace,
		"delete" => KeyDelete,
		"left" => KeyLeft,
		"right" => KeyRight,
		"up" => KeyUp,
		"down" => KeyDown,
		"home" => KeyHome,
		"end" => KeyEnd,
		"pageup" => KeyPageUp,
		"pagedown" => KeyPageDown,
		"space" => KeySpace,
		"f1" => 59,
		"f2" => 60,
		"f3" => 61,
		"f4" => 62,
		"f5" => 63,
		"f6" => 64,
		"f7" => 65,
		"f8" => 66,
		"f9" => 67,
		"f10" => 68,
		"f11" => 87,
		"f12" => 88,
		_ when key.Length == 1 && LinuxKeycodes.TryMap(char.ToLowerInvariant(key[0]), out var code, out _) => code,
		_ => throw new ComputerException($"不认识的按键：{key}。"),
	};

	private void Set(int eventType)
	{
		if (Io(UiSetEvBit, eventType) < 0)
		{
			throw new ComputerException($"UI_SET_EVBIT({eventType}) 失败。");
		}
	}

	private int Io(ulong request, int value) => ioctlValue(_fd, request, value);

	private void Emit(ushort type, ushort code, int value)
	{
		var now = Now();
		var input = new InputEvent
		{
			Sec = (ulong)(now / 1_000_000),
			Usec = (ulong)(now % 1_000_000),
			Type = type,
			Code = code,
			Value = value,
		};
		if (write(_fd, ref input, Marshal.SizeOf<InputEvent>()) < 0)
		{
			throw new ComputerException("写 /dev/uinput 失败。");
		}
	}

	private void Sync() => Emit(EvSyn, SynReport, 0);

	private static long Now()
	{
		var ts = default(Timespec);
		return clock_gettime(ClockMonotonic, ref ts) == 0
			? (ts.Seconds * 1_000_000) + (ts.Nanoseconds / 1_000)
			: Environment.TickCount64 * 1_000;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Timespec
	{
		public long Seconds;
		public long Nanoseconds;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct InputEvent
	{
		public ulong Sec;
		public ulong Usec;
		public ushort Type;
		public ushort Code;
		public int Value;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct InputId
	{
		public ushort BusType;
		public ushort Vendor;
		public ushort Product;
		public ushort Version;
	}

	[StructLayout(LayoutKind.Sequential)]
	private unsafe struct UinputSetup
	{
		public InputId Id;
		public fixed byte Name[80];
		public uint FfEffectsMax;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct InputAbsInfo
	{
		public int Value;
		public int Minimum;
		public int Maximum;
		public int Fuzz;
		public int Flat;
		public int Resolution;
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct UinputAbsSetup
	{
		public ushort Code;
		public ushort Padding;
		public InputAbsInfo Info;
	}

	[LibraryImport(LibC, StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
	private static partial int open(string pathname, int flags);

	[LibraryImport(LibC, SetLastError = true)]
	private static partial int close(int fd);

	[LibraryImport(LibC, EntryPoint = "ioctl", SetLastError = true)]
	private static partial int ioctlValue(int fd, ulong request, int value);

	[LibraryImport(LibC, EntryPoint = "ioctl", SetLastError = true)]
	private static partial int ioctlSetup(int fd, ulong request, ref UinputSetup setup);

	[LibraryImport(LibC, EntryPoint = "ioctl", SetLastError = true)]
	private static partial int ioctlAbs(int fd, ulong request, ref UinputAbsSetup setup);

	[LibraryImport(LibC, SetLastError = true)]
	private static partial nint write(int fd, ref InputEvent buffer, nint count);

	[LibraryImport(LibC, SetLastError = true)]
	private static partial int clock_gettime(int clockId, ref Timespec time);
}

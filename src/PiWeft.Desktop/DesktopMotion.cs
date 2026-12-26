using System.Runtime.InteropServices;

namespace PiWeft.Desktop;

/// 系统「减少动效」偏好。启动时探测一次，动画热路径只读一个 bool，不反复调平台接口。
internal static partial class DesktopMotion
{
	private static volatile bool _reduced;

	internal static bool ReducedMotion => _reduced;

	internal static void Initialize() => _reduced = Detect();

	/// 单测开关；调用方负责恢复成 false，避免影响同集合后续用例。
	internal static void SetReducedForTest(bool reduced) => _reduced = reduced;

	private static bool Detect()
	{
		try
		{
			if (OperatingSystem.IsWindows())
			{
				return SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out var enabled, 0) != 0 && enabled == 0;
			}

			if (OperatingSystem.IsMacOS())
			{
				var workspace = Send(GetClass("NSWorkspace"), Selector("sharedWorkspace"));
				return SendBool(workspace, Selector("accessibilityDisplayShouldReduceMotion"));
			}

#if MEWUI_X11
			if (OperatingSystem.IsLinux()) return XSettingsReducedMotion.IsReduced();
#endif
			return false;
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
		{
			return false;
		}
	}

	[LibraryImport("user32", EntryPoint = "SystemParametersInfoW")]
	private static partial int SystemParametersInfo(uint action, uint parameter, out int value, uint flags);

	private const string ObjC = "/usr/lib/libobjc.A.dylib";
	[LibraryImport(ObjC, EntryPoint = "objc_getClass", StringMarshalling = StringMarshalling.Utf8)]
	private static partial nint GetClass(string name);
	[LibraryImport(ObjC, EntryPoint = "sel_registerName", StringMarshalling = StringMarshalling.Utf8)]
	private static partial nint Selector(string name);
	[LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
	private static partial nint Send(nint receiver, nint selector);
	[LibraryImport(ObjC, EntryPoint = "objc_msgSend")]
	[return: MarshalAs(UnmanagedType.I1)]
	private static partial bool SendBool(nint receiver, nint selector);
}

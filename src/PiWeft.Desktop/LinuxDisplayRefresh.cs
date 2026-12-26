#if MEWUI_X11
using System.Runtime.InteropServices;
using Aprillz.MewUI;
using Tmds.DBus.Protocol;

namespace PiWeft.Desktop;

/// GNOME Wayland 下 XRandR 拿不到物理刷新率：向 Mutter 查当前模式，按窗口面积匹配 XRandR connector。
/// 只在窗口加载与移动时调用，运行在后台线程。
internal static partial class LinuxDisplayRefresh
{
	internal static bool CanQuery()
	{
		if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "x11") return false;
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))) return false;
		var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
		return desktop?.Contains("GNOME", StringComparison.OrdinalIgnoreCase) == true && DBusAddress.Session is not null;
	}

	internal static int ReadRefreshHz(Rect window)
	{
		if (!CanQuery()) return 0;
		try
		{
			var connector = FindConnector(window);
			if (connector is null || DBusAddress.Session is not { } address) return 0;
			const string service = "org.gnome.Mutter.DisplayConfig";
			using var bus = new DBusConnection(address);
			bus.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false).GetAwaiter().GetResult();
			MessageBuffer request;
			using (var writer = bus.GetMessageWriter())
			{
				writer.WriteMethodCallHeader(destination: service, path: "/org/gnome/Mutter/DisplayConfig",
					@interface: service, member: "GetCurrentState");
				request = writer.CreateMessage();
			}
			return bus.CallMethodAsync(request, static (message, state) =>
				ReadCurrentModeRefreshHz(message.GetBodyReader(), (string)state!), connector)
				.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false).GetAwaiter().GetResult();
		}
		catch (Exception)
		{
			// 没有 Mutter、服务总线不可用或超时：交给原有 60 fps 回退，不打断界面。
			return 0;
		}
	}

	internal static int ModeRefreshHz(double hz) => hz is >= 1 and <= 1000 ? (int)Math.Round(hz) : 0;

	// GetCurrentState 开头是 serial 与 monitor 数组；每项含 connector、模式数组和属性字典。
	private static int ReadCurrentModeRefreshHz(Reader reader, string connector)
	{
		reader.ReadUInt32();
		var monitors = reader.ReadArrayStart(DBusType.Struct);
		while (reader.HasNext(monitors))
		{
			reader.AlignStruct();
			var matches = reader.ReadString() == connector;
			reader.ReadStringAsSpan();
			reader.ReadStringAsSpan();
			reader.ReadStringAsSpan();
			var modes = reader.ReadArrayStart(DBusType.Struct);
			if (!matches)
			{
				reader.SkipTo(modes);
			}
			else
			{
				while (reader.HasNext(modes))
				{
					reader.AlignStruct();
					reader.ReadStringAsSpan();
					var width = reader.ReadInt32();
					var height = reader.ReadInt32();
					var refresh = reader.ReadDouble();
					reader.ReadDouble(); // preferred scale
					reader.SkipTo(reader.ReadArrayStart(DBusType.Double));
					var properties = reader.ReadDictionaryOfStringToVariantValue();
					if (properties.TryGetValue("is-current", out var current) && current.GetBool() && width > 0 && height > 0)
					{
						return ModeRefreshHz(refresh);
					}
				}
			}
			reader.ReadDictionaryOfStringToVariantValue();
		}
		return 0;
	}

	// 窗口中心可能落在输出之间的空隙里；选与客户区矩形相交面积最大的输出。
	internal static int VisibleMonitor(Rect window, ReadOnlySpan<Rect> monitors)
	{
		var selected = -1;
		double largest = 0;
		for (var index = 0; index < monitors.Length; index++)
		{
			var visible = monitors[index].Intersect(window);
			var area = visible.Width * visible.Height;
			if (area <= largest) continue;
			largest = area;
			selected = index;
		}
		return selected;
	}

	private static string? FindConnector(Rect window)
	{
		var display = XOpenDisplay(0);
		if (display == 0) return null;
		try
		{
			if (XRRQueryVersion(display, out var major, out var minor) == 0 || major < 1 || (major == 1 && minor < 5)) return null;
			var data = XRRGetMonitors(display, XDefaultRootWindow(display), 1, out var count);
			if (data == 0 || count <= 0) return null;
			try
			{
				var bounds = new Rect[count];
				var stride = Marshal.SizeOf<Monitor>();
				for (var index = 0; index < count; index++)
				{
					var item = Marshal.PtrToStructure<Monitor>(data + index * stride);
					bounds[index] = new Rect(item.X, item.Y, item.Width, item.Height);
				}
				var selected = VisibleMonitor(window, bounds);
				if (selected < 0) return null;
				var monitor = Marshal.PtrToStructure<Monitor>(data + selected * stride);
				var name = XGetAtomName(display, monitor.Name);
				try { return name == 0 ? null : Marshal.PtrToStringUTF8(name); }
				finally { if (name != 0) _ = XFree(name); }
			}
			finally
			{
				XRRFreeMonitors(data);
			}
		}
		finally
		{
			_ = XCloseDisplay(display);
		}
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct Monitor
	{
		internal nuint Name;
		internal int Primary, Automatic, OutputCount, X, Y, Width, Height, WidthMm, HeightMm;
		internal nint Outputs;
	}

	[LibraryImport("libX11.so.6")] private static partial nint XOpenDisplay(nint name);
	[LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
	[LibraryImport("libX11.so.6")] private static partial nuint XDefaultRootWindow(nint display);
	[LibraryImport("libX11.so.6")] private static partial nint XGetAtomName(nint display, nuint atom);
	[LibraryImport("libX11.so.6")] private static partial int XFree(nint data);
	[LibraryImport("libXrandr.so.2")] private static partial int XRRQueryVersion(nint display, out int major, out int minor);
	[LibraryImport("libXrandr.so.2")] private static partial nint XRRGetMonitors(nint display, nuint window, int active, out int count);
	[LibraryImport("libXrandr.so.2")] private static partial void XRRFreeMonitors(nint data);
}
#endif

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PiWeft.Desktop;

/// 解析 XSETTINGS 的 `_XSETTINGS_SETTINGS` 属性，只取 `Net/EnableAnimation`。
/// 属性格式按 freedesktop XSETTINGS 0.5 规范：12 字节头，随后每条设置带头部、名字、变更序号与值。
internal static class XSettingsReader
{
	/// 返回系统是否启用动画；属性里没有该设置或格式不可信时返回 null。
	internal static bool? ReadEnableAnimation(ReadOnlySpan<byte> property)
	{
		if (property.Length < 12) return null;
		var byteOrder = property[0];
		if (byteOrder is not (0 or 1)) return null;
		var bigEndian = byteOrder == 1;
		var count = ReadU32(property, 8, bigEndian);
		// 每条设置至少 16 字节（头部、名字对齐、变更序号、最小值）；数量越界直接判损坏。
		if (count > (uint)((property.Length - 12) / 16)) return null;
		var position = 12;
		for (uint index = 0; index < count; index++)
		{
			if (position + 4 > property.Length) return null;
			var type = property[position];
			var nameLength = ReadU16(property, position + 2, bigEndian);
			position += 4;
			if (nameLength == 0 || nameLength > property.Length - position) return null;
			var name = property.Slice(position, nameLength);
			position = Align4(position + nameLength);
			if (position > property.Length || position + 4 > property.Length) return null;
			// 每条设置自带 last-change-serial，这里不需要按变更增量读取。
			position += 4;
			var isTarget = name.SequenceEqual("Net/EnableAnimation"u8);
			switch (type)
			{
				case 0:
					if (position + 4 > property.Length) return null;
					var value = ReadU32(property, position, bigEndian);
					position += 4;
					if (isTarget) return value != 0;
					break;
				case 1:
					if (position + 4 > property.Length) return null;
					var valueLength = ReadU32(property, position, bigEndian);
					position += 4;
					if (valueLength > int.MaxValue || valueLength > (uint)(property.Length - position)) return null;
					if (isTarget)
					{
						return !IsDisabledAnimationValue(property.Slice(position, (int)valueLength));
					}
					position = Align4(position + (int)valueLength);
					if (position > property.Length) return null;
					break;
				case 2:
					if (position + 8 > property.Length) return null;
					position += 8;
					break;
				default:
					return null;
			}
		}
		return null;
	}

	private static bool IsDisabledAnimationValue(ReadOnlySpan<byte> text)
	{
		int start = 0, end = text.Length;
		while (start < end && (text[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) start++;
		while (end > start && (text[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) end--;
		var trimmed = text[start..end];
		if (trimmed.Length == 1) return trimmed[0] == (byte)'0';
		if (trimmed.Length != 5) return false;
		return (trimmed[0] is (byte)'f' or (byte)'F') &&
			(trimmed[1] is (byte)'a' or (byte)'A') &&
			(trimmed[2] is (byte)'l' or (byte)'L') &&
			(trimmed[3] is (byte)'s' or (byte)'S') &&
			(trimmed[4] is (byte)'e' or (byte)'E');
	}

	private static int Align4(int value) => (value + 3) & ~3;

	private static ushort ReadU16(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
		bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data[offset..]) : BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

	private static uint ReadU32(ReadOnlySpan<byte> data, int offset, bool bigEndian) =>
		bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data[offset..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}

#if MEWUI_X11
/// 从 X 服务器读取 XSETTINGS 管理器窗口上的设置，不加载 GTK。
internal static partial class XSettingsReducedMotion
{
	internal static bool IsReduced()
	{
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return false;
		var display = XOpenDisplay(0);
		if (display == 0) return false;
		nint property = 0;
		try
		{
			var selectionAtom = XInternAtom(display, $"_XSETTINGS_S{XDefaultScreen(display)}", 1);
			var settingsAtom = XInternAtom(display, "_XSETTINGS_SETTINGS", 1);
			if (selectionAtom == 0 || settingsAtom == 0) return false;

			// 抓服务器再取 owner 与属性：属性被别家删掉会触发 X 默认错误处理，直接退出进程。
			_ = XGrabServer(display);
			try
			{
				var owner = XGetSelectionOwner(display, selectionAtom);
				if (owner == 0) return false;
				if (XGetWindowProperty(display, owner, settingsAtom, 0, 65536, 0, 0,
					out _, out var format, out var itemCount, out var bytesAfter, out property) != 0)
				{
					return false;
				}
				// 属性被截断时不能把缺失/半截的设置当成“未减少动效”。
				if (format != 8 || property == 0 || itemCount == 0 || itemCount > int.MaxValue || bytesAfter != 0) return false;
				var buffer = new byte[(int)itemCount];
				Marshal.Copy(property, buffer, 0, buffer.Length);
				return XSettingsReader.ReadEnableAnimation(buffer) == false;
			}
			finally
			{
				_ = XUngrabServer(display);
			}
		}
		finally
		{
			if (property != 0) _ = XFree(property);
			_ = XCloseDisplay(display);
		}
	}

	[LibraryImport("libX11.so.6")] private static partial nint XOpenDisplay(nint name);
	[LibraryImport("libX11.so.6")] private static partial int XCloseDisplay(nint display);
	[LibraryImport("libX11.so.6")] private static partial int XDefaultScreen(nint display);
	[LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)] private static partial nuint XInternAtom(nint display, string name, int onlyIfExists);
	[LibraryImport("libX11.so.6")] private static partial int XGrabServer(nint display);
	[LibraryImport("libX11.so.6")] private static partial int XUngrabServer(nint display);
	[LibraryImport("libX11.so.6")] private static partial nuint XGetSelectionOwner(nint display, nuint selection);
	[LibraryImport("libX11.so.6")] private static partial int XGetWindowProperty(nint display, nuint window, nuint property, nint offset, nint length,
		int delete, nuint reqType, out nuint actualType, out int actualFormat, out nuint itemCount, out nuint bytesAfter, out nint prop);
	[LibraryImport("libX11.so.6")] private static partial int XFree(nint data);
}
#endif

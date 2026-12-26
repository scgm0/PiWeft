#if MEWUI_X11
using System.Runtime.InteropServices;
using Tmds.DBus.Protocol;

namespace PiWeft.Desktop;

/// 在首个窗口创建前为 PRIME 双显卡选择独显：启动器已设好的环境变量保持优先，
/// 直接启动时向 switcheroo-control 查可用的 offload 环境变量。
internal static partial class RenderAdapterPreference
{
	private static readonly string[] OffloadKeys =
	[
		"DRI_PRIME", "__NV_PRIME_RENDER_OFFLOAD", "__GLX_VENDOR_LIBRARY_NAME",
		"__NV_PRIME_RENDER_OFFLOAD_PROVIDER", "__VK_LAYER_NV_optimus"
	];

	internal static void Apply()
	{
		try
		{
			if (!OperatingSystem.IsLinux()) return;
			if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))) return;
			if (OffloadKeys.Any(key => Environment.GetEnvironmentVariable(key) != null) ||
				Environment.GetEnvironmentVariable("LIBGL_ALWAYS_SOFTWARE") != null ||
				DBusAddress.System is not { } address)
			{
				return;
			}

			using var bus = new DBusConnection(address);
			using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
			bus.ConnectAsync().AsTask().WaitAsync(timeout.Token).GetAwaiter().GetResult();
			const string service = "net.hadess.SwitcherooControl";
			using var writer = bus.GetMessageWriter();
			writer.WriteMethodCallHeader(destination: service, path: "/net/hadess/SwitcherooControl",
				@interface: "org.freedesktop.DBus.Properties", member: "Get", signature: "ss");
			writer.WriteString(service);
			writer.WriteString("GPUs");
			var variables = bus.CallMethodAsync(writer.CreateMessage(), static (message, _) =>
			{
				var reader = message.GetBodyReader();
				reader.ReadSignature("aa{sv}");
				var gpus = reader.ReadArrayStart(DBusType.Array);
				while (reader.HasNext(gpus))
				{
					var gpu = reader.ReadDictionaryOfStringToVariantValue();
					if (gpu.TryGetValue("Default", out var main) && !main.GetBool() &&
						(!gpu.TryGetValue("Discrete", out var discrete) || discrete.GetBool()) &&
						gpu.TryGetValue("Environment", out var environment))
					{
						return environment.GetArray<string>();
					}
				}
				return [];
			}).WaitAsync(timeout.Token).GetAwaiter().GetResult();
			// GLX 读的是 libc 的环境变量，托管侧设置不会生效。
			if (variables.Length % 2 != 0) return;
			for (var index = 0; index < variables.Length; index += 2)
			{
				if (OffloadKeys.Contains(variables[index])) SetEnv(variables[index], variables[index + 1], 0);
			}
		}
		catch (Exception)
		{
			// 没有 switcheroo-control、沙箱总线或旧接口时退回系统默认 GPU；环境变量/DBus 地址异常也不能挡启动。
		}
	}

	[LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
	private static partial int SetEnv(string name, string value, int overwrite);
}
#endif
